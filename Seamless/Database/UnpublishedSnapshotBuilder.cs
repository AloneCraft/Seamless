using Seamless.Collections.Tsavorite;
using Tsavorite.core;
using Seamless.Execution;
using Seamless.Transactions.Collections;
namespace Seamless.Database;

public abstract partial class DatabaseContainer{
    private UnpublishedSnapshotBuilder? unpublishedSnapshot;

    /// <summary>まだ公開・利用していない新規 canonical 領域を、全件 staging せず構築する。</summary>
    public UnpublishedSnapshotBuilder BeginUnpublishedSnapshot()=>this.BeginUnpublishedSnapshot(requiresCanonical:true);
    /// <param name="requiresCanonical">CanonicalV1 の DB だけに限るか。行の書き方を決めるのは表なので、移行では管理情報（既定の書き方）にも使う。</param>
    internal UnpublishedSnapshotBuilder BeginUnpublishedSnapshot(bool requiresCanonical){
        lock(this.gate){
            this.EnsureAvailable();
            if(this.Options.GatewayVersionedBinding is not null){throw new InvalidOperationException("Finish the private candidate snapshot before attaching it to the Gateway domain.");}
            if(requiresCanonical&&this.Options.RecordSerialization!=DatabaseRecordSerialization.CanonicalV1){throw new InvalidOperationException("Unpublished snapshots require the canonical SharedV2 profile.");}
            this.EnsureTransactionSchema();this.EnsureSharedStorage();
            if(this.sharedReady||this.sharedStore!.CurrentCheckpoint is not null||this.sharedJournal is not null&&this.sharedJournal.Device.RecoveredLsn!=0||this.preparedSharedJournal is not null&&this.preparedSharedJournal.DurableLsn!=0){throw new InvalidOperationException("Only a fresh unpublished database can be bulk loaded.");}
            var builder=new UnpublishedSnapshotBuilder(this);this.unpublishedSnapshot=builder;return builder;
        }
    }

    public sealed class UnpublishedSnapshotBuilder:IDisposable{
        private readonly DatabaseContainer owner;
        private bool completed;
        private bool disposed;
        private volatile bool failed;
        private long rowCount;
        private readonly global::System.Collections.Concurrent.ConcurrentDictionary<string,SnapshotHandle> snapshots=new(StringComparer.Ordinal);
        private readonly global::System.Collections.Generic.HashSet<string> migrationWriters=new(StringComparer.Ordinal);
        internal UnpublishedSnapshotBuilder(DatabaseContainer owner){this.owner=owner;}
        public long RowCount=>Interlocked.Read(ref this.rowCount);
        // [関係代入] 表のプロパティの型は基底の Table。中身はこのDBの保存された表でなければならない。
        public void Insert<TKey,TRecord>(Table<TKey,TRecord> table,TRecord record) where TKey:struct where TRecord:struct=>
            this.Insert(table as StoredTable<TKey,TRecord>??throw new InvalidOperationException("Only a stored table of this database can be built."),record);
        public void Insert<TKey,TRecord>(StoredTable<TKey,TRecord> table,TRecord record) where TKey:struct where TRecord:struct{
            lock(this.owner.gate){
                this.Check();
                if(!this.owner.tables.TryGetValue(table.Name,out var registered)||!ReferenceEquals(registered,table)){throw new ArgumentException("The table does not belong to this snapshot.",nameof(table));}
                if(this.migrationWriters.Count!=0){throw new InvalidOperationException("Use the assigned writers while migration copies are active.");}
                try{this.Write(table,this.OpenTableSnapshot(table),record);}
                catch{this.failed=true;throw;}
            }
        }

