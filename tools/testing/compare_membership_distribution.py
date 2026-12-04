"""候補11の固定入力対照を作成し、実行経路・全結果・定常6組を照合する。"""

import argparse
import base64
import hashlib
import json
import random
from pathlib import Path
from statistics import median

from export_calibration_evidence import sql_diagnostics


ROUTES = ("SqlPredicate", "Linear", "Hash", "Automatic")
RIGHT = {"duplicate": [3, 3], "distinct_collision": [3, 1], "distinct_no_collision": [3, 2]}
DIFFERENCES = (("Hash", "Linear"), ("Automatic", "Hash"), ("Automatic", "Linear"),
               ("Automatic", "SqlPredicate"))


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write(path, value):
    with path.open("x", encoding="utf-8") as output:
        json.dump(value, output, ensure_ascii=False, indent=2)
        output.write("\n")


def prepare(source, target):
    request = read(source)
    require(request["kind"] == "SqlMembershipReplay" and request["selectedRoute"] == "Hash",
            "観測元にはHashを選択したSQL再実行ファイルを指定してください。")
    require(all(len(case["outerValues"]) == 64 and len(case["innerValues"]) == 2
                for case in request["inputs"]), "観測元の比較形状が64×2ではありません。")
    inputs = []
    for block in range(3):
        order = list(range(64))
        random.Random(4321 + block).shuffle(order)
        conditions = [(hits, name) for hits in (16, 48) for name in RIGHT]
        rotation = block * 2
        conditions = conditions[rotation:] + conditions[:rotation]
        if block == 1:
            conditions.reverse()
        for index, (hits, name) in enumerate(conditions):
            values = [0] * 64
            for position in order[:hits]:
                values[position] = 3
            inputs.append({
                "comparisonId": f"distribution/{block + 1}/{name}/{hits}",
                "seed": 43210 + block * 10 + index,
                "outerValues": values,
                "innerValues": RIGHT[name],
                "expectedRows": hits,
            })
    request["kind"] = "SqlMembershipDistributionProbe"
    request["inputs"] = inputs
    request["derivedFromReplaySha256"] = hashlib.sha256(source.read_bytes()).hexdigest()
    write(target, request)


