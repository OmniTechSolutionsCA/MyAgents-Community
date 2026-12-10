#!/usr/bin/env python3
"""Enforce the line-coverage floors of RFC 0012 R7.

Reads a Cobertura report produced by coverlet and compares each gated assembly, and the aggregate over those
assemblies, against eng/coverage/coverage-floors.json. Exits non-zero when a floor is missed, so a pull request that
adds untested code fails instead of lowering a number nobody looks at.

    python eng/coverage/check-coverage.py artifacts/coverage/coverage.xml

The aggregate is computed over the gated assemblies only: a report that also contains other modules must not let a
well-covered one pay for a weak one, and the number printed for a release must mean the same thing every time.
"""

from __future__ import annotations

import json
import sys
import xml.etree.ElementTree as ElementTree
from pathlib import Path

FLOORS_FILE = Path(__file__).with_name("coverage-floors.json")


def load_floors() -> dict[str, float]:
    document = json.loads(FLOORS_FILE.read_text(encoding="utf-8"))
    floors = document.get("lineRateFloors")
    if not isinstance(floors, dict) or not floors:
        raise SystemExit(f"{FLOORS_FILE} must declare a non-empty 'lineRateFloors' object.")
    return {name: float(rate) for name, rate in floors.items()}


def read_report(path: Path) -> dict[str, tuple[int, int]]:
    """Returns {assembly: (covered lines, total lines)} with each source line counted once."""
    root = ElementTree.parse(path).getroot()
    per_assembly: dict[str, dict[tuple[str, str], bool]] = {}

    for package in root.iter("package"):
        name = package.get("name") or ""
        lines = per_assembly.setdefault(name, {})
        for source_file in package.iter("class"):
            filename = source_file.get("filename") or ""
            for line in source_file.iter("line"):
                key = (filename, line.get("number") or "")
                covered = int(line.get("hits") or 0) > 0
                lines[key] = lines.get(key, False) or covered

    return {
        name: (sum(1 for covered in lines.values() if covered), len(lines))
        for name, lines in per_assembly.items()
    }


def main(argv: list[str]) -> int:
    if len(argv) != 2:
        print("usage: check-coverage.py <cobertura.xml>", file=sys.stderr)
        return 2

    report_path = Path(argv[1])
    if not report_path.is_file():
        print(f"error: coverage report '{report_path}' does not exist.", file=sys.stderr)
        return 2

    floors = load_floors()
    gated = [name for name in floors if name != "aggregate"]
    measured = read_report(report_path)

    missing = [name for name in gated if name not in measured]
    if missing:
        print(f"error: the report contains no lines for {', '.join(missing)}.", file=sys.stderr)
        print(f"       assemblies in the report: {', '.join(sorted(measured)) or '(none)'}", file=sys.stderr)
        return 1

    covered_total = sum(measured[name][0] for name in gated)
    lines_total = sum(measured[name][1] for name in gated)
    aggregate = 100.0 * covered_total / lines_total if lines_total else 0.0

    print(f"{'scope':40s} {'covered':>8s} {'lines':>8s} {'rate':>8s} {'floor':>8s}")
    failures: list[str] = []
    for name in gated:
        covered, lines = measured[name]
        rate = 100.0 * covered / lines if lines else 0.0
        print(f"{name:40s} {covered:8d} {lines:8d} {rate:7.2f}% {floors[name]:7.2f}%")
        if rate + 1e-9 < floors[name]:
            failures.append(
                f"{name}: {rate:.2f}% is below the {floors[name]:.2f}% floor "
                f"({floors[name] - rate:.2f} points, {int(round((floors[name] - rate) / 100 * lines))} lines)")

    aggregate_floor = floors["aggregate"]
    print(f"{'aggregate':40s} {covered_total:8d} {lines_total:8d} {aggregate:7.2f}% {aggregate_floor:7.2f}%")
    if aggregate + 1e-9 < aggregate_floor:
        failures.append(
            f"aggregate: {aggregate:.2f}% is below the {aggregate_floor:.2f}% floor "
            f"({aggregate_floor - aggregate:.2f} points)")

    if failures:
        for failure in failures:
            print(f"error: coverage {failure}", file=sys.stderr)
        print(
            "error: coverage floors are in eng/coverage/coverage-floors.json and only move up, at a release "
            "(RFC 0012 R7). Add tests; do not lower a floor.",
            file=sys.stderr)
        return 1

    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
