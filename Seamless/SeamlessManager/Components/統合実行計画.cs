using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.Management.Components;

internal sealed class 統合実行計画{
    private readonly Dictionary<(ExecutionPlanDocument Plan,string Id),string> 識別子=[];
    internal ExecutionPlanDocument[] 元計画{get;}
    internal ExecutionPlanDocument 計画{get;}

    internal 統合実行計画(ExecutionPlanDocument[] 元計画,string? 対象){
        this.元計画=元計画=元計画.Distinct().ToArray();
        if(元計画 is [var 単独]){
            this.計画=単独;
            return;
        }
        var 共通元演算=new Dictionary<(string Method,string Hash,string Id),string>();
        var ノード=new Dictionary<string,ExecutionPlanNode>(StringComparer.Ordinal);
        var 接続=new HashSet<ExecutionPlanEdge>();
        for(var i=0;i<元計画.Length;i++){
            var 元=元計画[i];
            var 接頭辞=(i+1).ToString(CultureInfo.InvariantCulture)+":";
            foreach(var 項目 in 元.Nodes){
                var 候補=接頭辞+項目.Id;
                if(計画グラフ配置.層を取得(項目) is 計画表示層.元のクエリ or 計画表示層.数式){
                    var 元ID=(元.MethodKey,元.SourceHash,項目.Id);
                    共通元演算.TryAdd(元ID,候補);
                    候補=共通元演算[元ID];
                }
                this.識別子.TryAdd((元,項目.Id),候補);
            }
            foreach(var 項目 in 元.Nodes){
                var ID=this.表示ID(元,項目.Id);
                var 入力=項目.Inputs.Select(入力ID=>this.表示ID(元,入力ID)).ToArray();
                if(ノード.TryGetValue(ID,out var 既存)){
                    ノード[ID]=既存 with{Inputs=既存.Inputs.Union(入力,StringComparer.Ordinal).ToArray()};
                }else{ノード.Add(ID,項目 with{Id=ID,Inputs=入力});}
            }
            var 記録=元.SchemaVersion>=2?元.Edges:
                元.Nodes.SelectMany(項目=>項目.Inputs.Select(ID=>new ExecutionPlanEdge(ID,項目.Id,"Unknown")));
            foreach(var 辺 in 記録){
                接続.Add(辺 with{From=this.表示ID(元,辺.From),To=this.表示ID(元,辺.To)});
            }
        }
        var 複合ハッシュ=Hash(string.Join("\n",元計画.Select(QueryVisualizationData.PlanKey)));
        this.計画=new(2,対象??元計画[0].MethodKey,元計画[0].GeneratorVersion,Hash(string.Join("\n",元計画.Select(値=>値.SourceHash))),複合ハッシュ,
            ノード.Values.ToArray(),統合追跡(元計画),元計画[0].GeneratorBuild){
            Edges=接続.ToArray(),MetadataComplete=元計画.All(値=>値.MetadataComplete),
            OmittedNodeCount=元計画.Sum(値=>値.OmittedNodeCount),
            Diagnostics=元計画.SelectMany(値=>値.Diagnostics).Distinct(StringComparer.Ordinal).Take(256).ToArray()
        };
    }

    internal string 表示ID(ExecutionPlanDocument 元,string ID)=>this.識別子.GetValueOrDefault((元,ID),ID);

    internal string? 実測ID(ObjectExecutionProfileTarget 対象,string ID){
        var 候補=this.元計画.Where(値=>値.MethodKey==対象.MethodKey&&値.SourceHash==対象.SourceHash&&
            値.GeneratedBodyHash==対象.GeneratedBodyHash&&値.CallSite is{} 位置&&
            位置.Path==対象.CallSite.Path&&位置.Start==対象.CallSite.Start&&位置.Length==対象.CallSite.Length&&位置.Caller==対象.CallSite.Caller).Take(2).ToArray();
        return 候補 is [var 計画]?this.表示ID(計画,ID):null;
    }

    private static System.Text.Json.JsonElement 統合追跡(ExecutionPlanDocument[] 計画){
        var 追跡=計画.Select(値=>OptimizationTraceReader.Read(値.Trace,true)).ToArray();
        if(!追跡.Any(値=>値.Available)){return ManagementJson.Element<object?>(null);}
        var イベント=new List<PlanOptimizationEvent>();
        var 終端=new List<PlanOptimizationTermination>();
        var 通算ID=0;
        foreach(var 元 in 追跡){
            var ID表=new Dictionary<int,int>();
            int? 対応(int? ID){
                if(ID is null){return null;}
                if(!ID表.TryGetValue(ID.Value,out var 通算)){ID表.Add(ID.Value,通算=++通算ID);}
                return 通算;
            }
            foreach(var 値 in 元.Events){イベント.Add(値 with{Sequence=イベント.Count+1,RunId=対応(値.RunId)});}
            終端.AddRange(元.LayerTerminations.Select(値=>値 with{RunId=対応(値.RunId)}));
        }
        return ManagementJson.Element(new{
            schemaVersion=1,complete=追跡.All(値=>値.Available&&値.Complete)&&
                イベント.Count<=OptimizationTraceReader.MaximumEvents&&終端.Count<=OptimizationTraceReader.MaximumEvents,
            events=イベント.Take(OptimizationTraceReader.MaximumEvents).ToArray(),
            layerTerminations=終端.Take(OptimizationTraceReader.MaximumEvents).ToArray()
        });
    }

    private static string Hash(string 値)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(値)));
}
