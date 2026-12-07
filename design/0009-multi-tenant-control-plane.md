# RFC 0009: Multi-Tenant Control Plane (Ambient Tenant Context, Per-Tenant Quotas, and Run Inspection & Replay)

- **Status:** Draft
- **Tracking Issue:** #77

## 1. Problem Statement

MyAgents Community v1.6.0 provides multi-tenant isolation primitives (`AgentTenantContext`, `TenantScopedRunBackend`, `TenantScopedScheduleStore`, `TenantScopedMemoryStore`) and global per-scope limits (`AgentRunBackendOptions.MaxOutstandingRunsPerScope`, `MaxLeasedRunsPerScope`). Three operational gaps remain for multi-tenant production deployments:

1. **No ambient tenant context propagation:** Callers must manually construct tenant-scoped wrappers per request, and `AgentRunWorkerService` does not flow the claimed run's `ScopeKey` into an ambient accessor for downstream tools, memory, or services.
2. **Global-only quotas:** `AgentRunBackendOptions` applies one uniform `MaxOutstandingRunsPerScope` / `MaxLeasedRunsPerScope` to every tenant instead of supporting per-tenant tiers (e.g., Free vs. Enterprise) or per-tenant default `ExecutionBudget`s.
3. **No control-plane query or dead-letter replay API:** Operators cannot list runs by tenant/status, inspect per-scope queue depths, or replay failed/cancelled/deadline-exceeded runs without writing backend-specific queries.

## 2. Goals & Non-Goals

### Goals
- Add `IAgentTenantContextAccessor` and `AsyncLocalAgentTenantContextAccessor` in `MyAgents.Core.Security`, with automatic scope propagation in `AgentRunWorkerService`.
- Add `AgentTenantQuota`, `IAgentTenantQuotaProvider`, and `InMemoryAgentTenantQuotaProvider` in `MyAgents.Core.Execution`, integrated into `AgentRunBackendOptions` and enforced by `InMemoryAgentRunBackend`, `SqliteAgentRunBackend`, and `PostgresAgentRunBackend`.
- Add `IAgentRunControlPlane`, `AgentRunQuery`, and `AgentScopeQueueDepth` in `MyAgents.Core.Execution`, implemented by `InMemoryAgentRunBackend`, `SqliteAgentRunBackend`, `PostgresAgentRunBackend`, and `TenantScopedRunBackend` (fail-closed tenant scoping).
- Maintain 100% backwards compatibility with existing `IAgentRunBackend` implementations.

### Non-Goals
- HTTP/REST endpoints or UI dashboards (those belong in host applications or future DX packages).
- Cross-region federated control planes.

## 3. Verified Platform Constraints

Checked directly against the current codebase:
- `AgentTenantContext` (`MyAgents.Core/Security/AgentTenantContext.cs:6-20`) validates non-empty `TenantId` and forbids `':'`.
- `IAgentRunBackend` (`MyAgents.Core/Execution/IAgentRunBackend.cs:12-96`) is implemented by `InMemoryAgentRunBackend`, `SqliteAgentRunBackend`, `PostgresAgentRunBackend`, and `TenantScopedRunBackend`. Introducing `IAgentRunControlPlane` as a separate interface avoids breaking third-party `IAgentRunBackend` implementations.
- `AgentRunBackendOptions` (`MyAgents.Core/Execution/AgentRunBackendOptions.cs:4-20`) currently holds `MaxOutstandingRunsPerScope` and `MaxLeasedRunsPerScope` with `Validate()`.
- `AgentRunWorkerService` (`MyAgents.Runtime.Workers/AgentRunWorkerService.cs:18-44, 134-148`) executes `handler.ExecuteAsync(context, executionCancellation.Token)` with `lease.Request.ScopeKey` available.

## 4. Proposed Contracts

### 4.1 Ambient Tenant Context (`MyAgents.Core.Security`)
- `IAgentTenantContextAccessor`:
  - `AgentTenantContext? Current { get; }`
  - `IDisposable BeginScope(AgentTenantContext? tenant);`
- `AsyncLocalAgentTenantContextAccessor : IAgentTenantContextAccessor`:
  - Uses `AsyncLocal<ScopeHolder?>` so nested scopes restore the exact parent `AgentTenantContext?` on `Dispose()`.
