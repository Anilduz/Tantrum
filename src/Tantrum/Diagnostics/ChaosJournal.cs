using System.Text;

namespace Tantrum;

/// <summary>One injected fault.</summary>
/// <param name="Sequence">Global order across all clients sharing the journal.</param>
/// <param name="ClientName">Name of the decorated client.</param>
/// <param name="CallNumber">1-based call number on that client.</param>
/// <param name="Operation">The operation the fault hit.</param>
/// <param name="Kind">The fault kind.</param>
/// <param name="Detail">Human-readable detail, e.g. "HTTP 429, Retry-After 2 s".</param>
/// <param name="Timestamp">When it was injected.</param>
/// <param name="Delay">Injected delay, for latency and timeout faults.</param>
/// <param name="RetryAfter">Retry-After hint sent with HTTP-style faults.</param>
public sealed record ChaosFaultRecord(
    long Sequence,
    string ClientName,
    int CallNumber,
    ChaosOperation Operation,
    ChaosFaultKind Kind,
    string Detail,
    DateTimeOffset Timestamp,
    TimeSpan? Delay = null,
    TimeSpan? RetryAfter = null)
{
    /// <inheritdoc />
    public override string ToString() => $"#{CallNumber} {ClientName} {Operation}: {Kind} ({Detail})";
}

/// <summary>How a call through a chaos client ended.</summary>
public enum ChaosCallOutcome
{
    /// <summary>Still running (or a stream that was never fully read).</summary>
    InProgress,

    /// <summary>Returned a response.</summary>
    Succeeded,

    /// <summary>Threw an exception.</summary>
    Failed,

    /// <summary>Cancelled by the caller.</summary>
    Canceled,
}

/// <summary>One call through a chaos client, with the faults it received.</summary>
public sealed class ChaosCallRecord
{
    private readonly List<ChaosFaultRecord> _faults = [];

    internal ChaosCallRecord(string clientName, int callNumber, ChaosOperation operation, DateTimeOffset startedAt)
    {
        ClientName = clientName;
        CallNumber = callNumber;
        Operation = operation;
        StartedAt = startedAt;
    }

    /// <summary>Name of the decorated client.</summary>
    public string ClientName { get; }

    /// <summary>1-based call number on that client.</summary>
    public int CallNumber { get; }

    /// <summary>The operation.</summary>
    public ChaosOperation Operation { get; }

    /// <summary>When the call started.</summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>When the call finished (null while in progress).</summary>
    public DateTimeOffset? EndedAt { get; private set; }

    /// <summary>How the call ended.</summary>
    public ChaosCallOutcome Outcome { get; private set; }

    /// <summary>The exception that escaped the chaos client, if any.</summary>
    public Exception? Exception { get; private set; }

    /// <summary>Faults injected into this call.</summary>
    public IReadOnlyList<ChaosFaultRecord> Faults
    {
        get
        {
            lock (_faults)
            {
                return [.. _faults];
            }
        }
    }

    /// <summary>Whether a fault of <paramref name="kind"/> hit this call.</summary>
    public bool Has(ChaosFaultKind kind) => Faults.Any(f => f.Kind == kind);

    internal void AddFault(ChaosFaultRecord fault)
    {
        lock (_faults)
        {
            _faults.Add(fault);
        }
    }

    internal void Complete(ChaosCallOutcome outcome, DateTimeOffset endedAt, Exception? exception)
    {
        Outcome = outcome;
        EndedAt = endedAt;
        Exception = exception;
    }

    /// <inheritdoc />
    public override string ToString()
    {
        var faults = Faults;
        var faultText = faults.Count == 0 ? "no faults" : string.Join(", ", faults.Select(f => $"{f.Kind} ({f.Detail})"));
        var error = Exception is null ? "" : $" [{Exception.GetType().Name}]";
        return $"#{CallNumber} {ClientName} {Operation} @ {StartedAt:HH:mm:ss.fff}: {faultText} -> {Outcome}{error}";
    }
}

/// <summary>
/// In-memory log of every call and every injected fault. Share one journal between several
/// chaos clients (primary and fallback, say) to see the whole story in one place.
/// </summary>
public sealed class ChaosJournal
{
    private readonly List<ChaosCallRecord> _calls = [];
    private readonly List<ChaosFaultRecord> _faults = [];
    private long _sequence;

    /// <summary>Every call, in the order they started.</summary>
    public IReadOnlyList<ChaosCallRecord> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>Every injected fault, in order.</summary>
    public IReadOnlyList<ChaosFaultRecord> Faults
    {
        get
        {
            lock (_calls)
            {
                return [.. _faults];
            }
        }
    }

    /// <summary>Calls made through the client named <paramref name="clientName"/>.</summary>
    public IReadOnlyList<ChaosCallRecord> CallsFor(string clientName) =>
        Calls.Where(c => c.ClientName == clientName).ToList();

    /// <summary>How many faults of <paramref name="kind"/> were injected.</summary>
    public int Count(ChaosFaultKind kind) => Faults.Count(f => f.Kind == kind);

    /// <summary>Forgets everything.</summary>
    public void Clear()
    {
        lock (_calls)
        {
            _calls.Clear();
            _faults.Clear();
        }
    }

    internal void AddCall(ChaosCallRecord call)
    {
        lock (_calls)
        {
            _calls.Add(call);
        }
    }

    internal ChaosFaultRecord AddFault(ChaosCallRecord call, ChaosFaultKind kind, string detail, DateTimeOffset timestamp, TimeSpan? delay, TimeSpan? retryAfter)
    {
        lock (_calls)
        {
            var record = new ChaosFaultRecord(++_sequence, call.ClientName, call.CallNumber, call.Operation, kind, detail, timestamp, delay, retryAfter);
            _faults.Add(record);
            return record;
        }
    }

    /// <summary>A readable dump of all calls, handy in assertion messages.</summary>
    public override string ToString()
    {
        var calls = Calls;
        if (calls.Count == 0)
        {
            return "(no calls recorded)";
        }

        var sb = new StringBuilder();
        foreach (var call in calls)
        {
            sb.AppendLine(call.ToString());
        }

        return sb.ToString().TrimEnd();
    }
}
