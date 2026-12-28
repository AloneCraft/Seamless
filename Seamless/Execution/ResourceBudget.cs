using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
namespace Seamless.Execution;
public sealed class ResourceBudget{
    internal object Gate{get;}
    public ResourceBudget? Parent{get;}
    private readonly long memoryLimit;
    private readonly long storageLimit;
    private long memory;
    private long storage;
    private long peakMemory;
    private HashSet<MemoryPeakObservation>? memoryPeakObservers;
    private long peakStorage;
    private long temporaryReadBytes;
    private long temporaryWrittenBytes;
    private QueryPlacementState? queryPlacement;
    internal sealed record 結合方式の固定指定のスナップショット(Assembly 公開アセンブリ,ImmutableDictionary<string,ImportedJoinComparisonMode> 箇所別の方式);
    private 結合方式の固定指定のスナップショット? 公開済みの固定指定;
    internal 結合方式の固定指定のスナップショット? 結合方式の固定指定=>Volatile.Read(ref this.公開済みの固定指定);
    internal void 結合方式の固定指定を公開する(Assembly 公開アセンブリ,ImmutableDictionary<string,ImportedJoinComparisonMode> 固定指定一覧)=>
        Volatile.Write(ref this.公開済みの固定指定,固定指定一覧.Count==0?null:new 結合方式の固定指定のスナップショット(公開アセンブリ,固定指定一覧));
    internal sealed record 結合校正のスナップショット(Assembly 公開アセンブリ,ImmutableDictionary<string,取り込み結合費用校正> 箇所別の校正値);
    internal sealed record ストア移動に伴う校正の更新(結合校正のスナップショット 以前の校正,結合校正のスナップショット? 次の校正);
    private 結合校正のスナップショット? 結合校正一覧;
    internal 結合校正のスナップショット? 公開済み結合校正=>Volatile.Read(ref this.結合校正一覧);
    internal Func<(long? 設定版,double 許容遅延率)>? 結合校正設定を読む{get;set;}
    internal void 結合校正を公開する(Assembly 対象アセンブリ,string 演算箇所,取り込み結合費用校正 校正){
        lock(this.Gate){
            var 現在の校正一覧=this.公開済み結合校正;
            var 箇所別校正=ReferenceEquals(現在の校正一覧?.公開アセンブリ,対象アセンブリ)?現在の校正一覧!.箇所別の校正値:ImmutableDictionary<string,取り込み結合費用校正>.Empty;
            Volatile.Write(ref this.結合校正一覧,new(対象アセンブリ,箇所別校正.SetItem(演算箇所,校正)));
        }
    }
    internal void すべての結合校正を失効させる(){
        if(this.公開済み結合校正 is null)
            return;
        lock(this.Gate){Volatile.Write(ref this.結合校正一覧,null);}
    }
    internal ストア移動に伴う校正の更新? ストア移動後の校正を準備する(string 対象表,long 以前の世代,long 次の世代){
        if(this.公開済み結合校正 is not{} 以前の値){return null;}
        var 保持済み=ImmutableDictionary.CreateBuilder<string,取り込み結合費用校正>(StringComparer.Ordinal);
        foreach(var (演算箇所,校正値) in 以前の値.箇所別の校正値){
            if(校正値.Input.StoreRevision==以前の世代&&校正値.StorageScope is{Count:>0} ストア一覧&&!ストア一覧.Contains(対象表)){
                保持済み.Add(演算箇所,校正値 with{Input=校正値.Input with{StoreRevision=次の世代}});
            }
        }
        if(保持済み.Count==0){return new(以前の値,null);}
        return new(以前の値,以前の値 with{箇所別の校正値=保持済み.ToImmutable()});
    }
    internal void ストア移動後の校正を反映する(ストア移動に伴う校正の更新? 校正の更新){
        if(校正の更新 is null){return;}
        lock(this.Gate){
            if(ReferenceEquals(this.公開済み結合校正,校正の更新.以前の校正)){Volatile.Write(ref this.結合校正一覧,校正の更新.次の校正);}
        }
    }
    internal void 結合校正を失効させる(string 演算箇所){
        lock(this.Gate){
            if(this.公開済み結合校正 is not{} 現在の校正一覧)
                return;
            var 残りの校正=現在の校正一覧.箇所別の校正値.Remove(演算箇所);
            Volatile.Write(ref this.結合校正一覧,残りの校正.Count==0?null:現在の校正一覧 with{箇所別の校正値=残りの校正});
        }
    }
    internal QueryPlacementState? QueryPlacement=>Volatile.Read(ref this.queryPlacement)??this.Parent?.QueryPlacement;
    internal void AttachQueryPlacement(QueryPlacementState placement){
        var existing=Interlocked.CompareExchange(ref this.queryPlacement,placement,null);
        if(existing is not null&&!ReferenceEquals(existing,placement)){
            throw new InvalidOperationException("A different query placement owner is already attached.");
        }
    }
    public ResourceBudget(long memoryLimitBytes,long temporaryStorageLimitBytes):this(memoryLimitBytes,temporaryStorageLimitBytes,null){}
    private ResourceBudget(long memoryLimitBytes,long temporaryStorageLimitBytes,ResourceBudget? parent){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoryLimitBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(temporaryStorageLimitBytes);
        this.memoryLimit=memoryLimitBytes;
        this.storageLimit=temporaryStorageLimitBytes;
        this.Parent=parent;
        this.Gate=parent?.Gate??new object();
    }
    public ResourceBudget CreateChild(long memoryLimitBytes,long temporaryStorageLimitBytes)=>new(memoryLimitBytes,temporaryStorageLimitBytes,this);
    public long MemoryLimitBytes=>this.memoryLimit;
    public long TemporaryStorageLimitBytes=>this.storageLimit;
    public long MemoryBytes{get{lock(this.Gate){return this.memory;}}}
    public long AvailableMemoryBytes{get{lock(this.Gate){var available=long.MaxValue;for(var budget=this;budget is not null;budget=budget.Parent){available=Math.Min(available,budget.memoryLimit-budget.memory);}return available;}}}
    internal long AvailableTemporaryStorageBytes{
        get{
            lock(this.Gate){
                var available=long.MaxValue;
                for(var budget=this;budget is not null;budget=budget.Parent){
                    available=Math.Min(available,budget.storageLimit-budget.storage);
                }
                return available;
            }
        }
    }
    public long TemporaryStorageBytes{get{lock(this.Gate){return this.storage;}}}
    public long PeakMemoryBytes{get{lock(this.Gate){return this.peakMemory;}}}
    public long PeakTemporaryStorageBytes{get{lock(this.Gate){return this.peakStorage;}}}
    // 他の測定や製品処理が使用しない比較専用ストアの予算で呼ぶ。親のピークは変更しない。
    internal void ResetPeakMemory(){
        lock(this.Gate){this.peakMemory=this.memory;}
    }
    internal MemoryPeakObservation ObserveMemoryPeak(){
        lock(this.Gate){
            var observer=new MemoryPeakObservation(this,this.memory);
            (this.memoryPeakObservers??=new()).Add(observer);
            return observer;
        }
    }
    internal sealed class MemoryPeakObservation(ResourceBudget budget,long initial):IDisposable{
        private long peak=initial;
        internal long PeakBytes=>Volatile.Read(ref this.peak);
        internal void Record(long total){this.peak=Math.Max(this.peak,total);}
        public void Dispose(){lock(budget.Gate){budget.memoryPeakObservers?.Remove(this);}}
    }
    /// <summary>この予算の一時ファイルと子予算で読み出した論理バイト数。</summary>
    public long TemporaryReadBytes=>Volatile.Read(ref this.temporaryReadBytes);
    /// <summary>この予算の一時ファイルと子予算で書き込んだ論理バイト数。</summary>
    public long TemporaryWrittenBytes=>Volatile.Read(ref this.temporaryWrittenBytes);
    internal void RecordTemporaryRead(int bytes){
        for(var budget=this;budget is not null;budget=budget.Parent){Interlocked.Add(ref budget.temporaryReadBytes,bytes);}
    }
    internal void RecordTemporaryWrite(int bytes){
        for(var budget=this;budget is not null;budget=budget.Parent){Interlocked.Add(ref budget.temporaryWrittenBytes,bytes);}
    }
    public ResourceReservation ReserveMemory(long bytes)=>new(this,ResourceLimitKind.Memory,bytes);
    public ResourceReservation ReserveTemporaryStorage(long bytes)=>new(this,ResourceLimitKind.TemporaryStorage,bytes);
    // 共同枠は保持量に対する追加制約。祖先のメモリ使用量には実予約だけを加える。
    internal MemoryPool CreateMemoryPool(long limit)=>new(this.Gate,limit);
    internal ResourceReservation ReserveMemory(long bytes,MemoryPool pool)=>new(this,ResourceLimitKind.Memory,bytes,pool);
    internal sealed class MemoryPool(object gate,long limit){
        internal readonly object Gate=gate;
        internal readonly long Limit=limit;
        internal long Used;
    }
    internal void AdjustUnderLock(ResourceLimitKind kind,long delta){
        // 階層全体で同じロックを共有し、全祖先の検証後に会計を確定する。
        System.Diagnostics.Debug.Assert(Monitor.IsEntered(this.Gate));
        for(var budget=this;budget is not null;budget=budget.Parent){
            long current=budget.storage,limit=budget.storageLimit;
            if(kind==ResourceLimitKind.Memory){current=budget.memory;limit=budget.memoryLimit;}
            if(delta>limit-current){throw new ResourceLimitException(kind,delta,limit);}
            if(checked(current+delta)<0){throw new InvalidOperationException("A resource reservation was released more than once.");}
        }
        for(var budget=this;budget is not null;budget=budget.Parent){
            if(kind==ResourceLimitKind.Memory){
                budget.memory+=delta;budget.peakMemory=Math.Max(budget.peakMemory,budget.memory);
                if(budget.memoryPeakObservers is{} observers){foreach(var observer in observers){observer.Record(budget.memory);}}
            }
            else{budget.storage+=delta;budget.peakStorage=Math.Max(budget.peakStorage,budget.storage);}
        }
    }
}
public sealed class ResourceReservation:IDisposable{
    private readonly ResourceBudget budget;
    private readonly ResourceLimitKind kind;
    private readonly ResourceBudget.MemoryPool? pool;
    private long bytes;
    private bool disposed;
    internal ResourceReservation(ResourceBudget budget,ResourceLimitKind kind,long bytes,ResourceBudget.MemoryPool? pool=null){
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if(pool is not null&&(!ReferenceEquals(pool.Gate,budget.Gate)||kind!=ResourceLimitKind.Memory)){
            throw new ArgumentException("The memory pool must share the reservation's budget gate.",nameof(pool));
        }
        this.budget=budget;this.kind=kind;
        this.pool=pool;
        lock(this.budget.Gate){
            this.AdjustUnderLock(bytes);
            this.bytes=bytes;
        }
    }
    public long Bytes=>Volatile.Read(ref this.bytes);
    public void Resize(long bytes){
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock(this.budget.Gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            this.AdjustUnderLock(checked(bytes-this.bytes));
            this.bytes=bytes;
        }
    }
    internal bool TryResize(long bytes){
        try{this.Resize(bytes);return true;}
        catch(ResourceLimitException){return false;}
    }
    /// <summary>いまの量に足し引きする。複数のスレッドから呼んでよい。</summary>
    internal void Add(long delta){
        lock(this.budget.Gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            this.AdjustUnderLock(delta);
            this.bytes=checked(this.bytes+delta);
        }
    }
    internal bool TryAdd(long delta){
        try{this.Add(delta);return true;}
        catch(ResourceLimitException){return false;}
    }
    /// <summary>返す。予約をもう破棄していれば、そのときに全部返しているので何もしない。</summary>
    internal void Return(long delta){
        lock(this.budget.Gate){
            if(this.disposed){return;}
            this.AdjustUnderLock(-delta);
            this.bytes-=delta;
        }
    }
    private void AdjustUnderLock(long delta){
        if(this.pool is{} pool&&delta>pool.Limit-pool.Used){throw new ResourceLimitException(this.kind,delta,pool.Limit);}
        this.budget.AdjustUnderLock(this.kind,delta);
        if(this.pool is not null){this.pool.Used+=delta;}
    }
    public void Dispose(){
        lock(this.budget.Gate){
            if(this.disposed){return;}
            this.AdjustUnderLock(-this.bytes);
            this.bytes=0;this.disposed=true;
        }
    }
}
