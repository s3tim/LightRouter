using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LightRouter.Configuration;
using Microsoft.AspNetCore.Http;

namespace LightRouter.Api;

/// <summary>OpenAI-compatible error envelope. Provider bodies are reduced to a safe message.</summary>
public static partial class OpenAiErrors
{
    private static readonly Regex SecretLike = new(
        @"(sk-[A-Za-z0-9_\-]{8,})|(Bearer\s+\S+)|((api[_-]?key|token|authorization)\s*[:=]\s*\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Markers of a *daily free-model* quota (e.g. OpenRouter's "free-models-per-day").
    // The quota is account-wide for ":free" model variants and resets only at the end of
    // the UTC day, so retrying the same model every 60s wastes attempts. Some endpoints
    // are exempt from this cap (OpenRouter's `openrouter/free` auto-router), so the router
    // must cool the free variants on that account, not the whole connection.
    private static readonly string[] DailyFreeQuotaMarkers =
    {
        "free-models-per-day",
        "free model requests per day",
        "free models per day",
        "free model daily",
        "free daily",
        "daily free"
    };

    /// <summary>True when the upstream message describes an account-wide daily free-model quota.</summary>
    public static bool IsDailyFreeQuota(string? message)
    {
        var m = (message ?? "").ToLowerInvariant();
        return DailyFreeQuotaMarkers.Any(m.Contains);
    }

    // Per-model balance exhaustion reported by providers that maintain a separate
    // balance per model family (e.g. OpenMinds: "Your gpt-6-astra balance is used up;
    // using gpt-6.1-sol adds to it."). Such an error must cool only that model, not
    // the whole connection, otherwise the still-working sibling model is skipped.
    private static readonly string[] ModelBalanceMarkers =
    {
        "balance is used up",
        "model balance is exhausted",
        "balance for this model"
    };

    public static bool IsModelBalanceExhausted(string? message)
    {
        var m = (message ?? "").ToLowerInvariant();
        return ModelBalanceMarkers.Any(m.Contains);
    }

    public static string TypeForStatus(int status) => status switch
    {
        400 => "invalid_request_error",
        401 => "authentication_error",
        402 => "insufficient_quota",
        403 => "permission_error",
        404 => "invalid_request_error",
        413 => "invalid_request_error",
        429 => "rate_limit_error",
        >= 500 => "server_error",
        _ => "invalid_request_error"
    };

    /// <summary>Short decoded error for humans: 1–2 words (RU), a machine code, a colour tone and a hint.</summary>
    public sealed record ErrorInfo(string Code, string Label, string Tone, string Hint);

    public static ErrorInfo Ok() => new("ok", "Работает", "green", "Провайдер ответил.");

    /// <summary>Client-facing explanation owned by LightRouter: label + hint only.
    /// Never includes raw upstream text, URLs or account details — those stay in logs/stats.</summary>
    public static string RouterText(ErrorInfo info) => $"{info.Label}. {info.Hint}";

    /// <summary>Canonical LightRouter-owned message for "every selected variant is on
    /// cooldown": the router audited the whole selected set (every model on every
    /// connection) and found no variant free to call. Counts make the audit explicit;
    /// per-variant/provider detail stays in the panel and logs.</summary>
    public static string RouterAllCoolingText(ErrorInfo info, int candidates, int connections) =>
        $"{info.Label}. LightRouter проверил все выбранные модели на всех подключениях " +
        $"(проверено вариантов: {candidates}, подключений: {connections}) — доступного варианта нет: " +
        "все выбранные варианты сейчас на кулдауне, потому что их лимиты исчерпаны или провайдеры недавно вернули ошибки. " +
        "Подождите сброса лимита либо добавьте другое подключение или модель.";

    /// <summary>Canonical LightRouter-owned message after a full walk of the candidate
    /// list: every selected variant was either actually attempted against its provider or
    /// deliberately skipped as cooling, and none succeeded.</summary>
    public static string RouterExhaustedText(ErrorInfo info, int candidates, int attempts, int skippedCooling) =>
        $"{info.Label}. LightRouter проверил все выбранные модели и подключения и не получил успешного ответа " +
        $"ни от одного варианта (вариантов: {candidates}, попыток к провайдерам: {attempts}, пропущено по кулдауну: {skippedCooling}): " +
        "доступные лимиты исчерпаны или провайдеры недоступны. Подождите сброса лимита либо добавьте другое подключение или модель.";

    public static ErrorInfo Classify(int status, string? message)
    {
        var m = (message ?? "").ToLowerInvariant();
        bool Has(params string[] needles) => needles.Any(n => m.Contains(n));

        if (Has("not available in your region", "not available in your country", "region restriction",
                "geo restriction", "geographic", "country restriction", "your region", "unsupported region",
                "not available in your area") || status == 451)
            return new("region_blocked", "Регион закрыт", "violet", "Модель недоступна в вашем регионе — нужен VPN другой страны или другая модель.");
        if (Has("context length", "context_length", "maximum context", "too many tokens", "prompt is too long"))
            return new("context_too_long", "Слишком длинно", "amber", "Запрос не влезает в контекст модели — сократите историю или выберите модель с большим окном.");
        if (status == 402 || Has("insufficient balance", "balance is empty", "balance is used up", "insufficient quota",
                "insufficient funds", "payment required", "no credits", "out of credits", "billing",
                "billed from your balance", "пополните баланс"))
            return new("no_money", "Нет денег", "red", "На аккаунте пусто — пополните баланс или отключите эту модель.");
        if (Has("free usage limit", "free limit", "usage limit reached", "limit reached", "quota exceeded", "quota exhausted") ||
            IsDailyFreeQuota(message))
            return new("limit_exceeded", "Лимит исчерпан", "amber", "Бесплатный лимит аккаунта закончился — подождите сброса или переключите подключение.");
        if (status == 429 || Has("rate limit", "too many requests", "rate_limit"))
            return new("rate_limited", "Лимит запросов", "amber", "Слишком частые запросы — роутер поставил модель на паузу и попробует следующую.");
        if (status is 401 or 403 && Has("invalid api key", "incorrect api key", "invalid_api_key", "unauthorized",
                "authentication failed", "invalid token", "api key not found", "no api key"))
            return new("bad_key", "Ключ неверный", "red", "Ключ отклонён — замените ключ этого подключения.");
        if (status is 401 or 403)
            return new("forbidden", "Запрещено", "red", "Провайдер запретил запрос — проверьте ключ и права аккаунта.");
        if (status == 408 || Has("timed out", "timeout", "time-out"))
            return new("timeout", "Таймаут", "orange", "Провайдер долго не отвечал — роутер попробует другую модель.");
        if (Has("name resolution", "dns", "connection refused", "network is unreachable", "no such host",
                "network error", "connection reset", "connection aborted", "ssl", "certificate"))
            return new("network", "Нет сети", "orange", "Не удалось соединиться с провайдером — проверьте интернет/VPN.");
        if (status == 404 && Has("model"))
            return new("no_model", "Нет модели", "grey", "Такой модели у провайдера больше нет — обновите каталог.");
        if (status == 400 && Has("model is unavailable", "model unavailable", "model not available", "model is not available"))
            return new("no_model", "Нет модели", "grey", "Провайдер говорит, что эта модель сейчас недоступна — роутер попробует другую.");
        if (status is >= 500)
            return new("server_error", "Сервер недоступен", "red", "У провайдера внутренняя ошибка — роутер попробует следующую модель.");
        if (status == 400)
            return new("bad_request", "Плохой запрос", "grey", "Провайдер отклонил формат запроса.");
        if (status == 404)
            return new("not_found", "Не найдено", "grey", "Провайдер не нашёл такой endpoint или модель.");
        return new("unknown", "Ошибка", "grey", "См. полный текст ошибки.");
    }

    public static ErrorInfo ClassifyException(Exception ex)
    {
        if (ex is OperationCanceledException or TimeoutException)
            return new("timeout", "Таймаут", "orange", "Провайдер долго не отвечал — роутер попробует другую модель.");
        var m = ex.Message.ToLowerInvariant();
        if (m.Contains("timed out") || m.Contains("timeout"))
            return new("timeout", "Таймаут", "orange", "Провайдер долго не отвечал — роутер попробует другую модель.");
        return new("network", "Нет сети", "orange", "Не удалось соединиться с провайдером — проверьте интернет/VPN.");
    }

    public static async Task WriteAsync(HttpContext ctx, int status, string message, string type, string? code = null)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.Clear();
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        var payload = new
        {
            error = new
            {
                message = Sanitize(message),
                type = string.IsNullOrWhiteSpace(type) ? TypeForStatus(status) : type,
                param = (string?)null,
                code
            }
        };
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonDefaults.Api));
    }

    public static string Sanitize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "Request failed.";
        var text = SecretLike.Replace(message, "[redacted]");
        text = text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        text = Regex.Replace(text, @"\s{2,}", " ").Trim();
        return text.Length <= 600 ? text : text.Substring(0, 600) + "…";
    }

    public static string ExtractProviderMessage(string body, int status)
    {
        if (string.IsNullOrWhiteSpace(body))
            return $"Upstream returned HTTP {status}.";

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var error))
                {
                    if (error.ValueKind == JsonValueKind.String)
                        return Sanitize(error.GetString());
                    if (error.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var name in new[] { "message", "detail", "error_description" })
                        {
                            if (error.TryGetProperty(name, out var m) && m.ValueKind == JsonValueKind.String)
                                return Sanitize(m.GetString());
                        }
                    }
                }
                foreach (var name in new[] { "message", "detail", "error_description" })
                {
                    if (root.TryGetProperty(name, out var m) && m.ValueKind == JsonValueKind.String)
                        return Sanitize(m.GetString());
                }
            }
        }
        catch (JsonException) { }

        var trimmed = body.TrimStart();
        if (trimmed.StartsWith("<", StringComparison.Ordinal))
            return $"Upstream returned HTTP {status}.";

        var preview = body.Length > 300 ? body.Substring(0, 300) : body;
        var safe = Sanitize(preview);
        return safe.Length == 0 ? $"Upstream returned HTTP {status}." : $"Upstream HTTP {status}: {safe}";
    }
}
