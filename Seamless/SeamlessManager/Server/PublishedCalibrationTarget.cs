using System.Security.Cryptography;
using System.Text.Json;

namespace Seamless.Management.Server;

/// <summary>公開成果物の一つの計画ノードと、実行時に照合する結合箇所。</summary>
internal sealed record PublishedCalibrationTarget(string DefinitionId,string ObjectId,long Version,string ArtifactHash,
    string PlanKey,string NodeId,string Site,bool SupportsSnapshotPinning){
    public int? OperatorId{get;init;}
    internal bool SupportsCostCalibration{get;init;}
    internal bool SupportsReservedHash{get;init;}
    internal bool SupportsReservedHashInt32{get;init;}
    internal bool SupportsTypedCompositeCalibration{get;init;}
    internal bool SupportsResidentModel{get;init;}
    // 従来の手動比較が保存した索引名と、同じ項目名・順を使う。
    internal string ComparisonStorageKey()=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new{this.DefinitionId,Name=this.ObjectId,this.Version,this.ArtifactHash,this.PlanKey,this.NodeId})));

    internal static PublishedCalibrationTarget[] DiscoverTypedCompositeJoins(DefinitionVersion version,string objectId,ExecutionPlanDocument[] plans)=>
        DiscoverJoins(version,objectId,plans,DatabaseDesigner.SelectQueryPlans(version.Definition,objectId,plans).Plans)
            .Where(item=>item.SupportsTypedCompositeCalibration&&item.OperatorId is not null).ToArray();

    internal static IEnumerable<PublishedCalibrationTarget> DiscoverJoins(
        DefinitionVersion version,string objectId,
        IReadOnlyList<ExecutionPlanDocument> artifactPlans,IReadOnlyList<ExecutionPlanDocument> objectPlans){
        const string siteKey="OptimizationDecision.Site";
        var siteCounts=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var plan in artifactPlans){
            foreach(var node in plan.Nodes){
                if(node.Properties.TryGetValue(siteKey,out var site)&&site is not null){
                    siteCounts[site]=siteCounts.GetValueOrDefault(site)+1;
                }
            }
        }
        var nodes=objectPlans.SelectMany(plan=>{
            var planKey=QueryVisualizationData.PlanKey(plan);
            return plan.Nodes.Select(node=>(Plan:plan,PlanKey:planKey,Node:node));
        });
        foreach(var group in nodes.GroupBy(item=>(item.PlanKey,item.Node.Id))){
            if(group.Take(2).ToArray() is not [var item]
                ||item.Node.Properties.GetValueOrDefault("OptimizationDecision.Comparison")!="ScopedImportedJoin"
                ||!item.Node.Properties.TryGetValue(siteKey,out var site)
                ||site is null||siteCounts.GetValueOrDefault(site)!=1){
                continue;
            }
            yield return new(version.Definition.Id,objectId,version.Version,version.ArtifactHash,item.PlanKey,item.Node.Id,site,
                item.Node.Properties.GetValueOrDefault("OptimizationDecision.Pinning")=="ReadSnapshot"){
                OperatorId=item.Node.OptimizationOperatorId is{} operatorId&&item.Plan.HasUniqueOptimizationOperatorId(operatorId)?operatorId:null,
                SupportsCostCalibration=item.Node.Properties.GetValueOrDefault("OptimizationDecision.Calibration")=="ReadSnapshot",
                SupportsReservedHash=item.Node.Properties.GetValueOrDefault("OptimizationDecision.ReservedHash")=="ReadSnapshot",
                SupportsReservedHashInt32=item.Node.Properties.GetValueOrDefault("OptimizationDecision.ReservedHashInt32")=="ReadSnapshot",
                SupportsTypedCompositeCalibration=item.Node.Properties.GetValueOrDefault("OptimizationDecision.TypedCompositeCalibration")=="ReadSnapshot",
                SupportsResidentModel=item.Node.Properties.GetValueOrDefault("OptimizationDecision.ResidentModel")=="ResidentInt32"
            };
        }
    }
}
