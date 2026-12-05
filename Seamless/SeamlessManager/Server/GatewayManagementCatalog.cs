using System.Security.Cryptography;
using System.Text;
using System.Reflection;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Rdbms;
using Seamless.Security;

namespace Seamless.Management.Server;


/// <summary>SQL が使用中の公開世代から管理カタログを読む。DB や DLL を開き直さない。</summary>
internal sealed class GatewayManagementCatalog(GatewayTransactionManager transactions,HttpGatewayAuthorization authorization,string? storageDirectory=null,string? workingDirectory=null,string? cacheDirectory=null){
    private readonly ServerHealthMonitor serverHealth=new();
    internal ServerHealthSnapshot ServerHealth(CancellationToken cancellation)=>
        this.serverHealth.Read(()=>new[]{storageDirectory,workingDirectory,cacheDirectory}.OfType<string>().Select(path=>(Path.GetFullPath(path),false)),cancellation);
    internal void DisposeServerHealth()=>this.serverHealth.Dispose();
    internal bool SupportsDrafts=>storageDirectory is not null;
    internal GatewayTransactionManager Transactions=>transactions;
    internal GatewaySchemaDraft SchemaDraft(GatewaySchemaDraftRequest request,AuthorizationLease operation){
        var db=transactions.PublishedCatalog().SingleOrDefault(db=>Id(db)==request.DatabaseId);
        if(db is null||!authorization.CanApplySource(operation,db.Name)){throw new ManagementException("Permission","DB の下書きを確認・適用する権限がありません。");}
        if(db.Epoch!=request.Version){throw new ManagementException("Conflict","公開版が変わりました。DB を開き直してください。");}
        if(storageDirectory is null||!DatabaseDesigner.IsManagedDatabaseName(db.Name)){throw new ManagementException("Unsupported","この DB 名の下書きは扱えません。");}
        var relative=Path.Combine("drafts",db.Name,db.Name+".cs");
        var path=Path.GetFullPath(storageDirectory);
        foreach(var part in relative.Split(Path.DirectorySeparatorChar)){
            path=Path.Combine(path,part);
            try{if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0){throw new ManagementException("Validation","下書きのリンクは使用できません。");}}
            catch(IOException error)when(error is FileNotFoundException or DirectoryNotFoundException){
                if(request.ExpectedSourceHash is not null){throw new ManagementException("Conflict","確認した下書きがありません。");}
                return new(relative,db.Generated.TypeNamespace,null,false);
            }
        }
        string source;
        using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read)){
            if(input.Length>1<<20){throw new ManagementException("Validation","下書きの上限は 1 MiB です。");}
            using var reader=new StreamReader(input,new UTF8Encoding(false,true));source=reader.ReadToEnd();
        }
        var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        if(request.ExpectedSourceHash is{} expected){
            if(expected!=hash){throw new ManagementException("Conflict","確認後に C# 下書きが変更されました。");}
            transactions.ApplyAuthorSource(db.Name,request.Version,source,operation.CancellationToken);
            return new(relative,db.Generated.TypeNamespace,hash,true);
        }
        return new(relative,db.Generated.TypeNamespace,hash,source==db.Schema.AuthorSource);
    }
    internal DatabaseCalibrationSettings 校正設定を読む(string id,AuthorizationLease operation)=>
        transactions.校正設定を読む(this.CalibrationSettingsDatabase(id,operation));
    internal DatabaseCalibrationSettings 校正設定を保存する(DatabaseCalibrationSettingsEdit edit,AuthorizationLease operation){
        var databaseId=this.CalibrationSettingsDatabase(edit.DatabaseId,operation);
        if(edit.AutomaticCalibration is not null){throw new ManagementException("Unsupported","この接続では自動校正モードを切り替えられません。");}
        return transactions.校正設定を保存する(databaseId,edit,operation.CancellationToken);
    }
    private int CalibrationSettingsDatabase(string id,AuthorizationLease operation){
        operation.ThrowIfCancellationRequested();
        var database=transactions.PublishedCatalog().SingleOrDefault(candidate=>Id(candidate)==id);
        if(database is null||!authorization.CanManageDatabasePermissions(operation,database.Name,database.Adapter)){
            throw new ManagementException("Permission","対象 DB の省メモリ設定を管理できません。");
        }
        return database.Id;
    }

    internal bool SetSqlHistoryReader(GatewaySqlHistoryReaderChange request,AuthorizationLease operation){
        var db=transactions.PublishedCatalog().SingleOrDefault(candidate=>Id(candidate)==request.DatabaseId);
        if(db is null||!authorization.CanManageDatabasePermissions(operation,db.Name,db.Adapter)){
            throw new ManagementException("Permission","対象 DB の SQL 履歴の閲覧権限を変更できません。");
        }
        try{request.Reader.Validate();}
        catch(ArgumentException){throw new ManagementException("Validation","認証元 ID と利用者 ID を指定してください。");}
        return transactions.SetSqlHistoryReader(db,request.Reader,request.Granted,operation.CancellationToken);
    }
    internal object Read(RpcRequest request,AuthorizationLease operation){
        operation.ThrowIfCancellationRequested();
        var visible=transactions.PublishedCatalog().Where(db=>authorization.CanDiscover(operation,db.Name)).ToArray();
        if(request.Operation=="gatewaySqlProcedureHistory"){
            var history=ManagementJson.Read<GatewaySqlProcedureHistoryRequest>(request.Payload);
            var source=visible.SingleOrDefault(db=>Id(db)==history.DatabaseId)
                ??throw new ManagementException("NotFound","公開DBがありません。");
            return transactions.ReadSqlProcedures(source,operation.Audit.Subject,history.ExecutionId,operation.CancellationToken);
        }
        if(request.Operation=="readRows"){
            var rows=ManagementJson.Read<TableRowsRequest>(request.Payload);
            NativeRuntime.ValidateReadRows(rows);
            var source=visible.SingleOrDefault(item=>item.Name.Equals(rows.Database,StringComparison.OrdinalIgnoreCase))
                ??throw new ManagementException("NotFound","公開DBがありません。");
            if(rows.ExpectedVersion is{} version&&source.Epoch!=version){throw new ManagementException("SchemaMismatch","表の公開版が変わりました。");}
            var binding=source.Generated.Tables.SingleOrDefault(item=>item.Kind==GeneratedRelationKind.Table&&item.ObjectName==rows.Table);
            var identity=binding is null?null:source.Schema.Tables.Single(item=>item.Name==binding.SourceTable&&item.Schema==binding.SourceSchema);
            if(identity is null||!authorization.CanAccessTable(operation,source.Name,source.Adapter,new(identity.Schema,identity.Name,[],null,identity.Id),SecurityPermission.Discover|SecurityPermission.Read)){
                throw new ManagementException("Permission","表の行を参照する権限がありません。");
            }
            using var session=new SessionContext(0,source.Name){CancellationToken=operation.CancellationToken};
            using var context=DatabaseRegistry.EnterSqlSession(session);
            using var read=transactions.AcquireRead(session,source.Adapter);
            return NativeRuntime.ReadPublishedTable(source.Adapter.Database,DatabaseTableDeclaration.Read(source.DatabaseType),rows,source.Epoch,operation.CancellationToken);
        }
        var stamp=transactions.WalId.ToString("N")+"/"+operation.Snapshot.PolicyVersion+"/"+
            string.Join("/",visible.Select(db=>db.Id+"-"+db.Epoch+"-"+db.Hash));
        var token=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));
        if(request.Operation=="catalogDatabases"){
            var page=ManagementJson.Read<DatabasePage>(request.Payload);
            Check(page.VersionToken);
            return ManagementService.Slice(visible.Select(db=>new CatalogDatabase(Id(db),db.Name,Id(db),db.Epoch,db.Hash,false){
                CanManageSqlHistoryReaders=db.Schema.HasSqlHistoryReaders&&authorization.CanManageDatabasePermissions(operation,db.Name,db.Adapter),
                CanManageCalibrationSettings=authorization.CanManageDatabasePermissions(operation,db.Name,db.Adapter)
            }),page.Cursor,token);
        }
        var query=ManagementJson.Read<CatalogRequest>(request.Payload);
        Check(query.VersionToken);
        var db=visible.SingleOrDefault(item=>Id(item)==query.DatabaseId)??throw new ManagementException("NotFound","公開DBがありません。");
        var objects=Objects(db,operation);
        return request.Operation switch{
            "catalogSchemas"=>ManagementService.Slice(objects.Select(item=>item.Object.Schema).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(name=>new CatalogSchema(name)),query.Cursor,token),
            "catalogObjects"=>ManagementService.Slice(objects.Select(item=>item.Object).Where(item=>
                (query.Schema is null||query.Schema==item.Schema)&&(query.Kind is null||query.Kind==item.Kind)&&
                (string.IsNullOrEmpty(query.NameFilter)||item.Name.Contains(query.NameFilter,StringComparison.OrdinalIgnoreCase))),query.Cursor,token),
            "catalogPublishedDetails"=>ReadDetails(db,objects.FirstOrDefault(item=>item.Object.Id==query.ObjectId)
                ??throw new ManagementException("NotFound","公開オブジェクトがありません。"),operation),
            _=>throw new ManagementException("Unsupported","未対応のカタログ操作です。")
        };
        void Check(string? expected){
            if(!string.IsNullOrEmpty(expected)&&expected!=token){throw new ManagementException("CatalogChanged","公開定義または権限が変わりました。一覧を更新してください。");}
        }
    }

    private CatalogObjectDetails ReadDetails(GatewayTransactionManager.CatalogPublication db,CatalogObjectDetails details,AuthorizationLease operation){
        var descriptor=details.Object;
        if(descriptor.Kind=="Table"){
            var table=db.Schema.Definition.Schemas.SingleOrDefault(schema=>schema.Name==descriptor.Schema)?.Tables
                .SingleOrDefault(item=>item.Name==descriptor.Name);
            if(table is null){return details;}
            var metadata=new TableMetadata(descriptor.Schema,descriptor.Name,[],table.PrimaryKey);
            return details with{Constraints=SystemCatalogEmulator.ReadTableConstraints(metadata,table)
                .Select(constraint=>new CatalogTableConstraint(constraint.Name,constraint.Kind,constraint.Disabled)).ToArray()};
        }
        if(descriptor.Kind!="View"||authorization.AccessSqlObject(operation,db.Adapter,new(db.Name,descriptor.Schema,descriptor.Name),
            SecurityResourceKind.View,SecurityPermission.Discover|SecurityPermission.ReadSource) is null){return details;}
        var view=db.Adapter.GetViews().Single(item=>item.Schema==descriptor.Schema&&item.Name==descriptor.Name);
        var imported=db.Schema.Definition.Schemas.SingleOrDefault(schema=>schema.Name==view.Schema)?.Views
            .SingleOrDefault(item=>item.Name==view.Name&&!item.CreatedBySchemaPublisher)?.Definition;
        imported??=db.DatabaseType.Assembly.GetCustomAttributes<ImportedDatabaseSourceAttribute>()
            .FirstOrDefault(item=>item.Kind==ImportedDatabaseSourceKind.View&&item.Schema==view.Schema&&item.Name==view.Name&&!string.IsNullOrWhiteSpace(item.Definition))?.Definition;
        if(view.NativeQuery?.OriginalCSharp is null&&view.NativeQuery?.OptimizedCSharp is null&&imported is null){return details;}
        return details with{ViewSource=new(view.NativeQuery?.OriginalCSharp,view.NativeQuery?.OptimizedCSharp,imported)};
    }

    private IEnumerable<CatalogObjectDetails> Objects(GatewayTransactionManager.CatalogPublication db,AuthorizationLease operation){
        var tables=db.Schema.Tables.ToDictionary(table=>(table.Schema,table.Name));
        var bindings=db.Generated.Tables.ToDictionary(table=>table.ObjectName,StringComparer.Ordinal);
        foreach(var item in NativeCatalog.Read(db.DatabaseType,null)){
            operation.ThrowIfCancellationRequested();
            var details=item.Details;
            var descriptor=details.Object;
            if(descriptor.Kind=="Table"&&bindings.TryGetValue(descriptor.Id,out var binding)&&tables.TryGetValue((binding.SourceSchema,binding.SourceTable),out var table)){
                var metadata=new TableMetadata(table.Schema,table.Name,[],null,table.Id);
                if(!authorization.CanAccessTable(operation,db.Name,db.Adapter,metadata,SecurityPermission.Discover)){continue;}
                var columns=binding.Columns.Where(col=>!col.IsSynthetic).ToDictionary(col=>col.PropertyName,StringComparer.Ordinal);
                CatalogField[] Fields(CatalogField[] fields)=>fields.Where(field=>columns.ContainsKey(field.Name))
                    .Select(field=>field with{DisplayName=columns[field.Name].SourceName}).ToArray();
                var formulas=db.Adapter.AuthorFormulas(table.Schema,table.Name).Select(column=>new CatalogField(column.Name,column.SqlTypeName));
                details=details with{Object=descriptor with{Schema=table.Schema,Name=table.Name},Columns=[..Fields(details.Columns),..formulas],KeyMembers=Fields(details.KeyMembers)};
                yield return details with{Source=Origin(),ForeignKeys=[]};
            }
        }
        foreach(var view in db.Adapter.GetViews()){
            if(!CanSee(view.Schema,view.Name,SecurityResourceKind.View)){continue;}
            var reflected=view.NativeRowType is not{} rowType?null:DatabaseDefinitionSchema.ReadRowColumns(view.Schema,view.Name,rowType)
                .ToDictionary(entry=>entry.Column.ColumnName,entry=>entry.Column,StringComparer.Ordinal);
            var columns=view.Columns.Select(column=>{
                var member=reflected?.GetValueOrDefault(column.Name);
                var type=column.IsSqlUnsupported?member?.ClrType.FullName??column.Type.ClrType.FullName??column.Type.ClrType.Name:column.Type.Name;
                return new CatalogField(column.Name,type){
                    ClrMemberName=member is not null&&member.MemberName!=column.Name?member.MemberName:null,
                    IsNullable=column.IsNullable,IsSqlUnsupported=column.IsSqlUnsupported
                };
            }).ToArray();
            yield return new(Descriptor("View",view.Schema,view.Name) with{RecordType=view.NativeRowType?.FullName??""},columns,[],[],null,Origin());
        }
        foreach(var schema in db.Schema.Definition.Schemas){
            foreach(var routine in schema.Routines){
                var kind=routine.Kind switch{RoutineKind.StoredProcedure=>SecurityResourceKind.Procedure,RoutineKind.TableFunction=>SecurityResourceKind.TableFunction,RoutineKind.ScalarFunction=>SecurityResourceKind.ScalarFunction,_=>throw new InvalidDataException("Unknown SQL routine kind.")};
                if(!CanSee(schema.Name,routine.Name,kind)){continue;}
                yield return new(Descriptor(routine.Kind.ToString(),schema.Name,routine.Name),Columns(routine.ResultColumns),[],
                    routine.Parameters.Select(p=>new CatalogField(p.Name,TypeName(p.Type))).ToArray(),routine.ReturnType is{} t?TypeName(t):null,Origin());
            }
        }
        foreach(var routine in db.Adapter.AuthorProcedures){
            if(!CanSee(routine.Schema,routine.Name,SecurityResourceKind.Procedure)){continue;}
            yield return new(Descriptor("StoredProcedure",routine.Schema,routine.Name),[],[],
                routine.Catalog!.Parameters.Select(p=>new CatalogField(p.Name,TypeName(p.Type))).ToArray(),"int",Origin());
        }
        bool CanSee(string schema,string name,SecurityResourceKind kind)=>authorization.AccessSqlObject(operation,db.Adapter,new(db.Name,schema,name),kind,SecurityPermission.Discover) is not null;
        CatalogSource Origin()=>new(Id(db),db.Epoch,db.Hash,null,0,0,false){UnavailableReason="PublishedMetadata"};
        static string TypeName(DatabaseType type)=>type.SqlTypeName??type.Kind.ToString();
        static CatalogField[] Columns(IReadOnlyList<ColumnCatalog> columns)=>columns.Select(c=>new CatalogField(c.Name,TypeName(c.Type))).ToArray();
        static CatalogObject Descriptor(string kind,string schema,string name)=>new("["+schema.Replace("]","]]")+"].["+name.Replace("]","]]")+"]",name,schema,kind,"");
    }
    internal static string Id(GatewayTransactionManager.CatalogPublication db)=>GatewayTransactionManager.公開カタログの定義IDを取得する(db.Id);
    private sealed record DatabasePage(long Cursor=0,string VersionToken="");
}
