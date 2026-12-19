namespace Tantrum;

/// <summary>How long an injected delay lasts.</summary>
public abstract class LatencyDistribution
{
    private protected LatencyDistribution()
    {
    }

    /// <summary>Draws one delay.</summary>
    public abstract TimeSpan Sample(Random random);

    /// <summary>Always the same delay.</summary>
    public static LatencyDistribution Fixed(TimeSpan delay)
    {
        Guard(delay, nameof(delay));
        return new FixedLatency(delay);
    }

    /// <summary>A uniformly random delay between <paramref name="min"/> and <paramref name="max"/>.</summary>
    public static LatencyDistribution Jitter(TimeSpan min, TimeSpan max)
    {
        Guard(min, nameof(min));
        Guard(max, nameof(max));
        if (max < min)
        {
            throw new ArgumentException("max must be greater than or equal to min.", nameof(max));
        }

        return new UniformLatency(min, max);
    }

    /// <summary>
    /// A long-tailed delay shaped by percentiles, the way provider dashboards report latency.
    /// Half the calls are faster than <paramref name="p50"/>, 95% faster than <paramref name="p95"/>
    /// and 99% faster than <paramref name="p99"/>; the slowest 1% land between p99 and 1.5×p99.
    /// </summary>
    public static LatencyDistribution Percentiles(TimeSpan p50, TimeSpan p95, TimeSpan p99)
    {
        Guard(p50, nameof(p50));
        if (p95 < p50 || p99 < p95)
        {
            throw new ArgumentException("Percentiles must satisfy p50 <= p95 <= p99.");
        }

        return new PercentileLatency(p50, p95, p99);
    }

    private static void Guard(TimeSpan value, string name)
    {
        if (value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(name, value, "Latency cannot be negative.");
        }
    }

    private sealed class FixedLatency(TimeSpan delay) : LatencyDistribution
    {
        public override TimeSpan Sample(Random random) => delay;

        public override string ToString() => $"fixed {delay.TotalMilliseconds:0} ms";
    }

    private sealed class UniformLatency(TimeSpan min, TimeSpan max) : LatencyDistribution
    {
        public override TimeSpan Sample(Random random) =>
            min + TimeSpan.FromTicks((long)((max - min).Ticks * random.NextDouble()));

        public override string ToString() => $"jitter {min.TotalMilliseconds:0}-{max.TotalMilliseconds:0} ms";
    }

    private sealed class PercentileLatency(TimeSpan p50, TimeSpan p95, TimeSpan p99) : LatencyDistribution
    {
        public override TimeSpan Sample(Random random)
        {
            // Piecewise linear inverse CDF through (0, 0.5*p50), (0.5, p50), (0.95, p95), (0.99, p99), (1, 1.5*p99).
            ReadOnlySpan<double> q = [0, 0.5, 0.95, 0.99, 1.0];
            ReadOnlySpan<double> v = [p50.Ticks * 0.5, p50.Ticks, p95.Ticks, p99.Ticks, p99.Ticks * 1.5];
            var u = random.NextDouble();
            for (var i = 1; i < q.Length; i++)
            {
                if (u <= q[i])
                {
                    var t = (u - q[i - 1]) / (q[i] - q[i - 1]);
                    return TimeSpan.FromTicks((long)(v[i - 1] + t * (v[i] - v[i - 1])));
                }
            }

            return TimeSpan.FromTicks((long)v[^1]);
        }

        public override string ToString() =>
            $"p50 {p50.TotalMilliseconds:0} ms / p95 {p95.TotalMilliseconds:0} ms / p99 {p99.TotalMilliseconds:0} ms";
    }
}
