"""Prepare the dedicated fixture rows for the workbook without mixing them into the standard 145 views."""
import argparse
import json
from pathlib import Path


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def duration(view, engine):
    return view["steady"][engine]["ms"]["median"]


def row(view, arm, status, source):
    return [
        view["view"], view["candidate"], duration(view, "sql"), duration(view, "native"),
        "一致" if view["sameRowsAndValues"] else "不一致", arm, status, str(source),
    ]


def collect(baselines, experiments):
    latest = {}
    compatibility = {}
    for path in baselines:
        for name, result in read(path)["views"].items():
            if result.get("steady"):
                latest[name] = result, path
            if result.get("compatibility"):
                compatibility[name] = result, path
    rows = [row(view, "専用基準", "未採用", path) for view, path in latest.values()]
    for name, (view,path) in compatibility.items():
        if name not in latest:
            rows.append([name,view["candidate"],None,None,"未実行",
                         view["compatibility"][0].get("Code"),"通常取り込み未対応",str(path)])
    for path in experiments:
        study=read(path)
        adoption=study.get("comparison",{})
        for arm, result in study.get("arms",study).items():
            arm_label = {
                "disabled": "無効", "enabled": "有効",
                "disabled-repeat": "無効（反転）", "enabled-repeat": "有効（反転）",
                "automatic": "実測校正による自動選択", "automatic-repeat": "自動選択（反転）",
            }.get(arm, arm)
            for view in result["views"].values():
                if not view.get("steady"):
                    continue
                decisions=view.get("runtimeDecisions") or {}
                routes=", ".join(dict.fromkeys(d["ActualRoute"] for d in decisions.get("Decisions",[])))
                if routes:
                    label=arm_label + f" / {routes}"
                elif "runtimeDecisions" in view:
                    label=arm_label + " / 経路未記録"
                else:
                    label=arm_label
                status="既定への適用なし"
                if arm.startswith("automatic"):
                    evidence=adoption.get(view["view"],{})
                    if not evidence.get("completeAndEqual"):
                        status="全比較の照合未確定"
                    else:
                        coverage=evidence.get("automaticSiteCoverage",{}).get(arm,{})
                        fixed_sites=coverage.get("fixedPrimaryKeySites",[])
                        calibrated_sites=coverage.get("fixedSitesUsingCalibratedPrimaryKey",[])
                        if fixed_sites:
                            label+=f" / 校正主キー探索 {len(calibrated_sites)}/{len(fixed_sites)} 箇所"
                        if evidence.get("automaticPrimaryKeyFasterInBothBlocks"):
                            status="全指定箇所で自動主キー探索・両ブロック短縮"
                        elif coverage.get("missingFixedSites"):
                            status="一部の実経路が未記録"
                        elif calibrated_sites and len(calibrated_sites)<len(fixed_sites):
                            status="一部の箇所で自動主キー探索"
                        elif routes:
                            status="自動選択の実経路を確認"
                rows.append(row(view,label,status,path))
    lookup=[]
    for path in experiments:
        study=read(path)
        study=study.get("arms",study)
        if "automatic" in study:
            continue
        before=study.get("disabled",{}).get("views",{})
        after=study.get("enabled",{}).get("views",{})
        if not {"dbo.InnerPointSmallInput","dbo.InnerPointBoundaryInput","dbo.InnerLookupAll"} <= after.keys():
            continue
        for count,name in ((64,"dbo.InnerPointSmallInput"),(8192,"dbo.InnerPointBoundaryInput"),
                           (32768,"dbo.InnerLookupAll")):
            if before[name].get("steady") and after[name].get("steady"):
                lookup.append([str(count)+"行",duration(after[name],"sql"),
                               duration(before[name],"native"),duration(after[name],"native")])
    chart = []
    for before, after in (
        ("dbo.ExistsMembership","dbo.ExistsMembershipDistinctKeys"),
        ("dbo.CorrelatedAggregate","dbo.CorrelatedAggregatePrecomputed"),
    ):
        if before in latest and after in latest:
            source, _ = latest[before]
            candidate, _ = latest[after]
            chart.append([before.removeprefix("dbo."), duration(source,"sql"), duration(source,"native"),
                          duration(candidate,"native"), "同値SQLの別ブロック"])
    return {"rows":rows,"charts":chart,"lookup":lookup}


def confirmed_priority(suppliers, fiscal):
    sources = (
        ("WideWorldImporters", "Website.Suppliers", "16", read(suppliers), suppliers),
        ("AdventureWorksDW2016", "dbo.vAssocSeqLineItems", "26",
         read(fiscal)["AdventureWorksDW2016"]["study"], fiscal),
    )
    rows = []
    for database, view, candidate, report, path in sources:
        comparison = report["comparison"][view]
        if not comparison["completeAndEqual"]:
            raise ValueError(f"Incomplete comparison for {database}/{view}")
        for label, suffix in (("順方向", ""), ("反転", "-repeat")):
            for name, arm in (("校正無効","disabled"),("直接固定","enabled"),("自動校正","automatic")):
                evidence=report["arms"][arm+suffix]["views"][view]
                metrics=evidence["steady"]
                rows.append([
                    database,view,candidate,label,name,duration(evidence,"sql"),duration(evidence,"native"),
                    metrics["native"]["cpu-ms"]["median"],metrics["native"]["allocated-bytes"]["median"],
                    evidence["samples"]["native"]["8"]["rows"],str(path),
                ])
    return rows


if __name__ == "__main__":
    cli=argparse.ArgumentParser()
    cli.add_argument("output", type=Path)
    cli.add_argument("--baseline", type=Path, action="append", required=True)
    cli.add_argument("--experiment", type=Path, action="append", default=[])
    args=cli.parse_args()
    payload=collect(args.baseline,args.experiment)
    if args.priority_suppliers:
        payload["confirmedPriority"]=confirmed_priority(args.priority_suppliers,args.priority_fiscal)
    args.output.write_text(json.dumps(payload,ensure_ascii=False,indent=2),encoding="utf-8")
