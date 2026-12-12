using System.Text.Json;
using System.Text.Json.Nodes;
using LightRouter.Background;
using LightRouter.Configuration;
using LightRouter.Models;
using LightRouter.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LightRouter.Api;

public static class ChatEndpoints
{
    public static void MapChatApi(this WebApplication app)
    {
        app.MapPost("/v1/chat/completions", HandleChatAsync);
        app.MapGet("/v1/models", HandleModels);
        app.MapGet("/v1/models/{**id}", HandleModelById);
    }

    private static async Task HandleChatAsync(HttpContext ctx, ConfigStore store, ChatDispatcher dispatcher,
        RequestGate gate, StatsService stats, ILoggerFactory loggers)
    {
        var log = loggers.CreateLogger("Chat");
        var config = store.Current;

        var read = await RequestReader.ReadAsync(ctx.Request, config.Server.MaxRequestBytes, ctx.RequestAborted);
        if (!read.Ok)
        {
            await OpenAiErrors.WriteAsync(ctx, read.Status, read.Error ?? "Bad request", OpenAiErrors.TypeForStatus(read.Status), "invalid_request");
            return;
        }

        JsonObject? body;
        try
        {
            body = JsonNode.Parse(read.Body!) as JsonObject;
        }
        catch (JsonException)
        {
            await OpenAiErrors.WriteAsync(ctx, 400, "Invalid JSON in request body.", "invalid_request_error", "invalid_json");
            return;
        }

        if (body is null)
        {
            await OpenAiErrors.WriteAsync(ctx, 400, "Request body must be a JSON object.", "invalid_request_error", "invalid_json");
            return;
        }

        if (body["messages"] is not JsonArray messages || messages.Count == 0)
        {
            await OpenAiErrors.WriteAsync(ctx, 400, "'messages' must be a non-empty array.", "invalid_request_error", "invalid_request");
            return;
        }

        var profile = config.FindProfile(config.ActiveProfile);
        if (profile is null)
        {
            await OpenAiErrors.WriteAsync(ctx, 500, "No active profile is configured.", "server_error", "config_error");
            return;
        }

        var hint = ctx.Request.Headers["X-LightRouter-Task"].FirstOrDefault();
        if (hint is not null && !TaskClassifier.TryParseCategory(hint, out _)) hint = null;

        var requirements = TaskClassifier.Analyze(body, config, hint);
        var mode = (profile.Mode ?? config.Mode).ToLowerInvariant();

        if (!gate.TryEnter(out var lease))
        {
            const string msg = "Too many concurrent requests. Retry shortly.";
            stats.OnRequestBlocked(msg);
            await OpenAiErrors.WriteAsync(ctx, 429, msg, "rate_limit_error", "too_many_concurrent_requests");
            return;
        }

        using (lease)
        try
        {
            await dispatcher.HandleAsync(ctx, body, config, profile, mode, requirements, ctx.RequestAborted);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // Client disconnected: nothing to write.
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Unhandled error while processing a chat completion.");
            if (!ctx.Response.HasStarted)
                await OpenAiErrors.WriteAsync(ctx, 500, "Internal router error. See the local log for details.",
                    "server_error", "internal_error");
        }
    }

    private static IResult HandleModels(ConfigStore store, ModelRegistry registry)
    {
        var config = store.Current;
        var profile = config.FindProfile(config.ActiveProfile);
        if (profile is null)
            return Results.Json(new { error = new { message = "No active profile." } }, JsonDefaults.Api, statusCode: 500);

        var mode = (profile.Mode ?? config.Mode).ToLowerInvariant();
        var data = new List<object>
        {
            new { id = "auto", @object = "model", created = 0, owned_by = "lightrouter" }
        };

        foreach (var model in registry.All)
        {
            if (!IsVisible(model, profile, mode, config)) continue;
            data.Add(new
            {
                id = model.PublicId,
                @object = "model",
                created = 0,
                owned_by = model.Provider
            });
        }

        return Results.Json(new { @object = "list", data }, JsonDefaults.Api);
    }

    private static IResult HandleModelById(string id, ConfigStore store, ModelRegistry registry)
    {
        var config = store.Current;
        var profile = config.FindProfile(config.ActiveProfile);
        if (profile is null)
            return Results.Json(new { error = new { message = "No active profile." } }, JsonDefaults.Api, statusCode: 500);

        var mode = (profile.Mode ?? config.Mode).ToLowerInvariant();
        if (id.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return Results.Json(new { id = "auto", @object = "model", created = 0, owned_by = "lightrouter" }, JsonDefaults.Api);

        var resolution = registry.Resolve(id);
        if (resolution.Model is null)
        {
            if (resolution.IsAuto)
                return Results.Json(new { id = "auto", @object = "model", created = 0, owned_by = "lightrouter" }, JsonDefaults.Api);
            return Results.Json(new
            {
                error = new
                {
                    message = resolution.Error ?? $"Model '{id}' is not available in profile '{profile.Id}'.",
                    type = "invalid_request_error",
                    param = (string?)null,
                    code = "model_not_found"
                }
            }, JsonDefaults.Api, statusCode: 404);
        }

        if (!IsVisible(resolution.Model, profile, mode, config))
            return Results.Json(new
            {
                error = new
                {
                    message = $"Model '{id}' is not available in profile '{profile.Id}'.",
                    type = "invalid_request_error",
                    param = (string?)null,
                    code = "model_not_found"
                }
            }, JsonDefaults.Api, statusCode: 404);

        return Results.Json(new
        {
            id = resolution.Model.PublicId,
            @object = "model",
            created = 0,
            owned_by = resolution.Model.Provider
        }, JsonDefaults.Api);
    }

    private static bool IsVisible(ModelDescriptor model, ProfileConfig profile, string mode, RouterConfig config)
    {
        if (!model.Enabled) return false;
        var conn = config.Connections.FirstOrDefault(c =>
            string.Equals(c.Id, model.ConnectionId, StringComparison.OrdinalIgnoreCase));
        if (conn is null || !conn.Enabled) return false;
        if (config.FallbackChain.Count > 0)
        {
            // Chain mode: clients see exactly the chained models (on every account that has them).
            if (RoutingEngine.ChainIndexOf(config, model) < 0) return false;
        }
        else if (config.EnabledModels.Count > 0)
        {
            if (!config.EnabledModels.Any(x =>
                    string.Equals(x, model.Key, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(x, model.ConnectionId + "::*", StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        else if (!profile.Allows(model.ConnectionId, model.ModelId)) return false;

        return mode switch
        {
            Modes.ZeroCost => model.Free == FreeStatus.Free,
            Modes.Manual => profile.ManualModels.Contains(model.Key, StringComparer.OrdinalIgnoreCase),
            _ => model.Free == FreeStatus.Free || profile.AllowPaid
        };
    }
}
