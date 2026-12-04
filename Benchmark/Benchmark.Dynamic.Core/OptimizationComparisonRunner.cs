namespace Benchmark.Dynamic.Core;

public sealed record OptimizationComparisonRoute(string SiteId,string Selected,string Executed,string Basis,
    string? Reason=null,string? CalibrationId=null,long? ObservationCount=null);

public sealed record OptimizationComparisonExecution<TResult>(Guid ExecutionId,TResult Result,
    IReadOnlyList<OptimizationComparisonRoute> Routes,string? UnavailableReason=null);

public sealed record OptimizationComparisonCheck(OptimizationComparisonCondition Condition,Guid ExecutionId,
    bool? ResultsMatch,bool? RoutesMatch,IReadOnlyList<OptimizationComparisonRoute> Routes,string? UnavailableReason);

/// <summary>同じ具体ケースの五条件を全結果と実行箇所ごとの証拠で照合する。</summary>
public static class OptimizationComparisonRunner{
    public static IReadOnlyList<OptimizationComparisonCheck> Run<TInput,TResult>(OptimizationComparisonCase<TInput> comparison,
        TResult expected,Func<TResult,TResult,bool> resultsMatch,
        Func<TInput,OptimizationComparisonCondition,Guid,CancellationToken,OptimizationComparisonExecution<TResult>> execute,
        CancellationToken cancellationToken=default){
        ArgumentNullException.ThrowIfNull(comparison);
        ArgumentNullException.ThrowIfNull(resultsMatch);
        ArgumentNullException.ThrowIfNull(execute);
        comparison.Validate();
        var checks=new List<OptimizationComparisonCheck>(comparison.Order.Count);
        foreach(var condition in comparison.Order){
            cancellationToken.ThrowIfCancellationRequested();
            var executionId=Guid.NewGuid();
            var execution=execute(comparison.Input,condition,executionId,cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if(execution.ExecutionId!=executionId){
                throw new InvalidDataException("最適化比較の実行IDが一致しません。");
            }
            var routes=Array.AsReadOnly(execution.Routes.ToArray());
            if(execution.UnavailableReason is{} unavailable){
                ArgumentException.ThrowIfNullOrWhiteSpace(unavailable);
                checks.Add(new(condition,executionId,null,null,routes,unavailable));
                continue;
            }
            var routeMatch=routes.Count==2&&
                Matches(routes,comparison.A,condition is OptimizationComparisonCondition.AOnly or OptimizationComparisonCondition.Both,condition)&&
                Matches(routes,comparison.B,condition is OptimizationComparisonCondition.BOnly or OptimizationComparisonCondition.Both,condition);
            checks.Add(new(condition,executionId,resultsMatch(expected,execution.Result),routeMatch,routes,null));
        }
        return checks.AsReadOnly();
    }

    private static bool Matches(IReadOnlyList<OptimizationComparisonRoute> routes,OptimizationComparisonSite site,bool alternative,
        OptimizationComparisonCondition condition){
        foreach(var route in routes){
            if(route.SiteId!=site.Id||route.Selected!=route.Executed||string.IsNullOrWhiteSpace(route.Basis)){continue;}
            if(condition==OptimizationComparisonCondition.Automatic){
                return route.Selected==site.Baseline||route.Selected==site.Alternative;
            }
            if(alternative){return route.Selected==site.Alternative;}
            return route.Selected==site.Baseline;
        }
        return false;
    }
}
