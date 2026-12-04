"""Summarize fixed correlated COUNT routes in the dedicated database."""
import argparse
import json
from pathlib import Path
from statistics import median

from calibration_fixture_report import compare_arms


VIEW = "dbo.CorrelatedAggregate"
ARMS = ("disabled", "enabled", "enabled-repeat", "disabled-repeat")


def summarize_fixed_arms(root):
    result = compare_arms(root, [{"candidate": "28", "view": VIEW}], include_automatic=False)
    comparison = result["comparison"].get(VIEW, {})
    routes_by_arm = {}
    for arm in ARMS:
        summary = result["arms"].get(arm)
        view = summary["views"].get(VIEW, {}) if summary is not None else {}
        if "runtimeDecisions" not in view:
            routes_by_arm[arm] = None
            continue
        snapshot = view["runtimeDecisions"]
        if snapshot is None:
            # A completed QueryProfiler writes JSON null when it recorded no decisions.
            routes_by_arm[arm] = []
            continue
        if snapshot.get("DroppedDecisions") != 0:
            routes_by_arm[arm] = None
            continue
        routes_by_arm[arm] = [
            decision for decision in snapshot["Decisions"]
            if decision.get("Kind") == "CorrelatedIntegerCount"
        ]

    enabled = ("enabled", "enabled-repeat")
    disabled = ("disabled", "disabled-repeat")
    confirmed = all(routes_by_arm[arm] == [] for arm in disabled)
    confirmed = confirmed and all(
        routes_by_arm[arm] and all(
            decision.get("ActualRoute") == "SortedKeys"
            and decision.get("Reason") == "KnownRowsAndReserved"
            and any(value.get("Name") == "ReservedBytes" and value.get("Value", 0) > 0
                    for value in (decision.get("Calibration") or []))
            for decision in routes_by_arm[arm]
        ) for arm in enabled
    )
    paired = comparison.get("fixedTrialComparisonByBlock", [])
    shortens = len(paired) == 2 and all(median(block["differencesByTrialNumberMs"]) < 0 for block in paired)
    return {
        "candidate": "28", "view": VIEW, "runs": result,
        "observedRoutes": routes_by_arm,
        "completeAndEqual": comparison.get("completeAndEqual", False),
        "fixedRouteConfirmed": bool(confirmed),
        "fixedRouteImprovedInBothBlocks": bool(confirmed and comparison.get("completeAndEqual") and shortens),
        "automaticSelectionMeasured": False,
    }


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("results", type=Path)
    cli.add_argument("output", type=Path)
    args = cli.parse_args()
    report = summarize_fixed_arms(args.results)
    args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print("Correlated COUNT", report["completeAndEqual"], report["fixedRouteConfirmed"],
          report["fixedRouteImprovedInBothBlocks"])
