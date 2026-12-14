using System.Collections;
using System.Reflection;
using System.Linq.Expressions;
using System.Text.Json;
using Seamless.Database.Rdbms;
using Seamless.Database.Query;
using Seamless.Database.Gateway.Sql;
using System.Globalization;
using Seamless.Execution;
using Seamless.Linq;
using MemoryPack;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TriggerActionType=Microsoft.SqlServer.TransactSql.ScriptDom.TriggerActionType;
using TransactionScope=Seamless.Transactions.TransactionScope;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class InProcessDatabaseAdapter:IDatabaseAdapter{
    private readonly DatabaseContainer database;
    private readonly Dictionary<string,TableBinding>tables=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Schema,string Table,string Check)> publishedChecks=[];
    private readonly List<TableMetadata>tableMetadataList=new();
    private readonly Dictionary<string,TableMetadata> procedureTables=new(StringComparer.Ordinal);
    private readonly HashSet<string>ambiguousNames=new(StringComparer.OrdinalIgnoreCase);

    public InProcessDatabaseAdapter(DatabaseContainer database,IReadOnlyList<GeneratedTableBinding>? bindings=null,DatabaseCatalog? catalog=null):this(database,bindings,catalog,null){}
    internal InProcessDatabaseAdapter(DatabaseContainer database,IReadOnlyList<GeneratedTableBinding>? bindings,DatabaseCatalog? catalog,string? authorSource){
        ArgumentNullException.ThrowIfNull(database);
        this.database=database;
        this.DatabaseName=catalog?.Name??database.DatabaseName;
        this.SourceCatalog=catalog;
        this.AuthorProcedures=authorSource is not null&&catalog is not null?AuthorProcedure.Discover(database,catalog,authorSource):[];
        var formulas=new HashSet<(string Type,string Property)>();
        if(authorSource is not null){
            foreach(var property in CSharpSyntaxTree.ParseText(authorSource).GetRoot().DescendantNodes().OfType<PropertyDeclarationSyntax>()){
                if(property.ExpressionBody is null&&property.AccessorList?.Accessors.Any(a=>a.Body is not null||a.ExpressionBody is not null)!=true){continue;}
                var ns=string.Join(".",property.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n=>n.Name.ToString()));
                var type=string.Join("+",property.Ancestors().OfType<TypeDeclarationSyntax>().Reverse().Select(t=>t.Identifier.ValueText));
                formulas.Add((ns.Length==0?type:ns+"."+type,property.Identifier.ValueText));
            }
        }
        this.InitializeTables(bindings,catalog,formulas);
    }

    public DatabaseContainer Database=>this.database;
    internal GatewayDatabaseProfile? GatewayProfile=>this.database.Options.GatewayProfile;
    internal DatabaseCatalog? SourceCatalog{get;private set;}
    internal IReadOnlyList<DatabaseRoutineDefinition> AuthorProcedures{get;}
    internal TableMetadata ProcedureTable(string path)=>this.procedureTables.TryGetValue(path,out var table)?table
        :throw new SqlQueryException("This procedure relation is unavailable.",208);
    private readonly HashSet<(int Id,string Schema,string Name)> publishedTables=[];
    internal bool IsPublishedTable(int id,string schema,string name)=>this.publishedTables.Contains((id,schema,name));
    internal IEnumerable<ColumnMetadata> AuthorFormulas(string schema,string name)=>this.tableMetadataList.Single(table=>
        table.SchemaName==schema&&table.TableName==name).Columns.Where(column=>column.IsAuthorFormula);
    internal void ApplyPersistentIdentities(GatewaySchemaCatalog schema){
        this.SourceCatalog=schema.Definition;
        this.publishedTables.Clear();
        foreach(var table in schema.Tables.Where(table=>table.CreatedBySchemaPublisher)){this.publishedTables.Add((table.Id,table.Schema,table.Name));}
        foreach(var table in this.tableMetadataList){
            var identity=schema.Tables.Single(item=>item.Schema==table.SchemaName&&item.Name==table.TableName);
            table.StableObjectId=identity.Id;
            foreach(var column in table.Columns){column.StableColumnId=column.IsAuthorFormula?identity.AuthorColumnIds![column.Name]:identity.Columns.Single(item=>item.Name==column.Name).SqlColumnId;}
        }
    }
    internal GatewayTransactionManager? GatewayTransactions{get;set;}
    internal IGatewayDatabaseTransaction BeginGatewayDatabaseTransaction(GatewayTransactionOwner owner,CancellationToken cancellationToken){
        if(this.Runtime is{} runtime){return runtime.BeginGatewayTransaction(owner,cancellationToken);}
        return this.database.BeginGatewayTransaction(owner,cancellationToken);
    }
    internal IDisposable AcquireReadSession(SessionContext? session){
        if(this.GatewayTransactions is not null){return this.GatewayTransactions.AcquireRead(session??DatabaseRegistry.CurrentSqlSession,this);}
        if(session is null){return this.database.BeginReadSession();}return session.AcquireLock(token=>this.database.BeginReadSession(token));
    }
    internal void PrepareGatewayWrite(SessionContext session)=>this.GatewayTransactions?.EnsureWrite(session,this);

    internal void TruncateGatewayTable(TableMetadata table,Action prepare){
        if(!this.tables.TryGetValue(table.IdentifierKey,out var binding)||binding.StoredObject(this.database) is not IGatewayTruncatableTable stored){
            throw new SqlQueryException("The table does not support transactional truncate.",40515);
        }
        stored.TruncateGatewayRows(prepare);
    }
    internal SqlServer.SqlServerImportedAfterTriggers.Statement? BeginTriggerStatement(string tableName,SessionContext session,
        TriggerActionType operation,IReadOnlySet<string>? setColumns,
        Func<SqlObjectName,SqlRoutine?> findRoutine,Action<TableMetadata,bool>? authorize){
        if(session.Transaction is not{} transaction||!this.tables.TryGetValue(tableName,out var table)){return null;}
        var manager=this.GatewayTransactions;
        if(manager?.IsVersioned==true&&transaction.Scope is null){throw new InvalidOperationException("A versioned Gateway write must have a transaction scope.");}
        return SqlServer.SqlServerImportedAfterTriggers.BeginStatement(this.database,transaction.Scope,table.StoragePath,table.Metadata.SchemaName,table.Metadata.TableName,
            operation,setColumns,findRoutine,manager is null?null:(target,column)=>manager.CompleteTriggerIdentity(session,this,target,column),
            authorize is null?null:mutation=>authorize(this.ProcedureTable(mutation.Target.Schema+"."+mutation.Target.Name),mutation.Keys.Length==0),
            table.BindAuthoredTrigger(this.database,table.Path,operation));
    }
    private void CaptureLegacyTriggerChange(TableBinding binding,object? inserted,object? deleted){
        if(inserted is not null&&binding.CapturesNormalizedWrites){return;}
        SqlServer.SqlServerImportedAfterTriggers.CaptureLegacyGatewayRow(this.database,binding.StoragePath,inserted,deleted);
    }
    public string DatabaseName{get;}

    private IReadOnlyList<DatabaseViewDefinition>views=[];
    private IReadOnlyList<DatabaseRoutineDefinition>routines=[];
    public IReadOnlyList<TableMetadata>GetTables()=>this.EnumerateTables().ToArray();
    internal IReadOnlyList<TableMetadata> GenerationTableMetadata=>this.tableMetadataList;
    internal IEnumerable<TableMetadata> EnumerateTables(){
        using var read=this.GatewayTransactions?.AcquireRead(DatabaseRegistry.CurrentSqlSession,this);
        foreach(var table in this.tableMetadataList){yield return table;}
        if(this.Runtime is{} runtime){
            foreach(var table in runtime.Tables){yield return RuntimeMetadata(table);}
        }
    }
    public IReadOnlyList<DatabaseViewDefinition>GetViews()=>this.views;
    internal void SetViews(IReadOnlyList<DatabaseViewDefinition>views){this.views=views;}
    public IReadOnlyList<DatabaseRoutineDefinition>GetRoutines()=>this.routines;
    internal void SetRoutines(IReadOnlyList<DatabaseRoutineDefinition>routines){this.routines=routines;}

    public TableMetadata? FindTable(string name){
        using var read=this.GatewayTransactions?.AcquireRead(DatabaseRegistry.CurrentSqlSession,this);
        var dynamic=this.FindRuntime(name);if(dynamic is not null){return RuntimeMetadata(dynamic);}
        if(this.ambiguousNames.Contains(name)){throw new InvalidOperationException($"Ambiguous relation name '{name}'. Use a quoted schema and table name.");}
        if(this.tables.TryGetValue(name,out var binding)){
            return binding.Metadata;
        }else{
            return null;
        }
    }

    public QueryResult ExecuteSelect(string tableName,IReadOnlyList<string>? columnNames,Func<object,bool>? predicate,SessionContext session)
        =>this.ExecuteSelect(tableName,columnNames,predicate,session,false);

    internal QueryResult ExecuteSqlSource(string tableName,SessionContext session)=>this.ExecuteSelect(tableName,null,null,session,true);
    internal long? ReadKnownRowCount(string tableName)=>this.tables.TryGetValue(tableName,out var binding)
        &&binding.StoredObject(this.database) is IKnownSnapshotRowCount table?table.ReadKnownRowCount():null;
    internal bool 存在判定のストア条件と一致するか(string 表名,整数存在判定校正 校正)=>this.tables.TryGetValue(表名,out var 対応する表)
        &&対応する表.StoredObject(this.database) is IKnownSnapshotRowCount 表&&表.存在判定のストア条件と一致するか(校正);

    private QueryResult ExecuteSelect(string tableName,IReadOnlyList<string>? columnNames,Func<object,bool>? predicate,SessionContext session,bool hideUnsupported){
        using var lookup=this.GatewayTransactions?.AcquireRead(session,this);
        var dynamic=this.FindRuntime(tableName);if(dynamic is not null){return this.SelectRuntime(dynamic,columnNames,predicate,session);}
        if(!this.tables.TryGetValue(tableName,out var binding)){
            throw new InvalidOperationException($"Table '{tableName}' not found in database '{this.DatabaseName}'.");
        }else{
        }

        var selectedColumns=new List<ColumnMetadata>();
        var columnExtractors=new List<Func<object,object?>>();
        if(columnNames is null||columnNames.Count==0||(columnNames.Count==1&&columnNames[0]=="*")){
            for(var i=0;i<binding.Metadata.Columns.Count;i++){
                var col=binding.Metadata.Columns[i];
                selectedColumns.Add(col);
                columnExtractors.Add(hideUnsupported&&col.IsSqlUnsupported?static _=>null:binding.ColumnGetters[i]);
            }
        }else{
            foreach(var colName in columnNames){
                var foundIndex=-1;
                for(var i=0;i<binding.Metadata.Columns.Count;i++){
                    if(string.Equals(binding.Metadata.Columns[i].Name,colName,StringComparison.OrdinalIgnoreCase)){
                        foundIndex=i;
                        break;
                    }else{
                    }
                }
                if(foundIndex>=0){
                    selectedColumns.Add(binding.Metadata.Columns[foundIndex]);
                    columnExtractors.Add(binding.ColumnGetters[foundIndex]);
                }else{
                    throw new InvalidOperationException($"Column '{colName}' not found in table '{tableName}'.");
                }
            }
        }

        return new QueryResult(selectedColumns,ReadRows(),-1);
        IEnumerable<object?[]> ReadRows(){
            using var read=this.GatewayTransactions?.AcquireRead(session,this);
            foreach(var item in binding.GetRows(this.database)){
                if(predicate is not null&&!predicate(item)){continue;}
                var values=new object?[selectedColumns.Count];
                for(var i=0;i<values.Length;i++){values[i]=NormalizeValue(columnExtractors[i](item));}
                yield return values;
            }
        }
    }

    public int ExecuteInsert(string tableName,IReadOnlyDictionary<string,object?>values,SessionContext session){
        session.CancellationToken.ThrowIfCancellationRequested();
        this.PrepareGatewayWrite(session);
        var dynamic=this.FindRuntime(tableName);if(dynamic is not null){this.Runtime!.InsertRow(dynamic.Schema,dynamic.Name,RuntimeValues(dynamic,values));return 1;}
        if(!this.tables.TryGetValue(tableName,out var binding)){
            throw new InvalidOperationException($"Table '{tableName}' not found in database '{this.DatabaseName}'.");
        }else{
        }
        values=this.GatewayTransactions?.CompleteInsert(session,this,binding.Metadata,values)
            ??CompletePublishedInsertDefaults(binding.Metadata,values);
        var record=binding.CreateRecord(this.database,binding.MapValues(values));
        binding.InsertRecord(this.database,record);
        this.CaptureLegacyTriggerChange(binding,record,null);
        return 1;
    }

    public int ExecuteUpdate(string tableName,IReadOnlyDictionary<string,object?>values,Func<object,bool>? predicate,SessionContext session){
        this.PrepareGatewayWrite(session);
        var dynamic=this.FindRuntime(tableName);if(dynamic is not null){return this.UpdateRuntime(dynamic,values.ToDictionary(p=>p.Key,p=>(Func<object,object?>)(_=>p.Value),StringComparer.OrdinalIgnoreCase),predicate,session);}
        if(!this.tables.TryGetValue(tableName,out var binding)){
            throw new InvalidOperationException($"Table '{tableName}' not found in database '{this.DatabaseName}'.");
        }else{
        }
        using var scope=new ExecutionScope();
        using var targetRows=scope.Query(binding.GetRows(this.database).Cast<object>()).Where(row=>predicate is null||predicate(row)).Select(binding.Encode).ToStorage();

        var count=0;
        foreach(var encoded in targetRows){
            var oldRow=binding.Decode(encoded);
            var updatedRow=binding.UpdateRecord(oldRow,binding.MapValues(values));
            binding.SetOrUpdateRecord(this.database,oldRow,updatedRow);
            this.CaptureLegacyTriggerChange(binding,updatedRow,oldRow);
            count++;
        }
        return count;
    }

    public int ExecuteDelete(string tableName,Func<object,bool>? predicate,SessionContext session){
        this.PrepareGatewayWrite(session);
        var dynamic=this.FindRuntime(tableName);if(dynamic is not null){return this.DeleteRuntime(dynamic,predicate,session);}
        if(!this.tables.TryGetValue(tableName,out var binding)){
            throw new InvalidOperationException($"Table '{tableName}' not found in database '{this.DatabaseName}'.");
        }else{
        }
        using var scope=new ExecutionScope();
        using var targetRows=scope.Query(binding.GetRows(this.database).Cast<object>()).Where(row=>predicate is null||predicate(row)).Select(binding.Encode).ToStorage();

        var count=0;
        foreach(var encoded in targetRows){
            var row=binding.Decode(encoded);
            binding.RemoveRecord(this.database,row);
            this.CaptureLegacyTriggerChange(binding,null,row);
            count++;
        }
        return count;
    }

    public object? GetRecordValue(string table,string column,object row){var dynamic=this.FindRuntime(table);if(dynamic is not null){var runtimeIndex=Index(dynamic,column);return ((RuntimeSqlRow)row).GetValue(runtimeIndex);}var binding=this.tables[table];var index=binding.Metadata.Columns.ToList().FindIndex(c=>c.Name.Equals(column,StringComparison.OrdinalIgnoreCase));if(index<0){throw new InvalidOperationException("Column mapping is missing.");}return NormalizeValue(binding.ColumnGetters[index](row));}
    public int ExecuteUpdateExpressions(string table,IReadOnlyDictionary<string,Func<object,object?>> values,Func<object,bool>? predicate,SessionContext session){
        this.PrepareGatewayWrite(session);
        var dynamic=this.FindRuntime(table);if(dynamic is not null){return this.UpdateRuntime(dynamic,values,predicate,session);}
        var binding=this.tables[table];using var scope=new ExecutionScope(new(){CancellationToken=session.CancellationToken});using var rows=scope.Query(binding.GetRows(this.database).Cast<object>()).Where(row=>predicate is null||predicate(row)).Select(binding.Encode).ToStorage();var count=0;
        foreach(var encoded in rows){
            session.CancellationToken.ThrowIfCancellationRequested();
            var old=binding.Decode(encoded);
            IReadOnlyDictionary<string,object?> evaluated=values.ToDictionary(p=>p.Key,p=>p.Value(old),StringComparer.OrdinalIgnoreCase);
            if(this.GatewayTransactions is{} manager){evaluated=manager.CompleteUpdate(session,this,binding.Metadata,evaluated);}
            var updated=binding.UpdateRecord(old,binding.MapValues(evaluated));
            binding.SetOrUpdateRecord(this.database,old,updated);
            this.CaptureLegacyTriggerChange(binding,updated,old);
            count++;
        }
        return count;
    }

    internal ParsedCommand BindProcedureMutation(ProcedureMutation mutation,Action<TableMetadata>? authorize){
        var key=new TableMetadata(mutation.Schema,mutation.Table,[]).IdentifierKey;
        if(!this.tables.TryGetValue(key,out var binding)){throw new SqlQueryException($"Invalid object name '{key}'.",208);}
        authorize?.Invoke(binding.Metadata);
        if(binding.RecordType!=mutation.RowType){throw new SqlQueryException("The procedure row type does not match the target table.",40515);}
        if(mutation.Assignment is not{} assignment){return new(SqlCommandKind.Delete,key,null,null,mutation.Predicate);}
        var column=binding.ProcedureUpdateColumn(assignment.Property);
        var setters=new Dictionary<string,Func<object,object?>>(StringComparer.OrdinalIgnoreCase){
            [column.Name]=row=>{
                var value=assignment.Value(row);
                if(value is null&&!column.IsNullable){throw new SqlQueryException($"Column '{column.Name}' does not allow NULL.",515);}
                return value;
            }
        };
        return new(SqlCommandKind.Update,key,null,null,mutation.Predicate){UpdateValues=setters};
    }

    internal int ExecuteAtomicUpdate(string name,IReadOnlyDictionary<string,Func<object,object?>> values,Func<object,bool> predicate,SessionContext session){
        var binding=this.tables[name];
        var source=binding.StoredObject(this.database);
        var types=source.GetType().GetGenericArguments();
        if(types.Length==1){types=[types[0],types[0]];}
        var result=typeof(InProcessDatabaseAdapter).GetMethod(nameof(ApplyAtomicUpdate),BindingFlags.Instance|BindingFlags.NonPublic)!
            .MakeGenericMethod(types).Invoke(this,BindingFlags.DoNotWrapExceptions,null,[binding,source,values,predicate,session],null);
        return (int)result!;
    }

    private int ApplyAtomicUpdate<TKey,TRow>(TableBinding binding,Table<TKey,TRow> table,
        IReadOnlyDictionary<string,Func<object,object?>> values,Func<object,bool> predicate,SessionContext session)
        where TKey:struct where TRow:struct{
        using var scope=this.database.ExecutionResources.CreateChild();
        var comparer=table is StoredTable<TKey,TRow> keyed&&keyed.GatewayKeyComparer is{} storageComparer
            ?storageComparer:scope.Codecs.GetEqualityComparer<TKey>();
        using var replacements=new global::Seamless.Linq.ScopedLookup<TKey,TRow>(scope,comparer);
        using var keys=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TKey>(scope);
        foreach(var row in table){
            session.CancellationToken.ThrowIfCancellationRequested();
            if(!predicate(row)){continue;}
            var evaluated=values.ToDictionary(pair=>pair.Key,pair=>pair.Value(row),StringComparer.OrdinalIgnoreCase);
            var complete=this.GatewayTransactions!.CompleteUpdate(session,this,binding.Metadata,evaluated);
            var key=table.GetKey(row);
            replacements.Add(key,(TRow)binding.UpdateRecord(row,binding.MapValues(complete)));
            keys.Append(key);
        }
        keys.Seal();
        void Capture(TRow before,TRow after)=>this.CaptureLegacyTriggerChange(binding,after,before);
        try{
            var count=table switch{
                StoredTable<TKey,TRow> keyedTable=>keyedTable.UpdateRange(keys,Find,Capture),
                _ when (object)table is StoredTable<TRow> fullRow=>fullRow.UpdateRange(keys.Cast<TRow>(),Find,Capture),
                _=>throw new SqlQueryException("This table does not support batched referential updates.",40515)
            };
            return checked((int)count);
        }catch(PrimaryKeyViolationException error){throw new SqlQueryException(error.Message,2627);}

        TRow Find(TRow row)=>replacements.FindGroup(table.GetKey(row),out _)!.Single();
    }

    public void BeginTransaction(SessionContext session){
        if(this.GatewayTransactions is not null){this.GatewayTransactions.Begin(session);return;}
        if(session.IsInTransaction){session.BeginNestedTransaction();return;}
        var tx=session.AcquireLock<IDisposable>(token=>{if(this.Runtime is{}runtime){return runtime.BeginTransaction(token);}return this.database.BeginTransaction(token);});
        session.AttachTransaction(tx);
    }

    public void CommitTransaction(SessionContext session){
        if(this.GatewayTransactions is not null){this.GatewayTransactions.Commit(session);return;}
        if(!session.IsInTransaction){throw new InvalidOperationException("There is no active transaction.");}
        if(session.TransactionState<0){throw new SqlQueryException("Transaction is rollback-only; ROLLBACK is required.",3930);}
        if(session.CommitNestedTransaction()){return;}
        var tx=session.DetachTransaction();
        if(tx is RuntimeSqlCatalog.RuntimeSqlTransaction runtimeTx){
            runtimeTx.Commit();runtimeTx.Dispose();
        }else if(tx is DatabaseTransaction dbTx){
            dbTx.Commit();
            dbTx.Dispose();
        }else if(tx is not null){
            tx.Dispose();
        }else{
        }
    }

    public void RollbackTransaction(SessionContext session){
        if(this.GatewayTransactions is not null){this.GatewayTransactions.Rollback(session);return;}
        if(!session.IsInTransaction){throw new InvalidOperationException("There is no active transaction.");}
        var tx=session.DetachTransaction();
        if(tx is not null){
            tx.Dispose();
        }else{
        }
    }

    public void MarkTransactionFailed(SessionContext? session=null){if(this.GatewayTransactions is null){this.Runtime?.MarkRollbackOnly();}session?.MarkRollbackOnly();}
    private RuntimeSqlCatalog? Runtime=>(this.database as RuntimeSqlDatabaseContainer)?.RuntimeSql;
    public void ExecuteDdl(SqlDdlCommand command){
        if(global::Seamless.Database.Gateway.Sql.SystemCatalogEmulator.IsMetadataSchema(command.Schema)){
            throw new SqlQueryException("The system schema '"+command.Schema+"' is read only.",40515);
        }
        var runtime=this.Runtime??throw new SqlQueryException("Runtime SQL is not enabled.",40515);
        var key=new TableMetadata(command.Schema,command.Name,[]).IdentifierKey;
        if(command is SqlCreateTableCommand create){
            if(this.tables.ContainsKey(key)||runtime.FindTable(command.Schema,command.Name) is not null||this.views.Any(v=>v.Schema.Equals(command.Schema,StringComparison.OrdinalIgnoreCase)&&v.Name.Equals(command.Name,StringComparison.OrdinalIgnoreCase))||this.routines.Any(r=>r.Schema.Equals(command.Schema,StringComparison.OrdinalIgnoreCase)&&r.Name.Equals(command.Name,StringComparison.OrdinalIgnoreCase))){throw new SqlQueryException("An object with that name already exists.",2714);}
            runtime.CreateTable(command.Schema,command.Name,create.Columns);return;
        }
        if(runtime.FindTable(command.Schema,command.Name) is null){if(this.tables.ContainsKey(key)){throw new SqlQueryException("DDL on imported typed tables is not supported.",40515);}throw new SqlQueryException("Table not found.",208);}
        if(command is SqlAddColumnCommand add){runtime.AddNullableColumn(command.Schema,command.Name,add.Column);return;}
        if(command is SqlDropTableCommand){runtime.DropTable(command.Schema,command.Name);return;}throw new SqlQueryException("Unsupported DDL command.",40515);
    }
    private RuntimeSqlTable? FindRuntime(string name){
        if(this.Runtime is not{}runtime){return null;}RuntimeSqlTable? found=null;
        foreach(var item in runtime.Tables){var meta=RuntimeMetadata(item);if(meta.IdentifierKey.Equals(name,StringComparison.OrdinalIgnoreCase)||meta.FullName.Equals(name,StringComparison.OrdinalIgnoreCase)){if(found is not null){throw new SqlQueryException("Ambiguous table name.",40515);}found=item;}}
        return found;
    }
    private static TableMetadata RuntimeMetadata(RuntimeSqlTable table){
        var nullability=new NullabilityInfoContext();
        var columns=table.Columns.Select((column,ordinal)=>{
            var property=table.RowType.GetProperty(column.Name)??throw new InvalidDataException("Runtime row property is missing: "+column.Name);
            var clrType=Nullable.GetUnderlyingType(property.PropertyType)??property.PropertyType;
            return new ColumnMetadata(property.Name,clrType,column.SqlTypeName,RuntimeSqlRowShape.ReadNullability(property,column.IsNullable,nullability),
                column.IsPrimaryKey,ordinal,column.Length,column.Precision,column.Scale,column.Collation);
        }).ToArray();
        return new(table.Schema,table.Name,columns,null,checked((int)(1_000_000_000L+table.ObjectId)));
    }
    private QueryResult SelectRuntime(RuntimeSqlTable table,IReadOnlyList<string>? names,Func<object,bool>? predicate,SessionContext session){
        var all=RuntimeMetadata(table);var indices=names is null||names.Count==0||names.Count==1&&names[0]=="*"?global::System.Linq.Enumerable.Range(0,table.Columns.Count).ToArray():names.Select(name=>Index(table,name)).ToArray();var revision=this.Runtime!.SchemaRevision;
        IEnumerable<object?[]> Read(){using var read=this.GatewayTransactions?.AcquireRead(session,this);foreach(var row in this.Runtime.ReadRows(table.Schema,table.Name,revision)){if(predicate is null||predicate(row)){yield return indices.Select(row.GetValue).ToArray();}}}
        return new(indices.Select(i=>all.Columns[i]).ToArray(),Read(),-1);
    }
    private static int Index(RuntimeSqlTable table,string name){for(var i=0;i<table.Columns.Count;i++){if(table.Columns[i].Name.Equals(name,StringComparison.OrdinalIgnoreCase)){return i;}}throw new SqlQueryException("Unknown column: "+name,207);}
    private static object?[] RuntimeValues(RuntimeSqlTable table,IReadOnlyDictionary<string,object?> values,object?[]? existing=null){
        var output=existing is null?new object?[table.Columns.Count]:(object?[])existing.Clone();foreach(var entry in values){var i=Index(table,entry.Key);output[i]=RuntimeValue(table.Columns[i],entry.Value);}return output;
    }
    private static object? RuntimeValue(RuntimeSqlColumn column,object? value){
        if(value is null or DBNull){return null;}try{return column.SqlTypeName switch{
            "int"=>checked((int)Integral(value)),"bigint"=>checked((long)Integral(value)),"bit"=>value is bool flag?flag:Integral(value) switch{0=>false,1=>true,_=>throw new InvalidOperationException("Invalid bit value.")},
            "decimal"=>value is decimal number?number:Integral(value),"nvarchar" when value is string text=>text,"varbinary" when value is byte[] bytes=>bytes,_=>throw new InvalidOperationException("Unsupported value conversion.")};
        }catch(OverflowException){throw new SqlQueryException("Numeric overflow.",8115);}
        static decimal Integral(object value){if(value is not (byte or short or int or long or decimal)){throw new InvalidOperationException("Unsupported numeric conversion.");}var n=Convert.ToDecimal(value,CultureInfo.InvariantCulture);if(decimal.Truncate(n)!=n){throw new InvalidOperationException("Numeric conversion would truncate.");}return n;}
    }
    private int UpdateRuntime(RuntimeSqlTable table,IReadOnlyDictionary<string,Func<object,object?>> values,Func<object,bool>? predicate,SessionContext session){
        var runtime=this.Runtime!;var revision=runtime.SchemaRevision;using var scope=new ExecutionScope(new(){CancellationToken=session.CancellationToken});
        using var ids=scope.Query(runtime.ReadRows(table.Schema,table.Name,revision)).Where(row=>predicate is null||predicate(row)).Select(row=>row.RowId).ToStorage();var count=0;
        foreach(var id in ids){session.CancellationToken.ThrowIfCancellationRequested();var row=runtime.ReadRow(table.Schema,table.Name,id,revision);var changes=values.ToDictionary(p=>p.Key,p=>p.Value(row),StringComparer.OrdinalIgnoreCase);runtime.UpdateRow(table.Schema,table.Name,id,RuntimeValues(table,changes,row.Values));count++;}return count;
    }
    private int DeleteRuntime(RuntimeSqlTable table,Func<object,bool>? predicate,SessionContext session){
        var runtime=this.Runtime!;var revision=runtime.SchemaRevision;using var scope=new ExecutionScope(new(){CancellationToken=session.CancellationToken});
        using var ids=scope.Query(runtime.ReadRows(table.Schema,table.Name,revision)).Where(row=>predicate is null||predicate(row)).Select(row=>row.RowId).ToStorage();var count=0;
        foreach(var id in ids){session.CancellationToken.ThrowIfCancellationRequested();runtime.DeleteRow(table.Schema,table.Name,id);count++;}return count;
    }

    private void InitializeTables(IReadOnlyList<GeneratedTableBinding>? bindings,DatabaseCatalog? catalog,HashSet<(string Type,string Property)> formulas){
        var nullability=new NullabilityInfoContext();
        var databaseType=this.database.GetType();
        var defaults=ReadPublishedDefaults(databaseType);
        var checks=ReadPublishedChecks(databaseType);
        foreach(var member in Relations(this.database,new List<PropertyInfo>())){
            var prop=member.Path[^1];
            var generic=prop.PropertyType.GetGenericTypeDefinition();
            var keyed=generic==typeof(Table<,>)||generic==typeof(Relation<,>);
            var args=prop.PropertyType.GetGenericArguments();
            var recordType=keyed?args[1]:args[0];
            var keyType=keyed?args[0]:null;
            global::System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(recordType.TypeHandle);
            if(keyType is not null){global::System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(keyType.TypeHandle);}
            var path=string.Join(".",member.Path.Select(p=>p.Name));
            var source=bindings?.FirstOrDefault(b=>b.ObjectName==path);
            var schema=source?.SourceSchema??member.Schema;
            var name=source?.SourceTable??DatabaseNames.TableOf(prop);
            if(checks.TryGetValue(path,out var declarations)&&
                SqlTableDeclarations.Read(recordType) is{} features){
                using var document=JsonDocument.Parse(features);
                foreach(var feature in document.RootElement.EnumerateArray()){
                    if(feature.TryGetProperty("UsesPublishedCheckRule",out var editable)&&editable.GetBoolean()&&
                        feature.GetProperty("Name").GetString() is{} constraint&&declarations.Contains(constraint)){
                        this.publishedChecks.Add((schema,name,constraint));
                    }
                }
            }
            var sourceTable=catalog?.Schemas.FirstOrDefault(s=>string.Equals(s.Name,schema,StringComparison.OrdinalIgnoreCase))?.Tables.FirstOrDefault(t=>string.Equals(t.Name,name,StringComparison.OrdinalIgnoreCase));
            if(catalog is not null&&source is not null&&sourceTable is null){throw new InvalidDataException($"Source table missing: {schema}.{name}.");}
            var properties=recordType.GetProperties(BindingFlags.Public|BindingFlags.Instance);
            var stored=GeneratedRecordShape.IsDeclaredRecord(recordType)
                ?GeneratedRecordShape.TryCreate(recordType)?.Columns.ToHashSet(StringComparer.Ordinal):null;
            var columns=new List<ColumnMetadata>();
            var propertyNames=new List<string>();
            foreach(var rp in properties.OrderBy(property=>formulas.Contains((recordType.FullName!,property.Name)))){
                // 生成した行の Key(キーの型そのもの)は列ではない。キーの列は行の型のプロパティとして別にある。
                if(rp.Name=="Key"&&rp.PropertyType==keyType&&GeneratedRecordShape.IsDeclaredRecord(recordType)){continue;}
                var bound=source?.Columns.FirstOrDefault(c=>c.PropertyName==rp.Name);
                var imported=SqlColumnDeclarations.Read(rp);
                if(rp.GetMethod?.IsPublic!=true||rp.GetIndexParameters().Length!=0){continue;}
                var formula=rp.SetMethod is null&&(formulas.Contains((recordType.FullName!,rp.Name))
                    ||stored is not null&&!stored.Contains(rp.Name));
                if(source is not null&&bound is null&&(!formula||rp.SetMethod is not null||rp.GetIndexParameters().Length!=0)){continue;}
                if(bound?.IsSynthetic==true||imported?.IsSynthetic==true){continue;}
                var actual=Nullable.GetUnderlyingType(rp.PropertyType)??rp.PropertyType;
                var fixedDecimal=SqlServer.Types.FixedDecimal.ReadFormat(actual);
                var nativeType=actual==typeof(decimal)&&imported is not {Precision:>=0}?"money":Client.NativeColumnSqlTypes.Find(actual);
                var fixedText=actual.IsGenericType&&actual.GetGenericTypeDefinition()==typeof(global::Seamless.Collections.FixedText<>);
                var xmlValue=actual==typeof(SqlXmlValue)||SchemaXml.Binding(actual) is not null;
                if(fixedText){nativeType="nvarchar";}
                if(fixedDecimal is not null){nativeType="decimal";}
                if(xmlValue){nativeType="xml";}
                var clr=actual.FullName=="Seamless.Database.SqlServer.Types.Bit"?typeof(bool)
                    :fixedDecimal is not null||actual==typeof(SqlServer.Types.Money)||actual==typeof(SqlServer.Types.SmallMoney)?typeof(decimal)
                    :SqlServer.Functions.SqlServerUdtBinary.IsUdt(actual)?typeof(byte[]):fixedText||xmlValue?typeof(string):actual;
                var mapped=bound?.Type.ResultSqlTypeName??bound?.Type.SqlTypeName;
                if(mapped is null&&nativeType is not null){mapped=imported?.SqlTypeName??nativeType;}
                var nullable=bound?.Type.IsNullable??DatabaseDefinitionSchema.AllowsNull(rp.PropertyType,nullability.Create(rp).ReadState);
                var columnName=bound?.SourceName??DatabaseNames.Of(rp);
                var length=bound?.Type.ResultMaximumLength??bound?.Type.MaximumLength;
                if(length is null&&imported is {MaximumLength:>0}){length=imported.MaximumLength;}
                if(length is null&&fixedText){length=(int)actual.GetProperty("Capacity",BindingFlags.Public|BindingFlags.Static)!.GetValue(null)!;}
                var primary=sourceTable is not null?sourceTable.PrimaryKey?.Columns.Any(c=>string.Equals(c.Name,columnName,StringComparison.OrdinalIgnoreCase))==true:keyType?.GetProperty(rp.Name) is not null;
                var collation=rp.GetCustomAttribute<CollationAttribute>()?.Name??bound?.Type.Collation??imported?.Collation;
                var precision=fixedDecimal?.Precision??bound?.Type.Precision??(imported is {Precision:>=0}?checked((byte)imported.Precision):mapped=="money"?(byte)19:mapped=="smallmoney"?(byte)10:null);
                var scale=fixedDecimal?.Scale??bound?.Type.Scale??(imported is {Scale:>=0}?checked((byte)imported.Scale):mapped is "money" or "smallmoney"?(byte)4:null);
                columns.Add(new(columnName,clr,mapped??"",nullable,primary,columns.Count,length,precision,scale,collation,bound?.Type.SourceMaximumLength,bound?.Type.SourcePrecision,bound?.Type.SourceScale,sourceSqlTypeName:bound?.Type.SqlTypeName){IsSqlUnsupported=mapped is null});
                var definition=sourceTable?.Columns.SingleOrDefault(column=>column.Name==columnName);columns[^1].DefaultDefinition=definition?.DefaultDefinition;columns[^1].IsIdentity=definition?.IsIdentity??false;columns[^1].ComputedDefinition=definition?.ComputedDefinition;columns[^1].IsComputedPersisted=definition?.IsComputedPersisted??false;columns[^1].IdentitySeed=definition?.IdentitySeed??1;columns[^1].IdentityIncrement=definition?.IdentityIncrement??1;
                columns[^1].PublishedDefault=defaults.GetValueOrDefault((path,rp.Name));
                if(formula){columns[^1].IsAuthorFormula=true;}
                propertyNames.Add(rp.Name);
            }
            var declaration=new DatabaseTableDeclaration(path,member.Path);
            object GetTable(DatabaseContainer db)=>declaration.GetTable(db);
            var metadata=new TableMetadata(schema,name,columns,sourceTable?.PrimaryKey){CreateDate=sourceTable?.CreateDate};
            var storagePath=member.Schema.Length==0?prop.Name:member.Schema+"."+prop.Name;
            var binding=new TableBinding(GetTable,path,storagePath,recordType,keyType,metadata,columns,propertyNames,this.database.Options.RecordSerialization==DatabaseRecordSerialization.CanonicalV1,source?.Columns.Where(static column=>column.IsSynthetic).Select(static column=>column.PropertyName).ToArray()??[],this.database.Options.GatewayVersionedBinding is not null){
                IsRelation=generic==typeof(Relation<,>)||generic==typeof(Relation<>)
            };
            if(!this.tables.TryAdd(metadata.IdentifierKey,binding)){throw new InvalidOperationException($"Duplicate relation '{metadata.IdentifierKey}'.");}
            this.tableMetadataList.Add(metadata);
            this.procedureTables.Add(path,metadata);
        }
        // 旧形式のキーは複数の関係に一致するとき使用しない。
        var aliases=new Dictionary<string,List<TableBinding>>(StringComparer.OrdinalIgnoreCase);
        foreach(var binding in this.tables.Values.ToArray()){
            AddAlias(binding.Metadata.FullName,binding);
            if(binding.Metadata.SchemaName.Length==0){AddAlias(binding.Metadata.TableName,binding);}
        }
        foreach(var alias in aliases){if(alias.Value.Distinct().Count()==1){this.tables.TryAdd(alias.Key,alias.Value[0]);}else{this.ambiguousNames.Add(alias.Key);}}
        void AddAlias(string name,TableBinding binding){if(!aliases.TryGetValue(name,out var matches)){matches=[];aliases.Add(name,matches);}matches.Add(binding);}
        static IEnumerable<(PropertyInfo[] Path,string Schema)> Relations(object owner,List<PropertyInfo> path){
            foreach(var prop in owner.GetType().GetProperties(BindingFlags.Public|BindingFlags.Instance)){
                if(prop.GetIndexParameters().Length>0){continue;}
                var next=new List<PropertyInfo>(path){prop};
                if(typeof(DatabaseSchema).IsAssignableFrom(prop.PropertyType)){
                    if(prop.GetValue(owner) is DatabaseSchema child){foreach(var item in Relations(child,next)){yield return item;}}
                }else if(prop.PropertyType.IsGenericType&&prop.PropertyType.GetGenericTypeDefinition() is var definition&&
                    (definition==typeof(Table<>)||definition==typeof(Table<,>)||definition==typeof(Relation<>)||definition==typeof(Relation<,>))){
                    var schema=owner is DatabaseSchema named?named.Name:"";
                    yield return(next.ToArray(),schema);
                }
            }
        }
    }
    internal bool HasPublishedCheck(string schema,string table,string check)=>this.publishedChecks.Contains((schema,table,check));

    private static Dictionary<string,HashSet<string>> ReadPublishedChecks(Type database){
        var result=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
        var key="Seamless.TableRule."+database.FullName+".Source";
        foreach(var binding in database.Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()){
            if(binding.Key!=key||binding.Value?.Split('\n') is not [var table,"Check",_,var member]){continue;}
            if(!result.TryGetValue(table,out var members)){result.Add(table,members=new(StringComparer.Ordinal));}
            members.Add(member);
        }
        return result;
    }

    private static Dictionary<(string Table,string Member),Func<object?>> ReadPublishedDefaults(Type database){
        var result=new Dictionary<(string,string),Func<object?>>();
        var key="Seamless.TableRule."+database.FullName+".Source";
        foreach(var binding in database.Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()){
            if(binding.Key!=key||binding.Value?.Split('\n') is not [var table,"Default",var ruleType,var member]){continue;}
            var getter=database.Assembly.GetType(ruleType)?.GetNestedType("Default",BindingFlags.Public|BindingFlags.NonPublic)
                ?.GetProperty(member,BindingFlags.Public|BindingFlags.Static)?.GetMethod
                ??throw new InvalidDataException($"{table}.{member} の公開済み既定値が見つかりません。");
            var get=Expression.Lambda<Func<object?>>(Expression.Convert(Expression.Call(getter),typeof(object))).Compile();
            result.Add((table,member),()=>NormalizeValue(get()));
        }
        return result;
    }

    internal static IReadOnlyDictionary<string,object?> CompletePublishedInsertDefaults(TableMetadata table,IReadOnlyDictionary<string,object?> supplied){
        Dictionary<string,object?>? completed=null;
        foreach(var column in table.Columns){
            if(column.IsComputed||column.IsIdentity||column.IsRowVersion||column.PublishedDefault is not{} get||
                supplied.Keys.Contains(column.Name,StringComparer.OrdinalIgnoreCase)){continue;}
            completed??=new(supplied,StringComparer.OrdinalIgnoreCase);
            completed.Add(column.Name,get());
        }
        return completed??supplied;
    }

    private static object? NormalizeValue(object? value){
        if(value is SqlXmlValue xml){return xml.ToString();}
        if(value is ISchemaXmlValue typedXml){return typedXml.Value.ToString();}
        if(value is SqlServer.Types.Money money){return (decimal)money;}
        if(value is SqlServer.Types.SmallMoney smallMoney){return (decimal)smallMoney;}
        if(value is SqlServer.Types.IFixedDecimal fixedDecimal){return fixedDecimal.Value;}
        if(value is global::Seamless.Collections.IFixedText text){return text.ToString();}
        if(value?.GetType().FullName=="Seamless.Database.SqlServer.Types.Bit"){return Convert.ToByte(value.GetType().GetProperty("Value")!.GetValue(value))!=0;}
        if(value is Microsoft.SqlServer.Types.SqlHierarchyId or Microsoft.SqlServer.Types.SqlGeometry or Microsoft.SqlServer.Types.SqlGeography){
            return SqlServer.Functions.SqlServerUdtBinary.ToBinary(value);
        }
        return value;
    }
    private static byte[] EncodeRecord<T>(CodecRegistry codecs,object record){var codec=codecs.Get<T>();var typed=(T)record;var bytes=new byte[codec.GetEncodedLength(typed)];codec.Encode(typed,bytes);return bytes;}
    private static object DecodeRecord<T>(CodecRegistry codecs,byte[] bytes)=>codecs.Get<T>().Decode(bytes)!;
    private static byte[] EncodeLegacyRecord<T>(object record)=>MemoryPackSerializer.Serialize((T)record);
    private static object DecodeLegacyRecord<T>(byte[] bytes)=>MemoryPackSerializer.Deserialize<T>(bytes)!;

    private sealed partial class TableBinding{
        internal bool IsRelation{get;init;}
        internal bool CapturesNormalizedWrites{get;set;}
        private readonly Func<DatabaseContainer,object> getTable;
        private readonly ConstructorInfo? constructor;
        // 生成した行の作り方(キーの型を先に作る)。手書きの行など生成コンストラクターの無い型では null で、constructor を使う。
        private readonly GeneratedRecordShape? shape;
        private readonly MethodInfo insertMethod;
        private readonly MethodInfo deleteMethod;
        private readonly MethodInfo? replaceMethod;
        private readonly PropertyInfo? indexerProperty;
        private readonly ConstructorInfo? keyConstructor;
        private readonly PropertyInfo[]? keyProperties;
        private readonly PropertyInfo[] recordProperties;
        private readonly Func<object,object?>?[] computedStoredGetters;
        // 生成した行で、計算列をキーにした列の番号(recordProperties の位置)。キーは _Key に保存した値で決まるので、行を作るときに計算して入れる。
        private readonly int[] computedKeyColumns;
        private readonly Type? keyType;
        private readonly IReadOnlyList<string> propertyNames;
        private readonly Dictionary<string,(ColumnMetadata Column,SqlType Type)> assignmentColumns;
        private readonly PropertyInfo? internalRowId;
        private readonly object internalRowIdGate=new();
        private long? lastInternalRowId;

        internal string Path{get;}
        internal string StoragePath{get;}
        internal Func<DatabaseContainer,string,TriggerActionType,Action<TransactionScope?,SqlServer.SqlServerImportedAfterTriggers.Statement>?> BindAuthoredTrigger{get;}

        public TableBinding(Func<DatabaseContainer,object> getTable,string path,string storagePath,Type recordType,Type? keyType,TableMetadata metadata,IReadOnlyList<ColumnMetadata>columns,IReadOnlyList<string> propertyNames,bool canonical,IReadOnlyList<string> syntheticProperties,bool nativeVersioned){
            this.getTable=getTable;this.Path=path;this.StoragePath=storagePath;this.propertyNames=propertyNames;
            this.BindAuthoredTrigger=typeof(SqlServer.SqlServerImportedAfterTriggers).GetMethod(nameof(SqlServer.SqlServerImportedAfterTriggers.BindAuthored),BindingFlags.Static|BindingFlags.NonPublic)!
                .MakeGenericMethod(recordType).CreateDelegate<Func<DatabaseContainer,string,TriggerActionType,Action<TransactionScope?,SqlServer.SqlServerImportedAfterTriggers.Statement>?>>();
            this.assignmentColumns=propertyNames.Select((name,index)=>(Name:name,Column:columns[index])).ToDictionary(static pair=>pair.Name,static pair=>(pair.Column,new SqlType(pair.Column.SqlTypeName,pair.Column.ClrType,pair.Column.MaximumLength,pair.Column.Precision,pair.Column.Scale,pair.Column.Collation)),StringComparer.Ordinal);
            if(syntheticProperties.Count>1){throw new InvalidDataException("A generated table must have at most one internal row ID.");}
            if(syntheticProperties.Count==1){this.internalRowId=recordType.GetProperty(syntheticProperties[0])??throw new InvalidDataException("The internal row ID member is missing.");if(this.internalRowId.PropertyType!=typeof(long)&&this.internalRowId.PropertyType!=typeof(int)){throw new InvalidDataException("The internal row ID must be Int32 or Int64.");}}
            if(canonical){
                var codecs=new CodecRegistry();
                this.Encode=typeof(InProcessDatabaseAdapter).GetMethod("EncodeRecord",BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(recordType).CreateDelegate<Func<object,byte[]>>(codecs);
                this.Decode=typeof(InProcessDatabaseAdapter).GetMethod("DecodeRecord",BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(recordType).CreateDelegate<Func<byte[],object>>(codecs);
            }else{
                this.Encode=typeof(InProcessDatabaseAdapter).GetMethod("EncodeLegacyRecord",BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(recordType).CreateDelegate<Func<object,byte[]>>();
                this.Decode=typeof(InProcessDatabaseAdapter).GetMethod("DecodeLegacyRecord",BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(recordType).CreateDelegate<Func<byte[],object>>();
            }
            this.RecordType=recordType;
            this.keyType=keyType;
            this.Metadata=metadata;

            var tableObjType=typeof(Table<,>).MakeGenericType(keyType??recordType,recordType);
            this.insertMethod=tableObjType.GetMethod(nameof(Table<int>.Insert),[recordType])!;
            this.deleteMethod=tableObjType.GetMethod(nameof(Table<int>.Delete),[keyType??recordType])!;
            this.replaceMethod=tableObjType.GetMethod(nameof(Table<int>.Replace),[keyType??recordType,recordType]);

            if(keyType is not null){
                this.indexerProperty=tableObjType.GetProperty("Item",new[]{keyType});
                var kProps=keyType.GetProperties(BindingFlags.Public|BindingFlags.Instance);
                this.keyProperties=new PropertyInfo[kProps.Length];
                for(var i=0;i<kProps.Length;i++){
                    this.keyProperties[i]=recordType.GetProperty(kProps[i].Name)??throw new InvalidOperationException($"Key property {kProps[i].Name} not found on {recordType.Name}");
                }
                var kCtors=keyType.GetConstructors(BindingFlags.Public|BindingFlags.Instance);
                foreach(var c in kCtors){
                    if(c.GetParameters().Length==kProps.Length){
                        this.keyConstructor=c;
                        break;
                    }else{
                    }
                }
            }else{
                this.indexerProperty=null;
                this.keyProperties=null;
                this.keyConstructor=null;
            }

            // [列の並び] SQL の列を先に、その後に SQL から見えない列(取込用の内部の行番号など)を並べる。
            // 生成した行は作り方の列だけを足す(行の Key プロパティは列ではない)。手書きの行は残りの公開プロパティを足す。
            this.shape=GeneratedRecordShape.TryCreate(recordType);
            var ordered=new List<PropertyInfo>(columns.Count);
            for(var i=0;i<columns.Count;i++){
                ordered.Add(recordType.GetProperty(propertyNames[i])??throw new InvalidOperationException($"Property {columns[i].Name} not found on {recordType.Name}"));
            }
            var extra=this.shape is not null
                ?this.shape.Columns.Select(name=>recordType.GetProperty(name)??throw new InvalidDataException("The generated record has no property for the column: "+name))
                :recordType.GetProperties(BindingFlags.Public|BindingFlags.Instance);
            foreach(var member in extra){if(!ordered.Contains(member)){ordered.Add(member);}}
            this.recordProperties=ordered.ToArray();
            // [計算列] プロパティを読むと Gateway が登録した式で計算し直すので、保存した値は生成した行の入れ物から読む。
            this.computedStoredGetters=new Func<object,object?>?[this.recordProperties.Length];
            for(var index=0;index<this.recordProperties.Length;index++){
                if(this.recordProperties[index].GetCustomAttribute<ComputedColumnAttribute>() is null){continue;}
                if(this.shape is null){throw new InvalidDataException("A computed column requires a generated record.");}
                var value=Expression.Parameter(typeof(object));
                this.computedStoredGetters[index]=Expression.Lambda<Func<object,object?>>(Expression.Convert(this.shape.Stored(Expression.Convert(value,recordType),this.recordProperties[index].Name),typeof(object)),value).Compile();
            }

            var keyColumns=this.shape is{IsKeyed:true}?this.shape.KeyColumns.ToHashSet(StringComparer.Ordinal):[];
            this.computedKeyColumns=global::System.Linq.Enumerable.Range(0,this.recordProperties.Length).Where(index=>this.computedStoredGetters[index] is not null&&keyColumns.Contains(this.recordProperties[index].Name)).ToArray();

            var ctors=recordType.GetConstructors(BindingFlags.Public|BindingFlags.Instance);
            ConstructorInfo? matchedCtor=null;
            foreach(var ctor in ctors){
                var ps=ctor.GetParameters();
                if(ps.Length==this.recordProperties.Length){
                    matchedCtor=ctor;
                    break;
                }else{
                }
            }
            this.constructor=matchedCtor??(recordType.IsValueType?null:throw new InvalidOperationException($"Constructor not found on {recordType.Name}"));

            var getters=new Func<object,object?>[columns.Count];
            for(var i=0;i<columns.Count;i++){
                var p=recordType.GetProperty(propertyNames[i])!;
                var obj=Expression.Parameter(typeof(object));
                getters[i]=Expression.Lambda<Func<object,object?>>(Expression.Convert(Expression.Property(Expression.Convert(obj,recordType),p),typeof(object)),obj).Compile();
            }
            this.ColumnGetters=getters;
            if(nativeVersioned){this.BindIntegerPrimaryKey(tableObjType);}
        }

        public Func<object,byte[]> Encode{get;}
        public Func<byte[],object> Decode{get;}
        public Type RecordType{get;}
        public TableMetadata Metadata{get;}
        public IReadOnlyList<Func<object,object?>>ColumnGetters{get;}
        internal ColumnMetadata ProcedureUpdateColumn(string property){
            if(!this.assignmentColumns.TryGetValue(property,out var assignment)||this.internalRowId?.Name==property){
                throw new SqlQueryException($"Invalid column name '{property}'.",207);
            }
            var column=assignment.Column;
            column.DemandSqlType();
            if(column.IsRowVersion){throw new SqlQueryException("A timestamp column cannot be updated explicitly.",272);}
            if(column.IsIdentity){throw new SqlQueryException("An identity column cannot be updated.",8102);}
            if(column.IsComputed){throw new SqlQueryException("A computed column cannot be updated.",271);}
            if(column.IsPrimaryKey){throw new SqlQueryException("A typed procedure cannot update a primary key.",40515);}
            return column;
        }
        public object GetTable(DatabaseContainer database)=>this.getTable(database);

        public IEnumerable GetRows(DatabaseContainer db){
            var tableObj=this.getTable(db);
            if(tableObj is IEnumerable en){
                return en;
            }else{
                return Array.Empty<object>();
            }
        }

        internal object StoredObject(DatabaseContainer db)=>this.getTable(db);

        public void InsertRecord(DatabaseContainer db,object record){
            var tableObj=this.getTable(db);
            try{
                this.insertMethod.Invoke(tableObj,BindingFlags.DoNotWrapExceptions,null,[record],null);
            }catch(PrimaryKeyViolationException){
                throw new SqlQueryException("Duplicate primary key.",2627);
            }
        }

        public void RemoveRecord(DatabaseContainer db,object record){
            var tableObj=this.getTable(db);
            var key=this.keyType is not null?this.CreateKeyFromRecord(record):record;
            this.deleteMethod.Invoke(tableObj,BindingFlags.DoNotWrapExceptions,null,[key],null);
        }

        public void SetOrUpdateRecord(DatabaseContainer db,object oldRecord,object updatedRecord){
            var tableObj=this.getTable(db);
            if(this.indexerProperty is not null&&this.keyType is not null){
                var key=this.CreateKeyFromRecord(updatedRecord);
                var oldKey=this.CreateKeyFromRecord(oldRecord);
                if(this.IsRelation||!Equals(oldKey,key)){
                    if(this.replaceMethod is null){throw new NotSupportedException("This table cannot replace an indexed key atomically.");}
                    if(this.replaceMethod.Invoke(tableObj,BindingFlags.DoNotWrapExceptions,null,[oldKey,updatedRecord],null) is false){
                        throw new SqlQueryException("Duplicate primary key.",2627);
                    }
                }else{
                    this.indexerProperty.SetValue(tableObj,updatedRecord,BindingFlags.DoNotWrapExceptions,null,[key],null);
                }
            }else if(this.replaceMethod!.Invoke(tableObj,BindingFlags.DoNotWrapExceptions,null,[oldRecord,updatedRecord],null) is false){
                throw new SqlQueryException("Duplicate primary key.",2627);
            }
        }

        public IReadOnlyDictionary<string,object?> MapValues(IReadOnlyDictionary<string,object?> values){var mapped=new Dictionary<string,object?>(StringComparer.OrdinalIgnoreCase);foreach(var pair in values){var index=this.Metadata.Columns.ToList().FindIndex(c=>c.Name.Equals(pair.Key,StringComparison.OrdinalIgnoreCase));if(index<0){throw new InvalidOperationException("Unknown SQL column.");}mapped.Add(this.propertyNames[index],pair.Value);}return mapped;}

        public object CreateRecord(DatabaseContainer database,IReadOnlyDictionary<string,object?>values){
            var args=new object?[this.recordProperties.Length];
            for(var i=0;i<this.recordProperties.Length;i++){
                var p=this.recordProperties[i];
                if(values.TryGetValue(p.Name,out var val)){
                    args[i]=this.ConvertColumn(val,p);
                }else if(p==this.internalRowId){
                    lock(this.internalRowIdGate){
                        this.lastInternalRowId??=this.GetRows(database).Cast<object>().Select(row=>p.GetValue(row) switch{long id=>id,int id=>id,_=>throw new InvalidDataException("Invalid internal row ID.")}).DefaultIfEmpty().Max();
                        this.lastInternalRowId=checked(this.lastInternalRowId.Value+1);args[i]=p.PropertyType==typeof(long)?(object)this.lastInternalRowId.Value:checked((int)this.lastInternalRowId.Value);
                    }
                }else{
                    args[i]=p.PropertyType.IsValueType?Activator.CreateInstance(p.PropertyType):null;
                }
            }
            if(this.shape is not null){return this.CreateFromColumns(args);}
            if(this.constructor is not null){return this.constructor.Invoke(args);}
            var instance=Activator.CreateInstance(this.RecordType)!;
            for(var i=0;i<this.recordProperties.Length;i++){if(this.recordProperties[i].CanWrite){this.recordProperties[i].SetValue(instance,args[i]);}}
            return instance;
        }

        public object UpdateRecord(object existing,IReadOnlyDictionary<string,object?>newValues){
            var args=new object?[this.recordProperties.Length];
            for(var i=0;i<this.recordProperties.Length;i++){
                var p=this.recordProperties[i];
                if(newValues.TryGetValue(p.Name,out var val)){
                    args[i]=this.ConvertColumn(val,p);
                }else{
                    args[i]=this.computedStoredGetters[i] is{} stored?stored(existing):p.GetValue(existing);
                }
            }
            if(this.shape is not null){return this.CreateFromColumns(args);}
            if(this.constructor is not null){return this.constructor.Invoke(args);}
            var instance=Activator.CreateInstance(this.RecordType)!;
            for(var i=0;i<this.recordProperties.Length;i++){if(this.recordProperties[i].CanWrite){this.recordProperties[i].SetValue(instance,args[i]);}}
            return instance;
        }

        // 列の順(recordProperties)に並べた値から、生成した行の作り方で行を作る。
        // 計算列をキーにした表は、仮の行でキーの列を計算し(プロパティを読むと登録した式で計算し直す)、その値をキーに入れて作り直す。
        private object CreateFromColumns(object?[] args){
            var ordinals=new Dictionary<string,int>(StringComparer.Ordinal);for(var index=0;index<this.recordProperties.Length;index++){ordinals[this.recordProperties[index].Name]=index;}
            object Create()=>this.shape!.Create(name=>ordinals.TryGetValue(name,out var index)?args[index]:throw new InvalidDataException("The generated record column is not bound: "+name));
            var record=Create();
            if(this.computedKeyColumns.Length==0){return record;}
            foreach(var index in this.computedKeyColumns){args[index]=this.recordProperties[index].GetValue(record);}
            return Create();
        }

        private object CreateKeyFromRecord(object record){
            if(this.keyProperties is null||this.keyConstructor is null){
                throw new InvalidOperationException("Key metadata not available.");
            }else{
            }
            var keyArgs=new object?[this.keyProperties.Length];
            for(var i=0;i<this.keyProperties.Length;i++){
                keyArgs[i]=this.keyProperties[i].GetValue(record);
            }
            return this.keyConstructor.Invoke(keyArgs);
        }

        private object? ConvertColumn(object? val,PropertyInfo property){
            if(this.assignmentColumns.TryGetValue(property.Name,out var assignment)){var column=assignment.Column;if(val is null||val is DBNull){if(!column.IsNullable){throw new SqlQueryException("Cannot insert NULL into column '"+column.Name+"'.",515);}return null;}val=SqlScalarConversion.Assign(val,assignment.Type);}
            return ConvertValue(val,property.PropertyType);
        }
        private static object? ConvertValue(object? val,Type targetType){
            if(val is null){
                return null;
            }else{
            }
            var underlying=Nullable.GetUnderlyingType(targetType)??targetType;
            if(underlying.IsInstanceOfType(val)){
                return val;
            }else{
                if(underlying.FullName=="Seamless.Database.SqlServer.Types.Bit"){return Activator.CreateInstance(underlying,Convert.ToInt32(val));}
                if(underlying==typeof(SqlXmlValue)&&val is string xml){return new SqlXmlValue(xml);}
                if(val is string xmlText&&SchemaXml.Binding(underlying) is not null){return SchemaXml.Parse(underlying,xmlText);}
                if(underlying==typeof(SqlServer.Types.Money)){return new SqlServer.Types.Money(Convert.ToDecimal(val,global::System.Globalization.CultureInfo.InvariantCulture));}
                if(underlying==typeof(SqlServer.Types.SmallMoney)){return new SqlServer.Types.SmallMoney(Convert.ToDecimal(val,global::System.Globalization.CultureInfo.InvariantCulture));}
                if(SqlServer.Types.FixedDecimal.IsType(underlying)){return SqlServer.Types.FixedDecimal.FromValue(underlying,val);}
                if(val is string text&&underlying.IsGenericType&&underlying.GetGenericTypeDefinition()==typeof(global::Seamless.Collections.FixedText<>)){
                    return Activator.CreateInstance(underlying,[text]);
                }
                if(SqlServer.Functions.SqlServerUdtBinary.IsUdt(underlying)&&val is byte[] bytes){return SqlServer.Functions.SqlServerUdtBinary.FromBinary(underlying,bytes);}
                if(underlying==typeof(Guid)){return Guid.Parse(val.ToString()!);}
                if(underlying==typeof(DateOnly)&&val is DateTime date){return DateOnly.FromDateTime(date);}
                if(underlying==typeof(TimeOnly)&&val is TimeSpan time){return TimeOnly.FromTimeSpan(time);}
                return Convert.ChangeType(val,underlying,global::System.Globalization.CultureInfo.InvariantCulture);
            }
        }
    }
}
