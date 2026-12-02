using System;

namespace Seamless.Execution;

internal sealed class NumaCountPolicy(int observationInterval=NumaCountPolicy.ComparisonInterval){
    internal const int ComparisonInterval=32;
    private const int RequiredWins=3;
    private readonly object gate=new();
    private Shape shape;
    private long generation;
    private int requests,wins;
    private bool adopted,measuring,sourceConfirmed,candidateFirst,preferReduced=true;
    private nuint[]? candidateMasks;
    private Calibration? calibration;

    internal readonly record struct Shape(long TableVersion,long LogHead,int Partitions,int Workers);
    internal enum Plan{Baseline,Candidate,ObserveSource,Compare}
    internal enum Outcome{Stale,CandidateReady,CandidateChanged,Learning,Adopted,Retained,InsufficientImprovement,NoImprovement,ResultMismatch,
        InvalidTiming,ShapeChanged,LogHeadChanged,SourceUnavailable,DiskReadPossible,IndexLocationUnavailable,PlacementUnavailable}
    internal readonly record struct Decision(Outcome Outcome,bool Reverted=false,int Wins=0);
    internal readonly record struct Calibration(TimeSpan Baseline,TimeSpan Candidate);
    internal readonly record struct Choice(Plan Plan,long Generation,bool CandidateFirst=false,nuint[]? Masks=null,bool PreferReduced=false,
        bool ShapeReverted=false,Calibration? Calibration=null);

    internal Choice Select(Shape shape,bool idle){
        lock(this.gate){
            var reverted=false;
            if(this.shape!=shape){
                reverted=this.adopted;
                this.shape=shape;
                this.preferReduced=true;
                this.Reset();
            }
            if(!idle||this.measuring){return new(Plan.Baseline,this.generation,ShapeReverted:reverted);}
            if(this.sourceConfirmed){
                this.sourceConfirmed=false;
                this.measuring=true;
                var comparison=new Choice(Plan.Compare,this.generation,this.candidateFirst,this.candidateMasks);
                this.candidateFirst=!this.candidateFirst;
                return comparison;
            }
            if(++this.requests==observationInterval){
                this.requests=0;
                this.measuring=true;
                return new(Plan.ObserveSource,this.generation,PreferReduced:this.preferReduced,ShapeReverted:reverted);
            }
            return this.adopted?new(Plan.Candidate,this.generation,Masks:this.candidateMasks,Calibration:this.calibration):new(Plan.Baseline,this.generation,ShapeReverted:reverted);
        }
    }

    internal Decision ObserveSource(Choice observation,nuint[]? masks){
        lock(this.gate){
            if(observation.Generation!=this.generation||!this.measuring){return new(Outcome.Stale);}
            this.measuring=false;
            if(masks is null){return this.ResetDecision(Outcome.SourceUnavailable);}
            var reverted=false;
            var outcome=Outcome.CandidateReady;
            if(!masks.AsSpan().SequenceEqual(this.candidateMasks)){
                if(this.candidateMasks is not null){outcome=Outcome.CandidateChanged;}
                reverted=this.adopted;
                this.Reset();
                this.candidateMasks=masks;
            }
            this.sourceConfirmed=true;
            return new(outcome,reverted,this.wins);
        }
    }

    internal Decision Observe(Choice trial,bool equal,TimeSpan baseline,TimeSpan candidate,bool sameLogHead=true){
        lock(this.gate){
            if(trial.Generation!=this.generation||!this.measuring){return new(Outcome.Stale);}
            this.measuring=false;
            if(!sameLogHead){return this.ResetDecision(Outcome.LogHeadChanged);}
            if(!equal){return this.ResetDecision(Outcome.ResultMismatch);}
            if(baseline<=TimeSpan.Zero||candidate<=TimeSpan.Zero){return this.ResetDecision(Outcome.InvalidTiming);}
            if(candidate>=baseline||(!this.adopted&&candidate.Ticks>baseline.Ticks*0.9)){
                this.preferReduced=trial.Masks!.Length==this.shape.Workers;
                return this.ResetDecision(candidate>=baseline?Outcome.NoImprovement:Outcome.InsufficientImprovement);
            }
            this.calibration=new(baseline,candidate);
            if(this.adopted){return new(Outcome.Retained,Wins:this.wins);}
            this.wins++;
            this.adopted=this.wins==RequiredWins;
            return new(this.adopted?Outcome.Adopted:Outcome.Learning,Wins:this.wins);
        }
    }

    internal Decision Reject(Choice choice,Outcome outcome=Outcome.SourceUnavailable){
        lock(this.gate){
            return choice.Generation==this.generation?this.ResetDecision(outcome):new(Outcome.Stale);
        }
    }

    private Decision ResetDecision(Outcome outcome){
        var reverted=this.adopted;
        this.Reset();
        return new(outcome,reverted);
    }

    private void Reset(){
        this.generation++;
        this.requests=0;
        this.wins=0;
        this.adopted=false;
        this.measuring=false;
        this.sourceConfirmed=false;
        this.candidateMasks=null;
        this.calibration=null;
    }
}
