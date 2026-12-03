using System;
using System.ComponentModel;
using System.Linq;

namespace Seamless.Execution;

/// <summary>常駐する整数主キー結合を、対象クエリと独立したデータで測定した結果。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record ResidentJoinKernelProfile(Guid ComparisonId,string RuntimeIdentity,int LogicalProcessors,
    double CalibrationMilliseconds,ResidentJoinKernelProfile.Sample[] Trials,ResidentJoinKernelProfile.Anchor[] Anchors){
    public sealed record Sample(Guid ExecutionId,int InnerRows,int Iteration,string Kernel,int Operations,double Milliseconds);
    public sealed record OrdinaryHashCosts(double BuildNanoseconds,double HitNanoseconds,double MissNanoseconds);
    public sealed record ReservedInt32HashCosts(double BuildNanoseconds,double HitNanoseconds,double MissNanoseconds);
    public sealed record Anchor(int InnerRows,double BuildNanoseconds,double HashHitNanoseconds,double HashMissNanoseconds,
        double PointHitNanoseconds,double PointMissNanoseconds){
        public OrdinaryHashCosts? OrdinaryHash{get;init;}
        public OrdinaryHashCosts? NullLiftedOrdinaryHash{get;init;}
        public ReservedInt32HashCosts? ReservedInt32Hash{get;init;}
    }

    internal ResidentJoinDecision Decide(ImportedJoinCalibrationInput? input,bool? nullLiftedKey,bool supportsInt32Hash=false){
        if(input is not{} shape||shape.OuterRows<=0||shape.InnerRows<=0){
            return NoEstimate("SnapshotWorkloadUnavailable");
        }
        if(shape.OuterResidency!=(ulong)QueryStorageResidency.Resident||shape.InnerResidency!=(ulong)QueryStorageResidency.Resident){
            return NoEstimate("NonResidentInput");
        }
        if(this.RuntimeIdentity!=ProfileEvidence.Current.LibraryVersion||shape.LogicalProcessors!=this.LogicalProcessors){
            return NoEstimate("KernelConditionsMismatch");
        }
        if(nullLiftedKey is not bool lifted){return NoEstimate("JoinKeyShapeUnavailable");}
        var lower=this.Anchors.LastOrDefault(anchor=>anchor.InnerRows<=shape.InnerRows);
        var upper=this.Anchors.FirstOrDefault(anchor=>anchor.InnerRows>=shape.InnerRows);
        if(lower is null||upper is null){return NoEstimate("InnerRowsOutsideMeasuredRange");}
        var fraction=lower.InnerRows==upper.InnerRows?0:(double)(shape.InnerRows-lower.InnerRows)/(upper.InnerRows-lower.InnerRows);
        double Between(double a,double b)=>a+(b-a)*fraction;
        var ordinaryLower=Ordinary(lower);
        var ordinaryUpper=Ordinary(upper);
        if(ordinaryLower is null||ordinaryUpper is null){
            return NoEstimate("OrdinaryHashBasisUnavailable");
        }
        var ordinaryBuild=Between(ordinaryLower.BuildNanoseconds,ordinaryUpper.BuildNanoseconds);
        var ordinaryHit=(ordinaryBuild+shape.OuterRows*Between(ordinaryLower.HitNanoseconds,ordinaryUpper.HitNanoseconds))/1e6;
        var ordinaryMiss=(ordinaryBuild+shape.OuterRows*Between(ordinaryLower.MissNanoseconds,ordinaryUpper.MissNanoseconds))/1e6;
        var build=Between(lower.BuildNanoseconds,upper.BuildNanoseconds);
        var hashHit=(build+shape.OuterRows*Between(lower.HashHitNanoseconds,upper.HashHitNanoseconds))/1e6;
        var hashMiss=(build+shape.OuterRows*Between(lower.HashMissNanoseconds,upper.HashMissNanoseconds))/1e6;
        var pointHit=shape.OuterRows*Between(lower.PointHitNanoseconds,upper.PointHitNanoseconds)/1e6;
        var pointMiss=shape.OuterRows*Between(lower.PointMissNanoseconds,upper.PointMissNanoseconds)/1e6;
        double? int32Hit=null,int32Miss=null;
        if(supportsInt32Hash){
            if(lower.ReservedInt32Hash is not{} int32Lower||upper.ReservedInt32Hash is not{} int32Upper
                ||!Valid(int32Lower.BuildNanoseconds)||!Valid(int32Lower.HitNanoseconds)||!Valid(int32Lower.MissNanoseconds)
                ||!Valid(int32Upper.BuildNanoseconds)||!Valid(int32Upper.HitNanoseconds)||!Valid(int32Upper.MissNanoseconds)){
                return NoEstimate("Int32HashBasisUnavailable");
            }
            var int32Build=Between(int32Lower.BuildNanoseconds,int32Upper.BuildNanoseconds);
            int32Hit=(int32Build+shape.OuterRows*Between(int32Lower.HitNanoseconds,int32Upper.HitNanoseconds))/1e6;
            int32Miss=(int32Build+shape.OuterRows*Between(int32Lower.MissNanoseconds,int32Upper.MissNanoseconds))/1e6;
        }
        var selection=Winner(ordinaryHit,hashHit,pointHit,int32Hit??double.PositiveInfinity);
        if(selection!=Winner(ordinaryMiss,hashMiss,pointMiss,int32Miss??double.PositiveInfinity)){selection=null;}
        return new(this.ComparisonId,selection is null?"HitScenariosDisagree":"EstimatedSelection",selection,
            shape.OuterRows,shape.InnerRows,hashHit,hashMiss,pointHit,pointMiss){
            NullLiftedKey=lifted,OrdinaryHashHitMilliseconds=ordinaryHit,OrdinaryHashMissMilliseconds=ordinaryMiss,
            SupportsInt32Hash=supportsInt32Hash,ReservedInt32HashHitMilliseconds=int32Hit,ReservedInt32HashMissMilliseconds=int32Miss
        };

        ResidentJoinDecision NoEstimate(string status)=>new(this.ComparisonId,status,null,input?.OuterRows,input?.InnerRows,null,null,null,null){
            NullLiftedKey=nullLiftedKey,SupportsInt32Hash=supportsInt32Hash
        };
        OrdinaryHashCosts? Ordinary(Anchor anchor){
            var costs=lifted?anchor.NullLiftedOrdinaryHash:anchor.OrdinaryHash;
            if(costs is not null&&Valid(costs.BuildNanoseconds)&&Valid(costs.HitNanoseconds)&&Valid(costs.MissNanoseconds)){return costs;}
            return null;
        }
        static bool Valid(double value)=>value>0&&double.IsFinite(value);
        static string? Winner(double ordinary,double reserved,double primary,double int32){
            if(ordinary<reserved&&ordinary<primary&&ordinary<int32){return "Hash";}
            if(reserved<ordinary&&reserved<primary&&reserved<int32){return "ReservedHash";}
            if(primary<ordinary&&primary<reserved&&primary<int32){return "PrimaryKey";}
            if(int32<ordinary&&int32<reserved&&int32<primary){return "ReservedHashInt32";}
            return null;
        }
    }
}

/// <summary>観測済みの件数と、全ヒット・全ミスで試算した演算費用。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record ResidentJoinDecision(Guid ComparisonId,string Status,string? SelectedRoute,long? OuterRows,long? InnerRows,
    double? HashHitMilliseconds,double? HashMissMilliseconds,double? PrimaryKeyHitMilliseconds,double? PrimaryKeyMissMilliseconds){
    public bool? NullLiftedKey{get;init;}
    public double? OrdinaryHashHitMilliseconds{get;init;}
    public double? OrdinaryHashMissMilliseconds{get;init;}
    public bool? SupportsInt32Hash{get;init;}
    public double? ReservedInt32HashHitMilliseconds{get;init;}
    public double? ReservedInt32HashMissMilliseconds{get;init;}
}
