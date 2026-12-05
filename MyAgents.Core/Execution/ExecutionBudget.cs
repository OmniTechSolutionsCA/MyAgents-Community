namespace MyAgents.Core.Execution;

/// <summary>
/// Runtime-enforced resource ceilings for a single agent turn.
/// Configure as a runtime default or override per turn via <see cref="AgentTurnContext.Capabilities"/>.
/// </summary>
/// <param name="MaxTotalTokens">Optional maximum cumulative prompt + completion tokens.</param>
/// <param name="MaxToolCalls">Optional maximum number of tool calls invoked during the turn.</param>
/// <param name="MaxDuration">Optional maximum wall-clock duration for the turn.</param>
public sealed record ExecutionBudget(
    int? MaxTotalTokens = null,
    int? MaxToolCalls = null,
    TimeSpan? MaxDuration = null)
{
    /// <summary>Validates that any configured limits are positive.</summary>
    public void Validate()
    {
        if (MaxTotalTokens is <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxTotalTokens), "MaxTotalTokens must be greater than zero when specified.");
        if (MaxToolCalls is <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxToolCalls), "MaxToolCalls must be greater than zero when specified.");
        if (MaxDuration is { } duration && duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(MaxDuration), "MaxDuration must be positive when specified.");
    }
}
