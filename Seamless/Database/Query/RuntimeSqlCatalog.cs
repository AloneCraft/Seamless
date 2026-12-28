using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq.Expressions;
using System.Runtime.Loader;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Seamless.Database;

namespace Seamless.Database.Query;

public sealed record RuntimeSqlColumn(string Name,string SqlTypeName,bool IsNullable,int? Length=null,byte? Precision=null,byte? Scale=null,bool IsPrimaryKey=false,string? Collation=null);
public sealed record RuntimeSqlTable(long ObjectId,string Schema,string Name,IReadOnlyList<RuntimeSqlColumn> Columns){
    [global::System.Text.Json.Serialization.JsonIgnore]
    public Type RowType{get;internal init;}=typeof(object[]);
}
public sealed record RuntimeSqlRow{
    private readonly RuntimeSqlRowShape? shape;
    private object?[]? values;
    public RuntimeSqlRow(long RowId,object?[] Values){this.RowId=RowId;this.values=Values;}
    internal RuntimeSqlRow(long rowId,RuntimeSqlRowShape shape,object record){this.RowId=rowId;this.shape=shape;this.Record=record;}
    public long RowId{get;init;}
    public object? Record{get;}
    public object?[] Values{
        get{
            if(this.values is not null){return this.values;}
            var result=new object?[this.shape!.Columns.Length];
            for(var index=0;index<result.Length;index++){result[index]=this.GetValue(index);}
            return this.values=result;
        }
        init=>this.values=value;
    }
    public object? GetValue(int ordinal){
        if(this.values is not null){return this.values[ordinal];}
        return this.shape!.Read(this.Record!,ordinal);
    }
    public void Deconstruct(out long RowId,out object?[] Values){RowId=this.RowId;Values=this.Values;}
}

internal enum RuntimeRowPublicationPhase{AfterCommit,AtDatabaseRoot,RegistrationDurable}

/// <summary>同一 SharedV2 取引に参加する限定された動的 SQL カタログ。</summary>
public sealed class RuntimeSqlCatalog{
    private const int MaxTables=1024,MaxColumns=128,MaxPayload=16*1024*1024;
    private const int StateFormat=0x32535253,DefinitionFormat=0x32445253;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly Dictionary<Guid,List<WeakReference>> LoadedRowAssemblies=[];
    private readonly AsyncLocal<RuntimeSqlTransaction?> current=new();
    private readonly RuntimeSqlDatabaseContainer owner;
    private readonly Table<RuntimeCatalogKey,RuntimeCatalogRecord> catalog;
    private readonly Table<RuntimeRowKey,RuntimeRowRecord> rows;
    private readonly Dictionary<long,RuntimeSqlRowShape> shapes=[];
    internal Action<RuntimeRowPublicationPhase,Guid>? RowPublicationProbe{get;set;}
    private sealed record State(int Version,long NextObjectId,long NextRowId,long Revision);
    private sealed record Definition(int Version,long ObjectId,string Schema,string Name,RuntimeSqlColumn[] Columns,bool Dropped,RowAssembly? Assembly=null){
        [global::System.Text.Json.Serialization.JsonIgnore]
        internal bool WasJson{get;init;}
        internal bool RequiresMigration=>!this.Dropped&&(this.WasJson||this.Assembly is null);
    }
    private sealed record RowAssembly(Guid Generation,string Sha256,string? FileName=null);
    internal RuntimeSqlCatalog(RuntimeSqlDatabaseContainer owner,Table<RuntimeCatalogKey,RuntimeCatalogRecord> catalog,Table<RuntimeRowKey,RuntimeRowRecord> rows){this.owner=owner;this.catalog=catalog;this.rows=rows;}
    public bool HasActiveTransaction=>this.current.Value is {IsDisposed:false};
    public bool IsRollbackOnly=>this.current.Value is {Finished:false,RollbackOnly:true};
    public void MarkRollbackOnly(){var scope=this.current.Value;if(scope is null||scope.Finished){throw new InvalidOperationException("An active RuntimeSql transaction is required.");}scope.MarkRollbackOnly();}
    public long SchemaRevision{get{using var scope=this.owner.BeginReadSession();return this.ReadState().Revision;}}
    public IEnumerable<RuntimeSqlTable> Tables=>this.EnumerateTables();
    private IEnumerable<RuntimeSqlTable> EnumerateTables(){using var scope=this.owner.BeginReadSession();_=this.ReadState();foreach(var record in this.catalog){if(record.Key.Id==0){continue;}var definition=DecodeDefinition(record);if(!definition.Dropped){yield return Public(definition);}}}
    public RuntimeSqlTable? FindTable(string schema,string name){ValidateSchema(schema);ValidateName(name);using var scope=this.owner.BeginReadSession();_=this.ReadState();var found=this.Lookup(schema,name);return found is null?null:Public(found);}
    public RuntimeSqlTable CreateTable(string schema,string name,IReadOnlyList<RuntimeSqlColumn> columns){
        this.RequireTransaction();ValidateSchema(schema);ValidateName(name);var validated=ValidateColumns(columns);if(this.Lookup(schema,name) is not null){throw new InvalidOperationException("Table already exists.");}
        var count=0;foreach(var item in this.catalog){if(item.Key.Id!=0&&!DecodeDefinition(item).Dropped&&++count>=MaxTables){throw new InvalidOperationException("Runtime table limit reached.");}}
        var state=this.ReadState();
        var id=state.NextObjectId;
        if(id>1_000_000_000L){throw new InvalidOperationException("Runtime SQL object ID limit reached.");}
        var definition=this.PrepareRowAssembly(new(1,id,schema,name,validated,false));
        var next=state with{NextObjectId=checked(id+1),Revision=checked(state.Revision+1)};
        this.ApplyMutation(()=>{this.PutDefinition(definition);this.PutState(next);});
        return this.Public(definition);
    }
    public void AddNullableColumn(string schema,string name,RuntimeSqlColumn column){
        this.RequireTransaction();var definition=this.Get(schema,name);if(column is null||!column.IsNullable||column.IsPrimaryKey){throw new InvalidOperationException("Only nullable non-key columns may be added.");}
        var columns=ValidateColumns(definition.Columns.Append(column).ToArray());
        var changed=this.PrepareRowAssembly(definition with{Columns=columns});
        var state=this.ReadState();
        var next=state with{Revision=checked(state.Revision+1)};
        this.ApplyMutation(()=>{this.PutDefinition(changed);this.PutState(next);});
    }
    public void DropTable(string schema,string name){this.RequireTransaction();var definition=this.Get(schema,name);var state=this.ReadState();var next=state with{Revision=checked(state.Revision+1)};this.ApplyMutation(()=>{this.PutDefinition(definition with{Dropped=true});this.PutState(next);});if(definition.Assembly is not null){this.current.Value!.TrackAssembly(definition.ObjectId);}}
    public long InsertRow(string schema,string name,IReadOnlyList<object?> values){
        this.RequireTransaction();
        var definition=this.Get(schema,name);var shape=this.GetShape(definition);
        return this.InsertRecord(definition,shape,CreateRecord(shape,values));
    }
    /// <summary>固定書式のテキストを行型へ変換し、現在の取引で挿入する。null は SQL NULL を表す。</summary>
    public long InsertRowFromText(string schema,string name,IReadOnlyList<string?> values){
        this.RequireTransaction();
        var definition=this.Get(schema,name);var shape=this.GetShape(definition);
        return this.InsertRecord(definition,shape,CreateRecordFromText(shape,values));
    }
    private long InsertRecord(Definition definition,RuntimeSqlRowShape shape,object record){
        var encoded=Encode(record,shape);
        this.ValidatePrimaryKey(definition,shape,record,null);
        var state=this.ReadState();var id=state.NextRowId;var next=state with{NextRowId=checked(id+1)};
        this.ApplyMutation(()=>{if(!this.rows.Add(new(new(definition.ObjectId,id),encoded))){throw new InvalidDataException("Runtime row ID collision.");}this.PutState(next);});
        return id;
    }
    public void UpdateRow(string schema,string name,long rowId,IReadOnlyList<object?> values){
        this.RequireTransaction();
        var definition=this.Get(schema,name);var key=this.GetRowKey(definition,rowId);var shape=this.GetShape(definition);
        this.UpdateRecord(definition,shape,key,CreateRecord(shape,values));
    }
    /// <summary>固定書式のテキストを行型へ変換し、現在の取引で置換する。null は SQL NULL を表す。</summary>
    public void UpdateRowFromText(string schema,string name,long rowId,IReadOnlyList<string?> values){
        this.RequireTransaction();
        var definition=this.Get(schema,name);var key=this.GetRowKey(definition,rowId);var shape=this.GetShape(definition);
        this.UpdateRecord(definition,shape,key,CreateRecordFromText(shape,values));
    }
    private RuntimeRowKey GetRowKey(Definition definition,long rowId){
        var key=new RuntimeRowKey(definition.ObjectId,rowId);
        if(rowId<=0||!this.rows.ContainsKey(key)){throw new KeyNotFoundException("Runtime row not found.");}
        return key;
    }
    private void UpdateRecord(Definition definition,RuntimeSqlRowShape shape,RuntimeRowKey key,object record){
        var encoded=Encode(record,shape);
        this.ValidatePrimaryKey(definition,shape,record,key.RowId);
        this.ApplyMutation(()=>this.rows.SetStorageRow(key,new(key,encoded)));
    }
    public void DeleteRow(string schema,string name,long rowId){this.RequireTransaction();var definition=this.Get(schema,name);var key=new RuntimeRowKey(definition.ObjectId,rowId);if(rowId<=0||!this.rows.ContainsKey(key)){throw new KeyNotFoundException("Runtime row not found.");}this.ApplyMutation(()=>{if(!this.rows.Remove(key)){throw new InvalidDataException("Runtime row disappeared.");}});}
    public IEnumerable<RuntimeSqlRow> ReadRows(string schema,string name,long expectedSchemaRevision){
        using var scope=this.owner.BeginReadSession();if(this.ReadState().Revision!=expectedSchemaRevision){throw new InvalidOperationException("Runtime schema revision changed.");}
        var definition=this.Get(schema,name);
        var shape=this.GetShape(definition);
        foreach(var row in this.rows){
            if(this.ReadState().Revision!=expectedSchemaRevision){throw new InvalidOperationException("Runtime schema revision changed.");}
            if(row.Key.ObjectId==definition.ObjectId){yield return new(row.Key.RowId,shape,Decode(row.Payload,shape));}
        }
        if(this.ReadState().Revision!=expectedSchemaRevision){throw new InvalidOperationException("Runtime schema revision changed.");}
    }
    public RuntimeSqlRow ReadRow(string schema,string name,long rowId,long expectedSchemaRevision){
        using var scope=this.owner.BeginReadSession();
        if(this.ReadState().Revision!=expectedSchemaRevision){throw new InvalidOperationException("Runtime schema revision changed.");}
        var definition=this.Get(schema,name);
        if(!this.rows.TryGetValue(new(definition.ObjectId,rowId),out var row)){throw new KeyNotFoundException("Runtime row not found.");}
        var shape=this.GetShape(definition);
        return new(row.Key.RowId,shape,Decode(row.Payload,shape));
    }
    public RuntimeSqlTransaction BeginTransaction()=>this.BeginTransaction(CancellationToken.None);
    public RuntimeSqlTransaction BeginTransaction(CancellationToken cancellationToken){
        if(this.current.Value is not null){throw new InvalidOperationException("A runtime SQL transaction is already active.");}
        var scope=new RuntimeSqlTransaction(this,this.owner.BeginTransaction(cancellationToken));this.current.Value=scope;return scope;
    }
    public RuntimeSqlTransaction BeginGatewayTransaction(GatewayTransactionOwner owner,CancellationToken cancellationToken=default){
        if(this.current.Value is not null){throw new InvalidOperationException("A runtime SQL transaction is already active.");}
        var scope=new RuntimeSqlTransaction(this,this.owner.BeginGatewayTransaction(owner,cancellationToken));this.current.Value=scope;return scope;
    }
    /// <summary>確定済みデータと復元に必要な行型DLLを、未使用のバックアップ先へ保存する。</summary>
    public void BackupTo(string destination,CancellationToken cancellationToken=default)=>
        _=this.CaptureBackup(destination,cancellationToken);

