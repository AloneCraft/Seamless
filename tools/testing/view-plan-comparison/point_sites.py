"""Find checked integer primary-key join opportunities in actual generated translations."""
import json
import re
import hashlib
from pathlib import Path
from operators import physical
from access import inventory

JOIN=re.compile(r"\.(?P<join>JoinPairs|LeftJoinPairs)\(q\.Database\.(?P<schema>\w+)\.(?P<table>\w+),\s*(?P<left>l\d+=>\(int\?\)\(l\d+(?:\.Item[12])*\?*\.\w+\)),\s*(?P<right>r\d+)=>\(int\?\)\((?P=right)\.(?P<column>\w+)\)\)")
ATTR=re.compile(r'ImportedDatabaseView\("([^"]+)","([^"]+)"\)')
OBJ=re.compile(r'ImportedDatabaseObject\("([^"]+)","([^"]+)"')
COL=re.compile(r'ImportedDatabaseColumn\("([^"]+)",[^\n]+\n\s*public partial int (\w+)\{get;\}')
def inspect(evidence,sql):
    results={}
    for cat in evidence.glob("*/native-query-performance-*/catalog.json"):
        db=cat.parent.parent.name
        tables=inventory(cat)
        source=cat.parent/"sources"
        bindings={}
        table_names={}
        for f in (source/"Tables").glob("*/*.cs"):
            text=f.read_text(encoding="utf-8-sig")
            obj=OBJ.search(text)
            if not obj:continue
            table_names[(f.parent.name,f.stem)]=".".join(obj.groups())
            table=tables.get(obj.groups())
            if not table:continue
            pk=table["PrimaryKey"]
            pcols=[c["Name"] for c in pk["Columns"]] if pk else []
            for orig,member in COL.findall(text):
                if [orig]==pcols:
                    bindings[(f.parent.name,f.stem,member)]=(*obj.groups(),orig)
        views=source/"Queries/Views.cs"
        if not views.exists():continue
        lines=views.read_text(encoding="utf-8-sig").splitlines()
        for i,line in enumerate(lines):
            attr=ATTR.search(line)
            if not attr:continue
            schema,name=attr.groups()
            key=schema+"."+name
            path=sql/db/key/"forced.sqlplan"
            if not path.is_file():continue
            stages=physical(path)
            body=lines[i+1].strip()
            lead=re.search(r"q\.Database\.(\w+)\.(\w+)\.(?:Left)?JoinPairs\(",body)
            entry=dict(database=db,view=key,line=i+2,source=str(views),expected=body,
                       alias="PlanCompare"+hashlib.sha256(key.encode()).hexdigest()[:12],
                       leading=table_names.get(lead.groups()) if lead else None,sites=[])
            for m in JOIN.finditer(lines[i+1]):
                b=bindings.get((m["schema"],m["table"],m["column"]))
                if not b:continue
                schema,table,col=b
                accesses=[s for s in stages if any(a.get("Schema")=="["+schema+"]" and a.get("Table")=="["+table+"]" for a in s["access"])]
                matching=[s for s in accesses if "Seek" in s["physical"] and any(
                    key["comparison"]=="EQ" and any(c["Column"]==col and c["Table"]=="["+table+"]" for c in key["columns"])
                    for key in s["seekKeys"])]
                entry["sites"].append({"method":m["join"],"syntax":m.group(),"table":schema+"."+table,"key":col,
                    "schemaMember":m["schema"],"tableMember":m["table"],"probe":m["left"],
                    "build":m["right"]+"=>(int?)("+m["right"]+"."+m["column"]+")",
                    "sqlPointCandidate":len(accesses)==1 and len(matching)==1,"sqlNodes":[s["id"] for s in matching]})
            results[db+"."+key]=entry
    return results

if __name__=="__main__":
    import sys
    src,sql,dest=map(Path,sys.argv[1:])
    records=inspect(src,sql)
    dest.write_text(json.dumps(records,ensure_ascii=False,indent=1),encoding="utf-8")
    print(len(records),"views",sum(bool(r["sites"]) for r in records.values()),"with checked integer join sites",sum(any(s["sqlPointCandidate"] for s in r["sites"]) for r in records.values()),"with a corresponding SQL seek")
