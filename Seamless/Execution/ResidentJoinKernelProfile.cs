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

    internal ResidentJoinDecision 方式を選択する(取り込み結合校正入力? 校正入力,bool? NULL許容キーか,bool 整数ハッシュを使用できるか=false){
        if(校正入力 is not{} 入力形状||入力形状.OuterRows<=0||入力形状.InnerRows<=0){
            return 推定不能の判断を作る("SnapshotWorkloadUnavailable");
        }
        if(入力形状.OuterResidency!=(ulong)QueryStorageResidency.Resident||入力形状.InnerResidency!=(ulong)QueryStorageResidency.Resident){
            return 推定不能の判断を作る("NonResidentInput");
        }
        if(this.RuntimeIdentity!=ProfileEvidence.Current.LibraryVersion||入力形状.LogicalProcessors!=this.LogicalProcessors){
            return 推定不能の判断を作る("KernelConditionsMismatch");
        }
        if(NULL許容キーか is not bool NULLを許すか)
            return 推定不能の判断を作る("JoinKeyShapeUnavailable");
        var 下限=this.Anchors.LastOrDefault(代表点=>代表点.InnerRows<=入力形状.InnerRows);
        var 上限=this.Anchors.FirstOrDefault(代表点=>代表点.InnerRows>=入力形状.InnerRows);
        if(下限 is null||上限 is null)
            return 推定不能の判断を作る("InnerRowsOutsideMeasuredRange");
        var 補間率=下限.InnerRows==上限.InnerRows?0:(double)(入力形状.InnerRows-下限.InnerRows)/(上限.InnerRows-下限.InnerRows);
        double 補間する(double 下限での単価,double 上限での単価)=>下限での単価+(上限での単価-下限での単価)*補間率;
        var 通常ハッシュの下側標本=通常ハッシュの単価を取得する(下限);
        var 通常ハッシュの上側標本=通常ハッシュの単価を取得する(上限);
        if(通常ハッシュの下側標本 is null||通常ハッシュの上側標本 is null){
            return 推定不能の判断を作る("OrdinaryHashBasisUnavailable");
        }
        var 通常ハッシュ構築時間=補間する(通常ハッシュの下側標本.BuildNanoseconds,通常ハッシュの上側標本.BuildNanoseconds);
        var 通常ハッシュの命中時間=(通常ハッシュ構築時間+入力形状.OuterRows*補間する(通常ハッシュの下側標本.HitNanoseconds,通常ハッシュの上側標本.HitNanoseconds))/1e6;
        var 通常ハッシュの非命中時間=(通常ハッシュ構築時間+入力形状.OuterRows*補間する(通常ハッシュの下側標本.MissNanoseconds,通常ハッシュの上側標本.MissNanoseconds))/1e6;
        var 構築時間=補間する(下限.BuildNanoseconds,上限.BuildNanoseconds);
        var ハッシュの命中時間=(構築時間+入力形状.OuterRows*補間する(下限.HashHitNanoseconds,上限.HashHitNanoseconds))/1e6;
        var ハッシュの非命中時間=(構築時間+入力形状.OuterRows*補間する(下限.HashMissNanoseconds,上限.HashMissNanoseconds))/1e6;
        var 主キー探索の命中時間=入力形状.OuterRows*補間する(下限.PointHitNanoseconds,上限.PointHitNanoseconds)/1e6;
        var 主キー探索の非命中時間=入力形状.OuterRows*補間する(下限.PointMissNanoseconds,上限.PointMissNanoseconds)/1e6;
        double? 整数ハッシュの命中時間=null,整数ハッシュの非命中時間=null;
        if(整数ハッシュを使用できるか){
            if(下限.ReservedInt32Hash is not{} 整数ハッシュの下側標本||上限.ReservedInt32Hash is not{} 整数ハッシュの上側標本
                ||!有効な単価か(整数ハッシュの下側標本.BuildNanoseconds)||!有効な単価か(整数ハッシュの下側標本.HitNanoseconds)||!有効な単価か(整数ハッシュの下側標本.MissNanoseconds)
                ||!有効な単価か(整数ハッシュの上側標本.BuildNanoseconds)||!有効な単価か(整数ハッシュの上側標本.HitNanoseconds)||!有効な単価か(整数ハッシュの上側標本.MissNanoseconds)){
                return 推定不能の判断を作る("Int32HashBasisUnavailable");
            }
            var 整数ハッシュの構築時間=補間する(整数ハッシュの下側標本.BuildNanoseconds,整数ハッシュの上側標本.BuildNanoseconds);
            整数ハッシュの命中時間=(整数ハッシュの構築時間+入力形状.OuterRows*補間する(整数ハッシュの下側標本.HitNanoseconds,整数ハッシュの上側標本.HitNanoseconds))/1e6;
            整数ハッシュの非命中時間=(整数ハッシュの構築時間+入力形状.OuterRows*補間する(整数ハッシュの下側標本.MissNanoseconds,整数ハッシュの上側標本.MissNanoseconds))/1e6;
        }
        var 方式選択=最速の方式を選ぶ(通常ハッシュの命中時間,ハッシュの命中時間,主キー探索の命中時間,整数ハッシュの命中時間??double.PositiveInfinity);
        if(方式選択!=最速の方式を選ぶ(通常ハッシュの非命中時間,ハッシュの非命中時間,主キー探索の非命中時間,整数ハッシュの非命中時間??double.PositiveInfinity)){方式選択=null;}
        return new(this.ComparisonId,方式選択 is null?"HitScenariosDisagree":"EstimatedSelection",方式選択,
            入力形状.OuterRows,入力形状.InnerRows,ハッシュの命中時間,ハッシュの非命中時間,主キー探索の命中時間,主キー探索の非命中時間){
            NullLiftedKey=NULLを許すか,OrdinaryHashHitMilliseconds=通常ハッシュの命中時間,OrdinaryHashMissMilliseconds=通常ハッシュの非命中時間,
            SupportsInt32Hash=整数ハッシュを使用できるか,ReservedInt32HashHitMilliseconds=整数ハッシュの命中時間,ReservedInt32HashMissMilliseconds=整数ハッシュの非命中時間
        };

        ResidentJoinDecision 推定不能の判断を作る(string 推定できない理由)=>new(this.ComparisonId,推定できない理由,null,校正入力?.OuterRows,校正入力?.InnerRows,null,null,null,null){
            NullLiftedKey=NULL許容キーか,SupportsInt32Hash=整数ハッシュを使用できるか
        };
        OrdinaryHashCosts? 通常ハッシュの単価を取得する(Anchor 代表計測値){
            var 費用一覧=NULLを許すか?代表計測値.NullLiftedOrdinaryHash:代表計測値.OrdinaryHash;
            if(費用一覧 is not null&&有効な単価か(費用一覧.BuildNanoseconds)&&有効な単価か(費用一覧.HitNanoseconds)&&有効な単価か(費用一覧.MissNanoseconds)){return 費用一覧;}
            return null;
        }
        static bool 有効な単価か(double 値)=>値>0&&double.IsFinite(値);
        static string? 最速の方式を選ぶ(double 通常ハッシュ時間,double 予約付きハッシュ時間,double 主キー探索時間,double 整数ハッシュ時間){
            if(通常ハッシュ時間<予約付きハッシュ時間&&通常ハッシュ時間<主キー探索時間&&通常ハッシュ時間<整数ハッシュ時間){return "Hash";}
            if(予約付きハッシュ時間<通常ハッシュ時間&&予約付きハッシュ時間<主キー探索時間&&予約付きハッシュ時間<整数ハッシュ時間){return "ReservedHash";}
            if(主キー探索時間<通常ハッシュ時間&&主キー探索時間<予約付きハッシュ時間&&主キー探索時間<整数ハッシュ時間){return "PrimaryKey";}
            if(整数ハッシュ時間<通常ハッシュ時間&&整数ハッシュ時間<予約付きハッシュ時間&&整数ハッシュ時間<主キー探索時間){return "ReservedHashInt32";}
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
