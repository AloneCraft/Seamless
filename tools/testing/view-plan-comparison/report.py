"""Compare actual Showplans and join one-CPU measurements by database, schema and view."""
import argparse
import csv
import hashlib
import json
import re
import statistics
import xml.etree.ElementTree as ET
from pathlib import Path
from operators import physical
from paired_report import summarize
from access import inventory,inspect
from site_results import results as site_results
from sales_report import read as sales_report
from outcomes import summarize as count_outcomes

NS = "{http://schemas.microsoft.com/sqlserver/2004/07/showplan}"
# Keep physical operator properties, scalars, bindings and output columns.
# Exclude cardinality estimates, runtime values and compilation IDs from the shape.
OMIT = {"RunTimeInformation", "RunTimePartitionSummary", "Warnings", "MemoryFractions", "InternalInfo"}
DROP = {"NodeId", "AvgRowSize", "TableCardinality", "EstimatedTotalSubtreeCost", "StorageIndex",
        "ParameterCompiledValue", "ParameterRuntimeValue"}
def signature(el, expressions):
    name = el.tag.removeprefix(NS)
    if name in OMIT:
        return None
    attrs = []
    for k, v in sorted(el.attrib.items()):
        if k in DROP or k.startswith("Estimate"):
            continue
        if name == "ScalarOperator" and k == "ScalarString" and len(el):
            # Showplan supplies the bound scalar tree as children, including constants.
            continue
        if name == "ColumnReference" and k == "Column" and not el.get("Table") and re.fullmatch(r"Expr\d+", v):
            v = expressions.setdefault(v, f"computed#{len(expressions)}")
        attrs.append((k, v))
    return [name, attrs, [s for child in el if (s := signature(child, expressions)) is not None]]

def plan(path):
    doc = ET.parse(path)
    root = doc.find(f".//{NS}StmtSimple/{NS}QueryPlan/{NS}RelOp")
    if root is None:
        raise ValueError(f"No query root in {path}")
    nodes = []
    for op in root.iter(NS+"RelOp"):
        counters = op.findall(f"{NS}RunTimeInformation/{NS}RunTimeCountersPerThread")
        if not counters:
            rows = executions = None
        else:
            rows = sum(int(c.get("ActualRows", 0)) for c in counters)
            executions = sum(int(c.get("ActualExecutions", 0)) for c in counters)
        nodes.append([op.get("PhysicalOp"), op.get("LogicalOp"), rows, executions])
    tree = signature(root, {})
    serialized = json.dumps(tree, ensure_ascii=False, separators=(",", ":")).encode()
    return hashlib.sha256(serialized).hexdigest(), nodes, tree

def first_difference(left, right, path=""):
    path += "/" + left[0]
    if left[:2] != right[:2]:
        a, b = dict(left[1]), dict(right[1])
        return {"path":path,"operators":[left[0],right[0]],"attributes":{
            k:[a.get(k),b.get(k)] for k in sorted(set(a)|set(b)) if a.get(k)!=b.get(k)}}
    if len(left[2]) != len(right[2]):
        return {"path":path,"children":[len(left[2]),len(right[2])]}
    for i,(a,b) in enumerate(zip(left[2],right[2])):
        if a != b:
            return first_difference(a,b,f"{path}[{i}]")
    return None

