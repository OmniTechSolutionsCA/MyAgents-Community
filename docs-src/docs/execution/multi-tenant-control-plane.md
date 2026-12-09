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

`CreatedBefore` on its own keeps its exclusive-timestamp meaning. `CreatedBeforeRunId` without `CreatedBefore` is rejected by `AgentRunQuery.Validate()`.

## HTTP Control-Plane Endpoints

`MapMyAgentsControlPlane` (in `MyAgents.Aspire`) exposes the control plane as Minimal API endpoints. They are **tenant-isolated by default**:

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
- Admission rejections return `429 Too Many Requests`, and invalid query arguments (for example `limit=0`) return `400 Bad Request`.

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

