# Local model demo

The inventory smoke test runs a synthetic read-only stock lookup through MyAgents with Liquid AI LFM3-1.7B Q4_K_M on a GitHub-hosted Ubuntu CPU runner. The job downloads the weights from Liquid AI and verifies their digest.

The job summary records download and server startup time separately from the warmed lookup. The lookup passes when MyAgents invokes the stock tool with the expected arguments and the model returns the quantity from the tool result. See the [workflow runs](https://github.com/OmniTechSolutionsCA/MyAgents-Community/actions/workflows/lfm3-inventory.yml) for observed timings. The single lookup is a compatibility smoke test.
