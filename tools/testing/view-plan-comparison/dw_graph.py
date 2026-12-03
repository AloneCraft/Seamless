"""Translate the observed inner-join tree for vDMPrep into an isolated generated view definition."""
import argparse
import hashlib
import json
import re
import xml.etree.ElementTree as ET
from pathlib import Path

N="{http://schemas.microsoft.com/sqlserver/2004/07/showplan}"
ORIGINAL=["FactInternetSales","DimDate","DimProduct","DimProductSubcategory","DimProductCategory","DimCustomer","DimGeography","DimSalesTerritory"]
# These are the seven equality predicates in the frozen SQL translation. No arbitrary SQL expression is evaluated.
EDGES=[("FactInternetSales","OrderDateKey","DimDate","DateKey"),("FactInternetSales","ProductKey","DimProduct","ProductKey"),
       ("DimProduct","ProductSubcategoryKey","DimProductSubcategory","ProductSubcategoryKey"),
       ("DimProductSubcategory","ProductCategoryKey","DimProductCategory","ProductCategoryKey"),
       ("FactInternetSales","CustomerKey","DimCustomer","CustomerKey"),("DimCustomer","GeographyKey","DimGeography","GeographyKey"),
       ("DimGeography","SalesTerritoryKey","DimSalesTerritory","SalesTerritoryKey")]

def build(source, plan, db):
    reference=next(l.strip() for l in source.splitlines() if "> vDMPrep=>" in l)
    canonical=reference.replace("AdventureWorksDW2016",db)
    before, sep, projection=canonical.partition(", x22=>")
    if not sep or ".JoinPairs(" not in before or not projection.endswith(");"):
        raise ValueError("Unexpected source projection")
    root=ET.parse(plan).find(f".//{N}StmtSimple/{N}QueryPlan/{N}RelOp")
    nodes=[]
    def visit(op):
        phys=op.get("PhysicalOp")
        kids=op.findall("./*/"+N+"RelOp")
        if phys=="Compute Scalar" and len(kids)==1:return visit(kids[0])
        if not kids:
            access=op.find("./*/"+N+"Object")
            if access is None or access.get("Schema")!="[dbo]":raise ValueError("Unknown source")
            name=access.get("Table").strip("[]")
            if name not in ORIGINAL or op.find("./*/"+N+"Predicate") is not None:raise ValueError("Unexpected leaf predicate")
            return "q.Database.dbo."+name,{name:""}
        if op.get("LogicalOp")!="Inner Join" or phys not in ("Hash Match","Nested Loops") or len(kids)!=2:
            raise ValueError("Unsupported operator "+phys)
        outer,inner=(kids[1],kids[0]) if phys=="Hash Match" else kids
        o,om=visit(outer)
        i,im=visit(inner)
        matches=[]
        for lt,lc,rt,rc in EDGES:
            if lt in om and rt in im:matches.append((lt,lc,rt,rc))
            if rt in om and lt in im:matches.append((rt,rc,lt,lc))
        if len(matches)!=1:raise ValueError("Ambiguous join key")
        lt,lc,rt,rc=matches[0]
        if phys=="Hash Match":
            for tag,tab,col in (("HashKeysBuild",rt,rc),("HashKeysProbe",lt,lc)):
                keys=op.findall("./*/"+N+tag+"/"+N+"ColumnReference")
                if len(keys)!=1 or keys[0].get("Table")!="["+tab+"]" or keys[0].get("Column")!=col:
                    raise ValueError("Hash keys differ from the roster")
        nodes.append({"id":op.get("NodeId"),"sql":phys,"native":"JoinPairs","probe":list(om),"build":list(im),"key":[lt,lc,rt,rc]})
        expr=o+".JoinPairs("+i+",l=>(int?)(l"+om[lt]+"."+lc+"),r=>(int?)(r"+im[rt]+"."+rc+"))"
        return expr,{**{t:".Item1"+p for t,p in om.items()},**{t:".Item2"+p for t,p in im.items()}}
    expr,paths=visit(root)
    if len(nodes)!=7 or set(paths)!=set(ORIGINAL):raise ValueError("Incomplete inner-join graph")
    old={".Item1"*7:ORIGINAL[0]}
    for pos,name in enumerate(ORIGINAL[1:],1):old[".Item1"*(7-pos)+".Item2"]=name
    def remap(m):return "x22"+paths[old[m[1]]]+"."
    proj,count=re.subn(r"x22((?:\.Item[12])+?)(?=\.(?!Item[12]\.))\.",remap,projection)
    if not count:raise ValueError("No projected outputs")
    alias="vDMPrepPlanComparison"
    new=canonical.split("=>",1)[0]+"=>global::Seamless.Database.SqlServer.Functions.SqlProjection.ProjectRows("+expr+", x22=>"+proj
    new=new.replace(".vDMPrep>", "."+alias+">").replace("> vDMPrep=>","> "+alias+"=>").replace(".vDMPrep(","."+alias+"(")
    return {"database":db,"view":"vDMPrep","alternate":alias,"expected":canonical,"replacement":new,"stages":nodes,
            "sqlPlanSha256":hashlib.sha256(plan.read_bytes()).hexdigest()}

if __name__=="__main__":
    cli=argparse.ArgumentParser()
    cli.add_argument("source",type=Path)
    cli.add_argument("sql",type=Path)
    cli.add_argument("output",type=Path)
    a=cli.parse_args()
    data=[]
    for p in sorted(a.sql.glob("AdventureWorksDW*/dbo.vDMPrep/forced.sqlplan")):
        try:
            data.append(build(a.source.read_text(encoding="utf-8-sig"),p,p.parent.parent.name))
        except ValueError as e:
            print(p.parent.parent.name,str(e))
    a.output.write_text(json.dumps(data,indent=2),encoding="utf-8")
    print("eligible databases",len(data))
