# Mid-Turn Checkpointing & Exact Approval Resume (RFC 0002)

Mid-turn checkpointing is available in the durable chat worker. Replay-safe tool recovery is part of the 2.1 runtime and extends the original checkpointing design.

## Overview

`MyAgents.Runtime.Workers` provides durable, lease-based execution at the **run** boundary (`IAgentRunBackend`), including fencing tokens, lease heartbeats, and `AgentRunContext.SaveCheckpointAsync(...)`.

RFC 0002 extends durability from the **run boundary** down to the **tool-round boundary** inside `ChatClientRuntime` and `ChatAgentRunHandler`:

- **Crash and lease-expiry recovery.** The next worker resumes from the persisted transcript and tool journal. It completes any interrupted tool round before sending the transcript back to the model.
- **Exact HITL approval resume:** When a tool call triggers `ToolApprovalRequiredException`, the runtime checkpoints the exact mid-turn state (including the pending `callId`, tool name, and arguments). On resume, `ChatClientRuntime` executes the approved tool directly (honoring `ModifiedArgumentsJson` for `ApproveWithEdits`) or feeds back a structured rejection for that `callId`, then continues the tool loop without re-executing earlier rounds.

## Architecture

```mermaid
flowchart TD
    Worker["AgentRunWorkerService"] --> Handler["ChatAgentRunHandler"]
    Handler -->|"ITurnCheckpointSink → SaveCheckpointAsync"| Runtime["ChatClientRuntime"]
    Runtime -->|"Round k completes"| Sink["Persist AgentTurnCheckpoint"]
    Runtime -->|"ToolApprovalRequiredException"| Suspend["WaitForInputAsync(checkpoint)"]
    Suspend -->|"ResumeAsync(ToolApprovalDecision)"| Handler
    Handler -->|"TurnResumeState"| Runtime
    Runtime -->|"Execute approved tool or inject rejection"| Continue["Continue tool loop at round k+1"]
```

## Key Contracts

| Contract | Package | Responsibility |
| --- | --- | --- |
| `AgentTurnCheckpoint` | `MyAgents.Core` | Versioned, NativeAOT-safe snapshot of `CompletedRounds`, `Transcript`, and optional `PendingApproval` / `PendingToolCallId`. |
| `ITurnCheckpointSink` | `MyAgents.Core` | Decoupled callback allowing `ChatClientRuntime` to persist checkpoints without referencing `MyAgents.Runtime.Workers`. |
| `TurnResumeState` | `MyAgents.Core` | Carries a persisted `AgentTurnCheckpoint` and optional `ToolApprovalDecision` into a resumed turn. |

## External Side Effects & Idempotency

With a checkpoint sink configured, the runtime saves the tool call and its operation ID before invoking the tool. It then checkpoints the result. Recovery uses the recorded call and arguments, so the model receives the original tool call paired with its result. This applies to streaming and non-streaming turns.

| Crash window | Recovery behavior |
| --- | --- |
| During tool execution | Retries the recorded call with the same operation ID. |
| After the tool returns, before its result is saved | Retries the call with the same operation ID. The original attempt may already have written to the external system. |
| After the result is saved | Reuses the saved result and continues the turn. |

The durable worker contract is **at-least-once**. For external writes, pass the operation ID from `AgentToolContext.Current?.OperationId` to a downstream API that supports idempotency keys. The downstream system must enforce deduplication for that key.

## Upgrades and Mixed Versions

A checkpoint records its payload version. A node refuses to resume a checkpoint whose payload version is newer than it can read, instead of resuming it with unknown state dropped. Before resuming, the runtime validates the state recovery actually consumes: transcript structure and tool-call arguments, budget counters, pending-approval execution data, journal call identity/results, and non-blank operation ids. Metadata outside that path (for example a persisted decision marker or blank reduced-call ids) is tolerated, so a checkpoint written by the runtime remains resumable. Valid recorded operation ids in imported checkpoints are authoritative and carried into the resumed tool invocation; operation ids are opaque idempotency keys and may contain characters from the original session id. A durable run is retried under its retry policy, so a node running the newer packages can pick it up. Upgrade every worker before newer nodes start writing checkpoints that older ones might claim.

## Related Reading

- [Durable Runs & Batch Workers](durable-runs.md)
- [Tool Approvals & Gates](../governance/tool-approval.md)
- [RFC 0002 Design Document](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0002-durable-mid-turn-checkpointing.md)
- [RFC 0013 Replay-Safe Turns](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0013-replay-safe-turns.md)
