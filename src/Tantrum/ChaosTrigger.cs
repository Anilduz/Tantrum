namespace Tantrum;

/// <summary>Decides on which calls a rule fires. Call numbers start at 1 and are counted per decorated client.</summary>
public abstract class ChaosTrigger
{
    private protected ChaosTrigger()
    {
    }

    /// <summary>Returns true when the rule fires on call <paramref name="callNumber"/>.</summary>
    /// <param name="callNumber">1-based call number.</param>
    /// <param name="random">A random source seeded from the policy seed, the call number and the rule index.</param>
    public abstract bool ShouldFire(int callNumber, Random random);

    /// <summary>Fires on every call.</summary>
    public static ChaosTrigger Always { get; } = new AlwaysTrigger();

    /// <summary>Fires with the given probability (0..1).</summary>
    public static ChaosTrigger Probability(double probability)
    {
        if (double.IsNaN(probability) || probability is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(probability), probability, "Probability must be between 0 and 1.");
        }

        return new ProbabilityTrigger(probability);
    }

    /// <summary>Fires on exactly these call numbers, e.g. <c>OnCalls(2, 5)</c>.</summary>
    public static ChaosTrigger OnCalls(params int[] callNumbers)
    {
        ArgumentNullException.ThrowIfNull(callNumbers);
        if (callNumbers.Length == 0 || callNumbers.Any(n => n < 1))
        {
            throw new ArgumentException("Call numbers start at 1 and at least one is required.", nameof(callNumbers));
        }

        return new CallsTrigger([.. callNumbers]);
    }

    /// <summary>Fires on every n-th call (n, 2n, 3n...).</summary>
    public static ChaosTrigger EveryNth(int n)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(n, 1);
        return new EveryNthTrigger(n);
    }

    /// <summary>Restricts another trigger to calls <paramref name="from"/>..<paramref name="to"/> (inclusive, <paramref name="to"/> may be null for open-ended).</summary>
    public static ChaosTrigger Between(int from, int? to, ChaosTrigger inner)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(from, 1);
        if (to < from)
        {
            throw new ArgumentException("to must be greater than or equal to from.", nameof(to));
        }

        return new WindowTrigger(from, to, inner ?? throw new ArgumentNullException(nameof(inner)));
    }

    private sealed class AlwaysTrigger : ChaosTrigger
    {
        public override bool ShouldFire(int callNumber, Random random) => true;

        public override string ToString() => "always";
    }

    private sealed class ProbabilityTrigger(double probability) : ChaosTrigger
    {
        public override bool ShouldFire(int callNumber, Random random) => random.NextDouble() < probability;

        public override string ToString() => $"p={probability:0.###}";
    }

    private sealed class CallsTrigger(HashSet<int> calls) : ChaosTrigger
    {
        public override bool ShouldFire(int callNumber, Random random) => calls.Contains(callNumber);

        public override string ToString() => $"calls {string.Join(",", calls.Order())}";
    }

    private sealed class EveryNthTrigger(int n) : ChaosTrigger
    {
        public override bool ShouldFire(int callNumber, Random random) => callNumber % n == 0;

        public override string ToString() => $"every {n} calls";
    }

    private sealed class WindowTrigger(int from, int? to, ChaosTrigger inner) : ChaosTrigger
    {
        public override bool ShouldFire(int callNumber, Random random)
        {
            // Always ask the inner trigger so it consumes randomness the same way inside and outside the window.
            var fires = inner.ShouldFire(callNumber, random);
            return fires && callNumber >= from && (to is null || callNumber <= to);
        }

        public override string ToString() => $"{inner} in calls {from}..{(to?.ToString() ?? "")}";
    }
}
