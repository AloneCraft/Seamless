using System.Data;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Seamless.Transactions;
using Seamless.Execution;

namespace Seamless.Database.SqlServer;

internal static class SqlServerImportedAfterTriggers{
    private static readonly ConditionalWeakTable<Type,Metadata> databases=new();
    private static readonly AsyncLocal<Statement?> currentStatement=new();

    internal static bool CanBind(DatabaseCatalog catalog,TriggerCatalog trigger,IReadOnlySet<(string Schema,string Table)>? fullRowTables=null){
        if(trigger.IsDisabled||trigger.IsInsteadOf||trigger.UsesPublishedTriggerRule||trigger.Program is not{} program){return false;}
        try{
            _=program.BindAfter(relation=>{
                var table=catalog.Schemas.FirstOrDefault(item=>item.Name==relation.Schema)?.Tables.FirstOrDefault(item=>item.Name==relation.Name);
                if(table?.PrimaryKey is{} primary){return primary.Columns.Select(static key=>key.Name).ToArray();}
                return table is not null&&fullRowTables?.Contains((relation.Schema!,table.Name))==true
                    ?table.Columns.Where(static column=>column.ComputedDefinition is null||column.IsComputedPersisted).Select(static column=>column.Name).ToArray()
                    :[];
            });
            return true;
        }catch(NotSupportedException){return false;}
    }

    internal static class For<TRow>{
        private static readonly bool HasTableRules=SqlTableDeclarations.IsDeclared(typeof(TRow));

        internal static Action<IReadOnlyList<TRow>,IReadOnlyList<TRow>,global::System.Data.StatementType>? Connect(DatabaseContainer database,TransactionScope? scope,DatabaseTransactionState? legacy=null,StatementType? eventFilter=null){
            if(!HasTableRules||!SqlServerImportedInsertTriggers.For<TRow>.HasTrigger){return null;}
            if(database.Options.GatewayProfile is not null){return null;}
            if(DatabaseNames.SqlTableOf(database.GetType(),typeof(TRow)) is not{} source){return null;}
            var metadata=databases.GetValue(database.GetType(),static type=>new(type));
            if(!metadata.Events.TryGetValue((source.Schema,source.Name),out var events)){return null;}
            if(eventFilter is{} kind&&!events.Contains(ToTriggerAction(kind,0,0))){return null;}
            return (inserted,deleted,statementType)=>{
                var operation=ToTriggerAction(statementType,inserted.Count,deleted.Count);
                if(!events.Contains(operation)){return;}
                metadata.Run(database,scope,source.Schema,source.Name,operation,null,new BoxedRows<TRow>(inserted),new BoxedRows<TRow>(deleted),legacy:legacy,runEmpty:true);
            };
        }

        private static TriggerActionType ToTriggerAction(StatementType statementType,int inserted,int deleted)=>statementType switch{
            global::System.Data.StatementType.Insert=>TriggerActionType.Insert,
            global::System.Data.StatementType.Delete=>TriggerActionType.Delete,
            global::System.Data.StatementType.Update=>TriggerActionType.Update,
            _ when inserted==0=>TriggerActionType.Delete,
            _ when deleted==0=>TriggerActionType.Insert,
            _=>TriggerActionType.Update
        };
    }

    internal sealed class BoxedRows<TRow>(IReadOnlyList<TRow> rows):IReadOnlyList<object>{
        public int Count=>rows.Count;
        public object this[int index]=>rows[index]!;
        public IEnumerator<object> GetEnumerator(){foreach(var row in rows){yield return row!;}}
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }

    private abstract class StatementRows:IDisposable{
        internal abstract IReadOnlyList<object> Inserted{get;}
        internal abstract IReadOnlyList<object> Deleted{get;}
        internal abstract void Add(object? inserted,object? deleted);
        internal abstract void Seal();
        public abstract void Dispose();
    }

    private sealed class StatementRows<TRow>:StatementRows{
        private readonly global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRow> inserted,deleted;
        internal StatementRows(ExecutionScope resources){
            this.inserted=new(resources);
            try{this.deleted=new(resources);}catch{this.inserted.Dispose();throw;}
        }
        internal override IReadOnlyList<object> Inserted=>new BoxedRows<TRow>(this.inserted);
        internal override IReadOnlyList<object> Deleted=>new BoxedRows<TRow>(this.deleted);
        internal void Add(IEnumerable<TRow> inserted,IEnumerable<TRow> deleted){
            foreach(var row in inserted){this.inserted.Append(row);}
            foreach(var row in deleted){this.deleted.Append(row);}
        }
        internal override void Add(object? inserted,object? deleted){
            if(inserted is not null){this.inserted.Append((TRow)inserted);}
            if(deleted is not null){this.deleted.Append((TRow)deleted);}
        }
        internal RowChanges<TRow> Changes=>new(this.inserted,this.deleted);
        internal override void Seal(){this.inserted.Seal();this.deleted.Seal();}
        public override void Dispose(){try{this.inserted.Dispose();}finally{this.deleted.Dispose();}}
    }

