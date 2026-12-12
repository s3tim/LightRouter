using System.Reflection;
using Microsoft.AspNetCore.Http;

namespace LightRouter.Api;

/// <summary>
/// Serves the single-page panel from embedded resources so the published EXE is truly one file.
/// </summary>
public static class EmbeddedAssets
{
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/index.html"] = "text/html; charset=utf-8",
        ["/app.js"] = "text/javascript; charset=utf-8",
        ["/styles.css"] = "text/css; charset=utf-8",
        ["/favicon.svg"] = "image/svg+xml"
    };

    public static async Task<bool> TryServeAsync(HttpContext ctx)
    {
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
            return false;

        var path = ctx.Request.Path.Value ?? "/";
        if (path == "/") path = "/index.html";
        if (!Types.TryGetValue(path, out var contentType)) return false;

        var assembly = typeof(EmbeddedAssets).Assembly;
        var name = "LightRouter.wwwroot." + path.TrimStart('/').Replace('/', '.');
        await using var stream = assembly.GetManifestResourceStream(name);
        if (stream is null) return false;

        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = contentType;
        ctx.Response.Headers.CacheControl = "no-cache";
        if (HttpMethods.IsHead(ctx.Request.Method)) return true;

        await stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
        return true;
    }

    public static IEnumerable<string> ResourceNames()
    {
        var assembly = typeof(EmbeddedAssets).Assembly;
        return assembly.GetManifestResourceNames();
    }
}
