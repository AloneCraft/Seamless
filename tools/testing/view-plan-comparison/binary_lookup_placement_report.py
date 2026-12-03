"""Summarize sorted-index placement without treating a probe saving as a query saving."""
import argparse
import json
import math
from pathlib import Path
from statistics import median

from calibration_fixture_report import summarize


MODES = ("memory", "disk", "disk-to-memory")
METRICS = (
    "sortMs", "buildMs", "migrationMs", "probeMs", "elapsedMs", "releaseMs",
    "elapsedWithReleaseMs", "cpuMs", "allocatedBytes", "PeakMemoryBytes",
    "PeakTemporaryStorageBytes", "TemporaryReadBytes", "TemporaryWrittenBytes",
)


def distribution(values):
    return {"min": min(values), "median": median(values), "max": max(values)}


def placement(path):
    events = [json.loads(line) for line in path.read_text(encoding="utf-8-sig").splitlines()]
    expected = {(b, s, mode) for b in range(2) for s in range(9) for mode in MODES}
    records = {(r["block"], r["sample"], r["mode"]): r for r in events}
    if set(records) != expected or len(records) != len(events) or not all(r["matchedSql"] for r in events):
        raise ValueError(f"Incomplete placement trial or mismatched results: {path}")
    conditions = {(r["outerRows"], r["innerRows"], r["outputRows"], r["cacheState"]) for r in events}
    if len(conditions) != 1:
        raise ValueError(f"Trial input changed: {path}")
    outer, inner, output, cache = conditions.pop()
    blocks = []
    for block in range(2):
        positions = {r["sample"]: set() for r in events if r["block"] == block}
        for record in (r for r in events if r["block"] == block):
            positions[record["sample"]].add(record["position"])
        if any(order != {0, 1, 2} for order in positions.values()):
            raise ValueError(f"Unexpected trial position: {path}")
        per_mode = {
            mode: {metric: distribution([records[block, sample, mode][metric] for sample in range(1, 9)])
                   for metric in METRICS}
            for mode in MODES
        }
        orders = {"diskFirst": [], "migrationFirst": []}
        savings_per_probe = []
        for sample in range(1, 9):
            file = records[block, sample, "disk"]
            moved = records[block, sample, "disk-to-memory"]
            order = "diskFirst" if file["position"] < moved["position"] else "migrationFirst"
            orders[order].append(moved["elapsedWithReleaseMs"] - file["elapsedWithReleaseMs"])
            savings_per_probe.append((file["probeMs"] - moved["probeMs"]) / outer)
        if any(not differences for differences in orders.values()):
            raise ValueError(f"Both orderings are required: {path}")
        per_probe = median(savings_per_probe)
        migration = per_mode["disk-to-memory"]["migrationMs"]["median"]
        blocks.append({
            "modes": per_mode, "pairedTotalDifferenceMs": {k: distribution(v) for k, v in orders.items()},
            "estimatedProbeSavingsMs": per_probe,
            "estimatedBreakEvenProbes": math.floor(migration / per_probe) + 1 if per_probe > 0 else None,
        })
    return {
        "source": str(path), "outerRows": outer, "innerRows": inner, "outputRows": output,
        "cacheState": cache, "blocks": blocks, "sameRowsAndValues": True,
        "fasterIncludingReleaseInBothOrdersAndBlocks": all(
            all(stats["median"] < 0 for stats in block["pairedTotalDifferenceMs"].values()) for block in blocks
        ),
    }


def main(work, destination, receipt=None, product_manifest=None):
    setup = json.loads(Path(__file__).with_name("calibration-cases.json").read_text(encoding="utf-8"))
    cases = [c for c in setup["cases"] if c["candidate"] == "20f"]
    current = list(work.glob("native-query-performance-*/measurements.txt"))
    if len(current) != 1:
        raise ValueError(f"Exactly one normal DB comparison is required: {work}")
    standard = summarize(current[0], cases)
    results = {}
    for case in cases:
        view = case["view"]
        native = standard["views"][view]
        if not native["complete"] or native["sameRowsAndValues"] is not True:
            raise ValueError(f"Normal DB comparison incomplete: {view}")
        name = view.removeprefix("dbo.")
        results[view] = {"normalDb": native, "placement": placement(work / "binary-placement" / f"{name}.binary-placement.jsonl")}
    if receipt is not None:
        completed=json.loads(receipt.read_text(encoding="utf-8-sig"))
        if completed.get("Outcome")!="Passed":
            raise ValueError("A placement run must finish successfully before it is published")
        for result in results.values():
            result["execution"]={"id":completed["Task"]["id"],"receipt":str(receipt),
                                 "productManifest":str(product_manifest)}
    destination.write_text(json.dumps(results, ensure_ascii=False, indent=2), encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("work", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--receipt",type=Path)
    parser.add_argument("--product-manifest",type=Path)
    args = parser.parse_args()
    if bool(args.receipt)!=bool(args.product_manifest):
        parser.error("--receipt and --product-manifest must be supplied together")
    main(args.work,args.destination,args.receipt,args.product_manifest)
