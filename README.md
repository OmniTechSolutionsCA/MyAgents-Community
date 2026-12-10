<p align="center">
  <img src="assets/myagents-mark.svg" alt="MyAgents logo" width="140">
</p>

# MyAgents Community

**The Agent Execution Runtime for .NET 10.**

[![Community validation](https://github.com/OmniTechSolutionsCA/MyAgents-Community/actions/workflows/community-validation.yml/badge.svg?branch=main)](https://github.com/OmniTechSolutionsCA/MyAgents-Community/actions/workflows/community-validation.yml)
[![PR checks](https://img.shields.io/badge/PR%20checks-view-24292f?logo=github)](https://github.com/OmniTechSolutionsCA/MyAgents-Community/pulls)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](#getting-started)
[![MIT License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![Release: 2.0.0](https://img.shields.io/badge/release-2.0.0-brightgreen)](https://github.com/OmniTechSolutionsCA/MyAgents-Community/releases)
[![NuGet](https://img.shields.io/nuget/v/MyAgents.Core?label=NuGet&logo=nuget)](https://www.nuget.org/packages/MyAgents.Core/)
[![Status: General Availability](https://img.shields.io/badge/status-GA%202.0.0-brightgreen)](#project-status)

**Explore:** [Documentation Site](https://omnitechsolutionsca.github.io/MyAgents-Community/) · [Quick start](#getting-started) · [Capabilities](#capabilities) ·
[Architecture](#architecture) · [Packages](#packages) · [Examples & Samples](#examples) ·
[Real-world deployment](#real-world-deployment-example) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md)

MyAgents Community is a modular, NativeAOT-ready, and provider-neutral **agent
execution runtime** for .NET 10. Models are swappable plugins via `Microsoft.Extensions.AI`'s
`IChatClient`, while MAC owns durable worker execution, mid-turn crash recovery, UTC scheduling,
fail-closed tenant isolation, execution budgets, OpenTelemetry control-plane metrics, compile-time
`[AgentTool]` generation, and deterministic model-free testing.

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
| [MyAgents.Mcp](MyAgents.Mcp/README.md) | Model Context Protocol client adapters (tools, prompts, resources, hot reload) and server exposure for an agent's own tools. |
| [MyAgents.Testing](MyAgents.Testing/README.md) | Deterministic test doubles for agents and runtimes. |
| [MyAgents.Generators](MyAgents.Generators/README.md) | Source generator for `[AgentTool]`: compile-time `ITool` wrappers with JSON schemas and NativeAOT-safe binding. Installed automatically with any package reference. |

Bring your own provider-specific `IChatClient`. The Community packages do not
include a model provider, hosted service, or vendor credentials.

All packages are published on
[NuGet.org](https://www.nuget.org/profiles/OmniTechSolutionsCA) with symbols
(`snupkg`), Source Link, and deterministic builds.

## Getting started

### Install from NuGet

The fastest way to try MyAgents is to add the packages to an existing .NET 10
project:

```powershell
dotnet add package MyAgents.Core
dotnet add package MyAgents.Agents
dotnet add package MyAgents.Runtime.Chat
# Optional:
dotnet add package MyAgents.Runtime.Workers
dotnet add package MyAgents.Runtime.Workers.Sqlite
dotnet add package MyAgents.Memory
dotnet add package MyAgents.Mcp
dotnet add package MyAgents.Testing
```

`MyAgents.Generators` is a source-generator/analyzer package — add it when you
use `[AgentTool]`:

```powershell
dotnet add package MyAgents.Generators
```

### Requirements

- .NET 10 SDK

### Build and test from source

Clone the repository, then run these commands from its root:

```powershell
git clone https://github.com/OmniTechSolutionsCA/MyAgents-Community.git
cd MyAgents-Community
dotnet restore MyAgents.Community.slnx
dotnet build MyAgents.Community.slnx --no-restore -c Release
dotnet test MyAgents.Community.slnx --no-build -c Release
```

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
- **[Community Tests](community/tests/MyAgents.Community.Tests/)**: Exhaustive automated tests exercising
  turns, approvals, circuit breakers, and hybrid retrieval with deterministic doubles.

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

This edition provides the core contracts, feature composition, in-process chat
and tool runtime, optional durable-run workers and local SQLite persistence,
memory and MCP integrations, and test helpers. Omni's internal Slack deployment
is maintained separately from this Community repository.

## Project status

The current release line is **`2.x`**, published as **2.0.0** and generally available. **`1.x`** (last published 1.6.0)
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
