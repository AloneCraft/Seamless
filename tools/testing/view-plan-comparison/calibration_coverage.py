"""Record trial calibration use without inferring missing product observations."""
import argparse
import hashlib
import json
import math
import xml.etree.ElementTree as ET
import re
from collections import Counter
from pathlib import Path
from statistics import median

from calibration_fixture_report import summarize


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def faster(before, after):
    keys = {str(i) for i in range(1, 9)}
    if not keys <= before.keys() or not keys <= after.keys():
        return None
    differences = [after[str(i)] - before[str(i)] for i in range(1, 9)]
    return all(median(differences[parity::2]) < 0 for parity in (0, 1))


def audit(ledger, results):
    data = ledger.read_bytes()
    candidates = {}
    for ident, name, status in re.findall(
            r"^(\d{2}[a-z]*)\t([^\t\r\n]+)\t([^\t\r\n]+)\t", data.decode("utf-8-sig"), re.M):
        if ident in candidates:
            raise ValueError(f"Duplicate calibration candidate {ident}")
        candidates[ident] = {"name": name, "ledgerStatus": status, "standardObservations": None}
    if not candidates:
        raise ValueError("No calibration candidate IDs in the canonical ledger")
    catalog = load(results / "point-sites.json")
    sites = load(results / "site-comparisons.json")
    generated = set()
    used_profiles = set()
    observations = []
    for view, suite in sites.items():
        entry = catalog[view]
        db = entry["database"]
        for snapshot in Path(suite["source"]).parent.glob("*.training.json"):
            generated.update((db, table) for table in load(snapshot).get("profiles", {}))
        measurements = suite["samples"]["validation"]
        for site, decision in suite["decisions"]["validation.measured"].items():
            table = entry["sites"][int(site.rsplit("#", 1)[1])]["table"]
            used = decision["HashMs"] is not None and decision["PointMs"] is not None
            if used:
                used_profiles.add((db, table))
            observations.append({
                "view": view, "site": site, "table": table, "eligible": True, "profileUsed": used,
                "selected": decision["Route"], "relativeToForcedHashChanged": decision["Route"] == "point",
                "wholeViewFaster": faster(measurements["current"], measurements["measured"]),
                "sameValues": suite["checks"]["measured"]["Equal"],
            })
    if used_profiles - generated:
        raise ValueError("A used right-table profile has no training evidence")
    candidates["16"]["standardObservations"] = {
        "assessment": "単一整数主キーを証明できた試験版の結合のみ",
        "profilesCreated": len(generated), "profilesUsed": len(used_profiles),
        "unusedProfiles": sorted(generated - used_profiles),
        "sites": observations, "usedSites": sum(record["profileUsed"] for record in observations),
    }
    fiscal = load(results / "fiscal-families.json")
    fiscal["AdventureWorksDW2016"] = {"validation": load(results / "paired.json")["validation"]}
    candidates["26"]["standardObservations"] = {
        "assessment": "日付を先に絞ったvAssocSeqLineItemsの試験版",
        "profilesCreated": len(fiscal),
        "profilesUsed": sum("measured" in record["validation"]["selection"] for record in fiscal.values()),
        "views": {db: {
            "selected": record["validation"]["selection"]["measured"],
            "sameValues": record["validation"]["fullMultiset"].get("measured"),
            "steady": record["validation"]["paired"].get("measured"),
        } for db, record in fiscal.items()},
    }
    return {"ledgerSha256": hashlib.sha256(data).hexdigest(), "candidateCount": len(candidates),
            "coverage": "既存の標準ビュー比較。nullは候補の出現・利用未観測。", "candidates": candidates}


