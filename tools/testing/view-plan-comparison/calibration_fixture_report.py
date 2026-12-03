"""Summarize completed views and expose missing trials in the calibration fixture."""
import argparse
import json
import re
from pathlib import Path
from statistics import median

from operators import physical


def summarize(path, registered):
    trial = re.compile(r"^\S+ (\S+) (sql|native) iteration=(\d+) ms=([\d.]+).*? rows=(\d+)(?: columns=(\d+))?")
    check = re.compile(r"^\S+ (\S+) comparison .*?equal=(True|False) sql-rows=(\d+) native-rows=(\d+)")
    resource = re.compile(r" (cpu-ms|allocated-bytes|working-set-bytes|received-bytes)=([\d.]+)")
    trials = {}
    checks = {}
    storage = {}
    diagnostics = {}
    sql_reads = {}
    sql_execution = {}
    memory_diagnostics = {}
    sql_cache_diagnostics = {}
    sql_wait_diagnostics = {}
    native_import_memory = None
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        if m := trial.match(line):
            view, engine, iteration, milliseconds, rows, columns = m.groups()
            runs = trials.setdefault(view, {}).setdefault(engine, {})
            index = int(iteration)
            if index in runs:
                raise ValueError(f"Duplicate {view}/{engine}/{index}")
            runs[index] = {
                "ms": float(milliseconds), "rows": int(rows),
                **({"columns": int(columns)} if columns else {}),
                **{metric: float(value) for metric, value in resource.findall(line)},
            }
        if m := check.match(line):
            checks[m[1]] = m[2] == "True" and m[3] == m[4]
        if m := re.search(r" storage table=(\S+) log-buffer-bytes=(\d+) index-buckets=\d+ page-bytes=(\d+)",line):
            storage[m[1]]={"bufferBytes":int(m[2]),"pageBytes":int(m[3])}
        if m := re.match(r"^\S+ (\S+) memory engine=(sql|native) (.*)",line):
            memory_diagnostics.setdefault(m[1],[]).append({
                "engine":m[2], **{key:int(value) for key,value in re.findall(r"(\S+)=(\d+)",m[3])},
            })
        if m := re.match(r"^\S+ (\S+) sql-wait type=(\S+) waiting-tasks=(\d+) wait-ms=(\d+) signal-wait-ms=(\d+)$",line):
            sql_wait_diagnostics.setdefault(m[1],[]).append({
                "type":m[2], "waitingTasks":int(m[3]), "waitMs":int(m[4]), "signalWaitMs":int(m[5]),
            })
        if m := re.match(r"^\S+ (\S+) sql-cache phase=(before|after) (.*)",line):
            sql_cache_diagnostics.setdefault(m[1],[]).append({
                "phase":m[2], **{key:int(value) for key,value in re.findall(r"(\S+)=(\d+)",m[3])},
            })
        if m := re.match(r"^\S+ native-import-accounted (.*)",line):
            native_import_memory={key:int(value) for key,value in re.findall(r"(\S+)=(\d+)",m[1])}
        if m := re.match(r"^\S+ (\S+) native-scan-io (.*)",line):
            diagnostics.setdefault(m[1],[]).append({
                key:float(value) if "." in value else int(value)
                for key,value in re.findall(r"(\S+)=([.\d]+)",m[2])
            })
        if m := re.match(r"^\S+ (\S+) sql iteration=(\d+) Table '([^']+)'\. (.*)",line):
            reads={key:int(value) for key,value in re.findall(
                r"(?:^|, )((?:lob )?(?:logical|physical|read-ahead) reads) (\d+)",m[4])}
            sql_reads.setdefault(m[1],{}).setdefault(int(m[2]),[]).append({"table":m[3],**reads})
        if m := re.match(r"^\S+ (\S+) sql iteration=(\d+)\s+SQL Server Execution Times:\s*"
                         r"CPU time = (\d+) ms,\s*elapsed time = (\d+) ms\.",line):
            sql_execution.setdefault(m[1],{}).setdefault(int(m[2]),[]).append({
                "engine-cpu-ms":int(m[3]),"engine-elapsed-ms":int(m[4]),
            })

    result = {}
    indexes = set(range(9))
    for case in registered:
        view = case["view"]
        samples = trials.get(view, {})
        for iteration, statements in sql_execution.get(view,{}).items():
            sample=samples.get("sql",{}).get(iteration)
            if sample is not None and len(statements)==1:
                sample.update(statements[0])
        complete = all(indexes <= samples.get(engine, {}).keys() for engine in ("sql", "native"))
        entry = {**case, "complete": complete, "sameRowsAndValues": checks.get(view), "samples": samples}
        if complete:
            entry["steady"] = {}
            for engine, runs in samples.items():
                steady = [runs[i] for i in range(1,9)]
                metrics = entry["steady"][engine] = {}
                for name in ("ms", "cpu-ms", "engine-cpu-ms", "engine-elapsed-ms", "allocated-bytes", "working-set-bytes"):
                    if all(name in item for item in steady):
                        values = [item[name] for item in steady]
                        metrics[name] = {"min": min(values), "median": median(values), "max": max(values)}
        plan = path.with_name(view + ".sqlplan")
        if plan.is_file():
            entry["sqlOperators"] = physical(plan)
        compatibility = path.with_name("compatibility.json")
        if compatibility.is_file():
            schema, name = view.split(".",1)
            entry["compatibility"] = [
                issue for issue in json.loads(compatibility.read_text(encoding="utf-8-sig"))
                if issue.get("Schema")==schema and issue.get("Name")==name
            ]
        route = path.with_name(view + ".lookup-routes.json")
        if route.is_file():
            entry["runtimeDecisions"] = json.loads(route.read_text(encoding="utf-8-sig"))
        training=path.with_name(view+".calibration-trials.json")
        if training.is_file():
            entry["calibrationTrials"]=json.loads(training.read_text(encoding="utf-8-sig"))
        if view in memory_diagnostics:
            entry["processMemoryDiagnostics"]=memory_diagnostics[view]
        if view in sql_wait_diagnostics:
            entry["sqlSessionWaitDiagnostics"]=sql_wait_diagnostics[view]
        if view in sql_cache_diagnostics:
            entry["sqlCacheDiagnostics"]=sql_cache_diagnostics[view]
        if view in diagnostics:
            entry["nativeScanDiagnostics"]=diagnostics[view]
        if view in sql_reads:
            entry["sqlPageStatistics"]=sql_reads[view]
        if view in sql_execution:
            entry["sqlExecutionTimes"]=sql_execution[view]
        result[view] = entry
    return {"measurements": str(path), "views": result, "nativeStorageConfiguration":storage,
            "nativeImportMemoryAccounting":native_import_memory}


