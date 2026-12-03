import json
import re
import statistics

def results(root, evidence):
    output={}
    if root is None:return output
    for path in root.glob("*/native-query-performance-*/measurements.txt"):
        db=path.parent.parent.name
        trials={}
        resource_samples={}
        for line in path.read_text(encoding="utf-8-sig").splitlines():
            m=re.match(r"^\S+ (.+?)\.site-(fixed|validation|cardinality)(?:\.(current|direct|manual|hash|measured|observed))? (native|sql) iteration=(\d+) ms=([\d.]+)",line)
            if m:
                view,block,mode,engine,index,ms=m.groups()
                samples=trials.setdefault(view,{}).setdefault(block,{}).setdefault(mode or engine,{})
                if int(index) in samples:raise ValueError("Duplicated comparison trial")
                samples[int(index)]=float(ms)
                metrics={}
                for name in ("cpu-ms","allocated-bytes","working-set-bytes","received-bytes","rows","columns"):
                    field=re.search(r" "+name+r"=([\d.]+)",line)
                    if field:metrics[name]=float(field[1])
                resource_samples.setdefault(view,{}).setdefault(block,{}).setdefault(mode or engine,{})[int(index)]=metrics
        for view,blocks in trials.items():
            key=db+"."+view
            info=evidence.get(key)
            if not info:continue
            label=info["alias"]
            files=list(path.parent.glob("*."+label+".jsonl"))
            checks={}
            for file in files:
                for line in file.read_text(encoding="utf-8-sig").splitlines():
                    row=json.loads(line)
                    if row["kind"]=="verification":checks[row["mode"]]=row
            aggregate={}
            for block,arms in blocks.items():
                aggregate[block]={}
                for arm,obs in arms.items():
                    if set(obs)!=set(range(9)):continue
                    raw=[obs[i] for i in range(1,9)]
                    metric=dict(ms=statistics.median(raw),min=min(raw),max=max(raw))
                    if arm not in ("sql","current") and set(arms.get("current",{}))==set(obs):
                        paired=[obs[i]-arms["current"][i] for i in range(1,9)]
                        metric.update(pairedMedian=statistics.median(paired),pairedMs=paired,faster=sum(t<0 for t in paired))
                    if arm in ("direct","manual") and set(arms.get("hash",{}))==set(obs):
                        against_hash=[obs[i]-arms["hash"][i] for i in range(1,9)]
                        metric.update(vsHashMedian=statistics.median(against_hash),vsHashMs=against_hash,
                                      fasterThanHash=sum(t<0 for t in against_hash))
                    aggregate[block][arm]=metric
            decisions={}
            for f in path.parent.glob("*."+label+".*.json"):
                if any("."+block+"." in f.name for block in ("fixed","validation","cardinality")):
                    parts=f.name.split(".")
                    decisions[".".join(parts[-3:-1])]=json.loads(f.read_text(encoding="utf-8-sig")).get("decisions",{})
            material={k:{s:decision["Route"] for s,decision in v.items()} for k,v in decisions.items()}
            fiscal=checks.get("measured",{}).get("qualified")
            routes=lambda k:material.get(k)
            alignment=None
            if routes("validation.direct") and routes("validation.measured"):
                alignment=routes("validation.direct")==routes("validation.measured")
            observation=next(path.parent.glob("*."+label+".probe-count.json"),None)
            actual=json.loads(observation.read_text(encoding="utf-8-sig"))["observed"] if observation else {}
            point_count=next(path.parent.glob("*."+label+".lookup-count.json"),None)
            lookups=json.loads(point_count.read_text(encoding="utf-8-sig"))["observed"] if point_count else {}
            diagnosis=[]
            direct=routes("validation.direct") or {}
            chosen=routes("validation.measured") or {}
            corrected=routes("cardinality.observed") or {}
            for site in sorted(direct.keys() | chosen.keys()):
                if direct.get(site)==chosen.get(site):continue
                estimate=decisions.get("validation.measured",{}).get(site,{})
                probe=actual.get(site,{})
                if not probe or site not in corrected:
                    result="実照合回数の単独対照は未取得"
                elif direct.get(site)==corrected[site]:
                    result="実照合回数に置き換えると指定方式を選択"
                else:
                    result="実照合回数に置き換えても方式が異なる"
                diagnosis.append(dict(site=site,direct=direct.get(site),measured=chosen.get(site),
                                      actualCountChoice=corrected.get(site),estimatedProbes=estimate.get("EstimatedProbes"),
                                      observed=probe,result=result))
            output[key]=dict(samples=blocks,resources=resource_samples[view],summary=aggregate,checks=checks,decisions=decisions,observedProbes=actual,observedLookups=lookups,
                             mismatches=diagnosis,
                             qualifiedOnFixed=fiscal,measuredChoseFixedSites=alignment,source=str(path))
    return output
