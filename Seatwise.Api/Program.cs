using Dapper;
using Npgsql;
using Seatwise;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(provider => NpgsqlDataSource.Create(
    provider.GetRequiredService<IConfiguration>().GetConnectionString("Seatwise")
    ?? throw new InvalidOperationException("Set ConnectionStrings__Seatwise or use docker compose up --build.")));

builder.Services.AddSingleton<BookingService>();
builder.Services.AddHostedService<PaymentWorker>();
builder.Services.AddProblemDetails();
var app = builder.Build();
await Queries.Initialize(app.Services.GetRequiredService<NpgsqlDataSource>());

app.UseExceptionHandler();
app.UseDefaultFiles();
app.UseStaticFiles();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Server-Time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
    try { await next(); }
    catch (RuleError error)
    {
        await Results.Problem(detail: error.Message, statusCode: error.Status).ExecuteAsync(context);
    }
});

// Local demo identities only. Never accept a student ID in a booking command.
static int Student(HttpRequest request) => request.Headers["X-Demo-User"].ToString() switch
{
    "alex" => 1,
    "jamie" => 2,
    _ => throw new RuleError("Choose a student profile.", 403)
};

var api = app.MapGroup("/api");
api.MapGet("/sessions", Queries.Sessions);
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
api.MapPost("/bookings/{id:guid}/submit", async (Guid id, SubmissionRequest body, HttpRequest req, BookingService service) =>
{
    var receipt = await service.Submit(id, Student(req), body.Answer);
    return Results.Json(new { receipt }, statusCode: 201);
});
var staff = api.MapGroup("/staff");
staff.AddEndpointFilter(async (context, next) =>
    context.HttpContext.Request.Headers["X-Demo-User"] == "staff"
        ? await next(context) : Results.Problem(statusCode: 403, detail: "Staff access required."));
staff.MapGet("/sessions", Queries.SessionOptions);
staff.MapGet("/sessions/{sessionId:int}/missing", Queries.Missing);
app.Run();

public partial class Program { }
