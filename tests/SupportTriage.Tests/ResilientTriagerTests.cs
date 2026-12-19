using static SupportTriage.Tests.Fixtures;

namespace SupportTriage.Tests;

/// <summary>The resilient triager under each fault Tantrum can throw at it.</summary>
public class ResilientTriagerTests
{
    [Fact]
    public async Task Waits_for_Retry_After_and_then_succeeds()
    {
        var scenario = new ChaosScenario(seed: 1);
        var triager = Resilient(scenario, c => c.Inject(ChaosFault.RateLimited(TimeSpan.FromMilliseconds(60))).OnCalls(1));

        var result = await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        Assert.Equal(Expected, result);
        scenario.AssertHonoredRetryAfter("primary");
        scenario.AssertCallCount("fallback", 0);
    }

    [Fact]
    public async Task Backs_off_exponentially_on_503s()
    {
        var scenario = new ChaosScenario(seed: 2);
        var triager = Resilient(scenario, c => c.Inject(ChaosFault.ServiceUnavailable()).OnCalls(1, 2, 3));

        var result = await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        Assert.Equal(Expected, result);
        scenario.AssertRetriedWithBackoff("primary", minAttempts: 4, minDelay: TimeSpan.FromMilliseconds(10), increasingDelays: true);
    }

    [Fact]
    public async Task Falls_back_to_the_secondary_model_when_the_primary_is_down()
    {
        var scenario = new ChaosScenario(seed: 3);
        var triager = Resilient(scenario, c => c.Inject(ChaosFault.ServerError()).Always());

        var result = await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        Assert.Equal(Expected, result);
        scenario.AssertFellBackTo("fallback", "primary");
        scenario.AssertCallCount("primary", 1 + FastSettings.MaxRetries);
    }

    [Fact]
    public async Task Does_not_retry_errors_that_will_not_go_away()
    {
        var scenario = new ChaosScenario(seed: 4);
        var triager = Resilient(scenario, c => c.Inject(ChaosFault.ContextLengthExceeded()).Always());

        var result = await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        Assert.Equal(Expected, result);
        scenario.AssertCallCount("primary", 1);
        scenario.AssertFellBackTo("fallback");
    }

    [Fact]
    public async Task A_hanging_provider_is_cut_off_by_the_attempt_timeout()
    {
        var scenario = new ChaosScenario(seed: 5);
        var triager = Resilient(scenario, c => c.Inject(ChaosFault.Hang()).OnCalls(1));

        var result = await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        Assert.Equal(Expected, result);
        scenario.AssertFaultInjected(ChaosFaultKind.Hang, times: 1);
        scenario.AssertCallCount("primary", 2);
    }

    [Theory]
    [InlineData(MalformedJsonVariant.TrailingComma)]
    [InlineData(MalformedJsonVariant.MissingClosingBrace)]
    [InlineData(MalformedJsonVariant.SingleQuotes)]
    [InlineData(MalformedJsonVariant.MarkdownFence)]
    [InlineData(MalformedJsonVariant.ProsePreamble)]
    [InlineData(MalformedJsonVariant.UnquotedKeys)]
    public async Task Recovers_from_malformed_json(MalformedJsonVariant variant)
    {
        var scenario = new ChaosScenario(seed: 6);
        var triager = Resilient(scenario, c => c.Inject(ChaosFault.MalformedJson(variant)).OnCalls(1));

        var result = await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        Assert.Equal(Expected, result);
        scenario.AssertHandled(ChaosFaultKind.MalformedJson);
    }

    [Fact]
    public async Task Asks_again_after_truncated_or_empty_answers()
    {
        var scenario = new ChaosScenario(seed: 7);
        var triager = Resilient(scenario, c => c.Script(ChaosFault.TruncatedResponse(), ChaosFault.EmptyResponse()));

        var result = await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        Assert.Equal(Expected, result);
        scenario.AssertHandled(ChaosFaultKind.TruncatedResponse);
        scenario.AssertHandled(ChaosFaultKind.EmptyResponse);
        scenario.AssertCallCount("primary", 3);
    }

