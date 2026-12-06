# Changelog

All notable changes to **MyAgents Community** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.6.0] - 2026-12-06

### Added
- **Tenant Isolation & Fair Multi-Tenant Claiming (RFC 0006 — `MyAgents.Core`, `MyAgents.Runtime.Workers.Postgres`):** Added `AgentTenantContext` and fail-closed decorators `TenantScopedRunBackend`, `TenantScopedScheduleStore`, and `TenantScopedMemoryStore` (supporting both `string` and `AgentTenantContext` constructors). Added `AgentRunBackendOptions` (`MaxLeasedRunsPerScope`, `MaxOutstandingRunsPerScope`) and fair least-active-leases-first claiming (`FOR UPDATE OF r SKIP LOCKED`) to `PostgresAgentRunBackend`.
- **Handler & Tenant-Scoped Worker Claiming (RFC 0007 — `MyAgents.Core`, `MyAgents.Runtime.Workers`, `MyAgents.Runtime.Workers.Sqlite`, `MyAgents.Runtime.Workers.Postgres`):** Added `AgentRunClaimFilter(HandlerIds, ScopeKey)` and fail-closed default `IAgentRunBackend.ClaimAsync(..., filter, ...)` overload, implemented filtered claiming in SQLite and Postgres, and wired `AgentRunWorkerOptions.ScopeKey` + automatic handler filtering in `AgentRunWorkerService`.
- **.NET Aspire Integration (RFC 0008 — `MyAgents.Aspire`):** Added `MyAgents.Aspire` NuGet package with `builder.AddMyAgentsAspire(connectionName, configure)` wiring `PostgresAgentRunBackend`, `PostgresAgentScheduleStore`, `PostgresSessionApprovalMemory`, `PostgresModelRateLimiter`, `AddMyAgentsChatRuntime`, `AddMyAgentsRunWorker`, `AddMyAgentsRunScheduler`, startup schema initialization, `myagents-postgres` health check, NativeAOT-safe `MyAgents:Aspire` configuration binding, and OpenTelemetry tracing/metrics subscriptions.
- **Self-Hosted Multi-Node Postgres Sample & Live Postgres CI:** Added `community/samples/SelfHostedPostgres` (`docker-compose.yml` + multi-node host) and `[Category("Docker")]` Testcontainers Postgres integration tests (`PostgresMultiNodeIntegrationTests`).

## [1.5.0] - 2026-12-05

