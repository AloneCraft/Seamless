"""完了済み試行から校正値と検証結果を再生成する。出力は標準出力。"""

import argparse
import base64
import hashlib
import json
import math
import sys
from pathlib import Path
from statistics import median
from uuid import UUID


def check(condition, description):
    if not condition:
        raise ValueError(description)


def samples_by_iteration(samples, mode, expected_route):
    trials = [sample for sample in samples if sample["Mode"] == mode]
    check(sorted(t["Iteration"] for t in trials) == list(range(6)), f"{mode}: 定常6試行が必要")
    trials.sort(key=lambda trial: trial["Iteration"])
    for trial in trials:
        check(trial["Executed"] == expected_route, f"{mode}: 実経路の不一致")
        check(math.isfinite(trial["Milliseconds"]) and trial["Milliseconds"] > 0, "時間の不正値")
    return [trial["Milliseconds"] for trial in trials]


def distribution(values):
    return {"median": median(values), "minimum": min(values), "maximum": max(values)}


def validation_summary(samples, selected, alternative):
    check(len(samples) == 18, "自動と固定2方式の6組が必要")
    auto = samples_by_iteration(samples, "Auto", selected)
    fixed = {route: samples_by_iteration(samples, route, route) for route in (selected, alternative)}

    def paired(left, right):
        return [a - b for a, b in zip(left, right, strict=True)]

    differences = paired(auto, fixed[alternative])
    return {
        "fixed": {route: distribution(times) for route, times in fixed.items()},
        "auto": distribution(auto), "actualRoute": selected, "alternative": alternative,
        "pairedAutoMinusAlternative": distribution(differences),
        "pairedAutoMinusSelected": distribution(paired(auto, fixed[selected])),
        "pairedSelectedMinusAlternative": distribution(paired(fixed[selected], fixed[alternative])),
        "autoFasterPairs": sum(d < 0 for d in differences), "pairs": len(differences),
    }


def membership(raw, run_id):
    profiles = []
    shapes = set()
    for result in json.loads(raw):
        shape = (result["OuterRows"], result["InnerRows"])
        check(shape not in shapes, "入力形状の重複")
        shapes.add(shape)
        samples = result["Samples"]
        training = [s for s in samples if s["Phase"] == "校正"]
        validation = [s for s in samples if s["Phase"] == "検証"]
        check(len(training) == 12 and len(validation) == 18, "固定対照または検証が不完全")
        routes = ("Linear", "Hash")
        costs = {route: median(samples_by_iteration(training, route, route)) for route in routes}
        selected = min(routes, key=costs.get)
        check(selected == result["Selected"], "校正値から再現した経路が選択値と不一致")
        other = next(route for route in routes if route != selected)
        validation_result = validation_summary(validation, selected, other)
        validation_result["outputRows"] = result["OutputRows"]
        performance = result.get("Performance")
        recheck = [s for s in samples if s["Phase"] == "再検証"]
        recheck_result = None
        if performance is not None:
            check(performance["ValidationSeed"] != performance["RecheckSeed"], "検証シードの重複")
            recheck_result = validation_summary(recheck, selected, other)
            first = validation_result["pairedAutoMinusAlternative"]["median"]
            second = recheck_result["pairedAutoMinusAlternative"]["median"]
            check(first == performance["ValidationMedianDifferenceMilliseconds"]
                  and second == performance["RecheckMedianDifferenceMilliseconds"],
                  "組内差中央値が生ログと不一致")
            check(performance["Failed"] == (first > 0 and second > 0),
                  "性能試験の合否が生ログと不一致")
        else:
            check(not recheck, "再測定済みだが性能判定がない")
        profiles.append({
            "comparisonId": f"{run_id}/{shape[0]}x{shape[1]}",
            "conditions": {"outerRows": shape[0], "innerRows": shape[1], "keyType": "Int32",
                           "comparer": "Default", "inputKind": "Array"},
            "evidence": "DirectMeasurement", "method": "MedianFixedElapsed", "unit": "ms/operation",
            "fixedMedians": costs, "selectedRoute": selected, "performance": performance,
            "validation": validation_result, "recheck": recheck_result,
        })
    check(profiles, "校正対象の入力形状がない")
    return profiles


