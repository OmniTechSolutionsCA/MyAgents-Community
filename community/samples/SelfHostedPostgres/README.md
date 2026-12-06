# Self-Hosted Multi-Node PostgreSQL Sample

Demonstrates running **MyAgents Community** as a self-hosted, multi-node durable agent execution runtime backed by PostgreSQL (`pgvector/pgvector:pg17`), with:

- **Fair multi-tenant claiming & admission caps** (`PostgresAgentRunBackend` + `AgentRunBackendOptions`)
- **Fail-closed tenant isolation** (`TenantScopedRunBackend` + `TenantScopedScheduleStore`)
- **Durable recurring UTC scheduling** (`PostgresAgentScheduleStore` + `AddMyAgentsRunScheduler`)
- **Handler-scoped worker claiming** (`AddMyAgentsRunWorker`)

## Run Locally

```powershell
# 1. Start PostgreSQL
docker compose up -d

# 2. Run one or more worker replicas
dotnet run
```

Open a second terminal and run `dotnet run` again to observe multi-node `FOR UPDATE SKIP LOCKED` claiming and idempotent schedule deduplication.
