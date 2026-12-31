"""Verify medians and count improvements in a three-version MoaZip run."""
import argparse
import json
from pathlib import Path
from statistics import median


def measurements(report, versions):
    for suite, data in report["suites"].items():
        for variant, apps in data["measurements"].items():
            operations = ("list", "test", "extract") if suite == "legacy" else ("create", "extract")
            fields = [op + suffix for op in operations for suffix in ("_ms", "_peak_working_set")]
            fields.append("archive_bytes")
            for field in fields:
                values = []
                for version in versions:
                    sample = apps[version]
                    runs = [row[field] for row in sample["runs"]]
                    if len(runs) != report["trials"] or min(runs) <= 0:
                        raise ValueError(f"Invalid sample: {suite}/{variant}/{version}/{field}")
                    value = median(runs)
                    if value != sample["medians"][field]:
                        raise ValueError(f"Incorrect median: {suite}/{variant}/{version}/{field}")
                    values.append(value)
                if suite == "legacy" and field == "archive_bytes":
                    if len(set(values)) != 1:
                        raise ValueError(f"Different legacy file sizes for {variant}")
                    continue
                yield suite, variant, field, values


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", type=Path)
    parser.add_argument("--versions", nargs=3, default=["1.1.0", "1.2.0", "1.3.0"],
                        metavar=("BASE", "PREVIOUS", "NEW"))
    parser.add_argument("--details", action="store_true")
    args = parser.parse_args()
    report = json.loads(args.report.read_text(encoding="utf8"))
    groups = {"Time": [], "Previously slower": [], "Archive bytes": [], "Peak working set": []}
    vs_previous = []
    for suite, variant, field, values in measurements(report, args.versions):
        base, previous, new = values
        if field.endswith("_ms"):
            groups["Time"].append(values)
            vs_previous.append((previous, new))
            if previous > base:
                groups["Previously slower"].append(values)
        elif field == "archive_bytes":
            groups["Archive bytes"].append(values)
        else:
            groups["Peak working set"].append(values)
        if args.details:
            print(f"{suite:9} {variant:10} {field:25} {base:12} {previous:12} {new:12} {base/new:8.2f}x")
    print("Versions:", *args.versions)
    print("Metric                  Total  Lower  Equal  Higher  <= 1/10 of baseline")
    for label, rows in groups.items():
        lower = sum(c < a for a, _, c in rows)
        equal = sum(c == a for a, _, c in rows)
        goal = sum(c * 10 <= a for a, _, c in rows)
        print(f"{label:23} {len(rows):5} {lower:6} {equal:6} {len(rows)-lower-equal:7} {goal:7}")
    print(f"Time vs {args.versions[1]}: {sum(c < b for b, c in vs_previous)}/{len(vs_previous)} faster,"
          f" {sum(c * 10 <= b for b, c in vs_previous)} at least 10x faster.")


if __name__ == "__main__":
    main()