- `AgentRunWorkerService`:
  - Optional constructor parameter `IAgentTenantContextAccessor? tenantContextAccessor = null`.
  - When `lease.Request.ScopeKey` is non-whitespace and does not contain `':'`, wraps `handler.ExecuteAsync(...)` in `tenantContextAccessor?.BeginScope(new AgentTenantContext(lease.Request.ScopeKey))`.

### 4.2 Per-Tenant Quotas (`MyAgents.Core.Execution`)
- `AgentTenantQuota(int? MaxOutstandingRuns = null, int? MaxLeasedRuns = null, ExecutionBudget? DefaultBudget = null)` with `Validate()`.
- `IAgentTenantQuotaProvider`:
  - `ValueTask<AgentTenantQuota?> GetQuotaAsync(string scopeKey, CancellationToken cancellationToken = default);`
- `InMemoryAgentTenantQuotaProvider : IAgentTenantQuotaProvider`:
  - Lookup by `scopeKey` (ordinal) with optional `defaultQuota` fallback.
- `AgentRunBackendOptions`:
  - Add `public IAgentTenantQuotaProvider? QuotaProvider { get; init; }`.
  - Effective limit for a `scopeKey`: `quota?.MaxOutstandingRuns ?? MaxOutstandingRunsPerScope` (and similarly for `MaxLeasedRuns`).

### 4.3 Control-Plane Query & Replay (`MyAgents.Core.Execution`)
- `AgentRunQuery(string? ScopeKey = null, string? HandlerId = null, AgentRunStatus? Status = null, int Limit = 100)` with `Validate()` (`Limit >= 1`).
- `AgentScopeQueueDepth(string ScopeKey, int QueuedCount, int LeasedCount, int WaitingForInputCount, int FailedCount)`.
- `IAgentRunControlPlane`:
  - `ValueTask<IReadOnlyList<AgentRunRecord>> ListRunsAsync(AgentRunQuery query, CancellationToken cancellationToken = default);`
  - `ValueTask<IReadOnlyList<AgentScopeQueueDepth>> GetQueueDepthsAsync(string? scopeKey = null, CancellationToken cancellationToken = default);`
  - `ValueTask<AgentRunSubmission?> ReplayAsync(string runId, CancellationToken cancellationToken = default);`
    - Replays `Failed`, `Cancelled`, or `DeadlineExceeded` runs by submitting a new `Queued` run with the same `HandlerId`, `InputJson`, `ScopeKey`, `BatchId`, `CaseId`, `MaxAttempts`, `Metadata` (and `IdempotencyKey: null`). Returns `null` if unknown or not in a replayable terminal failure state.
- `TenantScopedRunBackend`:
  - Implements `IAgentRunControlPlane` when the inner backend implements it (throws `NotSupportedException` otherwise), forcing `ScopeKey = TenantId` on `ListRunsAsync` and `GetQueueDepthsAsync`, and verifying `record.Request.ScopeKey == TenantId` before calling `ReplayAsync`.

## 5. Deterministic Test Plan

1. `AsyncLocalAgentTenantContextAccessor` nested scopes, async flow, and restoration on dispose.
2. `AgentRunWorkerService` sets `IAgentTenantContextAccessor.Current` to `lease.Request.ScopeKey` during handler execution and restores it afterward.
3. Per-tenant quota enforcement (`InMemoryAgentTenantQuotaProvider`) across `InMemoryAgentRunBackend` and `SqliteAgentRunBackend`: Tier A (limit 1) rejects 2nd run while Tier B (limit 3) accepts 3 runs; fallback to global default when tenant has no override.
4. `IAgentRunControlPlane` (`ListRunsAsync` filtering + limit, `GetQueueDepthsAsync` counts by status, `ReplayAsync` on `Failed`/`Cancelled` vs `null` on `Queued`/`Completed`) on `InMemoryAgentRunBackend`, `SqliteAgentRunBackend`, and `PostgresAgentRunBackend` (live Testcontainers CI).
5. `TenantScopedRunBackend` control-plane isolation: `ListRunsAsync`, `GetQueueDepthsAsync`, and `ReplayAsync` cannot see or replay another tenant's runs.
