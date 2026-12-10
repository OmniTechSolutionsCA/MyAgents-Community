#!/usr/bin/env python3
"""Extracts the release notes for one version from CHANGELOG.md.

Used by .github/workflows/publish-nuget.yml to fill the GitHub Release. Falls back to the Unreleased section, so a
release can be cut straight from an unreleased changelog; the section is then named after the version in the release.

Usage: extract-changelog.py <version>   (prints the section body to stdout)
"""

import re
import sys


def main() -> int:
    # Release notes contain Unicode arrows and em dashes; do not depend on the platform's default encoding.
    sys.stdout.reconfigure(encoding="utf-8")

    if len(sys.argv) != 2:
        print("usage: extract-changelog.py <version>", file=sys.stderr)
        return 2

    version = sys.argv[1]
    with open("CHANGELOG.md", encoding="utf-8") as changelog:
        text = changelog.read()

    # Exact version first, then Unreleased — but only when Unreleased actually targets this version.
    unreleased_targets_version = False
    unreleased = re.search(
        r"^## \[Unreleased\][^\n]*\n(?P<body>.*?)(?=^## \[|\Z)", text, re.MULTILINE | re.DOTALL
    )
    if unreleased is not None:
        unreleased_targets_version = f"Targets **{version}**" in unreleased.group("body")

    for heading in (f"[{version}]", "[Unreleased]" if unreleased_targets_version else ""):
        pattern = re.compile(
            r"^## " + re.escape(heading) + r"[^\n]*\n(?P<body>.*?)(?=^## \[|\Z)",
            re.MULTILINE | re.DOTALL,
        )
        if not heading:
            continue
        match = pattern.search(text)
        if match:
            body = match.group("body").strip()
            print(f"## MyAgents Community {version}\n\n{body}")
            return 0

    print(f"::error::CHANGELOG.md has no section for {version} or Unreleased.", file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
