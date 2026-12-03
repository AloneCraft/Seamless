"""Build the standard-run manifest from completed dedicated comparison results."""
import argparse
import hashlib
import json
from pathlib import Path


def read_evidence(path):
    data = path.read_bytes()
    return json.loads(data.decode("utf-8-sig")), {
        "path": str(path), "sha256": hashlib.sha256(data).hexdigest(),
    }


def adopted_calibrations(supplier_result, fiscal_result):
    selected = {}
    assessed = []
    if supplier_result is not None:
        view = "Website.Suppliers"
        database = "WideWorldImporters"
        comparison = supplier_result.get("comparison", {}).get(view, {})
        sites = comparison.get("automaticStablePrimaryKeySites", [])
        eligible = (comparison.get("completeAndEqual") is True
                    and comparison.get("automaticStablePrimaryKeySubsetFasterInBothBlocks") is True
                    and len(set(sites)) == len(sites) and bool(sites))
        reasons = []
        if comparison.get("completeAndEqual") is not True:
            reasons.append("MissingOrUnequalComparison")
        if not sites or len(set(sites)) != len(sites):
            reasons.append("NoStableCalibratedPrimaryKeySite")
        if comparison.get("automaticStablePrimaryKeySubsetFasterInBothBlocks") is not True:
            reasons.append("WholeViewSpeedupNotReproduced")
        assessed.append({"candidate": "16", "database": database, "view": view,
                         "eligible": eligible, "sites": sites if eligible else [], "reasons": reasons})
        if eligible:
            selected.setdefault(database, {})[view] = ["JoinLookup:" + site for site in sites]
    if fiscal_result is not None:
        for database, report in sorted(fiscal_result.items()):
            view = "dbo.vAssocSeqLineItems"
            comparison = report.get("study", {}).get("comparison", {}).get(view, {})
            eligible = (comparison.get("completeAndEqual") is True
                        and report.get("automaticEarlyPredicateInBothBlocks") is True
                        and report.get("automaticWholeViewImprovedInBothBlocks") is True)
            reasons = []
            if comparison.get("completeAndEqual") is not True:
                reasons.append("MissingOrUnequalComparison")
            if report.get("automaticEarlyPredicateInBothBlocks") is not True:
                for arm in ("automatic","automatic-repeat"):
                    timing = report.get("calibrationTimingByArm",{}).get(arm)
                    if timing is None:
                        reasons.append(f"CalibrationEvidenceMissing:{arm}")
                    elif timing.get("published") is not True:
                        reasons.append(f"CalibrationNotPublished:{arm}")
                if not any(reason.startswith("Calibration") for reason in reasons):
                    reasons.append("MeasuredEarlyPredicateNotObserved")
            if (report.get("automaticEarlyPredicateInBothBlocks") is True
                    and report.get("automaticWholeViewImprovedInBothBlocks") is not True):
                reasons.append("WholeViewSpeedupNotReproduced")
            assessed.append({"candidate": "26", "database": database, "view": view,
                             "eligible": eligible, "reasons": reasons,
                             "observedRoutes": report.get("observedPredicateRoute",{})})
            if eligible:
                selected.setdefault(database, {})[view] = ["ExpandedViewPredicate"]
    return selected, assessed


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--suppliers", type=Path)
    parser.add_argument("--fiscal", action="append", type=Path, default=[])
    args = parser.parse_args()
    if not args.suppliers and not args.fiscal:
        parser.error("Provide at least one set of completed comparison results.")
    if args.manifest.exists():
        parser.error("Use a new measurement directory; an adoption manifest is already present.")
    sources = {"fiscal": []}
    supplier = None
    if args.suppliers:
        supplier, sources["suppliers"] = read_evidence(args.suppliers)
    fiscal = {}
    for path in args.fiscal:
        reports, record = read_evidence(path)
        sources["fiscal"].append(record)
        for database, report in reports.items():
            if not report.get("study", {}).get("arms"):
                continue
            if database in fiscal:
                parser.error(f"Multiple measured fiscal comparisons for {database}.")
            fiscal[database] = report
    selected, assessed = adopted_calibrations(supplier, fiscal)
    proof = {"sources": sources, "assessed": assessed, "manifest": str(args.manifest) if selected else None}
    args.manifest.with_suffix(".evidence.json").write_text(
        json.dumps(proof, ensure_ascii=False, indent=2), encoding="utf-8")
    if not selected:
        raise SystemExit("No completed comparisons qualified for the standard calibration run.")
    args.manifest.write_text(json.dumps(selected, ensure_ascii=False, indent=2), encoding="utf-8")
