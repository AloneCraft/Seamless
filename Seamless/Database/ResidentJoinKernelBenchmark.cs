using System.Diagnostics;
using Seamless.Execution;
using Seamless.Linq;
using Seamless.Transactions;
using Seamless.Transactions.Collections;

namespace Seamless.Database;

/// <summary>公開クエリを使わず、常駐する整数行で結合の演算単価を測定する。</summary>
internal static class ResidentJoinKernelBenchmark{
    private const int ProbeOperations=8192;
    private const int SteadyTrials=6;
    private static readonly string[] kernels=["Build","HashHit","HashMiss","PointHit","PointMiss",
        "OrdinaryHashBuild","OrdinaryHashHit","OrdinaryHashMiss",
        "NullLiftedOrdinaryHashBuild","NullLiftedOrdinaryHashHit","NullLiftedOrdinaryHashMiss",
        "ReservedInt32HashBuild","ReservedInt32HashHit","ReservedInt32HashMiss"];

    internal static async Task<ResidentJoinKernelProfile> MeasureAsync(CancellationToken cancellation){
        var start=Stopwatch.GetTimestamp();
        var samples=new List<ResidentJoinKernelProfile.Sample>();
        var anchors=new List<ResidentJoinKernelProfile.Anchor>();
        foreach(var count in new[]{1,64,1024,4096}){
            cancellation.ThrowIfCancellationRequested();
            using var database=new ProbeDatabase();
            var rows=new ProbeRow[count];
            for(var index=0;index<count;index++){rows[index]=new(index,index+1);}
            if(database.Items.InsertRange(rows)!=count){throw new InvalidOperationException("The kernel calibration rows were not installed.");}
            await using var scope=await database.OpenReadAsync(cancellation).ConfigureAwait(false);
            var relation=database.GetTransactionCollection(scope,database.Items);
            if(relation.TryGetJoinWorkload() is not{} workload||workload.Rows!=count
                ||workload.Residency!=(ulong)QueryStorageResidency.Resident||scope.QueryMemoryBudget is not{} budget){
                throw new InvalidOperationException("The independent kernel calibration requires a resident read snapshot.");
            }
            var input=new ReadOnlyTransactionCollection<ProbeKey,ProbeRow>(relation);
            using var hash=BuildReservedHash<ProbeKey,GeneratedKey>();
            using var int32Hash=BuildReservedHash<int,DirectKey>();
            using var ordinary=BuildOrdinaryHash<int,DirectKey>();
            using var nullLifted=BuildOrdinaryHash<int?,NullLiftedKey>();
            var builds=Math.Clamp(4096/count,1,256);
            for(var iteration=0;iteration<=SteadyTrials;iteration++){
                for(var position=0;position<kernels.Length;position++){
                    cancellation.ThrowIfCancellationRequested();
                    var kernel=kernels[(iteration+position)%kernels.Length];
                    var operations=kernel.EndsWith("Build",StringComparison.Ordinal)?builds:ProbeOperations;
                    var began=Stopwatch.GetTimestamp();
                    var countMatched=kernel switch{
                        "Build"=>BuildReservedMany<ProbeKey,GeneratedKey>(),
                        "HashHit"=>ProbeReservedHash<ProbeKey,GeneratedKey>(hash,true),
                        "HashMiss"=>ProbeReservedHash<ProbeKey,GeneratedKey>(hash,false),
                        "PointHit"=>ProbePoint(true),
                        "PointMiss"=>ProbePoint(false),
                        "OrdinaryHashBuild"=>BuildOrdinaryMany<int,DirectKey>(),
                        "OrdinaryHashHit"=>ProbeOrdinaryHash<int,DirectKey>(in ordinary,true),
                        "OrdinaryHashMiss"=>ProbeOrdinaryHash<int,DirectKey>(in ordinary,false),
                        "NullLiftedOrdinaryHashBuild"=>BuildOrdinaryMany<int?,NullLiftedKey>(),
                        "NullLiftedOrdinaryHashHit"=>ProbeOrdinaryHash<int?,NullLiftedKey>(in nullLifted,true),
                        "NullLiftedOrdinaryHashMiss"=>ProbeOrdinaryHash<int?,NullLiftedKey>(in nullLifted,false),
                        "ReservedInt32HashBuild"=>BuildReservedMany<int,DirectKey>(),
                        "ReservedInt32HashHit"=>ProbeReservedHash<int,DirectKey>(int32Hash,true),
                        "ReservedInt32HashMiss"=>ProbeReservedHash<int,DirectKey>(int32Hash,false),
                        _=>throw new InvalidOperationException("Unknown join calibration operation.")
                    };
                    var duration=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                    var expected=kernel.EndsWith("Miss",StringComparison.Ordinal)?0:operations;
                    if(countMatched!=expected||duration<=0){throw new InvalidOperationException("A kernel calibration sample was invalid.");}
                    samples.Add(new(Guid.NewGuid(),count,iteration,kernel,operations,duration));
                }
            }
            anchors.Add(new(count,Median("Build"),Median("HashHit"),Median("HashMiss"),Median("PointHit"),Median("PointMiss")){
                OrdinaryHash=new(Median("OrdinaryHashBuild"),Median("OrdinaryHashHit"),Median("OrdinaryHashMiss")),
                NullLiftedOrdinaryHash=new(Median("NullLiftedOrdinaryHashBuild"),Median("NullLiftedOrdinaryHashHit"),Median("NullLiftedOrdinaryHashMiss")),
                ReservedInt32Hash=new(Median("ReservedInt32HashBuild"),Median("ReservedInt32HashHit"),Median("ReservedInt32HashMiss"))
            });

            double Median(string kernel){
                var steady=samples.Where(sample=>sample.InnerRows==count&&sample.Iteration>0&&sample.Kernel==kernel)
                    .Select(sample=>sample.Milliseconds*1e6/sample.Operations).Order().ToArray();
                return (steady[(steady.Length-1)/2]+steady[steady.Length/2])/2;
            }

            ReservedPrimaryKeyLookup<TKey,ProbeRow> BuildReservedHash<TKey,TShape>() where TKey:notnull where TShape:struct,IJoinKeyShape<TKey>{
                var lookup=ReservedPrimaryKeyLookup<TKey,ProbeRow>.TryCreate(static row=>TShape.From(row.Id),count,budget,out _)
                    ??throw new InvalidOperationException("The kernel calibration lookup cannot be reserved.");
                try{
                    foreach(var row in input){lookup.Add(row);}
                    return lookup;
                }catch{lookup.Dispose();throw;}
            }

            int BuildReservedMany<TKey,TShape>() where TKey:notnull where TShape:struct,IJoinKeyShape<TKey>{
                for(var repeat=0;repeat<builds;repeat++){
                    using var work=BuildReservedHash<TKey,TShape>();
                }
                return builds;
            }

            ContiguousLookupBuilder<T,ProbeRow> BuildOrdinaryHash<T,TShape>() where TShape:struct,IJoinKeyShape<T>{
                // 生成結合の読取専用ISetは、標準LINQに非列挙件数を返さない。
                var lookup=new ContiguousLookupBuilder<T,ProbeRow>(0,0,null);
                try{
                    foreach(var row in input){lookup.Add(TShape.From(row.Id),row);}
                    lookup.PrepareProbe();
                    return lookup;
                }catch{lookup.Dispose();throw;}
            }

            int BuildOrdinaryMany<T,TShape>() where TShape:struct,IJoinKeyShape<T>{
                for(var repeat=0;repeat<builds;repeat++){
                    using var work=BuildOrdinaryHash<T,TShape>();
                }
                return builds;
            }

            int ProbeOrdinaryHash<T,TShape>(in ContiguousLookupBuilder<T,ProbeRow> lookup,bool hit) where TShape:struct,IJoinKeyShape<T>{
                var matches=0;
                var offset=hit?0:count;
                for(var index=0;index<ProbeOperations;index++){
                    var key=offset+((index*73)&(count-1));
                    if(lookup.TryGetRange(TShape.From(key),out var begin,out var end)&&end==begin+1&&lookup.Arranged[begin].Value==key+1){matches++;}
                }
                return matches;
            }

            int ProbeReservedHash<TKey,TShape>(ReservedPrimaryKeyLookup<TKey,ProbeRow> lookup,bool hit) where TKey:notnull where TShape:struct,IJoinKeyShape<TKey>{
                var matches=0;
                var offset=hit?0:count;
                for(var index=0;index<ProbeOperations;index++){
                    var key=offset+((index*73)&(count-1));
                    if(lookup.TryGetValue(TShape.From(key),out var row)&&row.Value==key+1){matches++;}
                }
                return matches;
            }

            int ProbePoint(bool hit){
                var matches=0;
                var offset=hit?0:count;
                for(var index=0;index<ProbeOperations;index++){
                    var key=offset+((index*73)&(count-1));
                    if(input.TryGetValue(new(key),out var row)&&row.Value==key+1){matches++;}
                }
                return matches;
            }
        }
        return new(Guid.NewGuid(),ProfileEvidence.Current.LibraryVersion,Environment.ProcessorCount,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds,samples.ToArray(),anchors.ToArray());
    }

