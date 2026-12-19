namespace Tantrum;

/// <summary>A fault paired with the trigger that decides when it fires.</summary>
/// <param name="Fault">What goes wrong.</param>
/// <param name="Trigger">When it goes wrong.</param>
/// <param name="Operations">Which operations the rule applies to.</param>
public sealed record ChaosRule(ChaosFault Fault, ChaosTrigger Trigger, ChaosOperations Operations = ChaosOperations.All)
{
    /// <inheritdoc />
    public override string ToString() => $"{Fault} @ {Trigger}" + (Operations == ChaosOperations.All ? "" : $" [{Operations}]");
}

/// <summary>
/// An immutable set of chaos rules plus the seed that makes them reproducible.
/// The same seed and the same sequence of calls always produce the same faults.
/// </summary>
public sealed class ChaosPolicy
{
    /// <summary>Creates a policy.</summary>
    public ChaosPolicy(IEnumerable<ChaosRule> rules, int? seed = null, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(rules);
        Rules = [.. rules];
        Seed = seed ?? Random.Shared.Next();
        Enabled = enabled;
    }

    /// <summary>The rules, evaluated in order on every call.</summary>
    public IReadOnlyList<ChaosRule> Rules { get; }

    /// <summary>The seed. When none was given a random one is picked and kept here so a failing run can be replayed.</summary>
    public int Seed { get; }

    /// <summary>When false the decorator passes every call straight through.</summary>
    public bool Enabled { get; }

    /// <summary>A policy that injects nothing.</summary>
    public static ChaosPolicy None { get; } = new([], 0, enabled: false);

    /// <summary>Starts a fluent builder.</summary>
    public static ChaosPolicyBuilder Create(int? seed = null) => new ChaosPolicyBuilder().WithSeed(seed);

    /// <inheritdoc />
    public override string ToString() =>
        $"seed {Seed}, {(Enabled ? "enabled" : "disabled")}: " + string.Join("; ", Rules);
}

/// <summary>Supplies the policy currently in force. Lets configuration-backed policies change without rebuilding the client.</summary>
public interface IChaosPolicySource
{
    /// <summary>The policy to use for the next call.</summary>
    ChaosPolicy Current { get; }
}

internal sealed class StaticChaosPolicySource(ChaosPolicy policy) : IChaosPolicySource
{
    public ChaosPolicy Current { get; } = policy;
}