### Added
- **Durable Mid-Turn Checkpointing & Exact Approval Resume (RFC 0002 — `MyAgents.Core`, `MyAgents.Runtime.Chat`, `MyAgents.Runtime.Workers`):** Added NativeAOT-safe `AgentTurnCheckpoint`, `AgentTurnCheckpointMessage` (with multimodal `IContentTool` `ContentParts` preservation via polymorphic `AgentContent`), `ITurnCheckpointSink`, and `TurnResumeState`. Implemented two-phase approval/parallel batch execution, mid-turn crash recovery, exact HITL approval/rejection resume (including `ModifiedArgumentsJson`), and streaming round-boundary checkpointing via `IAgentSession.InvokeStreamingAsync(..., configureContext, ...)`.
- **Durable Scheduling for Agent Runs (RFC 0003 — `MyAgents.Core`, `MyAgents.Runtime.Workers`, `MyAgents.Runtime.Workers.Sqlite`, `MyAgents.Runtime.Workers.Postgres`):** Added zero-dependency UTC 5-field `CronSchedule`, `IAgentScheduleStore`, `MissedOccurrencePolicy` (`Skip`, `CatchUpOne`, `CatchUpAll`), `AgentRunSchedulerService` (`AddMyAgentsRunScheduler`), `SqliteAgentScheduleStore`, and `PostgresAgentScheduleStore` with deterministic occurrence idempotency keys and compare-and-swap watermark advancement.
- **Runtime Execution Budgets & Control-Plane Telemetry (RFC 0004 — `MyAgents.Core`, `MyAgents.Runtime.Chat`, `MyAgents.Runtime.Workers`):** Added `ExecutionBudget` (`MaxTotalTokens`, `MaxToolCalls`, `MaxDuration`), `ExecutionBudgetKind`, and terminal `ExecutionBudgetExceededException` with runtime defaults and per-turn overrides; expanded `MyAgentsTelemetry` with low-cardinality `agent.turn.*`, `agent.run.*`, and `agent.schedule.*` OpenTelemetry counters and histograms.
- **`dotnet new` Agent Scaffolding Template (RFC 0005 — `MyAgents.Templates`):** Added `MyAgents.Templates` NuGet template pack with `dotnet new myagents-agent` for scaffolding a runnable .NET 10 agent project with a zero-key deterministic demo client.
- **Tool Error Feedback (`MyAgents.Core`, `MyAgents.Runtime.Chat`, `MyAgents.Agents`):** Added `ToolErrorMode` (`Throw` / `ReturnToModel`) and `ToolErrorPayload.Create(...)` so tool failures can be returned to the model as structured JSON instead of aborting the turn. Wired into `ChatClientRuntimeOptions` (`ToolErrorMode`, `IncludeToolErrorDetails`) and `FunctionCallingFeature`. `OperationCanceledException` is always rethrown, and a returned error no longer discards completed sibling results in a parallel batch.
- **Tool Choice Control (`MyAgents.Core`, `MyAgents.Runtime.Chat`):** Added `AgentToolChoice` (`Auto` / `None` / `Required` / `ForTool`), `AgentToolChoiceCapability`, and `ChatClientRuntimeOptions.DefaultToolChoice`, resolved per turn → assembly/definition capability → runtime default.
- **Multi-Modal Tool Results (`MyAgents.Core`, `MyAgents.Runtime.Chat`, `MyAgents.Mcp`):** Added `IContentTool` and `ToolContentText.Summarize(...)` so tools can return `AgentContent` parts. `McpToolAdapter` now implements `IContentTool`, preserving MCP image, audio, and embedded-resource blocks instead of flattening them.
- **Tool Resilience (`MyAgents.Core`):** Added `ResilientTool`, an `IContentTool` decorator providing an opt-in per-invocation timeout (`TimeoutException` on expiry) and retry policy while preserving the inner tool's metadata and rich results.
- **Shared Tool Telemetry (`MyAgents.Core`):** Promoted `ToolCalls`, `ToolErrors`, and `ToolDuration` to public `MyAgentsTelemetry` instruments so both tool loops report identically.
- **Tool Error Policy (`MyAgents.Core`, `MyAgents.Runtime.Chat`, `MyAgents.Agents`):** Added `ToolErrorPayload.CreateNotFound(...)` so a hallucinated tool name returns a corrective payload listing the available tools, gated by `ChatClientRuntimeOptions.TerminateOnUnknownTool` / `FunctionCallingFeature(terminateOnUnknownTool:)`. Added `MaxConsecutiveToolErrors` (default `3`) with `ToolErrorBudgetExceededException` so returning errors to the model cannot loop forever. Added `ToolFailureException` for explicit retryable/terminal classification, plus `ToolErrorPolicy`, `ToolPolicy`, and `ToolPolicyRegistry` for per-tool overrides resolved ahead of the runtime-wide settings.
- **Tool Retry & Timeout Policy (`MyAgents.Core`, `MyAgents.Runtime.Chat`, `MyAgents.Agents`):** Added `ToolRetryPolicy` (attempts, per-attempt timeout, exponential backoff, jitter, `ShouldRetry` predicate) and `ToolRetryExecutor`, applied by the framework to every tool — including MCP, delegate, and handoff tools — via `ChatClientRuntimeOptions.DefaultToolRetryPolicy` and `FunctionCallingFeature(defaultToolRetryPolicy:)`. Precedence is per-tool registry entry, then runtime default, then a single attempt.
- **Tool Loop Control (`MyAgents.Core`, `MyAgents.Runtime.Chat`, `MyAgents.Agents`):** Added `ToolLoopPolicy` (`MaxCallsPerTool`, `MaxIdenticalToolCalls`, `ExitBehavior`), `ToolLoopExitBehavior` (`Continue` / `Error` / `End`), `ToolLoopGuard`, `ToolLoopLimitExceededException`, and `ToolErrorPayload.CreateLoopLimit(...)`, wired into `ChatClientRuntimeOptions.DefaultToolLoopPolicy` and `FunctionCallingFeature(toolLoopPolicy:)`. This bounds repeated calls to a single tool independently of `MaxToolRoundTrips`; `End` disables tools for the rest of the turn and asks the model for a final answer instead of failing.
- **MCP Server Exposure (`MyAgents.Mcp`):** Added `MyAgents.Mcp.Server.AgentMcpServer` (`CreateTools`, `CreateOptions`, `CreateServer`, `RunStdioAsync`) and `McpServerToolAdapter`, so an agent's `ITool` instances can be published as an MCP server. Tool name, description, and `ParametersSchemaJson` are preserved verbatim, and `IContentTool` results map back to the matching MCP content blocks (text, image, audio, embedded resource, resource link). Tool failures are reported as `IsError` results rather than terminating the server.