    /// <summary>バックアップを確定した後、旧形式の動的表へ永続行型を登録する。戻り値は移行した表の数。</summary>
    public int MigrateLegacyRowTypes(string backupDestination,CancellationToken cancellationToken=default){
        if(this.owner.Options.StorageMode!=DatabaseStorageMode.Storage){throw new NotSupportedException("Runtime row type migration requires storage.");}
        if(this.HasActiveTransaction){throw new InvalidOperationException("Finish the runtime SQL transaction before migration.");}
        using(var read=this.owner.BeginReadSession(cancellationToken)){
            if(!this.ReadDefinitions().Any(definition=>definition.RequiresMigration)){return 0;}
        }
        var position=this.CaptureBackup(backupDestination,cancellationToken,legacyOnly:true);
        if(position is null){return 0;}
        using var transaction=this.BeginTransaction(cancellationToken);
        if(this.owner.RuntimeBackupPosition!=position){
            throw new InvalidOperationException("The database changed after backup. Take a new backup before migration.");
        }
        var legacy=this.ReadDefinitions().Where(definition=>definition.RequiresMigration).ToArray();
        if(legacy.Length==0){return 0;}
        foreach(var definition in legacy){
            cancellationToken.ThrowIfCancellationRequested();
            var prepared=definition.Assembly is null?this.PrepareRowAssembly(definition):definition;
            this.ApplyMutation(()=>this.PutDefinition(prepared));
        }
        var state=this.ReadState();
        this.ApplyMutation(()=>this.PutState(state with{Revision=checked(state.Revision+1)}));
        transaction.Commit();
        return legacy.Length;
    }

    internal void OpenCatalogForCheckpoint()=>_=this.catalog.Any();

    private IEnumerable<Definition> ReadDefinitions()=>this.catalog.Where(item=>item.Key.Id!=0).Select(DecodeDefinition);

    internal void CopyInto(RuntimeSqlCatalog target,CancellationToken cancellation){
        if(ReferenceEquals(this,target)){throw new ArgumentException("The runtime SQL copy requires a separate destination.",nameof(target));}
        using var read=this.owner.BeginReadSession(cancellation);
        using var edit=target.BeginTransaction(cancellation);
        if(target.catalog.Any()||target.rows.Any()){throw new InvalidOperationException("The destination runtime SQL catalog must be empty.");}
        var state=this.ReadState();
        var definitions=this.ReadDefinitions().Where(definition=>!definition.Dropped).ToArray();
        if(definitions.Any(definition=>definition.RequiresMigration)){
            throw new InvalidOperationException("Back up the runtime SQL database and migrate its legacy row types before publishing a new definition.");
        }
        var included=definitions.Select(definition=>definition.ObjectId).ToHashSet();
        foreach(var definition in definitions){
            cancellation.ThrowIfCancellationRequested();
            var copied=target.PrepareRowAssembly(definition with{Assembly=null});
            target.ApplyMutation(()=>target.PutDefinition(copied));
        }
        foreach(var row in this.rows){
            cancellation.ThrowIfCancellationRequested();
            if(!included.Contains(row.Key.ObjectId)){continue;}
            target.ApplyMutation(()=>{
                if(!target.rows.Add(row)){throw new InvalidDataException("Duplicate runtime SQL row in the destination.");}
            });
        }
        target.ApplyMutation(()=>target.PutState(state));
        cancellation.ThrowIfCancellationRequested();
        edit.Commit();
    }

    /// <summary>版をまたいで渡す定義。番号の状態と、消していない表の定義。作り直す行型 DLL の情報は入れない。1つも作っていなければ空。</summary>
    internal IEnumerable<RuntimeCatalogRecord> ReadPortableCatalog(){
        if(!this.catalog.Any()){
            _=this.ReadState();
            yield break;
        }else{
        }
        yield return EncodeState(this.ReadState());
        foreach(var definition in this.ReadPortableDefinitions()){
            yield return EncodeDefinition(definition with{Assembly=null});
        }
    }
    private IEnumerable<Definition> ReadPortableDefinitions(){
        foreach(var definition in this.ReadDefinitions()){
            if(definition.Dropped){
                continue;
            }else if(definition.RequiresMigration){
                throw new NotSupportedException($"実行時に作った表 {definition.Schema}.{definition.Name} の行の型が古い形です。先に行の型を移してください。");
            }else{
            }
            yield return definition;
        }
    }
    /// <summary>消していない表の行。</summary>
    internal IEnumerable<RuntimeRowRecord> ReadPortableRows(){
        var included=this.ReadPortableDefinitions().Select(static definition=>definition.ObjectId).ToHashSet();
        return this.rows.Where(row=>included.Contains(row.Key.ObjectId));
    }
    internal bool TryReadPortableRow(RuntimeRowKey key,out RuntimeRowRecord row)=>this.rows.TryGetValue(key,out row);
    /// <summary><see cref="ReadPortableCatalog"/> の定義を、空の DB に入れる。行型 DLL は、この版で作り直す。</summary>
    internal void ImportPortableCatalog(IEnumerable<RuntimeCatalogRecord> records,CancellationToken cancellation){
        using var edit=this.BeginTransaction(cancellation);
        if(this.catalog.Any()||this.rows.Any()){
            throw new InvalidOperationException("The destination runtime SQL catalog must be empty.");
        }else{
        }
        foreach(var record in records){
            cancellation.ThrowIfCancellationRequested();
            if(record.Key.Id==0){
                this.ApplyMutation(()=>this.catalog.SetStorageRow(record.Key,record));
                _=this.ReadState();
            }else{
                var definition=this.PrepareRowAssembly(DecodeDefinition(record) with{Assembly=null});
                this.ApplyMutation(()=>this.PutDefinition(definition));
            }
        }
        edit.Commit();
    }
    /// <summary><see cref="ReadPortableRows"/> の行を入れる。定義を先に入れておく。</summary>
    internal void ImportPortableRows(IEnumerable<RuntimeRowRecord> records,CancellationToken cancellation){
        using var edit=this.BeginTransaction(cancellation);
        var shapes=this.ReadPortableDefinitions().ToDictionary(static definition=>definition.ObjectId,this.GetShape);
        foreach(var record in records){
            cancellation.ThrowIfCancellationRequested();
            if(!shapes.TryGetValue(record.Key.ObjectId,out var shape)){
                throw new InvalidDataException($"実行時に作った表の行に、定義のない表の番号 {record.Key.ObjectId} があります。");
            }else{
                _=Decode(record.Payload,shape);
            }
            this.ApplyMutation(()=>{
                if(!this.rows.Add(record)){
                    throw new InvalidDataException("実行時に作った表の行の番号が重複しています。");
                }else{
                }
            });
        }
        edit.Commit();
    }

