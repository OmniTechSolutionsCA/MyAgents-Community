# Load and Soak

The load suite answers two questions a unit test cannot: how much work the durable-run pipeline does per second on a
real server, and whether a long run leaks leases, rows or memory. It is a release gate (RFC 0012 R6), not a
micro-benchmark: the handler is a no-op, so the numbers describe the framework — admission, claiming, leasing,
completion, pagination — and never a model provider's latency.

## Running it

```powershell
# Load, control plane and crash recovery (about two minutes at the default sizes)
dotnet test community/tests/MyAgents.Community.LoadTests -c Release `
  --filter "TestCategory=Load&FullyQualifiedName!~Soak"

# The soak (five minutes by default)
dotnet test community/tests/MyAgents.Community.LoadTests -c Release `
  --filter "FullyQualifiedName~SoakTests"
```

Docker is required: each scenario creates its own database in one `postgres:16-alpine` container, so a soak never
inherits another scenario's backlog. The CI workflow `.github/workflows/load.yml` runs both on every release tag and
weekly; pull requests skip them (`TestCategory!=Load`).

The soak window is **five minutes**. A longer window is a decision, not a default: run
`workflow_dispatch` with `soak_minutes: 30` when a leak is suspected or before a major release. The shortened window
is an accepted risk — recorded in RFC 0012 — that a leak slower than five minutes of steady load is not detected by
the gate.

Scenario size and thresholds are environment-overridable for local work (`MYAGENTS_LOAD_SCOPES`,
`MYAGENTS_LOAD_RUNS_PER_SCOPE`, `MYAGENTS_SOAK_MINUTES`, `MYAGENTS_SOAK_RUNS_PER_SECOND`,
`MYAGENTS_CLAIM_DEPTH_P50_FLOOR_MS`, `MYAGENTS_CLAIM_DEPTH_HEADROOM_MS`); every threshold lives in `LoadBudgets.cs`
and elsewhere nowhere.

## What is asserted

| Scenario | Asserts |
| :--- | :--- |
| Multi-tenant load — 50 scopes × 200 runs, 8 concurrent runs per worker | every run completes; each runs exactly once; the per-scope leased limit is never exceeded (sampled round-robin while the queue drains); submit/claim/complete p95 within budget; no run is left leased; the database holds exactly the submitted rows in a success state |
| Idle queue | a poll that finds no work stays cheap — an empty deployment must not scan the backlog |
| Claim cost vs queue depth | the same claim is measured at 200 and 2 000 queued runs in one run; a path that scans or sorts the queue fails on the ratio long before any latency ceiling; a host-relative sanity bound catches an absolute regression without failing a uniformly slow host |
| Control plane under load | pages walked with the keyset cursor while workers drain return every run exactly once, never a run that was not submitted, with page p95 within budget |
| Soak — five minutes at a fixed arrival rate | no run executes twice, every accepted run completes, no row exists beyond what was submitted, no lease survives the drain, managed memory in the second half stays within the first half's budget |
| Worker crash | a run claimed by a worker that disappears is claimed again after the lease expires, completes once, and the dead worker's stale lease cannot write a result |

## Published numbers

Two machines, same commit, so the difference between them is visible instead of averaged away.

**`ubuntu-latest` (GitHub Actions, 4 logical CPUs, PostgreSQL 16 in Docker, `MaxConcurrentRuns=8`)** — the release gate,
run 48654597665 on `main`:

| Scenario | Throughput | submit p95 | claim p50 / p95 | complete p95 | notes |
| :--- | ---: | ---: | ---: | ---: | :--- |
| 10 000 runs, 50 scopes, per-scope leased limit 4 | **83 runs/s** | 0.8 ms | 51 / 274 ms | 9.7 ms | every run completed once, limits never exceeded |
| Control plane, 2 000 runs while draining | 4 032 pages | 1.0 ms page submit | — | — | page p95 **6.5 ms**, every run seen exactly once |
| Idle queue, 8 workers | — | — | — | — | poll p95 within budget; no backlog scan |
| Worker crash mid-run | — | — | — | — | recovered once; stale lease cannot complete |
| Soak, 20 runs/s for 5 minutes | 6 000 runs | 2.7 ms | 2.7 / 5.1 ms | 3.4 ms | heap 2.2 → 3.4 MiB, zero leases left, exact row accounting |