def product_regression(roster, root):
    expected=load(roster)
    numbers={(db,f"{schema}.{name}") for db,schema,name in expected}
    if len(expected)!=145 or len(numbers)!=145:
        raise ValueError("The standard view roster must contain 145 unique entries")
    logs={}
    views=[]
    run_conditions={}
    storage_by_database={}
    import_memory_by_database={}
    for db,name in sorted(numbers):
        if db not in logs:
            paths=list((root/db).glob("native-query-performance-*/measurements.txt"))
            if len(paths)>1:
                raise ValueError(f"Multiple logs for {db}")
            checks={}
            samples={}
            if paths:
                for line in paths[0].read_text(encoding="utf-8-sig").splitlines():
                    condition=re.match(
                        r"^\S+ standard-comparison arm=(baseline|selected) roster=(\d+) "
                        r"calibration-manifest-sha256=([0-9A-Fa-f]{64}) product-manifest-sha256=([0-9A-Fa-f]{64})$",
                        line)
                    if condition:
                        if db in run_conditions:
                            raise ValueError(f"Multiple run identities for {db}")
                        arm, count, calibration_manifest, product_manifest=condition.groups()
                        run_conditions[db]={"arm":arm,"roster":int(count),
                                            "calibrationManifestSha256":calibration_manifest.lower(),
                                            "productManifestSha256":product_manifest.lower()}
                    match=re.match(r"^\S+ (.+?) comparison ms=[\d.]+ equal=(True|False) sql-rows=(\d+) native-rows=(\d+)",line)
                    if match:
                        view,equal,sql_rows,native_rows=match.groups()
                        if view in checks:
                            raise ValueError(f"Multiple full result checks for {db}/{view}")
                        checks[view]=(equal=="True" and sql_rows==native_rows,int(sql_rows),int(native_rows))
                    timing=re.match(r"^\S+ (.+?) (sql|native) iteration=([0-8]) ms=([\d.]+)\b",line)
                    if timing:
                        view,engine,iteration,elapsed=timing.groups()
                        runs=samples.setdefault(view,{}).setdefault(engine,{})
                        if iteration in runs:
                            raise ValueError(f"Multiple samples for {db}/{view}/{engine}/{iteration}")
                        runs[iteration]=float(elapsed)
            summaries={}
            if paths:
                registered=[{"view":view} for database,view in sorted(numbers) if database==db]
                measured=summarize(paths[0],registered)
                summaries=measured["views"]
                storage_by_database[db]=measured["nativeStorageConfiguration"]
                if measured["nativeImportMemoryAccounting"] is not None:
                    import_memory_by_database[db]=measured["nativeImportMemoryAccounting"]
            logs[db]=(paths,checks,samples,summaries)
        paths,checks,samples,summaries=logs[db]
        check=checks.get(name)
        entry={"database":db,"view":name,"match":check[0] if check else None,
               "sqlRows":check[1] if check else None,"nativeRows":check[2] if check else None,
               "source":str(paths[0]) if paths else None}
        if name in samples:
            entry["elapsedSamplesMs"]=samples[name]
        if name in summaries:
            metrics=summaries[name]
            entry["executionEvidence"]={
                key:metrics[key] for key in (
                    "steady","nativeScanDiagnostics","sqlPageStatistics","sqlExecutionTimes","sqlOperators",
                    "processMemoryDiagnostics","sqlCacheDiagnostics","sqlSessionWaitDiagnostics"
                ) if key in metrics
            }
        if paths:
            route=paths[0].with_name(name+".lookup-routes.json")
            if route.is_file():
                snapshot=load(route)
                entry["optimizationDecisions"]=(snapshot or {}).get("Decisions",[])
                entry["droppedDecisions"]=(snapshot or {}).get("DroppedDecisions",0)
            publication=paths[0].with_name(name+".calibration-publications.json")
            if publication.is_file():
                records=load(publication)
                entry["calibrationPublications"]=records
                entry.setdefault("executionEvidence",{})["calibrationPreparation"]=[
                    {"candidate":record["Candidate"],"site":record["Site"],
                     "elapsedMs":record.get("ElapsedPreparationMs"),"trialCount":record.get("TrialCount")}
                    for record in records
                ]
        views.append(entry)
    observed_sites=[]
    predicate_sites=[]
    for view in views:
        if view.get("droppedDecisions")!=0:
            continue
        for decision in view.get("optimizationDecisions",[]):
            record={"database":view["database"],"view":view["view"],"decision":decision}
            if decision.get("Kind")=="JoinLookup":
                observed_sites.append(record)
            elif decision.get("Kind")=="ExpandedViewPredicate":
                predicate_sites.append(record)
    used=[]
    rejected=[]
    for site in observed_sites:
        decision=site["decision"]
        if not decision.get("CalibrationId"):
            continue
        reason=decision.get("Reason")
        if ((reason=="PrimaryKeyCalibrated" and decision.get("ActualRoute")=="PrimaryKey")
                or (reason=="HashCalibrated" and decision.get("ActualRoute")=="Hash")):
            used.append(site)
        else:
            rejected.append(site)
    def distinct_sites(records):
        return len({(record["database"],record["view"],record["decision"].get("Site")) for record in records
                    if record["decision"].get("Site")})

    predicate_used=[]
    predicate_rejected=[]
    for site in predicate_sites:
        decision=site["decision"]
        if not decision.get("CalibrationId"):
            continue
        if decision.get("Reason")=="MeasuredEarlyPredicate" and decision.get("ActualRoute")=="BeforeJoin":
            predicate_used.append(site)
        else:
            predicate_rejected.append(site)

    def coverage(candidate, observed, applied, declined, changed_route, route_field):
        publications=[(view["database"], view["view"], proposal)
                      for view in views for proposal in view.get("calibrationPublications",[])
                      if proposal["Candidate"]==candidate]
        if any(proposal.get("PublishedId") and proposal["PublishedId"]!=proposal["AttemptId"]
               for _,_,proposal in publications):
            raise ValueError(f"An unrelated calibration ID was marked as published for candidate {candidate}")
        created={(database,view,proposal["Site"],proposal["PublishedId"])
                 for database,view,proposal in publications if proposal.get("PublishedId")}
        used={(record["database"],record["view"],record["decision"]["Site"],record["decision"]["CalibrationId"])
              for record in applied}
        complete_views={(view["database"],view["view"]) for view in views if view.get("droppedDecisions")==0}
        unused={item for item in created-used if item[:2] in complete_views}
        return {
            "observedDecisionOccurrences":len(observed),
            "observedSites":distinct_sites(observed),
            "sitesWithCalibrationId":distinct_sites(applied+declined),
            "usedCalibrationSites":distinct_sites(applied),
            "rejectedCalibrationSites":distinct_sites(declined),
            "usedCalibrationProfiles":len({record["decision"]["CalibrationId"] for record in applied}),
            "calibrationAttempts":len(publications),
            "createdCalibrationProfiles":len(created),
            "createdButUnusedProfiles":len(unused),
            "createdWithUnknownUse":len(created-used-unused),
            "usedWithoutLoggedPublication":len(used-created),
            "sitesUsingAlternativeRoute":distinct_sites([record for record in applied
                                                          if record["decision"].get(route_field)==changed_route]),
            "reasonOccurrences":dict(sorted(Counter((site["decision"].get("Reason") or "Unrecorded")
                                                   for site in observed).items())),
        }

    join_coverage=coverage("16",observed_sites,used,rejected,"PrimaryKey","ActualRoute")
    predicate_coverage=coverage("26",predicate_sites,predicate_used,predicate_rejected,"BeforeJoin","ActualRoute")
    return {
        "views":views,
        "matchedViews":sum(view["match"] is True for view in views),
        "mismatchedViews":sum(view["match"] is False for view in views),
        "missingViews":sum(view["match"] is None for view in views),
        "decisionSnapshots": {
            "completeViews":sum(view.get("droppedDecisions")==0 for view in views),
            "droppedViews":sum(view.get("droppedDecisions",0)>0 for view in views),
            "unobservedViews":sum("droppedDecisions" not in view for view in views),
        },
        "joinLookupCoverage":join_coverage,
        "standardRunConditions":run_conditions,
        "nativeStorageConfigurationByDatabase":storage_by_database,
        "nativeImportMemoryAccountingByDatabase":import_memory_by_database,
        "expandedPredicateCoverage":predicate_coverage,
        "candidateCoverage":{"16":join_coverage,"26":predicate_coverage},
        "calibratedSites":used,
        "rejectedCalibrationSites":rejected,
        "calibratedPredicateSites":predicate_used,
        "rejectedPredicateCalibrationSites":predicate_rejected,
        "decisionCollection":"Absent route records are unobserved; the diagnostic is independent of the full result check.",
    }


