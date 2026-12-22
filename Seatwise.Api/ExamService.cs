using Dapper;
using Npgsql;

namespace Seatwise;

public sealed class ExamService(NpgsqlDataSource db)
{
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
        Rules.ValidateDraft(draft);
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
