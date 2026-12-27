# Execution Budgets & Control-Plane Telemetry (RFC 0004)

MyAgents Community enforces hard per-turn resource ceilings (`ExecutionBudget`) and emits OpenTelemetry metrics across turns, durable runs, and scheduled ticks via `MyAgentsTelemetry.Meter`.

## Per-Turn Execution Budgets

Configure a runtime-wide default on `ChatClientRuntimeOptions` or override per turn via `AgentTurnContext.Capabilities`:

```csharp
services.AddMyAgentsChatRuntime(options =>
{
    options.DefaultExecutionBudget = new ExecutionBudget(
        MaxTotalTokens: 16_000,
        MaxToolCalls: 12,
        MaxDuration: TimeSpan.FromSeconds(45));
});

// Per-turn override:
var result = await session.InvokeAsync(
    messages,
    ctx => ctx.Capabilities.Set(new ExecutionBudget(MaxTotalTokens: 4_000)));
```

When a ceiling is exceeded, `ChatClientRuntime` throws a terminal (non-retryable) `ExecutionBudgetExceededException` carrying `Kind` (`Tokens`, `ToolCalls`, or `Duration`), `Limit`, and `Observed`, and increments `agent.turn.budget_exceeded`. Cumulative token and tool-call comparisons use overflow-safe arithmetic. Negative `InputTokenCount` / `OutputTokenCount` values are rejected explicitly before aggregation instead of reducing already recorded totals; these are the usage fields that feed accounting. Optional fields such as total, cached, reasoning, and `AdditionalCounts` metadata are provider-specific and do not fail a turn when the runtime does not consume them. Missing usage remains unknown and is not fabricated. Streaming turns hold the final text chunk until the round's usage is known so folded telemetry carries the cumulative totals.

## Control-Plane OpenTelemetry Metrics

All instruments are registered on `MyAgentsTelemetry.Meter` (`"MyAgents"`) with low-cardinality tags:

| Scope | Instruments |
| --- | --- |
| **Turns** | `agent.turn.calls`, `agent.turn.errors`, `agent.turn.duration_ms`, `agent.turn.tokens.prompt`, `agent.turn.tokens.completion`, `agent.turn.budget_exceeded` |
| **Tools** | `agent.tool.calls`, `agent.tool.errors`, `agent.tool.duration_ms` |
| **Durable Runs** | `agent.run.claimed`, `agent.run.completed`, `agent.run.failed`, `agent.run.retried`, `agent.run.waiting_for_input`, `agent.run.duration_ms` |
| **Scheduler** | `agent.schedule.ticks`, `agent.schedule.submitted`, `agent.schedule.deduplicated` |

## Related Reading

- [Circuit Breakers & Observability](circuit-breakers.md)
- [Durable Runs & Batch Workers](../execution/durable-runs.md)
- [RFC 0004 Design Document](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0004-execution-budgets-and-telemetry.md)
