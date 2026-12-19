using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tantrum.Configuration;

namespace Tantrum.Tests;

public class ConfigurationTests
{
    private const string AppSettings = """
        {
          "Tantrum": {
            "Enabled": true,
            "Seed": 42,
            "Rules": [
              { "Fault": "RateLimited", "Probability": 0.1, "RetryAfter": "00:00:02" },
              { "Fault": "Latency", "MinDelay": "00:00:00.001", "MaxDelay": "00:00:00.003" },
              { "Fault": "ServerError", "Calls": [ 2, 5 ] },
              { "Fault": "MalformedJson", "Variant": "MarkdownFence", "EveryNth": 4, "Operations": "GetStreamingResponse" },
              { "Fault": "HttpError", "StatusCode": 529, "FromCall": 10, "ToCall": 12 }
            ]
          }
        }
        """;

    private static IConfigurationRoot Json(string json) =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();

    [Fact]
    public void Binds_rules_from_appsettings()
    {
        var policy = TantrumOptions.LoadPolicy(Json(AppSettings).GetSection("Tantrum"));

        Assert.True(policy.Enabled);
        Assert.Equal(42, policy.Seed);
        Assert.Equal(
            [ChaosFaultKind.RateLimited, ChaosFaultKind.Latency, ChaosFaultKind.ServerError, ChaosFaultKind.MalformedJson, ChaosFaultKind.HttpError],
            policy.Rules.Select(r => r.Fault.Kind));
        Assert.Equal("p=0.1", policy.Rules[0].Trigger.ToString());
        Assert.Equal("calls 2,5", policy.Rules[2].Trigger.ToString());
        Assert.Equal(ChaosOperations.GetStreamingResponse, policy.Rules[3].Operations);
        Assert.Equal("always in calls 10..12", policy.Rules[4].Trigger.ToString());
    }

    [Fact]
    public async Task Configured_policy_behaves_like_the_fluent_one()
    {
        using var client = new ChatClientBuilder(new FakeChatClient())
            .UseChaos(Json(AppSettings).GetSection("Tantrum"), o => o.Journal = new ChaosJournal())
            .Build();
        var chaos = client.GetService<ChaosChatClient>()!;
        var statuses = new List<int>();
        for (var i = 1; i <= 12; i++)
        {
            try
            {
                await client.GetResponseAsync(TestSupport.Prompt);
            }
            catch (ChaosHttpException ex)
            {
                statuses.Add((int)ex.StatusCode!);
            }
        }

        Assert.Contains(500, statuses);
        Assert.Equal(3, statuses.Count(s => s == 529));
        Assert.Equal(12, chaos.CallCount);
    }

    [Fact]
    public async Task Missing_section_disables_chaos()
    {
        using var client = new ChatClientBuilder(new FakeChatClient()).UseChaos(Json("{}").GetSection("Tantrum")).Build();

        Assert.Equal("OK", (await client.GetResponseAsync(TestSupport.Prompt)).Text);
        Assert.False(client.GetService<ChaosChatClient>()!.Policy.Enabled);
    }

    [Fact]
    public async Task Enabled_false_turns_chaos_off()
    {
        var config = Json("""{ "Tantrum": { "Enabled": false, "Rules": [ { "Fault": "ServerError" } ] } }""");
        using var client = new ChatClientBuilder(new FakeChatClient()).UseChaos(config.GetSection("Tantrum")).Build();

        Assert.Equal("OK", (await client.GetResponseAsync(TestSupport.Prompt)).Text);
    }

    [Fact]
    public void Invalid_rules_report_which_rule_is_wrong()
    {
        var config = Json("""{ "Tantrum": { "Rules": [ { "Fault": "ServerError" }, { "Fault": "HttpError" } ] } }""");

        var ex = Assert.Throws<ChaosConfigurationException>(() => TantrumOptions.LoadPolicy(config.GetSection("Tantrum")));

        Assert.Contains("rule #1", ex.Message);
        Assert.Contains("StatusCode", ex.Message);
    }

    [Theory]
    [InlineData("""{ "Fault": "Latency", "Delay": "00:00:00.250" }""", "fixed 250 ms")]
    [InlineData("""{ "Fault": "Latency", "MinDelay": "00:00:00.100", "MaxDelay": "00:00:00.300" }""", "jitter 100-300 ms")]
    [InlineData("""{ "Fault": "Latency", "P50": "00:00:00.400", "P95": "00:00:02", "P99": "00:00:06" }""", "p50 400 ms / p95 2000 ms / p99 6000 ms")]
    public void Latency_shapes_bind_from_configuration(string rule, string expected)
    {
        var policy = TantrumOptions.LoadPolicy(Json($$"""{ "Tantrum": { "Rules": [ {{rule}} ] } }""").GetSection("Tantrum"));

        Assert.Equal($"Latency({expected})", policy.Rules.Single().Fault.ToString());
    }

    [Fact]
    public async Task Reloading_configuration_switches_chaos_on_and_off_at_runtime()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tantrum:Enabled"] = "false",
            ["Tantrum:Rules:0:Fault"] = "ServiceUnavailable",
        }).Build();
        using var client = new ChatClientBuilder(new FakeChatClient()).UseChaos(config.GetSection("Tantrum")).Build();

        await client.GetResponseAsync(TestSupport.Prompt);
        config["Tantrum:Enabled"] = "true";
        config.Reload();

        await Assert.ThrowsAsync<ChaosHttpException>(() => client.GetResponseAsync(TestSupport.Prompt));
    }

    [Fact]
    public void A_broken_reload_keeps_the_previous_policy()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tantrum:Rules:0:Fault"] = "ServerError",
        }).Build();
        using var source = new ConfigurationChaosPolicySource(config.GetSection("Tantrum"));
        var before = source.Current;

        config["Tantrum:Rules:0:Fault"] = "HttpError";
        config.Reload();

        Assert.Same(before, source.Current);
        Assert.IsType<ChaosConfigurationException>(source.LastError);
    }

    [Fact]
    public async Task UseChaosFromConfiguration_resolves_configuration_and_journal_from_DI()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(Json("""{ "Tantrum": { "Seed": 1, "Rules": [ { "Fault": "RateLimited", "Calls": [1] } ] } }"""));
        services.AddSingleton<ChaosJournal>();
        services.AddChatClient(new FakeChatClient()).UseChaosFromConfiguration(configure: o => o.Name = "di");
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IChatClient>();

        await Assert.ThrowsAsync<ChaosHttpException>(() => client.GetResponseAsync(TestSupport.Prompt));
        await client.GetResponseAsync(TestSupport.Prompt);

        var journal = provider.GetRequiredService<ChaosJournal>();
        Assert.Equal(2, journal.Calls.Count);
        Assert.Equal("di", journal.Faults.Single().ClientName);
    }
}