    internal void CaptureGenerationBackup(string dataDestination,Action<Predicate<string>> copyGeneration,CancellationToken cancellation){
        this.owner.CaptureRuntimeBackup(()=>{
            var persistent=this.ReadDefinitions().Where(definition=>!definition.Dropped&&definition.Assembly is not null).ToArray();
            var runtimeNames=this.BackupRowAssemblyNames(persistent);
            copyGeneration(path=>ExcludeRuntimeBackupEntry(path,runtimeNames));
            this.CopyBackupRowAssemblies(persistent,dataDestination,cancellation);
        },cancellation);
    }

    internal DatabaseBackupSnapshot PinStorageBackup(CancellationToken cancellation)=>this.owner.PinStorageBackup(cancellation);

    internal void PinStorageFiles(DatabaseBackupSnapshot snapshot,string root,Predicate<string> exclude,CancellationToken cancellation){
        var persistent=this.ReadDefinitions().Where(definition=>!definition.Dropped&&definition.Assembly is not null).ToArray();
        var runtimeNames=this.BackupRowAssemblyNames(persistent);
        var directory=snapshot.PinDirectory(root,"",path=>exclude(path)||Path.GetDirectoryName(path.AsSpan()).SequenceEqual(root)&&ExcludeRuntimeBackupEntry(path,runtimeNames),cancellation);
        foreach(var definition in persistent){
            cancellation.ThrowIfCancellationRequested();
            var assembly=definition.Assembly!;
            var published=this.PublishedRowAssemblyPath(definition.ObjectId,assembly);
            var staged=this.RowAssemblyPath(definition.ObjectId,assembly.Generation);
            var archived=this.ArchivedRowAssemblyPath(assembly.Generation,Path.GetFileName(published));
            var source=MatchesAssembly(published,assembly)?published:File.Exists(staged)?staged:archived;
            CheckBackupPath(source);
            using var validated=OpenValidatedAssembly(source,assembly);
            snapshot.PinFile(source,Path.GetFileName(published),directory);
        }
    }

