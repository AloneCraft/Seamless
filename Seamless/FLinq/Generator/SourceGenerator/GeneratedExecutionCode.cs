using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal sealed record GeneratedExecutionCode(string Status,string? MethodKey,string? BodyHash,string? BodyText,GeneratedBasicBlock[] Blocks,GeneratedControlEdge[] Edges,GeneratedControlRegion[] Regions,string[] Diagnostics,int OmittedBlockCount=0,int OmittedOperationCount=0){
    public GeneratedPlanRange[] PlanRanges{get;init;}=[];
    public GeneratedSourceExpansion? Expansion{get;init;}
}
internal sealed record GeneratedSourceExpansion(string? EntryId,string[] Declarations,GeneratedSourceCall[] Calls,bool Complete);
internal sealed record GeneratedSourceCall(string Id,string Name,string MethodKey);
internal sealed record GeneratedPlanRange(string NodeId,int Start,int Length);
internal sealed record GeneratedBasicBlock(int Id,string Kind,bool IsReachable,string ConditionKind,GeneratedOperation[] Operations,GeneratedOperation? BranchValue){
    public string[] SourceOperatorIds{get;init;}=[];
}
internal sealed record GeneratedOperation(string Id,string Kind,int Start,int Length,string? OutputType,string? Symbol,bool IsImplicit);
internal sealed record GeneratedControlEdge(int From,int? To,string Kind,string Semantics,int[] EnteringRegions,int[] LeavingRegions,int[] FinallyRegions);
internal sealed record GeneratedControlRegion(int Id,string Kind,int FirstBlock,int LastBlock,int? ParentId,string[] Locals);
internal sealed record ExecutionPlanDraft(string OriginalJson,ExecutionPlanDocument Document){
    public string? ProfiledMethodName{get;init;}
    public string? ProfiledContainerName{get;init;}
    public OptimizationStageTraceDraft? StageTrace{get;init;}
    public string? EntryId{get;init;}
}
internal sealed record ExecutionProfileBinding(ExecutionPlanDocument Document,string NodeId,IReadOnlyDictionary<string,(string Id,string Label)> Stages);
