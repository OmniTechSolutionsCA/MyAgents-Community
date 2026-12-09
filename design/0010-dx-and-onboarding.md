# RFC 0010: Developer Experience & Onboarding

- **Status:** Draft
- **Tracking Issue:** #80

## 1. Problem Statement

MyAgents Community v1.6.0 + RFC 0009 provide a complete durable, multi-tenant, Postgres-backed execution runtime and `.NET Aspire` integration, but first-5-minute onboarding still requires boilerplate:
1. Web hosts must hand-roll HTTP endpoints to submit, inspect, replay, cancel, or resume durable runs.
2. There is no runnable ASP.NET Core + `AddMyAgentsAspire` sample demonstrating control-plane endpoints, health checks, and OTel telemetry together.
3. `dotnet new myagents-agent` only scaffolds a minimal in-memory console app without `--backend`, `--aspire`, or `--with-schedules` flags.
4. `MyAgentsAspireOptions` validation can surface late instead of failing fast with actionable diagnostics on startup.

## 2. Goals & Non-Goals

### Goals
- Add `MapMyAgentsControlPlane(...)` in `MyAgents.Aspire` (with `FrameworkReference` to `Microsoft.AspNetCore.App`), **tenant-isolated by default** (§5.3).
- Add a runnable `community/samples/AspireAgents` sample wired with `AddMyAgentsAspire` + `MapMyAgentsControlPlane` + `/health` + `README.md`.
- Upgrade `MyAgents.Templates` (`dotnet new myagents-agent`) with `--backend` (`inmemory|sqlite|postgres`), `--aspire`, and `--with-schedules` options that generate **compilable, working wiring** (§5.1, §5.2).
- Add fail-fast `MyAgentsAspireOptions.Validate()` called eagerly in `AddMyAgentsAspire(...)`.
- Make `IAgentRunControlPlane.ListRunsAsync` cursor pagination lossless (§5.4).
- Update `docs-src/docs/getting-started/quickstart.md` with the 3-minute onboarding guide.

### Non-Goals
- Authentication middleware. Hosts compose standard ASP.NET Core authentication and `.RequireAuthorization()` on the returned `RouteGroupBuilder`. **Tenant isolation is not a non-goal**: authentication answers *who* is calling, while the endpoints themselves must guarantee a caller can only reach its own tenant's runs (§5.3).
- Idempotent replay-batch semantics (tracked separately).

## 3. Proposed Contracts

### 3.1 `MyAgentsAspireEndpointRouteBuilderExtensions` (`MyAgents.Aspire`)
- `public static RouteGroupBuilder MapMyAgentsControlPlane(this IEndpointRouteBuilder endpoints, string prefix = "/myagents", Action<MyAgentsControlPlaneEndpointOptions>? configure = null)`
  - `POST {prefix}/runs` — submits `AgentRunRequest`, returns `202 Accepted` with `AgentRunSubmission` (or `429 Too Many Requests` on `AgentRunAdmissionRejectedException`).
  - `GET {prefix}/runs/{runId}` — returns `200 OK` with `AgentRunRecord` or `404 Not Found`.
  - `GET {prefix}/runs` — lists runs via `IAgentRunControlPlane.ListRunsAsync` (`scopeKey`, `handlerId`, `status`, `limit`, `createdBefore`, `createdBeforeRunId`).
  - `GET {prefix}/runs/depths` — returns `IAgentRunControlPlane.GetQueueDepthsAsync(scopeKey)`.
  - `POST {prefix}/runs/{runId}/replay` — calls `IAgentRunControlPlane.ReplayAsync(runId)`, returns `202 Accepted` or `404 Not Found`.
  - `POST {prefix}/runs/replay-batch` — calls `IAgentRunControlPlane.ReplayBatchAsync(filter)`, returns `202 Accepted` with the submissions.
  - `POST {prefix}/runs/{runId}/cancel` — calls `IAgentRunBackend.CancelAsync(runId)`, returns `200 OK` or `404 Not Found`.
  - `POST {prefix}/runs/{runId}/resume` — calls `IAgentRunBackend.ResumeAsync(runId, resumeInputJson)`, returns `200 OK` or `404 Not Found`.
  - Invalid query arguments (`ArgumentException` from `AgentRunQuery.Validate()`) return `400 Bad Request`.

### 3.2 Fail-Fast Validation (`MyAgents.Aspire`)
- `MyAgentsAspireOptions.Validate()` validates `Backend.Validate()` and `DistributedRateLimitRequestsPerMinute >= 1` when `EnableDistributedRateLimiting` is true, and is called eagerly inside `AddMyAgentsAspire(...)`.

