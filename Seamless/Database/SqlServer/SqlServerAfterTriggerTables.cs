using System.Reflection;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Seamless.Execution;
using Seamless.Transactions;
using Seamless.Transactions.Collections;

namespace Seamless.Database.SqlServer;

// SQL の列名と生成レコードを、呼出し元が所有する取引の表に対応づける。
internal sealed partial class SqlServerAfterTriggerTables:ISqlCatalog{
    private static readonly AsyncLocal<(DatabaseContainer Database,SqlObjectName Table,IReadOnlySet<string> Columns)?> updateColumns=new();
    internal static bool AssignsColumn(DatabaseContainer database,string schema,string table,string column)=>
        updateColumns.Value is{} update&&ReferenceEquals(database,update.Database)&&
        update.Table.Schema.Equals(schema,StringComparison.OrdinalIgnoreCase)&&update.Table.Name.Equals(table,StringComparison.OrdinalIgnoreCase)&&
        update.Columns.Contains(column);
    private readonly DatabaseContainer database;
    private readonly TransactionScope? scope;
    private readonly Action rollback;
    private readonly Dictionary<SqlObjectName,Lazy<BoundTable>> tables;
    private readonly BoundTable source;
    private readonly IReadOnlyList<object> inserted;
    private readonly IReadOnlyList<object> deleted;
    private readonly Func<SqlObjectName,SqlRoutine?> findRoutine;
    private readonly string? collation;
    internal string DatabaseName{get;}
    public long Generation=>0;

    internal SqlServerAfterTriggerTables(DatabaseContainer database,TransactionScope? scope,SeamlessCatalog schema,
        IReadOnlyDictionary<string,DatabaseTableDeclaration> declarations,string sourceSchema,string sourceName,
        IReadOnlyList<object> inserted,IReadOnlyList<object> deleted,Func<SqlObjectName,SqlRoutine?> findRoutine,Action? rollback=null){
        this.database=database;
        this.scope=scope;
        this.rollback=rollback??(scope??throw new ArgumentNullException(nameof(scope))).MarkRollbackOnly;
        this.DatabaseName=schema.Catalog.Name;
        this.collation=schema.Catalog.DefaultCollation;
        this.inserted=inserted;
        this.deleted=deleted;
        this.findRoutine=findRoutine;
        this.tables=new();
        foreach(var declared in schema.Catalog.Schemas){
            foreach(var table in declared.Tables){
                var exported=schema.Tables.SingleOrDefault(t=>t.Schema==declared.Name&&t.Name==table.Name);
                if(exported is null||exported.Blocked||!declarations.TryGetValue(exported.ObjectName,out var declaration)){continue;}
                var name=new SqlObjectName(this.DatabaseName,declared.Name,table.Name);
                this.tables.Add(name,new(()=>new(name,schema.Catalog,table,exported,declaration)));
            }
        }
        this.source=this.tables[new(this.DatabaseName,sourceSchema,sourceName)].Value;
    }

    public string? GetDatabaseCollation(string database)=>this.collation;
    public SqlRoutine? FindRoutine(SqlObjectName name)=>this.findRoutine(name);
    public SqlTable? FindTable(SqlObjectName name){
        if(name.Database==this.DatabaseName&&name.Schema=="dbo"){
            if(name.Name.Equals("inserted",StringComparison.OrdinalIgnoreCase)){return this.source.ProjectedTable(this,name,()=>this.inserted);}
            if(name.Name.Equals("deleted",StringComparison.OrdinalIgnoreCase)){return this.source.ProjectedTable(this,name,()=>this.deleted);}
        }
        if(!this.tables.TryGetValue(name,out var table)){return null;}
        return table.Value.Query(this);
    }

    internal IReadOnlyList<string> Keys(SqlServerTriggerProgram.Relation relation)=>this.Resolve(relation).Keys;

    internal TransactionScope? Scope=>this.scope;

    internal decimal? ReadIdentityBoundary(SqlObjectName table,ColumnCatalog column)=>
        this.tables[table].Value.ReadIdentityBoundary(this.database,this.scope,column);

    internal sealed record AppliedMutation(SqlObjectName Table,IReadOnlyList<object> Inserted,IReadOnlyList<object> Deleted,
        IReadOnlySet<string>? SetColumns);

