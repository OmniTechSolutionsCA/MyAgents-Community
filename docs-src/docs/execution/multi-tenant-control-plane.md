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
// List failed runs for a tenant with cursor pagination
var failed = await controlPlane.ListRunsAsync(new AgentRunQuery(
    ScopeKey: "acme",
    Status: AgentRunStatus.Failed,
    Limit: 50,
    CreatedBefore: cursorTimestamp));

// Inspect queue depths per scope
var depths = await controlPlane.GetQueueDepthsAsync();

// Replay a single failed/cancelled/deadline-exceeded run or a filtered batch
var replayed = await controlPlane.ReplayAsync(runId);
var batch = await controlPlane.ReplayBatchAsync(new AgentRunQuery(ScopeKey: "acme", Status: AgentRunStatus.Failed, Limit: 25));
```
