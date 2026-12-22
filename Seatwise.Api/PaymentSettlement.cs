using Dapper;
using Npgsql;

namespace Seatwise;

public sealed class PaymentSettlement(NpgsqlDataSource db, ILogger<PaymentSettlement> log)
{
    // The booking row is locked before checking the deadline. The worker never
    // needs a session lock: settlement can only retain or release a reserved seat.
    internal static async Task<string> Settle(NpgsqlConnection connection, Guid key)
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
                log.LogError("Deferred settlement {PaymentId} after {Count} failures (SQLSTATE {State})",
                    key, failures, error.SqlState);
            }
            await tx.CommitAsync(cancellation);
        }
    }
}