    private SqlServerAfterTriggerTables(SqlServerAfterTriggerTables parent,AppliedMutation change){
        this.database=parent.database;
        this.scope=parent.scope;
        this.rollback=parent.rollback;
        this.DatabaseName=parent.DatabaseName;
        this.collation=parent.collation;
        this.findRoutine=parent.findRoutine;
        this.tables=parent.tables;
        this.source=this.tables[change.Table].Value;
        this.inserted=change.Inserted;
        this.deleted=change.Deleted;
    }

    internal void RunImported(TriggerActionType operation,IReadOnlySet<string>? setColumns,
        Func<SqlObjectName,string,object?> omittedInsertValue,Action<SqlServerTriggerProgram.Relation,Exception> callErrorProcedure,
        ExecutionOptions? options=null,Action<SqlServerTriggerProgram.Mutation>? authorize=null){
        this.RunImported(operation,setColumns,omittedInsertValue,callErrorProcedure,options,authorize,null);
    }

    private void RunImported(TriggerActionType operation,IReadOnlySet<string>? setColumns,
        Func<SqlObjectName,string,object?> omittedInsertValue,Action<SqlServerTriggerProgram.Relation,Exception> callErrorProcedure,
        ExecutionOptions? options,Action<SqlServerTriggerProgram.Mutation>? authorize,TriggerFrame? parent){
        foreach(var trigger in this.source.Triggers){
            if(trigger.IsDisabled||trigger.IsInsteadOf||trigger.UsesPublishedTriggerRule||trigger.Program is not{} program
                ||!program.Events.Contains(operation)||ReferenceEquals(parent?.Trigger,trigger)){continue;}
            // The row operation already invokes a directly bound insert projection outside the outer Gateway SQL statement.
            if(trigger.CompiledBody is null&&(this.database.Options.GatewayProfile is null||parent is not null)&&this.source.HasInsertProjection(trigger)){continue;}
            if(parent?.Depth>=32){throw new SqlQueryException("The maximum trigger nesting level was exceeded.",217);}
            SqlServerTriggerProgram.AfterPlan? plan=null;
            if(trigger.CompiledBody is null){
                try{plan=program.BindAfter(this.Keys);}
                catch(NotSupportedException){continue;}
            }
            var frame=new TriggerFrame(trigger,(parent?.Depth??0)+1);
            this.Run(plan,trigger.CompiledBody,operation,setColumns,omittedInsertValue,(routine,error)=>{
                if(!error.Data.Contains(SqlServerTriggerProgram.TriggerFailureName)){
                    error.Data[SqlServerTriggerProgram.TriggerFailureName]=this.source.Name.Schema+"."+trigger.Name;
                }
                callErrorProcedure(routine,error);
            },change=>{
                var nested=new SqlServerAfterTriggerTables(this,change);
                var action=TriggerActionType.Update;
                if(change.Deleted.Count==0){action=TriggerActionType.Insert;}
                nested.RunImported(action,change.SetColumns,omittedInsertValue,callErrorProcedure,options,authorize,frame);
            },options,authorize);
        }
    }

    private sealed record TriggerFrame(TriggerCatalog Trigger,int Depth);

    internal void Run(SqlServerTriggerProgram.AfterPlan plan,TriggerActionType operation,IReadOnlySet<string>? setColumns,
        Func<SqlObjectName,string,object?> omittedInsertValue,Action<SqlServerTriggerProgram.Relation,Exception> callErrorProcedure,
        Action<AppliedMutation> afterMutation,ExecutionOptions? options=null,Action<SqlServerTriggerProgram.Mutation>? authorize=null)=>
        this.Run(plan,null,operation,setColumns,omittedInsertValue,callErrorProcedure,afterMutation,options,authorize);

