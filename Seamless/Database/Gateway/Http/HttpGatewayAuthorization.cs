using Seamless.Authentication;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Security;

namespace Seamless.Database.Gateway.Http;

public sealed record HttpSqlObjectBinding(Guid ResourceId,IReadOnlyList<Guid> DelegatedReadResources);

/// <summary>ホストが所有する認証器・現行認可ポリシー・DB識別子の解決。</summary>
public sealed class HttpGatewayAuthorization{
    internal OidcTokenVerifier Tokens{get;}
    private readonly Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>> beginOperation;
    private readonly Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>>? beginTransaction;
    private readonly Func<string,Guid?> databaseId;
    private readonly Func<IDatabaseAdapter,int,Guid?>? tableId;
    internal Func<IDatabaseAdapter,Guid?>? PublishedDatabaseResource{get;init;}
    internal DatabaseRegistry? OwnerRegistry{get;init;}
    internal IReadOnlyDictionary<SecuritySubjectId,string>? SqlLogins{get;init;}
    private readonly Func<IDatabaseAdapter,SecurityResourceKind,string,string,HttpSqlObjectBinding?>? sqlObject;
    internal bool SupportsTableAuthorization=>this.tableId is not null;
    internal bool SupportsSqlAuthorization=>this.tableId is not null||this.sqlObject is not null;
    internal bool SupportsTransactions=>this.beginTransaction is not null;
    public HttpGatewayAuthorization(OidcTokenVerifier tokens,AuthorizationManager policy,Func<string,Guid?> databaseId)
        :this(tokens,FromManager(policy),databaseId){}
    /// <summary>検証済みの主体に対し現行ポリシーで操作を開始する。現行版を確認できない場合はnullを返す。</summary>
    public HttpGatewayAuthorization(OidcTokenVerifier tokens,Func<AuthenticatedIdentity,CancellationToken,AuthorizationLease?> beginOperation,Func<string,Guid?> databaseId)
        :this(tokens,AsAsync(beginOperation),databaseId){}
    /// <summary>外部の認可元を待つ間に、HTTPの要求処理スレッドを占有しない。</summary>
    public HttpGatewayAuthorization(OidcTokenVerifier tokens,Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>> beginOperation,Func<string,Guid?> databaseId)
        :this(tokens,beginOperation,databaseId,null){}
    /// <summary>解決済みのDBと永続テーブルIDを、ホストが確認した共通認可リソースへ対応付ける。</summary>
    public HttpGatewayAuthorization(OidcTokenVerifier tokens,Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>> beginOperation,Func<string,Guid?> databaseId,Func<IDatabaseAdapter,int,Guid?>? tableId){
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(beginOperation);
        ArgumentNullException.ThrowIfNull(databaseId);
        this.Tokens=tokens;this.beginOperation=beginOperation;this.databaseId=databaseId;this.tableId=tableId;
    }
    public HttpGatewayAuthorization(OidcTokenVerifier tokens,Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>> beginOperation,Func<string,Guid?> databaseId,Func<IDatabaseAdapter,int,Guid?>? tableId,Func<IDatabaseAdapter,SecurityResourceKind,string,string,Guid?> sqlObjectId)
        :this(tokens,beginOperation,databaseId,tableId,WithoutDelegation(sqlObjectId)){}
    public HttpGatewayAuthorization(OidcTokenVerifier tokens,Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>> beginOperation,Func<string,Guid?> databaseId,Func<IDatabaseAdapter,int,Guid?>? tableId,Func<IDatabaseAdapter,SecurityResourceKind,string,string,HttpSqlObjectBinding?> sqlObject)
        :this(tokens,beginOperation,databaseId,tableId){
        ArgumentNullException.ThrowIfNull(sqlObject);
        this.sqlObject=sqlObject;
    }
    public HttpGatewayAuthorization(OidcTokenVerifier tokens,Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>> beginOperation,Func<string,Guid?> databaseId,Func<IDatabaseAdapter,int,Guid?>? tableId,Func<IDatabaseAdapter,SecurityResourceKind,string,string,HttpSqlObjectBinding?> sqlObject,Func<AuthenticatedIdentity,ValueTask<AuthorizationLease?>> beginTransaction)
        :this(tokens,beginOperation,databaseId,tableId,sqlObject,WithCancellationCheck(beginTransaction)){}
    public HttpGatewayAuthorization(OidcTokenVerifier tokens,Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>> beginOperation,Func<string,Guid?> databaseId,Func<IDatabaseAdapter,int,Guid?>? tableId,Func<IDatabaseAdapter,SecurityResourceKind,string,string,HttpSqlObjectBinding?> sqlObject,Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>> beginTransaction)
        :this(tokens,beginOperation,databaseId,tableId,sqlObject){
        ArgumentNullException.ThrowIfNull(beginTransaction);this.beginTransaction=beginTransaction;
    }
    private static Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>> WithCancellationCheck(Func<AuthenticatedIdentity,ValueTask<AuthorizationLease?>> beginTransaction){
        ArgumentNullException.ThrowIfNull(beginTransaction);
        return (identity,cancellation)=>{cancellation.ThrowIfCancellationRequested();return beginTransaction(identity);};
    }
    private static Func<IDatabaseAdapter,SecurityResourceKind,string,string,HttpSqlObjectBinding?> WithoutDelegation(Func<IDatabaseAdapter,SecurityResourceKind,string,string,Guid?> sqlObjectId){
        ArgumentNullException.ThrowIfNull(sqlObjectId);
        return (adapter,kind,schema,name)=>sqlObjectId(adapter,kind,schema,name) is{} id?new(id,[]):null;
    }
    private static Func<AuthenticatedIdentity,CancellationToken,AuthorizationLease?> FromManager(AuthorizationManager policy){
        ArgumentNullException.ThrowIfNull(policy);
        return (identity,token)=>{using var session=policy.CreateSession(identity);return session.BeginOperation(token);};
    }
    private static Func<AuthenticatedIdentity,CancellationToken,ValueTask<AuthorizationLease?>> AsAsync(Func<AuthenticatedIdentity,CancellationToken,AuthorizationLease?> beginOperation){
        ArgumentNullException.ThrowIfNull(beginOperation);
        return (identity,token)=>new(beginOperation(identity,token));
    }
    internal async ValueTask<AuthorizationLease?> BeginOperationAsync(AuthenticatedIdentity identity,CancellationToken token){
        var operation=await this.beginOperation(identity,token).ConfigureAwait(false);
        if(token.IsCancellationRequested){operation?.Dispose();token.ThrowIfCancellationRequested();}
        if(operation is not null&&operation.Snapshot.Subject!=identity.Subject){
            operation.Dispose();
            return null;
        }
        return operation;
    }
    internal async ValueTask<AuthorizationLease?> BeginTransactionAsync(AuthenticatedIdentity identity,CancellationToken cancellation){
        if(this.beginTransaction is null){return null;}
        cancellation.ThrowIfCancellationRequested();
        var transaction=await this.beginTransaction(identity,cancellation).ConfigureAwait(false);
        if(cancellation.IsCancellationRequested){transaction?.Dispose();cancellation.ThrowIfCancellationRequested();}
        if(transaction is not null&&(transaction.Snapshot.Subject!=identity.Subject||transaction.Audit.Deadline is null)){
            transaction.Dispose();return null;
        }
        return transaction;
    }
    internal bool CanDiscover(AuthorizationLease operation,string database){
        operation.ThrowIfCancellationRequested();
        if(this.FindDatabase(operation.Snapshot,database) is{} resource){return operation.Snapshot.Evaluate(resource.Id,SecurityPermission.Discover).Allowed;}
        if(this.OwnerRegistry is not{} registry){return false;}
        if(database.Equals("master",StringComparison.OrdinalIgnoreCase)){return this.CanCreateDatabase(operation);}
        try{
            var adapter=registry.Resolve(database).Adapter;
            return this.IsDatabaseOwner(operation,database,adapter)||this.FindDatabaseUser(operation,database,adapter) is not null;
        }
        catch(SqlQueryException error)when(error.Number==4060){return false;}
    }
    internal bool CanCreateDatabase(AuthorizationLease operation){
        operation.ThrowIfCancellationRequested();
        return this.OwnerRegistry?.GatewayTransactions is{IsVersioned:true}
            &&operation.Snapshot.Evaluate(operation.Snapshot.ServerId,SecurityPermission.CreateDatabase).Allowed;
    }
    private bool IsDatabaseOwner(AuthorizationLease operation,string database,IDatabaseAdapter adapter){
        if(!this.IsOwnedDatabase(database,adapter,out var native)||native.Database.GatewayOwner is not{} owners){return false;}
        operation.ThrowIfCancellationRequested();
        using var read=DatabaseRegistry.ReadSqlDatabase(adapter);
        var subject=operation.Snapshot.Subject;
        return owners.TryGetValue(1,out var owner)&&owner.AuthorityId==subject.AuthorityId&&string.Equals(owner.SubjectId,subject.Value,StringComparison.Ordinal);
    }
    private bool IsOwnedDatabase(string database,IDatabaseAdapter adapter,out InProcessDatabaseAdapter native){
        native=adapter as InProcessDatabaseAdapter??null!;
        return native is not null&&this.OwnerRegistry?.GatewayTransactions is{} transactions
            &&native.Database.Options.GatewayProfile?.WalId==transactions.WalId
            &&string.Equals(native.SourceCatalog?.Name,database,StringComparison.OrdinalIgnoreCase)
            &&this.PublishedDatabaseResource?.Invoke(adapter) is null;
    }
    private string? FindDatabaseUser(AuthorizationLease operation,string database,IDatabaseAdapter adapter){
        if(!this.IsOwnedDatabase(database,adapter,out var native)||native.Database.GatewayUsers is not{} users){return null;}
        operation.ThrowIfCancellationRequested();
        using var read=DatabaseRegistry.ReadSqlDatabase(adapter);
        var subject=operation.Snapshot.Subject;
        if(!users.TryGetValue(GatewayDatabaseUserKey.ForSubject(subject.AuthorityId,subject.Value),out var row)){return null;}
        if(row.AuthorityId!=subject.AuthorityId||!string.Equals(row.SubjectId,subject.Value,StringComparison.Ordinal)){
            throw new SqlQueryException("The database user identity is inconsistent.",40515);
        }
        return row.Name;
    }
    private bool IsSelectedDatabaseOwner(AuthorizationLease operation,string database,IDatabaseAdapter adapter)
        =>(DatabaseRegistry.CurrentSqlSession is not{} session||database.Equals(session.DatabaseName,StringComparison.OrdinalIgnoreCase))
            &&this.IsDatabaseOwner(operation,database,adapter);
    internal string CurrentDatabaseUser(AuthorizationLease operation,string database,IDatabaseAdapter adapter){
        if(DatabaseRegistry.CurrentSqlSession is{} session&&!database.Equals(session.DatabaseName,StringComparison.OrdinalIgnoreCase)){
            throw new SqlQueryException("A database user can only be resolved within the selected database.",40515);
        }
        if(this.IsSelectedDatabaseOwner(operation,database,adapter)){return "dbo";}
        return this.FindDatabaseUser(operation,database,adapter)
            ??throw new SqlQueryException("The authenticated identity has no supported database user name.",40515);
    }
    internal void CreateDatabaseUser(AuthorizationLease operation,SessionContext session,string name,string login)
        =>this.ChangeDatabasePrincipals(operation,session,(users,collation)=>{
            var subject=this.SqlLogins?.FirstOrDefault(pair=>string.Equals(pair.Value,login,StringComparison.OrdinalIgnoreCase)).Key??default;
            if(subject.AuthorityId==Guid.Empty){throw new SqlQueryException("The SQL login is not registered on this host.",15007);}
            ValidateDatabasePrincipalName(name,collation);
            if(subject==operation.Snapshot.Subject){throw new SqlQueryException("The login already owns this database.",15063);}
            var subjectKey=GatewayDatabaseUserKey.ForSubject(subject.AuthorityId,subject.Value);
            var nameKey=GatewayDatabaseUserKey.ForName(name,collation);
            if(users.TryGetValue(subjectKey,out _)){throw new SqlQueryException("The login already has a database user.",15063);}
            if(users.TryGetValue(nameKey,out _)){throw new SqlQueryException("The database principal name already exists.",15023);}
            if(!users.Add(new(subjectKey,subject.AuthorityId,subject.Value,name))
                ||!users.Add(new(nameKey,Guid.Empty,null,name))){throw new SqlQueryException("The database principal already exists.",15023);}
        });
    internal void CreateDatabaseRole(AuthorizationLease operation,SessionContext session,string name)
        =>this.ChangeDatabasePrincipals(operation,session,(users,collation)=>{
            ValidateDatabasePrincipalName(name,collation);
            var key=GatewayDatabaseUserKey.ForName(name,collation);
            if(!users.Add(new(key,Guid.Empty,string.Empty,name))){throw new SqlQueryException("The database principal already exists.",15023);}
        });
    internal void ChangeDatabaseRoleMembership(AuthorizationLease operation,SessionContext session,string name,string member,bool add)
        =>this.ChangeDatabasePrincipals(operation,session,(users,collation)=>{
            if(!users.TryGetValue(GatewayDatabaseUserKey.ForName(name,collation),out var role)||!role.IsRole){
                throw new SqlQueryException("The database role does not exist.",15151);
            }
            if(!users.TryGetValue(GatewayDatabaseUserKey.ForName(member,collation),out var principal)){
                throw new SqlQueryException("The database user does not exist.",15151);
            }
            if(!principal.IsUserName){throw new SqlQueryException("Only registered database users may be added to roles.",40515);}
            var key=GatewayDatabaseUserKey.ForMembership(role.Name,principal.Name,collation);
            if(add){
                if(users.TryGetValue(key,out var current)){
                    if(!IsMembership(current,role.Name,principal.Name)){throw new SqlQueryException("Conflicting database role membership.",40515);}
                    return;
                }
                if(!users.Add(new(key,Guid.Empty,principal.Name,role.Name))){throw new SqlQueryException("Conflicting database role membership.",40515);}
            }else if(users.TryGetValue(key,out var current)&&IsMembership(current,role.Name,principal.Name)){
                users.Remove(key);
            }
        });

