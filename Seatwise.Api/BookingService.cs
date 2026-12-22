using Dapper;
using Npgsql;

namespace Seatwise;

public sealed class BookingService(NpgsqlDataSource db)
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
            Rules.CheckUnpaidLimit(occupied.Unpaid);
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

            var attempts = await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM payments WHERE booking_id=@id", new { id });
            Rules.CheckAttemptLimit(attempts);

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
            return await PaymentSettlement.Settle(connection, paymentId);
        });
}
