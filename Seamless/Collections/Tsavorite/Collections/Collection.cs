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
namespace Seamless.Collections.Tsavorite;

/// <summary>
/// 操作用オブジェクトの共通基底。<typeparamref name="TMode"/> はシングル用(<see cref="ExclusiveAccess"/>)か
/// マルチ用(<see cref="ParallelAccess"/>)かを表す構造体で、件数の管理と索引の拡大の有無を JIT が型ごとに決める(操作ごとの判定はしない)。
/// </summary>
[DebuggerDisplay("EntryCount={EntryCount}")]
public abstract class Collection<
    TKey,
    TValue,
    TReadOutput,
    TAddInput,
    TReadFunctions,
    TAddFunctions,
    TContainsDeleteFunctions,
    TStoreFunctions,
    TAllocator,
    TMode
>:IDisposable,global::Seamless.Execution.IQueryStorageSource where TReadFunctions : struct, ISessionFunctions<
        EqualityEmpty,
        TReadOutput,
        EqualityEmpty
    >,
    ICreate<TReadFunctions>
    where TAddFunctions : struct, ISessionFunctions<
        TAddInput,
        bool,
        EqualityEmpty
    >,
    ICreate<TAddFunctions>
    where TContainsDeleteFunctions : struct, ISessionFunctions<
        EqualityEmpty,
        bool,
        EqualityEmpty
    >,
    ICreate<TContainsDeleteFunctions>
    where TStoreFunctions : IStoreFunctions
    where TAllocator : IAllocator<
        TStoreFunctions
    >
    where TMode : struct, IAccessMode {
    internal Scans.IndexScan<TStoreFunctions,TAllocator> OpenScan(long untilAddress=-1)=>new(this.Store,untilAddress);
    private protected TsavoriteKV<TStoreFunctions,TAllocator>.IndexedSnapshotLease PinIndexedSnapshot()=>this.CollectionStore.PinIndexedSnapshot();

    internal bool WantsSequentialScan=>Scans.Lookup.SequentialRequested&&this.Store.Log.HeadAddress>this.Store.Log.BeginAddress;

    internal bool ReadSequential<TScanFunctions>(ref TScanFunctions functions,ref long cursor,long untilAddress,int batchSize)
        where TScanFunctions:IScanIteratorFunctions=>
        Scans.Lookup.Next(this.Store,ref functions,ref cursor,untilAddress,batchSize);

    internal void ScanAll<TScanFunctions>(ref TScanFunctions functions)
        where TScanFunctions:IScanIteratorFunctions{
        using var scan=this.OpenScan();
        scan.Next(ref functions);
    }
    /// <summary>
    /// 生存レコードをデシリアライズしてチャンクへ格納する。
    /// 列挙時はResetChunkでCountを初期化して再利用する。
    /// </summary>
    public abstract class IterateLookupIteratorFunctions_List<T>:IScanIteratorFunctions {
        private const int MinimumScanChunkLength = 4096;
        private static readonly T[] EmptyChunk = [];
        // collectible T の SharedArrayPool<T> は collectible thread-static を使用する。
        // 世代が所有する通常のプールで、アンロード後の TLS index 再利用を避ける。
        // https://github.com/dotnet/runtime/issues/134928
        private static readonly ArrayPool<T> ScanChunks=typeof(T).IsCollectible?ArrayPool<T>.Create():ArrayPool<T>.Shared;
        // 走査バッファは列挙 1 回につき 1 本必要になる。new すると int で 16KB、参照型で 32KB を
        // 毎 foreach ごとに確保することになり、Tsavorite ベンチマークの割り当ての大半を占めていた。
        // 列挙子の Dispose で返却する(返却後は EmptyChunk に差し替わるので Accept は書き込まない)。
        public T[] Chunk = ScanChunks.Rent(Math.Max(Const.Chunk_Length,MinimumScanChunkLength));
        public int Count;
        private long LastAcceptedAddress;
        public void ResetChunk() {
            // Dispose 済みの列挙子を Reset() して再利用する経路では返却済みなので、ここで借り直す。
            // 借り直さないと Accept が常に EndBatch を返し、MoveNext の while(true) が抜けられない。
            if(ReferenceEquals(this.Chunk,EmptyChunk)) {
                this.Chunk=ScanChunks.Rent(Math.Max(Const.Chunk_Length,MinimumScanChunkLength));
            }
            this.Count=0;
            this.LastAcceptedAddress=0;
        }
        public void ReturnChunk() {
            var rented = this.Chunk;
            if(ReferenceEquals(rented,EmptyChunk)) {
                return;
            }
            this.Chunk=EmptyChunk;
            this.Count=0;
            this.LastAcceptedAddress=0;
            ScanChunks.Return(rented,clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
        }
        // Reader は 1 レコードにつき 1 回呼ばれる最内ループである。ここから ShouldRead / Deserialize を
        // ジェネリック仮想メソッドとして呼ぶと、レコードごとにジェネリックディクショナリ探索を伴う
        // 仮想ディスパッチが 2 回入り、走査時間の 1 割以上を占める。派生 sealed クラス側で Reader を
        // 実装し、脱シリアライズを静的呼び出し(inline 可能)にするため、共通のチャンク処理だけを
        // 非仮想の Accept として残す。
        public abstract bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult)
            where TSourceLogRecord : ISourceLogRecord;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected bool Accept(T value,RecordMetadata recordMetadata,out CursorRecordResult cursorRecordResult) {
            if(this.Count>=this.Chunk.Length) {
                if(recordMetadata.Address==this.LastAcceptedAddress) {
                    cursorRecordResult=CursorRecordResult.Skip|CursorRecordResult.EndBatch;
                } else {
                    cursorRecordResult=CursorRecordResult.Skip|CursorRecordResult.EndBatch|CursorRecordResult.RetryLastRecord;
                }
                return true;
            }

            this.Chunk[this.Count++]=value;
            this.LastAcceptedAddress=recordMetadata.Address;
            cursorRecordResult=CursorRecordResult.Accept;
            return true;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected static bool Skip(out CursorRecordResult cursorRecordResult) {
            cursorRecordResult=CursorRecordResult.Skip;
            return true;
        }
        public bool OnStart(long beginAddress,long endAddress) => true;
        public void OnStop(bool completed,long numberOfRecords) {
        }
        public void OnException(Exception exception,long numberOfRecords) {
        }
    }
    private protected ClientSession<
        FixedSpanByteKey,
        EqualityEmpty,
        TReadOutput,
        EqualityEmpty,
        TReadFunctions,
        TStoreFunctions,
        TAllocator
    > ReadSession { get; private set; } = null!;
    private protected ClientSession<
        FixedSpanByteKey,
        TAddInput,
        bool,
        EqualityEmpty,
        TAddFunctions,
        TStoreFunctions,
        TAllocator
    > Add_ClientSession { get; private set; } = null!;
    private protected ClientSession<
        FixedSpanByteKey,
        EqualityEmpty,
        bool,
        EqualityEmpty,
        TContainsDeleteFunctions,
        TStoreFunctions,
        TAllocator
    > ContainsDeleteSession { get; private set; } = null!;
    private readonly int ThreadOwnerManagedThreadId = Environment.CurrentManagedThreadId;
    private int ThreadAffinityWarningRaised;
    private readonly CollectionStore<
        TKey,
        TValue,
        TStoreFunctions,
        TAllocator
    > CollectionStore;
    internal global::Seamless.Execution.ResourceBudget? SerializationBudget=>this.CollectionStore.SerializationBudget;
    string? global::Seamless.Execution.IQueryStorageSource.StorageDirectory=>this.CollectionStore.QueryStorageDirectory;
    global::Seamless.Execution.ResourceBudget? global::Seamless.Execution.IQueryStorageSource.StorageBudget=>this.SerializationBudget;
    bool global::Seamless.Execution.IQueryStorageSource.TryGetKnownRowCount(out long rows)=>
        this.CollectionStore.TryGetManagedCount(out rows);
    bool global::Seamless.Execution.IQueryStorageSource.TryGetStorageWorkload(out long rows,out bool evicted){
        var log=this.Store.Log;
        evicted=log.HeadAddress==log.TailAddress;
        if(!evicted&&log.HeadAddress>log.BeginAddress){rows=0;return false;}
        return this.CollectionStore.TryGetManagedCount(out rows);
    }
    bool global::Seamless.Execution.IQueryStorageSource.TryGetJoinStorageWorkload(out long rows,out global::Seamless.Execution.QueryStorageResidency residency){
        residency=default;
        if(!this.CollectionStore.TryGetManagedCount(out rows)){return false;}
        var log=this.Store.Log;
        var head=log.HeadAddress;
        if(rows==0||head<=log.BeginAddress){residency=global::Seamless.Execution.QueryStorageResidency.Resident;}
        else if(head>=log.TailAddress){residency=global::Seamless.Execution.QueryStorageResidency.Evicted;}
        else{residency=global::Seamless.Execution.QueryStorageResidency.PartiallyResident;}
        return true;
    }
    private protected TsavoriteKV<TStoreFunctions,TAllocator> Store => this.CollectionStore.Store;
    public TryAddResult TryAdd(TKey Key,TValue Value) {
        this.VerifyThreadAffinity();
        return this.PrivateTryAdd(Key,Value);
    }
    public void Add(TKey Key,TValue Value) {
        var Result = this.TryAdd(Key,Value);
        switch(Result) {
            case TryAddResult.LogFull:
                throw this.ThrowLogFull();
            case TryAddResult.KeyAlreadyExists:
                throw new ArgumentException($"An item with the same key has already been added. Key: {Key}");
        }
        Debug.Assert(Result==TryAddResult.Success);
    }
    /// <summary>
    /// 件数。データ本体が管理している件数を返す(O(1))。件数を戻せない読み込みのあとなどで不明なら、全走査で数え直す。
    /// ICollection{T}.Count は O(1) を期待されており、System.Linq の TryGetNonEnumeratedCount も呼ぶので、書き込みのたびに数え直さない。
    /// 件数の窓口はシングル用の型だけが公開する(マルチ用は毎回数える ScanCount)。
    /// </summary>
    private protected long GetLongCountCore() {
        this.VerifyThreadAffinity(nameof(this.GetLongCountCore));
        return this.CollectionStore.GetLongCountFromAccessor();
    }
    // 件数を管理するのはシングル用だけ。TMode は構造体なので、マルチ用ではこの判定ごと JIT が消す。
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected void OnInserted() => this.AddCountDelta(1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected void OnRemoved() => this.AddCountDelta(-1);
    // 集合演算も 1 件ずつの結果(新しく足した・消した)をここへ渡す。件数を「不明」にしないので、演算の途中で例外になっても、それまでの増減は正しく残る。
    // シングル用はデータ本体の件数を直接増減する。マルチ用はこのオブジェクトだけの増減に貯め(1 つのスレッドだけが使うので排他命令は要らない)、
    // 破棄したときに並列区間へ足し込む。区間を閉じると、区間を開いたときの件数にその合計を足したものが件数になる。
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected void AddCountDelta(long delta) {
        if(TMode.IsExclusive) {
            this.CollectionStore.AddManagedCount(delta);
        } else {
            this.parallelCountDelta+=delta;
        }
    }
    private long parallelCountDelta;
    private protected unsafe bool PrivateProtectedContainsKey(ReadOnlySpan<byte> KeyBytes) {
        using var operation=this.BeginContainsRead();
        var Session = this.ContainsDeleteSession;
        var Output = false;
        Status Status;
        // FixedSpanByteKey requires the key span to stay fixed through any pending completion.
        // Tsavorite2 resolves Pending before leaving the block, so fixed avoids extra copies/GCHandle.
        fixed(byte* _ = KeyBytes) {
            Status=Session.BasicContext.Read((FixedSpanByteKey)KeyBytes,ref Output);
            Status=Pending(Session,Status,ref Output);
        }
        return Status.Found;
    }
    protected Collection(
        CollectionStore<
            TKey,
            TValue,
            TStoreFunctions,
            TAllocator
        > CollectionStore
    ) : this(CollectionStore,null) {
    }
    /// <summary><paramref name="region"/> は並列区間のマルチ用、null はシングル用。</summary>
    private protected Collection(
        CollectionStore<
            TKey,
            TValue,
            TStoreFunctions,
            TAllocator
        > CollectionStore,
        ParallelRegionState? region
    ) {
        this.CollectionStore=CollectionStore;
        this.region=region;
        // セッションを作る前に権利を取る。取れなければ(例外)、ファイナライザは何も返さない。
        CollectionStore.OnAccessorCreated(region);
        this.claimed=1;
        try {
            this.RecreateCoreSessions();
        } catch {
            this.AbortConstruction();
            throw;
        }
    }
    // マルチ用なら作った並列区間。シングル用は null。
    private readonly ParallelRegionState? region;
    // 1 なら、データ本体から操作用オブジェクトの権利を取っている。破棄・構築の失敗・ファイナライザのどれか 1 回だけが返す。
    private int claimed;
    private void ReleaseClaim(bool fromFinalizer) {
        if(Interlocked.Exchange(ref this.claimed,0)==1) {
            this.CollectionStore.OnAccessorDisposed(this.region,fromFinalizer,this.parallelCountDelta);
        }
    }
    /// <summary>件数を全走査で数える(マルチ用の ScanCount)。数えた件数は残さない。</summary>
    private protected long ScanCountCore() {
        this.VerifyThreadAffinity(nameof(this.ScanCountCore));
        return this.CollectionStore.ScanCount();
    }
    /// <summary>
    /// コンストラクタの途中で失敗したときに呼ぶ。作ったセッションと権利をすぐ返す(ファイナライザに任せると GC まで権利が残る)。
    /// 後始末の失敗は捨てて、呼び出し側が構築の失敗の例外をそのまま投げ直す。
    /// </summary>
    private protected void AbortConstruction() {
        this.disposed=true;
        try {
            this.DisposeAdditionalSessions();
            this.DisposeCoreSessions();
        } catch {
        } finally {
            this.ReleaseClaim(fromFinalizer: false);
            GC.SuppressFinalize(this);
        }
    }
    private void RecreateCoreSessions() {
        var Store = this.CollectionStore.Store;
        this.ReadSession=Store.NewSession<
            FixedSpanByteKey,
            EqualityEmpty,
            TReadOutput,
            EqualityEmpty,
            TReadFunctions
        >(TReadFunctions.Create(this.SerializationBudget));
        this.Add_ClientSession=Store.NewSession<
            FixedSpanByteKey,
            TAddInput,
            bool,
            EqualityEmpty,
            TAddFunctions
        >(TAddFunctions.Create(this.SerializationBudget));
        this.ContainsDeleteSession=Store.NewSession<
            FixedSpanByteKey,
            EqualityEmpty,
            bool,
            EqualityEmpty,
            TContainsDeleteFunctions
        >(TContainsDeleteFunctions.Create(this.SerializationBudget));
    }
    private void DisposeCoreSessions() {
        CompletePendingAndDispose(this.ReadSession);
        CompletePendingAndDispose(this.Add_ClientSession);
        CompletePendingAndDispose(this.ContainsDeleteSession);
    }
    private protected virtual void DisposeAdditionalSessions() {
    }
    private protected virtual void RecreateAdditionalSessions() {
    }
    private protected static void CompletePendingAndDispose<TInput0, TOutput0, TSessionFunctions0>(
        ClientSession<
            FixedSpanByteKey,
            TInput0,
            TOutput0,
            EqualityEmpty,
            TSessionFunctions0,
            TStoreFunctions,
            TAllocator
        > session)
        where TSessionFunctions0 : struct, ISessionFunctions<
            TInput0,
            TOutput0,
            EqualityEmpty
        > {
        // コンストラクタの途中で失敗したときは、まだ作っていないセッションがある。
        if(session is null) {
            return;
        }
        session.BasicContext.CompletePending(wait: true);
        session.Dispose();
    }
    // 全削除。ログを捨てるので、他の操作用オブジェクトが無いシングル用の型だけが公開する。
    private protected void ClearCore() {
        this.VerifyThreadAffinity(nameof(this.ClearCore));
        if(this.Store.IndexedSnapshotActive){throw new InvalidOperationException("Cannot clear a store being copied.");}
        this.DisposeAdditionalSessions();
        this.DisposeCoreSessions();
        this.CollectionStore.BeginClear();
        this.CollectionStore.Store.Reset();
        this.CollectionStore.ResetCapacity();
        this.CollectionStore.SetManagedCount(0);
        this.RecreateCoreSessions();
        this.RecreateAdditionalSessions();
    }
    public virtual void Refresh() {
        this.VerifyThreadAffinity();
        // Refresh() performs log truncation/segment deletion, then recreates sessions.
        // Dispose active sessions, reset store, then recreate session objects.
        this.DisposeAdditionalSessions();
        this.DisposeCoreSessions();
        this.RecreateCoreSessions();
        this.RecreateAdditionalSessions();
    }
    public bool TryGetValue(TKey Key,[MaybeNullWhen(false)] out TValue Value) {
        this.VerifyThreadAffinity();
        var Status = this.Read(Key,out Value);
        if(Status.NotFound) {
            Value=default;
            return false;
        }
        return true;
    }
    private protected abstract TryAddResult PrivateTryAdd(TKey Key,TValue Value);
    private protected static Status Pending<
        TInput0,
        TOutput0,
        TSessionFunctions0
    >(
        ClientSession<
            FixedSpanByteKey,
            TInput0,
            TOutput0,
            EqualityEmpty,
            TSessionFunctions0,
            TStoreFunctions,
            TAllocator
        > Session,
        Status Status
    )
    where TSessionFunctions0 : struct, ISessionFunctions<
        TInput0,
        TOutput0,
        EqualityEmpty
    > {
        if(Status.IsPending) {
            Session.BasicContext.CompletePendingWithOutputs(out var CompletedOutputs,wait: true);
            try {
                if(!CompletedOutputs.Next()) {
                } else {
                    Status=CompletedOutputs.Current.Status;
                }
            } finally {
                DisposeCompletedOutputs(ref CompletedOutputs);
            }
        } else {
        }
        return Status;
    }
    private protected static Status Pending<
        TInput0,
        TOutput0,
        TSessionFunctions0
    >(
        ClientSession<
            FixedSpanByteKey,
            TInput0,
            TOutput0,
            EqualityEmpty,
            TSessionFunctions0,
            TStoreFunctions,
            TAllocator
        > Session,
        Status Status,
        ref TOutput0 Output
    )
    where TSessionFunctions0 : struct, ISessionFunctions<
        TInput0,
        TOutput0,
        EqualityEmpty
    > {
        if(Status.IsPending) {
            Session.BasicContext.CompletePendingWithOutputs(out var CompletedOutputs,wait: true);
            try {
                if(!CompletedOutputs.Next()) {
                } else {
                    Status=CompletedOutputs.Current.Status;
                    Output=CompletedOutputs.Current.Output;
                }
            } finally {
                DisposeCompletedOutputs(ref CompletedOutputs);
            }
        } else {
        }
        return Status;
    }
    private static void DisposeCompletedOutputs<TInput0, TOutput0>(
        ref CompletedOutputIterator<TInput0,TOutput0,EqualityEmpty> completedOutputs
    ) {
        try {
            completedOutputs.Dispose();
        } catch(NullReferenceException) {
            // Tsavorite 2.0 beta can throw while clearing heap fields for a completed
            // disk record whose heap object was never populated. The operation result
            // has already been consumed; do not turn that cleanup bug into an Add/Read failure.
        }
    }
    // 作業リストの置き場所と、そのディスク予約。共通ストアから作った場合はストアのフォルダと上限に従う。
    private protected string CreateWorkListPath(string operationName) => this.CollectionStore.CreateWorkListPath(operationName);
    private protected CollectionStore<TKey,TValue,TStoreFunctions,TAllocator>.WorkListQuota? CreateWorkListQuota() => this.CollectionStore.CreateWorkListQuota();
    private protected static void DeleteTemporaryWorkListPath(string path) {
        var directoryPath = Path.GetDirectoryName(path);
        if(string.IsNullOrEmpty(directoryPath))
            return;
        try {
            Directory.Delete(directoryPath,recursive: true);
        } catch {
        }
    }
    private protected interface IIterateLookupForEachStrategy<TSelf>
        where TSelf : struct, IIterateLookupForEachStrategy<TSelf> {
        static abstract bool Reader<TSourceLogRecord>(
            ref TSelf self,
            in TSourceLogRecord logRecord,
            RecordMetadata recordMetadata,
            long numberOfRecords,
            out CursorRecordResult cursorRecordResult)
            where TSourceLogRecord : ISourceLogRecord;
    }
    private protected struct IterateLookupForEachIterator<TStrategy>(TStrategy strategy):IScanIteratorFunctions
        where TStrategy : struct, IIterateLookupForEachStrategy<TStrategy> {
        public TStrategy Strategy = strategy;
        public bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult)
            where TSourceLogRecord : ISourceLogRecord {
            if(logRecord.Info.Tombstone) {
                cursorRecordResult=CursorRecordResult.Skip;
                return true;
            }
            return TStrategy.Reader(ref this.Strategy,in logRecord,recordMetadata,numberOfRecords,out cursorRecordResult);
        }
        public bool OnStart(long beginAddress,long endAddress) => true;
        public void OnStop(bool completed,long numberOfRecords) {
        }
        public void OnException(Exception exception,long numberOfRecords) {
        }
    }
    private protected static void ForEach<TCollection, TStrategy>(TCollection collection,ref TStrategy strategy)
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        >
        where TStrategy : struct, IIterateLookupForEachStrategy<TStrategy> {
        ArgumentNullException.ThrowIfNull(collection);
        collection.VerifyThreadAffinity(nameof(ForEach));
        var readSession = collection.ReadSession;
        var iterator = new IterateLookupForEachIterator<TStrategy>(strategy);
        using(collection.BeginScan()) {
            collection.ScanAll(ref iterator);
            readSession.BasicContext.CompletePending(wait: true);
        }
        strategy=iterator.Strategy;
    }
    // 件数を 1 件ずつ増減するため、集合演算の書き込みは「元のレコードを見て」結果が分かる操作だけを使う。
    // Upsert と Delete は読み取り専用の領域やディスクにある元のレコードを見ずに書くので、既にあったかどうかが Status に出ない。
    private protected delegate bool ContainsKeyBytes(ReadOnlySpan<byte> keyBytes);
    private protected readonly struct RemoveForEachStrategy(
        ClientSession<
                FixedSpanByteKey,
                EqualityEmpty,
                bool,
                EqualityEmpty,
                TContainsDeleteFunctions,
                TStoreFunctions,
                TAllocator
            > session,
        Action<long> countDelta):IIterateLookupForEachStrategy<RemoveForEachStrategy> {
        private readonly ClientSession<
            FixedSpanByteKey,
            EqualityEmpty,
            bool,
            EqualityEmpty,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator
        > _session = session;
        private readonly Action<long> _countDelta = countDelta;

        public static unsafe bool Reader<TSourceLogRecord>(
            ref RemoveForEachStrategy self,
            in TSourceLogRecord logRecord,
            RecordMetadata recordMetadata,
            long numberOfRecords,
            out CursorRecordResult cursorRecordResult)
            where TSourceLogRecord : ISourceLogRecord {
            var input = default(EqualityEmpty);
            var removed = false;
            ReadOnlySpan<byte> keyBytes = logRecord.KeyBytes;
            fixed(byte* _ = keyBytes) {
                var status = self._session.BasicContext.RMW((FixedSpanByteKey)keyBytes,ref input,ref removed);
                Pending(self._session,status,ref removed);
            }
            // Remove と同じ削除。消したときだけ output が true になる。
            if(removed) {
                self._countDelta(-1);
            }
            cursorRecordResult=CursorRecordResult.Accept;
            return true;
        }
    }
    private protected readonly struct RmwSessionForEachStrategy<TSessionFunctions>(
        ClientSession<
                FixedSpanByteKey,
                EqualityEmpty,
                EqualityEmpty,
                EqualityEmpty,
                TSessionFunctions,
                TStoreFunctions,
                TAllocator
            > session,
        Action<int,int> capacityGuard,
        Action<long> countDelta):IIterateLookupForEachStrategy<RmwSessionForEachStrategy<TSessionFunctions>>
        where TSessionFunctions : struct, ISessionFunctions<
            EqualityEmpty,
            EqualityEmpty,
            EqualityEmpty
        > {
        private readonly ClientSession<
            FixedSpanByteKey,
            EqualityEmpty,
            EqualityEmpty,
            EqualityEmpty,
            TSessionFunctions,
            TStoreFunctions,
            TAllocator
        > _session = session;
        private readonly Action<int,int> _capacityGuard = capacityGuard;
        private readonly Action<long> _countDelta = countDelta;

        public static unsafe bool Reader<TSourceLogRecord>(
            ref RmwSessionForEachStrategy<TSessionFunctions> self,
            in TSourceLogRecord logRecord,
            RecordMetadata recordMetadata,
            long numberOfRecords,
            out CursorRecordResult cursorRecordResult)
            where TSourceLogRecord : ISourceLogRecord {
            var input = default(EqualityEmpty);
            var output = default(EqualityEmpty);
            ReadOnlySpan<byte> keyBytes = logRecord.KeyBytes;
            // 追加は容量の確認(予算の予約・満杯の判定)を通す。通さないと、満杯のメモリストアで先頭のページが追い出されて要素を失う(BUG-0017)。
            self._capacityGuard(keyBytes.Length,0);
            Status status;
            fixed(byte* _ = keyBytes) {
                status=self._session.BasicContext.RMW((FixedSpanByteKey)keyBytes,ref input,ref output);
                status=Pending(self._session,status,ref output);
            }
            // あれば消す(Found と Expired)。無ければ足す(NotFound。新しいレコードのことも、削除の印を付けたレコードをその場で生き返らせることもある)。
            if(status.IsExpired) {
                self._countDelta(-1);
            } else if(status.NotFound) {
                self._countDelta(1);
            }
            cursorRecordResult=CursorRecordResult.Accept;
            return true;
        }
    }
    private protected readonly struct UpsertLogRecordForEachStrategy<TSessionFunctions>(
        ClientSession<
                FixedSpanByteKey,
                TAddInput,
                bool,
                EqualityEmpty,
                TSessionFunctions,
                TStoreFunctions,
                TAllocator
            > session,
        ContainsKeyBytes containsKey,
        Action<int,int> capacityGuard,
        Action<long> countDelta):IIterateLookupForEachStrategy<UpsertLogRecordForEachStrategy<TSessionFunctions>>
        where TSessionFunctions : struct, ISessionFunctions<
            TAddInput,
            bool,
            EqualityEmpty
        > {
        private readonly ClientSession<
            FixedSpanByteKey,
            TAddInput,
            bool,
            EqualityEmpty,
            TSessionFunctions,
            TStoreFunctions,
            TAllocator
        > _session = session;
        private readonly ContainsKeyBytes _containsKey = containsKey;
        private readonly Action<int,int> _capacityGuard = capacityGuard;
        private readonly Action<long> _countDelta = countDelta;

        public static unsafe bool Reader<TSourceLogRecord>(
            ref UpsertLogRecordForEachStrategy<TSessionFunctions> self,
            in TSourceLogRecord logRecord,
            RecordMetadata recordMetadata,
            long numberOfRecords,
            out CursorRecordResult cursorRecordResult)
            where TSourceLogRecord : ISourceLogRecord {
            ReadOnlySpan<byte> keyBytes = logRecord.KeyBytes;
            cursorRecordResult=CursorRecordResult.Accept;
            // 既にある要素は書かない(和集合の結果は変わらない)。シングル用だけが使うので、確かめてから書くまでの間に他から書かれることは無い。
            if(self._containsKey(keyBytes)) {
                return true;
            }
            self._capacityGuard(keyBytes.Length,logRecord.ValueSpan.Length);
            Status status;
            fixed(byte* _ = keyBytes) {
                status=self._session.BasicContext.Upsert((FixedSpanByteKey)keyBytes,logRecord);
                Pending(self._session,status);
            }
            self._countDelta(1);
            return true;
        }
    }
    private long LogMemorySize => this.CollectionStore.LogMemorySize;
    private double MutableFraction => this.CollectionStore.MutableFraction;
    private protected TsavoriteLogFullException ThrowLogFull() {
        var Log = this.CollectionStore.Store.Log;
        return new TsavoriteLogFullException($"Tsavorite mutable log is full. BeginAddress: {Log.BeginAddress}, HeadAddress: {Log.HeadAddress}, TailAddress: {Log.TailAddress}");
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected bool WouldOverflowMutable(int KeyLength,int ValueLength) {
        Debug.Assert(this.LogMemorySize>=8192);
        var Log = this.CollectionStore.Store.Log;
        var tailAddress=Log.TailAddress;
        this.CollectionStore.EnsureCapacity(tailAddress,KeyLength,ValueLength);
        return this.CollectionStore.OverflowMutableStrategyKind switch {
            OverflowMutableStrategyKind.Memory => MemoryOverflowMutableStrategy.WouldOverflowMutable(this.LogMemorySize,this.MutableFraction,Log.BeginAddress,tailAddress,KeyLength,ValueLength),
            OverflowMutableStrategyKind.Storage => this.CollectionStore.StorageOverflowMutableStrategy.WouldOverflowMutable(tailAddress,KeyLength,ValueLength),
            _ => throw new UnreachableException(),
        };
    }
    private readonly object readSessionGate=new();
    private readonly object containsSessionGate=new();

    // DatabaseContainer は読取を並行に実行できる。共有セッションを使う区間だけ排他し、列挙子の呼び出し間には持ち越さない。
    internal ScanScope BeginScan() {
        if(TMode.IsExclusive){return new(this.readSessionGate,this.CollectionStore);}
        return default;
    }
    private ScanScope BeginContainsRead(){
        if(TMode.IsExclusive){return new(this.containsSessionGate,null);}
        return default;
    }
    // 容量を超えるなら、書く前に例外にする(1 件ずつの追加と同じ判定)。まとめて書き換える集合演算が使う。
    private void ThrowIfWouldOverflow(int keyLength,int valueLength) {
        if(this.WouldOverflowMutable(keyLength,valueLength)) {
            throw this.ThrowLogFull();
        }
    }
    public long EntryCount => this.CollectionStore.Store.EntryCount;
    private protected abstract Status Read(TKey Key,out TValue Output);
    public abstract bool IsDisposed { get; }
    private bool disposed;
    public void Dispose() {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }
    protected virtual void Dispose(bool disposing) {
        if(this.disposed)
            return;
        this.disposed=true;
        try {
            if(disposing) {
                this.DisposeAdditionalSessions();
                this.DisposeCoreSessions();
            } else {
                // ファイナライザからは状態を変えるだけにする(索引の拡大や件数の処理はしない)。
            }
        } finally {
            this.ReleaseClaim(fromFinalizer: !disposing);
        }
    }
    ~Collection() => this.Dispose(false);
    [global::System.Diagnostics.Conditional("DEBUG")]
    internal void VerifyThreadAffinity([global::System.Runtime.CompilerServices.CallerMemberName] string operation = "") {
        // シングル用はスレッドに縛られない(1 つを別々のスレッドから順に使ってよい)ので確かめない。マルチ用はスレッドごとに作る。
        if(TMode.IsExclusive)
            return;
        if(this.ThreadOwnerManagedThreadId==Environment.CurrentManagedThreadId)
            return;
        if(global::System.Threading.Interlocked.CompareExchange(ref this.ThreadAffinityWarningRaised,1,0)!=0)
            return;
        Debug.WriteLine(
            $"[Tsavorite] Thread-affinity warning: {this.GetType().Name} should be used from thread {this.ThreadOwnerManagedThreadId}, "+
            $"current thread {Environment.CurrentManagedThreadId} at {operation}. "+
            "Create a collection from the parallel region (BeginParallel().Create()) for each thread.");
    }
    private struct IterateLookupIsSubsetOf<TCollection>(TCollection other):IScanIteratorFunctions
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        public bool IsSubset = true;
        public bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult)
            where TSourceLogRecord : ISourceLogRecord {
            if(logRecord.Info.Tombstone) {
                cursorRecordResult=CursorRecordResult.Skip;
                return true;
            }
            if(!this.IsSubset) {
                cursorRecordResult=CursorRecordResult.Skip|CursorRecordResult.EndBatch;
                return true;
            }
            if(other.PrivateProtectedContainsKey(logRecord.Key)) {
                cursorRecordResult=CursorRecordResult.Accept;
                return true;
            }
            this.IsSubset=false;
            cursorRecordResult=CursorRecordResult.Skip|CursorRecordResult.EndBatch;
            return true;
        }
        public bool OnStart(long beginAddress,long endAddress) => true;
        public void OnException(Exception exception,long numberOfRecords) { }
        public void OnStop(bool completed,long numberOfRecords) { }
    }
    private struct IterateLookupOverlaps<TCollection>(TCollection self):IScanIteratorFunctions
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        public bool FoundOverlap = false;
        public bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult)
            where TSourceLogRecord : ISourceLogRecord {
            if(logRecord.Info.Tombstone) {
                cursorRecordResult=CursorRecordResult.Skip;
                return true;
            }
            if(this.FoundOverlap) {
                cursorRecordResult=CursorRecordResult.Skip|CursorRecordResult.EndBatch;
                return true;
            }
            if(self.PrivateProtectedContainsKey(logRecord.Key)) {
                this.FoundOverlap=true;
                cursorRecordResult=CursorRecordResult.Skip|CursorRecordResult.EndBatch;
                return true;
            }
            cursorRecordResult=CursorRecordResult.Accept;
            return true;
        }
        public bool OnStart(long beginAddress,long endAddress) => true;
        public void OnStop(bool completed,long numberOfRecords) { }
        public void OnException(Exception exception,long numberOfRecords) { }
    }
    private protected static bool IsSubsetOfSet<TCollection>(TCollection self,TCollection other)
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        ArgumentNullException.ThrowIfNull(other);
        self.VerifyThreadAffinity(nameof(IsSubsetOfSet));
        other.VerifyThreadAffinity(nameof(IsSubsetOfSet));
        var ReadSession = self.ReadSession;
        var Iterator = new IterateLookupIsSubsetOf<TCollection>(other);
        using(self.BeginScan()) {
            self.ScanAll(ref Iterator);
            ReadSession.BasicContext.CompletePending(wait: true);
        }
        return Iterator.IsSubset;
    }
    private protected static bool IsSupersetOfSet<TCollection>(TCollection Self,TCollection Other)
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        ArgumentNullException.ThrowIfNull(Other);
        return IsSubsetOfSet(Other,Self);
    }
    private protected static bool IsProperSubsetOfSet<TCollection>(TCollection Self,TCollection Other)
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        ArgumentNullException.ThrowIfNull(Other);
        if(Self.GetLongCountCore()>=Other.GetLongCountCore()) {
            return false;
        }
        return IsSubsetOfSet(Self,Other);
    }
    private protected static bool IsProperSupersetOfSet<TCollection>(TCollection Self,TCollection Other)
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        ArgumentNullException.ThrowIfNull(Other);
        if(Self.GetLongCountCore()<=Other.GetLongCountCore()) {
            return false;
        }
        return IsSupersetOfSet(Self,Other);
    }
    private protected static bool OverlapsSet<TCollection>(TCollection self,TCollection other)
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        ArgumentNullException.ThrowIfNull(other);
        self.VerifyThreadAffinity(nameof(OverlapsSet));
        other.VerifyThreadAffinity(nameof(OverlapsSet));
        var ReadSession = other.ReadSession;
        var Iterator = new IterateLookupOverlaps<TCollection>(self);
        using(other.BeginScan()) {
            other.ScanAll(ref Iterator);
            ReadSession.BasicContext.CompletePending(wait: true);
        }
        return Iterator.FoundOverlap;
    }
    private protected static bool SetEqualsSet<TCollection>(TCollection Self,TCollection Other)
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        ArgumentNullException.ThrowIfNull(Other);
        Self.VerifyThreadAffinity(nameof(SetEqualsSet));
        Other.VerifyThreadAffinity(nameof(SetEqualsSet));
        if(Self.GetLongCountCore()!=Other.GetLongCountCore()) {
            return false;
        }
        return IsSubsetOfSet(Self,Other);
    }
    /// <summary>
    /// Intersects this collection with another collection in place.
    /// </summary>
    /// <typeparam name="TCollection">The collection type.</typeparam>
    /// <param name="self">The collection to modify.</param>
    /// <param name="other">The collection to intersect with.</param>
    /// <param name="Session">The session used to tombstone keys.</param>
    private protected void IntersectWith<TCollection>(
        TCollection self,
        TCollection other,
        ClientSession<
            FixedSpanByteKey,
            EqualityEmpty,
            EqualityEmpty,
            EqualityEmpty,
            IntersectWith,
            TStoreFunctions,
            TAllocator
        > Session
    )
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        ArgumentNullException.ThrowIfNull(other);
        self.VerifyThreadAffinity(nameof(this.IntersectWith));
        other.VerifyThreadAffinity(nameof(this.IntersectWith));
        var ReadSession = self.ReadSession;
        var workListPath = self.CollectionStore.CreateWorkListPath("intersect-with");
        using var quota = self.CollectionStore.CreateWorkListQuota();
        try {
            using var keysToExpire = new SerializedList<byte[],global::Seamless.Collections.Serializers.RawByteArray>(workListPath,initialCapacity: Const.Chunk_Length,initialDataCapacity: 4096);
            keysToExpire.StorageQuota=quota;
            quota?.EnsureTotalBytes(((IPersistedCommittable)keysToExpire).StorageBytes);
            var Iterator = new IterateLookupIntersectWith<TCollection>(other,keysToExpire);
            // IntersectWith first collects keys to expire, then tombstones them with RMW.
            // This keeps the scan separate from the delete phase and avoids advancing TailAddress early.
            using(self.BeginScan()) {
                self.ScanAll(ref Iterator);
                ReadSession.BasicContext.CompletePending(wait: true);
            }
            foreach(var keyBytes in keysToExpire) {
                var input = default(EqualityEmpty);
                var output = default(EqualityEmpty);
                ReadOnlySpan<byte> keyBytesSpan = keyBytes;
                unsafe {
                    fixed(byte* _ = keyBytesSpan) {
                        var status = Session.BasicContext.RMW((FixedSpanByteKey)keyBytesSpan,ref input,ref output);
                        status=Pending(Session,status,ref output);
                        if(status.IsExpired) {
                            self.OnRemoved();
                        }
                    }
                }
            }
            Session.BasicContext.CompletePending(wait: true);
        } finally {
            DeleteTemporaryWorkListPath(workListPath);
        }
    }
    private protected void SymmetricExceptWith<TCollection, TSessionFunctions>(
        TCollection other,
        ClientSession<
            FixedSpanByteKey,
            EqualityEmpty,
            EqualityEmpty,
            EqualityEmpty,
            TSessionFunctions,
            TStoreFunctions,
            TAllocator
        > Session
    )
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        >
        where TSessionFunctions : struct, ISessionFunctions<
            EqualityEmpty,
            EqualityEmpty,
            EqualityEmpty
        > {
        other.VerifyThreadAffinity(nameof(this.SymmetricExceptWith));
        var strategy = new RmwSessionForEachStrategy<TSessionFunctions>(Session,this.ThrowIfWouldOverflow,this.AddCountDelta);
        ForEach(other,ref strategy);
        Session.BasicContext.CompletePending(wait: true);
    }
    private protected void ExceptWith<TCollection>(TCollection other)
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        other.VerifyThreadAffinity(nameof(this.ExceptWith));
        var Session = this.ContainsDeleteSession;
        var strategy = new RemoveForEachStrategy(Session,this.AddCountDelta);
        ForEach(other,ref strategy);
        Session.BasicContext.CompletePending(wait: true);
    }
    private protected void UnionWith<TCollection, TSessionFunctions>(
        TCollection other,
        ClientSession<
            FixedSpanByteKey,
            TAddInput,
            bool,
            EqualityEmpty,
            TSessionFunctions,
            TStoreFunctions,
            TAllocator
        > Session)
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        >
        where TSessionFunctions : struct, ISessionFunctions<
            TAddInput,
            bool,
            EqualityEmpty
        > {
        other.VerifyThreadAffinity(nameof(this.UnionWith));
        var strategy = new UpsertLogRecordForEachStrategy<TSessionFunctions>(Session,this.PrivateProtectedContainsKey,this.ThrowIfWouldOverflow,this.AddCountDelta);
        ForEach(other,ref strategy);
        Session.BasicContext.CompletePending(wait: true);
    }
    private readonly struct IterateLookupIntersectWith<TCollection>(
        TCollection other,
        SerializedList<byte[],global::Seamless.Collections.Serializers.RawByteArray> keysToExpire
    ):IScanIteratorFunctions
        where TCollection : Collection<
            TKey,
            TValue,
            TReadOutput,
            TAddInput,
            TReadFunctions,
            TAddFunctions,
            TContainsDeleteFunctions,
            TStoreFunctions,
            TAllocator,
            TMode
        > {
        public bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult)
            where TSourceLogRecord : ISourceLogRecord {
            if(logRecord.Info.Tombstone) {
                cursorRecordResult=CursorRecordResult.Skip;
                return true;
            }
            ReadOnlySpan<byte> KeyBytes = logRecord.KeyBytes;
            if(other.PrivateProtectedContainsKey(KeyBytes)) {
            } else {
                keysToExpire.AddRawBytes(KeyBytes);
            }
            cursorRecordResult=CursorRecordResult.Accept;
            return true;
        }
        public bool OnStart(long beginAddress,long endAddress) => true;
        public void OnException(Exception exception,long numberOfRecords) { }
        public void OnStop(bool completed,long numberOfRecords) { }
    }
}