    private HashSet<string> BackupRowAssemblyNames(IEnumerable<Definition> definitions)=>
        definitions.Select(definition=>Path.GetFileName(this.PublishedRowAssemblyPath(definition.ObjectId,definition.Assembly!)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool ExcludeRuntimeBackupEntry(string path,HashSet<string> runtimeNames){
        var name=Path.GetFileName(path);
        return name is "generations" or "staging"||runtimeNames.Contains(name)
            ||name.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)&&File.Exists(path)&&ReadRowAssemblyGeneration(path) is not null;
    }

    private void CopyBackupRowAssemblies(IEnumerable<Definition> definitions,string destination,CancellationToken cancellation){
        foreach(var definition in definitions){
            cancellation.ThrowIfCancellationRequested();
            var assembly=definition.Assembly!;
            var published=this.PublishedRowAssemblyPath(definition.ObjectId,assembly);
            var staged=this.RowAssemblyPath(definition.ObjectId,assembly.Generation);
            var archived=this.ArchivedRowAssemblyPath(assembly.Generation,Path.GetFileName(published));
            var source=MatchesAssembly(published,assembly)?published:File.Exists(staged)?staged:archived;
            CheckBackupPath(source);
            using var input=OpenValidatedAssembly(source,assembly);
            CopyAndFlush(Path.Combine(destination,Path.GetFileName(published)),input);
        }
    }

    private long? CaptureBackup(string destination,CancellationToken cancellationToken,bool legacyOnly=false){
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if(!Path.IsPathFullyQualified(destination)){throw new ArgumentException("Use an absolute backup directory.",nameof(destination));}
        var root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(this.RowAssemblyRoot));
        destination=Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var relative=Path.GetRelativePath(root,destination);
        if(!Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)){
            throw new IOException("The backup must be outside the source database.");
        }
        var parent=Path.GetDirectoryName(destination)??throw new IOException("The backup requires a parent directory.");
        CheckBackupPath(root);
        CheckBackupPath(parent);
        var pending=Path.Combine(parent,".runtime-backup-"+Guid.NewGuid().ToString("N"));
        var captured=false;
        var position=this.owner.CaptureRuntimeBackup(()=>{
            var definitions=this.ReadDefinitions().Where(definition=>!definition.Dropped).ToArray();
            if(legacyOnly&&definitions.All(definition=>!definition.RequiresMigration)){return;}
            if(Path.Exists(destination)){throw new IOException("The backup directory already exists.");}
            Directory.CreateDirectory(pending);
            try{
                var persistent=definitions.Where(definition=>definition.Assembly is not null).ToArray();
                var runtimeNames=this.BackupRowAssemblyNames(persistent);
                var exclude=this.owner.StorageBackupExclusions(root);
                foreach(var entry in Directory.EnumerateFileSystemEntries(root)){
                    cancellationToken.ThrowIfCancellationRequested();
                    if(ExcludeRuntimeBackupEntry(entry,runtimeNames)){continue;}
                    CopyBackupEntry(entry,Path.Join(pending,Path.GetFileName(entry.AsSpan())),exclude,cancellationToken);
                }
                this.CopyBackupRowAssemblies(persistent,pending,cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if(OperatingSystem.IsWindows()){
                    if(!MoveFileEx(WindowsFilePath(pending),WindowsFilePath(destination),8)){
                        throw new IOException("Runtime backup placement failed.",new global::System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
                    }
                }else{Directory.Move(pending,destination);}
                captured=true;
            }catch{
                try{Directory.Delete(pending,recursive:true);}
                catch(IOException){}
                catch(UnauthorizedAccessException){}
                throw;
            }
        },cancellationToken);
        return captured?position:null;
    }

    private static void CheckBackupPath(string path){
        for(string? part=path;part is not null;part=Path.GetDirectoryName(part)){
            if((File.GetAttributes(part)&FileAttributes.ReparsePoint)!=0){throw new IOException("Runtime backups do not follow filesystem links: "+part);}
        }
    }

    private static void CopyBackupEntry(string source,string target,Predicate<string> exclude,CancellationToken cancellationToken){
        cancellationToken.ThrowIfCancellationRequested();
        if(exclude(source)){return;}
        var attributes=File.GetAttributes(source);
        if((attributes&FileAttributes.ReparsePoint)!=0){throw new IOException("Runtime backups do not follow filesystem links: "+source);}
        if((attributes&FileAttributes.Directory)!=0){
            Directory.CreateDirectory(target);
            foreach(var entry in Directory.EnumerateFileSystemEntries(source)){
                CopyBackupEntry(entry,Path.Join(target,Path.GetFileName(entry.AsSpan())),exclude,cancellationToken);
            }
        }else{
            using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            CopyAndFlush(target,input);
        }
    }

    private void RequireTransaction(){var scope=this.current.Value;if(scope is null||scope.Finished||scope.RollbackOnly){throw new InvalidOperationException("An active RuntimeSql transaction is required.");}}
    private void ApplyMutation(Action action){try{action();}catch{this.current.Value!.AbortAfterWriteFailure();throw;}}
    public sealed class RuntimeSqlTransaction:IGatewayDatabaseTransaction{
        private readonly RuntimeSqlCatalog catalog;private readonly DatabaseTransaction transaction;private bool completed;private bool disposed;private bool closed;private bool rollbackOnly;
        private bool committed;
        private readonly HashSet<long> preparedAssemblies=[];
        internal RuntimeSqlTransaction(RuntimeSqlCatalog catalog,DatabaseTransaction transaction){this.catalog=catalog;this.transaction=transaction;}
        internal bool IsDisposed=>this.closed;
        internal bool Finished=>this.completed||this.disposed;
        internal bool RollbackOnly=>this.rollbackOnly;
        public bool IsRollbackOnly=>this.rollbackOnly;
        public IEnumerable<global::Seamless.Transactions.WalEntry> PrepareGatewayCommit(GatewayTransactionOwner owner){this.Check();return this.transaction.PrepareGatewayCommit(owner);}
        public void ApplyGatewayCommit(GatewayTransactionOwner owner,long lsn){this.Check();this.transaction.ApplyGatewayCommit(owner,lsn);this.committed=true;}
        public GatewayPreparedSnapshot SealGatewaySnapshot(GatewayTransactionOwner owner){this.Check();return this.transaction.SealGatewaySnapshot(owner);}
        public void CreateSavepoint(string name){this.Check();this.transaction.CreateSavepoint(name);}
        public void RollbackToSavepoint(string name){this.Check();this.transaction.RollbackToSavepoint(name);}
        public void ReleaseSavepoint(string name){this.Check();this.transaction.ReleaseSavepoint(name);}
        internal void MarkRollbackOnly(){this.Check();this.transaction.Rollback();this.rollbackOnly=true;}
        private void Check(){if(this.Finished||!ReferenceEquals(this.catalog.current.Value,this)){throw new InvalidOperationException("Runtime SQL transaction is not active in this context.");}}
        internal global::Seamless.Transactions.TransactionScope SharedScope=>this.transaction.SharedScope;
        internal Guid MetadataTransactionId=>this.transaction.MetadataTransactionId;
        internal void CommitWithMetadata(ReadOnlyMemory<byte> metadata){
            this.Check();
            if(this.rollbackOnly){throw new InvalidOperationException("Transaction is rollback-only.");}
            this.transaction.CommitWithMetadata(metadata);
            this.completed=true;this.committed=true;
        }
        public void Commit(){this.Check();if(this.rollbackOnly){throw new InvalidOperationException("Transaction is rollback-only.");}this.transaction.Commit();this.completed=true;this.committed=true;}
        public void Rollback(){this.Check();this.transaction.Rollback();this.completed=true;}
        internal void AbortAfterWriteFailure(){this.transaction.Rollback();this.rollbackOnly=true;}
        internal void TrackAssembly(long objectId)=>this.preparedAssemblies.Add(objectId);
        public void Dispose(){
            if(this.disposed){return;}
            if(!ReferenceEquals(this.catalog.current.Value,this)){throw new InvalidOperationException("Runtime SQL transaction does not belong to this context.");}
            this.disposed=true;
            try{this.transaction.Dispose();}finally{this.closed=true;this.catalog.current.Value=null;}
            if(this.committed&&this.preparedAssemblies.Count>0){this.catalog.PublishRowAssemblies(this.preparedAssemblies);}
        }
    }
    private Definition Get(string schema,string name){ValidateSchema(schema);ValidateName(name);return this.Lookup(schema,name)??throw new KeyNotFoundException("Runtime table not found.");}
    private Definition? Lookup(string schema,string name){foreach(var item in this.catalog){if(item.Key.Id==0){continue;}var definition=DecodeDefinition(item);if(!definition.Dropped&&string.Equals(definition.Schema,schema,StringComparison.OrdinalIgnoreCase)&&string.Equals(definition.Name,name,StringComparison.OrdinalIgnoreCase)){return definition;}}return null;}
    private State ReadState(){
        if(!this.catalog.TryGetValue(new(0),out var record)){
            if(this.catalog.Any()||this.rows.Any()){throw new InvalidDataException("Runtime state is missing.");}
            return new(1,1,1,0);
        }
        var payload=record.Payload;
        if(payload is null||payload.Length>4096){throw new InvalidDataException("Invalid runtime state.");}
        State state;
        if(HasFormat(payload,StateFormat)){
            if(payload.Length!=28){throw new InvalidDataException("Invalid runtime state size.");}
            state=new(1,BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(4)),BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(12)),
                BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(20)));
        }else{state=ReadLegacyJson<State>(payload);}
        if(state.Version!=1||state.NextObjectId<1||state.NextRowId<1||state.Revision<0){throw new InvalidDataException("Invalid runtime state.");}
        return state;
    }

    private void PutState(State state)=>this.catalog.SetStorageRow(new(0),EncodeState(state));
    private static RuntimeCatalogRecord EncodeState(State state){
        var payload=new byte[28];
        BinaryPrimitives.WriteInt32LittleEndian(payload,StateFormat);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(4),state.NextObjectId);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(12),state.NextRowId);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(20),state.Revision);
        return new(new(0),payload);
    }

    private void PutDefinition(Definition value)=>this.catalog.SetStorageRow(new(value.ObjectId),EncodeDefinition(value));
    private static RuntimeCatalogRecord EncodeDefinition(Definition value){
        using var stream=new MemoryStream();
        using var writer=new BinaryWriter(stream,Utf8,leaveOpen:true);
        writer.Write(DefinitionFormat);
        writer.Write(value.ObjectId);
        writer.Write(value.Schema);
        writer.Write(value.Name);
        writer.Write(value.Dropped);
        writer.Write(value.Columns.Length);
        foreach(var column in value.Columns){
            writer.Write(column.Name);
            writer.Write(column.SqlTypeName);
            writer.Write(column.IsNullable);
            writer.Write(column.IsPrimaryKey);
            writer.Write(column.Length??int.MinValue);
            writer.Write((short)(column.Precision is{} precision?precision:-1));
            writer.Write((short)(column.Scale is{} scale?scale:-1));
            WriteOptionalText(writer,column.Collation);
        }
        writer.Write(value.Assembly is not null);
        if(value.Assembly is{} assembly){
            writer.Write(assembly.Generation.ToByteArray());
            writer.Write(assembly.Sha256);
            WriteOptionalText(writer,assembly.FileName);
        }
        if(stream.Length>1024*1024){throw new InvalidOperationException("Runtime definition is too large.");}
        return new(new(value.ObjectId),stream.ToArray());
    }

    private static Definition DecodeDefinition(RuntimeCatalogRecord record){
        if(record.Key.Id<=0||record.Payload is null||record.Payload.Length>1024*1024){throw new InvalidDataException("Invalid runtime definition.");}
        try{
            var value=HasFormat(record.Payload,DefinitionFormat)
                ?ReadBinaryDefinition(record.Payload):ReadLegacyJson<Definition>(record.Payload) with{WasJson=true};
            if(value.Version!=1||value.ObjectId!=record.Key.Id){throw new InvalidDataException("Invalid runtime definition identity.");}
            ValidateSchema(value.Schema);
            ValidateName(value.Name);
            if(value.Assembly?.FileName is{} file&&!IsRegisteredFileName(value,file)){throw new InvalidOperationException("Invalid registered row assembly name.");}
            return value with{Columns=ValidateColumns(value.Columns)};
        }catch(Exception error)when(error is ArgumentException or InvalidOperationException or EndOfStreamException){
            throw new InvalidDataException("Invalid runtime definition.",error);
        }
    }
    private static Definition ReadBinaryDefinition(byte[] payload){
        using var stream=new MemoryStream(payload,writable:false);
        using var reader=new BinaryReader(stream,Utf8);
        _=reader.ReadInt32();
        var id=reader.ReadInt64();
        var schema=reader.ReadString();
        var name=reader.ReadString();
        var dropped=reader.ReadBoolean();
        var count=reader.ReadInt32();
        if(count is<1 or>MaxColumns){throw new InvalidDataException("Invalid runtime definition column count.");}
        var columns=new RuntimeSqlColumn[count];
        for(var index=0;index<count;index++){
            var column=reader.ReadString();
            var type=reader.ReadString();
            var nullable=reader.ReadBoolean();
            var primary=reader.ReadBoolean();
            var length=reader.ReadInt32();
            var precision=ReadOptionalByte(reader);
            var scale=ReadOptionalByte(reader);
            columns[index]=new(column,type,nullable,length==int.MinValue?null:length,precision,scale,primary,ReadOptionalText(reader));
        }
        var assembly=reader.ReadBoolean()?new RowAssembly(new Guid(reader.ReadBytes(16)),reader.ReadString(),ReadOptionalText(reader)):null;
        if(stream.Position!=stream.Length){throw new InvalidDataException("Unexpected bytes after runtime definition.");}
        return new(1,id,schema,name,columns,dropped,assembly);
    }
    private static bool HasFormat(byte[] payload,int format)=>payload.Length>=4&&BinaryPrimitives.ReadInt32LittleEndian(payload)==format;
    private static T ReadLegacyJson<T>(byte[] payload) where T:class{
        try{return JsonSerializer.Deserialize<T>(payload)??throw new InvalidDataException("Missing legacy runtime catalog record.");}
        catch(JsonException error){throw new InvalidDataException("Invalid legacy runtime catalog record.",error);}
    }
    private static byte? ReadOptionalByte(BinaryReader reader)=>reader.ReadInt16() switch{
        -1=>null,
        >=0 and<=byte.MaxValue and var value=>(byte)value,
        _=>throw new InvalidDataException("Invalid runtime column precision or scale.")
    };
    private static string? ReadOptionalText(BinaryReader reader)=>reader.ReadBoolean()?reader.ReadString():null;
    private static void WriteOptionalText(BinaryWriter writer,string? value){
        writer.Write(value is not null);
        if(value is not null){writer.Write(value);}
    }
    private RuntimeSqlTable Public(Definition definition)=>new(definition.ObjectId,definition.Schema,definition.Name,Array.AsReadOnly(definition.Columns.ToArray())){
        RowType=this.GetShape(definition).Type
    };

    private RuntimeSqlRowShape GetShape(Definition definition){
        lock(this.shapes){
            if(this.shapes.TryGetValue(definition.ObjectId,out var shape)&&shape.Generation==definition.Assembly?.Generation
                &&shape.Columns.AsSpan().SequenceEqual(definition.Columns)){
                if(this.current.Value is null&&OperatingSystem.IsWindows()&&definition.Assembly is{} pending
                    &&File.Exists(this.RowAssemblyPath(definition.ObjectId,pending.Generation))){
                    this.TryPublishRowAssembly(definition.ObjectId,pending);
                }
                return shape;
            }
            if(definition.Assembly is{} assembly){
                if(this.current.Value is null){this.TryPublishRowAssembly(definition.ObjectId,assembly);}
                var staged=this.RowAssemblyPath(definition.ObjectId,assembly.Generation);
                var published=this.PublishedRowAssemblyPath(definition.ObjectId,assembly);
                var path=staged;
                if(!File.Exists(staged)){
                    path=published;
                    if(assembly.FileName is{} fileName&&!MatchesAssembly(published,assembly)){
                        path=this.ArchivedRowAssemblyPath(assembly.Generation,fileName);
                    }
                }
                using var input=OpenValidatedAssembly(path,assembly);
                shape=RuntimeSqlRowShape.Load(definition.ObjectId,definition.Columns,assembly.Generation,input);
                lock(LoadedRowAssemblies){
                    if(!LoadedRowAssemblies.TryGetValue(assembly.Generation,out var references)){
                        references=[];
                        LoadedRowAssemblies.Add(assembly.Generation,references);
                    }
                    references.RemoveAll(reference=>!reference.IsAlive);
                    references.Add(shape.UnloadReference!);
                }
            }else{
                shape=new RuntimeSqlRowShape(definition.ObjectId,definition.Columns);
            }
            if(this.shapes.Count>=MaxTables&&!this.shapes.ContainsKey(definition.ObjectId)){this.shapes.Remove(this.shapes.Keys.First());}
            this.shapes[definition.ObjectId]=shape;
            return shape;
        }
    }

    private Definition PrepareRowAssembly(Definition definition){
        if(this.owner.Options.StorageMode!=DatabaseStorageMode.Memory){
            var generation=Guid.NewGuid();
            var path=this.RowAssemblyPath(definition.ObjectId,generation);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var output=new MemoryStream();
            RuntimeSqlRowShape.Save(definition.ObjectId,definition.Columns,generation,output);
            output.Position=0;
            WriteDurably(path,output,replace:false);
            output.Position=0;
            var fileName=definition.Assembly?.FileName??this.SelectRowAssemblyFileName(definition);
            definition=definition with{Assembly=new(generation,Convert.ToHexString(SHA256.HashData(output)),fileName)};
            this.current.Value!.TrackAssembly(definition.ObjectId);
        }
        _=this.GetShape(definition);
        return definition;
    }

    private string RowAssemblyPath(long objectId,Guid generation){
        var root=this.owner.Options.StorageDirectory??throw new InvalidOperationException("Runtime row assembly storage requires a database directory.");
        return Path.Combine(root,"staging",generation.ToString("N"),"Row_"+objectId+".dll");
    }
    private string PublishedRowAssemblyPath(long objectId,RowAssembly assembly)=>
        Path.Combine(this.RowAssemblyRoot,assembly.FileName??("Row_"+objectId+"."+assembly.Generation.ToString("N")+".dll"));

    private string RowAssemblyRoot=>this.owner.Options.StorageDirectory??throw new InvalidOperationException("Runtime row assembly storage requires a database directory.");

    private string ArchivedRowAssemblyPath(Guid generation,string fileName)=>
        Path.Combine(this.RowAssemblyRoot,"generations",generation.ToString("N"),fileName);

    private static string RuntimeIdFileName(Definition definition)=>
        "RuntimeRow."+definition.ObjectId.ToString(global::System.Globalization.CultureInfo.InvariantCulture)+".dll";

    private string SelectRowAssemblyFileName(Definition definition){
        var name=NativeRowAssemblyFileName(definition);
        if(name is null){return RuntimeIdFileName(definition);}
        var path=Path.Combine(this.RowAssemblyRoot,name);
        return File.Exists(path)&&ReadRowAssemblyGeneration(path) is null?RuntimeIdFileName(definition):name;
    }

    private static bool IsRegisteredFileName(Definition definition,string fileName)=>
        fileName==RuntimeIdFileName(definition)||fileName==NativeRowAssemblyFileName(definition);

    private static string? NativeRowAssemblyFileName(Definition definition){
        if(!IsPortableIdentifier(definition.Name)||definition.Schema.Length!=0&&!IsPortableIdentifier(definition.Schema)){return null;}
        var stem=definition.Schema.Length==0?definition.Name:definition.Schema+"."+definition.Name;
        if(Utf8.GetByteCount(stem)>200||stem.Equals("Database",StringComparison.OrdinalIgnoreCase)){return null;}
        return stem+".dll";
    }

    private static bool IsPortableIdentifier(string value){
        if(value.Length==0||!(char.IsLetter(value[0])||value[0]=='_')
            ||value.Any(character=>!(char.IsLetterOrDigit(character)||character=='_'))){return false;}
        var upper=value.ToUpperInvariant();
        if(upper is "CON" or "PRN" or "AUX" or "NUL"){return false;}
        return upper.Length!=4||upper[3] is <'0' or >'9'||!(upper.StartsWith("COM",StringComparison.Ordinal)||upper.StartsWith("LPT",StringComparison.Ordinal));
    }

    private static Guid? ReadRowAssemblyGeneration(string path){
        try{
            const string prefix="Seamless.RuntimeSql.Row.";
            var name=AssemblyName.GetAssemblyName(path).Name;
            return name is not null&&name.StartsWith(prefix,StringComparison.Ordinal)
                &&Guid.TryParseExact(name.AsSpan(prefix.Length),"N",out var generation)?generation:null;
        }catch(BadImageFormatException){return null;}
        catch(FileLoadException){return null;}
    }

    private static bool MatchesAssembly(string path,RowAssembly assembly){
        if(!File.Exists(path)){return false;}
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        return input.Length is >0 and <=1024*1024&&Convert.ToHexString(SHA256.HashData(input))==assembly.Sha256;
    }

    private static FileStream OpenValidatedAssembly(string path,RowAssembly assembly){
        var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        try{
            if(input.Length is <=0 or >1024*1024||!Convert.ToHexString(SHA256.HashData(input)).Equals(assembly.Sha256,StringComparison.Ordinal)){
                throw new InvalidDataException("The runtime row assembly does not match its registered hash.");
            }
            input.Position=0;
            return input;
        }catch{
            input.Dispose();
            throw;
        }
    }

    private void PublishRowAssemblies(IEnumerable<long> objectIds){
        using var scope=this.owner.BeginReadSession();
        lock(this.shapes){
            foreach(var objectId in objectIds){
                if(!this.catalog.TryGetValue(new(objectId),out var record)){continue;}
                var definition=DecodeDefinition(record);
                if(definition.Assembly is not{} assembly){continue;}
                if(!definition.Dropped){this.TryPublishRowAssembly(objectId,assembly);continue;}
                this.shapes.Remove(objectId);
                if(assembly.FileName is{} name&&this.catalog.Where(item=>item.Key.Id!=0&&item.Key.Id!=objectId)
                    .Select(DecodeDefinition).Any(other=>!other.Dropped&&string.Equals(other.Assembly?.FileName,name,StringComparison.OrdinalIgnoreCase))){continue;}
                this.TryPublishRowAssembly(objectId,assembly,dropped:true);
            }
        }
    }

    private void TryPublishRowAssembly(long objectId,RowAssembly assembly,bool dropped=false){
        try{this.PublishRowAssembly(objectId,assembly,dropped);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){
            // DDLはすでに確定済み。配置のI/Oエラーでは復旧元を残し、次の読み込みで検証する。
            global::System.Diagnostics.Trace.TraceWarning("Runtime row assembly placement for object {0}, generation {1} is pending: {2}",objectId,assembly.Generation,error.Message);
        }
    }

    private void PublishRowAssembly(long objectId,RowAssembly assembly,bool dropped){
        var staged=this.RowAssemblyPath(objectId,assembly.Generation);
        var published=this.PublishedRowAssemblyPath(objectId,assembly);
        if(dropped){
            if(File.Exists(published)){this.ArchiveRowAssembly(published);File.Delete(published);}
            return;
        }
        this.RowPublicationProbe?.Invoke(RuntimeRowPublicationPhase.AfterCommit,assembly.Generation);
        if(!MatchesAssembly(published,assembly)){
            using var input=OpenValidatedAssembly(staged,assembly);
            var exists=File.Exists(published);
            if(exists&&ReadRowAssemblyGeneration(published)!=assembly.Generation){this.ArchiveRowAssembly(published);}
            WriteDurably(published,input,replace:exists);
        }
        using(var validated=OpenValidatedAssembly(published,assembly)){}
        this.RowPublicationProbe?.Invoke(RuntimeRowPublicationPhase.AtDatabaseRoot,assembly.Generation);
        if(!OperatingSystem.IsWindows()){return;}
        var registration=this.ArchivedRowAssemblyPath(assembly.Generation,"published.ref");
        Directory.CreateDirectory(Path.GetDirectoryName(registration)!);
        var bytes=Utf8.GetBytes(objectId.ToString(global::System.Globalization.CultureInfo.InvariantCulture)+"\n"+Path.GetFileName(published)+"\n"+assembly.Sha256+"\n");
        if(!File.Exists(registration)||new FileInfo(registration).Length!=bytes.Length
            ||!File.ReadAllBytes(registration).AsSpan().SequenceEqual(bytes)){
            using var placement=new MemoryStream(bytes,writable:false);
            WriteDurably(registration,placement,replace:true);
        }
        this.RowPublicationProbe?.Invoke(RuntimeRowPublicationPhase.RegistrationDurable,assembly.Generation);
        if(File.Exists(staged)){File.Delete(staged);}
    }

    private void ArchiveRowAssembly(string published){
        var generation=ReadRowAssemblyGeneration(published)??throw new IOException("The runtime row assembly path is occupied by an unrelated file.");
        var fileName=Path.GetFileName(published);
        var archived=this.ArchivedRowAssemblyPath(generation,fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(archived)!);
        using var input=new FileStream(published,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        var hash=Convert.ToHexString(SHA256.HashData(input));
        if(!File.Exists(archived)){
            input.Position=0;
            WriteDurably(archived,input,replace:false);
        }else if(!MatchesAssembly(archived,new(generation,hash))){
            throw new IOException("The retained runtime row assembly differs from the original.");
        }
        var marker=this.ArchivedRowAssemblyPath(generation,"archived.ref");
        if(!File.Exists(marker)){
            using var registration=new MemoryStream(Utf8.GetBytes(fileName+"\n"+hash+"\n"),writable:false);
            WriteDurably(marker,registration,replace:false);
        }
    }

    // The owner holds store maintenance and has checkpointed the catalog before collecting.
    internal void CollectRetiredRowAssemblies(){
        var root=Path.Combine(this.RowAssemblyRoot,"generations");
        if(!Directory.Exists(root)){return;}
        var active=this.ReadDefinitions().Where(definition=>!definition.Dropped&&definition.Assembly is not null)
            .Select(definition=>definition.Assembly!.Generation).ToHashSet();
        lock(LoadedRowAssemblies){
            foreach(var generation in LoadedRowAssemblies.Keys.ToArray()){
                var references=LoadedRowAssemblies[generation];
                references.RemoveAll(reference=>!reference.IsAlive);
                if(references.Count==0){LoadedRowAssemblies.Remove(generation);}
                else{active.Add(generation);}
            }
        }
        try{
            CheckBackupPath(root);
            foreach(var directory in Directory.EnumerateDirectories(root)){
                if(!Guid.TryParseExact(Path.GetFileName(directory),"N",out var generation)||active.Contains(generation)){continue;}
                try{
                    CheckBackupPath(directory);
                    var marker=Path.Combine(directory,"archived.ref");
                    var publishedMarker=Path.Combine(directory,"published.ref");
                    var fromArchive=File.Exists(marker);
                    var evidence=fromArchive?marker:publishedMarker;
                    if(!File.Exists(evidence)){continue;}
                    CheckBackupPath(evidence);
                    if(new FileInfo(evidence).Length>512){continue;}
                    var lines=File.ReadAllLines(evidence,Utf8);
                    var nameIndex=fromArchive?0:1;
                    if(lines.Length!=nameIndex+2){continue;}
                    var fileName=lines[nameIndex];
                    if(Path.GetFileName(fileName)!=fileName||!fileName.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)){continue;}
                    var archived=Path.Combine(directory,fileName);
                    if(!File.Exists(archived)){continue;}
                    CheckBackupPath(archived);
                    var registration=new RowAssembly(generation,lines[nameIndex+1]);
                    if(ReadRowAssemblyGeneration(archived)!=generation||!MatchesAssembly(archived,registration)){continue;}
                    var staging=Path.Combine(this.RowAssemblyRoot,"staging",generation.ToString("N"));
                    if(Directory.Exists(staging)){
                        CheckBackupPath(staging);
                        foreach(var staged in Directory.EnumerateFiles(staging,"Row_*.dll")){
                            CheckBackupPath(staged);
                            if(MatchesAssembly(staged,registration)){File.Delete(staged);}
                        }
                    }
                    File.Delete(archived);
                    if(fromArchive){File.Delete(marker);}
                    if(File.Exists(publishedMarker)){CheckBackupPath(publishedMarker);File.Delete(publishedMarker);}
                    if(!Directory.EnumerateFileSystemEntries(directory).Any()){Directory.Delete(directory);}
                }catch(Exception error)when(error is IOException or UnauthorizedAccessException or DecoderFallbackException){
                    global::System.Diagnostics.Trace.TraceWarning("Runtime row assembly retirement for {0} is pending: {1}",generation,error.Message);
                }
            }
        }catch(Exception error)when(error is IOException or UnauthorizedAccessException){
            global::System.Diagnostics.Trace.TraceWarning("Runtime row assembly retirement is pending: {0}",error.Message);
        }
    }

    private static void CopyAndFlush(string path,Stream input){
        using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
    }

    private static string WindowsFilePath(string path){
        path=Path.GetFullPath(path);
        if(path.StartsWith(@"\\?\",StringComparison.Ordinal)){return path;}
        if(path.StartsWith(@"\\",StringComparison.Ordinal)){return @"\\?\UNC\"+path[2..];}
        return @"\\?\"+path;
    }

    private static void WriteDurably(string path,Stream input,bool replace){
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            CopyAndFlush(temporary,input);
            if(OperatingSystem.IsWindows()){
                const uint writeThrough=8,replaceExisting=1;
                if(!MoveFileEx(WindowsFilePath(temporary),WindowsFilePath(path),writeThrough|(replace?replaceExisting:0u))){
                    throw new IOException("Runtime row assembly placement failed.",new global::System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
                }
            }else{
                File.Move(temporary,path,overwrite:replace);
            }
        }finally{
            File.Delete(temporary);
        }
    }

    [DllImport("kernel32.dll",EntryPoint="MoveFileExW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFile,string newFile,uint flags);
    private static void ValidateSchema(string schema){ArgumentNullException.ThrowIfNull(schema);if(schema.Length>0){ValidateName(schema);}}
    private static void ValidateName(string name){if(string.IsNullOrWhiteSpace(name)||name.Length>128||name.Contains('\0')){throw new ArgumentException("Invalid SQL identifier.");}}
    private static RuntimeSqlColumn[] ValidateColumns(IReadOnlyList<RuntimeSqlColumn> columns){
        ArgumentNullException.ThrowIfNull(columns);if(columns.Count is <1 or >MaxColumns){throw new InvalidOperationException("Runtime column count is outside the supported limit.");}
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var result=new RuntimeSqlColumn[columns.Count];
        for(var i=0;i<columns.Count;i++){var c=columns[i]??throw new ArgumentException("Null column.");ValidateName(c.Name);if(!names.Add(c.Name)){throw new InvalidOperationException("Duplicate column name.");}var type=c.SqlTypeName?.ToLowerInvariant();
            switch(type){
                case "int":case "bigint":case "bit":if(c.Length is not null||c.Precision is not null||c.Scale is not null){throw new InvalidOperationException("Invalid type attributes.");}break;
                case "nvarchar":case "varbinary":var max=type=="nvarchar"?4000:8000;if(c.Length is null||c.Length is 0 or < -1||c.Length>max||c.Precision is not null||c.Scale is not null){throw new InvalidOperationException("Invalid type length.");}if(c.IsPrimaryKey){throw new InvalidOperationException("Character and binary primary keys are not supported.");}break;
                case "decimal":if(c.Length is not null||c.Precision is null or 0 or >28||c.Scale is null||c.Scale>c.Precision){throw new InvalidOperationException("Invalid decimal type.");}break;
                default:throw new InvalidOperationException("Unsupported runtime SQL type.");
            }
            if(c.Collation is not null&&(type!="nvarchar"||c.Collation.ToUpperInvariant() is not ("SQL_LATIN1_GENERAL_CP1_CI_AS" or "JAPANESE_CI_AS" or "LATIN1_GENERAL_100_CI_AS" or "LATIN1_GENERAL_BIN2" or "LATIN1_GENERAL_100_BIN2" or "LATIN1_GENERAL_100_BIN2_UTF8"))){throw new InvalidOperationException("Unsupported column collation.");}
            if(c.IsPrimaryKey&&c.IsNullable){throw new InvalidOperationException("Primary key columns cannot be nullable.");}result[i]=c with{SqlTypeName=type!};
        }return result;
    }
    private void ValidatePrimaryKey(Definition table,RuntimeSqlRowShape shape,object record,long? excluded){
        if(shape.KeyOrdinals.Length==0){return;}
        foreach(var row in this.rows){
            if(row.Key.ObjectId!=table.ObjectId||row.Key.RowId==excluded){continue;}
            var existing=Decode(row.Payload,shape);
            var match=true;
            foreach(var index in shape.KeyOrdinals){
                if(!Equals(shape.Read(existing,index),shape.Read(record,index))){match=false;break;}
            }
            if(match){throw new InvalidOperationException("Duplicate primary key.");}
        }
    }
    private static object CreateRecord(RuntimeSqlRowShape shape,IReadOnlyList<object?> values){
        ArgumentNullException.ThrowIfNull(values);
        if(values.Count!=shape.Columns.Length){throw new ArgumentException("Row column count differs from schema.");}
        var record=shape.Create();
        for(var index=0;index<values.Count;index++){
            var value=values[index];
            if(value is null or DBNull){
                if(!shape.Columns[index].IsNullable){throw new InvalidOperationException("NULL is not allowed.");}
                continue;
            }
            if(!shape.ValueTypes[index].IsInstanceOfType(value)){throw new InvalidOperationException("Value type does not match runtime SQL type.");}
            shape.Write(record,index,value);
        }
        return record;
    }
    private static object CreateRecordFromText(RuntimeSqlRowShape shape,IReadOnlyList<string?> values){
        ArgumentNullException.ThrowIfNull(values);
        if(values.Count!=shape.Columns.Length){throw new ArgumentException("Row column count differs from schema.");}
        var record=shape.Create();
        for(var index=0;index<values.Count;index++){
            var column=shape.Columns[index];
            if(values[index] is not{} text){
                if(!column.IsNullable){throw new InvalidOperationException("NULL is not allowed: "+column.Name+".");}
                continue;
            }
            try{shape.WriteText(record,index,text);}
            catch(Exception error)when(error is FormatException or OverflowException){
                throw new InvalidOperationException("Text for column "+column.Name+" cannot be converted to "+column.SqlTypeName+".",error);
            }
        }
        return record;
    }
    private static byte[] Encode(object record,RuntimeSqlRowShape shape){
        var columns=shape.Columns;
        long length=8;var textBytes=new int[columns.Length];
        for(var i=0;i<columns.Length;i++){var value=shape.Read(record,i);var column=columns[i];length++;if(value is null){if(!column.IsNullable){throw new InvalidOperationException("NULL is not allowed.");}continue;}
            switch(column.SqlTypeName){
                case "int" when value is int:length+=4;break;case "bigint" when value is long:length+=8;break;case "bit" when value is bool:length++;break;
                case "decimal" when value is decimal number:ValidateDecimal(number,column);length+=16;break;
                case "nvarchar" when value is string text:if(column.Length!=-1&&text.Length>column.Length){throw new InvalidOperationException("String truncation.");}textBytes[i]=Utf8.GetByteCount(text);length+=4L+textBytes[i];break;
                case "varbinary" when value is byte[] binary:if(column.Length!=-1&&binary.Length>column.Length){throw new InvalidOperationException("Binary truncation.");}length+=4L+binary.Length;break;
                default:throw new InvalidOperationException("Value type does not match runtime SQL type.");
            }if(length>MaxPayload){throw new InvalidOperationException("Runtime row exceeds 16 MiB.");}
        }
        using var stream=new MemoryStream(checked((int)length));using var writer=new BinaryWriter(stream,Utf8,true);writer.Write(1);writer.Write(columns.Length);
        for(var i=0;i<columns.Length;i++){var value=shape.Read(record,i);if(value is null){writer.Write((byte)0);continue;}writer.Write((byte)1);switch(columns[i].SqlTypeName){case "int":writer.Write((int)value);break;case "bigint":writer.Write((long)value);break;case "bit":writer.Write((byte)((bool)value?1:0));break;case "decimal":writer.Write((decimal)value);break;case "nvarchar":var bytes=Utf8.GetBytes((string)value);writer.Write(bytes.Length);writer.Write(bytes);break;case "varbinary":var binary=(byte[])value;writer.Write(binary.Length);writer.Write(binary);break;}}
        return stream.ToArray();
    }
    private static object Decode(byte[] payload,RuntimeSqlRowShape shape){
        var columns=shape.Columns;
        if(payload is null||payload.Length>MaxPayload){throw new InvalidDataException("Invalid runtime row length.");}
        try{using var stream=new MemoryStream(payload,false);using var reader=new BinaryReader(stream,Utf8,true);if(reader.ReadInt32()!=1){throw new InvalidDataException("Unknown runtime row format.");}var count=reader.ReadInt32();if(count<1||count>columns.Length){throw new InvalidDataException("Invalid runtime row column count.");}var result=shape.Create();
            for(var i=0;i<count;i++){var tag=reader.ReadByte();if(tag==0){if(!columns[i].IsNullable){throw new InvalidDataException("Unexpected NULL.");}continue;}if(tag!=1){throw new InvalidDataException("Invalid runtime row tag.");}
                shape.Write(result,i,columns[i].SqlTypeName switch{"int"=>reader.ReadInt32(),"bigint"=>reader.ReadInt64(),"bit"=>ReadBit(reader),"decimal"=>reader.ReadDecimal(),"nvarchar"=>Utf8.GetString(ReadBytes(reader,stream)),"varbinary"=>ReadBytes(reader,stream),_=>throw new InvalidDataException("Unsupported stored SQL type.")});}
            for(var i=count;i<columns.Length;i++){if(!columns[i].IsNullable){throw new InvalidDataException("Missing non-null column.");}}if(stream.Position!=stream.Length){throw new InvalidDataException("Trailing runtime row data.");}
            _ = Encode(result,shape);return result;
        }catch(Exception e)when(e is EndOfStreamException or DecoderFallbackException or ArgumentException or OverflowException or InvalidOperationException){throw new InvalidDataException("Malformed runtime row.",e);}
    }
    private static bool ReadBit(BinaryReader reader)=>reader.ReadByte() switch{0=>false,1=>true,_=>throw new InvalidDataException("Invalid bit value.")};
    private static byte[] ReadBytes(BinaryReader reader,Stream stream){var length=reader.ReadInt32();if(length<0||length>MaxPayload||length>stream.Length-stream.Position){throw new InvalidDataException("Invalid value length.");}var bytes=reader.ReadBytes(length);if(bytes.Length!=length){throw new EndOfStreamException();}return bytes;}
    private static void ValidateDecimal(decimal value,RuntimeSqlColumn column){var scale=column.Scale!.Value;if(decimal.Round(value,scale)!=value){throw new InvalidOperationException("Decimal scale conversion would round.");}var integerDigits=column.Precision!.Value-scale;decimal limit=1;for(var i=0;i<integerDigits;i++){limit*=10;}if(decimal.Abs(value)>=limit){throw new InvalidOperationException("Decimal precision overflow.");}}
}

internal sealed class RuntimeSqlRowShape{
    private readonly Func<object> create;
    private readonly Func<object,object?>[] readers;
    private readonly Action<object,object?>[] writers;
    private readonly Lazy<Action<object,string>[]> textWriters;
    private readonly AssemblyLoadContext? loadContext;
    internal RuntimeSqlColumn[] Columns{get;}
    internal Type[] ValueTypes{get;}
    internal int[] KeyOrdinals{get;}
    internal Type Type{get;}
    internal Guid? Generation{get;}
    internal WeakReference? UnloadReference{get;}

    internal RuntimeSqlRowShape(long objectId,RuntimeSqlColumn[] columns):
        this(columns,CreateTransient(objectId,columns),null,null){}

    private RuntimeSqlRowShape(RuntimeSqlColumn[] columns,Type type,Guid? generation,AssemblyLoadContext? loadContext){
        this.Columns=columns;
        this.ValueTypes=columns.Select(ValueType).ToArray();
        this.KeyOrdinals=global::System.Linq.Enumerable.Range(0,columns.Length).Where(index=>columns[index].IsPrimaryKey).ToArray();
        this.Type=type;
        this.Generation=generation;
        this.create=Expression.Lambda<Func<object>>(Expression.New(this.Type)).Compile();
        this.readers=new Func<object,object?>[columns.Length];
        this.writers=new Action<object,object?>[columns.Length];
        this.textWriters=new(this.CreateTextWriters);
        var row=Expression.Parameter(typeof(object));
        var value=Expression.Parameter(typeof(object));
        for(var index=0;index<columns.Length;index++){
            var property=this.Type.GetProperty(columns[index].Name);
            if(property is null||property.PropertyType!=PropertyType(columns[index])||property.GetMethod is null||property.SetMethod is null){
                throw new InvalidDataException("The runtime row assembly does not match its column definition.");
            }
            var member=Expression.Property(Expression.Convert(row,this.Type),property);
            this.readers[index]=Expression.Lambda<Func<object,object?>>(Expression.Convert(member,typeof(object)),row).Compile();
            this.writers[index]=Expression.Lambda<Action<object,object?>>(Expression.Call(Expression.Convert(row,this.Type),property.SetMethod!,Expression.Convert(value,property.PropertyType)),row,value).Compile();
        }
        this.loadContext=loadContext;
        if(loadContext is not null){this.UnloadReference=new(loadContext,trackResurrection:true);}
    }

    ~RuntimeSqlRowShape()=>this.loadContext?.Unload();

    private static Type CreateTransient(long objectId,RuntimeSqlColumn[] columns){
        var name=RowAssemblyName(Guid.NewGuid());
        return DefineRow(AssemblyBuilder.DefineDynamicAssembly(name,AssemblyBuilderAccess.RunAndCollect),name,objectId,columns);
    }

    internal static void Save(long objectId,RuntimeSqlColumn[] columns,Guid generation,Stream output){
        var name=RowAssemblyName(generation);
        var assembly=new PersistedAssemblyBuilder(name,typeof(object).Assembly);
        _=DefineRow(assembly,name,objectId,columns);
        assembly.Save(output);
    }

    internal static RuntimeSqlRowShape Load(long objectId,RuntimeSqlColumn[] columns,Guid generation,Stream input){
        var context=new AssemblyLoadContext(null,isCollectible:true);
        try{
            var assembly=context.LoadFromStream(input);
            if(assembly.GetName().Name!=RowAssemblyName(generation).Name){throw new InvalidDataException("Unexpected runtime row assembly identity.");}
            var type=assembly.GetType("Row_"+objectId)??throw new InvalidDataException("Runtime row type is missing.");
            return new(columns,type,generation,context);
        }catch{
            context.Unload();
            throw;
        }
    }

    private static AssemblyName RowAssemblyName(Guid generation)=>new("Seamless.RuntimeSql.Row."+generation.ToString("N"));

    private static Type DefineRow(AssemblyBuilder assembly,AssemblyName name,long objectId,RuntimeSqlColumn[] columns){
        var builder=assembly.DefineDynamicModule(name.Name!).DefineType("Row_"+objectId,TypeAttributes.Public|TypeAttributes.Sealed);
        builder.DefineDefaultConstructor(MethodAttributes.Public);
        for(var index=0;index<columns.Length;index++){
            DefineProperty(builder,columns[index],index);
        }
        return builder.CreateType()!;
    }

    private static Type PropertyType(RuntimeSqlColumn column){
        var type=ValueType(column);
        if(column.IsNullable&&type.IsValueType){return typeof(Nullable<>).MakeGenericType(type);}
        return type;
    }

    private static Type ValueType(RuntimeSqlColumn column)=>column.SqlTypeName switch{
        "int"=>typeof(int),"bigint"=>typeof(long),"bit"=>typeof(bool),"decimal"=>typeof(decimal),
        "nvarchar"=>typeof(string),"varbinary"=>typeof(byte[]),_=>throw new InvalidDataException("Unsupported stored SQL type.")
    };

    internal static bool ReadNullability(PropertyInfo property,bool storedNullable,NullabilityInfoContext nullability){
        if(property.PropertyType.IsValueType){return Nullable.GetUnderlyingType(property.PropertyType) is not null;}
        return nullability.Create(property).ReadState switch{
            NullabilityState.Nullable=>true,
            NullabilityState.NotNull=>false,
            _=>storedNullable // 以前の行型DLLには参照型のNULL注釈がない。
        };
    }

    private static void DefineProperty(TypeBuilder builder,RuntimeSqlColumn column,int ordinal){
        var type=PropertyType(column);
        const MethodAttributes access=MethodAttributes.Public|MethodAttributes.SpecialName|MethodAttributes.HideBySig;
        var field=builder.DefineField("_"+ordinal,type,FieldAttributes.Private);
        var property=builder.DefineProperty(column.Name,PropertyAttributes.None,type,Type.EmptyTypes);
        if(!type.IsValueType){
            var attribute=typeof(global::System.Runtime.CompilerServices.NullableAttribute).GetConstructor([typeof(byte)])!;
            property.SetCustomAttribute(new CustomAttributeBuilder(attribute,[(byte)(column.IsNullable?2:1)]));
        }
        var getter=builder.DefineMethod("get_"+ordinal,access,type,Type.EmptyTypes);
        var il=getter.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld,field);
        il.Emit(OpCodes.Ret);
        var setter=builder.DefineMethod("set_"+ordinal,access,typeof(void),[type]);
        il=setter.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld,field);
        il.Emit(OpCodes.Ret);
        property.SetGetMethod(getter);
        property.SetSetMethod(setter);

        var parse=builder.DefineMethod("ParseText_"+ordinal,MethodAttributes.Public|MethodAttributes.Static|MethodAttributes.HideBySig,type,[typeof(string)]);
        var parseIl=parse.GetILGenerator();
        var valueType=ValueType(column);
        parseIl.Emit(OpCodes.Ldarg_0);
        var (method,usesCulture)=TextParser(valueType);
        if(usesCulture){parseIl.Emit(OpCodes.Call,typeof(CultureInfo).GetProperty(nameof(CultureInfo.InvariantCulture))!.GetMethod!);}
        if(method is not null){parseIl.Emit(OpCodes.Call,method);}
        if(type!=valueType){parseIl.Emit(OpCodes.Newobj,type.GetConstructor([valueType])!);}
        parseIl.Emit(OpCodes.Ret);
    }

    private static (MethodInfo? Method,bool UsesCulture) TextParser(Type type){
        if(type==typeof(string)){return (null,false);}
        if(type==typeof(byte[])){return (typeof(Convert).GetMethod(nameof(Convert.FromBase64String),[typeof(string)]),false);}
        if(type==typeof(bool)){return (type.GetMethod(nameof(bool.Parse),[typeof(string)]),false);}
        return (type.GetMethod(nameof(int.Parse),[typeof(string),typeof(IFormatProvider)]),true);
    }

    private Action<object,string>[] CreateTextWriters(){
        var actions=new Action<object,string>[this.Columns.Length];
        var row=Expression.Parameter(typeof(object));
        var text=Expression.Parameter(typeof(string));
        for(var index=0;index<actions.Length;index++){
            var property=this.Type.GetProperty(this.Columns[index].Name)!;
            Expression value;
            if(this.Type.GetMethod("ParseText_"+index) is{} parse){value=Expression.Call(parse,text);}
            else{
                // 登録済みの旧行型DLLも同じ固定書式で更新できる。
                var (method,usesCulture)=TextParser(this.ValueTypes[index]);
                value=method is null?text:usesCulture
                    ?Expression.Call(method,text,Expression.Constant(CultureInfo.InvariantCulture,typeof(IFormatProvider)))
                    :Expression.Call(method,text);
                if(value.Type!=property.PropertyType){value=Expression.Convert(value,property.PropertyType);}
            }
            var assign=Expression.Call(Expression.Convert(row,this.Type),property.SetMethod!,value);
            actions[index]=Expression.Lambda<Action<object,string>>(assign,row,text).Compile();
        }
        return actions;
    }

    internal object Create()=>this.create();
    internal object? Read(object record,int ordinal)=>this.readers[ordinal](record);
    internal void Write(object record,int ordinal,object? value)=>this.writers[ordinal](record,value);
    internal void WriteText(object record,int ordinal,string value)=>this.textWriters.Value[ordinal](record,value);
}
