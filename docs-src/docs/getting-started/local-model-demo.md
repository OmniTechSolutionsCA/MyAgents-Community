# Local model demo

The inventory demo runs ten synthetic cases through MyAgents with Liquid AI LFM3-1.7B Q4_K_M on a GitHub-hosted Ubuntu CPU runner. The job downloads the weights from Liquid AI and verifies their digest.

The suite covers four direct stock lookups, three product-name lookups that require two ordered tool calls, and three missing-input cases that should ask a question before invoking a tool. A case passes when its executed tool names and arguments match the expected sequence and its final answer matches the expected integer or asks about the missing field.

The job summary reports download and startup separately from warm-turn latency. The downloadable JSON Lines scorecard includes prompts, final answers, expected and observed tool calls, and timing for each case. See the [workflow runs](https://github.com/OmniTechSolutionsCA/MyAgents-Community/actions/workflows/lfm3-inventory.yml) for results.