    internal static Action<TransactionScope?,Statement>? BindAuthored<TRow>(DatabaseContainer database,string path,TriggerActionType operation){
        var kind=operation switch{
            TriggerActionType.Insert=>StatementType.Insert,
            TriggerActionType.Update=>StatementType.Update,
            TriggerActionType.Delete=>StatementType.Delete,
            _=>throw new ArgumentOutOfRangeException(nameof(operation))
        };
        return database.AuthoredTableAfter<TRow>(path,kind) is{} trigger
            ?(scope,statement)=>database.InvokeAuthoredTableTrigger(scope,trigger,statement.Changes<TRow>())
            :null;
    }

    internal static Statement? BeginStatement(DatabaseContainer database,TransactionScope? scope,string path,string schema,string table,
        TriggerActionType operation,IReadOnlySet<string>? setColumns,Func<SqlObjectName,SqlRoutine?> findRoutine,
        Func<SqlObjectName,string,(bool Handled,object? Value)>? omitted,Action<SqlServerTriggerProgram.Mutation>? authorize,
        Action<TransactionScope?,Statement>? authored){
        var metadata=omitted is null?null:databases.GetValue(database.GetType(),static type=>new(type));
        var hasImported=metadata is not null&&metadata.Events.TryGetValue((schema,table),out var events)&&events.Contains(operation);
        if(!hasImported&&authored is null){return null;}
        return new(database,scope,path,schema,table,operation,hasImported,statement=>{
            if(hasImported){
                metadata!.Run(database,scope,schema,table,operation,setColumns,statement.Inserted,statement.Deleted,
                    findRoutine,omitted,authorize,statement.MarkRollbackOnly,statement.RecordErrorProcedure);
            }
            authored?.Invoke(scope,statement);
        });
    }

    internal static bool CollectsPath(DatabaseContainer database,string path)=>currentStatement.Value?.CollectsPath(database,path)==true;

    internal static Statement? ForWrite(DatabaseContainer database,TransactionScope scope,string path)=>
        currentStatement.Value is{} statement&&statement.Matches(database,scope,path)?statement:null;

    internal static bool CollectsInsertProjection(DatabaseContainer database,string schema,string table)=>
        currentStatement.Value?.CollectsInsert(database,schema,table)==true;

    internal static void CaptureLegacyGatewayRow(DatabaseContainer database,string path,object? inserted,object? deleted){
        if(currentStatement.Value is{} statement&&statement.Matches(database,null,path)){
            statement.CaptureRow(inserted,deleted);
        }
    }

    internal sealed class Statement:IDisposable{
        private readonly DatabaseContainer database;
        private readonly TransactionScope? scope;
        private readonly string path,schema,table;
        private readonly TriggerActionType operation;
        private readonly bool hasImported;
        private readonly Action<Statement> run;
        private readonly Statement? previous;
        private ExecutionScope? resources;
        private StatementRows? rows;
        private readonly List<ErrorProcedure> errorProcedures=[];
        private bool rollbackOnly;
        private bool collecting=true;
        internal bool IsRollbackOnly=>this.rollbackOnly||this.scope?.IsRollbackOnly==true;

        internal Statement(DatabaseContainer database,TransactionScope? scope,string path,string schema,string table,TriggerActionType operation,bool hasImported,
            Action<Statement> run){
            this.database=database;this.scope=scope;this.path=path;this.schema=schema;this.table=table;this.operation=operation;this.hasImported=hasImported;this.run=run;
            this.previous=currentStatement.Value;
            currentStatement.Value=this;
        }

        internal bool Matches(DatabaseContainer db,TransactionScope? tx,string path)=>
            this.CollectsPath(db,path)&&ReferenceEquals(tx,this.scope);

        internal bool CollectsPath(DatabaseContainer db,string path)=>
            this.collecting&&ReferenceEquals(db,this.database)&&this.path==path;