def standard_speed_comparison(baseline, selected):
    def by_key(report):
        return {(row["database"],row["view"]):row for row in report["views"]}

    before,after=by_key(baseline),by_key(selected)
    if len(before)!=145 or len(after)!=145 or before.keys()!=after.keys():
        raise ValueError("The baseline and selected views must have the same 145 entries")
    expected_counts=Counter(database for database,_ in before)
    before_conditions=baseline.get("standardRunConditions",{})
    after_conditions=selected.get("standardRunConditions",{})
    verified_conditions={}
    for database,count in expected_counts.items():
        a=before_conditions.get(database,{})
        b=after_conditions.get(database,{})
        if (a.get("arm")=="baseline" and b.get("arm")=="selected"
                and a.get("roster")==count and b.get("roster")==count
                and all(a.get(field) and a[field]==b.get(field)
                        for field in ("calibrationManifestSha256","productManifestSha256"))):
            verified_conditions[database]=a

    def steady(row, engine):
        samples=row.get("elapsedSamplesMs",{}).get(engine,{})
        values=[samples.get(str(i)) for i in range(1,9)]
        if None in values:
            return None
        elapsed=median(values)
        return elapsed if elapsed>0 else None

    rows=[]
    grouped={}
    for database,view in sorted(before):
        left,right=before[database,view],after[database,view]
        sql_baseline,native_baseline=steady(left,"sql"),steady(left,"native")
        sql_final,native_final=steady(right,"sql"),steady(right,"native")
        equal=(left["match"] is True and right["match"] is True and left["sqlRows"]==right["sqlRows"])
        identity_matches=database in verified_conditions
        compared=equal and identity_matches and None not in (sql_baseline,native_baseline,sql_final,native_final)
        ratio=native_final/native_baseline if compared else None
        sql_ratio=native_final/sql_final if compared else None
        if compared:
            grouped.setdefault(database,[]).append((ratio,sql_ratio))
        rows.append({
            "database":database,"view":view,"sameResultsInBothRuns":equal,
            "sameFrozenProductAndManifest":identity_matches,
            "sqlBaselineMs":sql_baseline,"nativeBaselineMs":native_baseline,
            "sqlSelectedMs":sql_final,"nativeSelectedMs":native_final,
            "selectedOverBaseline":ratio,"selectedOverSql":sql_ratio,
            "baselineSource":left.get("source"),"selectedSource":right.get("source"),
            "baselineEvidence":left.get("executionEvidence"),
            "selectedEvidence":right.get("executionEvidence"),
        })

    def geometric(values):
        return math.exp(sum(map(math.log,values))/len(values))

    participating_databases={database for database, _ in before}
    identities={(item["calibrationManifestSha256"],item["productManifestSha256"])
                for item in verified_conditions.values()}
    complete=(sum(map(len,grouped.values()))==145 and grouped.keys()==participating_databases
              and len(identities)==1)
    summary=None
    if complete:
        summary={}
        for idx,key in enumerate(("selectedOverBaseline","selectedOverSql")):
            by_db=[geometric([pair[idx] for pair in pairs]) for pairs in grouped.values()]
            summary[key]={
                "equalViewWeight":geometric([pair[idx] for pairs in grouped.values() for pair in pairs]),
                "equalDatabaseWeight":geometric(by_db),
            }
    return {"views":rows,"timedAndMatchedViews":sum(map(len,grouped.values())),
            "databasesWithViews":sorted(participating_databases),
            "verifiedRunConditions":verified_conditions,
            "complete":complete,"geometricMeans":summary}


