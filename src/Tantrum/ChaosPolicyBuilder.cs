namespace Tantrum;

/// <summary>Fluent builder for <see cref="ChaosPolicy"/>.</summary>
/// <example>
/// <code>
/// var policy = ChaosPolicy.Create(seed: 42)
///     .Inject(ChaosFault.RateLimited(TimeSpan.FromSeconds(1))).OnCalls(1, 2)
///     .Inject(ChaosFault.Latency(LatencyDistribution.Jitter(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(300)))).Always()
///     .Inject(ChaosFault.MalformedJson()).WithProbability(0.1)
///     .Build();
/// </code>
/// </example>
public sealed class ChaosPolicyBuilder
{
    private readonly List<ChaosRule> _rules = [];
    private int? _seed;
    private bool _enabled = true;

    /// <summary>Sets the seed. Null picks a random one (recorded on the built policy).</summary>
    public ChaosPolicyBuilder WithSeed(int? seed)
    {
        _seed = seed;
        return this;
    }

    /// <summary>Turns the whole policy on or off.</summary>
    public ChaosPolicyBuilder Enabled(bool enabled = true)
    {
        _enabled = enabled;
        return this;
    }

    /// <summary>Adds a ready-made rule.</summary>
    public ChaosPolicyBuilder Add(ChaosRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        _rules.Add(rule);
        return this;
    }

    /// <summary>Starts a rule for <paramref name="fault"/>. Pick a trigger next; without one the rule fires on every call.</summary>
    public ChaosRuleBuilder Inject(ChaosFault fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        _rules.Add(new ChaosRule(fault, ChaosTrigger.Always));
        return new ChaosRuleBuilder(this, _rules.Count - 1);
    }

    /// <summary>
    /// Scripts calls one by one: step 0 is call 1, step 1 is call 2 and so on. A null step lets that call through.
    /// Calls after the script runs out are left alone.
    /// </summary>
    /// <example><c>.Script(ChaosFault.RateLimited(), null, ChaosFault.Timeout())</c> fails call 1, passes call 2 and times out call 3.</example>
    public ChaosPolicyBuilder Script(params ChaosFault?[] steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        for (var i = 0; i < steps.Length; i++)
        {
            if (steps[i] is { } fault)
            {
                _rules.Add(new ChaosRule(fault, ChaosTrigger.OnCalls(i + 1)));
            }
        }

        return this;
    }

    internal void Replace(int index, Func<ChaosRule, ChaosRule> update) => _rules[index] = update(_rules[index]);

    /// <summary>Builds the immutable policy.</summary>
    public ChaosPolicy Build() => new(_rules, _seed, _enabled);
}

/// <summary>Configures the rule most recently added with <see cref="ChaosPolicyBuilder.Inject"/>.</summary>
public sealed class ChaosRuleBuilder
{
    private readonly ChaosPolicyBuilder _parent;
    private readonly int _index;
    private int? _windowFrom;
    private int? _windowTo;

    internal ChaosRuleBuilder(ChaosPolicyBuilder parent, int index)
    {
        _parent = parent;
        _index = index;
    }

    /// <summary>Fire on every call.</summary>
    public ChaosPolicyBuilder Always() => Set(ChaosTrigger.Always);

    /// <summary>Fire with probability <paramref name="probability"/> (0..1).</summary>
    public ChaosPolicyBuilder WithProbability(double probability) => Set(ChaosTrigger.Probability(probability));

    /// <summary>Fire on these 1-based call numbers.</summary>
    public ChaosPolicyBuilder OnCalls(params int[] callNumbers) => Set(ChaosTrigger.OnCalls(callNumbers));

    /// <summary>Fire on the first call only.</summary>
    public ChaosPolicyBuilder Once() => Set(ChaosTrigger.OnCalls(1));

    /// <summary>Fire on every n-th call.</summary>
    public ChaosPolicyBuilder EveryNth(int n) => Set(ChaosTrigger.EveryNth(n));

    /// <summary>Fire using a custom trigger.</summary>
    public ChaosPolicyBuilder When(ChaosTrigger trigger) => Set(trigger ?? throw new ArgumentNullException(nameof(trigger)));

    /// <summary>Limits the rule to calls <paramref name="from"/>..<paramref name="to"/>. Combine with a trigger afterwards.</summary>
    public ChaosRuleBuilder Between(int from, int? to = null)
    {
        var windowed = ChaosTrigger.Between(from, to, ChaosTrigger.Always); // validates the range
        _windowFrom = from;
        _windowTo = to;
        _parent.Replace(_index, r => r with { Trigger = windowed });
        return this;
    }

    /// <summary>Limits the rule to some operations, e.g. streaming only.</summary>
    public ChaosRuleBuilder Only(ChaosOperations operations)
    {
        _parent.Replace(_index, r => r with { Operations = operations });
        return this;
    }

    /// <summary>Starts the next rule.</summary>
    public ChaosRuleBuilder Inject(ChaosFault fault) => _parent.Inject(fault);

    /// <summary>Builds the policy.</summary>
    public ChaosPolicy Build() => _parent.Build();

    private ChaosPolicyBuilder Set(ChaosTrigger trigger)
    {
        var effective = _windowFrom is { } from ? ChaosTrigger.Between(from, _windowTo, trigger) : trigger;
        _parent.Replace(_index, r => r with { Trigger = effective });
        return _parent;
    }
}
