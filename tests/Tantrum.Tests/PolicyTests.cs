namespace Tantrum.Tests;

public class PolicyTests
{
    private static async Task<List<int>> FailedCalls(IChatClient client, int calls)
    {
        var failed = new List<int>();
        for (var i = 1; i <= calls; i++)
        {
            try
            {
                await client.GetResponseAsync(TestSupport.Prompt);
            }
            catch (ChaosHttpException)
            {
                failed.Add(i);
            }
        }

        return failed;
    }

    [Fact]
    public async Task OnCalls_fails_exactly_the_listed_calls()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.ServerError()).OnCalls(2, 5));

        Assert.Equal([2, 5], await FailedCalls(client, 6));
    }

    [Fact]
    public async Task EveryNth_fails_every_nth_call()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.ServerError()).EveryNth(3));

        Assert.Equal([3, 6, 9], await FailedCalls(client, 10));
    }

    [Fact]
    public async Task Script_plays_steps_in_order_and_null_passes()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Script(
            ChaosFault.RateLimited(), null, ChaosFault.ServiceUnavailable()));

        Assert.Equal([1, 3], await FailedCalls(client, 5));
        Assert.Equal([ChaosFaultKind.RateLimited, ChaosFaultKind.ServiceUnavailable], client.Journal!.Faults.Select(f => f.Kind));
    }

    [Fact]
    public async Task Between_limits_a_rule_to_a_window()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.ServerError()).Between(3, 4));

        Assert.Equal([3, 4], await FailedCalls(client, 6));
    }

    [Fact]
    public async Task Disabled_policy_passes_everything_through()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Enabled(false).Inject(ChaosFault.ServerError()).Always());
        var none = new FakeChatClient().WithChaos(ChaosPolicy.None);

        Assert.Empty(await FailedCalls(client, 3));
        Assert.Empty(await FailedCalls(none, 3));
    }

    [Fact]
    public async Task Several_rules_can_hit_one_call_in_order()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c
            .Inject(ChaosFault.Latency(TimeSpan.FromMilliseconds(5))).Always()
            .Inject(ChaosFault.RateLimited()).Always());

        await Assert.ThrowsAsync<ChaosHttpException>(() => client.GetResponseAsync(TestSupport.Prompt));

        Assert.Equal([ChaosFaultKind.Latency, ChaosFaultKind.RateLimited], client.Journal!.Calls.Single().Faults.Select(f => f.Kind));
    }

    [Fact]
    public void Invalid_triggers_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ChaosTrigger.Probability(1.5));
        Assert.Throws<ArgumentException>(() => ChaosTrigger.OnCalls(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChaosTrigger.EveryNth(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChaosFault.TruncatedResponse(1.2));
    }

    [Fact]
    public void Policy_without_seed_picks_and_reports_one()
    {
        var policy = ChaosPolicy.Create().Inject(ChaosFault.ServerError()).WithProbability(0.5).Build();

        Assert.Contains($"seed {policy.Seed}", policy.ToString());
        Assert.Single(policy.Rules);
    }
}
