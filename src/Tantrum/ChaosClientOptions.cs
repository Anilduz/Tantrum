using Microsoft.Extensions.Logging;

namespace Tantrum;

/// <summary>Per-client settings that are not part of the policy itself.</summary>
public sealed class ChaosClientOptions
{
    /// <summary>Name used in the journal, logs and telemetry tags. Give primary and fallback clients different names.</summary>
    public string Name { get; set; } = "default";

    /// <summary>Where calls and faults are recorded. Optional.</summary>
    public ChaosJournal? Journal { get; set; }

    /// <summary>Clock used for injected delays and journal timestamps.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>Logs a warning for each injected fault. Optional.</summary>
    public ILogger? Logger { get; set; }
}
