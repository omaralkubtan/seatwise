using System.Threading.RateLimiting;

namespace Seatwise;

public sealed class Security : IDisposable
{
    // One small bucket per verified demo account. Reserve independent submission capacity.
    private readonly PartitionedRateLimiter<HttpContext> Writes =
        PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        {
            var answer = ctx.GetEndpoint()?.Metadata.GetMetadata<FinalSubmission>() != null;
            return RateLimitPartition.GetFixedWindowLimiter($"{ctx.User.Identity?.Name}:{answer}",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = answer ? 12 : 30, Window = TimeSpan.FromMinutes(1) });
        });

    public void Dispose() => Writes.Dispose();

    public static async Task Headers(HttpContext ctx, RequestDelegate next)
    {
        var headers = ctx.Response.Headers;
        headers.CacheControl = "no-store";
        headers.ContentSecurityPolicy = "default-src 'self'; base-uri 'none'; frame-ancestors 'none'; " +
            "object-src 'none'; form-action 'self'; script-src 'self'; style-src 'self'; connect-src 'self'";
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        await next(ctx);
    }

    public static Guid? RequestKey(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Idempotency-Key", out var value)) return null;
        return Guid.TryParseExact(value.ToString(), "D", out var key) && key != Guid.Empty
            ? key : throw new RuleError("Invalid request key.", 400);
    }

    public async Task ValidateRequest(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (!HttpMethods.IsPost(request.Method))
        {
            await next(context);
            return;
        }

        // Same-origin browser API. Custom headers cannot be added by a cross-origin HTML form.
        var expected = context.User.FindFirst("context")?.Value ?? "sign-in";
        var origin = request.Headers.Origin.ToString();
        if (request.Headers["X-Seatwise"] != expected ||
            (origin.Length > 0 && !string.Equals(origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase)) ||
            (request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site != "same-origin"))
            throw new RuleError("Session changed. Refresh and try again.", 403);

        if (context.User.Identity?.IsAuthenticated == true && !request.Path.StartsWithSegments("/api/logout"))
        {
            using var lease = Writes.AttemptAcquire(context);
            if (!lease.IsAcquired)
            {
                context.Response.Headers.RetryAfter = "60";
                throw new RuleError("Too many requests. Wait a minute and try again.", 429);
            }
        }
        await next(context);
    }
}
