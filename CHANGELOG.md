# Changelog

All notable changes to **MyAgents Community** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- **Tool Error Feedback (`MyAgents.Core`, `MyAgents.Runtime.Chat`, `MyAgents.Agents`):** Added `ToolErrorMode` (`Throw` / `ReturnToModel`) and `ToolErrorPayload.Create(...)` so tool failures can be returned to the model as structured JSON instead of aborting the turn. Wired into `ChatClientRuntimeOptions` (`ToolErrorMode`, `IncludeToolErrorDetails`) and `FunctionCallingFeature`. `OperationCanceledException` is always rethrown, and a returned error no longer discards completed sibling results in a parallel batch.
- **Tool Choice Control (`MyAgents.Core`, `MyAgents.Runtime.Chat`):** Added `AgentToolChoice` (`Auto` / `None` / `Required` / `ForTool`), `AgentToolChoiceCapability`, and `ChatClientRuntimeOptions.DefaultToolChoice`, resolved per turn → assembly/definition capability → runtime default.
- **Multi-Modal Tool Results (`MyAgents.Core`, `MyAgents.Runtime.Chat`, `MyAgents.Mcp`):** Added `IContentTool` and `ToolContentText.Summarize(...)` so tools can return `AgentContent` parts. `McpToolAdapter` now implements `IContentTool`, preserving MCP image, audio, and embedded-resource blocks instead of flattening them.
- **Tool Resilience (`MyAgents.Core`):** Added `ResilientTool`, an `IContentTool` decorator providing an opt-in per-invocation timeout (`TimeoutException` on expiry) and retry policy while preserving the inner tool's metadata and rich results.
- **Shared Tool Telemetry (`MyAgents.Core`):** Promoted `ToolCalls`, `ToolErrors`, and `ToolDuration` to public `MyAgentsTelemetry` instruments so both tool loops report identically.

### Changed
- **Unified Tool Execution Semantics (`MyAgents.Core`, `MyAgents.Runtime.Chat`):** `FunctionCallingMiddleware` and `ChatClientRuntime` now share telemetry instruments, emit the same `agent.tool` activity, and both observe the post-approval effective arguments. `ChatClientRuntime` additionally records `ToolRequested` / `ApprovalRequested` / `ApprovalDecided` / `ToolCompleted` events to the registered `IRunTraceSink`.
- **Fail-Fast Tool Input (`MyAgents.Core`, `MyAgents.Mcp`):** `DelegateTool` now throws a `JsonException` naming the tool when non-empty arguments are not valid JSON (previously it silently invoked with an empty object), and `DynamicToolCatalog.SetDynamicTools` rejects duplicate tool names within a single source instead of silently dropping all but the last.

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
