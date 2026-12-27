using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightRouter.Background;
using LightRouter.Configuration;
using LightRouter.Hosting;
using LightRouter.Models;
using LightRouter.Providers;
using LightRouter.Routing;
using LightRouter.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace LightRouter.Api;

public static class AdminEndpoints
{
    public static void MapAdminApi(this WebApplication app)
    {
        app.MapGet("/admin/config", GetConfig);
        app.MapPost("/admin/config", SaveConfigAsync);
        app.MapGet("/admin/stats", GetStats);
        app.MapGet("/admin/models", GetModels);
        app.MapPost("/admin/models/refresh", RefreshModelsAsync);
        app.MapPost("/admin/models/probe", ProbeModelAsync);
        app.MapPost("/admin/models/probe-all", ProbeAllModelsAsync);
        app.MapPost("/admin/mode", SetModeAsync);
        app.MapPost("/admin/profile/activate", ActivateProfileAsync);
        app.MapPost("/admin/rollback", Rollback);
        app.MapGet("/admin/export", Export);
        app.MapPost("/admin/import", ImportAsync);
        app.MapPost("/admin/tokens/rotate", RotateTokensAsync);
        app.MapGet("/admin/client-key", GetClientKey);
        app.MapGet("/admin/client-keys", ListClientKeys);
        app.MapPost("/admin/client-keys", CreateClientKeyAsync);
        app.MapPost("/admin/client-keys/add", AddClientKeyAsync);
        app.MapDelete("/admin/client-keys/{hash}", DeleteClientKey);
        app.MapGet("/admin/admin-password", GetAdminPassword);
        app.MapPost("/admin/connections/{id}/secret", SetSecretAsync);
        app.MapDelete("/admin/connections/{id}/secret", ClearSecret);
        app.MapPost("/admin/connections/{id}/test", TestConnectionAsync);
        app.MapPost("/admin/autostart", SetAutostartAsync);
        app.MapPost("/admin/pause", SetPauseAsync);
        app.MapPost("/admin/cooldowns/reset", ResetCooldowns);
        app.MapPost("/admin/shutdown", ShutdownAsync);
    }

    private static string Version =>
        typeof(AdminEndpoints).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private static IResult GetConfig(ConfigStore store, AppPaths paths, RouterState state)
    {
        var config = store.ExportRedacted();
        var secrets = config.Connections.ToDictionary(
            c => c.Id,
            c => store.Secrets.Has(c.SecretRef),
            StringComparer.OrdinalIgnoreCase);

        return Results.Json(new
        {
            config,
            meta = new
            {
                version = Version,
                dataDir = paths.DataDir,
                autostart = SafeAutostart(),
                paused = state.Paused,
                startedAt = DateTimeOffset.Now,
                listen = new
                {
                    host = config.Server.Host,
                    port = config.Server.Port,
                    allowLan = config.Server.AllowLan,
                    url = $"http://127.0.0.1:{config.Server.Port}"
                },
                secrets,
                tokensReady = !string.IsNullOrWhiteSpace(store.Current.Server.ClientKeySha256),
                network = new
                {
                    vpnAdapters = DetectVpnAdapters(),
                    proxyEnv = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HTTPS_PROXY"))
                               || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HTTP_PROXY"))
                               || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ALL_PROXY"))
                }
            }
        }, JsonDefaults.Api);
    }

    private static async Task<IResult> SaveConfigAsync(HttpContext ctx, ConfigStore store)
    {
        var (config, error) = await ReadConfigAsync(ctx, 8 * 1024 * 1024);
        if (error is not null) return error;
        var result = store.Apply(config!);
        if (!result.Ok)
            return Results.Json(new { ok = false, errors = result.Errors, warnings = result.Warnings },
                JsonDefaults.Api, statusCode: 400);
        return Results.Json(new { ok = true, warnings = result.Warnings, config = store.ExportRedacted() }, JsonDefaults.Api);
    }

