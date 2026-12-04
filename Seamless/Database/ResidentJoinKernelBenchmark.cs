using System.Diagnostics;
using Seamless.Execution;
using Seamless.Linq;
using Seamless.Transactions;
using Seamless.Transactions.Collections;

namespace Seamless.Database;

/// <summary>公開クエリを使わず、常駐する整数行で結合の演算単価を測定する。</summary>
internal static class 常駐結合の基礎計測器{
    private const int 探索回数=8192;
    private const int 定常試行数=6;
    private static readonly string[] 計測する処理=["Build","HashHit","HashMiss","PointHit","PointMiss",
        "OrdinaryHashBuild","OrdinaryHashHit","OrdinaryHashMiss",
        "NullLiftedOrdinaryHashBuild","NullLiftedOrdinaryHashHit","NullLiftedOrdinaryHashMiss",
        "ReservedInt32HashBuild","ReservedInt32HashHit","ReservedInt32HashMiss"];

    internal static async Task<ResidentJoinKernelProfile> 基礎単価を測定する(CancellationToken 取消トークン){
        var 開始時刻=Stopwatch.GetTimestamp();
        var 試行一覧=new List<ResidentJoinKernelProfile.Sample>();
        var 代表計測=new List<ResidentJoinKernelProfile.Anchor>();
        foreach(var 件数 in new[]{1,64,1024,4096}){
            取消トークン.ThrowIfCancellationRequested();
            using var データベース=new 計測用DB();
            var 行一覧=new 計測用行[件数];
            for(var 位置=0;位置<件数;位置++){行一覧[位置]=new(位置,位置+1);}
            if(データベース.Items.InsertRange(行一覧)!=件数){throw new InvalidOperationException("The kernel calibration rows were not installed.");}
            await using var 読取スコープ=await データベース.計測用の読取を開く(取消トークン).ConfigureAwait(false);
            var リレーション=データベース.GetTransactionCollection(読取スコープ,データベース.Items);
            if(リレーション.結合の入力条件を取得する() is not{} 結合負荷||結合負荷.Rows!=件数
                ||結合負荷.Residency!=(ulong)QueryStorageResidency.Resident||読取スコープ.QueryMemoryBudget is not{} 予算){
                throw new InvalidOperationException("The independent kernel calibration requires a resident read snapshot.");
            }
            var 入力=new ReadOnlyTransactionCollection<計測用キー,計測用行>(リレーション);
            using var ハッシュ=予約付きハッシュを構築する<計測用キー,生成形式のキー>();
            using var 整数ハッシュ=予約付きハッシュを構築する<int,直接の整数キー>();
            using var 通常ハッシュ=通常ハッシュを構築する<int,直接の整数キー>();
            using var NULL許容へ持ち上げたキー=通常ハッシュを構築する<int?,NULL許容の整数キー>();
            var 構築回数=Math.Clamp(4096/件数,1,256);
            for(var 反復番号=0;反復番号<=定常試行数;反復番号++){
                for(var 校正位置=0;校正位置<計測する処理.Length;校正位置++){
                    取消トークン.ThrowIfCancellationRequested();
                    var 処理カーネル=計測する処理[(反復番号+校正位置)%計測する処理.Length];
                    var 処理回数=処理カーネル.EndsWith("Build",StringComparison.Ordinal)?構築回数:探索回数;
                    var 計時開始時刻=Stopwatch.GetTimestamp();
                    var 一致数=処理カーネル switch{
                        "Build"=>予約付き探索表の構築を繰り返す<計測用キー,生成形式のキー>(),
                        "HashHit"=>予約付きハッシュを探索する<計測用キー,生成形式のキー>(ハッシュ,true),
                        "HashMiss"=>予約付きハッシュを探索する<計測用キー,生成形式のキー>(ハッシュ,false),
                        "PointHit"=>主キーを探索する(true),
                        "PointMiss"=>主キーを探索する(false),
                        "OrdinaryHashBuild"=>通常探索表の構築を繰り返す<int,直接の整数キー>(),
                        "OrdinaryHashHit"=>通常ハッシュを探索する<int,直接の整数キー>(in 通常ハッシュ,true),
                        "OrdinaryHashMiss"=>通常ハッシュを探索する<int,直接の整数キー>(in 通常ハッシュ,false),
                        "NullLiftedOrdinaryHashBuild"=>通常探索表の構築を繰り返す<int?,NULL許容の整数キー>(),
                        "NullLiftedOrdinaryHashHit"=>通常ハッシュを探索する<int?,NULL許容の整数キー>(in NULL許容へ持ち上げたキー,true),
                        "NullLiftedOrdinaryHashMiss"=>通常ハッシュを探索する<int?,NULL許容の整数キー>(in NULL許容へ持ち上げたキー,false),
                        "ReservedInt32HashBuild"=>予約付き探索表の構築を繰り返す<int,直接の整数キー>(),
                        "ReservedInt32HashHit"=>予約付きハッシュを探索する<int,直接の整数キー>(整数ハッシュ,true),
                        "ReservedInt32HashMiss"=>予約付きハッシュを探索する<int,直接の整数キー>(整数ハッシュ,false),
                        _=>throw new InvalidOperationException("Unknown join calibration operation.")
                    };
                    var 所要時間=Stopwatch.GetElapsedTime(計時開始時刻).TotalMilliseconds;
                    var 期待結果=処理カーネル.EndsWith("Miss",StringComparison.Ordinal)?0:処理回数;
                    if(一致数!=期待結果||所要時間<=0){throw new InvalidOperationException("A kernel calibration sample was invalid.");}
                    試行一覧.Add(new(Guid.NewGuid(),件数,反復番号,処理カーネル,処理回数,所要時間));
                }
            }
            代表計測.Add(new(件数,中央値を取得する("Build"),中央値を取得する("HashHit"),中央値を取得する("HashMiss"),中央値を取得する("PointHit"),中央値を取得する("PointMiss")){
                OrdinaryHash=new(中央値を取得する("OrdinaryHashBuild"),中央値を取得する("OrdinaryHashHit"),中央値を取得する("OrdinaryHashMiss")),
                NullLiftedOrdinaryHash=new(中央値を取得する("NullLiftedOrdinaryHashBuild"),中央値を取得する("NullLiftedOrdinaryHashHit"),中央値を取得する("NullLiftedOrdinaryHashMiss")),
                ReservedInt32Hash=new(中央値を取得する("ReservedInt32HashBuild"),中央値を取得する("ReservedInt32HashHit"),中央値を取得する("ReservedInt32HashMiss"))
            });

            double 中央値を取得する(string 観測した処理カーネル){
                var 定常試行=試行一覧.Where(標本=>標本.InnerRows==件数&&標本.Iteration>0&&標本.Kernel==観測した処理カーネル)
                    .Select(標本=>標本.Milliseconds*1e6/標本.Operations).Order().ToArray();
                return (定常試行[(定常試行.Length-1)/2]+定常試行[定常試行.Length/2])/2;
            }

            ReservedPrimaryKeyLookup<TKey,計測用行> 予約付きハッシュを構築する<TKey,TShape>() where TKey:notnull where TShape:struct,結合キーの生成規則<TKey>{
                var 探索表=ReservedPrimaryKeyLookup<TKey,計測用行>.TryCreate(static 比較する行=>TShape.整数から作る(比較する行.Id),件数,予算,out _)
                    ??throw new InvalidOperationException("The kernel calibration lookup cannot be reserved.");
                try{
                    foreach(var 行 in 入力){探索表.Add(行);}
                    return 探索表;
                }catch{探索表.Dispose();throw;}
            }

            int 予約付き探索表の構築を繰り返す<TKey,TShape>() where TKey:notnull where TShape:struct,結合キーの生成規則<TKey>{
                for(var 反復=0;反復<構築回数;反復++){
                    using var 校正作業=予約付きハッシュを構築する<TKey,TShape>();
                }
                return 構築回数;
            }

            ContiguousLookupBuilder<T,計測用行> 通常ハッシュを構築する<T,TShape>() where TShape:struct,結合キーの生成規則<T>{
                // 生成結合の読取専用ISetは、標準LINQに非列挙件数を返さない。
                var 探索表=new ContiguousLookupBuilder<T,計測用行>(0,0,null);
                try{
                    foreach(var 行 in 入力){探索表.Add(TShape.整数から作る(行.Id),行);}
                    探索表.PrepareProbe();
                    return 探索表;
                }catch{探索表.Dispose();throw;}
            }

            int 通常探索表の構築を繰り返す<T,TShape>() where TShape:struct,結合キーの生成規則<T>{
                for(var 反復=0;反復<構築回数;反復++){
                    using var 校正作業=通常ハッシュを構築する<T,TShape>();
                }
                return 構築回数;
            }

            int 通常ハッシュを探索する<T,TShape>(in ContiguousLookupBuilder<T,計測用行> 観測した探索表,bool 命中したか) where TShape:struct,結合キーの生成規則<T>{
                var 一致した行=0;
                var オフセット=命中したか?0:件数;
                for(var 位置=0;位置<探索回数;位置++){
                    var キー=オフセット+((位置*73)&(件数-1));
                    if(観測した探索表.TryGetRange(TShape.整数から作る(キー),out var 先頭位置,out var 終端)&&終端==先頭位置+1&&観測した探索表.Arranged[先頭位置].Value==キー+1){一致した行++;}
                }
                return 一致した行;
            }

            int 予約付きハッシュを探索する<TKey,TShape>(ReservedPrimaryKeyLookup<TKey,計測用行> 観測した探索表,bool 命中したか) where TKey:notnull where TShape:struct,結合キーの生成規則<TKey>{
                var 一致した行=0;
                var オフセット=命中したか?0:件数;
                for(var 位置=0;位置<探索回数;位置++){
                    var キー=オフセット+((位置*73)&(件数-1));
                    if(観測した探索表.TryGetValue(TShape.整数から作る(キー),out var 行)&&行.Value==キー+1){一致した行++;}
                }
                return 一致した行;
            }

            int 主キーを探索する(bool 命中したか){
                var 一致した行=0;
                var オフセット=命中したか?0:件数;
                for(var 位置=0;位置<探索回数;位置++){
                    var キー=オフセット+((位置*73)&(件数-1));
                    if(入力.TryGetValue(new(キー),out var 行)&&行.Value==キー+1){一致した行++;}
                }
                return 一致した行;
            }
        }
        return new(Guid.NewGuid(),ProfileEvidence.Current.LibraryVersion,Environment.ProcessorCount,
            Stopwatch.GetElapsedTime(開始時刻).TotalMilliseconds,試行一覧.ToArray(),代表計測.ToArray());
    }

