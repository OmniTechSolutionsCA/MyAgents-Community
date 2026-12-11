# RFC 0018 — Enforce the version bump from the API surface, not from prose

- **Status** Proposed
- **Scope** `community/tests/MyAgents.Community.Tests` hygiene tests, `community-validation.yml`
- **Related** [2.2.0 preparation](../CHANGELOG.md), [support and versioning](../docs-src/docs/releases/support-and-versioning.md)

## Problem

Two additive API changes reached `main` while `[Unreleased]` still declared `Targets **2.1.1**` — a patch — and contained
no entries at all. Every existing check passed:

- `Unreleased_version_bump_matches_its_changes` reads the **changelog sections**, so a section with no entries contains no
  additions, and a patch target is accepted. Writing nothing was indistinguishable from adding nothing.
- `Template_pins_…` compares template pins to `Directory.Build.props`, so it agrees with whatever version is declared.
- `EnablePackageValidation` compares the built package against the published one for *breaks*; additive members are
  explicitly allowed, so growth is invisible to it.
- `Support_policy_documents_agree_with_the_repository_version` constrains the published-state documents, not the delta.

The one artifact that actually recorded the growth was the public API baseline, and nothing compared it to the released
surface.

## Goals

1. Fail when the public API surface has grown or shrunk since the published release and the declared target version does
   not justify it — independent of whether anyone wrote a changelog entry.
2. Fail when the version moves forward and `[Unreleased]` says nothing about why.
3. Skip explicitly, never silently: a shallow clone must not turn the gate into a no-op.

## Non-goals

- Judging whether a changelog entry is *good*, or whether it describes the right feature.
- Replacing `EnablePackageValidation`, which catches breaks at pack time for published consumers.
- Enforcing anything about pre-release versions; the repository publishes `X.Y.Z`.

## Verified platform constraints

1. **The released surface is recoverable from history.** Release tags exist and are annotated (`git cat-file -t v2.1.0`
   → `tag`), and `git show v2.1.0:community/tests/MyAgents.Community.Tests/Baselines/MyAgents.Core.approved.txt`
   returns the 2.1.0 surface. Baselines are committed at that path
   (`community/tests/MyAgents.Community.Tests/Baselines/*.approved.txt`), one file per package.
2. **CI clones shallow by default.** `publish-nuget.yml:54-56` sets `fetch-depth: 0`; `community-validation.yml:31` uses
   the default depth of 1, so tags and the tagged files are absent during pull-request runs — the runs where a wrong
   target version is introduced. The checkout must be deepened for the gate to have anything to compare.
3. **The published version is machine-readable.** `SUPPORT.md:12` carries
   `<!-- myagents-support: published=2.1.0; … -->`, which the existing support-policy test already parses. That is the
   release the gate compares against, so the check asks "what changed since what users have", not "since the last tag of
   any kind".
4. **The changelog declares its target.** `ReadUnreleasedRelease` parses `Targets **X.Y.Z**` and the section headings;
   `ClassifyBump` already maps two versions to `major`/`minor`/`patch`. Both are private to
   `RepositoryHygieneTests` and are reused rather than reimplemented.

## Proposed behaviour

A delta is the set difference between the released and current baseline lines, per file:

| Delta | Required bump |
| --- | --- |
| lines removed (including a re-signed member, which appears as removal + addition) | `major` |
| lines added only | `minor` |
| neither | `patch` |

The gate fails when the declared target is below the required bump, or below the published version. It also fails when
the target is ahead of the published version and `[Unreleased]` contains no bullet, so a version can never move without a
reason.

Nothing about the baseline format changes: the comparison is line-set arithmetic over `TYPE`/`PROP`/`METHOD`/`CTOR`
lines, and a deliberate, reviewed baseline change now *forces* a version decision instead of being invisible.

## Failure and skip semantics

- Unavailable history (not a git checkout, or the `vX.Y.Z` tag for the published version missing) skips with a message
  naming the fetch depth required.
- Under GitHub Actions that same condition **fails**, because a gate that skips in CI is the bug this RFC fixes.

## Test plan

`ApiSurfaceVersionGateTests` (unit, no git, synthetic line sets):

1. Identical surfaces need a patch and pass with a patch target.
2. An added member needs a minor and fails against a patch target.
3. A removed member needs a major and fails against a minor target.
4. A re-signed member — one removal plus one addition — needs a major.
5. A target equal to or below the published version fails.
6. A target ahead of the published version with an empty `[Unreleased]` fails.

`RepositoryHygieneTests` (integration, real repository): the gate runs over every baseline against `v{published}` and the
2.2.0 preparation passes it, which is exactly the state that would have failed before.

## Risks

- **Shallow or vendored checkouts skip the gate.** Mitigated by failing instead of skipping under GitHub Actions, and by
  deepening the validation checkout.
- **A regenerated baseline with reordered lines reads as breaking.** The snapshot tool sorts deterministically, so this
  only happens if the tool changes; the failure would be loud and the fix is a version decision, which is the intent.
- **Tag naming is assumed to be `vX.Y.Z`.** Enforced by `publish-nuget.yml`, which refuses a tag that does not match
  `Directory.Build.props`.
