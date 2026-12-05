# RFC 0004 — Runtime Execution Budgets & Control-Plane Telemetry

- **Status:** Proposed
- **Target:** `MyAgents.Core` (contracts + OTel primitives) + `MyAgents.Runtime.Chat` (budget enforcement + turn OTel) + `MyAgents.Runtime.Workers` (run + scheduler OTel)
- **Branch:** `feat/execution-budgets-and-telemetry`
- **Location:** `design/` — tracked in git outside `docs-src/docfx.json`'s content globs.

---

## 1. Problem

MAC currently bounds tool round-trips (`ChatClientRuntimeOptions.MaxToolRoundTrips`), consecutive tool errors (`MaxConsecutiveToolErrors`), and provider RPM (`IModelRateLimiter`), and emits tool-level OpenTelemetry metrics (`agent.tool.calls`, `agent.tool.errors`, `agent.tool.duration_ms` in `MyAgentsTelemetry`).

However, as a production **Agent Execution Runtime**, two control-plane capabilities are missing:

1. **No hard per-turn execution budgets:** A single turn can consume unbounded tokens, invoke many tools across parallel batches, or run indefinitely without a runtime-enforced token, tool-call, or wall-clock ceiling.
2. **No turn-, run-, or schedule-level OTel metrics:** Operators cannot build Prometheus/OTel dashboards or alerts for turn latency, token spend, budget trips, durable run claim/complete/fail/retry/HITL rates, or scheduler tick/submission/dedup counts.

### Goals

- Add provider-neutral, NativeAOT-safe `ExecutionBudget`, `ExecutionBudgetKind`, and `ExecutionBudgetExceededException` contracts in `MyAgents.Core.Execution`.
- Enforce `MaxTotalTokens`, `MaxToolCalls`, and `MaxDuration` in `ChatClientRuntime` (`InvokeAsync` and `InvokeStreamingAsync`) with runtime defaults (`ChatClientRuntimeOptions.DefaultExecutionBudget`) and per-turn overrides via `AgentTurnContext.Capabilities`.
- Expand `MyAgentsTelemetry` with turn, durable run, and scheduler OTel counters/histograms and instrument `ChatClientRuntime`, `AgentRunWorkerService`, and `AgentRunSchedulerService`.
- Verify all budget limits and OTel metrics deterministically using `System.Diagnostics.Metrics.MeterListener` (zero external OTel collector).

### Out of scope

- Dollar/currency pricing tables (provider-specific pricing belongs in application/observability layers; MAC emits exact prompt/completion token counts).
- Cross-session / tenant-wide cumulative billing ledgers.

---

## 2. Verified platform constraints

Every claim below was checked against the current commit on `main`:

1. **`MyAgentsTelemetry` already owns the shared `ActivitySource` and `Meter`.**
   `MyAgents.Core/Telemetry/MyAgentsTelemetry.cs:31-60` exposes `ActivitySource` (`"MyAgents"`) and `Meter` (`"MyAgents"`) with `ToolCalls`, `ToolErrors`, and `ToolDuration`. Adding turn, run, and schedule instruments on the same `Meter` keeps all runtime telemetry under a single OTel meter subscription.
2. **`ChatClientRuntime` tracks `promptTokens`, `completionTokens`, `toolCallCount`, and `Stopwatch.GetTimestamp()`.**
   Both `InvokeAsync` (`MyAgents.Runtime.Chat/ChatClientRuntime.cs:96-119`) and `InvokeStreamingAsync` (`ChatClientRuntime.cs:190-235`) already accumulate token usage and tool call counts per turn, making budget checks zero-overhead.
3. **Per-turn overrides already use `AgentTurnContext.Capabilities`.**
   `TurnCapabilities.TryGet<T>` (`MyAgents.Core/Agents/TurnCapabilities.cs:30-40`) is already used by `ChatClientRuntime` for `AgentResponseFormat`, `AgentToolChoice`, `ITurnCheckpointSink`, and `TurnResumeState`. `ExecutionBudget` fits the exact same pattern.
4. **Non-transient exceptions are terminal in `ResilienceMiddleware` and `AgentRunWorkerService`.**
   `ExecutionBudgetExceededException` derives from `Exception` (not `HttpRequestException`/`IOException`/`TimeoutException`), so `DefaultTransientErrorClassifier` treats it as terminal and does not waste retries on a budget-exhausted turn.
5. **`AgentRunWorkerService` has clear lifecycle transition points.**
   `MyAgents.Runtime.Workers/AgentRunWorkerService.cs:118-180` handles `Completed`, `WaitingForInput`, `FailAsync`, and retry transitions cleanly, making run-level OTel instrumentation straightforward.
6. **Public API is baselined.**
   Adding public types/members to `MyAgents.Core` and `MyAgents.Runtime.Chat` requires updating `MyAgents.Core.approved.txt` and `MyAgents.Runtime.Chat.approved.txt` and passing `PublicApiApprovalTests`.

---

## 3. Proposed contracts (`MyAgents.Core`)

### 3.1 `ExecutionBudgetKind` & `ExecutionBudget`