def numa_count(raw, run_id):
    profiles = []
    for line in raw.splitlines():
        sample = json.loads(line)
        batch = sample["decisions"]
        if batch is None:
            continue
        check(batch["schemaVersion"] == 1, "未対応の判断記録")
        for decision in batch["decisions"]:
            if decision["kind"] != "NumaCountPlacement" or not decision.get("comparedRoutes"):
                continue
            measures = {m["name"]: m for m in decision["calibration"]}
            costs = {}
            for route, key in (("Unpinned", "BaselineElapsed"), ("NumaPinned", "CandidateElapsed")):
                m = measures[key]
                check(m["unit"] == "ms" and m["evidence"] == "DirectMeasurement", "実測と単位が必要")
                check(math.isfinite(m["value"]) and m["value"] > 0, "時間の不正値")
                costs[route] = m["value"]
            profiles.append({
                "comparisonId": f"{run_id}/{batch['executionId']}/{len(profiles)}",
                "conditions": {"partition": decision["partition"], "tableId": decision["tableId"],
                               "readVersion": decision["readVersion"],
                               "baselineWorkers": measures["BaselineWorkers"]["value"],
                               "candidateWorkers": measures["CandidateWorkers"]["value"],
                               "numaNodes": None},
                "evidence": "DirectMeasurement", "method": "PairedScan", "unit": "ms/operation",
                "fixedElapsed": costs, "executionId": batch["executionId"],
                "actualRoute": decision["actualRoute"], "reason": decision["reason"],
            })
    check(profiles, "比較を行ったNUMA判断がない")
    return profiles


def sql_diagnostics(rows):
    """Verify untimed route diagnostics and keep them separate from timing data."""
    if not any(row["recordType"] == "diagnostic" for row in rows):
        return {}
    comparisons, trials, diagnostics = {}, {}, {}
    trial_ids, diagnostic_ids = set(), set()
    for row in rows:
        key = row["comparisonId"]
        kind = row["recordType"]
        if kind == "comparison":
            check(key not in comparisons, "診断付きSQL比較IDの重複")
            comparisons[key] = row
            trials[key] = {}
            diagnostics[key] = {}
        elif kind == "trial":
            check(key in trials and not diagnostics[key], "SQL診断より後に計時試行があります")
            trial_ids.add(UUID(row["trialId"]))
            trials[key].setdefault(row["route"], []).append(row)
        elif kind == "diagnostic":
            check(key in comparisons, "定義のないSQL診断")
            header = comparisons[key]
            route = row["route"]
            expected = {"SqlPredicate", "Linear", "Hash"}
            if header.get("trainingComparisonId") is not None:
                expected.add("Automatic")
            check(set(trials[key]) == expected and all(len(arm) == 7 for arm in trials[key].values())
                  and route in expected and route not in diagnostics[key], "SQL診断には完了済みの各方式の試行が必要")
            check(all(row[field] == header[field] for field in ("runId", "codeVersion", "seed", "candidateId", "strategy", "schemaVersion"))
                  and row["decisionSchemaVersion"] == 1 and row["droppedDecisions"] == 0
                  and not any(field in row for field in ("trialId", "iteration", "elapsedMilliseconds")),
                  "SQL診断の比較条件、版または計時区分が不一致")
            execution_id = UUID(row["executionId"])
            check(execution_id.int != 0 and execution_id not in diagnostic_ids, "SQL診断の実行IDが重複または未設定")
            diagnostic_ids.add(execution_id)
            decision = row["decision"]
            offset = row["predicateOffset"]
            check(type(offset) is int and 0 <= offset < len(header["sql"])
                  and decision["Kind"] == "IntegerMembership" and decision["Site"] == str(offset),
                  "SQL診断の演算位置が不一致")
            check(row["outputRows"] == header["expectedRows"] and all(
                decision["ActualRoute"] == sample["actual"]["Executed"]
                and decision["SelectedRoute"] == sample["actual"]["Selected"]
                and decision["CalibrationId"] == sample["actual"]["CalibrationId"]
                and decision["Reason"] == sample["actual"]["Reason"] for sample in trials[key][route]),
                "SQL診断の結果件数、校正IDまたは実経路が計時試行と不一致")
            diagnostics[key][route] = row
        else:
            raise ValueError("SQL診断付きログの記録種別が不明")
    check(not diagnostic_ids & trial_ids, "SQL診断の実行IDと計時試行IDが重複")
    for key, routes in diagnostics.items():
        check(routes.keys() == trials[key].keys() and len({row["predicateOffset"] for row in routes.values()}) == 1,
              "比較内の全方式のSQL診断または同じ演算位置が必要")
    return diagnostics