### Changed
- **Unified Tool Execution Semantics (`MyAgents.Core`, `MyAgents.Runtime.Chat`):** `FunctionCallingMiddleware` and `ChatClientRuntime` now share telemetry instruments, emit the same `agent.tool` activity, and both observe the post-approval effective arguments. `ChatClientRuntime` additionally records `ToolRequested` / `ApprovalRequested` / `ApprovalDecided` / `ToolCompleted` events to the registered `IRunTraceSink`.
- **Unknown Tool Calls Recover By Default (`MyAgents.Runtime.Chat`, `MyAgents.Agents`):** A tool name that is not registered no longer aborts the turn; the model receives a `UnknownTool` payload with the available tool names. Set `TerminateOnUnknownTool = true` to restore the previous fail-fast behavior.
- **`ResilientTool` Shares The Retry Engine (`MyAgents.Core`):** `ResilientTool` now delegates to `ToolRetryExecutor`, so the decorator and the framework-level policy behave identically. It also honors `ToolFailureException.Retryable` instead of retrying every exception.
- **Fail-Fast Tool Input (`MyAgents.Core`, `MyAgents.Mcp`):** `DelegateTool` now throws a `JsonException` naming the tool when non-empty arguments are not valid JSON (previously it silently invoked with an empty object), and `DynamicToolCatalog.SetDynamicTools` rejects duplicate tool names within a single source instead of silently dropping all but the last.
- **Dependency Refresh:** Updated centrally managed packages to their latest stable releases — `Microsoft.Extensions.AI` 11.0.1, `Microsoft.Extensions.*` 11.0.0, `Microsoft.Data.Sqlite` 11.0.0, `Npgsql` 11.0.0, `Microsoft.Extensions.VectorData.Abstractions` 11.0.1, `System.Numerics.Tensors` 11.0.0, `OpenTelemetry` 1.21.0, `OllamaSharp` 5.5.2, `Testcontainers.PostgreSql` 4.17.0, `Microsoft.NET.Test.Sdk` 18.12.0, `NUnit` 4.6.1, `Microsoft.CodeAnalysis` 5.12.0, and `SQLitePCLRaw` 3.0.5. `NUnit` remains on 4.x because 5.0.0 changes `Assert.ThrowsAsync` to return `Task<T>`.

## [1.4.0] - 2026-11-28

### Added
- **Dataset-Driven Eval & Scorecard Runner (`MyAgents.Testing`):** Added `AgentEvalRunner`, `AgentEvalCase`, `AgentEvalOutcome`, `AgentEvalScorecard` (`MeetsThreshold`, `ToMarkdown`, `ToJson`), per-case `caseTimeout`, and `AgentEvalJudges.CreateLlmJudge(IChatClient, rubric)` for CI regression gates and escalation recall/precision tracking.

## [1.3.0] - 2026-11-28

### Added
- **Multi-Node PostgreSQL Worker Backend (`MyAgents.Runtime.Workers.Postgres`):** Added `PostgresAgentRunBackend` (`FOR UPDATE SKIP LOCKED`, `LISTEN / NOTIFY` wakeups, atomic `fencing_token` guards, `IdempotencyKey` deduplication, `ExpireWaitingRunsAsync`), `PostgresSessionApprovalMemory`, and `PostgresModelRateLimiter` (distributed advisory-locked RPM limiting).
- **Multi-Agent Fan-Out / Fan-In (`MyAgents.Runtime.Workers`):** Added `AgentBatchCoordinator` (`FanOutAsync` / `TryFanInAsync`) for parent/child run orchestration across parallel workers.
- **Model Rate Limiting (`MyAgents.Core`):** Added `IModelRateLimiter` and `TokenBucketModelRateLimiter` for per-model concurrency and sliding-window RPM throttling.
- **Shared Multi-Node RAG Memory (`MyAgents.Memory.Postgres`):** Added `PostgresVectorMemoryStore` backed by `pgvector` HNSW cosine similarity and `tsvector` GIN full-text search.

## [1.2.0] - 2026-11-28

### Added
- **Edit-on-Approve (`MyAgents.Core`, `MyAgents.Runtime.Chat`):** Added `ModifiedArgumentsJson` and `ToolApprovalDecision.ApproveWithEdits(...)` with fast `JsonDocument.Parse` validation, wired into `ChatClientRuntime` and `FunctionCallingMiddleware`.
- **Conversational Suspend/Resume (`MyAgents.Runtime.Workers`):** Added `ChatAgentRunHandler` and `ChatAgentRunCheckpoint` so `IAgentSession` runs can pause on `ToolApprovalRequiredException` and resume durably.
- **Structured Resume Payloads (`MyAgents.Runtime.Workers`):** Updated `WorkflowAgentRunHandler` (`NormalizeHumanInputReply`) to accept both plain JSON strings and structured JSON objects/arrays on resume.
- **Approval TTL & Expiration (`MyAgents.Core`, `MyAgents.Runtime.Workers.Sqlite`):** Added optional `PendingInputExpiresAt` to `AgentRunHandlerResult.WaitingForInput(...)` and `SqliteAgentRunBackend.ExpireWaitingRunsAsync(...)` backed by partial index `ix_agent_runs_waiting_deadline`.
- **Persistent Session Approval Memory (`MyAgents.Runtime.Workers.Sqlite`):** Added `SqliteSessionApprovalMemory` with pooled per-call connections and WAL mode to persist `SessionCall`, `SessionTool`, and `SessionAlways` grants across restarts.

## [1.1.0] - General Availability
- Initial GA release of `MyAgents.Core`, `MyAgents.Agents`, `MyAgents.Runtime.Chat`, `MyAgents.Runtime.Workers`, `MyAgents.Runtime.Workers.Sqlite`, `MyAgents.Memory`, `MyAgents.Mcp`, `MyAgents.Testing`, and `MyAgents.Generators`.
