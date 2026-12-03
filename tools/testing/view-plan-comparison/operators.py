"""Describe each SQL operator at its own level, excluding descendant operator properties."""
import xml.etree.ElementTree as ET

N = "{http://schemas.microsoft.com/sqlserver/2004/07/showplan}"

def physical(path):
    root = ET.parse(path).find(f".//{N}StmtSimple/{N}QueryPlan/{N}RelOp")
    if root is None:
        raise ValueError(f"No query root in {path}")
    stages = []

    def walk(op, parent=None, input_number=None):
        children = []
        access = []
        keys = {}
        predicates = []
        def local(node, context=None):
            tag=node.tag.removeprefix(N)
            if tag=="RelOp":
                children.append(node)
                return
            if tag in ("OutputList","SeekPredicates","Predicate","ProbeResidual","Residual","HashKeysBuild",
                       "HashKeysProbe","OuterReferences","GroupBy","OrderBy","DefinedValues","MergeColumns"):
                context=tag
            if tag=="Object" and node.get("Table"):
                access.append({k:v for k,v in node.attrib.items() if k in ("Schema","Table","Index","IndexKind","Alias")})
            if tag=="ColumnReference" and context:
                keys.setdefault(context,[]).append({k:v for k,v in node.attrib.items() if k in ("Table","Alias","Column")})
            if tag=="ScalarOperator" and context in ("SeekPredicates","Predicate","ProbeResidual","Residual"):
                if node.get("ScalarString"):
                    predicates.append([context,node.get("ScalarString")])
            for child in node:
                local(child,context)
        for child in op:
            local(child)
        threads=op.findall(f"{N}RunTimeInformation/{N}RunTimeCountersPerThread")
        counters={}
        for k in ("ActualRows","ActualRowsRead","ActualExecutions","ActualLogicalReads","ActualPhysicalReads",
                  "ActualReadAheads","ActualElapsedms","ActualCPUms"):
            reported=[int(c.get(k)) for c in threads if c.get(k) is not None]
            if reported:
                counters[k]=sum(reported)
        idx=op.get("NodeId")
        seek_keys=[]
        for prefix in op.findall("./*/"+N+"SeekPredicates//"+N+"Prefix"):
            cols=prefix.findall(N+"RangeColumns/"+N+"ColumnReference")
            seek_keys.append({"comparison":prefix.get("ScanType"),"columns":[
                {k:c.get(k) for k in ("Table","Column")} for c in cols]})
        stages.append(dict(id=idx,parent=parent,input=input_number,physical=op.get("PhysicalOp"),logical=op.get("LogicalOp"),
                           estimatedRows=op.get("EstimateRows"),actual=counters,access=access,columns=keys,predicates=predicates,seekKeys=seek_keys,
                           children=[c.get("NodeId") for c in children]))
        for i,child in enumerate(children):
            walk(child,idx,i)
    walk(root)
    return stages
