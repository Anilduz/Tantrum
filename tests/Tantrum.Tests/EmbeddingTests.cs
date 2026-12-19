namespace Tantrum.Tests;

public class EmbeddingTests
{
    [Fact]
    public async Task Embedding_generator_gets_errors()
    {
        var inner = new FakeEmbeddingGenerator();
        var generator = inner.WithChaos(ChaosPolicy.Create(1).Inject(ChaosFault.ServiceUnavailable()).OnCalls(1).Build(), o => o.Journal = new ChaosJournal());

        await Assert.ThrowsAsync<ChaosHttpException>(() => generator.GenerateAsync(["a"]));
        var result = await generator.GenerateAsync(["a", "b"]);

        Assert.Equal(2, result.Count);
        Assert.Equal(1, inner.CallCount);
        Assert.Equal(ChaosOperation.GenerateEmbeddings, generator.Journal!.Faults.Single().Operation);
    }

    [Fact]
    public async Task Embedding_generator_ignores_chat_only_faults()
    {
        var generator = new FakeEmbeddingGenerator().WithChaos(ChaosPolicy.Create(1)
            .Inject(ChaosFault.MalformedJson()).Always()
            .Inject(ChaosFault.StreamInterrupted()).Always()
            .Inject(ChaosFault.Latency(TimeSpan.FromMilliseconds(5))).Always()
            .Build(), o => o.Journal = new ChaosJournal());

        await generator.GenerateAsync(["a"]);

        Assert.Equal([ChaosFaultKind.Latency], generator.Journal!.Faults.Select(f => f.Kind));
    }

    [Fact]
    public async Task Embedding_builder_extension_wires_chaos()
    {
        var policy = ChaosPolicy.Create(1).Inject(ChaosFault.Timeout()).Always().Build();
        using var generator = new EmbeddingGeneratorBuilder<string, Embedding<float>>(new FakeEmbeddingGenerator())
            .UseChaos(policy)
            .Build();

        await Assert.ThrowsAsync<TaskCanceledException>(() => generator.GenerateAsync(["a"]));
    }

    [Fact]
    public async Task Fake_embeddings_are_stable()
    {
        var generator = new FakeEmbeddingGenerator(dimensions: 4);

        var first = await generator.GenerateAsync(["merhaba"]);
        var second = await generator.GenerateAsync(["merhaba"]);

        Assert.Equal(4, first[0].Vector.Length);
        Assert.Equal(first[0].Vector.ToArray(), second[0].Vector.ToArray());
    }
}
