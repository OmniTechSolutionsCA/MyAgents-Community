# RFC 0022 — Structured-output failure normalization and billable attempt accounting

## Problem

Provider-side structured-output enforcement is not a correctness boundary. Anthropic models can return
HTTP 200 with `stop_reason: "schema_enforcement_failed"`, empty or truncated content, and omitted invalid
strict tool calls, while Bedrock returns a 400 or stream error and OpenAI-compatible endpoints can report
`finish_reason: "length"`. Generated tokens remain billable in all these cases.

`StructuredOutputMiddleware<T>` currently:
- only notices empty assistant text and `JsonException`;
- appends failed provider output to retry history, even when the provider says to discard it;
- discards telemetry from earlier attempts and only returns the final attempt;
- falls through after the retry loop if `JsonSerializer.Deserialize<T>` returns `null`, invoking `next` once too many;
- relies on the default streaming bridge.

## Goals

- Normalize structured-output failures into explicit internal kinds:
  `schema_enforcement_failed`, `truncated`, `refusal`, `provider_rejected`, `provider_stream_error`,
  `empty_output`, and `json_mismatch`.
- Discard unsafe provider responses (schema enforcement failures, truncation, refusal, provider/stream errors,
  empty output) from retry history; keep the existing corrective history only for local JSON mismatches.
- Fail explicitly after the final attempt for empty, `null`-deserialized, or malformed responses, with no extra
  `next` call.
- Aggregate billable telemetry across all attempts (tokens, duration, tool calls, elided tool-output characters).
- Preserve provider finish/stop reasons from `ChatClientRuntime` through an internal turn-capability signal so no
  public API is added in the 2.4.2 patch release.

## Non-goals

- Full JSON Schema validation beyond C# deserialization.
- Retrying successful-but-semantically-wrong JSON.
- Public API additions or a change to the at-least-once execution contract.

## Verified constraints

- `MyAgents.Core` does not reference `Microsoft.Extensions.AI`; provider signal propagation uses a plain internal
  record in `MyAgents.Core/Agents/`.
- `RepositoryHygieneTests.Public_api_delta_since_the_published_release_requires_a_matching_version_bump` forbids
  public API additions when the changelog targets the 2.4.2 patch release.
- `AgentTurnTelemetry` is a public sealed record with no attempt-count field; attempt counts are exposed via
  `Exception.Data`, the normalized failure message, and an internal turn capability summary.
- `ChatResponse.FinishReason` and `AdditionalProperties` are available in the pinned `Microsoft.Extensions.AI`
  abstractions; `ChatClientRuntime` is the boundary that converts them to `AgentMessage`.
