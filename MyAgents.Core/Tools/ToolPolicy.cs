namespace MyAgents.Core.Tools;

/// <summary>
/// The per-tool policy overrides registered in a <see cref="ToolPolicyRegistry"/>.
/// </summary>
/// <param name="Error">The error-surfacing override, or <see langword="null"/> to inherit.</param>
/// <param name="Retry">The retry/timeout override, or <see langword="null"/> to inherit.</param>
public sealed record ToolPolicy(ToolErrorPolicy? Error = null, ToolRetryPolicy? Retry = null);
