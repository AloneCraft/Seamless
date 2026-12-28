using System.Runtime.InteropServices;
using Seamless.Collections.Iteration;
using Seamless.Execution;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
namespace PartitionedTable;

/// <summary>区画に分けた保存先を、今の取引と共通の変更記録につなぐ参加先。競合の検査と公開の順序は既存の調整役に任せる。</summary>
internal sealed class PartitionedTransactionalTable<TKey,TRow,TLayout>:IVersionedTransactionParticipant where TKey:unmanaged,IEquatable<TKey> where TLayout:struct,IRowLayout<TKey,TRow>{
    private readonly PartitionedStore<TKey,TRow,TLayout> store;
    private readonly ExecutionScope resources;
    private readonly long memoryLimit;
    internal PartitionedTransactionalTable(int tableId,PartitionedStore<TKey,TRow,TLayout> store,ExecutionScope resources,long memoryLimit){this.TableId=tableId;this.store=store;this.resources=resources;this.memoryLimit=memoryLimit;}
    public int Partition=>0;
    public int TableId{get;}
    public string CodecIdentity=>"partitioned|"+TLayout.Identity;
    public long RecoveredVersion=>this.store.RecoveredVersion;
    public ITransactionChanges CreateChanges()=>throw new NotSupportedException("A versioned transaction context is required.");
    public IVersionedTransactionChanges CreateChanges(TransactionContext context)=>new Changes(this,context);
    public void Replay(WalEntry entry)=>throw new NotSupportedException("Versioned replay requires an installation context.");
    public void Replay(WalEntry entry,TransactionInstallationContext context){
        // 保存した位置までの記録は、ファイルの行に含まれている。
        if(context.Lsn<=this.store.RecoveredLsn){return;}
        if(entry.Key.Length!=System.Runtime.CompilerServices.Unsafe.SizeOf<TKey>()){throw new InvalidDataException("A logged key has an invalid length.");}
        var key=MemoryMarshal.Read<TKey>(entry.Key);
        if(entry.Row is{} row&&!TLayout.KeyOf(TLayout.Read(row.AsSpan(0,Partition<TKey,TRow,TLayout>.FixedBytes),row.AsSpan(Partition<TKey,TRow,TLayout>.FixedBytes))).Equals(key)){throw new InvalidDataException("A logged row does not match its key.");}
        this.store.Install(context.CommitVersion,context.Lsn,[new(key,entry.Row??[],entry.Mutation==WalMutation.Delete)]);
    }
    internal bool TryGetValue(TransactionScope scope,TKey key,out TRow row){var result=scope.Use<(bool Found,TRow Row),Changes>(this,changes=>changes.Read(key));row=result.Row;return result.Found;}
    internal void Set(TransactionScope scope,TRow row)=>scope.Use<bool,Changes>(this,changes=>{changes.Set(row);return true;});
    internal bool Remove(TransactionScope scope,TKey key)=>scope.Use<bool,Changes>(this,changes=>changes.Remove(key));
    internal TStrategy Iterate<TStrategy>(TransactionScope scope,TStrategy strategy) where TStrategy:struct,IStrategy<TStrategy,TRow>{return scope.Use<TStrategy,Changes>(this,changes=>{changes.Iterate(ref strategy);return strategy;});}
    internal TStrategy IterateParallel<TStrategy>(TransactionScope scope,TStrategy strategy,int workers) where TStrategy:struct,IParallelStrategy<TStrategy,TRow>{return scope.Use<TStrategy,Changes>(this,changes=>{changes.IterateParallel(ref strategy,workers);return strategy;});}
    /// <summary>1つの整数の欄だけの合計。確定前の変更を持たない取引で使う。</summary>
    internal long Sum(TransactionScope scope,int column,int workers)=>scope.Use<long,Changes>(this,changes=>changes.Sum(column,workers));
    private sealed class Changes:IVersionedTransactionChanges{
        private readonly PartitionedTransactionalTable<TKey,TRow,TLayout> table;
        private readonly TransactionContext context;
        private readonly TransactionChangeSet<TKey,TRow> changes;
        private bool disposed;
        internal Changes(PartitionedTransactionalTable<TKey,TRow,TLayout> table,TransactionContext context):this(table,context,null){}
        private Changes(PartitionedTransactionalTable<TKey,TRow,TLayout> table,TransactionContext context,TransactionChangeSet<TKey,TRow>? changes){
            this.table=table;this.context=context;
            if(!table.store.TryOpenReader(context.ReadVersion)){throw new TransactionAbortedException(context.Id,TransactionAbortReason.HistoryPressure);}
            try{this.changes=changes??new(table.resources,table.memoryLimit);}catch{table.store.CloseReader(context.ReadVersion);throw;}
        }
        internal (bool Found,TRow Row) Read(TKey key){
            this.context.ObserveRead(this.table,KeyBytes.Of(in key));
            if(!this.changes.IsEmpty&&this.changes.TryGetValue(key,out var own)){return(!own.Deleted,own.Record);}
            var found=this.table.store.TryGetValue(key,this.context.ReadVersion,out var row);return(found,row);
        }
        internal void Set(TRow row){this.context.EnsureWritable();var key=TLayout.KeyOf(in row);this.context.ObserveWrite(this.table,KeyBytes.Of(in key));this.changes.Set(key,new(false,row));}
        internal bool Remove(TKey key){
            this.context.EnsureWritable();if(!this.Read(key).Found){return false;}
            this.context.ObserveWrite(this.table,KeyBytes.Of(in key));this.changes.Set(key,new(true,default!));return true;
        }
        internal void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,IStrategy<TStrategy,TRow>{
            this.context.ObserveTableRead(this.table);
            if(this.changes.IsEmpty){this.table.store.Iterate(ref strategy,this.context.ReadVersion);this.context.ThrowIfUnavailable();return;}
            var overlay=new Overlay<TStrategy>{Strategy=strategy,Changes=this.changes};
            var keep=this.table.store.Iterate(ref overlay,this.context.ReadVersion);strategy=overlay.Strategy;
            foreach(var change in this.changes.Enumerate()){if(!keep){break;}if(!change.Value.Deleted){keep=TStrategy.Invoke(ref strategy,change.Value.Record);}}
            this.context.ThrowIfUnavailable();
        }
        internal void IterateParallel<TStrategy>(ref TStrategy strategy,int workers) where TStrategy:struct,IParallelStrategy<TStrategy,TRow>{
            if(!this.changes.IsEmpty||workers==1){this.Iterate(ref strategy);return;}
            this.context.ObserveTableRead(this.table);var seed=strategy;var partial=new TStrategy[workers];
            Parallel.For(0,workers,new ParallelOptions{MaxDegreeOfParallelism=workers},worker=>{var part=TStrategy.CreatePartial(in seed);this.table.store.Iterate(ref part,this.context.ReadVersion,worker,workers);partial[worker]=part;});
            foreach(ref readonly var part in partial.AsSpan()){TStrategy.Merge(ref strategy,in part);}
            this.context.ThrowIfUnavailable();
        }
        internal long Sum(int column,int workers){
            if(!this.changes.IsEmpty){throw new NotSupportedException("A column sum does not include uncommitted changes.");}
            this.context.ObserveTableRead(this.table);var partial=new long[workers];
            if(workers==1){partial[0]=this.table.store.Sum(column,this.context.ReadVersion);}
            else{Parallel.For(0,workers,new ParallelOptions{MaxDegreeOfParallelism=workers},worker=>partial[worker]=this.table.store.Sum(column,this.context.ReadVersion,worker,workers));}
            this.context.ThrowIfUnavailable();return partial.Sum();
        }
        /// <summary>保存済みの行のうち、この取引で変えたキーを飛ばす。変えた行は最後にまとめて渡す。</summary>
        private struct Overlay<TStrategy>:IStrategy<Overlay<TStrategy>,TRow> where TStrategy:struct,IStrategy<TStrategy,TRow>{
            internal TStrategy Strategy;
            internal TransactionChangeSet<TKey,TRow> Changes;
            public static bool Invoke(ref Overlay<TStrategy> self,TRow item)=>self.Changes.TryGetValue(TLayout.KeyOf(in item),out _)||TStrategy.Invoke(ref self.Strategy,item);
        }
        public ITransactionChanges CreateSnapshot()=>new Changes(this.table,this.context,this.changes.CreateSnapshot());
        public ValueTask<PreparedTransactionParticipant> PrepareAsync(TransactionPreparationContext preparation,CancellationToken cancellationToken){
            this.context.ThrowIfUnavailable();var mutations=new List<Mutation<TKey>>();var memory=this.table.resources.Budget.ReserveMemory(0);
            try{
                long bytes=0;
                foreach(var change in this.changes.Enumerate()){
                    cancellationToken.ThrowIfCancellationRequested();byte[] row=[];
                    if(!change.Value.Deleted){
                        var record=change.Value.Record;var size=Partition<TKey,TRow,TLayout>.FixedBytes;row=new byte[checked(size+TLayout.VariableLength(in record))];TLayout.Write(in record,row.AsSpan(0,size),row.AsSpan(size));
                    }
                    bytes=checked(bytes+128+row.Length);if(bytes>preparation.MaximumFrameBytes+(long)mutations.Count*128){throw new TransactionAbortedException(this.context.Id,TransactionAbortReason.ResourceLimit);}
                    memory.Resize(bytes);mutations.Add(new(change.Key,row,change.Value.Deleted));
                }
                return ValueTask.FromResult<PreparedTransactionParticipant>(new Preparation(this.table,mutations.ToArray(),memory));
            }catch{memory.Dispose();throw;}
        }
        public void Install(TransactionInstallationContext installation,PreparedTransactionParticipant preparation)=>this.table.store.Install(installation.CommitVersion,installation.Lsn,((Preparation)preparation).Mutations);
        public IReadOnlyList<WalEntry> Encode()=>throw new NotSupportedException("Prepare the versioned change set before encoding WAL rows.");
        public void Apply()=>throw new NotSupportedException("Versioned changes require atomic domain installation.");
        public void Dispose(){if(this.disposed){return;}this.disposed=true;try{this.changes.Dispose();}finally{this.table.store.CloseReader(this.context.ReadVersion);}}
    }
    private sealed class Preparation(PartitionedTransactionalTable<TKey,TRow,TLayout> table,Mutation<TKey>[] mutations,ResourceReservation memory):PreparedTransactionParticipant{
        internal readonly Mutation<TKey>[] Mutations=mutations;
        public override long MutationCount=>this.Mutations.Length;
        public override IEnumerable<WalEntry> Entries{
            get{
                foreach(var mutation in this.Mutations){
                    var kind=WalMutation.Upsert;byte[]? row=mutation.Row;if(mutation.Deleted){kind=WalMutation.Delete;row=null;}
                    var key=mutation.Key;yield return new(0,table.TableId,kind,table.CodecIdentity,KeyBytes.Of(in key).ToArray(),row);
                }
            }
        }
        public override void Dispose()=>memory.Dispose();
    }
}