    private static IResult GetStats(ConfigStore store, StatsService stats, RuntimeRegistry runtime, RouterState state)
    {
        var config = store.Current;
        var profile = config.FindProfile(config.ActiveProfile);
        var snapshot = stats.Snapshot();
        var connections = runtime.Snapshot();

        return Results.Json(new
        {
            stats = snapshot,
            connections,
            activeProfile = config.ActiveProfile,
            mode = config.Mode,
            effectiveMode = profile?.Mode ?? config.Mode,
            paused = state.Paused,
            budget = new
            {
                monthlyLimitUsd = config.Budget.MonthlyLimitUsd,
                enforce = config.Budget.Enforce,
                monthSpendUsd = stats.MonthSpend
            },
            profiles = config.Profiles.Select(p => new
            {
                id = p.Id,
                name = p.Name,
                monthSpendUsd = stats.ProfileMonthSpend(p.Id),
                monthlyBudgetUsd = p.MonthlyBudgetUsd,
                allowPaid = p.AllowPaid,
                mode = p.Mode
            }),
            connectionsCount = store.Current.Connections.Count
        }, JsonDefaults.Api);
    }

    private static IResult GetModels(ConfigStore store, ModelRegistry registry, RuntimeRegistry runtime)
    {
        var config = store.Current;
        var now = DateTimeOffset.UtcNow;
        var models = registry.All.Select(m =>
        {
            var cooling = runtime.IsCooling(m.ConnectionId, m.Key, out var remaining, out var reason);
            var mr = runtime.GetModel(m.Key);
            return new
            {
                id = m.PublicId,
                key = m.Key,
                connection = m.ConnectionId,
                provider = m.Provider,
                model = m.ModelId,
                free = m.Free switch { FreeStatus.Free => "free", FreeStatus.Paid => "paid", _ => "unknown" },
                costInputPerMillion = m.CostInputPerMillion,
                costOutputPerMillion = m.CostOutputPerMillion,
                contextWindow = m.ContextWindow,
                vision = m.SupportsVision,
                tools = m.SupportsTools,
                streaming = m.SupportsStreaming,
                jsonMode = m.SupportsJsonMode,
                priority = m.Priority,
                enabled = m.Enabled,
                tags = m.Tags,
                source = m.Source,
                cooldownSeconds = cooling ? (int)Math.Ceiling(remaining.TotalSeconds) : (int?)null,
                cooldownReason = cooling ? reason : null,
                successes = mr.Successes,
                failures = mr.Failures,
                avgLatencyMs = Math.Round(mr.AvgLatencyMs),
                lastUsed = mr.LastUsed
            };
        }).ToArray();

        var catalogs = registry.Catalogs.Select(kv => new
        {
            connection = kv.Key,
            supported = kv.Value.Supported,
            lastRefresh = kv.Value.LastRefresh,
            lastError = kv.Value.LastError,
            count = kv.Value.Models.Count
        }).ToArray();

        var overrides = config.ModelOverrides.Select(o => new
        {
            connection = o.Connection,
            model = o.Model,
            free = o.Free,
            costInputPerMillion = o.CostInputPerMillion,
            costOutputPerMillion = o.CostOutputPerMillion,
            contextWindow = o.ContextWindow,
            vision = o.Vision,
            tools = o.Tools,
            streaming = o.Streaming,
            jsonMode = o.JsonMode,
            priority = o.Priority,
            tags = o.Tags,
            enabled = o.Enabled
        }).ToArray();

        return Results.Json(new { models, catalogs, overrides, now }, JsonDefaults.Api);
    }

    private sealed record ProbeResult(
        string Key, bool Ok, int? Status, string? Error,
        string Code, string Label, string Tone, string Hint, long Ms);

    private static object ToJson(ProbeResult r) => new
    {
        key = r.Key, ok = r.Ok, status = r.Status, error = r.Error,
        code = r.Code, label = r.Label, tone = r.Tone, hint = r.Hint, ms = r.Ms
    };