        /// <summary>公開前のスナップショットに、行全体をキーとする表の行を追加する。</summary>
        public void Insert<TRecord>(Table<TRecord> table,TRecord record) where TRecord:notnull{
            if(table is not StoredTable<TRecord> stored){throw new InvalidOperationException("Only a stored table of this database can be built.");}
            lock(this.owner.gate){
                this.Check();
                if(!this.owner.tables.TryGetValue(stored.Name,out var registered)||!ReferenceEquals(registered,stored)){
                    throw new ArgumentException("The table does not belong to this snapshot.",nameof(table));
                }
                if(this.migrationWriters.Count!=0){throw new InvalidOperationException("Use the assigned writers while migration copies are active.");}
                try{this.Write(stored,this.OpenFullRowSnapshot(stored),record);}
                catch{this.failed=true;throw;}
            }
        }

        /// <summary>途中まで入れた表を空にし、最初から入れ直せるようにする。</summary>
        internal void Clear<TKey,TRecord>(StoredTable<TKey,TRecord> table) where TKey:struct where TRecord:struct=>
            this.Clear(table.DirectLongCount,table.DirectClear,table.SeedEqualityIndexes is not null);
        internal void Clear<TRecord>(StoredTable<TRecord> table) where TRecord:notnull=>
            this.Clear(table.DirectLongCount,table.DirectClear,table.SeedEqualityIndexes is not null);
        private void Clear(long rows,Action clear,bool hasIndexes){
            lock(this.owner.gate){
                this.Check();
                if(this.owner.Options.TransactionHistory is not null||hasIndexes||this.migrationWriters.Count!=0){
                    throw new NotSupportedException("版の履歴か索引を持つ DB では、途中まで入れた表を空にできません。");
                }else{
                }
                try{
                    clear();
                    Interlocked.Add(ref this.rowCount,-rows);
                }catch{
                    this.failed=true;
                    throw;
                }
            }
        }

        internal MigrationWriter<TRecord> OpenMigrationWriter<TRecord>(StoredTable<TRecord> table) where TRecord:notnull{
            lock(this.owner.gate){
                this.Check();
                if(!this.owner.tables.TryGetValue(table.Name,out var registered)||!ReferenceEquals(registered,table)){throw new ArgumentException("The table does not belong to this snapshot.",nameof(table));}
                if(!this.migrationWriters.Add(table.Name)){throw new InvalidOperationException("A migration writer already owns the destination table.");}
                try{
                    var writer=this.OpenFullRowSnapshot(table);
                    return new(this,table.Name,row=>this.Write(table,writer,row));
                }catch{this.migrationWriters.Remove(table.Name);this.failed=true;throw;}
            }
        }

        private VersionedTransactionalTable<TRecord,TRecord>.UnpublishedSnapshot? OpenFullRowSnapshot<TRecord>(StoredTable<TRecord> table) where TRecord:notnull=>
            this.owner.Options.TransactionHistory is null?null:
            this.Snapshot((VersionedTransactionalTable<TRecord,TRecord>)this.owner.sharedParticipants[table.Name],table.Name);

        private void Write<TRecord>(StoredTable<TRecord> table,VersionedTransactionalTable<TRecord,TRecord>.UnpublishedSnapshot? writer,TRecord record)
            where TRecord:notnull{
            this.Check();
            try{
                record=global::Seamless.Collections.StoredValue<TRecord>.NormalizeStruct(record);
                this.owner.CheckGatewayInlineKey(table.Name,record);
                TextLengthChecks.For<TRecord>.Check(table.Name,record);
                if(!(writer?.Add(record)??table.DirectAdd(record))){throw new InvalidDataException("Duplicate key in the unpublished snapshot: "+table.Name);}
                table.SeedEqualityIndexes?.Invoke(this,record);
                if(Interlocked.Increment(ref this.rowCount)<=0){throw new OverflowException("The unpublished snapshot row count overflowed.");}
            }catch(global::Seamless.Collections.Tsavorite.StoredEntryTooLargeException error){this.failed=true;throw error.For(table.Name);}
            catch{this.failed=true;throw;}
        }

