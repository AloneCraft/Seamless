using Seamless.Database.Rdbms;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;

namespace Seamless.Database.Gateway.Hosting;

/// <summary>公開中の世代に属するDBを実SQL名で管理する。</summary>
public sealed partial class DatabaseRegistry:ISqlCatalog{
    private Dictionary<string,DatabaseRegistration> databases=new(StringComparer.OrdinalIgnoreCase);
    private readonly object publicationGate=new();
    private readonly List<WeakReference<SqlQueryPlan>>plans=[];
    public void TrackPlan(SqlQueryPlan plan){lock(this.publicationGate){if(this.plans.Count>256){this.plans.RemoveAll(static entry=>!entry.TryGetTarget(out _));}this.plans.Add(new(plan));}}
    internal void ReleaseObsoletePlans(){WeakReference<SqlQueryPlan>[] snapshot;lock(this.publicationGate){snapshot=this.plans.ToArray();}foreach(var weak in snapshot){if(weak.TryGetTarget(out var plan)){plan.ReleaseIfObsolete();}}}
    public DatabaseRegistry(long generation=0,GatewayTransactionManager? transactions=null){this.Generation=generation;this.GatewayTransactions=transactions;}
    public GatewayTransactionManager? GatewayTransactions{get;}
    /// <summary>SQL でスキーマを書かない名前の探し方と、作るときの置き場。既定は SQL Server と同じ(dbo→根、作るのは dbo)。</summary>
    public SqlSchemaResolution SchemaResolution{get;init;}=SqlSchemaResolution.SqlServer;
    internal bool グループ集計のストア条件を取得するか{get;init;}
    public long Generation{get;}
    public string DefaultDatabaseName{get;private set;}="master";
    public IReadOnlyCollection<DatabaseRegistration> Databases=>this.databases.Values;
    public void Register(string name,IDatabaseAdapter adapter,bool readOnly=false,string schemaFingerprint="",IReadOnlyList<DatabaseViewDefinition>? views=null,IReadOnlyList<DatabaseRoutineDefinition>? routines=null,string? defaultCollation=null)=>
        this.Register(name,adapter,null,readOnly,schemaFingerprint,views,routines,defaultCollation);
    internal void Register(string name,IDatabaseAdapter adapter,ImportedSqlOrigin? sqlOrigin,bool readOnly=false,string schemaFingerprint="",
        IReadOnlyList<DatabaseViewDefinition>? views=null,IReadOnlyList<DatabaseRoutineDefinition>? routines=null,string? defaultCollation=null)=>
        this.Register(new DatabaseRegistration(name,adapter,readOnly,schemaFingerprint,views??[],routines??[],defaultCollation){SqlOrigin=sqlOrigin});
    internal void Register(DatabaseRegistration registration){
        // 登録は共通復旧より先に行う。動的スキーマを読む SchemaFingerprint はここでは取得しない。
        var name=registration.Name;
        var adapter=registration.Adapter;
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(adapter);
        lock(this.publicationGate){
        if(this.databases.ContainsKey(name)){throw new InvalidOperationException($"Database '{name}' is already registered.");}
        if(adapter is InProcessDatabaseAdapter candidate){
            if(this.GatewayTransactions is not null){if(candidate.Database.Options.GatewayProfile is null){throw new InvalidOperationException("All registered Gateway databases must use the common storage profile.");}this.GatewayTransactions.Register(name,candidate);}
            else if(candidate.Database.Options.GatewayProfile is not null){throw new InvalidOperationException("The database requires its owning Gateway transaction manager.");}
        }
        var registeredViews=registration.Views;
        var registeredRoutines=registration.Routines;
        if(adapter is InProcessDatabaseAdapter inProcess){
            registeredViews=inProcess.IncludeNativeViews(name,registeredViews);
            registeredRoutines=inProcess.IncludeRelationalRoutines(registeredRoutines);
            inProcess.SetViews(registeredViews);inProcess.SetRoutines(registeredRoutines);
        }
        var next=new Dictionary<string,DatabaseRegistration>(this.databases,StringComparer.OrdinalIgnoreCase){{name,registration with{Views=registeredViews,Routines=registeredRoutines}}};
        if(next.Count==1){this.DefaultDatabaseName=name;}Volatile.Write(ref this.databases,next);
        }
    }
    public string? GetDatabaseCollation(string database){
        // msdb などの値を持たないシステムデータベースは、サーバーの既定の照合順序を使う。
        if(!this.databases.ContainsKey(database)&&Sql.SqlServerSystemShape.IsSystemDatabase(database)){return "Japanese_CI_AS";}
        return this.Resolve(database).DefaultCollation;
    }
    public DatabaseRegistration Resolve(string name){
        if(this.databases.TryGetValue(name,out var database)){return this.GatewayTransactions?.ResolveGeneration(database)??database;}
        if(name.Equals("master",StringComparison.OrdinalIgnoreCase)){return new("master",new MasterAdapter(),true,"",[],[]);}
        throw new SqlQueryException($"Cannot open database '{name}'.",4060);
    }
    internal void Publish(IReadOnlyList<DatabaseRegistration> replacements){
        lock(this.publicationGate){var next=new Dictionary<string,DatabaseRegistration>(this.databases,StringComparer.OrdinalIgnoreCase);foreach(var replacement in replacements){if(!next.ContainsKey(replacement.Name)){throw new InvalidOperationException("A generation publication cannot add a database.");}next[replacement.Name]=replacement;}Volatile.Write(ref this.databases,next);}if(this.GatewayTransactions?.IsVersioned!=true){this.ReleaseObsoletePlans();}
    }
    internal void PublishCreated(DatabaseRegistration registration){
        lock(this.publicationGate){
            var next=new Dictionary<string,DatabaseRegistration>(this.databases,StringComparer.OrdinalIgnoreCase);
            if(!next.TryAdd(registration.Name,registration)){throw new InvalidOperationException("The database name is already registered.");}
            Volatile.Write(ref this.databases,next);
        }
    }
    public SqlTable? FindTable(SqlObjectName name){
        if(name.Name.StartsWith('#')){return FindTemporaryTable(name);}
        this.RejectForeignDatabaseTransaction(name.Database);
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("databases",StringComparison.OrdinalIgnoreCase)){
            var reference=this.databases.Values.FirstOrDefault();if(reference is null){return null;}if(!SystemCatalogEmulator.TryEmulate("SELECT * FROM sys.databases",reference.Adapter,out var shape)){return null;}
            return new(name,shape.Columns.Select(c=>new SqlColumn(c.Name,new SqlType(c.SqlTypeName,c.ClrType,c.MaximumLength,c.Precision,c.Scale,c.Collation),c.IsNullable,name,c.Ordinal)).ToArray(),_=>DatabaseRows());
        }
        if(name.Database.Equals("master",StringComparison.OrdinalIgnoreCase)&&name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("database_mirroring",StringComparison.OrdinalIgnoreCase)){
            var mirroring=SqlServerDatabaseOptionCatalog.Mirroring();
            return new(name,mirroring.Columns.Select(c=>new SqlColumn(c.Name,new SqlType(c.SqlTypeName,c.ClrType,c.MaximumLength,c.Precision,c.Scale,c.Collation),c.IsNullable,name,c.Ordinal)).ToArray(),_=>mirroring.Rows);
        }
        if(!this.databases.ContainsKey(name.Database)&&SqlServerSystemShape.IsSystemDatabase(name.Database)){
            // master・msdb などのシステムデータベースは値を持たないので、本物と同じ形の0行を返す。
            var systemObject=SqlServerSystemShape.Find(name);
            if(systemObject is not null){return SqlServerSystemShape.Empty(name,systemObject);}
        }
        if(!this.databases.TryGetValue(name.Database,out var registration)){return null;}
        registration=this.GatewayTransactions?.ResolveGeneration(registration)??registration;
        using var read=ReadSqlDatabase(registration.Adapter);
        if(SystemCatalogEmulator.IsMetadataSchema(name.Schema)){
            return SystemCatalogEmulator.FindMetadataTable(name,registration,this.SchemaResolution);
        }
        var isSys=name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase);
        if((isSys||name.Schema.Equals("seamless",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("generated_methods",StringComparison.OrdinalIgnoreCase))&&SystemCatalogEmulator.TryCatalog(name.Name,registration.Adapter,registration.Views,registration.Routines,out var catalog,registration.Name)){
            if(isSys){
                // Seamless が値を持つ列だけを入れ、本物の列は全部そろえる。
                var shaped=SqlServerSystemShape.Find(name);
                if(shaped is not null){return SqlServerSystemShape.Widen(name,shaped,catalog);}
            }
            return new(name,catalog.Columns.Select(c=>new SqlColumn(c.Name,new SqlType(c.SqlTypeName,c.ClrType,c.MaximumLength,c.Precision,c.Scale,c.Collation),c.IsNullable,name,c.Ordinal)).ToArray(),_=>catalog.Rows);
        }
        if(isSys){
            // Seamless が持たない機能のシステムビューは0行で返す。
            var missing=SqlServerSystemShape.Find(name);
            if(missing is not null){return SqlServerSystemShape.Empty(name,missing);}
        }
        var view=FindView(registration,name);
        if(view is not null){return BindView(registration,view);}
        return 実ストアの表を探す(registration,name);
    }

    internal SqlTable? FindAuthorizedMetadataTable(SqlObjectName name,Func<DatabaseRegistration,TableMetadata,bool> visibleTable,
        Func<DatabaseRegistration,DatabaseViewDefinition,bool> visibleView,Func<DatabaseRegistration,DatabaseViewDefinition,bool> readViewSource,
        Func<DatabaseRegistration,DatabaseRoutineDefinition,bool,bool> routineAccess,Func<DatabaseRegistration,string,bool>? visibleSchema=null,
        Func<DatabaseRegistration,TableMetadata,bool>? readTableSource=null,Func<IReadOnlyList<string>>? enabledRoles=null){
        this.RejectForeignDatabaseTransaction(name.Database);
        var registration=this.Resolve(name.Database);
        using var read=ReadSqlDatabase(registration.Adapter);
        return SystemCatalogEmulator.FindMetadataTable(name,registration,this.SchemaResolution,visibleTable,visibleView,readViewSource,routineAccess,visibleSchema,readTableSource,enabledRoles);
    }

    internal SqlTable? FindAuthorizedTable(SqlObjectName name,Action<string,IDatabaseAdapter,TableMetadata> demand,Action<IDatabaseAdapter,SqlObjectName,DatabaseViewDefinition> demandView){
        if(name.Name.StartsWith('#')){
            if(sqlSession.Value is{} session&&name.Database.Equals(session.DatabaseName,StringComparison.OrdinalIgnoreCase)
                &&(name.Schema.Length==0||name.Schema.Equals("dbo",StringComparison.OrdinalIgnoreCase))){
                return FindTemporaryTable(name);
            }
            return null;
        }
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)
            ||name.Schema.Equals("seamless",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("generated_methods",StringComparison.OrdinalIgnoreCase)){
            return null;
        }
        this.RejectForeignDatabaseTransaction(name.Database);
        if(!this.databases.TryGetValue(name.Database,out var registration)){return null;}
        registration=this.GatewayTransactions?.ResolveGeneration(registration)??registration;
        using var read=ReadSqlDatabase(registration.Adapter);
        if(FindView(registration,name) is{} view){
            var table=BindView(registration,view);demandView(registration.Adapter,table.Name,view);return table;
        }
        return 実ストアの表を探す(registration,name,demand);
    }

    private static SqlTable? FindTemporaryTable(SqlObjectName name){
        var temporary=sqlSession.Value?.TemporaryTables.GetValueOrDefault(name.Name);
        if(temporary is null){return null;}
        return new(name,temporary.Columns,_=>temporary.Rows.ToArray());
    }

    private static DatabaseViewDefinition? FindView(DatabaseRegistration registration,SqlObjectName name)=>registration.Views.FirstOrDefault(view=>string.Equals(view.Schema,name.Schema,StringComparison.OrdinalIgnoreCase)&&string.Equals(view.Name,name.Name,StringComparison.OrdinalIgnoreCase));
    private static SqlTable BindView(DatabaseRegistration registration,DatabaseViewDefinition view)=>
        new(new(registration.Name,view.Schema,view.Name),view.Columns,null,view.Definition){NativeViewRows=view.NativeRows};

    internal (SqlObjectName Name,DatabaseRoutineDefinition Definition)? FindAuthorizedSqlRoutine(SqlObjectName name,RoutineKind kind,Action<IDatabaseAdapter,SqlObjectName,DatabaseRoutineDefinition> demand){
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)){return null;}
        this.RejectForeignDatabaseTransaction(name.Database);
        if(!this.databases.TryGetValue(name.Database,out var registration)){return null;}
        registration=this.GatewayTransactions?.ResolveGeneration(registration)??registration;
        using var read=ReadSqlDatabase(registration.Adapter);
        if(FindRegisteredRoutine(registration,name) is not{Catalog:{} catalog,GeneratedMethod:null} routine
            ||routine.Definition is null&&routine.Author is null&&routine.ScalarReader is null&&routine.TableReader is null||catalog.Kind!=kind
            ||kind!=RoutineKind.ScalarFunction&&routine.Native is not null
            ||catalog.HasMutation&&kind!=RoutineKind.StoredProcedure&&!(kind==RoutineKind.TableFunction&&routine.TableReader is not null)){return null;}
        var resolved=new SqlObjectName(registration.Name,routine.Schema,routine.Name);demand(registration.Adapter,resolved,routine);
        return(resolved,routine);
    }

    SqlNativeTableRoutine? ISqlCatalog.FindTableRoutine(SqlObjectName name){
        InProcessDatabaseAdapter? native=null;
        var entry=this.FindAuthorizedSqlRoutine(name,RoutineKind.TableFunction,(adapter,_,_)=>native=adapter as InProcessDatabaseAdapter);
        if(native is null||entry?.Definition.TableReader is not{} table){return null;}
        return table.Bind((args,scope)=>RunTableReader(native,table,args,scope,static (_,write)=>{
            if(write){throw new SqlQueryException("The function database is read only.",229);}
        }));
    }

    internal static IEnumerable<object?[]> RunTableReader(InProcessDatabaseAdapter adapter,NativeTableReader table,
        IReadOnlyList<object?> arguments,global::Seamless.Execution.ExecutionScope scope,Action<string,bool> demand,
        (Func<string> UserName,Func<string?,int?> Role,Func<string> OriginalLogin)? databaseIdentity=null)
        =>ConsumeTableReader(adapter,table,arguments,demand,rows=>SqlQueryResult.StoreRows(scope,rows),databaseIdentity);

    internal static bool TableReaderHasRows(InProcessDatabaseAdapter adapter,NativeTableReader table,
        IReadOnlyList<object?> arguments,global::Seamless.Execution.ExecutionScope scope,Action<string,bool> demand,
        (Func<string> UserName,Func<string?,int?> Role,Func<string> OriginalLogin)? databaseIdentity=null)
        =>ConsumeTableReader(adapter,table,arguments,demand,rows=>{
            scope.ThrowIfUnavailable();
            using var iterator=rows.GetEnumerator();
            var found=iterator.MoveNext();
            scope.ThrowIfUnavailable();
            return found;
        },databaseIdentity);

    private static T ConsumeTableReader<T>(InProcessDatabaseAdapter adapter,NativeTableReader table,
        IReadOnlyList<object?> arguments,Action<string,bool> demand,Func<IEnumerable<object?[]>,T> consume,
        (Func<string> UserName,Func<string?,int?> Role,Func<string> OriginalLogin)? databaseIdentity){
        var session=CurrentSqlSession??throw new SqlQueryException("The function requires an active SQL session.",40515);
        var manager=adapter.GatewayTransactions??throw new SqlQueryException("The function database is unavailable.",208);
        using var read=manager.AcquireRead(session,adapter);
        return manager.ExecuteNativeOperation(session,()=>{
            using var receiver=new RoutineReceiverLease(adapter,table.Receiver,session.SnapshotTransaction?.Scope,demand);
            using var identity=databaseIdentity is{} context
                ?SqlServer.Functions.SecurityFunctions.EnterGeneratedRoutine(context.UserName,session.ReadSqlSessionValue,context.Role,context.OriginalLogin):null;
            return consume(table.Invoke(receiver.Value,arguments));
        });
    }

    /// <summary>手続きの名前を、登録済みの定義だけから解決する。DB を読まないのでロックを取らない(取引の中の EXEC が自分の書き込みロックを待たない)。</summary>
    internal SqlObjectName ResolveRegisteredRoutineName(SqlObjectName name,bool schemaWritten){
        if(schemaWritten){return name;}
        if(!this.databases.TryGetValue(name.Database,out var registration)){return name with{Schema=this.SchemaResolution.CreateSchema()};}
        registration=this.GatewayTransactions?.ResolveGeneration(registration)??registration;
        _=this.SchemaResolution.Find(name,false,candidate=>FindRegisteredRoutine(registration,candidate),out var resolved);return resolved;
    }
    private static DatabaseRoutineDefinition? FindRegisteredRoutine(DatabaseRegistration registration,SqlObjectName name)=>registration.Routines.FirstOrDefault(routine=>string.Equals(routine.Schema,name.Schema,StringComparison.OrdinalIgnoreCase)&&string.Equals(routine.Name,name.Name,StringComparison.OrdinalIgnoreCase));

    private SqlTable? 実ストアの表を探す(DatabaseRegistration 公開登録,SqlObjectName 名前,Action<string,IDatabaseAdapter,TableMetadata>? 要求資源=null){
        var 識別名=new TableMetadata(名前.Schema,名前.Name,[]).IdentifierKey;
        var 表=公開登録.Adapter.FindTable(公開登録.Adapter is InProcessDatabaseAdapter?識別名:名前.Schema+"."+名前.Name);
        if(表 is null)
            return null;
        要求資源?.Invoke(公開登録.Name,公開登録.Adapter,表);
        var 列一覧=表.Columns.Select(候補の項目=>new SqlColumn(候補の項目.Name,new SqlType(候補の項目.SqlTypeName,候補の項目.ClrType,候補の項目.MaximumLength,候補の項目.Precision,候補の項目.Scale,候補の項目.Collation),候補の項目.IsNullable,名前,候補の項目.Ordinal){IsSqlUnsupported=候補の項目.IsSqlUnsupported}).ToArray();
        var インプロセス接続=公開登録.Adapter as InProcessDatabaseAdapter;
        return new(new(公開登録.Name,表.SchemaName,表.TableName),列一覧,Read){
            FindEqualityIndex=等値索引を探す,
            CompositeEqualityIndexes=インプロセス接続 is null||列一覧.Any(static 列=>列.IsSqlUnsupported)?[]:
                インプロセス接続.FindCompositeEqualityIndexes(表.IdentifierKey).Select(index=>index with{
                    Read=(値,トークン)=>ReadCore(トークン,(_,取消)=>index.Read(値,取消))
                }).ToArray(),
            ReadKnownRowCount=インプロセス接続 is null?null:()=>インプロセス接続.ReadKnownRowCount(表.IdentifierKey),
            存在判定のストア条件と一致するか=インプロセス接続 is null?null:校正=>インプロセス接続.存在判定のストア条件と一致するか(表.IdentifierKey,校正),
            DB校正設定を読む=インプロセス接続 is null?null:()=>インプロセス接続.Database.実行時の校正設定,
            グループ集計のストア条件=this.グループ集計のストア条件を取得するか?グループ集計のストア条件を取得する():null
        };
        整数グループ集計ストア条件? グループ集計のストア条件を取得する(){
            if(インプロセス接続?.Database.Options is not{GatewayProfile:null,StorageMode:DatabaseStorageMode.Storage} 構成)
                return null;
            return 構成.TableStorage.TryGetValue(表.IdentifierKey,out var ストア)
                ?new("Storage",ストア.IndexSize,ストア.PageSize,ストア.SegmentSize,ストア.MemorySize)
                :new("Storage",構成.IndexSize,構成.PageSize,構成.SegmentSize,構成.MemorySize);
        }
        SqlEqualityIndex? 等値索引を探す(int 列番号){
            if(列一覧.Any(列=>列.IsSqlUnsupported))
                return null;
            var 位置=(公開登録.Adapter as InProcessDatabaseAdapter)?.FindEqualityIndex(表.IdentifierKey,列番号);
            return 位置 is null?null:位置 with{Read=(値,トークン)=>ReadCore(トークン,(セッション,取消)=>位置.Read(値,取消))};
        }
        IEnumerable<object?[]> Read(CancellationToken cancellation){
            return ReadCore(cancellation,(session,_)=>公開登録.Adapter is InProcessDatabaseAdapter adapter
                ?adapter.ExecuteSqlSource(表.IdentifierKey,session).Rows:公開登録.Adapter.ExecuteSelect(表.FullName,null,null,session).Rows);
        }
        IEnumerable<object?[]> ReadCore(CancellationToken cancellation,Func<SessionContext,CancellationToken,IEnumerable<object?[]>> rows){
            SessionContext? ownedSession=null;var session=sqlSession.Value;
            if(session is null){ownedSession=new(0,公開登録.Name){CancellationToken=cancellation};session=ownedSession;}
            using var owned=ownedSession;
            using var read=ReadSqlDatabase(公開登録.Adapter,session);
            foreach(var row in rows(session,cancellation)){cancellation.ThrowIfCancellationRequested();yield return row;}
        }
    }
    private IEnumerable<object?[]> DatabaseRows(){
        yield return SqlServerDatabaseOptionCatalog.Expand(["master",1,"Japanese_CI_AS",(byte)0,"ONLINE",SqlServerVersion.CompatibilityLevel,false,(byte)0,"MULTI_USER",true,(byte)1,"FULL",0,"DATABASE_DEFAULT",(byte)0,"NONE",false,null]);
        foreach(var (database,id) in this.SqlDatabaseEntries()){yield return SqlServerDatabaseOptionCatalog.Expand([database.Name,id,database.DefaultCollation??"Japanese_CI_AS",(byte)0,"ONLINE",SqlServerVersion.CompatibilityLevel,database.IsReadOnly,(byte)0,"MULTI_USER",true,(byte)1,"FULL",0,"DATABASE_DEFAULT",(byte)0,"NONE",false,null]);}
    }
    private IEnumerable<(DatabaseRegistration Database,int Id)> SqlDatabaseEntries(){
        var id=5;
        foreach(var database in this.databases.Values){yield return (database,id++);}
    }
    internal short SqlDatabaseId(string name){
        if(name.Equals("master",StringComparison.OrdinalIgnoreCase)){return 1;}
        foreach(var (database,id) in this.SqlDatabaseEntries()){
            if(database.Name.Equals(name,StringComparison.OrdinalIgnoreCase)){return checked((short)id);}
        }
        throw new SqlQueryException("The selected database is unavailable.",4060);
    }
    public SqlRoutine? FindRoutine(SqlObjectName name){
        this.RejectForeignDatabaseTransaction(name.Database);
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("SUSER_SNAME",StringComparison.OrdinalIgnoreCase)){
            return new(name,null,new([new("@sid",new("varbinary",typeof(byte[]),85),true)],new("nvarchar",typeof(string),128),true,arguments=>{
                if(arguments[0] is byte[] sid&&sid.AsSpan().SequenceEqual(new byte[]{1})){return "sa";}return null;
            }));
        }
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.ToUpperInvariant() is "SUSER_SID" or "SID_BINARY"){
            // Windows のアカウントやグループを解決する機能は持たないので、本物で該当が無いときと同じく NULL を返す。
            IReadOnlyList<SqlParameter> parameters=[new("@login",new("nvarchar",typeof(string),128),true)];
            if(name.Name.Equals("SUSER_SID",StringComparison.OrdinalIgnoreCase)){parameters=[..parameters,new("@param",SqlType.Int,true)];}
            return new(name,null,new(parameters,new("varbinary",typeof(byte[]),85),true,_=>null));
        }
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("USER_NAME",StringComparison.OrdinalIgnoreCase)){
            // 利用者は所有者(dbo, principal_id 1)だけを持つ。sys.database_principals と同じ番号で引く。
            return new(name,null,new([new("@id",SqlType.Int,true)],new("nvarchar",typeof(string),128),true,arguments=>{
                if(arguments[0] is not int id){return null;}
                if(id==1){return "dbo";}
                return null;
            }));
        }
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("LOGINPROPERTY",StringComparison.OrdinalIgnoreCase)){
            // パスワードの方針(期限・ロック)は持たないので、本物で対象外のときと同じく NULL を返す。
            return new(name,null,new([new("@login",new("nvarchar",typeof(string),128),true),new("@property",new("nvarchar",typeof(string),128),true)],SqlType.Int,true,_=>null));
        }
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("HAS_PERMS_BY_NAME",StringComparison.OrdinalIgnoreCase)){
            // 接続は sa だけなので、本物の sysadmin と同じく権限ありの 1 を返す。対象名が NULL なら NULL。
            return new(name,null,new([new("@securable",new("nvarchar",typeof(string),-1),true),new("@class",new("nvarchar",typeof(string),60),true),new("@permission",new("nvarchar",typeof(string),60),true)],SqlType.Int,true,arguments=>{
                if(arguments[1] is null||arguments[2] is null){return null;}
                return 1;
            }));
        }
        if(name.Database.Equals("msdb",StringComparison.OrdinalIgnoreCase)&&name.Schema.Equals("dbo",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("fn_syspolicy_is_automation_enabled",StringComparison.OrdinalIgnoreCase)){
            // ポリシー管理は提供しないので、自動化は無効の 0。
            return new(name,null,new([],SqlType.Int,true,_=>0));
        }
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("HAS_DBACCESS",StringComparison.OrdinalIgnoreCase)){
            return new(name,null,new([new("@database",new("nvarchar",typeof(string),128),true)],SqlType.Int,true,arguments=>{
                if(arguments[0] is null){return null;}var database=(string)arguments[0]!;if(database.Equals("master",StringComparison.OrdinalIgnoreCase)||this.databases.ContainsKey(database)){return 1;}
                // SSMSは接続時にmsdbが1でないと「ポリシーの正常性状態を表示できません」を出す。msdb管理機能自体は未提供だが、能力照会は1を返して通知を避ける。
                if(database.Equals("msdb",StringComparison.OrdinalIgnoreCase)){return 1;}return null;
            }));
        }
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("COLLATIONPROPERTY",StringComparison.OrdinalIgnoreCase)){
            return new(name,null,new([new("@collation",new("nvarchar",typeof(string),128),true),new("@property",new("nvarchar",typeof(string),128),true)],SqlType.Int,true,arguments=>{
                if(arguments[0] is not string collation||arguments[1] is not string property){return null;}
                var shape=collation.ToUpperInvariant() switch{
                    "JAPANESE_CI_AS"=>(Lcid:1041,Style:196609),
                    "SQL_LATIN1_GENERAL_CP1_CI_AS" or "LATIN1_GENERAL_100_CI_AS"=>(Lcid:1033,Style:196609),
                    "LATIN1_GENERAL_BIN2" or "LATIN1_GENERAL_100_BIN2" or "LATIN1_GENERAL_100_BIN2_UTF8"=>(Lcid:1033,Style:0),
                    _=>throw new SqlQueryException("Unsupported collation: "+collation,40515)};
                return property.ToUpperInvariant() switch{"LCID"=>shape.Lcid,"COMPARISONSTYLE"=>shape.Style,_=>throw new SqlQueryException("Unsupported COLLATIONPROPERTY property: "+property,40515)};
            }));
        }
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.Equals("QUOTENAME",StringComparison.OrdinalIgnoreCase)){
            var textType=new SqlType("nvarchar",typeof(string),-1);
            return new(name,null,new([new("@value",textType,true),new("@delimiter",textType,true)],new("nvarchar",typeof(string),258),true,arguments=>{
                if(arguments[0] is not string value||arguments[1] is not string delimiter||value.Length>128||delimiter.Length!=1){return null;}
                char left;char right;
                switch(delimiter[0]){
                    case '[':case ']':left='[';right=']';break;
                    case '(':case ')':left='(';right=')';break;
                    case '{':case '}':left='{';right='}';break;
                    case '<':case '>':left='<';right='>';break;
                    case '\'':left='\'';right='\'';break;
                    case '"':left='"';right='"';break;
                    case '`':left='`';right='`';break;
                    default:return null;
                }
                return left+value.Replace(right.ToString(),new string(right,2),StringComparison.Ordinal)+right;
            }));
        }
        if(!this.databases.TryGetValue(name.Database,out var registration)){return null;}
        registration=this.GatewayTransactions?.ResolveGeneration(registration)??registration;
        using var read=ReadSqlDatabase(registration.Adapter);
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&(name.Name.Equals("OBJECTPROPERTYEX",StringComparison.OrdinalIgnoreCase)||name.Name.Equals("OBJECTPROPERTY",StringComparison.OrdinalIgnoreCase))){
            return new(name,null,new([new("@object_id",SqlType.Int,true),new("@property",new("nvarchar",typeof(string),-1),true)],SqlType.Int,true,arguments=>{
                if(arguments[0] is not int id||arguments[1] is not string property){return null;}
                // 本物のSQL Serverは、未知または対象外のプロパティ名にはNULLを返す(エラーにしない)。実機で確認済み。
                if(!property.Equals("IsSchemaBound",StringComparison.OrdinalIgnoreCase)&&!property.Equals("OwnerId",StringComparison.OrdinalIgnoreCase)){return null;}
                using var catalogRead=ReadSqlDatabase(registration.Adapter);
                SystemCatalogEmulator.TryCatalog("objects",registration.Adapter,registration.Views,registration.Routines,out var objects);
                var found=objects.Rows.FirstOrDefault(row=>Equals(row[1],id));if(found is null){return null;}
                if(property.Equals("OwnerId",StringComparison.OrdinalIgnoreCase)){return found[15];}
                SystemCatalogEmulator.TryCatalog("sql_modules",registration.Adapter,registration.Views,registration.Routines,out var modules);
                var ordinal=Array.FindIndex(modules.Columns.ToArray(),column=>column.Name.Equals("is_schema_bound",StringComparison.OrdinalIgnoreCase));
                if(ordinal<0){throw new SqlQueryException("sys.sql_modules.is_schema_bound is unavailable.",40515);}
                var module=modules.Rows.FirstOrDefault(row=>Equals(row[0],id));
                if(module is null){return 0;}
                if(module[ordinal] is null){return null;}
                return Convert.ToInt32(module[ordinal],global::System.Globalization.CultureInfo.InvariantCulture);
            }));
        }
        if(name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)&&name.Name.ToUpperInvariant() is "SCHEMA_NAME" or "SCHEMA_ID" or "OBJECT_NAME" or "OBJECT_ID"){
            var function=name.Name.ToUpperInvariant();var schemaFunction=function.StartsWith("SCHEMA_",StringComparison.Ordinal);
            SystemCatalogEmulator.TryCatalog(schemaFunction?"schemas":"objects",registration.Adapter,registration.Views,registration.Routines,out var catalog);
            var inputId=function.EndsWith("_NAME",StringComparison.Ordinal);
            var clauses=new List<string>();
            foreach(var row in catalog.Rows){
                var objectName=(string)row[0]!;var id=(int)row[1]!;
                if(schemaFunction){clauses.Add(inputId?$"WHEN {id} THEN {Literal(objectName)}":$"WHEN {Literal(objectName)} THEN {id}");}
                else if(inputId){clauses.Add($"WHEN {id} THEN {Literal(objectName)}");}
                else{
                    var schemaId=(int)row[2]!;SystemCatalogEmulator.TryCatalog("schemas",registration.Adapter,registration.Views,registration.Routines,out var schemaCatalog);
                    var schema=(string)schemaCatalog.Rows.First(r=>Equals(r[1],schemaId))[0]!;
                    clauses.Add($"WHEN {Literal(schema+"."+objectName)} THEN {id}");
                    if(schema.Equals("dbo",StringComparison.OrdinalIgnoreCase)){clauses.Add($"WHEN {Literal(objectName)} THEN {id}");}
                }
            }
            var argument=inputId?"int":"nvarchar(776)";var output=inputId?"nvarchar(128)":"int";
            var expression=clauses.Count==0?"NULL":"CASE @value "+string.Join(" ",clauses)+" ELSE NULL END";
            return new(name,$"CREATE FUNCTION sys.{function}(@value {argument}) RETURNS {output} AS BEGIN RETURN {expression}; END");
        }
        static string Literal(string value)=>"N'"+value.Replace("'","''",StringComparison.Ordinal)+"'";
        var routine=FindRegisteredRoutine(registration,name);
        if(routine is null){return null;}
        if(routine.ScalarReader is{} scalar&&registration.Adapter is InProcessDatabaseAdapter native){
            return new(name,routine.Definition,scalar.Bind(arguments=>{
                var session=CurrentSqlSession??throw new SqlQueryException("The function requires an active SQL session.",40515);
                using var read=native.AcquireReadSession(session);
                if(native.GatewayTransactions is{} manager){return manager.ExecuteNativeOperation(session,Read);}
                return Read();

                object? Read(){
                    using var receiver=new RoutineReceiverLease(native,scalar.Receiver,session.SnapshotTransaction?.Scope,static (_,write)=>{
                        if(write){throw new SqlQueryException("The function database is read only.",229);}
                    });
                    return scalar.Invoke(receiver.Value,arguments);
                }
            }));
        }
        if(routine.GeneratedMethod is{}method&&routine.Native is null){
            if(method.IsStub){throw new SqlQueryException($"Generated routine '{name.Schema}.{name.Name}' is a stub and cannot execute.",40515);}
            throw new SqlQueryException($"Generated routine '{name.Schema}.{name.Name}' is not bound to a database instance.",40515);
        }
        if(routine.Definition is null&&routine.Native is null){throw new SqlQueryException($"SQL definition is unavailable for '{name.Schema}.{name.Name}'.",40515);}
        return new(name,routine.Definition,routine.Native);
    }
    private sealed class MasterAdapter:IDatabaseAdapter{
        public string DatabaseName=>"master";
        public IReadOnlyList<TableMetadata> GetTables()=>[];
        public TableMetadata? FindTable(string name)=>null;
        public QueryResult ExecuteSelect(string tableName,IReadOnlyList<string>? columns,Func<object,bool>? predicate,SessionContext session)=>throw new InvalidOperationException("The relation does not exist in master.");
        public int ExecuteInsert(string tableName,IReadOnlyDictionary<string,object?> values,SessionContext session)=>throw new InvalidOperationException("master is read only.");
        public int ExecuteUpdate(string tableName,IReadOnlyDictionary<string,object?> values,Func<object,bool>? predicate,SessionContext session)=>throw new InvalidOperationException("master is read only.");
        public int ExecuteDelete(string tableName,Func<object,bool>? predicate,SessionContext session)=>throw new InvalidOperationException("master is read only.");
        public void BeginTransaction(SessionContext session)=>throw new InvalidOperationException("master is read only.");
        public void CommitTransaction(SessionContext session)=>throw new InvalidOperationException("No transaction is active.");
        public void RollbackTransaction(SessionContext session)=>throw new InvalidOperationException("No transaction is active.");
    }

}
public sealed record DatabaseRegistration(string Name,IDatabaseAdapter Adapter,bool IsReadOnly,string SchemaFingerprint,IReadOnlyList<DatabaseViewDefinition> Views,IReadOnlyList<DatabaseRoutineDefinition> Routines,string? DefaultCollation=null){
    internal ImportedSqlOrigin? SqlOrigin{get;init;}
    private string originalFingerprint=SchemaFingerprint;
    public string SchemaFingerprint{get=>DatabaseRegistry.EffectiveSchemaFingerprint(this.Adapter,this.originalFingerprint);init=>this.originalFingerprint=value;}
}
public sealed record DatabaseViewDefinition(string Schema,string Name,string? Definition,IReadOnlyList<SqlColumn> Columns,IReadOnlyList<ColumnCatalog>? SourceColumns=null){
    public string? OwnerName{get;init;}
    internal int? StableObjectId{get;init;}
    internal bool HideSqlDefinition{get;init;}
    internal Func<global::Seamless.Execution.ExecutionScope,IEnumerable<object?[]>>? NativeRows{get;init;}
    internal DatabaseQuery? NativeQuery{get;init;}
    internal IReadOnlyList<NativeViewReference>? NativeReferences{get;init;}
    internal IReadOnlyList<NativeViewColumnReference>? NativeColumnReferences{get;init;}
    internal Type? NativeRowType=>this.NativeQuery?.ResultType;
}
public sealed record DatabaseRoutineDefinition(string Schema,string Name,string? Definition,RoutineCatalog? Catalog=null,GeneratedRoutineBinding? GeneratedMethod=null,SqlNativeRoutine? Native=null){
    internal AuthorProcedure? Author{get;init;}
    internal SqlServer.SqlServerKeyedUpdateProcedure? KeyedUpdate{get;init;}
    internal NativeScalarReader? ScalarReader{get;init;}
    internal NativeTableReader? TableReader{get;init;}
    internal bool IsPublishedReadFunction=>this.Catalog is{HasMutation:false,Kind:RoutineKind.ScalarFunction or RoutineKind.TableFunction}
        &&(this.ScalarReader is not null||this.TableReader is not null);
}

internal sealed record NativeTableReader(Type Receiver,IReadOnlyList<SqlParameter> Parameters,IReadOnlyList<SqlColumn> Columns,
    Func<object?,IReadOnlyList<object?>,IEnumerable<object?[]>> Invoke){
    internal SqlNativeTableRoutine Bind(Func<IReadOnlyList<object?>,global::Seamless.Execution.ExecutionScope,IEnumerable<object?[]>> invoke,
        Func<IReadOnlyList<object?>,global::Seamless.Execution.ExecutionScope,bool>? hasRows=null)
        =>new(this.Parameters,this.Columns,invoke){HasRows=hasRows};
}

internal sealed record NativeScalarReader(Type Receiver,IReadOnlyList<SqlParameter> Parameters,SqlType ReturnType,bool IsNullable,
    Func<object?,IReadOnlyList<object?>,object?> Invoke){
    internal SqlNativeRoutine Bind(Func<IReadOnlyList<object?>,object?> invoke)=>new(this.Parameters,this.ReturnType,this.IsNullable,invoke);
}
