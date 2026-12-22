using Dapper;
using Npgsql;

namespace Seatwise;

public sealed class BookingService(NpgsqlDataSource db, ILogger<BookingService>? log = null)
{
    // Keep requests for the same hot session from tying up a pool of connections
    // waiting on one row. Fixed stripes bound memory, the database still decides.
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1)).ToArray();
    private sealed record Session(int Capacity, DateTime StartsAt, DateTime EndsAt, int Fee);
    private sealed record Booking(int SessionId, string Status, DateTime ExpiresAt);

    // Seat changes acquire the same session lock first. Under READ COMMITTED the
    // next statement sees the previous holder's commit, even if we had to wait.
    private async Task<T> InSession<T>(int sessionId, Func<NpgsqlConnection, Session, DateTime, Task<T>> change)
    {
        var gate = gates[(uint)sessionId % gates.Length];
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(2)))
            throw new RuleError("Registration busy. Check your booking before retrying.", 503);
        try { return await ChangeSeat(sessionId, change); }
        finally { gate.Release(); }
    }

    private async Task<T> ChangeSeat<T>(int sessionId, Func<NpgsqlConnection, Session, DateTime, Task<T>> change)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        using var rows = await connection.QueryMultipleAsync("""
            SET LOCAL lock_timeout = '2s';
            SELECT capacity, starts_at AS StartsAt, ends_at AS EndsAt, fee
            FROM sessions WHERE id = @sessionId FOR UPDATE;
            SELECT clock_timestamp();
            """, new { sessionId });
        var session = await rows.ReadSingleOrDefaultAsync<Session>() ?? throw new RuleError("Session not found.", 404);
        var now = await rows.ReadSingleAsync<DateTime>();
        var result = await change(connection, session, now);
        await transaction.CommitAsync();
        return result;
    }

    public Task<Guid> Hold(int sessionId, int studentId, Guid? requestKey = null) =>
        InSession(sessionId, async (connection, session, now) =>
        {
            // Serialize the per-student hold budget even across different sessions.
            using var student = await connection.QueryMultipleAsync("""
                SELECT id FROM students WHERE id=@studentId FOR NO KEY UPDATE;
                SELECT clock_timestamp();
                """, new { studentId });
            await student.ReadSingleAsync<int>();
            now = await student.ReadSingleAsync<DateTime>();
            if (requestKey != null)
            {
                var previous = await connection.QuerySingleOrDefaultAsync<(Guid Id, int Session)>("""
                    SELECT id, session_id FROM bookings WHERE student_id=@studentId AND hold_key=@requestKey
                    """, new { studentId, requestKey });
                if (previous.Id != Guid.Empty)
                    return previous.Session == sessionId ? previous.Id : throw RuleError.KeyConflict();
            }
            // Release stale rows before checking the partial unique index.
            var args = new { sessionId, studentId, now };
            var occupied = await connection.QuerySingleAsync<(int Count, bool AlreadyBooked, int Unpaid)>("""
                UPDATE bookings SET status = 'expired'
                WHERE session_id = @sessionId AND status IN ('held','pending') AND expires_at <= @now;
                SELECT count(*)::int, coalesce(bool_or(student_id = @studentId),false),
                    (SELECT count(*)::int FROM bookings WHERE student_id=@studentId
                     AND status IN ('held','pending') AND expires_at>@now)
                FROM bookings WHERE session_id = @sessionId AND status IN ('held','pending','confirmed')
                """, args);
            if (occupied.AlreadyBooked) throw new RuleError("You already have a seat. Check My bookings.");
            if (occupied.Unpaid >= 3)
                throw new RuleError("Finish or release one of your three unpaid seats first.");
            var until = Rules.HoldUntil(now, session.StartsAt, session.Capacity - occupied.Count);
            return await connection.QuerySingleOrDefaultAsync<Guid?>("""
                INSERT INTO bookings(session_id,student_id,status,expires_at,hold_key)
                SELECT @sessionId,@studentId,'held',@until,@requestKey WHERE clock_timestamp()<@until RETURNING id
                """, new { sessionId, studentId, until, requestKey })
                ?? throw new RuleError("Registration closed while waiting for the seat.");
        });

    private async Task<T> WithBooking<T>(Guid id, int studentId,
        Func<NpgsqlConnection, Session, Booking, DateTime, Task<T>> change)
    {
        int sessionId;
        await using (var lookup = await db.OpenConnectionAsync())
            sessionId = await lookup.QuerySingleOrDefaultAsync<int?>(
                "SELECT session_id FROM bookings WHERE id=@id AND student_id=@studentId", new { id, studentId })
                ?? throw new RuleError("Booking not found.", 404);
        return await InSession(sessionId, async (connection, session, _) =>
        {
            var booking = await connection.QuerySingleAsync<Booking>("""
                SELECT session_id AS SessionId, status, expires_at AS ExpiresAt
                FROM bookings WHERE id=@id AND student_id=@studentId FOR UPDATE
                """, new { id, studentId });
            var now = await connection.ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()");
            if (booking.Status is "held" or "pending" && now >= booking.ExpiresAt)
                booking = booking with { Status = "expired" };
            return await change(connection, session, booking, now);
        });
    }

    public Task Cancel(Guid id, int studentId) =>
        WithBooking(id, studentId, async (connection, session, booking, now) =>
        {
            if (booking.Status == "cancelled") return 0;
            Rules.CanCancel(booking.Status, now, session.StartsAt);
            return await connection.ExecuteAsync("UPDATE bookings SET status='cancelled' WHERE id=@id", new { id });
        });

    private static async Task<(Exam Exam, DateTime Now)> LockExam(NpgsqlConnection connection, Guid id, int studentId)
    {
        // Different students can submit concurrently. Only lock the owner's booking.
        await connection.ExecuteAsync("SET LOCAL lock_timeout = '2s'");
        var exam = await connection.QuerySingleOrDefaultAsync<Exam>("""
            SELECT b.status, s.starts_at AS StartsAt, s.ends_at AS EndsAt
            FROM bookings b JOIN sessions s ON s.id=b.session_id
            WHERE b.id=@id AND b.student_id=@studentId FOR UPDATE OF b
            """, new { id, studentId }) ?? throw new RuleError("Booking not found.", 404);
        var now = await connection.ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()");
        return (exam, now);
    }

    public async Task<int> SaveDraft(Guid id, int studentId, DraftRequest draft, Guid? requestKey = null)
    {
        if (draft.Answer is null || draft.Answer.Length > 4000 || draft.Answer.Contains('\0') || draft.Revision < 0)
            throw new RuleError("Invalid draft.", 400);
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        var (exam, now) = await LockExam(connection, id, studentId);
        Rules.CheckWindow(exam.Status, now, exam.StartsAt, exam.EndsAt);
        var current = await connection.QuerySingleAsync<(int Revision, bool Submitted, Guid? Key, bool Same)>("""
            SELECT coalesce(d.revision,0), a.booking_id IS NOT NULL, d.request_key, coalesce(d.answer=@answer,false)
            FROM bookings b LEFT JOIN drafts d ON d.booking_id=b.id
            LEFT JOIN submissions a ON a.booking_id=b.id WHERE b.id=@id
            """, new { id, draft.Answer });
        if (current.Submitted) throw new RuleError("This exam has already been submitted.");
        if (requestKey != null && current.Key == requestKey)
            return current.Same && current.Revision - 1 == draft.Revision
                ? current.Revision : throw RuleError.KeyConflict();
        if (current.Revision != draft.Revision)
            throw new RuleError("Draft changed elsewhere. Reopen the exam to review.", code: "draft_conflict");
        var revision = await connection.ExecuteScalarAsync<int>("""
            INSERT INTO drafts(booking_id,answer,revision,request_key) VALUES (@id,@answer,1,@requestKey)
            ON CONFLICT (booking_id) DO UPDATE SET answer=excluded.answer, revision=drafts.revision+1,
                request_key=excluded.request_key
            RETURNING revision
            """, new { id, draft.Answer, requestKey });
        await tx.CommitAsync();
        return revision;
    }

    public async Task<Guid> Submit(Guid id, int studentId, string? answer, Guid? requestKey = null)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var (exam, now) = await LockExam(connection, id, studentId);
        if (answer?.Contains('\0') == true) throw new RuleError("Invalid answer.", 400);
        if (requestKey != null)
        {
            var prior = await connection.QuerySingleOrDefaultAsync<(Guid Receipt, bool Same)>("""
                SELECT receipt, answer=@answer FROM submissions WHERE booking_id=@id AND request_key=@requestKey
                """, new { id, requestKey, answer = answer?.Trim() });
            if (prior.Receipt != Guid.Empty)
                return prior.Same ? prior.Receipt : throw RuleError.KeyConflict();
        }
        var text = Rules.ValidateAnswer(exam.Status, now, exam.StartsAt, exam.EndsAt, answer);
        var receipt = await connection.QuerySingleOrDefaultAsync<Guid?>("""
            INSERT INTO submissions(booking_id, answer, submitted_at, request_key) VALUES (@id,@text,@now,@requestKey)
            ON CONFLICT (booking_id) DO NOTHING RETURNING receipt
            """, new { id, text, now, requestKey }) ?? throw new RuleError("Already submitted. See My bookings for your receipt.");
        await connection.ExecuteAsync("DELETE FROM drafts WHERE booking_id=@id", new { id });
        await transaction.CommitAsync();
        return receipt;
    }

    private sealed record Exam(string Status, DateTime StartsAt, DateTime EndsAt);

    public Task<string> Pay(Guid id, int studentId, PaymentRequest request) =>
        WithBooking(id, studentId, async (connection, session, booking, now) =>
        {
            var key = request.AttemptId;
            if (key == Guid.Empty) throw new RuleError("An attempt ID is required.", 400);
            var previous = await connection.QuerySingleOrDefaultAsync<(Guid BookingId, string Outcome)>("""
                SELECT booking_id,coalesce(outcome,'pending') FROM payments
                WHERE student_id=@studentId AND attempt_key=@key
                """, new { studentId, key });
            if (previous.BookingId != Guid.Empty)
                return previous.BookingId == id ? previous.Outcome : throw RuleError.KeyConflict();
            if (booking.Status != "held") throw new RuleError("Only a held seat can be paid for.");

            if (await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM payments WHERE booking_id=@id", new { id }) >= 5)
                throw new RuleError("Payment attempt limit reached. Release the seat and book again.");

            var scenario = await connection.QuerySingleOrDefaultAsync<string>("""
                DELETE FROM provider_scenarios WHERE student_id=@studentId RETURNING scenario
                """, new { studentId }) ?? "approve";
            if (scenario == "offline") return "offline";
            var silent = scenario == "no-response";
            var simulation = silent ? new SimulatedPayment(false, 0) : SimulatedPayment.Create(scenario);
            now = await connection.ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()");
            if (now >= booking.ExpiresAt) throw new RuleError("This hold has expired.");
            var due = silent ? booking.ExpiresAt : now.AddSeconds(simulation.DelaySeconds);
            var paymentId = await connection.QuerySingleOrDefaultAsync<Guid?>("""
                INSERT INTO payments(id,booking_id,will_approve,due_at,amount,student_id,attempt_key)
                VALUES (gen_random_uuid(),@id,@approve,@due,@fee,@studentId,@key)
                ON CONFLICT (student_id,attempt_key) DO NOTHING RETURNING id
                """, new { key, id, simulation.Approve, due, session.Fee, studentId })
                ?? throw RuleError.KeyConflict();
            await connection.ExecuteAsync("UPDATE bookings SET status='pending' WHERE id=@id", new { id });
            if (due > now) return "pending";
            return await Settle(connection, paymentId);
        });

    // The booking row is locked before checking the deadline. The worker never
    // needs a session lock: settlement can only retain or release a reserved seat.
    private static async Task<string> Settle(NpgsqlConnection connection, Guid key)
    {
        var payment = await connection.QuerySingleAsync<(Guid BookingId, bool Approve, DateTime Expires, string Status, string? Outcome)>("""
            SELECT b.id, p.will_approve, b.expires_at, b.status, p.outcome
            FROM payments p JOIN bookings b ON p.booking_id=b.id WHERE p.id=@key FOR UPDATE OF b,p
            """, new { key });
        if (payment.Outcome != null) return payment.Outcome;
        var now = await connection.ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()");
        var outcome = payment.Status == "pending"
            ? SimulatedPayment.Outcome(payment.Approve, now, payment.Expires) : "voided";
        var status = outcome switch { "approved" => "confirmed", "declined" => "held", _ => "expired" };
        await connection.ExecuteAsync("""
            UPDATE payments SET outcome=@outcome,retry_at=NULL WHERE id=@key;
            UPDATE bookings SET status=@status WHERE id=@bookingId AND status='pending';
            """, new { key, outcome, status, payment.BookingId });
        return outcome;
    }

    public async Task ResolveDuePayments(CancellationToken cancellation = default)
    {
        await using var connection = await db.OpenConnectionAsync(cancellation);
        for (var i = 0; i < 100; i++)
        {
            await using var tx = await connection.BeginTransactionAsync(cancellation);
            var key = await connection.QuerySingleOrDefaultAsync<Guid?>("""
                SELECT p.id FROM payments p JOIN bookings b ON b.id=p.booking_id
                WHERE outcome IS NULL AND greatest(due_at,retry_at) <= now()
                ORDER BY greatest(due_at,retry_at), p.id LIMIT 1 FOR UPDATE OF b,p SKIP LOCKED
                """);
            if (key == null) return;
            // Keep the claim while rolling back both writes on a row-specific failure.
            await tx.SaveAsync("claimed", cancellation);
            try
            {
                await Settle(connection, key.Value);
            }
            catch (PostgresException error) when (error.SqlState[..2] is "22" or "23")
            {
                await tx.RollbackAsync("claimed", cancellation);
                var failures = await connection.ExecuteScalarAsync<int>("""
                    UPDATE payments SET failures=failures+1,
                        retry_at=clock_timestamp() + interval '1 second' *
                            (least(60, power(2, least(6, failures+1))) * (0.8 + random()*0.2))
                    WHERE id=@key AND outcome IS NULL RETURNING failures
                    """, new { key });
                log?.LogError("Deferred settlement {PaymentId} after {Count} failures (SQLSTATE {State})",
                    key, failures, error.SqlState);
            }
            await tx.CommitAsync(cancellation);
        }
    }

    public async Task ClearOldDrafts(CancellationToken cancellation)
    {
        await using var connection = await db.OpenConnectionAsync(cancellation);
        await connection.ExecuteAsync("""
            DELETE FROM drafts WHERE booking_id IN (
                SELECT d.booking_id FROM drafts d JOIN bookings b ON b.id=d.booking_id
                JOIN sessions s ON s.id=b.session_id WHERE s.ends_at<=now()
                LIMIT 500 FOR UPDATE OF d SKIP LOCKED
            )
            """);
    }
}

public sealed class PaymentWorker(BookingService service, ILogger<PaymentWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = 1;
        var cleanupAt = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken);
            try
            {
                await service.ResolveDuePayments(stoppingToken);
                if (DateTime.UtcNow >= cleanupAt)
                {
                    await service.ClearOldDrafts(stoppingToken);
                    cleanupAt = DateTime.UtcNow.AddMinutes(1);
                }
                seconds = 1;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                seconds = Math.Min(30, seconds * 2);
                log.LogError("Settlement failed ({Type}). Retrying in {Seconds}s.", error.GetType().Name, seconds);
            }
        }
    }
}
