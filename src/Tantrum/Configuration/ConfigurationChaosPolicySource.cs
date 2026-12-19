using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace Tantrum.Configuration;

/// <summary>
/// Reads the policy from configuration and follows reloads, so chaos can be switched on and off
/// in a running staging environment by editing appsettings (or an App Configuration key).
/// An invalid edit keeps the previous policy and is reported through <see cref="LastError"/>.
/// </summary>
public sealed class ConfigurationChaosPolicySource : IChaosPolicySource, IDisposable
{
    private readonly IConfiguration _section;
    private readonly IDisposable _subscription;
    private ChaosPolicy _current;

    /// <summary>Loads the policy now and subscribes to changes.</summary>
    /// <exception cref="ChaosConfigurationException">When the initial configuration is invalid.</exception>
    public ConfigurationChaosPolicySource(IConfiguration section)
    {
        _section = section ?? throw new ArgumentNullException(nameof(section));
        _current = TantrumOptions.LoadPolicy(section);
        _subscription = ChangeToken.OnChange(section.GetReloadToken, Reload);
    }

    /// <inheritdoc />
    public ChaosPolicy Current => Volatile.Read(ref _current);

    /// <summary>The error from the last failed reload, if the latest reload failed.</summary>
    public Exception? LastError { get; private set; }

    /// <summary>Raised after a successful reload.</summary>
    public event Action<ChaosPolicy>? Reloaded;

    private void Reload()
    {
        try
        {
            var policy = TantrumOptions.LoadPolicy(_section);
            Volatile.Write(ref _current, policy);
            LastError = null;
            Reloaded?.Invoke(policy);
        }
        catch (ChaosConfigurationException ex)
        {
            LastError = ex;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _subscription.Dispose();
}
