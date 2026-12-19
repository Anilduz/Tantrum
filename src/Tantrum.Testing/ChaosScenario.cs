using Microsoft.Extensions.AI;

namespace Tantrum.Testing;

/// <summary>
/// One chaos experiment in a test: wrap the clients your code uses, run the code,
/// then assert how it coped. Every wrapped client shares one seed and one journal,
/// and every assertion failure prints both so the run can be replayed.
/// </summary>
/// <example>
/// <code>
/// var scenario = new ChaosScenario(seed: 7);
/// var primary = scenario.Wrap(new FakeChatClient("hi"), "primary",
///     chaos => chaos.Inject(ChaosFault.RateLimited(TimeSpan.FromMilliseconds(20))).OnCalls(1, 2));
/// var app = new MyApp(primary);
///
/// await scenario.RunAsync(() => app.AskAsync("hello"));
///
/// scenario.AssertSurvived();
/// scenario.AssertRetriedWithBackoff("primary", minAttempts: 3);
/// </code>
/// </example>
public sealed class ChaosScenario
{
    private static readonly TimeSpan TimerSlack = TimeSpan.FromMilliseconds(5);
    private Exception? _runException;
    private int _runs;

    /// <summary>Creates a scenario.</summary>
    public ChaosScenario(int seed = 1234, TimeProvider? timeProvider = null)
    {
        Seed = seed;
        TimeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The seed shared by every wrapped client.</summary>
    public int Seed { get; }

    /// <summary>The clock used for delays and timestamps.</summary>
    public TimeProvider TimeProvider { get; }

    /// <summary>Every call and fault in this scenario.</summary>
    public ChaosJournal Journal { get; } = new();

    /// <summary>The exception that escaped the last <see cref="RunAsync(Func{Task})"/>, if any.</summary>
    public Exception? RunException => _runException;

    /// <summary>Wraps a chat client. <paramref name="name"/> identifies it in assertions.</summary>
    public ChaosChatClient Wrap(IChatClient inner, string name = "default", Action<ChaosPolicyBuilder>? chaos = null) =>
        new(inner, BuildPolicy(chaos), Options(name));

    /// <summary>Wraps an embedding generator.</summary>
    public ChaosEmbeddingGenerator<TInput, TEmbedding> Wrap<TInput, TEmbedding>(
        IEmbeddingGenerator<TInput, TEmbedding> inner, string name = "embeddings", Action<ChaosPolicyBuilder>? chaos = null)
        where TEmbedding : Embedding =>
        new(inner, BuildPolicy(chaos), Options(name));

    /// <summary>Runs the code under test and keeps any exception for later assertions instead of throwing it.</summary>
    public async Task RunAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Interlocked.Increment(ref _runs);
        try
        {
            await action().ConfigureAwait(false);
            _runException = null;
        }
        catch (Exception ex)
        {
            _runException = ex;
        }
    }

    /// <summary>Runs the code under test and returns its result, or default when it threw.</summary>
    public async Task<T?> RunAsync<T>(Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        T? result = default;
        await RunAsync(async () => result = await action().ConfigureAwait(false)).ConfigureAwait(false);
        return result;
    }

    /// <summary>The last run finished without an exception.</summary>
    public void AssertSurvived()
    {
        EnsureRan();
        if (_runException is not null)
        {
            Fail($"Expected the code to survive the chaos, but it threw {_runException.GetType().Name}: {_runException.Message}", _runException);
        }
    }

    /// <summary>The last run threw. Returns the exception for further checks.</summary>
    public Exception AssertCrashed()
    {
        EnsureRan();
        return _runException ?? Fail<Exception>("Expected the code to fail under chaos, but it completed normally.");
    }

    /// <summary>A fault of <paramref name="kind"/> was injected (exactly <paramref name="times"/> times when given).</summary>
    public void AssertFaultInjected(ChaosFaultKind kind, int? times = null, string? client = null)
    {
        var count = Journal.Faults.Count(f => f.Kind == kind && (client is null || f.ClientName == client));
        if (times is { } expected ? count != expected : count == 0)
        {
            Fail($"Expected {(times is { } t ? $"{t}" : "at least one")} {kind} fault{(client is null ? "" : $" on '{client}'")}, found {count}.");
        }
    }

    /// <summary>A fault of <paramref name="kind"/> was injected and the code still finished without an exception.</summary>
    public void AssertHandled(ChaosFaultKind kind)
    {
        AssertFaultInjected(kind);
        AssertSurvived();
    }

