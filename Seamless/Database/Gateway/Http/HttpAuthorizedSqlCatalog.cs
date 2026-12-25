using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Security;

namespace Seamless.Database.Gateway.Http;

internal sealed class HttpAuthorizedSqlCatalog(DatabaseRegistry registry,HttpGatewayAuthorization authorization,AuthorizationLease operation,
    Func<SqlObjectName,SqlTable?>? metadata=null,string? definitionDatabase=null):ISqlCatalog{
    private readonly Dictionary<(SqlObjectName Name,SqlDefinitionKind Kind),IReadOnlyList<Guid>> definitions=[];
    private (string Database,IReadOnlyList<Guid> Resources)? delegatedRead;
    public long Generation=>registry.Generation;
    public bool CanCachePlans=>false;
    public SqlSchemaResolution SchemaResolution=>registry.SchemaResolution;
    internal SecuritySubjectId Subject=>operation.Audit.Subject;
    internal string CurrentDatabaseUser(string database,IDatabaseAdapter adapter)=>authorization.CurrentDatabaseUser(operation,database,adapter);
    internal int? CurrentDatabaseRole(string database,IDatabaseAdapter adapter,string? role)=>authorization.CurrentDatabaseRole(operation,database,adapter,role);

    internal HttpAuthorizedSqlCatalog ForDynamicSql(string database)=>new(registry,authorization,operation,definitionDatabase:database);

    public long GetGeneration(string database){
        this.DemandDatabase(database);
        return registry.GetGeneration(database);
    }

    public string? GetDatabaseCollation(string database){
        this.DemandDatabase(database);
        return registry.GetDatabaseCollation(database);
    }

    public IDisposable? AcquireRead(IReadOnlyCollection<string> databases,CancellationToken cancellationToken=default){
        operation.ThrowIfCancellationRequested();
        return registry.AcquireRead(databases,cancellationToken);
    }

    public SqlTable FindTable(SqlObjectName name){
        this.DemandDatabase(name.Database);
        if(SystemCatalogEmulator.IsMetadataSchema(name.Schema)){
            return registry.FindAuthorizedMetadataTable(name,
                (database,table)=>authorization.CanAccessTable(operation,database.Name,database.Adapter,table,SecurityPermission.Discover),
                (database,view)=>view.NativeRows is not null||authorization.AccessSqlObject(operation,database.Adapter,new(database.Name,view.Schema,view.Name),
                    SecurityResourceKind.View,SecurityPermission.Discover) is not null,
                (database,view)=>authorization.AccessSqlObject(operation,database.Adapter,new(database.Name,view.Schema,view.Name),
                    SecurityResourceKind.View,SecurityPermission.Discover|SecurityPermission.ReadSource) is not null,
                (database,routine,source)=>{
                    var kind=SystemCatalogEmulator.MetadataRoutineKind(routine) switch{
                        RoutineKind.StoredProcedure=>SecurityResourceKind.Procedure,
                        RoutineKind.ScalarFunction=>SecurityResourceKind.ScalarFunction,
                        RoutineKind.TableFunction=>SecurityResourceKind.TableFunction,
                        _=>throw new InvalidOperationException("The routine has no catalog kind.")
                    };
                    var permission=SecurityPermission.Discover;
                    if(source){permission|=SecurityPermission.ReadSource;}
                    return !source&&routine.IsPublishedReadFunction||
                        authorization.AccessSqlObject(operation,database.Adapter,new(database.Name,routine.Schema,routine.Name),kind,permission) is not null;
                },(database,schema)=>authorization.CanDiscoverSchema(operation,database.Name,database.Adapter,schema),
                (database,table)=>authorization.CanAccessTable(operation,database.Name,database.Adapter,table,SecurityPermission.ReadSource),
                operation.Snapshot.EnabledRoleNames)
                ??throw new SqlQueryException("Invalid object name '"+name.Name+"'.",208);
        }
        if(name.Name.StartsWith('#')){
            return registry.FindAuthorizedTable(name,this.DemandTable,this.DemandView)
                ??throw new SqlQueryException("Invalid object name '"+name.Name+"'.",208);
        }
        return metadata?.Invoke(name)??registry.FindAuthorizedTable(name,this.DemandTable,this.DemandView)??throw Denied();
    }

    public SqlRoutine FindRoutine(SqlObjectName name){
        this.DemandDatabase(name.Database);
        IDatabaseAdapter? boundAdapter=null;
        HttpSqlObjectBinding? access=null;
        var entry=registry.FindAuthorizedSqlRoutine(name,RoutineKind.ScalarFunction,(adapter,target,routine)=>{
            boundAdapter=adapter;
            if(!routine.IsPublishedReadFunction){
                access=authorization.AccessSqlObject(operation,adapter,target,SecurityResourceKind.ScalarFunction,SecurityPermission.Execute)??throw Denied();
                this.definitions[(target,SqlDefinitionKind.ScalarFunction)]=access.DelegatedReadResources;
            }
        })??throw Denied();
        if(entry.Definition.ScalarReader is not{} scalar){return new(entry.Name,entry.Definition.Definition,entry.Definition.Native);}
        if(boundAdapter is not InProcessDatabaseAdapter native){throw Denied();}
        return new(entry.Name,entry.Definition.Definition,scalar.Bind(args=>this.ExecuteReaderScalar(entry.Name,native,scalar,access,args)));
    }

    SqlNativeTableRoutine? ISqlCatalog.FindTableRoutine(SqlObjectName name){
        this.DemandDatabase(name.Database);
        InProcessDatabaseAdapter? native=null;
        HttpSqlObjectBinding? access=null;
        var entry=registry.FindAuthorizedSqlRoutine(name,RoutineKind.TableFunction,(adapter,target,routine)=>{
            native=adapter as InProcessDatabaseAdapter;
            if(!routine.IsPublishedReadFunction){
                access=authorization.AccessSqlObject(operation,adapter,target,SecurityResourceKind.TableFunction,SecurityPermission.Read)??throw Denied();
            }
        })??throw Denied();
        if(native is null){throw Denied();}
        var reader=entry.Definition.TableReader??throw new SqlQueryException("The table function does not have an executable C# body.",40515);
        (Func<string> UserName,Func<string?,int?> Role,Func<string> OriginalLogin) identity=(
            ()=>authorization.CurrentDatabaseUser(operation,entry.Name.Database,native),
            role=>authorization.CurrentDatabaseRole(operation,entry.Name.Database,native,role),
            ()=>authorization.OriginalSqlLogin(operation)
        );
        return reader.Bind((args,scope)=>DatabaseRegistry.RunTableReader(native,reader,args,scope,DemandFor(scope),identity),
            (args,scope)=>DatabaseRegistry.TableReaderHasRows(native,reader,args,scope,DemandFor(scope),identity));

        Action<string,bool> DemandFor(global::Seamless.Execution.ExecutionScope scope){
            operation.ThrowIfCancellationRequested();
            return (path,write)=>{
                scope.ThrowIfUnavailable();
                if(write||access is not null&&!authorization.CanAccessTable(operation,entry.Name.Database,native,native.ProcedureTable(path),SecurityPermission.Read,access.DelegatedReadResources)){
                    throw Denied();
                }
            };
        }
    }

    private object? ExecuteReaderScalar(SqlObjectName name,InProcessDatabaseAdapter adapter,NativeScalarReader scalar,HttpSqlObjectBinding? access,
        IReadOnlyList<object?> arguments){
        operation.ThrowIfCancellationRequested();
        var session=DatabaseRegistry.CurrentSqlSession??throw new SqlQueryException("The function requires an active SQL session.",40515);
        var manager=adapter.GatewayTransactions??throw new SqlQueryException("The function database is unavailable.",208);
        using var read=manager.AcquireRead(session,adapter);
        return manager.ExecuteNativeOperation(session,()=>{
            using var receiver=new RoutineReceiverLease(adapter,scalar.Receiver,session.SnapshotTransaction?.Scope,(path,write)=>{
                session.CancellationToken.ThrowIfCancellationRequested();
                if(write||access is not null&&!authorization.CanAccessTable(operation,name.Database,adapter,adapter.ProcedureTable(path),SecurityPermission.Read,access.DelegatedReadResources)){
                    throw new SqlQueryException("The identity is not permitted to use this SQL target.",229);
                }
            });
            return scalar.Invoke(receiver.Value,arguments);
        });
    }

    public IDisposable EnterDefinition(SqlObjectName name,SqlDefinitionKind kind){
        operation.ThrowIfCancellationRequested();
        if(!this.definitions.TryGetValue((name,kind),out var grants)){throw Denied();}
        return this.DelegateRead(name.Database,grants);
    }

    internal IDisposable EnterProcedure(SqlObjectName name,out DatabaseRoutineDefinition procedure){
        this.DemandDatabase(name.Database);
        HttpSqlObjectBinding? binding=null;
        procedure=registry.FindAuthorizedSqlRoutine(name,RoutineKind.StoredProcedure,(adapter,target,_)=>{
            binding=authorization.AccessSqlObject(operation,adapter,target,SecurityResourceKind.Procedure,SecurityPermission.Execute)??throw Denied();
        })?.Definition??throw Denied();
        return this.DelegateRead(name.Database,binding!.DelegatedReadResources);
    }

    private IDisposable DelegateRead(string database,IReadOnlyList<Guid> resources){
        var previous=this.delegatedRead;
        this.delegatedRead=(database,resources);
        return new DefinitionScope(this,previous);
    }

    private sealed class DefinitionScope(HttpAuthorizedSqlCatalog owner,(string Database,IReadOnlyList<Guid> Resources)? previous):IDisposable{
        public void Dispose()=>owner.delegatedRead=previous;
    }

    private void DemandDatabase(string database){
        if(definitionDatabase is not null&&!definitionDatabase.Equals(database,StringComparison.OrdinalIgnoreCase)){throw Denied();}
        if(!authorization.CanDiscover(operation,database)){throw Denied();}
    }

    private void DemandTable(string database,IDatabaseAdapter adapter,TableMetadata table){
        var delegated=this.delegatedRead is{} scope&&string.Equals(scope.Database,database,StringComparison.OrdinalIgnoreCase)?scope.Resources:null;
        if(!authorization.CanAccessTable(operation,database,adapter,table,SecurityPermission.Read,delegated)){throw Denied();}
    }

    internal void DemandProcedureTable(string database,InProcessDatabaseAdapter adapter,string path,bool write){
        this.DemandDatabase(database);
        var table=adapter.ProcedureTable(path);
        this.DemandTable(database,adapter,table);
        if(write&&!authorization.CanAccessTable(operation,database,adapter,table,SecurityPermission.Insert|SecurityPermission.Update|SecurityPermission.Delete)){throw Denied();}
    }

    internal void DemandMutation(string database,IDatabaseAdapter adapter,TableMetadata table,SqlCommandKind kind){
        var permission=kind switch{
            SqlCommandKind.Insert=>SecurityPermission.Insert,
            SqlCommandKind.Update=>SecurityPermission.Update|SecurityPermission.Read,
            SqlCommandKind.Delete=>SecurityPermission.Delete|SecurityPermission.Read,
            _=>throw Denied()
        };
        this.DemandTableWrite(database,adapter,table,permission);
    }

    internal void DemandDeleteAll(string database,IDatabaseAdapter adapter,TableMetadata table)=>
        this.DemandTableWrite(database,adapter,table,SecurityPermission.Delete);

    internal void DemandAlterTable(string database,IDatabaseAdapter adapter,TableMetadata table)=>
        this.DemandTableWrite(database,adapter,table,SecurityPermission.Edit|SecurityPermission.Apply);

    // 順序には自分の権限の欄が無い。同じ名前の表を更新できる権限(スキーマか DB への許可)で使える。
    internal void DemandSequence(string database,IDatabaseAdapter adapter,string schema,string sequence)=>
        this.DemandTableWrite(database,adapter,new(schema,sequence,[]),SecurityPermission.Update);

    private void DemandTableWrite(string database,IDatabaseAdapter adapter,TableMetadata table,SecurityPermission permission){
        this.DemandDatabase(database);
        if(table.SchemaName.Equals("sys",StringComparison.OrdinalIgnoreCase)||table.TableName.StartsWith('#')
            ||!authorization.CanAccessTable(operation,database,adapter,table,permission)){
            throw Denied();
        }
    }

    private void DemandView(IDatabaseAdapter adapter,SqlObjectName name,DatabaseViewDefinition view){
        if(view.NativeRows is not null){return;}
        var binding=authorization.AccessSqlObject(operation,adapter,name,SecurityResourceKind.View,SecurityPermission.Read)??throw Denied();
        this.definitions[(name,SqlDefinitionKind.View)]=binding.DelegatedReadResources;
    }

    private static HttpSessionException Denied()=>new(403,"The identity is not permitted to use this SQL target.");
}
