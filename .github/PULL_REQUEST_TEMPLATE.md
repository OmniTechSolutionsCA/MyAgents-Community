## What changed?

<!-- Summarize the problem and the change. -->

## Validation

- [ ] Community boundary check passes.
- [ ] Release build and NUnit tests pass.
- [ ] NuGet packages build and contain the expected MIT license and README.
- [ ] Documentation and changelog are updated where needed.

## Versioning

- [ ] The `CHANGELOG.md` entry sits under the right heading, and a break is marked `**Breaking:**` with a link to its migration note.
- [ ] If this change removes or changes public API or observable behaviour, the package's `CompatibilitySuppressions.xml` names the reason and the migration note.
- [ ] The Unreleased target version still matches the changes: breaking → major, additions → minor, fixes only → patch.

## Review notes

- [ ] This change contains no proprietary source, credentials, customer data, or unexplained generated files.
- [ ] Public API, compatibility, and tool-approval behavior have been considered.
- [ ] This pull request does not publish packages or change repository visibility.
