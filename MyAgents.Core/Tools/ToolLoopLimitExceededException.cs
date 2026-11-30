namespace MyAgents.Core.Tools;

/// <summary>
/// Thrown when a tool is called more often than the configured <see cref="ToolLoopPolicy"/> allows
/// and <see cref="ToolLoopPolicy.ExitBehavior"/> is <see cref="ToolLoopExitBehavior.Error"/>.
/// </summary>
public sealed class ToolLoopLimitExceededException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ToolLoopLimitExceededException"/> class.
    /// </summary>
    /// <param name="toolName">The tool that exceeded the limit.</param>
    /// <param name="reason">A description of the limit that was exceeded.</param>
    public ToolLoopLimitExceededException(string toolName, string reason)
        : base(reason)
    {
        ToolName = toolName;
    }

    /// <summary>Gets the tool that exceeded the limit.</summary>
    public string ToolName { get; }
}
