"""Create Sales.vSalesPerson test variants only for the verified integer and collation predicates."""
import argparse
import hashlib
import json
import re
from pathlib import Path
from operators import physical

EXPECTED="f5bae71f61661b256154bd8376ef031010ae9d801f4a6476779182d05a97ffb4"
old=["SalesPerson","Employee","Person_6007DB63","BusinessEntityAddress","Address","StateProvince","CountryRegion","SalesTerritory","EmailAddress","PersonPhone","PhoneNumberType"]
order=["SalesPerson","BusinessEntityAddress","Person_6007DB63","Address","Employee","StateProvince","CountryRegion","SalesTerritory","EmailAddress","PersonPhone","PhoneNumberType"]
edges={
    "BusinessEntityAddress":("Person","SalesPerson","BusinessEntityID","BusinessEntityID"),
    "Person_6007DB63":("Person","SalesPerson","BusinessEntityID","BusinessEntityID"),
    "Address":("Person","BusinessEntityAddress","AddressID","AddressID"),
    "Employee":("HumanResources","SalesPerson","BusinessEntityID","BusinessEntityID"),
    "StateProvince":("Person","Address","StateProvinceID","StateProvinceID"),
    "CountryRegion":("Person","StateProvince","CountryRegionCode","CountryRegionCode"),
    "SalesTerritory":("Sales","SalesPerson","TerritoryID","TerritoryID"),
    "EmailAddress":("Person","Person_6007DB63","BusinessEntityID","BusinessEntityID"),
    "PersonPhone":("Person","Person_6007DB63","BusinessEntityID","BusinessEntityID"),
    "PhoneNumberType":("Person","PersonPhone","PhoneNumberTypeID","PhoneNumberTypeID")
}
def path(depth, pos):
    return ".Item1"*(depth-pos)+(".Item2" if pos else "")
def create(source, xml, dest):
    raw=source.read_text(encoding="utf-8-sig")
    original=next(l.strip() for l in raw.splitlines() if "> vSalesPerson=>" in l)
    # This maps exactly the original ten equijoins, including three nullable right inputs and the country collation.
    digest=hashlib.sha256(original.encode()).hexdigest()
    if digest!=EXPECTED:
        raise ValueError("The frozen vSalesPerson expression changed")
    stages=physical(xml)
    leaves=[s["access"][0]["Table"].strip("[]") for s in stages if s["access"]]
    if leaves!=[n.split("_")[0] for n in order] or [s["physical"] for s in stages if s["children"]]!=["Nested Loops"]*10:
        raise ValueError("The forced SQL tree differs from the supported loops")
    origin="q.Database."
    old_vars={path(10,j):n for j,n in enumerate(old)}
    projection=original.split(", x31=>",1)[1]
    projection=re.sub(r"x31((?:\.Item[12])+)(?=[?.])",lambda m:"x31"+path(10,order.index(old_vars[m[1]])),projection)
    variants={}
    for use_prefix,alias in [(False,"vSalesPersonExistingPlan"),(True,"vSalesPersonWithPrefix")]:
        expr=origin+"Sales.SalesPerson"
        for depth,n in enumerate(order[1:]):
            schema,parent,l,r=edges[n]
            rt=origin+schema+"."+n
            left="l"+path(depth,order.index(parent))+("?." if parent=="PersonPhone" else ".")+l
            probe="static l=>(int?)("+left+")"
            if n=="CountryRegion":
                group='global::Seamless.Database.SqlServer.Functions.SqlCollation.Get("SQL_Latin1_General_CP1_CI_AS").GroupKey'
                expr+=".JoinPairs("+rt+",l=>"+group+"("+left+"),r=>"+group+"(r."+r+"))"
            elif n in ("Person_6007DB63","Address","Employee","StateProvince"):
                expr+=".PrimaryPairs("+rt+","+probe+",static id=>new global::AdventureWorks2017.Keys."+schema+"."+n+"(id))"
            elif n in ("SalesTerritory","PhoneNumberType"):
                expr+=".ScanLeftPairs("+rt+","+probe+",static r=>r."+r+")"
            elif use_prefix:
                name="PrefixPairs" if n=="BusinessEntityAddress" else "PrefixLeftPairs"
                expr+="."+name+"(global::SalesPrefixExperiment.Indexes.Open("+rt+",static r=>r."+r+"),"+probe+")"
            else:
                name="JoinPairs" if n=="BusinessEntityAddress" else "LeftJoinPairs"
                expr+="."+name+"("+rt+","+probe+",static r=>(int?)(r."+r+"))"
        header=original.split("=>",1)[0].replace("vSalesPerson",alias)
        variants[alias]=header+"=>global::Seamless.Database.SqlServer.Functions.SqlProjection.ProjectRows("+expr+", x31=>"+projection.replace(".vSalesPerson(","."+alias+"(")
    dest.write_text(json.dumps({"expected":original,"variants":variants,"sql":str(xml),"sqlSha256":hashlib.sha256(xml.read_bytes()).hexdigest()},indent=2),encoding="utf-8")
if __name__=="__main__":
    p=argparse.ArgumentParser()
    for n in ("source","sql","output"):p.add_argument(n,type=Path)
    a=p.parse_args()
    create(a.source,a.sql,a.output)
