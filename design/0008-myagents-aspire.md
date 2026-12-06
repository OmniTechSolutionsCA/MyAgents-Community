# RFC 0008 — `MyAgents.Aspire` (.NET Aspire Integration)

- **Status:** Proposed
- **Target:** `MyAgents.Aspire` (new NuGet package) + `docs-src/docs/execution/aspire-integration.md`
- **Branch:** `feat/myagents-aspire`
- **Location:** `design/` — tracked in git outside `docs-src/docfx.json`'s content globs.

---

## 1. Problem

.NET developers increasingly build distributed services on **.NET Aspire**, where connection strings, OpenTelemetry OTLP export, and health checks are wired through `IHostApplicationBuilder` (`ServiceDefaults`). Today, wiring MAC into an Aspire service requires manually registering `PostgresAgentRunBackend`, `PostgresAgentScheduleStore`, schema initialization, `AddMyAgentsRunWorker`, `AddMyAgentsRunScheduler`, and OpenTelemetry `ActivitySource` / `Meter` subscriptions.

### Goals

- Provide a dedicated `MyAgents.Aspire` package with a single `builder.AddMyAgentsAspire(connectionName, configure)` extension on `IHostApplicationBuilder`.
- Automatically subscribe OpenTelemetry tracing to `MyAgentsTelemetry.ActivitySourceName` (`"MyAgents"`) and metrics to `MyAgentsTelemetry.MeterName` (`"MyAgents"`) so all `agent.turn.*`, `agent.tool.*`, `agent.run.*`, and `agent.schedule.*` telemetry surfaces in the Aspire Dashboard.
- Resolve `ConnectionStrings:{connectionName}` injected by Aspire AppHost (`WithReference(...)`), failing fast with a clear `InvalidOperationException` if missing.
- Register `PostgresAgentRunBackend` (`IAgentRunBackend`), `PostgresAgentScheduleStore` (`IAgentScheduleStore`), optional startup schema initialization (`EnsureSchemaAsync`), optional `AddMyAgentsRunWorker` / `AddMyAgentsRunScheduler`, and a `myagents-postgres` health check.
- Keep `MyAgents.Core` completely decoupled from Aspire and OpenTelemetry hosting.

### Out of scope

- Custom Aspire AppHost resource containers (standard `builder.AddPostgres(...).AddDatabase("myagents-db")` already provisions Postgres/pgvector cleanly).

---

## 2. Verified platform constraints

1. **OpenTelemetry & Hosting packages are already centrally managed.**
   `Directory.Packages.props:20-21,30-31` already pins `Microsoft.Extensions.Hosting` (`11.0.0`), `OpenTelemetry` (`1.21.0`), and `OpenTelemetry.Extensions.Hosting` (`1.21.0`).
2. **All runtime telemetry shares one ActivitySource and Meter.**
   `MyAgents.Core/Telemetry/MyAgentsTelemetry.cs:16-36` defines `ActivitySourceName = "MyAgents"` and `MeterName = "MyAgents"` covering tools, turns, durable runs, and scheduler ticks.
3. **Postgres stores share `NpgsqlDataSource` and `EnsureSchemaAsync`.**
   `PostgresAgentRunBackend` (`MyAgents.Runtime.Workers.Postgres/PostgresAgentRunBackend.cs:34-46`) and `PostgresAgentScheduleStore` (`PostgresAgentScheduleStore.cs:28-37`) both accept a shared `NpgsqlDataSource` and expose `EnsureSchemaAsync(CancellationToken)`.

---

## 3. Proposed contracts (`MyAgents.Aspire`)

```csharp
namespace MyAgents.Aspire;

public sealed class MyAgentsAspireOptions
{
    public bool EnableWorker { get; set; } = true;
    public bool EnableScheduler { get; set; } = true;
    public bool EnsureSchemaOnStartup { get; set; } = true;
    public bool EnableHealthChecks { get; set; } = true;
    public bool EnableTelemetry { get; set; } = true;
    public AgentRunBackendOptions Backend { get; } = new();
    public Action<AgentRunWorkerOptions>? ConfigureWorker { get; set; }
    public Action<AgentRunSchedulerOptions>? ConfigureScheduler { get; set; }
    public JsonTypeInfo<AgentRunRecord>? RecordTypeInfo { get; set; }
}

public static class MyAgentsAspireHostBuilderExtensions
{
    public static IHostApplicationBuilder AddMyAgentsAspire(
        this IHostApplicationBuilder builder,
        string connectionName,
        Action<MyAgentsAspireOptions>? configure = null);
}
```

---

## 4. Deterministic test plan (`MyAgents.Community.Tests`)

All tests use `Host.CreateApplicationBuilder()` with in-memory configuration (zero Docker required):
1. `AddMyAgentsAspire` registers `IAgentRunBackend`, `IAgentScheduleStore`, `AgentRunWorkerService`, and `AgentRunSchedulerService`.
2. `EnableWorker = false` omits `AgentRunWorkerService`.
3. `EnableScheduler = false` omits `AgentRunSchedulerService`.
4. Missing connection string throws `InvalidOperationException` naming the missing `connectionName`.
5. `PublicApiApprovalTests` verifies `MyAgents.Aspire.approved.txt`.
