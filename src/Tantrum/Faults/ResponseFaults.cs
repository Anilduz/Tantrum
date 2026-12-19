using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Tantrum;

/// <summary>Ways <see cref="ChaosFault.MalformedJson"/> can break a JSON answer.</summary>
public enum MalformedJsonVariant
{
    /// <summary><c>{"a": 1,}</c></summary>
    TrailingComma,

    /// <summary>The final <c>}</c> or <c>]</c> is missing.</summary>
    MissingClosingBrace,

    /// <summary>Single quotes instead of double quotes.</summary>
    SingleQuotes,

    /// <summary>The JSON is wrapped in a <c>```json</c> markdown fence.</summary>
    MarkdownFence,

    /// <summary>A chatty sentence before the JSON ("Sure! Here is the JSON...").</summary>
    ProsePreamble,

    /// <summary>Object keys without quotes, JavaScript style.</summary>
    UnquotedKeys,
}

internal static class ResponseText
{
    public static (ChatMessage Message, string Text)? LastText(ChatResponse response)
    {
        for (var i = response.Messages.Count - 1; i >= 0; i--)
        {
            var message = response.Messages[i];
            if (message.Role == ChatRole.Assistant && message.Contents.OfType<TextContent>().Any())
            {
                return (message, string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text)));
            }
        }

        return null;
    }

    public static void ReplaceText(ChatMessage message, string text)
    {
        var index = message.Contents.ToList().FindIndex(c => c is TextContent);
        var kept = message.Contents.Where(c => c is not TextContent).ToList();
        kept.Insert(Math.Clamp(index, 0, kept.Count), new TextContent(text));
        message.Contents = kept;
    }

    public static bool LooksLikeJson(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith('{') || trimmed.StartsWith('[');
    }
}

internal sealed class TruncatedResponseFault(double? keepFraction) : ChaosFault(ChaosFaultKind.TruncatedResponse)
{
    public double? KeepFraction { get; } = keepFraction is null or (> 0 and < 1)
        ? keepFraction
        : throw new ArgumentOutOfRangeException(nameof(keepFraction), keepFraction, "keepFraction must be between 0 and 1 (exclusive).");

    internal override FaultPhase Phase => FaultPhase.Response;

    internal override string? Mutate(ChatResponse response, Random rng)
    {
        if (ResponseText.LastText(response) is not var (message, text) || text.Length < 2)
        {
            return null;
        }

        var fraction = KeepFraction ?? 0.2 + rng.NextDouble() * 0.6;
        var keep = Math.Clamp((int)(text.Length * fraction), 1, text.Length - 1);
        ResponseText.ReplaceText(message, text[..keep]);
        response.FinishReason = ChatFinishReason.Length;
        return $"kept {keep} of {text.Length} chars, finish reason Length";
    }
}

internal sealed partial class MalformedJsonFault(MalformedJsonVariant? variant) : ChaosFault(ChaosFaultKind.MalformedJson)
{
    public MalformedJsonVariant? Variant { get; } = variant;

    internal override FaultPhase Phase => FaultPhase.Response;

    internal override string? Mutate(ChatResponse response, Random rng)
    {
        if (ResponseText.LastText(response) is not var (message, text) || !ResponseText.LooksLikeJson(text))
        {
            return null;
        }

        var variants = Enum.GetValues<MalformedJsonVariant>();
        var chosen = Variant ?? variants[rng.Next(variants.Length)];
        var broken = Break(text.Trim(), chosen);
        if (broken == text.Trim())
        {
            chosen = MalformedJsonVariant.MissingClosingBrace;
            broken = Break(text.Trim(), chosen);
        }

        ResponseText.ReplaceText(message, broken);
        return chosen.ToString();
    }

