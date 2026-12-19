namespace Tantrum;

/// <summary>The kinds of faults Tantrum can inject.</summary>
public enum ChaosFaultKind
{
    /// <summary>Extra latency before the call reaches the inner client.</summary>
    Latency,

    /// <summary>HTTP 429 with an optional Retry-After hint.</summary>
    RateLimited,

    /// <summary>HTTP 500.</summary>
    ServerError,

    /// <summary>HTTP 503, the provider is overloaded or in maintenance.</summary>
    ServiceUnavailable,

    /// <summary>HTTP 400 with a context_length_exceeded error code.</summary>
    ContextLengthExceeded,

    /// <summary>Any other HTTP status code.</summary>
    HttpError,

    /// <summary>The call times out the way HttpClient does (TaskCanceledException wrapping a TimeoutException).</summary>
    Timeout,

    /// <summary>The call never answers until the caller cancels (or a safety cap elapses).</summary>
    Hang,

    /// <summary>The response text is cut short and the finish reason becomes Length.</summary>
    TruncatedResponse,

    /// <summary>JSON output is syntactically broken (trailing comma, missing brace, markdown fence...).</summary>
    MalformedJson,

    /// <summary>A stream stops part way, either with an IOException or silently.</summary>
    StreamInterrupted,

    /// <summary>The model answers with no content at all.</summary>
    EmptyResponse,

    /// <summary>The provider's content filter blocks the answer (finish reason ContentFilter).</summary>
    ContentFiltered,

    /// <summary>The model politely refuses to answer.</summary>
    Refusal,

    /// <summary>A tool call arrives with arguments that are not valid JSON.</summary>
    InvalidToolArguments,

    /// <summary>A tool call arrives with one or more arguments missing.</summary>
    MissingToolArguments,

    /// <summary>The model calls a tool that does not exist.</summary>
    UnknownTool,

    /// <summary>The model emits the same tool call twice.</summary>
    DuplicateToolCall,

    /// <summary>Token usage is reported far higher than normal.</summary>
    TokenUsageSpike,
}

/// <summary>The operation a chaos call belongs to.</summary>
public enum ChaosOperation
{
    /// <summary><c>IChatClient.GetResponseAsync</c>.</summary>
    GetResponse,

    /// <summary><c>IChatClient.GetStreamingResponseAsync</c>.</summary>
    GetStreamingResponse,

    /// <summary><c>IEmbeddingGenerator.GenerateAsync</c>.</summary>
    GenerateEmbeddings,
}

/// <summary>Restricts a rule to some operations.</summary>
[Flags]
public enum ChaosOperations
{
    /// <summary>Matches nothing.</summary>
    None = 0,

    /// <summary>Non-streaming chat calls.</summary>
    GetResponse = 1,

    /// <summary>Streaming chat calls.</summary>
    GetStreamingResponse = 2,

    /// <summary>Embedding generation calls.</summary>
    GenerateEmbeddings = 4,

    /// <summary>Both chat operations.</summary>
    Chat = GetResponse | GetStreamingResponse,

    /// <summary>Everything.</summary>
    All = GetResponse | GetStreamingResponse | GenerateEmbeddings,
}

internal static class ChaosOperationExtensions
{
    public static ChaosOperations ToFlag(this ChaosOperation operation) => operation switch
    {
        ChaosOperation.GetResponse => ChaosOperations.GetResponse,
        ChaosOperation.GetStreamingResponse => ChaosOperations.GetStreamingResponse,
        _ => ChaosOperations.GenerateEmbeddings,
    };
}