def summarize(request_path, raw_path, target):
    request = read(request_path)
    require(request["kind"] == "SqlMembershipDistributionProbe", "分布比較の入力を指定してください。")
    context = read(raw_path.parent / "run-context.json")
    receipt = read(raw_path.parent / "receipt.json")
    source_hash = hashlib.sha256(raw_path.read_bytes()).hexdigest()
    require(receipt["Outcome"] == "Passed" and context["runId"] == receipt["Task"]["id"]
            and context["sourceSha256"].lower() == source_hash, "実行の終了記録と生ログが一致しません。")
    expected_profile_hash = hashlib.sha256(base64.b64decode(request["profileBytes"], validate=True)).hexdigest()
    require(expected_profile_hash == request["profileSha256"].lower(), "入力の校正値の指紋が不一致です。")
    rows = [json.loads(line) for line in raw_path.read_text(encoding="utf-8-sig").splitlines()]
    diagnostics = sql_diagnostics(rows)
    measured_rows = [entry for entry in rows if entry["recordType"] != "diagnostic"]
    headers = [entry for entry in measured_rows if entry["recordType"] == "comparison"]
    require(len(headers) == len(request["inputs"]) == 18, "比較件数の不一致")
    require(len({row["runId"] for row in rows}) == 1 and len(measured_rows) == 18 * 29, "実行IDまたは試行件数の不一致")
    require(len({entry["trialId"] for entry in rows if entry["recordType"] == "trial"}) == 18 * 28,
            "試行IDの重複")
    details = []
    blocks = {}
    for case, header in zip(request["inputs"], headers, strict=True):
        require(header["sourceComparisonId"] == case["comparisonId"] and header["seed"] == case["seed"]
                and header["outerValues"] == case["outerValues"] and header["innerValues"] == case["innerValues"]
                and header["expectedRows"] == case["expectedRows"]
                and header["trainingComparisonId"] == request["trainingComparisonId"]
                and header["distributionProbeOf"] == request["sourceRunId"]
                and header["timingBoundary"] == "PreparedExecuteToAllRows", f"比較入力の不一致 {case['comparisonId']}")
        profile = raw_path.parent / header["profileFile"]
        require(profile.parent == raw_path.parent and hashlib.sha256(profile.read_bytes()).hexdigest() == expected_profile_hash,
                "固定対照で使った校正値の指紋が不一致です。")
        trial_rows = [row for row in rows if row["recordType"] == "trial" and row["comparisonId"] == header["comparisonId"]]
        require(len(trial_rows) == 28, "各条件には初回1組と定常6組が必要です。")
        groups = []
        for iteration in range(-1, 6):
            trials = [row for row in trial_rows if row["iteration"] == iteration]
            group = {row["route"]: row for row in trials}
            require(len(trials) == len(ROUTES) and set(group) == set(ROUTES), "固定方式と自動の試行が不足しています。")
            if iteration >= 0:
                sql_position = 0 if iteration % 2 == 0 else -1
                require(trials[sql_position]["route"] == "SqlPredicate", "通常SQLの試行順が交互になっていません。")
            for route, row in group.items():
                expected_route = request["selectedRoute"] if route == "Automatic" else route
                require(row["actual"]["Executed"] == expected_route and row["actual"]["Selected"] == expected_route
                        and row["outputRows"] == case["expectedRows"], "実経路または取得行数の不一致")
            groups.append(group)
        def elapsed(group, route):
            return group[route]["elapsedMilliseconds"]
        _, block, right_shape, hit_text = case["comparisonId"].split("/")
        hits = int(hit_text)
        require(case["innerValues"] == RIGHT[right_shape] and hits == case["expectedRows"] in (16, 48)
                and set(case["outerValues"]) == {0, 3} and case["outerValues"].count(3) == hits,
                "比較に使うヒストグラムと右の構築値が定義と一致しません。")
        paired = {f"{left}Minus{right}": [elapsed(group, left) - elapsed(group, right) for group in groups[1:]]
                  for left, right in DIFFERENCES}
        details.append({
            "case": case["comparisonId"],
            "comparisonId": header["comparisonId"],
            "steadyPairs": 6,
            "pairedMedianMilliseconds": {name: median(values) for name, values in paired.items()},
            "pairedRangeMilliseconds": {name: [min(values), max(values)] for name, values in paired.items()},
            "medianLinearDelayPercentAgainstHash": median(
                100 * (elapsed(group, "Linear") / elapsed(group, "Hash") - 1) for group in groups[1:]
            ),
            "routes": {
                route: {
                    "firstElapsedMilliseconds": elapsed(groups[0], route),
                    "medianElapsedMilliseconds": median(elapsed(group, route) for group in groups[1:]),
                    "minimumElapsedMilliseconds": min(elapsed(group, route) for group in groups[1:]),
                    "maximumElapsedMilliseconds": max(elapsed(group, route) for group in groups[1:]),
                    "medianProcessCpuMilliseconds": median(group[route]["processCpuMilliseconds"] for group in groups[1:]),
                    "medianAllocatedBytes": median(group[route]["allocatedBytes"] for group in groups[1:]),
                    "reservedBytes": sorted({group[route]["actual"]["ReservedBytes"] for group in groups[1:]}),
                    "peakBudgetBytes": max(group[route]["peakBudgetBytes"] for group in groups[1:]),
                    "processLifetimePeakWorkingSetBytes": max(group[route]["processLifetimePeakWorkingSetBytes"] for group in groups[1:]),
                } for route in ROUTES
            },
        })
        if header["comparisonId"] in diagnostics:
            details[-1]["diagnostics"] = diagnostics[header["comparisonId"]]
        conditions = blocks.setdefault(block, {})
        require((right_shape, hits) not in conditions, "配置内の比較条件が重複しました。")
        conditions[right_shape, hits] = (case["outerValues"], details[-1]["pairedMedianMilliseconds"]["HashMinusLinear"])

    effects = []
    require(set(blocks) == {"1", "2", "3"}, "試験の配置が不足しています。")
    for block, conditions in blocks.items():
        require(len(conditions) == 6, "同じ配置で全6条件を測る必要があります。")
        for hits in (16, 48):
            values, baseline = conditions["duplicate", hits]
            for right_shape in ("distinct_collision", "distinct_no_collision"):
                candidate_values, candidate = conditions[right_shape, hits]
                require(values == candidate_values, "右だけを変える比較で左の行列が異なります。")
                effects.append({"block": block, "factor": "RightValues", "matches": hits,
                                "from": "duplicate", "to": right_shape, "changeInHashMinusLinearMilliseconds": candidate - baseline})
        for right_shape in RIGHT:
            lower, baseline = conditions[right_shape, 16]
            higher, candidate = conditions[right_shape, 48]
            require(all(a <= b for a, b in zip(lower, higher, strict=True)), "一致件数を増やす比較で一致行を削除しています。")
            effects.append({"block": block, "factor": "Matches", "rightShape": right_shape,
                            "from": 16, "to": 48, "changeInHashMinusLinearMilliseconds": candidate - baseline})
    write(target, {"runId": context["runId"], "trialRunId": headers[0]["runId"], "sourceRunId": request["sourceRunId"],
                   "trainingComparisonId": request["trainingComparisonId"], "profileSha256": expected_profile_hash,
                   "sourceLog": str(raw_path.resolve()), "sha256": source_hash, "environment": context["environment"],
                   "codeVersion": context["codeVersion"], "databaseModuleVersionId": headers[0]["codeVersion"],
                   "conditions": details, "withinBlockEffects": effects})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("prepare", "summarize"))
    parser.add_argument("source", type=Path)
    parser.add_argument("target", type=Path)
    parser.add_argument("--raw", type=Path)
    args = parser.parse_args()
    if args.mode == "prepare":
        prepare(args.source, args.target)
    else:
        if args.raw is None:
            parser.error("--raw が必要です。")
        summarize(args.source, args.raw, args.target)


if __name__ == "__main__":
    main()
