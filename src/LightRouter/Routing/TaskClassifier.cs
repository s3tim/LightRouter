using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LightRouter.Configuration;

namespace LightRouter.Routing;

public enum TaskCategory
{
    Simple,
    General,
    Coding,
    Reasoning,
    Vision,
    Research
}

public sealed class ChatRequirements
{
    public TaskCategory Category { get; init; } = TaskCategory.General;
    public bool NeedsVision { get; init; }
    public bool NeedsTools { get; init; }
    public bool NeedsJsonMode { get; init; }
    public bool NeedsStreaming { get; init; }
    public int EstimatedPromptTokens { get; init; }
    public int MaxOutputTokens { get; init; }
    public string? RequestedModel { get; init; }
    public string? Hint { get; init; }
}

/// <summary>
/// Rule-based task classifier. Deliberately no LLM call: the router must stay free and fast.
/// </summary>
public static partial class TaskClassifier
{
    private static readonly Regex CodeSignals = new(
        @"```|\b(def |class |public |private |static |function\s+\w|import\s+\w|#include|SELECT\s+.+\s+FROM|npm\s|dotnet\s|git\s|docker\s|kubectl\s|stack\s?trace|traceback|Segmentation\s+fault|NullReferenceException|TypeError|SyntaxError|Segmentation|refactor|debug|compile|unit\s?test|regex|code\s?review|pull\s?request|merge\s?conflict)\b|\.(cs|ts|tsx|js|jsx|py|java|go|rs|rb|php|sql|html|css|scss|json|yml|yaml|csproj|sln|ps1|sh)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReasoningSignals = new(
        @"\b(prove|proof|derive|derivation|step[\s-]by[\s-]step|chain\s+of\s+thought|reason\s+(about|through)|analy[sz]e|trade[\s-]?offs?|mathemat\w*|algorithm|optimi[sz]e|complexity|design\s+(a|an|the)?\s*(system|architecture)|architecture|why\s+(does|do|is|are)|logic|inference|theorem|equation)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ResearchSignals = new(
        @"\b(latest|current(ly)?|news|research|study|studies|paper|papers|cite|citation|sources?|according\s+to|as\s+of\s+20\d\d|in\s+20[2-9]\d|compare\s+(the\s+)?(options|sources|results)|state\s+of\s+the\s+art|benchmark)\b|https?://",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Greeting = new(
        @"^\s*(hi|hello|hey|yo|привет|здравствуй|добрый\s+(день|вечер)|спасибо|thanks|thank\s+you|ok|okay|да|нет)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ChatRequirements Analyze(JsonObject body, RouterConfig config, string? hint = null)
    {
        var text = new System.Text.StringBuilder(1024);
        bool hasImages = false;
        bool hasTools = false;
        bool hasJson = false;
        int messageCount = 0;

        if (body["messages"] is JsonArray messages)
        {
            foreach (var node in messages)
            {
                if (node is not JsonObject msg) continue;
                messageCount++;
                switch (msg["content"])
                {
                    case JsonValue v when v.TryGetValue<string>(out var s):
                        text.Append(s).Append('\n');
                        break;
                    case JsonArray parts:
                        foreach (var part in parts.OfType<JsonObject>())
                        {
                            var type = part["type"]?.GetValue<string>();
                            if (type is "image_url" or "image" or "input_image")
                                hasImages = true;
                            else if (type is "text" or "input_text" && part["text"] is JsonValue tv && tv.TryGetValue<string>(out var ts))
                                text.Append(ts).Append('\n');
                        }
                        break;
                }

                // Legacy function-style tool results.
                if (msg["tool_calls"] is JsonArray tc && tc.Count > 0) hasTools = true;
            }
        }

        if (body["tools"] is JsonArray tools && tools.Count > 0) hasTools = true;
        if (body["tool_choice"] is JsonValue choice && choice.TryGetValue<string>(out var tcValue) && tcValue != "none")
            hasTools = true;
        if (body["functions"] is JsonArray functions && functions.Count > 0) hasTools = true;

        var responseFormat = body["response_format"];
        if (responseFormat is JsonObject rf)
        {
            var type = rf["type"]?.GetValue<string>();
            if (type is "json_object" or "json_schema") hasJson = true;
        }

        bool stream = body["stream"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
        int maxOut = ReadInt(body, "max_completion_tokens") ?? ReadInt(body, "max_tokens")
                     ?? ReadInt(body, "max_output_tokens") ?? config.Routing.DefaultMaxOutputTokens;

        var textValue = text.ToString();
        int estimated = Math.Max(1, (int)(textValue.Length / 3.2) + messageCount * 6);
        var category = Classify(textValue, hasImages, hasTools, estimated, hint);
        var requested = body["model"] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : null;

        return new ChatRequirements
        {
            Category = category,
            NeedsVision = hasImages,
            NeedsTools = hasTools,
            NeedsJsonMode = hasJson,
            NeedsStreaming = stream,
            EstimatedPromptTokens = estimated,
            MaxOutputTokens = Math.Clamp(maxOut, 1, 200_000),
            RequestedModel = requested,
            Hint = hint
        };
    }

    public static TaskCategory Classify(string text, bool hasImages, bool hasTools, int estimatedTokens, string? hint)
    {
        if (!string.IsNullOrWhiteSpace(hint) && TryParseCategory(hint, out var hinted))
            return hinted;

        if (hasImages) return TaskCategory.Vision;

        var codeHits = CodeSignals.Matches(text).Count;
        var reasoningHits = ReasoningSignals.Matches(text).Count;
        var researchHits = ResearchSignals.Matches(text).Count;
        bool hasFence = text.Contains("```", StringComparison.Ordinal);

        if (hasFence || codeHits >= 2 || (codeHits >= 1 && hasTools))
            return TaskCategory.Coding;

        if (reasoningHits >= 2 || (reasoningHits >= 1 && estimatedTokens > 800) || estimatedTokens > 4000)
            return TaskCategory.Reasoning;

        if (researchHits >= 2 || (researchHits >= 1 && estimatedTokens > 500))
            return TaskCategory.Research;

        if (estimatedTokens < 120 && codeHits == 0 && reasoningHits == 0 && researchHits == 0)
            return TaskCategory.Simple;

        if (Greeting.IsMatch(text) && estimatedTokens < 200)
            return TaskCategory.Simple;

        return TaskCategory.General;
    }

    public static bool TryParseCategory(string value, out TaskCategory category)
    {
        category = value.Trim().ToLowerInvariant() switch
        {
            "coding" or "code" => TaskCategory.Coding,
            "reasoning" or "reason" => TaskCategory.Reasoning,
            "vision" or "image" => TaskCategory.Vision,
            "research" or "web" => TaskCategory.Research,
            "simple" or "chat" => TaskCategory.Simple,
            "general" => TaskCategory.General,
            _ => TaskCategory.General
        };
        return value.Trim().ToLowerInvariant() is "coding" or "code" or "reasoning" or "reason" or "vision"
            or "image" or "research" or "web" or "simple" or "chat" or "general";
    }

    public static string Tag(TaskCategory category) => category switch
    {
        TaskCategory.Coding => "coding",
        TaskCategory.Reasoning => "reasoning",
        TaskCategory.Vision => "vision",
        TaskCategory.Research => "research",
        TaskCategory.Simple => "simple",
        _ => "general"
    };

    private static int? ReadInt(JsonObject body, string name)
    {
        var node = body[name];
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
        return null;
    }
}
