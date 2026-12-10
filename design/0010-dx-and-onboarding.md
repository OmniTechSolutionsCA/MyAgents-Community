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

## 6. Hardening (R5–R15)

A second review of the branch, after §5, identified the following. Each item records the verified evidence and the fix contract. All are on unreleased APIs, so no compatibility impact applies.

### 6.1 R5 — Batch replay is not idempotent, loses partial results, and is unbounded

**Verified:**
- Each backend's `ReplayAsync` resubmits with `IdempotencyKey = null`. Every replay therefore creates a new run, and calling replay-batch twice re-runs the same failed runs.
- `ReplayBatchAsync` (copied verbatim into the in-memory, SQLite, and PostgreSQL backends) lets an `AgentRunAdmissionRejectedException` escape mid-loop. Runs already resubmitted are never reported.
- `Limit` has no upper bound.
- `ListRunsAsync(filter)` applies `Limit` *before* the replayable-status check, so an unfiltered batch replays fewer runs than requested.
- Each candidate is re-read with `GetAsync` inside `ReplayAsync` (N+1 reads).

**Fix — contracts (`MyAgents.Core.Execution`):**
- `AgentRunReplay` (static, for backend implementers):
  - `IsReplayable(AgentRunStatus)` — `Failed`, `Cancelled`, or `DeadlineExceeded`.
  - `CreateIdempotencyKey(string sourceRunId)` — `"replay:{sourceRunId}"`.
  - `CreateRequest(AgentRunRecord source)` — the source request with that idempotency key.
  - `ReplayBatchAsync(IAgentRunControlPlane listing, IAgentRunBackend submitter, AgentRunQuery filter, CancellationToken)` — the single shared implementation.
- `AgentRunReplayBatchResult(IReadOnlyList<AgentRunReplayedRun> Replayed, AgentRunQuery? NextPage, string? AdmissionRejection)` and `AgentRunReplayedRun(string SourceRunId, AgentRunSubmission Submission)`.
- `IAgentRunControlPlane.ReplayBatchAsync` returns `ValueTask<AgentRunReplayBatchResult>`.
- `AgentRunQuery.MaxLimit = 1000`. `Validate()` rejects `Limit > MaxLimit`; this bounds both listing and replay.

**Semantics:**
1. **Idempotent replay.** `ReplayAsync` and `ReplayBatchAsync` submit `AgentRunReplay.CreateRequest(source)`. Replaying the same source again returns the existing replay with `WasDeduplicated = true`. All backends check idempotency before admission (verified: in-memory `SubmitAsync` checks the key before the outstanding limit, SQLite looks up the key first, and PostgreSQL skips the admission count when the key exists), so a re-replay never yields `429`. To retry a replay that itself failed, replay the replay run.
2. **Status before limit.** The batch scans the filter with keyset pages and skips non-replayable runs until `Limit` runs are replayed or the filter is exhausted. A non-replayable `Status` filter returns immediately without I/O. Each call scans at most `5 × MaxLimit` rows.
3. **Resumable.** `NextPage` is `null` when the filter is exhausted. Otherwise it is the same filter positioned (`CreatedBefore`/`CreatedBeforeRunId`) after the last examined run, so repeated calls make progress instead of revisiting the first page.
4. **Partial failure.** On `AgentRunAdmissionRejectedException` the batch stops and returns what it replayed, the rejection message, and a `NextPage` that *includes* the rejected run.
5. **No N+1.** Replays are submitted straight from the listed records. Terminal statuses never transition, so the listing is authoritative. `TenantScopedRunBackend.ReplayAsync` also drops its second read: it reads once (tenant-checked) and submits through itself.

**HTTP:** `POST /runs/replay-batch` returns `202` with the result, or `429` with the same result body when stopped by admission.

### 6.2 R6 — Template pins a version that lacks the APIs it uses

**Verified:** the template references `MyAgents.* 1.6.0`. 1.6.0 is published, and this branch adds public APIs the `--aspire` output calls (`MapMyAgentsControlPlane`, `MyAgentsControlPlaneEndpointOptions`). `Directory.Build.props` still declares `<Version>1.6.0</Version>`.

**Fix:**
- Bump the repository version to `1.7.0` (`Version`, `FileVersion`, `InformationalVersion`), because new public API means a semver minor.
- Set the template's `MyAgents.*` references to `1.7.0`.
- A test asserts that every `MyAgents.*` template reference equals `Directory.Build.props` `Version`, and that every other template package version equals its `Directory.Packages.props` pin. The template can no longer drift from what is packed alongside it.

### 6.3 R7 — PostgreSQL cursor precision is unverified

**Verified:** `PostgreSQL timestamptz` stores microseconds, while .NET `DateTimeOffset` carries 100 ns ticks. §5.4 argued that the cursor and the stored value pass through the same Npgsql conversion, but the Testcontainers test used whole-second timestamps.

