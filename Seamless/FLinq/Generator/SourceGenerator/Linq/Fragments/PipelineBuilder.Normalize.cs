using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

// 隣接する段の併合と打ち消し。
internal static partial class PipelineBuilder {
    internal static List<PipelineStage> NormalizeStages(List<PipelineStage> stages,Func<string,string,string> joinStaticMethods,LinqGenerationConfiguration configuration,OptimizationTraceCollector? trace){
        if(configuration.ConvergenceMode!=LinqConvergenceMode.GlobalFixedPoint
            ||(configuration.Optimizations&LinqOptimizations.PipelineFusion)==0){
            if(trace is not null){
                var legacyStages=RemoveTransparentAsEnumerableStages(stages);
                if(legacyStages.Count>1){
                    var legacyRunId=trace.BeginRun(OptimizationLayer.Pipeline);
                    return RunPipelineNormalizationRound(legacyStages,joinStaticMethods,1,legacyRunId,trace).State;
                }
                return legacyStages;
            }
            return NormalizeStagesLegacy(stages,joinStaticMethods);
        }
        stages=RemoveTransparentAsEnumerableStages(stages);
        if(stages.Count<=1){
            return stages;
        }


        var runId=trace?.BeginRun(OptimizationLayer.Pipeline)??0;
        var result=FixedPointRunner.Run(
            stages,
            (state,round)=>RunPipelineNormalizationRound(state,joinStaticMethods,round,runId,trace),
            static state=>OptimizationTraceText.Pipeline(state));
        trace?.EndRun(runId,OptimizationLayer.Pipeline,result.RoundCount,result.Termination);
        return result.State;
    }

    private static FixedPointRoundResult<List<PipelineStage>> RunPipelineNormalizationRound(
        List<PipelineStage> stages,
        Func<string,string,string> joinStaticMethods,
        int round,
        int runId,
        OptimizationTraceCollector? trace){
        var changed=false;
        var pass=0;
        stages=ApplyPipelineRule(stages,MergeDistinctStages,"Pipeline.Distinct",round,++pass,runId,trace,ref changed);
        stages=ApplyPipelineRule(stages,MergeDistinctByStages,"Pipeline.DistinctBy",round,++pass,runId,trace,ref changed);
        stages=ApplyPipelineRule(stages,MergeTakeStages,"Pipeline.Take",round,++pass,runId,trace,ref changed);
        stages=ApplyPipelineRule(stages,MergeSkipStages,"Pipeline.Skip",round,++pass,runId,trace,ref changed);
        stages=ApplyPipelineRule(stages,CancelReverseStages,"Pipeline.Reverse",round,++pass,runId,trace,ref changed);
        stages=ApplyPipelineRule(
            stages,
            (source,record)=>MergeWhereStages(source,joinStaticMethods,record),
            "Pipeline.Where",
            round,
            ++pass,
            runId,
            trace,
            ref changed);
        if(changed){
            return FixedPointRoundResult<List<PipelineStage>>.ChangedState(stages);
        }
        return FixedPointRoundResult<List<PipelineStage>>.Unchanged(stages);
    }

