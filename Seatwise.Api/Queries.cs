using Dapper;
using Npgsql;

namespace Seatwise;

public static class Queries
{
    private static string Sql(string name)
    {
        using var stream = typeof(Queries).Assembly.GetManifestResourceStream($"Seatwise.Api.Sql.{name}.sql")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static readonly string Report = Sql("report");

    public static async Task Initialize(NpgsqlDataSource db)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await connection.ExecuteAsync("SELECT pg_advisory_xact_lock(741891)");
        await connection.ExecuteAsync(Sql("schema"));
        await connection.ExecuteAsync(Sql("seed"));
        await transaction.CommitAsync();
    }

    public static async Task<object> Sessions(NpgsqlDataSource db, string? subject, DateOnly? date, int page = 1)
    {
        const int size = 6;
        if (page is < 1 or > 100000 || subject?.Length > 100)
            throw new RuleError("Check the subject and page number.", 400);
        var day = date?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var args = new { subject, day, size, skip = (page - 1) * size };
        await using var connection = await db.OpenConnectionAsync();
        const string filter = """
            FROM sessions s WHERE s.starts_at > statement_timestamp()
              AND (@subject::text IS NULL OR subject=@subject)
              AND (@day::timestamptz IS NULL OR (starts_at>=@day AND starts_at<@day + interval '24 hours'))
            """;
        using var result = await connection.QueryMultipleAsync($"""
            SELECT DISTINCT subject FROM sessions WHERE starts_at>statement_timestamp() ORDER BY subject;
            SELECT count(*) {filter};
            SELECT s.id, subject, starts_at AS "startsAt", ends_at AS "endsAt", fee, capacity,
                capacity - (SELECT count(*) FROM booking_state b WHERE b.session_id=s.id
                    AND status IN ('held','pending','confirmed') AND state <> 'expired') AS available
            {filter}
            ORDER BY starts_at, id LIMIT @size OFFSET @skip
            """, args);
        var subjects = await result.ReadAsync<string>();
        var total = await result.ReadSingleAsync<long>();
        var items = await result.ReadAsync();
        return new { subjects, total, items, page, size };
    }

    public static async Task<IEnumerable<dynamic>> History(NpgsqlDataSource db, int studentId)
    {
        await using var connection = await db.OpenConnectionAsync();
        return await connection.QueryAsync("""
            SELECT b.id,b.session_id AS "sessionId",b.state AS status,b.expires_at AS "expiresAt",
                   s.subject,s.starts_at AS "startsAt",s.ends_at AS "endsAt",s.fee,
                   CASE WHEN b.state='confirmed' AND statement_timestamp()>=s.starts_at
                             AND statement_timestamp()<s.ends_at THEN s.question END AS question,
                   a.receipt,a.submitted_at AS "submittedAt",
                   (SELECT p.outcome FROM payments p WHERE p.booking_id=b.id ORDER BY due_at DESC LIMIT 1) AS payment
            FROM booking_state b JOIN sessions s ON s.id=b.session_id
            LEFT JOIN submissions a ON a.booking_id=b.id
            WHERE b.student_id=@studentId ORDER BY b.created_at DESC
            """, new { studentId });
    }

    public static async Task<IEnumerable<dynamic>> SessionOptions(NpgsqlDataSource db)
    {
        await using var connection = await db.OpenConnectionAsync();
        return await connection.QueryAsync("""
            SELECT id,subject,starts_at AS "startsAt" FROM sessions
            ORDER BY (ends_at>now()) DESC,starts_at,id
            """);
    }

    public static async Task<object> Missing(NpgsqlDataSource db, int sessionId, int after = 0, int size = 10)
    {
        if (after < 0 || size is < 1 or > 100) throw new RuleError("Invalid cursor or page size.", 400);
        await using var connection = await db.OpenConnectionAsync();
        if (!await connection.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM sessions WHERE id=@sessionId)", new { sessionId }))
            throw new RuleError("Session not found.", 404);
        var rows = (await connection.QueryAsync(Report, new { sessionId, after, take = size + 1 })).ToList();
        int? next = rows.Count > size ? (int)rows[size - 1].id : null;
        return new { items = rows.Take(size), next };
    }
}
