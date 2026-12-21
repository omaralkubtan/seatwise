using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Seatwise;

public record SignInRequest(string? Code);

// Local operator enrollment for three fictional accounts. No public registration or role input.
public sealed class Access(NpgsqlDataSource db)
{
    public const string Cookie = "seatwise.sid";
    public static int StudentId(string? account) => account switch
    {
        "alex" => 1,
        "jamie" => 2,
        _ => throw new RuleError("Student access required.", 403)
    };

    private static byte[] Digest(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    public async Task<string> Issue(string account)
    {
        if (account is not ("alex" or "jamie" or "staff")) throw new ArgumentException("Unknown account.");
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await using var connection = await db.OpenConnectionAsync();
        await connection.ExecuteAsync("""
            INSERT INTO login_codes(account,digest,expires_at) VALUES (@account,@hash,now()+interval '10 minutes')
            ON CONFLICT (account) DO UPDATE SET digest=excluded.digest,expires_at=excluded.expires_at
            """, new { account, hash = Digest(code) });
        return code;
    }

    public async Task<IResult> SignIn(HttpContext context, SignInRequest body)
    {
        if (body.Code is not { Length: 32 }) throw InvalidCode();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        var account = await connection.QuerySingleOrDefaultAsync<string>("""
            DELETE FROM login_codes WHERE digest=@hash AND expires_at>clock_timestamp() RETURNING account
            """, new { hash = Digest(body.Code) }) ?? throw InvalidCode();
        await Revoke(connection, context);
        var contextId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO web_sessions(account,digest,expires_at) VALUES (@account,@hash,now()+interval '4 hours')
            ON CONFLICT (account) DO UPDATE SET digest=excluded.digest,
                expires_at=excluded.expires_at,context_id=excluded.context_id
            RETURNING context_id
            """, new { account, hash = Digest(token) });
        await tx.CommitAsync();
        context.Response.Cookies.Append(Cookie, token, Options(context));
        return Results.Ok(new { account, contextId });
    }

    private static RuleError InvalidCode() => new("Invalid or expired code. Ask the operator for a new one.", 401);

    private static CookieOptions Options(HttpContext context) => new()
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps, Path = "/api"
    };

    private static async Task Revoke(NpgsqlConnection connection, HttpContext context)
    {
        if (context.Request.Cookies[Cookie] is { Length: 64 } token)
            await connection.ExecuteAsync("DELETE FROM web_sessions WHERE digest=@hash", new { hash = Digest(token) });
    }

    public async Task<IResult> SignOut(HttpContext context)
    {
        await using var connection = await db.OpenConnectionAsync();
        await Revoke(connection, context);
        context.Response.Cookies.Delete(Cookie, Options(context));
        return Results.NoContent();
    }

    public async Task<ClaimsPrincipal?> Resolve(string token)
    {
        await using var connection = await db.OpenConnectionAsync();
        var session = await connection.QuerySingleOrDefaultAsync<(string Account, Guid Context)>("""
            SELECT account,context_id FROM web_sessions WHERE digest=@hash AND expires_at>clock_timestamp()
            """, new { hash = Digest(token) });
        if (session.Account is not ("alex" or "jamie" or "staff")) return null;
        return new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.Name, session.Account),
            new Claim(ClaimTypes.Role, session.Account == "staff" ? "staff" : "student"),
            new Claim("context", session.Context.ToString())
        }, "Session"));
    }
}

public sealed class SessionHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, Access access) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() != null ||
            Request.Cookies[Access.Cookie] is not { Length: 64 } token)
            return AuthenticateResult.NoResult();
        var user = await access.Resolve(token);
        return user == null ? AuthenticateResult.Fail("Session expired.")
            : AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name));
    }
}
