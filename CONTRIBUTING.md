# Contributing to MyAgents Community

Thanks for considering a contribution. This repository is the Community
distribution only; proprietary projects and generated private-source exports
must not be added.

## Before opening a pull request

1. Open an issue first for larger changes so the scope can be agreed.
2. Keep changes focused and include tests for behavior changes.
3. Update public API documentation and `CHANGELOG.md` when appropriate.
4. Do not include credentials, customer data, proprietary source, generated
   build output, or dependencies whose redistribution rights are unclear.
5. If making changes to hot execution paths, run the relevant benchmarks to verify
   no regressions in latency or allocations.
6. Target `main`, and do not stack pull requests. See [Pull requests](#pull-requests)
   for why a pull request based on another branch is not validated.

## Versioning and compatibility

The full policy lives in
[docs-src/docs/releases/support-and-versioning.md](docs-src/docs/releases/support-and-versioning.md). In short:

- A **breaking** change is a removed or changed public API, changed default behaviour a caller can observe, or a data
  format older code cannot read. It needs a major version, a `**Breaking:**` entry in `CHANGELOG.md`, and a section in the
  current migration guide (`docs-src/docs/releases/<major>.0-migration.md`). The changelog entry links to that section.
- Additions are minor; fixes that do not change documented behaviour are patches. `Unreleased_version_bump_matches_its_changes`
  fails when the declared target version does not match the changes in the Unreleased section.
- `dotnet pack` validates every package against the last published release. When a break is intentional, add an entry to
  that package's `CompatibilitySuppressions.xml` with a comment naming the reason and the migration anchor;
  `Compatibility_suppressions_name_a_migration_note` fails when an entry has no note.
- `AssemblyVersion` stays `1.0.0.0`. Never bump it: package upgrades must not require binding redirects.
- Deprecate before removing: mark the API `[Obsolete]` with a replacement for at least one minor release, unless the
  release notes explain why that was impossible.

## Local validation

Install the .NET 10 and .NET 11 SDKs and PowerShell 7, then run these commands from the
repository root:

```powershell
# Bound Selvage/Lean proof workers; the default scales with available RAM.
$env:LEAN_NUM_THREADS = "2"
dotnet restore MyAgents.Community.slnx
dotnet build MyAgents.Community.slnx --no-restore -c Release
dotnet test MyAgents.Community.slnx --no-build -c Release
dotnet pack MyAgents.Community.slnx --no-build --no-restore -c Release -o artifacts/packages
```

Release builds run the Selvage proofs. `LEAN_NUM_THREADS` limits both the number of concurrent proof workers and
the threads each Lean process uses; use `1` on memory-constrained machines. On Linux/macOS, set it with
`export LEAN_NUM_THREADS=2`. The toolchain lock only contains Linux and Windows archives, so macOS builds skip
proof verification.

Tests in the `LiveModel` category require a local Ollama endpoint and are excluded from CI. To run them, start Ollama
with the `lfm3:1.7b` model and use `dotnet test --filter "TestCategory=LiveModel"`.

`dotnet pack` runs package validation, so a public API break against the last published release fails here. Run these checks locally before submitting a pull request. The Community
validation workflow is also configured to run against the sanitized export on
Windows, Linux, and macOS when GitHub Actions is enabled.

### Load and soak

The load suite is a release gate, not a pull-request check, so it lives behind its own category and workflow. Run it
before a release, or when changing claim, lease, checkpoint or pagination paths:

```powershell
# Load, control plane and crash recovery (Docker required, about two minutes)
dotnet test community/tests/MyAgents.Community.LoadTests -c Release --filter "TestCategory=Load&FullyQualifiedName!~Soak"

# The thirty-minute soak
dotnet test community/tests/MyAgents.Community.LoadTests -c Release --filter "FullyQualifiedName~SoakTests"
```

Thresholds live in `LoadBudgets.cs`; the current numbers, the runner they were measured on, and the rules the suite
enforces are in `docs-src/docs/performance/load-and-soak.md`. Two allocation-budget tests in the regular suite
(`StreamingAllocationBudgetTests`) guard the per-chunk cost of streaming, which is the one path where a regression is
both invisible in tests and expensive in production.

## Releasing

Releases are cut from a tag; the workflow does the rest. The sequence below is what 2.0.0 followed, and the hygiene
tests enforce most of it.

1. **Rehearse the upgrade against the previous release.** `pwsh eng/release/rehearse-upgrade.ps1` creates a database
   with the *published* previous packages and runs the current build against it. Paste the output into the tracking
   issue. It fails if any run's state, output or scope is lost, or if a run left queued or waiting cannot be claimed.
2. **Apply the release commit.** Move `## [Unreleased]` to `## [X.Y.Z] - YYYY-MM-DD` and leave a new `Unreleased`
   section stating the next `Targets **X.Y.(Z+1)**`; update `<Version>`, `<FileVersion>` and `<InformationalVersion>` in
   `Directory.Build.props`; update the template pins, `docs-src/docs/getting-started/packages.md`, the `myagents-support`
   metadata block in `SUPPORT.md`, and the release-line tables in `README.md`, `SUPPORT.md`, `SECURITY.md` and
   `docs-src/docs/releases/support-and-versioning.md`. The hygiene tests name exactly what still disagrees.
3. **Verify locally:** Release build with 0 warnings, the full suite, the coverage gate
   (`-p:CollectCoverage=true` then `python eng/coverage/check-coverage.py artifacts/coverage/coverage.xml`), the load
   suite three times, and `dotnet pack` with package validation.
4. **Dry-run the release workflow:** `workflow_dispatch` on `publish-nuget.yml` with `publish` unchecked. It runs the
   same tests, coverage floors, pack, reproducibility check, SBOM and attestation, and uploads artifacts without
   touching NuGet.org. Confirm `vars.NUGET_USER` and the NuGet trusted-publisher policy still point at this repository
   and this workflow file.
5. **Merge to `main`, then tag:** `git tag -a vX.Y.Z -m "MyAgents Community X.Y.Z" && git push origin vX.Y.Z`. The
   workflow refuses a tag that is not `v<Version>`.
6. **After the publish:** confirm every package and symbol package is on NuGet.org, `gh attestation verify` passes for
   one package, the SBOM is attached, and the GitHub Release notes equal the changelog section. Then raise
   `PackageValidationBaselineVersion` in `Directory.Build.targets` to the version just published, and close the
   tracking issue with the load and coverage numbers.

**Tags are immutable.** Never move or delete a tag to fix a bad release: unlist the affected version and publish a patch
release. A failed workflow run before publishing is safe to re-run; `--skip-duplicate` makes re-runs idempotent after a
partial publish.

## Running Benchmarks

MyAgents includes an automated BenchmarkDotNet test suite located under `eng/MyAgents.Benchmarks/`.
It measures both execution latency and heap allocations (`[MemoryDiagnoser]`) across hot paths
(tool invocations, BM25 indexing/search, vector/hybrid memory retrievals, agent pipeline dispatch,
chat runtime, and workflows) without external network or LLM variability.

### Running specific benchmarks

```powershell
# Run BM25 index & ranking benchmarks
dotnet run --project eng/MyAgents.Benchmarks/MyAgents.Benchmarks.csproj -c Release -- --filter *BM25IndexBenchmarks*

# Run DelegateTool invocation & binding benchmarks
dotnet run --project eng/MyAgents.Benchmarks/MyAgents.Benchmarks.csproj -c Release -- --filter *DelegateToolBenchmarks*

# Run AgentPipeline & ChatClientRuntime benchmarks
dotnet run --project eng/MyAgents.Benchmarks/MyAgents.Benchmarks.csproj -c Release -- --filter *Runtime*

# Run all benchmarks
dotnet run --project eng/MyAgents.Benchmarks/MyAgents.Benchmarks.csproj -c Release -- --filter *
```

The harness uses BenchmarkDotNet's default job. Append `--job short` for a quick local signal, but
do not quote ShortRun numbers: with three iterations the error is often as large as the mean. On
hybrid CPUs (performance + efficiency cores), pin to one logical CPU with `--affinity <mask>`, run the
baseline and the change back-to-back with the same mask, and check that the `HandwrittenITool_PrimitiveArgs`
control matches on both sides before comparing timings.

### Performance Budgets

When contributing to core dispatch loops or memory indexing paths, maintain these targets
(measured on an AMD Ryzen AI 9 HX 370 pinned to one logical CPU; compare against `main` on your own machine):
- **`DelegateTool.InvokeAsync` (primitives)**: ≤ 200 ns and ≤ 72 B allocated (zero boxing, compiled expression binding).
- **`BM25Index.Search` (10k docs, Top-10)**: ≤ 50 μs and < 1 KB allocated (pooled accumulator, min-heap ranking).
- **`AgentPipeline.InvokeAsync` (cached chain)**: ≤ 15 ns and 0 B allocated.

## Pull requests

Use the pull request template. Describe the user-visible change, compatibility
impact, and validation performed. Keep commits reviewable, and do not merge or
publish a release from a pull request.

### Target `main`, and do not stack

Every workflow here filters on `pull_request` for `main`:

```yaml
on:
  pull_request:
    branches: [main]
```

A pull request based on another branch therefore runs **no checks at all** and can
sit unvalidated while looking ready. Changing the base does not start them either,
because a base edit is not one of the default `pull_request` activities (opened,
synchronize, reopened) — the workflows only fire on a new push.

If a change needs a prerequisite, land the prerequisite first and rebase. Do not
chain branches. Two changes that both edit `Baselines/*.approved.txt` are the usual
reason people stack, and the baseline file is exactly what makes this bite: the
conflict is trivial to resolve and the missing validation is not.

When you do need validation for a branch outside a pull request, dispatch the
workflow by hand:

```powershell
gh workflow run community-validation.yml --ref <branch>
```

The run is real, but it does not appear in that pull request's check list, so do
not rely on it for merge readiness — and never treat "no failing checks" as
"passing checks" on a non-`main` pull request.

By submitting a contribution, you confirm that you have the right to submit it
under the repository's MIT license. No separate contributor agreement is
required at this time.