    internal static string Break(string json, MalformedJsonVariant variant) => variant switch
    {
        MalformedJsonVariant.TrailingComma => json[..^1].TrimEnd() + "," + json[^1],
        MalformedJsonVariant.MissingClosingBrace => json[..^1],
        MalformedJsonVariant.SingleQuotes => json.Replace('"', '\''),
        MalformedJsonVariant.MarkdownFence => "```json\n" + json + "\n```",
        MalformedJsonVariant.ProsePreamble => "Sure! Here is the JSON you asked for:\n\n" + json,
        MalformedJsonVariant.UnquotedKeys => QuotedKey().Replace(json, "$1$2:"),
        _ => json,
    };

    [GeneratedRegex("""([{,]\s*)"([A-Za-z_][A-Za-z0-9_]*)"\s*:""")]
    private static partial Regex QuotedKey();

    public override string ToString() => Variant is { } v ? $"MalformedJson({v})" : "MalformedJson";
}

internal sealed class StreamInterruptedFault(int? afterUpdates, bool silent) : ChaosFault(ChaosFaultKind.StreamInterrupted)
{
    public int? AfterUpdates { get; } = afterUpdates is null or >= 0
        ? afterUpdates
        : throw new ArgumentOutOfRangeException(nameof(afterUpdates), afterUpdates, "afterUpdates cannot be negative.");

    public bool Silent { get; } = silent;

    internal override FaultPhase Phase => FaultPhase.Stream;

    internal int ResolveCutPoint(Random rng) => AfterUpdates ?? rng.Next(1, 4);

    internal static HttpIOException CreateException() =>
        new(HttpRequestError.ResponseEnded, "[Tantrum] The response ended prematurely.");
}

internal sealed class ReplacementFault(ChaosFaultKind kind, string? refusal = null) : ChaosFault(kind)
{
    private const string DefaultRefusal = "I'm sorry, but I can't help with that request.";

    internal override FaultPhase Phase => FaultPhase.Response;

    internal override string? Mutate(ChatResponse response, Random rng)
    {
        switch (Kind)
        {
            case ChaosFaultKind.EmptyResponse:
                response.Messages = [new ChatMessage(ChatRole.Assistant, [])];
                response.FinishReason = ChatFinishReason.Stop;
                return "no content";
            case ChaosFaultKind.ContentFiltered:
                response.Messages = [new ChatMessage(ChatRole.Assistant, [])];
                response.FinishReason = ChatFinishReason.ContentFilter;
                return "finish reason ContentFilter";
            default:
                response.Messages = [new ChatMessage(ChatRole.Assistant, refusal ?? DefaultRefusal)];
                response.FinishReason = ChatFinishReason.Stop;
                return "refused";
        }
    }
}

internal sealed class TokenUsageSpikeFault(double multiplier) : ChaosFault(ChaosFaultKind.TokenUsageSpike)
{
    public double Multiplier { get; } = multiplier > 1
        ? multiplier
        : throw new ArgumentOutOfRangeException(nameof(multiplier), multiplier, "multiplier must be greater than 1.");

    internal override FaultPhase Phase => FaultPhase.Response;

    internal override string? Mutate(ChatResponse response, Random rng)
    {
        var usage = response.Usage ?? new UsageDetails { InputTokenCount = 500, OutputTokenCount = 200 };
        var before = usage.TotalTokenCount ?? (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0);
        usage.InputTokenCount = Scale(usage.InputTokenCount);
        usage.OutputTokenCount = Scale(usage.OutputTokenCount);
        usage.TotalTokenCount = usage.TotalTokenCount is { } total
            ? Scale(total)
            : (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0);
        response.Usage = usage;
        return $"total tokens {before} -> {usage.TotalTokenCount}";
    }

    private long? Scale(long? value) => value is { } v ? (long)Math.Ceiling(v * Multiplier) : null;
}

internal abstract class ToolCallFault(ChaosFaultKind kind) : ChaosFault(kind)
{
    internal override FaultPhase Phase => FaultPhase.Response;

