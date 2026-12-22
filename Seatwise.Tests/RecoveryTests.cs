using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Seatwise;

public partial class ApiTests
{
    private static async Task AssertProblem(HttpResponseMessage response, HttpStatusCode expected, string code)
    {
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task Authentication_and_access_errors_have_stable_problem_codes()
    {
        using var guest = factory.CreateClient();
        await AssertProblem(await guest.GetAsync("/api/bookings"), HttpStatusCode.Unauthorized, "authentication_required");
        await AssertProblem(await alex.GetAsync("/api/staff/sessions"), HttpStatusCode.Forbidden, "forbidden");
        var session = await Session();
        var booking = await Hold(alex, session);
        await AssertProblem(await jamie.PostAsync($"/api/sessions/{session}/hold", null),
            HttpStatusCode.Conflict, "session_full");
        await Scenario("offline");
        var offline = await alex.PostAsJsonAsync($"/api/bookings/{booking}/pay", new { attemptId = Guid.NewGuid() });
        await AssertProblem(offline, HttpStatusCode.ServiceUnavailable, "provider_offline");
        Assert.NotNull(offline.Headers.RetryAfter);
    }

    [Fact]
    public async Task A_payment_key_belongs_to_one_students_request_and_cannot_charge_a_second_booking()
    {
        var session = await admin.ExecuteScalarAsync<int>("SELECT id FROM sessions WHERE subject='Physics' LIMIT 1");
        var first = await Hold(alex, session);
        var independent = await Hold(jamie, session);
        var second = await Hold(alex, await Session());
        var request = new { attemptId = Guid.NewGuid() };
        (await alex.PostAsJsonAsync($"/api/bookings/{first}/pay", request)).EnsureSuccessStatusCode();
        (await jamie.PostAsJsonAsync($"/api/bookings/{independent}/pay", request)).EnsureSuccessStatusCode();
        await AssertProblem(await alex.PostAsJsonAsync($"/api/bookings/{second}/pay", request),
            HttpStatusCode.Conflict, "idempotency_conflict");
        Assert.Equal(2, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments"));
        Assert.Equal("held", await admin.ExecuteScalarAsync<string>("SELECT status FROM bookings WHERE id=@second", new { second }));
    }

    [Fact]
    public async Task Draft_retry_recovers_a_lost_acknowledgement_without_overwriting_a_later_revision()
    {
        var id = await admin.ExecuteScalarAsync<Guid>("SELECT id FROM bookings WHERE student_id=1");
        var url = $"/api/bookings/{id}/draft";
        var draft = new { answer = "first", revision = 0 };
        alex.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var requests = await Task.WhenAll(alex.PostAsJsonAsync(url, draft), alex.PostAsJsonAsync(url, draft));
        foreach (var response in requests)
        {
            response.EnsureSuccessStatusCode();
            Assert.Equal(1, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetInt32());
        }
        await AssertProblem(await alex.PostAsJsonAsync(url, new { answer = "changed", revision = 0 }),
            HttpStatusCode.Conflict, "idempotency_conflict");
        alex.DefaultRequestHeaders.Remove("Idempotency-Key");
        (await alex.PostAsJsonAsync(url, new { answer = "second", revision = 1 })).EnsureSuccessStatusCode();
        await AssertProblem(await alex.PostAsJsonAsync(url, draft), HttpStatusCode.Conflict, "draft_conflict");
        Assert.Equal("second", await admin.QuerySingleAsync<string>("SELECT answer FROM drafts"));
    }

    [Fact]
    public async Task A_failed_booking_update_rolls_back_its_approval_without_blocking_other_payments()
    {
        var session = await admin.ExecuteScalarAsync<int>("SELECT id FROM sessions WHERE subject='Physics' LIMIT 1");
        var first = await Hold(alex, session);
        var second = await Hold(alex, await Session());
        foreach (var id in new[] { first, second })
        {
            await Scenario("no-response");
            var response = await alex.PostAsJsonAsync($"/api/bookings/{id}/pay", new { attemptId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        // This constraint exists only in this test's disposable schema.
        await admin.ExecuteAsync($"""
            ALTER TABLE bookings ADD CONSTRAINT test_reject_one
            CHECK (id <> '{first:D}' OR status <> 'confirmed');
            """);
        await admin.ExecuteAsync("""
            UPDATE payments SET will_approve=true,
                due_at=now()-CASE WHEN booking_id=@first THEN interval '2 seconds' ELSE interval '1 second' END
            """, new { first });
        var service = factory.Services.GetRequiredService<PaymentSettlement>();
        await service.ResolveDuePayments();
        Assert.True(await admin.QuerySingleAsync<bool>("""
            SELECT outcome IS NULL AND failures>0 AND retry_at IS NOT NULL AND b.status='pending'
            FROM payments p JOIN bookings b ON p.booking_id=b.id WHERE b.id=@first
            """, new { first }));
        Assert.Equal("approved", await admin.QuerySingleAsync<string>(
            "SELECT outcome FROM payments WHERE booking_id=@second", new { second }));
        await admin.ExecuteAsync("ALTER TABLE bookings DROP CONSTRAINT test_reject_one; UPDATE payments SET retry_at=now() WHERE outcome IS NULL");
        await service.ResolveDuePayments();
        Assert.Equal(2, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments WHERE outcome='approved' AND retry_at IS NULL"));
    }
}