def sql_membership(raw, training_seed, replay=None):
    comparisons = {}
    trial_ids = set()
    routes = ("Linear", "Hash", "SqlPredicate")
    rows = [json.loads(line) for line in raw.splitlines()]
    diagnostics = sql_diagnostics(rows)
    for row in rows:
        if row["recordType"] == "diagnostic":
            continue
        key = row["comparisonId"]
        check(row["schemaVersion"] == 1 and row["candidateId"] == "11"
              and row["strategy"] == "IntegerMembership", "SQL比較の種別が不一致")
        if row["recordType"] == "comparison":
            check(key not in comparisons, "SQL比較IDの重複")
            trials = {route: [] for route in routes}
            if row.get("trainingComparisonId") is not None:
                trials["Automatic"] = []
            comparisons[key] = (row, trials)
            continue
        check(row["recordType"] == "trial" and key in comparisons, "定義のないSQL試行")
        header, samples = comparisons[key]
        check(all(row[field] == header[field] for field in ("runId", "codeVersion", "seed"))
              and row["outerRows"] == len(header["outerValues"]) and row["innerRows"] == len(header["innerValues"]),
              "SQL試行の実行物または入力条件が不一致")
        check(row["trialId"] not in trial_ids, "SQL試行IDの重複")
        trial_ids.add(row["trialId"])
        actual = row["actual"]
        route = row["route"]
        check(route in samples and route == actual["Requested"], "SQL試行の要求経路が不一致")
        if route == "Automatic":
            check(actual["Executed"] == actual["Selected"] and actual["Selected"] in ("Linear", "Hash")
                  and actual["Reason"] == "MeasuredFixedMedian" and actual["KnownOuterRows"] == row["outerRows"]
                  and actual["CalibrationId"] == header["trainingComparisonId"], "SQL自動試行の校正値または実経路が不一致")
        else:
            check(route == actual["Executed"] and actual["Reason"] == "Fixed", "SQL固定試行の実経路が不一致")
        check(row["outputRows"] == header["expectedRows"] and math.isfinite(row["elapsedMilliseconds"])
              and row["elapsedMilliseconds"] > 0, "SQL結果件数または時間が不正")
        samples[route].append(row)
    shapes = {}
    versions = set()
    for key, (header, samples) in comparisons.items():
        versions.add((header["runId"], header["codeVersion"], header["benchmarkModuleVersionId"]))
        times = {}
        for route, trials in samples.items():
            trials.sort(key=lambda t: t["iteration"])
            check([t["iteration"] for t in trials] == list(range(-1, 6)), "SQL固定方式の初回または定常6試行が不足")
            times[route] = [t["elapsedMilliseconds"] for t in trials[1:]]
        shape = (len(header["outerValues"]), len(header["innerValues"]), header["memoryLimitBytes"], header["maximumQueryWorkers"],
                 header.get("pageBytes"), header.get("segmentBytes"), header.get("storeMemoryBytes"))
        seeds = shapes.setdefault(shape, {})
        check(header["seed"] not in seeds, "同じ入力形状のSQLシードが重複")
        seeds[header["seed"]] = {
            "comparisonId": key, "fixed": {route: distribution(times[route]) for route in routes},
            "pairedHashMinusLinear": distribution([h - l for h, l in zip(times["Hash"], times["Linear"], strict=True)]),
            "outputRows": header["expectedRows"],
        }
        if key in diagnostics:
            seeds[header["seed"]]["diagnostics"] = diagnostics[key]
        fields = ("elapsedMilliseconds", "processCpuMilliseconds", "allocatedBytes", "peakBudgetBytes", "processLifetimePeakWorkingSetBytes")
        seeds[header["seed"]]["initialMeasurements"] = {
            route: {field: trials[0].get(field) for field in fields} for route,trials in samples.items()
        }
        seeds[header["seed"]]["steadyMeasurements"] = {
            route: {field: distribution([t[field] for t in trials[1:]]) if all(t.get(field) is not None for t in trials[1:]) else None
                    for field in fields} for route,trials in samples.items()
        }
        if "Automatic" in samples:
            selected = samples["Automatic"][0]["actual"]["Selected"]
            check(all(t["actual"]["Selected"] == selected for t in samples["Automatic"]), "同一条件での自動選択が不一致")
            alternative = "Linear" if selected == "Hash" else "Hash"
            seeds[header["seed"]]["automatic"] = {
                "trainingComparisonId": header["trainingComparisonId"], "selectedRoute": selected,
                "profileFile": header.get("profileFile"),
                "entry": header.get("automaticEntry"), "timingBoundary": header.get("timingBoundary"), "actualRoute": selected,
                "alternativeRoute": alternative, "elapsedMilliseconds": distribution(times["Automatic"]),
                "pairedAutoMinusAlternative": distribution([a - b for a, b in zip(times["Automatic"], times[alternative], strict=True)]),
                "pairedAutoMinusSelected": distribution([a - b for a, b in zip(times["Automatic"], times[selected], strict=True)]),
                "pairedAutoMinusSqlPredicate": distribution([a - b for a, b in zip(times["Automatic"], times["SqlPredicate"], strict=True)]),
            }
    check(shapes and len(versions) == 1, "SQL計測が空または複数実行が混在")
    if replay:
        check(len(shapes) == 1 and len(comparisons) == len(replay["inputs"]) == 2, "再生の形状またはシード数が不一致")
        source_inputs = {row["comparisonId"]: row for row in replay["inputs"]}
        check({header["sourceComparisonId"] for header, _ in comparisons.values()} == source_inputs.keys(), "元比較IDが不一致")
        for header, _ in comparisons.values():
            source = source_inputs[header["sourceComparisonId"]]
            check(header.get("replayOf") == replay["sourceRunId"] and header["codeVersion"] == replay["codeVersion"]["databaseModuleVersionId"]
                  and all(source[key] == header[key] for key in ("seed", "outerValues", "innerValues", "expectedRows")),
                  "保存した入力値、元実行または製品版と不一致")
    profiles = []
    for (outer, inner, memory, workers, page_bytes, segment_bytes, store_memory_bytes), seeds in shapes.items():
        if replay:
            trained = replay["training"]
            check(trained["comparisonId"] == replay["trainingComparisonId"] and training_seed not in seeds, "再生時の校正元が不一致")
        else:
            check(training_seed in seeds and len(seeds) >= 3, "校正用と検証用2シードが必要")
            trained = seeds[training_seed]
        costs = {route: trained["fixed"][route]["median"] for route in routes}
        selected = min(("Linear", "Hash"), key=costs.get)
        auto = [record["automatic"] for record in seeds.values() if "automatic" in record]
        performance = None
        if auto:
            check(len(auto) == 2 and len(seeds) == (2 if replay else 3) and "automatic" not in trained and
                  all(item["trainingComparisonId"] == trained["comparisonId"] and item["selectedRoute"] == selected for item in auto),
                  "検証2シードと校正元の対応が不一致")
            performance = "Fail" if all(item["pairedAutoMinusAlternative"]["median"] > 0 for item in auto) else "Pass"
        profiles.append({
            "comparisonId": trained["comparisonId"], "trainingSeed": training_seed,
            "conditions": {"outerRows": outer, "innerRows": inner, "keyType": "Int32",
                           "comparer": "SQL integer equality", "inputKind": "SqlWhereLiteralList",
                           "memoryLimitBytes": memory, "maximumQueryWorkers": workers,
                           "pageBytes": page_bytes, "segmentBytes": segment_bytes, "storeMemoryBytes": store_memory_bytes},
            "evidence": "DirectMeasurement", "method": "MedianFixedElapsed", "unit": "ms/operation",
            "fixedMedians": costs, "selectedRoute": selected,
            "baselineRoute": "SqlPredicate", "fastestFixedRoute": min(routes, key=costs.get),
            "fixedComparisonsBySeed": seeds, "performance": performance,
            "trainingSourceRunId": replay.get("trainingSourceRunId", replay["sourceRunId"]) if replay else None,
            "reusedTraining": trained if replay else None,
        })
    header = next(iter(comparisons.values()))[0]
    return profiles, {"codeVersion": {"databaseModuleVersionId": header["codeVersion"],
                                     "benchmarkModuleVersionId": header["benchmarkModuleVersionId"]},
                      "environment": {field: header[field] for field in ("runtime", "osVersion", "processorIdentifier")}}


