# RFC 0017 — A token budget that can see content parts

- **Status** Proposed
- **Scope** `MyAgents.Core` context-window trimming
- **Related** [RFC 0016, bounding tool output](0016-tool-output-budget.md)

## Problem

`TokenBudgetTrimmer` measured only `AgentMessage.Content` (pre-change
`MyAgents.Core/Middleware/ContextWindowMiddleware.cs:244` and `:263`). `AgentMessage` documents that field as holding
"a text summary or is empty" once `ContentParts` is set (`MyAgents.Core/Agents/AgentMessage.cs:3-9`), so a message whose
payload is an image, a document, a PDF or a text part contributed roughly nothing to the budget. A caller could
configure a token budget, stay under it, and still send a prompt dominated by unmeasured parts.

This is the same blind spot RFC 0016 leaves open from the other side: that RFC bounds tool output inside the turn, this
one fixes the accounting for anything carried in `ContentParts`.

## Goals

1. Charge a message for what it actually contributes to the prompt.
2. Keep every existing `ITokenCounter` implementation working, without requiring a new member.
3. Be deterministic and allocation-free, so trimming stays scorable by the deterministic suite.

## Non-goals

- Modelling any specific provider's image, audio or document pricing. Encoded size is used as a documented proxy.
- Changing `SlidingWindowTrimmer`, which counts messages rather than tokens.
- Estimating tokens for tool results inside a turn; that is RFC 0016.

## Verified platform constraints

1. **`Content` is a summary, not the payload.** `AgentMessage.cs:3-9` states that when `ContentParts` is set,
   `Content` "holds a text summary or is empty", and `FromParts` fills it from `textSummary` and defaults it to
   `string.Empty` (`AgentMessage.cs:47-52`). Counting only `Content` therefore under-charges any parts-bearing message,
   and charges a part-only message nothing at all.
2. **Parts are a closed hierarchy with a byte payload or a URI.** `AgentContent.cs:17-81` defines `TextAgentContent`,
   `ImageAgentContent`, `DataAgentContent`, `AudioAgentContent`, `VideoAgentContent`, `DocumentAgentContent` (each with
   `ReadOnlyMemory<byte> Data`) and `UriImageAgentContent` (a `Uri`). Every binary part can therefore be measured
   without decoding it.
3. **The existing counter's unit is characters.** `CharacterTokenCounter` divides length by four
   (`ContextWindowMiddleware.cs:198-205`). Binary parts are sent base64-encoded, where three bytes become four
   characters, so the same heuristic applies to the encoding length without allocating the encoded string.
4. **`ITokenCounter` is public and implementable by callers.** Adding an abstract member to it would break every
   external implementation, which package validation would not catch because it is source-compatible only in the other
   direction. A separate interface is required.

## Proposed contract

A new optional interface in `MyAgents.Core`, implemented by the built-in counter:

```csharp
public interface IContentTokenCounter
{
    /// <summary>Returns the token cost attributable to a content part.</summary>
    int CountContent(AgentContent content);
}
```

`CharacterTokenCounter` implements it:

| Part | Charge |
| --- | --- |
| `TextAgentContent` | `CountTokens(Text)` — exact under the existing heuristic |
| `ImageAgentContent`, `DataAgentContent`, `AudioAgentContent`, `VideoAgentContent`, `DocumentAgentContent` | tokens for the base64 length of `Data`: `ceil(((bytes + 2) / 3 * 4) / 4)`, minimum 1 |
| `UriImageAgentContent` | `CountTokens(Uri.ToString())` |
| anything else | `CountTokens(ToString())` |

`TokenBudgetTrimmer` computes a message's cost as:

- no parts → `CountTokens(Content)`, exactly as before;
- parts and a counter implementing `IContentTokenCounter` → the sum of `CountContent` over the parts;
- parts and a counter that does not → the sum of `CountTokens` over its **text** parts, plus `Content` when the message
  has no text part; a binary part stays uncountable, which is the documented limit rather than a claim that it is free.

`Content` is added only when no text part exists, so a message that carries both its text and the same text as
`textSummary` is charged once.

## Semantics and failure

- Trimming keeps its existing shape: system messages are never dropped, non-system messages are dropped oldest-first
  until the total fits, and a history already inside the budget is returned as the same instance
  (`ContextWindowMiddleware.cs:276-277` after the change).
- A message that survives trimming is returned untouched, parts included.
- `CountContent` throws `ArgumentNullException` for a null part; the trimmer never passes one.

## Test plan

`community/tests/MyAgents.Community.Tests/ContentPartTokenBudgetTests.cs`, all deterministic:

1. An image-only message over the budget is dropped.
2. A text-part-only message over the budget is dropped.
3. A history inside the budget is returned by identity.
4. A kept multimodal message keeps the same `ContentParts` instance.
5. `CharacterTokenCounter.CountContent` returns 1 000 for a 3 000-byte image and for a document, 2 for eight
   characters, a positive count for a URI part, and 1 for an empty binary part.
6. A counter without part support still counts text parts and leaves the binary part uncountable.
7. A message with no parts is still charged by `Content`.
8. A message with a text part and an identical `textSummary` is charged once.

## Risks

- **Encoded size over-charges some images.** A provider that bills per tile may charge less than the base64 length
  implies, so an image-heavy history is trimmed earlier than strictly necessary. That direction is safe for a budget
  whose purpose is to stay inside a limit, and a provider-aware `IContentTokenCounter` corrects it.
- **Behaviour change for callers with custom counters.** Their text parts are now counted, where before they were not.
  This is the defect being fixed; it is noted in the docs page rather than hidden behind a flag, because a budget that
  silently ignores text is the failure mode being removed.
- **No regression test pins per-provider pricing.** There is nothing to pin: the proxy is documented, not measured.

## Versioning

Additive: one new interface and one new member on `CharacterTokenCounter`. `MyAgents.Core.approved.txt` gains two
entries. No existing member changes shape, so `EnablePackageValidation` stays clean.

## Implementation order

1. This RFC and a tracking issue.
2. The eight tests above, written first and failing.
3. `IContentTokenCounter`, `CharacterTokenCounter.CountContent`, and the message-cost helper in `TokenBudgetTrimmer`.
4. Baseline update, docs, Release build with zero warnings, full suite.
