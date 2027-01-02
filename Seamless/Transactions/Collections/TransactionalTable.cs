using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Seamless.Collections.Persisted;
using Seamless.Collections.Iteration;
using Seamless.Execution;
namespace Seamless.Transactions.Collections;
/// <summary>型付き保存先の接続。codecによる値の所有権分離でmutableな参照の迂回更新を防ぐ。</summary>
public sealed class TransactionalTable<TKey,TRecord>:IContextualTransactionParticipant,ITransactionalTable<TKey,TRecord> where TKey:notnull{
    private readonly Func<TKey,(bool Found,TRecord Row)> read;
    private readonly Action<TKey,TRecord> write;
    private readonly Action<TKey> remove;
    private readonly Action<TKey,TRecord>? checkWrite;
    private readonly Func<TRecord,TKey> keyOf;
    /// <summary>保存先の行を順に読む。返すキーは、必ずそろっている。</summary>
    private readonly Func<IEnumerator<KeyValuePair<TKey,TRecord>>> openRows;
    private readonly ExecutionScope resources;
    private readonly long memoryLimit;
    private readonly bool detachedBaseRows;
    private readonly Func<long?>? knownRowCount;
    private readonly Func<(long Rows,ulong Residency)?>? joinWorkload;
    internal bool CanReturnDetachedBaseRows=>this.detachedBaseRows&&!this.resources.Codecs.HasCustomCodecs;
    public TransactionalTable(int partition,int tableId,string codecIdentity,ExecutionScope resources,long memoryLimit,
        Func<TKey,(bool Found,TRecord Row)> read,Action<TKey,TRecord> write,Action<TKey> remove,Func<TRecord,TKey> keyOf,Func<IEnumerable<KeyValuePair<TKey,TRecord>>> rows):
        this(partition,tableId,codecIdentity,resources,memoryLimit,read,write,remove,keyOf,()=>NormalizeKeys(resources,rows()).GetEnumerator(),null){
    }
    /// <summary>外から渡された行のキーをそろえる。そろえる物のない型では、元の並びをそのまま使う。</summary>
    private static IEnumerable<KeyValuePair<TKey,TRecord>> NormalizeKeys(ExecutionScope resources,IEnumerable<KeyValuePair<TKey,TRecord>> rows){
        if(global::Seamless.Collections.StoredValue<TKey>.HasSteps){
            return rows.Select(pair=>new KeyValuePair<TKey,TRecord>(Normalize(resources,pair.Key),pair.Value));
        }else{
            return rows;
        }
    }
    internal TransactionalTable(int partition,int tableId,string codecIdentity,ExecutionScope resources,long memoryLimit,
        Func<TKey,(bool Found,TRecord Row)> read,Action<TKey,TRecord> write,Action<TKey> remove,Func<TRecord,TKey> keyOf,
        Func<IEnumerator<KeyValuePair<TKey,TRecord>>> openRows,Action<TKey,TRecord>? checkWrite,bool detachedBaseRows=false,
        Func<long?>? knownRowCount=null,Func<(long Rows,ulong Residency)?>? joinWorkload=null){
        this.Partition=partition;this.TableId=tableId;this.CodecIdentity=codecIdentity;this.resources=resources;this.memoryLimit=memoryLimit;
        this.read=read;this.write=write;this.remove=remove;this.keyOf=global::Seamless.Collections.StoredValue<TKey>.Key(keyOf);this.openRows=openRows;this.checkWrite=checkWrite;
        global::Seamless.Collections.StoredValue<TKey>.ThrowIfRefused();
        global::Seamless.Collections.StoredValue<TRecord>.ThrowIfRefused();
        this.detachedBaseRows=detachedBaseRows;
        this.knownRowCount=knownRowCount;this.joinWorkload=joinWorkload;
    }
    public int Partition{get;}
    public int TableId{get;}
    public string CodecIdentity{get;}
    public TransactionCollection<TKey,TRecord> For(TransactionScope scope)=>new(this,scope,this.keyOf);
    public ITransactionChanges CreateChanges()=>new Changes(this);
    public ITransactionChanges CreateChanges(TransactionContext context)=>new Changes(this,context);
    public TransactionParticipantSnapshot GetCommittedSnapshot(){
        // 順序の異なる復元でも比較できる。キーを含む各行の hash を和・xor・件数で束ねる。
        using var rowHasher=global::System.Security.Cryptography.IncrementalHash.CreateHash(global::System.Security.Cryptography.HashAlgorithmName.SHA256);
        Span<byte> sum=stackalloc byte[32];sum.Clear();Span<byte> xor=stackalloc byte[32];xor.Clear();Span<byte> rowHash=stackalloc byte[32];Span<byte> lengths=stackalloc byte[8];long count=0;
        using(var rows=this.openRows()){
            while(rows.MoveNext()){
                var pair=rows.Current;
                this.resources.ThrowIfUnavailable();using var key=this.resources.Encode(pair.Key);using var row=this.resources.Encode(pair.Value);
                global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lengths,key.Memory.Length);global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lengths[4..],row.Memory.Length);
                rowHasher.AppendData(lengths);rowHasher.AppendData(key.Memory.Span);rowHasher.AppendData(row.Memory.Span);if(!rowHasher.TryGetHashAndReset(rowHash,out _)){throw new InvalidOperationException("Snapshot hash failed.");}
                var carry=0;for(var index=0;index<32;index++){xor[index]^=rowHash[index];var value=sum[index]+rowHash[index]+carry;sum[index]=unchecked((byte)value);carry=value>>8;}count=checked(count+1);
            }
        }
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(lengths,count);rowHasher.AppendData(lengths);rowHasher.AppendData(global::System.Text.Encoding.UTF8.GetBytes(this.CodecIdentity));rowHasher.AppendData(sum);rowHasher.AppendData(xor);
        return new(count,Convert.ToHexString(rowHasher.GetHashAndReset()));
    }
    public void Replay(WalEntry entry)=>this.ReplayTo(entry,this.write,this.remove);
    internal void ReplayTo(WalEntry entry,Action<TKey,TRecord> write,Action<TKey> remove){
        if(entry.Partition!=this.Partition||entry.TableId!=this.TableId||entry.Codec!=this.CodecIdentity){throw new InvalidDataException("Collection identity mismatch.");}
        var key=this.resources.Codecs.Get<TKey>().Decode(entry.Key);
        if(entry.Mutation==WalMutation.Delete){remove(key);return;}
        if(entry.Row is null){throw new InvalidDataException("Missing row.");}
        var row=this.resources.Codecs.Get<TRecord>().Decode(entry.Row);
        if(!this.resources.Codecs.GetEqualityComparer<TKey>().Equals(key,this.keyOf(row))){throw new InvalidDataException("WAL row/key mismatch.");}
        write(key,row);
    }
    /// <summary>競合の判定、変更集合、保存先に、同じ形のキーを渡す。RecordGraph の変換は、クラスを自分でそろえる。</summary>
    private static TKey Normalize(ExecutionScope resources,TKey key){
        if(resources.Codecs.UsesRecordGraphSerialization){
            return global::Seamless.Collections.StoredValue<TKey>.NormalizeStruct(key);
        }else{
            return global::Seamless.Collections.StoredValue<TKey>.Normalize(key);
        }
    }
    private TKey Normalize(TKey key)=>Normalize(this.resources,key);
    private TRecord Snapshot(TRecord value){using var bytes=this.resources.Encode(value);return this.resources.Codecs.Get<TRecord>().Decode(bytes.Memory.Span);}
    internal sealed class Changes:ITableChanges<TKey,TRecord>{
        private readonly TransactionalTable<TKey,TRecord> table;
        private readonly TransactionContext? context;
        private readonly TransactionChangeSet<TKey,TRecord> stored;
        private bool disposed;
        private TransactionChangeSet<TKey,TRecord> changes{get{ObjectDisposedException.ThrowIf(this.disposed,this);return this.stored;}}
        // 取引の読取権がある間だけ、直前に復元した値を1件保持する。比較に利用者の Equals を呼ばない。
        private sealed class LastRead{
            private TKey key=default!;
            internal TRecord Row=default!;
            private bool valid;
            private static ReadOnlySpan<byte> Bytes(ref TKey value)=>
                global::System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref global::System.Runtime.CompilerServices.Unsafe.As<TKey,byte>(ref value),global::System.Runtime.CompilerServices.Unsafe.SizeOf<TKey>());
            internal bool Matches(ref TKey value)=>this.valid&&Bytes(ref this.key).SequenceEqual(Bytes(ref value));
            internal void Save(TKey value,TRecord row){
                this.key=value;
                this.Row=row;
                this.valid=true;
            }
        }
        private LastRead? lastRead;
        private static readonly bool SmallValues=!global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()
            &&!global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()
            &&global::System.Runtime.CompilerServices.Unsafe.SizeOf<TKey>()<=32&&global::System.Runtime.CompilerServices.Unsafe.SizeOf<TRecord>()<=128;
        private readonly ResourceReservation walMemory;
        public Changes(TransactionalTable<TKey,TRecord> table,TransactionContext? context=null):this(table,context,new(table.resources,table.memoryLimit)){}
        private Changes(TransactionalTable<TKey,TRecord> table,TransactionContext? context,TransactionChangeSet<TKey,TRecord> stored){this.table=table;this.context=context;this.stored=stored;this.walMemory=table.resources.Budget.ReserveMemory(0);}
        public IDisposable CreateUndoPoint(){this.context?.ThrowIfUnavailable();return this.changes.CreateUndoPoint();}
        public ITransactionChanges Rewind(IDisposable point){
            this.context?.ThrowIfUnavailable();
            this.changes.RollbackToUndoPoint((TransactionChangeSet<TKey,TRecord>.UndoPoint)point);
            var restored=new Changes(this.table,this.context,this.stored);
            this.disposed=true;
            this.walMemory.Dispose();
            return restored;
        }
        public bool HasPendingWrites=>!this.changes.IsEmpty;
        internal long? TryGetKnownRowCount()=>this.context is{IsReadOnly:true,Domain:null}&&this.changes.IsEmpty
            ?this.table.knownRowCount?.Invoke():null;
        internal (long Rows,ulong Residency)? 結合の入力条件を取得する()=>this.context is{IsReadOnly:true,Domain:null}&&this.changes.IsEmpty
            ?this.table.joinWorkload?.Invoke():null;
        public (bool Found,TRecord Row) Read(TKey key)=>this.ReadNormalized(this.table.Normalize(key));
        /// <summary>もうそろえてあるキーで読む。</summary>
        private (bool Found,TRecord Row) ReadNormalized(TKey key){
            this.context?.ThrowIfUnavailable();
            if(this.changes.TryGetNormalized(key,out var change)){
                if(change.Deleted){return(false,default!);}return(true,this.table.Snapshot(change.Record));
            }
            if(SmallValues&&this.table.joinWorkload is not null&&this.context is{HoldsStableRead:true,Domain:null}&&this.changes.IsEmpty&&this.table.CanReturnDetachedBaseRows){
                var last=this.lastRead??=new();
                if(last.Matches(ref key)){return(true,last.Row);}
                var found=this.table.read(key);
                if(found.Found){last.Save(key,found.Row);}
                return found;
            }
            var current=this.table.read(key);
            // Canonical 基表の読み取りは、点照合でも呼び出し元が所有する行を復号する。
            if(!current.Found||this.context is{IsReadOnly:true,Domain:null}&&this.table.CanReturnDetachedBaseRows){
                return current;
            }
            return(true,this.table.Snapshot(current.Row));
        }
        public void VisitFinalChanges(Action<TKey,(bool Found,TRecord Row),(bool Found,TRecord Row)> visit){
            foreach(var pair in this.changes.Enumerate()){
                this.context?.ThrowIfUnavailable();
                visit(pair.Key,this.table.read(pair.Key),(!pair.Value.Deleted,pair.Value.Record));
            }
        }
        public void Set(TKey key,TRecord row){
            this.context?.EnsureWritable();
            this.context?.CheckTableAccess(this.table,true);
            key=this.table.Normalize(key);
            row=global::Seamless.Collections.StoredValue<TRecord>.NormalizeStruct(row);
            if(!this.table.resources.Codecs.GetEqualityComparer<TKey>().Equals(key,this.table.keyOf(row))){throw new ArgumentException("Record key does not match the indexer key.",nameof(row));}
            this.table.checkWrite?.Invoke(key,row);
            this.changes.Set(key,new(false,this.table.Snapshot(row)));
        }
        public bool Add(TRecord row){this.context?.EnsureWritable();this.context?.CheckTableAccess(this.table,true);var key=this.table.keyOf(row);if(this.Read(key).Found){return false;}this.Set(key,row);return true;}
        public bool Remove(TKey key){this.context?.EnsureWritable();this.context?.CheckTableAccess(this.table,true);key=this.table.Normalize(key);if(!this.Read(key).Found){return false;}this.changes.Set(key,new(true,default!));return true;}
        public IEnumerable<TRecord> Rows(QueryScanInput? input=null){
            this.context?.ThrowIfUnavailable();
            if(this.context is{IsReadOnly:true,Domain:null} context){
                // Canonical基表の列挙は各行を独立した値として復号する。共有値や個別に登録したcodecには従来の複製を使う。
                var detached=this.table.CanReturnDetachedBaseRows;
                using var rows=this.table.openRows();
                while(rows.MoveNext()){
                    var pair=rows.Current;
                    context.ThrowIfUnavailable();
                    yield return detached?pair.Value:this.table.Snapshot(pair.Value);
                }
                yield break;
            }
            using(var rows=this.table.openRows()){
                while(rows.MoveNext()){
                    var current=this.ReadNormalized(rows.Current.Key);if(current.Found){yield return current.Row;}
                }
            }
            foreach(var pair in this.changes.Enumerate()){
                if(!pair.Value.Deleted&&!this.table.read(pair.Key).Found){yield return this.table.Snapshot(pair.Value.Record);}
            }
        }
        public void Iterate<TStrategy>(ref TStrategy strategy,QueryScanInput? input=null) where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,TRecord>{
            foreach(var row in this.Rows()){this.context?.ThrowIfUnavailable();if(!TStrategy.Invoke(ref strategy,row)){return;}this.context?.ThrowIfUnavailable();}
        }
        public void IterateParallel<TStrategy>(ref TStrategy strategy,QueryScanInput? input=null)
            where TStrategy:struct,global::Seamless.Collections.Iteration.IParallelStrategy<TStrategy,TRecord>{this.Iterate(ref strategy,input);}
        public QueryResultBuffer<TResult> CreateResultBuffer<TResult>(){
            Action? validate=null;if(this.context is not null){validate=this.context.ThrowIfUnavailable;}return new(this.table.resources,validate);
        }
        public ExecutionScope CreateQueryScope(){Action? validate=null;if(this.context is not null){validate=this.context.ThrowIfUnavailable;}return this.table.resources.CreateChild(validate);}
        public QueryDictionaryBuffer<TResultKey,TResultValue> CreateDictionaryBuffer<TResultKey,TResultValue>(IEqualityComparer<TResultKey>? comparer) where TResultKey:notnull{
            Action? validate=null;if(this.context is not null){validate=this.context.ThrowIfUnavailable;}return new(this.table.resources,comparer,validate);
        }
        public IReadOnlyList<WalEntry> Encode()=>this.EncodeBounded(int.MaxValue);
        public IEnumerable<WalEntry> EnumerateEncoded(){
            try{
                foreach(var pair in this.changes.Enumerate()){
                    using var key=this.table.resources.Encode(pair.Key);byte[]? row=null;
                    if(!pair.Value.Deleted){using var encoded=this.table.resources.Encode(pair.Value.Record);this.walMemory.Resize(checked(key.Memory.Length+encoded.Memory.Length+128L));row=encoded.Memory.ToArray();}
                    else{this.walMemory.Resize(checked(key.Memory.Length+128L));}
                    yield return new(this.table.Partition,this.table.TableId,pair.Value.Deleted?WalMutation.Delete:WalMutation.Upsert,this.table.CodecIdentity,key.Memory.ToArray(),row);
                }
            }finally{this.walMemory.Resize(0);}
        }
        public IReadOnlyList<WalEntry> EncodeBounded(int maximumBytes){
            var entries=new List<WalEntry>();long bytes=0;this.walMemory.Resize(0);
            foreach(var pair in this.changes.Enumerate()){
                using var key=this.table.resources.Encode(pair.Key);byte[]? row=null;
                void Reserve(int rowBytes){
                    bytes=checked(bytes+WalFormat.EntryPayloadBytes(this.table.CodecIdentity,key.Memory.Length,rowBytes));
                    if(bytes>maximumBytes){throw new InvalidDataException("Transaction exceeds the WAL frame bound.");}
                    this.walMemory.Resize(checked(this.walMemory.Bytes+key.Memory.Length+rowBytes+128L));
                }
                if(!pair.Value.Deleted){using var encoded=this.table.resources.Encode(pair.Value.Record);Reserve(encoded.Memory.Length);row=encoded.Memory.ToArray();}else{Reserve(0);}
                var mutation=WalMutation.Upsert;if(pair.Value.Deleted){mutation=WalMutation.Delete;}
                entries.Add(new(this.table.Partition,this.table.TableId,mutation,this.table.CodecIdentity,key.Memory.ToArray(),row));
            }
            return entries;
        }
        public void Apply(){this.context?.EnsureWritable();foreach(var pair in this.changes.Enumerate()){if(pair.Value.Deleted){this.table.remove(pair.Key);}else{this.table.write(pair.Key,pair.Value.Record);}}}
        public void Dispose(){
            if(this.disposed){return;}
            this.disposed=true;
            try{this.stored.Dispose();}finally{this.walMemory.Dispose();}
        }
    }
}
/// <summary>取引の中の表。関係代入(<c>tx.dbo.T = …</c>)では、この取引の私有の変更として差分を書く。</summary>
public sealed class TransactionCollection<TKey,TRecord>:global::Seamless.Database.Table<TKey,TRecord> where TKey:notnull{
    private readonly ITransactionalTable<TKey,TRecord> table;
    private readonly TransactionScope scope;
    private readonly Func<TRecord,TKey> keyOf;
    private Action<TRecord>? check;
    private Action<IReadOnlyList<TRecord>>? afterInsert;
    private Action<int>? insteadOfDelete;
    private Action<IReadOnlyList<TRecord>,IReadOnlyList<TRecord>,StatementType>? afterWrite;
    internal Action? CheckTruncate{get;set;}
    internal TransactionCollection(ITransactionalTable<TKey,TRecord> table,TransactionScope scope,Func<TRecord,TKey> keyOf){this.table=table;this.scope=scope;this.keyOf=keyOf;}
    /// <summary>書く行をそろえる。検査、副索引、トリガーにも、保存するのと同じ値を渡す。</summary>
    private static TRecord Normalize(TRecord row)=>global::Seamless.Collections.StoredValue<TRecord>.NormalizeStruct(row);
    internal TransactionCollection<TKey,TRecord> WithRules(Action<TRecord>? check,Action<IReadOnlyList<TRecord>>? afterInsert,Action<int>? insteadOfDelete=null,
        Action<IReadOnlyList<TRecord>,IReadOnlyList<TRecord>,StatementType>? afterWrite=null){
        this.check=check;
        this.afterInsert=afterInsert;
        this.insteadOfDelete=insteadOfDelete;
        this.afterWrite=afterWrite;
        return this;
    }
    private T Use<T>(Func<ITableChanges<TKey,TRecord>,T> action)=>this.scope.Use<T,ITableChanges<TKey,TRecord>>(this.table,action);
    internal void VisitFinalChanges(Action<TKey,(bool Found,TRecord Row),(bool Found,TRecord Row)> visit){
        if(this.scope.HasChangeSet(this.table)){this.Use(changes=>{changes.VisitFinalChanges(visit);return true;});}
    }
    internal object? FullTextSource{get;set;}
    internal TransactionScope Scope=>this.scope;
    internal JoinStorageTableId JoinStorageTableId=>new(this.table.Partition,this.table.TableId);
    public TransactionRows<TKey,TRecord> Rows=>new(this);
    // The migration owns one transaction operation until all independent table readers have ended.
    internal IEnumerable<TRecord> BindMigrationRows()=>this.Use(static changes=>changes.Rows());
    internal bool MatchesReadOnlyJoinIndex(Func<TRecord,TKey> expectedKey)=>
        this.scope.IsReadOnly&&this.table is VersionedTransactionalTable<TKey,TRecord> versioned&&versioned.MatchesJoinKey(expectedKey);
    internal long? TryGetKnownRowCount()=>this.scope.Use<long?,ITableChanges<TKey,TRecord>>(this.table,
        static changes=>changes is TransactionalTable<TKey,TRecord>.Changes shared?shared.TryGetKnownRowCount():null);
    internal bool? TryGetKnownRowPresence()=>this.TryGetKnownRowCount() is{} count?count!=0:null;
    internal (long Rows,ulong Residency)? 結合の入力条件を取得する()=>this.scope.Use<(long Rows,ulong Residency)?,ITableChanges<TKey,TRecord>>(this.table,
        static changes=>changes is TransactionalTable<TKey,TRecord>.Changes shared?shared.結合の入力条件を取得する():null);
    internal bool SupportsCanonicalPrimaryKeyLookup=>this.scope.IsReadOnly&&
        this.table is TransactionalTable<TKey,TRecord>{CanReturnDetachedBaseRows:true}
            or VersionedTransactionalTable<TKey,TRecord>{UsesCanonicalKeyEncoding:true};
    internal void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,TRecord>{
        this.scope.Use<ITableChanges<TKey,TRecord>,TStrategy>(this.table,ref strategy,static(ITableChanges<TKey,TRecord> changes,ref TStrategy state)=>changes.Iterate(ref state));
    }
    internal void Iterate<TStrategy>(ref TStrategy strategy,QueryScanInput input) where TStrategy:struct,IStrategy<TStrategy,TRecord>{
        var scan=(Strategy:strategy,Input:input);
        try{
            this.scope.Use<ITableChanges<TKey,TRecord>,(TStrategy Strategy,QueryScanInput Input)>(this.table,ref scan,
                static(ITableChanges<TKey,TRecord> changes,ref (TStrategy Strategy,QueryScanInput Input) state)=>changes.Iterate(ref state.Strategy,state.Input));
        }finally{strategy=scan.Strategy;}
    }
    internal void IterateParallel<TStrategy>(ref TStrategy strategy) where TStrategy:struct,global::Seamless.Collections.Iteration.IParallelStrategy<TStrategy,TRecord>{
        this.scope.Use<ITableChanges<TKey,TRecord>,TStrategy>(this.table,ref strategy,static(ITableChanges<TKey,TRecord> changes,ref TStrategy state)=>changes.IterateParallel(ref state));
    }
    internal void IterateParallel<TStrategy>(ref TStrategy strategy,QueryScanInput input) where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>{
        var scan=(Strategy:strategy,Input:input);
        try{
            this.scope.Use<ITableChanges<TKey,TRecord>,(TStrategy Strategy,QueryScanInput Input)>(this.table,ref scan,
                static(ITableChanges<TKey,TRecord> changes,ref (TStrategy Strategy,QueryScanInput Input) state)=>changes.IterateParallel(ref state.Strategy,state.Input));
        }finally{strategy=scan.Strategy;}
    }
    internal long GetLongCount(QueryScanInput? input=null){
        if(this.table is VersionedTransactionalTable<TKey,TRecord> versioned){return versioned.GetLongCount(this.scope,input);}
        var count=new TableCountStrategy<TRecord>();
        this.IterateParallel(ref count);
        return count.Value;
    }
    internal QueryResultBuffer<TResult> CreateResultBuffer<TResult>()=>this.Use(static changes=>changes.CreateResultBuffer<TResult>());
    internal ExecutionScope CreateQueryScope()=>this.Use(static changes=>changes.CreateQueryScope());
    internal TResult ExecuteQuery<TResult>(Func<TResult> query){
        ArgumentNullException.ThrowIfNull(query);var state=new QueryCall<TResult>(query);
        this.scope.Use<ITableChanges<TKey,TRecord>,QueryCall<TResult>>(this.table,ref state,static(ITableChanges<TKey,TRecord> changes,ref QueryCall<TResult> call)=>{call.Result=call.Query();});return state.Result;
    }
    private struct QueryCall<TResult>(Func<TResult> query){internal readonly Func<TResult> Query=query;internal TResult Result=default!;}
    internal QueryDictionaryBuffer<TResultKey,TResultValue> CreateDictionaryBuffer<TResultKey,TResultValue>(IEqualityComparer<TResultKey>? comparer) where TResultKey:notnull{
        return this.Use(changes=>changes.CreateDictionaryBuffer<TResultKey,TResultValue>(comparer));
    }
    public override TRecord this[TKey key]{
        get=>this.Use(changes=>{var result=changes.Read(key);if(!result.Found){throw new KeyNotFoundException();}return result.Row;});
        set=>_=this.Update(key,_=>value);
    }
    internal override void SetStorageRow(TKey key,TRecord row)=>this.Use(changes=>{
        row=Normalize(row);
        this.check?.Invoke(row);
        changes.Set(key,row);
        return true;
    });
    public override bool TryGetValue(TKey key,[global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TRecord row){
        var result=this.scope.Use(this.table,key,static(ITableChanges<TKey,TRecord> changes,TKey value)=>changes.Read(value));
        row=result.Row;
        return result.Found;
    }
    public override bool ContainsKey(TKey key)=>this.Use(changes=>changes.Read(key).Found);
    // [集合] 同じキーの行が取引から見えていて、行全体が等しいときだけ含む。キーだけの一致では含まない。
    public override bool Contains(TRecord row)=>this.TryGetValue(this.keyOf(row),out var current)&&EqualityComparer<TRecord>.Default.Equals(current,row);
    // [件数] snapshotと私有変更を反映した行数。走査で数える(O(n))。
    internal long CountRows(){var count=0L;foreach(var _ in this){count++;}return count;}
    // [件数] 基底の Table の件数(2026-11-17 利用者決定)。取引から見える行を走査で数える(O(n))。
    public override long LongCount=>this.CountRows();
    internal override bool Add(TRecord row){
        if(this.afterInsert is not null||this.afterWrite is not null){return this.AddRange([row])!=0;}
        return this.InsertRow(row);
    }
    private bool InsertRow(TRecord row)=>this.Use(changes=>{
        row=Normalize(row);
        this.check?.Invoke(row);
        return changes.Add(row);
    });
    internal override int AddRange(IEnumerable<TRecord> rows)=>this.InsertRange(rows,null);
    public override long InsertRange(IEnumerable<TRecord> rows)=>this.InsertRangeCore(rows,null,true,true);
    internal int InsertRange(IEnumerable<TRecord> rows,Action<TRecord>? onInserted,bool notifyAfterWrite=true)=>
        checked((int)this.InsertRangeCore(rows,onInserted,notifyAfterWrite,false));

    internal long InsertRangeCore(IEnumerable<TRecord> rows,Action<TRecord>? onInserted,bool notifyAfterWrite,bool rejectDuplicate,bool notifyAfterInsert=true){
        ArgumentNullException.ThrowIfNull(rows);
        var savepoint=Guid.NewGuid().ToString("N");
        this.scope.CreateSavepoint(savepoint,allowOwnedOperation:true);
        try{
            using var resources=notifyAfterInsert&&this.afterInsert is not null||notifyAfterWrite&&this.afterWrite is not null?this.CreateQueryScope():null;
            using var inserted=resources is null?null:new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
            var count=0L;
            foreach(var input in rows){
                var row=Normalize(input);
                if(!this.InsertRow(row)){
                    if(rejectDuplicate){
                        var key=this.keyOf(row);
                        throw new global::Seamless.Database.PrimaryKeyViolationException(key,$"An item with key '{key}' already exists.");
                    }
                    continue;
                }
                count=checked(count+1);
                if(!rejectDuplicate&&count>int.MaxValue){throw new OverflowException();}
                inserted?.Append(row);
                onInserted?.Invoke(row);
            }
            if(inserted is not null&&(rejectDuplicate||count>0)){
                inserted.Seal();
                if(notifyAfterInsert){this.afterInsert?.Invoke(inserted);}
                if(notifyAfterWrite){this.afterWrite?.Invoke(inserted,[],StatementType.Insert);}
            }
            return count;
        }catch{
            if(!this.scope.IsRollbackOnly){this.scope.RollbackToSavepoint(savepoint,allowOwnedOperation:true);}
            throw;
        }finally{
            this.scope.ReleaseSavepoint(savepoint,allowOwnedOperation:true);
        }
    }
    public override bool Replace(TKey previousKey,TRecord row){
        row=Normalize(row);
        if(this.check is null&&this.afterInsert is null&&this.insteadOfDelete is null&&this.afterWrite is null){return base.Replace(previousKey,row);}
        if(this.afterWrite is null){return this.Use(changes=>this.ReplaceRow(changes,previousKey,row,out _));}
        return this.WriteAndNotify(changes=>{
            if(!this.ReplaceRow(changes,previousKey,row,out var previous)){return (false,[],[]);}
            return (true,[row],[previous]);
        },StatementType.Update);
    }
    internal bool ReplaceWithCallback(TKey previousKey,TRecord row,Action<TRecord,TRecord> onUpdated)=>
        this.WriteAndNotify(changes=>{
            row=Normalize(row);
            if(!this.ReplaceRow(changes,previousKey,row,out var previous)){return (false,[],[]);}
            return (true,[row],[previous]);
        },StatementType.Update,change=>onUpdated(change.Deleted[0],change.Inserted[0]));
    private bool ReplaceRow(ITableChanges<TKey,TRecord> changes,TKey previousKey,TRecord row,out TRecord previous){
        row=Normalize(row);
        var before=changes.Read(previousKey);
        previous=before.Row;
        if(!before.Found){return false;}
        var key=this.keyOf(row);
        var changesKey=!this.AreSameKey(previousKey,key);
        if(changesKey&&changes.Read(key).Found){return false;}
        this.check?.Invoke(row);
        changes.Set(key,row);
        if(changesKey){changes.Remove(previousKey);}
        return true;
    }
    internal void ReplaceMany(IEnumerable<(TKey Key,TRecord Row)> rows){
        this.Use(changes=>{
            foreach(var (key,row) in rows){
                if(!this.ReplaceRow(changes,key,row,out _)){throw new InvalidOperationException("A trigger update could not replace its selected row.");}
            }
            return true;
        });
    }
    internal override bool Remove(TKey key){
        if(this.insteadOfDelete is null){
            if(this.afterWrite is null){return this.Use(changes=>changes.Remove(key));}
            return this.WriteAndNotify(changes=>{
                var before=changes.Read(key);
                if(!before.Found||!changes.Remove(key)){return (false,[],[]);}
                return (true,[],[before.Row]);
            },StatementType.Delete);
        }
        if(this.scope.IsReadOnly){throw new InvalidOperationException("The transaction is read-only.");}
        this.scope.CheckTableAccess(this.table,true);
        this.insteadOfDelete(this.ContainsKey(key)?1:0);
        return false;
    }
    public override long DeleteRange([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TKey> keys){
        ArgumentNullException.ThrowIfNull(keys);
        return this.DeleteRows(keys,null);
    }

    public override long DeleteAll()=>this.DeleteRows(null,null);

    public override void Truncate(){
        var check=this.CheckTruncate??throw new InvalidOperationException("Truncate requires a declared table.");
        this.TruncateRows(check);
    }

    internal void TruncateRows(Action prepare,Action<TRecord>? onRemoved=null)=>this.RunRowStatement(()=>{
        prepare();
        using var resources=this.CreateQueryScope();
        using var keys=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TKey>(resources);
        foreach(var row in this){keys.Append(this.keyOf(row));}
        keys.Seal();
        if(onRemoved is not null){
            foreach(var key in keys){
                var before=this.Use(changes=>{var row=changes.Read(key);return changes.Remove(key)?row:default;});
                if(before.Found){onRemoved(before.Row);}
            }
            return true;
        }
        return this.Use(changes=>{
            foreach(var key in keys){_=changes.Remove(key);}
            return true;
        });
    });

    internal long DeleteRows(IEnumerable<TKey>? keys,Action<TRecord>? onRemoved,Action<TRecord>? updateIndex=null){
        using var resources=this.CreateQueryScope();
        using var selected=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TKey>(resources);
        using var deleted=this.afterWrite is null&&onRemoved is null&&updateIndex is null?null:new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
        return this.RunStatement(StatementType.Delete,()=>{
            // 自分の表を読むキー列挙も、行を書き換える前に終える。
            foreach(var key in keys??this.Select(this.keyOf)){selected.Append(global::Seamless.Collections.StoredValue<TKey>.NormalizeStruct(key));}
            selected.Seal();
            if(this.insteadOfDelete is{} reject){
                // 通知と取引取消は、表の読み取りで取得した取引アクセスを解放してから行う。
                var affected=this.Use(changes=>{
                    using var seen=new global::Seamless.Database.BufferedKeys<TKey>(resources,resources.Codecs.GetEqualityComparer<TKey>());
                    var count=0;
                    foreach(var key in selected){
                        if(seen.Contains(key)||!changes.Read(key).Found){continue;}
                        seen.Add(key);
                        count=checked(count+1);
                    }
                    return count;
                });
                reject(affected);
                return (0,[],[]);
            }
            var count=this.Use(changes=>{
                var removed=0L;
                foreach(var key in selected){
                    var old=changes.Read(key);
                    if(!old.Found){continue;}
                    if(changes.Remove(key)){
                        removed=checked(removed+1);
                        deleted?.Append(old.Row);
                    }
                }
                return removed;
            });
            deleted?.Seal();
            if(updateIndex is not null){
                foreach(var row in deleted!){updateIndex(row);}
            }
            if(onRemoved is not null){
                foreach(var row in deleted!){onRemoved(row);}
            }
            return (count,[],deleted is null?[]:deleted);
        });
    }

    public override long UpdateRange([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TKey> keys,Func<TRecord,TRecord> updater)=>this.UpdateRangeCore(keys,updater,null);

    internal long UpdateRangeCore(IEnumerable<TKey> keys,Func<TRecord,TRecord> updater,Action<TRecord,bool>? onChanged,
        Action<TRecord,TRecord>? onUpdated=null,bool notifyAfterWrite=true,
        Action<IReadOnlyList<TRecord>,IReadOnlyList<TRecord>>? afterBatch=null){
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(updater);
        using var resources=this.CreateQueryScope();
        using var original=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
        using var updated=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
        var comparer=resources.Codecs.GetEqualityComparer<TKey>();
        return this.RunStatement(StatementType.Update,()=>{
            this.PlanUpdates(resources,keys,updater,comparer,this.check,original,updated);
            this.Use(changes=>{
                foreach(var key in this.ReplacedKeys(original,updated,comparer)){changes.Remove(key);}
                foreach(var row in updated){changes.Set(this.keyOf(row),row);}
                return true;
            });
            if(onChanged is not null){
                foreach(var row in original){onChanged(row,false);}
                foreach(var row in updated){onChanged(row,true);}
            }
            afterBatch?.Invoke(original,updated);
            if(onUpdated is not null){
                using var previous=original.GetEnumerator();
                foreach(var row in updated){
                    if(!previous.MoveNext()){throw new InvalidOperationException("The update plan lost an original row.");}
                    onUpdated(previous.Current,row);
                }
            }
            return this.afterWrite is null||!notifyAfterWrite
                ?(updated.LongCount,[],[])
                :(updated.LongCount,updated,original);
        },notifyAfterWrite);
    }

    internal void ApplyMergeRange(ScopedBufferedSequence<(TKey OldKey,TKey NewKey,TRecord NewRecord)> updates,ScopedBufferedSequence<(TKey NewKey,TRecord NewRecord)> inserts,
        Func<TRecord,TRecord,TRecord>? prepareUpdate=null,Func<TRecord,TRecord>? prepareInsert=null,Action<IReadOnlyList<TRecord>,IReadOnlyList<TRecord>>? onUpdated=null,Action<TRecord>? onInserted=null,Action<TRecord,bool>? updateIndex=null){
        _=this.RunRowStatement(()=>{
            var notifyUpdate=updates.LongCount>0&&this.afterWrite is not null;
            var notifyInsert=inserts.LongCount>0&&(this.afterInsert is not null||this.afterWrite is not null);
            using var resources=notifyUpdate||notifyInsert||prepareUpdate is not null||prepareInsert is not null||onUpdated is not null||onInserted is not null||updateIndex is not null?this.CreateQueryScope():null;
            using var deleted=notifyUpdate||onUpdated is not null||updateIndex is not null?new ScopedBufferedSequence<TRecord>(resources!):null;
            using var updated=notifyUpdate||prepareUpdate is not null||onUpdated is not null||updateIndex is not null?new ScopedBufferedSequence<TRecord>(resources!):null;
            using var added=notifyInsert||prepareInsert is not null||onInserted is not null||updateIndex is not null?new ScopedBufferedSequence<TRecord>(resources!):null;
            this.Use(changes=>{
                foreach(var update in updates){
                    var old=changes.Read(update.OldKey);
                    if(!old.Found){throw new InvalidOperationException("A merge source row no longer exists.");}
                    var row=Normalize(prepareUpdate is null?update.NewRecord:prepareUpdate(old.Row,update.NewRecord));
                    this.check?.Invoke(row);
                    deleted?.Append(old.Row);
                    updated?.Append(row);
                }
                foreach(var insert in inserts){
                    var row=Normalize(prepareInsert is null?insert.NewRecord:prepareInsert(insert.NewRecord));
                    this.check?.Invoke(row);
                    added?.Append(row);
                }
                deleted?.Seal();
                updated?.Seal();
                added?.Seal();
                foreach(var update in updates){changes.Remove(update.OldKey);}
                if(updated is not null){
                    foreach(var row in updated){Add(row);}
                }else{
                    foreach(var update in updates){Add(update.NewRecord);}
                }
                if(added is not null){
                    foreach(var row in added){Add(row);}
                }else{
                    foreach(var insert in inserts){Add(insert.NewRecord);}
                }
                return true;

                void Add(TRecord row){
                    if(!changes.Add(row)){
                        var key=this.keyOf(row);
                        throw new global::Seamless.Database.PrimaryKeyViolationException(key,$"An item with key '{key}' already exists.");
                    }
                }
            });
            updates.Dispose();
            inserts.Dispose();
            if(updateIndex is not null){
                foreach(var row in deleted!){updateIndex(row,false);}
                foreach(var row in updated!){updateIndex(row,true);}
                foreach(var row in added!){updateIndex(row,true);}
            }
            onUpdated?.Invoke(deleted!,updated!);
            if(onInserted is not null){foreach(var row in added!){onInserted(row);}}
            if(notifyUpdate){this.afterWrite!(updated!,deleted!,StatementType.Update);}
            updated?.Dispose();
            deleted?.Dispose();
            if(notifyInsert){
                this.afterInsert?.Invoke(added!);
                this.afterWrite?.Invoke(added!,[],StatementType.Insert);
            }
            return true;
        });
    }

    internal void NotifyMergedRows(ScopedBufferedSequence<TRecord> updated,ScopedBufferedSequence<TRecord> previous,IReadOnlyList<TRecord> inserted){
        if(updated.Count>0){this.afterWrite?.Invoke(updated,previous,StatementType.Update);}
        updated.Dispose();
        previous.Dispose();
        if(inserted.Count>0){
            this.afterInsert?.Invoke(inserted);
            this.afterWrite?.Invoke(inserted,[],StatementType.Insert);
        }
    }

    private long RunStatement(StatementType operation,Func<(long Count,IReadOnlyList<TRecord> Inserted,IReadOnlyList<TRecord> Deleted)> write,
        bool notifyAfterWrite=true)=>this.RunRowStatement(()=>{
        var result=write();
        if(notifyAfterWrite){this.afterWrite?.Invoke(result.Inserted,result.Deleted,operation);}
        return result.Count;
    });

    internal TResult RunRowStatement<TResult>(Func<TResult> write){
        if(this.scope.IsReadOnly){throw new InvalidOperationException("The transaction is read-only.");}
        this.scope.CheckTableAccess(this.table,true);
        var savepoint=Guid.NewGuid().ToString("N");
        this.scope.CreateSavepoint(savepoint,allowOwnedOperation:true);
        try{return write();}
        catch{
            if(!this.scope.IsRollbackOnly){this.scope.RollbackToSavepoint(savepoint,allowOwnedOperation:true);}
            throw;
        }finally{this.scope.ReleaseSavepoint(savepoint,allowOwnedOperation:true);}
    }

    private bool WriteAndNotify(Func<ITableChanges<TKey,TRecord>,(bool Changed,TRecord[] Inserted,TRecord[] Deleted)> write,StatementType operation,
        Action<(bool Changed,TRecord[] Inserted,TRecord[] Deleted)>? beforeTrigger=null){
        var savepoint=Guid.NewGuid().ToString("N");
        this.scope.CreateSavepoint(savepoint,allowOwnedOperation:true);
        try{
            var change=this.Use(write);
            if(change.Changed){
                beforeTrigger?.Invoke(change);
                this.afterWrite?.Invoke(change.Inserted,change.Deleted,operation);
            }
            return change.Changed;
        }catch{
            if(!this.scope.IsRollbackOnly){this.scope.RollbackToSavepoint(savepoint,allowOwnedOperation:true);}
            throw;
        }finally{this.scope.ReleaseSavepoint(savepoint,allowOwnedOperation:true);}
    }
    public override IEnumerator<TRecord> GetEnumerator()=>this.Enumerate(null).GetEnumerator();
    internal IEnumerable<TRecord> Enumerate(QueryScanInput? input){
        using var iterator=this.scope.Use(this.table,input,
            static(ITableChanges<TKey,TRecord> changes,QueryScanInput? scan)=>changes.Rows(scan).GetEnumerator());
        while(this.scope.MoveNextRow<ITableChanges<TKey,TRecord>,TRecord>(this.table,iterator)){yield return iterator.Current;}
    }
    protected internal override TKey KeyOf(TRecord row)=>this.keyOf(row);
    // [関係代入] 取引の表は読むたびに新しい包みを返すので、同じ保存先・同じ取引なら同じ表とみなす。
    protected internal override bool RefersToSameTable(global::Seamless.Database.Table<TKey,TRecord> other)=>other is TransactionCollection<TKey,TRecord> collection&&ReferenceEquals(collection.table,this.table)&&ReferenceEquals(collection.scope,this.scope);
}
