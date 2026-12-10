# Coverage Gate

Line coverage is enforced, not reported. A pull request that adds untested code to the gated assemblies fails CI, and
so does a release tag: the numbers below are floors, not targets (RFC 0012 R7, decision D6).

## What is gated

| Scope | Floor | Measured 2026-12-10 |
| :--- | ---: | ---: |
| `MyAgents.Core` | 75 % | 77.0 % |
| `MyAgents.Runtime.Workers` | 78 % | 80.0 % |
| `MyAgents.Runtime.Workers.Postgres` | 88 % | 91.2 % |
| **Aggregate over the three** | 79 % | 80.0 % |

The floors live in exactly one file, `eng/coverage/coverage-floors.json`, and `eng/coverage/check-coverage.py` enforces
them. The aggregate is computed over the gated assemblies only, so a report that also contains other modules cannot let
a well-covered one pay for a weak one.

**Why per assembly as well as aggregate.** `MyAgents.Core` is ten thousand lines; it dominates the average and would
hide a backend at 60 %. The PostgreSQL backend carries most of the lifecycle logic and holds the highest floor for that
reason.

## Where it runs

- `community-validation.yml`, `ubuntu-latest` leg: the coverage run **is** the test run, so the instrumented pass
  replaces a second one. Only ubuntu has Docker, which is what makes the PostgreSQL backends measurable.
- `publish-nuget.yml`: the same two steps before packing, so a tag cannot publish below a floor.
- Windows and macOS legs stay uninstrumented and fast.

The Cobertura report is uploaded as the `coverage` artifact. For a browsable report locally:

```powershell
dotnet tool install --global dotnet-reportgenerator-globaltool
reportgenerator -reports:artifacts/coverage/coverage.xml -targetdir:artifacts/coverage/html
```

## Running it locally

```powershell
dotnet test community/tests/MyAgents.Community.Tests -c Release --filter "TestCategory!=Load" -p:CollectCoverage=true
python eng/coverage/check-coverage.py artifacts/coverage/coverage.xml
```

Collection is configured in `MyAgents.Community.Tests.csproj` — which assemblies are measured and where the report
lands — so CI only has to pass `-p:CollectCoverage=true` and the two workflows cannot drift apart. Use `-p:` rather
than `/p:` in Git Bash; the forwarded `-p:` form is MSBuild's, not a path.

## Raising a floor

Floors only move **up**, at a release, to at most two points below the measured value; never down, never mid-cycle.
Lowering a floor to make a build pass is a review reject — the fix is a test. When a module genuinely cannot reach its
floor, that is a design conversation, not a threshold edit.

## What the number does not say — and the gaps it exposed

Coverage is not correctness: the conformance suite and the load baselines are what prove behaviour. The first
measurement surfaced code with no tests at all, which a release reader should know about:

| Class | Lines | Covered |
| :--- | ---: | ---: |
| `Core.Workflows.AgentLoop.RunAsync` (both overloads) | 104 | 0 % |
| `Core.Tools.HandoffTool` | 68 | 0 % |
| `Core.ConsolePromptApprovalGate` | 58 | 0 % |
| `Core.ResilienceMiddleware.InvokeStreamingAsync` | 50 | 28 % |
| `Workers.AgentRunWorkerService.MaintainLeaseAsync` | 46 | 22 % |
| `Core.Workflows.AgentGraph.RunStreamingAsync` | 150 | 43 % |

`MaintainLeaseAsync` is the lease renewal that keeps a long run alive; the two streaming paths are what the allocation
budgets in `StreamingAllocationBudgetTests` guard. These are tracked as follow-up work and are the first targets when
the floors are next raised.

## Out of scope for 2.0

Not measured, and deliberately so: `MyAgents.Testing` (test doubles), the generators, samples, templates, the load
suite, and the other backends and integrations (`Sqlite`, `Memory*`, `Workflows.Sqlite`, `Aspire`, `AspNetCore`, `Mcp`).
Their coverage is a later gate, not a silent part of the 80 % above.
