namespace SupportTriage.Tests;

internal static class Fixtures
{
    public const string Ticket = "I was charged twice for my invoice this month";

    public static readonly TriageResult Expected = KeywordModel.Classify(Ticket);

    public static readonly ResilienceSettings FastSettings = new()
    {
        MaxRetries = 3,
        BaseDelay = TimeSpan.FromMilliseconds(10),
        AttemptTimeout = TimeSpan.FromMilliseconds(200),
        UseJitter = false,
    };

    /// <summary>Primary + fallback, both wrapped by the scenario, behind the resilient client.</summary>
    public static ResilientTriager Resilient(ChaosScenario scenario, Action<ChaosPolicyBuilder>? primaryChaos = null, Action<ChaosPolicyBuilder>? fallbackChaos = null) =>
        new(new ResilientChatClient(
            scenario.Wrap(KeywordModel.Create(), "primary", primaryChaos),
            scenario.Wrap(KeywordModel.Create(), "fallback", fallbackChaos),
            FastSettings));

    public static NaiveTriager Naive(ChaosScenario scenario, Action<ChaosPolicyBuilder> chaos) =>
        new(scenario.Wrap(KeywordModel.Create(), "primary", chaos));
}
