using System.Net;

namespace Tantrum;

/// <summary>
/// Thrown for injected HTTP-style failures. It derives from <see cref="HttpRequestException"/>
/// and sets <see cref="HttpRequestException.StatusCode"/>, so resilience code that already
/// handles transport errors treats it like the real thing.
/// </summary>
/// <remarks>
/// The Retry-After hint, when present, is also stored in <see cref="Exception.Data"/> under
/// <see cref="RetryAfterDataKey"/> so code that does not reference Tantrum can read it.
/// </remarks>
public sealed class ChaosHttpException : HttpRequestException
{
    /// <summary>The <see cref="Exception.Data"/> key that holds the Retry-After <see cref="TimeSpan"/>.</summary>
    public const string RetryAfterDataKey = "Retry-After";

    /// <summary>The <see cref="Exception.Data"/> key that holds the injected <see cref="ChaosFaultKind"/>.</summary>
    public const string FaultDataKey = "Tantrum.Fault";

    /// <summary>Creates the exception.</summary>
    public ChaosHttpException(ChaosFaultKind kind, int statusCode, string message, TimeSpan? retryAfter = null, string? errorCode = null)
        : base(message, inner: null, (HttpStatusCode)statusCode)
    {
        FaultKind = kind;
        RetryAfter = retryAfter;
        ErrorCode = errorCode;
        Data[FaultDataKey] = kind;
        if (retryAfter is { } delay)
        {
            Data[RetryAfterDataKey] = delay;
        }
    }

    /// <summary>The fault that produced this exception.</summary>
    public ChaosFaultKind FaultKind { get; }

    /// <summary>The Retry-After hint a provider would send in the response header.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>A provider-style error code such as <c>rate_limit_exceeded</c>.</summary>
    public string? ErrorCode { get; }

    /// <summary>True for status codes worth retrying (408, 429, 5xx).</summary>
    public bool IsTransient => StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int?)StatusCode >= 500;
}
