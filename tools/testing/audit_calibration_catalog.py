"""正本から読み出した候補・戦略とWorkerのJSON全行を照合する。"""

import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import re
from urllib.parse import unquote, urlsplit


LINK = re.compile(r"\[[^\]\n]+\]\(([^)\n]+)\)")
REVIEW_HEADING = "### 校正候補の横断レビュー登録"
REVIEW_DECISIONS = {"同じ実装を再利用", "共通部分を抽出", "専用経路を維持", "静的に確定", "追加比較が必要"}
PROGRESS_HEADING = "### 戦略別の到達工程と再開地点"
PROGRESS_STAGES = ("definition", "comparator", "measurement", "profile", "product", "runtime", "regression")
PROGRESS_STATES = {"確認": "Verified", "一部": "Partial", "未完了": "Incomplete", "適用外": "NotApplicable"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def review_links(value, pattern):
    ids = [item.strip() for item in value.split(",")]
    require(all(re.fullmatch(pattern, item) for item in ids) and len(set(ids)) == len(ids),
            f"横断レビューの対応IDが不正 {value}")
    return ids


def audit_reviews(ledger, section, candidates, registry, required_reviews):
    start = f"{REVIEW_HEADING}\n"
    require(section.count(start) == 1, "横断レビューの見出しが欠落または重複")
    body = section.split(start, 1)[1].split("\n### ", 1)[0]
    block = re.search(r"^```tsv\n(.+?)\n```\s*$", body, re.M | re.S)
    require(block, "横断レビューの登録表が欠落または空")
    reviews, owners = {}, set()
    by_candidate = {item: [] for item in candidates}
    by_strategy = {item: [] for item in registry}
    for line in block[1].splitlines():
        cells = [cell.strip() for cell in line.split("\t")]
        require(len(cells) == 11 and all(cells), f"横断レビューの列が不正 {line}")
        mechanism, owner, candidate_ids, strategy_ids, sites, trace, decision, reuse, conditions, next_check, evidence = cells
        require(mechanism.casefold() not in reviews and owner not in owners, f"同一機構の重複登録 {mechanism}")
        require(decision in REVIEW_DECISIONS, f"共用判断が不明 {mechanism}")
        applications = sites.split("／")
        require(all(applications) and len(set(applications)) == len(applications), f"適用箇所が不正 {mechanism}")
        candidate_ids = review_links(candidate_ids, r"[0-9]{2}[a-z]*")
        require(set(candidate_ids) <= candidates.keys(), f"未知の候補ID {mechanism}")
        strategy_reason = strategy_ids[2:] if strategy_ids.startswith("— ") else None
        strategy_ids = [] if strategy_reason else review_links(strategy_ids, r"D[0-9]{2}")
        for ident in strategy_ids:
            require(ident in registry and registry[ident][-1] != "—" and
                    set(candidate_ids).intersection(registry[ident][-1].split(",")),
                    f"戦略と候補の対応が欠落 {mechanism} {ident}")
            by_strategy[ident].append(mechanism)
        links = LINK.findall(evidence)
        require(links, f"証跡リンクが欠落 {mechanism}")
        for link in links:
            target = urlsplit(link)
            if not target.scheme and target.path:
                require((ledger.parent / unquote(target.path)).is_file(), f"証跡ファイルが欠落 {mechanism} {link}")
        for ident in candidate_ids:
            by_candidate[ident].append(mechanism)
        owners.add(owner)
        reviews[mechanism.casefold()] = dict(mechanism=mechanism, owner=owner, candidates=candidate_ids,
                                             strategies=strategy_ids, strategyReason=strategy_reason, applications=applications,
                                             trace=trace, decision=decision, reuse=reuse, conditions=conditions,
                                             nextCheck=next_check, evidence=links)
    for ident in required_reviews:
        require(by_candidate.get(ident), f"候補の横断レビューが欠落 {ident}")
    return list(reviews.values()), by_candidate, by_strategy


def linked_surfaces(ledger, links):
    surfaces = {name: [] for name in ("generator", "selector", "execution", "profile", "benchmark", "databaseEntry")}
    for link in sorted(set(links)):
        target = urlsplit(link)
        if target.scheme or not target.path:
            continue
        path = unquote(target.path)
        name = Path(path).name.casefold()
        available = (ledger.parent / path).is_file()
        observation = dict(path=link, available=available)
        if "/Generator/" in path or "/SqlTranslation/" in path:
            surfaces["generator"].append(observation)
        if "strategy" in name or "placement" in name or "decision" in name or "binder" in name:
            surfaces["selector"].append(observation)
        if path.startswith("../../Seamless/") and path.endswith(".cs"):
            surfaces["execution"].append(observation)
        if "profile" in name or "calibration" in name:
            surfaces["profile"].append(observation)
        if "/Benchmark/" in path or path.startswith("../../bin/") or "/tools/testing/" in path:
            surfaces["benchmark"].append(observation)
        if name.startswith(("databasequery", "sqlqueryengine", "querybinder", "sqlbinder", "publishedcalibrationtarget")):
            surfaces["databaseEntry"].append(observation)
    return surfaces


def audit_progress(ledger, section, strategies_by_candidate):
    progress = {}
    heading = f"{PROGRESS_HEADING}\n"
    if heading not in section:
        return progress
    require(section.count(heading) == 1, "到達工程表の見出しが重複しています。")
    body = section.split(heading, 1)[1].split("\n### ", 1)[0]
    for line in body.splitlines():
        if not line.startswith("|"):
            continue
        cells = [cell.strip() for cell in line.split("|")]
        candidate = cells[1]
        if candidate in {"候補ID", "---"}:
            continue
        require(re.fullmatch(r"[0-9]{2}[a-z]*", candidate), f"到達工程の候補IDが不正 {candidate}")
        require(len(cells) == 14 and not cells[-1] and all(cells[1:-1]), f"到達工程の列が不正 {line}")
        strategy, details = cells[2], cells[3:-1]
        require(strategy in strategies_by_candidate.get(candidate, []), f"到達工程の対応が不明 {candidate} {strategy}")
        bucket = progress.setdefault(candidate, {})
        require(strategy not in bucket, f"到達工程の重複 {candidate} {strategy}")
        stages = {}
        for stage, field in zip(PROGRESS_STAGES, details[:len(PROGRESS_STAGES)], strict=True):
            status, _, basis = field.partition(" ")
            require(status in PROGRESS_STATES and basis, f"到達工程の状態または根拠が不明 {candidate} {stage}")
            if status in {"確認", "一部"}:
                paths = LINK.findall(basis)
                require(paths, f"到達工程の証跡がありません {candidate} {stage}")
                for path in paths:
                    target = urlsplit(path)
                    require(not target.scheme and target.path and (ledger.parent / unquote(target.path)).is_file(),
                            f"到達工程の証跡がありません {candidate} {path}")
            stages[stage] = dict(status=PROGRESS_STATES[status], basis=basis)
        last, next_step, condition = details[len(PROGRESS_STAGES):]
        bucket[strategy] = dict(stages=stages, lastObservation=last, nextAction=next_step, prerequisite=condition)
    require(progress, "到達工程表に登録がありません。")
    return progress


def verify_worker_progress(candidates, progress, required_progress):
    for ident in required_progress:
        require(ident in progress, f"正本に到達工程が登録されていません {ident}")
    has_progress = any("Progress" in item for item in candidates)
    if not has_progress:
        require(not required_progress, "Workerが到達工程を出力していません。")
        return False
    for item in candidates:
        expected = {
            strategy: {
                "Stages": {name: {"Status": stage["status"], "Basis": stage["basis"]}
                           for name, stage in record["stages"].items()},
                "LastObservation": record["lastObservation"], "NextAction": record["nextAction"],
                "Prerequisite": record["prerequisite"],
            }
            for strategy, record in progress.get(item["Id"], {}).items()
        }
        require(item.get("Progress") == expected, f"Workerの到達工程または再開地点が不一致 {item['Id']}")
    return True


def audit(ledger, candidate_file, strategy_file, required_reviews=(), required_progress=()):
    data = ledger.read_bytes()
    document = data.decode("utf-8-sig").replace("\r\n", "\n")
    section = document.split("\n## 採否台帳", 1)[1].split("\n## ", 1)[0]
    rows = {}
    for line in section.splitlines():
        if re.match(r"^\d{2}[a-z]*\t", line):
            ident, _, decision, evidence = line.split("\t", 3)
            require(ident not in rows, f"候補IDの重複 {ident}")
            rows[ident] = decision.strip(), evidence.strip()
    candidates = json.loads(candidate_file.read_text(encoding="utf-8-sig"))
    require(len(candidates) == len(rows) and {item["Id"] for item in candidates} == rows.keys(), "候補の欠落または重複")
    for item in candidates:
        require((item["Decision"], item["Evidence"]) == rows[item["Id"]], f"採否または根拠が不一致 {item['Id']}")
    statuses = Counter()
    for decision, _ in rows.values():
        status = re.match("^(未判定|限定採用|保留|採用|見送り|校正不要)", decision)
        require(status, f"採否が不明 {decision}")
        statuses[status[0]] += 1

    strategies = json.loads(strategy_file.read_text(encoding="utf-8-sig"))
    registry = {}
    for line in document.splitlines():
        if re.match(r"^\| D\d{2} \|", line):
            ident, name, implementation, measurements, scope, stem, links = [cell.strip() for cell in line.strip("|").split("|")]
            require(ident not in registry, f"戦略IDの重複 {ident}")
            registry[ident] = name, implementation, measurements, scope, stem, links
    require(len(strategies) == len(registry) and {s["Id"] for s in strategies} == registry.keys(), "戦略の欠落または重複")
    by_candidate = {ident: [] for ident in rows}
    reserved, unmapped, stems = [], [], {}
    for item in strategies:
        ident = item["Id"]
        name, implementation, measurements, scope, stem, links = registry[ident]
        ids = [] if links == "—" else links.split(",")
        require(ids == item["CandidateIds"] and len(set(ids)) == len(ids), f"対応候補が不一致 {ident}")
        require([item["Name"], item["Implementation"], item["Measurements"]] == [name, implementation, measurements],
                f"戦略の定義が不一致 {ident}")
        expected = scope
        if ids:
            expected += " / " + "、".join(key + " " + rows[key][0] for key in ids)
        require(item["Decision"] == expected, f"候補の正本と戦略の採否が不一致 {ident}")
        for key in ids:
            by_candidate[key].append(ident)
        if stem == "—":
            require(item["EnglishStem"] is None and name == "未割当" and not ids, f"未割当の定義が不正 {ident}")
            reserved.append(ident)
        else:
            require(item["EnglishStem"] == stem and stem not in stems.values(), f"語幹が不一致または重複 {ident}")
            stems[ident] = stem
            if not ids:
                unmapped.append(ident)
    reviews, candidate_reviews, strategy_reviews = audit_reviews(ledger, section, rows, registry, required_reviews)
    for item in candidates:
        require(item.get("ReviewMechanisms") == candidate_reviews[item["Id"]], f"CLIの候補レビューが不一致 {item['Id']}")
    for item in strategies:
        require(item.get("ReviewMechanisms") == strategy_reviews[item["Id"]], f"CLIの戦略レビューが不一致 {item['Id']}")
    progress = audit_progress(ledger, section, by_candidate)
    worker_progress_verified = verify_worker_progress(candidates, progress, required_progress)
    mapped_pairs = [(candidate, strategy) for candidate, strategy_ids in by_candidate.items()
                    for strategy in strategy_ids]
    missing_pairs = [dict(candidateId=candidate, strategyId=strategy) for candidate, strategy in mapped_pairs
                     if strategy not in progress.get(candidate, {})]
    inventory = {}
    for ident, (decision, evidence) in rows.items():
        links = LINK.findall(evidence)
        strategy_ids = by_candidate[ident]
        strategy_links = [link for key in strategy_ids for cell in registry[key][1:3] for link in LINK.findall(cell)]
        inventory[ident] = dict(strategies=strategy_ids, reviews=candidate_reviews[ident], ledgerLinks=links,
                                progress=progress.get(ident, {}),
                                linkedSurfaces=linked_surfaces(ledger, links + strategy_links),
                                mappingStatus=("Mapped" if strategy_ids else "CalibrationNotApplicable"
                                               if decision.startswith("校正不要") else "Unresolved"))
    strategy_inventory = {
        ident: dict(name=name, candidates=[] if links == "—" else links.split(","), reviews=strategy_reviews[ident],
                    mappingStatus="Reserved" if stem == "—" else "Unresolved" if links == "—" else "Mapped",
                    linkedSurfaces=linked_surfaces(ledger, LINK.findall(implementation) + LINK.findall(measurements)))
        for ident, (name, implementation, measurements, _, stem, links) in registry.items()
    }
    return {"ledgerSha256": hashlib.sha256(data).hexdigest(), "candidateCount": len(rows), "decisions": dict(statuses),
            "strategyCount": len(registry), "definedStems": stems, "reservedStrategyIds": reserved,
            "strategiesWithoutCandidate": unmapped, "candidatesWithoutStrategyId": [k for k, v in by_candidate.items() if not v],
            "strategiesByCandidate": {k: v for k, v in by_candidate.items() if v}, "candidateInventory": inventory,
            "candidatesWithoutStageTracking": [key for key in rows if key not in progress],
            "mappedCandidateStrategyPairCount": len(mapped_pairs),
            "trackedCandidateStrategyPairCount": len(mapped_pairs) - len(missing_pairs),
            "mappedCandidateStrategyPairsWithoutStageTracking": missing_pairs,
            "workerStageTrackingVerified": worker_progress_verified,
            "strategyInventory": strategy_inventory,
            "reviewMechanismCount": len(reviews), "reviewApplicationCount": sum(len(item["applications"]) for item in reviews),
            "reviews": reviews, "candidatesWithoutReview": [key for key, ids in candidate_reviews.items() if not ids]}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("ledger", "candidates", "strategies", "output"):
        parser.add_argument(name, type=Path)
    parser.add_argument("--require-review", action="append", default=[], metavar="候補ID")
    parser.add_argument("--require-progress", action="append", default=[], metavar="候補ID")
    args = parser.parse_args()
    report = audit(args.ledger, args.candidates, args.strategies, args.require_review, args.require_progress)
    args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(report["candidateCount"], report["strategyCount"], len(report["definedStems"]), len(report["candidatesWithoutStrategyId"]))
