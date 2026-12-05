---
name: design-first-tdd
description: >-
  Repeatable design-first and TDD workflow for non-trivial features and
  architectural units of work in MyAgents Community. Use before implementing
  any new capability, runtime contract, or cross-package change to draft an
  RFC with verified codebase constraints, link requirements (GitHub Issue +
  docs-src), write deterministic TDD tests first, and verify build, tests,
  and public API baselines.
---

# Design-First & TDD Workflow (MyAgents Community)

Use this skill for any non-trivial feature or architectural unit of work before writing production code. (Trivial bug fixes and doc-only edits do not require an RFC.)

## Phase 1 — Design Document (RFC)

1. Check `design/` for the next sequential RFC number (`NNNN`).
2. Inspect the live codebase **before** writing the RFC. Every platform constraint must cite an exact file path and line range — never assume an interface, hook, or behavior exists.
3. Create `design/NNNN-<slug>.md` with these sections:
   - **Header metadata:** Status (`Proposed`), Target packages, Location (`design/`).
   - **1. Problem:** Concrete gap, goals, and explicit out-of-scope items.
   - **2. Verified platform constraints:** Numbered list with exact file/line references checked against the current commit.
   - **3. Proposed contracts:** Provider-neutral, NativeAOT-safe types (`MyAgents.Core` stays free of external runtime/provider coupling). Follow one top-level type per file.
   - **4. Execution & failure semantics:** Happy path, suspend/resume or retry path, failure/journal boundaries, and external idempotency notes where applicable.
   - **5. Risks & mitigations:** Concrete failure modes (serialization fidelity, concurrency, payload size, etc.).
   - **6. Deterministic test plan:** Specific NUnit test cases using `MyAgents.Testing` doubles (no live models or external services).

## Phase 2 — Requirements & Visibility

1. **GitHub Issue:**
   - Check existing open issues (`gh issue list`) to avoid duplicates.
   - Open a tracking issue (`gh issue create --label enhancement`) with context, acceptance criteria, and a link to `design/NNNN-<slug>.md`, or cross-reference an existing investigation issue.
2. **GitHub Pages (`docs-src/`):**
   - For user-facing capabilities, add or update the relevant page under `docs-src/docs/<area>/<slug>.md` and register it in `docs-src/docs/toc.yml`.

## Phase 3 — TDD Tests First

**Do not write production code yet.**

1. Add deterministic NUnit tests in `community/tests/MyAgents.Community.Tests/` encoding every acceptance criterion and edge case from Phase 1's test plan.
2. Use `MyAgents.Testing` doubles or scripted in-memory `IChatClient` / `IToolApprovalPolicy` fakes — never live model endpoints.
3. Confirm the tests fail (or fail to compile against the new contracts) for the expected reason before proceeding to Phase 4.

## Phase 4 — Implement, Baseline & Verify

1. **Implement** the contracts and runtime/worker changes to turn the Phase 3 tests green:
   - One independently meaningful top-level type per file (file name matches primary type).
   - Preserve architectural layer boundaries (`MyAgents.Core` remains provider-neutral).
   - Keep serialization NativeAOT-safe (`JsonTypeInfo<T>` / `JsonEncodedText`, no reflection-based anonymous-type serialization).
2. **Update Public API Baselines** for any intentional public API additions/changes:
   - Update affected files in `community/tests/MyAgents.Community.Tests/Baselines/*.approved.txt`.
   - Verify `PublicApiApprovalTests` passes with zero unexpected diffs.
3. **Full Release Verification:**
   ```powershell
   dotnet build MyAgents.Community.slnx --no-restore -c Release
   dotnet test MyAgents.Community.slnx --no-build -c Release
   ```
   - Must pass with **0 warnings** (`TreatWarningsAsErrors` and `EnforceCodeStyleInBuild` are enabled) and **0 test failures**.
4. Update the RFC header status from `Proposed` to `Implemented` once merged/complete.

## Phase 5 — Branch, Commit & PR

1. Create a dedicated feature branch (e.g., `feat/<slug>` or `fix/<slug>`).
2. Stage and commit the RFC, docs, tests, implementation, and updated API baselines with a clear, descriptive commit message referencing the tracking issue.
3. Push the branch and open a pull request against `main` linking the tracking issue (e.g., `Closes #NN`) and summarizing verification results.