## 4. Deterministic Test Plan
1. `MyAgentsAspireOptions.Validate()` rejects invalid `DistributedRateLimitRequestsPerMinute` and invalid `Backend` limits eagerly in `AddMyAgentsAspire`.
2. `MapMyAgentsControlPlane` integration test using `WebApplication` + `InMemoryAgentRunBackend`: verifies `POST /runs`, `GET /runs/{id}`, `GET /runs`, `GET /runs/depths`, `POST /runs/{id}/cancel`, `POST /runs/{id}/replay`, and `429` on `AgentRunAdmissionRejectedException`.
3. `MyAgents.Templates` builds cleanly and `AspireAgents` sample builds cleanly in `MyAgents.Community.slnx` with 0 warnings.
4. Remediation tests R1–R4 in §5.5.

## 5. Review Remediation (R1–R4)

A branch review found four defects in the first implementation. This section records the verified evidence and the fix contracts.

### 5.1 R1 — Documented `--with-schedules` flag is rejected

**Verified:** `template.json` declares the symbol `withSchedules`, and there is no `.template.config/dotnetcli.host.json`. Running `dotnet new myagents-agent --with-schedules` against an isolated `--debug:custom-hive` fails with `'--with-schedules' is not a valid option`; only `--withSchedules` is accepted. `quickstart.md` and this RFC document `--with-schedules`.

**Fix:** add `dotnetcli.host.json` mapping `withSchedules` → `longName: "with-schedules"` (and pinning `backend` and `aspire` explicitly).

### 5.2 R2 — Template options only emit commented-out code

**Verified:** `content/myagents-agent/Program.cs` wraps every option in `//#if` blocks that contain only comments. The aspire comments reference `builder`/`app`, which do not exist in the console `Main`. `MyAgents.Templates.csproj` has `<Compile Remove="**\*" />`, so nothing compiles template content.

**Fix — generated layouts:**

| Options | Generated `Program.cs` | SDK | Backend / schedule store |
|---|---|---|---|
| default (`inmemory`, no schedules, no aspire) | Console app (unchanged behaviour) | `Microsoft.NET.Sdk` | none |
| `--backend sqlite` | Generic Host worker (adds `Microsoft.Extensions.Hosting` for `Host.CreateApplicationBuilder`) | `Microsoft.NET.Sdk` | `SqliteAgentRunBackend("myagents.db")` |
| `--backend postgres` | Generic Host worker | `Microsoft.NET.Sdk` | `PostgresAgentRunBackend` from `ConnectionStrings:agentsdb`, `EnsureSchemaAsync` before start |
| `--with-schedules` (+ inmemory) | Generic Host worker | `Microsoft.NET.Sdk` | SQLite (schedules must be durable, so an in-memory schedule store does not exist) |
| `--with-schedules` (+ sqlite/postgres) | as above + `AddMyAgentsRunScheduler()` + demo schedule upsert | — | `SqliteAgentScheduleStore` / `PostgresAgentScheduleStore` |
| `--aspire` | `WebApplication` with `AddMyAgentsAspire` + `MapMyAgentsControlPlane` + `/health` | `Microsoft.NET.Sdk.Web` | Aspire-provisioned PostgreSQL (`--aspire` implies PostgreSQL and overrides `--backend`) |

Every durable layout registers an `AgentTurnRunHandler : IAgentRunHandler` that runs the scaffolded agent for a `{"prompt": "..."}` payload. Variants are selected with template `sources.modifiers` (exclude/rename), not inline comment blocks.

### 5.3 R3 — Control-plane endpoints are not tenant-isolated

**Verified:**
- `MapMyAgentsControlPlane` takes `scopeKey` from the query string (`GET /runs`, `GET /runs/depths`) and `ScopeKey` from the request body (`POST /runs`, `POST /runs/replay-batch`).
- `GET/cancel/resume/replay /runs/{runId}` act on any run id.
- `AddMyAgentsAspire` registers `IAgentRunControlPlane` as the raw `PostgresAgentRunBackend` (`MyAgentsAspireHostBuilderExtensions.cs`), not the fail-closed `TenantScopedRunBackend` (`MyAgents.Core/Execution/TenantScopedRunBackend.cs`).

Consequence: an authenticated caller of tenant A can read, cancel, resume, replay, or submit runs for tenant B.

**Fix — contract:**

```csharp
public sealed class MyAgentsControlPlaneEndpointOptions
{
    // Resolves the caller's tenant from the request (e.g. an authenticated claim).
    // When null or returning null/whitespace, the ambient IAgentTenantContextAccessor.Current is used.
    public Func<HttpContext, string?>? TenantResolver { get; set; }

    // Opt-in for trusted single-tenant/admin hosts: when no tenant resolves, operate on the raw backend.
    // Defaults to false (fail closed).
    public bool AllowUnscopedAccess { get; set; }
}
```