    private static List<PipelineStage> ApplyPipelineRule(
        List<PipelineStage> stages,
        Func<List<PipelineStage>,Action<int,int,PipelineStage?>?,List<PipelineStage>> rule,
        string ruleId,
        int round,
        int pass,
        int runId,
        OptimizationTraceCollector? trace,
        ref bool anyChanged){
        List<PipelineStage>? snapshot=null;
        string? snapshotText=null;
        var visit=0;
        var rewritten=rule(stages,trace is null?null:RecordChange);
        if(stages.Count==rewritten.Count){
            return rewritten;
        }
        trace?.MarkPass();
        anyChanged=true;
        return rewritten;

        void RecordChange(int index,int consumed,PipelineStage? replacement){
            var before=snapshot??stages;
            var after=new List<PipelineStage>(before);
            // 正規化済みの手前と未訪問の後続を含め、実際に変わった範囲だけを反映する。
            after.RemoveRange(index,consumed);
            if(replacement is not null){after.Insert(index,replacement);}
            var afterText=OptimizationTraceText.Pipeline(after);
            trace!.RecordPipeline(runId,"NormalizeStages",ruleId,round,pass,++visit,index,
                snapshotText??OptimizationTraceText.Pipeline(before),afterText,
                OptimizationStageGraphs.PipelineChange(before,after,index,consumed,replacement is not null));
            snapshot=after;
            snapshotText=afterText;
        }
    }
    internal static List<PipelineStage> NormalizeStagesLegacy(List<PipelineStage> stages,Func<string,string,string> joinStaticMethods) {
        stages=RemoveTransparentAsEnumerableStages(stages);
        if(stages.Count<=1) {
            return stages;
        }
        stages=MergeDistinctStages(stages);
        stages=MergeDistinctByStages(stages);
        stages=MergeTakeStages(stages);
        stages=MergeSkipStages(stages);
        stages=CancelReverseStages(stages);
        stages=MergeWhereStages(stages,joinStaticMethods);
        return stages;
    }

    private static List<PipelineStage> RemoveTransparentAsEnumerableStages(List<PipelineStage> stages) {
        // Enumerable.AsEnumerable は参照・列挙・Dispose の意味を変えない透過演算子である。
        // stage として残すと空 PipelineEnumerable が生成され、既知sourceの能力情報も失われる。
        return stages.Where(static stage => stage.Kind!=PipelineStageKind.AsEnumerable).ToList();
    }

    private static List<PipelineStage> MergeDistinctStages(List<PipelineStage> stages,Action<int,int,PipelineStage?>? record=null) {
        var normalized = new List<PipelineStage>(stages.Count);
        foreach(var stage in stages) {
            if(stage.Kind==PipelineStageKind.Distinct
                &&!stage.ContainsNoHoist
                &&normalized.Count>0
                &&normalized[normalized.Count-1].Kind==PipelineStageKind.Distinct
                &&!normalized[normalized.Count-1].ContainsNoHoist
                &&string.Equals(normalized[normalized.Count-1].Value,stage.Value,StringComparison.Ordinal)) {
                // 同じ Distinct の連続は結果集合が変わらないので、生成前に 1 段へ畳む。
                // ここで runtime の分岐を増やさず、set の再構築も避ける。
                record?.Invoke(normalized.Count,1,null);
                continue;
            }
            normalized.Add(stage);
        }
        return normalized;
    }

    private static List<PipelineStage> MergeDistinctByStages(List<PipelineStage> stages,Action<int,int,PipelineStage?>? record=null) {
        var normalized = new List<PipelineStage>(stages.Count);
        foreach(var stage in stages) {
            if(stage.Kind==PipelineStageKind.DistinctBy
                &&!stage.ContainsNoHoist
                &&normalized.Count>0
                &&normalized[normalized.Count-1].Kind==PipelineStageKind.DistinctBy
                &&!normalized[normalized.Count-1].ContainsNoHoist
                &&string.Equals(normalized[normalized.Count-1].Value,stage.Value,StringComparison.Ordinal)
                &&normalized[normalized.Count-1].KeyType==stage.KeyType
                &&normalized[normalized.Count-1].Func is { } leftFunc
                &&stage.Func is { } rightFunc
                &&DistinctByKeySelectorEquals(leftFunc,rightFunc)) {
                // 同じ keySelector/comparer の DistinctBy も冪等なので、ここで重ねない。
                // key 投影と HashSet 構築の重複を防ぐための compile-time 正規化。
                record?.Invoke(normalized.Count,1,null);
                continue;
            }
            normalized.Add(stage);
        }
        return normalized;
    }

