"""Identify SQL seeks that cannot be implemented by a point read of the imported primary key."""
import json
import xml.etree.ElementTree as ET
from pathlib import Path
from operators import N

def identifier(s):
    return s[1:-1].replace("]]","]") if s and s.startswith("[") and s.endswith("]") else s

def inventory(folder):
    by_table={}
    for schema in json.loads(folder.read_text(encoding="utf-8-sig")):
        for table in schema["tables"]:
            by_table[schema["Name"],table["Name"]]=table
    return by_table

def inspect(path, tables):
    rows=[]
    for op in ET.parse(path).getroot().iter(N+"RelOp"):
        if "Seek" not in op.get("PhysicalOp",""):continue
        index=op.find(N+"IndexScan")
        if index is None:continue
        obj=index.find(N+"Object")
        if obj is None:continue
        key=identifier(obj.get("Schema")),identifier(obj.get("Table"))
        table=tables.get(key)
        if table is None:continue
        pk=table["PrimaryKey"]
        captured=index.find(N+"SeekPredicates")
        if captured is None:continue
        conditions=[]
        for seek_keys in captured.iter(N+"SeekKeys"):
            cond=[]
            for part in seek_keys:
                cols=part.find(N+"RangeColumns")
                if cols is not None:
                    cond.append((part.get("ScanType"),[c.get("Column") for c in cols]))
            conditions.append(cond)
        pcols=[c["Name"] for c in pk["Columns"]] if pk else []
        if not conditions or not all(conditions):reason="探索条件の形が未対応"
        elif all(any(typ!="EQ" for typ,_ in parts) for parts in conditions):reason="範囲探索"
        elif not pcols:reason="対応する格納主キーなし"
        elif any(not set(pcols).issubset({c for typ,cols in parts if typ=="EQ" for c in cols}) for parts in conditions):
            reason="格納主キーの全列等値がそろわない"
        else:reason="全主キーの等値条件あり（SQL照合・NULL・型の証明が別途必要）"
        rows.append(dict(node=op.get("NodeId"),table=".".join(key),sqlIndex=identifier(obj.get("Index")),
                         primaryKey=pcols,seek=conditions,assessment=reason))
    return rows
