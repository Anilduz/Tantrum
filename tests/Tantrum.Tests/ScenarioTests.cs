namespace Tantrum.Tests;

public class ScenarioTests
{
    /// <summary>A tiny retry loop standing in for the app under test.</summary>
    private static async Task<string> RetryAsync(IChatClient client, int attempts, Func<int, TimeSpan> delay, Exception? last = null)
    {
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                return (await client.GetResponseAsync(TestSupport.Prompt)).Text;
            }
            catch (ChaosHttpException ex)
            {
                last = ex;
                var wait = ex.RetryAfter ?? delay(attempt);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait);
                }
            }
        }

        throw last!;
    }

    [Fact]
    public async Task Detects_retry_with_backoff()
    {
        var scenario = new ChaosScenario(seed: 3);
        var client = scenario.Wrap(new FakeChatClient("done"), "primary", c => c.Inject(ChaosFault.ServerError()).OnCalls(1, 2));

        var result = await scenario.RunAsync(() => RetryAsync(client, 4, n => TimeSpan.FromMilliseconds(10 * n)));

        Assert.Equal("done", result);
        scenario.AssertSurvived();
        scenario.AssertRetriedWithBackoff("primary", minAttempts: 3, minDelay: TimeSpan.FromMilliseconds(8), increasingDelays: true);
    }

    [Fact]
    public async Task Flags_retries_without_backoff()
    {
        var scenario = new ChaosScenario();
        var client = scenario.Wrap(new FakeChatClient(), chaos: c => c.Inject(ChaosFault.ServerError()).Once());

        await scenario.RunAsync(() => RetryAsync(client, 3, _ => TimeSpan.Zero));

        var ex = Assert.Throws<ChaosAssertionException>(() => scenario.AssertRetriedWithBackoff(minDelay: TimeSpan.FromMilliseconds(5)));
        Assert.Contains("backoff", ex.Message);
    }

    [Fact]
    public async Task Flags_missing_retries()
    {
        var scenario = new ChaosScenario();
        var client = scenario.Wrap(new FakeChatClient(), chaos: c => c.Inject(ChaosFault.ServerError()).Once());

        await scenario.RunAsync(() => RetryAsync(client, 1, _ => TimeSpan.Zero));

        Assert.Throws<ChaosAssertionException>(() => scenario.AssertRetriedWithBackoff());
        Assert.IsType<ChaosHttpException>(scenario.AssertCrashed());
    }

    [Fact]
    public async Task Checks_that_Retry_After_was_honored()
    {
        var polite = new ChaosScenario();
        var politeClient = polite.Wrap(new FakeChatClient(), chaos: c => c.Inject(ChaosFault.RateLimited(TimeSpan.FromMilliseconds(40))).Once());
        await polite.RunAsync(() => RetryAsync(politeClient, 2, _ => TimeSpan.Zero));
        polite.AssertHonoredRetryAfter();

        var impatient = new ChaosScenario();
        var impatientClient = impatient.Wrap(new FakeChatClient(), chaos: c => c.Inject(ChaosFault.RateLimited(TimeSpan.FromSeconds(5))).Once());
        await impatient.RunAsync(async () =>
        {
            try
            {
                await impatientClient.GetResponseAsync(TestSupport.Prompt);
            }
            catch (ChaosHttpException)
            {
                await impatientClient.GetResponseAsync(TestSupport.Prompt);
            }
        });
        Assert.Throws<ChaosAssertionException>(() => impatient.AssertHonoredRetryAfter());
    }

    [Fact]
    public async Task Detects_fallback_to_a_secondary_client()
    {
        var scenario = new ChaosScenario();
        var primary = scenario.Wrap(new FakeChatClient("primary"), "primary", c => c.Inject(ChaosFault.ServiceUnavailable()).Always());
        var secondary = scenario.Wrap(new FakeChatClient("secondary"), "secondary");

        var answer = await scenario.RunAsync(async () =>
        {
            try
            {
                return (await primary.GetResponseAsync(TestSupport.Prompt)).Text;
            }
            catch (HttpRequestException)
            {
                return (await secondary.GetResponseAsync(TestSupport.Prompt)).Text;
            }
        });

        Assert.Equal("secondary", answer);
        scenario.AssertFellBackTo("secondary", "primary");
        scenario.AssertCallCount("primary", 1);
        Assert.Throws<ChaosAssertionException>(() => scenario.AssertFellBackTo("tertiary"));
    }

    [Fact]
    public async Task AssertHandled_needs_the_fault_and_a_clean_finish()
    {
        var scenario = new ChaosScenario();
        var client = scenario.Wrap(FakeChatClient.Json(new Weather("Izmir", 31)), chaos: c => c.Inject(ChaosFault.MalformedJson()).Once());

        await scenario.RunAsync(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                if ((await client.GetResponseAsync<Weather>(TestSupport.Prompt)).TryGetResult(out var weather))
                {
                    return weather;
                }
            }

            throw new InvalidOperationException("no valid JSON");
        });

        scenario.AssertHandled(ChaosFaultKind.MalformedJson);
        scenario.AssertFaultInjected(ChaosFaultKind.MalformedJson, times: 1);
        Assert.Throws<ChaosAssertionException>(() => scenario.AssertHandled(ChaosFaultKind.Timeout));
    }

    [Fact]
    public void Assertion_messages_carry_the_seed_and_the_journal()
    {
        var scenario = new ChaosScenario(seed: 777);

        var ex = Assert.Throws<ChaosAssertionException>(() => scenario.AssertFaultInjected(ChaosFaultKind.ServerError));

        Assert.Contains("Seed: 777", ex.Message);
        Assert.Contains("no calls recorded", ex.Message);
        Assert.Throws<ChaosAssertionException>(() => scenario.AssertSurvived());
    }
}

public class FakeChatClientTests
{
    [Fact]
    public async Task Serves_queued_responses_first_then_the_default()
    {
        var client = new FakeChatClient("default").ThenReply("first").ThenThrow(new InvalidOperationException("boom"));

        Assert.Equal("first", (await client.GetResponseAsync(TestSupport.Prompt)).Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(TestSupport.Prompt));
        Assert.Equal("default", (await client.GetResponseAsync(TestSupport.Prompt)).Text);
        Assert.Equal(3, client.CallCount);
    }

    [Fact]
    public async Task Streams_in_chunks_with_finish_reason_and_usage()
    {
        var client = new FakeChatClient("abcdefghij") { ChunkSize = 3 };

        var updates = await TestSupport.Collect(client.GetStreamingResponseAsync(TestSupport.Prompt));
        var response = updates.ToChatResponse();

        Assert.Equal(5, updates.Count);
        Assert.Equal("abcdefghij", response.Text);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.NotNull(response.Usage);
        Assert.True(client.Calls.Single().Streaming);
    }

    [Fact]
    public async Task Tool_call_helper_answers_after_the_function_result()
    {
        var client = TestSupport.ToolCaller();

        var first = await client.GetResponseAsync(TestSupport.Prompt);
        var call = first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        var second = await client.GetResponseAsync([.. TestSupport.Prompt, .. first.Messages, new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "31")])]);

        Assert.Equal(ChatFinishReason.ToolCalls, first.FinishReason);
        Assert.Equal("It is sunny.", second.Text);
        Assert.Equal("fake", client.GetService<ChatClientMetadata>()!.ProviderName);
    }
}
