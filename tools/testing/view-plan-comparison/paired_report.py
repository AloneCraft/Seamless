"""Compare arms within the same iteration on the same generated store."""
import argparse
import json
import re
import statistics
from pathlib import Path

def summarize(path,name="dbo.vAssocSeqLineItems"):
    samples, matches = {}, {}
    storage, sql_io, sql_cost, scan_io = {}, {}, {}, {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        if (configured:=re.search(r" storage table=(\S+) log-buffer-bytes=(\d+) index-buckets=\d+ page-bytes=(\d+)",line)):
            table,buffer_bytes,page_bytes=configured.groups()
            storage[table]={"bufferBytes":int(buffer_bytes),"pageBytes":int(page_bytes)}
        if (stats:=re.match(r"^\S+ (\S+) sql iteration=(\d+) Table '([^']+)'\. (.*)",line)) and stats[1]==name:
            _,iteration,table,values=stats.groups()
            read_counts={key:int(value) for key,value in re.findall(
                r"(?:^|, )((?:lob )?(?:logical|physical|read-ahead) reads) (\d+)",values)}
            sql_io.setdefault(int(iteration),[]).append({"table":table,**read_counts})
        if (timing:=re.match(r"^\S+ (\S+) sql iteration=(\d+) +SQL Server Execution Times: +CPU time = (\d+) ms, +elapsed time = (\d+) ms",line)) and timing[1]==name:
            _,iteration,cpu_ms,elapsed_ms=timing.groups()
            sql_cost.setdefault(int(iteration),[]).append({"cpuMs":int(cpu_ms),"elapsedMs":int(elapsed_ms)})
        if (diagnostic:=re.match(r"^\S+ (\S+) native-scan-io (.*)",line)):
            view,values=diagnostic.groups()
            if view==name or view.startswith(name+"."):
                arm="current" if view==name else view.removeprefix(name+".")
                scan_io.setdefault(arm,[]).append({
                    key:float(value) if "." in value else int(value)
                    for key,value in re.findall(r"(\S+)=([.\d]+)",values)
                })
        m=re.match(r"^\S+ (\S+) (sql|native) iteration=(\d+) ms=([.\d]+).*? rows=(\d+)",line)
        if m:
            view,engine,iteration,ms,rows=m.groups()
            if not (view==name or view.startswith(name+".")):
                continue
            arm="sql" if engine=="sql" else view.removeprefix(name+".")
            bucket=samples.setdefault(arm,{})
            if int(iteration) in bucket:
                raise ValueError(f"Repeated observation {arm} {iteration}")
            bucket[int(iteration)]={"ms":float(ms),"rows":int(rows)}
            for raw,key in (("cpu-ms","cpuMs"),("allocated-bytes","allocatedBytes"),("working-set-bytes","workingSetBytes")):
                found=re.search(r" "+raw+r"=([\d.]+)",line)
                if found:
                    bucket[int(iteration)][key]=float(found[1])
        m=re.match(r"^\S+ (\S+) comparison .*?equal=(True|False) sql-rows=(\d+) native-rows=(\d+)",line)
        if m:
            view=m[1]
            matches["current" if view==name else view.removeprefix(name+".")]=m[2]=="True" and m[3]==m[4]
    metrics={}
    paired={}
    for arm,obs in samples.items():
        steady=[v for k,v in sorted(obs.items()) if k]
        metrics[arm]={k:{"median":statistics.median(data),"min":min(data),"max":max(data)}
            for k in ("ms","cpuMs","allocatedBytes","workingSetBytes") if (data:=[v[k] for v in steady if k in v])}
        if arm not in ("current","sql") and "current" in samples:
            common=sorted((set(obs)&set(samples["current"]))-{0})
            if not common:continue
            differences=[obs[i]["ms"]-samples["current"][i]["ms"] for i in common]
            paired[arm]={"iterations":common,"differencesMs":differences,"medianMs":statistics.median(differences),
                        "faster":sum(d<0 for d in differences),
                        "medianMsByIterationParity":{
                            str(parity):statistics.median(values) for parity in (0,1)
                            if (values:=[delta for iteration,delta in zip(common,differences) if iteration%2==parity])
                        }}
    eligible=False
    if "fixed" in paired:
        fixed=paired["fixed"]
        blocks=fixed["medianMsByIterationParity"]
        eligible=(len(fixed["iterations"])>=6 and len(blocks)==2 and all(matches.get(k) for k in ("current","fixed"))
                  and all(median<0 for median in blocks.values()))
    return dict(source=str(path),samples=samples,metrics=metrics,fullMultiset=matches,paired=paired,
                fixedFasterInBothOrders=eligible,sqlPageStatistics=sql_io,sqlExecutionTimes=sql_cost,
                nativeScanDiagnostics=scan_io,nativeStorageConfiguration=storage)

if __name__=="__main__":
    cli=argparse.ArgumentParser()
    cli.add_argument("log",type=Path)
    cli.add_argument("result",type=Path)
    a=cli.parse_args()
    result=summarize(a.log)
    a.result.write_text(json.dumps(result,indent=2),encoding="utf-8")
    print(json.dumps({"metrics":result["metrics"],"pairs":result["paired"],"calibrationGate":result["fixedFasterInBothOrders"]}))
