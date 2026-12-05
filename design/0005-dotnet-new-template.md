# RFC 0005 — `dotnet new` Agent Scaffolding Template (`MyAgents.Templates`)

- **Status:** Proposed (tracks [#60](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/60))
- **Target:** `MyAgents.Templates` (NuGet template package) + `docs-src/docs/getting-started/quickstart.md`
- **Branch:** `feat/dotnet-new-template`
- **Location:** `design/` — tracked in git outside `docs-src/docfx.json`'s content globs.

---

## 1. Problem

MAC has working samples under `community/samples/`, but no `dotnet new` project template. New .NET developers evaluating an agent runtime expect a 1-command on-ramp (`dotnet new install MyAgents.Templates` → `dotnet new myagents-agent -n MyAgent` → `dotnet run`) that builds and runs immediately outside this repository without needing live API keys.

### Goals

- Ship a standard `dotnet new` template pack (`MyAgents.Templates`) containing the `myagents-agent` console template.
- Generate a standalone .NET 10 project outside the repository referencing published NuGet packages (`MyAgents.Core`, `MyAgents.Agents`, `MyAgents.Runtime.Chat`, `MyAgents.Generators`).
- Include a zero-key, deterministic demo `IChatClient` path out of the box so `dotnet run` succeeds immediately, plus clearly commented instructions showing:
  1. Where to swap in a real provider (`IChatClient` for Ollama, OpenAI, Azure OpenAI, Anthropic, etc.).
  2. Where to add a new `[AgentTool]` method.
- Verify end-to-end in a deterministic test that installs the template from the local directory, generates a project in a temp folder outside the repo, builds it, and runs it.

### Out of scope

- Interactive CLI wizards or custom `dotnet tool` wrappers (standard `dotnet new` handles installation, updates, and discovery natively).
- Multi-project web/Postgres templates (tracked separately under #54).

---

## 2. Verified platform constraints

1. **Published NuGet version:** `README.md:13` and `Directory.Build.props` publish `MyAgents.*` packages on NuGet.org (currently `1.4.0`). The template `.csproj` should reference the published NuGet package version by default.
2. **Solution pack target:** `AGENTS.md:32` packs via `dotnet pack MyAgents.Community.slnx --no-build --no-restore -c Release -o artifacts/packages`. Adding `MyAgents.Templates.csproj` with `<PackageType>Template</PackageType>` and `<IncludeBuildOutput>false</IncludeBuildOutput>` integrates cleanly with `dotnet pack`.
3. **Zero-warning build:** `TreatWarningsAsErrors` is enabled across the solution (`Directory.Build.props`), so the template project must exclude `content/**` from C# compilation (`<Compile Remove="content\**" />`) while packing `content/**` into `content/`.

---

## 3. Proposed layout (`MyAgents.Templates`)

```text
MyAgents.Templates/
  MyAgents.Templates.csproj
  README.md
  content/
    myagents-agent/
      .template.config/
        template.json
      MyAgentsApp.csproj
      Program.cs
      AgentTools.cs
      README.md
```

- `template.json`: `shortName: "myagents-agent"`, `sourceName: "MyAgentsApp"`, `preferNameDirectory: true`, `classifications: ["AI", "Agents", "Console"]`.
- `Program.cs`: Wires `ServiceCollection`, registers a deterministic demo `IChatClient` (that calls `get_utc_time` tool and returns a response), registers `AddMyAgentsChatRuntime()`, creates a session, and prints the output—with clear comments showing how to swap `IChatClient` to Ollama/OpenAI/Azure.
- `AgentTools.cs`: Demonstrates a clean `[AgentTool]` class (`get_utc_time`) so developers see immediately where to add new tools.

---

## 4. Deterministic test plan (`MyAgents.Community.Tests`)

1. **Template packaging & generation test:** Verify `template.json` is valid JSON with expected `shortName` (`myagents-agent`) and `sourceName` (`MyAgentsApp`), and verify `dotnet new install` + `dotnet new myagents-agent -n DemoAgent` into a temp directory outside the repo produces the expected files with `MyAgentsApp` replaced by `DemoAgent`.
2. **Build & run verification:** Run `dotnet build` and `dotnet run` on the generated project (or verify in CI) and assert exit code 0 and expected tool output.
