# Mid-Turn Checkpointing & Exact Approval Resume (RFC 0002)

> **Status:** Proposed design — tracked in [RFC 0002](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0002-durable-mid-turn-checkpointing.md) and [Issue #52](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/52).

## Overview

`MyAgents.Runtime.Workers` provides durable, lease-based execution at the **run** boundary (`IAgentRunBackend`), including fencing tokens, lease heartbeats, and `AgentRunContext.SaveCheckpointAsync(...)`.

RFC 0002 extends durability from the **run boundary** down to the **tool-round boundary** inside `ChatClientRuntime` and `ChatAgentRunHandler`:

- **Crash & lease-expiry recovery:** Each completed tool round commits an `AgentTurnCheckpoint` containing the accumulated transcript and round counter. If a worker crashes or loses its lease mid-turn, the next worker resumes from the last committed round instead of re-running earlier model and tool calls.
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

MAC's durable worker contract remains **at-least-once**. If a worker crashes after an external tool call executes but before the round checkpoint commits, that tool call may be retried. Tools that perform external writes should pass `AgentRunContext.CreateOperationId($"round-{round}:{callId}")` as an idempotency key to the downstream system.

## Related Reading

- [Durable Runs & Batch Workers](durable-runs.md)
- [Tool Approvals & Gates](../governance/tool-approval.md)
- [RFC 0002 Design Document](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0002-durable-mid-turn-checkpointing.md)
