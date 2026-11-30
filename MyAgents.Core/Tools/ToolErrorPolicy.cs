namespace MyAgents.Core.Tools;

/// <summary>
/// Per-tool override of how a tool invocation failure is surfaced to the agent loop.
/// </summary>
/// <remarks>
/// A policy registered for a specific tool name in <see cref="ToolPolicyRegistry"/> takes
/// precedence over the runtime-wide <see cref="ToolErrorMode"/> and
/// <see cref="ToolErrorPolicy.MaxConsecutiveErrors"/> settings.
/// </remarks>
/// <param name="Mode">How the failure is surfaced.</param>
/// <param name="IncludeDetails">
/// When <see langword="true"/>, the full exception (including stack trace) is included in the
/// error payload returned to the model.
/// </param>
/// <param name="MaxConsecutiveErrors">
/// The number of consecutive rounds in which every call to this tool failed before the turn
/// aborts. Zero disables the budget for this tool.
/// </param>
public sealed record ToolErrorPolicy(
    ToolErrorMode Mode = ToolErrorMode.Throw,
    bool IncludeDetails = false,
    int MaxConsecutiveErrors = 3);
