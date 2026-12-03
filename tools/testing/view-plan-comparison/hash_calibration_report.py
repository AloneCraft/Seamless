"""Analyze same-process comparisons in which both arms executed a hash join."""
import argparse
import json
import re
from pathlib import Path
from statistics import median

from calibration_fixture_report import summarize


VIEWS = ("dbo.InnerLookupRight32", "dbo.InnerLookupRight1024")
MODES = ("with-profile", "without-profile")


def compare(path):
    names = [*VIEWS, *(f"{view}.{mode}" for view in VIEWS for mode in MODES),
             *(f"{view}.block{block}.{mode}" for view in VIEWS for block in range(2) for mode in MODES)]
    measurements = summarize(path, [{"view": name} for name in names])
    order_pattern = re.compile(r"^\S+ (\S+) hash-calibration-order block=([01]) "
                               r"iteration=([0-8]) first=(with-profile|without-profile)$")
    check_pattern = re.compile(r"^\S+ (\S+)\.(with-profile|without-profile) "
                               r"hash-calibration-check equal=True rows=(\d+) route=Hash reason=(\w+)$")
    orders = {}
    checks = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        if match := order_pattern.match(line):
            view, block, iteration, first = match.groups()
            key = (view, int(block), int(iteration))
            if key in orders:
                raise ValueError(f"Duplicate order record: {key}")
            orders[key] = first
        if match := check_pattern.match(line):
            view, mode, rows, reason = match.groups()
            if (view, mode) in checks:
                raise ValueError(f"Duplicate hash-route check: {view}/{mode}")
            checks[view, mode] = (int(rows), reason)

    result = {}
    expected_reasons = {"with-profile": "HashCalibrated", "without-profile": "HashSwitchDisabled"}
    for view in VIEWS:
        normal = measurements["views"][view]
        input_rows = normal["samples"].get("sql", {}).get(0, {}).get("rows")
        equality = (normal["sameRowsAndValues"] is True and input_rows is not None
                    and all(checks.get((view, mode)) == (input_rows, expected_reasons[mode]) for mode in MODES))
        blocks = []
        for block in range(2):
            samples = {mode: measurements["views"][f"{view}.block{block}.{mode}"]["samples"].get("native", {})
                       for mode in MODES}
            paired = []
            for iteration in range(1, 9):
                first = orders.get((view, block, iteration))
                expected = MODES[(block + iteration) % 2]
                if first != expected or any(iteration not in samples[mode] for mode in MODES):
                    continue
                primary = samples["with-profile"][iteration]
                control = samples["without-profile"][iteration]
                if primary["rows"] != input_rows or control["rows"] != input_rows:
                    continue
                differences = {metric: primary[metric] - control[metric]
                               for metric in ("ms", "cpu-ms", "allocated-bytes")
                               if metric in primary and metric in control}
                paired.append({"iteration": iteration, "first": first, "withProfile": primary,
                               "withoutProfile": control, "withMinusWithout": differences})
            orders_summary = {}
            for mode in MODES:
                group = [trial["withMinusWithout"]["ms"] for trial in paired if trial["first"] == mode]
                if len(group) == 4:
                    orders_summary[mode] = {"medianMs": median(group), "minMs": min(group), "maxMs": max(group)}
            blocks.append({"block": block, "paired": paired, "elapsedByFirstArm": orders_summary})
        complete = equality and all(len(block["paired"]) == 8 for block in blocks)
        elapsed_groups = [group["medianMs"] for block in blocks for group in block["elapsedByFirstArm"].values()]
        result[view] = {
            "completeAndEqual": complete,
            "sqlServerSteady": normal.get("steady", {}).get("sql"),
            "sqlPageStatistics": normal.get("sqlPageStatistics"),
            "hashRouteEvidence": {mode: checks.get((view, mode)) for mode in MODES},
            "nativeScanDiagnostics": {
                mode: measurements["views"][f"{view}.{mode}"].get("nativeScanDiagnostics") for mode in MODES
            },
            "blocks": blocks,
            "withProfileSlowerInBothOrdersAndBlocks": all(delta > 0 for delta in elapsed_groups) if complete else None,
        }
    return {"measurements": str(path), "nativeStorageConfiguration": measurements["nativeStorageConfiguration"],
            "views": result}


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("measurements", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    result = compare(args.measurements)
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
    if not all(view["completeAndEqual"] for view in result["views"].values()):
        raise SystemExit(1)
