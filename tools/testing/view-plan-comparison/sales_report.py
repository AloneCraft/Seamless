"""Report the existing-layout and supplemental-index trials independently."""
import json
import re
import statistics
from pathlib import Path

def stats(values):
    return dict(median=statistics.median(values),low=min(values),high=max(values))

def read(log):
    arms={}
    verified={}
    builds={}
    for line in log.read_text(encoding="utf-8-sig").splitlines():
        m=re.match(r"^\S+ Sales\.vSalesPerson\.(\w+) (sql|native) iteration=(\d+) ms=([\d.]+).*? rows=(\d+)",line)
        if m:
            arm=("sql-"+m[1]) if m[2]=="sql" else m[1]
            obs=dict(ms=float(m[4]),rows=int(m[5]))
            for k in ("cpu-ms","allocated-bytes","working-set-bytes"):
                v=re.search(r" "+k+r"=([\d.]+)",line)
                if v:obs[k]=float(v[1])
            if int(m[3]) in arms.setdefault(arm,{}):raise ValueError("Duplicate trial")
            arms[arm][int(m[3])]=obs
        m=re.match(r"^\S+ Sales\.vSalesPerson(?:\.(\w+))? comparison .*equal=(True|False) sql-rows=(\d+) native-rows=(\d+)",line)
        if m:verified[m[1] or "current"]=m[2]=="True" and m[3]==m[4]
        m=re.match(r"^\S+ Sales\.vSalesPerson\.(\w+) prefix iteration=(\d+) builds=(\d+) build-ms=([\d.]+) reserved-bytes=(\d+)",line)
        if m:builds.setdefault(m[1],{})[int(m[2])]=dict(count=int(m[3]),buildMs=float(m[4]),reservedBytes=int(m[5]))
    aggregate={a:{metric:stats([v[metric] for i,v in obs.items() if i and metric in v])
                  for metric in obs[0] if metric!="rows" and any(i for i in obs)}
               for a,obs in arms.items() if 0 in obs}
    pairs={}
    for baseline,candidate in (("current","fixed"),("existing","build"),("existing","reuse"),("build","reuse")):
        b,c=arms.get(baseline,{}),arms.get(candidate,{})
        overlap=sorted((b.keys()&c.keys())-{0})
        if not overlap:continue
        differences=[c[i]["ms"]-b[i]["ms"] for i in overlap]
        pairs[candidate+" vs "+baseline]={"iterations":overlap,"ms":differences,**stats(differences),"faster":sum(v<0 for v in differences)}
    return dict(source=str(log),fullValues=verified,samples=arms,steady=aggregate,paired=pairs,indexConstruction=builds)

if __name__=="__main__":
    import sys
    log,dest=map(Path,sys.argv[1:])
    result=read(log)
    dest.write_text(json.dumps(result,indent=2),encoding="utf-8")
    print(json.dumps(result["steady"]))
