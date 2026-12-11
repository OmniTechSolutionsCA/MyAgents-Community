# RFC 0016 — Bounding tool output in the turn transcript

- **Status** Proposed — implemented behind an opt-in option; live verification pending
- **Scope** `MyAgents.Runtime.Chat` tool loop, `MyAgents.Core` checkpoint payloads, and the context-window trimmer
- **Related** [RFC 0013, replay-safe turns](0013-replay-safe-turns.md)

## Problem

A long tool-using turn sends an unbounded prompt to the provider. Every tool round appends a message carrying the
tool's full result to the turn's history, and that history is what the next provider request contains. The only bound
today is `MaxToolRoundTrips` (default 8, `MyAgents.Runtime.Chat/ChatClientRuntimeOptions.cs:21`) multiplied by whatever
size each tool chooses to return. A tool that returns a 2 MB JSON document costs that many characters on the next
request and on every request after it, for the rest of the turn.

Reported symptom: "session memory grows with tool output, and the output is never trimmed."

## Goals

1. Bound the characters (and therefore prompt tokens) that tool output contributes to a turn, deterministically and
   without another model call.
2. Keep the bound effective across a checkpoint boundary, so a durable run that suspends and resumes does not replay a
   transcript larger than a single-process turn would have held.
3. Preserve the structural invariants the tool loop already depends on.

## Non-goals

- Summarising tool output with a model. Summarisation is non-deterministic, costs tokens, and cannot be scored by the
  deterministic suite; it stays possible through the pluggable contract in this RFC, but it will not be the default.
- Trimming caller-supplied conversation history, which `ContextWindowMiddleware` already does (see constraint 4).
- Changing `MaxToolRoundTrips`, tool-result caching, or the on-disk checkpoint format.

## Verified platform constraints

1. **Sessions hold no message history, so there is no session-level store to trim.** `AgentSession` builds an
   `AgentTurnContext` from the messages the caller passes on each call
   (`MyAgents.Core/Agents/DefaultAgentSessionFactory.cs:189` and `:204`); its fields are the agent, the pipeline, the
   service provider and owned resources, and nothing accumulates between calls. One documentation blurb does promise
   more than the code delivers — `docs-src/docs/index.md:15` describes sessions as managing "isolated conversation
   state" — while `docs-src/docs/core/sessions-and-turns.md:7-10` correctly lists pipeline isolation, resource
   lifetime and turn invocation. Any trim added to the session layer would have nothing to operate on, and that blurb
   should be corrected as part of this work.

2. **Tool output never reaches `AgentTurnResult.Output`.** `ToAgentMessage` projects only `TextContent`
   (`MyAgents.Runtime.Chat/ChatClientRuntime.cs:1390-1393`), and tool messages carry `FunctionResultContent`. A caller
   that appends `turn.Output` to its own history therefore accumulates assistant text, not tool payloads. The report's
   "kept in session history" is not where the growth happens.

3. **Tool output lives in the turn-local history and in the checkpoint transcript.** Results are appended at
   `ChatClientRuntime.cs:835`, `:1086` and `:1094`. `CreateCheckpoint` serialises each result's text and content parts
   verbatim (`ChatClientRuntime.cs:1282-1289`, `MyAgents.Core/Execution/AgentTurnCheckpoint.cs:34`), and
   `BuildHistoryFromCheckpoint` reconstructs them on resume. So the growth vector is inside the runtime, and it
   persists across suspension.

4. **Existing trimming cannot see tool messages.** `ContextWindowMiddleware` trims `context.Messages` at turn start
   (`MyAgents.Core/Middleware/ContextWindowMiddleware.cs:130` and `:149`), before the tool loop runs and before any tool
   message exists. A trimmer placed there is structurally unable to bound intra-turn tool output.

5. **The token budget is blind to content parts.** `TokenBudgetTrimmer` sums `m.Content` only
   (`ContextWindowMiddleware.cs:244`, `:263`), so a message whose payload lives in `ContentParts` contributes roughly
   nothing to the budget. This is a separate defect in the same family: the same trimmer cannot bound multi-modal
   input, and it is why a "token budget" can be exceeded while the trimmer reports the history as fitting.

