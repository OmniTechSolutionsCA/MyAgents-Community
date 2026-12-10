# MyAgents.AspNetCore

ASP.NET Core integration for the **MyAgents Community** (.NET 10 Agent Execution Runtime): tenant-isolated Minimal API endpoints for the durable run control plane.

```csharp
using MyAgents.AspNetCore;

var app = builder.Build();
app.MapMyAgentsControlPlane("/myagents", controlPlane =>
{
    // Each request is bound to one tenant; callers can only reach their own tenant's runs.
    controlPlane.TenantResolver = httpContext => httpContext.User.FindFirst("tenant_id")?.Value;
}).RequireAuthorization();
```

The endpoints use the `IAgentRunBackend` and `IAgentRunControlPlane` registered in DI. Any backend works, for example `AddMyAgentsAspire` (PostgreSQL), SQLite, or the in-memory test backend.

- The tenant comes from `TenantResolver` or, when the resolver is unset or returns nothing, the ambient `IAgentTenantContextAccessor`.
- Every operation runs through the fail-closed `TenantScopedRunBackend`:
  - Another tenant's run returns `404`.
  - Naming another tenant's scope returns `403`.
- Requests that resolve no tenant return `403` unless `AllowUnscopedAccess` is enabled (trusted admin hosts only).

| Method | Route | Operation |
|---|---|---|
| `POST` | `/runs` | Submit a run |
| `GET` | `/runs/{runId}` | Get a run |
| `GET` | `/runs?status=&handlerId=&limit=&createdBefore=&createdBeforeRunId=` | List runs (keyset cursor pagination, `limit` ≤ 1000) |
| `GET` | `/runs/depths` | Queue depths |
| `POST` | `/runs/{runId}/replay` | Idempotently replay a terminal run |
| `POST` | `/runs/replay-batch` | Idempotently replay terminal runs matching an `AgentRunQuery`; resumable via `nextPage` |
| `POST` | `/runs/{runId}/cancel` | Cancel a run |
| `POST` | `/runs/{runId}/resume` | Resume a `WaitingForInput` run |
