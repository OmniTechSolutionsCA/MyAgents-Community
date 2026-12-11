# Local model demo

This page describes the live-model workflow and what its results do and do not establish. For the pending design work behind it, see [RFC 0015](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/design/0015-lfm3-feature-verification.md).

## What runs

`.github/workflows/lfm3-inventory.yml` runs fourteen cases against Liquid AI LFM3-1.7B Q4_K_M through MyAgents. The job pins and verifies the weights and the llama.cpp CPU build by digest, starts the server on a GitHub-hosted Ubuntu runner, and drives the sample at [community/samples/LfmInventory](https://github.com/OmniTechSolutionsCA/MyAgents-Community/tree/main/community/samples/LfmInventory). It runs only when dispatched from the Actions tab: pull request path filters are evaluated against every file in a diff, so a sample change would make each later documentation commit pay for a model run.

Ten cases are inventory lookups. Four give an explicit stock-keeping unit, three give a product name that needs two ordered tool calls, and three omit the product or the warehouse. A case passes when the executed tool names and arguments match the expected sequence and the final answer matches the expected integer — or, for a missing input, when the reply asks about the missing field.

Four cases exercise MyAgents features against the same model:

- **Streamed history recall.** The first turn supplies a reference code. The second turn passes the earlier user and assistant messages explicitly and streams the reply. The case checks the provider-bound history, counts non-empty chunks, and compares the assembled text with the code.
- **Structured output.** A receipt schema with `additionalProperties: false` is set through the turn capabilities. The case checks that the runtime forwards that schema unchanged, then validates the returned JSON independently.
- **Approval with edits.** A synthetic stock adjustment is held by an approval policy until the policy approves a different quantity. The case checks that no write happened while the decision was pending, that exactly one write committed with the edited value, and that the reply reports that value. The model proposal is scored separately from the write.
- **Approval rejection.** The same adjustment is held and then rejected. The case checks that the turn fails with a refusal that names the rejection, that no write reached the store, and that the store value is unchanged. The model proposal is scored separately from the refusal.

## Repeats

The workflow runs the suite as three independent jobs and finishes with a comparison job. Runtime verdicts must agree across all three repeats, and a missing repeat scorecard fails the run. Model verdicts are reported as a pass rate rather than a hard requirement, because a small model at temperature 0 can still decide differently from one run to the next; timings are reported as a range over the repeats. Each job also reports its own download, setup, and server-startup time separately from warm-turn latency.

## What the results show

Each case reports a **runtime** verdict and a **model** verdict, and the job summary prints both next to every case. The runtime verdict covers behaviour the framework owns: forwarded history, forwarded schema, no write before approval, one committed write. The model verdict covers behaviour the model owns: which quantity it proposed, which value it reported, which fields it returned.

The three missing-input cases never contact the model. The sample validates the prompt against its fixed inventory vocabulary and asks its own clarifying question, so those cases measure the sample's routing while the seven lookup cases measure live model behaviour. For an explicit stock-keeping unit the sample exposes only the stock tool; for a product name it exposes both lookup tools.

Every run uploads a JSONL scorecard containing prompts, expected and observed tool calls, answers, verdicts, timings, and errors. Failures stay in the artifact and in the summary; a run that produces an incomplete scorecard fails rather than reporting a partial total as complete. Download and setup time is reported separately from warm-turn latency.

## What the results do not show

- **One model, one quantization, one runner.** The cases cover the pinned configuration in the workflow. They are not a compatibility claim for other models, sizes, quantizations, providers, or accelerators.
- **One run is not repeatability.** Three repeats in one dispatch bound variance within that dispatch. They say nothing about day-to-day variance, other runners, or longer suites.
- **A small model is not the framework.** A 1.7B model passes or fails these cases at temperature 0 with a small output budget. A model verdict says what that model did on a public case, not what MyAgents or a larger model will do.
- **Most of the framework is still unverified against a live model.** Durable run recovery and fencing, scheduling, MCP, memory and retrieval, NativeAOT tools, multi-agent routing, and tenant isolation are covered by deterministic tests only. Treat a passing live cohort as evidence for the paths it names, not for the rest.
