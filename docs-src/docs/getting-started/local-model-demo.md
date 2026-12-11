# Local model demo

The inventory demo runs ten synthetic cases through MyAgents with Liquid AI LFM3-1.7B Q4_K_M on a GitHub-hosted Ubuntu CPU runner. The job downloads the weights from Liquid AI and verifies their digest.

The suite covers four direct stock lookups, three product-name lookups that require two ordered tool calls, and three missing-input cases that should ask a question before invoking a tool. A case passes when its executed tool names and arguments match the expected sequence and its final answer matches the expected integer or asks about the missing field.

The sample validates the prompt against its fixed inventory vocabulary. For an explicit SKU, MyAgents exposes only the stock tool. For a product name, MyAgents exposes both lookup tools. Missing or ambiguous input produces an application-generated clarification before the model or tools run. These clarification cases measure the sample's validation, while the seven lookup cases measure live model behavior.

The job summary reports download and startup separately from warm-turn latency. The downloadable JSON Lines scorecard includes prompts, final answers, expected and observed tool calls, and timing for each case. See the [workflow runs](https://github.com/OmniTechSolutionsCA/MyAgents-Community/actions/workflows/lfm3-inventory.yml) for results.

The same workflow reports three additional feature cases. The sample passes prior messages into a streamed follow-up and checks that the model receives that history and recalls a reference code. A receipt case checks the forwarded JSON schema and validates the returned fields. An in-process approval case holds a synthetic stock write until an approval policy edits the proposed quantity, then checks the write and final answer. The scorecard reports runtime and model verdicts independently.
