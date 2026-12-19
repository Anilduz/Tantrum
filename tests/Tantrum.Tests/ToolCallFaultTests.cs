namespace Tantrum.Tests;

public class ToolCallFaultTests
{
    private static FunctionCallContent SingleCall(ChatResponse response) =>
        Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());

    [Fact]
    public async Task InvalidToolArguments_sets_a_parse_error_like_real_providers()
    {
        var client = TestSupport.Chaos(TestSupport.ToolCaller(), c => c.Inject(ChaosFault.InvalidToolArguments()).Always());

        var call = SingleCall(await client.GetResponseAsync(TestSupport.Prompt));

        Assert.Equal("get_weather", call.Name);
        Assert.Null(call.Arguments);
        Assert.NotNull(call.Exception);
        Assert.IsType<string>(call.RawRepresentation);
    }

    [Fact]
    public async Task MissingToolArguments_drops_one_argument()
    {
        var client = TestSupport.Chaos(TestSupport.ToolCaller(), c => c.Inject(ChaosFault.MissingToolArguments()).Always());

        var call = SingleCall(await client.GetResponseAsync(TestSupport.Prompt));

        Assert.Single(call.Arguments!);
    }

    [Fact]
    public async Task MissingToolArguments_can_drop_everything()
    {
        var client = TestSupport.Chaos(TestSupport.ToolCaller(), c => c.Inject(ChaosFault.MissingToolArguments(removeAll: true)).Always());

        var call = SingleCall(await client.GetResponseAsync(TestSupport.Prompt));

        Assert.Empty(call.Arguments!);
    }

    [Fact]
    public async Task UnknownTool_renames_the_function()
    {
        var client = TestSupport.Chaos(TestSupport.ToolCaller(), c => c
            .Inject(ChaosFault.UnknownTool("delete_database")).OnCalls(1)
            .Inject(ChaosFault.UnknownTool()).OnCalls(2));

        var named = SingleCall(await client.GetResponseAsync(TestSupport.Prompt));
        var invented = SingleCall(await client.GetResponseAsync(TestSupport.Prompt));

        Assert.Equal("delete_database", named.Name);
        Assert.NotEqual("get_weather", invented.Name);
        Assert.Equal("Izmir", invented.Arguments!["city"]);
    }

    [Fact]
    public async Task DuplicateToolCall_emits_the_call_twice()
    {
        var client = TestSupport.Chaos(TestSupport.ToolCaller(), c => c
            .Inject(ChaosFault.DuplicateToolCall()).OnCalls(1)
            .Inject(ChaosFault.DuplicateToolCall(reuseCallId: true)).OnCalls(2));

        var fresh = (await client.GetResponseAsync(TestSupport.Prompt)).Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        var reused = (await client.GetResponseAsync(TestSupport.Prompt)).Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();

        Assert.Equal(2, fresh.Count);
        Assert.NotEqual(fresh[0].CallId, fresh[1].CallId);
        Assert.Equal(2, reused.Count);
        Assert.Equal(reused[0].CallId, reused[1].CallId);
    }

    [Fact]
    public async Task Tool_faults_do_nothing_when_there_is_no_tool_call()
    {
        var client = TestSupport.Chaos(new FakeChatClient("plain"), c => c
            .Inject(ChaosFault.InvalidToolArguments()).Always()
            .Inject(ChaosFault.UnknownTool()).Always()
            .Inject(ChaosFault.DuplicateToolCall()).Always());

        var response = await client.GetResponseAsync(TestSupport.Prompt);

        Assert.Equal("plain", response.Text);
        Assert.Empty(client.Journal!.Faults);
    }

    [Fact]
    public async Task Duplicate_tool_call_runs_the_function_twice_through_FunctionInvokingChatClient()
    {
        var invocations = 0;
        var tool = AIFunctionFactory.Create((string city, string unit) => { Interlocked.Increment(ref invocations); return "31"; }, "get_weather");
        using var client = new ChatClientBuilder(TestSupport.ToolCaller())
            .UseFunctionInvocation()
            .UseChaos(c => c.WithSeed(1).Inject(ChaosFault.DuplicateToolCall()).Once())
            .Build();

        var response = await client.GetResponseAsync(TestSupport.Prompt, new ChatOptions { Tools = [tool] });

        Assert.Equal("It is sunny.", response.Text);
        Assert.Equal(2, invocations);
    }

    [Fact]
    public async Task Unknown_tool_is_never_invoked_and_the_model_hears_about_it()
    {
        var invocations = 0;
        var tool = AIFunctionFactory.Create((string city, string unit) => { invocations++; return "31"; }, "get_weather");
        var inner = TestSupport.ToolCaller();
        using var client = new ChatClientBuilder(inner)
            .UseFunctionInvocation()
            .UseChaos(c => c.WithSeed(1).Inject(ChaosFault.UnknownTool("get_wether")).Once())
            .Build();

        var response = await client.GetResponseAsync(TestSupport.Prompt, new ChatOptions { Tools = [tool] });

        Assert.Equal(0, invocations);
        var result = inner.Calls[^1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.Contains("not found", result.Result?.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("It is sunny.", response.Text);
    }
}
