using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Seatwise;

[Trait("Category", "Integration")]
public partial class ApiTests : IAsyncLifetime
{
    private readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    private readonly NpgsqlConnection admin = new(Environment.GetEnvironmentVariable("ConnectionStrings__Seatwise")
        ?? "Host=127.0.0.1;Port=55433;Database=seatwise;Username=seatwise;Password=local-demo");
    private WebApplicationFactory<Program> factory = null!;
    private HttpClient alex = null!;
    private HttpClient jamie = null!;
    private HttpClient staff = null!;

    public async Task InitializeAsync()
    {
        var connection = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { SearchPath = schema };
        await admin.OpenAsync();
        await admin.ExecuteAsync($"CREATE SCHEMA {schema}; SET search_path TO {schema}");
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:Seatwise", connection.ConnectionString));
        alex = await Client("alex");
        jamie = await Client("jamie");
        staff = await Client("staff");
        Assert.True(await admin.ExecuteScalarAsync<bool>("SELECT count(*)>0 FROM sessions"));
    }

    private async Task<HttpClient> Client(string user)
    {
        var client = factory.CreateClient();
        var code = await factory.Services.GetRequiredService<Access>().Issue(user);
        client.DefaultRequestHeaders.Add("X-Seatwise", "sign-in");
        var login = await client.PostAsJsonAsync("/api/login", new { code });
        login.EnsureSuccessStatusCode();
        var profile = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Remove("X-Seatwise");
        client.DefaultRequestHeaders.Add("X-Seatwise", profile.GetProperty("contextId").GetString());
        return client;
    }

    private Task Scenario(string scenario) => Operator.Run(["simulate", "alex", scenario],
        factory.Services.GetRequiredService<NpgsqlDataSource>());

    public async Task DisposeAsync()
    {
        if (factory != null) await factory.DisposeAsync();
        await admin.ExecuteAsync($"DROP SCHEMA {schema} CASCADE");
        await admin.DisposeAsync();
    }

    private Task<int> Session() => admin.ExecuteScalarAsync<int>("""
        INSERT INTO sessions(subject,starts_at,ends_at,capacity,fee,question)
        VALUES ('Algorithms',now()+interval '1 hour',now()+interval '2 hours',1,20,'Why?') RETURNING id
        """);