def report(ref, sql, native, dest, paired=None, costed=None, evidence=None, graphs=None, io=None, sales_root=None, aligned=None, site_retry=None):
    dest.mkdir(parents=True, exist_ok=True)
    native_logs = {}
    storage = {}
    for path in native.glob("*/native-query-performance-*/measurements.txt"):
        db = path.parent.parent.name
        for line in path.read_text(encoding="utf-8-sig").splitlines():
            m = re.match(r"^\S+ storage table=(.+?) log-buffer-bytes=(\d+) index-buckets=\d+ page-bytes=(\d+)",line)
            if m:
                storage.setdefault(db,{})[m[1]]={"tableBufferBytes":int(m[2]),"pageBytes":int(m[3])}
            m = re.match(r"^\S+ (.+?) sql iteration=(\d+) ms=([.\d]+)",line)
            if m:
                native_logs.setdefault((db,m[1]),{"times":{},"log":str(path)}).setdefault("sql",{})[int(m[2])]=float(m[3])
            m = re.match(r"^\S+ (.+?) native iteration=(\d+) ms=([.\d]+)", line)
            if m:
                entry = native_logs.setdefault((db,m[1]), {"times": {}, "log": str(path)})
                if int(m[2]) in entry["times"]:
                    raise ValueError(f"Duplicate trial: {line}")
                entry["times"][int(m[2])] = float(m[3])
                for metric in ("cpu-ms","allocated-bytes","working-set-bytes"):
                    value = re.search(rf" {metric}=([\d.]+)",line)
                    if value:
                        entry.setdefault(metric,{})[int(m[2])]=float(value[1])
            m = re.match(r"^\S+ (.+?) comparison ms=\S+ equal=(True|False) sql-rows=(\d+) native-rows=(\d+)",line)
            if m:
                native_logs.setdefault((db,m[1]), {"times":{}, "log":str(path)})["match"] = m[2]=="True" and m[3]==m[4]
    rows, details = [], {}
    catalogs = {p.parent.parent.name:inventory(p) for p in evidence.glob("*/native-query-performance-*/catalog.json")} if evidence else {}
    graph_results = {}
    sales=None
    if sales_root or graphs:
        sales_logs=list((sales_root or graphs).glob(("AdventureWorks2017" if sales_root else "sales-prefix")+"/native-query-performance-*/measurements.txt"))
        if len(sales_logs)==1:
            sales=sales_report(sales_logs[0])
    from point_sites import inspect as inspect_join_sites
    site_roster=inspect_join_sites(evidence,sql) if evidence else {}
    (dest/"point-sites.json").write_text(json.dumps(site_roster,ensure_ascii=False,indent=1),encoding="utf-8")
    site_runs=site_results(io,site_roster)
    for key, result in site_results(site_retry,site_roster).items():
        if key in site_runs and site_runs[key]["checks"].get("direct",{}).get("Equal"):
            raise ValueError("Conflicting completed site comparisons for "+key)
        site_runs[key]=result
    aligned_runs=site_results(aligned,site_roster)
    graph_repeats={}
    fiscal_runs={}
    arm_io={}
    if aligned:
        for root in (aligned,aligned/"fiscal-validation"):
            for path in root.glob("*/native-query-performance-*/measurements.txt"):
                database=path.parent.parent.name
                for line in path.read_text(encoding="utf-8-sig").splitlines():
                    m=re.match(r"^\S+ (\S+)\.diagnostic\.(\w+) (native-scan-io|native-scan-cost) (.*)",line)
                    if m:
                        entry=arm_io.setdefault(database+"."+m[1],{}).setdefault(m[2],{"source":str(path)})
                        entry[m[3]]=dict(field.split("=",1) for field in m[4].split() if "=" in field)
        for path in (aligned/"repeat").glob("*/native-query-performance-*/measurements.txt"):
            graph_repeats[path.parent.parent.name]=summarize(path,"dbo.vDMPrep")
        for stage in ("training","validation"):
            for path in (aligned/("fiscal-"+stage)).glob("*/native-query-performance-*/measurements.txt"):
                entry=summarize(path)
                selection=path.with_name("plan-selection.json")
                if selection.exists():
                    entry["selection"]=json.loads(selection.read_text(encoding="utf-8-sig"))
                fiscal_runs.setdefault(path.parent.parent.name,{})[stage]=entry
    io_results={}
    if io:
        for path in io.glob("*/native-query-performance-*/measurements.txt"):
            view_io={}
            for line in path.read_text(encoding="utf-8-sig").splitlines():
                m=re.match(r"^\S+ (.+?) native-scan-io iterators=(\d+) device-page-reads=(\d+) device-page-read-bytes=(\d+) frame-wait-ms=([.\d]+)(?: sequential-iterators=(\d+))?",line)
                if m:
                    view_io[m[1]]=dict(iterators=int(m[2]),pageReads=int(m[3]),bytes=int(m[4]),frameWaitMs=float(m[5]),sequential=int(m[6] or 0),source=str(path))
                m=re.match(r"^\S+ (.+?) native-scan-cost .* completed=(True|False)",line)
                if m and m[1] in view_io:
                    view_io[m[1]]["completed"]=m[2]=="True"
                m=re.match(r"^\S+ (.+?) join-diagnostic status=(\S+)",line)
                if m:
                    view_io.setdefault(m[1],{})["joinCounterStatus"]=m[2]
            for counter_path in path.parent.glob("*.join-diagnostic.json"):
                view=counter_path.name.removesuffix(".join-diagnostic.json")
                counters=json.loads(counter_path.read_text(encoding="utf-8-sig"))
                view_io.setdefault(view,{})["joinCounterFile"]=str(counter_path)
                view_io[view]["joinStages"]=counters.get("stages",[])
            io_results[path.parent.parent.name]=view_io
    if graphs:
        for path in graphs.glob("*/native-query-performance-*/measurements.txt"):
            if path.parent.parent.name.startswith("AdventureWorksDW"):
                graph_results[path.parent.parent.name]=summarize(path,"dbo.vDMPrep")
    comparisons = {}
    for name, root in (("paired",paired),("validation",costed)):
        if root is None:
            continue
        files=list(root.glob("AdventureWorksDW2016/native-query-performance-*/measurements.txt"))
        if len(files)!=1:
            raise ValueError(f"Expected exactly one pilot store in {root}")
        comparisons[name]=summarize(files[0])
        selection=files[0].with_name("plan-selection.json")
        if selection.exists():
            comparisons[name]["selection"]=json.loads(selection.read_text())
    for db, schema, view in json.loads(ref.read_text(encoding="utf-8")):
        key = schema+"."+view
        folder = sql/db/key
        row = dict(database=db, view=key, sql_shape="", sql_runtime_counts="", sql_ms="", sql_min_ms="", sql_max_ms="",
                   sql_rows="",sql_fixed_vs_natural_values="",sql_measurement="",native_ms="",native_min_ms="",native_max_ms="",
                   concurrent_block_sql_ms="",native_cpu_ms="",native_allocated_bytes="",native_vs_natural_values="",
                   direct_ms="",direct_block_sql_ms="",direct_values="",manual_ms="",measured_ms="",sql_error="",
                   fixed_plan_status="SeamlessDBの指定経路は未検証",native_sql_delta_ms="",fixed_paired_delta_ms="",
                   primary_evidence="",native_source="",sql_seek_tables="",sql_realized_operators="",
                   sql_total_logical_pages="",sql_total_physical_pages="",sql_total_readahead_pages="",
                   key_access_difference="",runtime_native_page_reads="未取得",runtime_native_prefetch="未取得",
                   native_frame_read_bytes="",native_frame_wait_ms="",native_sequential_scans="")
        row.update(eligible_integer_join_sites="",sql_matching_seek_sites="",matched_site_routes="",site_direct_ms="",
                   site_manual_ms="",site_measured_ms="",site_direct_paired_delta_ms="",site_passed_speed_screen="",
                   graph_repeat_sql_ms="",graph_repeat_current_ms="",graph_repeat_fixed_ms="",graph_repeat_paired_delta_ms="",
                   additional_index_build_and_read_ms="",additional_index_reuse_ms="",native_sql_ratio="",
                   native_working_set_after_read_bytes="",sql_plan_cpu_ms="",sql_plan_granted_kib="",sql_plan_used_grant_kib="",
                   sql_plan_spill_warnings="",sql_indexed_view="",sql_input_residency="",existing_layout_constraint="",
                   sql_steady_server_cpu_ms="",sql_steady_server_cpu_min_ms="",sql_steady_server_cpu_max_ms="",
                   native_cpu_min_ms="",native_cpu_max_ms="",native_allocated_min_bytes="",native_allocated_max_bytes="",
                   native_join_diagnostic="",native_join_counters_file="",site_mismatch_evidence="",
                   site_hash_control_ms="",site_direct_vs_hash_ms="",aligned_graph_hash_ms="",aligned_graph_lookup_ms="",
                   aligned_graph_manual_ms="",aligned_graph_measured_ms="",aligned_graph_actual_probes="",
                   compared_plan_elements="",unverified_plan_elements="")
        aligned_result=aligned_runs.get(db+"."+key)
        if aligned_result:
            for arm,block,field in (("hash","fixed","aligned_graph_hash_ms"),("direct","fixed","aligned_graph_lookup_ms"),
                                    ("manual","fixed","aligned_graph_manual_ms"),("measured","validation","aligned_graph_measured_ms")):
                if aligned_result["checks"].get(arm,{}).get("Equal"):
                    row[field]=aligned_result["summary"][block][arm]["ms"]
            observed=aligned_result["observedProbes"]
            if len(observed)==1:
                row["aligned_graph_actual_probes"]=next(iter(observed.values()))["Rows"]
        described=site_roster.get(db+"."+key)
        if described is not None:
            row["eligible_integer_join_sites"]=len(described["sites"])
            row["sql_matching_seek_sites"]=sum(s["sqlPointCandidate"] for s in described["sites"])
        sr=site_runs.get(db+"."+key)
        if sr:
            for mode,block in (("direct","fixed"),("manual","fixed"),("measured","validation")):
                valid=sr["checks"].get(mode,{})
                metric=sr["summary"].get(block,{}).get(mode,{})
                if valid.get("Equal") and valid["ExpectedRows"]==valid["ActualRows"] and metric:
                    row["site_"+mode+"_ms"]=metric["ms"]
                    if mode=="direct":
                        row["site_direct_paired_delta_ms"]=metric["pairedMedian"]
                        if sr["checks"].get("hash",{}).get("Equal"):
                            row["site_hash_control_ms"]=sr["summary"]["fixed"]["hash"]["ms"]
                            row["site_direct_vs_hash_ms"]=metric.get("vsHashMedian","")
                        row["fixed_plan_status"]="一部照合（整数主キーの結合箇所を指定）"
            row["matched_site_routes"]=sr["measuredChoseFixedSites"]
            row["site_passed_speed_screen"]=sr["qualifiedOnFixed"]
            row["site_mismatch_evidence"]=" / ".join(d["site"]+" "+d["result"] for d in sr["mismatches"])
        if sales and db=="AdventureWorks2017" and key=="Sales.vSalesPerson":
            for arm,col in (("build","additional_index_build_and_read_ms"),("reuse","additional_index_reuse_ms")):
                if sales["fullValues"].get(arm) and arm in sales["steady"]:
                    row[col]=sales["steady"][arm]["ms"]["median"]
            if sales["fullValues"].get("fixed"):
                row.update(direct_ms=sales["steady"]["fixed"]["ms"]["median"],direct_values=True,
                           direct_block_sql_ms=sales["steady"]["sql-main"]["ms"]["median"],
                           fixed_paired_delta_ms=sales["paired"]["fixed vs current"]["median"],
                           fixed_plan_status="一部一致（既存配置、結合順と4箇所の主キー探索）")
        if (folder/"forced.sqlplan").exists():
            natural, before, tree_before = plan(folder/"natural.sqlplan")
            forced, after, tree_after = plan(folder/"forced.sqlplan")
            row.update(sql_shape="一致" if natural==forced else "要照合",
                       sql_runtime_counts="一致" if before==after else "要照合")
            details[db+"."+key] = dict(natural=natural, forced=forced, before=before, after=after,
                                       first_difference=first_difference(tree_before,tree_after),evidence=str(folder))
            stages=physical(folder/"forced.sqlplan")
            details[db+"."+key]["stages"]=stages
            query_plan=ET.parse(folder/"forced.sqlplan").find(f".//{NS}StmtSimple/{NS}QueryPlan")
            cpu=query_plan.find(NS+"QueryTimeStats")
            grant=query_plan.find(NS+"MemoryGrantInfo")
            if cpu is not None:row["sql_plan_cpu_ms"]=cpu.get("CpuTime","")
            if grant is not None:
                row["sql_plan_granted_kib"]=grant.get("GrantedMemory","")
                row["sql_plan_used_grant_kib"]=grant.get("MaxUsedMemory","")
            row["sql_plan_spill_warnings"]=len(list(query_plan.iter(NS+"SpillToTempDb")))
            row["sql_indexed_view"]=" / ".join(a["Table"] for s in stages for a in s["access"] if a.get("IndexKind")=="ViewClustered")
            if row["sql_indexed_view"]:
                row["existing_layout_constraint"]="SQLは保存済みの索引付きビューを読む。既存配置のSeamlessDBはビューを基表へ展開する"
            row["sql_seek_tables"]=" / ".join(dict.fromkeys(a["Table"] for s in stages if "Seek" in s["physical"] for a in s["access"]))
            row["sql_realized_operators"]=" / ".join(dict.fromkeys(s["physical"] for s in stages))
            if db in catalogs:
                access=inspect(folder/"forced.sqlplan",catalogs[db])
                details[db+"."+key]["seekComparison"]=access
                row["key_access_difference"]=" / ".join(a["table"]+" "+a["assessment"] for a in access)
                gaps=[a for a in access if a["assessment"] in ("範囲探索","格納主キーの全列等値がそろわない","対応する格納主キーなし")]
                if gaps and not row["existing_layout_constraint"]:
                    row["existing_layout_constraint"]="SQLの探索を既存ハッシュ主キーで直接表現できない箇所 "+", ".join(dict.fromkeys(a["table"] for a in gaps))
        if (folder/"comparison.json").exists():
            check=json.loads((folder/"comparison.json").read_text(encoding="utf-8-sig"))
            row["sql_fixed_vs_natural_values"]=check["Equal"] and check["ExpectedRows"]==check["ActualRows"]
        if (folder/"trials.jsonl").exists():
            times = [json.loads(l) for l in (folder/"trials.jsonl").read_text(encoding="utf-8-sig").splitlines()]
            if [r["iteration"] for r in times]==list(range(7)):
                steady=[r["ms"] for r in times[1:]]
                row.update(sql_ms=round(statistics.median(steady),3),sql_min_ms=min(steady),sql_max_ms=max(steady),
                           sql_rows=times[-1]["rows"],sql_measurement="セッション内固定" if (folder/"comparison.json").exists() else "XML再送込み参考値")
                for column,counter in (("sql_total_logical_pages","logical reads"),("sql_total_physical_pages","physical reads"),
                                       ("sql_total_readahead_pages","read-ahead reads")):
                    pages=[]
                    for trial in times[1:]:
                        raw=" ".join(trial.get("statistics",[]))
                        values=re.findall(r"(?<!, lob )(?<!lob )(?<!server )\b"+counter+r" (\d+)",raw,re.I)
                        if values:pages.append(sum(map(int,values)))
                    if len(pages)==6:row[column]=statistics.median(pages)
                observations=[]
                server_cpu=[]
                for trial in times[1:]:
                    raw=" ".join(trial.get("statistics",[]))
                    # The last execution record is the enclosing EXEC; inner SELECT is included.
                    cpu_samples=re.findall(r"SQL Server Execution Times:\s*CPU time\s*=\s*(\d+) ms",raw,re.I)
                    if cpu_samples:server_cpu.append(int(cpu_samples[-1]))
                    physical_counts=re.findall(r"\bphysical reads (\d+)",raw,re.I)
                    prefetch_counts=re.findall(r"\bread-ahead reads (\d+)",raw,re.I)
                    if physical_counts and prefetch_counts:
                        observations.append(any(int(v)>0 for v in physical_counts+prefetch_counts))
                if len(observations)==6:
                    row["sql_input_residency"]=f"定常6回中、物理読込または先読みあり{sum(observations)}回"
                if len(server_cpu)==6:
                    row.update(sql_steady_server_cpu_ms=statistics.median(server_cpu),
                               sql_steady_server_cpu_min_ms=min(server_cpu),sql_steady_server_cpu_max_ms=max(server_cpu))
        if (folder/"error.txt").exists():
            row["sql_error"] = (folder/"error.txt").read_text(encoding="utf-8-sig").splitlines()[0]
        nat = native_logs.get((db,key),{})
        if set(nat.get("times",{}))==set(range(7)):
            steady=[nat["times"][i] for i in range(1,7)]
            row.update(native_ms=round(statistics.median(steady),3),native_min_ms=min(steady),native_max_ms=max(steady))
        row["native_vs_natural_values"]=nat.get("match","")
        def steady_median(entry, metric):
            values=entry.get(metric,{})
            return round(statistics.median(values[i] for i in range(1,7)),3) if set(range(1,7))<=values.keys() else ""
        row.update(concurrent_block_sql_ms=steady_median(nat,"sql"),native_cpu_ms=steady_median(nat,"cpu-ms"),
                   native_allocated_bytes=steady_median(nat,"allocated-bytes"),
                   native_working_set_after_read_bytes=steady_median(nat,"working-set-bytes"))
        for metric,low,high in (("cpu-ms","native_cpu_min_ms","native_cpu_max_ms"),
                                ("allocated-bytes","native_allocated_min_bytes","native_allocated_max_bytes")):
            trials=nat.get(metric,{})
            if all(i in trials for i in range(1,7)):
                samples=[trials[i] for i in range(1,7)]
                row[low],row[high]=min(samples),max(samples)
        if nat:
            row["primary_evidence"]=nat["log"]
            snippet=Path(nat["log"]).with_name(key+".flinq.cs")
            row["native_source"]=str(snippet) if snippet.exists() else "最終ループ抜粋未取得"
        if row["native_ms"]!="" and row["concurrent_block_sql_ms"]!="":
            row["native_sql_delta_ms"]=round(row["native_ms"]-row["concurrent_block_sql_ms"],3)
            if row["concurrent_block_sql_ms"]>0:
                row["native_sql_ratio"]=round(row["native_ms"]/row["concurrent_block_sql_ms"],3)
        diag=io_results.get(db,{}).get(key,{})
        row["native_join_diagnostic"]=diag.get("joinCounterStatus","未取得")
        row["native_join_counters_file"]=diag.get("joinCounterFile","")
        if diag.get("completed") and diag["iterators"]>0:
            row.update(runtime_native_page_reads=diag["pageReads"],native_frame_read_bytes=diag["bytes"],
                       native_frame_wait_ms=diag["frameWaitMs"],native_sequential_scans=diag["sequential"])
            if diag["sequential"]>0:
                row["runtime_native_prefetch"]="ログ順走査を観測。Log.Scan の既定は2ページ。先読み発行件数は未取得"
        if key=="dbo.vAssocSeqLineItems" and (db=="AdventureWorksDW2016" or db in fiscal_runs):
            fiscal_blocks=comparisons if db=="AdventureWorksDW2016" else fiscal_runs[db]
            direct=native_logs.get(("direct-lineitems",key),{}) if db=="AdventureWorksDW2016" else {}
            row.update(direct_ms=steady_median(direct,"times"),direct_block_sql_ms=steady_median(direct,"sql"),
                       direct_values=direct.get("match",""))
            if row["direct_values"] is True:
                row["fixed_plan_status"]="一部一致（日付述語・7結合の順序を固定、保持列幅は異なる）"
            for label in ("paired","training","validation"):
                if label not in fiscal_blocks:continue
                block=fiscal_blocks[label]
                for arm,col in (("fixed","direct_ms"),("manual","manual_ms"),("measured","measured_ms")):
                    if block["fullMultiset"].get(arm):
                        row[col]=block["metrics"][arm]["ms"]["median"]
                if block["fullMultiset"].get("fixed"):
                    row["direct_values"]=True
                    row["fixed_plan_status"]="一部一致（日付述語・7結合の順序を固定、保持列幅は異なる）"
                    if any(s["physical"]=="Merge Join" for s in details[db+"."+key]["stages"]):
                        row["fixed_plan_status"]="一部一致（日付述語・7結合の順序を固定。SQLの顧客マージ結合・ソートと保持列幅に差）"
                    row["direct_block_sql_ms"]=block["metrics"]["sql"]["ms"]["median"]
                    row["fixed_paired_delta_ms"]=block["paired"]["fixed"]["medianMs"]
        if key=="dbo.vDMPrep" and db in graph_results:
            g=graph_results[db]
            if g["fullMultiset"].get("fixed"):
                row.update(direct_ms=g["metrics"]["fixed"]["ms"]["median"],direct_values=True,
                           direct_block_sql_ms=g["metrics"]["sql"]["ms"]["median"],
                           fixed_paired_delta_ms=g["paired"]["fixed"]["medianMs"],
                           fixed_plan_status="一部一致（7結合の木とハッシュ構築側を指定。入れ子探索と保持列幅は異なる）")
        if key=="dbo.vDMPrep" and db in graph_repeats:
            repeat=graph_repeats[db]
            if all(repeat["fullMultiset"].get(arm) for arm in ("current","fixed")):
                for arm in ("sql","current","fixed"):
                    row["graph_repeat_"+arm+"_ms"]=repeat["metrics"][arm]["ms"]["median"]
                row["graph_repeat_paired_delta_ms"]=repeat["paired"]["fixed"]["medianMs"]
        if row["sql_indexed_view"]:
            row["fixed_plan_status"]="既存配置では物理計画の固定不能（索引付きビュー）"
        if row["site_direct_ms"]!="":
            row["compared_plan_elements"]="カタログで単一整数主キー等値を証明した結合の探索・ハッシュ"
        if row["direct_values"] is True:
            row["compared_plan_elements"]=" / ".join(filter(None,(row["compared_plan_elements"],row["fixed_plan_status"])))
        if row["native_vs_natural_values"] and described and (db,key) in (
            ("WideWorldImporters","Website.VehicleTemperatures"),("Northwind","dbo.Current Product List")):
            row["compared_plan_elements"]="現行生成式とSQL実計画で単表全走査と射影を確認"
            row["fixed_plan_status"]="現行で取得形状が一致（単表、別固定試行なし）"
        if row["existing_layout_constraint"]:
            row["unverified_plan_elements"]=row["existing_layout_constraint"]
        elif described and "XmlFunctions." in described["expected"]:
            row["unverified_plan_elements"]="生成式のXML処理はXmlFunctionsを呼ぶ。XML展開・値取得の内部をSQLの物理演算に合わせる指定は未実装"
        elif described and ".dbo.vDMPrep." in described["expected"] and key!="dbo.vAssocSeqLineItems":
            row["unverified_plan_elements"]="依存ビューvDMPrepの上に残る述語・集約・重複除去のうち、このビューでSQLに現れる処理位置は未固定: "+row["sql_realized_operators"]
        elif not row["compared_plan_elements"]:
            row["unverified_plan_elements"]="SQLに含まれる演算の固定試行なし: "+row["sql_realized_operators"]
        else:
            row["unverified_plan_elements"]="全演算・列保持幅・物理アクセスの完全一致は未立証"
        rows.append(row)
    if len(rows)!=145:
        raise ValueError("Incomplete roster")
    with (dest/"views.csv").open("w",encoding="utf-8-sig",newline="") as out:
        writer=csv.DictWriter(out,fieldnames=rows[0])
        writer.writeheader()
        writer.writerows(rows)
    (dest/"sql-operators.json").write_text(json.dumps(details,ensure_ascii=False,indent=1),encoding="utf-8")
    (dest/"native-storage.json").write_text(json.dumps(storage,ensure_ascii=False,indent=1),encoding="utf-8")
    (dest/"paired.json").write_text(json.dumps(comparisons,ensure_ascii=False,indent=1),encoding="utf-8")
    (dest/"dw-paired.json").write_text(json.dumps(graph_results,ensure_ascii=False,indent=1),encoding="utf-8")
    (dest/"native-io.json").write_text(json.dumps(io_results,ensure_ascii=False,indent=1),encoding="utf-8")
    (dest/"site-comparisons.json").write_text(json.dumps(site_runs,ensure_ascii=False,indent=1),encoding="utf-8")
    if aligned is not None:
        (dest/"aligned-category.json").write_text(json.dumps(aligned_runs,ensure_ascii=False,indent=1),encoding="utf-8")
        (dest/"dw-repeat.json").write_text(json.dumps(graph_repeats,ensure_ascii=False,indent=1),encoding="utf-8")
        (dest/"fiscal-families.json").write_text(json.dumps(fiscal_runs,ensure_ascii=False,indent=1),encoding="utf-8")
        (dest/"arm-scan-io.json").write_text(json.dumps(arm_io,ensure_ascii=False,indent=1),encoding="utf-8")
    (dest/"outcomes.json").write_text(json.dumps(count_outcomes(rows,comparisons,graph_results,sales,site_runs,fiscal_runs),
                                                ensure_ascii=False,indent=1),encoding="utf-8")
    if sales:
        (dest/"sales-prefix.json").write_text(json.dumps(sales,ensure_ascii=False,indent=1),encoding="utf-8")
    print("views",len(rows),"forced",sum(r["sql_ms"]!="" for r in rows),"native",sum(r["native_ms"]!="" for r in rows),"errors",sum(bool(r["sql_error"]) for r in rows))

if __name__=="__main__":
    p=argparse.ArgumentParser()
    for arg in ("inventory","sql","native","dest"):
        p.add_argument(arg,type=Path)
    for arg in ("--paired","--costed","--evidence","--graphs","--io","--sales","--aligned","--site-retry"):
        p.add_argument(arg,type=Path)
    a=p.parse_args()
    report(a.inventory,a.sql,a.native,a.dest,a.paired,a.costed,a.evidence,a.graphs,a.io,a.sales,a.aligned,a.site_retry)
