# RFC 0002 — Durable Mid-Turn Checkpointing & Exact Approval Resume

- **Status:** Proposed (addresses investigation in [#52](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/52))
- **Target:** `MyAgents.Core` (contracts) + `MyAgents.Runtime.Chat` (turn loop) + `MyAgents.Runtime.Workers` (`ChatAgentRunHandler`)
- **Location:** `design/` — tracked in git. Sits outside `docs-src/docfx.json`'s content globs so it is versioned and reviewable without coupling internal RFCs to the published API reference.

---

## 1. Problem

`MyAgents.Runtime.Workers` provides durable, lease-based execution at the **run** boundary (`IAgentRunBackend`), with fencing tokens, heartbeats, and `AgentRunContext.SaveCheckpointAsync(...)`. However, inside a conversational turn executed by `ChatClientRuntime`, **durability stops at the run boundary, not the tool-round boundary**:

1. **Mid-turn state is lost on HITL suspend.**
   In `ChatAgentRunHandler.ExecuteAsync` (`MyAgents.Runtime.Workers/ChatAgentRunHandler.cs:91-97`), catching `ToolApprovalRequiredException` persists `new ChatAgentRunCheckpoint(messages, exception.Approval)` where `messages` is the *initial* input list before `session.InvokeAsync(...)` ran. Every assistant response, tool call, and tool result from earlier rounds in that turn is discarded.
2. **Approval resume is prompt-based, not execution-based.**
   On resume (`ChatAgentRunHandler.cs:66-83`), the handler appends a synthetic `system` text notice (`"[Approval granted by ... for tool '...']"`) and restarts `session.InvokeAsync(...)` from scratch. It does not execute the approved tool call directly with `ModifiedArgumentsJson ?? Request.ArgumentsJson`, and it relies on the model to re-emit the same call while risking re-execution of earlier side-effecting tools.
3. **No mid-turn crash recovery.**
   `ChatClientRuntime` runs its entire `for (var round = 0; round <= options.MaxToolRoundTrips; round++)` loop (`MyAgents.Runtime.Chat/ChatClientRuntime.cs:99-134`) in memory without committing checkpoints between rounds. If a worker crashes or loses its lease after tool round 2 of 5, the next worker replays from round 0 and re-executes already-completed model and tool calls.

### Goals

- Persist an `AgentTurnCheckpoint` after each completed tool round so worker crashes or lease expiries resume from the last committed round rather than round 0.
- Capture exact mid-turn state on `ToolApprovalRequiredException` and resume by directly executing the approved tool call (or feeding back the structured rejection for that `callId`), then continuing the tool loop.
- Preserve strict layer boundaries: `MyAgents.Runtime.Chat` must not reference `MyAgents.Runtime.Workers` or `IAgentRunBackend`.
- Remain 100% NativeAOT-safe with explicit `JsonTypeInfo<T>` / source-generated serialization.

### Out of scope

- Exactly-once external side effects (at-least-once delivery remains the contract; external systems must still deduplicate using `AgentRunContext.CreateOperationId(stableStepId)`).
- Mid-token streaming resumption (checkpoints are committed at tool-round boundaries, not per token).

---

## 2. Verified platform constraints

Every claim below was checked against the current codebase:

1. **Lease-fenced checkpoint persistence already exists.**
   `IAgentRunBackend.SaveCheckpointAsync(AgentRunLease, string, CancellationToken)` (`MyAgents.Core/Execution/IAgentRunBackend.cs:37-40`) persists handler state only while the lease is current, and is exposed to handlers via `AgentRunContext.SaveCheckpointAsync(string, CancellationToken)` (`MyAgents.Core/Execution/AgentRunContext.cs:43-49`).
2. **Stable operation IDs already exist.**
   `AgentRunContext.CreateOperationId(string stableStepId)` (`MyAgents.Core/Execution/AgentRunContext.cs:36-40`) formats `$"{RunId}:{stableStepId}"` for idempotent external side effects.
3. **`ChatClientRuntime` owns the tool loop.**
   `ChatClientAgent.InvokeAsync` (`MyAgents.Runtime.Chat/ChatClientRuntime.cs:83-137`) and `InvokeStreamingAsync` (`ChatClientRuntime.cs:139-212`) maintain a local `List<ChatMessage> history` and iterate `round = 0 .. options.MaxToolRoundTrips`, calling `ExecuteToolCallsAsync` on each round.
4. **Public API is baselined.**
   `PublicApiApprovalTests` diffs each assembly's exported surface against `community/tests/MyAgents.Community.Tests/Baselines/*.approved.txt`. Any new public types in `MyAgents.Core`, `MyAgents.Runtime.Chat`, or `MyAgents.Runtime.Workers` require regenerating baselines with `eng/PublicApiSnapshotTool`.

---

## 3. Proposed contracts (`MyAgents.Core`)

### 3.1 `AgentTurnCheckpoint`

A serializable, NativeAOT-safe snapshot of an in-progress turn:

```csharp
namespace MyAgents.Core;

public sealed record AgentTurnCheckpoint(
    int Version,
    int CompletedRounds,
    IReadOnlyList<AgentMessage> Transcript,
    PendingToolApproval? PendingApproval = null,
    string? PendingToolCallId = null);
```

- `Version`: schema version (starts at `1`) for forward-compatible deserialization.
- `CompletedRounds`: number of completed tool rounds so `MaxToolRoundTrips` is enforced accurately across restarts.
- `Transcript`: full accumulated message sequence up to the checkpoint boundary, including assistant tool-call messages and tool-result messages.
- `PendingApproval` / `PendingToolCallId`: populated when suspended on `ToolApprovalRequiredException` so resume can target the exact call.

### 3.2 `ITurnCheckpointSink` & `TurnResumeState`

To keep `MyAgents.Runtime.Chat` decoupled from `MyAgents.Runtime.Workers`:

```csharp
namespace MyAgents.Core;

public interface ITurnCheckpointSink
{
    ValueTask SaveAsync(AgentTurnCheckpoint checkpoint, CancellationToken cancellationToken = default);
}

public sealed record TurnResumeState(
    AgentTurnCheckpoint Checkpoint,
    ToolApprovalDecision? ApprovalDecision = null);
```

Both are passed optionally via `TurnCapabilities` (or `AgentTurnServices`), so in-process callers that do not use durable workers pay zero overhead.

---

## 4. Execution & resume semantics

### 4.1 Normal multi-round execution (`ChatClientRuntime`)

1. If `TurnResumeState` is absent, start from `context.Messages` at `round = 0`.
2. After `ExecuteToolCallsAsync(...)` finishes a round and appends tool results to `history`:
   - If an `ITurnCheckpointSink` is present, emit `AgentTurnCheckpoint(Version: 1, CompletedRounds: round + 1, Transcript: ...)`.
   - If `SaveAsync` returns/throws because the lease was lost, abort the turn cleanly rather than continuing under a stale lease.
3. If `ToolApprovalRequiredException` is thrown while executing a tool call:
   - Emit `AgentTurnCheckpoint` with the transcript up to the assistant's tool-call message, `PendingApproval = ex.Approval`, and `PendingToolCallId = call.CallId`.
   - Re-throw `ToolApprovalRequiredException` so `ChatAgentRunHandler` transitions the run to `WaitingForInput`.

### 4.2 Exact HITL resume (`ChatClientRuntime` + `ChatAgentRunHandler`)

When `ChatAgentRunHandler.ExecuteAsync` sees `context.CheckpointJson != null`:

1. Deserialize `AgentTurnCheckpoint` and (if `context.ResumeInputJson != null`) `ToolApprovalDecision`.
2. Pass `new TurnResumeState(checkpoint, decision)` into the session turn.
3. In `ChatClientRuntime`:
   - Restore `history` from `checkpoint.Transcript` and `round = checkpoint.CompletedRounds`.
   - If `checkpoint.PendingApproval` is set:
     - **Approved (or ApprovedWithEdits):** invoke the target tool directly using `decision.ModifiedArgumentsJson ?? pending.Request.ArgumentsJson`, append the `FunctionResultContent` for `PendingToolCallId`, commit the post-round checkpoint, and continue the loop.
     - **Rejected:** append a structured rejection `FunctionResultContent` for `PendingToolCallId`, commit the post-round checkpoint, and let the model respond or choose an alternative.
4. Remove the synthetic `"[Approval granted by ...]"` system-message workaround from `ChatAgentRunHandler`.

### 4.3 Crash / lease-expiry recovery

If a worker dies after round $k$ commits its checkpoint:
- The next worker claims the lease with `context.CheckpointJson` containing round $k$'s `AgentTurnCheckpoint` and `context.ResumeInputJson == null`.
- `ChatClientRuntime` restores `history` and starts directly at round $k + 1$, skipping all already-completed model and tool calls from rounds $0 \dots k$.

### 4.4 Journal boundaries & external deduplication

| Failure point | Repeated on retry? | Mitigation |
|---|---|---|
| Crash *after* model response, *before* tool finishes | Yes (tool call may re-run) | External side-effecting tools should accept `AgentRunContext.CreateOperationId($"round-{round}:{callId}")` as an idempotency key. |
| Crash *after* tool finishes, *before* checkpoint commits | Yes (narrow window) | Same idempotency key deduplicates the external write. |
| Crash *after* checkpoint commits | **No** | Resumes from `CompletedRounds + 1` with persisted transcript. |

---

## 5. Risks & mitigations

- **R1 — Transcript serialization fidelity:** `Microsoft.Extensions.AI.ChatMessage` can contain `FunctionCallContent`, `FunctionResultContent`, and multimodal content. `AgentMessage` serialization must preserve tool-call IDs, names, arguments, and results losslessly (and stay NativeAOT-safe).
- **R2 — Parallel tool calls when one requires approval:** If a single assistant message emits 3 tool calls and call #2 requires approval, calls #1 and #3 may have already completed or not yet run. Phase 1 should either serialize approval-gated batches or record already-completed `FunctionResultContent` items in `AgentTurnCheckpoint` so only the unexecuted calls run on resume.
- **R3 — Checkpoint size:** Large tool outputs in `Transcript` can bloat SQLite/Postgres checkpoint JSON. Document size expectations and allow future truncation/offloading without breaking `Version = 1`.

---

## 6. Test plan (`MyAgents.Community.Tests`)

All tests run deterministically with `MyAgents.Testing` doubles (no live models):

1. **Exact HITL approval resume:** Round 1 invokes a side-effecting tool (assert invocation count == 1). Round 2 triggers `ToolApprovalRequiredException`, suspends, resumes with `Approved`, executes Round 2 directly without re-running Round 1, and completes.
2. **ApproveWithEdits resume:** Resume with `ModifiedArgumentsJson` and assert the tool receives the modified JSON directly.
3. **Rejection resume:** Resume with `Rejected` and assert the model receives a structured tool-rejection result for the exact `callId` and completes gracefully.
4. **Crash / lease-expiry recovery:** Simulate worker failure after Round 1's checkpoint is saved; a second worker claims the run and completes from Round 2 without re-invoking Round 1's tool.
5. **Public API baseline:** Regenerate and verify `*.approved.txt` baselines via `PublicApiApprovalTests`.