**Fix:** a Docker test seeds runs whose `CreatedAt` values differ *below* one microsecond (and some that tie exactly). It pages with `Limit = 1` and `Limit = 2` and asserts each run is returned exactly once.

**Result (verified by the test, red before the fix):** paging was already lossless, but it exposed a real mismatch. The record JSON kept 100 ns ticks while `created_at` held microseconds, so the returned `CreatedAt` values were not in the order the database paged by (for example `…0026` listed before `…0025`). `PostgresAgentRunBackend.SubmitAsync` now truncates `CreatedAt` to microseconds, so the record and the column are identical. The test also asserts descending `CreatedAt` order and microsecond precision.

### 6.4 R8 — The ASP.NET Core dependency leaks to non-web hosts

**Verified:** `MyAgents.Aspire.csproj` declares `<FrameworkReference Include="Microsoft.AspNetCore.App" />` solely for `MapMyAgentsControlPlane`. Every consumer of `AddMyAgentsAspire`, including worker-only services, therefore requires the ASP.NET Core shared framework.

**Fix:** move the endpoints to a new package, **`MyAgents.AspNetCore`** (namespace `MyAgents.AspNetCore`):
- It contains `MyAgentsControlPlaneEndpointRouteBuilderExtensions.MapMyAgentsControlPlane` and `MyAgentsControlPlaneEndpointOptions`.
- It depends only on `MyAgents.Core` plus the ASP.NET Core framework reference.
- `MyAgents.Aspire` drops the framework reference.
- The `--aspire` template variant and the AspireAgents sample reference both packages.

### 6.5 R9 — Test-suite hygiene

- **Validation test.** `MyAgentsAspireOptions_Validate_rejects_invalid_backend_limits_eagerly` validated a newly created options object inside the configure callback, so it passed regardless of `AddMyAgentsAspire`. Root cause (verified): `MyAgentsAspireOptions.Backend` was get-only and `AgentRunBackendOptions` members are init-only, so backend limits could not be configured through `AddMyAgentsAspire` at all. The documented `options.Backend.MaxLeasedRunsPerScope = 4` did not compile. `Backend` is now settable (null rejected), and the docs use `options.Backend = new() { ... }`. The test now assigns `MaxOutstandingRunsPerScope = 0` and asserts `AddMyAgentsAspire` throws, and a second test asserts that the assigned options are applied.
- **Double validation.** `AddMyAgentsAspire` called `options.Backend.Validate()` twice; `MyAgentsAspireOptions.Validate()` already covers it.
- **In-memory endpoint tests.** The endpoint tests bound real Kestrel sockets. They now use the in-memory `TestServer` (`Microsoft.AspNetCore.TestHost` 10.0.15, matching the net10.0 shared framework).
- **Template tests.** The template build tests ran sequentially and restored the whole project graph. Variants are now generated once, sequentially, in `OneTimeSetUp` (the template hive is not safe for concurrent writers), and the SDK builds run in parallel with `-p:RestoreRecursive=false` so no repository `obj/` folder is touched concurrently. Measured on the development machine (24 logical cores): the template fixtures went from 56 s to 22 s. A planted compile error in `Program.Worker.cs` still fails exactly the 5 worker variants.
- **Snapshot tool.** `eng/PublicApiSnapshotTool` loaded target dependencies into `AssemblyLoadContext.Default`, which already held a different `System.Diagnostics.DiagnosticSource`, and crashed with `FileLoadException` (verified). It now loads into an isolated, collectible `AssemblyLoadContext` that prefers the target directory and then probes the installed shared frameworks, which is needed for `MyAgents.AspNetCore`. A test runs the built tool against `MyAgents.Core`, `MyAgents.Aspire`, and `MyAgents.AspNetCore` and compares its output with the approved baselines. `MyAgents.Runtime.Workers.Postgres` and `MyAgents.AspNetCore` now have API baselines.

### 6.6 R10 — Listing performance

**Verified:**
- There is no index serving `WHERE scope_key = ? ORDER BY created DESC, run_id DESC`. The existing indexes are `ix_agent_runs_claimable (status, next_attempt_at, lease_expires_at, created_at)` in PostgreSQL, and `ix_agent_runs_queue`, `ix_agent_runs_batch`, and others in SQLite.
- Both backends express optional filters as `($p IS NULL OR col = $p)`. SQLite never folds bound parameters, so the form defeats index use and forces a full sort per page.