    private void Run(SqlServerTriggerProgram.AfterPlan? plan,Action<SqlServerTriggerContext>? compiledBody,TriggerActionType operation,IReadOnlySet<string>? setColumns,
        Func<SqlObjectName,string,object?> omittedInsertValue,Action<SqlServerTriggerProgram.Relation,Exception> callErrorProcedure,
        Action<AppliedMutation> afterMutation,ExecutionOptions? options=null,Action<SqlServerTriggerProgram.Mutation>? authorize=null){
        var count=this.inserted.Count;
        if(operation==TriggerActionType.Delete){count=this.deleted.Count;}
        var parent=this.database.ExecutionResources;
        var configured=options??new();
        var queryOptions=configured with{
            ParentBudget=parent.Budget,MemoryLimitBytes=Math.Min(configured.MemoryLimitBytes,parent.Budget.MemoryLimitBytes),
            TemporaryStorageLimitBytes=Math.Min(configured.TemporaryStorageLimitBytes,parent.Budget.TemporaryStorageLimitBytes),
            TemporaryDirectory=parent.TemporaryDirectory
        };
        using var sqlRows=new ExecutionScope(queryOptions);
        sqlRows.Codecs.Register<object?[]>(new SqlRowCodec());
        if(compiledBody is not null){
            var context=new WriteContext(this,count,operation,setColumns,this.rollback,sqlRows,queryOptions,Apply,callErrorProcedure);
            context.Invoke(compiledBody);
        }else{
            plan!.Run(operation,count,setColumns,new SqlQueryEngine(this),this.DatabaseName,sqlRows,Apply,callErrorProcedure,this.rollback,queryOptions);
        }

        void Apply(SqlServerTriggerProgram.Mutation mutation,IEnumerable<(object?[] Key,object?[] Values)> rows){
                using var keys=mutation.Keys.Length==0?null:new global::Seamless.Collections.Persisted.ScopedBufferedSequence<object?[]>(sqlRows);
                using var values=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<object?[]>(sqlRows);
                foreach(var (key,value) in rows){
                    keys?.Append(key);
                    values.Append(value);
                }
                if(values.LongCount==0){return;}
                keys?.Seal();
                values.Seal();
                authorize?.Invoke(mutation);
                var staged=keys is null?values.Select(static value=>(Array.Empty<object?>(),value)):keys.Zip(values);
                this.Apply(mutation,staged,omittedInsertValue,afterMutation,queryOptions.MemoryLimitBytes);
        }
    }

    internal void Apply(SqlServerTriggerProgram.Mutation mutation,IEnumerable<(object?[] Key,object?[] Values)> results,
        Func<SqlObjectName,string,object?> omittedInsertValue,Action<AppliedMutation> afterMutation,long? memoryLimit=null)=>
        this.Resolve(mutation.Target).Apply(this.database,this.scope,mutation,results,omittedInsertValue,afterMutation,memoryLimit);

    private BoundTable Resolve(SqlServerTriggerProgram.Relation relation){
        var name=new SqlObjectName(this.DatabaseName,relation.Schema!,relation.Name);
        return this.tables.TryGetValue(name,out var table)?table.Value:throw new SqlQueryException("Trigger table is unavailable: "+name.Schema+"."+name.Name,208);
    }

    private sealed class BoundTable{
        private readonly SqlObjectName name;
        private readonly SqlColumn[] columns;
        private readonly PropertyInfo[] properties;
        private readonly Dictionary<string,int> ordinals;
        private readonly GeneratedRecordShape shape;
        private readonly Func<DatabaseContainer,TransactionScope?,ITable> open;
        private readonly ColumnCatalog[] fields;
        private readonly bool fullRowKey;
        internal string[] Keys{get;}
        internal SqlObjectName Name=>this.name;
        internal IReadOnlyList<TriggerCatalog> Triggers{get;}

        private readonly HashSet<TriggerCatalog> insertProjections;
        internal bool HasInsertProjection(TriggerCatalog trigger)=>this.insertProjections.Contains(trigger);

