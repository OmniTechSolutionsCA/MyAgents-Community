# .NET Aspire Integration (`MyAgents.Aspire`)

`MyAgents.Aspire` wires the MyAgents Community durable execution runtime, scheduler, PostgreSQL persistence, health checks, and OpenTelemetry tracing/metrics into any .NET Aspire service in one call.

## AppHost

Provision a PostgreSQL database and reference it from your worker or API project:

```csharp
var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres")
    .WithImage("pgvector/pgvector", "pg17");
var myagentsDb = postgres.AddDatabase("myagents-db");

builder.AddProject<Projects.MyAgentWorker>("agent-worker")
    .WithReference(myagentsDb)
    .WaitFor(myagentsDb);

builder.Build().Run();
```

## Worker / Service Registration

```csharp
using MyAgents.Aspire;

var builder = Host.CreateApplicationBuilder(args);

builder.AddMyAgentsAspire("myagents-db", options =>
{
    options.EnableWorker = true;
    options.EnableScheduler = true;
    options.EnsureSchemaOnStartup = true;
    options.Backend.MaxLeasedRunsPerScope = 4;
    options.Backend.MaxOutstandingRunsPerScope = 100;
});
```

All `agent.turn.*`, `agent.tool.*`, `agent.run.*`, and `agent.schedule.*` spans and metrics are automatically subscribed on `MyAgentsTelemetry.ActivitySourceName` and `MyAgentsTelemetry.MeterName` for the Aspire Dashboard.

## Related Reading

- [Durable Runs & Batch Workers](durable-runs.md)
- [Durable Scheduling (RFC 0003)](durable-scheduling.md)
- [Execution Budgets & Telemetry (RFC 0004)](../governance/execution-budgets-and-telemetry.md)
- [RFC 0008 Design Document](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0008-myagents-aspire.md)
