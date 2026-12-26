using EqualityEmpty = Seamless.Collections.Tsavorite.EqualityEmpty;
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SpanByteStoreAllocator = Tsavorite.core.SpanByteAllocator<
    Tsavorite.core.StoreFunctions<
        Tsavorite.core.SpanByteComparer,
        Tsavorite.core.DefaultRecordTriggers
    >
>;
using SpanByteStoreFunctions = Tsavorite.core.StoreFunctions<
    Tsavorite.core.SpanByteComparer,
    Tsavorite.core.DefaultRecordTriggers
>;
using Garnet.common;
using Seamless.Collections;
using Tsavorite.core;
using Seamless.Execution;
namespace Seamless.Collections.Tsavorite;

public interface IHistoryStrategy<TSelf> where TSelf:struct,IHistoryStrategy<TSelf>{
    static abstract bool Invoke(ref TSelf self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long commitVersion,bool deleted);
}

internal enum HistoryInitialLogReason{LogOrderNotAllowed,InitialLogNotMarked,ReadVersionBeforeInitialLog,InitialLogChanged,LogResident,UniqueInitialLogOnDevice}

public sealed partial class HistoryStore{
    internal readonly HistoryStructureGate Structure=new();
    private (long Version,long Begin,long End,long Generation) uniqueInitialLog;
    private readonly object reservations=new();
    private long pendingAppendBytes;
    internal void RecordUniqueInitialLog(long version){
        using var structure=this.Structure.Write();
        var log=this.Store.Log;
        this.uniqueInitialLog=(version,log.BeginAddress,log.TailAddress,this.generation);
    }
    // 呼び出し元が構造の読取を保持する間だけ有効。版の追加や回収後は索引から可視版を選ぶ。
    internal ITsavoriteScanIterator? OpenUniqueInitialLog(long readVersion,out HistoryInitialLogReason reason,QueryScanInput? input=null){
        var (version,begin,end,generation)=this.uniqueInitialLog;
        var log=this.Store.Log;
        if(version<=0){reason=HistoryInitialLogReason.InitialLogNotMarked;return null;}
        if(version>readVersion){reason=HistoryInitialLogReason.ReadVersionBeforeInitialLog;return null;}
        if(generation!=this.generation||begin!=log.BeginAddress||end!=log.TailAddress){reason=HistoryInitialLogReason.InitialLogChanged;return null;}
        if(begin>=log.HeadAddress){reason=HistoryInitialLogReason.LogResident;return null;}
        reason=HistoryInitialLogReason.UniqueInitialLogOnDevice;
        using var binding=input?.Open();
        return log.Scan(begin,end);
    }

    internal static void RecordScanDecision((int Partition,int TableId) table,long readVersion,HistoryInitialLogReason reason){
        if(QueryProfiler.Current is not{} profiler){return;}
        var explanation=reason.ToString();
        string route;
        OptimizationDecisionCandidate[] candidates;
        if(reason==HistoryInitialLogReason.UniqueInitialLogOnDevice){
            route="InitialLog";
            candidates=[new("InitialLog","Selected",explanation),new("HashIndex","Available","EligibleButInitialLogSelected")];
        }else{
            route="HashIndex";
            candidates=[new("InitialLog","Excluded",explanation),new("HashIndex","Selected",explanation)];
        }
        profiler.RecordDecision(new("HistoryScan",null,route,explanation,candidates){
            Partition=table.Partition,TableId=table.TableId,ReadVersion=readVersion
        });
    }
    internal ResourceBudget? GetIndexedReadAheadBudget(){
        var log=this.Store.Log;
        if(log.BeginAddress>=log.HeadAddress){return null;}
        if(!AppContext.TryGetSwitch(Scans.IndexScan<SpanByteStoreFunctions,SpanByteStoreAllocator>.ReadAheadSwitch,out var enabled)||!enabled){return null;}
        return this.SerializationBudget;
    }
    public HistoryAppendReservation ReserveAppend(long bytes){
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock(this.reservations){
            // WAL受付前に同時準備済みの追加分も覆う。最小estimateで件数の上界を求め、
            // 耐久化後のInstallで初めて溢れpoolの予約不足になることを防ぐ。
            var pending=checked(this.pendingAppendBytes+bytes);var minimum=this.EstimateAppendBytes(0,0);
            this.EnsureOverflowCapacity(checked((pending+minimum-1)/minimum));
            var target=checked(this.Store.Log.TailAddress+this.pendingAppendBytes+bytes);this.EnsureHistoryCapacity(target);
            this.pendingAppendBytes=checked(this.pendingAppendBytes+bytes);return new(this,bytes);
        }
    }
    internal void EnsureHistoryCapacity(long tail){
        if(this.Kind==StoreKind.Memory){
            var maximum=checked(this.Store.Log.BufferSize*this.PageBytes);var required=checked(tail-this.Store.Log.BeginAddress+this.PageBytes*2);
            if(required>maximum){throw new ResourceLimitException(ResourceLimitKind.Memory,required,maximum);}
        }
        this.EnsureCapacity(tail,0,0);
    }
    internal void ReleaseAppend(long bytes){lock(this.reservations){this.pendingAppendBytes-=bytes;}}
    public long EstimateAppendBytes(int keyBytes,int rowBytes){
        ArgumentOutOfRangeException.ThrowIfNegative(keyBytes);ArgumentOutOfRangeException.ThrowIfNegative(rowBytes);
        StoredEntryTooLargeException.ThrowIfTooLarge(keyBytes,checked(rowBytes+HistoryFunctions.HeaderBytes));
        var size=checked((long)keyBytes+rowBytes+HistoryFunctions.HeaderBytes+128);
        if(size>this.PageBytes){throw new ResourceLimitException(ResourceLimitKind.Memory,size,this.PageBytes);}
        return checked(size*2);
    }
}

