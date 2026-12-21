using MyAgents.Core.Environments;

namespace MyAgents.Runtime.Workers;

/// <summary>When the coordinator captures an environment checkpoint around a turn checkpoint (RFC 0019 §5.4).</summary>
public enum EnvironmentCapturePolicy
{
    /// <summary>Capture when the turn suspends for approval. Tool-round checkpoints reference no environment capture.</summary>
    OnSuspend = 0,

    /// <summary>Capture after every completed tool round, before that round's agent checkpoint is committed.</summary>
    EveryRound = 1,
}

/// <summary>What the worker does with a live environment when a run pauses for input (RFC 0019 §5.6).</summary>
public enum EnvironmentSuspendPolicy
{
    /// <summary>Pause the environment with its memory/state kept.</summary>
    Suspend = 0,

    /// <summary>Release the environment after the suspend checkpoint is committed; the paired capture is restored on resume.</summary>
    CaptureAndRelease = 1,

    /// <summary>Leave the environment running while the run waits for input.</summary>
    KeepRunning = 2,
}

/// <summary>What the worker does with a live environment when a run reaches a terminal state (RFC 0019 §5.6).</summary>
public enum EnvironmentTerminalPolicy
{
    /// <summary>Release the environment.</summary>
    Release = 0,

    /// <summary>Capture a terminal checkpoint, then release the environment.</summary>
    CaptureThenRelease = 1,

    /// <summary>Keep the environment until <see cref="ExecutionEnvironmentOptions.RetainedDuration"/> elapses; the reaper then releases it.</summary>
    Retain = 2,
}

/// <summary>Settings for durable execution environment coordination in the hosted run worker.</summary>
public sealed class ExecutionEnvironmentOptions
{
    /// <summary>Capture policy for turn checkpoints. Defaults to <see cref="EnvironmentCapturePolicy.OnSuspend"/>.</summary>
    public EnvironmentCapturePolicy CapturePolicy { get; set; } = EnvironmentCapturePolicy.OnSuspend;

    /// <summary>Action applied when a run pauses for input. Defaults to <see cref="EnvironmentSuspendPolicy.CaptureAndRelease"/>.</summary>
    public EnvironmentSuspendPolicy SuspendPolicy { get; set; } = EnvironmentSuspendPolicy.CaptureAndRelease;

    /// <summary>Action applied when a run reaches a terminal state. Defaults to <see cref="EnvironmentTerminalPolicy.Release"/>.</summary>
    public EnvironmentTerminalPolicy TerminalPolicy { get; set; } = EnvironmentTerminalPolicy.Release;

    /// <summary>How long <see cref="EnvironmentTerminalPolicy.Retain"/> keeps an environment. Defaults to one hour.</summary>
    public TimeSpan RetainedDuration { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Environment to acquire when a run first asks for its environment.</summary>
    public EnvironmentSpec? Spec { get; set; }

    /// <summary>Template used when <see cref="Spec"/> is not set and exactly one provider is registered. Defaults to <c>default</c>.</summary>
    public string DefaultTemplate { get; set; } = "default";

    /// <summary>Minimum environment isolation required before agent-issued commands run (RFC 0020 §5.6). Defaults to <see cref="EnvironmentIsolation.Container"/>.</summary>
    public EnvironmentIsolation MinimumIsolationForCommands { get; set; } = EnvironmentIsolation.Container;

    /// <summary>When true, permits commands in environments below <see cref="MinimumIsolationForCommands"/> (explicit local-development opt-in).</summary>
    public bool AllowUnisolatedCommands { get; set; }

    /// <summary>How often the reaper scans open bindings. Defaults to one minute.</summary>
    public TimeSpan ReaperInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Maximum bindings the reaper examines per scan. Defaults to 100.</summary>
    public int ReaperBatchSize { get; set; } = 100;

    internal void Validate()
    {
        if (RetainedDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RetainedDuration), "RetainedDuration must be positive.");
        if (ReaperInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ReaperInterval), "ReaperInterval must be positive.");
        if (ReaperBatchSize < 1)
            throw new ArgumentOutOfRangeException(nameof(ReaperBatchSize), "ReaperBatchSize must be at least one.");
        if (Spec is not null && (string.IsNullOrWhiteSpace(Spec.ProviderId) || string.IsNullOrWhiteSpace(Spec.Template)))
            throw new ArgumentException("The configured environment spec requires a provider ID and template.", nameof(Spec));
    }
}
