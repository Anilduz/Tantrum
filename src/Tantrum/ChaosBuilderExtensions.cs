using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tantrum.Configuration;

namespace Tantrum;

/// <summary>Adds chaos to <see cref="ChatClientBuilder"/> and <see cref="EmbeddingGeneratorBuilder{TInput, TEmbedding}"/> pipelines.</summary>
public static class ChaosBuilderExtensions
{
    /// <summary>Injects faults described by <paramref name="policy"/>.</summary>
    /// <remarks>Put it last in the pipeline (closest to the provider) so your retry and fallback layers see the faults.</remarks>
    public static ChatClientBuilder UseChaos(this ChatClientBuilder builder, ChaosPolicy policy, Action<ChaosClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(policy);
        return builder.Use((inner, services) => new ChaosChatClient(inner, policy, CreateOptions(services, configure)));
    }

    /// <summary>Injects faults built with the fluent API.</summary>
    public static ChatClientBuilder UseChaos(this ChatClientBuilder builder, Action<ChaosPolicyBuilder> configurePolicy, Action<ChaosClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(configurePolicy);
        var policyBuilder = new ChaosPolicyBuilder();
        configurePolicy(policyBuilder);
        return builder.UseChaos(policyBuilder.Build(), configure);
    }

    /// <summary>Injects faults described by a configuration section and follows its reloads. A missing section disables chaos.</summary>
    public static ChatClientBuilder UseChaos(this ChatClientBuilder builder, IConfiguration section, Action<ChaosClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(section);
        return builder.Use((inner, services) =>
            new ChaosChatClient(inner, new ConfigurationChaosPolicySource(section), CreateOptions(services, configure)));
    }

    /// <summary>
    /// Injects faults described by the <paramref name="sectionName"/> section of the app's <see cref="IConfiguration"/>
    /// (resolved from the service provider). A missing section disables chaos, which makes it safe to leave in production code.
    /// </summary>
    public static ChatClientBuilder UseChaosFromConfiguration(this ChatClientBuilder builder, string sectionName = TantrumOptions.DefaultSectionName, Action<ChaosClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(sectionName);
        return builder.Use((inner, services) =>
        {
            var configuration = services.GetService<IConfiguration>()
                ?? throw new InvalidOperationException("UseChaosFromConfiguration needs an IConfiguration in the service provider.");
            return new ChaosChatClient(inner, new ConfigurationChaosPolicySource(configuration.GetSection(sectionName)), CreateOptions(services, configure));
        });
    }

    /// <summary>Wraps an existing client directly, without a builder.</summary>
    public static ChaosChatClient WithChaos(this IChatClient client, ChaosPolicy policy, Action<ChaosClientOptions>? configure = null)
    {
        var options = new ChaosClientOptions();
        configure?.Invoke(options);
        return new ChaosChatClient(client, policy, options);
    }

    /// <summary>Injects latency and errors into an embedding generator.</summary>
    public static EmbeddingGeneratorBuilder<TInput, TEmbedding> UseChaos<TInput, TEmbedding>(
        this EmbeddingGeneratorBuilder<TInput, TEmbedding> builder, ChaosPolicy policy, Action<ChaosClientOptions>? configure = null)
        where TEmbedding : Embedding
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(policy);
        return builder.Use((inner, services) => new ChaosEmbeddingGenerator<TInput, TEmbedding>(inner, policy, CreateOptions(services, configure)));
    }

    /// <summary>Injects latency and errors described by a configuration section into an embedding generator.</summary>
    public static EmbeddingGeneratorBuilder<TInput, TEmbedding> UseChaos<TInput, TEmbedding>(
        this EmbeddingGeneratorBuilder<TInput, TEmbedding> builder, IConfiguration section, Action<ChaosClientOptions>? configure = null)
        where TEmbedding : Embedding
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(section);
        return builder.Use((inner, services) =>
            new ChaosEmbeddingGenerator<TInput, TEmbedding>(inner, new ConfigurationChaosPolicySource(section), CreateOptions(services, configure)));
    }

    /// <summary>Wraps an existing embedding generator directly.</summary>
    public static ChaosEmbeddingGenerator<TInput, TEmbedding> WithChaos<TInput, TEmbedding>(
        this IEmbeddingGenerator<TInput, TEmbedding> generator, ChaosPolicy policy, Action<ChaosClientOptions>? configure = null)
        where TEmbedding : Embedding
    {
        var options = new ChaosClientOptions();
        configure?.Invoke(options);
        return new ChaosEmbeddingGenerator<TInput, TEmbedding>(generator, policy, options);
    }

    private static ChaosClientOptions CreateOptions(IServiceProvider services, Action<ChaosClientOptions>? configure)
    {
        var options = new ChaosClientOptions
        {
            Journal = services.GetService<ChaosJournal>(),
            TimeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System,
            Logger = services.GetService<ILoggerFactory>()?.CreateLogger("Tantrum"),
        };
        configure?.Invoke(options);
        return options;
    }
}