        internal BoundTable(SqlObjectName name,DatabaseCatalog catalog,TableCatalog table,ExportTable export,DatabaseTableDeclaration declaration){
            this.insertProjections=table.Triggers.Where(trigger=>SqlServerImportedInsertTriggers.CanApply(catalog,name.Schema,table,trigger)).ToHashSet();
            this.name=name;
            this.Triggers=table.Triggers;
            var arguments=declaration.Property.PropertyType.GetGenericArguments();
            var row=arguments[^1];
            this.shape=GeneratedRecordShape.TryCreate(row)??throw new NotSupportedException("Trigger rows must have a generated constructor: "+name.Name);
            var fields=export.Columns.ToDictionary(static column=>column.Name,static column=>column.PropertyName,StringComparer.Ordinal);
            this.fields=table.Columns.Where(column=>fields.ContainsKey(column.Name)).ToArray();
            this.columns=this.fields.Select((column,index)=>
                new SqlColumn(column.Name,DatabaseSqlType.ToSqlType(column.Type),column.Type.IsNullable,name,index)).ToArray();
            this.properties=this.columns.Select(column=>row.GetProperty(fields[column.Name])!).ToArray();
            this.ordinals=this.columns.ToDictionary(static column=>column.Name,static column=>column.Ordinal,StringComparer.OrdinalIgnoreCase);
            this.fullRowKey=declaration.Property.PropertyType.GetGenericTypeDefinition()==typeof(Table<>);
            var keyMembers=this.shape.Columns.ToHashSet(StringComparer.Ordinal);
            this.Keys=this.fullRowKey
                ?this.columns.Where(column=>keyMembers.Contains(fields[column.Name])).Select(static column=>column.Name).ToArray()
                :(table.PrimaryKey?.Columns??[]).Select(static column=>column.Name).ToArray();
            var factory=typeof(BoundTable).GetMethod(this.fullRowKey?nameof(OpenFullRow):nameof(Open),BindingFlags.Static|BindingFlags.NonPublic)!
                .MakeGenericMethod(arguments);
            this.open=(Func<DatabaseContainer,TransactionScope?,ITable>)factory.Invoke(null,[declaration])!;
        }

        private static Func<DatabaseContainer,TransactionScope?,ITable> Open<TKey,TRow>(DatabaseTableDeclaration declaration)
            where TKey:struct where TRow:struct=>(database,scope)=>{
                var table=(StoredTable<TKey,TRow>)declaration.GetTable(database);
                return scope is null?new LegacyGatewayTable<TKey,TRow>(table)
                    :new TypedTable<TKey,TRow>(database.GetTransactionCollection(scope,table));
            };

        private static Func<DatabaseContainer,TransactionScope?,ITable> OpenFullRow<TRow>(DatabaseTableDeclaration declaration)
            where TRow:struct=>(database,scope)=>{
                var stored=(StoredTable<TRow>)declaration.GetTable(database);
                if(scope is not null&&database.Options.GatewayProfile is null){
                    return new FullRowTable<TRow>(database.GetTransactionCollection(scope,stored));
                }
                return new FullRowTable<TRow>(stored);
            };

        internal SqlTable Query(SqlServerAfterTriggerTables catalog)=>
            this.ProjectedTable(catalog,this.name,()=>this.open(catalog.database,catalog.scope).Rows());

        internal SqlTable ProjectedTable(SqlServerAfterTriggerTables catalog,SqlObjectName name,Func<IEnumerable<object>> rows){
            var metadata=name==this.name?this.columns:this.columns.Select(column=>column with{Source=name}).ToArray();
            if(catalog.database.Options.GatewayProfile is not null||!this.fields.Any(static column=>column.ComputedDefinition is not null)){
                return new(name,metadata,token=>this.Project(rows(),token));
            }
            return new(name,metadata){ProjectedRows=(used,scope)=>this.ProjectComputed(catalog,rows(),used,scope)};
        }

        private IEnumerable<object?[]> ProjectComputed(SqlServerAfterTriggerTables catalog,IEnumerable<object> rows,IReadOnlySet<int> used,ExecutionScope scope){
            var engine=new SqlQueryEngine(catalog,0);
            var computed=used.Where(index=>this.fields[index].ComputedDefinition is not null)
                .Select(index=>BindComputed(engine,index)).ToArray();
            var options=new ExecutionOptions{ParentBudget=scope.Budget,CancellationToken=scope.CancellationToken,
                StatementTimestamp=SqlSession.ForCurrentStatement().StatementTime};
            foreach(var row in rows){
                scope.ThrowIfUnavailable();
                var values=new object?[this.columns.Length];
                foreach(var index in used){
                    if(this.fields[index].ComputedDefinition is null){values[index]=ReadValue(row,index);}
                }
                foreach(var (index,plan,inputs) in computed){
                    var parameters=inputs.ToDictionary(input=>input.Parameter.Name,input=>ReadValue(row,input.Index));
                    var column=this.columns[index];
                    var value=plan.Execute(parameters,options).Rows.Single()[0];
                    if(value is null&&!column.IsNullable){throw new SqlQueryException("Cannot insert NULL into computed column "+column.Name,515);}
                    values[index]=SqlScalarConversion.Assign(value,column.Type);
                }
                yield return values;
            }
        }

