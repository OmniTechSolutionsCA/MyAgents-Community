# RFC 0011: Pre-Release Defect Remediation

**Status:** In progress — 2026-12-10 (see §7)
**Goal:** resolve every known defect before the next release.

## 1. Problem

Three independent reviews of the code changed since v1.6.0 (`8fde8c8`), plus a concurrency test, found defects across the run backends, worker, chat runtime, HTTP control plane and hosting. Several are in the released 1.6.0. The PostgreSQL run backend is the most affected: its SQL uses wrong status codes in several places, so core lifecycle operations don't work.

The root cause is structural. Run-lifecycle semantics are only tested per backend, mostly against SQLite and InMemory. Nothing checks that PostgreSQL behaves the same way.

## 2. Goals and non-goals

**Goals**
- Fix every defect in §4 with a failing test first.
- Add a backend conformance suite: one set of lifecycle tests run against InMemory, SQLite and PostgreSQL, so the backends cannot drift apart again.

**Non-goals**
- New features.
- The 2.0 readiness items: package validation, schema versioning, CodeQL/SBOM, release process and support policy. Those get their own RFC.
- Issue #52 (journalled recovery of completed calls). That is a design investigation, not a defect.

## 3. Verification legend

- **T**: reproduced by a failing test.
- **C**: confirmed by reading the exact code path during triage.
- **R**: reported by a reviewer with file/line evidence, not yet independently confirmed.

Each item must reach **T** before it is fixed.

PostgreSQL status codes (`AgentRunStatus`): 0 Queued, 1 Leased, 2 WaitingForInput, 3 RetryScheduled, 4 Succeeded, 5 Failed, 6 Cancelled, 7 DeadlineExceeded.

## 4. Defect register

### 4.1 PostgreSQL run backend (`PostgresAgentRunBackend.cs`)

| ID | Sev | Ver | Defect | In 1.6.0 |
|---|---|---|---|---|
| P1 | Critical | C | `ResumeAsync` matches `status = 3` (:645), but waiting runs are 2. Resume never succeeds, so human-in-the-loop runs stay stuck. | Yes |
| P2 | Critical | C | Admission counts `status IN (0,1,3,4)` (:123). That includes Succeeded and excludes WaitingForInput, so after N successes a scope rejects every submit. | Yes |
| P3 | High | C | `RetryAsync` (:660) always requeues. It ignores `MaxAttempts` and `Retryable` and records no failure, so a failing handler retries forever. A reclaimed expired lease (:426) does not count a failure. | Yes |
| P4 | High | R | Cancelling a Leased run marks it Cancelled immediately and keeps the fencing token. Complete, Fail, Retry and WaitForInput update by token only, so they overwrite Cancelled. Renew never reports a cancellation request. Read-then-write updates can lose a concurrent cancel. | Yes |
| P5 | High | C | `CancelAsync` and `CancelBatchAsync` use `IN (0,1,3)` (:755, :346), so they skip WaitingForInput. | Yes |
| P6 | High | R | The leased-run limit can be exceeded. The claim counts leases under READ COMMITTED, so concurrent claimers both pass. | Yes |
| P7 | High | R | The outstanding-run limit is not atomic: count and insert run in separate statements (:120-166). | Yes |
| P8 | Medium | R | Queue depths report `status = 4` (Succeeded) as waiting (:274). | Yes |
| P9 | Medium | R | JSON patches use PascalCase paths (`{CheckpointJson}`, `{Status}`), while the shipped serializers write camelCase. This leaves duplicate keys, and the stale one wins on read. Checkpoints can be lost, and batch-cancelled runs read back as Queued. | Yes |
| P10 | Medium | R | Deadlines are not enforced on claim, renew or complete; only waiting runs expire. Diverges from InMemory and SQLite. | Yes |
| P11 | Medium | R | A non-UTC `Deadline` (and the `now` argument of `ExpireWaitingRunsAsync`) is passed to Npgsql unconverted. Believed to throw for offsets other than zero. | Yes |
| P12 | Low | R | `RenewLeaseAsync` updates the column but not the JSON record, so `LeaseExpiresAt` reads stale. | Yes |
| P13 | Low | R | Complete, Fail and WaitForInput accept an expired lease that has not yet been reclaimed. | Yes |
| P14 | Low | R | Runs with no scope bypass both limits. InMemory and SQLite treat no scope as its own group. | Yes |
| P15 | Low | R | `GetBatchRunsAsync` orders by `created_at` only, so ties come back in arbitrary order. | Yes |
| P16 | Low | R | `ix_agent_runs_waiting_deadline` is filtered on `status = 3`, so it never covers waiting runs. The same applies to SQLite. | Yes |
| P17 | Low | R | `WaitForNotificationAsync` LISTENs on every call, so a notification sent in the gap is missed and the worker waits for the full timeout. | Yes |
| P18 | Medium | T | Concurrent `EnsureSchemaAsync` fails with `23505` on the catalog. This affects every PostgreSQL package (runs, schedules, rate limiter, approvals, pgvector memory). **Fixed** with a shared advisory lock (`eng/Shared/PostgresSchemaLock.cs`). Covered by `PostgresSchemaConcurrencyTests`. | Yes |

