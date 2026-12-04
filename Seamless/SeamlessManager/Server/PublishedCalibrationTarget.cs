using System.Security.Cryptography;
using System.Text.Json;

namespace Seamless.Management.Server;

/// <summary>公開成果物の一つの計画ノードと、実行時に照合する結合箇所。</summary>
internal sealed record 公開校正対象(string DefinitionId,string ObjectId,long Version,string ArtifactHash,
    string PlanKey,string NodeId,string Site,bool SupportsSnapshotPinning){
    public int? OperatorId{get;init;}
    internal bool 費用校正を使用できるか{get;init;}
    internal bool 予約付きハッシュを使えるか{get;init;}
    internal bool 整数の予約付きハッシュを使えるか{get;init;}
    internal bool 型付き複合キー校正を使用できるか{get;init;}
    internal bool 常駐モデルを使えるか{get;init;}
    // 従来の手動比較が保存した索引名と、同じ項目名・順を使う。
    internal string 比較の保存キーを取得する()=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new{this.DefinitionId,Name=this.ObjectId,this.Version,this.ArtifactHash,this.PlanKey,this.NodeId})));

    internal static 公開校正対象[] 校正できる結合を探す(DefinitionVersion 公開版,string オブジェクトID,ExecutionPlanDocument[] 計画一覧)=>
        結合を見つける(公開版,オブジェクトID,計画一覧,DatabaseDesigner.SelectQueryPlans(公開版.Definition,オブジェクトID,計画一覧).Plans)
            .Where(項目=>(項目.型付き複合キー校正を使用できるか||項目.費用校正を使用できるか)&&項目.OperatorId is not null)
            .OrderBy(項目=>項目.OperatorId).ToArray();

    internal static IEnumerable<公開校正対象> 結合を見つける(
        DefinitionVersion 公開版,string オブジェクトID,
        IReadOnlyList<ExecutionPlanDocument> 成果物の計画一覧,IReadOnlyList<ExecutionPlanDocument> 対象の計画一覧){
        const string 演算箇所キー="OptimizationDecision.Site";
        var 箇所別出現数=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var 計画 in 成果物の計画一覧){
            foreach(var ノード in 計画.Nodes){
                if(ノード.Properties.TryGetValue(演算箇所キー,out var 演算箇所)&&演算箇所 is not null){
                    箇所別出現数[演算箇所]=箇所別出現数.GetValueOrDefault(演算箇所)+1;
                }
            }
        }
        var 計画ノード=対象の計画一覧.SelectMany(比較する計画=>{
            var 計画キー=QueryVisualizationData.PlanKey(比較する計画);
            return 比較する計画.Nodes.Select(比較するノード=>(Plan:比較する計画,PlanKey:計画キー,Node:比較するノード));
        });
        foreach(var グループ in 計画ノード.GroupBy(比較する項目=>(比較する項目.PlanKey,比較する項目.Node.Id))){
            if(グループ.Take(2).ToArray() is not [var 項目]
                ||項目.Node.Properties.GetValueOrDefault("OptimizationDecision.Comparison")!="ScopedImportedJoin"
                ||!項目.Node.Properties.TryGetValue(演算箇所キー,out var 演算箇所)
                ||演算箇所 is null||箇所別出現数.GetValueOrDefault(演算箇所)!=1){
                continue;
            }
            yield return new(公開版.Definition.Id,オブジェクトID,公開版.Version,公開版.ArtifactHash,項目.PlanKey,項目.Node.Id,演算箇所,
                項目.Node.Properties.GetValueOrDefault("OptimizationDecision.Pinning")=="ReadSnapshot"){
                OperatorId=項目.Node.OptimizationOperatorId is{} 演算ID&&項目.Plan.HasUniqueOptimizationOperatorId(演算ID)?演算ID:null,
                費用校正を使用できるか=項目.Node.Properties.GetValueOrDefault("OptimizationDecision.Calibration")=="ReadSnapshot",
                予約付きハッシュを使えるか=項目.Node.Properties.GetValueOrDefault("OptimizationDecision.ReservedHash")=="ReadSnapshot",
                整数の予約付きハッシュを使えるか=項目.Node.Properties.GetValueOrDefault("OptimizationDecision.ReservedHashInt32")=="ReadSnapshot",
                型付き複合キー校正を使用できるか=項目.Node.Properties.GetValueOrDefault("OptimizationDecision.TypedCompositeCalibration")=="ReadSnapshot",
                常駐モデルを使えるか=項目.Node.Properties.GetValueOrDefault("OptimizationDecision.ResidentModel")=="ResidentInt32"
            };
        }
    }
}
