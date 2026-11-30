namespace MyAgents.Core.Tools;

/// <summary>
/// Describes what happens when a tool loop limit is reached.
/// </summary>
public enum ToolLoopExitBehavior
{
    /// <summary>
    /// The limit is advisory: the call proceeds and the loop continues. Use this to observe
    /// runaway loops without changing behavior.
    /// </summary>
    Continue = 0,

    /// <summary>
    /// Abort the turn by throwing <see cref="ToolLoopLimitExceededException"/>. This is the
    /// default.
    /// </summary>
    Error = 1,

    /// <summary>
    /// Do not invoke the tool. Return a payload telling the model the limit was reached and that
    /// it must answer without further tool calls. The runtime disables tools for the remainder of
    /// the turn.
    /// </summary>
    End = 2,
}