def standard_candidate_effects(baseline, selected, performance):
    """Compare only measured views and join the same diagnostic site in both arms."""
    def view_key(row):
        return row["database"], row["view"]

    measured = {view_key(row): row for row in performance["views"]
                if row["selectedOverBaseline"] is not None}
    baseline_routes = {}
    for row in baseline["views"]:
        if row.get("droppedDecisions") != 0:
            continue
        for decision in row.get("optimizationDecisions", []):
            key = (*view_key(row), decision.get("Kind"), decision.get("Site"))
            if decision.get("ActualRoute") is not None:
                baseline_routes.setdefault(key, set()).add(decision["ActualRoute"])

    results = {}
    for candidate, field in (("16", "calibratedSites"), ("26", "calibratedPredicateSites")):
        selected_routes = {}
        for entry in selected[field]:
            decision = entry["decision"]
            key = (*view_key(entry), decision["Kind"], decision["Site"])
            selected_routes.setdefault(key, set()).add(decision["ActualRoute"])
        routes = []
        for key, after in sorted(selected_routes.items()):
            before = baseline_routes.get(key, set())
            same_input = key[:2] in measured
            comparable = same_input and len(before) == len(after) == 1
            routes.append({
                "database": key[0], "view": key[1], "site": key[3],
                "baselineRoutes": sorted(before), "selectedRoutes": sorted(after),
                "routeChanged": before != after if comparable else None,
            })

        timed_views = {key[:2] for key in selected_routes} & measured.keys()
        faster_views = {key for key in timed_views if measured[key]["selectedOverBaseline"] < 1}
        results[candidate] = {
            "changedSites": sum(site["routeChanged"] is True for site in routes),
            "unchangedSites": sum(site["routeChanged"] is False for site in routes),
            "sitesWithUnknownChange": sum(site["routeChanged"] is None for site in routes),
            "timedViewsWithCalibrationUse": len(timed_views),
            "viewsWithLowerMedian": len(faster_views),
            "lowerMedianViews": sorted(faster_views),
            "sites": routes,
            "timingInterpretation": "Whole-view observations. Other calibration changes may also contribute.",
        }
    return results


