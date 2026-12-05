namespace MyAgents.Core.Execution;

/// <summary>Identifies which resource ceiling of an <see cref="ExecutionBudget"/> was exceeded.</summary>
public enum ExecutionBudgetKind
{
    /// <summary>Cumulative prompt + completion token ceiling.</summary>
    Tokens = 0,

    /// <summary>Cumulative tool call count ceiling.</summary>
    ToolCalls = 1,

    /// <summary>Wall-clock turn duration ceiling.</summary>
    Duration = 2
}