def compare_arms(root, registered, include_automatic=False):
    arms=["disabled","enabled","enabled-repeat","disabled-repeat"]
    if include_automatic:
        arms[2:2]=["automatic","automatic-repeat"]
    runs={}
    for arm in arms:
        candidates=list((root/arm).glob("native-query-performance-*/measurements.txt"))
        if len(candidates)>1:
            raise ValueError(f"Multiple measurement logs for {arm}")
        if candidates:
            runs[arm]=summarize(candidates[0],registered)
    measured={view for arm in runs.values() for view,entry in arm["views"].items()
              if entry["samples"] or entry["sameRowsAndValues"] is not None}
    comparison={}
    for view in sorted(measured):
        cases={arm:run["views"][view] for arm,run in runs.items()}
        complete=all(arm in cases and cases[arm]["complete"] and cases[arm]["sameRowsAndValues"] is True for arm in arms)
        routes={}
        for arm,entry in cases.items():
            snapshot=entry.get("runtimeDecisions") or {}
            if snapshot.get("DroppedDecisions",0):
                continue
            routes[arm]=[decision for decision in snapshot.get("Decisions",[]) if decision.get("Kind")=="JoinLookup"]
        summary={"completeAndEqual":complete,"routes":routes,"receivedArms":list(cases)}
        if complete:
            def elapsed(arm):
                return cases[arm]["steady"]["native"]["ms"]["median"]

            def block_comparison(candidate, baseline):
                candidate_trials=cases[candidate]["samples"]["native"]
                baseline_trials=cases[baseline]["samples"]["native"]
                deltas=[candidate_trials[i]["ms"]-baseline_trials[i]["ms"] for i in range(1,9)]
                return {
                    "candidateArm":candidate, "baselineArm":baseline,
                    "differenceOfMediansMs":elapsed(candidate)-elapsed(baseline),
                    "differencesByTrialNumberMs":deltas,
                    "shorterTrials":sum(delta<0 for delta in deltas),
                    "sameTrials":sum(delta==0 for delta in deltas),
                    "longerTrials":sum(delta>0 for delta in deltas),
                    "sqlServerControl": {
                        "candidateMedianMs":cases[candidate]["steady"]["sql"]["ms"]["median"],
                        "baselineMedianMs":cases[baseline]["steady"]["sql"]["ms"]["median"],
                        "differencesByTrialNumberMs":[
                            cases[candidate]["samples"]["sql"][i]["ms"]-cases[baseline]["samples"]["sql"][i]["ms"]
                            for i in range(1,9)
                        ],
                    },
                }

            summary["fixedDeltaMsByBlock"]=[elapsed("enabled"+suffix)-elapsed("disabled"+suffix) for suffix in ("","-repeat")]
            summary["fixedTrialComparisonByBlock"]=[
                block_comparison("enabled"+suffix,"disabled"+suffix) for suffix in ("","-repeat")
            ]
            if include_automatic:
                auto=["automatic","automatic-repeat"]
                summary["autoDeltaMsByBlock"]=[elapsed("automatic"+suffix)-elapsed("disabled"+suffix) for suffix in ("","-repeat")]
                summary["autoTrialComparisonByBlock"]=[
                    block_comparison("automatic"+suffix,"disabled"+suffix) for suffix in ("","-repeat")
                ]
                for automatic_arm, fixed_arm in zip(auto, ("enabled", "enabled-repeat"), strict=True):
                    expected={record["Site"] for record in routes.get(fixed_arm, [])
                              if record.get("Site") and record.get("ActualRoute")=="PrimaryKey"}
                    observations={}
                    for record in routes.get(automatic_arm, []):
                        if record.get("Site"):
                            observations.setdefault(record["Site"],[]).append(record)
                    training=cases[automatic_arm].get("calibrationTrials") or {}
                    attempts={site:result["Trials"][0].get("ExecutionId") for site,result in training.items()
                              if isinstance(result,dict) and result.get("Trials")}
                    calibrated={}
                    ambiguous=[]
                    unmatched=[]
                    for site,records in observations.items():
                        facts={(r.get("ActualRoute"),r.get("Reason"),r.get("CalibrationId")) for r in records}
                        if len(facts)!=1:
                            ambiguous.append(site)
                            continue
                        route,reason,profile_id=next(iter(facts))
                        if profile_id and (route,reason) in (("PrimaryKey","PrimaryKeyCalibrated"),("Hash","HashCalibrated")):
                            if profile_id==attempts.get(site):
                                calibrated[site]=reason
                            else:
                                unmatched.append(site)
                    summary.setdefault("automaticSiteCoverage", {})[automatic_arm]={
                        "fixedPrimaryKeySites":sorted(expected),
                        "actualSites":{site:records[0].get("Reason") for site,records in observations.items()
                                       if site not in ambiguous},
                        "attemptedCalibrationSites":sorted(attempts),
                        "ambiguousSites":sorted(ambiguous),
                        "unmatchedCalibrationIdSites":sorted(unmatched),
                        "calibratedSites":calibrated,
                        "missingFixedSites":sorted(expected-observations.keys()),
                        "fixedSitesUsingCalibratedPrimaryKey":sorted(
                            site for site in expected if calibrated.get(site)=="PrimaryKeyCalibrated"
                        ),
                    }
                coverage=summary["automaticSiteCoverage"].values()
                matched_sites=[set(item["fixedSitesUsingCalibratedPrimaryKey"]) for item in coverage]
                stable_sites=matched_sites[0] if matched_sites[0]==matched_sites[1] else set()
                summary["automaticStablePrimaryKeySites"]=sorted(stable_sites)
                summary["automaticStablePrimaryKeySubsetFasterInBothBlocks"]=(
                    bool(stable_sites) and all(delta<0 for delta in summary["autoDeltaMsByBlock"])
                    and all(median(block["differencesByTrialNumberMs"])<0
                            for block in summary["autoTrialComparisonByBlock"])
                )
                summary["automaticUsedCalibratedPrimaryKey"]=all(
                    item["fixedSitesUsingCalibratedPrimaryKey"] for item in coverage
                )
                summary["automaticMatchedAllFixedPrimaryKeySites"]=all(
                    item["fixedPrimaryKeySites"]
                    and item["fixedSitesUsingCalibratedPrimaryKey"]==item["fixedPrimaryKeySites"]
                    for item in coverage
                )
                summary["automaticPrimaryKeyFasterInBothBlocks"]=(
                    summary["automaticMatchedAllFixedPrimaryKeySites"]
                    and all(delta<0 for delta in summary["autoDeltaMsByBlock"])
                )
        comparison[view]=summary
    return {"arms":runs,"comparison":comparison,"missingArms":[arm for arm in arms if arm not in runs]}


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("measurements", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--arm-directory",action="store_true",help="Read the four fixed comparison arms")
    cli.add_argument("--automatic",action="store_true",help="Read the six fixed and automatic comparison arms")
    cli.add_argument("--suppliers",action="store_true",help="Read the WideWorldImporters Website.Suppliers comparison")
    args = cli.parse_args()
    cases = json.loads(Path(__file__).with_name("calibration-cases.json").read_text(encoding="utf-8"))
    if args.suppliers:
        cases={"cases":[{"candidate":"16","view":"Website.Suppliers","compare":"既存主キーを使う左外部結合"}]}
    if args.arm_directory or args.automatic:
        summary=compare_arms(args.measurements,cases["cases"],args.automatic)
        args.output.write_text(json.dumps(summary,ensure_ascii=False,indent=2),encoding="utf-8")
        for name,view in summary["comparison"].items():
            print(name,view["completeAndEqual"],view.get("fixedDeltaMsByBlock"),view.get("autoDeltaMsByBlock"))
        raise SystemExit(0)
    summary = summarize(args.measurements, cases["cases"])
    args.output.write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    for name, view in summary["views"].items():
        totals = view.get("steady", {})
        print(name, view["sameRowsAndValues"], *(totals.get(engine, {}).get("ms", {}).get("median")
                                                 for engine in ("sql", "native")))
