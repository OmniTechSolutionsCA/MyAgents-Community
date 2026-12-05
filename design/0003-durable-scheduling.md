# RFC 0003 — Durable Scheduling for Agent Runs

- **Status:** Proposed (tracks [#59](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/59))
- **Target:** `MyAgents.Core` (contracts + UTC cron parser) + `MyAgents.Runtime.Workers` (`AgentRunSchedulerService`) + `MyAgents.Runtime.Workers.Sqlite` (`SqliteAgentScheduleStore`) + `MyAgents.Runtime.Workers.Postgres` (`PostgresAgentScheduleStore`)
- **Branch:** `feat/durable-scheduling`
- **Location:** `design/` — tracked in git outside `docs-src/docfx.json`'s content globs.

---

## 1. Problem

`MyAgents.Runtime.Workers` supports durable run submission, scoped idempotency, lease fencing, and crash recovery via `IAgentRunBackend`, but it has **no durable scheduling primitive** for recurring UTC agent runs (e.g., nightly reports, periodic inbox triage, hourly compliance checks).

Applications today must wire external cron daemons or ad-hoc `PeriodicTimer` loops that:
- Lose schedule state or fire inconsistently across restarts.
- Submit duplicate runs when two replicas run the same timer concurrently.
- Have no defined policy for missed occurrences during downtime.

### Goals

- Provide a provider-neutral `IAgentScheduleStore` contract in `MyAgents.Core` to **create/update, pause, resume, list, and remove** UTC schedules targeting any registered `HandlerId`.
- Provide a zero-dependency, NativeAOT-safe 5-field UTC cron evaluator (`CronSchedule`) in `MyAgents.Core`.
- Guarantee **at-most-one durable run per scheduled occurrence** even when two or more `AgentRunSchedulerService` instances run concurrently.
- Define explicit, deterministic **missed-occurrence policies** (`Skip`, `CatchUpOne`, `CatchUpAll`) verified across restarts using `TimeProvider`.
- Ship durable `SqliteAgentScheduleStore` (and `PostgresAgentScheduleStore` or in-memory test store) with zero breaking changes to `IAgentRunBackend`.

### Out of scope

- Sub-minute (6-field seconds) cron expressions or IANA local-timezone / DST-aware scheduling (UTC-only in Phase 1).
- One-shot delayed run queues (`RunAt` on `AgentRunRequest`) — may be added separately.
- UI/dashboard management of schedules.

---

## 2. Verified platform constraints

Every claim below was checked against the current commit on `main`:

1. **Scoped idempotency already exists on `AgentRunRequest` and `IAgentRunBackend`.**
   `AgentRunRequest` (`MyAgents.Core/Execution/AgentRunRequest.cs:12-20`) carries `string? IdempotencyKey` and `string? ScopeKey`. `IAgentRunBackend.SubmitAsync` (`MyAgents.Core/Execution/IAgentRunBackend.cs:15-17`) deduplicates matching `(ScopeKey, IdempotencyKey)` pairs and returns `AgentRunSubmission(RunId, WasDeduplicated: true)`.
2. **SQLite enforces atomic transactional idempotency.**
   `SqliteAgentRunBackend.SubmitAsync` (`MyAgents.Runtime.Workers.Sqlite/SqliteAgentRunBackend.cs:56-74`) runs an immediate write transaction (`deferred: false`) and checks `FindByIdempotencyKeyAsync` before inserting, so two scheduler instances submitting the same deterministic occurrence key will produce **at most one** durable run.
3. **`TimeProvider` is already the standard clock abstraction.**
   `SqliteAgentRunBackend` accepts `TimeProvider? timeProvider = null` (`SqliteAgentRunBackend.cs:24,43`), enabling deterministic time-advancement tests with zero wall-clock sleeps.
4. **Worker DI follows additive registration.**
   `AgentRunWorkerServiceCollectionExtensions.AddMyAgentsRunWorker` (`MyAgents.Runtime.Workers/AgentRunWorkerServiceCollectionExtensions.cs:20-42`) registers hosted services and options via `IServiceCollection` without coupling `MyAgents.Core` to `Microsoft.Extensions.Hosting`.
5. **Public API is baselined.**
   `PublicApiApprovalTests` diffs exported surfaces against `community/tests/MyAgents.Community.Tests/Baselines/*.approved.txt`. New public types in `MyAgents.Core`, `MyAgents.Runtime.Workers`, and `MyAgents.Runtime.Workers.Sqlite` require updating their baselines.

---

## 3. Proposed contracts (`MyAgents.Core.Execution`)

### 3.1 `MissedOccurrencePolicy` & `AgentScheduleStatus`

```csharp
namespace MyAgents.Core.Execution;

public enum MissedOccurrencePolicy
{
    /// <summary>Discard all occurrences missed while paused or down; advance to the next future occurrence.</summary>
    Skip = 0,

    /// <summary>Fire at most one run for the most recent missed occurrence, then advance to the next future occurrence.</summary>
    CatchUpOne = 1,

    /// <summary>Fire one run for every missed occurrence (bounded by MaxCatchUpOccurrences on the scheduler).</summary>
    CatchUpAll = 2
}

public enum AgentScheduleStatus
{
    Active = 0,
    Paused = 1
}
```

### 3.2 `AgentScheduleDefinition` & `AgentScheduleRecord`

```csharp
public sealed record AgentScheduleDefinition(
    string ScheduleId,
    string CronExpression,
    string HandlerId,
    string InputJson,
    string? ScopeKey = null,
    int MaxAttempts = 3,
    MissedOccurrencePolicy MissedPolicy = MissedOccurrencePolicy.Skip);

public sealed record AgentScheduleRecord(
    AgentScheduleDefinition Definition,
    AgentScheduleStatus Status,
    DateTimeOffset NextRunAtUtc,
    DateTimeOffset? LastTriggeredAtUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);
```

### 3.3 `CronSchedule` (UTC 5-field parser & evaluator)

Zero-dependency, NativeAOT-safe standard 5-field UTC cron (`minute hour day-of-month month day-of-week`) supporting `*`, `*/n`, `a-b`, `a-b/n`, and comma-separated lists:

```csharp
public sealed class CronSchedule
{
    public string Expression { get; }
    public static CronSchedule Parse(string expression);
    public static bool TryParse(string expression, out CronSchedule? schedule);
    public DateTimeOffset GetNextOccurrenceUtc(DateTimeOffset afterUtc);
}
```

### 3.4 `IAgentScheduleStore`

```csharp
public interface IAgentScheduleStore
{
    ValueTask<AgentScheduleRecord> UpsertAsync(
        AgentScheduleDefinition definition,
        CancellationToken cancellationToken = default);

    ValueTask<AgentScheduleRecord?> GetAsync(
        string scheduleId,
        CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<AgentScheduleRecord>> ListAsync(
        CancellationToken cancellationToken = default);

    ValueTask<bool> PauseAsync(
        string scheduleId,
        CancellationToken cancellationToken = default);

    ValueTask<bool> ResumeAsync(
        string scheduleId,
        CancellationToken cancellationToken = default);

    ValueTask<bool> RemoveAsync(
        string scheduleId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns active schedules whose NextRunAtUtc &lt;= nowUtc.</summary>
    ValueTask<IReadOnlyList<AgentScheduleRecord>> ListDueAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically advances a schedule's watermark only if its current NextRunAtUtc matches
    /// expectedNextRunAtUtc (optimistic concurrency / compare-and-swap).
    /// </summary>
    ValueTask<bool> TryAdvanceAsync(
        string scheduleId,
        DateTimeOffset expectedNextRunAtUtc,
        DateTimeOffset newNextRunAtUtc,
        DateTimeOffset lastTriggeredAtUtc,
        CancellationToken cancellationToken = default);
}
```

---

## 4. Execution, concurrency & missed-occurrence semantics

### 4.1 Deterministic occurrence idempotency (at-most-once per occurrence)

For a schedule `S` firing for occurrence timestamp `T` (UTC, ISO-8601 minute precision `yyyyMMddTHHmmZ`):
- The scheduler constructs:
  ```csharp
  IdempotencyKey = $"schedule:{scheduleId}:{occurrenceUtc:yyyyMMddTHHmm'Z'}"
  ```
- Even if **two `AgentRunSchedulerService` instances** poll `ListDueAsync(nowUtc)` simultaneously and both submit the same occurrence `T`:
  1. `IAgentRunBackend.SubmitAsync` deduplicates on `(ScopeKey, IdempotencyKey)` and creates **exactly one** durable run (the second receives `WasDeduplicated: true`).
  2. `IAgentScheduleStore.TryAdvanceAsync(scheduleId, expectedNextRunAtUtc, ...)` uses compare-and-swap so only one instance advances `NextRunAtUtc` (the second sees `false` and moves on cleanly).

### 4.2 Missed-occurrence behavior after restart or downtime

When `AgentRunSchedulerService` wakes up at `nowUtc` and finds an active schedule with `NextRunAtUtc <= nowUtc`:

| Policy | Occurrences submitted | New `NextRunAtUtc` |
| --- | --- | --- |
| `Skip` (default) | If `nowUtc - NextRunAtUtc <= GraceWindow` (default 1 minute), submit `NextRunAtUtc`; otherwise submit **0** missed runs. | First occurrence strictly `> nowUtc`. |
| `CatchUpOne` | Submit **1** run for the most recent occurrence `<= nowUtc`. | First occurrence strictly `> nowUtc`. |
| `CatchUpAll` | Submit one run per missed occurrence `<= nowUtc` in chronological order, capped by `AgentRunSchedulerOptions.MaxCatchUpOccurrences` (default `10`). | Next occurrence after the last submitted occurrence (or strictly `> nowUtc` once caught up). |

When a schedule is **paused** (`PauseAsync`), `ListDueAsync` ignores it. When **resumed** (`ResumeAsync`), `NextRunAtUtc` is recomputed to `cron.GetNextOccurrenceUtc(nowUtc)` so pausing never triggers a burst of stale runs.

### 4.3 Hosted service (`MyAgents.Runtime.Workers`)

- `AgentRunSchedulerOptions`: `PollInterval` (default `15s`), `GraceWindow` (default `1m`), `MaxCatchUpOccurrences` (default `10`).
- `AgentRunSchedulerService : BackgroundService` (plus a public `TickAsync(CancellationToken)` method for deterministic unit tests without background polling sleeps).
- `AddMyAgentsRunScheduler(Action<AgentRunSchedulerOptions>? configure = null)` extension in `AgentRunWorkerServiceCollectionExtensions`.

---

## 5. Risks & mitigations

- **R1 — Clock skew between scheduler replicas:** Two nodes with slightly different clocks could evaluate `nowUtc` a few seconds apart. Mitigation: occurrence timestamps come from the schedule's `NextRunAtUtc` (computed from the UTC cron expression), never from the node's local wall clock, so both nodes derive the exact same `IdempotencyKey`.
- **R2 — `CatchUpAll` thundering herd after long outage:** Bounded by `MaxCatchUpOccurrences` per tick (default 10) and subject to `AgentRunBackendOptions.MaxOutstandingRunsPerScope`.
- **R3 — `CronSchedule` edge cases:** Day-of-month + day-of-week semantics follow standard Vixie cron (when both are restricted, either matching satisfies the occurrence) and leap years (Feb 29) are bounded to a 4-year search window to prevent infinite loops.

---

## 6. Deterministic test plan (`MyAgents.Community.Tests`)

All tests use a controllable `TimeProvider` and `SqliteAgentRunBackend` / `SqliteAgentScheduleStore` (zero sleeps):

1. **Cron parser & evaluator:** Validates `*`, `*/15`, ranges, lists, month/DOM/DOW rollovers, leap year Feb 29, and invalid expression rejection.
2. **Schedule lifecycle:** Configure, list, pause (does not fire while paused), resume (recomputes next future occurrence), and remove.
3. **Two concurrent scheduler instances:** Run two `AgentRunSchedulerService` instances concurrently against the same SQLite backend and schedule store at a due timestamp; assert **exactly 1** durable run is created.
4. **Missed-occurrence policies after restart:** Advance `TimeProvider` by 3 missed intervals, instantiate a fresh scheduler (simulating restart), and verify:
   - `Skip` submits 0 runs and advances to next future occurrence.
   - `CatchUpOne` submits 1 run for the latest missed occurrence.
   - `CatchUpAll` submits all 3 runs in order (and respects `MaxCatchUpOccurrences`).
5. **Public API baselines:** Update and verify `MyAgents.Core.approved.txt`, `MyAgents.Runtime.Workers.approved.txt`, and `MyAgents.Runtime.Workers.Sqlite.approved.txt`.
