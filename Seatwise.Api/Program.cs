using Dapper;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;
using Seatwise;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 32 * 1024);
builder.Services.AddSingleton(provider =>
{
    var config = provider.GetRequiredService<IConfiguration>();
    var connection = config.GetConnectionString("Seatwise")
        ?? throw new InvalidOperationException("Set ConnectionStrings__Seatwise or use docker compose up --build.");
    var settings = new NpgsqlConnectionStringBuilder(connection)
    {
        MaxPoolSize = 40, Timeout = 5, CommandTimeout = 8
    };
    return NpgsqlDataSource.Create(settings.ConnectionString);
});

// Leave space in the pool for answers and settlement even during a registration surge.
builder.Services.AddRateLimiter(options =>
{
    options.AddConcurrencyLimiter("catalog", limit =>
    {
        limit.PermitLimit = 12;
        limit.QueueLimit = 64;
        limit.QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst;
    });
    options.AddConcurrencyLimiter("general", limit => limit.PermitLimit = 12);
    options.AddConcurrencyLimiter("answers", limit => limit.PermitLimit = 12);
    options.OnRejected = async (rejection, _) =>
    {
        var context = rejection.HttpContext;
        context.Response.Headers.RetryAfter = "2";
        await Results.Problem(statusCode: 429, detail: "Busy right now. Retry in a few seconds.").ExecuteAsync(context);
    };
});

builder.Services.AddSingleton<BookingService>();
builder.Services.AddHostedService<PaymentWorker>();
builder.Services.AddProblemDetails();
var app = builder.Build();
await Queries.Initialize(app.Services.GetRequiredService<NpgsqlDataSource>());

app.UseExceptionHandler();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Server-Time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
    try { await next(); }
    catch (RuleError error)
    {
        await Results.Problem(detail: error.Message, statusCode: error.Status).ExecuteAsync(context);
    }
    catch (NpgsqlException error) when (error.IsTransient || error.SqlState == PostgresErrorCodes.LockNotAvailable)
    {
        app.Logger.LogWarning(error, "Database temporarily unavailable");
        context.Response.Headers.RetryAfter = "3";
        await Results.Problem(statusCode: 503, detail: "Service busy. Check your booking before retrying.").ExecuteAsync(context);
    }
});

// Local demo identities only. Never accept a student ID in a booking command.
static int Student(HttpRequest request) => request.Headers["X-Demo-User"].ToString() switch
{
    "alex" => 1,
    "jamie" => 2,
    _ => throw new RuleError("Choose a student profile.", 403)
};

var api = app.MapGroup("/api").RequireRateLimiting("general");
app.MapGet("/api/sessions", Queries.Sessions).RequireRateLimiting("catalog");
api.MapGet("/bookings", (HttpRequest req, NpgsqlDataSource db) => Queries.History(db, Student(req)));
api.MapPost("/sessions/{sessionId:int}/hold", async (int sessionId, HttpRequest req, BookingService service) =>
{
    var id = await service.Hold(sessionId, Student(req));
    return Results.Json(new { id }, statusCode: 201);
});
api.MapPost("/bookings/{id:guid}/cancel", async (Guid id, HttpRequest req, BookingService service) =>
{
    await service.Cancel(id, Student(req));
    return Results.NoContent();
});
api.MapPost("/bookings/{id:guid}/pay", async (Guid id, PaymentRequest body, HttpRequest req, BookingService service) =>
{
    var outcome = await service.Pay(id, Student(req), body);
    return Results.Json(new { outcome }, statusCode: outcome == "pending" ? 202 : 200);
});
app.MapPost("/api/bookings/{id:guid}/submit", async (Guid id, SubmissionRequest body, HttpRequest req, BookingService service) =>
{
    var receipt = await service.Submit(id, Student(req), body.Answer);
    return Results.Json(new { receipt }, statusCode: 201);
}).RequireRateLimiting("answers");
var staff = api.MapGroup("/staff");
staff.AddEndpointFilter(async (context, next) =>
    context.HttpContext.Request.Headers["X-Demo-User"] == "staff"
        ? await next(context) : Results.Problem(statusCode: 403, detail: "Staff access required."));
staff.MapGet("/sessions", Queries.SessionOptions);
staff.MapGet("/sessions/{sessionId:int}/missing", Queries.Missing);
app.Run();

public partial class Program { }
