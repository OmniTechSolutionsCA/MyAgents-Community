namespace MyAgents.Core.Execution;

/// <summary>
/// Terminal exception thrown when an agent turn exceeds a configured <see cref="ExecutionBudget"/> ceiling.
/// </summary>
public sealed class ExecutionBudgetExceededException : Exception
{
    /// <summary>The budget dimension that was exceeded.</summary>
    public ExecutionBudgetKind Kind { get; }

    /// <summary>The configured ceiling (tokens, tool calls, or milliseconds).</summary>
    public double Limit { get; }

    /// <summary>The observed value that exceeded <see cref="Limit"/>.</summary>
    public double Observed { get; }

    /// <summary>Creates a budget-exceeded exception with structured limit and observed values.</summary>
    public ExecutionBudgetExceededException(
        ExecutionBudgetKind kind,
        double limit,
        double observed,
        string? message = null)
        : base(message ?? $"Execution budget exceeded for {kind}: observed {observed} exceeds limit {limit}.")
    {
        Kind = kind;
        Limit = limit;
        Observed = observed;
    }
}