    private static bool IsMembership(GatewayDatabaseUser row,string role,string member)
        =>!row.Key.ByName&&row.AuthorityId==Guid.Empty&&row.Name==role&&row.SubjectId==member;
    private static void ValidateDatabasePrincipalName(string name,SqlServer.Functions.SqlCollation collation){
        string[] reserved=["dbo","guest","INFORMATION_SCHEMA","sys","public","db_owner","db_accessadmin","db_securityadmin","db_ddladmin",
            "db_backupoperator","db_datareader","db_datawriter","db_denydatareader","db_denydatawriter"];
        if(string.IsNullOrWhiteSpace(name)||name.Length>128||name.Any(char.IsControl)
            ||reserved.Any(item=>SqlServer.Functions.SqlCompare.Compare(name,item,collation)==0)){
            throw new SqlQueryException("Invalid or reserved database principal name.",15006);
        }
    }
    private void ChangeDatabasePrincipals(AuthorizationLease operation,SessionContext session,
        Action<StoredTable<GatewayDatabaseUserKey,GatewayDatabaseUser>,SqlServer.Functions.SqlCollation> change){
        var registry=this.OwnerRegistry;
        if(registry?.GatewayTransactions is not{IsVersioned:true} manager){throw new SqlQueryException("Database principal changes require a versioned database.",40515);}
        var owns=!session.IsInTransaction;
        if(owns){manager.Begin(session);}
        var savepoint="database-principals/"+Guid.NewGuid().ToString("N");
        var saved=false;
        try{
            using var binding=DatabaseRegistry.EnterSqlSession(session);
            var registration=registry.Resolve(session.DatabaseName);
            if(registration.Adapter is not InProcessDatabaseAdapter adapter||!this.IsSelectedDatabaseOwner(operation,registration.Name,adapter)){
                throw new SqlQueryException("Only this database owner may change database principals.",229);
            }
            if(registration.IsReadOnly){throw new SqlQueryException("The database is read only.",3906);}
            var users=adapter.Database.GatewayUsers??throw new SqlQueryException("This database generation does not have database user storage.",40515);
            var collation=SqlServer.Functions.SqlCollation.Get(adapter.SourceCatalog?.DefaultCollation??SqlServer.Functions.SqlCollation.Default.Name);
            if(!owns){session.CreateSavepoint(savepoint);saved=true;}
            manager.EnsureWrite(session,adapter);
            change(users,collation);
            operation.ThrowIfCancellationRequested();
            if(owns){manager.Commit(session);}else{session.ReleaseSavepoint(savepoint);}
        }catch{
            if(owns&&session.IsInTransaction){manager.Rollback(session);}
            else if(saved&&session.TransactionState>0){session.RollbackToSavepoint(savepoint);session.ReleaseSavepoint(savepoint);}
            throw;
        }
    }
    internal string OriginalSqlLogin(AuthorizationLease operation){
        operation.ThrowIfCancellationRequested();
        if(this.SqlLogins?.TryGetValue(operation.Snapshot.Subject,out var name)==true){return name;}
        throw new SqlQueryException("The authenticated subject has no registered SQL login name.",40515);
    }
    internal int? CurrentDatabaseRole(AuthorizationLease operation,string database,IDatabaseAdapter adapter,string? role){
        operation.ThrowIfCancellationRequested();
        if(role is null){return null;}
        if(!this.IsOwnedDatabase(database,adapter,out var native)){
            throw new SqlQueryException("The database role membership is unavailable.",40515);
        }
        var collation=SqlServer.Functions.SqlCollation.Get(native.SourceCatalog?.DefaultCollation??SqlServer.Functions.SqlCollation.Default.Name);
        var user=this.CurrentDatabaseUser(operation,database,adapter);
        if(SqlServer.Functions.SqlCompare.Compare(role,"db_owner",collation)==0){return user=="dbo"?1:0;}
        if(SqlServer.Functions.SqlCompare.Compare(role,"public",collation)==0){return 1;}
        using var read=DatabaseRegistry.ReadSqlDatabase(adapter);
        if(native.Database.GatewayUsers is not{} users
            ||!users.TryGetValue(GatewayDatabaseUserKey.ForName(role,collation),out var definition)||!definition.IsRole){return null;}
        return users.TryGetValue(GatewayDatabaseUserKey.ForMembership(definition.Name,user,collation),out var membership)
            &&IsMembership(membership,definition.Name,user)?1:0;
    }
    internal bool CanApplySource(AuthorizationLease operation,string database){
        operation.ThrowIfCancellationRequested();
        if(this.FindDatabase(operation.Snapshot,database) is null){return this.CanManageOwnedDatabaseSource(operation,database);}
        return this.FindDatabase(operation.Snapshot,database) is{} db&&operation.Snapshot.Evaluate(db.Id,
            SecurityPermission.Discover|SecurityPermission.Edit|SecurityPermission.Apply).Allowed;
    }
    internal bool CanManageDatabasePermissions(AuthorizationLease operation,string database,IDatabaseAdapter adapter){
        operation.ThrowIfCancellationRequested();
        return this.FindDatabase(operation.Snapshot,database) is{} db&&this.PublishedDatabaseResource?.Invoke(adapter)==db.Id&&operation.Snapshot.Evaluate(db.Id,
            SecurityPermission.Discover|SecurityPermission.ManagePermissions).Allowed;
    }
    internal bool CanExportDatabaseSecurity(AuthorizationLease operation,string database,IDatabaseAdapter adapter)
        =>this.IsSelectedDatabaseOwner(operation,database,adapter)||this.CanManageDatabasePermissions(operation,database,adapter);
    internal bool CanReadDatabaseSource(AuthorizationLease operation,string database){
        operation.ThrowIfCancellationRequested();
        if(this.FindDatabase(operation.Snapshot,database) is null){return this.CanManageOwnedDatabaseSource(operation,database);}
        return this.FindDatabase(operation.Snapshot,database) is{} db&&operation.Snapshot.Evaluate(db.Id,
            SecurityPermission.Discover|SecurityPermission.ReadSource).Allowed;
    }
    private bool CanManageOwnedDatabaseSource(AuthorizationLease operation,string database){
        if(database.Equals("master",StringComparison.OrdinalIgnoreCase)||this.OwnerRegistry is not{} registry){return false;}
        try{return this.IsDatabaseOwner(operation,database,registry.Resolve(database).Adapter);}
        catch(SqlQueryException error)when(error.Number==4060){return false;}
    }
    internal bool CanAccessTable(AuthorizationLease operation,string database,IDatabaseAdapter adapter,TableMetadata table,SecurityPermission permission,IReadOnlyList<Guid>? delegatedRead=null){
        operation.ThrowIfCancellationRequested();
        if(table.StableObjectId is not{} objectId){return false;}
        if(this.tableId?.Invoke(adapter,objectId) is{} id){return this.CanAccessObject(operation.Snapshot,database,id,SecurityResourceKind.Table,table.SchemaName,table.TableName,permission,delegatedRead);}
        if(this.IsSelectedDatabaseOwner(operation,database,adapter)&&!table.SchemaName.Equals("sys",StringComparison.OrdinalIgnoreCase)){return true;}
        return this.tableId is not null&&adapter is InProcessDatabaseAdapter native&&native.IsPublishedTable(objectId,table.SchemaName,table.TableName)
            &&this.CanAccessNewObject(operation,database,adapter,table.SchemaName,table.TableName,permission);
    }
    private SecurityResource? PublishedSchema(AuthorizationLease operation,string database,IDatabaseAdapter adapter,string schema){
        operation.ThrowIfCancellationRequested();
        var snapshot=operation.Snapshot;
        if(this.FindDatabase(snapshot,database) is not{} db||this.PublishedDatabaseResource?.Invoke(adapter)!=db.Id){return null;}
        var owners=snapshot.NamedChildren(db.Id,schema).Take(2).ToArray();
        return owners is [{Kind:SecurityResourceKind.Schema} owner]?owner:null;
    }
    internal bool CanDiscoverSchema(AuthorizationLease operation,string database,IDatabaseAdapter adapter,string schema)
        =>this.IsDatabaseOwner(operation,database,adapter)||this.PublishedSchema(operation,database,adapter,schema) is{} owner&&operation.Snapshot.Evaluate(owner.Id,SecurityPermission.Discover).Allowed;
    internal bool CanReadSchemaSource(AuthorizationLease operation,string database,IDatabaseAdapter adapter,string schema)
        =>this.IsDatabaseOwner(operation,database,adapter)||this.PublishedSchema(operation,database,adapter,schema) is{} owner
            &&operation.Snapshot.Evaluate(owner.Id,SecurityPermission.Discover|SecurityPermission.ReadSource).Allowed;
    internal bool CanAccessNewObject(AuthorizationLease operation,string database,IDatabaseAdapter adapter,string schema,string name,SecurityPermission permission){
        if(this.IsSelectedDatabaseOwner(operation,database,adapter)&&!schema.Equals("sys",StringComparison.OrdinalIgnoreCase)){return true;}
        var snapshot=operation.Snapshot;
        if(this.PublishedSchema(operation,database,adapter,schema) is not{} owner||snapshot.NamedChildren(owner.Id,name).Any()){return false;}
        return snapshot.Evaluate(owner.Id,permission).Allowed;
    }
    internal HttpSqlObjectBinding? AccessSqlObject(AuthorizationLease operation,IDatabaseAdapter adapter,SqlObjectName name,SecurityResourceKind kind,SecurityPermission permission){
        operation.ThrowIfCancellationRequested();
        // 呼び出し元が選択・検証した実オブジェクト。この DB の所有者に静的な資源 ID や読み取り委譲は不要。
        if(this.IsSelectedDatabaseOwner(operation,name.Database,adapter)&&!name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)){return new(Guid.Empty,[]);}
        if(this.sqlObject?.Invoke(adapter,kind,name.Schema,name.Name) is{} binding){
            if(this.CanAccessObject(operation.Snapshot,name.Database,binding.ResourceId,kind,name.Schema,name.Name,permission)){return binding;}
            if(kind==SecurityResourceKind.View||adapter is InProcessDatabaseAdapter published&&IsPublishedProcedure(published)){return null;}
        }
        if(adapter is InProcessDatabaseAdapter native&&IsPublishedObject(native)&&
            this.PublishedSchema(operation,name.Database,adapter,name.Schema) is{} owner){
            var snapshot=operation.Snapshot;
            var selected=snapshot.NamedChildren(owner.Id,name.Name).Take(2).ToArray();
            if(selected is [{Kind:SecurityResourceKind.Procedure} resource]&&snapshot.Evaluate(resource.Id,permission).Allowed){return new(resource.Id,[]);}
            if(selected.Length==0&&snapshot.Evaluate(owner.Id,permission).Allowed){return new(owner.Id,[]);}
        }
        return null;
        bool IsPublishedObject(InProcessDatabaseAdapter native)=>kind switch{
            SecurityResourceKind.Procedure=>IsPublishedProcedure(native)||native.AuthorProcedures.Any(item=>item.Schema.Equals(name.Schema,StringComparison.OrdinalIgnoreCase)&&item.Name.Equals(name.Name,StringComparison.OrdinalIgnoreCase)),
            SecurityResourceKind.View=>native.SourceCatalog?.Schemas.Any(schema=>schema.Name.Equals(name.Schema,StringComparison.OrdinalIgnoreCase)
                &&schema.Views.Any(view=>view.CreatedBySchemaPublisher&&view.Name.Equals(name.Name,StringComparison.OrdinalIgnoreCase)))==true,
            _=>false
        };
        bool IsPublishedProcedure(InProcessDatabaseAdapter native)=>native.SourceCatalog?.Schemas.Any(schema=>schema.Name.Equals(name.Schema,StringComparison.OrdinalIgnoreCase)
            &&schema.Routines.Any(routine=>routine.CreatedBySchemaPublisher&&routine.Kind==RoutineKind.StoredProcedure&&routine.Name.Equals(name.Name,StringComparison.OrdinalIgnoreCase)))==true;
    }
    private bool CanAccessObject(AuthorizationSnapshot snapshot,string database,Guid id,SecurityResourceKind kind,string schemaName,string name,SecurityPermission permission,IReadOnlyList<Guid>? delegatedRead=null){
        if(this.FindDatabase(snapshot,database) is not{} db||snapshot.Resource(id) is not{ParentId:{} parent} resource
            ||resource.Kind!=kind||!string.Equals(resource.Name,name,StringComparison.OrdinalIgnoreCase)){return false;}
        if(schemaName.Length==0){
            if(parent!=db.Id){return false;}
        }else if(snapshot.Resource(parent) is not{Kind:SecurityResourceKind.Schema} schema
            ||schema.ParentId!=db.Id||!string.Equals(schema.Name,schemaName,StringComparison.OrdinalIgnoreCase)){return false;}
        var decision=snapshot.Evaluate(id,permission);
        return decision.Allowed||permission==SecurityPermission.Read&&kind==SecurityResourceKind.Table&&decision.Code=="NotGranted"&&delegatedRead?.Contains(id)==true;
    }
    private SecurityResource? FindDatabase(AuthorizationSnapshot snapshot,string database){
        if(this.databaseId(database) is{} id&&snapshot.Resource(id) is{Kind:SecurityResourceKind.Database} resource
            &&string.Equals(resource.Name,database,StringComparison.OrdinalIgnoreCase)){return resource;}
        return null;
    }
}
