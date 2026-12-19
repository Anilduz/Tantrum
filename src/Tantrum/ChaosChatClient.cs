using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Tantrum;

/// <summary>
/// An <see cref="IChatClient"/> decorator that injects faults according to a <see cref="ChaosPolicy"/>.
/// Errors and latency happen before the inner client is called; content faults (broken JSON,
/// bogus tool calls, refusals...) are applied to the inner client's real response.
/// </summary>
public sealed class ChaosChatClient : DelegatingChatClient
{
    private readonly ChaosEngine _engine;

    /// <summary>Wraps <paramref name="innerClient"/> with a fixed policy.</summary>
    public ChaosChatClient(IChatClient innerClient, ChaosPolicy policy, ChaosClientOptions? options = null)
        : this(innerClient, new StaticChaosPolicySource(policy ?? throw new ArgumentNullException(nameof(policy))), options)
    {
    }

    /// <summary>Wraps <paramref name="innerClient"/> with a policy that may change at runtime (e.g. from configuration).</summary>
    public ChaosChatClient(IChatClient innerClient, IChaosPolicySource policySource, ChaosClientOptions? options = null)
        : base(innerClient)
    {
        _engine = new ChaosEngine(policySource, options);
    }

    /// <summary>The policy in force right now.</summary>
    public ChaosPolicy Policy => _engine.Policy;

    /// <summary>How many calls this client has seen.</summary>
    public int CallCount => _engine.CallCount;

    /// <summary>The journal, if one was configured.</summary>
    public ChaosJournal? Journal => _engine.Options.Journal;

    /// <summary>The client name used in the journal and telemetry.</summary>
    public string Name => _engine.Options.Name;

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var call = _engine.Begin(ChaosOperation.GetResponse);
        try
        {
            await call.BeforeCallAsync(cancellationToken).ConfigureAwait(false);
            var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            call.ApplyResponseFaults(response);
            if (call.StreamFault is { } stream)
            {
                // Without streaming the whole body is lost when the connection drops.
                call.RecordFault(stream.Fault, "connection dropped while reading the response body");
                throw StreamInterruptedFault.CreateException();
            }

            call.Succeeded();
            return response;
        }
        catch (Exception ex)
        {
            call.Failed(ex, cancellationToken);
            throw;
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var call = _engine.Begin(ChaosOperation.GetStreamingResponse);
        var finished = false;
        try
        {
            try
            {
                await call.BeforeCallAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                call.Failed(ex, cancellationToken);
                throw;
            }

            var source = call.HasResponseFaults
                ? BufferAndMutate(call, base.GetStreamingResponseAsync(messages, options, cancellationToken), cancellationToken)
                : base.GetStreamingResponseAsync(messages, options, cancellationToken);

            var cutAfter = call.StreamFault is { } sf ? sf.Fault.ResolveCutPoint(sf.Rng) : (int?)null;

            await using var enumerator = source.GetAsyncEnumerator(cancellationToken);
            ChatResponseUpdate? pending = null;
            var yielded = 0;
            while (true)
            {
                ChatResponseUpdate? next;
                try
                {
                    next = await enumerator.MoveNextAsync().ConfigureAwait(false) ? enumerator.Current : null;
                }
                catch (Exception ex)
                {
                    call.Failed(ex, cancellationToken);
                    throw;
                }

                if (cutAfter is { } cut && (yielded >= cut || next is null) && pending is not null)
                {
                    // Interrupt here. If the stream is shorter than the cut point, the last update is still lost.
                    var fault = call.StreamFault!.Value.Fault;
                    call.RecordFault(fault, $"stopped after {yielded} update(s){(fault.Silent ? ", silently" : "")}");
                    if (fault.Silent)
                    {
                        call.Succeeded();
                        finished = true;
                        yield break;
                    }

                    var ex = StreamInterruptedFault.CreateException();
                    call.Failed(ex, cancellationToken);
                    throw ex;
                }

                if (pending is not null)
                {
                    yield return pending;
                    yielded++;
                }

                if (next is null)
                {
                    break;
                }

                pending = next;
            }

            call.Succeeded();
            finished = true;
        }
        finally
        {
            if (!finished)
            {
                call.Abandoned();
            }
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> BufferAndMutate(
        ChaosCall call, IAsyncEnumerable<ChatResponseUpdate> inner, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in inner.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            updates.Add(update);
        }

        var response = updates.ToChatResponse();
        call.ApplyResponseFaults(response);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }
}