    private static bool DistinctByKeySelectorEquals(FuncFragment left,FuncFragment right) {
        if(left.RequiresStatementInlining
            ||right.RequiresStatementInlining
            ||left.ContainsNoHoist
            ||right.ContainsNoHoist
            ||left.ParameterNames.Length!=right.ParameterNames.Length
            ||left.ParameterTypeNames.Length!=right.ParameterTypeNames.Length
            ||left.ReturnTypeName!=right.ReturnTypeName) {
            return false;
        }
        for(var index = 0;index<left.ParameterTypeNames.Length;index++) {
            if(left.ParameterTypeNames[index]!=right.ParameterTypeNames[index]) {
                return false;
            }
        }
        try {
            return string.Equals(left.RenderAsLambda(),right.RenderAsLambda(),StringComparison.Ordinal);
        } catch(InvalidOperationException) {
            return false;
        }
    }

    private static List<PipelineStage> MergeTakeStages(List<PipelineStage> stages,Action<int,int,PipelineStage?>? record=null) {
        var normalized = new List<PipelineStage>(stages.Count);
        foreach(var stage in stages) {
            if(stage.Kind==PipelineStageKind.Take
                &&!stage.ContainsNoHoist
                &&normalized.Count>0
                &&normalized[normalized.Count-1].Kind==PipelineStageKind.Take
                &&!normalized[normalized.Count-1].ContainsNoHoist) {
                var previous = normalized[normalized.Count-1];
                var replacement=new PipelineStage(
                    PipelineStageKind.Take,
                    null,
                    MinCountExpression(previous.Value!,stage.Value!),
                    previous.InputType,
                    previous.OutputType);
                normalized[normalized.Count-1]=replacement;
                record?.Invoke(normalized.Count-1,2,replacement);
                continue;
            }
            normalized.Add(stage);
        }
        return normalized;
    }

    private static List<PipelineStage> MergeSkipStages(List<PipelineStage> stages,Action<int,int,PipelineStage?>? record=null) {
        var normalized = new List<PipelineStage>(stages.Count);
        foreach(var stage in stages) {
            if(stage.Kind==PipelineStageKind.Skip
                &&!stage.ContainsNoHoist
                &&normalized.Count>0
                &&normalized[normalized.Count-1].Kind==PipelineStageKind.Skip
                &&!normalized[normalized.Count-1].ContainsNoHoist) {
                var previous = normalized[normalized.Count-1];
                var replacement=new PipelineStage(
                    PipelineStageKind.Skip,
                    null,
                    AddCountExpression(previous.Value!,stage.Value!),
                    previous.InputType,
                    previous.OutputType);
                normalized[normalized.Count-1]=replacement;
                record?.Invoke(normalized.Count-1,2,replacement);
                continue;
            }
            normalized.Add(stage);
        }
        return normalized;
    }

    private static List<PipelineStage> CancelReverseStages(List<PipelineStage> stages,Action<int,int,PipelineStage?>? record=null) {
        var normalized = new List<PipelineStage>(stages.Count);
        foreach(var stage in stages) {
            if(stage.Kind==PipelineStageKind.Reverse
                &&normalized.Count>0
                &&normalized[normalized.Count-1].Kind==PipelineStageKind.Reverse) {
                record?.Invoke(normalized.Count-1,2,null);
                normalized.RemoveAt(normalized.Count-1);
                continue;
            }
            normalized.Add(stage);
        }
        return normalized;
    }

    private static List<PipelineStage> MergeWhereStages(List<PipelineStage> stages,Func<string,string,string> joinStaticMethods,
        Action<int,int,PipelineStage?>? record=null) {
        var normalized = new List<PipelineStage>(stages.Count);
        foreach(var stage in stages) {
            if(stage.Kind==PipelineStageKind.Where
                &&!stage.UsesIndex
                &&normalized.Count>0
                &&normalized[normalized.Count-1].Kind==PipelineStageKind.Where
                &&!normalized[normalized.Count-1].UsesIndex
                &&TryMergeWhereFunc(normalized[normalized.Count-1].Func!,stage.Func!,joinStaticMethods,out var mergedFunc)) {
                var previous = normalized[normalized.Count-1];
                var replacement=new PipelineStage(
                    PipelineStageKind.Where,
                    mergedFunc,
                    null,
                    previous.InputType,
                    previous.OutputType);
                normalized[normalized.Count-1]=replacement;
                record?.Invoke(normalized.Count-1,2,replacement);
                continue;
            }
            normalized.Add(stage);
        }
        return normalized;
    }

