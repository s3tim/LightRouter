using System.Net;
using LightRouter.Api;
using LightRouter.Background;
using LightRouter.Configuration;
using LightRouter.Models;
using LightRouter.Providers;
using LightRouter.Routing;
using LightRouter.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightRouter.Hosting;

public sealed class RuntimeOptions
{
    public string[] Args { get; set; } = Array.Empty<string>();
    public bool ConsoleMode { get; set; }
    public bool TrayMode { get; set; } = true;
    public bool Autostart { get; set; }
    public string? DataDir { get; set; }
    public string? ListenUrl { get; set; }
    public IUpstreamTransport? Transport { get; set; }
    public bool RefreshCatalogOnStartup { get; set; } = true;
    public bool EnableBackgroundServices { get; set; } = true;
    public TimeProvider Time { get; set; } = TimeProvider.System;
}

public sealed class RouterApplication
{
    public required WebApplication App { get; init; }
    public required AppPaths Paths { get; init; }
    public required ConfigStore Store { get; init; }
    public required SecretStore Secrets { get; init; }
    public required ModelRegistry Registry { get; init; }
    public required RuntimeRegistry Runtime { get; init; }
    public required StatsService Stats { get; init; }
    public required FirstRunCredentials FirstRun { get; init; }
    public required RuntimeOptions Options { get; init; }

    public string ListenUrl { get; set; } = "";
    public bool IsRunning { get; private set; }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await App.StartAsync(ct).ConfigureAwait(false);
        IsRunning = true;
        ListenUrl = ResolveListenUrl() ?? ListenUrl;
    }

    public async Task StopAsync()
    {
        if (!IsRunning) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await App.StopAsync(cts.Token).ConfigureAwait(false);
        }
        catch { /* best effort */ }
        IsRunning = false;
    }

    private string? ResolveListenUrl()
    {
        try
        {
            var addresses = App.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses;
            var address = addresses?.FirstOrDefault();
            if (address is null) return null;
            return address.Replace("http://[::]", "http://127.0.0.1")
                          .Replace("http://0.0.0.0", "http://127.0.0.1")
                          .Replace("http://*", "http://127.0.0.1")
                          .TrimEnd('/');
        }
        catch
        {
            return null;
        }
    }
}