### 4.2 Cross-backend and in-memory

| ID | Sev | Ver | Defect |
|---|---|---|---|
| B1 | High | C | `InMemoryAgentRunBackend` has no filtered `ClaimAsync`. Handler filters are ignored, so workers fail other handlers' runs permanently. A tenant-scoped claim throws `NotSupportedException`. |
| B2 | High | R | Per-tenant `MaxLeasedRuns` is never resolved by SQLite or PostgreSQL; only the global limit is applied. |
| B3 | Medium | C | Replaying a `DeadlineExceeded` run copies the original, already-past `Deadline`, so the replay expires without running. RFC 0009 §4.3 does not list `Deadline` among the copied fields. |
| B4 | Low | R | In-memory claim resolves quotas outside the lock. A scope that appears in between is checked against the global limit. |
| B5 | Medium | R | Batch IDs are not tenant-scoped. A tenant can submit into another tenant's batch, and the unscoped batch report and cancel then include or cancel those runs. |
| B6 | Low | R | SQLite `ExpireWaitingRunsAsync` uses `DateTimeOffset.UtcNow`, not the `TimeProvider`, and patches a PascalCase JSON key. |

### 4.3 Worker and chat runtime

| ID | Sev | Ver | Defect |
|---|---|---|---|
| W1 | High | C | `InvokeStreamingAsync` enforces no execution budget (duration, tokens or tool calls). RFC 0004 requires it. In 1.6.0. |
| W2 | Medium | R | Budget counters reset when a turn resumes after approval, and the approved call itself skips the tool-call check. |
| W3 | Medium | C | A handler's own `OperationCanceledException` (for example an `HttpClient` timeout) becomes a permanent `Failed`, skipping retries. |
| W4 | Medium | C | Execution cancelled by the run's deadline is recorded with `CompleteAsync` (Succeeded) rather than `DeadlineExceeded`. |
| W5 | Low | R | A handler that finishes after host shutdown starts has its result discarded, so the run executes again after lease expiry. |

### 4.4 HTTP control plane and hosting

| ID | Sev | Ver | Defect |
|---|---|---|---|
| H1 | Medium | R | A tenant ID the context rejects (for example one containing `:`) throws outside the `try` block, so every endpoint returns a 500. A throwing `TenantResolver` does the same. |
| H2 | Low | R | `/runs/{id}/resume` accepts invalid JSON. The run then burns its retry attempts instead of the caller getting a 400. |
| H3 | Low | R | When the backend has no control plane, list, depths and replay return 500 instead of failing at startup or returning 501. |
| H4 | Low | R | `status=42` binds to an undefined `AgentRunStatus` instead of returning 400. |
| A1 | Low | R | `AddMyAgentsAspire` has five problems: the section name is read before `configure` runs; unparsable booleans and integers are silently ignored; the data source is never disposed; it is registered with `AddSingleton` rather than `TryAdd`; and calling the method twice duplicates registrations. |
| A2 | Low | R | The AspireAgents sample builds JSON by string interpolation. |

### 4.5 SQLite stores (moved packages; defects predate the move)

| ID | Sev | Ver | Defect |
|---|---|---|---|
| S1 | Medium | R | `SqliteMemoryStore` with `Data Source=:memory:` opens a new connection per operation, so each sees an empty database. |
| S2 | Medium | R | `SqliteMemoryStore` updates its cache outside the DB lock, so concurrent Set/Clear can leave cache and DB disagreeing. |
| S3 | Low | R | `SqliteMemoryStore.VectorSearchAsync(maxResults: 0)` throws, and negative values throw from the constructor. |
| S4 | Low | R | `SqliteCheckpointer` interpolates `tableName` and `databasePath` unvalidated, leaks the connection if setup fails, and `Dispose` races in-flight operations. |

## 5. Decisions

| # | Question | Recommendation |
|---|---|---|
| D1 | Tenant-scope batches (B5)? | Yes. Batch lookups and cancels filter by `(scope_key, batch_id)`. `TenantScopedRunBackend` implements the batch interfaces for its tenant. |
| D2 | Replay deadline (B3)? | Keep the original window: new deadline = replay time + (original `Deadline` − original `CreatedAt`). |
| D3 | Result finishing during shutdown (W5)? | Persist it (Complete, Fail or WaitForInput) using a short grace token, rather than discard it. |
| D4 | Rolling upgrade from 1.6.0 PostgreSQL? | All nodes upgrade together; document it. 1.6.0 PostgreSQL is not lifecycle-correct (P1–P7), so mixed clusters should not be supported. |
| D5 | Budgets across resume (W2)? | Persist the counters in the turn checkpoint (additive fields). |
| D6 | Unscoped runs and limits (P14)? | Follow InMemory and SQLite: no scope is its own group. |