    private static async Task<ProbeResult> ProbeOneAsync(ConfigStore store, ModelRegistry registry,
        IUpstreamTransport transport, string? key, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ProbeResult Fail(string code, string label, string tone, string hint, string error, int? status = null) =>
            new(key ?? "", false, status, error, code, label, tone, hint, sw.ElapsedMilliseconds);

        var model = registry.All.FirstOrDefault(m => m.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (model is null)
            return Fail("no_model", "Нет модели", "grey", "Модель не найдена в каталоге — обновите каталоги.", "Model not found.", 404);

        var conn = store.Current.Connections.FirstOrDefault(c =>
            string.Equals(c.Id, model.ConnectionId, StringComparison.OrdinalIgnoreCase));
        if (conn is null || !conn.Enabled)
            return Fail("disabled", "Выключено", "grey", "Это подключение выключено в списке подключений.", "Connection is disabled.", 409);
        if (conn.AuthType != "none" && !store.Secrets.Has(conn.SecretRef))
            return Fail("no_key", "Нет ключа", "red", "Вставьте API key этого подключения.", "No API key stored for this connection.", 400);

        var responsesWire = ResponsesWire.IsResponses(conn.WireApi);
        var anthropicWire = AnthropicWire.IsAnthropic(conn.WireApi);
        var payload = anthropicWire
            ? JsonSerializer.SerializeToUtf8Bytes(AnthropicWire.BuildProbeRequest(model.ModelId, conn.SystemPromptPrefix), JsonDefaults.Api)
            : responsesWire
                ? JsonSerializer.SerializeToUtf8Bytes(ResponsesWire.BuildProbeRequest(model.ModelId), JsonDefaults.Api)
                : JsonSerializer.SerializeToUtf8Bytes(new
                {
                    model = model.ModelId,
                    messages = new[] { new { role = "user", content = "ping" } },
                    max_tokens = 1,
                    stream = false
                }, JsonDefaults.Api);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            using var response = await transport.SendAsync(conn, HttpMethod.Post,
                ProviderUrls.ChatUrl(conn), payload, timeout.Token);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                if (responsesWire)
                {
                    var acc = new ResponsesWire.ResponsesResult();
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    await foreach (var evt in ResponsesWire.ReadEventsAsync(stream, 25, timeout.Token))
                    {
                        ResponsesWire.ApplyEvent(evt, acc);
                        if (acc.Completed || acc.Failed) break;
                    }
                    if (acc.Failed || !acc.Completed)
                        return Fail("invalid_response", "Некорректный ответ", "red",
                            "Провайдер не завершил поток Responses API.", acc.Error ?? "Stream ended before completion.", status);
                    var ok = OpenAiErrors.Ok();
                    return new ProbeResult(model.Key, true, status, null, ok.Code, ok.Label, ok.Tone, ok.Hint, sw.ElapsedMilliseconds);
                }

                if (anthropicWire)
                {
                    var raw = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                    var textBody = Encoding.UTF8.GetString(raw).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
                    var acc = new AnthropicWire.AnthropicResult();
                    if (textBody.StartsWith('{'))
                    {
                        JsonObject? root = null;
                        try { root = JsonNode.Parse(textBody) as JsonObject; }
                        catch (JsonException) { }
                        if (root is null)
                            return Fail("invalid_response", "Некорректный ответ", "red",
                                "Провайдер вернул некорректный JSON.", "Invalid Anthropic response.", status);
                        if ((root["type"]?.GetValue<string>() == "error") || root["error"] is not null)
                            return Fail("invalid_response", "Некорректный ответ", "red",
                                "Провайдер вернул ошибку Anthropic API.",
                                AnthropicWire.ExtractErrorFromEvent(root) ?? "Upstream error.", status);
                        AnthropicWire.ApplyMessage(root, acc);
                        acc.Completed = true;
                    }
                    else
                    {
                        using var ms = new MemoryStream(raw);
                        await foreach (var evt in AnthropicWire.ReadEventsAsync(ms, 25, timeout.Token))
                        {
                            AnthropicWire.ApplyEvent(evt, acc);
                            if (acc.Completed || acc.Failed) break;
                        }
                        if (acc.Failed || !acc.Completed)
                            return Fail("invalid_response", "Некорректный ответ", "red",
                                "Провайдер не завершил поток Anthropic Messages API.",
                                acc.Error ?? "Stream ended before completion.", status);
                    }
                    var okAnthropic = OpenAiErrors.Ok();
                    return new ProbeResult(model.Key, true, status, null, okAnthropic.Code, okAnthropic.Label, okAnthropic.Tone, okAnthropic.Hint, sw.ElapsedMilliseconds);
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                if (!ChatDispatcher.IsChatCompletion(bytes))
                    return Fail("invalid_response", "Некорректный ответ", "red",
                        "Провайдер не вернул ответ Chat Completions.", "Invalid chat completion response.", status);
                var okChat = OpenAiErrors.Ok();
                return new ProbeResult(model.Key, true, status, null, okChat.Code, okChat.Label, okChat.Tone, okChat.Hint, sw.ElapsedMilliseconds);
            }

            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            var message = OpenAiErrors.ExtractProviderMessage(text, status);
            var info = OpenAiErrors.Classify(status, message);
            return new ProbeResult(model.Key, false, status, OpenAiErrors.RouterText(info), info.Code, info.Label, info.Tone, info.Hint, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var info = OpenAiErrors.ClassifyException(new TimeoutException("timed out"));
            return new ProbeResult(model.Key, false, null, "Probe timed out.", info.Code, info.Label, info.Tone, info.Hint, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            var info = OpenAiErrors.ClassifyException(ex);
            return new ProbeResult(model.Key, false, null, OpenAiErrors.Sanitize(ex.Message), info.Code, info.Label, info.Tone, info.Hint, sw.ElapsedMilliseconds);
        }
    }

    private static async Task<IResult> ProbeModelAsync(HttpContext ctx, ConfigStore store, ModelRegistry registry,
        IUpstreamTransport transport)
    {
        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;
        var r = await ProbeOneAsync(store, registry, transport, GetString(body, "key"), ctx.RequestAborted);
        var http = r.Ok ? 200 : r.Code switch
        {
            "no_model" => 404,
            "disabled" => 409,
            "no_key" => 400,
            _ => 200
        };
        return Results.Json(ToJson(r), JsonDefaults.Api, statusCode: http);
    }

    private static async Task<IResult> ProbeAllModelsAsync(HttpContext ctx, ConfigStore store, ModelRegistry registry,
        IUpstreamTransport transport)
    {
        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;

        var requested = new List<string>();
        if (body?["keys"] is JsonArray arr)
            foreach (var item in arr)
                if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    requested.Add(s);

        var keys = requested.Count > 0
            ? requested
            : registry.All.Select(m => m.Key).ToList();

        var results = new ProbeResult[keys.Count];
        var index = -1;
        using var gate = new SemaphoreSlim(5);
        var workers = Enumerable.Range(0, Math.Min(5, Math.Max(1, keys.Count))).Select(async _ =>
        {
            while (true)
            {
                var i = Interlocked.Increment(ref index);
                if (i >= keys.Count) return;
                await gate.WaitAsync(ctx.RequestAborted);
                try { results[i] = await ProbeOneAsync(store, registry, transport, keys[i], ctx.RequestAborted); }
                finally { gate.Release(); }
            }
        });
        await Task.WhenAll(workers);

        return Results.Json(new
        {
            ok = results.All(r => r?.Ok == true),
            total = results.Length,
            okCount = results.Count(r => r?.Ok == true),
            results = results.Select(r => r is null
                ? ToJson(new ProbeResult("", false, null, "Probe was canceled.", "network", "Нет сети", "orange", "Проверка прервана.", 0))
                : ToJson(r)).ToArray()
        }, JsonDefaults.Api);
    }

    private static string[] DetectVpnAdapters()
    {
        var hints = new[] { "tun", "tap", "wintun", "wireguard", "openvpn", "vpn", "tailscale", "zerotier", "proton" };
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Tunnel
                            || hints.Any(h => (n.Name + " " + n.Description).ToLowerInvariant().Contains(h)))
                .Select(n => n.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    private static async Task<IResult> RefreshModelsAsync(HttpContext ctx, ModelRegistry registry)
    {
        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;
        var ids = new List<string>();
        if (body?["connection"] is JsonValue v && v.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
            ids.Add(id);

        var results = await registry.RefreshAsync(ids, ctx.RequestAborted);
        return Results.Json(new
        {
            ok = results.All(r => r.Ok),
            results = results.Select(r => new { connection = r.ConnectionId, ok = r.Ok, models = r.Models, error = r.Error })
        }, JsonDefaults.Api);
    }

    private static async Task<IResult> SetModeAsync(HttpContext ctx, ConfigStore store)
    {
        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;
        var mode = GetString(body, "mode")?.Trim().ToLowerInvariant();
        if (!Modes.IsValid(mode))
            return Results.Json(new { ok = false, error = $"Mode must be one of: {string.Join(", ", Modes.All)}" },
                JsonDefaults.Api, statusCode: 400);

        var clone = store.Current.Clone();
        clone.Mode = mode!;
        var result = store.Apply(clone);
        if (!result.Ok) return Results.Json(new { ok = false, errors = result.Errors }, JsonDefaults.Api, statusCode: 400);

        var profile = store.Current.FindProfile(store.Current.ActiveProfile);
        return Results.Json(new { ok = true, mode = store.Current.Mode, effectiveMode = profile?.Mode ?? store.Current.Mode, warnings = result.Warnings }, JsonDefaults.Api);
    }

    private static async Task<IResult> ActivateProfileAsync(HttpContext ctx, ConfigStore store, StatsService stats)
    {
        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;
        var id = GetString(body, "id")?.Trim();
        if (string.IsNullOrWhiteSpace(id))
            return Results.Json(new { ok = false, error = "Profile id is required." }, JsonDefaults.Api, statusCode: 400);
        if (store.Current.FindProfile(id) is null)
            return Results.Json(new { ok = false, error = $"Profile '{id}' does not exist." }, JsonDefaults.Api, statusCode: 404);

        var clone = store.Current.Clone();
        clone.ActiveProfile = id!;
        var result = store.Apply(clone);
        if (!result.Ok) return Results.Json(new { ok = false, errors = result.Errors }, JsonDefaults.Api, statusCode: 400);

        var profile = store.Current.FindProfile(id!)!;
        stats.AddEvent("info", "profile", $"Active profile switched to '{profile.Name}' (mode {profile.Mode ?? store.Current.Mode}).");
        return Results.Json(new { ok = true, activeProfile = store.Current.ActiveProfile, effectiveMode = profile.Mode ?? store.Current.Mode }, JsonDefaults.Api);
    }

    private static IResult Rollback(ConfigStore store, StatsService stats)
    {
        var result = store.Rollback();
        if (!result.Ok)
            return Results.Json(new { ok = false, errors = result.Errors }, JsonDefaults.Api, statusCode: 400);
        stats.AddEvent("info", "config", "Configuration rolled back to the previous version.");
        return Results.Json(new { ok = true, warnings = result.Warnings, config = store.ExportRedacted() }, JsonDefaults.Api);
    }

    private static IResult Export(ConfigStore store)
    {
        var json = JsonSerializer.Serialize(store.ExportRedacted(), JsonDefaults.Options);
        var bytes = Encoding.UTF8.GetBytes(json);
        return Results.File(bytes, "application/json", $"lightrouter-config-{DateTime.Now:yyyyMMdd-HHmm}.json");
    }

    private static async Task<IResult> ImportAsync(HttpContext ctx, ConfigStore store, StatsService stats)
    {
        var (config, error) = await ReadConfigAsync(ctx, 8 * 1024 * 1024);
        if (error is not null) return error;
        var result = store.Apply(config!);
        if (!result.Ok)
            return Results.Json(new { ok = false, errors = result.Errors, warnings = result.Warnings },
                JsonDefaults.Api, statusCode: 400);
        stats.AddEvent("info", "config", "Configuration imported.");
        return Results.Json(new { ok = true, warnings = result.Warnings, config = store.ExportRedacted() }, JsonDefaults.Api);
    }

    private static async Task<IResult> RotateTokensAsync(HttpContext ctx, ConfigStore store)
    {
        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;
        bool client = GetBool(body, "client") ?? true;
        bool admin = GetBool(body, "admin") ?? true;
        if (!client && !admin)
            return Results.Json(new { ok = false, error = "Nothing to rotate." }, JsonDefaults.Api, statusCode: 400);

        var (newClient, newAdminPassword) = store.RotateTokens(client, admin);
        return Results.Json(new
        {
            ok = true,
            clientKey = newClient,
            adminPassword = newAdminPassword,
            note = "Secrets are shown once. Update your clients now."
        }, JsonDefaults.Api);
    }

    private static IResult GetClientKey(ConfigStore store)
    {
        var key = store.GetClientKey();
        if (string.IsNullOrWhiteSpace(key))
            return Results.Json(new { ok = false, error = "Client key is not available in the vault. Rotate it." },
                JsonDefaults.Api, statusCode: 409);
        return Results.Json(new { ok = true, clientKey = key }, JsonDefaults.Api);
    }

    // --- LightRouter client API keys (panel: button "API") ---

    private static string Fingerprint(string hash) => hash.Length >= 12 ? hash[..12] : hash;

    private static string? SanitizeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var cleaned = new string(label.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return null;
        return cleaned.Length > 60 ? cleaned[..60] : cleaned;
    }

    private static List<ClientKeyRecord> CurrentClientKeys(ConfigStore store)
    {
        var server = store.Current.Server;
        var keys = (server.ClientKeys ?? new())
            .Where(k => !string.IsNullOrWhiteSpace(k.Hash)).ToList();
        if (!string.IsNullOrWhiteSpace(server.ClientKeySha256) &&
            keys.All(k => !string.Equals(k.Hash, server.ClientKeySha256, StringComparison.OrdinalIgnoreCase)))
        {
            keys.Insert(0, new ClientKeyRecord { Hash = server.ClientKeySha256, Label = "основной" });
        }
        return keys;
    }

    private static object KeyView(ConfigStore store, ClientKeyRecord k)
    {
        bool primary = !string.IsNullOrWhiteSpace(k.Hash) &&
                       string.Equals(k.Hash, store.Current.Server.ClientKeySha256, StringComparison.OrdinalIgnoreCase);
        return new
        {
            hash = k.Hash,
            fingerprint = Fingerprint(k.Hash),
            label = k.Label,
            createdAt = k.CreatedAt,
            primary,
            retrievable = primary && store.GetClientKey() is not null
        };
    }

    private static IResult ListClientKeys(ConfigStore store)
    {
        var keys = CurrentClientKeys(store).Select(k => KeyView(store, k)).ToArray();
        return Results.Json(new { ok = true, keys, count = keys.Length }, JsonDefaults.Api);
    }

    private static async Task<IResult> CreateClientKeyAsync(HttpContext ctx, ConfigStore store)
    {
        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;

        var label = SanitizeLabel(GetString(body, "label"));
        var plaintext = SecretStore.GenerateToken("lr-");
        var hash = SecretStore.HashToken(plaintext);

        var clone = store.Current.Clone();
        clone.Server.ClientKeys ??= new();
        clone.Server.ClientKeys.Add(new ClientKeyRecord
        {
            Hash = hash,
            Label = label,
            CreatedAt = DateTimeOffset.UtcNow.ToString("o")
        });
        var result = store.Apply(clone, preserveTokenHashes: false);
        if (!result.Ok)
            return Results.Json(new { ok = false, error = string.Join("; ", result.Errors) }, JsonDefaults.Api, statusCode: 400);

        return Results.Json(new
        {
            ok = true,
            key = plaintext,
            hash,
            fingerprint = Fingerprint(hash),
            note = "Ключ показан один раз — скопируйте его сейчас."
        }, JsonDefaults.Api);
    }

    private static async Task<IResult> AddClientKeyAsync(HttpContext ctx, ConfigStore store)
    {
        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;

        var key = GetString(body, "key")?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length < 8 || key.Length > 256 ||
            key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return Results.Json(new { ok = false, error = "Ключ должен быть от 8 до 256 символов и без пробелов." },
                JsonDefaults.Api, statusCode: 400);
        }

        var hash = SecretStore.HashToken(key);
        if (CurrentClientKeys(store).Any(k => string.Equals(k.Hash, hash, StringComparison.OrdinalIgnoreCase)))
            return Results.Json(new { ok = false, error = "Такой ключ уже есть." }, JsonDefaults.Api, statusCode: 409);

        var clone = store.Current.Clone();
        clone.Server.ClientKeys ??= new();
        clone.Server.ClientKeys.Add(new ClientKeyRecord
        {
            Hash = hash,
            Label = SanitizeLabel(GetString(body, "label")),
            CreatedAt = DateTimeOffset.UtcNow.ToString("o")
        });
        var result = store.Apply(clone, preserveTokenHashes: false);
        if (!result.Ok)
            return Results.Json(new { ok = false, error = string.Join("; ", result.Errors) }, JsonDefaults.Api, statusCode: 400);

        return Results.Json(new { ok = true, hash, fingerprint = Fingerprint(hash) }, JsonDefaults.Api);
    }

    private static IResult DeleteClientKey(string hash, ConfigStore store)
    {
        var keys = CurrentClientKeys(store);
        var record = keys.FirstOrDefault(k =>
                string.Equals(k.Hash, hash, StringComparison.OrdinalIgnoreCase) ||
                (hash.Length >= 8 && k.Hash.StartsWith(hash, StringComparison.OrdinalIgnoreCase)));
        if (record is null)
            return Results.Json(new { ok = false, error = "Ключ не найден." }, JsonDefaults.Api, statusCode: 404);
        if (string.Equals(record.Hash, store.Current.Server.ClientKeySha256, StringComparison.OrdinalIgnoreCase))
            return Results.Json(new { ok = false, error = "Основной ключ удалить нельзя — панель не должна потерять доступ. Остальные ключи удаляются свободно." },
                JsonDefaults.Api, statusCode: 409);
        if (keys.Count <= 1)
            return Results.Json(new { ok = false, error = "Нельзя удалить последний ключ." }, JsonDefaults.Api, statusCode: 409);

        var clone = store.Current.Clone();
        clone.Server.ClientKeys = CurrentClientKeys(store)
            .Where(k => !string.Equals(k.Hash, record.Hash, StringComparison.OrdinalIgnoreCase)).ToList();
        var result = store.Apply(clone, preserveTokenHashes: false);
        if (!result.Ok)
            return Results.Json(new { ok = false, error = string.Join("; ", result.Errors) }, JsonDefaults.Api, statusCode: 400);

        return Results.Json(new { ok = true }, JsonDefaults.Api);
    }

    private static IResult GetAdminPassword(ConfigStore store)
    {
        var password = store.GetAdminPassword();
        if (string.IsNullOrWhiteSpace(password))
            return Results.Json(new { ok = false, error = "Admin password is not available in the vault. Rotate it." },
                JsonDefaults.Api, statusCode: 409);
        return Results.Json(new { ok = true, adminPassword = password }, JsonDefaults.Api);
    }

    private static async Task<IResult> SetSecretAsync(string id, HttpContext ctx, ConfigStore store)
    {
        var conn = store.Current.Connections.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (conn is null) return Results.Json(new { ok = false, error = "Connection not found." }, JsonDefaults.Api, statusCode: 404);

        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;
        var apiKey = GetString(body, "apiKey");
        if (string.IsNullOrWhiteSpace(apiKey))
            return Results.Json(new { ok = false, error = "apiKey is required." }, JsonDefaults.Api, statusCode: 400);

        store.Secrets.Set(conn.SecretRef, apiKey.Trim());
        return Results.Json(new { ok = true, hasKey = true }, JsonDefaults.Api);
    }

    private static IResult ClearSecret(string id, ConfigStore store)
    {
        var conn = store.Current.Connections.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (conn is null) return Results.Json(new { ok = false, error = "Connection not found." }, JsonDefaults.Api, statusCode: 404);
        store.Secrets.Set(conn.SecretRef, null);
        return Results.Json(new { ok = true, hasKey = false }, JsonDefaults.Api);
    }

    private static async Task<IResult> TestConnectionAsync(string id, HttpContext ctx, ConfigStore store, ModelRegistry registry)
    {
        var conn = store.Current.Connections.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (conn is null) return Results.Json(new { ok = false, error = "Connection not found." }, JsonDefaults.Api, statusCode: 404);
        if (conn.AuthType != "none" && !store.Secrets.Has(conn.SecretRef))
            return Results.Json(new { ok = false, error = "No API key stored for this connection." }, JsonDefaults.Api, statusCode: 400);

        var results = await registry.RefreshAsync(new[] { id }, ctx.RequestAborted);
        var r = results.FirstOrDefault();
        return Results.Json(new
        {
            ok = r?.Ok == true,
            models = r?.Models ?? 0,
            error = r?.Error,
            note = r?.Ok == true ? "Catalog endpoint reachable." : "The provider catalog endpoint did not respond successfully. Chat may still work if the base URL is correct."
        }, JsonDefaults.Api);
    }

    private static async Task<IResult> SetAutostartAsync(StatsService stats, HttpContext ctx)
    {
        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;
        var enabled = GetBool(body, "enabled");
        if (enabled is null)
            return Results.Json(new { ok = false, error = "enabled (boolean) is required." }, JsonDefaults.Api, statusCode: 400);
        try
        {
            Autostart.Set(enabled.Value);
            stats.AddEvent("info", "autostart", enabled.Value ? "Autostart enabled." : "Autostart disabled.");
            return Results.Json(new { ok = true, enabled = Autostart.IsEnabled() }, JsonDefaults.Api);
        }
        catch (Exception ex)
        {
            return Results.Json(new { ok = false, error = ex.Message }, JsonDefaults.Api, statusCode: 500);
        }
    }

    private static async Task<IResult> SetPauseAsync(HttpContext ctx, RouterState state, StatsService stats)
    {
        var (body, error) = await ReadJsonAsync(ctx);
        if (error is not null) return error;
        var paused = GetBool(body, "paused");
        if (paused is null)
            return Results.Json(new { ok = false, error = "paused (boolean) is required." }, JsonDefaults.Api, statusCode: 400);
        state.SetPaused(paused.Value);
        stats.AddEvent("info", "server", paused.Value ? "API paused from admin panel." : "API resumed from admin panel.");
        return Results.Json(new { ok = true, paused = state.Paused }, JsonDefaults.Api);
    }

    private static IResult ResetCooldowns(RuntimeRegistry runtime, StatsService stats)
    {
        runtime.ResetCooldowns();
        stats.AddEvent("info", "cooldowns", "All cooldowns were cleared.");
        return Results.Json(new { ok = true }, JsonDefaults.Api);
    }

    /// <summary>Full shutdown from the web panel ("⏻ Выключить"). The actual stop is
    /// deferred briefly so this response reaches the browser before the server goes down:
    /// IHostApplicationLifetime stops console/headless mode, RouterState exits tray mode.</summary>
    private static IResult ShutdownAsync(RouterState state, IHostApplicationLifetime lifetime, StatsService stats)
    {
        stats.AddEvent("warn", "server", "LightRouter shutdown requested from the web panel.");
        _ = Task.Run(async () =>
        {
            await Task.Delay(300).ConfigureAwait(false);
            try { state.RequestShutdown(); } catch { }
            try { lifetime.StopApplication(); } catch { }
        });
        return Results.Json(new { ok = true, shuttingDown = true }, JsonDefaults.Api);
    }

    private static async Task<(RouterConfig? Config, IResult? Error)> ReadConfigAsync(HttpContext ctx, long max)
    {
        var read = await RequestReader.ReadAsync(ctx.Request, max, ctx.RequestAborted);
        if (!read.Ok)
            return (null, Results.Json(new { ok = false, error = read.Error }, JsonDefaults.Api, statusCode: read.Status));
        try
        {
            var config = JsonSerializer.Deserialize<RouterConfig>(read.Body!, JsonDefaults.Options);
            if (config is null)
                return (null, Results.Json(new { ok = false, error = "Configuration body is empty." }, JsonDefaults.Api, statusCode: 400));
            return (config, null);
        }
        catch (JsonException ex)
        {
            return (null, Results.Json(new { ok = false, error = "Invalid JSON: " + ex.Message }, JsonDefaults.Api, statusCode: 400));
        }
    }

    private static async Task<(JsonObject? Body, IResult? Error)> ReadJsonAsync(HttpContext ctx)
    {
        var read = await RequestReader.ReadAsync(ctx.Request, 1024 * 1024, ctx.RequestAborted);
        if (!read.Ok)
            return (null, Results.Json(new { ok = false, error = read.Error }, JsonDefaults.Api, statusCode: read.Status));
        if (read.Body is null || read.Body.Length == 0) return (new JsonObject(), null);
        try
        {
            return (JsonNode.Parse(read.Body) as JsonObject ?? new JsonObject(), null);
        }
        catch (JsonException)
        {
            return (null, Results.Json(new { ok = false, error = "Invalid JSON body." }, JsonDefaults.Api, statusCode: 400));
        }
    }

    private static string? GetString(JsonObject? body, string name)
    {
        if (body?[name] is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return null;
    }

    private static bool? GetBool(JsonObject? body, string name)
    {
        if (body?[name] is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        return null;
    }

    private static bool SafeAutostart()
    {
        try { return Autostart.IsEnabled(); }
        catch { return false; }
    }
}