**Development machine (Windows 11, 4 cores visible to Docker, 7.8 GiB)** for comparison:

| Scenario | Throughput | submit p95 | claim p50 / p95 | complete p95 |
| :--- | ---: | ---: | ---: | ---: |
| 10 000 runs, 50 scopes | 95 runs/s | 2.4 ms | 20 / 43 ms | 8.7 ms |
| Control plane walk | — | — | — | page p95 4.9 ms |
| Idle queue, 8 workers | — | — | — | poll p95 6.5 ms |

Read the columns as the cost of the framework's own lifecycle, not as agent throughput: each run is roughly eleven
statements (claim, lock, update, complete, commit), so the ceiling is set by round trips per run and by how many cores
the database has to itself, not by scans. The soak holds its arrival rate easily; the 10 000-run drain is the CPU-bound
case and the one that grew fastest in the past.

## Why the shape is asserted, not just the milliseconds

While preparing this suite, two queue paths were found that scanned or sorted the whole backlog per claim, and one
that locked the whole fairness window. They were fixed, and the rules that came out of it are what the suite keeps
enforcing:

1. **Claim cost is bounded by a window, not by the queue.** Fair claiming ordered every claimable run by a per-row
   `COUNT(*)` over the table. Claims now rank the oldest 32 candidates by one aggregate of per-scope lease counts, and
   lock only the chosen row, so claims neither scan the backlog nor serialize against each other.
2. **Dispatch is index-ordered.** Fresh submissions and promoted retries have their own partial indexes, so the
   candidate window is two ordered index scans instead of a filtered sort of the whole queue.
3. **Lease expiry and retry promotion are maintenance, not part of claiming.** They run at most once a second and,
   when the queue looks empty, only if one indexed probe says they have work.
4. **Checkpoints are one statement.** `SaveCheckpointAsync` is a fenced `jsonb_set` update rather than a locked
   read-modify-write, because it runs every tool round.

A latency ceiling alone would have let all four regressions through on a fast machine with a short queue; the
depth-ratio check fails them on any machine.

### What gates, and what is a sanity bound

Absolute latency on a shared runner is dominated by CPU oversubscription, not by the code: on 2026-12-10 the same
commit measured claim p95 **43 ms** on a four-core development machine and **277 ms** on the two-core `ubuntu-latest`
runner, at the same throughput (95 vs 86 runs/s), with PostgreSQL in a container competing for both cores. The
hardware-independent checks therefore carry the gate:

| Check | Hardware independent | Gate |
| :--- | :--- | :--- |
| Every run completes, executes once, limits hold, no lease survives | yes | yes |
| Claim cost at 200 vs 2 000 queued runs (ratio ≤ 3) | yes | yes |
| Deep-claim sanity bound (max of 5 ms floor and shallow median + 5 ms headroom) | no | sanity only |
| Throughput floor (40 runs/s) | calibrated per release | yes |
| p95 ≤ 25 × p50 for claims and completions | yes | yes |
| Pages cover every run exactly once | yes | yes |
| Absolute p95 ceilings (claim ≤ 1 s, complete ≤ 250 ms, page ≤ 500 ms, idle poll ≤ 100 ms) | no | sanity only |

### When a ceiling fails

A ceiling failure is one of two things: a regression, or a runner that was busy with something else. Re-run on an
idle machine before touching `LoadBudgets.cs`; if the number reproduces, it is a regression and the four rules above
tell you where to look. The structural checks (depth ratio, exact limit adherence, completeness, page coverage) do not
have this problem — they fail only when the behaviour changed, which is why they carry the gate's weight.

## What this suite does not prove

- **Model and tool latency.** The handler is synthetic. End-to-end agent latency is dominated by the provider.
- **Multiple hosts.** The container is local; network partitions and cross-host clock skew are out of scope.
- **Production storage.** A container filesystem is not your volume, and WAL settings are the image defaults.
- **Exactly-once side effects.** Delivery is at-least-once by design (see [the delivery guarantee](../releases/support-and-versioning.md)).
  The crash scenario proves the *lease* is recovered and fenced, not that a tool with external effects ran once.
