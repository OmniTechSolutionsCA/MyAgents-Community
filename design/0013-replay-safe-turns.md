# RFC 0013 — Replay-safe turns: a journal for completed model and tool calls

- **Status:** Accepted
- **Tracking issue:** [#52](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/52)
- **Target release:** 2.1.0 (additive; no breaking change)
- **Supersedes:** RFC 0012 D4 ("ship 2.0 at-least-once, defer journalled recovery")

## 1. Problem

2.0.0 delivers **at-least-once** execution: a run that is interrupted is claimed again and its handler runs
again. The checkpoint restores the transcript at *tool-round boundaries* (`AgentTurnCheckpoint.CompletedRounds`,
`ChatClientRuntime.CreateCheckpoint`), so a crash inside a round repeats that round's tool calls — including calls
whose side effects had already landed. Every user is therefore required to make their tools idempotent
(`SUPPORT.md` "Delivery guarantee"), which is a correctness burden placed on the caller for a failure the runtime
could have bounded.

Verified in the current code:

- `AgentTurnCheckpoint` (v1) stores `CompletedRounds`, `Transcript` (messages, tool calls and tool results), the
  pending approval and the budget counters. Nothing records that a call was *started*.
- `ChatClientRuntime` writes a checkpoint only at round boundaries (`ChatClientRuntime.cs:376-383`) and on
  approval suspension (`:366-374`). Between two writes, an arbitrary number of tool calls execute
  (`ExecuteToolCallsAsync`, `:562`).
- `BuildHistoryFromCheckpoint` (`:1007`) reconstructs history from the transcript; a tool result that never
  reached a checkpoint simply does not exist, and the call is re-issued by the replayed round.
- `AgentRunContext.CreateOperationId` already produces a stable per-run identifier (added in 2.0 for exactly this
  purpose, unused by the runtime).

**Measured exposure:** `MyAgents.Runtime.Workers` has 687 downloads, `Runtime.Workers.Postgres` 162. Every one of
them has tools whose duplicate execution is a real incident, or has none and does not care. The runtime cannot tell
which, so it must bound the window for both.

## 2. Goals

1. A tool call that **completed** is **not invoked again** when a turn resumes. The recorded result is reused.
2. A tool call that was **started but not completed** is re-invoked with the **same operation id** it used before,
   so an external system can deduplicate.
3. Checkpoints written by 2.0.0 remain readable (payload `Version` 1), and 2.0.0 can be upgraded to 2.1.0 with no
   data migration.
4. No new required API on `ITool`, `IAgentRuntime` or the backends.

## 3. Non-goals

- **Exactly-once side effects.** Not achievable without the external system participating. The contract stays
  at-least-once; what changes is that the *window* shrinks from "a whole tool round" to "one call in flight".
- Journalling **model responses**. A resumed turn may re-ask the model; tokens may be spent twice. Recording model
  completions is a separate decision with its own cost/benefit (see §8).
- Changing the run backend schema. The journal lives inside the existing checkpoint payload.

## 4. Design

### 4.1 Payload

`AgentTurnCheckpoint` gains one optional collection and its version moves to `2`:

```csharp
public sealed record AgentTurnJournalEntry(
    string CallId,
    string Name,
    string ArgumentsJson,
    string OperationId,
    AgentTurnJournalState State,   // Started | Completed
    string? ResultText = null,
    IReadOnlyList<AgentContent>? ContentParts = null);
```

`Version` stays the discriminator: a payload with `Version = 1` and no `Journal` deserialises to an empty journal,
which is exactly the behaviour a 2.0.0 checkpoint had.

### 4.2 Journal boundaries

The journal is written **twice per tool round**, not once per call:

1. **Intent flush** — before the first tool of the round executes: one entry per call in the round with
   `State = Started` and the operation id the call will use. This is the durability point that makes re-execution
   deduplicable.
2. **Result flush** — at the existing round-boundary checkpoint: the same entries with `State = Completed` and the
   result payload.

A crash between (1) and (2) leaves `Started` entries: the resumed turn re-invokes those calls with the recorded
operation id and overwrites the entry on completion. A crash after (2) leaves `Completed` entries: the resumed turn
reuses them and never invokes the tool.

### 4.3 Resume

`BuildHistoryFromCheckpoint` appends a synthetic tool-result message for every `Completed` entry whose `CallId` has no
result in the transcript. `ExecuteToolCallsAsync` then skips any call whose `CallId` is in the journal as
`Completed`, and injects the recorded result into its result slot so ordering, approvals and the transcript are
unchanged.

### 4.4 Operation id

`AgentRunContext.CreateOperationId(callId)` derives a stable id from the run's operation id and the model-assigned
call id. It is recorded at intent flush and handed to the tool through the existing `AgentRunContext` (additive
property, no interface change).

## 5. Failure semantics

| Window | After resume |
| :--- | :--- |
| Crash before intent flush | The call never started; the round replays normally (at-least-once, no side effect lost) |
| Crash after intent, during the call | Re-invoked with the same operation id; the tool must dedupe (documented) |
| Crash after result, before result flush | Re-invoked with the same operation id; the result is *possibly* duplicated but deduplicable |
| Crash after result flush | Not re-invoked; the recorded result is reused |

The third row is the honest limit: we shrink the duplication window from a round to a single call and give the tool
what it needs to dedupe. The documentation says this in those words.

## 6. Tests (written first)

| Test | Asserts |
| :--- | :--- |
| `Completed_call_is_not_reinvoked_when_the_turn_resumes` | the tool body runs once across a crash; the transcript has one result; the run completes |
| `Started_call_is_reinvoked_with_the_recorded_operation_id` | two invocations, identical operation id, entry updated to Completed |
| `Checkpoint_from_2_0_0_resumes_under_2_1_0` | a v1 payload (no journal) deserialises and resumes |
| `Journal_survives_approval_suspension` | a call resumed after approval does not re-execute a completed sibling |
| `Resume_executes_only_the_calls_without_results` | 3 of 5 journalled → 2 tool bodies execute |

Plus the existing conformance suite unchanged, and a crash-recovery scenario in the load suite that kills a worker
between the tool call and the round checkpoint.

## 7. Compatibility and release

- Additive: new type, new optional property, new context property, payload version 2 readable by 2.1.0 only.
- `PackageValidationBaselineVersion` stays at 2.0.0; no suppression is expected.
- A 2.1.0 node reading a 2.0.0 checkpoint is the normal case; a 2.0.0 node reading a 2.1.0 checkpoint written by a
  future node is refused by the existing schema-versioning machinery only if it lands in the *run* schema, which
  it does not — the checkpoint is opaque JSON inside `agent_runs`. **A 2.0.0 node must not read a 2.1.0 checkpoint
  it did not write**: the payload carries `Version = 2`, and the runtime rejects an unknown payload version rather
  than silently dropping the journal.

## 8. Deferred

Journalling model responses (skip the re-ask after a crash) is deliberately out of scope: it changes cost
semantics, needs a model-response cache, and its correctness story is weaker than the tool journal's because the
model call has no external side effect to deduplicate.