```csharp
namespace MyAgents.Core.Execution;

public enum ExecutionBudgetKind
{
    Tokens = 0,
    ToolCalls = 1,
    Duration = 2
}

public sealed record ExecutionBudget(
    int? MaxTotalTokens = null,
    int? MaxToolCalls = null,
    TimeSpan? MaxDuration = null)
{
    public void Validate();
}
```

### 3.2 `ExecutionBudgetExceededException`

```csharp
namespace MyAgents.Core.Execution;

public sealed class ExecutionBudgetExceededException : Exception
{
    public ExecutionBudgetKind Kind { get; }
    public double Limit { get; }
    public double Observed { get; }
}
```

### 3.3 `MyAgentsTelemetry` additions (`MyAgents.Core`)

- **Turn metrics:**
  - `TurnCalls` (`agent.turn.calls`, `{turns}`)
  - `TurnErrors` (`agent.turn.errors`, `{errors}`)
  - `TurnDuration` (`agent.turn.duration_ms`, `ms`)
  - `TurnPromptTokens` (`agent.turn.tokens.prompt`, `{tokens}`)
  - `TurnCompletionTokens` (`agent.turn.tokens.completion`, `{tokens}`)
  - `TurnBudgetExceeded` (`agent.turn.budget_exceeded`, `{events}`)
- **Durable run metrics:**
  - `RunsClaimed` (`agent.run.claimed`, `{runs}`)
  - `RunsCompleted` (`agent.run.completed`, `{runs}`)
  - `RunsFailed` (`agent.run.failed`, `{runs}`)
  - `RunsRetried` (`agent.run.retried`, `{runs}`)
  - `RunsWaitingForInput` (`agent.run.waiting_for_input`, `{runs}`)
  - `RunDuration` (`agent.run.duration_ms`, `ms`)
- **Scheduler metrics:**
  - `ScheduleTicks` (`agent.schedule.ticks`, `{ticks}`)
  - `ScheduleRunsSubmitted` (`agent.schedule.submitted`, `{runs}`)
  - `ScheduleRunsDeduplicated` (`agent.schedule.deduplicated`, `{runs}`)

---

## 4. Enforcement & telemetry semantics

1. **Budget resolution:** Per-turn `context.Capabilities.TryGet<ExecutionBudget>(out var perTurn)` overrides `ChatClientRuntimeOptions.DefaultExecutionBudget`.
2. **`MaxDuration`:** Linked `CancellationTokenSource` with `CancelAfter(budget.MaxDuration.Value)` plus elapsed-time check before each round. When triggered (while caller's `cancellationToken` is not cancelled), throws `ExecutionBudgetExceededException(ExecutionBudgetKind.Duration, ...)` and increments `TurnBudgetExceeded`.
3. **`MaxTotalTokens`:** Checked immediately after each model response updates `promptTokens` / `completionTokens`. If `(promptTokens ?? 0) + (completionTokens ?? 0) > MaxTotalTokens`, throws `ExecutionBudgetExceededException(ExecutionBudgetKind.Tokens, ...)` before executing any tool calls from that response.
4. **`MaxToolCalls`:** Checked before executing a tool batch (`toolCallCount + functionCalls.Length > MaxToolCalls`), throwing `ExecutionBudgetExceededException(ExecutionBudgetKind.ToolCalls, ...)` before starting the excess calls.
5. **Telemetry tags:** Low-cardinality tags only (`agent.model`, `agent.budget.kind`, `agent.handler_id`, `agent.schedule_id`) to prevent cardinality explosion in Prometheus/OTel backends.

---

## 5. Risks & mitigations

- **R1 — Provider omits `Usage` metadata:** Some local/custom `IChatClient` implementations return `response.Usage == null`. Token budget checks only trip when usage is reported; document this clearly.
- **R2 — High-cardinality tags:** Avoid putting `run_id` or `session_id` on new counters/histograms (use them on `Activity` span tags only).

---

## 6. Deterministic test plan (`MyAgents.Community.Tests`)

1. **`MaxTotalTokens` enforcement:** Scripted `IChatClient` returning `UsageDetails(InputTokenCount: 60, OutputTokenCount: 50)` against `MaxTotalTokens: 100` throws `ExecutionBudgetExceededException` with `Kind == Tokens` and increments `agent.turn.budget_exceeded`.
2. **`MaxToolCalls` enforcement:** Model requests 2 tool calls when `MaxToolCalls: 1`; throws `ExecutionBudgetExceededException` with `Kind == ToolCalls` before executing the batch (0 tool invocations).
3. **`MaxDuration` enforcement:** Delayed `IChatClient` exceeding `MaxDuration: 50ms` throws `ExecutionBudgetExceededException` with `Kind == Duration`.
4. **Per-turn capability override:** Per-turn `ExecutionBudget` overrides `ChatClientRuntimeOptions.DefaultExecutionBudget`.
5. **OTel `MeterListener` verification:** In-process `MeterListener` asserts `agent.turn.calls`, `agent.turn.tokens.prompt`, `agent.turn.tokens.completion`, `agent.turn.duration_ms`, and `agent.schedule.ticks` / `submitted` / `deduplicated` are emitted accurately.
6. **Public API baselines:** Update and verify `MyAgents.Core.approved.txt` and `MyAgents.Runtime.Chat.approved.txt`.
