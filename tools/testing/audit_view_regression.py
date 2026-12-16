"""標準サンプルの比較ログを、既存の全件比較で登録された DB 名と対象名に照合する。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import re
from datetime import datetime, timezone


COMPARISON = re.compile(
    r"^\S+ (.+?) comparison ms=\S+ equal=(True|False) sql-rows=(\d+) native-rows=(\d+)$"
)


def audit(reference, run, attempt, product_manifest=None):
    with reference.open(encoding="utf-8-sig", newline="") as source:
        expected = {}
        for row in csv.DictReader(source):
            key = (row["database"], row["query"])
            if key in expected or row["workload"] not in ("base-table", "view"):
                raise ValueError(f"基準表の対象が不正 {key}")
            expected[key] = (row["workload"], int(row["rows"]))
    db_names = sorted({db for db, _ in expected})
    kinds = [kind for kind, _ in expected.values()]
    if (len(db_names), kinds.count("view"), kinds.count("base-table")) != (14, 145, 15):
        raise ValueError("基準表には標準14 DB・145ビュー・15基表が必要です")

    start = json.loads((attempt / "process-start.json").read_text(encoding="utf-8-sig"))["Task"]
    receipt_path = attempt / "receipt.json"
    receipt = json.loads(receipt_path.read_text(encoding="utf-8-sig")) if receipt_path.exists() else None
    if receipt and receipt["Task"]["id"] != start["id"]:
        raise ValueError("開始記録と終端記録の実行IDが異なります")
    observed = {}
    problems = []
    runner = (attempt / "stdout.log").read_text(encoding="utf-8-sig")
    groups = set(re.findall(r"^0::/[^\r\n]+/([^/\r\n]+)/native$", runner, re.MULTILINE))
    manifest_hash = None
    if receipt:
        task = receipt["Task"]
        if receipt.get("Outcome") != "Passed" or ("status" in task and task["status"] != "Passed"):
            problems.append("実行の終了判定が合格ではありません")
        if type(task.get("exitCode")) is not int or task["exitCode"] != 0:
            problems.append("終了コードが整数の0ではありません")
        if len(groups) != 1:
            problems.append("実行元の専用cgroupを確認できません")
        if product_manifest is not None:
            manifest_hash = hashlib.sha256(product_manifest.read_bytes()).hexdigest()
            copied = run / "product.sha256"
            if not copied.is_file() or hashlib.sha256(copied.read_bytes()).hexdigest() != manifest_hash:
                problems.append("準備時と実行時の固定製品一覧が一致しません")
        else:
            passed = re.findall(r"^view-multiset passed database=([^\r\n]+)$", runner, re.MULTILINE)
            if sorted(passed) != db_names:
                problems.append("実行元の14 DB終了記録を確認できません")
    for path in sorted(run.glob("*/native-query-performance-*/measurements.txt")):
        db = path.parent.parent.name
        if receipt and len(groups) == 1:
            driver_path = path.parent.parent / ("driver.log" if product_manifest is not None else "driver.stdout.log")
            expected_tail = "/" + next(iter(groups)) + "/run/" + path.relative_to(run).as_posix()
            if not driver_path.is_file() or not any(
                line.endswith(expected_tail) for line in driver_path.read_text(encoding="utf-8-sig").splitlines()
            ):
                problems.append(f"実行元とドライバーの測定ログが一致しません {db} {path.name}")
        lines = path.read_text(encoding="utf-8-sig").splitlines()
        if not lines or not lines[0].endswith(" database name=" + db):
            problems.append(f"DB名を確認できません {path}")
        for line in lines:
            if " comparison ms=" not in line:
                continue
            result = COMPARISON.fullmatch(line)
            if not result:
                problems.append(f"比較行を解釈できません {db} {line}")
                continue
            name, equal, sql, native = result.groups()
            key = (db, name)
            if key in observed or key not in expected:
                problems.append(f"対象の重複または未登録 {db} {name}")
            observed[key] = {
                "database": db, "name": name, "equal": equal == "True", "sqlRows": int(sql),
                "nativeRows": int(native), "log": str(path.relative_to(run)),
            }
    summary = {}
    for kind in ("view", "base-table"):
        keys = {key for key, value in expected.items() if value[0] == kind}
        missing = keys - observed.keys()
        different = [key for key in sorted(keys - missing) if not (
            observed[key]["equal"] and observed[key]["sqlRows"] == observed[key]["nativeRows"] == expected[key][1]
        )]
        summary[kind] = {"expected": len(keys), "exact": len(keys) - len(missing) - len(different),
                         "missing": sorted(missing), "different": different}
    complete = bool(receipt and not problems and
                    all(not value["missing"] and not value["different"] for value in summary.values()))
    return {"runId": start["id"], "affinity": start.get("affinity"), "observedAt": datetime.now(timezone.utc).isoformat(),
            "terminalOutcome": receipt.get("Outcome") if receipt else None, "complete": complete,
            "reference": str(reference.resolve()), "referenceSha256": hashlib.sha256(reference.read_bytes()).hexdigest(),
            "runDirectory": str(run.resolve()), "productManifestSha256": manifest_hash, "summary": summary, "problems": problems,
            "comparisons": list(observed.values())}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("reference", "run", "attempt", "output"):
        parser.add_argument(name, type=Path)
    parser.add_argument("--product-manifest", type=Path)
    args = parser.parse_args()
    report = audit(args.reference, args.run, args.attempt, args.product_manifest)
    args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print({kind: (row["exact"], row["expected"]) for kind, row in report["summary"].items()},
          "terminal=", report["terminalOutcome"], "problems=", len(report["problems"]))
    raise SystemExit(0 if report["complete"] else 1)