internal interface IEncodedKeyLength<TKey>{
    int GetEncodedKeyLength(TKey key);
}

/// <summary>この保存の形で持てる長さかを、書く前に確かめる。</summary>
internal interface IStoredEntryLimit<TKey,TValue>{
    void ThrowIfTooLarge(TKey key,TValue value,string table);
}

public abstract class Collection<TKey, TValue, TKeySerializer, TValueSerializer, TMode>:Collection<
    TKey,//TKey
    TValue,//TValue
    TValue,//TReadOutput
    TValue,//TAddInput
    Read<TValue,TValueSerializer>,//TReadFunctions
    Upsert<TValue,TValueSerializer>,//TAddFunctions
    ContainsDelete,//TDeleteFunctions
    SpanByteStoreFunctions,//TStoreFunctions
    SpanByteStoreAllocator,//TAllocator
    TMode
>,IEncodedKeyLength<TKey>,IStoredEntryLimit<TKey,TValue> where TKeySerializer : global::Seamless.Collections.Serializers.IStrategy<TKey>
    where TValueSerializer : global::Seamless.Collections.Serializers.IStrategy<TValue>
    where TMode : struct, IAccessMode {
    int IEncodedKeyLength<TKey>.GetEncodedKeyLength(TKey key)=>this.keySerializer.GetEncodedLength(ref key);
    void IStoredEntryLimit<TKey,TValue>.ThrowIfTooLarge(TKey key,TValue value,string table)=>
        StoredEntryTooLargeException.ThrowIfTooLarge(this.keySerializer.GetEncodedLength(ref key),this.valueSerializer.GetEncodedLength(ref value),table);

    public sealed class KeyIterator:IterateLookupIteratorFunctions_List<TKey>, ICreate<KeyIterator> {
        public KeyIterator():this(null){}
        public KeyIterator(global::Seamless.Execution.ResourceBudget? budget){this.keySerializer=new(budget);}
        private readonly StoreSerializer<TKey,TKeySerializer> keySerializer;
        public static KeyIterator Create() => new();
        public static KeyIterator Create(global::Seamless.Execution.ResourceBudget? budget)=>new(budget);
        public override bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult) {
            if(logRecord.Info.Tombstone) {
                return Skip(out cursorRecordResult);
            }
            return this.Accept(this.keySerializer.Deserialize(logRecord.Key),recordMetadata,out cursorRecordResult);
        }
    }
    private protected sealed class MemoryKeyIterator:IterateLookupIteratorFunctions_List<TKey> {
        public MemoryKeyIterator():this(null){}
        public MemoryKeyIterator(global::Seamless.Execution.ResourceBudget? budget){this.keySerializer=new(budget);}
        private readonly StoreSerializer<TKey,TKeySerializer> keySerializer;
        public override bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult) {
            if(typeof(TSourceLogRecord)==typeof(DiskLogRecord)||logRecord.Info.Tombstone) {
                return Skip(out cursorRecordResult);
            }
            return this.Accept(this.keySerializer.Deserialize(logRecord.Key),recordMetadata,out cursorRecordResult);
        }
    }
    private protected sealed class ValueIterator:IterateLookupIteratorFunctions_List<TValue>, ICreate<ValueIterator> {
        public ValueIterator():this(null){}
        public ValueIterator(global::Seamless.Execution.ResourceBudget? budget){this.valueSerializer=new(budget);}
        private readonly StoreSerializer<TValue,TValueSerializer> valueSerializer;
        public static ValueIterator Create() => new();
        public static ValueIterator Create(global::Seamless.Execution.ResourceBudget? budget)=>new(budget);
        public override bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult) {
            if(logRecord.Info.Tombstone) {
                return Skip(out cursorRecordResult);
            }
            return this.Accept(this.valueSerializer.Deserialize(logRecord.Key,logRecord.ValueSpan),recordMetadata,out cursorRecordResult);
        }
    }
    private protected sealed class MemoryValueIterator:IterateLookupIteratorFunctions_List<TValue> {
        public MemoryValueIterator():this(null){}
        public MemoryValueIterator(global::Seamless.Execution.ResourceBudget? budget){this.valueSerializer=new(budget);}
        private readonly StoreSerializer<TValue,TValueSerializer> valueSerializer;
        public override bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult) {
            if(typeof(TSourceLogRecord)==typeof(DiskLogRecord)||logRecord.Info.Tombstone) {
                return Skip(out cursorRecordResult);
            }
            return this.Accept(this.valueSerializer.Deserialize(logRecord.Key,logRecord.ValueSpan),recordMetadata,out cursorRecordResult);
        }
    }
    public sealed class KeyValueIterator:IterateLookupIteratorFunctions_List<KeyValuePair<TKey,TValue>> {
        public KeyValueIterator():this(null){}
        public KeyValueIterator(global::Seamless.Execution.ResourceBudget? budget){this.keySerializer=new(budget);this.valueSerializer=new(budget);}
        private readonly StoreSerializer<TValue,TValueSerializer> valueSerializer;
        private readonly StoreSerializer<TKey,TKeySerializer> keySerializer;
        public override bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult) {
            if(logRecord.Info.Tombstone) {
                return Skip(out cursorRecordResult);
            }
            var Key = this.keySerializer.Deserialize(logRecord.Key);
            var Value = this.valueSerializer.Deserialize(logRecord.Key,logRecord.ValueSpan);
            return this.Accept(new(Key,Value),recordMetadata,out cursorRecordResult);
        }
    }
    private protected sealed class MemoryKeyValueIterator:IterateLookupIteratorFunctions_List<KeyValuePair<TKey,TValue>> {
        public MemoryKeyValueIterator():this(null){}
        public MemoryKeyValueIterator(global::Seamless.Execution.ResourceBudget? budget){this.keySerializer=new(budget);this.valueSerializer=new(budget);}
        private readonly StoreSerializer<TValue,TValueSerializer> valueSerializer;
        private readonly StoreSerializer<TKey,TKeySerializer> keySerializer;
        public override bool Reader<TSourceLogRecord>(in TSourceLogRecord logRecord,RecordMetadata recordMetadata,long numberOfRecords,out CursorRecordResult cursorRecordResult) {
            if(typeof(TSourceLogRecord)==typeof(DiskLogRecord)||logRecord.Info.Tombstone) {
                return Skip(out cursorRecordResult);
            }
            var Key = this.keySerializer.Deserialize(logRecord.Key);
            var Value = this.valueSerializer.Deserialize(logRecord.Key,logRecord.ValueSpan);
            return this.Accept(new(Key,Value),recordMetadata,out cursorRecordResult);
        }
    }
    public struct Enumerator<TIterator, T>:IEnumerator<T>
        where TIterator : IterateLookupIteratorFunctions_List<T> {
        private readonly Collection<
            TKey,
            TValue,
            TValue,
            TValue,
            Read<TValue,TValueSerializer>,
            Upsert<TValue,TValueSerializer>,
            ContainsDelete,
            SpanByteStoreFunctions,
            SpanByteStoreAllocator,
            TMode
        > CollectionInstance;
        private Scans.IndexScan<SpanByteStoreFunctions,SpanByteStoreAllocator>? scan;
        private readonly bool sequential;
        private long logCursor;
        private int Index = -1;
        private int Count;
        private bool Done;
        private T CurrentValue = default!;
        private readonly ClientSession<
            FixedSpanByteKey,//TKey
            EqualityEmpty,//TInput
            TValue,//TOutput
            EqualityEmpty,//TContext
            Read<TValue,TValueSerializer>,
            SpanByteStoreFunctions,
            SpanByteStoreAllocator
        > _session;
        private readonly long _untilAddress;
        private TIterator _iterator;
        public Enumerator(ClientSession<
            FixedSpanByteKey,//TKey
            EqualityEmpty,//TInput
            TValue,//TOutput
            EqualityEmpty,//TContext
            Read<TValue,TValueSerializer>,
            SpanByteStoreFunctions,
            SpanByteStoreAllocator
        > session,
        TIterator iterator,
        long untilAddress,
        Collection<
            TKey,
            TValue,
            TValue,
            TValue,
            Read<TValue,TValueSerializer>,
            Upsert<TValue,TValueSerializer>,
            ContainsDelete,
            SpanByteStoreFunctions,
            SpanByteStoreAllocator,
            TMode
        > collection) {
            this.CollectionInstance=collection;
            this._session=session;
            this._untilAddress=untilAddress;
            this._iterator=iterator;
            this.scan=null;
            this.sequential=collection.WantsSequentialScan;
            this.logCursor=0;
            this.Index=-1;
            this.Count=0;
            this.Done=false;
            this.CurrentValue=default!;
        }
        public readonly T Current => this.CurrentValue;
        readonly object? IEnumerator.Current => this.Current;
        public bool MoveNext() {
            this.CollectionInstance.VerifyThreadAffinity();
            var nextIndex = this.Index+1;
            if(nextIndex<this.Count) {
                this.Index=nextIndex;
                this.CurrentValue=this._iterator.Chunk[this.Index];
                return true;
            }

            if(this.Done) {
                // 使い切ったあとも false を返し続ける(IEnumerator の約束)。Count を残したまま Index=-1 に戻すと、次の MoveNext が
                // 最後のチャンクの先頭から読み直してしまい、終わりを確かめずに何度も呼ぶ利用者(FLinq の Chunk など)が無限に回る。
                this.Index=-1;
                this.Count=0;
                this.CurrentValue=default!;
                return false;
            }

            while(true) {
                this._iterator.ResetChunk();
                bool mayHaveMore;
                using(this.CollectionInstance.BeginScan()) {
                    if(this.sequential){
                        mayHaveMore=this.CollectionInstance.ReadSequential(ref this._iterator,ref this.logCursor,
                            this._untilAddress,this._iterator.Chunk.Length);
                    }else{
                        this.scan??=this.CollectionInstance.OpenScan(this._untilAddress);
                        try{mayHaveMore=this.scan.Next(ref this._iterator);}
                        catch{this.CloseScan();throw;}
                    }
                    this._session.BasicContext.CompletePending(wait: true);
                }
                this.Count=this._iterator.Count;

                if(!mayHaveMore){
                    this.Done=true;
                    this.CloseScan();
                }

                if(this.Count==0) {
                    if(this.Done) {
                        this.Index=-1;
                        this.CurrentValue=default!;
                        return false;
                    }
                    continue;
                }

                this.Index=0;
                this.CurrentValue=this._iterator.Chunk[0];
                return true;
            }
        }
        public void Reset() {
            this.CloseScan();
            this.logCursor=0;
            this.Count=0;
            this.Index=-1;
            this.Done=false;
            this.CurrentValue=default!;
            this._iterator.ResetChunk();
        }
        public void Dispose() {
            this.Done=true;
            this.Index=-1;
            this.Count=0;
            this.CurrentValue=default!;
            try{this.CloseScan();}
            finally{this._iterator.ReturnChunk();}
        }
        private void CloseScan(){
            var current=this.scan;
            this.scan=null;
            current?.Dispose();
        }
    }
    private protected readonly StoreSerializer<TKey,TKeySerializer> keySerializer;
    private protected readonly StoreSerializer<TValue,TValueSerializer> valueSerializer;
    private protected Collection(CollectionStore<TKey,TValue> CollectionStore) : this(CollectionStore,null) {
    }
    private protected Collection(CollectionStore<TKey,TValue> CollectionStore,ParallelRegionState? region) : base(CollectionStore,region) {
        this.keySerializer=new(CollectionStore.SerializationBudget);
        this.valueSerializer=new(CollectionStore.SerializationBudget);
    }
    // Reader から TStrategy.Invoke を直接呼ぶ push 型実装は、通常の列挙経路
    // (Enumerator<KeyIterator,TKey>、ArrayPool チャンクへ Accept で詰めてから配る pull 型)より
    // 実測で 3〜4 倍遅かった(2026-08-05 の使い捨て診断 NativeIterateVsEnumeratorDiagnostic で検証。診断は削除済み、27aab0cb 参照)。
    // 通常経路と同じ IterateLookupIteratorFunctions_List<TKey>(sealed 非仮想 Reader・ArrayPool チャンク)
    // へ揃えることで解消する。チャンクに溜めてから Invoke を回す都合上、Any/First 等の早期終了は
    // 現在のチャンク(既定 4096 要素)を読み切ってから止まる — 全走査系(Count/ToList/Sum 等)には無関係。
    /// <summary>キーを 1 つずつ <typeparamref name="TStrategy"/> へ渡す(HashSet 系の Iterate。FLinq の生成コードが呼ぶ)。</summary>
    private protected void IterateKeysCore<TStrategy>(ref TStrategy strategy)
        where TStrategy : struct, global::Seamless.Collections.Iteration.IStrategy<TStrategy,TKey> {
        this.VerifyThreadAffinity(nameof(this.IterateKeysCore));
        var iterator = new KeyIterator(this.SerializationBudget);
        using var scan=new Scans.IndexScan<SpanByteStoreFunctions,SpanByteStoreAllocator>(this.Store);
        try {
            while(true) {
                bool mayHaveMore;
                using(this.BeginScan()) {
                    mayHaveMore=scan.Next(ref iterator);
                    this.ReadSession.BasicContext.CompletePending(wait: true);
                }
                for(var index = 0;index<iterator.Count;index++) {
                    if(!TStrategy.Invoke(ref strategy,iterator.Chunk[index])) {
                        return;
                    }
                }
                if(!mayHaveMore) {
                    return;
                }
                iterator.ResetChunk();
            }
        } finally {
            iterator.ReturnChunk();
        }
    }
    /// <summary>値を 1 つずつ <typeparamref name="TStrategy"/> へ渡す(Set 系の Iterate。FLinq の生成コードが呼ぶ)。</summary>
    private protected void IterateValuesCore<TStrategy>(ref TStrategy strategy)
        where TStrategy : struct, global::Seamless.Collections.Iteration.IStrategy<TStrategy,TValue> {
        this.VerifyThreadAffinity(nameof(this.IterateValuesCore));
        var iterator = new IterateValuesAdapter<TStrategy>(strategy,this.SerializationBudget);
        using(this.BeginScan()) {
            this.ScanAll(ref iterator);
            this.ReadSession.BasicContext.CompletePending(wait: true);
        }
        strategy=iterator.Strategy;
    }
    private sealed class IterateValuesAdapter<TStrategy>(TStrategy strategy,global::Seamless.Execution.ResourceBudget? budget):IScanIteratorFunctions
        where TStrategy : struct, global::Seamless.Collections.Iteration.IStrategy<TStrategy,TValue> {
        public TStrategy Strategy = strategy;
        private readonly StoreSerializer<TValue,TValueSerializer> valueSerializer=new(budget);
        public bool Reader<TSourceLogRecord>(
            in TSourceLogRecord logRecord,
            RecordMetadata recordMetadata,
            long numberOfRecords,
            out CursorRecordResult cursorRecordResult)
            where TSourceLogRecord : ISourceLogRecord {
            if(logRecord.Info.Tombstone) {
                cursorRecordResult=CursorRecordResult.Skip;
                return true;
            }
            var item = this.valueSerializer.Deserialize(logRecord.Key,logRecord.ValueSpan);
            if(TStrategy.Invoke(ref this.Strategy,item)) {
                cursorRecordResult=CursorRecordResult.Accept;
                return true;
            }
            cursorRecordResult=CursorRecordResult.Skip|CursorRecordResult.EndBatch;
            return true;
        }
        public bool OnStart(long beginAddress,long endAddress) => true;
        public void OnStop(bool completed,long numberOfRecords) { }
        public void OnException(Exception exception,long numberOfRecords) { }
    }
    public bool ContainsKey(TKey Key) {
        this.VerifyThreadAffinity(nameof(this.ContainsKey));
        using var serialized=this.keySerializer.Serialize(ref Key);
        return this.PrivateProtectedContainsKey(serialized.Bytes);
    }
    public bool Contains(TKey Key) {
        this.VerifyThreadAffinity(nameof(this.Contains));
        using var serialized=this.keySerializer.Serialize(ref Key);
        return this.PrivateProtectedContainsKey(serialized.Bytes);
    }
    private protected override unsafe Status Read(TKey Key,out TValue Value) {
        this.VerifyThreadAffinity(nameof(this.Read));
        using var serializedKey=this.keySerializer.Serialize(ref Key);
        var KeyBytes=serializedKey.Bytes;
        using var operation=this.BeginScan();
        var Session = this.ReadSession;
        TValue Output = default!;
        Status Status;
        fixed(byte* _ = KeyBytes) {
            var FixedKey = (FixedSpanByteKey)KeyBytes;
            Status=Session.BasicContext.Read(FixedKey,ref Output);
            Status=Pending(Session,Status,ref Output);
        }
        Debug.Assert(Status.IsCompleted);
        if(Status.Found)
            Value=Output;
        else
            Value=default!;
        return Status;
    }
    public unsafe bool Remove(TKey key) {
        this.VerifyThreadAffinity();
        var ClientSession = this.ContainsDeleteSession;
        using var serializedKey=this.keySerializer.Serialize(ref key);
        var KeyBytes=serializedKey.Bytes;
        var Input = default(EqualityEmpty);
        var Output = false;
        Status Status;
        fixed(byte* _ = KeyBytes) {
            Status=ClientSession.BasicContext.RMW((FixedSpanByteKey)KeyBytes,ref Input,ref Output);
            Status=Pending(ClientSession,Status,ref Output);
        }
        Debug.Assert(Status.IsCompleted);
        if(Output) {
            this.OnRemoved();
        }
        return Output;
    }
    private protected override unsafe TryAddResult PrivateTryAdd(TKey key,TValue value) {
        this.VerifyThreadAffinity(nameof(this.PrivateTryAdd));
        using var serializedKey=this.keySerializer.Serialize(ref key);
        var KeyBytes=serializedKey.Bytes;
        var serializedValueSize = this.valueSerializer.GetEncodedLength(KeyBytes,ref value);
        if(this.WouldOverflowMutable(KeyBytes.Length,serializedValueSize))
            return TryAddResult.LogFull;
        var ClientSession = this.Add_ClientSession;
        var Output = false;
        Status Status;
        fixed(byte* _ = KeyBytes) {
            var FixedKey = (FixedSpanByteKey)KeyBytes;
            Status=ClientSession.BasicContext.RMW(FixedKey,ref value,ref Output);
            Status=Pending(ClientSession,Status,ref Output);
        }
        Debug.Assert(Status.IsCompleted);
        if(Output) {
            this.OnInserted();
            return TryAddResult.Success;
        }
        return TryAddResult.KeyAlreadyExists;
    }
}
