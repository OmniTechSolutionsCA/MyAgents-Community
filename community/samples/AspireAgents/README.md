# AspireAgents Sample

A runnable ASP.NET Core + `.NET Aspire`-ready durable agent host wired in one call with `builder.AddMyAgentsAspire("agentsdb")` and `app.MapMyAgentsControlPlane("/myagents", ...)`.

## What It Demonstrates
- **Single-call Aspire wiring:** PostgreSQL durable run backend, UTC cron scheduler, hosted worker, health checks (`/health`), and OpenTelemetry traces/metrics (`agent.turn.*`, `agent.run.*`, `agent.schedule.*`).
- **Ambient tenant context propagation:** `EchoTenantRunHandler` reads `IAgentTenantContextAccessor.Current`, which is populated automatically from `AgentRunRequest.ScopeKey`.
- **Tenant-isolated control-plane Minimal API.** Every request is bound to the caller's tenant: other tenants' runs return `404`, naming another tenant's scope returns `403`, and requests with no tenant return `403`.
  - `POST /myagents/runs` — submit a run (a missing `scopeKey` is stamped with the caller's tenant)
  - `GET /myagents/runs/{runId}` — inspect run status
  - `GET /myagents/runs?status=Failed&limit=50` — list runs. To page losslessly, pass the last record's `createdAt` and `runId` as `createdBefore` and `createdBeforeRunId`.
  - `GET /myagents/runs/depths` — the caller's queue depths
  - `POST /myagents/runs/{runId}/replay` — replay a failed/cancelled run
  - `POST /myagents/runs/replay-batch` — replay the caller's failed/cancelled runs matching a filter
  - `POST /myagents/runs/{runId}/cancel` — cancel a run
  - `POST /myagents/runs/{runId}/resume` — resume a `WaitingForInput` HITL run

## Running Locally

```powershell
$env:ConnectionStrings__agentsdb = "Host=localhost;Port=5432;Database=myagents;Username=postgres;Password=postgres"
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project community/samples/AspireAgents
```

In `Development`, the tenant can be supplied with the `X-Tenant-Id` header:

```powershell
curl -X POST http://localhost:5000/myagents/runs -H "X-Tenant-Id: acme" -H "Content-Type: application/json" `
  -d '{"handlerId":"echo","inputJson":"{}"}'
```

In production the tenant comes from the authenticated user's `tenant_id` claim. Add authentication and call `.RequireAuthorization()` on the group returned by `MapMyAgentsControlPlane`.