        internal MigrationWriter<TRecord> OpenMigrationWriter<TKey,TRecord>(StoredTable<TKey,TRecord> table) where TKey:struct where TRecord:struct{
            lock(this.owner.gate){
                this.Check();
                if(!this.owner.tables.TryGetValue(table.Name,out var registered)||!ReferenceEquals(registered,table)){throw new ArgumentException("The table does not belong to this snapshot.",nameof(table));}
                if(!this.migrationWriters.Add(table.Name)){throw new InvalidOperationException("A migration writer already owns the destination table.");}
                try{
                    var writer=this.OpenTableSnapshot(table);
                    return new(this,table.Name,row=>this.Write(table,writer,row));
                }catch{this.migrationWriters.Remove(table.Name);this.failed=true;throw;}
            }
        }

        private VersionedTransactionalTable<TKey,TRecord>.UnpublishedSnapshot? OpenTableSnapshot<TKey,TRecord>(StoredTable<TKey,TRecord> table) where TKey:struct where TRecord:struct{
            if(this.owner.Options.TransactionHistory is null){return null;}
            if(!this.owner.sharedParticipants.TryGetValue(table.Name,out var participant)||participant is not VersionedTransactionalTable<TKey,TRecord> typed){throw new InvalidOperationException("The snapshot table is not in the versioned schema.");}
            return this.Snapshot(typed,table.Name);
        }

        private void Write<TKey,TRecord>(StoredTable<TKey,TRecord> table,VersionedTransactionalTable<TKey,TRecord>.UnpublishedSnapshot? writer,TRecord record) where TKey:struct where TRecord:struct{
            this.Check();
            try{
                record=global::Seamless.Collections.StoredValue<TRecord>.Normalize(record);
                // 移す行は表の書き込みを通らない。上限を短くした定義へ、長すぎる値を黙って入れない。
                TextLengthChecks.For<TRecord>.Check(table.Name,record);
                var added=writer is not null?writer.Add(record):table.DirectAdd(table.DirectKey(record),record);
                if(!added){throw new InvalidDataException("Duplicate key in the unpublished snapshot: "+table.Name);}
                table.SeedEqualityIndexes?.Invoke(this,record);
                if(Interlocked.Increment(ref this.rowCount)<=0){throw new OverflowException("The unpublished snapshot row count overflowed.");}
            }catch(global::Seamless.Collections.Tsavorite.StoredEntryTooLargeException error){this.failed=true;throw error.For(table.Name);}
            catch{this.failed=true;throw;}
        }

