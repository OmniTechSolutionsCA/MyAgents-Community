namespace MyAgents.Core.Environments;

/// <summary>What a provider reports about a handle (RFC 0019 §5.2).</summary>
public enum EnvironmentProbe
{
    /// <summary>The environment exists and is running.</summary>
    Running = 0,

    /// <summary>The environment exists and is paused; <see cref="IExecutionEnvironmentProvider.ResumeAsync"/> resumes it.</summary>
    Suspended = 1,

    /// <summary>The environment no longer exists, for example because it was released or expired.</summary>
    Gone = 2,
}
