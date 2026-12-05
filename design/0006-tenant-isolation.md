# RFC 0006 — Tenant Isolation & Fair Multi-Tenant Execution

- **Status:** Proposed
- **Target:** `MyAgents.Core` (tenant context + fail-closed decorators) + `MyAgents.Runtime.Workers.Postgres` (per-scope limits & fair claiming)
- **Branch:** `feat/tenant-isolation`
- **Location:** `design/` — tracked in git outside `docs-src/docfx.json`'s content globs.

---

## 1. Problem

MAC already supports multi-node workers via `PostgresAgentRunBackend` and `PostgresAgentScheduleStore`, and carries an optional `ScopeKey` on `AgentRunRequest` and `AgentScheduleDefinition`. However, in a multi-tenant deployment:

1. **No fail-closed tenant boundary on runs, schedules, or memory:** `GetAsync(runId)`, `CancelAsync(runId)`, `ResumeAsync(runId)`, and `IAgentScheduleStore` operations do not verify tenant ownership. `IMemoryStore` relies on callers manually prefixing namespaces.
2. **Noisy-neighbor starvation in Postgres:** `SqliteAgentRunBackend` enforces `AgentRunBackendOptions` (`MaxLeasedRunsPerScope`, `MaxOutstandingRunsPerScope`), but `PostgresAgentRunBackend` does not yet enforce per-scope limits or fair claiming across tenants.

### Goals

- Introduce `AgentTenantContext` (`MyAgents.Core.Security`) and three fail-closed decorators in `MyAgents.Core`:
  - `TenantScopedRunBackend` (`IAgentRunBackend`)
  - `TenantScopedScheduleStore` (`IAgentScheduleStore`)
  - `TenantScopedMemoryStore` (`IMemoryStore`)
- Add `AgentRunBackendOptions` support (`MaxOutstandingRunsPerScope`, `MaxLeasedRunsPerScope`) and fair least-active-leases-first claiming to `PostgresAgentRunBackend`.
- Preserve 100% backward compatibility for single-tenant callers.

### Out of scope

- Cryptographic per-tenant encryption keys (KMS/BYOK) or Postgres Row-Level Security (RLS) DDL policies.
- Cross-tenant administrative impersonation APIs.

---

## 2. Verified platform constraints

1. **`AgentRunBackendOptions` already exists in `MyAgents.Core.Execution`.**
   `MyAgents.Core/Execution/AgentRunBackendOptions.cs` defines `MaxLeasedRunsPerScope` and `MaxOutstandingRunsPerScope` (already honored by `SqliteAgentRunBackend`).
2. **`AgentRunRequest.ScopeKey` and `AgentScheduleDefinition.ScopeKey` already exist.**
   `AgentRunRequest` (`MyAgents.Core/Execution/AgentRunRequest.cs:16`) and `AgentScheduleDefinition` (`MyAgents.Core/Execution/AgentScheduleDefinition.cs:18`) already carry `ScopeKey` and are persisted in both SQLite and Postgres.
3. **`IMemoryStore` is namespace-keyed.**
   `IMemoryStore` (`MyAgents.Core/Memory/IMemoryStore.cs`) takes `string ns` on `GetAsync`, `SetAsync`, `DeleteAsync`, and `ClearAsync`, making a transparent `tenant:{tenantId}:{ns}` decorator clean and zero-overhead.
4. **Public API is baselined.**
   New public types in `MyAgents.Core` require updating `MyAgents.Core.approved.txt` and passing `PublicApiApprovalTests`.

---

## 3. Proposed contracts & behavior

### 3.1 `AgentTenantContext` (`MyAgents.Core.Security`)

```csharp
public sealed record AgentTenantContext
{
    public string TenantId { get; }
    public AgentTenantContext(string tenantId);
}
```

Rejects null/whitespace tenant IDs and `:` characters (preventing namespace separator injection).

### 3.2 `TenantScopedRunBackend` (`MyAgents.Core.Execution`)

Wraps any `IAgentRunBackend` for a single `tenantId`:
- `SubmitAsync`: If `request.ScopeKey` is `null`, stamps `ScopeKey = tenantId`. If `request.ScopeKey` is set to a different tenant, throws `UnauthorizedAccessException`.
- `GetAsync`: Fetches record; returns `null` if `record.Request.ScopeKey != tenantId` (fail-closed, no existence leak).
- `CancelAsync` / `ResumeAsync`: Checks ownership via `GetAsync`; returns `false` if not owned by `tenantId`.
- Worker-side lease methods (`ClaimAsync`, `RenewLeaseAsync`, `SaveCheckpointAsync`, `CompleteAsync`, `WaitForInputAsync`, `RetryAsync`, `FailAsync`): validate `lease.Request.ScopeKey == tenantId` (or delegate for `ClaimAsync` with tenant verification).

### 3.3 `TenantScopedScheduleStore` (`MyAgents.Core.Execution`)

Wraps any `IAgentScheduleStore` for a single `tenantId`:
- `UpsertAsync`: Stamps `ScopeKey = tenantId` (throws `UnauthorizedAccessException` on mismatched `ScopeKey`).
- `GetAsync`: Returns `null` if `record.Definition.ScopeKey != tenantId`.
- `ListAsync` / `ListDueAsync`: Filters results to `ScopeKey == tenantId`.
- `PauseAsync` / `ResumeAsync` / `RemoveAsync` / `TryAdvanceAsync`: Verifies ownership first; returns `false` if not owned by `tenantId`.

### 3.4 `TenantScopedMemoryStore` (`MyAgents.Core.Memory`)

Wraps any `IMemoryStore` for a single `tenantId`:
- Transparently rewrites every namespace `ns` to `$"tenant:{tenantId}:{ns}"` on `GetAsync`, `SetAsync`, `DeleteAsync`, and `ClearAsync` (and rewrites returned `MemoryEntry.Namespace` back to the caller's logical `ns`).

### 3.5 Fair Multi-Tenant Claiming (`PostgresAgentRunBackend`)

- Add optional `AgentRunBackendOptions? options = null` parameter to `PostgresAgentRunBackend` constructors.
- In `SubmitAsync`: when `MaxOutstandingRunsPerScope` is set and `request.ScopeKey is not null`, count active/queued/waiting runs for that `scope_key` and throw `AgentRunAdmissionRejectedException` if at or above limit.
- In `ClaimAsync`: compute active leased count per `scope_key` in a CTE, exclude scopes at `MaxLeasedRunsPerScope`, and order by `active_leases ASC, created_at ASC FOR UPDATE SKIP LOCKED` for fair multi-tenant scheduling.

---

## 4. Deterministic test plan (`MyAgents.Community.Tests`)

1. **`TenantScopedRunBackend`:** Tenant A submits a run; Tenant B's `GetAsync`, `CancelAsync`, and `ResumeAsync` return `null` / `false` and leave Tenant A's run untouched; submitting with a mismatched `ScopeKey` throws `UnauthorizedAccessException`.
2. **`TenantScopedScheduleStore`:** Tenant A creates a schedule; Tenant B cannot `Get`, `List`, `Pause`, `Resume`, or `Remove` it.
3. **`TenantScopedMemoryStore`:** Tenant A and Tenant B write the same `(namespace, key)`; each reads only its own entry, and `ClearAsync` on Tenant B does not clear Tenant A.
4. **Noisy-neighbor protection:** With `MaxLeasedRunsPerScope = 2`, Tenant A queues 5 runs and Tenant B queues 1 run; the 3rd claim picks up Tenant B's run without being starved by Tenant A.