public sealed class HistoryAppendReservation:IDisposable{
    private HistoryStore? owner;
    private readonly long bytes;
    internal HistoryAppendReservation(HistoryStore owner,long bytes){this.owner=owner;this.bytes=bytes;}
    public void Dispose()=>Interlocked.Exchange(ref this.owner,null)?.ReleaseAppend(this.bytes);
}

public sealed partial class HistoryAccessor{
    internal unsafe void RemoveDeletedHeads(){
        using var deletes=this.store.Store.NewSession<FixedSpanByteKey,EqualityEmpty,bool,EqualityEmpty,ContainsDelete>(new());
        using var scan=this.store.Store.Log.Scan(this.store.Store.Log.BeginAddress,this.store.Store.Log.TailAddress);
        while(scan.GetNext()){
            if(scan.Info.Tombstone){continue;}var latest=this.ReadRecord(scan.Key);
            if(!latest.HasValue||latest.Value.Address.Address!=scan.CurrentAddress||!latest.Value.Deleted){continue;}
            var key=latest.Value.Key;var input=default(EqualityEmpty);var output=false;var options=new RMWOptions();Status status;
            this.store.EnsureCapacity(this.store.Store.Log.TailAddress,key.Length,0);
            fixed(byte* pointer=key){
                status=deletes.BasicContext.RMW((FixedSpanByteKey)key,ref input,ref output,ref options);
                if(status.IsPending){deletes.BasicContext.CompletePendingWithOutputs(out var completed,wait:true);using(completed){if(!completed.Next()){throw new IOException("The history deletion completed without a result.");}status=completed.Current.Status;}}
            }
            if(!status.IsCompletedSuccessfully){throw new IOException("The history tombstone cleanup failed: "+status);}
        }
    }
    public void IterateRecords<TStrategy>(ref TStrategy strategy,long readVersion) where TStrategy:struct,IHistoryStrategy<TStrategy>{
        this.IterateRecords(ref strategy,readVersion,allowLogOrder:false);
    }
    internal void IterateRecords<TStrategy>(ref TStrategy strategy,long readVersion,bool allowLogOrder,QueryScanInput? input=null,
        (int Partition,int TableId)? decisionTable=null) where TStrategy:struct,IHistoryStrategy<TStrategy>{
        ObjectDisposedException.ThrowIf(this.disposed,this);using var structure=this.store.Structure.Read();
        var reason=HistoryInitialLogReason.LogOrderNotAllowed;
        using var sequential=allowLogOrder?this.store.OpenUniqueInitialLog(readVersion,out reason,input):null;
        if(sequential is not null){
            if(decisionTable is{} table){HistoryStore.RecordScanDecision(table,readVersion,reason);}
            while(sequential.GetNext()&&VisitInitialRecord(sequential,ref strategy)){}
            return;
        }
        var functions=new HistoryIteration<TStrategy>(this,strategy,readVersion);
        var budget=allowLogOrder?this.store.GetIndexedReadAheadBudget():null;
        using var scan=new Scans.IndexScan<SpanByteStoreFunctions,SpanByteStoreAllocator>(this.store.Store,long.MaxValue,
            readAheadBudget:budget,tracePages:allowLogOrder,input:input);
        try{
            if(decisionTable is{} table){HistoryStore.RecordScanDecision(table,readVersion,reason);}
            if(scan.CanPrefetch){scan.NextWithPrefetch(ref functions);}
            else{scan.Next(ref functions);}
        }
        finally{strategy=functions.Strategy;}
    }
    internal void IterateRange<TStrategy>(ref TStrategy strategy,long readVersion,long begin,long end,Scans.IndexedScanNumaSamples? numaSamples,
        IndexedScanPageTimeline? workerTimeline) where TStrategy:struct,IHistoryStrategy<TStrategy>{
        ObjectDisposedException.ThrowIf(this.disposed,this);
        var functions=new HistoryIteration<TStrategy>(this,strategy,readVersion);
        using var scan=new Scans.IndexScan<SpanByteStoreFunctions,SpanByteStoreAllocator>(this.store.Store,long.MaxValue,begin,end,numaSamples,workerTimeline:workerTimeline);
        try{scan.Next(ref functions);}
        finally{strategy=functions.Strategy;}
    }
    public long SnapshotEndAddress=>this.store.Store.Log.TailAddress;
    /// <summary>索引カーソルから有限の行数だけコピーする。</summary>
    internal IReadOnlyList<HistoryRecord> ReadSnapshotBatch(long readVersion,Scans.IndexScan<SpanByteStoreFunctions,SpanByteStoreAllocator> scan,int maximumRows=64){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);ObjectDisposedException.ThrowIf(this.disposed,this);
        if(maximumRows>256){throw new ArgumentOutOfRangeException(nameof(maximumRows));}
        var strategy=new HistoryBatch(maximumRows);var functions=new HistoryIteration<HistoryBatch>(this,strategy,readVersion);
        if(maximumRows>1&&scan.CanPrefetch){scan.NextWithPrefetch(ref functions);}
        else{scan.Next(ref functions);}
        return functions.Strategy.Rows;
    }
    public HistorySnapshotCursor OpenSnapshot(long readVersion){ObjectDisposedException.ThrowIf(this.disposed,this);return new(this.store,this.region,readVersion);}
    internal HistorySnapshotCursor OpenUnorderedSnapshot(long readVersion,QueryScanInput? input){
        ObjectDisposedException.ThrowIf(this.disposed,this);return new(this.store,this.region,readVersion,allowLogOrder:true,input:input);
    }
    internal static bool VisitInitialRecord<TStrategy>(ITsavoriteScanIterator scan,ref TStrategy strategy) where TStrategy:struct,IHistoryStrategy<TStrategy>{
        var value=scan.ValueSpan;
        var header=HistoryFunctions.Decode(value);
        return TStrategy.Invoke(ref strategy,scan.KeyBytes,value[HistoryFunctions.HeaderBytes..],header.Version,header.Deleted);
    }
    internal struct HistoryBatch(int maximum):IHistoryStrategy<HistoryBatch>{
        internal readonly List<HistoryRecord> Rows=[];
        private readonly int maximum=maximum;
        public static bool Invoke(ref HistoryBatch self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long version,bool deleted){
            self.Rows.Add(new(key.ToArray(),row.ToArray(),version,deleted,default,default));return self.Rows.Count<self.maximum;
        }
    }
    private sealed class HistoryIteration<TStrategy>(HistoryAccessor access,TStrategy strategy,long readVersion):IScanIteratorFunctions where TStrategy:struct,IHistoryStrategy<TStrategy>{
        internal TStrategy Strategy=strategy;
        public bool Reader<T>(in T source,RecordMetadata metadata,long numberOfRecords,out CursorRecordResult result) where T:ISourceLogRecord{
            result=CursorRecordResult.Accept;var header=HistoryFunctions.Decode(source.ValueSpan);
            if(header.Version<=readVersion){return TStrategy.Invoke(ref this.Strategy,source.KeyBytes,source.ValueSpan[HistoryFunctions.HeaderBytes..],header.Version,header.Deleted);}
            var visible=access.ReadVisibleRecord(source.KeyBytes,readVersion);
            if(!visible.HasValue){result=CursorRecordResult.Skip;return true;}
            return TStrategy.Invoke(ref this.Strategy,visible.Value.Key,visible.Value.Row,visible.Value.CommitVersion,visible.Value.Deleted);
        }
        public bool OnStart(long beginAddress,long endAddress)=>true;
        public void OnStop(bool completed,long numberOfRecords){}
        public void OnException(Exception exception,long numberOfRecords){}
    }
}

