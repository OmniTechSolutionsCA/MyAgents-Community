namespace MyAgents.Core.Environments;

/// <summary>
/// A restorable capture of an environment made by its provider: a snapshot ID, a paused-VM ID, an image tag. MAC stores
/// the reference, never the contents (RFC 0019 §3).
/// </summary>
/// <param name="Id">Provider-assigned identifier. Treat it as a secret: it may grant access to the captured contents.</param>
/// <param name="Kind">Provider-defined kind, such as <c>snapshot</c> or <c>paused</c>.</param>
/// <param name="CreatedAt">When the provider made the capture.</param>
/// <remarks>
/// A reference is immutable. A provider must keep the capture until it is deleted through
/// <see cref="IExecutionEnvironmentProvider.DeleteCheckpointAsync"/>, and must restore exactly this capture or throw
/// <see cref="EnvironmentCheckpointUnavailableException"/>; it never substitutes another or an empty environment.
/// </remarks>
public sealed record EnvironmentCheckpointRef(string Id, string Kind, DateTimeOffset CreatedAt);
