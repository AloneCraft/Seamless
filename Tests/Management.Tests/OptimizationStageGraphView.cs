using System.Text.Json;
using Seamless.Management;

namespace Management.Tests;

/// <summary>段階比較の記録から、試験が照合する演算と接続を読む。</summary>
internal sealed record OptimizationStageGraphView(string? Code,OptimizationStageGraphItem[] Nodes,bool Complete){
    internal bool LogicalOperandMappingUnavailable{get;init;}
    internal static string? FinalPlanKey(QueryOptimizationComparison? comparison,QueryPlanResult? queryPlan){
        if(queryPlan is null||comparison is not {ArtifactHash:{} hash,Trace:{} trace}||
            !string.Equals(hash,queryPlan.ArtifactHash,StringComparison.OrdinalIgnoreCase)){
            return null;
        }
        return OptimizationTraceReader.FinalPlanKey(trace,queryPlan.Selection.Plans);
    }

    private static JsonElement? CodeElement(JsonElement trace,QueryOptimizationStage stage,bool measured)=>
        trace.ValueKind==JsonValueKind.Object&&trace.TryGetProperty(measured?"MeasuredStages":"Stages",out var bodies)
            &&bodies.ValueKind==JsonValueKind.Object&&bodies.TryGetProperty(stage.ToString(),out var body)&&body.ValueKind==JsonValueKind.String
            ?body:null;
    internal static string? ReadCode(JsonElement trace,QueryOptimizationStage stage,bool measured)=>CodeElement(trace,stage,measured)?.GetString();
    internal static bool HasCode(JsonElement trace){
        foreach(var stage in Enum.GetValues<QueryOptimizationStage>()){
            if(CodeElement(trace,stage,false) is{} code&&!code.ValueEquals("")){return true;}
        }
        return false;
    }
    internal static OptimizationStageGraphView Read(JsonElement trace,QueryOptimizationStage stage,bool measured=false){
        var code=ReadCode(trace,stage,measured);
        if(measured||trace.ValueKind!=JsonValueKind.Object||!trace.TryGetProperty("StageGraphs",out var graphs)||graphs.ValueKind!=JsonValueKind.Object
            ||!graphs.TryGetProperty(stage.ToString(),out var graph)){
            return new(code,[],false);
        }
        return ReadGraph(graph,code);
    }
    internal static OptimizationStageGraphView ReadGraph(JsonElement graph,string? code=null){
        if(graph.ValueKind!=JsonValueKind.Object||!graph.TryGetProperty("Nodes",out var values)
            ||values.ValueKind!=JsonValueKind.Array||values.GetArrayLength()>96){return new(code,[],false);}
        var nodes=new List<OptimizationStageGraphItem>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        foreach(var value in values.EnumerateArray()){
            if(Text(value,"Id") is not {Length:>0 and <=80} id||!ids.Add(id)||Text(value,"Label") is not {Length:>0 and <=200} label
                ||!value.TryGetProperty("Inputs",out var inputs)||inputs.ValueKind!=JsonValueKind.Array||inputs.GetArrayLength()>96){
                return new(code,[],false);
            }
            var sources=new List<string>();
            foreach(var input in inputs.EnumerateArray()){
                if(input.ValueKind!=JsonValueKind.String||input.GetString() is not {Length:>0 and <=80} source){return new(code,[],false);}
                sources.Add(source);
            }
            var start=Number(value,"Start");
            var length=Number(value,"Length");
            if(code is null||start is not >=0||length is not >0||start>code.Length-length){
                start=null;
                length=null;
            }
            nodes.Add(new(id,label,sources.ToArray(),start,length){
                Kind=Text(value,"Kind")??"Operator",
                ProjectionInput=GraphInput("ProjectionInput"),
                JoinMethod=Text(value,"JoinMethod"),
                JoinOuterInput=GraphInput("JoinOuterInput"),
                JoinInnerInput=GraphInput("JoinInnerInput"),
                Hoists=ReadHoists(value,code)
            });
            string? GraphInput(string field){
                var input=Text(value,field);
                return input is not null&&sources.Contains(input,StringComparer.Ordinal)?input:null;
            }
        }
        if(nodes.Any(node=>node.Inputs.Any(input=>!ids.Contains(input)))){return new(code,[],false);}
        var sorted=new List<OptimizationStageGraphItem>();
        var depth=new Dictionary<string,int>(StringComparer.Ordinal);
        var lanes=new Dictionary<int,int>();
        while(sorted.Count<nodes.Count){
            var progress=false;
            foreach(var node in nodes){
                if(depth.ContainsKey(node.Id)||node.Inputs.Any(input=>!depth.ContainsKey(input))){continue;}
                var column=node.Inputs.Length==0?0:node.Inputs.Max(input=>depth[input])+1;
                depth.Add(node.Id,column);
                lanes.TryGetValue(column,out var lane);
                lanes[column]=lane+1;
                sorted.Add(node with{Column=column,Lane=lane});
                progress=true;
            }
            if(!progress){return new(code,[],false);}
        }
        return new(code,sorted.ToArray(),graph.TryGetProperty("Complete",out var complete)&&complete.ValueKind==JsonValueKind.True){
            LogicalOperandMappingUnavailable=graph.TryGetProperty("LogicalOperandMappingUnavailable",out var missing)&&missing.ValueKind==JsonValueKind.True
        };
    }
    private static OptimizationStageHoistView[] ReadHoists(JsonElement node,string? code){
        if(!node.TryGetProperty("Hoists",out var items)||items.ValueKind!=JsonValueKind.Array){return [];}
        var result=new List<OptimizationStageHoistView>();
        foreach(var item in items.EnumerateArray()){
            if(Text(item,"Expression") is not {Length:>0} expression||Text(item,"Local") is not {Length:>0} local
                ||!item.TryGetProperty("Deferred",out var deferred)||deferred.ValueKind is not(JsonValueKind.True or JsonValueKind.False)){continue;}
            var start=Number(item,"Start");
            var length=Number(item,"Length");
            if(code is null||start is not >=0||length is not >0||start>code.Length-length){start=null;length=null;}
            result.Add(new(expression,local,deferred.GetBoolean(),Text(item,"SourceFile"),Number(item,"SourceLine"),Number(item,"SourceColumn"),start,length){
                GeneratedSpanLength=item.TryGetProperty("GeneratedSpanLength",out var boundary)&&boundary.ValueKind==JsonValueKind.True
            });
        }
        return result.ToArray();
    }
    internal static string? Text(JsonElement value,string field)=>value.ValueKind==JsonValueKind.Object&&value.TryGetProperty(field,out var property)
        &&property.ValueKind==JsonValueKind.String?property.GetString():null;
    private static int? Number(JsonElement value,string field)=>value.TryGetProperty(field,out var property)
        &&property.ValueKind==JsonValueKind.Number&&property.TryGetInt32(out var integer)?integer:null;
}

internal sealed record OptimizationStageHoistView(string Expression,string Local,bool Deferred,string? SourceFile,int? SourceLine,int? SourceColumn,int? Start,int? Length){
    internal bool GeneratedSpanLength{get;init;}
}
internal sealed record OptimizationStageGraphItem(string Id,string Label,string[] Inputs,int? Start,int? Length){
    internal string Kind{get;init;}="Operator";
    internal string? ProjectionInput{get;init;}
    internal string? JoinMethod{get;init;}
    internal string? JoinOuterInput{get;init;}
    internal string? JoinInnerInput{get;init;}
    internal OptimizationStageHoistView[] Hoists{get;init;}=[];
    internal int Column{get;init;}
    internal int Lane{get;init;}
    internal string? InputRole(string input){
        if(this.ProjectionInput==input){return "投影の値";}
        if(this.Kind=="LogicalBinary"&&this.Inputs.Length==2){
            return this.Inputs[0]==input?"左の条件":"右の条件";
        }
        if(this.Kind=="Conditional"&&this.Inputs.Length==2){
            return this.Inputs[0]==input?"条件が真のとき":"条件が偽のとき";
        }
        return null;
    }
}
