using System.Diagnostics;

namespace Tantrum.Tests;

public class LatencyTests
{
    [Fact]
    public async Task Fixed_latency_delays_the_call_and_is_recorded()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.Latency(TimeSpan.FromMilliseconds(60))).Always());

        var sw = Stopwatch.StartNew();
        var response = await client.GetResponseAsync(TestSupport.Prompt);
        sw.Stop();

        Assert.Equal("OK", response.Text);
        Assert.True(sw.ElapsedMilliseconds >= 55, $"took {sw.ElapsedMilliseconds} ms");
        var fault = Assert.Single(client.Journal!.Faults);
        Assert.Equal(ChaosFaultKind.Latency, fault.Kind);
        Assert.Equal(TimeSpan.FromMilliseconds(60), fault.Delay);
    }

    [Fact]
    public void Jitter_stays_within_bounds()
    {
        var distribution = LatencyDistribution.Jitter(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300));
        var rng = new Random(1);

        var samples = Enumerable.Range(0, 1000).Select(_ => distribution.Sample(rng).TotalMilliseconds).ToList();

        Assert.All(samples, s => Assert.InRange(s, 100, 300));
        Assert.InRange(samples.Average(), 180, 220);
    }

    [Fact]
    public void Percentile_distribution_matches_its_percentiles()
    {
        var distribution = LatencyDistribution.Percentiles(
            TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(2000), TimeSpan.FromMilliseconds(6000));
        var rng = new Random(7);

        var samples = Enumerable.Range(0, 20_000).Select(_ => distribution.Sample(rng).TotalMilliseconds).Order().ToList();

        Assert.InRange(samples[(int)(samples.Count * 0.50)], 360, 440);
        Assert.InRange(samples[(int)(samples.Count * 0.95)], 1800, 2200);
        Assert.InRange(samples[(int)(samples.Count * 0.99)], 5400, 6600);
        Assert.True(samples[^1] <= 9000);
    }

    [Fact]
    public void Invalid_distributions_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LatencyDistribution.Fixed(TimeSpan.FromMilliseconds(-1)));
        Assert.Throws<ArgumentException>(() => LatencyDistribution.Jitter(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentException>(() => LatencyDistribution.Percentiles(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Latency_respects_caller_cancellation()
    {
        var inner = new FakeChatClient();
        var client = TestSupport.Chaos(inner, c => c.Inject(ChaosFault.Latency(TimeSpan.FromSeconds(30))).Always());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetResponseAsync(TestSupport.Prompt, cancellationToken: cts.Token));

        Assert.Equal(0, inner.CallCount);
    }
}