    private static async Task<Guid> Hold(HttpClient client, int session)
    {
        var result = await client.PostAsync($"/api/sessions/{session}/hold", null);
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        return (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Three_hundred_students_compete_for_twenty_seats()
    {
        var session = await Session();
        await admin.ExecuteAsync("""
            UPDATE sessions SET capacity=20 WHERE id=@session;
            INSERT INTO students SELECT i,'Student '||i,i||'@example.test' FROM generate_series(101,400) i
            """, new { session });
        // Two independent application gates compete on the same PostgreSQL row.
        var services = new[] { factory.Services.GetRequiredService<BookingService>(),
            new BookingService(factory.Services.GetRequiredService<NpgsqlDataSource>()) };
        var attempts = Enumerable.Range(101, 300).Select(async student =>
        {
            var key = Guid.NewGuid();
            try
            {
                await services[student % 2].Hold(session, student, key);
                return (student, status: 201);
            }
            // A bounded gate can shed work on a saturated host. Distinguish that
            // outcome from sold out, and verify neither wrote a booking.
            catch (RuleError e) when (e.Status is 409 or 503) { return (student, status: e.Status); }
        });
        var outcomes = await Task.WhenAll(attempts);
        var winners = outcomes.Where(result => result.status == 201).Select(result => result.student).Order().ToArray();
        Assert.Equal(20, winners.Length);
        var stored = await admin.QueryAsync<int>(
            "SELECT student_id FROM bookings WHERE session_id=@session ORDER BY student_id", new { session });
        Assert.Equal(winners, stored.ToArray());
    }

    [Fact]
    public async Task Lock_contention_returns_a_retryable_response_without_consuming_a_seat()
    {
        var session = await Session();
        await using var tx = await admin.BeginTransactionAsync();
        await admin.ExecuteAsync("SELECT id FROM sessions WHERE id=@session FOR UPDATE", new { session });
        var response = await alex.PostAsync($"/api/sessions/{session}/hold", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter);
        await tx.RollbackAsync();
        await Hold(jamie, session);
    }

    [Fact]
    public async Task Overload_rejects_excess_requests_and_keeps_answer_capacity()
    {
        var session = await Session();
        var exam = await admin.ExecuteScalarAsync<Guid>(
            "SELECT id FROM bookings WHERE student_id=1 AND status='confirmed'");
        await using var tx = await admin.BeginTransactionAsync();
        await admin.ExecuteAsync("LOCK TABLE sessions IN SHARE MODE");
        // Block only writes to bookings, leaving the open exam readable.
        await admin.ExecuteAsync("LOCK TABLE bookings IN SHARE MODE");
        var requests = Enumerable.Range(0, 60).Select(i =>
            alex.PostAsync($"/api/sessions/{session}/hold", null)).ToArray();
        var rejected = await await Task.WhenAny(requests);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.NotNull(rejected.Headers.RetryAfter);
        var answer = await alex.PostAsJsonAsync($"/api/bookings/{exam}/submit", new { answer = "Valid answer" });
        Assert.Equal(HttpStatusCode.Created, answer.StatusCode);
        await tx.RollbackAsync();
        var results = await Task.WhenAll(requests);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Created);
    }

    [Fact]
    public async Task Last_seat_has_one_winner_and_only_owner_can_cancel()
    {
        var session = await Session();
        var requests = Enumerable.Range(0, 12).Select(i =>
            (i % 2 == 0 ? alex : jamie).PostAsync($"/api/sessions/{session}/hold", null));
        var results = await Task.WhenAll(requests);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(11, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        var winner = await admin.QuerySingleAsync<(Guid Id, int Student)>("SELECT id,student_id FROM bookings WHERE session_id=@session", new { session });
        var (owner, other) = winner.Student == 1 ? (alex, jamie) : (jamie, alex);
        var url = $"/api/bookings/{winner.Id}/cancel";
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync(url, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync(url, null)).StatusCode);
        await Hold(other, session);
    }

    [Fact]
    public async Task Decline_retry_confirm_submit_once_and_leave_report()
    {
        var session = await Session();
        var id = await Hold(alex, session);
        var pay = $"/api/bookings/{id}/pay";
        var submit = $"/api/bookings/{id}/submit";
        var report = $"/api/staff/sessions/{session}/missing";
        var answer = new { answer = "Because..." };
        await Scenario("decline");
        var decline = new { attemptId = Guid.NewGuid() };
        var approve = new { attemptId = Guid.NewGuid() };
        Assert.Contains("declined", await (await alex.PostAsJsonAsync(pay, decline)).Content.ReadAsStringAsync());
        for (int i = 0; i < 2; i++)
            Assert.Contains("approved", await (await alex.PostAsJsonAsync(pay, approve)).Content.ReadAsStringAsync());
        Assert.Equal(2, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments"));
        Assert.Equal(HttpStatusCode.Forbidden, (await alex.GetAsync(report)).StatusCode);
        Assert.Contains("Alex Morgan", await staff.GetStringAsync(report));
        Assert.Equal(HttpStatusCode.Conflict, (await alex.PostAsJsonAsync(submit, answer)).StatusCode);

        await admin.ExecuteAsync("UPDATE sessions SET starts_at=now()-interval '1 minute' WHERE id=@session", new { session });
        var attempts = await Task.WhenAll(alex.PostAsJsonAsync(submit, answer), alex.PostAsJsonAsync(submit, answer));
        var success = Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.Conflict);
        var receipt = (await success.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("receipt").GetGuid();
        Assert.Contains(receipt.ToString(), await alex.GetStringAsync("/api/bookings"));
        Assert.DoesNotContain("Alex Morgan", await staff.GetStringAsync(report));
    }

    [Theory]
    [InlineData(false, "late-approve", "confirmed")]
    [InlineData(false, "late-decline", "held")]
    [InlineData(true, "late-approve", "expired")]
    public async Task Timeout_is_reconciled_without_double_booking(bool expire, string scenario, string expected)
    {
        var session = await Session();
        var id = await Hold(alex, session);
        var url = $"/api/bookings/{id}";
        await Scenario(scenario);
        var body = new { attemptId = Guid.NewGuid() };
        Assert.Equal(HttpStatusCode.Accepted, (await alex.PostAsJsonAsync(url + "/pay", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await alex.PostAsync(url + "/cancel", null)).StatusCode);
        if (expire)
        {
            await admin.ExecuteAsync("UPDATE bookings SET expires_at=now() WHERE id=@id", new { id });
            await Hold(jamie, session);
        }
        await admin.ExecuteAsync("UPDATE payments SET due_at=now()");
        var service = factory.Services.GetRequiredService<PaymentSettlement>();
        await Task.WhenAll(service.ResolveDuePayments(), service.ResolveDuePayments());
        Assert.Equal(expected, await admin.ExecuteScalarAsync<string>("SELECT status FROM bookings WHERE id=@id", new { id }));
        if (expire) Assert.Equal("voided", await admin.ExecuteScalarAsync<string>("SELECT outcome FROM payments"));
    }

    [Fact]
    public async Task Catalog_and_staff_pagination()
    {
        var page = await alex.GetFromJsonAsync<JsonElement>("/api/sessions?page=2");
        var items = page.GetProperty("items");
        Assert.Equal(6, items.GetArrayLength());
        var date = items[0].GetProperty("startsAt").GetString()![..10];
        var filtered = await alex.GetFromJsonAsync<JsonElement>($"/api/sessions?subject=Mathematics&date={date}");
        Assert.Equal(1, filtered.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await alex.GetAsync("/api/sessions?page=0")).StatusCode);
        int id = await admin.ExecuteScalarAsync<int>("SELECT id FROM sessions WHERE subject='Data Structures'");
        var url = $"/api/staff/sessions/{id}/missing?size=2";
        var first = await staff.GetFromJsonAsync<JsonElement>(url);
        var second = await staff.GetFromJsonAsync<JsonElement>(url + "&after=" + first.GetProperty("next").GetInt32());
        Assert.Equal(3, second.GetProperty("items")[0].GetProperty("id").GetInt32());
        Assert.Equal(5, second.GetProperty("items")[1].GetProperty("id").GetInt32());
    }
}
