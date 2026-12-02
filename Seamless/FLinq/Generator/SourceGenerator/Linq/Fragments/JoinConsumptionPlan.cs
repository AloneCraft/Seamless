using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal enum JoinLookupKind{Range,KeyCounts,Elements,Empty,Singleton}
internal enum JoinPlanMethod{Hash,PointOrHash}
internal enum ResultEvaluation{Preserve}

// 意味判断のスナップショット。値が不要でも既存の評価・NoHoist・例外を削除しない。
internal sealed record JoinConsumptionPlan(bool OutputValuesRequired,ResultEvaluation Evaluation,bool OrderSensitive,
    JoinLookupKind Lookup,bool RequiresLookupDispose,string Reason){
    public static JoinConsumptionPlan Create(Demand demand,bool probesRange,bool countsOnly,bool containsNoHoist,JoinLookupKind? fixedInner=null){
        var lookup=JoinLookupKind.Elements;
        if(fixedInner is{} known){lookup=known;}
        else if(probesRange){lookup=JoinLookupKind.Range;}
        else if(countsOnly){lookup=JoinLookupKind.KeyCounts;}
        var reason="Preserve result-selector evaluation, key order, empty-outer laziness and disposal.";
        if(containsNoHoist){reason+=" NoHoist evaluation is required.";}
        return new(demand.ValuesUsed,ResultEvaluation.Preserve,demand.OrderSensitive,lookup,lookup==JoinLookupKind.Elements,reason);
    }
}
