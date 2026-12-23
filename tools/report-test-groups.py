#!/usr/bin/env python3
"""Summarize xUnit TRX results into stable Starforge subsystem suites."""
from __future__ import annotations

import argparse
import json
import sys
import xml.etree.ElementTree as ET
from pathlib import Path


def local_name(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--trx", required=True, type=Path)
    parser.add_argument(
        "--groups",
        type=Path,
        default=Path("tools/test-groups.json"),
    )
    args = parser.parse_args()

    try:
        config = json.loads(args.groups.read_text(encoding="utf-8"))
        root = ET.parse(args.trx).getroot()
    except (OSError, ET.ParseError, json.JSONDecodeError) as exc:
        print(f"TEST REPORT ERROR: {exc}", file=sys.stderr)
        return 2

    groups = config.get("groups", [])
    if len(groups) != 30:
        print(f"TEST REPORT ERROR: expected exactly 30 groups, found {len(groups)}", file=sys.stderr)
        return 2

    class_to_group: dict[str, str] = {}
    group_names = [group["name"] for group in groups]
    if len(set(group_names)) != 30:
        print("TEST REPORT ERROR: group names must be unique", file=sys.stderr)
        return 2

    for group in groups:
        for class_name in group.get("classes", []):
            if class_name in class_to_group:
                print(f"TEST REPORT ERROR: {class_name} is assigned more than once", file=sys.stderr)
                return 2
            class_to_group[class_name] = group["name"]

    results = [
        element
        for element in root.iter()
        if local_name(element.tag) == "UnitTestResult"
    ]
    if not results:
        print("TEST REPORT ERROR: TRX contains no UnitTestResult entries", file=sys.stderr)
        return 2

    stats = {
        group["name"]: {"passed": 0, "failed": 0, "other": 0, "tests": []}
        for group in groups
    }
    unmapped: list[str] = []
    total_passed = total_failed = total_other = 0

    for result in results:
        test_name = result.attrib.get("testName", "<unknown>")
        outcome = result.attrib.get("outcome", "Unknown")
        matched_group = next(
            (
                group_name
                for class_name, group_name in class_to_group.items()
                if f".{class_name}." in test_name
                or test_name.startswith(class_name + ".")
            ),
            None,
        )
        if matched_group is None:
            unmapped.append(test_name)
            continue

        bucket = "passed" if outcome == "Passed" else "failed" if outcome in {"Failed", "Error", "Timeout", "Aborted"} else "other"
        stats[matched_group][bucket] += 1
        stats[matched_group]["tests"].append((test_name, outcome))
        if bucket == "passed":
            total_passed += 1
        elif bucket == "failed":
            total_failed += 1
        else:
            total_other += 1

    passed_groups = 0
    failed_groups: list[str] = []
    empty_groups: list[str] = []

    for group in groups:
        name = group["name"]
        data = stats[name]
        if not data["tests"]:
            empty_groups.append(name)
            failed_groups.append(name)
        elif data["failed"] == 0 and data["other"] == 0:
            passed_groups += 1
        else:
            failed_groups.append(name)

    total = len(results)
    print(f"Starforge test suites: {passed_groups}/{len(groups)} groups passed")
    print(
        f"Individual checks: {total_passed}/{total} passed "
        f"({total_failed} failed, {total_other} skipped/other)"
    )

    if failed_groups:
        print("\\nGroups requiring attention:")
        for name in failed_groups:
            data = stats[name]
            print(f"  - {name}: {data['passed']} passed, {data['failed']} failed, {data['other']} other")
            for test_name, outcome in data["tests"]:
                if outcome != "Passed":
                    print(f"      [{outcome}] {test_name}")

    if unmapped:
        print(f"\\nUnmapped tests ({len(unmapped)}):")
        for test_name in unmapped:
            print(f"  [UNMAPPED] {test_name}")

    if empty_groups:
        print(f"\\nEmpty groups ({len(empty_groups)}): " + ", ".join(empty_groups))

    if total_failed or total_other or unmapped or empty_groups:
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