**Fix:**
- Add `ix_agent_runs_scope_created` on `(scope_key, created, run_id)` and, for unscoped administrative listings, `ix_agent_runs_created` on `(created, run_id)` in both schemas (`CREATE INDEX IF NOT EXISTS`, safe on existing databases). Both engines scan these indexes backward for the descending order. The cost is two more index entries per inserted run.
- Compose the `ListRunsAsync` WHERE clause from only the supplied filters, using bound parameters and static SQL fragments only.
- Express the keyset cursor as a row-value comparison: `(created, run_id) < (?, ?)`.
- Tests cover seven query shapes (scope; scope with status; timestamp cursor; keyset cursor; all filters; unscoped; unscoped keyset) through internal `ConfigureListRunsCommand` builders (`InternalsVisibleTo MyAgents.Community.Tests`):
  - SQLite: `EXPLAIN QUERY PLAN` uses one of the two indexes, seeks when scoped, and has no `TEMP B-TREE`.
  - PostgreSQL (Docker): `EXPLAIN` with `enable_seqscan = off` and `enable_sort = off` shows an `Index Scan Backward` on one of the two indexes, with no `Sort` and no `Seq Scan`.
- Before the fix, all seven SQLite shapes failed, and PostgreSQL planned `Sort → Seq Scan` for the scoped query.

### 6.7 R11 — In-memory claim is quadratic

**Verified:** `InMemoryAgentRunBackend.ClaimAsync` evaluates `IsBelowEffectiveMaxLeasedRuns` per queued candidate, and each evaluation counts every run in `_runs` (O(queued × total) under the lock).

**Fix:** compute leased counts per scope once per claim (O(total)). The unused `IsBelowMaxLeasedRunsPerScope` helper is removed.

### 6.8 R12 — PostgreSQL idempotency keys are global, not per scope

**Verified:** `ix_agent_runs_idempotency` was `UNIQUE (idempotency_key)`. `SubmitAsync` deduplicated with `ON CONFLICT (idempotency_key)` and looked up `WHERE idempotency_key = $1`, without the scope. `AgentRunRequest.IdempotencyKey` documents deduplication *within* `ScopeKey`. SQLite (`ux_agent_runs_idempotency` on `(ifnull(scope_key,''), idempotency_key)`) and the in-memory backend (`scope key`) honour that. Reproduced against live PostgreSQL 16: after tenant A submitted key `K`, tenant B and an unscoped caller submitting `K` both got A's run ID back with `WasDeduplicated = true`, so their work was silently dropped. Replay keys (`replay:{runId}`) are globally unique, so replay was not affected.

**Fix:**
- New unique index `ux_agent_runs_scope_idempotency` on `((COALESCE(scope_key, '')), idempotency_key) WHERE idempotency_key IS NOT NULL`. A null scope is its own scope, which matches SQLite.
- `INSERT … ON CONFLICT` targets that index, and both lookups (`PostgresAgentRunBackend.FindByIdempotencyKeySql`) filter on the same expression, so they are index probes.
- `EnsureSchemaAsync` creates the new index, then runs `DROP INDEX IF EXISTS ix_agent_runs_idempotency`. Any data valid under the global index is valid under the per-scope one, so the upgrade cannot fail on existing rows, and it is idempotent.

**Rolling upgrades:** once the old index is dropped, a pre-1.7.0 node's `ON CONFLICT (idempotency_key)` has no matching unique index. PostgreSQL then rejects that node's submissions with an idempotency key. Upgrade all nodes that submit runs together, or drain old nodes before the first 1.7.0 node starts.

**Tests:** `IdempotencyScopeTests` runs the same scoped-idempotency contract against InMemory, SQLite and PostgreSQL, with and without an outstanding-run limit (which takes a separate pre-check path). The PostgreSQL test also:
- builds a 1.6.0-shaped database with a row, upgrades it, and checks the old index is gone and the legacy row still deduplicates in its own scope only;
- races 16 concurrent submissions across two scopes and expects exactly one run per scope;
- checks with `EXPLAIN` that the lookup uses `ux_agent_runs_scope_idempotency` and does not scan.

### 6.9 R13 — `MyAgents.Core` depends on SQLite

**Verified:** `MyAgents.Core.csproj` referenced `Microsoft.Data.Sqlite`, used only by `Workflows/SqliteCheckpointer.cs`. Every package depending on Core, including the new `MyAgents.AspNetCore`, therefore pulled in SQLite and its native `SQLitePCLRaw` bundle. That breaks the AGENTS.md rule that Core stays provider-neutral. Removing it also showed that `MyAgents.Memory` (`SqliteMemoryStore`) used SQLite only transitively through Core.

**Fix:**
- `SqliteCheckpointer` moves to a new `MyAgents.Workflows.Sqlite` package, namespace `MyAgents.Workflows.Sqlite`. Its table schema is unchanged.
- Core drops the `Microsoft.Data.Sqlite` reference.
- `MyAgents.Memory` references `Microsoft.Data.Sqlite` explicitly, so its dependencies are unchanged for consumers.

