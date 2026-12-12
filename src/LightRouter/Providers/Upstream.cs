using LightRouter.Configuration;

namespace LightRouter.Providers;

/// <summary>
/// Transport abstraction for upstream calls. The production implementation adds the
/// configured auth and headers; tests inject a fake to simulate provider behaviour.
/// </summary>
public interface IUpstreamTransport
{
    Task<HttpResponseMessage> SendAsync(ConnectionConfig connection, HttpMethod method, string url, byte[]? body, CancellationToken ct);
}

public static class ProviderUrls
{
    public static string Build(ConnectionConfig connection, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return connection.BaseUrl;
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return path;
        return connection.BaseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
    }

    public static string ChatUrl(ConnectionConfig c) => Build(c, c.ChatPath);
    public static string ModelsUrl(ConnectionConfig c) => Build(c, c.ModelsPath);
}

public sealed class HttpUpstreamTransport : IUpstreamTransport
{
    private readonly HttpClient _http;
    private readonly SecretStore _secrets;

    public HttpUpstreamTransport(SecretStore secrets, TimeSpan? connectTimeout = null)
    {
        _secrets = secrets;
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 32,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(20),
            EnableMultipleHttp2Connections = false
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LightRouter/1.0");
    }

    public async Task<HttpResponseMessage> SendAsync(ConnectionConfig connection, HttpMethod method, string url,
        byte[]? body, CancellationToken ct)
    {
        var key = _secrets.Get(connection.SecretRef);
        var finalUrl = url;

        if (connection.AuthType == "query" && !string.IsNullOrEmpty(key))
        {
            var name = string.IsNullOrWhiteSpace(connection.AuthQueryName) ? "key" : connection.AuthQueryName!;
            finalUrl += (finalUrl.Contains('?') ? "&" : "?") + Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(key);
        }

        using var request = new HttpRequestMessage(method, finalUrl);
        if (body is not null)
            request.Content = new ByteArrayContent(body);

        if (!string.IsNullOrEmpty(key))
        {
            switch (connection.AuthType)
            {
                case "bearer":
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
                    break;
                case "header":
                    var header = string.IsNullOrWhiteSpace(connection.AuthHeaderName) ? "x-api-key" : connection.AuthHeaderName!;
                    request.Headers.TryAddWithoutValidation(header, key);
                    break;
            }
        }

        foreach (var (name, value) in connection.Headers)
            request.Headers.TryAddWithoutValidation(name, value);

        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }
}
