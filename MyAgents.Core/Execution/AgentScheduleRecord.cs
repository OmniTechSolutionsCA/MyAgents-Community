namespace MyAgents.Core.Execution;

/// <summary>Persisted state of a durable recurring agent run schedule.</summary>
/// <param name="Definition">Schedule definition and target run template.</param>
/// <param name="Status">Current lifecycle status (active or paused).</param>
/// <param name="NextRunAtUtc">Next UTC occurrence timestamp due to fire.</param>
/// <param name="LastTriggeredAtUtc">Most recent UTC occurrence timestamp that was triggered, if any.</param>
/// <param name="CreatedAtUtc">UTC timestamp when the schedule was first created.</param>
/// <param name="UpdatedAtUtc">UTC timestamp when the schedule was last modified.</param>
public sealed record AgentScheduleRecord(
    AgentScheduleDefinition Definition,
    AgentScheduleStatus Status,
    DateTimeOffset NextRunAtUtc,
    DateTimeOffset? LastTriggeredAtUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);
