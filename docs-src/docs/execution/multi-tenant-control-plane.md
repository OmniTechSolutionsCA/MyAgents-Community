# Multi-Tenant Control Plane (RFC 0009)

MyAgents Community provides an end-to-end multi-tenant control plane covering ambient tenant context propagation, per-tenant quotas and budgets, and durable run inspection and replay.

## Ambient Tenant Context

`IAgentTenantContextAccessor` (default implementation: `AsyncLocalAgentTenantContextAccessor`) flows the active `AgentTenantContext` across async boundaries:

```csharp
using (tenantAccessor.BeginScope(new AgentTenantContext("acme")))
{
    var tenantId = tenantAccessor.Current?.TenantId; // "acme"
}
```

When using `AddMyAgentsRunWorker()` or `AddMyAgentsAspire()`, `IAgentTenantContextAccessor` is registered automatically, and `AgentRunWorkerService` enters a tenant scope from `lease.Request.ScopeKey` before invoking each `IAgentRunHandler`.

## Per-Tenant Quotas & Default Budgets

Configure `IAgentTenantQuotaProvider` (or the built-in `InMemoryAgentTenantQuotaProvider`) on `AgentRunBackendOptions.QuotaProvider` to enforce per-tenant `MaxOutstandingRuns` and `MaxLeasedRuns` with global fallback:

```csharp
var quotas = new InMemoryAgentTenantQuotaProvider(
    new Dictionary<string, AgentTenantQuota>
    {
        ["free"] = new(MaxOutstandingRuns: 5, MaxLeasedRuns: 1, DefaultBudget: new ExecutionBudget(MaxTotalTokens: 10_000)),
        ["enterprise"] = new(MaxOutstandingRuns: 200, MaxLeasedRuns: 20, DefaultBudget: new ExecutionBudget(MaxTotalTokens: 250_000)),
    },
    defaultQuota: new AgentTenantQuota(MaxOutstandingRuns: 20, MaxLeasedRuns: 4));
```

When `ChatClientRuntimeOptions.TenantContextAccessor` and `TenantQuotaProvider` are configured, `AgentTenantQuota.DefaultBudget` is automatically applied to turns that do not specify an explicit `ExecutionBudget`.

## Run Inspection, Queue Depths & Replay

`IAgentRunControlPlane` is implemented by `InMemoryAgentRunBackend`, `SqliteAgentRunBackend`, `PostgresAgentRunBackend`, and `TenantScopedRunBackend` (fail-closed per tenant), and is registered automatically by `AddMyAgentsRunWorker()` and `AddMyAgentsAspire()`:

```csharp
// List failed runs for a tenant, newest first
var failed = await controlPlane.ListRunsAsync(new AgentRunQuery(
    ScopeKey: "acme",
    Status: AgentRunStatus.Failed,
    Limit: 50));

// Inspect queue depths per scope
var depths = await controlPlane.GetQueueDepthsAsync();

// Replay a single failed/cancelled/deadline-exceeded run or a filtered batch
var replayed = await controlPlane.ReplayAsync(runId);
var batch = await controlPlane.ReplayBatchAsync(new AgentRunQuery(ScopeKey: "acme", Status: AgentRunStatus.Failed, Limit: 25));
```

### Replay Semantics

Replay is **idempotent**. A replay resubmits the source run's request with the idempotency key `replay:{sourceRunId}` (see `AgentRunReplay.CreateRequest`), so replaying the same run twice returns the existing replay with `WasDeduplicated = true` instead of creating a duplicate. This holds even when the scope is at its outstanding-run limit, because backends check idempotency before admission. To retry a replay that itself failed, replay the replay run.

A replay preserves the source's positive execution window. If the source deadline is at or before `CreatedAt` (a nonpositive window), `CreateRequest` throws `ArgumentException`; if the rebased deadline cannot be represented, it throws `ArgumentOutOfRangeException`. Single replay throws before submission, and batch replay stops before submitting that source. Earlier idempotent replays in a batch remain safe to retry.

**Idempotency keys are per tenant.** Every backend deduplicates an `IdempotencyKey` within its `ScopeKey` only, so two tenants can use the same key without colliding. A null scope is its own scope. PostgreSQL databases created before 1.7.0 had a global key index; `EnsureSchemaAsync` replaces it automatically. Upgrade every node that submits runs at the same time, because after the migration a 1.6.0 node's submissions that carry an idempotency key fail.

`ReplayBatchAsync` returns an `AgentRunReplayBatchResult`:

- `Replayed` — each `AgentRunReplayedRun(SourceRunId, Submission)`, newest source first.
- `NextPage` — `null` when the filter is exhausted; otherwise pass it back to continue.
- `AdmissionRejection` — set when the scope's admission limit stopped the batch. Runs already replayed are kept in `Replayed`, and `NextPage` includes the rejected run, so you can resume once capacity frees up.