        private (int Index,SqlQueryPlan Plan,(SqlParameter Parameter,int Index)[] Inputs) BindComputed(SqlQueryEngine engine,int index){
            var inputs=new Dictionary<string,(SqlParameter Parameter,int Index)>(StringComparer.OrdinalIgnoreCase);
            var column=this.fields[index];
            var target=this.name.Schema+"."+this.name.Name+"."+column.Name;
            if(column.ComputedExpression is not{} expression){
                throw new SqlQueryException("Published computed expression is unavailable: "+target,40515);
            }
            var sql="SELECT "+expression.ToSql(name=>{
                if(!this.ordinals.TryGetValue(name,out var input)||this.fields[input].ComputedDefinition is not null){
                    throw new SqlQueryException("Invalid input "+name+" in computed column "+target,207);
                }
                if(!inputs.TryGetValue(name,out var item)){
                    var source=this.columns[input];
                    var parameter=new SqlParameter("@c"+inputs.Count,source.Type,source.IsNullable){IsColumnValue=true};
                    inputs.Add(name,item=(parameter,input));
                }
                return item.Parameter.Name;
            });
            try{return(index,engine.Prepare(sql,this.name.Database,inputs.Values.Select(static input=>input.Parameter).ToArray()),inputs.Values.ToArray());}
            catch(SqlQueryException error){throw new SqlQueryException("Computed column "+target+": "+error.Message,error.Number,error.Line);}
        }
        internal decimal? ReadIdentityBoundary(DatabaseContainer database,TransactionScope? scope,ColumnCatalog column){
            var field=this.properties[this.ordinals[column.Name]];
            decimal? boundary=null;
            foreach(var row in this.open(database,scope).Rows()){
                var value=Convert.ToDecimal(field.GetValue(row),global::System.Globalization.CultureInfo.InvariantCulture);
                if(boundary is null||(column.IdentityIncrement>0?value>boundary:value<boundary)){boundary=value;}
            }
            return boundary;
        }
        private IEnumerable<object?[]> Project(IEnumerable<object> rows,CancellationToken token){
            foreach(var row in rows){
                token.ThrowIfCancellationRequested();
                var values=new object?[this.properties.Length];
                for(var index=0;index<values.Length;index++){
                    values[index]=ReadValue(row,index);
                }
                yield return values;
            }
        }

        private object? ReadValue(object row,int index){
            var value=this.properties[index].GetValue(row);
            return value is Types.Bit bit?(bool)bit:value;
        }