        internal bool CollectsInsert(DatabaseContainer db,string schema,string table)=>
            this.hasImported&&this.operation==TriggerActionType.Insert&&this.CollectsSource(db,schema,table);

        internal bool CollectsSource(DatabaseContainer db,string schema,string table)=>
            this.collecting&&ReferenceEquals(db,this.database)&&schema==this.schema&&table==this.table;

        internal void Capture<TRow>(IReadOnlyList<TRow> inserted,IReadOnlyList<TRow> deleted){
            if(this.operation==TriggerActionType.Update&&inserted.Count!=deleted.Count){
                throw new InvalidOperationException("A trigger UPDATE must supply both row versions.");
            }
            this.rows??=new StatementRows<TRow>(this.resources??=this.database.ExecutionResources.CreateChild());
            ((StatementRows<TRow>)this.rows).Add(inserted,deleted);
        }

        internal void CaptureRow(object? inserted,object? deleted){
            if((inserted??deleted) is not{} row){return;}
            if(this.rows is null){
                this.rows=RowMembers.Of(row.GetType()).Accept(new RowsFactory(this.resources??=this.database.ExecutionResources.CreateChild()));
            }
            this.rows.Add(inserted,deleted);
        }

        private sealed class RowsFactory(ExecutionScope resources):IRowTypeVisitor<StatementRows>{
            public StatementRows Row<TRow>(RowMembers<TRow> members)=>new StatementRows<TRow>(resources);
        }

        internal RowChanges<TRow> Changes<TRow>()=>this.rows is null?new([],[]):((StatementRows<TRow>)this.rows).Changes;
        internal IReadOnlyList<object> Inserted=>this.rows?.Inserted??[];
        internal IReadOnlyList<object> Deleted=>this.rows?.Deleted??[];
        internal IReadOnlyList<ErrorProcedure> ErrorProcedures=>this.errorProcedures;
        internal void Complete(){
            this.collecting=false;
            try{this.rows?.Seal();this.run(this);}
            finally{this.DisposeRows();}
        }
        internal void RecordErrorProcedure(SqlServerTriggerProgram.Relation routine,Exception error)=>
            this.errorProcedures.Add(new(routine,error,this.rollbackOnly));
        internal void MarkRollbackOnly(){
            this.rollbackOnly=true;
        }
        private void DisposeRows(){
            var rows=this.rows;var resources=this.resources;
            this.rows=null;this.resources=null;
            try{rows?.Dispose();}finally{resources?.Dispose();}
        }
        public void Dispose(){try{this.DisposeRows();}finally{currentStatement.Value=this.previous;}}
    }

    internal sealed record ErrorProcedure(SqlServerTriggerProgram.Relation Routine,Exception Error,bool AfterRollback);

    // 取り込んだ既定値の読み取り。列ごとに1回だけ選び、行ごとには直接呼ぶ。
    private abstract class DefaultReader{
        internal abstract object? Read(string column);
    }
    private sealed class DefaultReader<TRow,TValue>:DefaultReader{
        internal override object? Read(string column)=>GeneratedSqlTableDefaults<TRow>.Read<TValue>(column);
    }

    private sealed class Metadata{
        internal SeamlessCatalog Catalog{get;}
        internal Dictionary<string,DatabaseTableDeclaration> Declarations{get;}
        internal Dictionary<(string Schema,string Name),HashSet<TriggerActionType>> Events{get;}=[];
        private readonly Dictionary<(string Schema,string Name),(MethodInfo Method,SqlType SqlType)> scalars=[];
        private readonly Dictionary<(string Schema,string Name),(MethodInfo Method,SqlRoutineSignature? Signature)> errorProcedures=[];
        private readonly Dictionary<(string Schema,string Table,string Column),(ColumnCatalog Column,Lazy<DefaultReader> Default)> columns=[];
        private readonly ConstructorInfo? transaction;
        private readonly MethodInfo? procedureReceiver;

