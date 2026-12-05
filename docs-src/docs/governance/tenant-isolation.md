# Tenant Isolation & Fair Multi-Tenant Execution (RFC 0006)

MyAgents Community provides fail-closed tenant isolation decorators in `MyAgents.Core` and fair multi-tenant claiming in `MyAgents.Runtime.Workers.Sqlite` and `MyAgents.Runtime.Workers.Postgres`.

## Isolation Decorators

Wrap your shared infrastructure stores with a per-tenant decorator bound to the authenticated caller's `TenantId`:

```csharp
var tenantRuns = new TenantScopedRunBackend(sharedRunBackend, tenantId);
var tenantSchedules = new TenantScopedScheduleStore(sharedScheduleStore, tenantId);
var tenantMemory = new TenantScopedMemoryStore(sharedMemoryStore, tenantId);
```

- **`TenantScopedRunBackend`:** Automatically stamps `ScopeKey = tenantId` on `SubmitAsync` (rejecting mismatched scopes) and fails closed (`null` / `false`) on cross-tenant `GetAsync`, `CancelAsync`, and `ResumeAsync`.
- **`TenantScopedScheduleStore`:** Automatically scopes `UpsertAsync`, filters `ListAsync` / `ListDueAsync`, and blocks cross-tenant `GetAsync`, `PauseAsync`, `ResumeAsync`, and `RemoveAsync`.
- **`TenantScopedMemoryStore`:** Transparently partitions every namespace under `tenant:{tenantId}:{ns}` across any `IMemoryStore` (InMemory, SQLite, Postgres).

## Noisy-Neighbor Protection & Fair Claiming

Configure `AgentRunBackendOptions` on `SqliteAgentRunBackend` or `PostgresAgentRunBackend`:

```csharp
var options = new AgentRunBackendOptions
{
    MaxLeasedRunsPerScope = 4,
    MaxOutstandingRunsPerScope = 100
};
```

`PostgresAgentRunBackend.ClaimAsync` enforces `MaxLeasedRunsPerScope` and orders claimable runs by least-active-leases-per-scope first (`FOR UPDATE SKIP LOCKED`), preventing a high-volume tenant from starving quieter tenants.

## Related Reading

- [Durable Runs & Batch Workers](../execution/durable-runs.md)
- [Durable Scheduling (RFC 0003)](../execution/durable-scheduling.md)
- [RFC 0006 Design Document](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0006-tenant-isolation.md)
