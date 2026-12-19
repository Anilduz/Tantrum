namespace Tantrum;

internal sealed class LatencyFault(LatencyDistribution distribution) : ChaosFault(ChaosFaultKind.Latency)
{
    public LatencyDistribution Distribution { get; } = distribution;

    internal override FaultPhase Phase => FaultPhase.BeforeCall;

    internal override async ValueTask BeforeCallAsync(ChaosCall call, Random rng, CancellationToken cancellationToken)
    {
        var delay = Distribution.Sample(rng);
        call.RecordFault(this, $"+{delay.TotalMilliseconds:0} ms ({Distribution})", delay);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, call.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    public override string ToString() => $"Latency({Distribution})";
}

internal sealed class HttpErrorFault(ChaosFaultKind kind, int statusCode, TimeSpan? retryAfter, string? errorCode, string message)
    : ChaosFault(kind)
{
    public int StatusCode { get; } = statusCode;

    public TimeSpan? RetryAfter { get; } = retryAfter;

    internal override FaultPhase Phase => FaultPhase.BeforeCall;

    internal override ValueTask BeforeCallAsync(ChaosCall call, Random rng, CancellationToken cancellationToken)
    {
        var detail = RetryAfter is { } ra
            ? $"HTTP {StatusCode}, Retry-After {ra.TotalSeconds:0.###} s"
            : $"HTTP {StatusCode}";
        call.RecordFault(this, detail, retryAfter: RetryAfter);
        throw new ChaosHttpException(Kind, StatusCode, $"[Tantrum] {message} (HTTP {StatusCode})", RetryAfter, errorCode);
    }

    public override string ToString() => $"{Kind}(HTTP {StatusCode})";
}

internal sealed class TimeoutFault(TimeSpan after) : ChaosFault(ChaosFaultKind.Timeout)
{
    public TimeSpan After { get; } = after;

    internal override FaultPhase Phase => FaultPhase.BeforeCall;

    internal override async ValueTask BeforeCallAsync(ChaosCall call, Random rng, CancellationToken cancellationToken)
    {
        call.RecordFault(this, $"timeout after {After.TotalMilliseconds:0} ms", After);
        if (After > TimeSpan.Zero)
        {
            await Task.Delay(After, call.TimeProvider, cancellationToken).ConfigureAwait(false);
        }

        throw CreateTimeoutException(After);
    }

    internal static TaskCanceledException CreateTimeoutException(TimeSpan elapsed)
    {
        // Same shape HttpClient uses when its Timeout elapses.
        var ex = new TaskCanceledException(
            $"[Tantrum] The request was canceled due to the configured HttpClient.Timeout of {elapsed.TotalSeconds:0.###} seconds elapsing.",
            new TimeoutException("The operation was canceled."));
        ex.Data[ChaosHttpException.FaultDataKey] = ChaosFaultKind.Timeout;
        return ex;
    }
}

internal sealed class HangFault(TimeSpan safetyCap) : ChaosFault(ChaosFaultKind.Hang)
{
    public TimeSpan SafetyCap { get; } = safetyCap;

    internal override FaultPhase Phase => FaultPhase.BeforeCall;

    internal override async ValueTask BeforeCallAsync(ChaosCall call, Random rng, CancellationToken cancellationToken)
    {
        call.RecordFault(this, $"hang (cap {SafetyCap.TotalSeconds:0.###} s)");
        await Task.Delay(SafetyCap, call.TimeProvider, cancellationToken).ConfigureAwait(false);
        var ex = TimeoutFault.CreateTimeoutException(SafetyCap);
        ex.Data[ChaosHttpException.FaultDataKey] = ChaosFaultKind.Hang;
        throw ex;
    }
}