    private interface 結合キーの生成規則<T>{static abstract T 整数から作る(int キー);}
    private readonly struct 直接の整数キー:結合キーの生成規則<int>{public static int 整数から作る(int キー)=>キー;}
    private readonly struct NULL許容の整数キー:結合キーの生成規則<int?>{public static int? 整数から作る(int キー)=>キー;}
    private readonly struct 生成形式のキー:結合キーの生成規則<計測用キー>{public static 計測用キー 整数から作る(int キー)=>new(キー);}
    private readonly record struct 計測用キー(int Id){
        // SchemaGeneration の単一 int キーと同じ等値・ハッシュ規則で測る。
        public bool Equals(計測用キー other)=>RecordValueStrategy<int>.Equals(this.Id,other.Id);
        public override int GetHashCode()=>unchecked(((int)2166136261^RecordValueStrategy<int>.GetHashCode(this.Id))*16777619);
    }
    private readonly record struct 計測用行(int Id,int Value);
    private sealed class 計測用DB():DatabaseContainer(DatabaseContainerOptions.InMemory with{
        RecordSerialization=DatabaseRecordSerialization.CanonicalV1,MemorySize=4L<<20,IndexSize=128
    }){
        internal Table<計測用キー,計測用行> Items=>this.Table<計測用キー,計測用行>(static 比較する行=>new(比較する行.Id));
        protected override void EnsureTransactionSchema()=>_=this.Items;
        internal ValueTask<TransactionScope> 計測用の読取を開く(CancellationToken 取消トークン)=>this.BeginReadOnlyTransactionScopeAsync(取消トークン);
    }
}
