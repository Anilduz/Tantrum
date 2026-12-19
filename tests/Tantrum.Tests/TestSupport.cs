namespace Tantrum.Tests;

internal static class TestSupport
{
    public static readonly ChatMessage[] Prompt = [new(ChatRole.User, "hello")];

    public static ChaosChatClient Chaos(IChatClient inner, Action<ChaosPolicyBuilder> configure, int seed = 42, ChaosJournal? journal = null, string? name = null)
    {
        var builder = ChaosPolicy.Create(seed);
        configure(builder);
        return new ChaosChatClient(inner, builder.Build(), new ChaosClientOptions
        {
            Journal = journal ?? new ChaosJournal(),
            Name = name ?? "test-" + Guid.NewGuid().ToString("N")[..8],
        });
    }

    public static async Task<List<ChatResponseUpdate>> Collect(IAsyncEnumerable<ChatResponseUpdate> stream)
    {
        var list = new List<ChatResponseUpdate>();
        await foreach (var update in stream)
        {
            list.Add(update);
        }

        return list;
    }

    public static FakeChatClient ToolCaller(string function = "get_weather") =>
        FakeChatClient.WithToolCall(function, new Dictionary<string, object?> { ["city"] = "Izmir", ["unit"] = "celsius" }, "It is sunny.");
}

public sealed record Weather(string City, int Temperature);
