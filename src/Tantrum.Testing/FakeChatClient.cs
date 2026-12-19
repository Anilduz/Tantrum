using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Tantrum.Testing;

/// <summary>A call received by <see cref="FakeChatClient"/>.</summary>
/// <param name="Messages">The messages sent.</param>
/// <param name="Options">The options sent.</param>
/// <param name="Streaming">Whether the streaming API was used.</param>
public sealed record FakeChatCall(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options, bool Streaming);

/// <summary>
/// An offline <see cref="IChatClient"/> for tests and demos. It answers from a queue of canned
/// responses, then from a responder function, and records every call it receives.
/// Streaming splits the text into small chunks the way real providers do.
/// </summary>
public sealed class FakeChatClient : IChatClient
{
    private readonly Queue<Func<ChatResponse>> _queue = new();
    private readonly List<FakeChatCall> _calls = [];
    private readonly Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> _responder;

    /// <summary>Always answers with <paramref name="reply"/>.</summary>
    public FakeChatClient(string reply = "OK")
        : this((_, _) => Text(reply))
    {
    }

    /// <summary>Answers with whatever <paramref name="responder"/> returns.</summary>
    public FakeChatClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> responder)
    {
        _responder = responder ?? throw new ArgumentNullException(nameof(responder));
    }

    /// <summary>Model id reported in responses and metadata.</summary>
    public string ModelId { get; init; } = "fake-model";

    /// <summary>Characters per streamed chunk.</summary>
    public int ChunkSize { get; init; } = 8;

    /// <summary>Every call received so far.</summary>
    public IReadOnlyList<FakeChatCall> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>Number of calls received.</summary>
    public int CallCount => Calls.Count;

    /// <summary>A client that always answers with <paramref name="value"/> serialized as JSON (camelCase).</summary>
    public static FakeChatClient Json<T>(T value) => new(JsonSerializer.Serialize(value, JsonSerializerOptions.Web));

    /// <summary>
    /// A client that first asks to call <paramref name="functionName"/> with <paramref name="arguments"/>,
    /// and once a function result is in the conversation answers with <paramref name="finalAnswer"/>.
    /// </summary>
    public static FakeChatClient WithToolCall(string functionName, IDictionary<string, object?> arguments, string finalAnswer)
    {
        var counter = 0;
        return new FakeChatClient((messages, _) =>
        {
            if (messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any())
            {
                return Text(finalAnswer);
            }

            var id = $"call_{Interlocked.Increment(ref counter)}";
            return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent(id, functionName, new Dictionary<string, object?>(arguments))]))
            {
                FinishReason = ChatFinishReason.ToolCalls,
            };
        });
    }

    /// <summary>Builds a plain text response.</summary>
    public static ChatResponse Text(string text) => new(new ChatMessage(ChatRole.Assistant, text))
    {
        FinishReason = ChatFinishReason.Stop,
    };

    /// <summary>Queues a text answer for the next unanswered call.</summary>
    public FakeChatClient ThenReply(string text) => ThenReply(() => Text(text));

    /// <summary>Queues a response factory for the next unanswered call.</summary>
    public FakeChatClient ThenReply(Func<ChatResponse> response)
    {
        lock (_queue)
        {
            _queue.Enqueue(response);
        }

        return this;
    }

    /// <summary>Queues an exception for the next unanswered call.</summary>
    public FakeChatClient ThenThrow(Exception exception) => ThenReply(() => throw exception);

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Answer(messages, options, streaming: false));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var response = Answer(messages, options, streaming: true);
        var responseId = response.ResponseId;
        foreach (var message in response.Messages)
        {
            foreach (var content in message.Contents)
            {
                if (content is TextContent text)
                {
                    for (var i = 0; i < text.Text.Length; i += ChunkSize)
                    {
                        await Task.Yield();
                        cancellationToken.ThrowIfCancellationRequested();
                        yield return new ChatResponseUpdate(message.Role, text.Text.Substring(i, Math.Min(ChunkSize, text.Text.Length - i)))
                        {
                            ResponseId = responseId,
                            MessageId = message.MessageId,
                            ModelId = response.ModelId,
                        };
                    }
                }
                else
                {
                    yield return new ChatResponseUpdate(message.Role, [content])
                    {
                        ResponseId = responseId,
                        MessageId = message.MessageId,
                        ModelId = response.ModelId,
                    };
                }
            }
        }

        var final = new ChatResponseUpdate { ResponseId = responseId, FinishReason = response.FinishReason, ModelId = response.ModelId };
        if (response.Usage is { } usage)
        {
            final.Contents.Add(new UsageContent(usage));
        }

        yield return final;
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, ModelId)
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private ChatResponse Answer(IEnumerable<ChatMessage> messages, ChatOptions? options, bool streaming)
    {
        var list = messages.ToList();
        int callNumber;
        lock (_calls)
        {
            _calls.Add(new FakeChatCall(list, options, streaming));
            callNumber = _calls.Count;
        }

        Func<ChatResponse>? queued = null;
        lock (_queue)
        {
            if (_queue.Count > 0)
            {
                queued = _queue.Dequeue();
            }
        }

        var response = queued is not null ? queued() : _responder(list, options);
        response.ResponseId ??= $"fake-{callNumber}";
        response.ModelId ??= ModelId;
        response.Usage ??= new UsageDetails
        {
            InputTokenCount = EstimateTokens(string.Concat(list.Select(m => m.Text))),
            OutputTokenCount = EstimateTokens(response.Text),
        };
        response.Usage.TotalTokenCount ??= response.Usage.InputTokenCount + response.Usage.OutputTokenCount;
        return response;
    }

    private static long EstimateTokens(string text) => Math.Max(1, text.Length / 4);
}