def sql_replay(report, raw, attempt, comparison_id):
    matches = [profile for profile in report["profiles"] if profile["comparisonId"] == comparison_id]
    check(len(matches) == 1 and matches[0]["performance"] == "Fail", "再生対象の不合格比較IDを指定してください")
    profile = matches[0]
    seeds = profile["fixedComparisonsBySeed"]
    validations = {record["comparisonId"]: record["automatic"] for record in seeds.values() if "automatic" in record}
    check(len(validations) == 2 and all(record.get("entry") == "SqlQueryEngine.Prepare" for record in validations.values()),
          "実表の通常SQL入口で検証した2シードが必要です")
    files = {(record["profileFile"], record["profileSha256"]) for record in validations.values()}
    check(len(files) == 1, "2シードが異なる校正ファイルを参照しています")
    filename, fingerprint = files.pop()
    payload = (attempt / filename).read_bytes()
    check(hashlib.sha256(payload).hexdigest() == fingerprint, "再生データ生成中に校正ファイルが変わりました")
    inputs = []
    for line in raw.splitlines():
        header = json.loads(line)
        if header["recordType"] == "comparison" and header["comparisonId"] in validations:
            inputs.append({key: header[key] for key in ("comparisonId", "seed", "outerValues", "innerValues", "expectedRows")})
    check(len(inputs) == 2 and len({row["seed"] for row in inputs}) == 2, "元の検証入力を復元できません")
    training = profile.get("reusedTraining") or seeds[profile["trainingSeed"]]
    return {"schemaVersion": 1, "candidateId": "11", "strategy": "IntegerMembership", "kind": "SqlMembershipReplay",
            "sourceRunId": report["runId"], "sourceSha256": report["sourceSha256"], "codeVersion": report["codeVersion"],
            "environment": report["environment"], "trainingComparisonId": comparison_id, "conditions": profile["conditions"],
            "profileSha256": fingerprint, "profileBytes": base64.b64encode(payload).decode("ascii"),
            "training": {key: value for key, value in training.items() if key != "diagnostics"}, "trainingSeed": profile["trainingSeed"],
            "trainingSourceRunId": profile.get("trainingSourceRunId") or report["runId"],
            "selectedRoute": profile["selectedRoute"], "inputs": inputs}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("strategy", choices=["IntegerMembership", "NumaCountPlacement"])
    parser.add_argument("attempt", type=Path, help="receipt.json と stdout.log がある実行ディレクトリ")
    parser.add_argument("--sql-trials", action="store_true", help="実表の integer-membership.jsonl を読む")
    parser.add_argument("--array-replay", action="store_true", help="整数配列の不合格ケースを共通画面で再実行するJSONを出力する")
    parser.add_argument("--sql-replay", metavar="比較ID", help="不合格だった実表SQLの校正ファイルと2シードの実入力を保存する")
    parser.add_argument("--training-seed", type=int, default=123, help="SQL比較の校正用シード")
    args = parser.parse_args()
    receipt = json.loads((args.attempt / "receipt.json").read_text(encoding="utf-8-sig"))
    task = receipt["Task"]
    check(receipt["Outcome"] == task["status"] == "Passed" and task["exitCode"] == 0, "成功済み試行が必要")
    check(Path(task["artifactDirectory"]).resolve() == args.attempt.resolve(), "終了記録の出力先が不一致")
    check(not args.sql_trials or args.strategy == "IntegerMembership", "SQL値リストの比較を指定してください")
    check(not args.array_replay or (not args.sql_trials and args.strategy == "IntegerMembership"), "配列比較の実行を指定してください")
    check(not args.sql_replay or args.sql_trials, "SQL再生データには実表SQLの試行を指定してください")
    log = args.attempt / ("integer-membership.jsonl" if args.sql_trials else "stdout.log")
    data = log.read_bytes()
    digest = hashlib.sha256(data).hexdigest()
    candidate, generate = {"IntegerMembership": ("11", membership),
                           "NumaCountPlacement": ("38d", numa_count)}[args.strategy]
    context_path = args.attempt / "run-context.json"
    context = {}
    if context_path.is_file():
        context = json.loads(context_path.read_text(encoding="utf-8-sig"))
        check(context["schemaVersion"] == 1 and context["runId"] == task["id"]
              and context["candidateId"] == candidate and context["strategy"] == args.strategy,
              "コード版と計測対象の対応が不一致")
        check(context["environment"]["affinity"] == task["affinity"], "CPU割当の不一致")
        if "sourceSha256" in context:
            check(context["sourceLog"] == log.name and context["sourceSha256"].lower() == digest, "測定終了時の生ログと不一致")
    if args.sql_trials:
        replay = None
        if "replayInputSha256" in context:
            request = (args.attempt / "sql-replay-input.json").read_bytes()
            check(hashlib.sha256(request).hexdigest() == context["replayInputSha256"].lower(), "再生入力の指紋が不一致")
            replay = json.loads(request)
        profiles, measured_context = sql_membership(data.decode("utf-8-sig"),
                                                    replay["trainingSeed"] if replay else args.training_seed, replay)
        used_files = set()
        for profile in profiles:
            for seed in profile["fixedComparisonsBySeed"].values():
                sample = seed.get("automatic")
                if not sample or not sample["profileFile"]:
                    continue
                filename = sample["profileFile"]
                check(filename.startswith("IntegerMembership-") and Path(filename).name == filename, "校正ファイル名が不正")
                payload = (args.attempt / filename).read_bytes()
                fingerprint = hashlib.sha256(payload).hexdigest()
                if replay:
                    check(fingerprint == replay["profileSha256"], "再生時の校正ファイルが元計測と異なります")
                check(fingerprint == context.get("profileSha256", {}).get(filename, "").lower(), "読込校正値の指紋が不一致")
                persisted = json.loads(payload)
                conditions = profile["conditions"]
                if "schemaVersion" in persisted:
                    check(persisted["schemaVersion"] == 1 and persisted["candidateId"] == candidate
                          and persisted["strategy"] == args.strategy and len(persisted["profiles"]) == 1,
                          "保存した校正データの種別が不一致")
                    checked = persisted["profiles"][0]
                    check(all(checked[k] == profile[k] for k in ("comparisonId","conditions","evidence","method","unit")) and
                          all(checked["fixedMedians"][k] == profile["fixedMedians"][k] for k in ("Linear","Hash")) and
                          persisted["codeVersion"]["databaseModuleVersionId"] == measured_context["codeVersion"]["databaseModuleVersionId"] and
                          all(persisted["environment"][k] == v for k,v in measured_context["environment"].items()) and
                          int(persisted["environment"]["affinity"],16) == int(task["affinity"],16), "校正データと元の計測が不一致")
                    sample["profileSha256"] = fingerprint
                    used_files.add(filename)
                    continue
                check(persisted["ComparisonId"] == profile["comparisonId"] and
                      persisted["DatabaseModuleVersionId"] == measured_context["codeVersion"]["databaseModuleVersionId"] and
                      int(task["affinity"], 16) == persisted["ProcessorAffinity"] and
                      persisted["LinearMilliseconds"] == profile["fixedMedians"]["Linear"] and
                      persisted["HashMilliseconds"] == profile["fixedMedians"]["Hash"] and
                      all(persisted[k] == conditions[k[0].lower()+k[1:]] for k in ("OuterRows","InnerRows","MemoryLimitBytes","MaximumQueryWorkers")) and
                      all(persisted[k] == measured_context["environment"][field] for k, field in
                          (("Runtime","runtime"),("OperatingSystemVersion","osVersion"),("ProcessorIdentifier","processorIdentifier"))),
                      "保存された校正値と固定方式の生ログが不一致")
                sample["profileSha256"] = fingerprint
                used_files.add(filename)
        check(used_files == set(context.get("profileSha256", {})), "校正ファイルと検証試行の対応が不一致")
        context = {"codeVersion": {**context.get("codeVersion", {}), **measured_context["codeVersion"]},
                   "environment": {**context.get("environment", {}), **measured_context["environment"]}}
        context["environment"]["affinity"] = task.get("affinity")
    else:
        profiles = generate(data.decode("utf-8-sig"), task["id"])
    report = {
        "schemaVersion": 1, "candidateId": candidate, "strategy": args.strategy, "runId": task["id"],
        "affinity": task.get("affinity"), "startedAt": task["creationUtc"],
        "codeVersion": context.get("codeVersion"), "environment": context.get("environment"),
        "sourceLog": str(log.resolve()), "sourceSha256": digest,
        "profiles": profiles,
    }
    if args.sql_trials and replay:
        report["replayOf"] = replay["sourceRunId"]
    if args.sql_replay:
        report = sql_replay(report, data, args.attempt, args.sql_replay)
    elif args.array_replay:
        failed = [r for r in json.loads(data) if (r.get("Performance") or {}).get("Failed")]
        check(failed and all(r.get("FailureInputs") for r in failed), "保存された不合格入力がありません")
        report = {"schemaVersion": 1, "candidateId": candidate, "executionId": task["id"],
                  "codeVersion": report["codeVersion"], "sourceSha256": digest, "results": failed}
    sys.stdout.reconfigure(encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2, allow_nan=False))


if __name__ == "__main__":
    main()
