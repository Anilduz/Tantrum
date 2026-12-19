using static SupportTriage.Tests.Fixtures;

namespace SupportTriage.Tests;

/// <summary>
/// The naive triager is green against a well-behaved model and red the moment chaos is on.
/// These tests pin that down: each one shows a failure mode the resilient version handles.
/// </summary>
public class NaiveTriagerTests
{
    [Fact]
    public async Task Works_fine_when_nothing_goes_wrong()
    {
        var scenario = new ChaosScenario();
        var triager = Naive(scenario, _ => { });

        var result = await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        scenario.AssertSurvived();
        Assert.Equal(Expected, result);
    }

    [Fact]
    public async Task Crashes_on_the_first_rate_limit()
    {
        var scenario = new ChaosScenario();
        var triager = Naive(scenario, c => c.Inject(ChaosFault.RateLimited(TimeSpan.FromSeconds(1))).Once());

        await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        Assert.IsType<ChaosHttpException>(scenario.AssertCrashed());
        Assert.Throws<ChaosAssertionException>(() => scenario.AssertRetriedWithBackoff());
    }

    [Theory]
    [InlineData(MalformedJsonVariant.TrailingComma)]
    [InlineData(MalformedJsonVariant.SingleQuotes)]
    [InlineData(MalformedJsonVariant.ProsePreamble)]
    public async Task Crashes_on_malformed_json(MalformedJsonVariant variant)
    {
        var scenario = new ChaosScenario();
        var triager = Naive(scenario, c => c.Inject(ChaosFault.MalformedJson(variant)).Always());

        await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        scenario.AssertCrashed();
        Assert.Throws<ChaosAssertionException>(() => scenario.AssertHandled(ChaosFaultKind.MalformedJson));
    }

    [Fact]
    public async Task Crashes_on_a_content_filter()
    {
        var scenario = new ChaosScenario();
        var triager = Naive(scenario, c => c.Inject(ChaosFault.ContentFiltered()).Always());

        await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        scenario.AssertCrashed();
    }

    [Fact]
    public async Task Hangs_as_long_as_the_provider_does()
    {
        var scenario = new ChaosScenario();
        var triager = Naive(scenario, c => c.Inject(ChaosFault.Hang(TimeSpan.FromMilliseconds(300))).Always());

        var started = DateTimeOffset.UtcNow;
        await scenario.RunAsync(() => triager.TriageAsync(Ticket));

        scenario.AssertCrashed();
        Assert.True(DateTimeOffset.UtcNow - started >= TimeSpan.FromMilliseconds(290));
    }

    [Fact]
    public async Task Sends_half_a_reply_when_the_stream_stops_silently()
    {
        var scenario = new ChaosScenario();
        var triager = Naive(scenario, c => c.Inject(ChaosFault.StreamInterrupted(afterUpdates: 3, silent: true)).Always());

        var reply = await scenario.RunAsync(() => triager.DraftReplyAsync(Ticket));

        scenario.AssertSurvived(); // no exception... which is exactly the problem
        Assert.NotEqual(KeywordModel.Reply(Ticket), reply);
        Assert.True(reply!.Length < KeywordModel.Reply(Ticket).Length);
    }

    [Fact]
    public async Task Soak_test_shows_how_often_it_breaks()
    {
        var scenario = new ChaosScenario(seed: 2026);
        var triager = Naive(scenario, c => c
            .Inject(ChaosFault.RateLimited()).WithProbability(0.15)
            .Inject(ChaosFault.MalformedJson()).WithProbability(0.15)
            .Inject(ChaosFault.TruncatedResponse()).WithProbability(0.05));
        var crashes = 0;

        for (var i = 0; i < 150; i++)
        {
            await scenario.RunAsync(() => triager.TriageAsync(Ticket));
            crashes += scenario.RunException is null ? 0 : 1;
        }

        Assert.InRange(crashes, 25, 75);
    }
}