        internal Metadata(Type type){
            this.Catalog=SeamlessCatalogReader.Read(type);
            this.Declarations=DatabaseTableDeclaration.Read(type).ToDictionary(static table=>table.Path,StringComparer.Ordinal);
            this.transaction=type.GetNestedType("TypedTransaction")?.GetConstructor(BindingFlags.Instance|BindingFlags.NonPublic,
                binder:null,[type,typeof(TransactionScope)],modifiers:null);
            this.procedureReceiver=type.GetMethod("__OpenProcedureReceiver",BindingFlags.Instance|BindingFlags.NonPublic);
            foreach(var schema in this.Catalog.Catalog.Schemas){
                foreach(var table in schema.Tables){
                    var export=this.Catalog.Tables.SingleOrDefault(item=>item.Schema==schema.Name&&item.Name==table.Name);
                    if(export is null||export.Blocked||!this.Declarations.TryGetValue(export.ObjectName,out var declaration)){continue;}
                    var row=declaration.Property.PropertyType.GenericTypeArguments[^1];
                    foreach(var column in table.Columns){
                        var property=export.Columns.SingleOrDefault(item=>item.Name==column.Name);
                        if(property is not null&&row.GetProperty(property.PropertyName) is{} field){
                            this.columns.Add((schema.Name,table.Name,column.Name),(column,new(()=>(DefaultReader)Activator.CreateInstance(typeof(DefaultReader<,>).MakeGenericType(row,field.PropertyType))!)));
                        }
                    }
                    foreach(var trigger in table.Triggers){
                        if(!CanBind(this.Catalog.Catalog,trigger,this.Catalog.FullRowTables)){continue;}
                        if(!this.Events.TryGetValue((schema.Name,table.Name),out var events)){
                            this.Events.Add((schema.Name,table.Name),events=[]);
                        }
                        events.UnionWith(trigger.Program!.Events);
                    }
                }
            }
            var types=type.Assembly.GetTypes();
            foreach(var owner in types.Where(item=>item.Namespace==type.Namespace+".Functions")){
                foreach(var method in owner.GetMethods(BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly)){
                    var parameters=method.GetParameters();
                    if(parameters.Length!=1){continue;}
                    var receiverSchema=DatabaseNames.ReceiverSchema(parameters[0].ParameterType);
                    var schema=receiverSchema??"dbo";
                    var routineName=DatabaseNames.Of(method);
                    var signature=SqlRoutineSignatures.Find(type,schema,routineName);
                    var runtime=Nullable.GetUnderlyingType(method.ReturnType)??method.ReturnType;
                    if(runtime==typeof(DateTime)&&(signature is null&&receiverSchema is not null||signature is {ReturnSqlType:"datetime",ParameterTypes:[]})){
                        // [名前] スキーマは受け手(第1引数)の読み取り口、名前はメソッド名(違うときは SqlName)。
                        this.scalars.Add((schema,routineName),(method,new(signature?.ReturnSqlType??"datetime2",runtime)));
                    }
                }
            }
            foreach(var owner in types.Where(item=>item.Namespace==type.Namespace+".Procedures")){
                foreach(var method in owner.GetMethods(BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly)){
                    if(method.ReturnType!=typeof(int)&&method.ReturnType!=typeof(void)){continue;}
                    var parameters=method.GetParameters();
                    if(parameters.Length<2||parameters[0].ParameterType.DeclaringType!=type&&DatabaseNames.ReaderDatabase(parameters[0].ParameterType)!=type
                        ||(parameters[1].ParameterType!=typeof(ISqlProcedureControl)&&parameters[1].ParameterType!=typeof(ISqlProcedureWriteControl))){continue;}
                    var schema=DatabaseNames.ReceiverSchema(parameters[0].ParameterType)??"dbo";
                    var name=DatabaseNames.Of(method);
                    var signature=SqlRoutineSignatures.Find(type,schema,name);
                    var optionalOutput=SqlRoutineSignatures.OptionalOutputOverload(method);
                    var declared=method.IsDefined(typeof(ProcedureAttribute),false)
                        &&(parameters.Length==2&&parameters[1].ParameterType==typeof(ISqlProcedureControl)||optionalOutput is not null);
                    if(declared||signature is {ReturnSqlType:null}){
                        this.errorProcedures.Add((schema,name),(optionalOutput??method,signature));
                    }
                }
            }
        }

        internal SqlRoutine? FindRoutine(DatabaseContainer db,TransactionScope scope,SqlObjectName name){
            if(this.transaction is null||!this.scalars.TryGetValue((name.Schema,name.Name),out var found)){return null;}
            return new(name,null,new([],found.SqlType,true,_=>{
                var outer=CompiledCall.Invoke(this.transaction,null,db,scope)!;
                var receiverType=found.Method.GetParameters()[0].ParameterType;
                var property=outer.GetType().GetProperties().Single(item=>receiverType.IsAssignableFrom(item.PropertyType));
                return CompiledCall.Invoke(found.Method,null,RowGetters.Of(outer.GetType(),property.Name)(outer));
            }));
        }

