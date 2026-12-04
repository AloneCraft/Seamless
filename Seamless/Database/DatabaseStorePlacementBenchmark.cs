using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Seamless.Collections.Tsavorite;
using Seamless.Execution;
using Seamless.Execution.Codecs;
using ExecutionStore=Seamless.Execution.Store;

namespace Seamless.Database;

internal sealed record DatabaseStorePlacementTrial(bool Candidate,int Iteration,double ReadMilliseconds){
    internal double? ProcessCpuMilliseconds{get;init;}
    internal long? ThreadAllocatedBytes{get;init;}
    internal long? PeakReservedMemoryBytes{get;init;}
}
internal sealed record DatabaseStorePlacementResult(long ReadPosition,long Rows,DatabaseStorePlacementTrial[] Trials){
    internal (QueryStorageReadSummary Source,QueryStorageReadSummary Candidate)? ReadDiagnostics{get;init;}
}

public abstract partial class DatabaseContainer{
    // 比較用ストアの親フォルダーは呼出元が許可済みの作業領域から選ぶ。
    internal DatabaseStorePlacementResult CompareStorePlacement<TKey,TRecord>(StoredTable<TKey,TRecord> table,
        string baselineWorkRoot,string candidateWorkRoot,CancellationToken cancellation,bool captureReadDiagnostics=false)
        where TKey:struct where TRecord:struct{
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineWorkRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateWorkRoot);
        if(QueryProfiler.Current is not null){throw new InvalidOperationException("Store comparisons require detailed profiling to be disabled.");}
        if(this.Options.RecordSerialization!=DatabaseRecordSerialization.CanonicalV1){
            throw new NotSupportedException("Store comparisons require canonical record encoding.");
        }
        cancellation.ThrowIfCancellationRequested();
        baselineWorkRoot=Path.TrimEndingDirectorySeparator(Path.GetFullPath(baselineWorkRoot));
        candidateWorkRoot=Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateWorkRoot));
        if(string.Equals(baselineWorkRoot,candidateWorkRoot,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)){
            throw new ArgumentException("The baseline and candidate work directories must differ.",nameof(candidateWorkRoot));
        }

        using var baseline=ExecutionStore.CreateTemporary(temporaryDirectory:baselineWorkRoot,parentBudget:this.executionResources.Budget);
        using var candidate=ExecutionStore.CreateTemporary(temporaryDirectory:candidateWorkRoot,parentBudget:this.executionResources.Budget);
        var tuning=this.CurrentTableTuning(table.Name);
        long position,copied=0;
        using(var baselineData=baseline.CreateTsavorite<TKey,TRecord>(table.Name,tuning))
        using(var candidateData=candidate.CreateTsavorite<TKey,TRecord>(table.Name,tuning))
        using(var baselineRows=this.CreateCurrentDictionary(baselineData))
        using(var candidateRows=this.CreateCurrentDictionary(candidateData)){
            if(baseline.GetGrowth(table.Name).Descriptor!=candidate.GetGrowth(table.Name).Descriptor){
                throw new InvalidOperationException("The comparison stores resolved different growth policies.");
            }
            // 同じ一回の読取を分けて書き、後続のコミットはどちらにも反映しない。
            using(var source=this.BeginStoreCopy(table,cancellation)){
                position=source.BaselineLsn;
                for(var batch=source.Snapshot.ReadNext();!batch.IsEmpty;batch=source.Snapshot.ReadNext()){
                    foreach(var pair in batch.Span){
                        cancellation.ThrowIfCancellationRequested();
                        baselineRows.Add(pair.Key,pair.Value);
                        candidateRows.Add(pair.Key,pair.Value);
                        copied++;
                    }
                }
            }
            cancellation.ThrowIfCancellationRequested();
            if(baseline.GetCurrentSettings(table.Name)!=candidate.GetCurrentSettings(table.Name)){
                throw new InvalidOperationException("The comparison stores resolved different storage settings.");
            }
            baseline.Save();
            cancellation.ThrowIfCancellationRequested();
            candidate.Save();
        }

        // 両側とも保存済み状態から開く。OS やデバイスのキャッシュは操作しない。
        using var baselineRead=baseline.CreateTsavorite<TKey,TRecord>(table.Name,tuning);
        using var candidateRead=candidate.CreateTsavorite<TKey,TRecord>(table.Name,tuning);
        using var left=this.CreateCurrentDictionary(baselineRead);
        using var right=this.CreateCurrentDictionary(candidateRead);
        const int steadyTrials=6;
        var trials=new List<DatabaseStorePlacementTrial>(2*(steadyTrials+1));
        using var process=captureReadDiagnostics&&(OperatingSystem.IsWindows()||OperatingSystem.IsLinux())?Process.GetCurrentProcess():null;
        byte[]? expected=null;
        for(var iteration=0;iteration<=steadyTrials;iteration++){
            if(iteration%2==0){
                trials.Add(Measure(false,iteration,left,baseline.Budget));
                trials.Add(Measure(true,iteration,right,candidate.Budget));
            }else{
                trials.Add(Measure(true,iteration,right,candidate.Budget));
                trials.Add(Measure(false,iteration,left,baseline.Budget));
            }
        }
        return new(position,copied,trials.ToArray()){
            ReadDiagnostics=captureReadDiagnostics?(Capture(left),Capture(right)):null
        };

        DatabaseStorePlacementTrial Measure(bool isCandidate,int iteration,
            global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord> rows,ResourceBudget budget){
            if(!captureReadDiagnostics){return new(isCandidate,iteration,Read(rows));}

            budget.ResetPeakMemory();
            process?.Refresh();
            var cpuBefore=process?.TotalProcessorTime;
            var allocationBefore=GC.GetAllocatedBytesForCurrentThread();
            var readMilliseconds=Read(rows);
            var threadAllocatedBytes=GC.GetAllocatedBytesForCurrentThread()-allocationBefore;
            process?.Refresh();
            var cpuAfter=process?.TotalProcessorTime;
            return new(isCandidate,iteration,readMilliseconds){
                ProcessCpuMilliseconds=(cpuAfter-cpuBefore)?.TotalMilliseconds,
                ThreadAllocatedBytes=threadAllocatedBytes,
                PeakReservedMemoryBytes=budget.PeakMemoryBytes,
            };
        }

        QueryStorageReadSummary Capture(global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord> rows){
            using var probe=QueryStorageReadProbe.Begin();
            _=Read(rows);
            return probe.Snapshot();
        }

        double Read(global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord> rows){
            cancellation.ThrowIfCancellationRequested();
            if(rows is not IndexedStoreSnapshotSource<TKey,TRecord> indexed){
                throw new NotSupportedException("The comparison store does not support indexed scans.");
            }
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> length=stackalloc byte[sizeof(int)];
            long count=0,verificationTicks=0;
            var started=Stopwatch.GetTimestamp();
            using(var scan=indexed.OpenIndexedSnapshot()){
                for(var batch=scan.ReadNext();!batch.IsEmpty;batch=scan.ReadNext()){
                    var verifyStarted=Stopwatch.GetTimestamp();
                    foreach(var pair in batch.Span){
                        cancellation.ThrowIfCancellationRequested();
                        var key=pair.Key;
                        var value=pair.Value;
                        var keyBytes=CanonicalSerializer<TKey>.Serialize(ref key);
                        BinaryPrimitives.WriteInt32LittleEndian(length,keyBytes.Length);
                        hash.AppendData(length);
                        hash.AppendData(keyBytes);
                        var valueBytes=CanonicalSerializer<TRecord>.Serialize(ref value);
                        BinaryPrimitives.WriteInt32LittleEndian(length,valueBytes.Length);
                        hash.AppendData(length);
                        hash.AppendData(valueBytes);
                        count++;
                    }
                    verificationTicks+=Stopwatch.GetTimestamp()-verifyStarted;
                }
            }
            var elapsed=Stopwatch.GetElapsedTime(0,Stopwatch.GetTimestamp()-started-verificationTicks);
            var digest=hash.GetHashAndReset();
            if(count!=copied||expected is not null&&!expected.AsSpan().SequenceEqual(digest)){
                throw new InvalidDataException("The placement scans differ in key, row value, count, or index scan order.");
            }
            expected??=digest;
            return elapsed.TotalMilliseconds;
        }
    }
}