/// <summary>索引の世代と履歴を固定し、行を有界バッチで返す。</summary>
public sealed class HistorySnapshotCursor:IDisposable{
    private readonly object ranges=new();
    private readonly HistoryStore store;
    private readonly ParallelRegionState? region;
    private readonly long version,until;
    private readonly IDisposable structure;
    private readonly TsavoriteKV<SpanByteStoreFunctions,SpanByteStoreAllocator>.IndexChainCursor index;
    private readonly ITsavoriteScanIterator? sequential;
    private readonly ResourceBudget? readAheadBudget;
    private readonly bool traceIndexedPages;
    private readonly QueryScanInput? scanInput;
    private Scans.IndexScan<SpanByteStoreFunctions,SpanByteStoreAllocator>? scan;
    private long cursor;
    private bool scanFinished;
    private bool disposed;
    internal readonly HistoryInitialLogReason InitialLogReason;
    internal HistorySnapshotCursor(HistoryStore store,ParallelRegionState? region,long version,bool allowLogOrder=false,QueryScanInput? input=null){
        this.store=store;this.region=region;this.version=version;this.traceIndexedPages=allowLogOrder;this.scanInput=input;
        store.OnAccessorCreated(region);
        try{
            this.structure=store.Structure.Read();
            try{
                this.sequential=allowLogOrder?store.OpenUniqueInitialLog(version,out this.InitialLogReason,input):null;
                try{
                    if(allowLogOrder&&this.sequential is null){this.readAheadBudget=store.GetIndexedReadAheadBudget();}
                    this.index=store.Store.OpenIndexChainCursor();this.until=store.Store.IndexSize;
                }
                catch{this.sequential?.Dispose();throw;}
            }
            catch{this.structure.Dispose();throw;}
        }catch{store.OnAccessorDisposed(region,false,0);throw;}
    }
    private const int DefaultPagesPerRange=2;
    private long BucketsPerPage=>Math.Max(1,this.store.PageBytes/64);
    /// <summary>索引のバケット範囲の分割数の上限。</summary>
    public int AvailablePartitions{
        get{
            var bucketsPerRange=this.BucketsPerPage*DefaultPagesPerRange;
            return checked((int)Math.Min(int.MaxValue,(this.until-this.cursor+bucketsPerRange-1)/bucketsPerRange));
        }
    }
    internal bool TrySamplePrimaryNuma(Span<int> nodes,out int sampled,out long totalPages){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        return this.index.TrySamplePrimaryNuma(nodes,out sampled,out totalPages);
    }
    internal long LogHeadAddress=>this.store.Store.Log.HeadAddress;
    // 呼び出し元は範囲を使う全ワーカーの終了を待ってから巻き戻す。
    internal void RewindParallelRanges(){
        lock(this.ranges){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            this.cursor=0;
        }
    }
    /// <summary>
    /// 一つの有界chunkを取得して処理する。走査構造はcursorのownerが全worker終了まで保持する。
    /// ReadBatchと混在させず、全workerの終了前にcursorをDisposeしないこと。
    /// native session/epochはこの呼出し内だけで所有する。
    /// </summary>
    public bool IterateNextRange<TStrategy>(ref TStrategy strategy,int maximumPages=DefaultPagesPerRange) where TStrategy:struct,IHistoryStrategy<TStrategy>{
        return this.IterateNextRange(ref strategy,null,maximumPages);
    }
    internal bool IterateNextRange<TStrategy>(ref TStrategy strategy,Scans.IndexedScanNumaSamples? numaSamples,int maximumPages=DefaultPagesPerRange,
        IndexedScanPageTimeline? workerTimeline=null)
        where TStrategy:struct,IHistoryStrategy<TStrategy>{
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPages);long begin,end;
        lock(this.ranges){
            ObjectDisposedException.ThrowIf(this.disposed,this);if(this.cursor>=this.until){return false;}
            begin=this.cursor;end=Math.Min(this.until,checked(begin+this.BucketsPerPage*maximumPages));this.cursor=end;
        }
        using var access=new HistoryAccessor(this.store,this.region);access.IterateRange(ref strategy,this.version,begin,end,numaSamples,workerTimeline);return true;
    }
    public IReadOnlyList<HistoryRecord> ReadBatch(int maximumRows=64){
        ObjectDisposedException.ThrowIf(this.disposed,this);if(this.scanFinished){return [];}
        if(this.sequential is{} sequential){
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
            if(maximumRows>256){throw new ArgumentOutOfRangeException(nameof(maximumRows));}
            var batch=new HistoryAccessor.HistoryBatch(maximumRows);
            while(sequential.GetNext()&&HistoryAccessor.VisitInitialRecord(sequential,ref batch)){}
            this.scanFinished=batch.Rows.Count<maximumRows;
            return batch.Rows;
        }
        using var access=new HistoryAccessor(this.store,this.region);
        this.scan??=new(this.store.Store,long.MaxValue,readAheadBudget:this.readAheadBudget,
            tracePages:this.traceIndexedPages,input:this.scanInput);
        var rows=access.ReadSnapshotBatch(this.version,this.scan,maximumRows);
        if(rows.Count<maximumRows){this.scanFinished=true;this.scan.Dispose();this.scan=null;}
        return rows;
    }
    public void Dispose(){
        if(this.disposed){return;}
        this.disposed=true;
        try{try{this.scan?.Dispose();}finally{this.sequential?.Dispose();}}
        finally{try{this.index.Dispose();}finally{try{this.structure.Dispose();}finally{this.store.OnAccessorDisposed(this.region,false,0);}}}
    }
}
