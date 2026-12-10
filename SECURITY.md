# Security Policy

## Supported versions

Security fixes are made on the supported release lines below, which follow the
[Support & Versioning policy](https://omnitechsolutionsca.github.io/MyAgents-Community/docs/releases/support-and-versioning.html).

| Release line | Published version | Security fixes |
| :--- | :--- | :--- |
| `2.x` (current) | 2.0.0 | Yes |
| `1.x` (previous) | 1.6.0 | Yes — security fixes only, until 2027-12-10 |
| `0.x` | Preview releases only | No |

The current major receives security fixes. The previous major receives security fixes for twelve months after the next
major's general availability, then moves to unsupported. `SUPPORT.md` holds the machine-readable copy of this policy.

## Release integrity

Packages are published from a version tag by `.github/workflows/publish-nuget.yml`. Before anything reaches NuGet.org
the workflow requires the tag to match `<Version>` in `Directory.Build.props`, runs the full test suite and package
validation, verifies the build is reproducible by rebuilding and comparing every assembly, generates an SPDX SBOM, and
attests build provenance for every package. The SBOM and packages are attached to the GitHub Release.

**Packages are not author-signed.** Author signing needs a certificate and a custody process this project does not have;
the 2.0.0 decision was to rely on provenance attestations instead (RFC 0012 D2). Verify a download against the repository
before trusting it:

```bash
gh attestation verify path/to/MyAgents.Core.2.0.0.nupkg --repo OmniTechSolutionsCA/MyAgents-Community
```

The signing decision is revisited if a consumer requires author signing, and the outcome is recorded here.

## Reporting a vulnerability

Please do not report suspected vulnerabilities in public issues or pull
requests. Use GitHub's **Report a vulnerability** option on the repository's
Security / Advisories page. If that option is unavailable, email
[brucebeckley@omnitechnologysolutions.tech](mailto:brucebeckley@omnitechnologysolutions.tech).

Include the affected version or commit, impact, and a minimal reproduction when
possible. Please allow maintainers a reasonable opportunity to investigate and
prepare a fix before public disclosure. Do not include real credentials,
customer information, or other sensitive data in a report.

Before the Community repository becomes public, maintainers must enable and
verify GitHub private vulnerability reporting and monitor the email address.
