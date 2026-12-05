namespace MyAgents.Core.Execution;

/// <summary>
/// Configuration for a durable recurring UTC schedule targeting a registered <see cref="IAgentRunHandler"/>.
/// </summary>
/// <param name="ScheduleId">Stable, unique identifier for this schedule.</param>
/// <param name="CronExpression">Standard 5-field UTC cron expression (<c>minute hour dom month dow</c>).</param>
/// <param name="HandlerId">Stable identifier of the target <see cref="IAgentRunHandler"/>.</param>
/// <param name="InputJson">Versioned JSON payload passed to each submitted <see cref="AgentRunRequest"/>.</param>
/// <param name="ScopeKey">Optional partition/scope key forwarded to each submitted run.</param>
/// <param name="MaxAttempts">Maximum handler attempts for each submitted run.</param>
/// <param name="MissedPolicy">Policy applied when occurrences are missed during downtime.</param>
public sealed record AgentScheduleDefinition(
    string ScheduleId,
    string CronExpression,
    string HandlerId,
    string InputJson,
    string? ScopeKey = null,
    int MaxAttempts = 3,
    MissedOccurrencePolicy MissedPolicy = MissedOccurrencePolicy.Skip);
