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
- Add `MapMyAgentsControlPlane(this IEndpointRouteBuilder endpoints, string prefix = "/myagents")` in `MyAgents.Aspire` (with `FrameworkReference` to `Microsoft.AspNetCore.App`).
- Add a runnable `community/samples/AspireAgents` sample wired with `AddMyAgentsAspire` + `MapMyAgentsControlPlane` + `/health` + `README.md`.
- Upgrade `MyAgents.Templates` (`dotnet new myagents-agent`) with `--backend` (`inmemory|sqlite|postgres`), `--aspire`, and `--with-schedules` options.
- Add fail-fast `MyAgentsAspireOptions.Validate()` called eagerly in `AddMyAgentsAspire(...)`.
- Update `docs-src/docs/getting-started/quickstart.md` with the 3-minute onboarding guide.

### Non-Goals
- Authentication/authorization middleware (hosts compose standard ASP.NET Core `.RequireAuthorization()` on the returned `RouteGroupBuilder`).

## 3. Proposed Contracts

### 3.1 `MyAgentsAspireEndpointRouteBuilderExtensions` (`MyAgents.Aspire`)
- `public static RouteGroupBuilder MapMyAgentsControlPlane(this IEndpointRouteBuilder endpoints, string prefix = "/myagents")`
  - `POST {prefix}/runs` — submits `AgentRunRequest`, returns `202 Accepted` with `AgentRunSubmission` (or `429 Too Many Requests` on `AgentRunAdmissionRejectedException`).
  - `GET {prefix}/runs/{runId}` — returns `200 OK` with `AgentRunRecord` or `404 Not Found`.
  - `GET {prefix}/runs` — lists runs via `IAgentRunControlPlane.ListRunsAsync` (`scopeKey`, `handlerId`, `status`, `limit`, `createdBefore`).
  - `GET {prefix}/runs/depths` — returns `IAgentRunControlPlane.GetQueueDepthsAsync(scopeKey)`.
  - `POST {prefix}/runs/{runId}/replay` — calls `IAgentRunControlPlane.ReplayAsync(runId)`, returns `202 Accepted` or `404 Not Found`.
  - `POST {prefix}/runs/{runId}/cancel` — calls `IAgentRunBackend.CancelAsync(runId)`, returns `200 OK` or `404 Not Found`.
  - `POST {prefix}/runs/{runId}/resume` — calls `IAgentRunBackend.ResumeAsync(runId, resumeInputJson)`, returns `200 OK` or `404 Not Found`.

### 3.2 Fail-Fast Validation (`MyAgents.Aspire`)
- `MyAgentsAspireOptions.Validate()` validates `Backend.Validate()` and `DistributedRateLimitRequestsPerMinute >= 1` when `EnableDistributedRateLimiting` is true, and is called eagerly inside `AddMyAgentsAspire(...)`.

## 4. Deterministic Test Plan
1. `MyAgentsAspireOptions.Validate()` rejects invalid `DistributedRateLimitRequestsPerMinute` and invalid `Backend` limits eagerly in `AddMyAgentsAspire`.
2. `MapMyAgentsControlPlane` integration test using `TestServer` / `WebApplication` + `InMemoryAgentRunBackend`: verifies `POST /runs`, `GET /runs/{id}`, `GET /runs`, `GET /runs/depths`, `POST /runs/{id}/cancel`, `POST /runs/{id}/replay`, and `429` on `AgentRunAdmissionRejectedException`.
3. `MyAgents.Templates` builds cleanly and `AspireAgents` sample builds cleanly in `MyAgents.Community.slnx` with 0 warnings.
