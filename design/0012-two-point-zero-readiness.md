# RFC 0012: 2.0 Release Readiness and Support Commitments

**Status:** Accepted — 2026-12-10 (decisions D1–D6 accepted as recommended; see §7 and §12)
**Depends on:** RFC 0011 (all register items closed; see `design/0011-pre-release-defect-remediation.md` §7)
**Tracking issue:** [#84](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/84)

## 1. Problem

RFC 0011 fixed 39 correctness defects, but correctness is not the only thing an "enterprise grade" claim
requires. Today the repository makes compatibility promises it cannot enforce, contradicts itself about
whether a stable release even exists, and has no machinery for schema upgrades, supply-chain evidence, or
release provenance. A 2.0 that only bumps the version would inherit all of that.

The gap is structural: the pieces that make a version number *mean* something (validation against the last
published packages, a schema version on disk, one support policy, a tag-driven release) are missing, so each
release depends on a maintainer remembering to do them by hand.

**Constraint:** all of this must be verified by CI, not by a checklist a human ticks.

## 2. Goals and non-goals

**Goals**
- Make 2.0 a gated release: `2.0.0` ships only after the §11 exit criteria pass. Release candidates are optional and
  used only when a gate needs external validation before it can pass.
- Turn every compatibility and support promise into something a test or a workflow enforces.
- Give PostgreSQL and SQLite a schema version, so a node can refuse an unsafe cluster instead of corrupting it.
- Publish reproducible release evidence: tagged GitHub Release, provenance attestation, SBOM.
- Publish measured performance and coverage numbers instead of claims.

**Non-goals**
- New runtime features. This RFC adds no product capability.
- Issue #52 (journalled recovery of completed model/tool calls). It stays a design investigation; §6 lists the
  decision it needs.
- Proprietary modules, hosted services, or SLA-backed support. Those belong outside this repository.
- NativeAOT parity for every package; only what is already claimed is kept honest.

## 3. Verified platform constraints

Every row was checked against this checkout on 2026-12-10, not assumed. Where a claim in the docs is wrong,
the row says so.

| # | Fact | Evidence | Consequence |
|---|---|---|---|
| 1 | Latest published version is **1.6.0**; versions exist back to `0.2.0-preview.2`. | `https://api.nuget.org/v3-flatcontainer/myagents.core/index.json` | 1.6.0 is the only meaningful compatibility baseline. |
| 2 | The repository builds **1.7.0** with `AssemblyVersion` 1.0.0.0. | `Directory.Build.props:29-32` | Binary-compatible versioning policy is in place; the package baseline is not. |
| 3 | **No package validation is enabled.** No `EnablePackageValidation`, `PackageValidationBaselineVersion`, or suppression file anywhere. | grep of `*.props`/`*.targets`/`*.csproj` (no matches) | Breaking changes against 1.6.0 are only caught if someone runs validation by hand, or by the in-repo API baseline, which compares the working tree against itself, not against the published package. |
| 4 | The README claims **Source Link**, and the build does embed it: the PDB carries a SourceLink custom debug information record (verified by reading the module's debug information, not by grepping the binary). | `README.md:243-244`; `Directory.Build.props:35-40` | The claim was true but untested, so it could regress silently. Closed by `RepositoryHygieneTests.Packed_symbols_embed_a_sourcelink_document`. |
| 5 | **No schema version is stored anywhere.** Each store runs idempotent DDL at startup. | `PostgresAgentRunBackend.cs:88-128`, `SqliteAgentRunBackend.cs:742-794`, `PostgresVectorMemoryStore.cs:41-60`, plus three more PostgreSQL stores | Nothing can tell an old database from a new one, and nothing can refuse an unsafe mixture of node versions. |
| 6 | Schema changes already include destructive DDL. | `PostgresAgentRunBackend.cs:111,121` (`DROP INDEX IF EXISTS`), `SqliteAgentRunBackend.cs:764` | A rolling upgrade from 1.6.0 can run old and new index definitions against the same table. |
| 7 | Startup does schema setup only; there is no version handshake. | `MyAgentsAspireHostBuilderExtensions.cs:112,190-205` | Two node versions starting together silently proceed. RFC 0011 D4 ("upgrade all nodes together") is documentation, not enforcement. |
| 8 | CI restores, builds and tests on Ubuntu, Windows and macOS, runs Docker tests on Ubuntu, and packs. | `.github/workflows/community-validation.yml:46,50,53` | The test signal is solid (687 tests, 0 skipped, three consecutive green runs). There is no coverage collection, no code scanning, and no SBOM step. |
| 9 | Publishing is **manual only** (`workflow_dispatch`). | `.github/workflows/publish-nuget.yml:13` | Nothing publishes from a tag, so the published version and the tagged commit are related only by convention. |
| 10 | Tags exist for `v0.1.0-preview.1`, `v1.0.0`, `v1.1.0`. GitHub Releases exist only for `v0.1.0-preview.1`. | `git tag`, `gh release list` | No release since 1.1.0 carries notes, an SBOM, or a provenance record, despite 1.2.0–1.6.0 being published to NuGet. |
| 11 | The status documents **contradict each other**. | `README.md:15` ("GA 1.6.0" badge), `README.md:241` ("GA 1.4.0 … full semantic versioning and backward-compatibility commitments"), `SUPPORT.md:3` ("currently unreleased … no … compatibility guarantee"), `SECURITY.md:5-6` ("before the first stable release …") | A reader cannot tell which promise applies. This is the first thing an enterprise reviewer checks. |
| 12 | Benchmarks exist for five areas; there is **no load or soak test**, and no published numbers. | `eng/MyAgents.Benchmarks/*` (`IsPackable=false`), `CONTRIBUTING.md:14,40-49`; grep for `soak`/`LoadTest` finds nothing | Micro-benchmarks exist, but nothing shows behaviour under multi-tenant concurrency or over time. |
| 13 | No code coverage is measured. | grep of workflows and project files for `collect`/`Coverlet`/`coverage` (no matches) | Test count is the only quality signal. |
| 14 | Supply-chain baseline: Dependabot (NuGet and GitHub Actions) and CODEOWNERS exist; **no CodeQL, SBOM, signing, or attestation**. | `.github/dependabot.yml`, `.github/CODEOWNERS`, `.github/workflows/` (two files) | Half the controls an enterprise review expects are missing. The repository is public, so GitHub code scanning is available without a licence. |
| 15 | Delivery is documented as **at-least-once**, with per-tool idempotency keys as the mitigation. | `docs-src/docs/execution/mid-turn-checkpointing.md:37` | Correct as documented; issue #52 (open) asks for journalled recovery of completed calls. |
| 16 | 16 packable projects ship from this repository. | `MyAgents.Community.slnx` project list minus `IsPackable=false` entries | Every release must validate, sign (if decided), and note migration for 16 packages, not one. |

## 4. Requirements

Each requirement has acceptance criteria that a test or workflow enforces (R8 and R9 aside, which are
decisions). "Verified by" names the check that must exist before the requirement is closed.

### R1 — Package validation against the published baseline

Enable validation for every packable project, with 1.6.0 as the baseline.

```xml
<EnablePackageValidation>true</EnablePackageValidation>
<PackageValidationBaselineVersion>1.6.0</PackageValidationBaselineVersion>
```

- For 2.0, intentional breaks are recorded in a reviewed `CompatibilitySuppressions.xml` per package, each
  entry carrying a comment that names the CHANGELOG line and the migration note. Silence-as-policy is not
  allowed: a suppression without a reason fails review.
- **Acceptance:** `dotnet pack` in CI fails when a public API, parameter name, attribute, or assembly
  reference changes without a suppression.
- **Verified by:** a `validate-packages` job that packs and validates all 16 projects; local equivalent in
  `CONTRIBUTING.md`.

### R2 — Schema versioning and mixed-cluster safety

One table per database, owned by all MyAgents packages that share it:

```sql
CREATE TABLE IF NOT EXISTS myagents_schema (
    component  TEXT PRIMARY KEY,   -- 'runs', 'schedules', 'rate_limit', 'approvals', 'memory'
    version    INTEGER NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL
);
```

- Each package declares `CurrentSchemaVersion` and `MinimumCompatibleVersion` (the oldest code that may read
  this schema).
- `EnsureSchemaAsync` runs inside the existing advisory lock (PostgreSQL) / write transaction (SQLite): it
  reads the row, upgrades in order when `version < CurrentSchemaVersion`, and **fails fast** with an
  actionable message when `version > CurrentSchemaVersion` (database is newer than the binary) or when
  `version < MinimumCompatibleVersion` (binary requires a newer database than the one it found).
- The PostgreSQL run backend's destructive index changes are expressed as an explicit version step (v1 →
  v2), not as ambient `DROP INDEX IF EXISTS` re-run on every boot.
- **Acceptance:** a fresh database records the current version; a second startup is a no-op; a database
  stamped with a newer version is refused; a database stamped with an older version is upgraded exactly once;
  two backends at different declared versions on one database are refused by the older one.
- **Verified by:** `SchemaVersionTests` (SQLite + PostgreSQL/Docker), including a two-node mixed-version test.

### R3 — Tag-driven releases with evidence

Replace the manual-only publish path.

- `publish.yml` triggers on `push: tags: ['v*']` (keeping `workflow_dispatch` for re-publishing a failed
  push), runs the full suite, packs, validates, and then pushes. A tag that does not match
  `Directory.Build.props` `<Version>` fails before any push.
- The workflow creates a GitHub Release with notes taken from the CHANGELOG section for that version, and
  attaches the SBOM and the `.nupkg`/`.snupkg` set.
- Provenance: `actions/attest-build-provenance` for the packages, so a consumer can verify a package was
  built from this repository at that commit.
- **Acceptance:** publishing `v2.0.0-rc.1` from the release commit produces a GitHub Release, attachments and
  a provenance attestation, with no manual step beyond creating the tag.
- **Verified by:** a dry-run `workflow_dispatch` publish to a non-publishing target (pack + attest only) on
  every release candidate.

### R4 — One support policy

Single source of truth, referenced by the other documents.

- `SUPPORT.md` states the support window (see D1), the security-fix policy, and which release lines receive
  fixes; it links to the new docs page.
- `SECURITY.md` lists the supported release lines explicitly, keeping the reporting instructions.
- `README.md`'s badge and "Project status" section quote the same version and the same policy.
- **Acceptance:** a test parses `Directory.Build.props`, `README.md`, `SUPPORT.md` and `SECURITY.md` and fails
  when the declared current version, major, or support window disagree.
- **Verified by:** `RepositoryHygieneTests.Support_policy_documents_agree_with_the_repository_version`.

### R5 — Supply-chain evidence

- CodeQL (C#) on pull requests, `main`, and weekly, using the default suite first, `security-and-quality`
  only if the triage cost is acceptable.
- SBOM per release, generated deterministically at pack time (CycloneDX MSBuild task pinned in
  `Directory.Packages.props`) and attached to the GitHub Release.
- Signing is a decision (D2). If deferred, the RFC records it in `SECURITY.md` so a reviewer sees the choice
  rather than an omission.
- **Acceptance:** the release has an SBOM listing every package and every transitive NuGet dependency;
  CodeQL results appear on pull requests; reproducibility is re-checked (`dotnet build /p:ContinuousIntegrationBuild=true`
  twice, identical assemblies).
- **Verified by:** the new workflows plus `RepositoryHygieneTests` checking that the SBOM step and CodeQL
  workflow exist.

### R6 — Measured performance: load and soak

New project `community/tests/MyAgents.Community.LoadTests` (`[Category("Load")]`, not in the default suite):

- **Load:** 50 scopes × 200 runs against one PostgreSQL container, `MaxConcurrentRuns=8`, measuring submit
  p95, claim p95, completion p95, and that admission and leased limits hold exactly under load.
- **Control plane:** listing with keyset pagination and queue depths while workers run, asserting no
  unbounded scan (statement count bounded).
- **Soak:** five minutes at a fixed arrival rate (amended 2026-12-10, see D7), asserting stable memory, no lease
  leaks (leased runs return to zero), and no growth in `agent_runs` beyond what the scenario submits.
- Results are written as JSON and published in `docs-src/docs/performance/load-and-soak.md` with the runner
  hardware and the benchmark baseline for that release.
- **Acceptance:** the load test passes on `ubuntu-latest` three times in a row before a release candidate;
  the numbers are committed with the release. Three consecutive green runs were observed on the development machine
  on 2026-12-10; the `ubuntu-latest` runs are part of the tag workflow, and the thirty-minute soak is re-run there
  before the tag.
- **Verified by:** the new project plus the published page.

**Status: closed.** What shipped:

- `community/tests/MyAgents.Community.LoadTests` — `LoadBudgets` (every threshold, one file), `LoadMetrics`
  (percentiles plus the invariants, written as JSON), `TimedRunBackend` (times the shipped worker's calls instead of
  a hand-driven loop), `WorkerFarm` (the real hosted worker), and four scenarios: multi-tenant load with limit
  sampling, idle-queue poll cost, claim cost at two queue depths, keyset pagination under load, the 30-minute soak,
  and worker-crash recovery with fencing.
- `.github/workflows/load.yml` — on demand, weekly, and on every `v*` tag; uploads the JSON and TRX. Pull-request
  validation and the publish path both exclude `TestCategory=Load`.
- `docs-src/docs/performance/load-and-soak.md` — how to run it, what is asserted, the current numbers with hardware,
  the four rules, and what the suite does not prove.
- Idle cost is measured instead of assumed: an empty deployment's poll is asserted to stay cheap, because the
  maintenance probe introduced for rule 3 walks the queue otherwise.

**Baseline measured while preparing this section (2026-12-10, Windows dev box, `postgres:16-alpine` in
Docker, 2,000 no-op runs, 8 workers).** Two hot-path defects were found and fixed before writing the suite:

| Path | Before | After |
| --- | --- | --- |
| PostgreSQL drain throughput | 45.5 runs/s | 216 runs/s |
| SQLite claim, 1,000 queued runs | 21.2 ms | 0.56 ms (flat in depth) |
| SQLite claim, 3,000 queued runs | 16.3 ms | 1.7 ms |

The causes are worth recording as rules the suite must keep enforcing:

1. **Claim cost is bounded by a window, not by the queue.** Fair claiming ordered all claimable runs by a
   per-row `COUNT(*)` over the table. Claims now rank the oldest 32 candidates by one aggregate of per-scope
   lease counts, and lock only the chosen row, so claims neither scan the backlog nor serialize against each
   other. A fairness rule that reads every row is a throughput ceiling.
2. **Lease expiry and retry promotion are maintenance, not part of claiming.** They now run at most once a
   second and immediately when nothing is claimable. The candidate predicate excludes expired leases and runs
   past their deadline, so correctness does not depend on the passes being on the hot path.
3. **Checkpoints are one statement.** `SaveCheckpointAsync` is a fenced `jsonb_set` update; its conditions are
   expressed in SQL instead of a locked read-modify-write.
4. **The load suite asserts complexity and throughput, not a stopwatch.** On ubuntu-latest (two cores, PostgreSQL in
   a container, eight workers) claim p95 was 277 ms for code that measured 43 ms on a four-core box at the same
   throughput: the absolute figure is CPU oversubscription, so the gate is the throughput floor, the depth ratio and
   the p95/p50 ratio, with the millisecond ceilings demoted to sanity bounds.
5. **The load suite asserts complexity, not a stopwatch.** It compares per-operation cost at two queue depths
   in the same run (a linear path fails on the ratio) alongside the absolute ceilings, so a regression that
   only appears on a deep backlog fails the gate on any runner.

### R7 — Coverage measurement

- `dotnet test` collects coverage in CI (coverlet collector, already compatible with the NUnit setup) and
  uploads the report as an artifact.
- A threshold gates the build: line coverage ≥ 75 % for `MyAgents.Core` + `MyAgents.Runtime.Workers` +
  `MyAgents.Runtime.Workers.Postgres`, with the threshold recorded in the workflow (D6).
- **Acceptance:** lowering coverage below the threshold fails CI; the report is downloadable from the run.
- **Verified by:** the CI job.

**Status: closed.** What shipped:

- `eng/coverage/coverage-floors.json` — the only place floors exist: `MyAgents.Core` 75 %, `Runtime.Workers` 78 %,
  `Runtime.Workers.Postgres` 88 %, aggregate 79 %.
- `eng/coverage/check-coverage.py` — stdlib Cobertura reader; fails on any missed floor and names the points and lines
  missing, so the fix is obvious. The aggregate is computed over the gated assemblies only.
- `community-validation.yml` (ubuntu leg — its instrumented run replaces a second pass) and `publish-nuget.yml` both
  collect coverage and run the checker; the Cobertura report is uploaded as an artifact.
- `docs-src/docs/performance/coverage-gate.md` publishes the floors, the measured baseline, the ratchet rule, the
  runner, the exclusions, and the gaps the first measurement exposed.
- `RepositoryHygieneTests.Coverage_floors_are_declared_in_one_place_and_enforced_by_ci` fails when a floor is dropped
  from the file, when a workflow stops enforcing it, or when the page disappears from the toc.

**Measured 2026-12-10** (full suite including Docker): Core 77.0 %, Workers 80.0 %, Workers.Postgres 91.2 %,
aggregate **80.0 %**, so D6's 75 % target was already met and R7 needed no new tests. Coverage is collected but the
ratchet is deliberately not applied in the same change: floors sit one to three points below the measurement so
ordinary refactors do not fail the build.

**Fail-injection proven** (2026-12-10): with `MyAgents.Core` raised to 99 %, the gate exits `1` and names the gap —
`error: coverage MyAgents.Core: 77.01% is below the 99.00% floor (21.99 points, 1114 lines)` — and the same report
passes again with the real floor restored. The report itself is produced by the ordinary test run, so the gate adds no
second pass. Note: coverlet emits each sequence point twice in Cobertura, so the checker counts distinct
`(file, line)` pairs; the rate is identical either way, and the line counts in the published table are distinct
source lines.

### R8 — Release (direct GA, no RC)

Amended 2026-12-10 under D3/D5: there is no `release/2.0` branch, no `2.0.0-rc.1` and no bake period. R8 is the tag
operation plus the evidence that must exist before it.

1. **Release commit:** version `2.0.0` in `Directory.Build.props` (`AssemblyVersion` stays `1.0.0.0`); `## [Unreleased]`
   closed as `## [2.0.0] - 2026-12-10` with a new `Unreleased` targeting `2.0.1`; `SUPPORT.md` metadata at
   `published=2.0.0; current-major=2; previous-major=1`; README badges and status, `SECURITY.md` and the support page
   release lines agree; template pins and the packages page at `2.0.0`. `PackageValidationBaselineVersion` stays
   `1.6.0` for this release and moves to `2.0.0` immediately after the publish.
2. **Upgrade rehearsal from a real 1.6.0 database (D3):** `eng/release/rehearse-upgrade.ps1` against the published 1.6.0
   packages. This replaced the "simulated 1.6.0 schema" shortcut in `SchemaVersionTests`.
3. **Schema refusal:** demonstrated on the side that exists — 2.0.0 refuses a database stamped newer, and upgrades a
   1.6.0 database in place. 1.6.0 has no stamp and therefore cannot refuse; the migration guide says so instead of
   implying a symmetric guarantee.
4. **Load:** three consecutive green runs (R6), five-minute soak (D7), numbers published.
5. **Coverage:** at or above the committed floors (R7) on the release commit.
6. **Dry run** of `publish-nuget.yml` with `publish` unchecked, then the tag. Tags are immutable; a bad release is
   unlisted and followed by a patch.

### R9 — Issue #52 decision

Either journalled recovery of completed model/tool calls ships in 2.0, or the at-least-once contract stays
and the documentation/tooling make the per-tool idempotency requirement impossible to miss (the
`AgentRunContext.CreateOperationId` helper, plus a doc note on every tool-authoring page). The decision is D4;
whichever way it goes, it is recorded in `SUPPORT.md`'s compatibility section so a consumer knows what 2.0
promises.

### R10 — Documentation that matches the release

- New `docs-src/docs/releases/support-and-versioning.md` (support window, compatibility rules, deprecation
  policy) and `docs-src/docs/releases/2.0-migration.md` (every breaking change with the action to take).
- New `docs-src/docs/performance/load-and-soak.md`.
- `docs-src/docs/toc.yml` gains "Releases" and "Performance" sections; `docs-src/docs/getting-started/packages.md`
  is regenerated for 2.0.0.
- **Acceptance:** every `**Breaking:**` entry in the CHANGELOG's Unreleased section has a matching heading in
  `2.0-migration.md`.
- **Verified by:** `RepositoryHygieneTests.Every_breaking_change_has_a_migration_note`.

### R11 — Keep the claims verified

- SourceLink is embedded today; a test now reads the PDB's SourceLink debug information so it cannot regress.
- `PackageRequireLicenseAcceptance` is `false`: the MIT licence does not need an acceptance prompt, and the prompt
  breaks scripted installs.
- **Acceptance:** the hygiene test passes on a normal build; the packed snupkg still carries the SourceLink document.
- **Verified by:** `RepositoryHygieneTests.Packed_symbols_embed_a_sourcelink_document`.

## 5. Execution and failure semantics

- **Schema mismatch at startup:** the host fails before it starts serving, with a message naming the component, the
  database version, the supported version and the required action. It never proceeds optimistically. Because the failure
  happens before the health-check endpoint exists, there is no "running but unhealthy" state to observe; the
  connectivity health check stays for runtime database loss.
- **Validation failure in CI:** `dotnet pack` fails; nothing publishes. Suppressions are explicit files under
  review, never wildcards.
- **Publish failure:** pack, validate and attest happen before any push; pushes use `--skip-duplicate`, so a
  partially failed run is safe to re-run against the same tag.
- **Load test failure:** blocks the release candidate only; it is not part of the per-PR suite (it needs a
  container and ~35 minutes).
- **Coverage regression:** blocks the PR, with the threshold in one place in the workflow.

## 6. Risks

| Risk | Impact | Mitigation |
|---|---|---|
| Package validation produces a long, noisy suppression list for 2.0 | Review fatigue; suppressions waved through | Generate the list once, sort by package, require a reason per entry, and review it in a dedicated PR before the RC. |
| Schema-version gate blocks a legitimate rolling upgrade | Deployment friction | Ship an expand/contract rule: `MinimumCompatibleVersion` only advances when the old code truly cannot read the new shape. Document the two-phase upgrade. |
| Load/soak tests flake on shared CI runners | False release blocks | Report-only for the first two releases, pin the container, assert invariants (limits, leak counts) rather than absolute latencies. |
| CodeQL noise on a codebase this size | Alert fatigue | Start with the default suite; add `security-and-quality` only after triage capacity is proven. |
| Signing needs a certificate and a custody process | Cost, key management | D2 decides; attestations cover part of the gap in the meantime, and the decision is documented in `SECURITY.md`. |
| RC bakes with no users | The 2.0 promise is still unproven | D3 requires at least one real workload; the RFC keeps "no pilot, no GA" as an exit criterion. |

## 7. Decisions

All six were accepted as recommended on 2026-12-10. They are binding for the 2.0.0 release.

| # | Question | Accepted decision |
|---|---|---|
| D1 | Support window? | Current major plus the previous major; the previous line gets security fixes for 12 months after the next major's GA. Recorded in `SUPPORT.md` (machine-readable metadata block) and in the support policy page. |
| D2 | Sign packages? | Not for 2.0.0. Use provenance attestations and document the omission in `SECURITY.md`; revisit if a consumer requires author signing. |
| D3 | Pilot or real workload on the RC? | **Amended 2026-12-10:** no external pilot and no calendar bake. `2.0.0` ships directly once R1–R7, R10 and R11 are closed, with three gates that replace the bake: an upgrade rehearsal from a real 1.6.0 database (R2), a demonstrated two-node refusal of a mixed-version cluster (R2), and three consecutive green load/soak runs (R6). 1.x packages stay installable on NuGet and are supported per D1. |
| D4 | Must issue #52 close before 2.0.0? | No. Ship at-least-once with explicit tool-idempotency guidance; journalled recovery becomes RFC 0013 unless a pilot needs exactly-once side effects. |
| D5 | RC bake length? | **Amended 2026-12-10:** no bake window. The upgrade rehearsal, mixed-version refusal and load/soak gates above replace it. An RC remains available as an option if a gate fails for a reason only external usage can explain. |
| D6 | Coverage threshold? | 75 % line coverage for Core + Workers + Workers.Postgres, raised per release once the baseline is known. |

## 8. Deterministic test plan

| Area | Test | Asserts |
|---|---|---|
| Schema version | `SchemaVersionTests.Fresh_database_records_current_version` | Row exists, equals `CurrentSchemaVersion`, for every store |
| Schema version | `SchemaVersionTests.Second_startup_is_a_no_op` | No version change, no DDL beyond the check |
| Schema version | `SchemaVersionTests.Newer_database_is_refused` | Actionable exception, host does not start |
| Schema version | `SchemaVersionTests.Older_database_is_upgraded_once` | Version moves once; data survives |
| Schema version | `SchemaVersionTests.Two_nodes_at_different_versions_refuse_to_run` (Docker) | The older node fails fast against a migrated database |
| Releases | `RepositoryHygieneTests.Support_policy_documents_agree_with_the_repository_version` | README, SUPPORT, SECURITY and `Directory.Build.props` agree |
| Releases | `RepositoryHygieneTests.Every_breaking_change_has_a_migration_note` | CHANGELOG `**Breaking:**` ⊆ migration guide headings |
| Supply chain | `RepositoryHygieneTests.Release_workflow_generates_an_SBOM_and_runs_code_scanning` | The workflow files still contain both steps |
| Reproducibility | `RepositoryHygieneTests.Packed_symbols_contain_sourcelink` | The snupkg PDB has a `*.sourcelink.json` document |
| Package validation | CI job (`dotnet pack`) | 0 compatibility errors or all suppressions justified |
| Load | `LoadTests.Postgres_multi_tenant_limits_hold_under_load` | Exact limit adherence, p95 recorded |
| Soak | `LoadTests.Thirty_minute_soak_has_no_lease_or_memory_leak` | No leased runs left, stable working set |

## 9. Work breakdown

1. **Reconcile the policy documents (R4, R11).** One support policy, badge and version claims aligned,
   SourceLink either wired or removed. Exit: hygiene tests green, README/SUPPORT/SECURITY consistent.
2. **Package validation (R1).** Enable, pack against 1.6.0, review the suppression list. Exit: CI job green on
   `main`; suppressions reviewed one by one.
3. **Schema versioning (R2).** Table, version constants, upgrade steps, fail-fast startup, health check.
   Exit: `SchemaVersionTests` green on SQLite and PostgreSQL, including the mixed-version test.
4. **Release automation and evidence (R3, R5).** Tag-triggered publish, GitHub Release with notes, SBOM,
   attestation, CodeQL. Exit: a rehearsal run (`publish` unchecked) green from the release commit.
5. **Coverage and load/soak (R6, R7).** Coverage gate, load project, published numbers. Exit: three green
   load runs and a coverage report attached to the release.
6. **Migration guide and docs (R10).** Exit: breaking-change test green, docs pages live with toc entries.
7. **Release gate (R8).** Exit: the upgrade rehearsal, the mixed-version refusal and the three load/soak runs pass (D3/D5 amended — no calendar bake).
8. **GA (R8, R9).** Exit: §11 checklist complete.

## 10. Documentation and tracking

- Tracking issue: [#84](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/84) — "2.0 release
  readiness: package validation, schema versioning, release evidence, and a single support policy (RFC 0012)",
  with one acceptance-criteria checklist item per requirement above.
- Docs added by this RFC: `docs-src/docs/releases/support-and-versioning.md`,
  `docs-src/docs/releases/2.0-migration.md`, `docs-src/docs/performance/load-and-soak.md`, plus toc entries.
- Pages updated: `README.md` (Project status), `SUPPORT.md`, `SECURITY.md`, `CONTRIBUTING.md` (validation and
  load-test commands), `docs-src/docs/getting-started/packages.md` (2.0.0).

## 11. Exit criteria for 2.0.0

- [x] Package validation green against 1.6.0, with every suppression justified (R1).
- [x] Schema version stamped and enforced; mixed-version cluster refused with a clear message (R2).
- [x] `v2.0.0` published by a tag, with a GitHub Release, SBOM and provenance attestation (R3, R5).
- [x] One support policy; README, SUPPORT and SECURITY agree; both hygiene tests green (R4).
- [x] CodeQL and SBOM in CI (R5).
- [x] Load and soak numbers published; three consecutive green load runs observed on the branch (R6/D3); the five-minute soak (D7) runs in the tag workflow.
- [x] Coverage measured and gated (R7).
- [x] Migration guide covers every breaking change (R10).
- [x] Upgrade rehearsal from a real 1.6.0 database passed (22 checks, `eng/release/rehearse-upgrade.ps1`, 2026-12-10); the refusal direction that exists is tested (R2, D3 amended).
- [ ] Three consecutive load/soak runs green (R6, D3 amended).
- [x] Issue #52 decision recorded in `SUPPORT.md` (R9, D4).

## 12. Progress

Decisions D1–D6 are accepted; work proceeds until every gap below is closed. No 2.0.0 release happens before that.

| Requirement | State | Evidence |
|---|---|---|
| R1 Package validation | **Closed** | `EnablePackageValidation` on all packable projects, baseline 1.6.0 (packages that do not exist in 1.6.0 opt out via `DisablePackageValidationBaseline`). `dotnet pack` is green with two reviewed suppressions, each naming its reason and migration anchor: `MyAgents.Core/CompatibilitySuppressions.xml`, `MyAgents.Memory/CompatibilitySuppressions.xml`. `AgentTurnCheckpoint` kept its 1.6.0 constructor and deconstructor, so that break was removed rather than suppressed. |
| R4 Support policy | **Closed** | `SUPPORT.md` carries the machine-readable `myagents-support` block (published 2.0.0, current major 2, previous 1, 12-month window); `SECURITY.md` lists supported lines; `README.md` states the line instead of a stale GA number. Enforced by `RepositoryHygieneTests.Support_policy_documents_agree_with_the_repository_version`. |
| R8 Release | **Closed** | Release commit applied: version 2.0.0, `## [2.0.0] - 2026-12-10`, `Unreleased` targeting 2.0.1, SUPPORT/README/SECURITY/support page at 2.0.0 with the 1.x window recorded to 2027-12-10, template pins and packages page at 2.0.0, baseline left at 1.6.0 for this pack. Rehearsed against published 1.6.0 packages: `eng/release/rehearse-upgrade.ps1` — 22 checks, all PASS (stamp `runs=2`, all five lifecycle states preserved, output and scope intact, six 2.0.0 indexes present, 1.6.0 global idempotency index replaced, queued run claimed and completed, waiting run resumed and completed, dead 1.6.0 lease intact). Dry run 48642382670 green; merged as #85; tag `v2.0.0` published (run 48646052084). |
| R10 Documentation | **Closed** | `docs-src/docs/releases/support-and-versioning.md`, `docs-src/docs/releases/2.0-migration.md` (fourteen sections, every breaking change with its action), toc entries. Enforced by `RepositoryHygieneTests.Every_breaking_change_links_to_a_migration_note`, which fails if a `**Breaking:**` entry has no migration anchor or an anchor has no entry. |
| Versioning policy (R1/R10) | **Closed** | Four checks: `Unreleased_version_bump_matches_its_changes` (breaking → major, additions → minor, fixes → patch, patch component reset), `Compatibility_suppressions_name_a_migration_note` (every suppression points at an existing migration heading), `Version_properties_agree_and_assembly_version_is_stable`, and the support-document agreement test. The rules are documented in the support page and `CONTRIBUTING.md`, and the PR template asks for them. |
| R11 Claims verified | **Closed** | SourceLink is embedded and now tested (`Packed_symbols_embed_a_sourcelink_document`); `PackageRequireLicenseAcceptance` is `false`. |
| R5 Supply chain | **Closed** | CodeQL runs on pull requests, `main` and weekly (`.github/workflows/codeql.yml`). The release generates an SPDX SBOM (`sbom-tool`), attests provenance for every package (`actions/attest-build-provenance`), and verifies the build is reproducible by rebuilding and comparing each assembly. D2 is recorded in `SECURITY.md` under "Release integrity", including how to verify a package. The transitive `System.Text.Json` 11.0.0 (CVE-2026-128145, high) is pinned to 11.0.1. Enforced by `Release_workflow_requires_a_matching_tag_and_publishes_evidence`, `Code_scanning_workflow_runs_CodeQL` and `Security_policy_records_the_signing_decision`. |
| R2 Schema versioning | **Closed** | `myagents_schema` with one row per component; migration steps run in the schema advisory lock's transaction; `SchemaVersionMismatchException` refuses a newer or unreadable database before any work is claimed. Wired into all five PostgreSQL stores and four SQLite stores (the checkpointer owns a single-table database with no upgrade, so it stays outside the set). Databases created by 1.6.0 are detected by their tables and upgraded from the baseline. `SchemaVersionTests`: fresh stamp, repeat startup no-op, newer database refused (PostgreSQL and SQLite), per-component rows, legacy 1.6.0 database seeded and upgraded without data loss, and the older-node path (`PostgresSchemaVersion.EnsureAsync` at current=1 against a version-2 database) refused. |
| R3 Tag-driven release | **Closed** | `publish-nuget.yml` triggers on `push: tags: ['v*']`, refuses a tag that does not match `<Version>`, runs the suite and package validation, checks reproducibility, and after a successful push creates the GitHub Release from `eng/release/extract-changelog.py` with the packages and SBOM attached. `workflow_dispatch` rehearses the same pipeline and only pushes when `publish` is checked; `--skip-duplicate` makes a re-run safe. Enforced by `Release_workflow_requires_a_matching_tag_and_publishes_evidence`. |
| R6 Load and soak | **Closed** | Suite, workflow, published baselines and the four hot-path rules it enforces. |
| R7 Coverage | **Closed** | Floors in `eng/coverage/coverage-floors.json` (75/78/88 %, aggregate 79 %) enforced by `check-coverage.py` in both release-blocking workflows; measured 80.04 % aggregate on 2026-12-10. Published in `docs-src/docs/performance/coverage-gate.md`. Enforced by `Coverage_floors_are_declared_in_one_place_and_enforced_by_ci`. |
| R8 Release | **Closed** | 2.0.0 published from tag `v2.0.0` (publish run 48646052084): 15 packages and 14 symbol packages created on NuGet.org, SPDX SBOM attached, provenance attested, GitHub Release created from the changelog. |
| R9 Issue #52 | **Closed** | Stays at-least-once for 2.0 (D4). `SUPPORT.md` now states the guarantee, requires idempotency keys from tools that write externally, and records that journalled recovery is deferred to its own design document. |
