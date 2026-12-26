# Support and Versioning

This page is the support contract for MyAgents Community. If another document in this repository disagrees with it,
this page and `SUPPORT.md` win, and the discrepancy is a bug.

The machine-readable source of truth is the metadata block at the top of [`SUPPORT.md`](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/SUPPORT.md);
a test (`RepositoryHygieneTests.Support_policy_documents_agree_with_the_repository_version`) fails when the README,
`SUPPORT.md`, `SECURITY.md` and the repository version stop agreeing.

## Release lines

| Release line | Status | Security fixes | Notes |
| :--- | :--- | :--- | :--- |
| `2.x` | Current published line (2.4.1) | Yes | Durable execution environments (RFC 0019) and portable environment operations (RFC 0020); stored tool approval matching fix (#207) |
| `1.x` | Previous line (last published 1.6.0) | Yes — security fixes only, for 12 months after the 2.0.0 GA (until 2027-12-10) | No new features; no patch for the 1.6.0 lifecycle defects, which are fixed in 2.0.0 |
| `0.x` | Unsupported | No | Preview releases only |

**Support window (current major plus the previous major).** The current major receives fixes and security updates.
The previous major receives **security fixes only, for 12 months after the next major's GA**, and then moves to
unsupported. Older lines are unsupported. When a line leaves support, its entry here moves to the table above and the
release notes say so.

## What "support" means

Community support is best effort: issues, questions and pull requests are triaged by the maintainers, and security
reports are answered privately under [`SECURITY.md`](https://github.com/OmniTechSolutionsCA/MyAgents-Community/blob/main/SECURITY.md).
There is no SLA, no guaranteed response time, and no commercial support attached to this repository.

## Versioning and compatibility

MyAgents Community follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html). `AssemblyVersion` stays at
`1.0.0.0`, so a package upgrade never forces a binding redirect.

- **Major:** public API removals or signature changes, changed default behaviour a caller can observe, or a data
  format that older code cannot read (including a database schema version).
- **Minor:** additive API and behaviour that is off by default; new packages.
- **Patch:** fixes that do not change documented behaviour.

Three mechanisms keep that honest:

1. **Package validation.** Every packable project is validated against the last published baseline
   (`PackageValidationBaselineVersion`). A public API change fails the build unless a reviewed
   `CompatibilitySuppressions.xml` entry names the change, the reason, and the migration note.
2. **Public API baselines.** The in-repo test suite compares each package's surface against
   `community/tests/MyAgents.Community.Tests/Baselines/*.approved.txt`.
3. **Migration notes.** Every `**Breaking:**` entry in `CHANGELOG.md` links to a section of the
   [2.0 migration guide](2.0-migration.md), and a test enforces both directions.

### Deprecation policy

A public API is marked `[Obsolete]` with a replacement for at least one minor release before it is removed in a major
release. Exceptions (a security defect, or an API that cannot be implemented correctly) are called out in the release
notes with the reason.

### Data and schema compatibility

Every durable component (`runs`, `schedules`, `rate_limit`, `approvals`, `memory`) records its schema version in a
`myagents_schema` table in the same database. On startup a node:

1. takes the schema advisory lock,
2. reads the component's version, treating a database created by 1.6.0 as the baseline,
3. applies the migration steps between that version and the one it writes, in order, inside one transaction,
4. refuses to start with `SchemaVersionMismatchException` when the database is **newer** than the build (a newer node
   migrated it) or **older** than the build can read.

The refusal names the component, the database version, the supported version and the action, and it happens before any
work is claimed. Mixed-version clusters are therefore impossible rather than merely discouraged. Upgrading across a
schema version is documented in the migration guide for that release; within `2.x`, minor releases upgrade in place.

## How a release is gated

A major release ships only when every gate below passes; there is no calendar bake:

1. **Compatibility:** package validation against the last published release is green, and every intentional break has a
   reviewed suppression naming its reason and its migration note.
2. **Upgrade rehearsal:** the new version is started against a database written by the *published* previous release —
   `eng/release/rehearse-upgrade.ps1` creates one with the 1.6.0 packages and asserts that the 2.0.0 build migrates it
   with every run's state, output and scope intact, and that a run left queued or waiting is still claimable.
3. **Schema refusal:** a node refuses a database stamped with a schema version it cannot read, naming the component and
   both versions. The guard is one-directional: 1.6.0 has no schema stamp, so it cannot refuse anything — every node
   must be upgraded together, which is what the migration guide says.
4. **Load and soak:** the load suite passes three times in a row and the soak passes with zero lost leases, exact row
   accounting and a flat managed heap, with the numbers published. The gate soak is five minutes; a longer window is
   run on demand.
5. **Coverage:** line coverage is at or above the floors in `eng/coverage/coverage-floors.json`, enforced on every pull
   request that can measure it and again before a tag is published from.
6. **Documentation:** every breaking change has a migration note, and the support documents agree with each other.

A release candidate is optional. It is used when a gate fails for a reason that only external usage can explain; an RC
is supported the same way as the release it precedes. 2.0.0 shipped directly to general availability under this rule,
with gates 2, 4 and 5 as the replacement for a bake window.

## How versioning is enforced

The rules above are not conventions; they fail the build:

| Rule | Enforced by |
| :--- | :--- |
| A public API or behaviour change against the last published release is caught | `EnablePackageValidation` + `PackageValidationBaselineVersion` on `dotnet pack` (baseline `2.0.0` since the release; every packable package is validated, with no opt-outs) |
| An intentional break is recorded, with a reason and a migration note | `Compatibility_suppressions_name_a_migration_note` |
| A break is announced | `Every_breaking_change_links_to_a_migration_note` (both directions) |
| The next version number matches the kind of change | `Unreleased_version_bump_matches_its_changes` (breaking → major, additions → minor, fixes → patch) |
| The next version number matches the **measured** API delta, not just what the changelog says | `Public_api_delta_since_the_published_release_requires_a_matching_version_bump` — compares the approved baselines at tag `v<published>` against the baselines now, so adding surface without an entry is no longer invisible |
| The package metadata properties agree, and binding stability is preserved | `Version_properties_agree_and_assembly_version_is_stable` |
| The support documents quote one policy | `Support_policy_documents_agree_with_the_repository_version` |
| A node refuses a schema it cannot read, and upgrades in place otherwise | `SchemaVersionTests` (SQLite and PostgreSQL, including a mixed-version node) |
| A real database from the previous release upgrades, with its data still usable | `eng/release/rehearse-upgrade.ps1` (run before a tag; output recorded in the tracking issue) |
| Coverage does not fall below the committed floors | `eng/coverage/check-coverage.py` in both release-blocking workflows |
| A tagged version is the version that was tested | `publish-nuget.yml` refuses a tag that is not `v<Version>` |

### Why the changelog sections alone were not enough

The section-based check reads `[Unreleased]`, so a release that added public surface and wrote no entry looked exactly
like a release that changed nothing: no `### Added` heading, no additions, patch accepted. That is how two additive API
changes reached `main` while `[Unreleased]` still declared a patch.

The gate now measures the delta from the artifacts that record it — the approved API baselines — against the tag of the
version users actually have, taken from the `myagents-support` metadata in `SUPPORT.md`. Adding a public member forces a
minor or major decision, whether or not anyone documented it, and the failure message names the members so the fix is a
version decision rather than a hunt.

The check needs tags and history, so the validation workflow checks out with `fetch-depth: 0`. Where that is missing it
**fails** under GitHub Actions rather than skipping, because a version gate that quietly opts out in CI would recreate
the blind spot.

## Reporting a problem

Use the repository issue forms for defects and questions, and the private reporting path in `SECURITY.md` for suspected
vulnerabilities. Include the package versions, the .NET SDK version, the backend (InMemory, SQLite or PostgreSQL) and a
minimal reproduction.
