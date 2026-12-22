using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;
using Seatwise;

var builder = WebApplication.CreateBuilder(args);
if (args.FirstOrDefault() is "issue" or "simulate")
{
    await using var operatorDb = NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Seatwise")
        ?? throw new InvalidOperationException("Set ConnectionStrings__Seatwise."));
    await Operator.Run(args, operatorDb);
    return;
}

builder.Services.AddSingleton<Access>();
// No file-backed keys are required: our opaque sessions are stored in PostgreSQL.
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddAuthentication("Session").AddScheme<AuthenticationSchemeOptions, SessionHandler>("Session", null);
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    options.AddPolicy("student", policy => policy.RequireRole("student"));
    options.AddPolicy("staff", policy => policy.RequireRole("staff"));
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    options.SerializerOptions.AllowDuplicateProperties = false;
    options.SerializerOptions.MaxDepth = 8;
});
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
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 12, Window = TimeSpan.FromMinutes(1)
        }));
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
        context.Response.Headers.RetryAfter = rejection.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry)
            ? Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)).ToString() : "2";
        await Results.Problem(statusCode: 429, detail: "Busy right now. Retry in a few seconds.").ExecuteAsync(context);
    };
});

builder.Services.AddSingleton<BookingService>();
builder.Services.AddSingleton<ExamService>();
builder.Services.AddSingleton<PaymentSettlement>();
builder.Services.AddSingleton<Security>();
builder.Services.AddHostedService<PaymentWorker>();
builder.Services.AddHostedService<DraftCleanupWorker>();
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = ApiErrors.Describe);
var app = builder.Build();
await Queries.Initialize(app.Services.GetRequiredService<NpgsqlDataSource>());

app.UseExceptionHandler(error => error.Run(context =>
    Results.Problem(statusCode: 500, detail: "Request failed. Check your booking before retrying.").ExecuteAsync(context)));
app.Use(Security.Headers);
app.UseStatusCodePages();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Server-Time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
    try { await next(); }
    catch (BadHttpRequestException error)
    {
        await Results.Problem(detail: "Invalid request.", statusCode: error.StatusCode).ExecuteAsync(context);
    }
    catch (RuleError error)
    {
        if (error.Status == 503) context.Response.Headers.RetryAfter = "3";
        await ApiErrors.Problem(error.Status, error.Message, error.Code).ExecuteAsync(context);
    }
    catch (NpgsqlException error) when (error.IsTransient || error.SqlState == PostgresErrorCodes.LockNotAvailable ||
                                        error.InnerException is TimeoutException)
    {
        app.Logger.LogWarning("Database temporarily unavailable ({Code})", error.SqlState);
        context.Response.Headers.RetryAfter = "3";
        await ApiErrors.Problem(503, "Service busy. Check your booking before retrying.", "database_busy").ExecuteAsync(context);
    }
});

app.UseAuthentication();
app.UseAuthorization();
var security = app.Services.GetRequiredService<Security>();
app.Use(security.ValidateRequest);

app.MapSeatwise();
app.Run();

public partial class Program { }
