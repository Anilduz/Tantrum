using System.Text.Json;

namespace Tantrum.Tests;

public class StreamingTests
{
    private const string LongText = "The quick brown fox jumps over the lazy dog, twice.";

    [Fact]
    public async Task Streams_pass_through_untouched_without_faults()
    {
        var client = TestSupport.Chaos(new FakeChatClient(LongText), _ => { });

        var updates = await TestSupport.Collect(client.GetStreamingResponseAsync(TestSupport.Prompt));

        Assert.True(updates.Count > 3);
        Assert.Equal(LongText, updates.ToChatResponse().Text);
        Assert.Equal(ChaosCallOutcome.Succeeded, client.Journal!.Calls.Single().Outcome);
    }

    [Fact]
    public async Task StreamInterrupted_throws_after_the_given_number_of_updates()
    {
        var client = TestSupport.Chaos(new FakeChatClient(LongText), c => c.Inject(ChaosFault.StreamInterrupted(afterUpdates: 2)).Always());
        var received = new List<ChatResponseUpdate>();

        await Assert.ThrowsAsync<HttpIOException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(TestSupport.Prompt))
            {
                received.Add(update);
            }
        });

        Assert.Equal(2, received.Count);
        Assert.Equal(ChaosCallOutcome.Failed, client.Journal!.Calls.Single().Outcome);
    }

    [Fact]
    public async Task Silent_interruption_just_stops_without_a_finish_reason()
    {
        var client = TestSupport.Chaos(new FakeChatClient(LongText), c => c.Inject(ChaosFault.StreamInterrupted(afterUpdates: 3, silent: true)).Always());

        var updates = await TestSupport.Collect(client.GetStreamingResponseAsync(TestSupport.Prompt));
        var response = updates.ToChatResponse();

        Assert.Equal(3, updates.Count);
        Assert.NotEqual(LongText, response.Text);
        Assert.Null(response.FinishReason);
    }

    [Fact]
    public async Task Short_streams_still_lose_their_last_update()
    {
        var client = TestSupport.Chaos(new FakeChatClient("hi") { ChunkSize = 100 }, c => c.Inject(ChaosFault.StreamInterrupted(afterUpdates: 50, silent: true)).Always());

        var updates = await TestSupport.Collect(client.GetStreamingResponseAsync(TestSupport.Prompt));

        // The fake sends "hi" plus a final update carrying the finish reason; the final one is lost.
        Assert.Single(updates);
        Assert.Null(updates.ToChatResponse().FinishReason);
    }

    [Fact]
    public async Task StreamInterrupted_without_streaming_loses_the_whole_response()
    {
        var inner = new FakeChatClient(LongText);
        var client = TestSupport.Chaos(inner, c => c.Inject(ChaosFault.StreamInterrupted()).Always());

        await Assert.ThrowsAsync<HttpIOException>(() => client.GetResponseAsync(TestSupport.Prompt));

        Assert.Equal(1, inner.CallCount);
    }

    [Fact]
    public async Task Content_faults_apply_to_streamed_responses()
    {
        var client = TestSupport.Chaos(FakeChatClient.Json(new Weather("Izmir", 31)), c => c.Inject(ChaosFault.MalformedJson(MalformedJsonVariant.TrailingComma)).Always());

        var updates = await TestSupport.Collect(client.GetStreamingResponseAsync(TestSupport.Prompt));

        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(updates.ToChatResponse().Text));
    }

    [Fact]
    public async Task Usage_spike_shows_up_in_streamed_usage()
    {
        var client = TestSupport.Chaos(new FakeChatClient(LongText), c => c.Inject(ChaosFault.TokenUsageSpike(100)).Always());

        var plain = await new FakeChatClient(LongText).GetResponseAsync(TestSupport.Prompt);
        var updates = await TestSupport.Collect(client.GetStreamingResponseAsync(TestSupport.Prompt));

        Assert.Equal(plain.Usage!.TotalTokenCount * 100, updates.ToChatResponse().Usage!.TotalTokenCount);
    }

    [Fact]
    public async Task Rules_can_target_streaming_only()
    {
        var client = TestSupport.Chaos(new FakeChatClient(LongText), c => c
            .Inject(ChaosFault.ServerError()).Only(ChaosOperations.GetStreamingResponse).Always());

        var response = await client.GetResponseAsync(TestSupport.Prompt);

        Assert.Equal(LongText, response.Text);
        await Assert.ThrowsAsync<ChaosHttpException>(() => TestSupport.Collect(client.GetStreamingResponseAsync(TestSupport.Prompt)));
    }

    [Fact]
    public async Task Abandoned_streams_are_recorded()
    {
        var client = TestSupport.Chaos(new FakeChatClient(LongText), _ => { });

        await foreach (var _ in client.GetStreamingResponseAsync(TestSupport.Prompt))
        {
            break;
        }

        Assert.Equal(ChaosCallOutcome.Canceled, client.Journal!.Calls.Single().Outcome);
    }
}