**Compatibility:** this is a breaking change for anyone who used `SqliteCheckpointer` from `MyAgents.Core` 1.6.0 or earlier: add the package and `using MyAgents.Workflows.Sqlite;`. A type forward is not possible, because Core cannot reference a package that depends on it.

**Tests:** `RepositoryHygieneTests.Core_package_does_not_depend_on_Sqlite` checks the Core project file and the compiled assembly's references. `Sqlite_workflow_checkpointer_ships_from_its_own_package` checks the new assembly depends only on `MyAgents.Core`. API baselines cover both packages. The existing checkpointer round-trip and WAL tests run against the moved type.

### 6.10 R14 — PostgreSQL silently deduplicates a reused key with a different request

**Verified:** SQLite and the in-memory backend threw `InvalidOperationException` when a key in a scope was reused for a request with a different `HandlerId`, `InputJson`, `ScopeKey`, `BatchId` or `CaseId`. Each had its own private copy of that comparison. PostgreSQL returned the existing run. Reproduced against PostgreSQL 16: the conflicting submission returned no exception. Over HTTP, the SQLite/InMemory exception was not mapped, so it surfaced as a 500. The `IAgentRunBackend.SubmitAsync` docs did not state the rule.

**Decision:** reject on every backend, using the existing five-field rule, and return **409 Conflict** over HTTP.

**Fix:**
- `AgentRunIdempotency.IsSameRequest` (Core) is the single definition of the rule. `HandlerId`, `InputJson`, `ScopeKey`, `BatchId` and `CaseId` are compared ordinally; `InputJson` as exact text. `Deadline` and `MaxAttempts` are scheduling settings and are not compared. `AgentRunIdempotency.Deduplicate` returns the deduplicated submission or throws.
- `AgentRunIdempotencyConflictException` (`ScopeKey`, `IdempotencyKey`, `ExistingRunId`) derives from `InvalidOperationException`, so existing `catch (InvalidOperationException)` handlers keep working.
- PostgreSQL's duplicate lookup now returns the stored record and applies the rule, on both the admission pre-check and the `ON CONFLICT` path (a concurrent submit). Submissions without a reused key do no extra work.
- `MapMyAgentsControlPlane` maps the exception to a 409 problem response.
- Replay is unaffected: a replay copies the source request, so repeating it always matches.

**Tests:** `IdempotencyScopeTests` covers the rule's nine cases, the exception's shape, and conflicts on InMemory, SQLite and PostgreSQL with and without an outstanding-run limit. `Submit_returns_409_when_an_idempotency_key_is_reused_for_a_different_request` covers HTTP. Two existing tests now assert the specific exception type.

### 6.11 R15 — `MyAgents.Memory` depends on SQLite

**Verified:** after R13, `MyAgents.Memory` was the remaining package that shipped SQLite. Its only SQLite code is `SqliteMemoryStore` and `MemoryServiceExtensions.AddSqliteMemoryStore`. Every Memory user received `Microsoft.Data.Sqlite` and the native `SQLitePCLRaw` bundle. `MyAgents.Memory.Postgres` already set the precedent of a separate package per store.

**Fix:** `SqliteMemoryStore` and `AddSqliteMemoryStore` (now on `SqliteMemoryServiceCollectionExtensions`) move to a new `MyAgents.Memory.Sqlite` package, namespace `MyAgents.Memory.Sqlite`. The schema is unchanged. `MyAgents.Memory` drops `Microsoft.Data.Sqlite`.

**Tests:** `RepositoryHygieneTests.Memory_package_does_not_depend_on_Sqlite` and `Sqlite_memory_store_ships_from_its_own_package`, the API baseline for the new package, and the existing durable-store RAG test against the moved type.

### 6.12 Compatibility with 1.6.0

Checked with the .NET SDK package validation (`EnablePackageValidation`, baseline = the published 1.6.0 `.nupkg` of each package). The only API breaks are R13 and R15:

- `MyAgents.Core`: CP0001, `SqliteCheckpointer` removed.
- `MyAgents.Memory`: CP0001, `SqliteMemoryStore` removed; CP0002, `MemoryServiceExtensions.AddSqliteMemoryStore` removed.

`Aspire`, `Runtime.Workers`, `Runtime.Workers.Sqlite`, `Runtime.Workers.Postgres`, `Testing`, `Runtime.Chat`, `Agents`, `Mcp` and `Memory.Postgres` report no breaks; the control-plane work is additive. Behaviour changes the tool cannot see: R12 (per-scope keys, plus the rolling-upgrade constraint) and R14 (PostgreSQL now throws on a conflicting reuse).

The README promises semantic versioning and backward compatibility since GA. Shipping R13/R15 as 1.7.0 breaks that promise; the version decision is open.
