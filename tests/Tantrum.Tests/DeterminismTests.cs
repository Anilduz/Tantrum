namespace Tantrum.Tests;

public class DeterminismTests
{
    private static ChaosPolicy Mixed(int seed) => ChaosPolicy.Create(seed)
        .Inject(ChaosFault.RateLimited()).WithProbability(0.2)
        .Inject(ChaosFault.MalformedJson()).WithProbability(0.3)
        .Inject(ChaosFault.TruncatedResponse()).WithProbability(0.1)
        .Build();

    private static async Task<List<string>> Run(ChaosPolicy policy, int calls)
    {
        var client = FakeChatClient.Json(new Weather("Izmir", 31)).WithChaos(policy, o => o.Journal = new ChaosJournal());
        var trace = new List<string>();
        for (var i = 0; i < calls; i++)
        {
            try
            {
                trace.Add((await client.GetResponseAsync(TestSupport.Prompt)).Text);
            }
            catch (ChaosHttpException ex)
            {
                trace.Add(ex.StatusCode.ToString()!);
            }
        }

        return trace;
    }

    [Fact]
    public async Task Same_seed_replays_the_exact_same_faults()
    {
        var first = await Run(Mixed(2026), 200);
        var second = await Run(Mixed(2026), 200);

        Assert.Equal(first, second);
    }

    [Fact]
    public async Task Different_seeds_give_different_runs()
    {
        var first = await Run(Mixed(1), 200);
        var second = await Run(Mixed(2), 200);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task Probability_is_respected_over_many_calls()
    {
        var client = new FakeChatClient().WithChaos(ChaosPolicy.Create(99).Inject(ChaosFault.ServerError()).WithProbability(0.25).Build());
        var failures = 0;
        for (var i = 0; i < 2000; i++)
        {
            try
            {
                await client.GetResponseAsync(TestSupport.Prompt);
            }
            catch (ChaosHttpException)
            {
                failures++;
            }
        }

        Assert.InRange(failures / 2000.0, 0.22, 0.28);
    }

    [Fact]
    public async Task Each_call_number_behaves_the_same_even_when_calls_run_concurrently()
    {
        static async Task<SortedDictionary<int, string>> Map(bool parallel)
        {
            var journal = new ChaosJournal();
            var client = FakeChatClient.Json(new Weather("Izmir", 31)).WithChaos(Mixed(5), o => o.Journal = journal);
            async Task One()
            {
                try
                {
                    await client.GetResponseAsync(TestSupport.Prompt);
                }
                catch (ChaosHttpException)
                {
                }
            }

            if (parallel)
            {
                await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => Task.Run(One)));
            }
            else
            {
                for (var i = 0; i < 100; i++)
                {
                    await One();
                }
            }

            return new SortedDictionary<int, string>(journal.Calls.ToDictionary(
                c => c.CallNumber, c => string.Join(",", c.Faults.Select(f => $"{f.Kind}:{f.Detail}"))));
        }

        Assert.Equal(await Map(parallel: false), await Map(parallel: true));
    }

    [Fact]
    public void Derived_seeds_are_independent_per_call_and_rule()
    {
        var seeds = new HashSet<int>();
        for (var call = 1; call <= 100; call++)
        {
            for (var rule = 0; rule < 10; rule++)
            {
                seeds.Add(ChaosEngine.DeriveSeed(42, call, rule));
            }
        }

        Assert.True(seeds.Count > 990);
        Assert.Equal(ChaosEngine.DeriveSeed(42, 7, 1), ChaosEngine.DeriveSeed(42, 7, 1));
    }
}
