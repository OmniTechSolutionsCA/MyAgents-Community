<p align="center">
  <img src="assets/myagents-mark.svg" alt="MyAgents logo" width="140">
</p>

# MyAgents Community

**The Agent Execution Runtime for .NET 10 and .NET 11.**

[![Community validation](https://github.com/OmniTechSolutionsCA/MyAgents-Community/actions/workflows/community-validation.yml/badge.svg?branch=main)](https://github.com/OmniTechSolutionsCA/MyAgents-Community/actions/workflows/community-validation.yml)
[![PR checks](https://img.shields.io/badge/PR%20checks-view-24292f?logo=github)](https://github.com/OmniTechSolutionsCA/MyAgents-Community/pulls)
[![.NET 10 and .NET 11](https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4?logo=dotnet&logoColor=white)](#getting-started)
[![MIT License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![Release: 2.4.2](https://img.shields.io/badge/release-2.4.2-brightgreen)](https://github.com/OmniTechSolutionsCA/MyAgents-Community/releases)
[![NuGet](https://img.shields.io/nuget/v/MyAgents.Core?label=NuGet&logo=nuget)](https://www.nuget.org/packages/MyAgents.Core/)
[![Status: General Availability](https://img.shields.io/badge/status-GA%202.4.2-brightgreen)](#project-status)

**Explore:** [Documentation Site](https://omnitechsolutionsca.github.io/MyAgents-Community/) · [Quick start](#getting-started) · [Capabilities](#capabilities) ·
[Architecture](#architecture) · [Packages](#packages) · [Examples & Samples](#examples) ·
[Upgrading from 1.x](#upgrading-from-1x) · [Quality gates](#quality-gates) · [Live model evidence](#live-model-evidence) ·
[Support & versioning](docs-src/docs/releases/support-and-versioning.md) · [Performance](docs-src/docs/performance/load-and-soak.md) ·
[Contributing](CONTRIBUTING.md) · [Security](SECURITY.md)

MyAgents Community is a modular, NativeAOT-ready, and provider-neutral **agent
execution runtime** for .NET 10 and .NET 11. Models are swappable plugins via `Microsoft.Extensions.AI`'s
`IChatClient`, while MyAgents owns durable worker execution, mid-turn crash recovery, UTC scheduling,
fail-closed tenant isolation, execution budgets, OpenTelemetry control-plane metrics, compile-time
`[AgentTool]` generation, and deterministic model-free testing.

**2.0 is about one lifecycle, on every backend.** In-memory, SQLite and PostgreSQL run backends now
pass the same conformance suite: the same admission and leased limits per scope and tenant, the same
deadline, retry and cancellation rules, and fencing so a worker whose lease expired cannot overwrite a
result. Tool calls are journalled, so a call that completed before an interruption is not run again and an interrupted
one is retried with the same operation id — delivery is still at-least-once, so handlers that write outside the tool path
must be idempotent ([delivery guarantee](SUPPORT.md#delivery-guarantee)). Databases are stamped with
a schema version, upgrade in place from 1.6.0, and refuse a version the build cannot read
([how upgrades work](docs-src/docs/releases/2.0-migration.md)).

### Scaffold in one command

```powershell
dotnet new install MyAgents.Templates
dotnet new myagents-agent -n MyFirstAgent
cd MyFirstAgent; dotnet run
```

`--backend inmemory|sqlite|postgres`, `--aspire`, and `--with-schedules` generate real wiring
(a runnable host, persistence, health checks) rather than commented-out placeholders. The
[quick start](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/getting-started/quickstart.html)
walks through each option.

### Quick Example (C#)

```csharp
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Runtime.Chat;

// 1. Configure services with your IChatClient and MyAgents runtime
var services = new ServiceCollection();
services.AddSingleton<IChatClient>(chatClient); // Ollama, OpenAI, Azure, etc.
services.AddMyAgentsChatRuntime();

await using var provider = services.BuildServiceProvider();
var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

// 2. Define an agent with reusable tool and prompt features
var tools = new ToolsFeature()
    .AddFunction(() => DateTimeOffset.UtcNow.ToString("O"),
        name: "get_time",
        description: "Returns the current UTC timestamp in ISO-8601 format.");

var definition = new AgentDefinition("assistant", [tools]);

// 3. Create a session and run turns
await using var session = sessionFactory.CreateSession("session-1", definition);
var turn = await session.InvokeAsync([AgentMessage.FromText("user", "What time is it in UTC?")]);

foreach (var message in turn.Output)
{
    Console.WriteLine(message.Content);
}
```

## Capabilities

- **Bring your own model provider.** Integrate any provider implementing
  Microsoft.Extensions.AI's [`IChatClient`](https://learn.microsoft.com/en-us/dotnet/core/extensions/artificial-intelligence)
  (Ollama, OpenAI, Azure OpenAI, Anthropic, Gemini, local models).
- **Compile-time NativeAOT tools (`MyAgents.Generators`).** Annotate methods with `[AgentTool]`;
  the Roslyn incremental source generator generates compile-time JSON schemas, zero-reflection
  argument binders, and NativeAOT-safe serialization.
- **Durable agent execution & multi-node scale (`MyAgents.Runtime.Workers`).** Generic Host worker for leased agent runs,
  at-least-once execution, multi-agent fan-out/fan-in (`AgentBatchCoordinator`), async HITL suspend/resume (`ChatAgentRunHandler`),
  and transactional SQLite (`MyAgents.Runtime.Workers.Sqlite`) or PostgreSQL (`MyAgents.Runtime.Workers.Postgres` with `SKIP LOCKED` & `LISTEN/NOTIFY`) persistence.
- **Hybrid RAG & memory retrieval (`MyAgents.Memory`, `MyAgents.Memory.Postgres`).** Dense SIMD vector search (`TensorPrimitives.Dot`)
  combined with sparse BM25 lexical ranking via Reciprocal Rank Fusion (RRF), zero-dependency document
  readers (HTML-to-Markdown, Markdown front-matter, JSON, Text), and persistent SQLite, VectorData, or PostgreSQL (`pgvector` + `tsvector`) stores.
- **Safe tool governance, rate limiting & telemetry.** Pluggable `IToolApprovalPolicy` (including `ApproveWithEdits` and persistent session grants), `IModelRateLimiter` (`TokenBucketModelRateLimiter` & `PostgresModelRateLimiter`), streaming guardrails,
  circuit breakers, and end-to-end OpenTelemetry distributed tracing across all turns and tool calls.
- **Production-grade tool loop.** `ToolErrorMode.ReturnToModel` feeds tool failures back to the model instead of aborting the turn, unknown tool names return a corrective payload listing the available tools, `MaxConsecutiveToolErrors` bounds the retry loop, `ToolRetryPolicy` adds framework-level timeouts and exponential backoff for every tool, `ToolLoopPolicy` bounds repeated calls to a single tool (`Continue` / `Error` / `End`), `AgentToolChoice` controls auto/none/required/specific tool selection, `IContentTool` preserves multi-modal tool results, and `ResilientTool` adds opt-in per-tool timeouts and retries.
- **Multi-tenant control plane (`MyAgents.Core` + `MyAgents.AspNetCore`).** `IAgentRunControlPlane` lists runs,
  reports per-scope queue depths, and replays terminal failures; `MapMyAgentsControlPlane` exposes it as tenant-isolated
  Minimal API endpoints that fail closed (403) when no tenant is resolved. Keyset pagination is lossless across runs
  created in the same instant, and per-tenant quotas and default execution budgets are resolved from
  `IAgentTenantQuotaProvider`.
- **One lifecycle on every backend, proven by a conformance suite.** The same 22-test specification runs against
  InMemory, SQLite and PostgreSQL — submit, claim filters, per-scope and per-tenant limits, deadlines, retry and attempt
  limits, waiting/resume, cancellation, queue depths, batches and replay — plus concurrency tests only a multi-node
  backend can exercise. Claiming is exactly-once through fencing; delivery is at-least-once, so tool calls with
  external effects need idempotency keys.
- **Upgrades that refuse to guess.** Every store stamps `myagents_schema` with one row per component, upgrades a 1.6.0
  database in place (verified against the published 1.6.0 packages by `eng/release/rehearse-upgrade.ps1`), and refuses
  to start on a database stamped by a newer build instead of corrupting it.
- **One-call host wiring (`MyAgents.Aspire`).** PostgreSQL runs, UTC scheduling, worker hosting, health checks and
  OpenTelemetry in `builder.AddMyAgentsAspire(...)`, with no ASP.NET Core dependency.
- **Deterministic testing (`MyAgents.Testing`).** Exercise turn loops, approvals, and workflows
  without connecting to a live model or remote service.

## Architecture

```mermaid
flowchart LR
    App[Application] --> Factory[IAgentSessionFactory]
    Factory --> Session[Agent session]
    Definition[AgentDefinition and features] --> Assembly[Agent assembly: prompts, tools, capabilities]
    Assembly --> Session
    Session --> Runtime[MyAgents.Runtime.Chat]
    Runtime <--> Client[Microsoft.Extensions.AI IChatClient]
    Client --> Provider[Provider and model]
    Runtime --> Policy[IToolApprovalPolicy]
    Policy --> Tools[Registered ITool implementations]
    Runtime --> Observers[Tool observers]
    Integrations[Memory and MCP integrations] -. optional features .-> Definition
```

An application creates a session from an agent definition. Its features
contribute prompts, capabilities, and tools; the chat runtime connects the
session to your provider and applies the configured tool policy.

Durable execution is the same turn, moved behind a queue so it survives a process:

```mermaid
flowchart LR
    Submit[Submit: scope, handler, idempotency key] --> Store[(Run backend: InMemory, SQLite, PostgreSQL)]
    Store --> Claim[Worker claims under a lease + fencing token]
    Claim --> Turn[Chat or workflow handler executes]
    Turn -->|completed| Store
    Turn -->|needs input| Waiting[WaitingForInput]
    Waiting -->|Resume| Store
    Turn -->|lease expired| Store
    Store -.->|queue depths, list, replay| Plane[IAgentRunControlPlane]
```

## Packages

| Package | Purpose |
| --- | --- |
| [MyAgents.Core](MyAgents.Core/README.md) | Agent, session, runtime, tool, approval, and result contracts. |
| [MyAgents.Agents](MyAgents.Agents/README.md) | Reusable features for prompts, tools, model selection, and observations. |
| [MyAgents.Runtime.Chat](MyAgents.Runtime.Chat/README.md) | In-process chat and tool execution over any `IChatClient` provider. |
| [MyAgents.Runtime.Workers](MyAgents.Runtime.Workers/README.md) | Optional Generic Host worker for durable agent runs, fan-out/fan-in, and workflow/chat handlers. |
| [MyAgents.Runtime.Workers.Sqlite](MyAgents.Runtime.Workers.Sqlite/README.md) | Single-machine SQLite persistence adapter for durable agent runs and session approvals. |
| [MyAgents.Workflows.Sqlite](MyAgents.Workflows.Sqlite/README.md) | SQLite `SqliteCheckpointer` for checkpointed workflows (kept out of Core so Core stays provider-neutral). |
| [MyAgents.Runtime.Workers.Postgres](MyAgents.Runtime.Workers.Postgres/README.md) | Multi-node PostgreSQL persistence (`SKIP LOCKED`, `LISTEN/NOTIFY`), session approvals, and distributed RPM rate limiting. |
| [MyAgents.Memory](MyAgents.Memory/README.md) | Memory abstractions, hybrid dense vector + BM25 retrieval, document ingestion, and VectorData persistence. |
| [MyAgents.Memory.Sqlite](MyAgents.Memory.Sqlite/README.md) | Durable SQLite `SqliteMemoryStore` (`AddSqliteMemoryStore`). |
| [MyAgents.Memory.Postgres](MyAgents.Memory.Postgres/README.md) | Shared multi-node PostgreSQL (`pgvector` + `tsvector`) vector and lexical memory store. |
| [MyAgents.AspNetCore](MyAgents.AspNetCore/README.md) | Tenant-isolated Minimal API control plane (`MapMyAgentsControlPlane`); depends only on Core. |
| [MyAgents.Aspire](MyAgents.Aspire/README.md) | One-call Aspire/Generic Host wiring for PostgreSQL runs, scheduling, workers, health checks and OpenTelemetry. |
| [MyAgents.Mcp](MyAgents.Mcp/README.md) | Model Context Protocol client adapters (tools, prompts, resources, hot reload) and server exposure for an agent's own tools. |
| [MyAgents.Testing](MyAgents.Testing/README.md) | Deterministic test doubles for agents and runtimes. |
| [MyAgents.Generators](MyAgents.Generators/README.md) | Source generator for `[AgentTool]`: compile-time `ITool` wrappers with JSON schemas and NativeAOT-safe binding. Installed automatically with any package reference. |
| [MyAgents.Templates](MyAgents.Templates/README.md) | `dotnet new myagents-agent` templates for console, hosted and Aspire applications (`--backend`, `--aspire`, `--with-schedules`). |

Bring your own provider-specific `IChatClient`. The Community packages do not
include a model provider, hosted service, or vendor credentials.

All packages are published on
[NuGet.org](https://www.nuget.org/profiles/OmniTechSolutionsCA) with symbols
(`snupkg`), Source Link, and deterministic builds.

## Getting started

### Install from NuGet

The fastest way to try MyAgents is to add the packages to an existing .NET 10 or .NET 11
project:

```powershell
dotnet add package MyAgents.Core
dotnet add package MyAgents.Agents
dotnet add package MyAgents.Runtime.Chat
# Optional:
dotnet add package MyAgents.Runtime.Workers
dotnet add package MyAgents.Runtime.Workers.Sqlite
dotnet add package MyAgents.Runtime.Workers.Postgres
dotnet add package MyAgents.Memory
dotnet add package MyAgents.Mcp
dotnet add package MyAgents.Testing
# Hosting and control plane:
dotnet add package MyAgents.Aspire
dotnet add package MyAgents.AspNetCore
```

Prefer to start from a working app? `dotnet new install MyAgents.Templates` then
`dotnet new myagents-agent -n MyFirstAgent --backend sqlite`.

`MyAgents.Generators` is a source-generator/analyzer package — add it when you
use `[AgentTool]`:

```powershell
dotnet add package MyAgents.Generators
```

### Requirements

- .NET 10 SDK or .NET 11 SDK

### Build and test from source

Clone the repository, then run these commands from its root:

```powershell
git clone https://github.com/OmniTechSolutionsCA/MyAgents-Community.git
cd MyAgents-Community
dotnet restore MyAgents.Community.slnx
dotnet build MyAgents.Community.slnx --no-restore -c Release
dotnet test MyAgents.Community.slnx --no-build -c Release
```

Docker is required for the PostgreSQL tests (Testcontainers). The load/soak suite and the coverage
gate are separate commands, documented in [CONTRIBUTING.md](CONTRIBUTING.md#local-validation).

### Run a chat turn

The [ChatWithTools sample](community/samples/ChatWithTools/README.md) connects
to Ollama or an OpenAI-compatible provider and registers a read-only UTC clock
tool. To use Ollama, start it, pull a tool-capable model, and run the sample
from the repository root:

```sh
ollama pull llama3.2
dotnet run --project community/samples/ChatWithTools/ChatWithTools.csproj
```

The sample prints the tool call and model response. Its README covers model
storage, provider configuration, and troubleshooting.

### Tool approval

Tool calls pass through MyAgents' approval and observation pipeline. If no
approval policy is registered, calls are allowed by default. Register an
explicit policy before enabling tools that can change data or perform other
sensitive actions.

## Examples & Samples

The repository includes runnable console samples demonstrating core capabilities:

- **[ChatWithTools](community/samples/ChatWithTools/README.md)**: Connects to Ollama or OpenAI-compatible
  endpoints, registers an in-process tool, and executes model-driven tool loops.
- **[NativeAotTools](community/samples/NativeAotTools/README.md)**: Demonstrates compile-time `[AgentTool]`
  generation and NativeAOT compilation (`dotnet publish -c Release`) with zero reflection.
- **[DurableAgentRuns](community/samples/DurableAgentRuns/README.md)**: Demonstrates restart recovery,
  leased execution, and state persistence using the SQLite worker adapter.
- **[SelfHostedPostgres](community/samples/SelfHostedPostgres/README.md)**: A self-hosted, multi-node runtime on
  `pgvector/pgvector:pg17` with the PostgreSQL backend, leases, control plane and OpenTelemetry.
- **[AspireAgents](community/samples/AspireAgents/README.md)**: ASP.NET Core + Aspire host wired with
  `AddMyAgentsAspire` and `MapMyAgentsControlPlane`.
- **[Community Tests](community/tests/MyAgents.Community.Tests/)**: 700+ deterministic tests (turns, approvals,
  circuit breakers, hybrid retrieval) plus a backend conformance suite across InMemory, SQLite and PostgreSQL, and a
  separate load/soak suite under `community/tests/MyAgents.Community.LoadTests`.

## Real-world deployment example

Omni Technology Solutions uses a MyAgents assistant internally in Slack. The sequence
below illustrates how the self-hosted MyAgents runtime container powers conversational turns
and tool calls behind an edge ingress worker:

```mermaid
sequenceDiagram
    actor User as Slack user
    participant Slack
    participant Worker as Cloudflare Worker
    participant Runtime as MyAgents runtime container
    participant Model as AI model provider

    User->>Slack: Mention the assistant
    Slack->>Worker: Deliver event
    Worker->>Runtime: Forward eligible request
    Runtime->>Model: Request a response
    Model-->>Runtime: Return model response
    Runtime-->>Worker: Return assistant response
    Worker->>Slack: Post response
    Slack-->>User: Show response
```

This represents Omni's active internal deployment. Its Slack integration and containerized runtime
are maintained separately from the open-source Community packages in this repository.

## Community scope

This edition provides the core contracts, feature composition, in-process chat and tool runtime, durable-run workers
with InMemory, SQLite and PostgreSQL backends, the multi-tenant control plane and its HTTP endpoints, one-call Aspire
wiring, memory and MCP integrations, templates, and test helpers. Proprietary modules, private integrations and Omni's
internal Slack deployment live in the private `MyAgents` repository and are not part of this distribution.

## Quality gates

Every release is gated by measurement, not by a checklist:

| Gate | Where it is enforced |
| --- | --- |
| 700+ deterministic tests, plus a 22-test conformance suite on three backends | `community-validation.yml` on Windows, Linux and macOS (Docker on Linux) |
| Coverage floors — 75 % `Core`, 78 % `Runtime.Workers`, 88 % `Runtime.Workers.Postgres`, aggregate 79 % | `eng/coverage/check-coverage.py` in validation and before publishing; [published numbers](docs-src/docs/performance/coverage-gate.md) |
| Load and soak — 10 000 runs across 50 scopes, queue-depth and tail-ratio checks, five-minute soak | `.github/workflows/load.yml`, weekly and on every tag; [published baselines](docs-src/docs/performance/load-and-soak.md) |
| Upgrade from a real 1.6.0 database | `eng/release/rehearse-upgrade.ps1` against the published 1.6.0 packages |
| Public API compatible with the previous release | `EnablePackageValidation` on `dotnet pack` |
| Reproducible builds, SPDX SBOM, provenance attestation | `publish-nuget.yml` on the release tag |

Verify a package you downloaded:

```powershell
gh attestation verify MyAgents.Core.2.4.2.nupkg --repo OmniTechSolutionsCA/MyAgents-Community
```

### Live model evidence

The gates above run against deterministic test doubles, so they establish the runtime rather than the provider
integration. One CPU-only workflow complements them with a real model in the loop: `.github/workflows/lfm3-inventory.yml`
starts a pinned LFM3-1.7B Q4_K_M server on a GitHub-hosted Ubuntu runner and runs 14 cases against it — ten inventory
cases (seven model lookups and three application-side clarifications) and four feature cohorts, covering streamed
history recall, schema-constrained output, and tool approval with both edits and rejection.

Each case reports a **runtime** verdict and a **model** verdict, and the suite runs as three repeats whose runtime
verdicts must agree. Every run uploads a JSONL scorecard per repeat, keeping failures and partial runs. The scope is
deliberately narrow: one pinned model, one quantization, one runner configuration, dispatched by hand rather than on
every pull request. It is not a claim of general model compatibility. See
[Local model demo](docs-src/docs/getting-started/local-model-demo.md) for the cases, the scoring rules, and the
capabilities that remain unverified against a live model.

## Upgrading from 1.x

2.0.0 is a major release: read
[Migrating to 2.0](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/2.0-migration.html) first. The
two changes that bite hardest are that **every PostgreSQL node must be upgraded together** (1.6.0 has no schema stamp,
so it cannot detect an upgraded database) and that **streaming turns now enforce execution budgets**. `1.x` receives
security fixes only until 2027-12-10.

## Project status

The current release line is **`2.x`**, published as **2.4.2** and generally available. **`1.x`** (last published 1.6.0)
receives security fixes for twelve months after the 2.0.0 GA and then moves to unsupported. Both follow the support
policy in
[Support & Versioning](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/support-and-versioning.html),
which states the support window, deprecation rules and data-format guarantees.

All packages are published to [NuGet.org](https://www.nuget.org/profiles/OmniTechSolutionsCA) with symbol packages
(`snupkg`), Source Link, and deterministic builds. Breaking changes are listed in the
[2.0 migration guide](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/2.0-migration.html) and
linked from every `**Breaking:**` entry in [CHANGELOG.md](CHANGELOG.md).

### Build and test checks

The Community validation workflow is configured to restore, build, test, and
pack the Community solution for pull requests and `main`. Its badge tracks
`main`; open a pull request's **Checks** tab for that change's results. GitHub
may restrict access to workflow badges in private repositories. For local checks, see
[CONTRIBUTING.md](CONTRIBUTING.md#local-validation).

## Contributing and support

- Read [CONTRIBUTING.md](CONTRIBUTING.md) before proposing changes.
- Use the repository's issue forms for bugs, questions, and feature requests.
- Report suspected vulnerabilities using [SECURITY.md](SECURITY.md), not a
  public issue.
- Review [SUPPORT.md](SUPPORT.md) for current support expectations.
- See [CHANGELOG.md](CHANGELOG.md) for release notes.

## License

MyAgents Community is licensed under the MIT License. See [LICENSE](LICENSE)
and the license file in each package directory.