        internal sealed class MigrationWriter<TRecord>(UnpublishedSnapshotBuilder snapshot,string table,Action<TRecord> write):IDisposable{
            private bool disposed;
            internal void Insert(TRecord record){ObjectDisposedException.ThrowIf(this.disposed,this);write(record);}
            public void Dispose(){
                lock(snapshot.owner.gate){
                    if(this.disposed){return;}
                    this.disposed=true;
                    snapshot.migrationWriters.Remove(table);
                }
            }
        }
        internal bool TryGetIndexEntry<TKey,TRecord>(StoredTable<TKey,TRecord> table,TKey key,out TRecord record) where TKey:struct where TRecord:struct{
            this.Check();
            return this.owner.Options.TransactionHistory is null
                ?table.DirectTryGetValue(key,out record)
                :this.Snapshot((VersionedTransactionalTable<TKey,TRecord>)this.owner.sharedParticipants[table.Name],table.Name).TryGetValue(key,out record);
        }
        internal void SetIndexEntry<TKey,TRecord>(StoredTable<TKey,TRecord> table,TRecord record) where TKey:struct where TRecord:struct{
            this.Check();
            if(this.owner.Options.TransactionHistory is null){table.DirectSet(table.RecordKey(record),record);}
            else{this.Snapshot((VersionedTransactionalTable<TKey,TRecord>)this.owner.sharedParticipants[table.Name],table.Name).Set(record);}
        }
        public void Complete(){
            lock(this.owner.gate){
                this.Check();
                if(this.migrationWriters.Count!=0){throw new InvalidOperationException("Finish all migration writers before completing the snapshot.");}
                try{
                    foreach(var handle in this.snapshots.Values){handle.Complete();}this.ReleaseSnapshots();
                    // 空の候補にも基準版を残す。初期行の構築は業務WALのcommitではない。
                    if(this.owner.Options.TransactionHistory is not null){this.owner.sharedCheckpoint.CommitVersion=1;}
                    this.owner.unpublishedSnapshot=null;this.owner.EnsureSharedReady();
                    // Gateway の世代は、公開する取引の中で GatewayConstraintValidator が外部キーと CHECK を検査する。単独の取引は開けない。
                    if(this.owner.Options.GatewayProfile is null&&this.owner.RelationValidators.Length>0){var read=this.owner.BeginReadOnlyTransactionScopeAsync().AsTask().GetAwaiter().GetResult();try{foreach(var relation in this.owner.RelationValidators){if(relation.ChecksExistingRows){relation.Validate(this.owner,read,null,null);}}}finally{read.DisposeAsync().AsTask().GetAwaiter().GetResult();}}
                    if(this.owner.Options.GatewayProfile is null){this.owner.ValidatePublishedDatabaseConstraints();}
                    this.completed=true;
                }
                catch{this.owner.unpublishedSnapshot=this;this.failed=true;throw;}
            }
        }
        private VersionedTransactionalTable<TKey,TRecord>.UnpublishedSnapshot Snapshot<TKey,TRecord>(VersionedTransactionalTable<TKey,TRecord> table,string name) where TKey:notnull{
            if(this.snapshots.TryGetValue(name,out var existing)){return (VersionedTransactionalTable<TKey,TRecord>.UnpublishedSnapshot)existing.Writer;}
            lock(this.owner.gate){
                if(this.snapshots.TryGetValue(name,out existing)){return (VersionedTransactionalTable<TKey,TRecord>.UnpublishedSnapshot)existing.Writer;}
                var memory=this.owner.executionResources.Budget.ReserveMemory(512);VersionedTransactionalTable<TKey,TRecord>.UnpublishedSnapshot? writer=null;
                try{writer=table.BeginUnpublishedSnapshot();this.snapshots[name]=new(writer,writer.Complete,writer,memory);return writer;}
                catch{try{writer?.Dispose();}finally{memory.Dispose();}throw;}
            }
        }
        private void ReleaseSnapshots(){
            List<Exception>? errors=null;
            foreach(var handle in this.snapshots.Values){try{handle.Dispose();}catch(Exception error){(errors??=[]).Add(error);}}
            this.snapshots.Clear();if(errors is not null){throw new AggregateException("Unpublished snapshot cleanup failed.",errors);}
        }
        private sealed record SnapshotHandle(object Writer,Action Complete,IDisposable Cleanup,ResourceReservation Memory):IDisposable{
            public void Dispose(){try{this.Cleanup.Dispose();}finally{this.Memory.Dispose();}}
        }
        private void Check(){
            ObjectDisposedException.ThrowIf(this.disposed||this.completed,this);
            if(this.failed||!ReferenceEquals(this.owner.unpublishedSnapshot,this)){throw new InvalidOperationException("The unpublished snapshot is not writable.");}
        }
        public void Dispose(){
            lock(this.owner.gate){
                if(this.disposed){return;}
                if(this.migrationWriters.Count!=0){throw new InvalidOperationException("Finish all migration writers before discarding the snapshot.");}
                this.disposed=true;
                try{this.ReleaseSnapshots();}catch{this.owner.faulted=true;throw;}
                finally{if(ReferenceEquals(this.owner.unpublishedSnapshot,this)){this.owner.unpublishedSnapshot=null;}if(!this.completed){this.owner.faulted=true;}}
            }
        }
    }
}
