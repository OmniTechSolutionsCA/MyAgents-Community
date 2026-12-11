# RFC 0014 — Local small-model demo

- **Status** Proposed
- **Scope** Community sample and GitHub Actions
- **Location** `design/0014-local-small-model-demo.md`

The [first milestone](https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/88) runs one direct lookup after an unscored warm-up. It validates the actual call and a tool-derived quantity, then records cold setup and warm turn timing. The remaining fixtures and tuning experiments follow after compatibility is established.

### Input routing experiment

The [unguided ten-case baseline](https://github.com/OmniTechSolutionsCA/MyAgents-Community/actions/runs/48710073023) exposed redundant SKU resolution and tool calls with incomplete inputs. The sample now validates the prompt against its inventory vocabulary before creating a session. A missing or ambiguous field yields a deterministic clarification with zero model requests. An explicit SKU exposes only the stock tool to MyAgents. A known product name still exercises the dependent tools in order. The same prompts and expected tool traces are scored again, with zero expected model requests for application-generated clarifications. Those cases measure the application path, while the direct and dependent cases continue to measure live LFM3 tool use.

## Problem and goals

Show whether a 1.7B model can complete useful tool-driven tasks through MyAgents on a standard GitHub CPU runner. Publish enough evidence to reproduce the run and identify failures. The demo uses synthetic inventory and read-only tools. A hosted chat service, general model ranking, and runtime API changes are outside scope.

## Verified platform constraints

1. The current sample already constructs an OpenAI-compatible `IChatClient` with a configurable endpoint and permits HTTP on loopback. It registers MyAgents, creates an agent session, and invokes a read-only tool through the normal runtime. See [ChatWithTools/Program.cs](../community/samples/ChatWithTools/Program.cs#L10-L68).
2. The chat runtime resolves execution budgets before calling the model and records an `agent.turn` activity. The sample can measure calls through a chat-client wrapper and tool bodies through the sample tools. See [ChatClientRuntime.cs](../MyAgents.Runtime.Chat/ChatClientRuntime.cs#L94-L104) and [the model invocation](../MyAgents.Runtime.Chat/ChatClientRuntime.cs#L149-L174).
3. The repository already has a manually dispatched workflow outside the normal validation path. The live model demo follows that pattern. See [load.yml](../.github/workflows/load.yml#L7-L20) and [community-validation.yml](../.github/workflows/community-validation.yml#L45-L68).
4. The official [Liquid AI Q4_K_M GGUF](https://huggingface.co/LiquidAI/LFM3-1.7B-GGUF) weighs 1,099,627,808 bytes. [Public Ubuntu runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners#standard-github-hosted-runners-for-public-repositories) provide four vCPUs and 16 GB RAM. [LFM3 generates structured tool syntax](https://huggingface.co/LiquidAI/LFM3-1.7B#tool-calling), so the selected server build and chat template must expose parsed tool calls to the OpenAI-compatible client.

## Proposed sample

Use two tools with short schemas. `find_sku(product_name)` returns the ID for a known product. `get_stock(sku, warehouse)` returns a fixed quantity. A ten-case fixture covers four direct stock lookups, three dependent lookups, and three cases that require clarification before any tool call. Start each case in a fresh MyAgents session. Score the ordered tool names and arguments separately from the final answer. Require the expected quantity for successful lookups and a question about the missing field for clarification cases.

Keep expected answers and tool traces in the evaluator. Publish per-case outcomes, short final answers, tool invocations, timings, and setup metadata. Publish prompts for reproducibility. Keep hidden reasoning and raw server transcripts out of public artifacts.

## Execution and performance

- Dispatch manually on `ubuntu-24.04`. Pin a compatible prebuilt `llama.cpp` release, model revision, and SHA-256. Fetch the weights from Liquid AI into runner scratch space and verify the digest before use. If caching is justified by measured cold setup time, cache by model digest and verify on hits too. The workflow publishes reports without redistributing weights. See the [model license](https://huggingface.co/LiquidAI/LFM3-1.7B-GGUF/blob/main/LICENSE).
- Start one CPU server bound to loopback and use one inference slot. Begin with four threads and a 2K context. Keep a single server hot across fixtures. Run an unscored warm-up and a wire-level smoke check that verifies structured calls, arguments, and consumption of a tool result.
- Start with a fixed low-temperature configuration and a bounded output budget, including reasoning. Pilot two versus four inference threads and a shorter versus default reasoning budget with identical prompts. Freeze the fastest configuration that preserves task success and publish the chosen settings. Keep the scorecard workload serial for the first version.
- Measure cold download and startup separately from warm end-to-end latency. For each case record model-request count, client request wall time, tool body wall time, total turn time, and token counts when supplied. With serial work, subtracting model-request and tool body time gives an approximation of host work, including instrumentation. A separate scripted-client run provides a repeatable framework baseline and can be repeated enough to report a distribution.
- Provisional pilot targets are a warm median below five seconds for direct lookups, below ten seconds for dependent lookups, and a total job below five minutes on a cache hit if caching is used. These are tuning targets pending measurements. Report per-case times and median by workload instead of drawing tail-latency conclusions from ten cases.

## Failure handling and acceptance

A checksum mismatch, server startup error, or incompatible tool-call response fails the run with stage-specific diagnostics. Bound the job and each case, and stop a case after two tool rounds plus its final response. Model mistakes and timeouts count against the result and stay visible in the report. A public demo needs at least one verified example of each case type through the real runtime, a complete scorecard, and clear runner and model provenance.

## Deterministic verification

Use scripted chat clients to verify exact calls and arguments, ordered dependencies, clarification without tool execution, wrong-answer scoring, timeout classification, and report totals. Verify that a scripted tool result reaches the next model request through MyAgents. Keep live model runs in the demo workflow.
