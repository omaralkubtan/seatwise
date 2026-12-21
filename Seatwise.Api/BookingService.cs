using Dapper;
using Npgsql;

namespace Seatwise;

public sealed class BookingService(NpgsqlDataSource db)
{
    private sealed record Session(int Capacity, DateTime StartsAt, DateTime EndsAt);
    private sealed record Booking(int SessionId, string Status, DateTime ExpiresAt);

    // Seat changes acquire the same session lock first. Under READ COMMITTED the
    // next statement sees the previous holder's commit, even if we had to wait.
    private async Task<T> InSession<T>(int sessionId, Func<NpgsqlConnection, Session, DateTime, Task<T>> change)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await connection.ExecuteAsync("SET LOCAL lock_timeout = '2s'");
        var session = await connection.QuerySingleOrDefaultAsync<Session>("""
            SELECT capacity, starts_at AS StartsAt, ends_at AS EndsAt
            FROM sessions WHERE id = @sessionId FOR UPDATE
            """, new { sessionId }) ?? throw new RuleError("Session not found.", 404);

        var now = await connection.ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()");
        var result = await change(connection, session, now);
        await transaction.CommitAsync();
        return result;
    }

    public Task<Guid> Hold(int sessionId, int studentId) =>
        InSession(sessionId, async (connection, session, now) =>
        {
            // Release stale rows before checking the partial unique index.
            var args = new { sessionId, studentId, now };
            await connection.ExecuteAsync("""
                UPDATE bookings SET status = 'expired'
                WHERE session_id = @sessionId AND status IN ('held','pending') AND expires_at <= @now
                """, args);
            var occupied = await connection.QuerySingleAsync<(int Count, bool AlreadyBooked)>("""
                SELECT count(*)::int, coalesce(bool_or(student_id = @studentId),false)
                FROM bookings WHERE session_id = @sessionId AND status IN ('held','pending','confirmed')
                """, args);
            if (occupied.AlreadyBooked) throw new RuleError("You already have a seat. Check My bookings.");
            var until = Rules.HoldUntil(now, session.StartsAt, session.Capacity - occupied.Count);
            return await connection.ExecuteScalarAsync<Guid>("""
                INSERT INTO bookings(session_id,student_id,status,expires_at)
                VALUES (@sessionId,@studentId,'held',@until) RETURNING id
                """, new { sessionId, studentId, until });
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
                throw new RuleError("Your hold expired. Please choose a seat again.");
            return await change(connection, session, booking, now);
        });
    }

    public Task Cancel(Guid id, int studentId) =>
        WithBooking(id, studentId, async (connection, session, booking, now) =>
        {
            Rules.CanCancel(booking.Status, now, session.StartsAt);
            return await connection.ExecuteAsync("UPDATE bookings SET status='cancelled' WHERE id=@id", new { id });
        });

    public async Task<Guid> Submit(Guid id, int studentId, string? answer)
    {
        // Different students can submit concurrently. Only lock the owner's booking.
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await connection.ExecuteAsync("SET LOCAL lock_timeout = '2s'");
        var exam = await connection.QuerySingleOrDefaultAsync<Exam>("""
            SELECT b.status, s.starts_at AS StartsAt, s.ends_at AS EndsAt
            FROM bookings b JOIN sessions s ON s.id=b.session_id
            WHERE b.id=@id AND b.student_id=@studentId FOR UPDATE OF b
            """, new { id, studentId }) ?? throw new RuleError("Booking not found.", 404);
        var now = await connection.ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()");
        var text = Rules.ValidateAnswer(exam.Status, now, exam.StartsAt, exam.EndsAt, answer);
        var receipt = await connection.QuerySingleOrDefaultAsync<Guid?>("""
            INSERT INTO submissions(booking_id, answer, submitted_at) VALUES (@id,@text,@now)
            ON CONFLICT (booking_id) DO NOTHING RETURNING receipt
            """, new { id, text, now }) ?? throw new RuleError("Already submitted. See My bookings for your receipt.");
        await transaction.CommitAsync();
        return receipt;
    }

    private sealed record Exam(string Status, DateTime StartsAt, DateTime EndsAt);

    public Task<string> Pay(Guid id, int studentId, PaymentRequest request) =>
        WithBooking(id, studentId, async (connection, session, booking, now) =>
        {
            var key = request.AttemptId;
            if (key == Guid.Empty) throw new RuleError("An attempt ID is required.", 400);
            var previous = await connection.QuerySingleOrDefaultAsync<string>("""
                SELECT coalesce(outcome,'pending') FROM payments WHERE id=@key AND booking_id=@id
                """, new { id, key });
            if (previous != null) return previous;
            if (booking.Status != "held") throw new RuleError("Only a held seat can be paid for.");

            var simulation = SimulatedPayment.Create(request.Scenario);
            var due = now.AddSeconds(simulation.DelaySeconds);
            var inserted = await connection.ExecuteAsync("""
                INSERT INTO payments(id,booking_id,will_approve,due_at) VALUES (@key,@id,@approve,@due)
                ON CONFLICT DO NOTHING
                """, new { key, id, simulation.Approve, due });
            if (inserted == 0) throw new RuleError("This payment ID is already in use.");
            await connection.ExecuteAsync("UPDATE bookings SET status='pending' WHERE id=@id", new { id });
            if (due > now) return "pending";
            return await Settle(connection, key, now);
        });

    // Called only inside the relevant session lock. Repeat deliveries are harmless.
    private static async Task<string> Settle(NpgsqlConnection connection, Guid key, DateTime now)
    {
        var payment = await connection.QuerySingleAsync<(Guid BookingId, bool Approve, DateTime Expires, string? Outcome)>("""
            SELECT b.id, p.will_approve, b.expires_at, p.outcome
            FROM payments p JOIN bookings b ON p.booking_id=b.id WHERE p.id=@key
            """, new { key });
        if (payment.Outcome != null) return payment.Outcome;
        var outcome = SimulatedPayment.Outcome(payment.Approve, now, payment.Expires);
        var status = outcome switch { "approved" => "confirmed", "declined" => "held", _ => "expired" };
        await connection.ExecuteAsync("""
            UPDATE payments SET outcome=@outcome WHERE id=@key;
            UPDATE bookings SET status=@status WHERE id=@bookingId AND status='pending';
            """, new { key, outcome, status, payment.BookingId });
        return outcome;
    }

    public async Task ResolveDuePayments()
    {
        IEnumerable<(Guid Key, int SessionId)> due;
        await using (var connection = await db.OpenConnectionAsync())
            due = await connection.QueryAsync<(Guid, int)>("""
                SELECT p.id,b.session_id FROM payments p JOIN bookings b ON b.id=p.booking_id
                WHERE outcome IS NULL AND due_at <= now() ORDER BY due_at LIMIT 100
                """);
        foreach (var item in due)
            await InSession(item.SessionId, (connection, _, now) => Settle(connection, item.Key, now));
    }
}

public sealed class PaymentWorker(BookingService service, ILogger<PaymentWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await service.ResolveDuePayments(); }
            catch (NpgsqlException error) { log.LogError(error, "Settlement failed. Will retry next tick."); }
        }
    }
}
