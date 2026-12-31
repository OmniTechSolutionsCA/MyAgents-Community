# Package Ecosystem

MyAgents Community is built as a set of modular, decoupled NuGet packages for .NET 10 and .NET 11. Install only what your application requires.

## Core Packages Matrix

| Package | Version | Description | Target Use Case |
| :--- | :--- | :--- | :--- |
| **`MyAgents.Core`** | `2.4.2` | Core abstractions: `IAgent`, `AgentDefinition`, `IAgentSession`, `ITool`, messages, and prompts. | Included in all applications. |
| **`MyAgents.Runtime.Chat`** | `2.4.2` | Provider-neutral conversational runtime integrating with `Microsoft.Extensions.AI.IChatClient`. | Interactive chat applications, CLI bots, web APIs. |
| **`MyAgents.Generators`** | `2.4.2` | Roslyn incremental source generator for `[AgentTool]` compile-time tool binding. | High-performance and NativeAOT trimmed applications. |
| **`MyAgents.Memory`** | `2.4.2` | SIMD dense vector similarity (`TensorPrimitives`), BM25 sparse index, Reciprocal Rank Fusion, document readers. | In-memory RAG, semantic search, long-term memory. |
| **`MyAgents.Runtime.Workers`** | `2.4.2` | Durable background worker host with lease coordination, idempotency, and retries. | Long-running asynchronous workflows, background task queues. |
| **`MyAgents.Runtime.Workers.Sqlite`** | `2.4.2` | SQLite-backed persistent run backend for durable worker execution. | On-premises and single-node durable worker storage. |
| **`MyAgents.Memory.Sqlite`** | `2.4.2` | `SqliteMemoryStore` (`AddSqliteMemoryStore`): durable SQLite entries and embeddings with in-memory SIMD search. Moved out of `MyAgents.Memory` in 2.0.0. | Durable single-machine RAG stores. |
| **`MyAgents.Workflows.Sqlite`** | `2.4.2` | `SqliteCheckpointer`: SQLite snapshots for checkpointed workflows. Moved out of `MyAgents.Core` in 2.0.0. | Durable workflow pause/resume on a single machine. |
| **`MyAgents.Runtime.Workers.Postgres`** | `2.4.2` | PostgreSQL run backend and schedule store for multi-node durable workers. | Horizontally scaled durable workers. |
| **`MyAgents.Aspire`** | `2.4.2` | One-call `.NET Aspire`/Generic Host wiring for PostgreSQL runs, scheduling, workers, health checks, and OpenTelemetry. No ASP.NET Core dependency. | Aspire-orchestrated and hosted services. |
| **`MyAgents.AspNetCore`** | `2.4.2` | Tenant-isolated Minimal API control-plane endpoints (`MapMyAgentsControlPlane`). Depends only on `MyAgents.Core`. | Exposing runs over HTTP from an ASP.NET Core app. |
| **`MyAgents.Memory.Postgres`** | `2.4.2` | Shared multi-node PostgreSQL memory store (`pgvector` + `tsvector`). | Horizontally scaled RAG and long-term memory. |
| **`MyAgents.Mcp`** | `2.4.2` | Model Context Protocol (MCP) tool adapters for stdio and HTTP/SSE transports. | Connecting to local or remote MCP servers and tools. |
| **`MyAgents.Agents`** | `2.4.2` | High-level orchestrations: subagents, group chat, token cost tracking, and model routing. | Complex multi-agent teams, hierarchical delegation. |
| **`MyAgents.Templates`** | `2.4.2` | `dotnet new myagents-agent` templates (`--backend`, `--aspire`, `--with-schedules`). | Scaffolding a new application or durable worker. |
| **`MyAgents.Testing`** | `2.4.2` | In-memory test runtime, deterministic mock agents, and turn assertions. | Unit tests and integration test suites. |

---

## Installation Commands

### Conversational Chat Agent
```bash
dotnet add package MyAgents.Core
dotnet add package MyAgents.Runtime.Chat
```

### High-Performance NativeAOT Agent with Compile-Time Tools
```bash
dotnet add package MyAgents.Core
dotnet add package MyAgents.Runtime.Chat
dotnet add package MyAgents.Generators
```

### Retrieval-Augmented Generation (RAG)
```bash
dotnet add package MyAgents.Core
dotnet add package MyAgents.Runtime.Chat
dotnet add package MyAgents.Memory
dotnet add package MyAgents.Memory.Sqlite   # optional: durable SQLite store
```

### Durable Worker Process (Background Queue)
```bash
dotnet add package MyAgents.Core
dotnet add package MyAgents.Runtime.Workers
dotnet add package MyAgents.Runtime.Workers.Sqlite
```

### ASP.NET Core / .NET Aspire Host with HTTP Control Plane
```bash
dotnet add package MyAgents.Aspire
dotnet add package MyAgents.AspNetCore
```

### External MCP Tools Integration
```bash
dotnet add package MyAgents.Core
dotnet add package MyAgents.Runtime.Chat
dotnet add package MyAgents.Mcp
```

### Multi-Agent Workflows & Cost Routing
```bash
dotnet add package MyAgents.Core
dotnet add package MyAgents.Runtime.Chat
dotnet add package MyAgents.Agents
```

### Unit Testing Suite
```bash
dotnet add package MyAgents.Testing
```
