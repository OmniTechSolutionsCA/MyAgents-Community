# MyAgentsApp

Scaffolded with `dotnet new myagents-agent` for the **MyAgents Community** (.NET 10 Agent Execution Runtime).

## Template options

| Option | Generated app |
|---|---|
| *(none)* | Console app that runs one agent turn in-process. |
| `--backend sqlite` | Generic Host worker with durable runs in a local `myagents.db` SQLite file. |
| `--backend postgres` | Generic Host worker with durable runs in PostgreSQL (`ConnectionStrings:agentsdb`). |
| `--with-schedules` | Adds durable UTC cron scheduling with a sample hourly schedule. With the default in-memory backend, schedules are stored in SQLite. |
| `--aspire` | ASP.NET Core app wired with `AddMyAgentsAspire("agentsdb")`, the tenant-isolated `/myagents` control-plane endpoints, and `/health`. Implies PostgreSQL. |

## Run it

```powershell
dotnet run
```

The worker and web variants register `AgentTurnRunHandler`, which runs the agent for a `{"prompt": "..."}` payload. The worker variants submit one demo run at startup and print its output.

For `--backend postgres`, set the connection string first:

```powershell
$env:ConnectionStrings__agentsdb = "Host=localhost;Database=myagents;Username=postgres;Password=postgres"
```

## Control plane (`--aspire`)

Every request is bound to one tenant and can only reach that tenant's runs. The tenant comes from the authenticated user's `tenant_id` claim. In the `Development` environment only, the `X-Tenant-Id` header is also accepted:

```powershell
curl -X POST http://localhost:5000/myagents/runs -H "X-Tenant-Id: acme" -H "Content-Type: application/json" `
  -d '{"handlerId":"agent-turn","inputJson":"{\"prompt\":\"What time is it in UTC?\"}"}'
```

Before deploying, add authentication and call `.RequireAuthorization()` on the group returned by `MapMyAgentsControlPlane`.

## Switch to a real model provider

Replace `new DemoChatClient()` in `Program.cs` with any `Microsoft.Extensions.AI` `IChatClient` (Ollama, OpenAI, Azure OpenAI, Anthropic, Gemini). See `DemoChatClient.cs` for examples.

## Add a new tool

Add a method to `AgentTools.cs` and register it on `ToolsFeature` in `AgentDefinitionFactory.cs` (or annotate it with `[AgentTool]` for NativeAOT compile-time generation).
