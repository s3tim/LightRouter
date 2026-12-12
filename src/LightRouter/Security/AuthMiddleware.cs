using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using LightRouter.Api;
using LightRouter.Configuration;
using Microsoft.AspNetCore.Http;

namespace LightRouter.Security;

public sealed class RouterState
{
    private volatile bool _paused;
    public bool Paused => _paused;
    public void SetPaused(bool paused) => _paused = paused;

    private int _shutdownRequested;
    /// <summary>True once a shutdown was requested (web panel button).</summary>
    public bool IsShutdownRequested => Volatile.Read(ref _shutdownRequested) != 0;
    /// <summary>Raised once when shutdown is requested. Tray mode exits the WinForms loop from it.</summary>
    public event Action? ShutdownRequested;

    /// <summary>Requests a one-time full shutdown. Returns false if already requested.</summary>
    public bool RequestShutdown()
    {
        if (Interlocked.Exchange(ref _shutdownRequested, 1) != 0) return false;
        ShutdownRequested?.Invoke();
        return true;
    }
}

/// <summary>
/// Local-only gate. Loopback by default, client key for /v1, admin password for /admin,
/// no access to any data without one of the two.
/// </summary>
public sealed class AuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ConfigStore _store;
    private readonly RouterState _state;

    private static readonly HashSet<string> PublicAssets = new(StringComparer.OrdinalIgnoreCase)
    {
        "/", "/index.html", "/app.js", "/styles.css", "/favicon.svg"
    };

    public AuthMiddleware(RequestDelegate next, ConfigStore store, RouterState state)
    {
        _next = next;
        _store = store;
        _state = state;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var config = _store.Current;
        var remote = ctx.Connection.RemoteIpAddress;
        bool loopback = remote is not null && IPAddress.IsLoopback(remote);
        if (!config.Server.AllowLan && !loopback)
        {
            await Reject(ctx, 403, "Access is limited to this machine. Enable AllowLan in Server settings to allow LAN clients.");
            return;
        }

        var path = ctx.Request.Path.Value ?? "/";
        if (PublicAssets.Contains(path) || path.Equals("/health", StringComparison.OrdinalIgnoreCase))
        {
            await _next(ctx);
            return;
        }

        if (path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase))
        {
            if (config.Server.RequireAdminPassword && !VerifyAdmin(ctx, config))
            {
                await Reject(ctx, 401, "Admin password is required.");
                return;
            }
        }
        else if (path.StartsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            if (config.Server.RequireClientKey && !VerifyClient(ctx, config))
            {
                await Reject(ctx, 401, "Invalid or missing client API key. Use 'Authorization: Bearer <client key>'.");
                return;
            }
            if (_state.Paused)
            {
                await Reject(ctx, 503, "The router API is paused from the tray menu.");
                return;
            }
        }
        else
        {
            await Reject(ctx, 404, "Not found.");
            return;
        }

        await _next(ctx);
    }

    private static bool VerifyClient(HttpContext ctx, RouterConfig config)
    {
        var token = ExtractBearer(ctx.Request.Headers.Authorization) ?? ctx.Request.Headers["x-api-key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token)) return false;
        var server = config.Server;
        if (SecretStore.VerifyHash(token, server.ClientKeySha256)) return true;
        // Any additional LightRouter API key created in the panel is accepted too.
        return server.ClientKeys is not null &&
               server.ClientKeys.Any(k => SecretStore.VerifyHash(token, k.Hash));
    }

    private static bool VerifyAdmin(HttpContext ctx, RouterConfig config)
    {
        var password = ctx.Request.Headers["x-admin-password"].FirstOrDefault()
                    ?? ExtractBearer(ctx.Request.Headers.Authorization);
        return SecretStore.VerifyHash(password, config.Server.AdminPasswordHash);
    }

    private static string? ExtractBearer(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header.Substring(7).Trim()
            : null;
    }

    private static Task Reject(HttpContext ctx, int status, string message)
    {
        return OpenAiErrors.WriteAsync(ctx, status, message, OpenAiErrors.TypeForStatus(status),
            status == 401 ? "invalid_api_key" : status == 403 ? "forbidden" : "unavailable");
    }
}

public static class SecurityHeaders
{
    public static void Apply(HttpContext ctx)
    {
        var headers = ctx.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        var path = ctx.Request.Path.Value ?? "";
        if (!path.StartsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'";
        }
    }
}