6. **Every result must answer a call.** Resume refuses to ask the model again with an unanswered call because
   "providers reject" it (`ChatClientRuntime.cs:525`), and `ExtractUnansweredFunctionCalls` (`:1097`, `:1139`) treats an
   orphan call as work still to do. A trimmer that removes tool messages arbitrarily will produce exactly the payload
   shape the runtime calls invalid.

## Proposed contract

A reducer contract in `MyAgents.Core` plus an option on the chat runtime, so the bound is applied where tool messages
actually exist.

```csharp
namespace MyAgents.Core.Execution;

/// <summary>Decides how an accumulated tool result is represented once it is no longer recent.</summary>
public interface IToolOutputReducer
{
    /// <summary>
    /// Returns the text to keep in the transcript for a result whose payload exceeds the allowance.
    /// Implementations must be deterministic for a given input.
    /// </summary>
    ValueTask<string> ReduceAsync(ToolOutputReduction reduction, CancellationToken cancellationToken = default);
}

public readonly record struct ToolOutputReduction(
    string ToolName,
    string CallId,
    string Preview,
    int OriginalLength,
    int MaxCharacters,
    int Round);
```

```csharp
namespace MyAgents.Runtime.Chat;

public sealed class ToolOutputBudget
{
    /// <summary>Most recent tool results kept verbatim. Older results are reduced.</summary>
    public int KeepRecentResults { get; set; } = 2;

    /// <summary>Maximum characters kept per result, applied to every result including recent ones.</summary>
    public int MaxResultCharacters { get; set; } = 4_000;

    /// <summary>Optional reducer. Defaults to a preview reducer that keeps the head of the payload.</summary>
    public IToolOutputReducer? Reducer { get; set; }
}
```

`ChatClientRuntimeOptions.ToolOutputBudget` is `null` by default, which preserves today's behaviour exactly.

### Semantics

- The budget is applied **after each completed round and before the next provider request, and before the checkpoint is
  written**. A resumed turn therefore starts from a transcript no larger than the one the reducer produced.
- Two independent triggers, because they solve different problems: **age** (a result older than the most recent
  `KeepRecentResults` results is reduced even when it is small, so a long turn cannot accumulate an unbounded number of
  medium results) and **size** (a result longer than `MaxResultCharacters` is reduced even inside the keep window, so a
  single oversized payload cannot pass).
- The reduction input carries the head of the payload as `Preview` and the allowance as `MaxCharacters`, so a custom
  reducer can decide how much of the preview to keep. The default reducer renders it as JSON with web-style camelCase
  names: `{"elided":true,"tool":"get_stock","callId":"call-3","originalChars":20481,"keptChars":4000,
  "maxCharacters":4000,"round":2,"preview":"…"}`.
- Tool **messages are never removed and their `CallId` is never changed**, so call pairing is preserved by construction
  rather than by a repair pass (constraint 6).
- Assistant `FunctionCallContent` arguments are **not** reduced. They are bounded by what the model emits, they are
  small relative to results, and reducing them would break the identity of the call the result answers.
- Reduction is reported to `AgentTurnTelemetry` as a settable `ToolOutputCharsElided` property (not a new positional
  constructor parameter, so existing callers keep compiling), counting characters dropped from the prompt. A result
  whose preview still carries the whole payload counts as zero even though it is re-framed.
- All bounds are character-based and allocation-free when nothing exceeds them, matching the existing trimmer's
  approach and keeping the whole path scorable by the deterministic suite.

## Failure semantics

- A reducer that throws fails the turn with the original exception; the budget does not silently fall back to
  unbounded output.
- `MaxResultCharacters` below 1 and `KeepRecentResults` below 0 throw `ArgumentOutOfRangeException` at option
  validation time, following `ChatClientRuntime`'s existing option checks (`ChatClientRuntime.cs:34`).
- `ContentParts` on a tool result are reduced to text by the default reducer. A caller that needs binary results
  intact must set `KeepRecentResults` high enough to cover the turn or supply a reducer that returns them unchanged;
  this case is a documented limit, not a silent truncation, because there is no lossless text projection of a
  `DataContent` payload.

## Deterministic test plan

Tests live in `community/tests/MyAgents.Community.Tests` and use `MyAgents.Testing` doubles with a scripted
`IChatClient`, so no provider is involved:

1. **Under the bound, nothing changes.** A turn whose results are all small returns the same transcript bytes and
   reports zero elided characters.
