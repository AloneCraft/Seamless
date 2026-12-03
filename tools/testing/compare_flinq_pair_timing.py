"""FLinqの2箇所の経路証跡と5方式の組内比較を照合する。"""

import argparse
import hashlib
import json
import math
from pathlib import Path
from statistics import median


MODES = ("Baseline", "CountOnly", "ProjectionOnly", "Both", "GeneratorDefault")
COUNTERS = ((0, 0), (1, 0), (0, 64), (1, 64), (1, 64))
PROOF = "IndependentFLinqExpansionPair"
TIMING = "IndependentFLinqExpansionPairTiming"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def audit_seed(proof, timing):
    expected = [value * 64 for value in proof["Input"]]
    require(len(expected) == 64 and proof["Input"] == timing["Input"] and
            proof["ExpectedRows"] == timing["ExpectedRows"] == expected,
            "経路確認と計測の入力または期待値が異なります。")
    checks = proof["Checks"]
    require(tuple(check["Name"] for check in checks) == MODES, "経路確認の方式が異なります。")
    for check, (count, projection) in zip(checks, COUNTERS, strict=True):
        require(check["Rows"] == check["Count"] == 64 and
                (check["CountCalls"], check["ProjectionCalls"]) == (count, projection) and
                check["CountRoute"] == ("Generated" if count else "System.Linq") and
                check["ProjectionRoute"] == ("Generated" if projection else "System.Linq"), "両箇所の実経路が異なります。")
    samples = timing["Samples"]
    require(timing["TimingBoundary"] == "CountAndProjectionToAllRows" and timing["SteadyRounds"] == 10,
            "計時境界または定常試行数が一致しません。")
    require(len(samples) == len({trial["TrialId"] for trial in samples}) == 55, "試行の不足または重複があります。")
    require(len({trial["Operations"] for trial in samples if trial["Round"] >= 0}) == 1,
            "固定方式間で反復数が異なります。")
    times = {mode: [] for mode in MODES}
    allocations = {mode: [] for mode in MODES}
    for round_index in range(-1, 10):
        trials = [trial for trial in samples if trial["Round"] == round_index]
        order = list(range(5))
        if round_index >= 0:
            order = [(round_index // 2 + position) % 5 for position in order]
            if round_index % 2:
                order.reverse()
        require([trial["Position"] for trial in trials] == list(range(5)) and
                [trial["Mode"] for trial in trials] == [MODES[index] for index in order], "試行順が一致しません。")
        for trial in trials:
            repeat = trial["Operations"]
            elapsed = trial["ElapsedMilliseconds"]
            require(repeat == 1 if round_index < 0 else repeat >= 4096, "反復数が不正です。")
            require(math.isfinite(elapsed) and elapsed > 0 and trial["ProcessCpuMilliseconds"] >= 0 and
                    trial["AllocatedBytes"] >= 0 and trial["ProcessLifetimePeakWorkingSetBytes"] > 0,
                    "計時、CPU、割り当て、ピークメモリの値が不正です。")
            if round_index >= 0:
                mode = trial["Mode"]
                times[mode].append(elapsed / repeat)
                allocations[mode].append(trial["AllocatedBytes"] / repeat)
    mode_summaries = timing["Summary"]
    require(tuple(value["Mode"] for value in mode_summaries) == MODES, "集計の方式が異なります。")
    differences = {}
    for values in mode_summaries:
        mode = values["Mode"]
        elapsed = times[mode]
        paired = [auto - fixed for auto, fixed in zip(times["GeneratorDefault"], elapsed, strict=True)]
        require(all(math.isclose(values[key], actual, rel_tol=1e-12, abs_tol=1e-12)
                    for key, actual in (("MedianMillisecondsPerOperation", median(elapsed)),
                                        ("MinimumMillisecondsPerOperation", min(elapsed)),
                                        ("MaximumMillisecondsPerOperation", max(elapsed)),
                                        ("DefaultMinusModeMedianMillisecondsPerOperation", median(paired)),
                                        ("MedianAllocatedBytesPerOperation", median(allocations[mode])))),
                f"生試行と集計が一致しません。 {mode}")
        differences[mode] = {"median": median(paired), "minimum": min(paired), "maximum": max(paired)}
    interaction = [both - projection - count + baseline for baseline, count, projection, both
                   in zip(*(times[mode] for mode in MODES[:4]), strict=True)]
    require(all(math.isclose(timing[key], actual, rel_tol=1e-12, abs_tol=1e-12)
                for key, actual in (("InteractionMedianMillisecondsPerOperation", median(interaction)),
                                    ("InteractionMinimumMillisecondsPerOperation", min(interaction)),
                                    ("InteractionMaximumMillisecondsPerOperation", max(interaction)))),
            "組み合わせによる追加差が一致しません。")
    return {
        "seed": timing["Seed"], "comparisonId": timing["ComparisonId"], "runtime": timing["Runtime"],
        "processorAffinity": timing["ProcessorAffinity"], "steadyRounds": timing["SteadyRounds"],
        "modes": mode_summaries, "defaultMinusModeMillisecondsPerOperation": differences,
        "interactionMillisecondsPerOperation": {
            "median": median(interaction), "minimum": min(interaction), "maximum": max(interaction)
        }
    }


def compare(source):
    receipt = json.loads((source.parent / "receipt.json").read_text(encoding="utf-8-sig"))
    require(receipt["Outcome"] == "Passed", "Workerの終了記録が合格ではありません。")
    raw = source.read_bytes()
    records = {}
    for line in raw.decode("utf-8-sig").splitlines():
        row = json.loads(line)
        require(row["Status"] == "Passed" and row["FallbackCount"] == 0, "結果または実経路の照合に失敗しました。")
        value = json.loads(row["Output"])
        require(value["SchemaVersion"] == 1, "証跡の形式が一致しません。")
        key = (value["Seed"], value["Kind"])
        require(key not in records, "同じケースの記録が重複しています。")
        records[key] = value
    seeds = (456, 789)
    require(set(records) == {(seed, kind) for seed in seeds for kind in (PROOF, TIMING)},
            "両シードの経路証跡または計測記録が不足しています。")
    versions = {records[seed, TIMING]["CodeVersion"] for seed in seeds}
    environments = {(records[seed, TIMING]["Runtime"], records[seed, TIMING]["ProcessorAffinity"]) for seed in seeds}
    require(len(versions) == len(environments) == 1, "2シードで生成コードの版か実行環境が異なります。")
    summaries = [audit_seed(records[seed, PROOF], records[seed, TIMING]) for seed in seeds]
    return {
        "schemaVersion": 1, "candidateId": "33g", "runId": receipt["Task"]["id"],
        "sourceLog": str(source.resolve()), "sourceSha256": hashlib.sha256(raw).hexdigest(),
        "codeVersion": versions.pop(), "seeds": summaries,
        "fixedModesFasterThanDefaultOnBothSeeds": [
            mode for mode in MODES[:-1] if all(
                row["defaultMinusModeMillisecondsPerOperation"][mode]["median"] > 0 for row in summaries)
        ]
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("target", type=Path)
    args = parser.parse_args()
    report = compare(args.source)
    with args.target.open("x", encoding="utf-8") as output:
        json.dump(report, output, ensure_ascii=False, indent=2)
        output.write("\n")


if __name__ == "__main__":
    main()
