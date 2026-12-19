using Microsoft.Extensions.Configuration;

namespace Tantrum.Configuration;

/// <summary>
/// The configuration shape of a chaos policy, usually bound from an appsettings section:
/// <code>
/// "Tantrum": {
///   "Enabled": true,
///   "Seed": 42,
///   "Rules": [
///     { "Fault": "RateLimited", "Probability": 0.05, "RetryAfter": "00:00:02" },
///     { "Fault": "Latency", "MinDelay": "00:00:00.200", "MaxDelay": "00:00:01.500" },
///     { "Fault": "MalformedJson", "Calls": [ 3, 7 ] }
///   ]
/// }
/// </code>
/// </summary>
public sealed class TantrumOptions
{
    /// <summary>Default configuration section name.</summary>
    public const string DefaultSectionName = "Tantrum";

    /// <summary>Master switch. A missing section counts as disabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Seed for reproducible runs. Random when omitted.</summary>
    public int? Seed { get; set; }

    /// <summary>The rules.</summary>
    public List<ChaosRuleOptions> Rules { get; set; } = [];

    /// <summary>Binds <paramref name="section"/> and converts it to a policy. A section that does not exist gives <see cref="ChaosPolicy.None"/>.</summary>
    public static ChaosPolicy LoadPolicy(IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        if (section is IConfigurationSection s && !s.Exists())
        {
            return ChaosPolicy.None;
        }

        var options = new TantrumOptions();
        section.Bind(options);
        return options.ToPolicy();
    }

    /// <summary>Validates the options and builds a policy.</summary>
    /// <exception cref="ChaosConfigurationException">When a rule is invalid.</exception>
    public ChaosPolicy ToPolicy()
    {
        var rules = new List<ChaosRule>();
        for (var i = 0; i < Rules.Count; i++)
        {
            try
            {
                rules.Add(Rules[i].ToRule());
            }
            catch (Exception ex) when (ex is ArgumentException or ChaosConfigurationException)
            {
                throw new ChaosConfigurationException($"Tantrum rule #{i} ({Rules[i].Fault}) is invalid: {ex.Message}", ex);
            }
        }

        return new ChaosPolicy(rules, Seed, Enabled);
    }
}

/// <summary>One rule in configuration form. Which properties matter depends on <see cref="Fault"/>.</summary>
public sealed class ChaosRuleOptions
{
    /// <summary>The fault to inject.</summary>
    public ChaosFaultKind Fault { get; set; }

    // ---- trigger ----

    /// <summary>Fire with this probability (0..1). Used when neither <see cref="Calls"/> nor <see cref="EveryNth"/> is set. Default 1.</summary>
    public double? Probability { get; set; }

    /// <summary>Fire on these 1-based call numbers.</summary>
    public int[]? Calls { get; set; }

    /// <summary>Fire on every n-th call.</summary>
    public int? EveryNth { get; set; }

    /// <summary>Only from this call number on.</summary>
    public int? FromCall { get; set; }

    /// <summary>Only up to this call number.</summary>
    public int? ToCall { get; set; }

    /// <summary>Limit to some operations, e.g. "GetStreamingResponse" or "Chat". Default: all.</summary>
    public ChaosOperations? Operations { get; set; }

    // ---- fault parameters ----

    /// <summary>For <see cref="ChaosFaultKind.HttpError"/>.</summary>
    public int? StatusCode { get; set; }

    /// <summary>Retry-After hint for 429/503/HttpError.</summary>
    public TimeSpan? RetryAfter { get; set; }

    /// <summary>Message for HttpError or Refusal.</summary>
    public string? Message { get; set; }

    /// <summary>Fixed latency, or how long Timeout waits before failing.</summary>
    public TimeSpan? Delay { get; set; }

    /// <summary>Jitter lower bound.</summary>
    public TimeSpan? MinDelay { get; set; }

    /// <summary>Jitter upper bound.</summary>
    public TimeSpan? MaxDelay { get; set; }

    /// <summary>Median latency for a percentile distribution.</summary>
    public TimeSpan? P50 { get; set; }

    /// <summary>95th percentile latency.</summary>
    public TimeSpan? P95 { get; set; }

    /// <summary>99th percentile latency.</summary>
    public TimeSpan? P99 { get; set; }

    /// <summary>Hang safety cap.</summary>
    public TimeSpan? SafetyCap { get; set; }

    /// <summary>TruncatedResponse: fraction of text to keep.</summary>
    public double? KeepFraction { get; set; }

    /// <summary>MalformedJson variant.</summary>
    public MalformedJsonVariant? Variant { get; set; }

