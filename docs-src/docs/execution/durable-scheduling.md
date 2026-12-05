# Durable Scheduling for Agent Runs (RFC 0003)

`MyAgents.Runtime.Workers`, `MyAgents.Runtime.Workers.Sqlite`, and `MyAgents.Runtime.Workers.Postgres` support durable, recurring UTC schedules that submit at most one `AgentRunRequest` per scheduled occurrence—even across multiple scheduler replicas and process restarts.

## Overview

- **UTC 5-field cron (`CronSchedule`):** Zero-dependency, NativeAOT-safe parser supporting `*`, `*/n`, ranges (`a-b`), stepped ranges (`a-b/n`), and comma-separated lists.
- **Schedule lifecycle (`IAgentScheduleStore`):** Create/update (`UpsertAsync`), pause (`PauseAsync`), resume (`ResumeAsync`), list (`ListAsync`), and remove (`RemoveAsync`) schedules targeting any registered `HandlerId`.
- **At-most-once per occurrence:** Each scheduled occurrence uses a deterministic idempotency key (`schedule:{scheduleId}:{occurrenceUtc:yyyyMMddTHHmm'Z'}`) paired with compare-and-swap watermark advancement (`TryAdvanceAsync`), so two concurrent scheduler instances never submit duplicate runs.

## Missed-Occurrence Policies

When a scheduler restarts after downtime and encounters a schedule with `NextRunAtUtc <= nowUtc`:

| Policy | Behavior |
| --- | --- |
| `MissedOccurrencePolicy.Skip` *(default)* | Fires `NextRunAtUtc` if within `GraceWindow` (default 1 minute); otherwise skips missed occurrences and advances to the next future occurrence. |
| `MissedOccurrencePolicy.CatchUpOne` | Fires a single run for the most recent missed occurrence `<= nowUtc`, then advances to the next future occurrence. |
| `MissedOccurrencePolicy.CatchUpAll` | Fires one run per missed occurrence in chronological order, bounded by `AgentRunSchedulerOptions.MaxCatchUpOccurrences` (default 10). |

## Configuration

```csharp
builder.Services.AddSingleton<IAgentRunBackend>(_ =>
    new SqliteAgentRunBackend("agent-runs.db"));
builder.Services.AddSingleton<IAgentScheduleStore>(_ =>
    new SqliteAgentScheduleStore("agent-runs.db"));

builder.Services.AddMyAgentsRunWorker();
builder.Services.AddMyAgentsRunScheduler(options =>
{
    options.PollInterval = TimeSpan.FromSeconds(15);
    options.GraceWindow = TimeSpan.FromMinutes(1);
    options.MaxCatchUpOccurrences = 10;
});
```

## Related Reading

- [Durable Runs & Batch Workers](durable-runs.md)
- [Mid-Turn Checkpointing (RFC 0002)](mid-turn-checkpointing.md)
- [RFC 0003 Design Document](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0003-durable-scheduling.md)
