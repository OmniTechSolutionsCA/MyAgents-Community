# RFC 0007 — Handler & Tenant-Scoped Claiming (Distributed Service Routing)

- **Status:** Proposed
- **Target:** `MyAgents.Core` (`AgentRunClaimFilter` + `IAgentRunBackend.ClaimAsync` overload + `TenantScopedRunBackend`) + `MyAgents.Runtime.Workers` (`AgentRunWorkerOptions.ScopeKey` + `AgentRunWorkerService`) + `MyAgents.Runtime.Workers.Sqlite` + `MyAgents.Runtime.Workers.Postgres`
- **Branch:** `feat/scoped-worker-claiming`
- **Location:** `design/` — tracked in git outside `docs-src/docfx.json`'s content globs.

---

## 1. Problem

`IAgentRunBackend.ClaimAsync(workerId, leaseDuration)` currently claims *any* queued run, assuming every worker node hosts every registered `HandlerId`. In a distributed services architecture:

1. **Heterogeneous microservices:** Service A hosts `"billing-agent"` while Service B hosts `"gpu-vision-agent"`. Without handler-filtered claiming, Service A can claim a `"gpu-vision-agent"` run and fail it because the handler isn't registered on that node.
2. **Dedicated per-tenant workers:** Enterprise deployments sometimes run dedicated worker pools isolated to a single `TenantId` (`ScopeKey`).
3. **PR #69 follow-up parity:** `TenantScopedRunBackend.ClaimAsync` previously passed through unfiltered, and `PostgresAgentRunBackend.SubmitAsync` did not yet enforce `MaxOutstandingRunsPerScope`.

### Goals

- Add `AgentRunClaimFilter(IReadOnlyCollection<string>? HandlerIds = null, string? ScopeKey = null)` in `MyAgents.Core.Execution`.
- Add a default interface method overload `IAgentRunBackend.ClaimAsync(string workerId, TimeSpan leaseDuration, AgentRunClaimFilter? filter, CancellationToken cancellationToken = default)` (zero breaking changes).
- Implement filtered claiming in `SqliteAgentRunBackend` and `PostgresAgentRunBackend`, plus `MaxOutstandingRunsPerScope` in `PostgresAgentRunBackend.SubmitAsync`.
- Update `TenantScopedRunBackend.ClaimAsync` to enforce `ScopeKey = TenantId` on the claim filter.
- Update `AgentRunWorkerService` to automatically filter claims by its registered `IAgentRunHandler.HandlerId`s and optional `AgentRunWorkerOptions.ScopeKey`.

---

## 2. Verified platform constraints

1. **`IAgentRunBackend` can add a default interface method without breaking implementers.**
   `MyAgents.Core/Execution/IAgentRunBackend.cs:25-28` defines `ClaimAsync(string, TimeSpan, CancellationToken)`. Adding `ClaimAsync(string, TimeSpan, AgentRunClaimFilter?, CancellationToken)` with a default body delegating to `ClaimAsync(workerId, leaseDuration, cancellationToken)` preserves binary and source compatibility.
2. **SQLite & Postgres both store `handler_id` and `scope_key` columns (or `record_json->>'HandlerId'` in Postgres).**
   - `SqliteAgentRunBackend` stores `handler_id` and `scope_key` as indexed columns on `agent_runs`.
   - `PostgresAgentRunBackend` stores `scope_key` as a column and `Request.HandlerId` in `record_json` (JSONB), so filtering on `record_json->'Request'->>'HandlerId'` works with zero schema migration!
3. **Public API is baselined.**
   New public types/members in `MyAgents.Core`, `MyAgents.Runtime.Workers`, and `MyAgents.Runtime.Workers.Sqlite` require updating their `Baselines/*.approved.txt` files.

---

## 3. Proposed contracts & behavior

### 3.1 `AgentRunClaimFilter` (`MyAgents.Core.Execution`)

```csharp
public sealed record AgentRunClaimFilter(
    IReadOnlyCollection<string>? HandlerIds = null,
    string? ScopeKey = null);
```

### 3.2 `IAgentRunBackend.ClaimAsync` overload

```csharp
ValueTask<AgentRunLease?> ClaimAsync(
    string workerId,
    TimeSpan leaseDuration,
    AgentRunClaimFilter? filter,
    CancellationToken cancellationToken = default)
    => ClaimAsync(workerId, leaseDuration, cancellationToken);
```

### 3.3 `TenantScopedRunBackend.ClaimAsync`

Delegates to `_inner.ClaimAsync(workerId, leaseDuration, effectiveFilter, cancellationToken)` where `effectiveFilter` enforces `ScopeKey = TenantId` (throwing `UnauthorizedAccessException` if a caller passes a different `ScopeKey`).

### 3.4 `AgentRunWorkerOptions.ScopeKey` & `AgentRunWorkerService`

`AgentRunWorkerOptions` gains `public string? ScopeKey { get; set; }`. `AgentRunWorkerService` builds an `AgentRunClaimFilter(_handlers.Keys.ToArray(), _options.ScopeKey)` and passes it to `_backend.ClaimAsync(...)`.

---

## 4. Deterministic test plan (`MyAgents.Community.Tests`)

1. **Heterogeneous handler routing:** Submit runs for `"handler-a"` and `"handler-b"`; worker A (`HandlerIds: ["handler-a"]`) claims only `"handler-a"`, and worker B (`HandlerIds: ["handler-b"]`) claims only `"handler-b"`.
2. **Dedicated per-tenant worker via `TenantScopedRunBackend`:** Tenant A and Tenant B submit runs; calling `tenantB.ClaimAsync(...)` claims only Tenant B's run and returns `null` when only Tenant A's runs remain.
3. **Combined `HandlerIds` + `ScopeKey` filter:** Verify both predicates compose cleanly.