2. **One oversized result is truncated, not dropped.** A single 200 KB result with `MaxResultCharacters: 4_000` leaves
   a message with the same `CallId`, a preview prefix, and the original length recorded.
3. **Older results are reduced, recent ones are intact.** Three rounds with `KeepRecentResults: 2` leave the last two
   results verbatim and the first reduced.
4. **Pairing survives.** After reduction every `FunctionResultContent.CallId` still matches a
   `FunctionCallContent.CallId` in the same transcript, asserted structurally rather than by string comparison.
5. **The checkpoint is written reduced.** With a `IPersistAgentTurnCheckpoint` double, the saved transcript is already
   within the bound, and resuming from it produces a prompt no larger than a fresh turn with the same budget.
6. **Budget off by default.** With `ToolOutputBudget` unset, a 200 KB result is passed through verbatim, pinning the
   compatibility promise.
7. **Streaming path applies the same bound.** The same assertions hold for `InvokeStreamingAsync`.
8. **Reducer failure fails the turn** and surfaces the reducer's exception type.
9. **Option validation** rejects `MaxResultCharacters: 0` and `KeepRecentResults: -1`.

A live LFM3 case is out of scope for this RFC; the inventory cohort in RFC 0015 already exercises a two-call turn and
can be extended later if the bound changes observed behaviour.

## Public API and versioning

Additive: one interface, one read-only record struct, one options class, one options property, one telemetry member.
`community/tests/MyAgents.Community.Tests/Baselines/MyAgents.Core.approved.txt` and
`MyAgents.Runtime.Chat.approved.txt` will need the new members. `ToolOutputBudget` defaults to `null`, so no existing
behaviour changes and `EnablePackageValidation` stays clean.

## Risks

- **Information loss on retried reads.** An older reduced result cannot be re-read by the model; a turn that needs an
  earlier result again must call the tool again. `KeepRecentResults` is the knob; the default of 2 keeps one full
  round-trip intact.
- **Preview text leaking into a prompt.** The default reducer keeps a header of the payload, which may contain data the
  operator would rather drop entirely. A reducer that returns a fixed marker removes that exposure.
- **Estimating against characters, not tokens.** Consistent with `CharacterTokenCounter`, but a caller with a real
  tokenizer gets a bound expressed in characters. `MaxResultCharacters` is deliberately not named in tokens.
- **The multi-modal budget defect (constraint 5) is not fixed here.** It is the same family of bug and should be a
  separate change; conflating them would make both harder to review.

## Implementation notes

Decisions taken while implementing, as requested on the reporting issue:

- **Reducer:** preview-and-keep-the-message is the default. Dropping whole exchanges was rejected because it removes the
  assistant call too and forces a pairing repair; model summarisation was rejected as a default because it is
  non-deterministic and cannot be scored by this suite, but remains available through `IToolOutputReducer`.
- **Default:** off. `ToolOutputBudget` is `null` unless set, so existing behaviour and `EnablePackageValidation` are
  unchanged.

Two facts surfaced only when the tests ran, and both changed the tests rather than the design:

1. **The first checkpoint of a round is the RFC 0013 journal flush**, written before the tools execute, so its
   transcript legitimately has no tool results. A test that assumed "first checkpoint has the first result" was wrong,
   and the checkpoint test now selects checkpoints that carry results.
2. **`JsonSerializer` defaults to PascalCase**, so the marker initially read `"OriginalChars"`. The default reducer now
   serialises with web defaults; the marker is part of what a model sees, so its shape is deliberate rather than
   accidental.

Status: implemented with tests 1-9 green, baselines updated for `MyAgents.Core` and `MyAgents.Runtime.Chat`, and the
context-window docs section extended. The multi-modal budget defect in constraint 5 is untouched.

## Implementation order

1. This RFC, plus a tracking issue.
2. Tests 1-9 above, written first and failing.
3. `ToolOutputBudget`, `IToolOutputReducer` and the default preview reducer; apply at the round boundary and before
   checkpoint creation.
4. Baseline updates, docs (`docs-src/docs/core/sessions-and-turns.md` context-window section and the tooling page),
   Release build with zero warnings, full suite.
5. Separate follow-up for constraint 5 (part-aware token counting).
