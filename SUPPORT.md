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

Durable runs are delivered **at least once**: if a worker stops after an external call executes but before the
checkpoint commits, that call can be repeated. Tools that write to an external system must pass an idempotency key —
`AgentRunContext.CreateOperationId(...)` builds one — so a repeat is harmless. Journalled recovery of completed calls
(issue #52) is not part of 2.0; it becomes its own design document unless a concrete workload needs exactly-once side
effects.

## Compatibility promises

Compatibility, deprecation and data-format rules are stated once, in
[Support & Versioning](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/support-and-versioning.html).
Breaking changes are listed in the [2.0 migration guide](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/2.0-migration.html)
and linked from every `**Breaking:**` entry in the changelog.