    /// <summary>
    /// After a call hit a fault, the code tried again on the same client, waited at least
    /// <paramref name="minDelay"/> (default 1 ms) between attempts and made at least <paramref name="minAttempts"/> attempts.
    /// With <paramref name="increasingDelays"/>, each wait must be at least as long as the previous one.
    /// </summary>
    public void AssertRetriedWithBackoff(string? client = null, int minAttempts = 2, TimeSpan? minDelay = null, bool increasingDelays = false)
    {
        var calls = CallsOf(client);
        var first = calls.FindIndex(IsFaulted);
        if (first < 0)
        {
            Fail($"No call{Describe(client)} hit a fault, so there was nothing to retry.");
        }

        var attempts = calls.Count - first;
        if (attempts < minAttempts)
        {
            Fail($"Expected at least {minAttempts} attempts{Describe(client)} starting at call #{calls[first].CallNumber}, found {attempts}.");
        }

        var floor = minDelay ?? TimeSpan.FromMilliseconds(1);
        TimeSpan? previous = null;
        for (var i = first; i < calls.Count - 1; i++)
        {
            if (!IsFaulted(calls[i]))
            {
                continue;
            }

            var gap = Gap(calls[i], calls[i + 1]);
            if (gap + TimerSlack < floor || gap <= TimeSpan.Zero)
            {
                Fail($"Call #{calls[i + 1].CallNumber}{Describe(client)} started {gap.TotalMilliseconds:0.#} ms after call #{calls[i].CallNumber} failed; expected a backoff of at least {floor.TotalMilliseconds:0.#} ms.");
            }

            if (increasingDelays && previous is { } p && gap + TimerSlack < p)
            {
                Fail($"Backoff shrank from {p.TotalMilliseconds:0.#} ms to {gap.TotalMilliseconds:0.#} ms before call #{calls[i + 1].CallNumber}.");
            }

            previous = gap;
        }
    }

    /// <summary>Every 429/503 that carried a Retry-After hint was followed by a wait at least that long before the next call on the same client.</summary>
    public void AssertHonoredRetryAfter(string? client = null)
    {
        var calls = CallsOf(client);
        var checkedAny = false;
        for (var i = 0; i < calls.Count - 1; i++)
        {
            var hint = calls[i].Faults.Select(f => f.RetryAfter).FirstOrDefault(r => r is not null);
            if (hint is not { } retryAfter)
            {
                continue;
            }

            checkedAny = true;
            var gap = Gap(calls[i], calls[i + 1]);
            if (gap + TimerSlack < retryAfter)
            {
                Fail($"Call #{calls[i].CallNumber}{Describe(client)} said Retry-After {retryAfter.TotalMilliseconds:0} ms, but call #{calls[i + 1].CallNumber} came {gap.TotalMilliseconds:0.#} ms later.");
            }
        }

        if (!checkedAny)
        {
            Fail($"No call{Describe(client)} received a Retry-After hint and was followed by another call.");
        }
    }

    /// <summary>
    /// After <paramref name="primaryClient"/> (or any other client) hit a fault, the code called
    /// <paramref name="fallbackClient"/>.
    /// </summary>
    public void AssertFellBackTo(string fallbackClient, string? primaryClient = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(fallbackClient);
        var fallbackCalls = Journal.CallsFor(fallbackClient);
        if (fallbackCalls.Count == 0)
        {
            Fail($"The fallback client '{fallbackClient}' was never called.");
        }

        var faultedPrimary = Journal.Calls
            .Where(c => c.ClientName != fallbackClient && (primaryClient is null || c.ClientName == primaryClient))
            .Where(IsFaulted)
            .ToList();
        if (faultedPrimary.Count == 0)
        {
            Fail($"'{fallbackClient}' was called, but no {(primaryClient is null ? "other client" : $"call on '{primaryClient}'")} hit a fault first.");
        }

        var firstFallback = fallbackCalls[0].StartedAt;
        if (!faultedPrimary.Any(c => (c.EndedAt ?? c.StartedAt) <= firstFallback + TimerSlack))
        {
            Fail($"'{fallbackClient}' was called before the primary failed.");
        }
    }

    /// <summary>The client named <paramref name="client"/> was called exactly <paramref name="times"/> times.</summary>
    public void AssertCallCount(string client, int times)
    {
        var count = Journal.CallsFor(client).Count;
        if (count != times)
        {
            Fail($"Expected {times} call(s) on '{client}', found {count}.");
        }
    }

    private static bool IsFaulted(ChaosCallRecord call) => call.Faults.Any(f => f.Kind != ChaosFaultKind.Latency);

    private static TimeSpan Gap(ChaosCallRecord failed, ChaosCallRecord next) => next.StartedAt - (failed.EndedAt ?? failed.StartedAt);

    private static string Describe(string? client) => client is null ? "" : $" on '{client}'";

    private List<ChaosCallRecord> CallsOf(string? client)
    {
        var calls = client is null ? Journal.Calls : Journal.CallsFor(client);
        if (client is null && calls.Select(c => c.ClientName).Distinct().Count() > 1)
        {
            Fail("Several clients are wrapped in this scenario; pass the client name.");
        }

        return [.. calls.OrderBy(c => c.StartedAt).ThenBy(c => c.CallNumber)];
    }

    private ChaosPolicy BuildPolicy(Action<ChaosPolicyBuilder>? chaos)
    {
        var builder = ChaosPolicy.Create(Seed);
        chaos?.Invoke(builder);
        return builder.Build();
    }

    private ChaosClientOptions Options(string name) => new()
    {
        Name = name,
        Journal = Journal,
        TimeProvider = TimeProvider,
    };

    private void EnsureRan()
    {
        if (Volatile.Read(ref _runs) == 0)
        {
            Fail("Call RunAsync before asserting on the outcome.");
        }
    }

    private void Fail(string message, Exception? inner = null) => Fail<object>(message, inner);

    private T Fail<T>(string message, Exception? inner = null) =>
        throw new ChaosAssertionException($"{message}{Environment.NewLine}Seed: {Seed}{Environment.NewLine}Journal:{Environment.NewLine}{Journal}", inner);
}

/// <summary>Thrown by <see cref="ChaosScenario"/> assertions. Test frameworks report it as a failure.</summary>
public sealed class ChaosAssertionException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ChaosAssertionException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}
