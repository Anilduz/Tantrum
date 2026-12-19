using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tantrum;

internal sealed class ChaosEngine
{
    private readonly IChaosPolicySource _source;
    private int _callCount;

    public ChaosEngine(IChaosPolicySource source, ChaosClientOptions? options)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        Options = options ?? new ChaosClientOptions();
    }

    public ChaosClientOptions Options { get; }

    public ChaosPolicy Policy => _source.Current;

    public int CallCount => Volatile.Read(ref _callCount);

    public ChaosCall Begin(ChaosOperation operation)
    {
        var policy = _source.Current;
        var callNumber = Interlocked.Increment(ref _callCount);
        var selected = new List<(ChaosFault Fault, Random Rng)>();
        if (policy.Enabled)
        {
            for (var i = 0; i < policy.Rules.Count; i++)
            {
                var rule = policy.Rules[i];
                if ((rule.Operations & operation.ToFlag()) == 0
                    || (operation == ChaosOperation.GenerateEmbeddings && !rule.Fault.SupportsEmbeddings))
                {
                    continue;
                }

                var rng = new Random(DeriveSeed(policy.Seed, callNumber, i));
                if (rule.Trigger.ShouldFire(callNumber, rng))
                {
                    selected.Add((rule.Fault, rng));
                }
            }
        }

        return new ChaosCall(this, callNumber, operation, selected);
    }

    /// <summary>SplitMix64-style mix so every (seed, call, rule) triple gets an independent, stable stream.</summary>
    internal static int DeriveSeed(int seed, int callNumber, int ruleIndex)
    {
        unchecked
        {
            var z = (ulong)(uint)seed * 0x9E3779B97F4A7C15UL
                ^ (ulong)callNumber * 0xBF58476D1CE4E5B9UL
                ^ ((ulong)ruleIndex + 1) * 0x94D049BB133111EBUL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return (int)(z & 0x7FFFFFFF);
        }
    }
}

internal sealed class ChaosCall
{
    private readonly ChaosEngine _engine;
    private readonly List<(ChaosFault Fault, Random Rng)> _selected;
    private readonly Activity? _activity;
    private int _completed;

    public ChaosCall(ChaosEngine engine, int callNumber, ChaosOperation operation, List<(ChaosFault, Random)> selected)
    {
        _engine = engine;
        _selected = selected;
        CallNumber = callNumber;
        Operation = operation;
        Record = new ChaosCallRecord(ClientName, callNumber, operation, TimeProvider.GetUtcNow());
        engine.Options.Journal?.AddCall(Record);

        var tags = new TagList
        {
            { "tantrum.client", ClientName },
            { "tantrum.operation", operation.ToString() },
        };
        ChaosTelemetry.Calls.Add(1, tags);

        if (selected.Count > 0)
        {
            _activity = ChaosTelemetry.Source.StartActivity("tantrum " + operation, ActivityKind.Internal);
            _activity?.SetTag("tantrum.client", ClientName);
            _activity?.SetTag("tantrum.call", callNumber);
            _activity?.SetTag("tantrum.seed", engine.Policy.Seed);
        }
    }

    public int CallNumber { get; }

    public ChaosOperation Operation { get; }

    public string ClientName => _engine.Options.Name;

    public TimeProvider TimeProvider => _engine.Options.TimeProvider;

    public ChaosCallRecord Record { get; }

    public bool HasResponseFaults => _selected.Any(s => s.Fault.Phase == FaultPhase.Response);

    public (StreamInterruptedFault Fault, Random Rng)? StreamFault =>
        _selected.FirstOrDefault(s => s.Fault is StreamInterruptedFault) is { Fault: StreamInterruptedFault f } s2
            ? (f, s2.Rng)
            : null;

    public async ValueTask BeforeCallAsync(CancellationToken cancellationToken)
    {
        foreach (var (fault, rng) in _selected)
        {
            if (fault.Phase == FaultPhase.BeforeCall)
            {
                await fault.BeforeCallAsync(this, rng, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public void ApplyResponseFaults(ChatResponse response)
    {
        foreach (var (fault, rng) in _selected)
        {
            if (fault.Phase == FaultPhase.Response && fault.Mutate(response, rng) is { } detail)
            {
                RecordFault(fault, detail);
            }
        }
    }

    public void RecordFault(ChaosFault fault, string detail, TimeSpan? delay = null, TimeSpan? retryAfter = null)
    {
        var now = TimeProvider.GetUtcNow();
        var record = _engine.Options.Journal?.AddFault(Record, fault.Kind, detail, now, delay, retryAfter)
            ?? new ChaosFaultRecord(0, ClientName, CallNumber, Operation, fault.Kind, detail, now, delay, retryAfter);
        Record.AddFault(record);

        var tags = new TagList
        {
            { "tantrum.fault.kind", fault.Kind.ToString() },
            { "tantrum.operation", Operation.ToString() },
            { "tantrum.client", ClientName },
        };
        ChaosTelemetry.Faults.Add(1, tags);
        if (delay is { } d)
        {
            ChaosTelemetry.InjectedDelay.Record(d.TotalMilliseconds, tags);
        }

        var eventTags = new ActivityTagsCollection
        {
            ["tantrum.fault.kind"] = fault.Kind.ToString(),
            ["tantrum.fault.detail"] = detail,
            ["tantrum.call"] = CallNumber,
            ["tantrum.client"] = ClientName,
        };
        (_activity ?? Activity.Current)?.AddEvent(new ActivityEvent(ChaosTelemetry.FaultEventName, now, eventTags));

        _engine.Options.Logger?.LogWarning(
            "Tantrum injected {FaultKind} into {Operation} call #{CallNumber} on {Client}: {Detail}",
            fault.Kind, Operation, CallNumber, ClientName, detail);
    }

    public void Succeeded() => Complete(ChaosCallOutcome.Succeeded, null);

    public void Failed(Exception exception, CancellationToken cancellationToken) =>
        Complete(exception is OperationCanceledException && cancellationToken.IsCancellationRequested
            ? ChaosCallOutcome.Canceled
            : ChaosCallOutcome.Failed, exception);

    public void Abandoned() => Complete(ChaosCallOutcome.Canceled, null);

    private void Complete(ChaosCallOutcome outcome, Exception? exception)
    {
        if (Interlocked.Exchange(ref _completed, 1) == 1)
        {
            return;
        }

        Record.Complete(outcome, TimeProvider.GetUtcNow(), exception);
        if (_activity is not null)
        {
            if (exception is not null)
            {
                _activity.SetStatus(ActivityStatusCode.Error, exception.Message);
            }

            _activity.Dispose();
        }
    }
}
