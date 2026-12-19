using System.Net;
using System.Runtime.CompilerServices;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace SupportTriage;

public sealed class ResilienceSettings
{
    public int MaxRetries { get; init; } = 3;

    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Retry-After values longer than this are not worth waiting for; fail over instead.</summary>
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public bool UseJitter { get; init; } = true;
}

/// <summary>
/// Transport-level resilience around any <see cref="IChatClient"/>: per-attempt timeout,
/// exponential retry that honours Retry-After, and a fallback client when the primary is down.
/// Built on Polly v8, the same engine Microsoft.Extensions.Http.Resilience uses.
/// </summary>
public sealed class ResilientChatClient : DelegatingChatClient
{
    private readonly IChatClient? _fallback;
    private readonly ResiliencePipeline _pipeline;

    public ResilientChatClient(IChatClient primary, IChatClient? fallback = null, ResilienceSettings? settings = null, TimeProvider? timeProvider = null)
        : base(primary)
    {
        settings ??= new ResilienceSettings();
        _fallback = fallback;
        var builder = new ResiliencePipelineBuilder();
        if (timeProvider is not null)
        {
            builder.TimeProvider = timeProvider;
        }

        _pipeline = builder
            .AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<Exception>(IsTransient),
                MaxRetryAttempts = settings.MaxRetries,
                Delay = settings.BaseDelay,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = settings.UseJitter,
                DelayGenerator = args => new ValueTask<TimeSpan?>(
                    TryGetRetryAfter(args.Outcome.Exception) is { } hint && hint <= settings.MaxRetryAfter ? hint : null),
            })
            .AddTimeout(settings.AttemptTimeout)
            .Build();
    }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        try
        {
            return await _pipeline.ExecuteAsync(
                async ct => await base.GetResponseAsync(list, options, ct), cancellationToken);
        }
        catch (Exception ex) when (_fallback is not null && ShouldFallBack(ex, cancellationToken))
        {
            return await _fallback.GetResponseAsync(list, options, cancellationToken);
        }
    }

    /// <summary>
    /// Streaming can only be retried or failed over before the first update arrives. After that the
    /// caller has already seen tokens, so a mid-stream failure is passed through for the caller to handle.
    /// </summary>
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        (IAsyncEnumerator<ChatResponseUpdate> Stream, bool HasFirst) opened;
        try
        {
            opened = await _pipeline.ExecuteAsync(
                async ct => await OpenAsync(base.GetStreamingResponseAsync(list, options, cancellationToken), cancellationToken), cancellationToken);
        }
        catch (Exception ex) when (_fallback is not null && ShouldFallBack(ex, cancellationToken))
        {
            opened = await OpenAsync(_fallback.GetStreamingResponseAsync(list, options, cancellationToken), cancellationToken);
        }

        await using var stream = opened.Stream;
        if (!opened.HasFirst)
        {
            yield break;
        }

        do
        {
            yield return stream.Current;
        }
        while (await stream.MoveNextAsync());
    }

    private static async Task<(IAsyncEnumerator<ChatResponseUpdate>, bool)> OpenAsync(IAsyncEnumerable<ChatResponseUpdate> source, CancellationToken cancellationToken)
    {
        var enumerator = source.GetAsyncEnumerator(cancellationToken);
        try
        {
            // Reading the first update is what actually sends the request.
            return (enumerator, await enumerator.MoveNextAsync());
        }
        catch
        {
            await enumerator.DisposeAsync();
            throw;
        }
    }

    public static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: { } status } => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500,
        TimeoutRejectedException => true,
        TaskCanceledException { InnerException: TimeoutException } => true,
        IOException => true,
        _ => false,
    };

    private static bool ShouldFallBack(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && ex is HttpRequestException or TimeoutRejectedException or TaskCanceledException or IOException;

    /// <summary>
    /// Real SDKs expose Retry-After on their own exception types (OpenAI's ClientResultException,
    /// Azure's RequestFailedException...). Map them here. Tantrum stores the hint in Exception.Data.
    /// </summary>
    private static TimeSpan? TryGetRetryAfter(Exception? ex) =>
        ex?.Data["Retry-After"] is TimeSpan hint ? hint : null;
}
