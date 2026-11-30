namespace MyAgents.Core.Tools;

/// <summary>
/// Thrown when a tool fails on every call for more consecutive rounds than the configured
/// <see cref="ToolErrorPolicy.MaxConsecutiveErrors"/> budget allows.
/// </summary>
/// <remarks>
/// The budget only applies when failures are returned to the model
/// (<see cref="ToolErrorMode.ReturnToModel"/>); in <see cref="ToolErrorMode.Throw"/> mode the
/// first failure already ends the turn.
/// </remarks>
public sealed class ToolErrorBudgetExceededException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ToolErrorBudgetExceededException"/> class.
    /// </summary>
    /// <param name="toolName">The tool that kept failing.</param>
    /// <param name="maxConsecutiveErrors">The configured budget that was exhausted.</param>
    /// <param name="lastError">The most recent tool failure, if available.</param>
    public ToolErrorBudgetExceededException(string toolName, int maxConsecutiveErrors, Exception? lastError = null)
        : base(
            $"Tool '{toolName}' failed {maxConsecutiveErrors} consecutive times; the configured tool error budget was exhausted.",
            lastError)
    {
        ToolName = toolName;
        MaxConsecutiveErrors = maxConsecutiveErrors;
    }

    /// <summary>Gets the tool that kept failing.</summary>
    public string ToolName { get; }

    /// <summary>Gets the configured budget that was exhausted.</summary>
    public int MaxConsecutiveErrors { get; }
}
