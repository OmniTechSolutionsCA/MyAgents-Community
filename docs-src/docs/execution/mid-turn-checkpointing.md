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

A checkpoint records its payload version. A node refuses to resume a checkpoint whose payload version is newer than it can read, instead of resuming it with unknown state dropped. The attempt fails before the model or any tool is called, and a durable run is retried under its retry policy, so a node running the newer packages can pick it up. Upgrade every worker before newer nodes start writing checkpoints that older ones might claim.

## Checkpoint Boundaries

Each checkpoint records where in the turn it was written, in `AgentTurnCheckpoint.Boundary`:

| Boundary | Written when |
| :--- | :--- |
| `ToolIntent` | Before a round's tools run, so an interrupted call can be retried with its recorded operation id. The round is in progress. |
| `RoundCompleted` | After a tool round's results are in the transcript. |
| `ApprovalSuspended` | When the turn suspends because a tool call needs approval. |
| `Unspecified` | Never by 2.3.0 or later; this is how older checkpoints read. |

A custom `ITurnCheckpointSink` can use it to act only at committed boundaries, for example to skip the intent flush.

A checkpoint can also be paired with a capture of the execution environment its tools act on, through
`AgentTurnCheckpoint.EnvironmentCheckpointId` ([RFC 0019](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0019-execution-environment-state.md)).
A paired checkpoint is written at payload version 3, so a node that cannot restore environments refuses it. It resumes
only when an execution environment is bound to the turn; otherwise the resume fails before the model or any tool is
called. Unpaired checkpoints keep payload versions 1 and 2.

## Related Reading

- [Durable Runs & Batch Workers](durable-runs.md)
- [Tool Approvals & Gates](../governance/tool-approval.md)
- [RFC 0002 Design Document](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0002-durable-mid-turn-checkpointing.md)
- [RFC 0013 Replay-Safe Turns](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0013-replay-safe-turns.md)
- [RFC 0019 Execution Environment State](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0019-execution-environment-state.md)
