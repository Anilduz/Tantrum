using Microsoft.Extensions.AI;

namespace Tantrum;

internal enum FaultPhase
{
    BeforeCall,
    Response,
    Stream,
}

/// <summary>
/// A single kind of misbehaviour. Create instances with the static factory methods
/// (<see cref="RateLimited"/>, <see cref="MalformedJson"/>, ...) and attach them to a
/// <see cref="ChaosPolicy"/> with a trigger.
/// </summary>
public abstract class ChaosFault
{
    private protected ChaosFault(ChaosFaultKind kind) => Kind = kind;

    /// <summary>What kind of fault this is.</summary>
    public ChaosFaultKind Kind { get; }

    internal abstract FaultPhase Phase { get; }

    /// <summary>Whether the fault can be applied to embedding generators (latency and errors only).</summary>
    internal bool SupportsEmbeddings => Phase == FaultPhase.BeforeCall;

    internal virtual ValueTask BeforeCallAsync(ChaosCall call, Random rng, CancellationToken cancellationToken) => default;

    /// <summary>Mutates the response in place. Returns a short description when the fault applied, null when it did not fit.</summary>
    internal virtual string? Mutate(ChatResponse response, Random rng) => null;

    /// <inheritdoc />
    public override string ToString() => Kind.ToString();

    /// <summary>Adds latency before the call.</summary>
    public static ChaosFault Latency(LatencyDistribution distribution) => new LatencyFault(distribution);

    /// <summary>Adds a fixed delay before the call.</summary>
    public static ChaosFault Latency(TimeSpan delay) => new LatencyFault(LatencyDistribution.Fixed(delay));

    /// <summary>HTTP 429 Too Many Requests.</summary>
    public static ChaosFault RateLimited(TimeSpan? retryAfter = null) =>
        new HttpErrorFault(ChaosFaultKind.RateLimited, 429, retryAfter, "rate_limit_exceeded",
            "Rate limit reached for requests. Please try again later.");

    /// <summary>HTTP 500 Internal Server Error.</summary>
    public static ChaosFault ServerError() =>
        new HttpErrorFault(ChaosFaultKind.ServerError, 500, null, "server_error",
            "The server had an error while processing your request.");

    /// <summary>HTTP 503 Service Unavailable.</summary>
    public static ChaosFault ServiceUnavailable(TimeSpan? retryAfter = null) =>
        new HttpErrorFault(ChaosFaultKind.ServiceUnavailable, 503, retryAfter, "overloaded",
            "The engine is currently overloaded, please try again later.");

    /// <summary>HTTP 400 because the prompt is longer than the model's context window. Not transient: retrying will not help.</summary>
    public static ChaosFault ContextLengthExceeded() =>
        new HttpErrorFault(ChaosFaultKind.ContextLengthExceeded, 400, null, "context_length_exceeded",
            "This model's maximum context length was exceeded. Please reduce the length of the messages.");

    /// <summary>An arbitrary HTTP status code.</summary>
    public static ChaosFault HttpError(int statusCode, TimeSpan? retryAfter = null, string? message = null)
    {
        if (statusCode is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode, "Status code must be between 100 and 599.");
        }

        return new HttpErrorFault(ChaosFaultKind.HttpError, statusCode, retryAfter, null,
            message ?? $"The provider returned HTTP {statusCode}.");
    }

    /// <summary>The call fails like an HttpClient timeout after <paramref name="after"/> (default: immediately).</summary>
    public static ChaosFault Timeout(TimeSpan? after = null) => new TimeoutFault(after ?? TimeSpan.Zero);

    /// <summary>The call waits until the caller cancels. After <paramref name="safetyCap"/> (default 100 s, HttpClient's default timeout) it gives up with a timeout.</summary>
    public static ChaosFault Hang(TimeSpan? safetyCap = null) => new HangFault(safetyCap ?? TimeSpan.FromSeconds(100));

    /// <summary>Cuts the answer text at <paramref name="keepFraction"/> of its length (random between 0.2 and 0.8 when null) and sets the finish reason to Length.</summary>
    public static ChaosFault TruncatedResponse(double? keepFraction = null) => new TruncatedResponseFault(keepFraction);

    /// <summary>Breaks the JSON in the answer. Only applies when the answer looks like JSON.</summary>
    public static ChaosFault MalformedJson(MalformedJsonVariant? variant = null) => new MalformedJsonFault(variant);

    /// <summary>Stops a stream after <paramref name="afterUpdates"/> updates (random 1-3 when null). Non-streaming calls lose the whole response.</summary>
    public static ChaosFault StreamInterrupted(int? afterUpdates = null, bool silent = false) => new StreamInterruptedFault(afterUpdates, silent);

    /// <summary>The model answers with nothing.</summary>
    public static ChaosFault EmptyResponse() => new ReplacementFault(ChaosFaultKind.EmptyResponse);

    /// <summary>The provider's content filter blocks the answer.</summary>
    public static ChaosFault ContentFiltered() => new ReplacementFault(ChaosFaultKind.ContentFiltered);

    /// <summary>The model refuses to help.</summary>
    public static ChaosFault Refusal(string? message = null) => new ReplacementFault(ChaosFaultKind.Refusal, message);

    /// <summary>One tool call gets arguments that are not valid JSON.</summary>
    public static ChaosFault InvalidToolArguments() => new InvalidToolArgumentsFault();

    /// <summary>One tool call loses an argument (or all of them).</summary>
    public static ChaosFault MissingToolArguments(bool removeAll = false) => new MissingToolArgumentsFault(removeAll);

    /// <summary>One tool call targets a function that was never offered.</summary>
    public static ChaosFault UnknownTool(string? functionName = null) => new UnknownToolFault(functionName);

    /// <summary>One tool call is emitted twice.</summary>
    public static ChaosFault DuplicateToolCall(bool reuseCallId = false) => new DuplicateToolCallFault(reuseCallId);

    /// <summary>Reported token usage is multiplied by <paramref name="multiplier"/>.</summary>
    public static ChaosFault TokenUsageSpike(double multiplier = 25) => new TokenUsageSpikeFault(multiplier);
}