    /// <summary>StreamInterrupted: updates to let through.</summary>
    public int? AfterUpdates { get; set; }

    /// <summary>StreamInterrupted: end quietly instead of throwing.</summary>
    public bool Silent { get; set; }

    /// <summary>UnknownTool: the made-up function name.</summary>
    public string? FunctionName { get; set; }

    /// <summary>MissingToolArguments: drop every argument.</summary>
    public bool RemoveAll { get; set; }

    /// <summary>DuplicateToolCall: keep the same call id.</summary>
    public bool ReuseCallId { get; set; }

    /// <summary>TokenUsageSpike multiplier.</summary>
    public double? Multiplier { get; set; }

    /// <summary>Converts to a <see cref="ChaosRule"/>.</summary>
    public ChaosRule ToRule()
    {
        ChaosTrigger trigger;
        if (Calls is { Length: > 0 })
        {
            trigger = ChaosTrigger.OnCalls(Calls);
        }
        else if (EveryNth is { } n)
        {
            trigger = ChaosTrigger.EveryNth(n);
        }
        else
        {
            trigger = Probability is { } p && p < 1 ? ChaosTrigger.Probability(p) : ChaosTrigger.Always;
            if (Probability is > 1 or < 0)
            {
                throw new ChaosConfigurationException("Probability must be between 0 and 1.");
            }
        }

        if (FromCall is not null || ToCall is not null)
        {
            trigger = ChaosTrigger.Between(FromCall ?? 1, ToCall, trigger);
        }

        return new ChaosRule(ToFault(), trigger, Operations ?? ChaosOperations.All);
    }

    private ChaosFault ToFault() => Fault switch
    {
        ChaosFaultKind.Latency => ChaosFault.Latency(ToLatency()),
        ChaosFaultKind.RateLimited => ChaosFault.RateLimited(RetryAfter),
        ChaosFaultKind.ServerError => ChaosFault.ServerError(),
        ChaosFaultKind.ServiceUnavailable => ChaosFault.ServiceUnavailable(RetryAfter),
        ChaosFaultKind.ContextLengthExceeded => ChaosFault.ContextLengthExceeded(),
        ChaosFaultKind.HttpError => ChaosFault.HttpError(
            StatusCode ?? throw new ChaosConfigurationException("HttpError needs a StatusCode."), RetryAfter, Message),
        ChaosFaultKind.Timeout => ChaosFault.Timeout(Delay),
        ChaosFaultKind.Hang => ChaosFault.Hang(SafetyCap),
        ChaosFaultKind.TruncatedResponse => ChaosFault.TruncatedResponse(KeepFraction),
        ChaosFaultKind.MalformedJson => ChaosFault.MalformedJson(Variant),
        ChaosFaultKind.StreamInterrupted => ChaosFault.StreamInterrupted(AfterUpdates, Silent),
        ChaosFaultKind.EmptyResponse => ChaosFault.EmptyResponse(),
        ChaosFaultKind.ContentFiltered => ChaosFault.ContentFiltered(),
        ChaosFaultKind.Refusal => ChaosFault.Refusal(Message),
        ChaosFaultKind.InvalidToolArguments => ChaosFault.InvalidToolArguments(),
        ChaosFaultKind.MissingToolArguments => ChaosFault.MissingToolArguments(RemoveAll),
        ChaosFaultKind.UnknownTool => ChaosFault.UnknownTool(FunctionName),
        ChaosFaultKind.DuplicateToolCall => ChaosFault.DuplicateToolCall(ReuseCallId),
        ChaosFaultKind.TokenUsageSpike => ChaosFault.TokenUsageSpike(Multiplier ?? 25),
        _ => throw new ChaosConfigurationException($"Unknown fault '{Fault}'."),
    };

    private LatencyDistribution ToLatency()
    {
        if (P50 is { } p50)
        {
            return LatencyDistribution.Percentiles(p50, P95 ?? p50, P99 ?? P95 ?? p50);
        }

        if (MinDelay is not null || MaxDelay is not null)
        {
            return LatencyDistribution.Jitter(MinDelay ?? TimeSpan.Zero,
                MaxDelay ?? throw new ChaosConfigurationException("Latency jitter needs MaxDelay."));
        }

        return LatencyDistribution.Fixed(Delay
            ?? throw new ChaosConfigurationException("Latency needs Delay, MinDelay/MaxDelay or P50/P95/P99."));
    }
}

/// <summary>Thrown when a Tantrum configuration section cannot be turned into a policy.</summary>
public sealed class ChaosConfigurationException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ChaosConfigurationException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}