    private interface IJoinKeyShape<T>{static abstract T From(int key);}
    private readonly struct DirectKey:IJoinKeyShape<int>{public static int From(int key)=>key;}
    private readonly struct NullLiftedKey:IJoinKeyShape<int?>{public static int? From(int key)=>key;}
    private readonly struct GeneratedKey:IJoinKeyShape<ProbeKey>{public static ProbeKey From(int key)=>new(key);}
    private readonly record struct ProbeKey(int Id){
        // SchemaGeneration の単一 int キーと同じ等値・ハッシュ規則で測る。
        public bool Equals(ProbeKey other)=>RecordValueStrategy<int>.Equals(this.Id,other.Id);
        public override int GetHashCode()=>unchecked(((int)2166136261^RecordValueStrategy<int>.GetHashCode(this.Id))*16777619);
    }
    private readonly record struct ProbeRow(int Id,int Value);
    private sealed class ProbeDatabase():DatabaseContainer(DatabaseContainerOptions.InMemory with{
        RecordSerialization=DatabaseRecordSerialization.CanonicalV1,MemorySize=4L<<20,IndexSize=128
    }){
        internal Table<ProbeKey,ProbeRow> Items=>this.Table<ProbeKey,ProbeRow>(static row=>new(row.Id));
        protected override void EnsureTransactionSchema()=>_=this.Items;
        internal ValueTask<TransactionScope> OpenReadAsync(CancellationToken cancellation)=>this.BeginReadOnlyTransactionScopeAsync(cancellation);
    }
}
