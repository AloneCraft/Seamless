using System.Text.Json;

namespace Seamless.Management.Components;

internal sealed record OptimizationStageGraphView(string? Code,OptimizationStageGraphItem[] Nodes,bool Complete){
    internal static OptimizationStageGraphView Read(JsonElement trace,QueryOptimizationStage stage){
        var key=stage.ToString();
        var code=trace.ValueKind==JsonValueKind.Object&&trace.TryGetProperty("Stages",out var bodies)
            &&bodies.ValueKind==JsonValueKind.Object&&bodies.TryGetProperty(key,out var body)&&body.ValueKind==JsonValueKind.String
            ?body.GetString():null;
        if(trace.ValueKind!=JsonValueKind.Object||!trace.TryGetProperty("StageGraphs",out var graphs)||graphs.ValueKind!=JsonValueKind.Object
            ||!graphs.TryGetProperty(key,out var graph)){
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
            nodes.Add(new(id,label,sources.ToArray(),start,length));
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
        return new(code,sorted.ToArray(),graph.TryGetProperty("Complete",out var complete)&&complete.ValueKind==JsonValueKind.True);
    }
    internal static string? Text(JsonElement value,string field)=>value.ValueKind==JsonValueKind.Object&&value.TryGetProperty(field,out var property)
        &&property.ValueKind==JsonValueKind.String?property.GetString():null;
    private static int? Number(JsonElement value,string field)=>value.TryGetProperty(field,out var property)
        &&property.ValueKind==JsonValueKind.Number&&property.TryGetInt32(out var integer)?integer:null;
}

internal sealed record OptimizationStageGraphItem(string Id,string Label,string[] Inputs,int? Start,int? Length){
    internal int Column{get;init;}
    internal int Lane{get;init;}
}