def standard_view_regression(roster, report):
    if not report.is_file():
        return {"status": "missing", "source": str(report)}
    data = report.read_bytes()
    text = "\n".join(data.decode("utf-8-sig").splitlines())
    expected = {".".join(row) for row in load(roster)}
    if len(expected)!=145:
        raise ValueError("The standard view roster must contain 145 unique entries")
    expected_databases = Counter(name.split(".",1)[0] for name in expected)
    expected_databases["WideWorldImportersDW"] = 0
    databases = {
        name: (int(translated),int(omitted))
        for name,translated,omitted in re.findall(r"^(\S+): 訳した (\d+) / 取り込まない (\d+)$",text,re.MULTILINE)
    }
    matches = re.findall(r"^  一致: (.+) \d+行$",text,re.MULTILINE)
    missing = sorted(expected-set(matches))
    unexpected = sorted(set(matches)-expected)
    correct_databases = databases == {name:(count,0) for name,count in expected_databases.items()}
    complete = (not missing and not unexpected and len(matches)==145 and correct_databases
                and text.partition("\n")[0]=="一致 145 / 不一致 0 / 時間切れ 0 / 取り込まない 0")
    return {
        "status": "passed" if complete else "incomplete",
        "source": str(report), "sha256": hashlib.sha256(data).hexdigest(),
        "matchedViews": len(set(matches)&expected), "missingViews": missing, "unexpectedViews": unexpected,
        "reportedDatabaseCounts": databases, "expectedDatabaseCounts": expected_databases,
    }


