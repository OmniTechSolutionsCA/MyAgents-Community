namespace MyAgents.Core.Execution;

/// <summary>Lifecycle status of a durable agent run schedule.</summary>
public enum AgentScheduleStatus
{
    /// <summary>The schedule is active and eligible to submit runs when due.</summary>
    Active = 0,

    /// <summary>The schedule is paused and will not submit runs until resumed.</summary>
    Paused = 1
}