    private static bool TryMergeWhereFunc(FuncFragment left,FuncFragment right,Func<string,string,string> joinStaticMethods,out FuncFragment merged) {
        merged=null!;
        if(left.RequiresStatementInlining
            ||right.RequiresStatementInlining
            ||!left.CanInlineAssign
            ||!right.CanInlineAssign
            ||left.ParameterTypeNames.Length!=right.ParameterTypeNames.Length
            ||left.ParameterNames.Length!=right.ParameterNames.Length
            ||left.ParameterTypeNames.Length!=1
            ||left.ReturnTypeName!="bool"
            ||right.ReturnTypeName!="bool") {
            return false;
        }
        for(var index = 0;index<left.ParameterTypeNames.Length;index++) {
            if(left.ParameterTypeNames[index]!=right.ParameterTypeNames[index]) {
                return false;
            }
        }
        var parameterNames = left.ParameterNames.ToArray();
        try {
            var leftExpr = left.RenderInlineExpression(parameterNames);
            var rightExpr = right.RenderInlineExpression(parameterNames);
            string? pipelineStageBody=null;
            if((left.HoistedLocals.Length!=0||right.HoistedLocals.Length!=0)
                &&left is LambdaFunc leftSelector&&right is LambdaFunc rightSelector
                &&leftSelector.RenderPipelineStageBody() is{} leftStageBody
                &&rightSelector.RenderPipelineStageBody() is{} rightStageBody){
                var rightParameter=right.ParameterNames[0];
                if(rightParameter!=parameterNames[0]){
                    rightStageBody=FuncFragment.ReplaceParameterReference(rightStageBody,rightParameter,parameterNames[0]);
                }
                pipelineStageBody=$"({leftStageBody})&&({rightStageBody})";
            }
            merged=new LambdaFunc {
                ReturnTypeName="bool",
                ParameterTypeNames=left.ParameterTypeNames.ToArray(),
                ParameterNames=parameterNames,
                CanGenerateMethod=left.CanGenerateMethod&&right.CanGenerateMethod,
                CanInlineAssign=true,
                InlineBody=$"({leftExpr})&&({rightExpr})",
                PipelineStageBody=pipelineStageBody,
                CapturedLocals=left.CapturedLocals.Concat(right.CapturedLocals).Distinct().ToArray(),
                HoistedLocals=left.HoistedLocals.Concat(right.HoistedLocals).Distinct().ToArray(),
                BodyUnsafeAccessorCodes=left.BodyUnsafeAccessorCodes.Concat(right.BodyUnsafeAccessorCodes).Distinct().ToArray(),
                SupportingMemberSources=joinStaticMethods(left.SupportingMemberSources,right.SupportingMemberSources),
                ContainsNoHoist=left.ContainsNoHoist||right.ContainsNoHoist,
                PlanSource=left.PlanSource??right.PlanSource,
                FusedPlanSources=PlanSources(left).Concat(PlanSources(right)).Distinct().ToArray()
            };
            return true;
        } catch(InvalidOperationException) {
            return false;
        }

        static IEnumerable<PlanSourceLocation> PlanSources(FuncFragment func)=>func.FusedPlanSources.Length>0
            ?func.FusedPlanSources
            :func.PlanSource is {} source?[new PlanSourceLocation(source.Path,source.Start,source.Length)]:[];
    }

    private static string MinCountExpression(string left,string right) =>
        $"global::System.Math.Min(global::System.Math.Max(0,{left}),global::System.Math.Max(0,{right}))";

    private static string AddCountExpression(string left,string right) =>
        $"(int)global::System.Math.Min((long)global::System.Math.Max(0,{left})+global::System.Math.Max(0,{right}),int.MaxValue)";
}
