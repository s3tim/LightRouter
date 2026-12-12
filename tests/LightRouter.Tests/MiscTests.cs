using System.Text;
using System.Text.Json.Nodes;
using LightRouter.Api;
using LightRouter.Configuration;
using LightRouter.Models;
using LightRouter.Routing;
using Xunit;

namespace LightRouter.Tests;

public class ClassifierTests
{
    [Theory]
    [InlineData("```python\nprint('hi')\n```", TaskCategory.Coding)]
    [InlineData("hi there", TaskCategory.Simple)]
    [InlineData("Please refactor this class and fix the compile error in the stack trace", TaskCategory.Coding)]
    [InlineData("Prove the theorem step by step and derive the final formula. Explain why it works.", TaskCategory.Reasoning)]
    [InlineData("What is the latest news about AI research? Cite your sources.", TaskCategory.Research)]
    [InlineData("Write a short poem about the sea", TaskCategory.Simple)]
    public void Classify_UsesRuleBasedSignals(string text, TaskCategory expected)
    {
        var actual = TaskClassifier.Classify(text, hasImages: false, hasTools: false,
            estimatedTokens: Math.Max(1, text.Length / 3), hint: null);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Classify_ImageRequestIsVision_AndHintOverrides()
    {
        Assert.Equal(TaskCategory.Vision,
            TaskClassifier.Classify("describe", hasImages: true, hasTools: false, 10, null));
        Assert.Equal(TaskCategory.Coding,
            TaskClassifier.Classify("hello", hasImages: false, hasTools: false, 10, "coding"));
        Assert.Equal(TaskCategory.Research,
            TaskClassifier.Classify("hello", hasImages: false, hasTools: false, 10, "research"));
    }

    [Fact]
    public void Analyze_DetectsToolsJsonStreamAndTokenBudgets()
    {
        var body = new JsonObject
        {
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = "be brief" },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = "look" },
                        new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64,AA" } })
                }),
            ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "f" } }),
            ["response_format"] = new JsonObject { ["type"] = "json_schema" },
            ["stream"] = true,
            ["max_tokens"] = 77,
            ["model"] = "auto"
        };

        var requirements = TaskClassifier.Analyze(body, RouterConfig.CreateDefault());

        Assert.Equal(TaskCategory.Vision, requirements.Category);
        Assert.True(requirements.NeedsVision);
        Assert.True(requirements.NeedsTools);
        Assert.True(requirements.NeedsJsonMode);
        Assert.True(requirements.NeedsStreaming);
        Assert.Equal(77, requirements.MaxOutputTokens);
        Assert.Equal("auto", requirements.RequestedModel);
        Assert.True(requirements.EstimatedPromptTokens > 0);
    }
}

public class CatalogParsingTests
{
    [Fact]
    public void OpenRouterCatalog_ParsesPricingCapabilitiesAndModalities()
    {
        const string json = """
        {
          "data": [
            {
              "id": "meta/llama-3.1-8b-instruct:free",
              "context_length": 128000,
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["text", "image"] },
              "supported_parameters": ["tools", "response_format", "temperature"]
            },
            {
              "id": "openai/gpt-4o",
              "context_length": 128000,
              "pricing": { "prompt": "0.0000025", "completion": "0.00001" },
              "architecture": { "input_modalities": ["text"] },
              "supported_parameters": ["tools"]
            }
          ]
        }
        """;

        var parsed = ModelRegistry.ParseCatalog(Encoding.UTF8.GetBytes(json));

        Assert.Null(parsed.Error);
        Assert.Equal(2, parsed.Models.Count);
        var free = parsed.Models[0];
        Assert.Equal("meta/llama-3.1-8b-instruct:free", free.Id);
        Assert.Equal(0m, free.CostInputPerMillion);
        Assert.Equal(0m, free.CostOutputPerMillion);
        Assert.Equal(128000, free.ContextWindow);
        Assert.True(free.Vision);
        Assert.True(free.Tools);
        Assert.True(free.JsonMode);

        var paid = parsed.Models[1];
        Assert.Equal(2.5m, paid.CostInputPerMillion);
        Assert.Equal(10m, paid.CostOutputPerMillion);
        Assert.False(paid.Vision);
    }

    [Fact]
    public void GenericCatalog_DoesNotInventPricing()
    {
        var parsed = ModelRegistry.ParseCatalog(Encoding.UTF8.GetBytes("""{"data":[{"id":"plain-model"}]}"""));
        Assert.Null(parsed.Error);
        Assert.Single(parsed.Models);
        Assert.Null(parsed.Models[0].CostInputPerMillion);
        Assert.Null(parsed.Models[0].CostOutputPerMillion);
        Assert.Null(parsed.Models[0].Tools);
    }

    [Fact]
    public void GoogleNativeCatalog_StripsModelsPrefix()
    {
        var parsed = ModelRegistry.ParseCatalog(Encoding.UTF8.GetBytes("""
        {"models":[{"name":"models/gemini-1.5-pro","inputTokenLimit":2097152}]}
        """));
        Assert.Null(parsed.Error);
        Assert.Equal("gemini-1.5-pro", parsed.Models[0].Id);
        Assert.Equal(2097152, parsed.Models[0].ContextWindow);
    }

    [Fact]
    public void MalformedCatalogIsReportedNotThrown()
    {
        var parsed = ModelRegistry.ParseCatalog(Encoding.UTF8.GetBytes("<html>oops</html>"));
        Assert.NotNull(parsed.Error);
        Assert.Empty(parsed.Models);
    }
}

