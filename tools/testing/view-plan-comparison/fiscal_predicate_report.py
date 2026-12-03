"""Verify actual early-predicate selection and report the fixed comparison arms."""
import argparse
import hashlib
import json
from pathlib import Path
from statistics import median

from calibration_fixture_report import compare_arms


VIEW = "dbo.vAssocSeqLineItems"
DATABASES = tuple(f"AdventureWorksDW{year}" for year in (2016, 2017, 2019, 2022, 2025))
ENABLED = ("enabled", "enabled-repeat")


def calibration_timing(training):
    trials = training.get("Trials") or []
    pairs = {}
    for trial in trials:
        if trial["Iteration"]>0:
            pairs.setdefault((trial["Block"],trial["Iteration"]),[]).append(trial)
    by_order = {}
    for (block,_),pair in pairs.items():
        if len(pair)!=2 or pair[0]["BeforeJoin"]==pair[1]["BeforeJoin"]:
            raise ValueError("A predicate calibration trial has no matching opposite route")
        first = pair[0]["BeforeJoin"]
        early,late = pair if first else pair[::-1]
        by_order.setdefault((block,first),[]).append(early["Milliseconds"]-late["Milliseconds"])
    return {
        "published": training.get("Published"),
        "trials": len(trials),
        "sumTrialElapsedMs": sum(trial["Milliseconds"] for trial in trials),
        "sameSnapshotOrderComparisons": [
            {"block": block, "earlyFirst": early_first, "pairedDeltasMs": deltas,
             "pairedMedianMs": median(deltas), "shorterTrials": sum(delta<0 for delta in deltas)}
            for (block,early_first),deltas in sorted(by_order.items())
        ],
    }


def compare(root,automatic=False):
    study = compare_arms(root,[{"candidate":"26","view":VIEW}],include_automatic=automatic)
    records = study["comparison"].get(VIEW, {})
    observed = {}
    for arm, measurements in study["arms"].items():
        entry = measurements["views"][VIEW]
        snapshot = entry.get("runtimeDecisions")
        if snapshot is None or snapshot.get("DroppedDecisions", 0):
            observed[arm] = None
            continue
        observed[arm] = sorted({
            (decision.get("ActualRoute"),decision.get("Reason"),decision.get("CalibrationId"))
            for decision in snapshot.get("Decisions", [])
            if decision.get("Kind") == "ExpandedViewPredicate" and decision.get("Site") == VIEW
        })
    paired_deltas = []
    if records.get("completeAndEqual"):
        for suffix in ("", "-repeat"):
            baseline = study["arms"]["disabled"+suffix]["views"][VIEW]["samples"]["native"]
            changed = study["arms"]["enabled"+suffix]["views"][VIEW]["samples"]["native"]
            paired_deltas.append([changed[i]["ms"] - baseline[i]["ms"] for i in range(1, 9)])
    ran_before_join = all(observed.get(arm) == [("BeforeJoin","ValidatedDefaultDateTime",None)] for arm in ENABLED)
    actual_automatic=None
    auto_deltas=[]
    if automatic:
        auto_arms=("automatic","automatic-repeat")
        def used_measured_profile(arm):
            run=study["arms"].get(arm)
            training=run["views"][VIEW].get("calibrationTrials",{}) if run else {}
            trials=training.get("Trials") or []
            if not training.get("Published") or not trials:
                return False
            profile=trials[0].get("ExecutionId")
            return bool(profile) and observed.get(arm)==[("BeforeJoin","MeasuredEarlyPredicate",profile)]

        actual_automatic=all(used_measured_profile(arm) for arm in auto_arms)
        if records.get("completeAndEqual"):
            for suffix in ("","-repeat"):
                baseline=study["arms"]["disabled"+suffix]["views"][VIEW]["samples"]["native"]
                changed=study["arms"]["automatic"+suffix]["views"][VIEW]["samples"]["native"]
                auto_deltas.append([changed[i]["ms"]-baseline[i]["ms"] for i in range(1,9)])
    return {
        "study": study, "observedPredicateRoute": observed,
        "actualEarlyPredicateInBothBlocks": ran_before_join,
        "pairedDeltasMs": paired_deltas,
        "automaticEarlyPredicateInBothBlocks":actual_automatic,
        "automaticDeltasMs":auto_deltas,
        "calibrationTimingByArm":{
            arm:calibration_timing(run["views"][VIEW]["calibrationTrials"])
            for arm,run in study["arms"].items() if "calibrationTrials" in run["views"][VIEW]
        },
        "automaticWholeViewImprovedInBothBlocks":(
            actual_automatic and len(auto_deltas)==2 and all(median(block)<0 for block in auto_deltas)
            if automatic else None
        ),
        "wholeViewImprovedInBothBlocks": (
            ran_before_join and len(paired_deltas) == 2 and all(median(differences) < 0 for differences in paired_deltas)
        ),
        "timingInterpretation": "Trial indexes align across the fixed arms. Each block reverses the arm sequence.",
    }


def collect(root,automatic=False):
    return {database: compare(root / database,automatic) for database in DATABASES}


def collect_eligibility(root):
    results = {}
    for database in DATABASES:
        witnesses = sorted((root / database).glob("native-query-performance-*/eligibility.json"))
        if not witnesses:
            results[database] = {"status": "missing"}
            continue
        if len(witnesses) != 1:
            raise ValueError(f"Multiple eligibility witnesses for {database}")
        witness = witnesses[0]
        report = json.loads(witness.read_text(encoding="utf-8-sig"))
        assembly = report.get("generatedAssembly")
        if report.get("database") != database or not assembly:
            raise ValueError(f"Invalid eligibility identity in {witness}")
        hashes = {
            arm: hashlib.sha256(witness.with_name(f"fiscal-{arm}.cs").read_bytes()).hexdigest()
            for arm in ("disabled", "enabled")
        }
        checks = {
            "differentGeneratedExpression": report.get("changed") is True and hashes["disabled"] != hashes["enabled"],
            "validatedDateTime": report.get("clockGuard") is True,
            "filteredCalendarInput": report.get("calendarInputFiltered") is True,
            "automaticSelection": report.get("automaticCondition") is True,
        }
        results[database] = {
            "status": "eligible" if all(checks.values()) else "ineligible",
            "checks": checks,
            "proof": str(witness),
            "engineAssemblyId": assembly,
            "expressionSha256": hashes,
        }
    assemblies = {result["engineAssemblyId"] for result in results.values() if "engineAssemblyId" in result}
    if len(assemblies) > 1:
        raise ValueError("Eligibility witnesses must use the same frozen engine assembly")
    return results


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("results", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--automatic",action="store_true")
    parser.add_argument("--eligibility", action="store_true", help="Read the five catalog checks")
    args = parser.parse_args()
    if args.eligibility:
        reports = collect_eligibility(args.results)
        args.output.write_text(json.dumps(reports, ensure_ascii=False, indent=2), encoding="utf-8")
        for database, report in reports.items():
            print(database, report["status"])
        raise SystemExit(1 if any(report["status"] == "missing" for report in reports.values()) else 0)
    reports = collect(args.results,args.automatic)
    args.output.write_text(json.dumps(reports, ensure_ascii=False, indent=2), encoding="utf-8")
    for database, result in reports.items():
        print(database, result["observedPredicateRoute"], result["wholeViewImprovedInBothBlocks"])
