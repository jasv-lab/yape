using System.Security.Cryptography;
using System.Text;

namespace Yape.Host.Hosting;

/// <summary>
/// Per-launch secret + expected Host. A localhost server that reads your photo folders is reachable by
/// any web page in any browser on this machine (CSRF-style fire-and-forget requests, DNS rebinding);
/// the token and the Host check close that.
/// </summary>
public sealed class LocalSecurity
{
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    public int Port { get; set; }

    public static bool IsLoopbackHost(HostString host, int port) =>
        host.Port == port && (host.Host == "127.0.0.1" || host.Host == "localhost");

    public bool IsValidToken(string? candidate) =>
        candidate is not null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), Encoding.UTF8.GetBytes(Token));
}

/// <summary>
/// The UI port: static files are public, /api and /ws need the per-launch token. (The MCP listener, on
/// its own port with its own token, comes with the Mcp module — as in yadbc, neither token opens the other.)
/// </summary>
public sealed class LocalSecurityMiddleware(RequestDelegate next, LocalSecurity security)
{
    public const string TokenHeader = "X-Yape-Token";

    public async Task InvokeAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path;

        if (!LocalSecurity.IsLoopbackHost(ctx.Request.Host, security.Port))
        {
            ctx.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            return;
        }

        // Static UI files are public (they're in the exe anyway); everything that touches data needs the token.
        // Browsers can't set headers on WebSocket upgrades or <img src>, so /ws and /img take it from the
        // query string.
        var queryToken = path.StartsWithSegments("/ws") || path.StartsWithSegments("/img");
        var needsToken = queryToken || path.StartsWithSegments("/api");
        if (needsToken)
        {
            var token = queryToken ? ctx.Request.Query["token"].ToString() : ctx.Request.Headers[TokenHeader].ToString();
            if (!security.IsValidToken(token))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }

        await next(ctx);
    }
}