        internal void Run(DatabaseContainer database,TransactionScope? scope,string schema,string source,TriggerActionType operation,
            IReadOnlySet<string>? setColumns,IReadOnlyList<object> inserted,IReadOnlyList<object> deleted,
            Func<SqlObjectName,SqlRoutine?>? findRoutine=null,Func<SqlObjectName,string,(bool Handled,object? Value)>? omitted=null,
            Action<SqlServerTriggerProgram.Mutation>? authorize=null,Action? rollback=null,
            Action<SqlServerTriggerProgram.Relation,Exception>? callErrorProcedure=null,DatabaseTransactionState? legacy=null,bool runEmpty=false){
            if(!runEmpty&&inserted.Count==0&&deleted.Count==0){return;}
            var time=SqlSession.ForCurrentStatement().StatementTime;
            using var clock=SqlSession.EnterStatement(time);
            List<(SqlServerTriggerProgram.Relation Routine,Exception Error)>? deferred=null;
            if(callErrorProcedure is null&&(scope??legacy?.SharedScope) is{} nativeScope){
                rollback=()=>{
                    if(deferred is not null){return;}
                    deferred=[];
                    nativeScope.OnReleased(()=>{
                        foreach(var (routine,error) in deferred){this.RunErrorProcedure(database,null,routine,error);}
                    });
                    if(legacy is not null){legacy.Aborted=true;}
                    nativeScope.MarkRollbackOnly();
                };
                callErrorProcedure=(routine,error)=>{
                    if(deferred is null){this.RunErrorProcedure(database,nativeScope,routine,error,legacy is not null);}
                    else{deferred.Add((routine,error));}
                };
            }
            var tables=new SqlServerAfterTriggerTables(database,scope,this.Catalog,this.Declarations,schema,source,
                inserted,deleted,name=>findRoutine?.Invoke(name)??(scope is null?null:this.FindRoutine(database,scope,name)),rollback);
            ArgumentNullException.ThrowIfNull(callErrorProcedure);
            tables.RunImported(operation,setColumns,Omitted,callErrorProcedure,new(){StatementTimestamp=time},authorize);

            object? Omitted(SqlObjectName table,string name){
                if(omitted?.Invoke(table,name) is {Handled:true} supplied){return supplied.Value;}
                return this.OmittedValue(database,tables,table,name);
            }
        }

        private void RunErrorProcedure(DatabaseContainer database,TransactionScope? scope,SqlServerTriggerProgram.Relation routine,Exception error,bool legacy=false){
            try{
                if(scope is not null){
                    new ErrorControl(this,database,scope,error,autocommit:false,legacy:legacy).Execute(routine.Schema!,routine.Name);
                    return;
                }
                var independent=database.BeginTransactionScopeAsync().AsTask().GetAwaiter().GetResult();
                try{
                    new ErrorControl(this,database,independent,error,autocommit:true).Execute(routine.Schema!,routine.Name);
                    independent.CommitAsync().AsTask().GetAwaiter().GetResult();
                }finally{independent.DisposeAsync().AsTask().GetAwaiter().GetResult();}
            }catch(Exception failure){
                error.Data["Imported trigger procedure "+routine.Schema+"."+routine.Name]=failure.Message;
            }
        }

        private sealed class ErrorControl(Metadata metadata,DatabaseContainer database,TransactionScope scope,Exception original,bool autocommit,bool legacy=false):ISqlProcedureWriteControl{
            private int depth;
            public SqlProcedureError? Error{get;private set;}=new(
                original is TableCheckException?547:(original as SqlQueryException)?.Number??50000,
                16,original is TableCheckException?0:1,original.Data[SqlServerTriggerProgram.TriggerFailureName] as string,
                original.Data[SqlServerTriggerProgram.TriggerFailureLine] as int? ?? (original as SqlQueryException)?.Line??0,original.Message);
            public short TransactionState=>scope.IsRollbackOnly?(short)-1:autocommit?(short)0:(short)1;
            public string CurrentUser=>"dbo";
            public decimal? LastIdentity{get;private set;}

            // トリガー内部の呼び出しはメッセージを収集し、クライアントへの行数通知を発行しない。
            public void SuppressRowCountNotification(){}

            public void Write<TRow>(ResultSet<TRow> result)=>throw new SqlQueryException("This trigger error procedure cannot return a result set.",40515);

            public void Write(ResultSet result)=>throw new SqlQueryException("This trigger error procedure cannot return a result set.",40515);

