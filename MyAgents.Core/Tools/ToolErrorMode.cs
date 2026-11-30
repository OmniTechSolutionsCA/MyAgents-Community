namespace MyAgents.Core.Tools;

/// <summary>
/// Controls how a tool invocation failure is surfaced to the agent loop.
/// </summary>
public enum ToolErrorMode
{
    /// <summary>
    /// The exception propagates out of the turn (default, preserves historical behavior).
    /// </summary>
    Throw = 0,

    /// <summary>
    /// The failure is converted into a JSON error payload and returned to the model as the
    /// tool result, allowing the model to observe the error and self-correct. Approval
    /// rejections and cancellation still propagate.
    /// </summary>
    ReturnToModel = 1,
}
