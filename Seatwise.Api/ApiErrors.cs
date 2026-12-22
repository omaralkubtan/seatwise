namespace Seatwise;

public static class ApiErrors
{
    public static IResult Problem(int status, string message, string? code) =>
        Results.Problem(statusCode: status, detail: message,
            extensions: code == null ? null : new Dictionary<string, object?> { ["code"] = code });

    public static void Describe(ProblemDetailsContext context)
    {
        var problem = context.ProblemDetails;
        problem.Extensions.TryAdd("code", problem.Status switch
        {
            401 => "authentication_required",
            403 => "forbidden",
            404 => "not_found",
            409 => "state_conflict",
            429 => "rate_limited",
            503 => "service_busy",
            >= 500 => "internal_error",
            _ => "invalid_request"
        });
        problem.Extensions.TryAdd("traceId", context.HttpContext.TraceIdentifier);
    }
}