        internal void Apply(DatabaseContainer database,TransactionScope? scope,SqlServerTriggerProgram.Mutation mutation,
            IEnumerable<(object?[] Key,object?[] Values)> results,Func<SqlObjectName,string,object?> omittedInsertValue,Action<AppliedMutation> afterMutation,long? memoryLimit){
            var table=this.open(database,scope);
            var inputs=mutation.Columns.Select((column,index)=>(Property:this.properties[this.ordinals[column.Name]],Index:index))
                .ToDictionary(static pair=>pair.Property.Name,static pair=>pair.Index,StringComparer.Ordinal);
            var keys=mutation.Keys.Select((name,index)=>(Property:this.properties[this.ordinals[name]],Index:index))
                .ToDictionary(static pair=>pair.Property.Name,static pair=>pair.Index,StringComparer.Ordinal);
            var names=this.properties.Select((property,index)=>(property.Name,Column:this.columns[index]))
                .ToDictionary(static pair=>pair.Name,static pair=>pair.Column,StringComparer.Ordinal);
            using var resources=database.ExecutionResources.CreateChild(memoryLimitBytes:memoryLimit);
            if(keys.Count==0){
                var rows=results.Select(result=>this.shape.Create(property=>{
                    var column=names[property];
                    var assigned=inputs.TryGetValue(property,out var index);
                    if(this.fullRowKey&&database.Options.GatewayProfile is not null){
                        var field=this.fields[column.Ordinal];
                        if(field.IsComputedPersisted){
                            if(assigned){throw new SqlQueryException("A computed column cannot be inserted into.",271);}
                            var type=this.properties[column.Ordinal].PropertyType;
                            return type.IsValueType?Activator.CreateInstance(type):null;
                        }
                        if(field.Type.SqlTypeName is "rowversion" or "timestamp"){
                            if(assigned){throw new SqlQueryException("An explicit timestamp value cannot be inserted.",273);}
                            return new byte[8];
                        }
                    }
                    var value=assigned?result.Values[index]:omittedInsertValue(this.name,column.Name);
                    return this.ToRecordValue(column,value);
                }));
                table.Insert(resources,rows,inserted=>afterMutation(new(this.name,inserted,[],null)));
                return;
            }
            var updates=results.Select(result=>{
                object? ReadKey(string property)=>this.ToRecordValue(names[property],result.Key[keys[property]]);
                var key=this.fullRowKey?this.shape.Create(ReadKey):this.shape.CreateKey(ReadKey);
                var previous=table.Read(key);
                var next=this.shape.Create(property=>{
                    var column=names[property];
                    if(inputs.TryGetValue(property,out var index)){return this.ToRecordValue(column,result.Values[index]);}
                    return this.properties[column.Ordinal].GetValue(previous);
                });
                return(Key:key,Previous:previous,Next:next);
            });
            var columns=new HashSet<string>(mutation.Columns.Select(static column=>column.Name),StringComparer.OrdinalIgnoreCase);
            var previousUpdate=updateColumns.Value;
            updateColumns.Value=(database,this.name,columns);
            try{
                table.Update(resources,updates,(inserted,deleted)=>{
                    updateColumns.Value=previousUpdate;
                    afterMutation(new(this.name,inserted,deleted,columns));
                });
            }
            finally{updateColumns.Value=previousUpdate;}
        }

        private object? ToRecordValue(SqlColumn column,object? value){
            if(value is null&&!column.IsNullable){throw new SqlQueryException("Cannot write NULL to trigger column "+column.Name,515);}
            var converted=SqlValues.ConvertTo(value,column.Type);
            var type=this.properties[column.Ordinal].PropertyType;
            if(converted is bool flag&&(Nullable.GetUnderlyingType(type)??type)==typeof(Types.Bit)){return new Types.Bit(Convert.ToByte(flag));}
            return converted;
        }
    }

    private interface ITable{
        IEnumerable<object> Rows();
        object Read(object key);
        void Insert(ExecutionScope resources,IEnumerable<object> rows,Action<IReadOnlyList<object>> applied);
        void Update(ExecutionScope resources,IEnumerable<(object Key,object Previous,object Next)> rows,
            Action<IReadOnlyList<object>,IReadOnlyList<object>> applied);
    }

    private abstract class TriggerTable<TKey,TRow>:ITable where TKey:struct where TRow:struct{
        public abstract IEnumerable<object> Rows();
        public abstract object Read(object key);
        protected virtual bool CapturesAppliedRows=>false;

        public void Insert(ExecutionScope resources,IEnumerable<object> rows,Action<IReadOnlyList<object>> applied){
            using var inserted=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRow>(resources);
            foreach(var row in rows){inserted.Append((TRow)row);}
            inserted.Seal();
            using var saved=this.CapturesAppliedRows?new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRow>(resources):null;
            Action<TRow>? capture=saved is null?null:saved.Append;
            this.WriteInsert(inserted,inserted.LongCount,capture);
            saved?.Seal();
            applied(new SqlServerImportedAfterTriggers.BoxedRows<TRow>(saved??inserted));
        }

        public void Update(ExecutionScope resources,IEnumerable<(object Key,object Previous,object Next)> rows,
            Action<IReadOnlyList<object>,IReadOnlyList<object>> applied){
            using var keys=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TKey>(resources);
            using var deleted=this.CapturesAppliedRows?null:new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRow>(resources);
            using var inserted=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRow>(resources);
            foreach(var (key,previous,next) in rows){
                keys.Append((TKey)key);
                deleted?.Append((TRow)previous);
                inserted.Append((TRow)next);
            }
            keys.Seal();
            deleted?.Seal();
            inserted.Seal();
            using var saved=this.CapturesAppliedRows?new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRow>(resources):null;
            using var originals=this.CapturesAppliedRows?new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRow>(resources):null;
            this.WriteUpdate(resources,keys.Zip(inserted),saved is null?null:(before,after)=>{
                originals!.Append(before);
                saved.Append(after);
            });
            saved?.Seal();
            originals?.Seal();
            applied(new SqlServerImportedAfterTriggers.BoxedRows<TRow>(saved??inserted),new SqlServerImportedAfterTriggers.BoxedRows<TRow>((originals??deleted)!));
        }

