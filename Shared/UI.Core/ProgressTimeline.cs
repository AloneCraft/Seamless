namespace Shared.UI.Core;

internal enum ProgressOutcome{Running,Paused,Unknown,Succeeded,Failed,Cancelled}

internal sealed record ProgressStage(string Name,long? Completed,long? Total,string? Unit,double ElapsedSeconds,bool Finished,long? EstimatedTotal=null);
internal sealed record ProgressBoundary(double Fraction,double Seconds,string Name);
internal sealed record ProgressSnapshot(double ElapsedSeconds,double? RemainingSeconds,double? TotalSeconds,
    double? KnownFraction,double? CompletedFraction,IReadOnlyList<ProgressBoundary> Boundaries);

internal static class ProgressTimeline{
    internal static ProgressSnapshot CalculateCurrentStage(ProgressStage stage){
        var elapsed=Math.Max(0,stage.ElapsedSeconds);
        if(stage.Total is >0&&stage.Completed>=stage.Total){
            return new(elapsed,0,elapsed,1,1,[]);
        }
        return Calculate(elapsed,ProgressOutcome.Running,[stage],true);
    }

    internal static ProgressSnapshot Calculate(double elapsed,ProgressOutcome outcome,IReadOnlyList<ProgressStage> stages,bool planKnown){
        elapsed=Math.Max(0,elapsed);
        if(outcome==ProgressOutcome.Succeeded){
            return new(elapsed,0,elapsed,1,1,CompletedBoundaries(stages));
        }
        if(outcome is not (ProgressOutcome.Running or ProgressOutcome.Paused)||!planKnown||stages.Count==0){
            return new(elapsed,null,null,null,null,[]);
        }
        var unestimated=stages is [{Completed:long done,Total:long count,Unit:{Length:>0}}]&&count>0
            ?new ProgressSnapshot(elapsed,null,null,1,Math.Clamp((double)done/count,0,1),[])
            :new ProgressSnapshot(elapsed,null,null,null,null,[]);
        var weights=new double[stages.Count];
        var remainders=new double[stages.Count];
        double remaining=0,known=0,weighted=0;
        for(var index=0;index<stages.Count;index++){
            var stage=stages[index];
            var measured=Math.Max(0,stage.ElapsedSeconds);
            if(!stage.Finished){
                var total=stage.Total??stage.EstimatedTotal;
                var completed=stage.Completed??0;
                double rate=measured>0&&completed>0?completed/measured:0;
                if(rate<=0&&stage.Unit is not null){
                    var sample=stages.Take(index).LastOrDefault(item=>item.Finished&&item.Name==stage.Name&&item.Unit==stage.Unit&&
                        item.ElapsedSeconds>0&&item.Completed>0);
                    if(sample?.Completed is long sampleCount){rate=sampleCount/sample.ElapsedSeconds;}
                }
                if(!total.HasValue||total.Value<=completed||rate<=0||string.IsNullOrEmpty(stage.Unit)){
                    return unestimated;
                }
                remainders[index]=(total.Value-completed)/rate;
            }
            weights[index]=measured+remainders[index];
            weighted+=weights[index];
            remaining+=remainders[index];
            if(stage.Finished||stage.Total is not null){known+=weights[index];}
        }
        // A running operation can still fail after a counted step finishes.
        if(remaining<=0||!double.IsFinite(weighted)){return unestimated;}
        var totalSeconds=elapsed+remaining;
        var boundaries=new ProgressBoundary[stages.Count-1];
        double offset=0,seconds=0;
        for(var index=0;index<boundaries.Length;index++){
            offset+=weights[index];
            seconds+=remainders[index];
            boundaries[index]=new(offset/weighted,seconds,stages[index].Name);
        }
        return new(elapsed,remaining,totalSeconds,known/weighted,elapsed/totalSeconds,boundaries);
    }

    private static ProgressBoundary[] CompletedBoundaries(IReadOnlyList<ProgressStage> stages){
        var total=stages.Sum(stage=>Math.Max(0,stage.ElapsedSeconds));
        if(total<=0){return [];}
        var result=new ProgressBoundary[Math.Max(0,stages.Count-1)];
        double offset=0;
        for(var index=0;index<result.Length;index++){
            offset+=Math.Max(0,stages[index].ElapsedSeconds);
            result[index]=new(offset/total,0,stages[index].Name);
        }
        return result;
    }
}
