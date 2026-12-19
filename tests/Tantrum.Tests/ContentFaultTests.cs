using System.Text.Json;

namespace Tantrum.Tests;

public class ContentFaultTests
{
    private static FakeChatClient WeatherJson() => FakeChatClient.Json(new Weather("Izmir", 31));

    [Fact]
    public async Task Structured_output_parses_when_there_is_no_chaos()
    {
        var client = TestSupport.Chaos(WeatherJson(), _ => { });

        var response = await client.GetResponseAsync<Weather>(TestSupport.Prompt);

        Assert.Equal(new Weather("Izmir", 31), response.Result);
    }

    [Fact]
    public async Task TruncatedResponse_cuts_the_text_and_breaks_structured_output()
    {
        var client = TestSupport.Chaos(WeatherJson(), c => c.Inject(ChaosFault.TruncatedResponse()).Always());

        var response = await client.GetResponseAsync<Weather>(TestSupport.Prompt);

        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
        Assert.False(response.TryGetResult(out _));
        Assert.Equal(ChaosFaultKind.TruncatedResponse, client.Journal!.Faults.Single().Kind);
    }

    [Fact]
    public async Task TruncatedResponse_keeps_the_requested_fraction()
    {
        var client = TestSupport.Chaos(new FakeChatClient("0123456789"), c => c.Inject(ChaosFault.TruncatedResponse(0.5)).Always());

        var response = await client.GetResponseAsync(TestSupport.Prompt);

        Assert.Equal("01234", response.Text);
    }

    [Theory]
    [InlineData(MalformedJsonVariant.TrailingComma)]
    [InlineData(MalformedJsonVariant.MissingClosingBrace)]
    [InlineData(MalformedJsonVariant.SingleQuotes)]
    [InlineData(MalformedJsonVariant.MarkdownFence)]
    [InlineData(MalformedJsonVariant.ProsePreamble)]
    [InlineData(MalformedJsonVariant.UnquotedKeys)]
    public async Task MalformedJson_variants_produce_invalid_json(MalformedJsonVariant variant)
    {
        var client = TestSupport.Chaos(WeatherJson(), c => c.Inject(ChaosFault.MalformedJson(variant)).Always());

        var response = await client.GetResponseAsync(TestSupport.Prompt);

        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(response.Text));
        Assert.Equal(variant.ToString(), client.Journal!.Faults.Single().Detail);
    }

    [Fact]
    public async Task MalformedJson_leaves_plain_text_alone()
    {
        var client = TestSupport.Chaos(new FakeChatClient("just prose"), c => c.Inject(ChaosFault.MalformedJson()).Always());

        var response = await client.GetResponseAsync(TestSupport.Prompt);

        Assert.Equal("just prose", response.Text);
        Assert.Empty(client.Journal!.Faults);
    }

    [Fact]
    public async Task EmptyResponse_returns_no_content()
    {
        var inner = new FakeChatClient("real answer");
        var client = TestSupport.Chaos(inner, c => c.Inject(ChaosFault.EmptyResponse()).Always());

        var response = await client.GetResponseAsync(TestSupport.Prompt);

        Assert.Equal("", response.Text);
        Assert.Equal(1, inner.CallCount);
    }

    [Fact]
    public async Task ContentFiltered_sets_the_finish_reason()
    {
        var client = TestSupport.Chaos(new FakeChatClient("real answer"), c => c.Inject(ChaosFault.ContentFiltered()).Always());

        var response = await client.GetResponseAsync(TestSupport.Prompt);

        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
        Assert.Equal("", response.Text);
    }

    [Fact]
    public async Task Refusal_replaces_the_answer()
    {
        var client = TestSupport.Chaos(new FakeChatClient("real answer"), c => c
            .Inject(ChaosFault.Refusal()).OnCalls(1)
            .Inject(ChaosFault.Refusal("Bunu yapamam.")).OnCalls(2));

        var first = await client.GetResponseAsync(TestSupport.Prompt);
        var second = await client.GetResponseAsync(TestSupport.Prompt);

        Assert.StartsWith("I'm sorry", first.Text);
        Assert.Equal("Bunu yapamam.", second.Text);
    }

    [Fact]
    public async Task TokenUsageSpike_multiplies_reported_usage()
    {
        var inner = new FakeChatClient((_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant, "hi"))
        {
            Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 120 },
        });
        var client = TestSupport.Chaos(inner, c => c.Inject(ChaosFault.TokenUsageSpike(10)).Always());

        var response = await client.GetResponseAsync(TestSupport.Prompt);

        Assert.Equal(1000, response.Usage!.InputTokenCount);
        Assert.Equal(200, response.Usage.OutputTokenCount);
        Assert.Equal(1200, response.Usage.TotalTokenCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => ChaosFault.TokenUsageSpike(0.5));
    }
}
