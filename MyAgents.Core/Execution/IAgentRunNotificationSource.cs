namespace MyAgents.Core.Execution;

/// <summary>
/// Optional capability of a run backend: wake a waiting worker as soon as work is available instead of waiting for the
/// next poll. Implementations must return <see langword="false"/> when the timeout elapses, and must not throw when the
/// transport is unavailable — a worker treats a missing notification as a slow poll, never as a failure.
/// </summary>
/// <remarks>
/// This is additive: a backend that does not implement it keeps working through
/// <see cref="MyAgents.Runtime.Workers.AgentRunWorkerOptions.IdlePollInterval"/>, and the worker only uses it when
/// <see cref="MyAgents.Runtime.Workers.AgentRunWorkerOptions.UseNotifications"/> is enabled.
/// </remarks>
public interface IAgentRunNotificationSource
{
    /// <summary>
    /// Waits up to <paramref name="timeout"/> for a notification that a run became claimable.
    /// </summary>
    /// <returns><see langword="true"/> when a notification arrived; <see langword="false"/> on timeout.</returns>
    ValueTask<bool> WaitForRunAvailableAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}
