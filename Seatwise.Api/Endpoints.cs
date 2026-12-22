using Dapper;
using Npgsql;

namespace Seatwise;

internal sealed class FinalSubmission { }

public static class Endpoints
{
    public static void MapSeatwise(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/login", (HttpContext ctx, SignInRequest body, Access access) => access.SignIn(ctx, body))
            .AllowAnonymous().RequireRateLimiting("login");
        app.MapGet("/api/me", (HttpContext ctx) => Results.Ok(new
        {
            account = ctx.User.Identity!.Name, contextId = ctx.User.FindFirst("context")!.Value
        })).RequireRateLimiting("general");
        app.MapPost("/api/logout", (HttpContext ctx, Access access) => access.SignOut(ctx)).RequireRateLimiting("general");

        app.MapGet("/health/live", () => Results.Ok()).AllowAnonymous();
        app.MapGet("/health/ready", async (NpgsqlDataSource db, CancellationToken cancellation) =>
        {
            await using var connection = await db.OpenConnectionAsync(cancellation);
            await connection.ExecuteScalarAsync<int>("SELECT 1 FROM sessions LIMIT 1");
            return Results.Ok();
        }).AllowAnonymous().RequireRateLimiting("general");

        static int Student(HttpRequest request) => Access.StudentId(request.HttpContext.User.Identity?.Name);

        var students = app.MapGroup("/api").RequireAuthorization("student").RequireRateLimiting("general");
        app.MapGet("/api/sessions", Queries.Sessions).AllowAnonymous().RequireRateLimiting("catalog");
        students.MapGet("/bookings", (HttpRequest req, NpgsqlDataSource db) => Queries.History(db, Student(req)));
        students.MapGet("/bookings/{id:guid}/question", (Guid id, HttpRequest req, NpgsqlDataSource db) =>
            Queries.Question(db, id, Student(req)));
        students.MapPost("/bookings/{id:guid}/draft", async (Guid id, DraftRequest body, HttpRequest req, ExamService service) =>
            Results.Ok(new { revision = await service.SaveDraft(id, Student(req), body, Security.RequestKey(req)) }));
        students.MapPost("/sessions/{sessionId:int}/hold", async (int sessionId, HttpRequest req, BookingService service) =>
        {
            var id = await service.Hold(sessionId, Student(req), Security.RequestKey(req));
            return Results.Json(new { id }, statusCode: 201);
        });
        students.MapPost("/bookings/{id:guid}/cancel", async (Guid id, HttpRequest req, BookingService service) =>
        {
            await service.Cancel(id, Student(req));
            return Results.NoContent();
        });
        students.MapPost("/bookings/{id:guid}/pay", async (Guid id, PaymentRequest body, HttpRequest req, BookingService service) =>
        {
            var outcome = await service.Pay(id, Student(req), body);
            if (outcome == "offline")
            {
                req.HttpContext.Response.Headers.RetryAfter = "3";
                return ApiErrors.Problem(503, "Payment provider unavailable. No charge. Retry before expiry.", "provider_offline");
            }
            return Results.Json(new { outcome }, statusCode: outcome == "pending" ? 202 : 200);
        });

        // Submissions have a separate concurrency and per-account budget.
        app.MapPost("/api/bookings/{id:guid}/submit", async (Guid id, SubmissionRequest body, HttpRequest req, ExamService service) =>
        {
            var receipt = await service.Submit(id, Student(req), body.Answer, Security.RequestKey(req));
            return Results.Json(new { receipt }, statusCode: 201);
        }).RequireAuthorization("student").RequireRateLimiting("answers").WithMetadata(new FinalSubmission());

        var staff = app.MapGroup("/api/staff").RequireAuthorization("staff").RequireRateLimiting("general");
        staff.MapGet("/sessions", Queries.SessionOptions);
        staff.MapGet("/sessions/{sessionId:int}/missing", Queries.Missing);
    }
}
