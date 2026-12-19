using Microsoft.Extensions.AI;

namespace Tantrum;

/// <summary>
/// An <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> decorator that injects latency and errors.
/// Content faults (broken JSON, tool calls...) do not apply to embeddings and are ignored.
/// </summary>
public sealed class ChaosEmbeddingGenerator<TInput, TEmbedding> : DelegatingEmbeddingGenerator<TInput, TEmbedding>
    where TEmbedding : Embedding
{
    private readonly ChaosEngine _engine;

    /// <summary>Wraps <paramref name="innerGenerator"/> with a fixed policy.</summary>
    public ChaosEmbeddingGenerator(IEmbeddingGenerator<TInput, TEmbedding> innerGenerator, ChaosPolicy policy, ChaosClientOptions? options = null)
        : this(innerGenerator, new StaticChaosPolicySource(policy ?? throw new ArgumentNullException(nameof(policy))), options)
    {
    }

    /// <summary>Wraps <paramref name="innerGenerator"/> with a policy that may change at runtime.</summary>
    public ChaosEmbeddingGenerator(IEmbeddingGenerator<TInput, TEmbedding> innerGenerator, IChaosPolicySource policySource, ChaosClientOptions? options = null)
        : base(innerGenerator)
    {
        _engine = new ChaosEngine(policySource, options);
    }

    /// <summary>How many calls this generator has seen.</summary>
    public int CallCount => _engine.CallCount;

    /// <summary>The journal, if one was configured.</summary>
    public ChaosJournal? Journal => _engine.Options.Journal;

    /// <inheritdoc />
    public override async Task<GeneratedEmbeddings<TEmbedding>> GenerateAsync(
        IEnumerable<TInput> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var call = _engine.Begin(ChaosOperation.GenerateEmbeddings);
        try
        {
            await call.BeforeCallAsync(cancellationToken).ConfigureAwait(false);
            var result = await base.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
            call.Succeeded();
            return result;
        }
        catch (Exception ex)
        {
            call.Failed(ex, cancellationToken);
            throw;
        }
    }
}
