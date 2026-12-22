using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Npgsql;
using Microsoft.Extensions.DependencyInjection;
using Seatwise;

public partial class ApiTests
{
    [Fact]
    public async Task Submission_budget_follows_the_endpoint_and_leaves_draft_capacity()
    {
        var id = await admin.ExecuteScalarAsync<Guid>("SELECT id FROM bookings WHERE student_id=1");
        var url = $"/api/bookings/{id}";
        for (var i = 0; i < 12; i++)
        {
            var invalid = await alex.PostAsJsonAsync(url + "/submit", new { answer = "" });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        var limited = await alex.PostAsJsonAsync(url + "/submit/", new { answer = "final" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        (await alex.PostAsJsonAsync(url + "/draft", new { answer = "draft", revision = 0 })).EnsureSuccessStatusCode();
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM submissions WHERE booking_id=@id", new { id }));
    }

    [Fact]
    public async Task Cancelling_a_confirmed_booking_releases_the_seat_and_removes_it_from_the_report()
    {
        var session = await Session();
        var id = await Hold(alex, session);
        var url = $"/api/bookings/{id}";
        var report = $"/api/staff/sessions/{session}/missing";
        (await alex.PostAsJsonAsync(url + "/pay", new { attemptId = Guid.NewGuid() })).EnsureSuccessStatusCode();
        var before = await staff.GetStringAsync(report);
        Assert.Contains("Alex Morgan", before);
        Assert.DoesNotContain("email", before);
        (await alex.PostAsync(url + "/cancel", null)).EnsureSuccessStatusCode();
        Assert.DoesNotContain("Alex Morgan", await staff.GetStringAsync(report));
        await Hold(jamie, session);
    }

    [Fact]
    public async Task The_attempt_limit_does_not_prevent_retrieval_of_an_existing_outcome()
    {
        var url = $"/api/bookings/{await Hold(alex, await Session())}/pay";
        var key = Guid.Empty;
        for (var i = 0; i < 5; i++)
        {
            key = Guid.NewGuid();
            await Scenario("decline");
            (await alex.PostAsJsonAsync(url, new { attemptId = key })).EnsureSuccessStatusCode();
        }
        Assert.Equal(HttpStatusCode.Conflict, (await alex.PostAsJsonAsync(url, new { attemptId = Guid.NewGuid() })).StatusCode);
        var replay = await alex.PostAsJsonAsync(url, new { attemptId = key });
        Assert.Contains("declined", await replay.Content.ReadAsStringAsync());
        Assert.Equal(5, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments"));
    }

    [Fact]
    public async Task Closing_the_window_blocks_writes_and_allows_draft_cleanup()
    {
        var id = await admin.ExecuteScalarAsync<Guid>("SELECT id FROM bookings WHERE student_id=1");
        var url = $"/api/bookings/{id}";
        var draft = new { answer = "work in progress", revision = 0 };
        (await alex.PostAsJsonAsync(url + "/draft", draft)).EnsureSuccessStatusCode();
        await admin.ExecuteAsync("""
            UPDATE sessions SET starts_at=now()-interval '2 hours', ends_at=now()
            WHERE id=(SELECT session_id FROM bookings WHERE id=@id)
            """, new { id });
        Assert.Equal(HttpStatusCode.NotFound, (await alex.GetAsync(url + "/question")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await alex.PostAsJsonAsync(url + "/draft", draft)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await alex.PostAsJsonAsync(url + "/submit", new { answer = "late" })).StatusCode);
        await factory.Services.GetRequiredService<ExamService>().ClearOldDrafts(default);
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM drafts"));
    }

    [Fact]
    public async Task Invalid_payloads_do_not_create_payments_or_answers()
    {
        var id = await admin.ExecuteScalarAsync<Guid>("SELECT id FROM bookings WHERE student_id=1");
        var url = $"/api/bookings/{id}/submit";
        foreach (var answer in new[] { " ", "a\0b", new string('x', 4001) })
            Assert.Equal(HttpStatusCode.BadRequest, (await alex.PostAsJsonAsync(url, new { answer })).StatusCode);
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM submissions WHERE booking_id=@id", new { id }));
        var duplicate = new StringContent("{\"answer\":\"a\",\"answer\":\"b\"}", System.Text.Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await alex.PostAsync(url, duplicate)).StatusCode);
    }

    [Fact]
    public async Task Drafts_are_private_versioned_and_removed_on_final_submission()
    {
        var id = await admin.ExecuteScalarAsync<Guid>("SELECT id FROM bookings WHERE student_id=1");
        var url = $"/api/bookings/{id}";
        var draft = new { answer = "my draft", revision = 0 };
        Assert.Equal(HttpStatusCode.NotFound, (await jamie.PostAsJsonAsync(url + "/draft", draft)).StatusCode);
        (await alex.PostAsJsonAsync(url + "/draft", draft)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await alex.PostAsJsonAsync(url + "/draft", draft)).StatusCode);
        Assert.Contains("my draft", await alex.GetStringAsync(url + "/question"));
        Assert.DoesNotContain("my draft", await alex.GetStringAsync("/api/bookings"));
        (await alex.PostAsJsonAsync(url + "/submit", new { answer = "final" })).EnsureSuccessStatusCode();
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM drafts"));
        Assert.Equal(HttpStatusCode.Conflict, (await alex.PostAsJsonAsync(url + "/draft", draft)).StatusCode);
    }

    [Fact]
    public async Task Private_routes_require_a_valid_session_and_correct_role()
    {
        using var guest = factory.CreateClient();
        guest.DefaultRequestHeaders.Add("X-Demo-User", "staff");
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/staff/sessions")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/bookings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/bookings")).StatusCode);
        alex.DefaultRequestHeaders.Add("X-Demo-User", "staff");
        Assert.Equal(HttpStatusCode.Forbidden, (await alex.GetAsync("/api/staff/sessions")).StatusCode);
        var page = await guest.GetAsync("/api/sessions");
        Assert.True(page.Headers.CacheControl!.NoStore);
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task A_code_can_be_consumed_once_and_logout_revokes_the_new_session()
    {
        var access = factory.Services.GetRequiredService<Access>();
        var code = await access.Issue("alex");
        var clients = new[] { factory.CreateClient(), factory.CreateClient() };
        foreach (var client in clients) client.DefaultRequestHeaders.Add("X-Seatwise", "sign-in");
        var results = await Task.WhenAll(clients.Select(c => c.PostAsJsonAsync("/api/login", new { code })));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Unauthorized);
        var success = Assert.Single(results, r => r.IsSuccessStatusCode);
        var cookie = success.Headers.GetValues("Set-Cookie").Single().ToLowerInvariant();
        Assert.Contains("httponly", cookie);
        Assert.Contains("samesite=strict", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await alex.GetAsync("/api/me")).StatusCode);
        var winner = clients[Array.IndexOf(results, success)];
        var info = await winner.GetFromJsonAsync<JsonElement>("/api/me");
        winner.DefaultRequestHeaders.Remove("X-Seatwise");
        winner.DefaultRequestHeaders.Add("X-Seatwise", info.GetProperty("contextId").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await winner.PostAsync("/api/logout", null)).StatusCode);
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM web_sessions WHERE account='alex'"));
    }

    [Fact]
    public async Task Expired_codes_and_sessions_fail_closed()
    {
        var code = await factory.Services.GetRequiredService<Access>().Issue("staff");
        await admin.ExecuteAsync("UPDATE login_codes SET expires_at=now(); UPDATE web_sessions SET expires_at=now()");
        using var guest = factory.CreateClient();
        guest.DefaultRequestHeaders.Add("X-Seatwise", "sign-in");
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsJsonAsync("/api/login", new { code })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await alex.GetAsync("/api/bookings")).StatusCode);
    }

    [Fact]
    public async Task Wrong_origin_or_missing_session_context_cannot_write()
    {
        var url = $"/api/sessions/{await Session()}/hold";
        alex.DefaultRequestHeaders.Add("Origin", "https://unrelated.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await alex.PostAsync(url, null)).StatusCode);
        alex.DefaultRequestHeaders.Remove("Origin");
        alex.DefaultRequestHeaders.Remove("X-Seatwise");
        Assert.Equal(HttpStatusCode.Forbidden, (await alex.PostAsync(url, null)).StatusCode);
    }

    [Fact]
    public async Task A_student_cannot_choose_payment_results_or_pay_another_students_fee()
    {
        var id = await Hold(alex, await Session());
        var url = $"/api/bookings/{id}/pay";
        var attemptId = Guid.NewGuid();
        var invalid = await alex.PostAsJsonAsync(url, new { attemptId, scenario = "approve", amount = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await jamie.PostAsJsonAsync(url, new { attemptId })).StatusCode);
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments"));
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => alex.PostAsJsonAsync(url, new { attemptId })));
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(20, await admin.QuerySingleAsync<int>("SELECT amount FROM payments WHERE outcome='approved'"));
    }

    [Fact]
    public async Task Only_a_confirmed_owner_sees_an_open_unanswered_question()
    {
        var session = await Session();
        var id = await Hold(alex, session);
        var url = $"/api/bookings/{id}";
        Assert.Equal(HttpStatusCode.NotFound, (await alex.GetAsync(url + "/question")).StatusCode);
        (await alex.PostAsJsonAsync(url + "/pay", new { attemptId = Guid.NewGuid() })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await alex.GetAsync(url + "/question")).StatusCode);
        await admin.ExecuteAsync("UPDATE sessions SET starts_at=now() WHERE id=@session", new { session });
        Assert.DoesNotContain("Why?", await alex.GetStringAsync("/api/bookings"));
        Assert.Equal(HttpStatusCode.NotFound, (await jamie.GetAsync(url + "/question")).StatusCode);
        Assert.Contains("Why?", await alex.GetStringAsync(url + "/question"));
        Assert.Equal(HttpStatusCode.NotFound, (await jamie.PostAsJsonAsync(url + "/submit", new { answer = "a" })).StatusCode);
        (await alex.PostAsJsonAsync(url + "/submit", new { answer = "private answer" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await alex.GetAsync(url + "/question")).StatusCode);
        Assert.DoesNotContain("private answer", await alex.GetStringAsync("/api/bookings"));
    }

    [Fact]
    public async Task Retries_recover_the_original_receipt_and_cannot_replace_an_answer()
    {
        var id = await admin.ExecuteScalarAsync<Guid>("SELECT id FROM bookings WHERE student_id=1");
        var url = $"/api/bookings/{id}/submit";
        alex.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var answer = new { answer = "final" };
        var first = await alex.PostAsJsonAsync(url, answer);
        first.EnsureSuccessStatusCode();
        var retry = await alex.PostAsJsonAsync(url, answer);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await retry.Content.ReadAsStringAsync());
        var changed = await alex.PostAsJsonAsync(url, new { answer = "changed" });
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal("final", await admin.QuerySingleAsync<string>("SELECT answer FROM submissions WHERE booking_id=@id", new { id }));
    }

    [Fact]
    public async Task Retrying_a_cancelled_hold_does_not_allocate_another_seat()
    {
        var session = await Session();
        alex.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var id = await Hold(alex, session);
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.NoContent, (await alex.PostAsync($"/api/bookings/{id}/cancel", null)).StatusCode);
        Assert.Equal(id, await Hold(alex, session));
        await Hold(jamie, session);
    }

    [Fact]
    public async Task Unpaid_hold_budget_is_atomic_across_sessions()
    {
        var sessions = await admin.QueryAsync<int>("SELECT id FROM sessions WHERE subject='Physics'");
        var results = await Task.WhenAll(sessions.Select(s => alex.PostAsync($"/api/sessions/{s}/hold", null)));
        Assert.Equal(3, results.Count(r => r.IsSuccessStatusCode));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Offline_provider_does_not_charge_and_silent_attempt_is_voided()
    {
        var session = await Session();
        var id = await Hold(alex, session);
        var url = $"/api/bookings/{id}/pay";
        await Scenario("offline");
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await alex.PostAsJsonAsync(url, new { attemptId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments"));
        await Scenario("no-response");
        var body = new { attemptId = Guid.NewGuid() };
        Assert.Equal(HttpStatusCode.Accepted, (await alex.PostAsJsonAsync(url, body)).StatusCode);
        await admin.ExecuteAsync("UPDATE bookings SET expires_at=now() WHERE id=@id; UPDATE payments SET due_at=now()", new { id });
        await factory.Services.GetRequiredService<PaymentSettlement>().ResolveDuePayments();
        Assert.Equal("voided", await admin.QuerySingleAsync<string>("SELECT outcome FROM payments"));
        await Hold(jamie, session);
    }

    [Fact]
    public async Task Settlement_skips_a_busy_booking_and_catches_up_later()
    {
        var session = await Session();
        var first = await Hold(alex, session);
        var otherSession = await admin.ExecuteScalarAsync<int>("SELECT id FROM sessions WHERE subject='Physics' LIMIT 1");
        var second = await Hold(alex, otherSession);
        foreach (var id in new[] { first, second })
        {
            await Scenario("late-approve");
            (await alex.PostAsJsonAsync($"/api/bookings/{id}/pay", new { attemptId = Guid.NewGuid() })).EnsureSuccessStatusCode();
        }
        await using var tx = await admin.BeginTransactionAsync();
        await admin.ExecuteAsync("SELECT id FROM bookings WHERE id=@first FOR UPDATE", new { first });
        var db = factory.Services.GetRequiredService<NpgsqlDataSource>();
        await using (var conn = await db.OpenConnectionAsync())
            await conn.ExecuteAsync("UPDATE payments SET due_at=now()");
        var worker = factory.Services.GetRequiredService<PaymentSettlement>();
        await worker.ResolveDuePayments();
        Assert.Equal("confirmed", await admin.ExecuteScalarAsync<string>("SELECT status FROM bookings WHERE id=@second", new { second }));
        await tx.RollbackAsync();
        await worker.ResolveDuePayments();
        Assert.Equal(2, await admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments WHERE outcome='approved'"));
    }
}