            public int DeleteWhere<TRow>(string schema,string table,Func<TRow,bool> predicate)=>
                throw new SqlQueryException("This trigger error procedure cannot delete rows.",40515);

            public int UpdateWhere<TRow,TValue>(string schema,string table,string property,Func<TRow,bool> predicate,Func<TRow,TValue> value)=>
                throw new SqlQueryException("This trigger error procedure cannot update rows.",40515);

            public void RollbackTransaction()=>throw new SqlQueryException("This trigger error procedure cannot roll back a transaction.",40515);

            public T? AssignWithAnsiWarningsOff<T>(Func<T?> convert,int errorNumber,int errorState,int statementLine) where T:struct=>
                throw new SqlQueryException("This trigger error procedure cannot change arithmetic behavior.",40515);

            public void Print(string? text){
                if(text is null){return;}
                const string key="Imported trigger messages";
                if(original.Data[key] is not List<string> messages){original.Data[key]=messages=[];}
                messages.Add(text);
            }

            public IDisposable EnterTry()=>new RestoreError(this,this.Error);

            public IDisposable EnterCatch(SqlQueryException error,int statementLine){
                var restore=new RestoreError(this,this.Error);
                this.Error=new(error.Number,16,0,null,error.Line==0?statementLine:error.Line,error.Message);
                return restore;
            }

            public void Execute(string schema,string procedure){
                if(metadata.procedureReceiver is not{} open||!metadata.errorProcedures.TryGetValue((schema,procedure),out var routine)){
                    throw new SqlQueryException($"Published trigger procedure is unavailable: {schema}.{procedure}",2812);
                }
                if(this.depth>=32){throw new SqlQueryException("The maximum procedure nesting level was exceeded.",217);}
                var method=routine.Method;
                var parameters=method.GetParameters();
                var arguments=new object?[parameters.Length];
                Action<string,bool> demand=static (_,_)=>{};
                for(var index=2;index<parameters.Length;index++){
                    var parameter=parameters[index];
                    if(parameter.HasDefaultValue){arguments[index]=parameter.DefaultValue;}
                    else if(routine.Signature?.ParameterDefaults.SingleOrDefault(item=>item.Ordinal==index-2) is{} declared){arguments[index]=declared.Value;}
                    else{throw new SqlQueryException($"Trigger procedure {schema}.{procedure} requires parameter {parameter.Name}.",201);}
                }
                arguments[0]=CompiledCall.Invoke(open,database,parameters[0].ParameterType,scope,demand);
                arguments[1]=this;
                this.depth++;
                try{CompiledCall.Invoke(method,null,arguments);}
                finally{this.depth--;}
            }

            public void Insert(string schema,string table,string[] columns,object?[] values){
                var tables=new SqlServerAfterTriggerTables(database,legacy?null:scope,metadata.Catalog,metadata.Declarations,schema,table,[],[],
                    name=>metadata.FindRoutine(database,scope,name));
                var mutation=new SqlServerTriggerProgram.Mutation(new(table,schema,null),[],columns.Select(static name=>new SqlServerTriggerProgram.MutationColumn(name)).ToArray(),string.Empty);
                tables.Apply(mutation,[(Array.Empty<object?>(),values)],(target,name)=>{
                    var value=metadata.OmittedValue(database,tables,target,name);
                    if(metadata.columns[(target.Schema,target.Name,name)].Column.IsIdentity){this.LastIdentity=Convert.ToDecimal(value,CultureInfo.InvariantCulture);}
                    return value;
                },static _=>{});
            }

            private sealed class RestoreError(ErrorControl owner,SqlProcedureError? previous):IDisposable{
                public void Dispose()=>owner.Error=previous;
            }
        }

        private object? OmittedValue(DatabaseContainer database,SqlServerAfterTriggerTables tables,SqlObjectName table,string name){
            if(!this.columns.TryGetValue((table.Schema,table.Name,name),out var omitted)){
                throw new SqlQueryException("Trigger insert column is unavailable: "+table.Name+"."+name,207);
            }
            if(omitted.Column.IsIdentity){
                return database.ReserveImportedTriggerIdentity(tables.Scope,table,omitted.Column,()=>tables.ReadIdentityBoundary(table,omitted.Column));
            }
            if(SqlServerImportedDefaults.CanApply(omitted.Column)){
                return omitted.Default.Value.Read(name);
            }
            if(omitted.Column.DefaultExpression is not null){
                throw new SqlQueryException("The imported SQL default for a trigger insert is unavailable: "+table.Name+"."+name,40515);
            }
            return null;
        }
    }
}
