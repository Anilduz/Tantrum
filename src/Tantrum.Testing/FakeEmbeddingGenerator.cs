using Microsoft.Extensions.AI;

namespace Tantrum.Testing;

/// <summary>An offline embedding generator that returns stable pseudo-random vectors derived from the input text.</summary>
public sealed class FakeEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private int _callCount;

    /// <summary>Creates the generator.</summary>
    /// <param name="dimensions">Vector length.</param>
    public FakeEmbeddingGenerator(int dimensions = 8)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(dimensions, 1);
        Dimensions = dimensions;
    }

    /// <summary>Vector length.</summary>
    public int Dimensions { get; }

    /// <summary>Number of calls received.</summary>
    public int CallCount => Volatile.Read(ref _callCount);

    /// <inheritdoc />
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _callCount);
        var result = new GeneratedEmbeddings<Embedding<float>>(values.Select(Embed));
        return Task.FromResult(result);
    }

    private Embedding<float> Embed(string value)
    {
        var seed = 17;
        foreach (var ch in value)
        {
            seed = unchecked(seed * 31 + ch);
        }

        var rng = new Random(seed);
        var vector = new float[Dimensions];
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] = (float)(rng.NextDouble() * 2 - 1);
        }

        return new Embedding<float>(vector) { ModelId = "fake-embedding" };
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <inheritdoc />
    public void Dispose()
    {
    }
}