public class ConfigValidationTests
{
    [Fact]
    public void ShippedSampleConfigIsValidAndContainsNoSecrets()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "config.sample.json");
        Assert.True(File.Exists(path), "sample config was not copied to the test output");
        var json = File.ReadAllText(path);
        var config = JsonDefaults.FromJson<RouterConfig>(json);
        Assert.NotNull(config);

        var result = ConfigValidator.Validate(config!);
        Assert.True(result.Ok, string.Join("\n", result.Errors));

        Assert.DoesNotContain("sk-", json);
        Assert.DoesNotContain("apiKey", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"clientKeySha256\": \"\"", json);
    }

    [Fact]
    public void ValidConfigPasses()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"))
            .Model("a", "m1", free: true);
        Assert.True(ConfigValidator.Validate(config).Ok);
    }

    [Fact]
    public void DuplicateConnectionIdsAreRejected()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"), B.Conn("a", "m2"))
            .Model("a", "m1", free: true);
        var result = ConfigValidator.Validate(config);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("Duplicate connection id", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RemotePlainHttpIsRejected()
    {
        var conn = B.Conn("a", "m1");
        conn.BaseUrl = "http://example.com/v1";
        var config = B.Config(Modes.ZeroCost, conn).Model("a", "m1", free: true);
        var result = ConfigValidator.Validate(config);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("plain http", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MissingActiveProfileIsRejected()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1")).Model("a", "m1", free: true);
        config.ActiveProfile = "nope";
        var result = ConfigValidator.Validate(config);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("does not exist", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ManualModelOutsidePoolIsRejected()
    {
        var config = B.Config(Modes.Manual, B.Conn("a", "m1"), B.Conn("b", "m2"))
            .Model("a", "m1", free: true)
            .Model("b", "m2", free: true)
            .Profile(p => p.ManualModels = new List<string> { "b/m2" });
        config.Profiles[0].Allowed = new List<ModelGrant> { new() { Connection = "a", Model = "m1" } };

        var result = ConfigValidator.Validate(config);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("not in the allowed pool", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void GrantsMustReferenceKnownConnection()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1")).Model("a", "m1", free: true);
        config.Profiles[0].Allowed.Add(new ModelGrant { Connection = "ghost", Model = "x" });
        var result = ConfigValidator.Validate(config);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("unknown connection", StringComparison.OrdinalIgnoreCase));
    }
}

public class TokenTests
{
    [Fact]
    public void TokenHashesVerifyInConstantTimeEquality()
    {
        var token = SecretStore.GenerateToken("lr-");
        var hash = SecretStore.HashToken(token);

        Assert.True(SecretStore.VerifyHash(token, hash));
        Assert.False(SecretStore.VerifyHash(token + "x", hash));
        Assert.False(SecretStore.VerifyHash(null, hash));
        Assert.False(SecretStore.VerifyHash(token, ""));
        Assert.False(SecretStore.VerifyHash(token, "not-hex"));
        Assert.Equal(64, hash.Length);
    }

    [Theory]
    [InlineData(402, "Your balance is empty", "no_money", "Нет денег", "red")]
    [InlineData(429, "Free usage limit reached", "limit_exceeded", "Лимит исчерпан", "amber")]
    [InlineData(429, "Rate limit exceeded: free-models-per-day. Add 10 credits to unlock 1000 free model requests per day.",
        "limit_exceeded", "Лимит исчерпан", "amber")]
    [InlineData(429, "You have exceeded the free model requests per day limit", "limit_exceeded", "Лимит исчерпан", "amber")]
    [InlineData(429, "Daily quota exceeded for this account", "limit_exceeded", "Лимит исчерпан", "amber")]
    [InlineData(429, "Rate limit exceeded", "rate_limited", "Лимит запросов", "amber")]
    [InlineData(401, "Invalid API key provided", "bad_key", "Ключ неверный", "red")]
    [InlineData(403, "Model not available in your region", "region_blocked", "Регион закрыт", "violet")]
    [InlineData(503, "Service unavailable", "server_error", "Сервер недоступен", "red")]
    [InlineData(404, "Model not found", "no_model", "Нет модели", "grey")]
    [InlineData(400, "Invalid request body", "bad_request", "Плохой запрос", "grey")]
    public void ErrorsDecodeToShortLabels(int status, string message, string code, string label, string tone)
    {
        var info = OpenAiErrors.Classify(status, message);
        Assert.Equal(code, info.Code);
        Assert.Equal(label, info.Label);
        Assert.Equal(tone, info.Tone);
        Assert.True(info.Label.Split(' ').Length <= 2);
    }

    [Theory]
    [InlineData("Rate limit exceeded: free-models-per-day", true)]
    [InlineData("You have exceeded the free model requests per day limit", true)]
    [InlineData("Free usage limit reached", false)]
    [InlineData("Rate limit exceeded", false)]
    public void DailyFreeQuotaIsDistinguishedFromOtherLimits(string message, bool expected)
    {
        Assert.Equal(expected, OpenAiErrors.IsDailyFreeQuota(message));
    }

    [Fact]
    public void NetworkErrorsDecodeToNetwork()
    {
        var info = OpenAiErrors.ClassifyException(new HttpRequestException("Name resolution failed"));
        Assert.Equal("network", info.Code);
        Assert.Equal("Нет сети", info.Label);
        Assert.Equal("timeout", OpenAiErrors.ClassifyException(new TaskCanceledException("timed out")).Code);
    }

    [Fact]
    public void StandardErrorTypesAreKept()
    {
        Assert.Equal("invalid_request_error", OpenAiErrors.TypeForStatus(400));
        Assert.Equal("authentication_error", OpenAiErrors.TypeForStatus(401));
        Assert.Equal("insufficient_quota", OpenAiErrors.TypeForStatus(402));
        Assert.Equal("rate_limit_error", OpenAiErrors.TypeForStatus(429));
        Assert.Equal("server_error", OpenAiErrors.TypeForStatus(503));
    }
}
