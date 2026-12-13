namespace MyAgents.Testing;

/// <summary>An operation of <see cref="FakeExecutionEnvironmentProvider"/>, for call assertions and failure injection.</summary>
public enum FakeEnvironmentOperation
{
    /// <summary><c>AcquireAsync</c>.</summary>
    Acquire,

    /// <summary><c>FindAsync</c>.</summary>
    Find,

    /// <summary><c>ProbeAsync</c>.</summary>
    Probe,

    /// <summary><c>CaptureAsync</c>.</summary>
    Capture,

    /// <summary><c>RestoreAsync</c>.</summary>
    Restore,

    /// <summary><c>SuspendAsync</c>.</summary>
    Suspend,

    /// <summary><c>ResumeAsync</c>.</summary>
    Resume,

    /// <summary><c>ReleaseAsync</c>.</summary>
    Release,

    /// <summary><c>DeleteCheckpointAsync</c>.</summary>
    DeleteCheckpoint,
}
