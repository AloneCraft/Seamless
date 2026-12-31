using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
namespace Seamless.Transactions;
public interface ITransactionChanges:IDisposable{
    ITransactionChanges CreateSnapshot()=>throw new NotSupportedException("This transaction participant does not support savepoints.");
    IReadOnlyList<WalEntry> Encode();
    IEnumerable<WalEntry> EnumerateEncoded()=>this.Encode();
    IReadOnlyList<WalEntry> EncodeBounded(int maximumBytes)=>this.Encode();
    void Apply();
}
public delegate void TransactionOperation<TChanges,TState>(TChanges changes,ref TState state) where TChanges:class,ITransactionChanges;
/// <summary>共通WALの耐久化済みLSNを使って全参加先を反映・公開する外部adapter。</summary>
public interface ICommittedTransactionChanges:ITransactionChanges{
    void Apply(long durableLsn);
}
public interface ITransactionParticipant{
    int Partition{get;}
    int TableId{get;}
    string CodecIdentity{get;}
    ITransactionChanges CreateChanges();
    void Replay(WalEntry entry);
    TransactionParticipantSnapshot GetCommittedSnapshot()=>throw new NotSupportedException("This participant cannot verify a persisted Gateway snapshot.");
}
public readonly record struct TransactionParticipantSnapshot(long RowCount,string Sha256);
internal interface ISeedSnapshotParticipant{
    TransactionParticipantSnapshot InspectCommittedSnapshot(Action<object>? inspectRow,CancellationToken cancellationToken);
}
public enum TransactionCommitKind{Voted,NoChanges,Committed}
public readonly record struct TransactionCommitResult(Guid Id,TransactionCommitKind Kind,long Lsn);
public sealed class TransactionCommitException(Guid id,TransactionOutcomeKind outcome,Exception inner):IOException("Transaction completion failed; inspect Outcome before retrying.",inner){
    public Guid TransactionId{get;}=id;
    public TransactionOutcomeKind Outcome{get;}=outcome;
}
public sealed partial class TransactionCoordinator:IAsyncDisposable{
    private readonly object initialization=new();
    // 試験プロセスがWAL同期とStore反映の間で終了するための内部観測点。
    internal static Action<long>? ExperimentalAfterDurableWal{get;set;}
    private readonly SemaphoreSlim gate=new(1,1);
    private readonly TableAdmission tableAdmission=new();
    private readonly object storeCopiesGate=new();
    private volatile StoreCopyProgress[] storeCopies=[];
    private readonly AsyncLocal<Marker?> ambient=new();
    private readonly ConcurrentDictionary<(int,int),ITransactionParticipant> participants=new();
    private readonly TransactionJournal? journal;
    private readonly PreparedTransactionJournal? preparedJournal;
    private readonly TransactionFailure failure;
    private bool started;
    private bool disposed;
    private volatile bool stopping;
    private Guid lastAborted;
    private readonly OptimisticDomain? versioned;
    private readonly Func<long>? captureStoreRevision;
    internal global::Seamless.Execution.ResourceBudget? DatabaseBudget{get;}
    public TransactionCoordinator(TransactionJournal? journal=null,TransactionFailure? failure=null,PreparedTransactionJournal? preparedJournal=null):this(journal,failure,preparedJournal,new()){}
    public TransactionCoordinator(TransactionJournal? journal,TransactionFailure? failure,PreparedTransactionJournal? preparedJournal,TransactionCoordinatorOptions options){
        ArgumentNullException.ThrowIfNull(options);options.Validate();
        if(journal is not null&&preparedJournal is not null){throw new ArgumentException("Choose one WAL profile.");}
        this.journal=journal;this.preparedJournal=preparedJournal;this.failure=failure??journal?.Writer.Failure??preparedJournal?.Failure??new();
        this.Concurrency=options.Concurrency;
        this.captureStoreRevision=options.CaptureStoreRevision;
        this.DatabaseBudget=options.ParentBudget;
        if(options.History is not null){this.versioned=new(this,options);}
    }
    public TransactionConcurrencyMode Concurrency{get;}
    public bool HasCurrentTransaction=>this.ambient.Value?.Active==true;
    internal long CurrentStoreRevision=>this.ambient.Value is{Active:true} marker?marker.StoreRevision:long.MaxValue;
    private readonly List<Action<TransactionScope>> commitValidators=[];
    public void RegisterCommitValidator(Action<TransactionScope> validator){lock(this.initialization){if(this.started){throw new InvalidOperationException("Register validators before starting transactions.");}this.commitValidators.Add(validator);}}
    internal void ValidateCommit(TransactionScope scope){foreach(var validator in this.commitValidators){validator(scope);}}
    private long appliedLsn;
    public long AppliedLsn{get=>Volatile.Read(ref this.appliedLsn);private set=>Volatile.Write(ref this.appliedLsn,value);}
    public TransactionFailure Failure=>this.failure;
    public void Register(ITransactionParticipant participant){
        ArgumentNullException.ThrowIfNull(participant);
        if(participant is IRoutedVersionedTransactionParticipant{Routing:not null}){throw new InvalidOperationException("Register the routed table's logical group, not the child table.");}
        if(this.started){throw new InvalidOperationException("Register the complete typed schema before starting transactions.");}
        if(this.versioned is not null&&participant is not IVersionedTransactionParticipant){throw new NotSupportedException("A versioned domain requires versioned participants.");}
        if(this.versioned is null&&participant is IVersionedTransactionParticipant){throw new NotSupportedException("A versioned participant requires finite domain budgets.");}
        this.RegisterParticipant(participant);
    }
    private void RegisterParticipant(ITransactionParticipant participant){
        if(!this.participants.TryAdd((participant.Partition,participant.TableId),participant)){throw new InvalidOperationException("Duplicate transaction participant.");}
        try{this.versioned?.Register((IVersionedTransactionParticipant)participant);}
        catch{this.participants.TryRemove((participant.Partition,participant.TableId),out _);throw;}
    }
    // 使う表だけを開く(設計 20261116-使う表だけを開く.md)：表ごとの当て直しの始まりの位置と、当て直しを保留している表。
    private readonly Dictionary<ITransactionParticipant,long> replayStarts=new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ITransactionParticipant> deferredReplays=new(ReferenceEqualityComparer.Instance);
    /// <summary>当て直しを表ごとに保留できるか(素の WAL・版付きの保存なし)。</summary>
    public bool SupportsDeferredReplay=>this.journal is not null&&this.preparedJournal is null&&this.versioned is null;
    /// <summary>
    /// 表の保存の仕組みがまだ開いていないので、当て直しを保留する。afterLsn はその表が当て直し済みの WAL の位置(前の保存の時点)。
    /// 開いたら <see cref="OpenDeferred"/> を呼ぶ。保留している表の記録は、開くまで当てない。
    /// </summary>
    public void DeferReplay(ITransactionParticipant participant,long afterLsn){
        ArgumentNullException.ThrowIfNull(participant);ArgumentOutOfRangeException.ThrowIfNegative(afterLsn);
        if(!this.SupportsDeferredReplay){throw new NotSupportedException("Deferred replay requires the plain non-versioned WAL.");}
        lock(this.initialization){
            if(this.started){throw new InvalidOperationException("Defer replay before starting transactions.");}
            if(!this.Owns(participant)){throw new InvalidOperationException("Register the participant before deferring its replay.");}
            this.replayStarts[participant]=afterLsn;this.deferredReplays.Add(participant);
        }
    }
    /// <summary>
    /// 保留していた表の保存の仕組みが開いた。始まった後なら、その表の位置より後で、当て終えた位置までの記録のうち、その表の分だけを当てる。
    /// 始まる前なら保留だけを外し、当て直しは始まるときに、その表の位置から行う。
    /// 呼ぶ側は同じ表を更新する他の取引を排除する。別の表の確定と重なる場合は当て終えた位置を一度だけ読む。
    /// </summary>
    public void OpenDeferred(ITransactionParticipant participant){
        ArgumentNullException.ThrowIfNull(participant);
        lock(this.initialization){
            if(!this.deferredReplays.Remove(participant)){return;}
            if(!this.started){return;}
            var start=this.replayStarts[participant];this.replayStarts.Remove(participant);
            if(start<this.journal!.Device.FirstAvailableLsn-1){throw new InvalidDataException("The WAL was pruned beyond an unopened table's position.");}
            var applied=this.AppliedLsn;
            foreach(var record in this.journal.Device.ReadTransactions(applied)){
                if(record.Lsn<=start){continue;}if(record.Lsn>applied){break;}
                foreach(var entry in record.Draft.Entries){
                    if(entry.Partition!=participant.Partition||entry.TableId!=participant.TableId){continue;}
                    if(entry.Codec!=participant.CodecIdentity){throw new InvalidDataException("WAL codec does not match the table.");}
                    participant.Replay(entry);
                }
            }
        }
    }
    private bool ShouldReplay(ITransactionParticipant participant,long lsn,long checkpointLsn){
        if(this.deferredReplays.Contains(participant)){return false;}
        var start=checkpointLsn;if(this.replayStarts.TryGetValue(participant,out var own)){start=own;}
        return lsn>start;
    }
    public void Recover(long checkpointLsn=0){
        lock(this.initialization){this.RecoverCore(checkpointLsn);}
    }
    private void RecoverCore(long checkpointLsn){
        if(this.started){return;}
        this.failure.ThrowIfFailed();
        try{
            this.versioned?.InitializeVersion();
            if(this.preparedJournal is not null){
                if(checkpointLsn<0||checkpointLsn>this.preparedJournal.DurableLsn){throw new InvalidDataException("Checkpoint is outside retained WAL coverage.");}
                this.preparedJournal.Replay((id,lsn,metadata,entries)=>{
                    var version=this.versioned?.NextRecoveryVersion()??0;
                    foreach(var entry in entries){
                        this.Replay(this.ResolveReplayParticipant(entry),entry,id,version,lsn);
                    }
                    this.AppliedLsn=Math.Max(this.AppliedLsn,lsn);
                },checkpointLsn);
            }
            if(this.journal is not null){
                // 表ごとの当て直しの始まり(使う表だけを開く)：前の保存のときに開いていなかった表は、その表の位置から当て直す。
                var earliest=checkpointLsn;
                foreach(var start in this.replayStarts.Values){
                    if(start>this.journal.Device.RecoveredLsn){throw new InvalidDataException("A table checkpoint is ahead of the durable WAL.");}
                    earliest=Math.Min(earliest,start);
                }
                if(checkpointLsn>this.journal.Device.RecoveredLsn||earliest<this.journal.Device.FirstAvailableLsn-1){throw new InvalidDataException("Checkpoint is outside retained WAL coverage.");}
                foreach(var record in this.journal.ReadTransactions()){
                    if(record.Draft.IsPreparation){throw new InvalidDataException("Prepared WAL requires the prepared transaction replay path.");}
                    if(record.Lsn<=earliest){continue;}
                    if(record.Lsn<=checkpointLsn){
                        // 保存点より前の記録は、自分の位置がそれより前の表にだけ当てる(版付きの保存では使わない)。
                        foreach(var entry in record.Draft.Entries){
                            if(!this.participants.TryGetValue((entry.Partition,entry.TableId),out var participant)||!this.replayStarts.ContainsKey(participant)){continue;}
                            if(participant.CodecIdentity!=entry.Codec){throw new InvalidDataException("WAL codec does not match the table.");}
                            if(this.ShouldReplay(participant,record.Lsn,checkpointLsn)){participant.Replay(entry);}
                        }
                        continue;
                    }
                    foreach(var entry in record.Draft.Entries){
                        this.ResolveReplayParticipant(entry);
                    }
                    var version=this.versioned?.NextRecoveryVersion()??0;
                    foreach(var entry in record.Draft.Entries){var participant=this.ResolveReplayParticipant(entry);if(this.ShouldReplay(participant,record.Lsn,checkpointLsn)){this.Replay(participant,entry,record.Draft.Id,version,record.Lsn);}}
                    this.AppliedLsn=record.Lsn;
                }
            }
            this.AppliedLsn=Math.Max(this.AppliedLsn,checkpointLsn);this.started=true;
        }catch(Exception error){this.failure.Fail(error);throw;}
    }
    private TableAdmission? indexBuildAdmission;
    private static readonly IReadOnlyDictionary<ITransactionParticipant,bool> ConcurrentIndexWriters=new Dictionary<ITransactionParticipant,bool>();
    internal void EnableIndexBuildAdmission(){lock(this.initialization){if(this.started){throw new InvalidOperationException("Register index build admission before recovery.");}this.indexBuildAdmission??=new();}}
    internal ValueTask<TransactionScope> BeginIndexBuildAsync(CancellationToken cancellationToken)=>this.BeginCore(false,cancellationToken,buildIndex:true);
    public ValueTask<TransactionScope> BeginAsync(CancellationToken cancellationToken=default)=>this.BeginCore(false,cancellationToken);
    public ValueTask<TransactionScope> BeginReadOnlyAsync(CancellationToken cancellationToken=default)=>this.BeginCore(true,cancellationToken);
    internal bool SupportsTableAdmission=>this.versioned is null&&this.preparedJournal is null&&this.Concurrency==TransactionConcurrencyMode.Exclusive;
    private long dataRevision;
    internal long DataRevision=>Volatile.Read(ref this.dataRevision);
    internal ValueTask<TransactionScope> BeginPlannedAsync(bool readOnly,IReadOnlyDictionary<ITransactionParticipant,bool> access,CancellationToken cancellationToken){
        if(!this.SupportsTableAdmission){throw new NotSupportedException("Table admission is not available for this transaction profile.");}
        return this.BeginCore(readOnly,cancellationToken,access);
    }
    private ValueTask<TransactionScope> BeginCore(bool readOnly,CancellationToken cancellationToken,IReadOnlyDictionary<ITransactionParticipant,bool>? access=null,bool buildIndex=false){
        if(this.HasCurrentTransaction){throw new InvalidOperationException("Start a joined child through the existing transaction scope.");}
        ObjectDisposedException.ThrowIf(this.disposed||this.stopping,this);this.failure.ThrowIfFailed();
        if(!this.started){this.Recover();}
        // 非asyncの入口でholderを設定し、await先でAsyncLocalを書き戻すことに依存しない。
        var marker=new Marker();this.ambient.Value=marker;return this.Acquire(marker,readOnly,cancellationToken,access:access,buildIndex:buildIndex);
    }
    private async ValueTask<TransactionScope> Acquire(Marker marker,bool readOnly,CancellationToken cancellationToken,Guid? requestedId=null,IReadOnlyDictionary<ITransactionParticipant,bool>? access=null,bool buildIndex=false){
        var acquired=false;TransactionContext? context=null;
        try{
            // Exclusiveで1つずつ通すのは書き込みの取引だけ。版付きの保存があれば、読み込み専用の取引は開始時点の版を読むので待たない（2026-11-15の決定）。
            if(!readOnly&&this.indexBuildAdmission is{} indexAdmission){
                IReadOnlyDictionary<ITransactionParticipant,bool>? requests=ConcurrentIndexWriters;
                if(buildIndex){requests=null;}
                marker.IndexAdmission=await indexAdmission.Acquire(requests,cancellationToken,readOnly:false).ConfigureAwait(false);
            }
            if(this.SupportsTableAdmission){marker.Admission=await this.tableAdmission.Acquire(access,cancellationToken,readOnly).ConfigureAwait(false);}
            if(access is null&&this.Concurrency==TransactionConcurrencyMode.Exclusive&&!(readOnly&&this.versioned is not null)){await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);acquired=true;marker.HoldsExclusiveGate=true;}
            cancellationToken.ThrowIfCancellationRequested();ObjectDisposedException.ThrowIf(this.disposed||this.stopping,this);this.failure.ThrowIfFailed();
            var id=Guid.NewGuid();if(requestedId is{} requested){id=requested;}context=new(id,readOnly){TableAccess=access};
            if(this.versioned is not null){await this.versioned.Start(context,cancellationToken).ConfigureAwait(false);}
            marker.StoreRevision=this.captureStoreRevision?.Invoke()??long.MaxValue;
            marker.Context=context;return new TransactionScope(this,marker,context);
        }catch{marker.Active=false;marker.Context=null;if(context is not null){this.versioned?.End(context);}if(acquired){this.gate.Release();}marker.Admission?.Dispose();marker.IndexAdmission?.Dispose();throw;}
    }
    public IDisposable EnterRead(CancellationToken cancellationToken=default)=>this.EnterCurrentRead(cancellationToken,maintenance:false);
    internal IDisposable EnterStoreMaintenance()=>this.EnterCurrentRead(default,maintenance:true);
    private IDisposable EnterCurrentRead(CancellationToken cancellationToken,bool maintenance){
        if(this.versioned is not null){throw new NotSupportedException("Use a versioned read-only transaction; raw reads cannot select a snapshot.");}
        if(this.HasCurrentTransaction){throw new InvalidOperationException("Use the explicit transaction collection view.");}
        ObjectDisposedException.ThrowIf(this.disposed||this.stopping,this);
        this.failure.ThrowIfFailed();return this.EnterExclusiveRead(cancellationToken,shuttingDown:false,maintenance);
    }
    internal StoreCopySource<TSnapshot> BeginStoreCopy<TSnapshot>(ITransactionParticipant participant,Func<TSnapshot> capture,CancellationToken cancellationToken)
        where TSnapshot:class,IDisposable{
        ArgumentNullException.ThrowIfNull(capture);
        if(!this.SupportsTableAdmission||this.journal is not{} journal||!this.Owns(participant)){
            throw new NotSupportedException("Online copy requires the current-value store with a standalone transaction journal.");
        }
        // コピー用の読取先を確保する間だけ、コミットの適用と WAL 保持位置の取得を隔離する。
        using var fence=this.EnterRead(cancellationToken);
        var lsn=this.AppliedLsn;
        if(lsn!=journal.Writer.DurableLsn){throw new InvalidDataException("The store and durable WAL are at different positions.");}
        var retention=journal.Device.RetainTransactionsAfter(lsn);
        var progress=new StoreCopyProgress(this,participant,lsn);
        lock(this.storeCopiesGate){this.storeCopies=[..this.storeCopies,progress];}
        try{return new(capture(),lsn,journal,retention,progress);}
        catch{progress.Dispose();retention.Dispose();throw;}
    }

    internal sealed class StoreWritePauseTiming{
        internal long Started;
        internal long Resumed;
    }

    internal async ValueTask<IDisposable> PauseStoreWritesAsync(ITransactionParticipant participant,CancellationToken cancellationToken,
        StoreWritePauseTiming? timing=null){
        if(!this.SupportsTableAdmission||this.journal is null||!this.Owns(participant)){
            throw new NotSupportedException("Pausing store writes requires a table in a standalone current-value database.");
        }
        if(this.HasCurrentTransaction){throw new InvalidOperationException("Finish the current transaction before pausing store writes.");}
        ObjectDisposedException.ThrowIf(this.disposed||this.stopping,this);
        this.failure.ThrowIfFailed();
        var pause=await this.tableAdmission.PauseWritesAsync(participant,cancellationToken,timing).ConfigureAwait(false);
        try{
            ObjectDisposedException.ThrowIf(this.disposed||this.stopping,this);
            this.failure.ThrowIfFailed();
            return pause;
        }catch{pause.Dispose();throw;}
    }

    internal Task DrainCurrentStoreReaders()=>this.tableAdmission.DrainCurrentAdmissions();

    internal sealed record StoreCopyCommit(long Lsn,long PreviousLsn,IReadOnlyList<WalEntry> Entries);

    internal sealed class StoreCopyProgress(TransactionCoordinator owner,ITransactionParticipant participant,long baselineLsn):IDisposable{
        private StoreCopyCommit? latest;
        internal StoreCopyCommit? Latest=>Volatile.Read(ref this.latest);
        internal long Applied=>this.Latest?.Lsn??baselineLsn;

        internal void Record(long lsn,List<WalEntry> entries){
            List<WalEntry>? target=null;
            foreach(var entry in entries){
                if(entry.Partition==participant.Partition&&entry.TableId==participant.TableId){(target??=[]).Add(entry);}
            }
            if(target is not null){
                Volatile.Write(ref this.latest,new(lsn,this.Applied,target));
            }
        }

        public void Dispose(){
            lock(owner.storeCopiesGate){owner.storeCopies=Array.FindAll(owner.storeCopies,copy=>!ReferenceEquals(copy,this));}
        }
    }

    internal sealed class StoreCopySource<TSnapshot>(TSnapshot snapshot,long baselineLsn,TransactionJournal journal,IDisposable retention,StoreCopyProgress progress):IDisposable
        where TSnapshot:class,IDisposable{
        private int disposed;
        private int snapshotReleased;
        internal long BaselineLsn{get;}=baselineLsn;
        internal Guid WalId=>journal.Device.WalId;
        internal long DurableLsn=>journal.Writer.DurableLsn;
        internal long TargetAppliedLsn=>progress.Applied;
        internal StoreCopyCommit? TargetCommit=>progress.Latest;
        internal TSnapshot Snapshot{get;}=snapshot;
        internal void ReleaseSnapshot(){
            if(Interlocked.Exchange(ref this.snapshotReleased,1)==0){this.Snapshot.Dispose();}
        }

        internal (WalTransaction[] Transactions,WalFileDevice.ReplayPosition? Next) ReadChanges(
            long after,WalFileDevice.ReplayPosition? position=null,long? through=null){
            ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed)!=0,this);
            if(after<this.BaselineLsn){throw new ArgumentOutOfRangeException(nameof(after));}
            return journal.ReadCommittedBatch(after,position,through);
        }

        public void Dispose(){
            if(Interlocked.Exchange(ref this.disposed,1)!=0){return;}
            try{this.ReleaseSnapshot();}
            finally{progress.Dispose();retention.Dispose();}
        }
    }
    internal void Release(Marker marker){
        marker.Active=false;
        // コピーされた実行フローにもholderが残るため、終了した取引との参照を共有holderから切る。
        var context=marker.Context;marker.Context=null;
        if(context is not null){this.versioned?.End(context);}
        if(marker.HoldsExclusiveGate){this.gate.Release();}
        marker.Admission?.Dispose();
        marker.IndexAdmission?.Dispose();
    }
    public void StopAccepting()=>this.stopping=true;
    /// <summary>外部所有者が分離性と変更集合の凍結を確立した確定要求。版付きscopeの代用にはしない。</summary>
    public async ValueTask<TransactionCommitResult> CommitExternalAsync(Guid id,ICommittedTransactionChanges changes,ReadOnlyMemory<byte> metadata=default,CancellationToken cancellationToken=default){
        ArgumentNullException.ThrowIfNull(changes);if(id==Guid.Empty){throw new ArgumentException("A transaction identity is required.",nameof(id));}
        if(this.versioned is not null||this.preparedJournal is null){throw new NotSupportedException("External commit requires the non-versioned prepared-journal adapter.");}
        if(this.HasCurrentTransaction){throw new InvalidOperationException("Finish the ambient scope before submitting an external commit.");}
        ObjectDisposedException.ThrowIf(this.disposed||this.stopping,this);await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try{ObjectDisposedException.ThrowIf(this.disposed||this.stopping,this);this.failure.ThrowIfFailed();if(this.preparedJournal.GetOutcome(id).Kind!=TransactionOutcomeKind.Unknown){throw new InvalidOperationException("The external transaction has already completed.");}return await this.Commit(id,[changes],metadata,cancellationToken:cancellationToken,forceCommitRecord:true).ConfigureAwait(false);}
        finally{this.gate.Release();}
    }
    public IDisposable EnterReadForShutdown(){if(this.versioned is not null){this.versioned.WaitForDrain();}return this.EnterExclusiveRead(default,shuttingDown:true);}
    private IDisposable EnterExclusiveRead(CancellationToken cancellationToken,bool shuttingDown,bool maintenance=false){
        var admission=this.SupportsTableAdmission?this.tableAdmission.Acquire(null,cancellationToken,readOnly:!shuttingDown&&!maintenance).AsTask().GetAwaiter().GetResult():null;
        var held=false;
        try{
            this.gate.Wait(cancellationToken);held=true;
            if(!shuttingDown){ObjectDisposedException.ThrowIf(this.disposed||this.stopping,this);this.failure.ThrowIfFailed();}
            return new ReadLease(this.gate,admission);
        }catch{if(held){this.gate.Release();}admission?.Dispose();throw;}
    }
    internal bool Owns(ITransactionParticipant participant){
        if(participant is IRoutedVersionedTransactionParticipant{Routing:{} route} child){
            var group=route.Group;return this.participants.TryGetValue((group.Partition,group.TableId),out var owner)&&ReferenceEquals(owner,group)&&group.Owns(child);
        }
        return this.participants.TryGetValue((participant.Partition,participant.TableId),out var actual)&&ReferenceEquals(participant,actual);
    }
    private ITransactionParticipant ResolveReplayParticipant(WalEntry entry){
        if(this.participants.TryGetValue((entry.Partition,entry.TableId),out var actual)&&actual.CodecIdentity==entry.Codec){return actual;}
        IVersionedTransactionParticipant? match=null;
        foreach(var pair in this.participants){
            if(pair.Value is not IVersionedTransactionParticipantGroup group||group.Partition!=entry.Partition||!group.TryResolve(entry,out var child)){continue;}
            if(!group.Owns(child)||child.Partition!=entry.Partition||child.TableId!=entry.TableId||child.CodecIdentity!=entry.Codec||match is not null){throw new InvalidDataException("Ambiguous or invalid WAL participant route.");}match=child;
        }
        return match??throw new InvalidDataException("WAL table/schema identity mismatch.");
    }
    internal async ValueTask<TransactionCommitResult> Commit(Guid id,IReadOnlyList<ITransactionChanges> changes,ReadOnlyMemory<byte> metadata=default,bool readOnly=false,TransactionContext? context=null,CancellationToken cancellationToken=default,bool forceCommitRecord=false,Action<TransactionInstallationContext>? installed=null){
        if(context?.TableAccess is not null){
            await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try{return await this.CommitCurrent(id,changes,metadata,readOnly,context,cancellationToken,forceCommitRecord,installed).ConfigureAwait(false);}
            finally{this.gate.Release();}
        }
        return await this.CommitCurrent(id,changes,metadata,readOnly,context,cancellationToken,forceCommitRecord,installed).ConfigureAwait(false);
    }
    private async ValueTask<TransactionCommitResult> CommitCurrent(Guid id,IReadOnlyList<ITransactionChanges> changes,ReadOnlyMemory<byte> metadata,bool readOnly,TransactionContext? context,CancellationToken cancellationToken,bool forceCommitRecord,Action<TransactionInstallationContext>? installed){
        if(this.versioned is not null){return await this.versioned.Commit(context!,changes,metadata,cancellationToken,installed).ConfigureAwait(false);}
        if(installed is not null){throw new NotSupportedException("An installation observer requires a versioned domain.");}
        cancellationToken.ThrowIfCancellationRequested();
        if(readOnly){this.failure.ThrowIfFailed();return new(id,TransactionCommitKind.NoChanges,0);}
        long lsn=0;var durable=false;var submissionAttempted=false;var installationStarted=false;
        try{
            this.failure.ThrowIfFailed();
            if(this.preparedJournal is not null){
                if(forceCommitRecord){
                    var externalCommit=await this.preparedJournal.CommitAsync(id,changes.SelectMany(static change=>change.EnumerateEncoded()),metadata,cancellationToken).ConfigureAwait(false);lsn=externalCommit.Lsn;durable=true;
                    foreach(var change in changes){ApplyCommitted(change,lsn);}this.AppliedLsn=Math.Max(this.AppliedLsn,lsn);this.failure.ThrowIfFailed();return externalCommit;
                }
                using var iterator=changes.SelectMany(static change=>change.EnumerateEncoded()).GetEnumerator();var hasRows=iterator.MoveNext();
                if(!hasRows&&metadata.IsEmpty){return new(id,TransactionCommitKind.NoChanges,this.AppliedLsn);}
                IEnumerable<WalEntry> Rows(){if(hasRows){do{yield return iterator.Current;}while(iterator.MoveNext());}}
                var committed=await this.preparedJournal.CommitAsync(id,Rows(),metadata,cancellationToken).ConfigureAwait(false);lsn=committed.Lsn;durable=true;
                foreach(var change in changes){ApplyCommitted(change,lsn);}this.AppliedLsn=Math.Max(this.AppliedLsn,lsn);this.failure.ThrowIfFailed();return committed;
            }
            var began=global::Seamless.Execution.Trial.Start();
            this.failure.ThrowIfFailed();var entries=new List<WalEntry>();var parts=new SortedSet<int>();long bytes=checked(60L+metadata.Length);
            foreach(var change in changes){
                IReadOnlyList<WalEntry> encoded;
                if(this.journal is not null){encoded=change.EncodeBounded(checked((int)(this.journal.Writer.MaximumFrameBytes-bytes)));}else{encoded=change.Encode();}
                foreach(var entry in encoded){
                    bytes=checked(bytes+WalFormat.EntryPayloadBytes(entry.Codec,entry.Key.Length,entry.Row?.Length??0));if(parts.Add(entry.Partition)){bytes=checked(bytes+4);}
                    if(this.journal is not null&&bytes>this.journal.Writer.MaximumFrameBytes){throw new InvalidDataException("Transaction exceeds the WAL frame bound.");}
                    entries.Add(entry);
                }
            }
            if(entries.Count==0&&metadata.IsEmpty){return new(id,TransactionCommitKind.NoChanges,this.AppliedLsn);}
            if(parts.Count==0){parts.Add(0);}
            global::Seamless.Execution.Trial.Stop(global::Seamless.Execution.Trial.Encode,began);
            if(this.journal is not null){
                submissionAttempted=true;
                var receipt=await this.journal.AppendAsync(new(id,parts.ToArray(),entries,metadata.ToArray())).ConfigureAwait(false);
                lsn=receipt.Lsn;began=global::Seamless.Execution.Trial.Start();await receipt.Durable.ConfigureAwait(false);durable=true;global::Seamless.Execution.Trial.Stop(global::Seamless.Execution.Trial.Wait,began);
                global::Seamless.Execution.Trial.Crash?.Invoke("after-flush");
            }
            installationStarted=true;began=global::Seamless.Execution.Trial.Start();
            if(entries.Count!=0){this.DatabaseBudget?.すべての結合校正を失効させる();}
            foreach(var change in changes){ApplyCommitted(change,lsn);}
            global::Seamless.Execution.Trial.Stop(global::Seamless.Execution.Trial.Apply,began);
            if(entries.Count!=0){Interlocked.Increment(ref this.dataRevision);}
            // 対象表の書き込み枠を返す前に、移動に必要な最後の更新を公開する。
            foreach(var copy in this.storeCopies){copy.Record(lsn,entries);}
            this.AppliedLsn=Math.Max(this.AppliedLsn,lsn);this.failure.ThrowIfFailed();
            return new(id,TransactionCommitKind.Committed,lsn);
        }catch(Exception error){
            var outcome=error is TransactionCommitException commitError?commitError.Outcome:TransactionOutcomeKind.Unknown;if(durable){outcome=TransactionOutcomeKind.Committed;}
            // WAL要求と適用のどちらも始まっていない拒否は、健全な他の取引を停止しない。
            if(this.preparedJournal is null&&!submissionAttempted&&!installationStarted&&this.failure.Error is null&&(this.journal is null||this.journal.Writer.Failure.Error is null)){
                this.RecordAborted(id);throw new TransactionCommitException(id,TransactionOutcomeKind.Aborted,error);
            }
            // 分割WALの準備失敗は、最終commit未受付とjournal健全性を確認できれば個別中止。
            // durable後の反映失敗、受付済みで結果不明、WAL自体の故障だけをdomain停止へ進める。
            if(this.preparedJournal is not null&&!durable&&this.preparedJournal.Failure.Error is null){
                if(error is not TransactionCommitException){outcome=TransactionOutcomeKind.Aborted;}
                if(outcome==TransactionOutcomeKind.Aborted){this.RecordAborted(id);throw new TransactionCommitException(id,outcome,error);}
            }
            this.failure.Fail(error);this.journal?.Writer.Fail(error);
            throw new TransactionCommitException(id,outcome,error);
        }
    }
    private static void ApplyCommitted(ITransactionChanges change,long lsn){if(change is ICommittedTransactionChanges committed){committed.Apply(lsn);}else{change.Apply();}}
    internal void RecordAborted(Guid id){if(this.preparedJournal is not null){this.preparedJournal.RecordAborted(id);}else if(this.journal is not null){this.journal.RecordAborted(id);}else{lock(this.initialization){this.lastAborted=id;}}}
    public ValueTask<TransactionOutcome> GetOutcomeAsync(Guid id){
        if(this.preparedJournal is not null){return ValueTask.FromResult(this.preparedJournal.GetOutcome(id));}
        if(this.journal is not null){return ValueTask.FromResult(this.journal.GetOutcome(id));}
        lock(this.initialization){var kind=TransactionOutcomeKind.Unknown;if(id!=Guid.Empty&&id==this.lastAborted){kind=TransactionOutcomeKind.Aborted;}return ValueTask.FromResult(new TransactionOutcome(id,kind,0));}
    }
    public ValueTask DisposeAsync(){
        using var admission=this.tableAdmission.TryAcquireExclusive();
        if(admission is null||this.HasCurrentTransaction||this.versioned?.HasActive==true||!this.gate.Wait(0)){throw new InvalidOperationException("Finish active transactions before disposing the coordinator.");}
        try{this.versioned?.Dispose();this.disposed=true;}catch{this.gate.Release();throw;}
        this.gate.Release();this.gate.Dispose();return ValueTask.CompletedTask;
    }
    internal sealed class Marker{public volatile bool Active=true;public bool HoldsExclusiveGate;public TransactionContext? Context;public IDisposable? Admission;public IDisposable? IndexAdmission;public long StoreRevision=long.MaxValue;}
    private sealed class ReadLease(SemaphoreSlim gate,IDisposable? admission):IDisposable{
        private SemaphoreSlim? owner=gate;
        public void Dispose(){if(Interlocked.Exchange(ref this.owner,null) is{} held){held.Release();admission?.Dispose();}}
    }

    private sealed class TableAdmission{
        private readonly object sync=new();
        private readonly Dictionary<ITransactionParticipant,int> held=new();
        private readonly HashSet<ITransactionParticipant> pausedWrites=[];
        private readonly Dictionary<ITransactionParticipant,PauseRequest> pendingPauses=new();
        private AdmissionGeneration admissions=new();
        private Task previousAdmissions=Task.CompletedTask;
        private readonly LinkedList<AdmissionRequest> waiters=new();
        private int planned;
        private int exclusiveWaiters;
        private int exclusiveWriteWaiters;
        private bool exclusive;
        private bool exclusiveWrite;

        internal IDisposable? TryAcquireExclusive(){
            lock(this.sync){
                if(this.exclusive||this.planned!=0||this.pausedWrites.Count!=0){return null;}
                this.exclusive=true;this.exclusiveWrite=true;return this.CreateLease(null);
            }
        }

        internal Task DrainCurrentAdmissions(){
            lock(this.sync){
                if(this.admissions.Active==0){return this.previousAdmissions;}
                this.admissions.Drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
                var drained=this.admissions.Drained.Task;
                this.admissions=new();
                return this.previousAdmissions=this.previousAdmissions.IsCompletedSuccessfully?drained:Task.WhenAll(this.previousAdmissions,drained);
            }
        }

        private Lease CreateLease(KeyValuePair<ITransactionParticipant,bool>[]? access){
            this.admissions.Active++;
            return new(this,access,this.admissions);
        }
        internal async ValueTask<IDisposable> PauseWritesAsync(ITransactionParticipant table,CancellationToken cancellation,StoreWritePauseTiming? timing){
            PauseRequest request;
            lock(this.sync){
                cancellation.ThrowIfCancellationRequested();
                if(this.pausedWrites.Contains(table)||this.pendingPauses.ContainsKey(table)){
                    throw new InvalidOperationException("A write pause for this store is already in progress.");
                }
                if(!this.exclusiveWrite&&this.held.GetValueOrDefault(table)>=0){
                    var pause=this.StartPause(table,timing);
                    this.GrantAvailable();
                    return pause;
                }
                request=new(this,table,cancellation,timing);
                this.pendingPauses.Add(table,request);
            }
            using var registration=cancellation.UnsafeRegister(static state=>((PauseRequest)state!).Cancel(),request);
            return await request.Completion.Task.ConfigureAwait(false);
        }
        private WritePause StartPause(ITransactionParticipant table,StoreWritePauseTiming? timing){
            var pause=new WritePause(this,table,timing);
            this.pausedWrites.Add(table);
            if(timing is not null){timing.Started=global::System.Diagnostics.Stopwatch.GetTimestamp();}
            return pause;
        }
        private void GrantPendingPause(PauseRequest request){
            this.pendingPauses.Remove(request.Table);
            if(request.Cancellation.IsCancellationRequested){request.Completion.TrySetCanceled(request.Cancellation);return;}
            request.Completion.SetResult(this.StartPause(request.Table,request.Timing));
        }
        private void CancelPendingPause(PauseRequest request){
            lock(this.sync){
                if(this.pendingPauses.TryGetValue(request.Table,out var pending)&&ReferenceEquals(pending,request)){
                    this.pendingPauses.Remove(request.Table);
                    request.Completion.TrySetCanceled(request.Cancellation);
                }
            }
        }
        private void ResumeWrites(ITransactionParticipant table,StoreWritePauseTiming? timing){
            lock(this.sync){
                this.pausedWrites.Remove(table);
                if(timing is not null){timing.Resumed=global::System.Diagnostics.Stopwatch.GetTimestamp();}
                this.GrantAvailable();
            }
        }
        internal async ValueTask<IDisposable> Acquire(IReadOnlyDictionary<ITransactionParticipant,bool>? access,CancellationToken cancellation,bool readOnly){
            var tables=access?.ToArray();
            LinkedListNode<AdmissionRequest> waiter;
            lock(this.sync){
                cancellation.ThrowIfCancellationRequested();
                if(this.waiters.Count==0&&this.CanGrant(tables,readOnly)){return this.Grant(tables,readOnly);}
                waiter=this.waiters.AddLast(new AdmissionRequest(tables,readOnly,cancellation));
                if(tables is null){if(readOnly){this.exclusiveWaiters++;}else{this.exclusiveWriteWaiters++;}}
                this.GrantAvailable();
            }
            using var registration=cancellation.UnsafeRegister(_=>this.Cancel(waiter),null);
            return await waiter.Value.Completion.Task.ConfigureAwait(false);
        }
        private bool CanGrant(KeyValuePair<ITransactionParticipant,bool>[]? tables,bool readOnly){
            if(this.exclusive){return false;}
            if(tables is null){return this.planned==0&&(readOnly||this.pausedWrites.Count==0);}
            return this.exclusiveWaiters==0&&(this.exclusiveWriteWaiters==0||this.pausedWrites.Count!=0)&&
                tables.All(item=>(!item.Value||!this.pausedWrites.Contains(item.Key))&&
                    (!this.held.TryGetValue(item.Key,out var mode)||mode>0&&!item.Value));
        }
        private Lease Grant(KeyValuePair<ITransactionParticipant,bool>[]? tables,bool readOnly){
            if(tables is null){this.exclusive=true;this.exclusiveWrite=!readOnly;}
            else{
                this.planned++;
                foreach(var (table,write) in tables){this.held[table]=write?-1:this.held.GetValueOrDefault(table)+1;}
            }
            return this.CreateLease(tables);
        }
        private void GrantAvailable(){
            HashSet<ITransactionParticipant>? earlierWrites=null;
            for(var waiter=this.waiters.First;waiter is not null;){
                var next=waiter.Next;
                var request=waiter.Value;
                if(request.Cancellation.IsCancellationRequested){
                    waiter=next;
                    continue;
                }
                if(this.CanGrant(request.Tables,request.ReadOnly)&&
                    (earlierWrites is null||request.Tables is null||!request.Tables.Any(item=>item.Value&&earlierWrites.Contains(item.Key)))){
                    this.Remove(waiter);
                    request.Completion.SetResult(this.Grant(request.Tables,request.ReadOnly));
                }else if(request.Tables is{} tables){
                    // 古い書き込み要求が待つ間、同じ表への後続の書き込みを先に通さない。
                    foreach(var (table,write) in tables){
                        if(write){(earlierWrites??=[]).Add(table);}
                    }
                }
                waiter=next;
            }
        }
        private void Cancel(LinkedListNode<AdmissionRequest> waiter){
            lock(this.sync){
                if(waiter.List is null){return;}
                this.Remove(waiter);
                waiter.Value.Completion.TrySetCanceled(waiter.Value.Cancellation);
                this.GrantAvailable();
            }
        }
        private void Remove(LinkedListNode<AdmissionRequest> waiter){
            this.waiters.Remove(waiter);
            if(waiter.Value.Tables is null){
                if(waiter.Value.ReadOnly){this.exclusiveWaiters--;}else{this.exclusiveWriteWaiters--;}
            }
        }
        private void Release(KeyValuePair<ITransactionParticipant,bool>[]? access,AdmissionGeneration generation){
            lock(this.sync){
                if(access is null){
                    this.exclusive=false;this.exclusiveWrite=false;
                    if(this.pendingPauses.Count!=0){
                        foreach(var request in this.pendingPauses.Values.ToArray()){this.GrantPendingPause(request);}
                    }
                }
                else{
                    foreach(var (table,write) in access){
                        if(write||this.held[table]==1){this.held.Remove(table);}else{this.held[table]--;}
                        if(write&&this.pendingPauses.TryGetValue(table,out var request)){
                            // 後続の書き込みを起こす前に、終了した書き込みから切り替えへ受付権を渡す。
                            this.GrantPendingPause(request);
                        }
                    }
                    this.planned--;
                }
                if(--generation.Active==0){generation.Drained?.SetResult();}
                this.GrantAvailable();
            }
        }
        private sealed record AdmissionRequest(KeyValuePair<ITransactionParticipant,bool>[]? Tables,bool ReadOnly,CancellationToken Cancellation){
            internal TaskCompletionSource<IDisposable> Completion{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        private sealed class PauseRequest(TableAdmission owner,ITransactionParticipant table,CancellationToken cancellation,StoreWritePauseTiming? timing){
            internal ITransactionParticipant Table{get;}=table;
            internal CancellationToken Cancellation{get;}=cancellation;
            internal StoreWritePauseTiming? Timing{get;}=timing;
            internal TaskCompletionSource<IDisposable> Completion{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal void Cancel()=>owner.CancelPendingPause(this);
        }
        private sealed class AdmissionGeneration{
            internal int Active;
            internal TaskCompletionSource? Drained;
        }
        private sealed class Lease(TableAdmission owner,KeyValuePair<ITransactionParticipant,bool>[]? access,AdmissionGeneration generation):IDisposable{
            private TableAdmission? admission=owner;
            public void Dispose()=>Interlocked.Exchange(ref this.admission,null)?.Release(access,generation);
        }
        private sealed class WritePause(TableAdmission owner,ITransactionParticipant table,StoreWritePauseTiming? timing):IDisposable{
            private TableAdmission? admission=owner;
            public void Dispose()=>Interlocked.Exchange(ref this.admission,null)?.ResumeWrites(table,timing);
        }
    }
}
public sealed partial class TransactionScope:IAsyncDisposable{
    internal global::Seamless.Execution.ImportedJoinComparisonMode? 取り込み結合の固定方式を取得する(string 演算箇所,global::System.Reflection.Assembly クエリのアセンブリ)=>
        this.state.結合方式の固定指定 is {} 固定指定一覧&&ReferenceEquals(固定指定一覧.公開アセンブリ,クエリのアセンブリ)&&固定指定一覧.箇所別の方式.TryGetValue(演算箇所,out var 方式)?方式:null;
    internal global::Seamless.Execution.取り込み結合費用校正? 取り込み結合校正を取得する(string 演算箇所,global::System.Reflection.Assembly 対象アセンブリ)=>
        this.state.公開済み結合校正 is{} 校正一覧&&ReferenceEquals(校正一覧.公開アセンブリ,対象アセンブリ)&&校正一覧.箇所別の校正値.TryGetValue(演算箇所,out var 校正)?校正:null;
    internal long 取り込み結合のストア世代=>this.state.Marker.StoreRevision;
    internal global::Seamless.Execution.ResourceBudget? QueryMemoryBudget=>this.state.Owner.DatabaseBudget;
    internal long 取り込み結合のメモリ上限=>this.QueryMemoryBudget?.MemoryLimitBytes??0;
    internal (long? 設定版,double 許容遅延率) 取り込み結合の校正設定=>
        this.state.結合校正設定??=(this.QueryMemoryBudget?.結合校正設定を読む?.Invoke()??(null,0d));
    private readonly State state;
    private readonly TransactionScope? parent;
    private readonly global::Seamless.Execution.ResourceReservation? metadata;
    private bool closed;
    internal TransactionScope(TransactionCoordinator owner,TransactionCoordinator.Marker marker,TransactionContext context){this.state=new(owner,marker,context);this.state.Current=this;this.state.Context.Retire=this.RetireReadOnly;}
    private TransactionScope(State state,TransactionScope parent){this.state=state;this.parent=parent;this.metadata=state.Context.Domain?.ReserveMetadata(state.Context,128);}
    public Guid Id=>this.state.Id;
    public bool IsReadOnly=>this.state.Context.IsReadOnly;
    internal bool IsRollbackOnly=>this.state.Aborted;
    internal bool CanRestoreSavepoint=>!this.state.Aborted&&!this.state.Context.IsAborted;
    internal void MarkRollbackOnly(){
        using var access=this.Enter();
        this.state.Aborted=true;
    }
    internal void ValidateOwner(TransactionCoordinator owner){if(!ReferenceEquals(this.state.Owner,owner)){throw new ArgumentException("The scope belongs to another transaction owner.",nameof(owner));}using var access=this.Enter(allowQuery:true);}
    internal void RegisterLiveGroup(VersionedTransactionParticipantGroup group){
        ArgumentNullException.ThrowIfNull(group);
        using var access=this.Enter();
        this.state.Context.EnsureWritable();
        var domain=this.state.Context.Domain??throw new NotSupportedException("Live database groups require a versioned domain.");
        domain.RegisterLiveGroup(this.state.Context,group);
    }
    public TransactionScope BeginNested(){
        using var access=this.Enter();var child=new TransactionScope(this.state,this);this.state.Current=child;return child;
    }
    public void CreateSavepoint(string name)=>this.CreateSavepoint(name,allowOwnedOperation:false);
    internal void CreateSavepoint(string name,bool allowOwnedOperation){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var access=this.Enter(allowQuery:allowOwnedOperation);
        if(this.state.Aborted){throw new InvalidOperationException("The transaction is rollback-only.");}
        var point=new Savepoint(name,this.SavepointMetadata(name));
        try{
            foreach(var pair in this.state.Changes){
                // 表の変更は位置だけを覚える。独自の参加者は中身を写す。
                if(pair.Value is Collections.ITableChanges changes){point.Changes.Add(pair.Key,changes.CreateUndoPoint());}
                else{point.Changes.Add(pair.Key,pair.Value.CreateSnapshot());}
            }
            foreach(var change in this.state.Extra){point.Extra.Add(change.CreateSnapshot());}
            this.state.Savepoints.Add(point);
        }catch{point.Dispose();throw;}
    }
    public void RollbackToSavepoint(string name)=>this.RollbackToSavepoint(name,allowOwnedOperation:false);
    internal void RollbackToSavepoint(string name,bool allowOwnedOperation){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var access=this.Enter(allowQuery:allowOwnedOperation);
        if(this.state.Aborted){throw new InvalidOperationException("The transaction is rollback-only.");}
        var index=this.state.Savepoints.FindLastIndex(point=>string.Equals(point.Name,name,StringComparison.Ordinal));
        if(index<0){throw new KeyNotFoundException("Savepoint not found: "+name);}
        var target=this.state.Savepoints[index];
        var restored=new Savepoint(name,this.SavepointMetadata(name));
        try{
            // 失敗し得る写しを先に全部作り、今の変更にはその後で触る。
            foreach(var pair in target.Changes){if(pair.Value is ITransactionChanges copied){restored.Changes.Add(pair.Key,copied.CreateSnapshot());}}
            foreach(var change in target.Extra){restored.Extra.Add(change.CreateSnapshot());}
        }catch{restored.Dispose();throw;}
        var current=new Dictionary<ITransactionParticipant,ITransactionChanges>(this.state.Changes);
        try{
            this.state.Changes.Clear();
            // 参加した順を保存点の時点と同じにする。
            foreach(var pair in target.Changes){
                if(restored.Changes.Remove(pair.Key,out var copied)){this.state.Changes.Add(pair.Key,(ITransactionChanges)copied);continue;}
                this.state.Changes.Add(pair.Key,((Collections.ITableChanges)current[pair.Key]).Rewind(pair.Value));
                current.Remove(pair.Key);
            }
            // 残りは、写しに置き換えた参加者の古い中身と、保存点の後で初めて使った表。
            foreach(var change in current){change.Value.Dispose();current.Remove(change.Key);}
            foreach(var change in this.state.Extra){change.Dispose();}
            this.state.Extra.Clear();
            this.state.Extra.AddRange(restored.Extra);restored.Extra.Clear();
        }catch{
            // 一部の表だけが戻った中身を確定させない。まだ戻していない分は、取引の終了で片付ける。
            this.state.Aborted=true;
            this.state.Extra.AddRange(current.Values);
            throw;
        }finally{restored.Dispose();}
        for(var item=this.state.Savepoints.Count-1;item>index;item--){this.state.Savepoints[item].Dispose();this.state.Savepoints.RemoveAt(item);}
    }
    public void ReleaseSavepoint(string name)=>this.ReleaseSavepoint(name,allowOwnedOperation:false);
    internal void ReleaseSavepoint(string name,bool allowOwnedOperation){
        using var access=this.Enter(allowQuery:allowOwnedOperation);var index=this.state.Savepoints.FindLastIndex(point=>string.Equals(point.Name,name,StringComparison.Ordinal));
        if(index<0){throw new KeyNotFoundException("Savepoint not found: "+name);}
        this.state.Savepoints[index].Dispose();this.state.Savepoints.RemoveAt(index);
    }
    public void Enlist(ITransactionChanges changes){
        if(this.HasTablePlan){throw new NotSupportedException("Unbound changes cannot be enlisted in a planned table transaction.");}
        this.EnlistLegacyChanges(changes);
    }
    internal void EnlistLegacyChanges(ITransactionChanges changes){using var access=this.Enter();this.state.Context.EnsureWritable();if(this.state.Context.Domain is not null){throw new NotSupportedException("Register versioned participants before starting the domain.");}this.state.Extra.Add(changes);}
    public T Use<T,TResult>(ITransactionParticipant participant,Func<TResult,T> action) where TResult:class,ITransactionChanges{
        using var access=this.Enter(allowQuery:true);var changes=this.GetChanges(participant);
        var result=action((TResult)changes);this.state.Context.ThrowIfUnavailable();return result;
    }
    /// <summary>引数をキャプチャせず、単一の取引操作へ渡す。</summary>
    public T Use<T,TChanges,TState>(ITransactionParticipant participant,TState value,Func<TChanges,TState,T> action) where TChanges:class,ITransactionChanges{
        // 単一の操作として扱い、クエリ用の再入権限は付与しない。
        using var access=this.Enter(allowQuery:true);var changes=this.GetChanges(participant);
        var result=action((TChanges)changes,value);this.state.Context.ThrowIfUnavailable();return result;
    }
    public void Use<TChanges,TState>(ITransactionParticipant participant,ref TState value,TransactionOperation<TChanges,TState> operation) where TChanges:class,ITransactionChanges{
        using var access=this.Enter(allowQuery:true);var changes=this.GetChanges(participant);var previous=this.state.QueryThread;this.state.QueryThread=Environment.CurrentManagedThreadId;
        try{operation((TChanges)changes,ref value);this.state.Context.ThrowIfUnavailable();}finally{this.state.QueryThread=previous;}
    }
    internal bool MoveNextRow<TChanges,TRecord>(ITransactionParticipant participant,IEnumerator<TRecord> iterator)
        where TChanges:class,ITransactionChanges{
        using var access=this.Enter(allowQuery:true);
        // 各行で既存の取引操作と同じ表アクセス、所属、変更セットの型を確認する。
        _=(TChanges)this.GetChanges(participant);
        var result=iterator.MoveNext();
        this.state.Context.ThrowIfUnavailable();
        return result;
    }
    internal bool HasChangeSet(ITransactionParticipant participant)=>this.state.Changes.ContainsKey(participant);
    internal bool HasPendingTableWrites(ITransactionParticipant participant)=>
        this.state.Changes.TryGetValue(participant,out var changes)&&changes is Collections.ITableChanges{HasPendingWrites:true};
    internal bool HasTablePlan=>this.state.Context.TableAccess is not null;
    internal bool CanWriteTable(ITransactionParticipant participant)=>this.state.Context.CanWriteTable(participant);
    internal void CheckTableAccess(ITransactionParticipant participant,bool write)=>this.state.Context.CheckTableAccess(participant,write);
    private ITransactionChanges GetChanges(ITransactionParticipant participant){
        this.CheckTableAccess(participant,false);
        this.state.Owner.Failure.ThrowIfFailed();
        if(this.state.Aborted){throw new InvalidOperationException("The joined transaction was aborted.");}
        if(!this.state.Owner.Owns(participant)){throw new InvalidOperationException("Collection belongs to a different transaction database.");}
        if(!this.state.Changes.TryGetValue(participant,out var changes)){
            var reserved=this.state.Context.Domain?.UseParticipant(this.state.Context,participant)??false;
            try{
            if(participant is IVersionedTransactionParticipant versioned){changes=versioned.CreateChanges(this.state.Context);}
            else if(participant is IContextualTransactionParticipant contextual){changes=contextual.CreateChanges(this.state.Context);}
            else{
                if(this.IsReadOnly){throw new NotSupportedException("This participant cannot enforce a read-only transaction.");}
                changes=participant.CreateChanges();
            }
            this.state.Changes.Add(participant,changes);
            }catch{if(reserved){this.state.Context.Domain!.UndoParticipant(this.state.Context,participant);}throw;}
        }
        return changes;
    }
    public ValueTask<TransactionCommitResult> CommitAsync()=>this.CommitAsync(ReadOnlyMemory<byte>.Empty);
    public ValueTask<TransactionCommitResult> CommitAsync(ReadOnlyMemory<byte> metadata)=>this.CommitAsync(metadata,default);
    public ValueTask<TransactionCommitResult> CommitAsync(ReadOnlyMemory<byte> metadata,CancellationToken cancellationToken)=>this.CommitCore(metadata,cancellationToken,null);
    private async ValueTask<TransactionCommitResult> CommitCore(ReadOnlyMemory<byte> metadata,CancellationToken cancellationToken,Action<TransactionInstallationContext>? installed){
        using var access=this.Enter();
        if(this.parent is not null&&!metadata.IsEmpty){throw new InvalidOperationException("Only the outer transaction can publish commit metadata.");}
        if(!metadata.IsEmpty){this.state.Context.EnsureWritable();}
        TransactionCommitResult result=default;Exception? operationError=null;
        try{
            if(this.state.Aborted){if(this.state.Context.Domain is not null){throw new TransactionAbortedException(this.Id,TransactionAbortReason.JoinedRollback);}throw new InvalidOperationException("The joined transaction was aborted.");}
            if(this.parent is not null){cancellationToken.ThrowIfCancellationRequested();this.closed=true;this.state.Current=this.parent;this.metadata?.Dispose();return new(this.Id,TransactionCommitKind.Voted,0);}
            if(!this.IsReadOnly){var previous=this.state.QueryThread;this.state.QueryThread=Environment.CurrentManagedThreadId;var began=global::Seamless.Execution.Trial.Start();try{this.state.Owner.ValidateCommit(this);global::Seamless.Execution.Trial.Stop(global::Seamless.Execution.Trial.Validate,began);}finally{this.state.QueryThread=previous;}}
            result=await this.state.Owner.Commit(this.Id,this.state.Changes.Values.Concat(this.state.Extra).ToArray(),metadata,this.IsReadOnly,this.state.Context,cancellationToken,installed:installed).ConfigureAwait(false);return result;
        }catch(Exception error){if(error is TransactionAbortedException||error is OperationCanceledException){this.state.Aborted=true;}operationError=error;throw;}
        finally{
            if(this.parent is null){
                try{this.CloseRoot();}catch(Exception cleanup){
                    if(operationError is TransactionCommitException prior){throw new TransactionCommitException(this.Id,prior.Outcome,new AggregateException(prior,cleanup));}
                    if(operationError is not null){throw new AggregateException(operationError,cleanup);}
                    var outcome=TransactionOutcomeKind.Unknown;if(result.Kind==TransactionCommitKind.Committed){outcome=TransactionOutcomeKind.Committed;}
                    throw new TransactionCommitException(this.Id,outcome,cleanup);
                }
            }
        }
    }
    public ValueTask RollbackAsync(){
        using var access=this.Enter(false);this.state.Aborted=true;
        if(this.parent is not null){this.closed=true;this.state.Current=this.parent;this.metadata?.Dispose();}else{this.CloseRoot();}
        return ValueTask.CompletedTask;
    }
    public ValueTask DisposeAsync(){if(this.closed||Volatile.Read(ref this.state.Retired)!=0){this.closed=true;return ValueTask.CompletedTask;}return this.RollbackAsync();}
    private Access Enter(bool requireAvailable=true,bool allowQuery=false){
        if(Volatile.Read(ref this.state.IndependentMetadata)!=0){throw new InvalidOperationException("Wait for the independent metadata commit before using its parent transaction.");}
        if(requireAvailable&&this.state.Context.IsAborted){this.state.Context.ThrowIfUnavailable();}
        ObjectDisposedException.ThrowIf(this.closed,this);
        if(Interlocked.CompareExchange(ref this.state.Busy,1,0)!=0){
            if(allowQuery&&this.state.QueryThread==Environment.CurrentManagedThreadId){this.state.Context.Domain?.BeginOperation(this.state.Context);return new Access(this.state,true,false);}
            throw new InvalidOperationException("Concurrent operations on a transaction are not supported.");
        }
        if(!ReferenceEquals(this.state.Current,this)){Volatile.Write(ref this.state.Busy,0);throw new InvalidOperationException("Finish the innermost transaction scope first.");}
        try{
            if(requireAvailable){this.state.Context.ThrowIfUnavailable();this.state.Context.Domain?.BeginOperation(this.state.Context);}
            return new Access(this.state,requireAvailable);
        }catch{Volatile.Write(ref this.state.Busy,0);throw;}
    }
    private void RetireReadOnly(){this.state.Aborted=true;this.CloseRoot();}
    private global::Seamless.Execution.ResourceReservation? SavepointMetadata(string name)=>this.state.Context.Domain?.ReserveMetadata(this.state.Context,checked(128L+name.Length*2L+this.state.Changes.Count*512L));
    private void CloseRoot(){
        if(Interlocked.Exchange(ref this.state.Retired,1)!=0){return;}
        this.closed=true;
        var errors=new List<Exception>();
        CompletionRegistration[] completions=[];
        try{
            foreach(var change in this.state.Changes.Values.Concat(this.state.Extra)){try{change.Dispose();}catch(Exception error){errors.Add(error);}}
            foreach(var point in this.state.Savepoints){try{point.Dispose();}catch(Exception error){errors.Add(error);}}
            this.state.Savepoints.Clear();
            lock(this.state.Completions){completions=this.state.Completions.ToArray();this.state.Completions.Clear();}
            RunCompletions(afterRelease:false);
            var current=this.state.Current;this.state.Current=null;
            while(current is not null){current.closed=true;current.metadata?.Dispose();current=current.parent;}
        }
        finally{
            this.state.Context.Close();
            this.state.Changes.Clear();this.state.Extra.Clear();
            try{if(this.state.Aborted){this.state.Owner.RecordAborted(this.Id);}}finally{this.state.Owner.Release(this.state.Marker);}
        }
        RunCompletions(afterRelease:true);
        if(errors.Count>0){var error=new AggregateException("Transaction cleanup failed.",errors);this.state.Owner.Failure.Fail(error);throw error;}

        void RunCompletions(bool afterRelease){
            foreach(var completion in completions){
                if(completion.AfterRelease!=afterRelease){continue;}
                try{completion.Run();}catch(Exception error){errors.Add(error);}
            }
        }
    }
    private sealed class State{
        internal State(TransactionCoordinator owner,TransactionCoordinator.Marker marker,TransactionContext context){
            this.Owner=owner;this.Marker=marker;this.Context=context;this.結合方式の固定指定=owner.DatabaseBudget?.結合方式の固定指定;this.公開済み結合校正=owner.DatabaseBudget?.公開済み結合校正;
        }
        public TransactionCoordinator Owner{get;}
        public TransactionCoordinator.Marker Marker{get;}
        public Guid Id=>this.Context.Id;
        public TransactionContext Context{get;}
        internal global::Seamless.Execution.ResourceBudget.結合方式の固定指定のスナップショット? 結合方式の固定指定{get;}
        internal global::Seamless.Execution.ResourceBudget.結合校正のスナップショット? 公開済み結合校正{get;}
        internal (long? 設定版,double 許容遅延率)? 結合校正設定;
        public Dictionary<ITransactionParticipant,ITransactionChanges> Changes{get;}=[];
        public List<ITransactionChanges> Extra{get;}=[];
        public List<Savepoint> Savepoints{get;}=[];
        public List<CompletionRegistration> Completions{get;}=[];
        public TransactionScope? Current;
        public int Busy;
        public int QueryThread;
        public int IndependentMetadata;
        public bool Aborted;
        public int Retired;
    }
    private sealed class Savepoint(string name,global::Seamless.Execution.ResourceReservation? memory=null):IDisposable{
        internal string Name{get;}=name;
        /// <summary>表は戻る位置、独自の参加者は中身の写し (<see cref="ITransactionChanges"/>)。</summary>
        internal Dictionary<ITransactionParticipant,IDisposable> Changes{get;}=[];
        internal List<ITransactionChanges> Extra{get;}=[];
        public void Dispose(){
            List<Exception>? errors=null;
            try{foreach(var change in this.Changes.Values.Concat(this.Extra)){try{change.Dispose();}catch(Exception error){errors??=[];errors.Add(error);}}}
            finally{this.Changes.Clear();this.Extra.Clear();memory?.Dispose();}
            if(errors is not null){throw new AggregateException("Savepoint cleanup failed.",errors);}
        }
    }
    private readonly struct Access(State state,bool operation,bool ownsBusy=true):IDisposable{
        public void Dispose(){try{if(operation){state.Context.Domain?.EndOperation(state.Context);}}finally{if(ownsBusy){Volatile.Write(ref state.Busy,0);}}}
    }
}