## 6. Plan

1. **Conformance suite (tests first).** An abstract NUnit fixture covering:
   - submit, claim (filtered and tenant), renew, checkpoint, complete, fail, retry up to `MaxAttempts`, and wait/resume;
   - cancel in every state, deadlines, admission and leased limits (global and per-tenant, sequential and concurrent);
   - queue depths, batches and replay.

   Concrete subclasses run it on InMemory, SQLite and PostgreSQL (Docker). It is expected to be red on P1–P17, B1–B4 and B6.
2. **PostgreSQL rework.** Each mutation becomes a single transaction that locks the row (`SELECT … FOR UPDATE`), applies the shared transition, and writes the column and the JSON record together, mirroring SQLite. Admission and leased-limit checks serialize per scope (`pg_advisory_xact_lock(hashtext(scope))`). Statuses are referenced by name, never by literal number.
3. **In-memory and SQLite:** B1, B2, B4 and B6.
4. **Worker and runtime:** W1–W5, with tests for streaming budgets, resume budgets, handler cancellation, deadline cancellation and shutdown.
5. **HTTP and hosting:** H1–H4, A1, A2 and B5.
6. **SQLite stores:** S1–S4.
7. **Verification:** Release build with 0 warnings; the full suite, including Docker, green 3 times in a row; and package validation against 1.6.0 reviewed.

## 7. Progress

Verification follows §3: an item is only closed when a test reproduces it and then passes.

| Item | State | Evidence |
|---|---|---|
| P1–P16, P18 | Closed | `AgentRunBackendConformanceTests` (§6.1) on InMemory, SQLite and PostgreSQL, plus `PostgresSchemaConcurrencyTests` |
| P17 | Closed | `PostgresAgentRunBackendConformanceTests.Notification_sent_between_waits_is_observed_immediately` (one long-lived `LISTEN`; queued notifications wake the wait) |
| B1–B4, B6 | Closed | Conformance suite (`Claim_honors_the_handler_filter`, `Claim_honors_the_scope_filter`, `Leased_limit_is_resolved_per_tenant`, `Replay_of_a_deadline_exceeded_run_gets_a_usable_deadline`) and `SqliteAgentRunBackend_ExpireWaitingRunsAsync_uses_the_injected_clock_and_rewrites_the_record` |
| B5 | Closed | `Batch_lookups_and_cancels_are_scoped_to_one_tenant` (conformance) and `Tenant_backend_batches_are_scoped_to_its_tenant` |
| W1 | Closed | `Streaming_turn_enforces_the_tool_call_budget`, `Streaming_turn_enforces_the_token_budget` |
| W2 | Closed | `Suspended_turn_resumes_with_its_budget_counters_and_the_approved_call_counts` |
| W3 | Closed | `Handler_that_cancels_itself_is_retried` |
| W4 | Closed | `Run_cancelled_by_its_deadline_is_recorded_as_DeadlineExceeded` |
| W5 | Closed | `Result_finishing_during_shutdown_is_persisted` |
| H1–H4 | Closed | `Invalid_tenant_id_returns_400_instead_of_500`, `Throwing_tenant_resolver_returns_400_instead_of_500`, `Malformed_resume_payload_returns_400_and_leaves_the_run_waiting`, `Undefined_status_filter_returns_400`, `Backend_without_a_control_plane_returns_501` |
| A1 | Closed | `AddMyAgentsAspire_rejects_unparsable_configuration_values`, `AddMyAgentsAspire_binds_the_section_named_by_configure`, `AddMyAgentsAspire_is_idempotent` |
| A2 | Closed | `community/samples/AspireAgents/Program.cs` serializes its handler output |
| S1–S4 | Closed | `SqliteStoreRemediationTests` (shared in-memory database, cache/DB consistency, non-positive vector limit, table-name validation, dispose semantics) |

Every register item is now reproduced by a test that passes. Decisions D1–D6 are implemented as recommended.

### Notes

- **P4 semantics:** a leased run is never moved to `Cancelled` behind its worker's back. `RenewLeaseAsync` reports
  `CancellationRequested`, and the worker's `CompleteAsync`/`FailAsync`/`WaitForInputAsync` ends the run as `Cancelled`.
  SQLite and InMemory already behaved this way; PostgreSQL now matches.
- **Batch scope:** `IAgentRunBatchCatalog` and `IAgentRunBatchController` gained scope-aware overloads (defaulting to
  `NotSupportedException` so an unaware backend fails closed), and `TenantScopedRunBackend` implements both.
- **Shared transitions:** PostgreSQL mirrors the SQLite transition helpers rather than sharing a type, to avoid a larger
  public API change in `MyAgents.Core`. Extracting them into one internal helper compiled into both packages is the
  follow-up.
- **Replay clock:** `TenantScopedRunBackend` has no `TimeProvider`, so its replay anchors on `DateTimeOffset.UtcNow`. Give
  it an optional clock when the decorator is next touched.