    [Fact]
    public async Task Content_filter_routes_the_ticket_to_a_human()
    {
        var scenario = new ChaosScenario(seed: 8);
        var triager = Resilient(scenario, c => c.Inject(ChaosFault.ContentFiltered()).Always());

        var result = await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        Assert.True(result!.IsNeedsHuman);
        scenario.AssertHandled(ChaosFaultKind.ContentFiltered);
    }

    [Fact]
    public async Task Gives_up_gracefully_when_both_models_are_down()
    {
        var scenario = new ChaosScenario(seed: 9);
        var triager = Resilient(scenario,
            c => c.Inject(ChaosFault.ServiceUnavailable()).Always(),
            c => c.Inject(ChaosFault.ServiceUnavailable()).Always());

        var result = await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        scenario.AssertSurvived();
        Assert.True(result!.IsNeedsHuman);
    }

    [Fact]
    public async Task Restarts_a_stream_that_broke_part_way()
    {
        var scenario = new ChaosScenario(seed: 10);
        var triager = Resilient(scenario, c => c.Inject(ChaosFault.StreamInterrupted(afterUpdates: 2)).OnCalls(1));

        var reply = await scenario.RunAsync(() => triager.DraftReplyAsync(Ticket));

        Assert.Equal(KeywordModel.Reply(Ticket), reply);
        scenario.AssertHandled(ChaosFaultKind.StreamInterrupted);
    }

    [Fact]
    public async Task Notices_a_stream_that_stopped_silently()
    {
        var scenario = new ChaosScenario(seed: 11);
        var triager = Resilient(scenario, c => c.Inject(ChaosFault.StreamInterrupted(afterUpdates: 3, silent: true)).OnCalls(1));

        var reply = await scenario.RunAsync(() => triager.DraftReplyAsync(Ticket));

        Assert.Equal(KeywordModel.Reply(Ticket), reply);
        scenario.AssertCallCount("primary", 2);
    }

    [Fact]
    public async Task Streams_fail_over_before_the_first_token()
    {
        var scenario = new ChaosScenario(seed: 12);
        var triager = Resilient(scenario, c => c.Inject(ChaosFault.ServerError()).Always());

        var reply = await scenario.RunAsync(() => triager.DraftReplyAsync(Ticket));

        Assert.Equal(KeywordModel.Reply(Ticket), reply);
        scenario.AssertFellBackTo("fallback", "primary");
    }

    [Fact]
    public async Task Soak_test_never_crashes_under_mixed_chaos()
    {
        static void Mixed(ChaosPolicyBuilder c) => c
            .Inject(ChaosFault.RateLimited(TimeSpan.FromMilliseconds(5))).WithProbability(0.15)
            .Inject(ChaosFault.ServiceUnavailable()).WithProbability(0.10)
            .Inject(ChaosFault.Timeout()).WithProbability(0.05)
            .Inject(ChaosFault.MalformedJson()).WithProbability(0.15)
            .Inject(ChaosFault.TruncatedResponse()).WithProbability(0.05)
            .Inject(ChaosFault.EmptyResponse()).WithProbability(0.05)
            .Inject(ChaosFault.ContentFiltered()).WithProbability(0.02);
        var scenario = new ChaosScenario(seed: 2026);
        var triager = Resilient(scenario, Mixed, Mixed);
        var results = new List<TriageResult>();

        await scenario.RunAsync(async () =>
        {
            for (var i = 0; i < 150; i++)
            {
                results.Add(await triager.TriageAsync(Ticket));
            }
        });

        scenario.AssertSurvived();
        Assert.True(scenario.Journal.Faults.Count > 50, $"only {scenario.Journal.Faults.Count} faults injected");
        Assert.True(results.Count(r => r == Expected) >= 140, $"{results.Count(r => r == Expected)} of 150 correct");
        Assert.All(results, r => Assert.True(r == Expected || r.IsNeedsHuman));
    }
}
