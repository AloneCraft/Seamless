using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Seamless.Database;
using Seamless.Transactions;

namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    private const int MaximumRowResponseBytes=4*1024*1024;
    private const int MaximumRowBatch=TableRowBatch.MaximumChanges;

    internal async Task<TableRows> ReadRowsAsync(TableRowsRequest request,string admittedId,CancellationToken cancellation,Action? authorize=null){
        using var queryActivity=this.store.前景クエリの活動状態.前景クエリを始める();
        ValidateReadRows(request);
        var gate=this.Gate("db:"+admittedId);
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        DefinitionVersion? readVersion=null;
        try{
            // 受付後に名前が別のDBへ付け替えられたなら、新しいDBへの権限より先に接続先の変更(Conflict)として扱う。
            var version=this.RowEditingVersion(request.Database,request.ExpectedVersion,admittedId);
            authorize?.Invoke();
            var database=this.Open(version).Database;
            readVersion=version;
            if(!IsRuntimeTable(request.Table)&&FindRowTable(database,request.Table).IsDirectSet){
                // 取引を通さない表は取引を開かずに読む(他のスレッドの書き込みと並んで動く)。
                var rows=ReadPublishedTable(database,request,version.Version,cancellation);authorize?.Invoke();return rows;
            }
            using var snapshot=database.BeginReadSession(cancellation);
            var result=ReadPublishedTable(database,request,version.Version,cancellation);authorize?.Invoke();return result;
        }catch(Exception error){
            if(readVersion is{} version){this.RecordDatabaseReadError(version,"表 "+request.Table,error);}
            throw;
        }finally{gate.Release();}
    }
    internal static void ValidateReadRows(TableRowsRequest request){
        if(request.Limit is <1 or >MaximumRowBatch||string.IsNullOrWhiteSpace(request.Table)||
            request.Cursor is{} cursor&&(request.Key is not null||request.ExpectedVersion is null||cursor.Offset<1||cursor.PrefixHash is not{Length:64}||!cursor.PrefixHash.All(Uri.IsHexDigit))){
            throw new ManagementException("InvalidRequest","表と1〜1000行の表示上限を指定してください。");
        }
    }
    internal static TableRows ReadPublishedTable(DatabaseContainer database,TableRowsRequest request,long version,CancellationToken cancellation){
        if(database is global::Seamless.Database.Query.RuntimeSqlDatabaseContainer runtime&&IsRuntimeTable(request.Table)){
            return ReadRuntimeRows(runtime.RuntimeSql,request,version,cancellation);
        }
        return FindRowTable(database,request.Table).Accept(database,new RowReading(request,version,cancellation));
    }

    internal async Task<TableRowCommit> CommitRowsAsync(TableRowBatch request,string admittedId,UserAccount user,CancellationToken cancellation){
        using var foreground=this.store.前景クエリの活動状態.前景クエリを始める();
        if(request.ExpectedVersion<=0||request.OperationId==Guid.Empty||request.Changes is null||request.Changes.Length is <1 or >MaximumRowBatch||
            request.Changes.Any(change=>change is null||string.IsNullOrWhiteSpace(change.Table))){
            throw new ManagementException("InvalidRequest",$"稼働版、操作ID、1〜{MaximumRowBatch}行の変更を指定してください。");
        }
        var started=DateTimeOffset.UtcNow;
        var gate=this.Gate("db:"+admittedId);
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try{
            var version=this.RowEditingVersion(request.Database,request.ExpectedVersion,admittedId);
            var database=this.Open(version).Database;
            var targets=request.Changes.Select(change=>change.Table).Distinct(StringComparer.Ordinal).ToArray();
            var directSets=database.__TableAccess.Where(item=>item.IsDirectSet&&targets.Contains(item.Path,StringComparer.Ordinal)).ToArray();
            if(targets.Length>1&&directSets.Length>0){
                throw new ManagementException("InvalidRequest","取引を通さない表は、複数テーブルと一緒に保存できません。");
            }
            if(directSets is [var direct]){
                // 全行を先に照合する。書き始めた後は取り消せない。
                var write=direct.Accept(database,new RowWriting(null,request.Changes,cancellation));
                cancellation.ThrowIfCancellationRequested();
                write();
                return new(version.Version,request.OperationId,request.Changes.Length);
            }
            var hasRuntime=targets.Any(IsRuntimeTable);
            var tableChanges=request.Changes.Where(change=>!IsRuntimeTable(change.Table)).GroupBy(change=>change.Table,StringComparer.Ordinal)
                .Select(group=>(Rows:group,Table:FindRowTable(database,group.Key))).ToArray();
            if(hasRuntime){
                if(database is not global::Seamless.Database.Query.RuntimeSqlDatabaseContainer runtime){
                    throw new ManagementException("SchemaMismatch","現在のDBでは動的表を開けません。");
                }
                Guid? auditWal=null;
                using(var runtimeTransaction=runtime.RuntimeSql.BeginTransaction(cancellation)){
                    ApplyRuntimeRows(runtime.RuntimeSql,request.Changes.Where(change=>IsRuntimeTable(change.Table)),cancellation);
                    if(tableChanges.Length>0){ApplyDeclaredRows(runtimeTransaction.SharedScope);}
                    cancellation.ThrowIfCancellationRequested();
                    if(database.MetadataJournal is{} runtimeJournal){
                        runtimeTransaction.CommitWithMetadata(AuditWalPayload.Encode(this.store.InstanceId,runtimeJournal.Device.WalId,
                            RowAudit(runtimeTransaction.MetadataTransactionId)));
                        auditWal=runtimeJournal.Device.WalId;
                    }else{runtimeTransaction.Commit();}
                }
                if(auditWal is{} wal){this.NotifyAudit(wal);}
                this.store.公開校正の開始を通知する(admittedId);
                return new(version.Version,request.OperationId,request.Changes.Length);
            }

            // 手書きのトリガーは他の表にアクセスできるため、対象表だけの取引では実行できない。
            await using var transaction=await (tableChanges.Any(change=>change.Table.Accept(database,RowTriggers.Instance))
                ?database.BeginTransactionScopeAsync(cancellation)
                :database.BeginPlannedRowTransactionAsync(targets,cancellation)).ConfigureAwait(false);
            ApplyDeclaredRows(transaction);
            cancellation.ThrowIfCancellationRequested();
            if(database.MetadataJournal is{} journal){
                var metadata=AuditWalPayload.Encode(this.store.InstanceId,journal.Device.WalId,RowAudit(transaction.Id));
                if(metadata.Length>journal.Writer.MaximumFrameBytes-64){throw new ArgumentOutOfRangeException(nameof(metadata));}
                using var retained=journal.Budget.ReserveMemory(metadata.Length+32L);
                await transaction.CommitAsync(metadata,cancellation).ConfigureAwait(false);
                this.NotifyAudit(journal.Device.WalId);
            }else{await transaction.CommitAsync(ReadOnlyMemory<byte>.Empty,cancellation).ConfigureAwait(false);}
            this.store.公開校正の開始を通知する(admittedId);
            return new(version.Version,request.OperationId,request.Changes.Length);

            AuditEvent RowAudit(Guid transactionId)=>new(Guid.NewGuid(),request.OperationId,started,DateTimeOffset.UtcNow,this.store.InstanceId,
                ManagementStore.Normalize(user.Name),request.Database,version.Definition.Id,AuditAction.DataChange,AuditOutcome.Succeeded,
                null,version.ArtifactHash,transactionId,"Committed");
            void ApplyDeclaredRows(TransactionScope scope){
                foreach(var change in tableChanges){
                    change.Table.Accept(database,new RowWriting(scope,change.Rows,cancellation))();
                }
            }
        }finally{gate.Release();}
    }

    private DefinitionVersion RowEditingVersion(string database,long? expected,string admittedId){
        var version=this.DatabaseDefinition(database);if(version.Definition.Id!=admittedId){throw new ManagementException("Conflict","受付後にDB名の接続先が変わりました。再度開いてください。");}
        if(expected.HasValue&&version.Version!=expected.Value){throw new ManagementException("SchemaMismatch","稼働版が変わっています。行の変更を保持して読み直してください。");}
        return version;
    }

    private static TableAccess FindRowTable(DatabaseContainer database,string path)=>
        database.__TableAccess.SingleOrDefault(item=>item.Path==path)??throw new ManagementException("NotFound","表がありません: "+path);
    private static ManagementException KeyRequired()=>new("Unsupported","主キー付きの表を指定してください。");

    // ---- 値の読み書き。TIO は生成器が表ごとに作る。 ----
    private static T ReadValue<T,TIO>(JsonElement value) where TIO:struct,IRowIO<T>{
        try{return TIO.Read(value);}
        catch(Exception error)when(error is RowValueException or RowShapeException){throw new ManagementException("Validation",error.Message);}
    }
    private static JsonElement WriteValue<T,TIO>(T value) where TIO:struct,IRowIO<T>{
        var buffer=new ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer)){WriteRow<T,TIO>(writer,value);}
        return RuntimeValueJson.Parse(buffer.WrittenSpan);
    }
    private static void WriteRow<T,TIO>(Utf8JsonWriter writer,T value) where TIO:struct,IRowIO<T>{
        try{TIO.Write(writer,value);}
        catch(RowValueException error){throw new ManagementException("ResultLimit",error.Message);}
    }
    private static string RowStamp<T,TIO>(T value) where TIO:struct,IRowIO<T>{
        var buffer=new ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer)){TIO.WriteStamp(writer,value);}
        return Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan));
    }
    internal static CatalogField[] Fields(RowFieldInfo[] columns)=>
        [..columns.Select(static column=>new CatalogField(column.Name,column.Type){DisplayName=column.DisplayName,IsNullable=column.IsNullable})];

    /// <summary>行を画面へ渡す形に変える処理。</summary>
    internal sealed record RowOutput<TRecord>(Func<TRecord,JsonElement> Key,Func<TRecord,JsonElement> Values,Func<TRecord,string> Stamp,CatalogField[] Columns,CatalogField[] KeyMembers);

    private sealed class RowReading(TableRowsRequest request,long version,CancellationToken cancellation):ITableVisitor<TableRows>{
        public TableRows Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)
            where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>{
            TRecord[]? keyed=null;
            if(request.Key is{} key){cancellation.ThrowIfCancellationRequested();keyed=table.TryGetValue(ReadValue<TKey,TKeyIO>(key),out var record)?[record]:[];}
            return this.Read<TKey,TRecord,TKeyIO,TRecordIO>(access,table,table.RecordKey,keyed);
        }
        public TableRows Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>throw KeyRequired();
        public TableRows Set<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,Set<TKey,TRecord> set)
            where TRecord:global::Seamless.Collections.IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>{
            TRecord[]? keyed=null;
            if(request.Key is{} key){cancellation.ThrowIfCancellationRequested();keyed=set.TryGetValue(ReadValue<TKey,TKeyIO>(key),out var record)?[record]:[];}
            return this.Read<TKey,TRecord,TKeyIO,TRecordIO>(access,set,static record=>record.Key,keyed) with{ValueComparisonOnly=true};
        }
        // キー無しの表は行そのものがキー。
        public TableRows Set<TRecord,TRecordIO>(TableAccess access,Set<TRecord> set) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord>{
            TRecord[]? keyed=null;
            if(request.Key is{} key){cancellation.ThrowIfCancellationRequested();var record=ReadValue<TRecord,TRecordIO>(key);keyed=set.Contains(record)?[record]:[];}
            return this.Read<TRecord,TRecord,TRecordIO,TRecordIO>(access,set,static record=>record,keyed) with{ValueComparisonOnly=true};
        }
        private TableRows Read<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,IEnumerable<TRecord> rows,Func<TRecord,TKey> key,TRecord[]? keyed)
            where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>
            ReadRows(rows,new(record=>WriteValue<TKey,TKeyIO>(key(record)),WriteValue<TRecord,TRecordIO>,RowStamp<TRecord,TRecordIO>,Fields(access.Columns),Fields(access.KeyColumns)),
                keyed,request,version,cancellation);
    }

    private sealed class RowTriggers:ITableVisitor<bool>{
        internal static RowTriggers Instance{get;}=new();
        public bool Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)
            where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>((ILegacyRowTriggerTable)table).HasDmlTriggers;
        public bool Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>false;
        public bool Set<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,Set<TKey,TRecord> set)
            where TRecord:global::Seamless.Collections.IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>false;
        public bool Set<TRecord,TRecordIO>(TableAccess access,Set<TRecord> set) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>false;
    }

    internal static TableRows ReadRows<TRecord>(IEnumerable<TRecord> source,RowOutput<TRecord> output,TRecord[]? keyed,TableRowsRequest request,long version,CancellationToken cancellation){
        var rows=new List<TableRowSnapshot>();
        var bytes=0;
        if(keyed is not null){
            foreach(var record in keyed){Add(record);}
            return new(version,rows.ToArray(),false,output.Columns){KeyMembers=output.KeyMembers};
        }
        // ページ間にDBロックや列挙子を残さず、既読部分を照合して更新による重複・欠落を検出する。
        // 列挙元の再開カーソルがないため既読部分を再走査する。メモリ使用量は1ページに限定する。
        using var prefix=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        prefix.AppendData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{request.Database,request.Table,Version=version})));
        long offset=0;
        foreach(var record in source){
            cancellation.ThrowIfCancellationRequested();
            if(request.Cursor is{} continuation&&offset<continuation.Offset){
                prefix.AppendData(Encoding.ASCII.GetBytes(output.Stamp(record)));offset++;
                if(offset==continuation.Offset&&Convert.ToHexString(prefix.GetCurrentHash())!=continuation.PrefixHash){
                    throw new ManagementException("RowConflict","読み込み済みの行が変更されています。編集内容を確認して再読込してください。");
                }
                continue;
            }
            if(rows.Count==request.Limit||!Add(record)){return Finish(true);}
            prefix.AppendData(Encoding.ASCII.GetBytes(rows[^1].Stamp));offset++;
        }
        if(request.Cursor is{} remaining&&offset<remaining.Offset){throw new ManagementException("RowConflict","読み込み済みの行が削除されています。編集内容を確認して再読込してください。");}
        return Finish(false);

        TableRows Finish(bool more){
            TableRowCursor? next=null;if(more){next=new(offset,Convert.ToHexString(prefix.GetCurrentHash()));}
            return new(version,rows.ToArray(),more,output.Columns){KeyMembers=output.KeyMembers,NextCursor=next};
        }

        bool Add(TRecord record){
            var key=output.Key(record);
            var values=output.Values(record);
            var size=(long)Encoding.UTF8.GetByteCount(key.GetRawText())+Encoding.UTF8.GetByteCount(values.GetRawText())+256;
            if(size>MaximumRowResponseBytes-bytes){
                if(rows.Count==0){throw new ManagementException("Limit","1行の表示データが応答上限を超えています。");}
                return false;
            }
            rows.Add(new(key,values,output.Stamp(record)));
            bytes+=(int)size;
            return true;
        }
    }

    /// <summary>変更をすべて照合し、書き込む処理を返す。取引を通さない表では scope は null。</summary>
    private sealed class RowWriting(TransactionScope? scope,IEnumerable<TableRowChange> changes,CancellationToken cancellation):ITableVisitor<Action>{
        public Action Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)
            where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>
            ()=>ApplyRows<TKey,TRecord,TKeyIO,TRecordIO>(table,scope!,changes,cancellation);
        public Action Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>throw KeyRequired();
        public Action Set<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,Set<TKey,TRecord> set)
            where TRecord:global::Seamless.Collections.IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>
            PrepareSetRows<TKey,TRecord,TKeyIO,TRecordIO>(set,changes,cancellation);
        public Action Set<TRecord,TRecordIO>(TableAccess access,Set<TRecord> set) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>
            PrepareSetRows<TRecord,TRecordIO>(set,changes,cancellation);
    }

    private static void ApplyRows<TKey,TRecord,TKeyIO,TRecordIO>(StoredTable<TKey,TRecord> stored,TransactionScope scope,IEnumerable<TableRowChange> changes,CancellationToken cancellation)
        where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>{
        var table=stored.Database.GetTransactionCollection(scope,stored);
        var comparer=stored.GatewayKeyComparer??stored.Database.ExecutionResources.Codecs.GetEqualityComparer<TKey>();
        var selectedKeys=new HashSet<TKey>(comparer);
        var removals=new List<TKey>();
        var replacements=new Dictionary<TKey,TRecord>(comparer);
        var additions=new List<TRecord>();
        foreach(var change in changes){
            cancellation.ThrowIfCancellationRequested();
            switch(change.Kind){
                case TableRowChangeKind.Insert when change.Key is null&&change.ExpectedStamp is null&&change.Values is{} inserted:
                    additions.Add(ReadValue<TRecord,TRecordIO>(inserted));
                    break;
                case TableRowChangeKind.Replace when change.Values is{} replacement:
                    replacements.Add(RequireCurrent(change),ReadValue<TRecord,TRecordIO>(replacement));
                    break;
                case TableRowChangeKind.Delete when change.Values is null:
                    removals.Add(RequireCurrent(change));
                    break;
                default:throw new ManagementException("InvalidRequest","行変更の種類と値が一致しません: "+change.Table);
            }
        }
        // 同じ保存内で、削除によって空いたキーを更新と挿入が利用できる。
        try{
            if(removals.Count>0&&table.DeleteRange(ObserveCancellation(removals))!=removals.Count){
                throw new ManagementException("Conflict","削除元の行がありません。");
            }
            if(replacements.Count>0&&table.UpdateRange(ObserveCancellation(replacements.Keys),row=>replacements[stored.RecordKey(row)])!=replacements.Count){
                throw new ManagementException("Conflict","更新元の行がありません。");
            }
            if(additions.Count>0){table.InsertRange(ObserveCancellation(additions));}
        }catch(PrimaryKeyViolationException){
            throw new ManagementException("Constraint","主キーが重複しています。");
        }catch(Seamless.Database.Query.SqlQueryException error) when(error.Number==8152){
            throw new ManagementException("Validation",error.Message);
        }

        TKey RequireCurrent(TableRowChange change){
            if(change.Key is not{} input||change.ExpectedStamp is not{Length:64} stamp){
                throw new ManagementException("InvalidRequest","更新・削除には取得時の主キーと行識別値が必要です。");
            }
            var key=ReadValue<TKey,TKeyIO>(input);
            if(!selectedKeys.Add(key)){throw new ManagementException("InvalidRequest","同じ行が複数回指定されています。");}
            if(!table.TryGetValue(key,out var current)||RowStamp<TRecord,TRecordIO>(current)!=stamp){
                throw new ManagementException("RowConflict","取得後に行が変更されました: "+change.Table);
            }
            return key;
        }

        IEnumerable<T> ObserveCancellation<T>(IEnumerable<T> values){
            foreach(var value in values){
                cancellation.ThrowIfCancellationRequested();
                yield return value;
            }
        }
    }

    // 取引を通さない表の変更を照合し、書き込む処理を返す。照合はすべて書き込みの前に行う(値の比較だけ。照合から書き込みまでの他者の書き込みは見つけられない)。
    private static Action PrepareSetRows<TKey,TRecord,TKeyIO,TRecordIO>(Set<TKey,TRecord> set,IEnumerable<TableRowChange> changes,CancellationToken cancellation)
        where TRecord:global::Seamless.Collections.IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>{
        var removals=new HashSet<TKey>();
        var additions=new List<TRecord>();
        foreach(var change in changes){
            cancellation.ThrowIfCancellationRequested();
            switch(change.Kind){
                case TableRowChangeKind.Insert when change.Key is null&&change.ExpectedStamp is null&&change.Values is{} inserted:
                    additions.Add(ReadValue<TRecord,TRecordIO>(inserted));break;
                case TableRowChangeKind.Replace when change.Values is{} replacement:
                    RequireCurrent(change);additions.Add(ReadValue<TRecord,TRecordIO>(replacement));break;
                case TableRowChangeKind.Delete when change.Values is null:
                    RequireCurrent(change);break;
                default:throw new ManagementException("InvalidRequest","行変更の種類と値が一致しません: "+change.Table);
            }
        }
        var added=new HashSet<TKey>();
        foreach(var record in additions){
            if(!added.Add(record.Key)||!removals.Contains(record.Key)&&set.ContainsKey(record.Key)){throw new ManagementException("Constraint","主キーが重複しています。");}
        }
        return ()=>{
            foreach(var key in removals){if(!set.RemoveKey(key)){throw new ManagementException("Conflict","照合の後に他者が行を消しました。取引を通さない表なので、ここまでの書き込みは取り消せません。読み直してください。");}}
            foreach(var record in additions){if(!set.Add(record)){throw new ManagementException("Conflict","照合の後に他者が同じキーの行を足しました。取引を通さない表なので、ここまでの書き込みは取り消せません。読み直してください。");}}
        };

        void RequireCurrent(TableRowChange change){
            if(change.Key is not{} input||change.ExpectedStamp is not{Length:64} stamp){throw new ManagementException("InvalidRequest","更新・削除には取得時の主キーと行識別値が必要です。");}
            var key=ReadValue<TKey,TKeyIO>(input);
            if(!removals.Add(key)){throw new ManagementException("InvalidRequest","同じ行が複数回指定されています。");}
            if(!set.TryGetValue(key,out var current)||RowStamp<TRecord,TRecordIO>(current)!=stamp){throw new ManagementException("RowConflict","取得後に行が変更されました: "+change.Table);}
        }
    }

    // キー無しの表は行そのものがキー。更新は古い行を消して新しい行を足す。
    private static Action PrepareSetRows<TRecord,TRecordIO>(Set<TRecord> set,IEnumerable<TableRowChange> changes,CancellationToken cancellation)
        where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord>{
        var removals=new HashSet<TRecord>();
        var additions=new List<TRecord>();
        foreach(var change in changes){
            cancellation.ThrowIfCancellationRequested();
            switch(change.Kind){
                case TableRowChangeKind.Insert when change.Key is null&&change.ExpectedStamp is null&&change.Values is{} inserted:
                    additions.Add(ReadValue<TRecord,TRecordIO>(inserted));break;
                case TableRowChangeKind.Replace when change.Values is{} replacement:
                    RequireCurrent(change);additions.Add(ReadValue<TRecord,TRecordIO>(replacement));break;
                case TableRowChangeKind.Delete when change.Values is null:
                    RequireCurrent(change);break;
                default:throw new ManagementException("InvalidRequest","行変更の種類と値が一致しません: "+change.Table);
            }
        }
        var added=new HashSet<TRecord>();
        foreach(var record in additions){
            if(!added.Add(record)||!removals.Contains(record)&&set.Contains(record)){throw new ManagementException("Constraint","同じ行がすでにあります。");}
        }
        return ()=>{
            foreach(var record in removals){if(!set.Remove(record)){throw new ManagementException("Conflict","照合の後に他者が行を消しました。取引を通さない表なので、ここまでの書き込みは取り消せません。読み直してください。");}}
            foreach(var record in additions){if(!set.Add(record)){throw new ManagementException("Conflict","照合の後に他者が同じ行を足しました。取引を通さない表なので、ここまでの書き込みは取り消せません。読み直してください。");}}
        };

        void RequireCurrent(TableRowChange change){
            if(change.Key is not{} input||change.ExpectedStamp is not{Length:64} stamp){throw new ManagementException("InvalidRequest","更新・削除には取得時の行と行識別値が必要です。");}
            var record=ReadValue<TRecord,TRecordIO>(input);
            if(!removals.Add(record)){throw new ManagementException("InvalidRequest","同じ行が複数回指定されています。");}
            if(!set.Contains(record)||RowStamp<TRecord,TRecordIO>(record)!=stamp){throw new ManagementException("RowConflict","取得後に行が変更されました: "+change.Table);}
        }
    }
}