def query_test_regression(trx, receipt):
    terminal = load(receipt)
    task = terminal.get("Task") or {}
    evidence = {"executionId": task.get("id"), "runOutcome": task.get("status"), "receipt": str(receipt),
                "terminalOutcome": terminal.get("Outcome"), "exitCode": task.get("exitCode")}
    if not trx.is_file():
        return {**evidence, "status": "missing", "expectedTrx": str(trx)}
    data = trx.read_bytes()
    tree = ET.fromstring(data)
    result = tree.find("./{*}ResultSummary")
    counters = result.find("./{*}Counters") if result is not None else None
    if counters is None:
        raise ValueError(f"The query test result has no counters: {trx}")
    values = {key:int(value) for key,value in counters.attrib.items()}
    tests = tree.findall("./{*}Results/{*}UnitTestResult")
    sample_views = []
    failures = []
    passed = 0
    for item in tests:
        name = item.get("testName") or ""
        outcome = item.get("outcome")
        if name.endswith(".ImportedViewsMatchSqlServer"):
            sample_views.append(outcome)
        if outcome == "Passed":
            passed += 1
        elif outcome != "NotExecuted":
            failures.append(name)
    failed = (terminal.get("Outcome") != "Passed" or task.get("status") != "Passed"
              or type(task.get("exitCode")) is not int or task["exitCode"] != 0
              or failures or result.get("outcome") not in ("Completed", "Passed")
              or any(values.get(field,0) for field in ("failed","error","timeout","aborted")))
    complete = (sample_views == ["Passed"] and passed == len(tests) == values.get("total", len(tests))
                and passed == values.get("passed") == values.get("executed"))
    return {
        **evidence, "status": "failed" if failed else "passed" if complete else "incomplete",
        "trx": str(trx), "trxSha256": hashlib.sha256(data).hexdigest(),
        "trxOutcome": result.get("outcome"), "counters": values,
        "standardViewRegression": sample_views,
        "failedTests": sorted(failures),
    }


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("ledger", type=Path)
    cli.add_argument("results", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--standard-roster",type=Path)
    cli.add_argument("--standard-results",type=Path)
    cli.add_argument("--standard-baseline",type=Path)
    cli.add_argument("--query-regression-trx",type=Path)
    cli.add_argument("--execution-receipt",type=Path)
    args = cli.parse_args()
    if bool(args.query_regression_trx)!=bool(args.execution_receipt):
        cli.error("Provide both the query regression TRX and the execution receipt")
    if bool(args.standard_roster)!=bool(args.standard_results):
        cli.error("--standard-roster and --standard-results must be provided together")
    if args.standard_baseline and not args.standard_roster:
        cli.error("--standard-baseline requires --standard-roster and --standard-results")
    report = audit(args.ledger, args.results)
    if args.standard_roster:
        report["currentProduct"]=product_regression(args.standard_roster,args.standard_results)
        if args.standard_baseline:
            baseline=product_regression(args.standard_roster,args.standard_baseline)
            report["standardPerformance"]=standard_speed_comparison(baseline,report["currentProduct"])
            report["standardCandidateEffects"]=standard_candidate_effects(
                baseline, report["currentProduct"], report["standardPerformance"])
    if args.query_regression_trx:
        report["databaseQueryTests"]=query_test_regression(args.query_regression_trx,args.execution_receipt)
        if args.standard_roster:
            view_report=args.query_regression_trx.parent.parent/"translated-view-import-report.txt"
            report["standardViewRegression"]=standard_view_regression(args.standard_roster,view_report)
    args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
