# RFC 0019 — Execution environment state: durable binding of sandboxes to agent runs

- **Status:** Proposed
- **Tracking issue:** [#104](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/104); prerequisite bug [#103](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/103) shipped in 2.3.0
- **Target release:** 2.4.0 (additive; no breaking change)
- **Scope:** `MyAgents.Core` contracts, `MyAgents.Runtime.Workers` coordination, `MyAgents.Runtime.Workers.Sqlite` and
  `MyAgents.Runtime.Workers.Postgres` stores, `MyAgents.Testing` doubles
- **Related:** [RFC 0002, durable mid-turn checkpointing](0002-durable-mid-turn-checkpointing.md),
  [RFC 0013, replay-safe turns](0013-replay-safe-turns.md),
  [RFC 0020, portable environment operations](0020-portable-environment-operations.md)

## 1. Problem

MAC makes **agent state** durable: the run (lease, fencing token, `CheckpointJson`), the turn (`AgentTurnCheckpoint`:
transcript, completed rounds, pending approval, budgets, tool journal) and the workflow (`WorkflowSnapshot`). It does
not make the **environment the agent's tools act on** durable: the filesystem, installed packages, and processes of a
sandbox, container, or workspace that a coding or data agent mutates across tool rounds.

When a durable run that uses a sandbox crashes or suspends, MAC today resumes the conversation correctly. It has no
record of which sandbox the run was using, what state that sandbox was in at the checkpoint, or whether it still
exists. A resumed turn therefore either starts in a fresh environment (the transcript claims files exist that do not) or
the application hand-rolls a side table of sandbox IDs with none of MAC's fencing, retry, or cleanup semantics.

Sandbox and workspace providers commonly persist environment state themselves, for example by pausing an environment
with its memory kept or by snapshotting its workspace so new environments can start from it. They do not persist agent
state. The two layers are complementary; what is missing is the **link** between them, made with the same durability
guarantees MAC gives agent state.

## 2. Goals

1. First-class, provider-neutral contracts for an execution environment bound to a durable run or workflow session.
2. **Consistent pairing at committed boundaries**: when an agent checkpoint references an environment capture, resume
   that exact capture without a distributed transaction, or fail explicitly if it is unavailable. Between committed
   boundaries, the configured recovery mode defines whether MAC reattaches to the live environment or restores the last
   capture.
3. **Pluggable persistence**: the binding records live in a store the user chooses by implementing one interface.
   MAC ships in-memory, SQLite and PostgreSQL stores. The store may differ from the run backend.
4. Lifecycle tied to run states: suspend on `WaitingForInput`, release on terminal states, reclaim orphans.
5. Lease fencing: a worker that lost its lease cannot release, capture into, or overwrite the binding of an environment
   the new owner adopted.
6. Deterministic tests with a fake provider; no live sandbox in the suite.

## 3. Non-goals

- **MAC does not store environment contents.** VM memory images and workspace archives stay in the provider. MAC stores
  references (provider handle, snapshot ID) and small metadata. A user-chosen artifact store for providers that return
  bytes is deferred (§10).
- **Environment operations are specified separately.** This RFC covers the durable binding only. The portable
  command and file API that tools use inside an environment (`ICommandRunner`, `IEnvironmentFileSystem`, durable jobs,
  the isolation gate, and built-in tools) is [RFC 0020](0020-portable-environment-operations.md). Until it ships, tools
  reach provider-native operations through the handle or `IExecutionEnvironment.GetService`.
- **No generic exactly-once side effects.** The contract stays at-least-once (RFC 0013 §3). Capture policies, resumable
  command jobs, and tool-level idempotency or transactions improve recovery in different ways, but this RFC does not
  atomically commit arbitrary tool effects with the agent checkpoint (§6).
- **No provider in the Community core.** Concrete providers (Docker, local directory, hosted sandboxes) are separate optional
  packages; see open question Q1.
- Non-durable `WorkflowHost` runs outside a worker. They can adopt the same contracts later via `SessionId`.

## 4. Verified platform constraints

Checked against `main` at `f97b863`.

1. **Checkpoints already reach one decoratable sink.** `ChatClientRuntime` hands every checkpoint to
   `ITurnCheckpointSink.SaveAsync` (`MyAgents.Core/Execution/ITurnCheckpointSink.cs:8-17`). The durable chat worker's
   sink is `RunContextCheckpointSink` (`MyAgents.Runtime.Workers/ChatAgentRunHandler.cs:120-144`), registered per turn
   through `AgentTurnContext.Capabilities` (`ChatAgentRunHandler.cs:99`; `MyAgents.Core/Agents/AgentTurnContext.cs:23`).
   Environment capture can therefore be done by decorating the sink in `MyAgents.Runtime.Workers` without changing the
   tool loop.
2. **The sink cannot tell checkpoint kinds apart today.** It receives three kinds through the same call: the RFC 0013
   intent flush before tools run (`ChatClientRuntime.cs:918-930`, called at `:230` and `:423`), the round-boundary
   checkpoint (`:264`, `:457`, `:1164`), and the approval suspension (`:252`, `:445`, `:1147`). All are built by
   `CreateCheckpoint` (`:1277`) and carry no field naming their kind. Capturing an environment on an intent flush would
   snapshot mid-round state, so the runtime must stamp the kind (§5.4).
3. **`AgentTurnCheckpoint` grows additively through `init` properties.** `ReducedToolCallIds` was added that way
   (`MyAgents.Core/Execution/AgentTurnCheckpoint.cs:46`) without a constructor change, which keeps the 1.6.0 and 2.0.0
   constructor and deconstruction shapes (`:52-115`) intact.
4. **Tools already get ambient per-call context.** `AgentToolContext` is an `AsyncLocal` pushed around each tool
   invocation (`MyAgents.Core/Tools/AgentToolContext.cs:38-55`; pushed at `ChatClientRuntime.cs:976-982`) and carries
   `OperationId = "{SessionId}:{CallId}"`. A handler-level `AsyncLocal` set around `session.InvokeAsync`
   (`ChatAgentRunHandler.cs:95`) flows into every tool call of that turn.
5. **Terminal transitions happen outside the worker too.** The worker completes, fails, retries, or suspends a run in
   `AgentRunWorkerService.ExecuteLeaseAsync` (`MyAgents.Runtime.Workers/AgentRunWorkerService.cs:124-300`), but
   `IAgentRunBackend.CancelAsync` cancels **unleased** runs (`MyAgents.Core/Execution/IAgentRunBackend.cs:98-101`),
   including runs parked in `WaitingForInput`. Releasing environments only from the worker would leak them; a reaper
   that reconciles against `IAgentRunBackend.GetAsync` (`:26-28`) is required.
6. **Lease loss is silent to the handler's caller.** On `LeaseLost` the worker returns without a transition
   (`AgentRunWorkerService.cs:183-184`, `:242-243`). The binding store must enforce fencing itself, or a stale worker
   could release an environment the new owner is using.
7. **Durable stores version their schema.** `SqliteAgentRunBackend` and `PostgresAgentRunBackend` declare
   `CurrentSchemaVersion = 2` / `MinimumCompatibleSchemaVersion = 1` (`SqliteAgentRunBackend.cs:29-32`,
   `PostgresAgentRunBackend.cs:104-107`) and call the shared `eng/Shared/SqliteSchemaVersion.cs` /
   `PostgresSchemaVersion` helpers. New tables must follow the same pattern.
8. **In-memory implementations already ship in Core** (`InMemoryRunTraceSink.cs`,
   `InMemoryAgentTenantQuotaProvider.cs` under `MyAgents.Core/Execution`), while the in-memory run backend lives in
   `MyAgents.Testing` (`InMemoryAgentRunBackend.cs:9`). Backend conformance suites exist per store
   (`community/tests/MyAgents.Community.Tests/Conformance/`).
9. **Workflow snapshots have no environment field.** `WorkflowSnapshot` (`MyAgents.Core/Workflows/WorkflowSnapshot.cs:25-36`)
   carries state JSON and pending HITL input; `WorkflowAgentRunHandler` persists it as the run's checkpoint
   (`WorkflowAgentRunHandler.cs:72`).
10. **Provider capabilities vary and cannot be assumed.** Providers differ in whether they can pause with memory kept,
    snapshot only part of the filesystem, restore a snapshot into a live environment or only into a new one, preserve
    running processes, or find an environment by a client-supplied key. The design must depend only on capabilities a
    provider declares (`EnvironmentCapabilities`, §5.2).

## 5. Design

### 5.1 Concepts

| Term | Meaning |
| :--- | :--- |
| **Environment** | A provider-managed place where tools act: a sandbox, container, VM, or directory. |
| **Handle** | The provider's opaque ID for a live environment. |
| **Environment checkpoint** | A provider-made, restorable capture (snapshot ID, paused-VM ID, image tag). Opaque to MAC. |
| **Binding** | MAC's durable record linking a run to its environment: handle, checkpoints, status, fencing token. |

The rule that makes pairing consistent: **the agent checkpoint is the commit point.** Environment checkpoints are
written ahead; the agent checkpoint references the one it pairs with. An environment checkpoint that no committed agent
checkpoint references is garbage.

### 5.2 Core contracts (`MyAgents.Core`, namespace `MyAgents.Core.Environments`)

```csharp
[Flags]
public enum EnvironmentCapabilities
{
    None = 0,
    Capture = 1,          // can create a restorable checkpoint
    Suspend = 2,          // can pause a live environment and resume it later (memory kept)
    RestoreInPlace = 4,   // can roll a live environment back to a checkpoint
    LookupByKey = 8,      // can find a live environment by the client key passed at acquire
}

public sealed record EnvironmentSpec(string ProviderId, string Template, IReadOnlyDictionary<string, string>? Options = null);

public sealed record EnvironmentCheckpointRef(string Id, string Kind, DateTimeOffset CreatedAt);

/// Adapter over one provider. Implementations are stateless with respect to MAC; all durable state is in the binding.
public interface IExecutionEnvironmentProvider
{
    string ProviderId { get; }
    EnvironmentCapabilities Capabilities { get; }

    /// clientKey is deterministic per run; providers with LookupByKey must make acquire idempotent on it.
    ValueTask<string> AcquireAsync(EnvironmentSpec spec, string clientKey, EnvironmentCheckpointRef? from, CancellationToken ct);
    ValueTask<string?> FindAsync(string clientKey, CancellationToken ct);              // LookupByKey only
    ValueTask<EnvironmentProbe> ProbeAsync(string handle, CancellationToken ct);       // Running | Suspended | Gone
    ValueTask<EnvironmentCheckpointRef> CaptureAsync(string handle, string label, CancellationToken ct);
    ValueTask RestoreAsync(string handle, EnvironmentCheckpointRef checkpoint, CancellationToken ct); // RestoreInPlace only
    ValueTask SuspendAsync(string handle, CancellationToken ct);
    ValueTask ResumeAsync(string handle, CancellationToken ct);
    ValueTask ReleaseAsync(string handle, CancellationToken ct);
    ValueTask DeleteCheckpointAsync(EnvironmentCheckpointRef checkpoint, CancellationToken ct);
}

public sealed record ExecutionEnvironmentBinding(
    string BindingKey,                 // run ID (or workflow session ID)
    string? ScopeKey,                  // tenant scope, mirrors AgentRunRequest.ScopeKey
    string ProviderId,
    string ClientKey,                  // "{BindingKey}:env"
    string? Handle,                    // null between intent and acquire
    EnvironmentBindingStatus Status,   // Acquiring | Active | Suspended | Releasing | Released
    IReadOnlyList<EnvironmentCheckpointRef> Checkpoints,
    long FencingToken,                 // the run lease's fencing token that last wrote the binding
    long Version);                     // optimistic concurrency

/// The pluggable persistence boundary. Users implement this to store bindings anywhere.
public interface IExecutionEnvironmentStore
{
    ValueTask<ExecutionEnvironmentBinding?> GetAsync(string bindingKey, CancellationToken ct);

    /// Inserts or replaces when binding.Version matches the stored version (0 for insert) and binding.FencingToken is
    /// greater than or equal to the stored token. Returns false on conflict; never overwrites a newer owner.
    ValueTask<bool> TrySaveAsync(ExecutionEnvironmentBinding binding, CancellationToken ct);

    ValueTask<bool> TryDeleteAsync(string bindingKey, long expectedVersion, CancellationToken ct);

    /// Bindings not in Released status, oldest first, for the reaper.
    IAsyncEnumerable<ExecutionEnvironmentBinding> ListOpenAsync(int limit, CancellationToken ct);
}

/// What a tool sees. Acquisition is lazy: a run that never asks for its environment never creates one.
/// Isolation and GetService are specified by RFC 0020 §5.1; they are listed here so the contract ships whole.
public interface IExecutionEnvironment
{
    string ProviderId { get; }
    EnvironmentIsolation Isolation { get; }
    ValueTask<string> GetHandleAsync(CancellationToken ct = default);
    object? GetService(Type serviceType, object? serviceKey = null);
}

public static class ExecutionEnvironmentContext
{
    public static IExecutionEnvironment? Current { get; }   // AsyncLocal, set by the handler for the turn
}
```

`EnvironmentCheckpointRef` is immutable. Providers must retain a capture until the coordinator deletes it, and
`RestoreAsync` / `AcquireAsync(..., from: ref)` must restore that exact capture rather than silently substituting a
different or empty environment. If a provider definitively no longer has a referenced capture, it reports
`MyAgents.Core.Environments.EnvironmentCheckpointUnavailableException`, the shared permanent (non-retryable) failure.
Timeouts and temporary provider outages remain retryable provider failures.

Additive fields on existing types (`init` properties, per constraint 3):

- `AgentTurnCheckpoint.EnvironmentCheckpointId` — the environment checkpoint this agent checkpoint pairs with.
- `AgentTurnCheckpoint.Boundary` — `AgentTurnCheckpointBoundary { Unspecified, ToolIntent, RoundCompleted,
  ApprovalSuspended }`, stamped by `CreateCheckpoint`. `Unspecified` is what pre-2.3 checkpoints deserialize to.
- `WorkflowSnapshot.EnvironmentCheckpointId`.

### 5.3 Batteries included

| Store | Package | Notes |
| :--- | :--- | :--- |
| `InMemoryExecutionEnvironmentStore` | `MyAgents.Core` | Dev and single-process; same precedent as `InMemoryRunTraceSink`. |
| `SqliteExecutionEnvironmentStore` | `MyAgents.Runtime.Workers.Sqlite` | Own table `agent_run_environments`, own schema version via `SqliteSchemaVersion`. |
| `PostgresExecutionEnvironmentStore` | `MyAgents.Runtime.Workers.Postgres` | Same, via `PostgresSchemaVersion`. |

`FakeExecutionEnvironmentProvider` in `MyAgents.Testing` models every capability combination and injects failures at
each call, so tests can crash between any two steps.

Registration:

```csharp
builder.Services.AddMyAgentsRunWorker(o => { /* existing */ })
    .AddExecutionEnvironments(env =>
    {
        env.UseStore<SqliteExecutionEnvironmentStore>();      // or any IExecutionEnvironmentStore
        env.AddProvider<MySandboxProvider>();
        env.CapturePolicy = EnvironmentCapturePolicy.OnSuspend;
        env.SuspendPolicy = EnvironmentSuspendPolicy.CaptureAndRelease;
        env.TerminalPolicy = EnvironmentTerminalPolicy.Release;
    });
```

### 5.4 Write ordering

**Acquire (lazy, first `GetHandleAsync` in a run):**

1. `TrySaveAsync(Status = Acquiring, Handle = null, FencingToken = lease token)` — intent.
2. `AcquireAsync(spec, clientKey, from: null)`.
3. `TrySaveAsync(Status = Active, Handle = h)`.

A crash between 2 and 3 leaves an `Acquiring` binding. On retry, a provider with `LookupByKey` finds the environment by
`clientKey` and adopts it; otherwise the environment is orphaned and must be ended by the provider's own timeout or
TTL. This is the honest limit of providers without client keys, documented as such.

**Capture (decorator around the worker's `ITurnCheckpointSink`):**

On a checkpoint whose `Boundary` matches the capture policy (`RoundCompleted` for `EveryRound`, `ApprovalSuspended`
for `OnSuspend`), and only if the environment was acquired:

1. `CaptureAsync(handle)` → `ref`.
2. `TrySaveAsync(Checkpoints += ref)`.
3. Inner sink `SaveAsync(checkpoint with { EnvironmentCheckpointId = ref.Id })` — **commit**.

`ToolIntent` checkpoints are never captured. If capture fails, the checkpoint is not committed and the turn fails
through the normal retry path, so an agent checkpoint never claims an environment state that does not exist.

**Crash windows:**

| Crash point | Committed agent checkpoint references | On resume |
| :--- | :--- | :--- |
| Before capture 1 | previous `ref(k-1)` or none | Restore `k-1`; round `k` replays (RFC 0013 rules). |
| After 1, before 2 | `ref(k-1)` | Restore `k-1`; capture `k` is unreferenced and unrecorded — provider-side orphan, removed by retention policy. |
| After 2, before 3 | `ref(k-1)` | Restore `k-1`; `ref(k)` is recorded but unreferenced — reaper deletes it. |
| After 3 | `ref(k)` | Restore `k`. |

In every row the environment and the transcript agree. This is the property a hand-rolled side table does not have.

### 5.5 Resume

When the handler resumes from a checkpoint (`ChatAgentRunHandler.cs:69-88`):

1. Load the binding. If none, nothing to restore; acquisition stays lazy.
2. Take ownership: `TrySaveAsync(FencingToken = new lease token)`. On conflict, fail the attempt (another owner exists).
3. Pick the target `ref` = `checkpoint.EnvironmentCheckpointId`.
4. Decide:
   - `ref` is null → **reattach** the live handle if `ProbeAsync` reports `Running`/`Suspended` (resume if suspended),
     else acquire fresh. The live environment may be ahead of the transcript; this is the at-least-once case in §6.
   - `ref` set, provider has `RestoreInPlace`, handle alive → `RestoreAsync(handle, ref)`.
   - `ref` set otherwise → `AcquireAsync(spec, clientKey, from: ref)`, then release the old handle if alive.
5. Delete recorded checkpoints newer than `ref` (they were never committed).

If a non-null `ref` is permanently unavailable, `EnvironmentCheckpointUnavailableException` fails the run as a
non-retryable environment-loss failure. The worker must not acquire a fresh environment with `from: null`, substitute
another capture, or roll back only the environment while keeping the newer agent checkpoint. A transient restore error
follows the normal retry policy, always retrying the same `ref`. The run failure records the provider and a stable error
code; the checkpoint and reference remain available under normal run retention policy for diagnosis. Terminal cleanup
still applies to any live handle.

Automatic fallback to an older environment capture is not safe: it would also require the matching older
`AgentTurnCheckpoint`, but the binding store does not own those agent checkpoints. Recovery requires making the exact
referenced capture available again, or explicitly starting a new run with a new agent/environment history. The existing
`ref is null` path remains distinct: if its live handle is gone, §5.5 allows a fresh acquisition and provides only the
weaker at-least-once behavior described in §6.

### 5.6 Lifecycle

| Run transition | Where it is observed | Environment action |
| :--- | :--- | :--- |
| `WaitingForInput` | worker (`AgentRunWorkerService.cs:219-229`) | `SuspendPolicy`: `Suspend` (pause, memory kept), `CaptureAndRelease` (default; no idle cost), or `KeepRunning`. |
| `Completed` | worker | `TerminalPolicy`: `Release` (default), `CaptureThenRelease`, or `Retain(TimeSpan)`. |
| `Failed`, `DeadlineExceeded` | worker | Same as `Completed`. |
| Retry scheduled | worker | Keep; the next attempt resumes per §5.5. |
| Cancelled while unleased | backend only (constraint 5) | Reaper. |
| Lease lost | silent (constraint 6) | Nothing; fencing stops the stale worker's writes. |

`ExecutionEnvironmentReaper` (hosted service in `MyAgents.Runtime.Workers`) walks `ListOpenAsync`, checks the run with
`IAgentRunBackend.GetAsync`, applies the terminal policy to bindings whose run is terminal or unknown, and deletes
unreferenced checkpoints. Every provider call is idempotent with respect to a handle already gone.

## 6. Recovery modes and guarantees

The checkpoint-pairing protocol guarantees that a committed `AgentTurnCheckpoint` restores the environment capture
identified by its `EnvironmentCheckpointId`. This guarantee applies to provider-captured state at committed boundaries;
it does not make a tool's effects and the checkpoint one atomic transaction. Recovery is therefore composed from three
independent mechanisms: environment capture policy, resumable command jobs (RFC 0020), and the tool's handling of
repeated side effects.

| Mechanism | Recovery behavior | Guarantee | Limit |
| :--- | :--- | :--- | :--- |
| `OnSuspend` capture policy (proposed default) | Capture when the turn suspends for input. On a crash before a newer capture is committed, reattach to the live environment when it still exists; replay follows the RFC 0013 journal. | At a committed suspension checkpoint, restore its referenced capture. During ordinary execution, keep using the same live environment when it is available. | The live environment may be ahead of the transcript. A `Started` tool call can have partial or completed effects that are encountered again on replay. |
| `EveryRound` capture policy | Capture after each completed tool round. On a crash, restore the environment capture paired with the last committed round checkpoint, then replay the next round. | Provider-captured workspace state returns to the last committed round; uncommitted changes within that captured state are discarded on restore. | One capture per completed round adds provider work and storage. Effects outside the captured state, such as writes to a remote service, are not rolled back and may repeat. |
| Durable command reattachment (`ReattachJobs`, RFC 0020) | When the RFC 0013 journal replays a `Started` command with the same `OperationId`, find the retained job and collect its running or finished result instead of launching it again. | For a provider that supports and retains job reattachment, that command is not executed a second time across a worker crash. | This applies to supported command jobs, not arbitrary tools. If resume restores an earlier environment capture, jobs from the abandoned timeline are gone and the command runs again against the restored files. |
| Tool-level idempotency or transaction | Use `AgentToolContext.Current.OperationId` as an idempotency key, or commit the tool effect and its operation record in a transaction supported by the target system. | The target can suppress duplicate effects or atomically commit the effect and operation record, within the limits of that target's contract. | Each tool and target must support this. RFC 0019 cannot provide a generic transaction across the environment provider, external services, and the run/checkpoint store. |

These mechanisms can be combined, but their guarantees are distinct. `EveryRound` gives stronger rollback for state the
provider captures; durable job reattachment avoids repeating supported in-flight commands; and idempotency or a
tool-specific transaction protects effects that snapshots cannot roll back. None provides generic exactly-once
execution for arbitrary tools. The documented baseline remains at-least-once (RFC 0013 §3).

The unavoidable window is between a tool effect and the commit of the agent checkpoint that records its result. If a
crash lands in that window, MAC must either replay the operation or rely on the provider/tool to recover its result or
deduplicate its effect. Eliminating that window generically would require one transactional boundary shared by the tool
effect and checkpoint commit, which this RFC does not introduce.

### Lost referenced snapshots

If a checkpoint has a non-null `EnvironmentCheckpointId` and the provider has permanently lost that capture, resume
fails with `EnvironmentCheckpointUnavailableException`; it never continues in a fresh or older environment. The worker
marks the run `Failed` with a stable environment-loss code, while transient provider errors use the normal retry policy
with the same reference. The failure is surfaced to the application so an operator can restore the exact capture or
start a new run. MAC cannot reconstruct provider-owned contents or safely combine an older environment capture with a
newer transcript.

## 7. Security and tenancy

- Bindings carry `ScopeKey`; `TenantScopedRunBackend`'s isolation rules apply to the store (no cross-scope reads).
- Handles and checkpoint IDs may be bearer-like. Stores, provider errors, and telemetry must not log their raw values;
  telemetry carries `provider_id`, binding key, and stable error code only.
- Snapshot contents are outside MAC. Providers whose snapshots exclude mounted secrets should be preferred; providers
  that do capture secrets must say so in their package README.

## 8. Tests (written first)

Deterministic, with `FakeExecutionEnvironmentProvider` and failure injection.

| Test | Asserts |
| :--- | :--- |
| `Run_that_never_asks_for_an_environment_never_acquires_one` | zero provider calls, no binding row |
| `Crash_after_capture_before_commit_restores_previous_capture` | resumed environment is `ref(k-1)`; `ref(k)` deleted by reaper |
| `Crash_after_commit_restores_the_committed_capture` | resumed environment is `ref(k)` |
| `EveryRound_crash_mid_round_restores_last_committed_capture` | uncommitted provider-captured mutations are absent after restore; the interrupted round replays |
| `OnSuspend_crash_mid_round_reattaches_live_environment` | no newer capture is claimed; a live environment may retain changes from the started call |
| `Missing_referenced_snapshot_fails_without_fresh_acquire` | run fails with the stable environment-loss code; no fresh acquire, older-capture fallback, model request, or tool execution |
| `Transient_snapshot_restore_error_retries_same_reference` | retry uses the original `EnvironmentCheckpointId`; no fresh acquire |
| `Intent_flush_never_triggers_capture` | `ToolIntent` boundary → zero captures under `EveryRound` |
| `Capture_failure_does_not_commit_the_agent_checkpoint` | inner sink not called; run retried |
| `Stale_worker_cannot_release_adopted_environment` | lower fencing token → `TrySaveAsync` false, no `ReleaseAsync` |
| `Acquire_crash_adopts_by_client_key_when_supported` | `LookupByKey` provider → one environment across retry |
| `Acquire_crash_without_lookup_leaves_documented_orphan` | binding `Acquiring`; reaper releases nothing it cannot name |
| `Waiting_for_input_applies_suspend_policy` | one test per policy |
| `Cancelled_unleased_run_is_released_by_reaper` | `CancelAsync` on waiting run → environment released |
| `Pre_2_3_checkpoint_resumes_without_environment` | `Boundary = Unspecified`, no `EnvironmentCheckpointId`, resume works |
| `Workflow_snapshot_pairs_with_environment_capture` | `WorkflowAgentRunHandler` HITL suspend → paired ref |

Plus `ExecutionEnvironmentStoreConformanceTests` run against in-memory, SQLite and PostgreSQL (the latter in the
existing container-backed suite), covering version conflicts, fencing, and `ListOpenAsync` ordering. Plus a load-suite
scenario that kills a worker between capture and commit. RFC 0020 separately tests command reattachment and its limits
(`Started_run_command_reattaches_when_supported`, `Started_run_command_reruns_when_reattach_unsupported`, and
`Restored_environment_does_not_reattach_to_abandoned_job`). Tool-specific idempotency and transaction guarantees are
covered by the relevant tool/target integration tests, not inferred from environment checkpoint tests.

## 9. Compatibility and release

- Additive: new namespace, new optional properties, new tables with their own schema versions. The `agent_runs` schema
  is unchanged; `PackageValidationBaselineVersion` is unaffected.
- Public API baselines for `MyAgents.Core`, `MyAgents.Runtime.Workers`, `.Sqlite`, `.Postgres` and `MyAgents.Testing`
  change and must be re-approved.
- A 2.2 node reading a 2.4 checkpoint would ignore `EnvironmentCheckpointId` and resume without restoring the
  environment, which is unsafe. RFC 0013 §7 says the runtime "rejects an unknown payload version"; that reader-side
  check on `AgentTurnCheckpoint.Version` shipped as prerequisite #103 in 2.3.0. This release writes payload `Version` 3
  whenever `EnvironmentCheckpointId` is set (and keeps writing 1/2 for checkpoints without environment state); 2.3.0+
  readers accept versions 1 through 3 and refuse newer ones. Mixed-version clusters with pre-2.3 nodes remain unsafe.

## 11. Implementation notes (2.4.0)

- **Q1 resolved for this release:** `LocalExecutionEnvironmentProvider` ships in `MyAgents.Core` as the runnable
  reference provider with `None` isolation, directory workspaces, copy-based checkpoints, a suspend marker, and the
  RFC 0020 command/file features. Hosted sandbox providers remain separate packages.
- **Q2 deferred:** no `IEnvironmentArtifactStore` ships; providers keep captured state and MAC stores references only.
- **Q3 resolved:** `EnvironmentCapturePolicy.OnSuspend` is the default; `EveryRound` captures each completed tool round.
- **Q4 deferred:** one environment per run; binding key is the run ID.
- **Q5 deferred:** non-durable `WorkflowHost` runs do not use the coordinator yet.
- **RFC 0020 ships with 2.4.0:** command/file features, `EnvironmentProcessRunner`, built-in environment tools with
  explicit approval posture, the isolation gate, `FakeExecutionEnvironment`, and framework-neutral conformance checks.
- `AddExecutionEnvironments` registers `ExecutionEnvironmentCoordinator`, the ambient `ExecutionEnvironmentContext`
  push in the worker, and the hosted `ExecutionEnvironmentReaper`. Stores use schema component `environments` version 1
  in a separate `agent_run_environments` table, so the `agent_runs` schema is unchanged.
- Tests cover the §8 scenarios plus store conformance for in-memory, SQLite, and PostgreSQL (container-backed).

## 10. Open questions

- **Q1. Where do concrete providers live?** Options: Community packages per provider (`MyAgents.Environments.Docker`,
  `.LocalDirectory`), or only a local-directory reference provider here with hosted-sandbox providers elsewhere.
  A local-directory provider (directory per run; capture = copy) would make the feature usable with zero external
  dependencies and give the docs a runnable sample. RFC 0020 proposes it as `LocalExecutionEnvironment` (RFC 0020 Q1).
- **Q2. User-chosen artifact storage.** For providers that hand back bytes rather than a server-side snapshot (local
  directory, Docker export), should MAC add an `IEnvironmentArtifactStore` (blob: file system, S3-compatible, database)?
  Deferred until a provider needs it.
- **Q3. Default capture policy.** `OnSuspend` is proposed: it captures a workspace when a run pauses for approval at
  low capture cost. `EveryRound` restores provider-captured workspace state to the last committed round, at one capture
  per round. Neither mode guarantees exactly-once effects outside the captured environment; see §6.
- **Q4. More than one environment per run.** The binding is one-per-run. Multi-environment runs (build + test boxes)
  would key bindings by `(BindingKey, Name)`. Deferred unless a pilot needs it.
- **Q5. Non-durable `WorkflowHost`.** Use `SessionId` as the binding key and the same coordinator, or leave it to the
  worker path only.