    internal override string? Mutate(ChatResponse response, Random rng)
    {
        var calls = response.Messages
            .SelectMany(m => m.Contents.Select((c, i) => (Message: m, Index: i, Call: c as FunctionCallContent)))
            .Where(x => x.Call is not null && Applies(x.Call))
            .ToList();
        if (calls.Count == 0)
        {
            return null;
        }

        var (message, index, call) = calls[rng.Next(calls.Count)];
        var contents = message.Contents.ToList();
        var detail = Apply(contents, index, call!, rng);
        message.Contents = contents;
        return detail;
    }

    protected virtual bool Applies(FunctionCallContent call) => true;

    protected abstract string Apply(List<AIContent> contents, int index, FunctionCallContent call, Random rng);

    protected static Dictionary<string, object?>? CopyArgs(FunctionCallContent call) =>
        call.Arguments is null ? null : new Dictionary<string, object?>(call.Arguments);
}

internal sealed class InvalidToolArgumentsFault() : ToolCallFault(ChaosFaultKind.InvalidToolArguments)
{
    protected override string Apply(List<AIContent> contents, int index, FunctionCallContent call, Random rng)
    {
        var json = JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions);
        var cut = json.Length <= 2 ? "{" : json[..Math.Max(1, json.Length / 2)];
        JsonException parseError;
        try
        {
            JsonDocument.Parse(cut).Dispose();
            parseError = new JsonException("Unexpected end of JSON input.");
        }
        catch (JsonException ex)
        {
            parseError = ex;
        }

        contents[index] = new FunctionCallContent(call.CallId, call.Name)
        {
            Exception = new InvalidOperationException(
                $"[Tantrum] Error parsing arguments for function '{call.Name}': {parseError.Message}", parseError),
            RawRepresentation = cut,
        };
        return $"{call.Name}: arguments '{cut}'";
    }
}

internal sealed class MissingToolArgumentsFault(bool removeAll) : ToolCallFault(ChaosFaultKind.MissingToolArguments)
{
    public bool RemoveAll { get; } = removeAll;

    protected override bool Applies(FunctionCallContent call) => call.Arguments is { Count: > 0 };

    protected override string Apply(List<AIContent> contents, int index, FunctionCallContent call, Random rng)
    {
        var args = CopyArgs(call)!;
        string removed;
        if (RemoveAll)
        {
            removed = string.Join(", ", args.Keys);
            args.Clear();
        }
        else
        {
            removed = args.Keys.OrderBy(k => k, StringComparer.Ordinal).ElementAt(rng.Next(args.Count));
            args.Remove(removed);
        }

        contents[index] = new FunctionCallContent(call.CallId, call.Name, args);
        return $"{call.Name}: removed {removed}";
    }
}

internal sealed class UnknownToolFault(string? functionName) : ToolCallFault(ChaosFaultKind.UnknownTool)
{
    public string? FunctionName { get; } = functionName;

    protected override string Apply(List<AIContent> contents, int index, FunctionCallContent call, Random rng)
    {
        string[] hallucinations = [$"{call.Name}_v2", $"get_{call.Name}", $"{call.Name}s", "search_web"];
        var name = FunctionName ?? hallucinations[rng.Next(hallucinations.Length)];
        contents[index] = new FunctionCallContent(call.CallId, name, CopyArgs(call));
        return $"{call.Name} -> {name}";
    }
}

internal sealed class DuplicateToolCallFault(bool reuseCallId) : ToolCallFault(ChaosFaultKind.DuplicateToolCall)
{
    public bool ReuseCallId { get; } = reuseCallId;

    protected override string Apply(List<AIContent> contents, int index, FunctionCallContent call, Random rng)
    {
        var callId = ReuseCallId ? call.CallId : call.CallId + "_dup";
        contents.Insert(index + 1, new FunctionCallContent(callId, call.Name, CopyArgs(call)));
        return $"{call.Name} twice (call id {callId})";
    }
}