        protected abstract void WriteInsert(IEnumerable<TRow> rows,long count,Action<TRow>? capture);
        protected abstract void WriteUpdate(ExecutionScope resources,IEnumerable<(TKey Key,TRow Row)> rows,Action<TRow,TRow>? capture);
    }

    private sealed class FullRowTable<TRow>(Table<TRow,TRow> table):TriggerTable<TRow,TRow> where TRow:struct{
        protected override bool CapturesAppliedRows=>true;
        public override IEnumerable<object> Rows()=>table.Cast<object>();
        public override object Read(object key)=>table[(TRow)key];
        protected override void WriteInsert(IEnumerable<TRow> rows,long count,Action<TRow>? capture){
            try{
                var added=table is TransactionCollection<TRow,TRow> native
                    ?native.InsertRangeCore(rows,capture,notifyAfterWrite:false,rejectDuplicate:true)
                    :((StoredTable<TRow>)table).InsertRange(rows,capture);
                if(added!=count){throw new SqlQueryException("Duplicate primary key in trigger insert.",2627);}
            }catch(PrimaryKeyViolationException){throw new SqlQueryException("Duplicate primary key in trigger insert.",2627);}
        }
        protected override void WriteUpdate(ExecutionScope resources,IEnumerable<(TRow Key,TRow Row)> rows,Action<TRow,TRow>? capture){
            using var replacements=new global::Seamless.Linq.ScopedLookup<TRow,TRow>(resources,resources.Codecs.GetEqualityComparer<TRow>());
            using var keys=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRow>(resources);
            foreach(var (key,row) in rows){replacements.Add(key,row);keys.Append(key);}
            keys.Seal();
            TRow Find(TRow row)=>replacements.FindGroup(row,out _)!.Single();
            try{
                var updated=table is TransactionCollection<TRow,TRow> native
                    ?native.UpdateRangeCore(keys,Find,null,capture,notifyAfterWrite:false)
                    :((StoredTable<TRow>)table).UpdateRange(keys,Find,capture);
                if(updated!=keys.LongCount){throw new SqlQueryException("A trigger update could not replace its row.",3960);}
            }catch(PrimaryKeyViolationException){throw new SqlQueryException("Duplicate primary key in trigger update.",2627);}
        }
    }

    private sealed class TypedTable<TKey,TRow>(TransactionCollection<TKey,TRow> table):TriggerTable<TKey,TRow> where TKey:struct where TRow:struct{
        public override IEnumerable<object> Rows()=>table.Cast<object>();
        public override object Read(object key)=>table[(TKey)key];
        protected override void WriteInsert(IEnumerable<TRow> rows,long count,Action<TRow>? capture){
            if(table.InsertRange(rows,null,notifyAfterWrite:false)!=count){
                throw new SqlQueryException("Duplicate primary key in trigger insert.",2627);
            }
        }
        protected override void WriteUpdate(ExecutionScope resources,IEnumerable<(TKey Key,TRow Row)> rows,Action<TRow,TRow>? capture)=>table.ReplaceMany(rows);
    }

    private sealed class LegacyGatewayTable<TKey,TRow>(StoredTable<TKey,TRow> table):TriggerTable<TKey,TRow> where TKey:struct where TRow:struct{
        public override IEnumerable<object> Rows()=>table.Cast<object>();
        public override object Read(object key)=>table[(TKey)key];
        protected override void WriteInsert(IEnumerable<TRow> rows,long count,Action<TRow>? capture){
            if(table.AddRange(rows)!=count){throw new SqlQueryException("Duplicate primary key in trigger insert.",2627);}
        }
        protected override void WriteUpdate(ExecutionScope resources,IEnumerable<(TKey Key,TRow Row)> rows,Action<TRow,TRow>? capture){
            foreach(var (key,row) in rows){
                if(!table.Replace(key,row)){throw new SqlQueryException("A trigger update could not replace its row.",3960);}
            }
        }
    }
}
