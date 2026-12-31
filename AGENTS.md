# AGENTS.md

Guidance for AI coding agents and contributors working on MyAgents Community.

## What this is

MyAgents Community is a .NET 10 and .NET 11 agent orchestration framework built on `Microsoft.Extensions.AI`. This repository is the MIT-licensed Community distribution; proprietary modules and private exports belong in `MyAgents` and must not be added here. See [README.md](README.md) for the architecture overview and [CONTRIBUTING.md](CONTRIBUTING.md) for contributor guidelines.

## Code organization & file guidelines

Use one independently meaningful top-level type per file. The file name must match its primary type. Small nested or tightly coupled supporting types may remain in the same file when they have no independent lifecycle, reuse, or testing requirements. Organize files by domain capability and use case while preserving architectural layer boundaries.

## Project layout

- `MyAgents.Core` — Core contracts (`IAgent`, `IAgentRuntime`, `IAgentSession`, `IAgentFeature`, `ITool`, `IWorkflow<T>`, middleware, and assembly definitions) with zero provider or external runtime coupling.
- `MyAgents.Runtime.Chat` — In-process `IChatClient` turn execution, tool loop, streaming, checkpointer, and multi-model routing.
- `MyAgents.Runtime.Workers` — Optional Generic Host worker and workflow adapter for durable agent runs.
- `MyAgents.Runtime.Workers.Sqlite` — Optional single-machine SQLite backend for durable agent runs.
- `MyAgents.Workflows.Sqlite` — Optional SQLite `SqliteCheckpointer` for checkpointed workflows (kept out of Core).
- `MyAgents.Agents` — Built-in agent features, guardrails, observability, and web search capabilities.
- `MyAgents.Memory` — Memory abstractions, hybrid retrieval, and vector/in-memory stores.
- `MyAgents.Memory.Sqlite` — Optional SQLite `SqliteMemoryStore` (kept out of `MyAgents.Memory`).
- `MyAgents.Mcp` — Model Context Protocol (`.NET` MCP) tool, prompt, and resource adapters.
- `MyAgents.Testing` — Deterministic test doubles and assertions for testing agents without live model providers.
- `community/tests/MyAgents.Community.Tests` — NUnit test suite for the Community distribution.
- `community/samples/ChatWithTools` — Sample application demonstrating agent composition and tool calling.

## Build, test & pack

```powershell
dotnet restore MyAgents.Community.slnx
dotnet build MyAgents.Community.slnx --no-restore -c Release
dotnet test MyAgents.Community.slnx --no-build -c Release
dotnet pack MyAgents.Community.slnx --no-build --no-restore -c Release -o artifacts/packages
```

## Key conventions

- **Warnings are errors.** `TreatWarningsAsErrors` and `EnforceCodeStyleInBuild` are enabled across the solution in `Directory.Build.props`.
- **Preserve layer boundaries.** `MyAgents.Core` must remain provider-neutral and lightweight; concrete runtime, protocol, or feature implementations belong in their respective packages.
- **Test deterministically.** Add or update NUnit tests in `community/tests/MyAgents.Community.Tests` using `MyAgents.Testing` doubles rather than live external services.
- **Public API baselines.** Intentional public API changes require updating `community/tests/MyAgents.Community.Tests/Baselines/*.approved.txt` and passing `PublicApiApprovalTests`.

## Design-first & TDD workflow

For any non-trivial feature or architectural unit of work, follow this sequence **before** writing production code (trivial bug fixes and doc-only edits may skip step 1):

1. **Design document (RFC).** Draft `design/NNNN-<slug>.md` capturing:
   - Problem statement, goals, and explicit non-goals.
   - **Verified platform constraints** checked directly against the current codebase (with file/line references, never assumptions).
   - Proposed contracts, execution/failure semantics, risks, and a deterministic test plan.
2. **Requirements & visibility.** Open or link a tracking GitHub Issue with acceptance criteria, and for user-facing capabilities add/update the corresponding page under `docs-src/docs/` and `docs-src/docs/toc.yml`.
3. **TDD tests first.** Write deterministic NUnit tests in `community/tests/MyAgents.Community.Tests` encoding the RFC's acceptance criteria and edge cases before implementing production code.
4. **Implement, baseline & verify.** Implement the unit of work to turn the tests green, update any affected public API baselines, and verify with `dotnet build MyAgents.Community.slnx -c Release` (0 warnings) and `dotnet test MyAgents.Community.slnx --no-build -c Release`.

## Defect & bug reporting

When any agent or contributor discovers a defect in the codebase (during review, testing, or implementation), **always log it as a GitHub Issue with the `bug` label** (`gh issue create --label bug`) before or alongside fixing it, and link the issue in any PR that addresses it (`Refs #<issue>` or `Closes #<issue>`).

Every bug issue must follow the repository's bug-report structure (matching `.github/ISSUE_TEMPLATE/bug_report.yml`):

- **Summary:** Concise description of the defect and affected component(s).
- **Reproduction Instructions:**
  - **Preconditions:** Required configuration, state, or environment.
  - **Steps to Reproduce:** Numbered, step-by-step instructions (and a minimal deterministic snippet or test case when applicable).
- **Expected Behavior:** What the runtime or API should do.
- **Actual Behavior:** What happens instead (including observed error/symptom).
- **Fix & Verification:** PR/commit reference and regression test(s) covering the defect (when resolved).