Non-replayable runs are skipped **before** `Limit` applies, so `Limit: 25` with no `Status` filter replays up to 25 replayable runs rather than examining only the 25 newest runs. A non-replayable `Status` filter (for example `Succeeded`) returns an empty result without querying. One call examines at most 5 × `AgentRunQuery.MaxLimit` rows and then returns a resumable `NextPage`. Replays are submitted straight from the listed records, without a read per run.

```csharp
AgentRunQuery? next = new(ScopeKey: "acme", Status: AgentRunStatus.Failed, Limit: 100);
while (next is not null)
{
    var result = await controlPlane.ReplayBatchAsync(next);
    if (result.AdmissionRejection is not null)
        break; // retry later from result.NextPage
    next = result.NextPage;
}
```

Custom `IAgentRunControlPlane` implementations should delegate to `AgentRunReplay.ReplayBatchAsync(listing, submitter, filter)` to get these semantics.

### Cursor Pagination

Runs are listed by `CreatedAt` descending, then `RunId` descending. To fetch the next page, pass **both** the `CreatedAt` and the `RunId` of the last record of the previous page. The run ID breaks ties, so runs created at the same instant (for example a batch submitted in one tick) are never skipped:

```csharp
DateTimeOffset? createdBefore = null;
string? createdBeforeRunId = null;
while (true)
{
    var page = await controlPlane.ListRunsAsync(new AgentRunQuery(
        ScopeKey: "acme",
        Limit: 50,
        CreatedBefore: createdBefore,
        CreatedBeforeRunId: createdBeforeRunId));

    // ... process page ...
    if (page.Count < 50)
        break;

    createdBefore = page[^1].CreatedAt;
    createdBeforeRunId = page[^1].RunId;
}
```

`CreatedBefore` on its own keeps its exclusive-timestamp meaning. `AgentRunQuery.Validate()` rejects `CreatedBeforeRunId` without `CreatedBefore`, and a `Limit` outside 1 to `AgentRunQuery.MaxLimit` (1000).

Pass the cursor values back exactly as returned. The PostgreSQL backend stores `CreatedAt` at microsecond precision (the `timestamptz` resolution), so record timestamps match the order the database pages by.

**Performance.** The SQLite and PostgreSQL backends index `(scope_key, created, run_id)` and `(created, run_id)`, and build the `WHERE` clause from only the filters you supply. A page is read by walking the index backward from the cursor, with no full scan or sort, so its cost depends on the page size rather than on the table size.

## HTTP Control-Plane Endpoints

`MapMyAgentsControlPlane` (in the `MyAgents.AspNetCore` package, namespace `MyAgents.AspNetCore`) exposes the control plane as Minimal API endpoints. They are **tenant-isolated by default**:

```csharp
app.MapMyAgentsControlPlane("/myagents", controlPlane =>
{
    controlPlane.TenantResolver = httpContext => httpContext.User.FindFirst("tenant_id")?.Value;
}).RequireAuthorization();
```

- The tenant comes from `TenantResolver` or, when the resolver is unset or returns nothing, the ambient `IAgentTenantContextAccessor` scope (for example one set by your own middleware).
- Every operation runs through `TenantScopedRunBackend`:
  - Another tenant's run returns `404 Not Found`, so existence is not disclosed.
  - Submitting with, listing, querying depths for, or batch-replaying another tenant's `scopeKey` returns `403 Forbidden`.
  - A submitted run with no `scopeKey` is stamped with the caller's tenant.
- A request that resolves no tenant returns `403 Forbidden`. Set `AllowUnscopedAccess = true` only for trusted single-tenant or administrative hosts.
- Admission rejections return `429 Too Many Requests`, and invalid query arguments (for example `limit=0` or `limit` above 1000) return `400 Bad Request`.
- `POST /runs/replay-batch` returns `202 Accepted` with an `AgentRunReplayBatchResult`, or `429` with the same body (including the partial `replayed` list and `nextPage`) when admission stopped the batch.

| Method | Route | Operation |
|---|---|---|
| `POST` | `/runs` | Submit a run |
| `GET` | `/runs/{runId}` | Get a run |
| `GET` | `/runs?status=&handlerId=&limit=&createdBefore=&createdBeforeRunId=` | List runs (cursor pagination) |
| `GET` | `/runs/depths` | Queue depths |
| `POST` | `/runs/{runId}/replay` | Replay a terminal run |
| `POST` | `/runs/replay-batch` | Replay terminal runs matching an `AgentRunQuery` |
| `POST` | `/runs/{runId}/cancel` | Cancel a run |
| `POST` | `/runs/{runId}/resume` | Resume a `WaitingForInput` run |

