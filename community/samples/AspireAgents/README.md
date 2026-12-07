# AspireAgents Sample

A runnable ASP.NET Core + `.NET Aspire`-ready durable agent host wired in one call with `builder.AddMyAgentsAspire("agentsdb")` and `app.MapMyAgentsControlPlane("/myagents")`.

## What It Demonstrates
- **Single-call Aspire wiring:** PostgreSQL durable run backend, UTC cron scheduler, hosted worker, health checks (`/health`), and OpenTelemetry traces/metrics (`agent.turn.*`, `agent.run.*`, `agent.schedule.*`).
- **Ambient tenant context propagation:** `EchoTenantRunHandler` reads `IAgentTenantContextAccessor.Current` populated automatically from `AgentRunRequest.ScopeKey`.
- **Control-plane Minimal API:**
  - `POST /myagents/runs` — submit a run
  - `GET /myagents/runs/{runId}` — inspect run status
  - `GET /myagents/runs?scopeKey=acme&status=Failed` — list runs
  - `GET /myagents/runs/depths` — per-tenant queue depths
  - `POST /myagents/runs/{runId}/replay` — replay a failed/cancelled run
  - `POST /myagents/runs/{runId}/cancel` — cancel a run
  - `POST /myagents/runs/{runId}/resume` — resume a `WaitingForInput` HITL run

## Running Locally

```powershell
$env:ConnectionStrings__agentsdb = "Host=localhost;Port=5432;Database=myagents;Username=postgres;Password=postgres"
dotnet run --project community/samples/AspireAgents
```