**Semantics:**
1. **Tenant resolved:** every endpoint executes against `new TenantScopedRunBackend(backend, tenantId)`.
   - Another tenant's run returns `404` (existence is not disclosed).
   - Submitting a `ScopeKey` that is not the caller's returns `403`. A `null` `ScopeKey` is stamped with the caller's tenant.
   - An explicit `scopeKey` query/filter value that differs from the caller's tenant returns `403`.
2. **No tenant resolved and `AllowUnscopedAccess == false`:** every endpoint returns `403` problem details.
3. **No tenant resolved and `AllowUnscopedAccess == true`:** the raw `IAgentRunBackend`/`IAgentRunControlPlane` from DI are used (previous behaviour).

This changes the default of an API introduced on this branch and not yet released, so there is no compatibility impact.

### 5.4 R4 — Cursor pagination skips runs that share `CreatedAt`

**Verified:** all three backends order by `(CreatedAt DESC, RunId DESC)`, but the cursor predicate is `CreatedAt < CreatedBefore` only:
- `PostgresAgentRunBackend.ListRunsAsync`: `created_at < $4` with `ORDER BY created_at DESC, run_id DESC`
- `SqliteAgentRunBackend.ListRunsAsync`: `created_ticks < $created_before` with `ORDER BY created_ticks DESC, run_id DESC`
- `InMemoryAgentRunBackend.ListRunsAsync`: `run.CreatedAt < query.CreatedBefore` with `ThenByDescending(RunId, Ordinal)`

Runs sharing the boundary timestamp are dropped from the next page. This is guaranteed under a fixed `TimeProvider` and for batch submissions created in one tick.

**Fix — contract:** add `string? CreatedBeforeRunId = null` to `AgentRunQuery` (keyset tie-breaker).
- With `CreatedBefore` alone, the behaviour is unchanged: `CreatedAt < CreatedBefore`.
- With both values set, the predicate is `CreatedAt < CreatedBefore OR (CreatedAt == CreatedBefore AND RunId < CreatedBeforeRunId)`. `RunId` comparison uses the same collation as each backend's `ORDER BY`: ordinal for in-memory, `BINARY` for SQLite, and the column collation for PostgreSQL. The cursor and the ordering therefore always agree.
- `AgentRunQuery.Validate()` throws `ArgumentException` when `CreatedBeforeRunId` is set without `CreatedBefore`.
- The HTTP endpoint accepts `createdBeforeRunId`.
- **Precision note (PostgreSQL):** the cursor timestamp is converted by Npgsql exactly as the inserted `created_at` value was, so equality on the boundary holds.

### 5.5 Remediation Test Plan (TDD — written before the fixes)

- **R1**
  - `dotnetcli.host.json` declares `longName: "with-schedules"`.
  - `dotnet new myagents-agent --with-schedules --backend sqlite --aspire` succeeds in an isolated hive.
- **R2**
  - For a representative option matrix (default, sqlite, postgres, inmemory + schedules, sqlite + schedules, aspire, aspire + schedules), the template is instantiated with `dotnet new` in an isolated hive.
  - The generated project builds with the real .NET SDK (`TreatWarningsAsErrors`): each `MyAgents.*` package is swapped for a project reference to the already-built in-repo project (`BuildProjectReferences=false`), and there is no commented-out wiring.
  - The generated `.csproj` references exactly the packages and SDK the code needs.
  - *Why an SDK build rather than an in-process Roslyn compile:* the first harness compiled against every assembly loaded in the test host and passed. A real build then showed the worker variant was missing `Microsoft.Extensions.Hosting`, because `MyAgents.Runtime.Workers` only brings `Hosting.Abstractions`. Only a real build applies the generated project's actual dependency closure.
- **R3** — `WebApplication` + `InMemoryAgentRunBackend`:
  - No tenant → `403` on every endpoint.
  - Tenant A cannot `GET`/cancel/resume/replay tenant B's run (`404`), and B's run is left unchanged.
  - Mismatched `ScopeKey` submit, list, depths, or replay-batch → `403`.
  - Lists, depths, and replay-batch only see the caller's tenant.
  - The ambient accessor fallback works.
  - `AllowUnscopedAccess` restores raw access.
- **R4**
  - Same-timestamp runs paged with `Limit` and the `(CreatedBefore, CreatedBeforeRunId)` cursor are returned exactly once, in order, for in-memory and SQLite, and PostgreSQL (Testcontainers, `Category("Docker")`).
  - `Validate()` rejects `CreatedBeforeRunId` without `CreatedBefore`.
  - The HTTP endpoint pages losslessly, and invalid queries return `400`.
