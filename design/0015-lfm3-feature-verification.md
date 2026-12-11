# RFC 0015 — MyAgents feature verification with LFM3

- **Status** Proposed
- **Scope** Public MyAgents Community capabilities and documented integration examples
- **Predecessor** [RFC 0014, local small-model demo](0014-local-small-model-demo.md)

## Goal

Publish reproducible evidence that a pinned CPU-hosted LFM3 model can exercise the model-facing MyAgents paths and that each application or runtime guarantee holds under observable, independently checked conditions. Keep existing deterministic conformance tests as the acceptance gates for runtime guarantees. A trial covers the configuration and input exercised by that trial.

The [optimized inventory run](https://github.com/OmniTechSolutionsCA/MyAgents-Community/actions/runs/48712108134) is the seed cohort. Seven cases invoked LFM3, and three were answered by sample input validation before inference. Keep both counts in the report.

### First feature cohort

[Issue #90](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/90) tracks four live cases in the inventory CPU workflow:

- Session continuity and streaming give the model a reference code in one turn and recall it in a streamed follow-up. The sample passes the previous user and assistant messages explicitly, as [the session implementation](../MyAgents.Core/Agents/DefaultAgentSessionFactory.cs#L180-L204) constructs each turn from the supplied messages. Inspect the provider-bound history, count nonempty chunks, and compare their assembled text with the original code.
- Structured output supplies a receipt schema through the turn capabilities. Check that the runtime attaches the schema to the provider request, including the restriction against extra fields. Independently validate the returned JSON shape and its SKU and quantity values.
- Approval with edits gates a synthetic stock adjustment on an asynchronous approval decision. Check that the tool has made zero writes while the decision is pending and executes once with the edited quantity. Score the original model proposal and its use of the edited tool result separately. This case exercises the in-process approval path.
- Approval rejection gates the same adjustment and then refuses it. [The tool loop throws instead of running the tool](../MyAgents.Core/Middleware/FunctionCallingMiddleware.cs#L214-L233), so the refusal is the turn's observable result. Check that the turn fails with a message naming the rejection, that no write reached the store, and that the store value is unchanged. Persistent session grants stay in the deterministic suite ([`SqliteSessionApprovalMemory`](../community/tests/MyAgents.Community.Tests/AsyncHitlSuspendResumeTests.cs#L356-L390)); this cohort does not re-pin them live.

The workflow publishes inventory and feature verdicts independently. Infrastructure failures and partial reports remain visible. Scripted clients exercise successful results, missing or invalid output, and incorrect model proposals before live runs.

### Repeats and dispatch policy

A single run cannot support a repeatability or timing claim, so the workflow runs the suite as three independent matrix
jobs and adds a comparison job. That job reads every repeat scorecard and requires: all three present, every planned case
present in every repeat, and identical runtime verdicts for each case. Model verdicts are reported as a pass rate,
because a small model may decide differently between runs; timings are reported as a range with the median, never as a
claimed p50 from one run.

The trigger is `workflow_dispatch` only. GitHub evaluates `pull_request` path filters against every file in the diff, so
while the sample path was filtered in, each subsequent documentation commit to the same pull request started a full CPU
inference job.

Both scorecard scripts run under `set -o pipefail`; piping the summary through `tee` previously masked a failing exit
status. The comparison script was exercised against fixtures for four cases before dispatch: three agreeing repeats, a
repeat with a disagreeing runtime verdict (must fail), a repeat where the model verdict varies (must pass and report a
rate), and a missing repeat (must fail). It maps inventory rows (`TracePassed`/`AnswerPassed`) and feature rows
(`RuntimePassed`/`ModelPassed`) onto one verdict pair; the first draft assumed the feature field names for every row and
failed on the first inventory case.

### First live run and scorer correction

The first run of this cohort ([48713827240](https://github.com/OmniTechSolutionsCA/MyAgents-Community/actions/runs/48713827240)) on `9d09c33` scored 10/10 inventory cases, `session-streaming` and `structured-receipt` passed with runtime and model verdicts both true, and `approval-edits` returned runtime true with model false. The evidence shows the model proposed `{"sku":"P104","quantity":12}`, the runtime held the call, and exactly one write committed with quantity 9; the model then answered "The tool reported a quantity of **9**." The model verdict was false only because the scorer required the reply to equal the bare numeral `9`. That is a false negative: the claim under test is that the model used the edited tool result, not that it followed the phrasing instruction.

The scorer now asserts the proposal was the requested quantity and that the reply reports the edited quantity, with the bare-numeral form recorded as `QuantityOnly` evidence rather than a gate. `LfmFeatureTests` covers the bare numeral, the prose form, a stale original quantity, an unrelated reply, and an incorrect proposal before the change was made. Case IDs, prompts, fixtures, and the runtime assertions are unchanged, so the correction only affects the model verdict of this case; `session-streaming` still compares its reply with the reference code and carries the same strictness risk if a future reply adds prose.

## Verified platform constraints

1. [README capabilities](../README.md#capabilities) and the [documentation navigation](../docs-src/docs/toc.yml) enumerate the public feature groups. Use both for scope and check each named integration and package against the [solution](../MyAgents.Community.slnx).
2. The [inventory runner](../community/samples/LfmInventory/InventorySmoke.cs) already records model requests, tool traces, token usage, output, and timing. Its [workflow](../.github/workflows/lfm3-inventory.yml) pins and verifies the GGUF and CPU runtime and uploads the JSONL scorecard.
3. Keep model-dependent tests outside [Community validation](../.github/workflows/community-validation.yml). Existing [load and soak](../.github/workflows/load.yml) establishes backend performance under a separate workload. Preserve both results with their original workload definitions.
4. The current [LFM3 checkpoint](https://huggingface.co/LiquidAI/LFM3-1.7B) is a text-generation model. Exercise the runtime's multimodal transport with a deterministic client and inspect content parts. Native model understanding of image and audio requires a separate model and scorecard. An embedding model is a separate dependency if semantic retrieval is evaluated with live embeddings.

## Coverage matrix

Each row is a case family. Track individual subfeatures, implementations, and supported variants within the family so a single passing row cannot silently stand in for the rest. Link every case ID to the relevant docs page and its deterministic counterpart where one exists.

| Case family | LFM3 or application scenario | Evidence outside the model response |
| --- | --- | --- |
| Sessions, turns, and streaming | Ask for stock, then ask a follow-up that depends on the first turn. Repeat with streamed text. | Session isolation, ordered chunks, assembled output, and turn counters. Compare final facts for streaming and non-streaming. |
| Prompt registry and templates | Render a versioned instruction with a warehouse parameter and invoke the agent. | Resolved template version, interpolated prompt, and no prompt leakage between sessions. |
| Structured output and multimodal parts | Generate a small inventory receipt and validate it against a schema. Exercise image and audio parts through the deterministic transport case. | JSON schema validation and content-kind fidelity in tool results, checkpoints, and the provider adapter. |
| Delegate, custom, and NativeAOT tools | Call equivalent fixed-fixture tools through delegate, handwritten, and source-generated bindings. | Actual tool arguments and result. Build and launch a NativeAOT sample to verify its generated path. |
| Tool choice and error handling | Exercise automatic, disabled, required, and named tool choice. Inject a transient error followed by recovery. | Provider request options, call order, bounded retry count, and structured error delivered to the model. Deterministic cases cover loop limits, timeouts, and unknown tools. |
| MCP tools, prompts, and resources | Use a local MCP server serving the same stock fixture. | Server log proves invocation of the correct operation. Compare resource bytes and resolved prompt content. |
| Workflows and state graphs | Route a request through lookup and reconciliation stages. Fork independent lookups and aggregate results. | Node order, branch selection, joins, terminal state, and checkpoint state after restart. |
| Human approval and resume | Let LFM3 propose a synthetic inventory adjustment. Hold execution, then approve with edits or reject. | No write before approval, effective argument values, exactly one committed write on approval, and zero on rejection. Verify persistent session grants separately. |
| Durable runs, checkpoints, and replay | Submit a live LFM3 turn through a worker. Interrupt around tool-result persistence and let a second worker recover it. | Lease ownership, expired-owner fencing, stable operation ID, and one committed side effect under idempotent storage. Cover SQLite and PostgreSQL, with InMemory used for deterministic control cases. |
| Scheduling, dispatch, and scoped claims | Dispatch a scheduled stock report to its assigned worker. Wake a PostgreSQL worker through notifications. | Due time, scope and handler filters, ownership, notification wakeup, and fallback polling. Check lifecycle transitions across supported backends. |
| Control plane and tenant isolation | Submit two tenant-scoped LFM3 jobs, paginate their runs, and replay an eligible run. | Cross-tenant denial, quota enforcement, cursor totals, and idempotent replay. Verify API routes under an authenticated tenant fixture. |
| Memory, RAG, and retention | Ask about a synthetic inventory policy seeded into hybrid retrieval. Recall an earlier turn across a session boundary. | Retrieved document IDs and citations, expected rank, store persistence, retention expiry, and tenant filtering. Use known vectors for deterministic retrieval and score semantic embeddings in a separate cohort. |
| Guardrails, fallback, and resilience | Send an inventory request containing a fixed sample-policy violation. Inject a provider failure before a healthy response. | Blocking before downstream effects, fallback selection, circuit transitions, and no synthetic canary in the captured external payload. |
| Budgets, rate limits, and telemetry | Exhaust a short turn budget and submit two turns through a limited provider client. | Budget stop reason, no extra model call after exhaustion, limiter decisions, and correlated turn/tool spans. Use a test clock for timing-sensitive limits. |
| Multi-agent execution and model routing | Run two independently scoped inventory agents and a coordinator using the same local model. Select between named client registrations. | Agent and session IDs, inputs and outputs for each branch, join output, and chosen client registration. Multi-provider interoperability is a separate integration claim. |
| Aspire, templates, stores, and upgrades | Scaffold, build, and launch the documented host options against a local fixture. Run a seeded old-store upgrade through the documented upgrader. | Build and startup evidence, health check, registration graph, schema version, preserved state, and refusal to open an unsupported newer store. |
| Testing, evaluation, and load | Run a scripted comparison case and the same case against LFM3. Run existing worker load tests independently. | Deterministic assertions, evaluator results for each case, and separate load artifacts tied to the relevant workloads. |

## Scoring and publication

- Classify each assertion as model behavior, runtime behavior, or application behavior. Record whether each case contacted the model and whether its verdict depends on the model. Store both verdicts for cases combining inference and runtime assertions.
- Freeze case IDs, prompts, fixture hashes, expected outputs, and scorers before measuring. Use structured event traces, persisted records, and independent assertions. Preserve failures, skips with reasons, and supported variants that remain uncovered. Keep public challenge variants distinct from examples used while tuning; disclose that the cases are public.
- Pin the model, quantization, server build, decoding settings, framework revision, OS, and runner configuration. Record CPU information where available. Repeat the public suite across at least three jobs before reporting timing ranges or claiming repeatability. Report cold setup and warm times separately. Model failures and infrastructure failures get separate denominators and explicit counts.
- Use an opt-in GitHub Actions workflow. Keep a quick CPU cohort, a service-backed cohort for persistence and MCP, and an opt-in NativeAOT or deeper compatibility cohort. Do not add inference to release validation. Publish per-case JSONL and an Actions summary with model, runtime, and application counts.

## Implementation order and acceptance

1. Promote the inventory scorecard into reusable case-group reporting while preserving its existing fixtures and reproducible timing boundary. Add live session/streaming, structured output, and approval cases.
2. Add local MCP, retrieval and memory, and graph/orchestration cases. Prove execution traces before comparing final text.
3. Add real worker recovery, scheduling, tenant control-plane, and backend cohorts. Use stage-controlled failure injection and explicit persistence assertions.
4. Fill the remaining matrix cells, including tooling, deployment, and transport cases. Publish an index with the exact cases and variants exercised, their outcomes, and any uncovered claims.

Write deterministic NUnit tests for each scorer and fixture before adding its live scenario. Include a passing trace, a wrong answer with a correct trace, a plausible answer with a wrong trace, an infrastructure failure, and a skipped variant. Changes to the sample runner require a Release build and deterministic test pass before the public workflow is run.
