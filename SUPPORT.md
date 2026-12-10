# Support

<!--
  Machine-readable support metadata (RFC 0012 R4). RepositoryHygieneTests reads this block and fails when the README,
  SECURITY.md, or the repository version disagree with it. Update it here first, then the documents that quote it.

  published:        the newest version on NuGet.org
  current-major:    the release line that receives features and fixes
  previous-major:   the line that receives security fixes only (empty until the next major ships)
  window-months:    how long the previous major receives security fixes after the next major's GA
-->
<!-- myagents-support: published=2.0.0; current-major=2; previous-major=1; window-months=12 -->

## What is supported

MyAgents Community follows the policy in
[Support & Versioning](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/support-and-versioning.html):

- **Current line (`2.x`, published 2.0.0):** features, fixes and security updates.
- **Previous line (`1.x`, last published 1.6.0):** security fixes only, for twelve months after the 2.0.0 GA
  (until 2027-12-10). No new features, and no patch for the 1.6.0 lifecycle defects: those are fixed in 2.0.0 — see
  [Migrating to 2.0](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/2.0-migration.html).
- **Older lines (`0.x`):** unsupported. Preview releases only.

Why a release is not cut early, and what a release line guarantees, is in
[How a release is gated](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/support-and-versioning.html#how-a-release-is-gated).

## Getting help

- Open a **Bug report** issue for reproducible defects.
- Open a **Question** issue for usage help, including the .NET SDK version, operating system, package versions, the
  backend (InMemory, SQLite or PostgreSQL), and a minimal example.
- Use the **Feature request** form to describe the problem a proposed change would solve.
- Report security issues privately using the instructions in `SECURITY.md`.

Please search existing issues before opening a new one. Do not post credentials, private customer data, or proprietary
source in an issue.

## What support means

Support is best effort and limited to the Community components described in the README. There is no SLA, no guaranteed
response time, and no commercial support attached to this repository.

Every published version stays installable on NuGet.org. **Available** is not the same as **supported**: a package keeps
its place in the feed forever, while fixes follow the support window above.

## Delivery guarantee

Durable runs are delivered **at least once**: a run is claimed again after a worker stops, so a handler may execute more
than once.

**Model tool calls are journalled (2.1.0, RFC 0013).** A tool call that completed before the interruption is replayed
from the checkpoint's journal and is **not invoked again**. A call that had started but not completed is re-invoked with
the same **operation id**, so an external system can deduplicate it: read it from `AgentToolContext.Current.OperationId`
inside the tool, or build your own key with `AgentRunContext.CreateOperationId(...)`. The window in which a side effect
can be repeated is therefore one call in flight, not a whole tool round.

**What is not promised is exactly-once side effects.** A handler's own work outside the tool path, and a call interrupted
mid-flight, can still repeat. Any tool that writes to an external system must treat the operation id as its
deduplication key.

## Compatibility promises

Compatibility, deprecation and data-format rules are stated once, in
[Support & Versioning](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/support-and-versioning.html).
Breaking changes are listed in the [2.0 migration guide](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/2.0-migration.html)
and linked from every `**Breaking:**` entry in the changelog.