public static class LightRouterHost
{
    public static RouterApplication Build(RuntimeOptions options)
    {
        var paths = AppPaths.Resolve(options.DataDir);
        var bootstrapLoggerFactory = LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Information);
            b.AddProvider(new Logging.FileLoggerProvider(paths.LogPath, paths.LogPathOld));
            if (options.ConsoleMode)
                b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
        });

        var secrets = new SecretStore(paths, bootstrapLoggerFactory.CreateLogger<SecretStore>());
        var store = new ConfigStore(paths, secrets, bootstrapLoggerFactory.CreateLogger<ConfigStore>());
        var firstRun = store.Initialize();
        var config = store.Current;

        var listenUrl = options.ListenUrl ?? BuildListenUrl(config.Server);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = options.Args,
            ApplicationName = "LightRouter",
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });

        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddProvider(new Logging.FileLoggerProvider(paths.LogPath, paths.LogPathOld));
        if (options.ConsoleMode)
            builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });

        builder.WebHost.UseUrls(listenUrl);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 64L * 1024 * 1024;
            k.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
            k.Limits.MaxRequestLineSize = 8 * 1024;
            k.Limits.MaxConcurrentConnections = 256;
            k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
        });

        builder.Services.Configure<HostOptions>(o =>
            o.ShutdownTimeout = TimeSpan.FromSeconds(config.Server.ShutdownTimeoutSeconds));

        var transport = options.Transport ??
                        new HttpUpstreamTransport(secrets, TimeSpan.FromSeconds(config.Routing.ConnectTimeoutSeconds));

        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(secrets);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(options.Time);
        builder.Services.AddSingleton(transport);
        builder.Services.AddSingleton<RouterState>();
        builder.Services.AddSingleton(new RequestGate(config.Server.MaxConcurrentRequests));
        builder.Services.AddSingleton<StatsService>();
        builder.Services.AddSingleton<ModelRegistry>();
        builder.Services.AddSingleton<RuntimeRegistry>();
        builder.Services.AddSingleton<CostFirewall>();
        builder.Services.AddSingleton<RoutingEngine>();
        builder.Services.AddSingleton<ChatDispatcher>();

        if (options.EnableBackgroundServices)
        {
            builder.Services.AddHostedService<ConfigWatcher>();
            builder.Services.AddHostedService<StatsPersistenceService>();
            builder.Services.AddHostedService(sp => new CatalogRefreshService(
                sp.GetRequiredService<ConfigStore>(),
                sp.GetRequiredService<ModelRegistry>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<CatalogRefreshService>>(),
                options.RefreshCatalogOnStartup));
        }

        var app = builder.Build();

        var registry = app.Services.GetRequiredService<ModelRegistry>();
        registry.Initialize();

        var runtime = app.Services.GetRequiredService<RuntimeRegistry>();
        runtime.Sync(store.Current);
        var stats = app.Services.GetRequiredService<StatsService>();
        store.Changed += cfg => runtime.Sync(cfg);
        store.ReloadFailed += message =>
        {
            if (!string.IsNullOrWhiteSpace(message))
                stats.AddEvent("error", "config", "Hot reload rejected: " + message);
        };

        app.Use(async (ctx, next) =>
        {
            SecurityHeaders.Apply(ctx);
            try
            {
                await next();
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
            }
            catch (BadHttpRequestException ex)
            {
                if (!ctx.Response.HasStarted)
                    await OpenAiErrors.WriteAsync(ctx, ex.StatusCode, "Malformed HTTP request.",
                        OpenAiErrors.TypeForStatus(ex.StatusCode), "bad_request");
            }
            catch (Exception ex)
            {
                stats.AddEvent("error", "unhandled", ex.GetType().Name + ": " + ex.Message);
                if (!ctx.Response.HasStarted)
                    await OpenAiErrors.WriteAsync(ctx, 500, "Internal router error.", "server_error", "internal_error");
            }
        });

        app.UseMiddleware<AuthMiddleware>();

        app.Use(async (ctx, next) =>
        {
            if (await EmbeddedAssets.TryServeAsync(ctx)) return;
            await next();
        });

        app.MapChatApi();
        app.MapAdminApi();
        app.MapGet("/health", (ConfigStore s, StatsService st) =>
        {
            var cfg = s.Current;
            var profile = cfg.FindProfile(cfg.ActiveProfile);
            return Results.Json(new
            {
                status = "ok",
                service = "lightrouter",
                version = typeof(LightRouterHost).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
                uptimeSeconds = st.Snapshot().UptimeSeconds,
                mode = profile?.Mode ?? cfg.Mode,
                profile = cfg.ActiveProfile
            }, JsonDefaults.Api);
        });

        app.MapFallback(async ctx =>
        {
            await OpenAiErrors.WriteAsync(ctx, 404, "Not found.", "invalid_request_error", "not_found");
        });

        return new RouterApplication
        {
            App = app,
            Paths = paths,
            Store = store,
            Secrets = secrets,
            Registry = registry,
            Runtime = runtime,
            Stats = stats,
            FirstRun = firstRun,
            Options = options,
            ListenUrl = listenUrl.Replace("http://0.0.0.0", "http://127.0.0.1").Replace("//[::]", "//127.0.0.1")
        };
    }

    public static string BuildListenUrl(ServerConfig server)
    {
        var host = server.Host;
        if (server.AllowLan && (host is "127.0.0.1" or "localhost" || string.IsNullOrWhiteSpace(host)))
            host = "0.0.0.0";
        if (host is "localhost") host = "127.0.0.1";
        if (!IPAddress.TryParse(host, out var ip)) ip = IPAddress.Loopback;
        var port = server.Port is >= 1 and <= 65535 ? server.Port : 18787;
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"http://[{ip}]:{port}"
            : $"http://{ip}:{port}";
    }
}
