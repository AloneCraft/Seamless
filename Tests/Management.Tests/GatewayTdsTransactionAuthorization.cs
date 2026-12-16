using System.Data;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Authentication;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Rdbms;
using Seamless.Execution;
using Seamless.Management;
using Seamless.Management.Components;
using Seamless.Management.Server;
using Seamless.Security;
using Seamless.Transport.Kestrel;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class GatewayTdsTransactionAuthorization{
    [Fact]
    public Task GeneratedTableFunctionUsesAuthenticatedConnectionContext()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"routine-context-"+Guid.NewGuid().ToString("N"));
        var options=Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128L<<20};
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),CreateCompiler(root),options,[]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var server=Guid.NewGuid();
        var owner=new SecuritySubjectId(issuer.Id,"context-owner");
        var creator=new SecurityRole(Guid.NewGuid(),"creator",[new(server,SecurityPermission.CreateDatabase)]);
        using var policy=new AuthorizationManager(new(1,[new(server,null,SecurityResourceKind.Server,"host")],[creator],[
            new(owner,SecurityPrincipalKind.User,creator.Id)]));
        const string collation="Latin1_General_100_CI_AS";
        var territoryType=new DatabaseType(DatabaseTypeKind.String,false,50,SqlTypeName:"nvarchar",Collation:collation);
        var numberType=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var territories=new TableCatalog("Territories",[
            new(0,"Id",numberType,false),new(1,"Territory",territoryType,false),
            new(2,"BinaryTerritory",territoryType with{Collation="Latin1_General_BIN2"},false)
        ],new("PK_Territories",[new("Id",false)]));
        var definition=new DatabaseCatalog("ContextDb",[new("dbo",[territories],routines:[
            new("dbo","ReadConnection",RoutineKind.TableFunction,null,[],[
                new(0,"DatabaseUser",new(DatabaseTypeKind.String,true,128,SqlTypeName:"nvarchar",Collation:collation),false),
                new(1,"Marker",new(DatabaseTypeKind.Object,true,SqlTypeName:"sql_variant"),false)],
                "CREATE FUNCTION dbo.ReadConnection() RETURNS TABLE AS RETURN SELECT USER_NAME() AS [DatabaseUser], SESSION_CONTEXT(N'Marker') AS Marker;",false,0,1),
            new("dbo","CompareTerritory",RoutineKind.TableFunction,null,[],[
                new(0,"Linguistic",numberType with{IsNullable=true},false),
                new(1,"Binary",numberType with{IsNullable=true},false)],
                """
                CREATE FUNCTION dbo.CompareTerritory() RETURNS TABLE AS RETURN
                SELECT CASE WHEN t.Territory = SESSION_CONTEXT(N'Marker') THEN 1
                            WHEN t.Territory <> SESSION_CONTEXT(N'Marker') THEN 0 END AS [Linguistic],
                       CASE WHEN SESSION_CONTEXT(N'Marker') = t.BinaryTerritory THEN 1
                            WHEN SESSION_CONTEXT(N'Marker') <> t.BinaryTerritory THEN 0 END AS [Binary]
                FROM dbo.Territories AS t;
                """,false,0,1),
            new("dbo","ReadFixedRoles",RoutineKind.TableFunction,null,[],[
                new(0,"IsOwner",numberType with{IsNullable=true},false),
                new(1,"IsPublic",numberType with{IsNullable=true},false),
                new(2,"NullRole",numberType with{IsNullable=true},false),
                new(3,"SalesRole",numberType with{IsNullable=true},false)],
                """
                CREATE FUNCTION dbo.ReadFixedRoles() RETURNS TABLE AS RETURN
                SELECT IS_MEMBER(N'db_owner') AS IsOwner,IS_ROLEMEMBER(N'public') AS IsPublic,
                       IS_ROLEMEMBER(NULL) AS NullRole,IS_ROLEMEMBER(N'Sales'+N'Managers') AS SalesRole;
                """,false,0,1)
        ])],collation);
        var now=DateTimeOffset.UtcNow;
        using(var ownerSession=policy.CreateSession(new AuthenticatedIdentity(owner,"context-owner",[],now.AddMinutes(5),now)))
        using(var operation=ownerSession.BeginOperation()){
            await host.Transactions.CreateDatabaseAsync(definition,operation,server);
        }
        var authorization=new HttpGatewayAuthorization(verifier,policy,_=>null){OwnerRegistry=host.Databases};
        using var tds=TdsServer.CreateAuthenticated(0,new(host.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog=definition.Name,
            Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=30};
        settings["Server Certificate"]=pin;
        await using var first=Connect();
        await using var second=Connect();
        await first.OpenAsync();
        await second.OpenAsync();
        await Execute(first,"CREATE ROLE SalesManagers");
        using(var command=new SqlCommand("SELECT * FROM dbo.ReadFixedRoles()",first))
        await using(var rows=await command.ExecuteReaderAsync()){
            Assert.True(await rows.ReadAsync());
            Assert.Equal(1,rows.GetInt32(0));
            Assert.Equal(1,rows.GetInt32(1));
            Assert.True(rows.IsDBNull(2));
            Assert.Equal(0,rows.GetInt32(3));
            Assert.False(await rows.ReadAsync());
        }
        await Execute(first,"INSERT dbo.Territories VALUES (1,N'North',N'North')");
        Assert.Equal(((int?)null,(int?)null),await Compare(first));
        await Set(first,"First");
        Assert.Equal(("dbo","First"),await Read(first));
        Assert.Equal(("dbo",null),await Read(second));
        await Set(second,"Second");
        Assert.Equal(("dbo","Second"),await Read(second));
        Assert.Equal(("dbo","First"),await Read(first));
        var ansi=new string('a',6000);
        using(var command=new SqlCommand("EXEC sys.sp_set_session_context 'Marker','"+ansi+"'",second)){
            await command.ExecuteNonQueryAsync();
        }
        Assert.Equal(("dbo",ansi),await Read(second));
        Assert.Equal(("dbo","First"),await Read(first));
        await Set(first,"north ");
        Assert.Equal(((int?)1,(int?)0),await Compare(first));
        await Execute(first,"EXEC sys.sp_set_session_context N'Marker','North'");
        Assert.Equal(((int?)1,(int?)0),await Compare(first));
        await Execute(first,"EXEC sys.sp_set_session_context N'Marker',7");
        Assert.Equal(((int?)0,(int?)0),await Compare(first));
        var engine=new SqlExecutionEngine(host.Databases);
        using var unprotected=new SessionContext(1,definition.Name);
        Assert.Equal(40515,Assert.Throws<Seamless.Database.Query.SqlQueryException>(()=>
            engine.Execute("SELECT * FROM dbo.ReadConnection()",unprotected).Rows.ToArray()).Number);
        Assert.Equal(40515,Assert.Throws<Seamless.Database.Query.SqlQueryException>(()=>
            engine.Execute("SELECT * FROM dbo.ReadFixedRoles()",unprotected).Rows.ToArray()).Number);

        SqlConnection Connect()=>new(settings.ConnectionString){
            AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,owner.Value,scope:"seamless.database")
        };
        static async Task Set(SqlConnection connection,string value){
            using var command=new SqlCommand("EXEC sys.sp_set_session_context N'Marker',@value",connection);
            command.Parameters.Add("@value",SqlDbType.NVarChar,32).Value=value;
            await command.ExecuteNonQueryAsync();
        }
        static async Task Execute(SqlConnection connection,string sql){
            using var command=new SqlCommand(sql,connection);
            await command.ExecuteNonQueryAsync();
        }
        static async Task<(int? Linguistic,int? Binary)> Compare(SqlConnection connection){
            using var command=new SqlCommand("SELECT * FROM dbo.CompareTerritory()",connection);
            await using var rows=await command.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            return (rows.IsDBNull(0)?null:rows.GetInt32(0),rows.IsDBNull(1)?null:rows.GetInt32(1));
        }
        static async Task<(string DatabaseUser,string? Marker)> Read(SqlConnection connection){
            using var command=new SqlCommand("SELECT * FROM dbo.ReadConnection()",connection);
            await using var rows=await command.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            Assert.Equal("sql_variant",rows.GetDataTypeName(1));
            var result=(rows.GetString(0),rows.IsDBNull(1)?null:rows.GetString(1));
            Assert.False(await rows.ReadAsync());
            return result;
        }
    });

    [Fact]
    public Task SchemaScriptProtectsImportedDatabasePermissions()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"schema-security-"+Guid.NewGuid().ToString("N"));
        var number=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var table=new TableCatalog("Items",[new(0,"Id",number,false,"((1))"){DefaultConstraintName="DF_Items_Id"}],
            new("PK_Items",[new("Id",false)]),checkConstraints:[
                new("CK_Items_Id","([Id]>(0))",false){IsNotTrusted=true},
                new("CK_Items_Disabled","([Id]>(16))",true)
            ]);
        var secured=new DatabaseCatalog("secured",[new("dbo",[table])],"Japanese_CI_AS"){
            ImportedSqlDatabaseSecurity=new(
                [new("RestoreRole","R","NONE","dbo",null),new("RestoreUser","S","NONE",null,"dbo")],
                [new("RestoreRole","RestoreUser",false)],
                [new("RestoreRole","dbo","OBJECT_OR_COLUMN","SELECT","G","dbo","Items",null)])
        };
        var clean=secured with{Name="clean",ImportedSqlDatabaseSecurity=null};
        var options=Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=192L<<20};
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),CreateCompiler(root),options,[secured,clean]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var server=Guid.NewGuid();
        var securedId=Guid.NewGuid();
        var cleanId=Guid.NewGuid();
        var securedSchema=Guid.NewGuid();
        var cleanSchema=Guid.NewGuid();
        var securedTable=Guid.NewGuid();
        var cleanTable=Guid.NewGuid();
        const SecurityPermission readSource=SecurityPermission.Discover|SecurityPermission.ReadSource;
        var reader=new SecurityRole(Guid.NewGuid(),"reader",[new(securedId,readSource),new(cleanId,readSource|SecurityPermission.ManagePermissions)]);
        var custodian=new SecurityRole(Guid.NewGuid(),"custodian",[new(securedId,readSource|SecurityPermission.ManagePermissions),new(cleanId,readSource)]);
        var manager=new SecurityRole(Guid.NewGuid(),"manager",[new(securedId,SecurityPermission.Discover|SecurityPermission.ManagePermissions)]);
        var creator=new SecurityRole(Guid.NewGuid(),"creator",[new(server,SecurityPermission.CreateDatabase)]);
        var owner=new SecuritySubjectId(issuer.Id,"creator");
        using var policy=new AuthorizationManager(new(1,[
            new(server,null,SecurityResourceKind.Server,"host"),
            new(securedId,server,SecurityResourceKind.Database,"secured"),new(securedSchema,securedId,SecurityResourceKind.Schema,"dbo"),
            new(securedTable,securedSchema,SecurityResourceKind.Table,"Items"),
            new(cleanId,server,SecurityResourceKind.Database,"clean"),new(cleanSchema,cleanId,SecurityResourceKind.Schema,"dbo"),
            new(cleanTable,cleanSchema,SecurityResourceKind.Table,"Items")
        ],[reader,custodian,manager,creator],[
            new(new(issuer.Id,"reader"),SecurityPrincipalKind.User,reader.Id),
            new(new(issuer.Id,"custodian"),SecurityPrincipalKind.User,custodian.Id),
            new(new(issuer.Id,"manager"),SecurityPrincipalKind.User,manager.Id),
            new(owner,SecurityPrincipalKind.User,creator.Id)
        ]));
        var now=DateTimeOffset.UtcNow;
        using(var ownerSession=policy.CreateSession(new AuthenticatedIdentity(owner,"creator",[],now.AddMinutes(5),now)))
        using(var operation=ownerSession.BeginOperation()){
            await host.Transactions.CreateDatabaseAsync(secured with{Name="owned"},operation,server);
        }
        var authorization=new HttpGatewayAuthorization(verifier,(identity,cancellation)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
        },Resource,TableResource){
            OwnerRegistry=host.Databases,
            PublishedDatabaseResource=PublishedResource
        };
        using var tds=TdsServer.CreateAuthenticated(0,new(host.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        await using var limited=Connect("reader","secured");
        await using var allowed=Connect("custodian","secured");
        await using var noSource=Connect("manager","secured");
        await using var ordinary=Connect("custodian","clean");
        await using var owning=Connect("creator","owned");
        foreach(var connection in new[]{limited,allowed,noSource,ordinary,owning}){await connection.OpenAsync();}
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>ReadScript(limited))).Number);
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>ReadScript(noSource))).Number);
        using(var smoke=new SqlCommand("SELECT 1",limited)){Assert.Equal(1,await smoke.ExecuteScalarAsync());}
        var plain=await ReadScript(ordinary);
        Assert.Contains("CREATE TABLE [dbo].[Items]",plain.Before,StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT [DF_Items_Id] DEFAULT (1)",plain.Before,StringComparison.Ordinal);
        Assert.Contains("WITH NOCHECK ADD CONSTRAINT [CK_Items_Id] CHECK ([Id]>(0))",plain.After,StringComparison.Ordinal);
        Assert.DoesNotContain("RestoreRole",plain.After,StringComparison.Ordinal);
        var privileged=await ReadScript(allowed);
        Assert.Equal(privileged,await ReadScript(owning));
        Assert.DoesNotContain("RestoreRole",privileged.Before,StringComparison.Ordinal);
        Assert.Contains("CREATE ROLE [RestoreRole] AUTHORIZATION [dbo];",privileged.After,StringComparison.Ordinal);
        Assert.Contains("CREATE USER [RestoreUser] WITHOUT LOGIN",privileged.After,StringComparison.Ordinal);
        Assert.Contains("ALTER ROLE [RestoreRole] ADD MEMBER [RestoreUser];",privileged.After,StringComparison.Ordinal);
        Assert.Contains("GRANT SELECT ON OBJECT::[dbo].[Items] TO [RestoreRole] AS [dbo];",privileged.After,StringComparison.Ordinal);

        var published=host.Transactions.PublishedCatalog().Single(item=>item.Name=="owned");
        var database=published.DatabaseType;
        var source=$$"""
            using Seamless.Linq;
            namespace {{database.Namespace}}.Views.dbo{
                public readonly record struct Filtered(int Id);
                public readonly record struct AllIds(int Id);
                public readonly record struct MatchedIds(int Id,int MatchedId);
            }
            namespace {{database.Namespace}}.Queries{
                public static class ExportViews{
                    extension(global::{{database.FullName}}.Readers.dbo.IReader q){
            #if NET10_0_OR_GREATER
                        public Seamless.Collections.ISet<Views.dbo.Filtered> Filtered=>q.Items.Where(row=>row.Id>10).Select(row=>new Views.dbo.Filtered(row.Id));
            #else
                        public Seamless.Collections.ISet<Views.dbo.Filtered> Filtered=>q.Items.Where(row=>row.Id<0).Select(row=>new Views.dbo.Filtered(row.Id));
            #endif
                        public Seamless.Collections.ISet<Views.dbo.AllIds> AllIds=>q.Items.Select(row=>new Views.dbo.AllIds(row.Id));
                        public Seamless.Collections.ISet<Views.dbo.MatchedIds> MatchedIds=>q.Items
                            .Join(q.Items,left=>left.Id,right=>right.Id,(left,right)=>(left,right))
                            .Where(pair=>pair.Item1.Id>10)
                            .Select(pair=>new Views.dbo.MatchedIds(pair.Item1.Id,pair.Item2.Id));
                    }
                }
            }
            """;
        host.Transactions.ApplyAuthorSource("owned",published.Epoch,source,default);
        var edited=await ReadScript(owning);
        Assert.Contains("CREATE VIEW [dbo].[Filtered]",edited.After);
        Assert.Contains("CREATE VIEW [dbo].[AllIds]",edited.After);
        Assert.DoesNotContain("999",edited.After);
        using(var insert=new SqlCommand("INSERT dbo.Items(Id) VALUES (8),(12)",owning)){Assert.Equal(2,await insert.ExecuteNonQueryAsync());}
        await AssertViewMatchesDefinition("AllIds",["Id"],[(8,null),(12,null)]);
        await AssertViewMatchesDefinition("Filtered",["Id"],[(12,null)]);
        await AssertViewMatchesDefinition("MatchedIds",["Id","MatchedId"],[(12,12)]);
        using(var ownerSession=policy.CreateSession(new AuthenticatedIdentity(owner,"creator",[],now.AddMinutes(5),now)))
        using(var operation=ownerSession.BeginOperation()){
            var management=new GatewayManagementCatalog(host.Transactions,authorization);
            object Catalog(string action,object query)=>management.Read(new(Guid.NewGuid(),action,null,"",ManagementJson.Element(query)),operation);
            var databases=Assert.IsType<CatalogPage<CatalogDatabase>>(Catalog("catalogDatabases",new{}));
            var db=Assert.Single(databases.Items,item=>item.Name=="owned");
            var views=Assert.IsType<CatalogPage<CatalogObject>>(Catalog("catalogObjects",new CatalogRequest(db.Id,databases.VersionToken,Kind:"View")));
            var view=Assert.Single(views.Items,item=>item.Name=="MatchedIds");
            var details=Assert.IsType<CatalogObjectDetails>(Catalog("catalogPublishedDetails",new CatalogRequest(db.Id,databases.VersionToken,ObjectId:view.Id)));
            Assert.Equal(db.ArtifactHash,details.Source.ArtifactHash);
            Assert.Equal(["Id","MatchedId"],details.Columns.Select(column=>column.Name));
            Assert.All(details.Columns,column=>{
                Assert.Equal("int",column.Type);
                Assert.False(column.IsNullable);
                Assert.False(column.IsSqlUnsupported);
            });
            Assert.Contains("pair.Item2.Id",details.ViewSource?.OriginalCSharp);
            var filtered=Assert.Single(views.Items,item=>item.Name=="Filtered");
            var imported=Assert.IsType<CatalogObjectDetails>(Catalog("catalogPublishedDetails",new CatalogRequest(db.Id,databases.VersionToken,ObjectId:filtered.Id)));
            Assert.Contains("row.Id>10",imported.ViewSource?.OriginalCSharp);
            Assert.Contains("SELECT 999 AS Id",imported.ViewSource?.ImportedSql);
            var tables=Assert.IsType<CatalogPage<CatalogObject>>(Catalog("catalogObjects",new CatalogRequest(db.Id,databases.VersionToken,Kind:"Table")));
            var items=Assert.Single(tables.Items,item=>item.Name=="Items");
            var tableDetails=Assert.IsType<CatalogObjectDetails>(Catalog("catalogPublishedDetails",new CatalogRequest(db.Id,databases.VersionToken,ObjectId:items.Id)));
            Assert.Contains(new CatalogTableConstraint("PK_Items","PRIMARY KEY",false),tableDetails.Constraints!);
            Assert.Contains(new CatalogTableConstraint("CK_Items_Disabled","CHECK",true),tableDetails.Constraints!);
        }
        using(var constraints=new SqlCommand("SELECT ENFORCED FROM DEFINITION_SCHEMA.TABLE_CONSTRAINTS WHERE CONSTRAINT_NAME='CK_Items_Disabled'",owning)){
            Assert.Equal("NO",await constraints.ExecuteScalarAsync());
        }
        if(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION") is{} destination){
            var path=Path.Combine(root,"owned.sql");
            await File.WriteAllTextAsync(path,edited.Before+"INSERT INTO dbo.Items(Id) VALUES (8),(12);\nGO\n"+edited.After);
            await VerifyScriptInSqlServer(path,destination);
        }
        var firstSourceGeneration=host.Transactions.PublishedCatalog().Single(item=>item.Name=="owned");
        host.Transactions.ApplyAuthorSource("owned",firstSourceGeneration.Epoch,
            source.Replace("row.Id>10","global::System.Math.Abs(row.Id)>10",StringComparison.Ordinal)
                .Replace("new Views.dbo.AllIds(row.Id)","new Views.dbo.AllIds(global::System.Math.Abs(row.Id-100))",StringComparison.Ordinal),default);
        var secondSourceGeneration=host.Transactions.PublishedCatalog().Single(item=>item.Name=="owned");
        Assert.NotEqual(firstSourceGeneration.Hash,secondSourceGeneration.Hash);
        Assert.DoesNotContain("Math.Abs",firstSourceGeneration.Adapter.GetViews().Single(view=>view.Name=="AllIds").NativeQuery?.OriginalCSharp);
        Assert.Contains("Math.Abs",secondSourceGeneration.Adapter.GetViews().Single(view=>view.Name=="AllIds").NativeQuery?.OriginalCSharp);
        var unsupported=await Assert.ThrowsAsync<SqlException>(()=>ReadScript(owning));
        Assert.Equal(40515,unsupported.Number);
        Assert.Contains("dbo.Filtered",unsupported.Message);

        using(var drop=new SqlCommand("DROP TABLE dbo.Items",owning)){
            var error=await Assert.ThrowsAsync<SqlException>(()=>drop.ExecuteNonQueryAsync());
            Assert.Equal(3729,error.Number);
            Assert.Contains("dbo.AllIds",error.Message);
            Assert.Contains("dbo.Filtered",error.Message);
        }
        using(var drop=new SqlCommand("DROP TABLE dbo.Items",limited)){
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>drop.ExecuteNonQueryAsync())).Number);
        }
        using(var select=new SqlCommand("SELECT Id FROM dbo.AllIds ORDER BY Id",owning)){Assert.Equal(88,await select.ExecuteScalarAsync());}
        using(var metadata=new SqlCommand("SELECT VIEW_DEFINITION FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME='AllIds'",owning)){
            Assert.Equal(DBNull.Value,await metadata.ExecuteScalarAsync());
        }
        using(var usage=new SqlCommand("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.VIEW_TABLE_USAGE WHERE VIEW_NAME='AllIds'",owning)){
            Assert.Equal("Items",await usage.ExecuteScalarAsync());
        }
        using(var usage=new SqlCommand("SELECT COLUMN_NAME FROM DEFINITION_SCHEMA.VIEW_COLUMN_USAGE WHERE VIEW_NAME='AllIds' AND TABLE_NAME='Items'",owning)){
            Assert.Equal("Id",await usage.ExecuteScalarAsync());
        }

        var beforeDrop=host.Transactions.PublishedCatalog().Single(item=>item.Name=="owned");
        using(var drop=new SqlCommand("DROP VIEW dbo.Filtered",owning)){await drop.ExecuteNonQueryAsync();}
        using(var metadata=new SqlCommand("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME='Filtered'",owning)){
            Assert.Null(await metadata.ExecuteScalarAsync());
        }
        var afterDrop=host.Transactions.PublishedCatalog().Single(item=>item.Name=="owned");
        Assert.NotEqual(beforeDrop.Hash,afterDrop.Hash);
        Assert.Contains(afterDrop.Adapter.GetViews(),view=>view is {Schema:"dbo",Name:"AllIds"});
        Assert.DoesNotContain(afterDrop.Adapter.GetViews(),view=>view is {Schema:"dbo",Name:"Filtered"});
        var stale=Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>
            host.Transactions.ApplyAuthorSource("owned",afterDrop.Epoch,beforeDrop.Schema.AuthorSource!,default));
        Assert.Contains("dbo.Filtered",stale.Message);
        using(var retained=new SqlCommand("SELECT Id FROM dbo.AllIds ORDER BY Id",owning)){Assert.Equal(88,await retained.ExecuteScalarAsync());}

        async Task AssertViewMatchesDefinition(string name,string[] columns,(int Id,int? MatchedId)[] expected){
            using var metadata=new SqlCommand("SELECT VIEW_DEFINITION FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME=@name",owning);
            metadata.Parameters.AddWithValue("@name",name);
            var body=Assert.IsType<string>(await metadata.ExecuteScalarAsync());
            foreach(var sql in new[]{body,"SELECT * FROM dbo.["+name+"]"}){
                using var command=new SqlCommand(sql,owning);
                using var rows=await command.ExecuteReaderAsync();
                Assert.Equal(columns,Enumerable.Range(0,rows.FieldCount).Select(rows.GetName));
                var values=new List<(int Id,int? MatchedId)>();
                while(await rows.ReadAsync()){
                    values.Add((rows.GetInt32(0),rows.FieldCount==2?rows.GetInt32(1):null));
                }
                Assert.Equal(expected,values.OrderBy(static row=>row.Id));
            }
        }

        Guid? Resource(string name)=>name switch{"secured"=>securedId,"clean"=>cleanId,_=>null};
        Guid? PublishedResource(IDatabaseAdapter adapter)=>adapter is InProcessDatabaseAdapter{SourceCatalog:{} source,GatewayProfile:{} profile}
            &&profile.WalId==host.Transactions.WalId?Resource(source.Name):null;
        Guid? TableResource(IDatabaseAdapter adapter,int id){
            if(id!=1000||PublishedResource(adapter) is not{} database){return null;}
            return database==securedId?securedTable:cleanTable;
        }
        SqlConnection Connect(string subject,string database){
            var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog=database,
                Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=30};
            settings["Server Certificate"]=pin;
            return new(settings.ConnectionString){AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject,scope:"seamless.database")};
        }
        static async Task<(string Before,string After)> ReadScript(SqlConnection connection){
            using var command=new SqlCommand("EXEC sys.sp_seamless_script_schema",connection);
            using var rows=await command.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            Assert.Equal("before_data",rows.GetString(0));
            var before=rows.GetString(1);
            Assert.True(await rows.ReadAsync());
            Assert.Equal("after_data",rows.GetString(0));
            var after=rows.GetString(1);
            Assert.False(await rows.ReadAsync());
            return(before,after);
        }
    });

    [Fact]
    public Task NativeViewSeparatesReadSourceFromReadPermissions()=>ManagementTransport.WithServerCertificate(async certificate=>{
        const string databaseName="view_access";
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"view-access-"+Guid.NewGuid().ToString("N"));
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var text=new DatabaseType(DatabaseTypeKind.String,true,MaximumLength:32,SqlTypeName:"nvarchar");
        var table=new TableCatalog("Items",[new(0,"Id",integer,false),new(1,"Label",text,false)],new("PK_Items",[new("Id",false)]));
        var definition=new DatabaseCatalog(databaseName,[new("dbo",[table])],"Japanese_CI_AS");
        var options=Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=192L<<20};
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"db"),CreateCompiler(root),options,[definition]);
        var engine=new SqlExecutionEngine(host.Databases);
        using(var session=new SessionContext(1,databaseName)){
            Assert.Equal(1,engine.Execute("INSERT INTO dbo.Items(Id) VALUES (42)",session).RowsAffected);
        }
        var published=host.Transactions.PublishedCatalog().Single(item=>item.Name==databaseName);
        var database=published.DatabaseType;
        host.Transactions.ApplyAuthorSource(databaseName,published.Epoch,$$"""
            using Seamless.Linq;
            namespace {{database.Namespace}}.Views.dbo{
                public readonly record struct VisibleIds(int Id,string? Label);
            }
            namespace {{database.Namespace}}.Queries{
                public static class ReaderViews{
                    extension(global::{{database.FullName}}.Readers.dbo.IReader q){
                        public Seamless.Collections.ISet<Views.dbo.VisibleIds> VisibleIds=>q.Items.Select(row=>new Views.dbo.VisibleIds(row.Id,row.Label));
                    }
                }
            }
            """,default);
        var serverId=Guid.NewGuid();var databaseId=Guid.NewGuid();var schemaId=Guid.NewGuid();var viewId=Guid.NewGuid();var tableId=Guid.NewGuid();
        var viewReader=new SecurityRole(Guid.NewGuid(),"view-reader",[
            new(databaseId,SecurityPermission.Discover),new(viewId,SecurityPermission.Read),new(tableId,SecurityPermission.None,SecurityPermission.Discover)
        ]);
        var sourceReader=new SecurityRole(Guid.NewGuid(),"source-reader",[new(databaseId,SecurityPermission.Discover),new(viewId,SecurityPermission.ReadSource)]);
        var tableReader=new SecurityRole(Guid.NewGuid(),"table-reader",[new(databaseId,SecurityPermission.Discover),new(tableId,SecurityPermission.Read)]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var roles=new[]{viewReader,sourceReader,tableReader};
        using var policy=new AuthorizationManager(new(1,[
            new(serverId,null,SecurityResourceKind.Server,"host"),new(databaseId,serverId,SecurityResourceKind.Database,databaseName),
            new(schemaId,databaseId,SecurityResourceKind.Schema,"dbo"),new(viewId,schemaId,SecurityResourceKind.View,"VisibleIds"),
            new(tableId,schemaId,SecurityResourceKind.Table,"Items")
        ],roles,roles.Select(role=>new RoleBinding(new(issuer.Id,role.Name),SecurityPrincipalKind.User,role.Id))));
        var adapter=host.Databases.Resolve(databaseName).Adapter;
        var items=Assert.Single(adapter.GetTables(),item=>item.TableName=="Items");
        var authorization=new HttpGatewayAuthorization(verifier,(identity,cancellation)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
        },name=>name==databaseName?databaseId:null,(target,id)=>ReferenceEquals(target,adapter)&&id==items.StableObjectId?tableId:null,
            (target,kind,schema,name)=>ReferenceEquals(target,adapter)&&kind==SecurityResourceKind.View&&schema=="dbo"&&name=="VisibleIds"?new(viewId,[]):null){
            PublishedDatabaseResource=target=>ReferenceEquals(target,adapter)?databaseId:null
        };
        using var server=TdsServer.CreateAuthenticated(0,engine,certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        server.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        const string metadata="SELECT VIEW_DEFINITION FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME='VisibleIds'";
        const string selectView="SELECT Id FROM dbo.VisibleIds";
        const string selectTable="SELECT Id FROM dbo.Items";
        await using var view=Connect(viewReader);
        await using var source=Connect(sourceReader);
        await using var rows=Connect(tableReader);
        foreach(var connection in new[]{view,source,rows}){await connection.OpenAsync();}
        Assert.Equal(42,await Scalar(view,selectView));
        Assert.Equal(DBNull.Value,await Scalar(view,metadata));
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Scalar(view,selectTable))).Number);
        var generated=Assert.IsType<string>(await Scalar(source,metadata));
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Scalar(source,selectView))).Number);
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Scalar(source,generated))).Number);
        Assert.Equal(42,await Scalar(rows,selectTable));
        Assert.Equal(42,await Scalar(rows,generated));
        Assert.Equal((42,(string?)null),await Projected(view,"SELECT Id, Label FROM dbo.VisibleIds"));
        Assert.Equal((42,(string?)null),await Projected(rows,generated));
        using(var writer=new SessionContext(2,databaseName)){
            Assert.Equal(1,engine.Execute("UPDATE dbo.Items SET Label=N' Mixed ' WHERE Id=42",writer).RowsAffected);
        }
        Assert.Equal((42," Mixed "),await Projected(view,"SELECT Id, Label FROM dbo.VisibleIds"));
        Assert.Equal((42," Mixed "),await Projected(rows,generated));
        const string usage="SELECT TABLE_NAME FROM INFORMATION_SCHEMA.VIEW_TABLE_USAGE WHERE VIEW_NAME='VisibleIds'";
        Assert.Null(await Scalar(view,usage));
        Assert.Equal("Items",await Scalar(source,usage));
        const string columnUsage="SELECT COLUMN_NAME FROM DEFINITION_SCHEMA.VIEW_COLUMN_USAGE WHERE VIEW_NAME='VisibleIds'";
        Assert.Null(await Scalar(view,columnUsage));
        Assert.Equal("Id",await Scalar(source,columnUsage+" AND COLUMN_NAME='Id'"));
        Assert.Equal("Label",await Scalar(source,columnUsage+" AND COLUMN_NAME='Label'"));
        Assert.Null(ManagerView(viewReader).ViewSource);
        var viewSource=Assert.IsType<CatalogViewSource>(ManagerView(sourceReader).ViewSource);
        Assert.Contains("q.Items.Select",viewSource.OriginalCSharp);
        Assert.NotNull(viewSource.OptimizedCSharp);

        static async Task<(int Id,string? Label)> Projected(SqlConnection connection,string sql){
            using var command=new SqlCommand(sql,connection);
            await using var reader=await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var row=(reader.GetInt32(0),reader.IsDBNull(1)?null:reader.GetString(1));
            Assert.False(await reader.ReadAsync());
            return row;
        }

        CatalogObjectDetails ManagerView(SecurityRole role){
            var now=DateTimeOffset.UtcNow;
            using var session=policy.CreateSession(new AuthenticatedIdentity(new(issuer.Id,role.Name),role.Name,[],now.AddMinutes(5),now));
            using var operation=session.BeginOperation();
            var catalog=new GatewayManagementCatalog(host.Transactions,authorization);
            object Read(string action,object query)=>catalog.Read(new(Guid.NewGuid(),action,null,"",ManagementJson.Element(query)),operation);
            var databases=Assert.IsType<CatalogPage<CatalogDatabase>>(Read("catalogDatabases",new{}));
            var db=Assert.Single(databases.Items,item=>item.Name==databaseName);
            var views=Assert.IsType<CatalogPage<CatalogObject>>(Read("catalogObjects",new CatalogRequest(db.Id,databases.VersionToken,Kind:"View")));
            var descriptor=Assert.Single(views.Items);
            return Assert.IsType<CatalogObjectDetails>(Read("catalogPublishedDetails",new CatalogRequest(db.Id,databases.VersionToken,ObjectId:descriptor.Id)));
        }
        SqlConnection Connect(SecurityRole role){
            var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+server.Port,InitialCatalog=databaseName,Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false};
            settings["Server Certificate"]=pin;
            return new(settings.ConnectionString){AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,role.Name,scope:"seamless.database")};
        }
        static async Task<object?> Scalar(SqlConnection connection,string sql){
            using var command=new SqlCommand(sql,connection);
            return await command.ExecuteScalarAsync();
        }
    });

    private static async Task VerifyScriptInSqlServer(string path,string destination){
        var settings=new SqlConnectionStringBuilder(destination){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var name="Seamless_PublishedViews_"+Guid.NewGuid().ToString("N");
        var prefix=Path.Combine(directory,name).Replace("'","''",StringComparison.Ordinal);
        try{
            using var create=new SqlCommand($"CREATE DATABASE [{name}] ON (NAME=N'{name}', FILENAME=N'{prefix}.mdf') LOG ON (NAME=N'{name}_log', FILENAME=N'{prefix}_log.ldf')",master);
            await create.ExecuteNonQueryAsync();
            await global::Seamless.Tests.SqlServerTestStorage.VerifyFilesAsync(master,name,directory);
            settings.InitialCatalog=name;
            await using var target=new SqlConnection(settings.ConnectionString);
            await target.OpenAsync();
            foreach(var batch in (await File.ReadAllTextAsync(path)).Split("\nGO\n",StringSplitOptions.RemoveEmptyEntries)){
                using var command=new SqlCommand(batch,target);
                await command.ExecuteNonQueryAsync();
            }
            using var check=new SqlCommand("SELECT Id FROM dbo.Filtered ORDER BY Id; SELECT Id FROM dbo.AllIds ORDER BY Id;",target);
            using var rows=await check.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());Assert.Equal(12,rows.GetInt32(0));Assert.False(await rows.ReadAsync());
            Assert.True(await rows.NextResultAsync());Assert.True(await rows.ReadAsync());Assert.Equal(8,rows.GetInt32(0));
            Assert.True(await rows.ReadAsync());Assert.Equal(12,rows.GetInt32(0));Assert.False(await rows.ReadAsync());
            await rows.DisposeAsync();
            using var defaultValue=new SqlCommand("INSERT INTO dbo.Items OUTPUT inserted.Id DEFAULT VALUES;",target);
            Assert.Equal(1,await defaultValue.ExecuteScalarAsync());
            using var invalid=new SqlCommand("INSERT INTO dbo.Items(Id) VALUES (0);",target);
            Assert.Equal(547,(await Assert.ThrowsAsync<SqlException>(()=>invalid.ExecuteNonQueryAsync())).Number);
        }finally{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,name,directory);}
    }

    [Fact]
    public Task DatabaseUsersAreTransactionalAndStayWithinTheirDatabase()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"database-users-"+Guid.NewGuid().ToString("N"));
        var data=Path.Combine(root,"data");
        var options=Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=96L<<20};
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var server=Guid.NewGuid();
        var owner=new SecuritySubjectId(issuer.Id,"owner");
        var analyst=new SecuritySubjectId(issuer.Id,"reader-sub");
        var other=new SecuritySubjectId(issuer.Id,"other-sub");
        var creator=new SecurityRole(Guid.NewGuid(),"creator",[new(server,SecurityPermission.CreateDatabase)]);
        using var policy=new AuthorizationManager(new(1,[new(server,null,SecurityResourceKind.Server,"host")],[creator],[
            new(owner,SecurityPrincipalKind.User,creator.Id)]));
        var pin=Path.Combine(root,"gateway.cer");
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var compiler=CreateCompiler(root);
        using(var host=await GatewayDatabaseHost.OpenAsync(data,compiler,options,[]))
        using(var tds=Start(host)){
            await using var writer=await Connect(tds,owner);
            await Execute(writer,"CREATE DATABASE Transfer");
            await Execute(writer,"CREATE DATABASE OtherDb");
            await Execute(writer,"USE Transfer");
            Assert.Equal("dbo",await Execute(writer,"SELECT USER_NAME()"));
            await Execute(writer,"BEGIN TRANSACTION");
            await Execute(writer,"CREATE USER DraftName FOR LOGIN Website");
            await Execute(writer,"CREATE ROLE DiscardedRole");
            await ExpectUnavailable(tds,"Transfer");
            await Execute(writer,"ROLLBACK");
            await ExpectUnavailable(tds,"Transfer");
            Assert.Equal(DBNull.Value,await Execute(writer,"SELECT IS_ROLEMEMBER(N'DiscardedRole')"));
            Assert.Equal(15007,(await Assert.ThrowsAsync<SqlException>(()=>Execute(writer,"CREATE USER Missing FOR LOGIN MissingLogin"))).Number);
            await Execute(writer,"BEGIN TRANSACTION");
            await Execute(writer,"CREATE USER Analyst FOR LOGIN Website");
            await Execute(writer,"CREATE ROLE SalesManagers");
            await Execute(writer,"CREATE ROLE ReportReaders");
            Assert.Equal(15063,(await Assert.ThrowsAsync<SqlException>(()=>Execute(writer,"CREATE USER AnotherName FOR LOGIN Website"))).Number);
            Assert.Equal(15023,(await Assert.ThrowsAsync<SqlException>(()=>Execute(writer,"CREATE USER [analyst ] FOR LOGIN OtherLogin"))).Number);
            Assert.Equal(15023,(await Assert.ThrowsAsync<SqlException>(()=>Execute(writer,"CREATE ROLE [analyst ]"))).Number);
            Assert.Equal(40515,(await Assert.ThrowsAsync<SqlException>(()=>Execute(writer,"ALTER ROLE SalesManagers ADD MEMBER ReportReaders"))).Number);
            await Execute(writer,"ALTER ROLE SalesManagers ADD MEMBER [analyst]");
            await Execute(writer,"COMMIT");
            await using var reader=await Connect(tds,analyst,"Transfer");
            Assert.Equal("Analyst",await Execute(reader,"SELECT USER_NAME()"));
            Assert.Equal(1,await Execute(reader,"SELECT IS_ROLEMEMBER(N'SalesManagers')"));
            Assert.Equal(0,await Execute(reader,"SELECT IS_MEMBER(N'ReportReaders')"));
            Assert.Equal(0,await Execute(writer,"SELECT IS_ROLEMEMBER(N'SalesManagers')"));
            await ExpectUnavailable(tds,"OtherDb");
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Execute(reader,"CREATE USER Intruder FOR LOGIN OtherLogin"))).Number);
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Execute(reader,"CREATE ROLE Intruder"))).Number);
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Execute(reader,"CREATE TABLE dbo.Unauthorized(Id int PRIMARY KEY)"))).Number);
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Execute(reader,"EXEC sys.sp_seamless_script_schema"))).Number);
            await Execute(writer,"BEGIN TRANSACTION");
            await Execute(writer,"ALTER ROLE SalesManagers DROP MEMBER Analyst");
            Assert.Equal(1,await Execute(reader,"SELECT IS_MEMBER(N'SalesManagers')"));
            await Execute(writer,"ROLLBACK");
            await Execute(writer,"CREATE TABLE dbo.PendingData(Id int PRIMARY KEY)");
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Execute(reader,"SELECT * FROM dbo.PendingData"))).Number);
            Assert.Equal("Analyst",await Execute(reader,"SELECT USER_NAME()"));
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(data,compiler,options,[]))
        using(var tds=Start(host)){
            await using var reader=await Connect(tds,analyst,"Transfer");
            Assert.Equal("Analyst",await Execute(reader,"SELECT USER_NAME()"));
            Assert.Equal(1,await Execute(reader,"SELECT IS_ROLEMEMBER(N'SalesManagers')"));
            await using var writer=await Connect(tds,owner,"Transfer");
            await Execute(writer,"ALTER ROLE SalesManagers DROP MEMBER Analyst");
            Assert.Equal(0,await Execute(reader,"SELECT IS_ROLEMEMBER(N'SalesManagers')"));
            await ExpectUnavailable(tds,"OtherDb");
        }

        TdsServer Start(GatewayDatabaseHost host){
            var authorization=new HttpGatewayAuthorization(verifier,policy,_=>null){
                OwnerRegistry=host.Databases,SqlLogins=new Dictionary<SecuritySubjectId,string>{{analyst,"Website"},{other,"OtherLogin"}}
            };
            var tds=TdsServer.CreateAuthenticated(0,new(host.Databases),certificate,authorization,
                (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
            tds.Start();return tds;
        }
        async Task<SqlConnection> Connect(TdsServer tds,SecuritySubjectId subject,string? database=null){
            var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=30};
            if(database is not null){settings.InitialCatalog=database;}
            settings["Server Certificate"]=pin;
            var connection=new SqlConnection(settings.ConnectionString){
                AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")
            };
            try{await connection.OpenAsync();return connection;}catch{await connection.DisposeAsync();throw;}
        }
        async Task ExpectUnavailable(TdsServer tds,string database){
            var failure=await Assert.ThrowsAsync<SqlException>(async()=>{await using var denied=await Connect(tds,analyst,database);});
            Assert.Contains(failure.Number,new[]{18456,229,4060});
        }
        static async Task<object?> Execute(SqlConnection connection,string sql){
            using var command=new SqlCommand(sql,connection);
            return await command.ExecuteScalarAsync();
        }
    });

    [Fact]
    public Task CreatorCanUseTheFirstDatabaseAndAnotherCreatorCannotSeeIt()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"first-database-"+Guid.NewGuid().ToString("N"));
        var options=Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=96L<<20};
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),CreateCompiler(root),options,[]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var server=Guid.NewGuid();
        var owner=new SecuritySubjectId(issuer.Id,"owner");
        var other=new SecuritySubjectId(issuer.Id,"other");
        var creator=new SecurityRole(Guid.NewGuid(),"creator",[new(server,SecurityPermission.CreateDatabase)]);
        using var policy=new AuthorizationManager(new(1,[new(server,null,SecurityResourceKind.Server,"host")],[creator],[
            new(owner,SecurityPrincipalKind.User,creator.Id),new(other,SecurityPrincipalKind.User,creator.Id)]));
        var authorization=new HttpGatewayAuthorization(verifier,policy,_=>null){OwnerRegistry=host.Databases};
        using var tds=TdsServer.CreateAuthenticated(0,new(host.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,
            Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=120};
        settings["Server Certificate"]=pin;
        using var client=Connect(owner);
        using var outsider=Connect(other);
        await client.OpenAsync();
        await outsider.OpenAsync();
        Assert.Equal("master",client.Database);
        await Execute(client,"CREATE DATABASE [transfer]");
        await Execute(client,"USE [transfer]");
        Assert.Equal("transfer",client.Database);
        await Execute(client,"CREATE TABLE dbo.Items(Id int PRIMARY KEY)");
        await Execute(client,"INSERT INTO dbo.Items VALUES(42)");
        Assert.Equal(42,await Execute(client,"SELECT Id FROM dbo.Items"));
        await Execute(client,"CREATE PROCEDURE dbo.ListItems AS SELECT Id FROM dbo.Items");
        Assert.Equal(42,await Execute(client,"EXEC dbo.ListItems"));
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Execute(outsider,"USE [transfer]"))).Number);
        Assert.Equal("master",outsider.Database);
        Assert.Equal(0,await Execute(outsider,"SELECT COUNT(*) FROM sys.databases WHERE name=N'transfer'"));
        Assert.Equal(DBNull.Value,await Execute(client,"SELECT SESSION_CONTEXT(N'SalesTerritory')"));
        await Execute(client,"BEGIN TRANSACTION");
        await Execute(client,"EXEC sys.sp_set_session_context @key=N'SalesTerritory',@value=N'North'");
        await Execute(client,"ROLLBACK");
        Assert.Equal("North",await Execute(client,"SELECT SESSION_CONTEXT(N'SalesTerritory')"));
        Assert.Equal(DBNull.Value,await Execute(client,"SELECT SESSION_CONTEXT(N'salesterritory')"));
        Assert.Equal(DBNull.Value,await Execute(outsider,"SELECT SESSION_CONTEXT(N'SalesTerritory')"));
        await Execute(client,"EXEC sys.sp_set_session_context @key=N'SalesTerritory',@value=N'Central',@read_only=1");
        Assert.Equal(15664,(await Assert.ThrowsAsync<SqlException>(()=>Execute(client,
            "EXEC sys.sp_set_session_context @key=N'SalesTerritory',@value=NULL"))).Number);
        using(var rpc=new SqlCommand("sys.sp_set_session_context",client){CommandType=CommandType.StoredProcedure}){
            rpc.Parameters.Add("@key",SqlDbType.NVarChar,128).Value="RowLimit";
            rpc.Parameters.Add("@value",SqlDbType.Int).Value=7;
            await rpc.ExecuteNonQueryAsync();
        }
        using(var read=new SqlCommand("SELECT SESSION_CONTEXT(@key) AS ContextValue",client)){
            read.Parameters.Add("@key",SqlDbType.NVarChar,128).Value="RowLimit";
            Assert.Equal(7,await read.ExecuteScalarAsync());
        }
        await Execute(client,"EXEC sys.sp_set_session_context N'RowLimit',NULL");
        Assert.Equal(DBNull.Value,await Execute(client,"SELECT SESSION_CONTEXT(N'RowLimit')"));
        var longest=new string('x',128);
        await Execute(client,$"EXEC sys.sp_set_session_context N'{longest}',128");
        Assert.Equal(128,await Execute(client,$"SELECT SESSION_CONTEXT(N'{longest}')"));
        Assert.Equal(15666,(await Assert.ThrowsAsync<SqlException>(()=>Execute(client,
            $"EXEC sys.sp_set_session_context N'{longest}z',129"))).Number);
        Assert.Equal(15666,(await Assert.ThrowsAsync<SqlException>(()=>Execute(client,
            "EXEC sys.sp_set_session_context N'',1"))).Number);
        Assert.Equal(225,(await Assert.ThrowsAsync<SqlException>(()=>Execute(client,
            "EXEC sys.sp_set_session_context NULL,1"))).Number);
        Assert.Equal(15600,(await Assert.ThrowsAsync<SqlException>(()=>Execute(client,
            "EXEC sys.sp_set_session_context N'InvalidFlag',1,NULL"))).Number);
        await Execute(client,"EXEC sys.sp_set_session_context N'NullLocked',NULL,1");
        Assert.Equal(DBNull.Value,await Execute(client,"SELECT SESSION_CONTEXT(N'NullLocked')"));
        Assert.Equal(15664,(await Assert.ThrowsAsync<SqlException>(()=>Execute(client,
            "EXEC sys.sp_set_session_context N'NullLocked',1"))).Number);
        var pooledSettings=new SqlConnectionStringBuilder(client.ConnectionString){InitialCatalog="transfer",Pooling=true};
        await using var pooled=new SqlConnection(pooledSettings.ConnectionString){
            AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,owner.Value,scope:"seamless.database")
        };
        try{
            await pooled.OpenAsync();
            var physical=pooled.ClientConnectionId;
            await Execute(pooled,"EXEC sys.sp_set_session_context N'ResetMarker',N'First',1");
            await pooled.CloseAsync();
            await pooled.OpenAsync();
            Assert.Equal(physical,pooled.ClientConnectionId);
            Assert.Equal(DBNull.Value,await Execute(pooled,"SELECT SESSION_CONTEXT(N'ResetMarker')"));
            await Execute(pooled,"EXEC sys.sp_set_session_context N'ResetMarker',N'Second'");
        }finally{SqlConnection.ClearPool(pooled);}

        SqlConnection Connect(SecuritySubjectId subject)=>new(settings.ConnectionString){
            AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")
        };
        static async Task<object?> Execute(SqlConnection connection,string sql){
            using var command=new SqlCommand(sql,connection);
            return await command.ExecuteScalarAsync();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredDynamicSqlUsesTheCallersTransactionAndPermissions(bool versioned)=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"dynamic-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(Path.Combine(root,"management"),"admin","TestPassword-123");
        var options=versioned?Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128L<<20}
            :new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),CreateCompiler(root),options,[
            new("sales",[new SchemaCatalog("dbo",[])]){SqlOrigin=new("legacy sales",Seamless.Database.Query.SqlDialect.SqlServer)},
            new("history_other",[new SchemaCatalog("dbo",[])])]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var owner=new SecuritySubjectId(issuer.Id,"owner");
        var reader=new SecuritySubjectId(issuer.Id,"reader");
        var executor=new SecuritySubjectId(issuer.Id,"executor");
        var database=Guid.NewGuid();var otherDatabase=Guid.NewGuid();var schema=Guid.NewGuid();var ownerRole=Guid.NewGuid();var readerRole=Guid.NewGuid();var executorRole=Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        using var policy=StoredAuthorization.Initialize(store,new(1,[
            new(store.InstanceId,null,SecurityResourceKind.Server,"server"),new(database,store.InstanceId,SecurityResourceKind.Database,"sales"),
            new(otherDatabase,store.InstanceId,SecurityResourceKind.Database,"history_other"),
            new(schema,database,SecurityResourceKind.Schema,"dbo")],[
            new(ownerRole,"owner",[new(store.InstanceId,SecurityPermission.All)]),
            new(readerRole,"reader",[new(database,SecurityPermission.Discover),new(otherDatabase,SecurityPermission.Discover),new(schema,SecurityPermission.Read|SecurityPermission.Execute)]),
            new(executorRole,"executor",[new(database,SecurityPermission.Discover),new(schema,SecurityPermission.Execute)])],[
            new(owner,SecurityPrincipalKind.User,ownerRole),new(reader,SecurityPrincipalKind.User,readerRole),new(executor,SecurityPrincipalKind.User,executorRole)]),
            new(owner,"owner",[],now.AddMinutes(5),now),issuer.Settings);
        var authorization=new HttpGatewayAuthorization(verifier,(identity,cancel)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancel));
        },Resource,(_,_)=>null){PublishedDatabaseResource=adapter=>
            adapter is InProcessDatabaseAdapter{GatewayProfile:{} profile}&&profile.WalId==host.Transactions.WalId
                ?profile.DatabaseId switch{1=>database,2=>otherDatabase,_=>null}:null};
        var engine=new SqlExecutionEngine(host.Databases);
        using var tds=TdsServer.CreateAuthenticated(0,engine,certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog="sales",
            Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=60};
        settings["Server Certificate"]=pin;
        using var writer=Connect(owner);
        using var readOnly=Connect(reader);
        using var executeOnly=Connect(executor);
        await writer.OpenAsync();
        await readOnly.OpenAsync();
        await executeOnly.OpenAsync();
        foreach(var metadataSchema in new[]{"INFORMATION_SCHEMA","DEFINITION_SCHEMA"}){
            using var roles=new SqlCommand($"SELECT ROLE_NAME FROM {metadataSchema}.ENABLED_ROLES",readOnly);
            using var rows=await roles.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            Assert.Equal("reader",rows.GetString(0));
            Assert.False(await rows.ReadAsync());
        }
        await Execute(writer,"CREATE TABLE dbo.Orders(Id int PRIMARY KEY)");
        await Execute(writer,"CREATE PROCEDURE dbo.RuntimeSql @sql nvarchar(200) AS EXEC(@sql)");
        Assert.Equal(0,await Execute(readOnly,"EXEC dbo.RuntimeSql N'SELECT COUNT(*) FROM dbo.Orders'"));
        const string insert="EXEC dbo.RuntimeSql N'INSERT dbo.Orders(Id) VALUES(77)'";
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Execute(readOnly,insert))).Number);
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Execute(writer,"EXEC dbo.RuntimeSql N'SELECT Id FROM another.dbo.Orders'"))).Number);
        Assert.Equal(0,await Execute(readOnly,"EXEC dbo.RuntimeSql N'SELECT COUNT(*) FROM [legacy sales].dbo.Orders'"));
        await Execute(writer,"BEGIN TRANSACTION");
        try{
            await Execute(writer,"EXEC dbo.RuntimeSql N'INSERT [legacy sales].dbo.Orders(Id) VALUES(77)'");
            Assert.Equal(1,await Execute(writer,"EXEC dbo.RuntimeSql N'SELECT COUNT(*) FROM dbo.Orders WHERE Id=77'"));
        }finally{await Execute(writer,"ROLLBACK");}
        Assert.Equal(0,await Execute(writer,"SELECT COUNT(*) FROM dbo.Orders WHERE Id=77"));
        using(var batch=new SqlCommand("EXEC dbo.RuntimeSql N'SELECT COUNT(*) AS BeforeInsert FROM dbo.Orders; INSERT dbo.Orders VALUES(81); SELECT Id AS AfterInsert FROM dbo.Orders'",writer))
        using(var results=await batch.ExecuteReaderAsync()){
            Assert.Equal("BeforeInsert",results.GetName(0));
            Assert.True(await results.ReadAsync());
            Assert.Equal(0,results.GetInt32(0));
            Assert.True(await results.NextResultAsync());
            Assert.Equal("AfterInsert",results.GetName(0));
            Assert.True(await results.ReadAsync());
            Assert.Equal(81,results.GetInt32(0));
            Assert.False(await results.NextResultAsync());
        }
        const string cachedSelect="EXEC dbo.RuntimeSql N'SELECT Id + 1 AS NextId FROM dbo.Orders WHERE Id=81'";
        var compilationCount=engine.AuthorizedExecCompilations;
        Assert.Equal(82,await Execute(writer,cachedSelect));
        Assert.Equal(++compilationCount,engine.AuthorizedExecCompilations);
        Assert.Equal(82,await Execute(readOnly,cachedSelect));
        Assert.Equal(compilationCount,engine.AuthorizedExecCompilations);
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Execute(executeOnly,cachedSelect))).Number);
        Assert.Equal(compilationCount,engine.AuthorizedExecCompilations);
        await Execute(writer,"BEGIN TRANSACTION");
        try{
            await Execute(writer,"INSERT dbo.Orders VALUES(82)");
            const string failedBatch="EXEC dbo.RuntimeSql N'INSERT dbo.Orders VALUES(83); INSERT dbo.Orders VALUES(81)'";
            Assert.Equal(2627,(await Assert.ThrowsAsync<SqlException>(()=>Execute(writer,failedBatch))).Number);
            Assert.Equal(0,await Execute(writer,"SELECT COUNT(*) FROM dbo.Orders WHERE Id=83"));
            Assert.Equal(1,await Execute(writer,"SELECT COUNT(*) FROM dbo.Orders WHERE Id=82"));
        }finally{await Execute(writer,"ROLLBACK");}
        await Execute(writer,"BEGIN TRANSACTION");
        try{
            const string dynamicBatch="EXEC(N'SELECT COUNT(*) AS BeforeInsert FROM dbo.Orders; INSERT dbo.Orders VALUES(90); SELECT Id AS AfterInsert FROM dbo.Orders WHERE Id=90')";
            using(var command=new SqlCommand(dynamicBatch,writer))
            using(var results=await command.ExecuteReaderAsync()){
                Assert.Equal("BeforeInsert",results.GetName(0));
                Assert.True(await results.ReadAsync());
                Assert.Equal(1,results.GetInt32(0));
                Assert.True(await results.NextResultAsync());
                Assert.Equal("AfterInsert",results.GetName(0));
                Assert.True(await results.ReadAsync());
                Assert.Equal(90,results.GetInt32(0));
                Assert.False(await results.NextResultAsync());
            }
            using var rpc=new SqlCommand("EXEC(N'SELECT 31; SELECT 32')",writer);
            rpc.Parameters.Add("@unused",SqlDbType.Int).Value=0;
            using var rpcResults=await rpc.ExecuteReaderAsync();
            Assert.True(await rpcResults.ReadAsync());
            Assert.Equal(31,rpcResults.GetInt32(0));
            Assert.True(await rpcResults.NextResultAsync());
            Assert.True(await rpcResults.ReadAsync());
            Assert.Equal(32,rpcResults.GetInt32(0));
        }finally{await Execute(writer,"ROLLBACK");}
        Assert.Equal(0,await Execute(writer,"SELECT COUNT(*) FROM dbo.Orders WHERE Id=90"));
        const string deniedBatch="EXEC(N'SELECT 1; INSERT dbo.Orders VALUES(91)')";
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Execute(readOnly,deniedBatch))).Number);
        Assert.Equal(0,await Execute(writer,"SELECT COUNT(*) FROM dbo.Orders WHERE Id=91"));
        await Execute(writer,"SET IMPLICIT_TRANSACTIONS ON");
        try{
            using var implicitBatch=new SqlCommand("EXEC(N'SELECT @@TRANCOUNT AS BeforeInsert; INSERT dbo.Orders VALUES(92); SELECT @@TRANCOUNT AS AfterInsert')",writer);
            using var results=await implicitBatch.ExecuteReaderAsync();
            Assert.True(await results.ReadAsync());
            Assert.Equal(0,results.GetInt32(0));
            Assert.True(await results.NextResultAsync());
            Assert.True(await results.ReadAsync());
            Assert.Equal(1,results.GetInt32(0));
            Assert.False(await results.NextResultAsync());
        }finally{
            await Execute(writer,"SET IMPLICIT_TRANSACTIONS OFF");
            await Execute(writer,"IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION");
        }
        Assert.Equal(0,await Execute(writer,"SELECT COUNT(*) FROM dbo.Orders WHERE Id=92"));
        await Execute(writer,"CREATE TABLE #OrderIds(Id int NOT NULL)");
        await Execute(writer,"INSERT INTO #OrderIds(Id) VALUES(1001),(1003)");
        Assert.Equal(2,await Execute(writer,"SELECT COUNT(*) FROM #OrderIds"));
        foreach(var sql in new[]{"EXEC(N'SELECT Id FROM #OrderIds ORDER BY Id')","EXEC dbo.RuntimeSql N'SELECT Id FROM #OrderIds ORDER BY Id'"}){
            using var command=new SqlCommand(sql,writer);
            using var results=await command.ExecuteReaderAsync();
            Assert.True(await results.ReadAsync());
            Assert.Equal(1001,results.GetInt32(0));
            Assert.True(await results.ReadAsync());
            Assert.Equal(1003,results.GetInt32(0));
            Assert.False(await results.ReadAsync());
        }
        Assert.Equal(208,(await Assert.ThrowsAsync<SqlException>(()=>Execute(readOnly,"SELECT Id FROM #OrderIds"))).Number);
        await Execute(readOnly,"CREATE TABLE #OrderIds(Id int NOT NULL)");
        await Execute(readOnly,"INSERT #OrderIds VALUES(2001)");
        Assert.Equal(2001,await Execute(readOnly,"SELECT Id FROM #OrderIds"));
        Assert.Equal(2,await Execute(writer,"SELECT COUNT(*) FROM #OrderIds"));
        await Execute(readOnly,"DROP TABLE #OrderIds");
        await writer.CloseAsync();
        using var reconnected=Connect(owner);
        await reconnected.OpenAsync();
        Assert.Equal(208,(await Assert.ThrowsAsync<SqlException>(()=>Execute(reconnected,"EXEC(N'SELECT Id FROM #OrderIds')"))).Number);
        const string selectedSql="""
            CREATE TABLE #OrderIds(Id int NOT NULL);
            INSERT INTO #OrderIds(Id) VALUES (1001),(1003);
            EXEC(N'SELECT Id FROM #OrderIds ORDER BY Id; SELECT COUNT(*) AS OrderCount FROM #OrderIds');
            """;
        using(var selected=new SqlCommand(selectedSql,reconnected))
        using(var results=await selected.ExecuteReaderAsync()){
            Assert.Equal("Id",results.GetName(0));
            Assert.True(await results.ReadAsync());
            Assert.Equal(1001,results.GetInt32(0));
            Assert.True(await results.ReadAsync());
            Assert.Equal(1003,results.GetInt32(0));
            Assert.False(await results.ReadAsync());
            Assert.True(await results.NextResultAsync());
            Assert.Equal("OrderCount",results.GetName(0));
            Assert.True(await results.ReadAsync());
            Assert.Equal(2,results.GetInt32(0));
            Assert.False(await results.NextResultAsync());
        }
        using(var failed=new SqlCommand("SELECT 7 AS BeforeError; SELECT Id FROM #Missing; INSERT #OrderIds VALUES(9999)",reconnected))
        using(var results=await failed.ExecuteReaderAsync()){
            Assert.True(await results.ReadAsync());
            Assert.Equal(7,results.GetInt32(0));
            Assert.Equal(208,(await Assert.ThrowsAsync<SqlException>(()=>results.NextResultAsync())).Number);
        }
        Assert.Equal(2,await Execute(reconnected,"SELECT COUNT(*) FROM #OrderIds"));

        const string filteredRequest="EXEC dbo.RuntimeSql N'SELECT Id FROM #OrderIds WHERE Id=1003'";
        Assert.Equal(1003,await Execute(reconnected,filteredRequest));
        const string failingInner="SELECT 11; SELECT Id FROM #Missing";
        const string failingRequest="EXEC dbo.RuntimeSql N'"+failingInner+"'";
        Assert.Equal(208,(await Assert.ThrowsAsync<SqlException>(()=>Execute(reconnected,failingRequest))).Number);
        const string directSql="/* bound parameters */ SELECT Id, @Optional AS OptionalValue, @At AS TimeValue FROM #OrderIds WHERE Id=@Id;";
        var time=new TimeSpan(9,10,11).Add(TimeSpan.FromTicks(1234567));
        using(var command=new SqlCommand(directSql,reconnected)){
            command.Parameters.Add("@Id",System.Data.SqlDbType.Int).Value=1003;
            command.Parameters.Add("@Optional",System.Data.SqlDbType.Int).Value=DBNull.Value;
            var timeParameter=command.Parameters.Add("@At",System.Data.SqlDbType.Time);
            timeParameter.Scale=7;
            timeParameter.Value=time;
            using var result=await command.ExecuteReaderAsync();
            Assert.True(await result.ReadAsync());
            Assert.Equal(1003,result.GetInt32(0));
            Assert.True(result.IsDBNull(1));
            Assert.Equal(time,result.GetTimeSpan(2));
            Assert.False(await result.ReadAsync());
        }
        const string directFailure="SELECT Id/0 FROM #OrderIds WHERE Id=1003";
        Assert.Equal(8134,(await Assert.ThrowsAsync<SqlException>(()=>Execute(reconnected,directFailure))).Number);
        const string parseFailure="SELECT FROM";
        Assert.Equal(102,(await Assert.ThrowsAsync<SqlException>(()=>Execute(reconnected,parseFailure))).Number);
        const string catalogSql="SELECT name FROM sys.tables";
        _=await Execute(reconnected,catalogSql);
        const string connectionProbe="select db_name() as a";
        const string databaseNameQuery="SELECT DB_NAME() AS DatabaseName";
        const string distinctDatabaseNameQuery="SELECT DISTINCT DB_NAME() AS a";
        var databaseName=await Execute(reconnected,databaseNameQuery);
        Assert.Equal(databaseName,await Execute(reconnected,connectionProbe));
        Assert.Equal(databaseName,await Execute(reconnected,distinctDatabaseNameQuery));
        const string groupSql="SELECT Id % 3 AS GroupId, SUM(DISTINCT Id) AS Total FROM #OrderIds GROUP BY Id % 3 HAVING SUM(Id)>1000 ORDER BY GroupId";
        Assert.Equal(new[]{1003,1001},await ReadIntegers(groupSql,1));
        const string emptyGroupSql="SELECT SUM(Id) FROM #OrderIds WHERE Id<0";
        Assert.Equal(DBNull.Value,await Execute(reconnected,emptyGroupSql));
        const string unionSql="SELECT CAST(1003 AS int) AS Id UNION SELECT Id FROM #OrderIds";
        Assert.Equal(new[]{1001,1003},(await ReadIntegers(unionSql,0)).Order());
        const string unionAllSql="SELECT 1003 AS Id UNION ALL SELECT Id FROM #OrderIds WHERE Id=1003";
        Assert.Equal(new[]{1003,1003},await ReadIntegers(unionAllSql,0));
        await using var historyServer=Seamless.Management.Server.ManagementServer.ForAuthorization(policy,verifier,certificate,new(IPAddress.Loopback,0),
            catalog:new GatewayManagementCatalog(host.Transactions,authorization));
        historyServer.Start();
        using var ownerManager=ConnectManager(owner);
        using var readerManager=ConnectManager(reader);
        var databases=(await ownerManager.DatabasesAsync()).Items;
        var sales=Assert.Single(databases,item=>item.Name=="sales");
        Assert.True(sales.CanManageSqlHistoryReaders);
        var databaseId=sales.Id;
        var otherId=Assert.Single(databases,item=>item.Name=="history_other").Id;
        Assert.False(Assert.Single((await readerManager.DatabasesAsync()).Items,item=>item.Id==databaseId).CanManageSqlHistoryReaders);
        var history=await ownerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",new GatewaySqlProcedureHistoryRequest(databaseId));
        var direct=Assert.Single(history,item=>item.RequestSql==directSql);
        Assert.Equal("Succeeded",direct.Outcome);
        var directDetail=Assert.IsType<SqlSelectExecution>(direct.Select);
        Assert.Equal("Execute",directDetail.Phase);
        Assert.Contains("if (predicate!(row) != true) continue;",directDetail.CSharp,StringComparison.Ordinal);
        Assert.Contains(new SqlSelectArgument("@Id","int","1003","Value"),directDetail.Arguments);
        Assert.Contains(new SqlSelectArgument("@Optional","int",null,"Null"),directDetail.Arguments);
        Assert.Contains(new SqlSelectArgument("@At","time(7)","09:10:11.1234567","Value"),directDetail.Arguments);
        var failedSelect=Assert.Single(history,item=>item.RequestSql==directFailure);
        Assert.Equal("Failed",failedSelect.Outcome);
        Assert.Equal(8134,failedSelect.ErrorNumber);
        Assert.Equal("Execute",failedSelect.Select?.Phase);
        Assert.Equal("Divide by zero error encountered.",failedSelect.Select?.ErrorMessage);
        Assert.Equal(directDetail.CSharp,failedSelect.Select?.CSharp);
        var failedParse=Assert.Single(history,item=>item.RequestSql==parseFailure);
        Assert.Equal(102,failedParse.ErrorNumber);
        Assert.Equal("Parse",failedParse.Select?.Phase);
        Assert.Null(failedParse.Select?.CSharp);
        Assert.True(Assert.Single(history,item=>item.RequestSql==catalogSql).Select?.IsMetadata);
        Assert.True(Assert.Single(history,item=>item.RequestSql==connectionProbe).Select?.IsMetadata);
        Assert.False(Assert.Single(history,item=>item.RequestSql==databaseNameQuery).Select?.IsMetadata);
        Assert.False(Assert.Single(history,item=>item.RequestSql==distinctDatabaseNameQuery).Select?.IsMetadata);
        Assert.Contains("compare(key, next)",Assert.Single(history,item=>item.RequestSql==groupSql).Select?.CSharp,StringComparison.Ordinal);
        Assert.Contains("if (states is null && groupKey is null)",Assert.Single(history,item=>item.RequestSql==emptyGroupSql).Select?.CSharp,StringComparison.Ordinal);
        Assert.Contains("compare(previous, row)",Assert.Single(history,item=>item.RequestSql==unionSql).Select?.CSharp,StringComparison.Ordinal);
        Assert.Contains("if (sort is null)",Assert.Single(history,item=>item.RequestSql==unionAllSql).Select?.CSharp,StringComparison.Ordinal);
        Assert.Empty(await readerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",new GatewaySqlProcedureHistoryRequest(databaseId,direct.ExecutionId)));
        var filtered=Assert.Single(history,item=>item.RequestSql==filteredRequest);
        var filteredSource=Assert.Single(Assert.Single(filtered.Children).GeneratedStatements);
        Assert.Contains("if (predicate!(row) != true) continue;",filteredSource.CSharp,StringComparison.Ordinal);
        var failedProcedure=Assert.Single(history,item=>item.RequestSql==failingRequest);
        Assert.Equal("dbo.RuntimeSql",failedProcedure.Procedure);
        Assert.Equal("Failed",failedProcedure.Outcome);
        Assert.Equal(208,failedProcedure.ErrorNumber);
        var failedChild=Assert.Single(failedProcedure.Children);
        Assert.Equal(failingInner,failedChild.Sql);
        Assert.Equal(208,failedChild.ErrorNumber);
        Assert.Equal(2,failedChild.FailedStatement);
        Assert.Equal("Execute",failedChild.Phase);
        var generated=Assert.Single(failedChild.GeneratedStatements);
        Assert.Equal(1,generated.StatementNumber);
        Assert.Contains("SqlBoundProjection",generated.CSharp,StringComparison.Ordinal);
        Assert.DoesNotContain("#Missing",generated.CSharp,StringComparison.Ordinal);
        var details=new GatewaySqlProcedureHistoryRequest(databaseId,failedProcedure.ExecutionId);
        Assert.Equal(failedProcedure.ExecutionId,Assert.Single(await ownerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",details)).ExecutionId);
        Assert.Empty(await readerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",details));
        var readerHistory=await readerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",new GatewaySqlProcedureHistoryRequest(databaseId));
        Assert.NotEmpty(readerHistory);
        Assert.DoesNotContain(readerHistory,item=>item.ExecutionId==failedProcedure.ExecutionId);
        Assert.Contains("GatewaySqlProcedureHistoryV1",(await ownerManager.InfoAsync()).Capabilities);
        var ownerPage=await RenderHistory(ownerManager,databaseId);
        Assert.Contains("SQL 履歴の閲覧権限",ownerPage,StringComparison.Ordinal);
        Assert.Contains(directSql,ownerPage,StringComparison.Ordinal);
        Assert.Contains("sql-execution-sources",ownerPage,StringComparison.Ordinal);
        Assert.Contains("<code>NULL</code>",ownerPage,StringComparison.Ordinal);
        Assert.DoesNotContain(catalogSql,ownerPage,StringComparison.Ordinal);
        Assert.DoesNotContain(connectionProbe,ownerPage,StringComparison.Ordinal);
        Assert.Contains(databaseNameQuery,ownerPage,StringComparison.Ordinal);
        var start=ownerPage.IndexOf($"data-execution-id=\"{failedProcedure.ExecutionId}\"",StringComparison.Ordinal);
        Assert.True(start>=0);
        var end=ownerPage.IndexOf("</details>",start,StringComparison.Ordinal);
        Assert.True(end>start);
        var renderedExecution=ownerPage[start..end];
        AssertSqlEditor("実行した SQL",failingRequest);
        AssertSqlEditor("手続き内で実行した SQL",failingInner);
        void AssertSqlEditor(string label,string expected){
            var input=Assert.Single(renderedExecution.Split("<textarea").Skip(1),item=>item[..item.IndexOf('>')].Contains($" aria-label=\"{label}\"",StringComparison.Ordinal));
            var tagEnd=input.IndexOf('>');
            Assert.Contains("readonly",input[..tagEnd],StringComparison.Ordinal);
            Assert.Equal(expected,input[(tagEnd+1)..input.IndexOf("</textarea>",StringComparison.Ordinal)]);
        }
        Assert.Contains("失敗（エラー 208）",renderedExecution);
        Assert.Contains("文 2",renderedExecution);
        Assert.Contains("SqlBoundProjection",renderedExecution,StringComparison.Ordinal);
        var readerPage=await RenderHistory(readerManager,databaseId);
        Assert.DoesNotContain(failingRequest,readerPage);
        Assert.DoesNotContain("SQL 履歴の閲覧権限",readerPage,StringComparison.Ordinal);

        var grant=new GatewaySqlHistoryReaderChange(databaseId,reader,true);
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>
            readerManager.CallAsync<bool>("gatewaySetSqlHistoryReader","system",grant))).Code);
        var otherIdentity=grant with{Reader=reader with{AuthorityId=Guid.NewGuid()}};
        Assert.True(await ownerManager.CallAsync<bool>("gatewaySetSqlHistoryReader","system",otherIdentity));
        Assert.Empty(await readerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",details));
        Assert.True(await ownerManager.CallAsync<bool>("gatewaySetSqlHistoryReader","system",grant));
        Assert.False(await ownerManager.CallAsync<bool>("gatewaySetSqlHistoryReader","system",grant));
        Assert.Equal(failedProcedure.ExecutionId,Assert.Single(await readerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",details)).ExecutionId);
        Assert.Contains(await readerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",new GatewaySqlProcedureHistoryRequest(databaseId)),
            item=>item.ExecutionId==direct.ExecutionId&&item.Select!.Arguments.Any(argument=>argument.Name=="@Id"&&argument.Value=="1003"));
        using(var other=Connect(owner,"history_other")){
            await other.OpenAsync();
            Assert.Equal(90117,await Execute(other,"SELECT 90117 AS OtherSecurityProbe"));
        }
        var otherExecution=Assert.Single(await ownerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",new GatewaySqlProcedureHistoryRequest(otherId)));
        Assert.Empty(await readerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",new GatewaySqlProcedureHistoryRequest(otherId)));
        Assert.Empty(await readerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",new GatewaySqlProcedureHistoryRequest(databaseId,otherExecution.ExecutionId)));

        var versionBefore=Assert.Single((await ownerManager.DatabasesAsync()).Items,item=>item.Id==databaseId).Version;
        await Execute(reconnected,"ALTER TABLE dbo.Orders ADD HistoryPublicationProbe int NULL");
        var versionAfter=Assert.Single((await ownerManager.DatabasesAsync()).Items,item=>item.Id==databaseId).Version;
        Assert.True(versionAfter>versionBefore);
        compilationCount=engine.AuthorizedExecCompilations;
        Assert.Equal(82,await Execute(reconnected,cachedSelect));
        Assert.Equal(compilationCount+1,engine.AuthorizedExecCompilations);
        Assert.NotEmpty(await readerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",details));
        Assert.True(await ownerManager.CallAsync<bool>("gatewaySetSqlHistoryReader","system",grant with{Granted=false}));
        Assert.Empty(await readerManager.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",details));

        Guid? Resource(string name)=>name switch{"sales"=>database,"history_other"=>otherDatabase,_=>null};
        SqlConnection Connect(SecuritySubjectId subject,string target="sales")=>new(new SqlConnectionStringBuilder(settings.ConnectionString){InitialCatalog=target}.ConnectionString){
            AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")};
        ManagementClient ConnectManager(SecuritySubjectId subject)=>ManagementClient.ForAccessToken("localhost",historyServer.Port,
            issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database"),certificate);
        static async Task<object?> Execute(SqlConnection connection,string sql){
            using var command=new SqlCommand(sql,connection);
            return await command.ExecuteScalarAsync();
        }
        async Task<int[]> ReadIntegers(string sql,int ordinal){
            using var command=new SqlCommand(sql,reconnected);
            using var result=await command.ExecuteReaderAsync();
            var values=new List<int>();
            while(await result.ReadAsync()){values.Add(result.GetInt32(ordinal));}
            return values.ToArray();
        }
        static async Task<string> RenderHistory(ManagementClient client,string databaseId){
            const string origin="http://127.0.0.1:25001";
            var database=Assert.Single((await client.DatabasesAsync()).Items,item=>item.Id==databaseId);
            using var browser=new LocalBrowserSessions(Guid.NewGuid());
            browser.BindOrigin(new(origin));
            var session=browser.Redeem(new Uri(browser.CreateLaunch().Url).Fragment[1..],origin);
            var operations=new BrowserManagementOperations(browser,client,()=>Task.FromResult<string?>(session.Id));
            using var provider=new ServiceCollection().AddLogging().AddSingleton<IManagementOperations>(operations)
                .AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
            await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async()=>{
                var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{
                    {nameof(SQL実行履歴.DBID),databaseId},{nameof(SQL実行履歴.閲覧権限を管理できるか),database.CanManageSqlHistoryReaders}});
                var rendered=await renderer.RenderComponentAsync<SQL実行履歴>(parameters);
                return WebUtility.HtmlDecode(rendered.ToHtmlString());
            });
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqlHistoryReaderSurvivesGatewayRecovery(bool versioned){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"perm-"+Guid.NewGuid().ToString("N"));
        var directory=Path.Combine(root,"data");
        var compiler=CreateCompiler(root);
        var options=versioned?Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options()
            :new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        var authority=Guid.NewGuid();
        var owner=new SecuritySubjectId(authority,"writer");
        var reader=new SecuritySubjectId(authority,new string('例',1024));
        var other=new SecuritySubjectId(Guid.NewGuid(),reader.Value);
        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[new("sales",[new SchemaCatalog("dbo",[])])])){
            var publication=Assert.Single(host.Transactions.PublishedCatalog());
            Assert.True(host.Transactions.SetSqlHistoryReader(publication,other,true,CancellationToken.None));
            host.Transactions.Checkpoint();
            using(var session=new SessionContext(301,"sales")){
                _=new SqlExecutionEngine(host.Databases).Execute("CREATE TABLE dbo.HistoryProbe(Id int PRIMARY KEY)",session);
            }
            publication=Assert.Single(host.Transactions.PublishedCatalog());
            Assert.True(host.Transactions.SetSqlHistoryReader(publication,reader,true,CancellationToken.None));
            Assert.True(host.Transactions.SetSqlHistoryReader(publication,other,false,CancellationToken.None));
            Assert.Equal("HistoryProbe",Assert.Single(publication.Adapter.GetTables()).TableName);
        }
        using var recovered=await GatewayDatabaseHost.OpenAsync(directory,compiler,options);
        var published=Assert.Single(recovered.Transactions.PublishedCatalog());
        var execution=new SqlProcedureExecution(Guid.NewGuid(),"SELECT","SELECT 1",DateTimeOffset.UtcNow,"Succeeded",null,[],0);
        recovered.Transactions.RecordSqlProcedure(published.Id,owner,execution);
        Assert.Equal(execution,Assert.Single(recovered.Transactions.ReadSqlProcedures(published,reader,execution.ExecutionId,CancellationToken.None)));
        Assert.Empty(recovered.Transactions.ReadSqlProcedures(published,other,execution.ExecutionId,CancellationToken.None));
        Assert.Equal("HistoryProbe",Assert.Single(published.Adapter.GetTables()).TableName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyDatabasePreservesOnlySelectedDatabasePermissionsAndValues(bool versioned){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"copy-"+Guid.NewGuid().ToString("N"));
        var destination=Path.Combine(root,"target");
        var relocated=Path.Combine(root,"relocated");
        var compiler=CreateCompiler(root);
        var options=versioned?Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options()
            :new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        var authority=Guid.NewGuid();
        var owner=new SecuritySubjectId(authority,"owner");
        var reader=new SecuritySubjectId(authority,"reader");
        var sameNameOtherAuthority=new SecuritySubjectId(Guid.NewGuid(),reader.Value);
        var unrelatedReader=new SecuritySubjectId(authority,"unrelated");
        var previousExecution=new SqlProcedureExecution(Guid.NewGuid(),"SELECT","SELECT 9",DateTimeOffset.UtcNow,"Succeeded",null,[],0);
        byte[] sourceWatermark;
        using(var source=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"source"),compiler,options,[
            new("ledger",[new SchemaCatalog("dbo",[])]),new("sales",[new SchemaCatalog("dbo",[])])
        ])){
            using var session=new SessionContext(501,"sales");
            var sql=new SqlExecutionEngine(source.Databases);
            _=sql.Execute("CREATE TABLE dbo.Items(Id int IDENTITY(1,1) PRIMARY KEY, Quantity int NOT NULL, Version rowversion)",session);
            _=sql.Execute("INSERT dbo.Items(Quantity) VALUES (7),(11)",session);
            _=sql.Execute("DELETE dbo.Items WHERE Id=2",session);
            sourceWatermark=Assert.IsType<byte[]>(Assert.Single(sql.Execute("SELECT @@DBTS",session).Rows)[0]);
            var publications=source.Transactions.PublishedCatalog();
            var sales=publications.Single(item=>item.Name=="sales");
            Assert.True(source.Transactions.SetSqlHistoryReader(sales,reader,true,CancellationToken.None));
            Assert.True(source.Transactions.SetSqlHistoryReader(publications.Single(item=>item.Name=="ledger"),unrelatedReader,true,CancellationToken.None));
            source.Transactions.RecordSqlProcedure(sales.Id,owner,previousExecution);
            using var copy=await source.CopyDatabaseAsync("sales",destination,compiler,options);
            Assert.NotEqual(source.Transactions.WalId,copy.Transactions.WalId);
        }
        Directory.Move(destination,relocated);
        using var reopened=await GatewayDatabaseHost.OpenAsync(relocated,compiler,options);
        var selected=Assert.Single(reopened.Transactions.PublishedCatalog());
        Assert.Equal("sales",selected.Name);
        Assert.Empty(reopened.Transactions.ReadSqlProcedures(selected,reader,previousExecution.ExecutionId,CancellationToken.None));
        var execution=new SqlProcedureExecution(Guid.NewGuid(),"SELECT","SELECT 1",DateTimeOffset.UtcNow,"Succeeded",null,[],0);
        reopened.Transactions.RecordSqlProcedure(selected.Id,owner,execution);
        Assert.Equal(execution,Assert.Single(reopened.Transactions.ReadSqlProcedures(selected,reader,execution.ExecutionId,CancellationToken.None)));
        Assert.Empty(reopened.Transactions.ReadSqlProcedures(selected,sameNameOtherAuthority,execution.ExecutionId,CancellationToken.None));
        Assert.Empty(reopened.Transactions.ReadSqlProcedures(selected,unrelatedReader,execution.ExecutionId,CancellationToken.None));
        using var targetSession=new SessionContext(502,"sales");
        var targetSql=new SqlExecutionEngine(reopened.Databases);
        Assert.Equal(sourceWatermark,Assert.IsType<byte[]>(Assert.Single(targetSql.Execute("SELECT @@DBTS",targetSession).Rows)[0]));
        _=targetSql.Execute("INSERT dbo.Items(Quantity) VALUES (13)",targetSession);
        var rows=targetSql.Execute("SELECT Id, Quantity FROM dbo.Items ORDER BY Id",targetSession).Rows;
        Assert.Collection(rows,row=>Assert.Equal(new object?[]{1,7},row),row=>Assert.Equal(new object?[]{3,13},row));
        var insertedVersion=Assert.IsType<byte[]>(Assert.Single(targetSql.Execute("SELECT Version FROM dbo.Items WHERE Id=3",targetSession).Rows)[0]);
        Assert.True(insertedVersion.AsSpan().SequenceCompareTo(sourceWatermark)>0);
        Assert.Throws<IOException>(()=>{_=reopened.CopyDatabaseAsync("sales",relocated,compiler,options);});
    }

    [NorthwindOriginalSqlFact,Trait("Category","LiveSqlServer")]
    public Task PublishesAndReadsNorthwindOriginalSql()=>ReadNorthwindOriginalSql(categoriesOnly:false);

    [NorthwindOriginalSqlFact,Trait("Category","LiveSqlServer")]
    public Task RejectsNorthwindRowsThatCannotFitBeforeCommit()=>ReadNorthwindOriginalSql(categoriesOnly:true,pageSize:4096);

    [NorthwindOriginalSqlFact,Trait("Category","LiveSqlServer")]
    public Task CopiesNorthwindLegacyLobColumns()=>ReadNorthwindOriginalSql(categoriesOnly:true);

    private static Task ReadNorthwindOriginalSql(bool categoriesOnly,int pageSize=65536)=>ManagementTransport.WithServerCertificate(async certificate=>{
        var input=Environment.GetEnvironmentVariable("SEAMLESS_NORTHWIND_SQL_ROOT")
            ??throw new InvalidOperationException("Northwind SQL input directory is required.");
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"northwind-"+Guid.NewGuid().ToString("N"));
        const string databaseName="Northwind";
        using var store=ManagementStore.Initialize(Path.Combine(root,"management"),"admin","TestPassword-123");
        var options=new DatabaseContainerOptions{IndexSize=4096,PageSize=pageSize,SegmentSize=1<<20,MemorySize=1<<20};
        // 原本13表のDDLを検査する間は、現行世代と公開候補の共有予算を確保する。
        ResourceBudget? hostBudget=categoriesOnly?null:new(512L<<20,16L<<30);
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"db"),CreateCompiler(root),options,[new(databaseName,[new SchemaCatalog("dbo",[])])],budget:hostBudget);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var owner=new SecuritySubjectId(issuer.Id,"northwind-owner");
        var databaseId=Guid.NewGuid();var schemaId=Guid.NewGuid();var roleId=Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        // 原本比較は60分を超えるため、試験用の本人確認情報を比較全体で有効にする。
        var authorizationLifetime=TimeSpan.FromHours(categoriesOnly?1:2);
        using var policy=StoredAuthorization.Initialize(store,new(1,[
            new(store.InstanceId,null,SecurityResourceKind.Server,"server"),new(databaseId,store.InstanceId,SecurityResourceKind.Database,databaseName),
            new(schemaId,databaseId,SecurityResourceKind.Schema,"dbo")],
            [new(roleId,"owner",[new(store.InstanceId,SecurityPermission.All)])],[new(owner,SecurityPrincipalKind.User,roleId)]),
            new(owner,"owner",[],now.Add(authorizationLifetime),now),issuer.Settings);
        var authorization=new HttpGatewayAuthorization(verifier,(identity,cancel)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancel));
        },name=>name==databaseName?databaseId:null,(_,_)=>null){PublishedDatabaseResource=adapter=>
            adapter is InProcessDatabaseAdapter native&&native.GatewayProfile?.WalId==host.Transactions.WalId?databaseId:null};
        using var tds=TdsServer.CreateAuthenticated(0,new(host.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var targetSettings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog=databaseName,
            Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=180};
        targetSettings["Server Certificate"]=pin;
        using var target=new SqlConnection(targetSettings.ConnectionString){AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,owner.Value,
            scope:"seamless.database",lifetime:authorizationLifetime)};
        using var source=new SqlConnection(new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog=databaseName,ApplicationIntent=ApplicationIntent.ReadOnly}.ConnectionString);
        await source.OpenAsync();await target.OpenAsync();
        var failed=new List<string>();
        var rejectOversize=pageSize==4096;
        var evidence=Path.Combine(root,"northwind-sql-results.txt");
        var tables=await Replay("source-create-tables.sql",categoriesOnly?1:int.MaxValue);
        Assert.Equal(categoriesOnly?1:13,tables.Count(result=>result.Statement is CreateTableStatement));
        var rowsCopied=0;
        foreach(var (statement,_) in tables.Where(item=>item.Accepted)){
            if(target.State!=ConnectionState.Open){break;}
            if(statement is not CreateTableStatement table){continue;}
            var name=Qualified(table.SchemaObjectName);
            var query="SELECT * FROM "+name;
            var schemaName=table.SchemaObjectName.SchemaIdentifier?.Value??"dbo";
            var relation=table.SchemaObjectName.BaseIdentifier.Value;
            await Compare("primary key "+name,"EXEC sys.sp_pkeys @table_name="+SqlText(relation)+",@table_owner="+SqlText(schemaName));
            if(categoriesOnly){
                await Compare("primary key without schema "+name,"EXEC sys.sp_pkeys @table_name="+SqlText(relation));
            }
            await Check("rows "+name,async()=>{
                var phase="reading SQL Server";
                try{
                using var read=new SqlCommand(query,source);
                using var rows=await read.ExecuteReaderAsync();
                var columns=Enumerable.Range(0,rows.FieldCount).Select(index=>Quote(rows.GetName(index))).ToArray();
                var types=Enumerable.Range(0,rows.FieldCount).Select(index=>ParameterType(rows.GetDataTypeName(index))).ToArray();
                var hasIdentity=table.Definition.ColumnDefinitions.Any(column=>column.IdentityOptions is not null);
                var originals=new List<string>();
                using var insert=new SqlCommand{Connection=target};
                const int batchSize=32;
                phase="starting target transaction";
                await Execute("BEGIN TRANSACTION");
                try{
                    phase="enabling IDENTITY_INSERT";
                    if(hasIdentity){await Execute("SET IDENTITY_INSERT "+name+" ON");}
                    var values=new List<string>(batchSize);
                    while(await rows.ReadAsync()){
                        var row=new object[columns.Length];rows.GetValues(row);originals.Add(RowKey(row));
                        var names=new string[columns.Length];
                        for(var index=0;index<columns.Length;index++){
                            var parameter=insert.Parameters.Add("@v"+insert.Parameters.Count,types[index]);parameter.Value=row[index];
                            if(types[index] is SqlDbType.NVarChar or SqlDbType.VarBinary){parameter.Size=-1;}
                            names[index]=parameter.ParameterName;
                        }
                        values.Add("("+string.Join(",",names)+")");
                        if(values.Count==batchSize){await Flush();}
                    }
                    if(values.Count>0){await Flush();}
                    phase="disabling IDENTITY_INSERT";
                    if(hasIdentity){await Execute("SET IDENTITY_INSERT "+name+" OFF");}
                    phase="committing target rows";
                    try{await Execute("COMMIT");}
                    catch(SqlException error)when(rejectOversize&&error.Number==511){
                        phase="checking connection and committed state after rejection";
                        Assert.Contains("storage page",error.Message,StringComparison.Ordinal);
                        Assert.Equal(ConnectionState.Open,target.State);
                        Assert.Empty(await ReadRows(target,query));
                        await Execute("INSERT INTO dbo.Categories(CategoryName) VALUES(N'StorageCheck')");
                        Assert.Single(await ReadRows(target,query));
                        return 0;
                    }
                    async Task Flush(){
                        phase="sending target INSERT";
                        insert.CommandText="INSERT INTO "+name+"("+string.Join(",",columns)+") VALUES "+string.Join(",",values);
                        await insert.ExecuteNonQueryAsync();insert.Parameters.Clear();values.Clear();
                    }
                }catch{
                    if(target.State==ConnectionState.Open){
                        await Execute("IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION");
                        if(hasIdentity){await Execute("SET IDENTITY_INSERT "+name+" OFF");}
                    }
                    throw;
                }
                phase="reading committed target rows";
                var copy=await ReadRows(target,query);
                Assert.True(originals.Order(StringComparer.Ordinal).SequenceEqual(copy,StringComparer.Ordinal),$"Different rows ({originals.Count} versus {copy.Length}).");
                rowsCopied+=copy.Length;
                return copy.Length;
                }catch(Exception error){throw new InvalidOperationException(phase+": "+error.Message,error);}
            });
        }
        if(target.State!=ConnectionState.Open){
            await File.AppendAllTextAsync(evidence,"NOT RUN remaining row and query comparisons: target connection closed."+Environment.NewLine);
            Assert.Fail(string.Join(Environment.NewLine,failed)+"\nEvidence: "+evidence);
        }
        if(!categoriesOnly){
            var constraints=(await Batches("source-tables.sql")).Where(item=>item.Statement is
                AlterTableAddTableElementStatement or AlterTableConstraintModificationStatement).ToArray();
            Assert.Equal(51,constraints.Length);
            foreach(var (sql,statement) in constraints){
                var alter=Assert.IsAssignableFrom<AlterTableStatement>(statement);
                var names=statement switch{
                    AlterTableAddTableElementStatement add=>add.Definition.TableConstraints.Select(value=>value.ConstraintIdentifier.Value),
                    AlterTableConstraintModificationStatement modify=>modify.ConstraintNames.Select(value=>value.Value),
                    _=>throw new InvalidDataException("Unsupported Northwind constraint statement.")
                };
                await Check("constraint ddl "+Qualified(alter.SchemaObjectName)+" "+string.Join(",",names),async()=>{await Execute(sql);return 0;});
            }
            await Check("published foreign keys, checks and defaults",async()=>{
                var original=await new global::Seamless.Database.SqlServer.SqlServerCatalogReader(source.ConnectionString,false).ReadAsync();
                var published=Assert.IsType<InProcessDatabaseAdapter>(host.Databases.Resolve(databaseName).Adapter).SourceCatalog!;
                var expects=ConstraintRows(original);
                Assert.Equal(30,expects.Length);
                Assert.Equal(expects,ConstraintRows(published));
                return expects.Length;
            });
        }
        if(!categoriesOnly){
            var sourceDdl=await File.ReadAllTextAsync(Path.Combine(input,"source-tables.sql"));
            var sourceScript=Assert.IsType<TSqlScript>(new TSql170Parser(true).Parse(new StringReader(sourceDdl),out var sourceErrors));
            Assert.Empty(sourceErrors);
            var indexes=sourceScript.Batches.SelectMany(static batch=>batch.Statements).OfType<CreateIndexStatement>().ToArray();
            Assert.Equal(26,indexes.Length);
            foreach(var index in indexes){
                var text=sourceDdl.Substring(index.StartOffset,index.FragmentLength);
                var table=Qualified(index.OnName);
                var name=index.Name.Value;
                await Check("index "+table+"."+Quote(name),async()=>{
                    await Execute(text);
                    using var lookup=new SqlCommand("EXEC sys.sp_statistics @table_name="+SqlText(index.OnName.BaseIdentifier.Value)
                        +",@table_owner="+SqlText(index.OnName.SchemaIdentifier.Value)+",@index_name="+SqlText(name),target);
                    using var rows=await lookup.ExecuteReaderAsync();
                    Assert.True(await rows.ReadAsync());
                    Assert.Equal(name,rows.GetString(rows.GetOrdinal("INDEX_NAME")));
                    Assert.Equal(Assert.Single(Assert.Single(index.Columns).Column.MultiPartIdentifier.Identifiers).Value,
                        rows.GetString(rows.GetOrdinal("COLUMN_NAME")));
                    Assert.Equal((short)1,rows.GetInt16(rows.GetOrdinal("NON_UNIQUE")));
                    Assert.Equal("A",rows.GetString(rows.GetOrdinal("COLLATION")));
                    Assert.False(await rows.ReadAsync());
                    return 0;
                });
            }
            await Check("exported secondary indexes",async()=>{
                using var command=new SqlCommand("EXEC sys.sp_seamless_script_schema",target);
                using var rows=await command.ExecuteReaderAsync();
                Assert.True(await rows.ReadAsync());
                Assert.Equal("before_data",rows.GetString(0));
                Assert.True(await rows.ReadAsync());
                Assert.Equal("after_data",rows.GetString(0));
                var script=Assert.IsType<TSqlScript>(new TSql170Parser(true).Parse(new StringReader(rows.GetString(1)),out var errors));
                Assert.Empty(errors);
                var exported=script.Batches.SelectMany(static batch=>batch.Statements).OfType<CreateIndexStatement>();
                Assert.Equal(indexes.Select(Key).Order(StringComparer.Ordinal),exported.Select(Key).Order(StringComparer.Ordinal));
                return 0;

                static string Key(CreateIndexStatement index){
                    var column=Assert.Single(index.Columns);
                    return Qualified(index.OnName)+"."+Quote(index.Name.Value)+"."+Quote(Assert.Single(column.Column.MultiPartIdentifier.Identifiers).Value)
                        +" "+column.SortOrder+" "+index.Unique+" "+index.Clustered;
                }
            });
        }
        // 索引の書き出しは、SQL で作成するビュー・手続きの定義を追加する前の公開スキーマで照合する。
        var views=categoriesOnly?[]:await Replay("source-views-ordered.sql");
        var routines=categoriesOnly?[]:await Replay("source-procedures.sql");
        Assert.Equal(categoriesOnly?0:16,views.Count(result=>result.Statement is CreateViewStatement));
        Assert.Equal(categoriesOnly?0:7,routines.Count(result=>result.Statement is CreateProcedureStatement));
        foreach(var (statement,_) in views.Where(item=>item.Accepted)){
            if(statement is CreateViewStatement view){await Compare("view "+Qualified(view.SchemaObjectName),"SELECT * FROM "+Qualified(view.SchemaObjectName));}
        }
        var invocations=categoriesOnly?[]:await Batches("verify-procedures.sql");
        Assert.Equal(categoriesOnly?0:8,invocations.Length);
        foreach(var (sql,statement) in invocations){
            var execute=Assert.IsType<ExecuteStatement>(statement);
            var call=Assert.IsType<ExecutableProcedureReference>(execute.ExecuteSpecification.ExecutableEntity);
            Assert.Null(call.AdHocDataSource);
            var name=call.ProcedureReference.ProcedureReference.Name;
            Assert.Null(name.DatabaseIdentifier);
            Assert.Null(name.ServerIdentifier);
            Assert.Equal("dbo",name.SchemaIdentifier.Value);
            Assert.Contains(routines,item=>item.Statement is CreateProcedureStatement definition
                &&definition.ProcedureReference.Name.BaseIdentifier.Value.Equals(name.BaseIdentifier.Value,StringComparison.OrdinalIgnoreCase));
            Assert.All(call.Parameters,parameter=>Assert.IsAssignableFrom<Literal>(parameter.ParameterValue));
            await Compare(sql.Trim(),sql);
        }
        await File.AppendAllTextAsync(evidence,"Total rows compared: "+rowsCopied+Environment.NewLine);
        Assert.True(failed.Count==0,string.Join(Environment.NewLine,failed)+"\nEvidence: "+evidence);
        Assert.Equal(rejectOversize?0:categoriesOnly?8:3308,rowsCopied);

        async Task<(TSqlStatement Statement,bool Accepted)[]> Replay(string file,int maximumStatements=int.MaxValue){
            var results=new List<(TSqlStatement,bool)>();
            foreach(var (sql,statement) in (await Batches(file)).Take(maximumStatements)){
                var name=statement switch{CreateTableStatement table=>Qualified(table.SchemaObjectName),
                    CreateViewStatement view=>Qualified(view.SchemaObjectName),CreateProcedureStatement procedure=>Qualified(procedure.ProcedureReference.Name),
                    _=>statement.GetType().Name};
                var accepted=await Check("ddl "+name,async()=>{await Execute(sql);return 0;});
                results.Add((statement,accepted));
            }
            return results.ToArray();
        }
        async Task<(string Sql,TSqlStatement Statement)[]> Batches(string file){
            var sql=await File.ReadAllTextAsync(Path.Combine(input,file));
            var script=Assert.IsType<TSqlScript>(new TSql170Parser(true).Parse(new StringReader(sql),out var errors));
            Assert.Empty(errors);
            return script.Batches.Select(batch=>(sql.Substring(batch.StartOffset,batch.FragmentLength),Assert.Single(batch.Statements))).ToArray();
        }
        async Task Execute(string sql){using var command=new SqlCommand(sql,target);await command.ExecuteNonQueryAsync();}
        Task<bool> Compare(string name,string sql)=>Check(name,async()=>{
            var expected=await ReadRows(source,sql);
            var actual=await ReadRows(target,sql);
            Assert.True(expected.SequenceEqual(actual,StringComparer.Ordinal),$"Different results ({expected.Length} versus {actual.Length} rows).");
            return actual.Length;
        });
        async Task<bool> Check(string name,Func<Task<int>> operation){
            string line;
            var passed=false;
            try{line=$"PASS {name} ({await operation()})";passed=true;}
            catch(Exception error){line=$"FAIL {name}: {(error is SqlException sql?sql.Number+": ":"")}{error.Message}";failed.Add(line);}
            await File.AppendAllTextAsync(evidence,line+Environment.NewLine);
            return passed;
        }
        static async Task<string[]> ReadRows(SqlConnection connection,string sql){
            using var command=new SqlCommand(sql,connection);
            using var reader=await command.ExecuteReaderAsync();
            var rows=new List<string>();
            while(await reader.ReadAsync()){
                var row=new object[reader.FieldCount];reader.GetValues(row);rows.Add(RowKey(row));
            }
            Assert.False(await reader.NextResultAsync());
            return rows.Order(StringComparer.Ordinal).ToArray();
        }
        static string RowKey(object[] values)=>System.Text.Json.JsonSerializer.Serialize(values.Select(value=>value switch{
            DBNull=>null,decimal number=>number.ToString("G29",global::System.Globalization.CultureInfo.InvariantCulture),_=>value
        }));
        static SqlDbType ParameterType(string name)=>name switch{
            "int"=>SqlDbType.Int,"smallint"=>SqlDbType.SmallInt,"real"=>SqlDbType.Real,"money"=>SqlDbType.Money,
            "bit"=>SqlDbType.Bit,"datetime"=>SqlDbType.DateTime,"nvarchar" or "nchar" or "ntext"=>SqlDbType.NVarChar,
            "image"=>SqlDbType.VarBinary,_=>throw new InvalidDataException("Unsupported Northwind type: "+name)
        };
        static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
        static string SqlText(string value)=>"N'"+value.Replace("'","''",StringComparison.Ordinal)+"'";
        static string[] ConstraintRows(DatabaseCatalog catalog)=>catalog.Schemas.SelectMany(schema=>schema.Tables.SelectMany(table=>{
            var name=Quote(schema.Name)+"."+Quote(table.Name);
            return table.ForeignKeys.Select(key=>$"{name}|FK|{key.Name}|{key.ReferencedSchema}|{key.ReferencedTable}|{key.DeleteAction}|{key.UpdateAction}|{key.IsDisabled}|{key.IsNotTrusted}|"
                +string.Join(",",key.Columns.Select(static pair=>pair.Column+"="+pair.ReferencedColumn)))
                .Concat(table.CheckConstraints.Select(check=>$"{name}|CHECK|{check.Name}|{check.IsDisabled}|{check.IsNotTrusted}"))
                .Concat(table.Columns.Where(static column=>column.DefaultConstraintName is not null)
                    .Select(column=>$"{name}|DEFAULT|{column.Name}|{column.DefaultConstraintName}"));
        })).Order(StringComparer.Ordinal).ToArray();
        static string Qualified(SchemaObjectName name)=>Quote(name.SchemaIdentifier?.Value??"dbo")+"."+Quote(name.BaseIdentifier.Value);
    },includeLoopbackAddress:true);

    private sealed class NorthwindOriginalSqlFactAttribute:FactAttribute{
        public NorthwindOriginalSqlFactAttribute(){
            if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SEAMLESS_NORTHWIND_SQL_ROOT"))
                ||string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"))){
                this.Skip="Northwind 原本と実 SQL Server の検証入力が指定されていません。";
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ManagerReadsOnlyCommittedGatewayDll(bool optimistic)=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(Path.Combine(root,"management"),"admin","TestPassword-123");
        var options=new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        ResourceBudget? hostBudget=null;
        if(optimistic){
            var versioned=Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options();
            // この実ディスク試験では、世代回収のチェックポイント完了まで次の読取を待てる設定にする。
            options=versioned with{ManagedMemoryLimitBytes=128<<20,TransactionHistory=versioned.TransactionHistory! with{MaintenanceWaitTimeout=TimeSpan.FromMinutes(2)}};
            // 一連のDDLを同一取引で検査するため、確定・取消まで保持する候補世代の共有予算を用意する。
            hostBudget=new(512L<<20,16L<<30);
        }
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),CreateCompiler(root),options,[new("sales",[new SchemaCatalog("dbo",[])])],budget:hostBudget);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var subject=new SecuritySubjectId(issuer.Id,"manager");
        var viewer=new SecuritySubjectId(issuer.Id,"viewer");var viewerRole=Guid.NewGuid();
        var database=Guid.NewGuid();var schema=Guid.NewGuid();var table=Guid.NewGuid();var role=Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        using var policy=StoredAuthorization.Initialize(store,new(1,[
            new(store.InstanceId,null,SecurityResourceKind.Server,"server"),new(database,store.InstanceId,SecurityResourceKind.Database,"sales"),
            new(schema,database,SecurityResourceKind.Schema,"dbo"),new(table,schema,SecurityResourceKind.Table,"Reserved")],
            [new(role,"owner",[new(store.InstanceId,SecurityPermission.All)]),new(viewerRole,"reader",[new(schema,SecurityPermission.Read),new(database,SecurityPermission.Discover)])],
            [new(subject,SecurityPrincipalKind.User,role),new(viewer,SecurityPrincipalKind.User,viewerRole)]),
            new(subject,"manager",[],now.AddMinutes(5),now),issuer.Settings);
        var authorization=new HttpGatewayAuthorization(verifier,(identity,cancel)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancel));
        },name=>name=="sales"?database:null,(_,_)=>null){PublishedDatabaseResource=adapter=>
            adapter is InProcessDatabaseAdapter native&&native.GatewayProfile?.WalId==host.Transactions.WalId?database:null};
        await using var server=Seamless.Management.Server.ManagementServer.ForAuthorization(policy,verifier,certificate,new(IPAddress.Loopback,0),
            catalog:new GatewayManagementCatalog(host.Transactions,authorization,root));
        server.Start();
        using var client=ManagementClient.ForAccessToken("localhost",server.Port,issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database"),certificate);
        var before=await client.DatabasesAsync();var db=Assert.Single(before.Items);
        using var tds=TdsServer.CreateAuthenticated(0,new(host.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var connectionString=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog="sales",Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=180};
        connectionString["Server Certificate"]=pin;
        using var writer=new SqlConnection(connectionString.ConnectionString){AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")};await writer.OpenAsync();
        using var reader=new SqlConnection(connectionString.ConnectionString){AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,viewer.Value,scope:"seamless.database")};await reader.OpenAsync();
        foreach(var (sql,value,length) in new[]{("select @@version",SqlServerVersion.Banner,300),("select @@servicename",SqlServerVersion.ServiceName,128)}){
            using var probe=new SqlCommand(sql,reader);
            await using var response=await probe.ExecuteReaderAsync();
            Assert.Equal("nvarchar",response.GetDataTypeName(0));
            Assert.Equal(length,Assert.Single(response.GetColumnSchema()).ColumnSize);
            Assert.True(await response.ReadAsync());
            Assert.Equal(value,response.GetString(0));
            Assert.False(await response.ReadAsync());
        }
        using(var schemas=new SqlCommand("SELECT name FROM sys.schemas",writer)){Assert.Equal("dbo",schemas.ExecuteScalar());}
        using(var schemaId=new SqlCommand("SELECT schema_id FROM sys.schemas WHERE name=SCHEMA_NAME()",writer)){Assert.Equal(1,schemaId.ExecuteScalar());}
        using(var denied=new SqlCommand("CREATE TABLE dbo.Forbidden(Id int)",reader)){Assert.Equal(229,Assert.Throws<SqlException>(()=>denied.ExecuteNonQuery()).Number);}
        void Execute(string sql){using var command=new SqlCommand(sql,writer);command.ExecuteNonQuery();}
        Assert.Equal(229,Assert.Throws<SqlException>(()=>Execute("CREATE TABLE dbo.Reserved(Id int)")).Number);
        Assert.Equal(229,Assert.Throws<SqlException>(()=>Execute("CREATE TABLE other.dbo.Orders(Id int)")).Number);
        Execute("USE [sales]");
        using var depth=new SqlCommand("SELECT @@TRANCOUNT",writer);
        Execute("SET IMPLICIT_TRANSACTIONS OFF");
        Assert.Equal(0,depth.ExecuteScalar());
        Execute("BEGIN TRANSACTION");Execute("SET IMPLICIT_TRANSACTIONS OFF");
        Assert.Equal(1,depth.ExecuteScalar());Execute("CREATE TABLE dbo.Orders(Id int PRIMARY KEY)");
        Assert.Equal(40515,Assert.Throws<SqlException>(()=>Execute("EXEC sys.sp_seamless_script_schema")).Number);
        Assert.Empty((await client.ObjectsAsync(new(db.Id,before.VersionToken))).Items);
        Execute("ROLLBACK");Assert.Equal(before.VersionToken,(await client.DatabasesAsync()).VersionToken);
        Execute("SET IMPLICIT_TRANSACTIONS ON");
        Execute("; -- Empty JDBC batch");
        Assert.Equal(0,depth.ExecuteScalar());
        Execute("CREATE TABLE dbo.Pending(Id int PRIMARY KEY)");
        Assert.Equal(1,depth.ExecuteScalar());
        Assert.Empty((await client.ObjectsAsync(new(db.Id,before.VersionToken))).Items);
        Execute("IF @@TRANCOUNT > 0 ROLLBACK TRAN");
        Assert.Equal(0,depth.ExecuteScalar());
        Assert.Equal(before.VersionToken,(await client.DatabasesAsync()).VersionToken);
        Execute("SET IMPLICIT_TRANSACTIONS OFF");
        await using var web=await ManagerWebHost.StartGatewayAsync(client,CancellationToken.None);
        using var liveBrowser=await OpenLiveTreeAsync(web);
        try{
            Assert.Equal(40515,Assert.Throws<SqlException>(()=>Execute("CREATE TABLE dbo.BadKey(Id int PRIMARY KEY WITH (IGNORE_DUP_KEY=ON))")).Number);
            var unavailablePlacement=Assert.Throws<SqlException>(()=>Execute("CREATE TABLE dbo.BadPlacement(Id int PRIMARY KEY) ON [Archive]"));
            Assert.Equal(40515,unavailablePlacement.Number);
            Assert.Contains("Archive",unavailablePlacement.Message,StringComparison.Ordinal);
            Execute("SET ANSI_NULLS ON");Execute("SET QUOTED_IDENTIFIER ON");Execute("SET ANSI_PADDING ON");
            Execute("SET IMPLICIT_TRANSACTIONS ON");
            Execute("CREATE TABLE dbo.Orders(Id int NOT NULL CONSTRAINT DF_Orders_Id DEFAULT ((7)), CONSTRAINT PK_Orders PRIMARY KEY CLUSTERED (Id ASC) WITH (PAD_INDEX=OFF,STATISTICS_NORECOMPUTE=OFF,IGNORE_DUP_KEY=OFF,ALLOW_ROW_LOCKS=ON,ALLOW_PAGE_LOCKS=ON,OPTIMIZE_FOR_SEQUENTIAL_KEY=OFF) ON [PRIMARY]) ON [PRIMARY]");
            Execute("ALTER TABLE dbo.Orders WITH NOCHECK ADD CONSTRAINT CK_Orders_Positive CHECK ([Id]>(0))");
            Execute("INSERT dbo.Orders VALUES(1)");
            Execute("""
                CREATE NONCLUSTERED INDEX [IX_Orders_Id] ON [dbo].[Orders] ([Id] ASC)
                WITH (PAD_INDEX=OFF,STATISTICS_NORECOMPUTE=OFF,SORT_IN_TEMPDB=OFF,DROP_EXISTING=OFF,
                      ONLINE=OFF,ALLOW_ROW_LOCKS=ON,ALLOW_PAGE_LOCKS=ON,OPTIMIZE_FOR_SEQUENTIAL_KEY=OFF) ON [PRIMARY]
                """);
            Execute("SET IMPLICIT_TRANSACTIONS OFF IF @@TRANCOUNT > 0 COMMIT TRAN");
            Assert.Equal(0,depth.ExecuteScalar());
            Execute("SET ROWCOUNT 1");
            using(var limited=new SqlCommand("SELECT 1 AS Id UNION ALL SELECT 2",writer))
            using(var rows=limited.ExecuteReader()){
                Assert.True(rows.Read());
                Assert.False(rows.Read());
            }
            Execute("SET ROWCOUNT 0");
            if(liveBrowser is not null){
                Assert.Equal("orders",await liveBrowser.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(2)));
            }
            var after=await client.DatabasesAsync();var published=Assert.Single(after.Items);
            Assert.Equal(db.Id,published.Id);Assert.True(published.Version>db.Version);Assert.NotEqual(db.ArtifactHash,published.ArtifactHash);
            Assert.Equal("CatalogChanged",(await Assert.ThrowsAsync<ManagementException>(()=>client.ObjectsAsync(new(db.Id,before.VersionToken)))).Code);
            var orders=Assert.Single((await client.ObjectsAsync(new(db.Id,after.VersionToken))).Items);
            Assert.Equal("Orders",orders.Name);
            var orderedDetails=await client.GetObjectDetailsAsync(new(db.Id,after.VersionToken,ObjectId:orders.Id));
            Assert.False(orderedDetails.UsesRelation);
            using(var script=new SqlCommand("EXEC sys.sp_seamless_script_schema",writer)){
                using(var ddl=await script.ExecuteReaderAsync()){
                    Assert.True(await ddl.ReadAsync());
                    Assert.Equal("before_data",ddl.GetString(0));
                    var batches=ddl.GetString(1).Split("\nGO\n",StringSplitOptions.RemoveEmptyEntries);
                    var settings=batches[0].Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
                    Assert.Equal(7,settings.Length);
                    Assert.All(new[]{"SET ANSI_NULLS ON","SET ANSI_PADDING ON","SET ANSI_WARNINGS ON","SET ARITHABORT ON",
                        "SET CONCAT_NULL_YIELDS_NULL ON","SET QUOTED_IDENTIFIER ON","SET NUMERIC_ROUNDABORT OFF"},
                        setting=>Assert.Contains(setting,settings));
                    Assert.Contains(batches.Skip(1),batch=>batch.Contains("CREATE TABLE [dbo].[Orders]",StringComparison.Ordinal));
                    Assert.True(await ddl.ReadAsync());
                    Assert.Equal("after_data",ddl.GetString(0));
                    Assert.Contains("WITH NOCHECK ADD CONSTRAINT [CK_Orders_Positive]",ddl.GetString(1),StringComparison.Ordinal);
                    Assert.Contains("CREATE NONCLUSTERED INDEX [IX_Orders_Id] ON [dbo].[Orders] ([Id] ASC);",ddl.GetString(1),StringComparison.Ordinal);
                    Assert.False(await ddl.ReadAsync());
                }
                script.Connection=reader;
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>script.ExecuteReaderAsync())).Number);
            }
            foreach(var abort in new[]{true,false}){
                Execute(abort?"SET XACT_ABORT ON":"SET XACT_ABORT OFF");
                Execute("BEGIN TRANSACTION");
                Execute("INSERT dbo.Orders VALUES(2)");
                Assert.Equal(2627,Assert.Throws<SqlException>(()=>Execute("INSERT dbo.Orders VALUES(1)")).Number);
                Assert.Equal(abort?0:1,depth.ExecuteScalar());
                if(!abort){Execute("ROLLBACK");}
                using var count=new SqlCommand("SELECT COUNT(*) FROM dbo.Orders",writer);
                Assert.Equal(1,count.ExecuteScalar());
            }
            using(var denied=new SqlCommand("SET IDENTITY_INSERT dbo.Orders ON",reader)){Assert.Equal(229,Assert.Throws<SqlException>(()=>denied.ExecuteNonQuery()).Number);}
            Assert.Equal(8106,Assert.Throws<SqlException>(()=>Execute("SET IDENTITY_INSERT dbo.Orders ON")).Number);
            var details=await client.GetObjectDetailsAsync(new(db.Id,after.VersionToken,ObjectId:orders.Id));
            Assert.Equal(published.ArtifactHash,details.Source.ArtifactHash);Assert.Equal("Id",Assert.Single(details.Columns).Name);
            var records=await client.ReadRowsAsync(new("sales",orders.Id,ExpectedVersion:published.Version));
            var idColumn=Assert.Single(records.Columns!);
            Assert.Equal("Id",idColumn.DisplayName??idColumn.Name);
            Assert.Equal(1,Assert.Single(records.Rows).Values.GetProperty(idColumn.Name).GetInt32());
            using(var select=new SqlCommand("SELECT Id FROM dbo.Orders",reader)){Assert.Equal(1,await select.ExecuteScalarAsync());}
            using(var functions=new SqlCommand("""
                SELECT SIGN(CHARINDEX('Azure', @@VERSION)) AS is_azure,
                       SERVERPROPERTY('EngineEdition') AS engine_edition, DB_ID() AS db_id, DB_NAME() AS db_name,
                       SCHEMA_ID() AS schema_id, SCHEMA_NAME() AS schema_name, CURRENT_TIMESTAMP AS [now],
                       GETDATE(), SIGN(-3), SIGN(CAST(NULL AS bigint))
                """,reader))
            using(var values=await functions.ExecuteReaderAsync()){
                Assert.True(await values.ReadAsync());
                Assert.Equal(0,values.GetInt32(0));
                Assert.Equal(3,values.GetInt32(1));
                Assert.Equal((short)5,values.GetInt16(2));
                Assert.Equal("sales",values.GetString(3));
                Assert.Equal(128,values.GetColumnSchema()[3].ColumnSize);
                Assert.Equal(1,values.GetInt32(4));
                Assert.Equal("dbo",values.GetString(5));
                Assert.Equal("datetime",values.GetDataTypeName(6));
                Assert.Equal(values.GetDateTime(7),values.GetDateTime(6));
                Assert.Equal(-1,values.GetInt32(8));
                Assert.Equal("bigint",values.GetDataTypeName(9));
                Assert.True(await values.IsDBNullAsync(9));
                Assert.False(await values.ReadAsync());
            }
            using(var defaults=new SqlCommand(ColumnCatalogStatement+"SELECT COLUMN_DEF FROM @cols WHERE COLUMN_NAME=N'Id'",writer)){
                defaults.Parameters.Add("@table",SqlDbType.NVarChar,128).Value="Orders";
                Assert.Equal("((7))",await defaults.ExecuteScalarAsync());
                defaults.Connection=reader;
                Assert.Equal(DBNull.Value,await defaults.ExecuteScalarAsync());
            }
            using(var defaults=new SqlCommand("SELECT definition FROM sys.default_constraints WHERE name=N'DF_Orders_Id'",writer)){
                Assert.Equal("((7))",await defaults.ExecuteScalarAsync());
                defaults.Connection=reader;
                Assert.Null(await defaults.ExecuteScalarAsync());
            }
            using(var relation=new SqlCommand("""
                SELECT s.name,t.name,c.definition
                FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
                LEFT JOIN sys.default_constraints c ON c.parent_object_id=t.object_id
                WHERE t.name=N'Orders'
                """,writer)){
                using(var columns=await relation.ExecuteReaderAsync()){
                    Assert.True(await columns.ReadAsync());
                    Assert.Equal("dbo",columns.GetString(0));
                    Assert.Equal("Orders",columns.GetString(1));
                    Assert.Equal("((7))",columns.GetString(2));
                    Assert.False(await columns.ReadAsync());
                }
                relation.Connection=reader;
                using var visible=await relation.ExecuteReaderAsync();
                Assert.True(await visible.ReadAsync());
                Assert.Equal("Orders",visible.GetString(1));
                Assert.True(await visible.IsDBNullAsync(2));
                Assert.False(await visible.ReadAsync());
            }
            using(var index=new SqlCommand("EXEC sys.sp_statistics_100 N'Orders',N'dbo',N'sales',N'PK_%',N'Y',N'Q'",reader)){
                using(var rows=await index.ExecuteReaderAsync()){
                    Assert.True(await rows.ReadAsync());
                    Assert.Equal("PK_Orders",rows.GetString(rows.GetOrdinal("INDEX_NAME")));
                    Assert.Equal("Id",rows.GetString(rows.GetOrdinal("COLUMN_NAME")));
                    Assert.Equal((short)1,rows.GetInt16(rows.GetOrdinal("TYPE")));
                    Assert.Equal((short)1,rows.GetInt16(rows.GetOrdinal("SEQ_IN_INDEX")));
                    Assert.Equal("A",rows.GetString(rows.GetOrdinal("COLLATION")));
                    Assert.False(await rows.ReadAsync());
                }
                index.CommandText="EXEC sys.sp_statistics N'Orders',N'dbo',N'sales',N'Missing_%',N'N',N'E'";
                using(var filtered=await index.ExecuteReaderAsync()){Assert.False(await filtered.ReadAsync());}
                index.CommandText="EXEC sys.sp_statistics_100 N'Orders',N'dbo',N'sales',N'IX_Orders_Id',N'N',N'Q'";
                using(var rows=await index.ExecuteReaderAsync()){
                    Assert.True(await rows.ReadAsync());
                    Assert.Equal("IX_Orders_Id",rows.GetString(rows.GetOrdinal("INDEX_NAME")));
                    Assert.Equal("Id",rows.GetString(rows.GetOrdinal("COLUMN_NAME")));
                    Assert.Equal((short)1,rows.GetInt16(rows.GetOrdinal("NON_UNIQUE")));
                    Assert.False(await rows.ReadAsync());
                }
                index.CommandText="EXEC sys.sp_statistics_100 N'Orders',N'dbo',N'sales',N'IX_Orders_Id',N'Y',N'Q'";
                using var uniqueOnly=await index.ExecuteReaderAsync();
                Assert.False(await uniqueOnly.ReadAsync());
            }
            const string pendingIndex="CREATE INDEX IX_Pending ON dbo.Orders(Id)";
            using(var denied=new SqlCommand(pendingIndex,reader)){
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>denied.ExecuteNonQueryAsync())).Number);
            }
            Assert.Equal(40515,Assert.Throws<SqlException>(()=>Execute("CREATE INDEX IX_Bad ON dbo.Orders(Id DESC)")).Number);
            Execute("BEGIN TRANSACTION");
            Execute(pendingIndex);
            Execute("ROLLBACK");
            Assert.Equal(after.VersionToken,(await client.DatabasesAsync()).VersionToken);
            using(var rolledBack=new SqlCommand("EXEC sys.sp_statistics N'Orders',N'dbo',N'sales',N'IX_Pending',N'N',N'Q'",reader))
            using(var rows=await rolledBack.ExecuteReaderAsync()){Assert.False(await rows.ReadAsync());}
            Execute("BEGIN TRANSACTION");
            Execute("CREATE TABLE dbo.OrderLines(Id int PRIMARY KEY, OrderId int NOT NULL, Quantity smallint NOT NULL CONSTRAINT DF_OrderLines_Quantity DEFAULT ((1)), OrderedAt datetime NULL, Picture image NULL, CONSTRAINT FK_OrderLines_Orders FOREIGN KEY(OrderId) REFERENCES dbo.Orders(Id)) ON [PRIMARY] TEXTIMAGE_ON [PRIMARY]");
            Execute("ALTER TABLE dbo.OrderLines WITH NOCHECK ADD CONSTRAINT FK_OrderLines_Self FOREIGN KEY(Id) REFERENCES dbo.OrderLines(Id) ON DELETE NO ACTION");
            Execute("ALTER TABLE dbo.OrderLines CHECK CONSTRAINT FK_OrderLines_Self");
            Execute("ALTER TABLE dbo.OrderLines WITH CHECK ADD CONSTRAINT CK_OrderLines_Quantity CHECK ([Quantity]>(0)), CONSTRAINT CK_OrderLines_OrderedAt CHECK ([OrderedAt]<getdate())");
            Execute("INSERT dbo.OrderLines(Id,OrderId,OrderedAt) VALUES(1,1,'2000-01-01')");
            Execute("ALTER TABLE dbo.OrderLines WITH NOCHECK ADD CONSTRAINT CK_OrderLines_PositiveId CHECK ([Id]>(0))");
            Execute("ALTER TABLE dbo.OrderLines CHECK CONSTRAINT CK_OrderLines_PositiveId");
            using(var checks=new SqlCommand("SELECT is_not_trusted FROM sys.check_constraints WHERE name=N'CK_OrderLines_PositiveId'",writer)){
                Assert.Equal(true,await checks.ExecuteScalarAsync());
                Execute("ALTER TABLE dbo.OrderLines WITH CHECK CHECK CONSTRAINT CK_OrderLines_PositiveId");
                Assert.Equal(false,await checks.ExecuteScalarAsync());
                Execute("ALTER TABLE dbo.OrderLines NOCHECK CONSTRAINT CK_OrderLines_PositiveId");
                checks.CommandText="SELECT is_disabled FROM sys.check_constraints WHERE name=N'CK_OrderLines_PositiveId'";
                Assert.Equal(true,await checks.ExecuteScalarAsync());
            }
            Execute("ALTER TABLE dbo.OrderLines WITH CHECK CHECK CONSTRAINT CK_OrderLines_PositiveId");
            using(var foreignKeys=new SqlCommand("SELECT is_not_trusted FROM sys.foreign_keys WHERE name=N'FK_OrderLines_Self'",writer)){
                Assert.Equal(true,await foreignKeys.ExecuteScalarAsync());
                Execute("ALTER TABLE dbo.OrderLines WITH CHECK CHECK CONSTRAINT FK_OrderLines_Self");
                Assert.Equal(false,await foreignKeys.ExecuteScalarAsync());
            }
            using(var parent=new SqlCommand("""
                SELECT target.name FROM sys.foreign_keys f
                JOIN sys.tables origin ON origin.object_id=f.parent_object_id
                JOIN sys.tables target ON target.object_id=f.referenced_object_id
                WHERE origin.name=N'OrderLines' AND f.name=N'FK_OrderLines_Orders'
                """,writer)){
                Assert.Equal("Orders",await parent.ExecuteScalarAsync());
            }
            using(var quantity=new SqlCommand("SELECT Quantity FROM dbo.OrderLines WHERE Id=1",writer)){Assert.Equal((short)1,await quantity.ExecuteScalarAsync());}
            using(var self=new SqlCommand("EXEC sys.sp_fkeys @pktable_name=N'OrderLines', @fktable_name=N'OrderLines'",writer))
            using(var keysResult=await self.ExecuteReaderAsync()){
                Assert.True(await keysResult.ReadAsync());
                Assert.Equal("FK_OrderLines_Self",keysResult.GetString(keysResult.GetOrdinal("FK_NAME")));
                Assert.False(await keysResult.ReadAsync());
            }
            using(var keys=new SqlCommand("EXEC sys.sp_fkeys @pktable_name=N'Orders', @fktable_name=N'OrderLines'",writer))
            using(var keysResult=await keys.ExecuteReaderAsync()){
                Assert.True(await keysResult.ReadAsync());
                Assert.Equal("Id",keysResult.GetString(keysResult.GetOrdinal("PKCOLUMN_NAME")));
                Assert.Equal("OrderId",keysResult.GetString(keysResult.GetOrdinal("FKCOLUMN_NAME")));
                Assert.Equal("FK_OrderLines_Orders",keysResult.GetString(keysResult.GetOrdinal("FK_NAME")));
                Assert.Equal((short)1,keysResult.GetInt16(keysResult.GetOrdinal("DELETE_RULE")));
                Assert.False(await keysResult.ReadAsync());
            }
            using(var jdbcKeys=new SqlCommand("""
                DECLARE @jdbc_temp_fkeys_result table (PKTABLE_QUALIFIER sysname, PKTABLE_OWNER sysname, PKTABLE_NAME sysname, PKCOLUMN_NAME sysname,
                    FKTABLE_QUALIFIER sysname, FKTABLE_OWNER sysname, FKTABLE_NAME sysname, FKCOLUMN_NAME sysname, KEY_SEQ smallint,
                    UPDATE_RULE smallint, DELETE_RULE smallint, FK_NAME sysname, PK_NAME sysname, DEFERRABILITY smallint);
                INSERT INTO @jdbc_temp_fkeys_result EXEC sp_fkeys @parent,NULL,NULL,@child,NULL,NULL;
                SELECT t.PKTABLE_QUALIFIER AS PKTABLE_CAT, t.PKTABLE_OWNER AS PKTABLE_SCHEM, t.PKTABLE_NAME, t.PKCOLUMN_NAME,
                    t.FKTABLE_QUALIFIER AS FKTABLE_CAT, t.FKTABLE_OWNER AS FKTABLE_SCHEM, t.FKTABLE_NAME, t.FKCOLUMN_NAME, t.KEY_SEQ,
                    CASE s.update_referential_action WHEN 1 THEN 0 WHEN 0 THEN 3 WHEN 2 THEN 2 WHEN 3 THEN 4 END AS UPDATE_RULE,
                    CASE s.delete_referential_action WHEN 1 THEN 0 WHEN 0 THEN 3 WHEN 2 THEN 2 WHEN 3 THEN 4 END AS DELETE_RULE,
                    t.FK_NAME, t.PK_NAME, t.DEFERRABILITY
                FROM @jdbc_temp_fkeys_result t LEFT JOIN sys.foreign_keys s ON t.FK_NAME = s.name COLLATE database_default AND schema_id(t.FKTABLE_OWNER) = s.schema_id
                ORDER BY PKTABLE_CAT, PKTABLE_SCHEM, PKTABLE_NAME, KEY_SEQ
                """,writer)){
                jdbcKeys.Parameters.Add("@parent",SqlDbType.NVarChar,128).Value="Orders";
                jdbcKeys.Parameters.Add("@child",SqlDbType.NVarChar,128).Value="OrderLines";
                using var keysResult=await jdbcKeys.ExecuteReaderAsync();
                Assert.True(await keysResult.ReadAsync());
                Assert.Equal("sales",keysResult.GetString(keysResult.GetOrdinal("PKTABLE_CAT")));
                Assert.Equal("OrderId",keysResult.GetString(keysResult.GetOrdinal("FKCOLUMN_NAME")));
                Assert.Equal(3,keysResult.GetInt32(keysResult.GetOrdinal("DELETE_RULE")));
                Assert.False(await keysResult.ReadAsync());
            }
            Assert.Equal(40515,Assert.Throws<SqlException>(()=>Execute("ALTER TABLE dbo.OrderLines ADD CONSTRAINT CK_Unsafe CHECK (dbo.OtherObject(Quantity)=1)")).Number);
            Assert.Equal(229,Assert.Throws<SqlException>(()=>Execute("CREATE TABLE dbo.RemoteOrderLines(Id int PRIMARY KEY REFERENCES other.dbo.Orders(Id))")).Number);
            Execute("ROLLBACK");
            Assert.Equal(after.VersionToken,(await client.DatabasesAsync()).VersionToken);
            using(var first=new SqlCommand("SELECT t.* FROM sales.dbo.Orders t ORDER BY (SELECT NULL) OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY",reader)){
                Assert.Equal(1,await first.ExecuteScalarAsync());
                first.CommandText="SELECT t.* FROM sales.dbo.Orders t ORDER BY (SELECT NULL) OFFSET 1 ROWS FETCH NEXT 1 ROWS ONLY";
                Assert.Null(await first.ExecuteScalarAsync());
            }
            await using var renderedWeb=await ManagerWebHost.StartGatewayAsync(client,CancellationToken.None);
            using var browser=new HttpClient();
            var launch=renderedWeb.Sessions.CreateLaunch();
            using var redeem=new HttpRequestMessage(HttpMethod.Post,new Uri(renderedWeb.Origin,renderedWeb.Sessions.PathBase+"session"));
            redeem.Headers.Add("Origin",renderedWeb.Origin.GetLeftPart(UriPartial.Authority));
            redeem.Content=new StringContent(new Uri(launch.Url).Fragment[1..],System.Text.Encoding.UTF8,"text/plain");
            using var response=await browser.SendAsync(redeem);
            Assert.Equal(HttpStatusCode.NoContent,response.StatusCode);
            var html=await browser.GetStringAsync(new Uri(renderedWeb.Origin,renderedWeb.Sessions.PathBase));
            Assert.Contains("Orders",html,StringComparison.Ordinal);
            var draft=await client.GatewaySchemaDraftAsync(new(db.Id,published.Version));
            Assert.Null(draft.SourceHash);
            var path=Path.Combine(root,draft.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var generated=Assert.Single(host.Transactions.PublishedCatalog()).Generated;
            var typeNamespace=generated.TypeNamespace;
            var source=$$"""
                using Seamless.Database;
                namespace {{typeNamespace}}.Tables.dbo{
                    public partial struct Orders{
                        public int Total => Multiply(Id, 7);
                        private static int Multiply(int value, int factor) => checked(value * factor);
                    }
                }
                namespace {{typeNamespace}}.Procedures{
                    public readonly record struct Answer(int Value);
                    public static class Routines{
                        extension({{GeneratedDatabase.ContainerClassName}}.IReader db){
                            [Procedure]
                            public ProcedureResult<(ResultSet<Answer> Rows, ResultSet More)> FromCSharp(int arg,out int doubled,ref int changed){
                                doubled=arg*2;
                                changed+=1;
                                return new((new ResultSet<Answer>([new Answer(arg+1)]),new ResultSet([new ResultColumn("Second",typeof(int))],[[changed]])),7);
                            }
                            [Procedure]
                            public int StreamCSharp(int arg,IProcedureOutput output){
                                output.Write(new ResultSet<Answer>([new Answer(arg)]));
                                output.Write(new ResultSet<Answer>([new Answer(arg+1)]));
                                return 8;
                            }
                        }
                        extension({{GeneratedDatabase.ContainerClassName}}.ITransaction db){
                            [Procedure]
                            public void RemoveCSharp(int id){
                                db.dbo.Orders.Delete(new(id));
                            }
                        }
                    }
                }
                """;
            await File.WriteAllTextAsync(path,source);
            draft=await client.GatewaySchemaDraftAsync(new(db.Id,published.Version));
            Assert.NotNull(draft.SourceHash);
            if(liveBrowser is null){Assert.True((await client.GatewaySchemaDraftAsync(new(db.Id,published.Version,draft.SourceHash))).Published);}
            else{
                await liveBrowser.StandardInput.WriteLineAsync("apply");
                Assert.Equal("applied",await liveBrowser.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(3)));
            }
            var authored=await VerifyFormula();
            await VerifyProcedure();
            var authorOnly=Assert.Throws<SqlException>(()=>Execute("EXEC sys.sp_seamless_script_schema"));
            Assert.Equal(40515,authorOnly.Number);
            Assert.Contains("[dbo].[Orders].[Total]",authorOnly.Message,StringComparison.Ordinal);
            using(var list=new SqlCommand("EXEC sys.sp_stored_procedures @sp_name=N'FromCSharp',@sp_owner=N'dbo'",writer))
            await using(var entry=await list.ExecuteReaderAsync()){
                Assert.True(await entry.ReadAsync());
                Assert.Equal("FromCSharp;1",entry.GetString(2));
                Assert.False(await entry.ReadAsync());
            }
            using(var denied=new SqlCommand("EXEC dbo.StreamCSharp @arg=41",reader)){
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>denied.ExecuteNonQueryAsync())).Number);
            }
            using(var invalid=new SqlCommand("EXEC dbo.StreamCSharp @arg=NULL",writer)){
                Assert.Equal(515,(await Assert.ThrowsAsync<SqlException>(()=>invalid.ExecuteNonQueryAsync())).Number);
            }
            using(var stream=new SqlCommand("DECLARE @status int; EXEC @status=dbo.StreamCSharp @arg=41; SELECT @status AS Status",writer))
            await using(var result=await stream.ExecuteReaderAsync()){
                Assert.True(await result.ReadAsync());Assert.Equal(41,result.GetInt32(0));
                Assert.True(await result.NextResultAsync());Assert.True(await result.ReadAsync());Assert.Equal(42,result.GetInt32(0));
                Assert.True(await result.NextResultAsync());Assert.True(await result.ReadAsync());Assert.Equal(8,result.GetInt32(0));
                Assert.False(await result.NextResultAsync());
            }
            Execute("BEGIN TRANSACTION");
            Execute("EXEC dbo.RemoveCSharp @id=1");
            using(var count=new SqlCommand("SELECT COUNT(*) FROM dbo.Orders",writer)){Assert.Equal(0,await count.ExecuteScalarAsync());}
            Execute("ROLLBACK");
            await VerifyFormula();
            Assert.NotEqual(published.ArtifactHash,authored.ArtifactHash);
            await File.WriteAllTextAsync(path,source.Replace("Multiply(Id, 7)","Multiply(Id, 9)",StringComparison.Ordinal));
            var conflict=await Assert.ThrowsAsync<ManagementException>(()=>client.GatewaySchemaDraftAsync(new(db.Id,authored.Version,draft.SourceHash)));
            Assert.Equal("Conflict",conflict.Code);
            var formulaId=Assert.Single(host.Transactions.PublishedCatalog()).Schema.Tables.Single().AuthorColumnIds!["Total"];
            Assert.Equal(2705,Assert.Throws<SqlException>(()=>Execute("ALTER TABLE dbo.Orders ADD Total int NULL")).Number);
            using(var denied=new SqlCommand("ALTER TABLE dbo.Orders ADD Note int NULL",reader)){Assert.Equal(229,Assert.Throws<SqlException>(()=>denied.ExecuteNonQuery()).Number);}
            Execute("BEGIN TRANSACTION");
            Execute("ALTER TABLE dbo.Orders ADD Note int NULL");
            Execute("COMMIT");
            var committed=await VerifyFormula();
            await VerifyProcedure();
            var updated=Assert.Single(host.Transactions.PublishedCatalog()).Schema.Tables.Single(table=>table.Name=="Orders");
            Assert.Equal(formulaId,updated.AuthorColumnIds!["Total"]);Assert.Contains(updated.Columns,column=>column.Name=="Note"&&column.SqlColumnId!=formulaId);
            if(liveBrowser is not null){
                await liveBrowser.StandardInput.WriteLineAsync("committed");liveBrowser.StandardInput.Close();
                await liveBrowser.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));Assert.True(liveBrowser.ExitCode==0,await liveBrowser.StandardError.ReadToEndAsync());
            }
            Assert.NotEqual(authored.ArtifactHash,committed.ArtifactHash);
            const string viewSql="CREATE VIEW dbo.OrderTotals(OrderId,Total) AS SELECT Id,Total FROM dbo.Orders";
            using(var deniedView=new SqlCommand(viewSql,reader)){Assert.Equal(229,Assert.Throws<SqlException>(()=>deniedView.ExecuteNonQuery()).Number);}
            Assert.Equal(229,Assert.Throws<SqlException>(()=>Execute("CREATE VIEW dbo.ForeignView AS SELECT Id FROM another.dbo.Orders")).Number);
            Execute("SET IMPLICIT_TRANSACTIONS ON");
            Execute(viewSql);
            Assert.Equal(1,depth.ExecuteScalar());
            Assert.Equal(committed.ArtifactHash,Assert.Single((await client.DatabasesAsync()).Items).ArtifactHash);
            Execute("ROLLBACK");
            Assert.Equal(committed.ArtifactHash,Assert.Single((await client.DatabasesAsync()).Items).ArtifactHash);
            Execute(viewSql);
            Execute("COMMIT");
            Execute("SET IMPLICIT_TRANSACTIONS OFF");
            var withView=await client.DatabasesAsync();
            Assert.NotEqual(committed.ArtifactHash,Assert.Single(withView.Items).ArtifactHash);
            var view=Assert.Single((await client.ObjectsAsync(new(db.Id,withView.VersionToken))).Items,item=>item.Kind=="View");
            Assert.Equal("OrderTotals",view.Name);
            using(var selectView=new SqlCommand("SELECT Total FROM dbo.OrderTotals WHERE OrderId=1",reader)){
                Assert.Equal(7,await selectView.ExecuteScalarAsync());
            }
            using(var sourceView=new SqlCommand("EXEC sys.sp_helptext N'dbo.OrderTotals'",writer)){Assert.Equal(viewSql,await sourceView.ExecuteScalarAsync());}
            const string sqlProcedure="""
                CREATE PROCEDURE dbo.RecentTotals @year nvarchar(4)=N'1997' AS
                IF @year<>N'1996' AND @year<>N'1997' BEGIN SELECT @year=N'1998' END
                SET ROWCOUNT 1
                SELECT @year AS SelectedYear, DATENAME(yy,CAST(N'19980203' AS datetime)) AS DateName,
                    CONVERT(nvarchar(22),CAST(N'19980203' AS datetime),111) AS DateText
                FROM dbo.OrderTotals CROSS JOIN (SELECT 1 AS n UNION ALL SELECT 2) AS numbers
                ORDER BY numbers.n
                """;
            Execute("BEGIN TRANSACTION");
            Execute(sqlProcedure);
            Assert.Equal(Assert.Single(withView.Items).ArtifactHash,Assert.Single((await client.DatabasesAsync()).Items).ArtifactHash);
            Execute("COMMIT");
            var withProcedure=await client.DatabasesAsync();
            var stored=Assert.Single((await client.ObjectsAsync(new(db.Id,withProcedure.VersionToken))).Items,item=>item.Name=="RecentTotals");
            Assert.Equal("StoredProcedure",stored.Kind);
            foreach(var invocation in new[]{("EXEC dbo.RecentTotals","1997"),("EXEC dbo.RecentTotals @year=N'2026'","1998")}){
                using var exec=new SqlCommand(invocation.Item1,writer);
                using var rows=await exec.ExecuteReaderAsync();
                Assert.True(await rows.ReadAsync());
                Assert.Equal(invocation.Item2,rows.GetString(0));
                Assert.Equal("1998",rows.GetString(1));
                Assert.Equal("1998/02/03",rows.GetString(2));
                Assert.False(await rows.ReadAsync());
                Assert.False(await rows.NextResultAsync());
            }
            using(var sourceProcedure=new SqlCommand("EXEC sys.sp_helptext N'dbo.RecentTotals'",writer))
            using(var definition=await sourceProcedure.ExecuteReaderAsync()){
                var text=new System.Text.StringBuilder();
                while(await definition.ReadAsync()){text.Append(definition.GetString(0));}
                Assert.Equal(sqlProcedure,text.ToString());
            }
            using(var count=new SqlCommand("SELECT COUNT(*) FROM (SELECT 1 AS n UNION ALL SELECT 2) AS numbers",writer)){
                Assert.Equal(2,await count.ExecuteScalarAsync());
            }
            await VerifyFormula();
            await VerifyProcedure();
            Assert.Equal(source,Assert.Single(host.Transactions.PublishedCatalog()).Schema.AuthorSource);
            async Task VerifyProcedure(){
                using var cmd=new SqlCommand("DECLARE @status int,@doubled int,@changed int=9; EXEC @status=dbo.FromCSharp @arg=41,@doubled=@doubled OUTPUT,@changed=@changed OUTPUT; SELECT @status AS Status,@doubled AS Doubled,@changed AS Changed",writer);
                await using var result=await cmd.ExecuteReaderAsync();
                Assert.True(await result.ReadAsync());Assert.Equal(42,result.GetInt32(0));
                Assert.True(await result.NextResultAsync());Assert.True(await result.ReadAsync());Assert.Equal(10,result.GetInt32(0));
                Assert.True(await result.NextResultAsync());Assert.True(await result.ReadAsync());
                Assert.Equal(7,result.GetInt32(0));Assert.Equal(82,result.GetInt32(1));Assert.Equal(10,result.GetInt32(2));
                Assert.False(await result.NextResultAsync());
            }
            async Task<CatalogDatabase> VerifyFormula(){
                var page=await client.DatabasesAsync();var current=Assert.Single(page.Items);
                var sqlDb=Assert.IsType<InProcessDatabaseAdapter>(host.Databases.Resolve("sales").Adapter).Database;
                using var dll=File.OpenRead(sqlDb.GetType().Assembly.Location);
                Assert.Equal(current.ArtifactHash,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(dll)));
                using var select=new SqlCommand("SELECT Total FROM dbo.Orders",reader);
                Assert.Equal(7,await select.ExecuteScalarAsync());
                var rows=await client.ReadRowsAsync(new("sales",orders.Id,ExpectedVersion:current.Version));
                var column=Assert.Single(rows.Columns!,c=>(c.DisplayName??c.Name)=="Total");
                Assert.Equal(7,Assert.Single(rows.Rows).Values.GetProperty(column.Name).GetInt32());
                Assert.Equal(271,Assert.Throws<SqlException>(()=>Execute("UPDATE dbo.Orders SET Total=42")).Number);
                return current;
            }
        }finally{
            if(liveBrowser is{HasExited:false}){
                liveBrowser.StandardInput.Close();
                try{await liveBrowser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));}
                catch(TimeoutException){liveBrowser.Kill(entireProcessTree:true);await liveBrowser.WaitForExitAsync();}
            }
        }
    });
    private static async Task<System.Diagnostics.Process?> OpenLiveTreeAsync(ManagerWebHost web){
        if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_GATEWAY_TREE_SCRIPT") is not{} script){return null;}
        var start=new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("SEAMLESS_TEST_NODE")??"node"){
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardErrorEncoding=global::System.Text.Encoding.UTF8,UseShellExecute=false,CreateNoWindow=true
        };
        start.ArgumentList.Add(script);
        var process=System.Diagnostics.Process.Start(start)!;
        try{
            await process.StandardInput.WriteLineAsync(web.Sessions.CreateLaunch().Url);
            Assert.Equal("ready",await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(50)));
            return process;
        }catch{if(!process.HasExited){process.Kill(true);}process.Dispose();throw;}
    }
    private const string ColumnCatalogStatement="""
        DECLARE @cols TABLE (
            TABLE_QUALIFIER sysname,TABLE_OWNER sysname,TABLE_NAME sysname,COLUMN_NAME sysname,
            DATA_TYPE smallint,TYPE_NAME sysname,PRECISION int,LENGTH int,SCALE smallint,RADIX smallint,
            NULLABLE smallint,REMARKS varchar(254),COLUMN_DEF nvarchar(4000),SQL_DATA_TYPE smallint,
            SQL_DATETIME_SUB smallint,CHAR_OCTET_LENGTH int,ORDINAL_POSITION int,IS_NULLABLE varchar(254),
            SS_IS_SPARSE smallint,SS_IS_COLUMN_SET smallint,SS_IS_COMPUTED smallint,SS_IS_IDENTITY smallint,
            SS_UDT_CATALOG_NAME sysname,SS_UDT_SCHEMA_NAME sysname,SS_UDT_ASSEMBLY_TYPE_NAME nvarchar(max),
            SS_XML_SCHEMACOLLECTION_CATALOG_NAME sysname,SS_XML_SCHEMACOLLECTION_SCHEMA_NAME sysname,
            SS_XML_SCHEMACOLLECTION_NAME sysname,SS_DATA_TYPE tinyint
        );
        INSERT INTO @cols EXEC sys.sp_columns_170 @table,N'dbo',N'sales',NULL,2,3;
        """;

    [Fact]
    public Task LargeProtectedTableCatalogRespectsBudgetAndDiscoveryPolicy()=>ManagementTransport.WithServerCertificate(async certificate=>{
        const int tableCount=16,viewCount=112,objectCount=tableCount+viewCount;
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var number=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        ColumnCatalog[] columnTypes=[
            new(0,"Id",number,true),
            new(1,"Caption",new(DatabaseTypeKind.String,true,MaximumLength:20,SqlTypeName:"nvarchar"),false),
            new(2,"Price",new(DatabaseTypeKind.Decimal,true,Precision:12,Scale:3,SqlTypeName:"decimal"),false),
            new(3,"ClockTime",new(DatabaseTypeKind.Time,true,Scale:0,SqlTypeName:"time"),false),
            new(4,"LocalTime",new(DatabaseTypeKind.DateTime,true,Scale:3,SqlTypeName:"datetime2"),false),
            new(5,"OffsetTime",new(DatabaseTypeKind.DateTimeOffset,true,Scale:7,SqlTypeName:"datetimeoffset"),false),
            new(6,"UnicodeBody",new(DatabaseTypeKind.String,true,MaximumLength:-1,SqlTypeName:"nvarchar"),false),
            new(7,"Body",new(DatabaseTypeKind.String,true,MaximumLength:-1,SqlTypeName:"varchar"),false),
            new(8,"Payload",new(DatabaseTypeKind.Binary,true,MaximumLength:-1,SqlTypeName:"varbinary"),false),
            new(9,"ShortBody",new(DatabaseTypeKind.String,true,MaximumLength:30,SqlTypeName:"varchar"),false),
            new(10,"ShortPayload",new(DatabaseTypeKind.Binary,true,MaximumLength:16,SqlTypeName:"varbinary"),false)
        ];
        var tables=Enumerable.Range(0,tableCount).Select(index=>new TableCatalog($"Catalog_{index:D3}",index==1?columnTypes:[new(0,"Id",number,false)],
            new($"PK_Catalog_{index:D3}",[new("Id",false)],1))).ToArray();
        var viewSchemas=Enumerable.Range(0,viewCount).Select(index=>new SchemaCatalog($"CatalogSchema_{index:D3}",[],
            [new ViewCatalog($"CatalogView_{index:D3}",[new(0,"Id",number,false)],null,
                $"CREATE VIEW CatalogSchema_{index:D3}.CatalogView_{index:D3} AS SELECT Id FROM dbo.Catalog_000")])).ToArray();
        var definition=new DatabaseCatalog("sales",[new SchemaCatalog("dbo",tables),..viewSchemas],"Japanese_CI_AS");
        var options=new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        var budget=new ResourceBudget(256L<<20,16L<<30);
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"db"),CreateCompiler(root),options,[definition],budget:budget);
        var adapter=host.Databases.Resolve("sales").Adapter;
        var all=adapter.GetTables().OrderBy(table=>table.TableName,StringComparer.Ordinal).ToArray();
        Assert.Equal(tableCount,all.Length);
        Assert.Equal(viewCount,host.Databases.Resolve("sales").Views.Count);
        var serverId=Guid.NewGuid();var databaseId=Guid.NewGuid();var roleId=Guid.NewGuid();
        var schemaIds=definition.Schemas.ToDictionary(schema=>schema.Name,_=>Guid.NewGuid(),StringComparer.Ordinal);
        var tableIds=all.ToDictionary(table=>table.StableObjectId!.Value,_=>Guid.NewGuid());
        var viewIds=viewSchemas.ToDictionary(schema=>(schema.Name,schema.Views.Single().Name),_=>Guid.NewGuid());
        var resources=all.Select(table=>new SecurityResource(tableIds[table.StableObjectId!.Value],schemaIds["dbo"],SecurityResourceKind.Table,table.TableName))
            .Concat(viewIds.Select(view=>new SecurityResource(view.Value,schemaIds[view.Key.Item1],SecurityResourceKind.View,view.Key.Item2))).ToArray();
        var denied=resources.Where((_,index)=>index%4==0).Select(resource=>resource.Id).ToHashSet();
        var expected=resources.Where(resource=>!denied.Contains(resource.Id)).Select(resource=>resource.Name).Order(StringComparer.Ordinal).ToArray();
        var visibleSchemaIds=resources.Where(resource=>!denied.Contains(resource.Id)).Select(resource=>resource.ParentId).ToHashSet();
        var expectedSchemas=schemaIds.Where(schema=>visibleSchemaIds.Contains(schema.Value)).Select(schema=>schema.Key).Order(StringComparer.Ordinal).ToArray();
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var subject=new SecuritySubjectId(issuer.Id,"catalog-reader");
        using var policy=new AuthorizationManager(new Seamless.Security.AuthorizationPolicySnapshot(1,
            [new(serverId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,serverId,SecurityResourceKind.Database,"sales"),
                ..schemaIds.Select(schema=>new SecurityResource(schema.Value,databaseId,SecurityResourceKind.Schema,schema.Key)),..resources],
            [new(roleId,"catalog-reader",[new(databaseId,SecurityPermission.Discover),
                ..denied.Select(id=>new PermissionRule(id,SecurityPermission.None,SecurityPermission.Discover))])],
            [new(subject,SecurityPrincipalKind.User,roleId)]));
        var inspected=0;
        var authorization=new HttpGatewayAuthorization(verifier,(identity,cancellation)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
        },name=>name=="sales"?databaseId:null,(target,id)=>{
            if(!ReferenceEquals(target,adapter)||!tableIds.TryGetValue(id,out var resource)){return null;}
            Interlocked.Increment(ref inspected);
            return resource;
        },(target,kind,schema,name)=>{
            if(!ReferenceEquals(target,adapter)||kind!=SecurityResourceKind.View||!viewIds.TryGetValue((schema,name),out var resource)){return null;}
            Interlocked.Increment(ref inspected);
            return resource;
        });
        var catalog=new Seamless.Management.Server.GatewayManagementCatalog(host.Transactions,authorization);
        var identity=await verifier.AuthenticateAsync(issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database"),CancellationToken.None);
        using(var session=policy.CreateSession(identity))
        using(var operation=session.BeginOperation(CancellationToken.None)){
            object Read(string name,object query)=>catalog.Read(new(Guid.NewGuid(),name,null,"",Seamless.Management.ManagementJson.Element(query)),operation);
            var databases=Assert.IsType<Seamless.Management.CatalogPage<Seamless.Management.CatalogDatabase>>(Read("catalogDatabases",new{}));
            var db=Assert.Single(databases.Items);
            Assert.Equal("sales",db.Name);
            var listed=Assert.IsType<Seamless.Management.CatalogPage<Seamless.Management.CatalogObject>>(Read("catalogObjects",new Seamless.Management.CatalogRequest(db.Id,databases.VersionToken,Kind:"Table")));
            Assert.Equal(all.Where(item=>!denied.Contains(tableIds[item.StableObjectId!.Value])).Select(item=>item.TableName).Order(),listed.Items.Select(item=>item.Name).Order());
            var details=Assert.IsType<Seamless.Management.CatalogObjectDetails>(Read("catalogPublishedDetails",new Seamless.Management.CatalogRequest(db.Id,databases.VersionToken,ObjectId:listed.Items.First().Id)));
            Assert.Equal(db.ArtifactHash,details.Source.ArtifactHash);
            Assert.NotEmpty(details.Columns);
            var schemas=Assert.IsType<CatalogPage<CatalogSchema>>(Read("catalogSchemas",new CatalogRequest(db.Id,databases.VersionToken)));
            Assert.Equal(expectedSchemas.Take(100),schemas.Items.Select(item=>item.Name));
            Assert.Equal("Permission",Assert.Throws<ManagementException>(()=>Read("readRows",new TableRowsRequest(db.Name,listed.Items.First().Id))).Code);
        }
        using var server=TdsServer.CreateAuthenticated(0,new(host.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        server.Start();
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancel=limit.Token;
        var pin=Path.Combine(root,"catalog.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert),cancel);
        try{
            var builder=new SqlConnectionStringBuilder{DataSource=$"tcp:127.0.0.1,{server.Port}",InitialCatalog="sales",
                Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,ConnectTimeout=5,ConnectRetryCount=0};
            builder["Server Certificate"]=pin;
            await using var client=new SqlConnection(builder.ConnectionString){
                AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")
            };
            await client.OpenAsync(cancel);
            using var command=CatalogCommand(client);
            Volatile.Write(ref inspected,0);
            using(var held=budget.ReserveMemory(budget.AvailableMemoryBytes-8192)){
                var error=await Assert.ThrowsAsync<SqlException>(async()=>{
                    await using var unexpected=await command.ExecuteReaderAsync(cancel);
                    await unexpected.ReadAsync(cancel);
                });
                Assert.Equal(50000,error.Number);
                Assert.Contains("Resource limit exceeded: Memory",error.Message);
                Assert.InRange(Volatile.Read(ref inspected),1,objectCount-1);
            }
            Volatile.Write(ref inspected,0);
            await AssertCatalog(command);
            Assert.Equal(objectCount,Volatile.Read(ref inspected));
            using(var fields=new SqlCommand(ColumnCatalogStatement+"SELECT COLUMN_NAME,PRECISION,SCALE,CHAR_OCTET_LENGTH,DATA_TYPE,LENGTH,TYPE_NAME,SS_IS_IDENTITY FROM @cols ORDER BY ORDINAL_POSITION",client)){
                fields.Parameters.Add("@table",SqlDbType.NVarChar,128).Value="Catalog_001";
                await using var rows=await fields.ExecuteReaderAsync(cancel);
                (string Name,int Size,short? Scale,int? Octets,short Type)[] expectedFields=[
                    ("Id",10,null,null,4),("Caption",20,null,40,-9),("Price",12,3,null,3),
                    ("ClockTime",8,0,null,-154),("LocalTime",23,3,null,93),("OffsetTime",34,7,null,-155),
                    ("UnicodeBody",0,null,0,-9),("Body",0,null,0,12),("Payload",0,null,0,-3),
                    ("ShortBody",30,null,30,12),("ShortPayload",16,null,16,-3)
                ];
                foreach(var (name,size,scale,octets,type) in expectedFields){
                    Assert.True(await rows.ReadAsync(cancel));
                    Assert.Equal(name,rows.GetString(0));
                    Assert.Equal<int?>(size,rows.IsDBNull(1)?null:rows.GetInt32(1));
                    Assert.Equal(scale,rows.IsDBNull(2)?null:rows.GetInt16(2));
                    Assert.Equal(octets,rows.IsDBNull(3)?null:rows.GetInt32(3));
                    Assert.Equal(type,rows.GetInt16(4));
                    if(octets.HasValue){Assert.Equal(octets.Value,rows.GetInt32(5));}
                    if(name=="Id"){
                        Assert.Equal("int identity",rows.GetString(6));
                        Assert.Equal(1,rows.GetInt16(7));
                    }
                    if(name=="Price"){
                        Assert.Equal("decimal",rows.GetString(6));
                        Assert.Equal(0,rows.GetInt16(7));
                    }
                }
                Assert.False(await rows.ReadAsync(cancel));
            }
            using var schemas=new SqlCommand("SELECT name,schema_id FROM sys.schemas",client);
            Volatile.Write(ref inspected,0);
            using(var held=budget.ReserveMemory(budget.AvailableMemoryBytes-8192)){
                var error=await Assert.ThrowsAsync<SqlException>(async()=>{
                    await using var rows=await schemas.ExecuteReaderAsync(cancel);
                    while(await rows.ReadAsync(cancel)){}
                });
                Assert.Equal(50000,error.Number);
                Assert.Contains("Resource limit exceeded: Memory",error.Message);
                Assert.InRange(Volatile.Read(ref inspected),1,objectCount-1);
            }
            using(var held=budget.ReserveMemory(budget.AvailableMemoryBytes-16384)){
                using var first=new SqlCommand("SELECT TOP (1) name FROM sys.schemas",client);
                var firstSchema=Assert.IsType<string>(await first.ExecuteScalarAsync(cancel));
                Assert.Contains(firstSchema,expectedSchemas);
                var observedSchemas=new Dictionary<string,int>(StringComparer.Ordinal);
                await using(var rows=await schemas.ExecuteReaderAsync(cancel)){
                    while(await rows.ReadAsync(cancel)){observedSchemas.Add(rows.GetString(0),rows.GetInt32(1));}
                }
                Assert.Equal(expectedSchemas,observedSchemas.Keys.Order(StringComparer.Ordinal));
                Assert.Equal(observedSchemas.Count,observedSchemas.Values.Distinct().Count());
            }
            var connections=Channel.CreateUnbounded<(CatalogWriteGate Gate,Action Abort,Task Completed,CancellationToken Closed)>();
            CancellationToken operationToken=default;
            var engine=new SqlExecutionEngine(host.Databases);
            var protectedAccess=new TdsProtectedAccess(authorization,(identity,_)=>
                ValueTask.FromResult<IAuthorizationSession>(new ObservedCatalogSession(policy.CreateSession(identity),token=>operationToken=token)));
            await using var gatedServer=new KestrelTcpHost(new(IPAddress.Loopback,0),async connection=>{
                var gate=new CatalogWriteGate(connection.Transport.Output);
                var completed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                connections.Writer.TryWrite((gate,()=>connection.Abort(),completed.Task,connection.ConnectionClosed));
                try{
                    await new TdsSession(1,adapter,engine){Protection=protectedAccess}.ProcessConnectionAsync(
                        connection.Transport.Input,gate,connection.ConnectionClosed,TimeSpan.FromSeconds(10),TimeSpan.FromSeconds(10));
                }catch(OperationCanceledException)when(connection.ConnectionClosed.IsCancellationRequested){}
                catch(IOException)when(connection.ConnectionClosed.IsCancellationRequested){}
                finally{completed.TrySetResult();}
            },certificate);
            await gatedServer.StartAsync(cancel);
            await using var gatedClient=GatedClient(gatedServer.Port);
            await gatedClient.OpenAsync(cancel);
            var (writeGate,abort,disconnected,_)=await connections.Reader.ReadAsync(cancel);
            using var interrupted=CatalogCommand(gatedClient);
            var memoryBefore=budget.MemoryBytes;
            var paused=writeGate.PauseNextRow();
            var interruptedRead=ReadInterruptedCatalog(interrupted);
            await paused.WaitAsync(cancel);
            Assert.True(budget.MemoryBytes-memoryBefore>=24*1024);
            var attention=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using(var cancellation=operationToken.Register(()=>attention.TrySetResult())){
                interrupted.Cancel();
                await attention.Task.WaitAsync(cancel);
            }
            writeGate.Resume();
            var cancelled=await interruptedRead.WaitAsync(cancel);
            Assert.True(cancelled is SqlException or OperationCanceledException,cancelled?.Message);
            using(var held=budget.ReserveMemory(budget.AvailableMemoryBytes-32768)){
                await AssertCatalog(interrupted);
            }

            paused=writeGate.PauseNextRow();
            interruptedRead=ReadInterruptedCatalog(interrupted);
            await paused.WaitAsync(cancel);
            abort();
            await disconnected.WaitAsync(cancel);
            Assert.IsType<SqlException>(await interruptedRead.WaitAsync(cancel));
            using(var held=budget.ReserveMemory(budget.AvailableMemoryBytes-32768)){
                await AssertCatalog(command);
            }

            using var relay=new TcpListener(IPAddress.Loopback,0);
            relay.Start();
            using var upstream=new TcpClient();
            await upstream.ConnectAsync(IPAddress.Loopback,gatedServer.Port,cancel);
            await using var resetClient=GatedClient(((IPEndPoint)relay.LocalEndpoint).Port);
            var opening=resetClient.OpenAsync(cancel);
            using var downstream=await relay.AcceptTcpClientAsync(cancel);
            var forwarded=Task.WhenAll(Forward(downstream,upstream),Forward(upstream,downstream));
            try{
                await opening;
                var reset=await connections.Reader.ReadAsync(cancel);
                using var resetCommand=CatalogCommand(resetClient);
                var blocked=reset.Gate.PauseNextRow();
                var resetRead=ReadInterruptedCatalog(resetCommand);
                await blocked.WaitAsync(cancel);
                Assert.True(budget.MemoryBytes-memoryBefore>=24*1024);
                upstream.LingerState=new LingerOption(true,0);
                upstream.Client.Dispose();
                downstream.Dispose();
                await reset.Completed.WaitAsync(TimeSpan.FromSeconds(5),cancel);
                Assert.True(reset.Closed.IsCancellationRequested);
                Assert.IsType<SqlException>(await resetRead.WaitAsync(cancel));
                using var held=budget.ReserveMemory(budget.AvailableMemoryBytes-32768);
                await AssertCatalog(command);
            }finally{
                upstream.Dispose();
                downstream.Dispose();
                try{await forwarded;}catch(IOException){}catch(ObjectDisposedException){}
            }

            SqlConnection GatedClient(int port){
                var settings=new SqlConnectionStringBuilder(builder.ConnectionString){DataSource=$"tcp:127.0.0.1,{port}"};
                return new(settings.ConnectionString){
                    AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")
                };
            }
            async Task Forward(TcpClient from,TcpClient to)=>await from.GetStream().CopyToAsync(to.GetStream(),cancel);
            async Task<Exception?> ReadInterruptedCatalog(SqlCommand query)=>await Record.ExceptionAsync(async()=>{
                await using var rows=await query.ExecuteReaderAsync(cancel);
                while(await rows.ReadAsync(cancel)){}
            });
            static SqlCommand CatalogCommand(SqlConnection connection){
                var query=new SqlCommand("sys.sp_tables",connection){CommandType=CommandType.StoredProcedure};
                query.Parameters.Add("@table_name",SqlDbType.NVarChar,128).Value="Catalog%";
                query.Parameters.Add("@table_owner",SqlDbType.NVarChar,128).Value=DBNull.Value;
                query.Parameters.Add("@table_qualifier",SqlDbType.NVarChar,128).Value="sales";
                query.Parameters.Add("@table_type",SqlDbType.NVarChar,128).Value="TABLE,VIEW";
                return query;
            }
            async Task AssertCatalog(SqlCommand query){
                var names=new List<string>();
                await using var rows=await query.ExecuteReaderAsync(cancel);
                var name=rows.GetOrdinal("TABLE_NAME");
                while(await rows.ReadAsync(cancel)){names.Add(rows.GetString(name));}
                Assert.Equal(expected,names.Order(StringComparer.Ordinal));
            }
        }finally{File.Delete(pin);}
    },includeLoopbackAddress:true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TransactionUsesStartPolicyAndReleasesWritesOnRollbackDisconnectAndDisable(bool versioned)=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var compiler=CreateCompiler(root);
        var number=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var wide=new DatabaseType(DatabaseTypeKind.Int64,true,SqlTypeName:"bigint");
        var label=new DatabaseType(DatabaseTypeKind.String,true,MaximumLength:20,SqlTypeName:"nvarchar");
        RoutineCatalog Procedure(string name,string body,bool mutation=true)=>new("dbo",name,RoutineKind.StoredProcedure,null,[new(1,"@id",number,false)],[],
            $"CREATE PROCEDURE dbo.{name} @id int AS {body}",mutation,mutation?0:2,0);
        var definition=new DatabaseCatalog("sales",[new("dbo",[new TableCatalog("Rows",[new(0,"Id",number,false)],new("PK_Rows",[new("Id",false)],1))],[],
            [Procedure("AddRow","INSERT INTO dbo.Rows VALUES (@id);"),Procedure("MoveRow","UPDATE dbo.Rows SET Id=9 WHERE Id=@id;"),
                Procedure("RemoveRow","DELETE FROM dbo.Rows WHERE Id=@id;"),
                Procedure("AddPair","BEGIN INSERT INTO dbo.Rows VALUES (@id); INSERT INTO dbo.Rows VALUES (@id+1); END"),
                Procedure("FailPair","INSERT INTO dbo.Rows VALUES (@id); INSERT INTO dbo.Rows VALUES (1);"),
                Procedure("DeleteAfterInsert","INSERT INTO dbo.Rows VALUES (@id); DELETE FROM dbo.Rows WHERE Id=1;"),
                Procedure("ReadMutateRead","SELECT COUNT(*) FROM dbo.Rows; INSERT INTO dbo.Rows VALUES (@id); SELECT Id FROM dbo.Rows WHERE Id=@id;"),
                Procedure("FailMixed","INSERT INTO dbo.Rows VALUES (@id); SELECT Id FROM dbo.Rows WHERE Id=@id; INSERT INTO dbo.Rows VALUES (1);"),
                Procedure("SpoolMixed","INSERT INTO dbo.Rows VALUES (@id); SELECT Id FROM dbo.Rows WHERE Id=@id; SELECT REPLICATE(CAST(N'x' AS nvarchar(max)),65536);"),
                Procedure("StreamMixed","INSERT INTO dbo.Rows VALUES (@id); SELECT Id FROM dbo.Rows WHERE Id=@id; SELECT REPLICATE(CAST(N'x' AS nvarchar(max)),4194304);"),
                Procedure("UnsupportedPair","INSERT INTO dbo.Rows VALUES (@id); PRINT @id;"),
                Procedure("ReadTwice","SELECT Id FROM dbo.Rows WHERE Id=@id; SELECT COUNT(*) FROM dbo.Rows;",mutation:false),
                Procedure("ReadFault","SELECT Id FROM dbo.Rows WHERE Id=@id; SELECT 1/(Id-@id) FROM dbo.Rows WHERE Id=@id;",mutation:false),
                new("dbo","SetOutputs",RoutineKind.StoredProcedure,null,[new(1,"@id",number,false),new(2,"@total",wide,true),new(3,"@label",label,true)],[],
                    "CREATE PROCEDURE dbo.SetOutputs @id int, @total bigint OUTPUT, @label nvarchar(20) OUTPUT AS BEGIN SET @total=@total+(SELECT COUNT(*) FROM dbo.Rows); SET @label=CASE WHEN @id=2 THEN N'集計' ELSE NULL END; END",false,0,1),
                MixedOutput("WriteOutput","SET @work=@id+1; INSERT INTO dbo.Rows VALUES (@work); SELECT Id FROM dbo.Rows WHERE Id=@work; SET @work=@work+100;"),
                MixedOutput("FailOutput","SET @work=@id+1; INSERT INTO dbo.Rows VALUES (@work); SELECT Id FROM dbo.Rows WHERE Id=@work; SET @work=1/(@id-@id);"),
                MixedOutput("ReadOutput","SELECT @work AS BeforeValue; SET @work=@id+1; SELECT @work AS AfterValue;",mutation:false),
                MixedOutput("ReturnStatus","SELECT @id AS FirstValue; SET @work=@id+1; SELECT @work AS SecondValue; RETURN @work+1; SELECT -1 AS Unreachable;",mutation:false)])],"Japanese_CI_AS");
        RoutineCatalog MixedOutput(string name,string body,bool mutation=true)=>new("dbo",name,RoutineKind.StoredProcedure,null,
            [new(1,"@id",number,false),new(2,"@work",number,true)],[],$"CREATE PROCEDURE dbo.{name} @id int, @work int OUTPUT AS BEGIN {body} END",mutation,0,1);
        var options=new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        if(versioned){
            options=options with{TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Optimistic,
                TransactionHistory=new(){MaxRetainedMemoryBytes=1<<20,MaxRetainedStorageBytes=8<<20,MaxMetadataBytes=2<<20,MaintenanceReserveMemoryBytes=64<<10,
                    MaintenanceReserveStorageBytes=1<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(5)}};
        }
        var budget=new ResourceBudget(256L<<20,16L<<30);
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"db"),compiler,options,[definition],budget:budget);
        var adapter=(InProcessDatabaseAdapter)host.Databases.Resolve("sales").Adapter;
        var table=Assert.Single(adapter.GetTables());
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var serverId=Guid.NewGuid();var databaseId=Guid.NewGuid();var schemaId=Guid.NewGuid();var tableId=Guid.NewGuid();
        var procedures=definition.Schemas[0].Routines.ToDictionary(routine=>routine.Name,_=>Guid.NewGuid(),StringComparer.Ordinal);
        var writerRole=Guid.NewGuid();var observerRole=Guid.NewGuid();
        var writer=new SecuritySubjectId(issuer.Id,"writer");var observer=new SecuritySubjectId(issuer.Id,"observer");
        var clock=new AuthorizationClock();
        using var policy=new AuthorizationManager(Policy(1,true),time:clock,limits:new(){MaximumTransactionDuration=TimeSpan.FromSeconds(10)});
        var access=new HttpGatewayAuthorization(verifier,(identity,cancellation)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
        },name=>name=="sales"?databaseId:null,(target,id)=>ReferenceEquals(target,adapter)&&id==table.StableObjectId?tableId:null,
            (target,kind,schema,name)=>ReferenceEquals(target,adapter)&&kind==SecurityResourceKind.Procedure&&schema=="dbo"&&procedures.TryGetValue(name,out var id)?id:(Guid?)null);
        var pendingWrites=new FrameBufferQuota(32L<<20);
        using var server=TdsServer.CreateAuthenticated(new(){TdsPort=0,TdsPacketWriteTimeout=TimeSpan.FromSeconds(3)},new(host.Databases),
            new(certificate,access,(identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity))),
            null,null,pendingWrites,null,null);
        server.Start();
        var pin=Path.Combine(root,"tds.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        try{
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(55));var cancel=limit.Token;
            await using var client=Connect(server.Port,writer);
            await using var reader=Connect(server.Port,observer);
            await client.OpenAsync(cancel);await reader.OpenAsync(cancel);

            const string routines="EXEC sys.sp_stored_procedures @sp_name=N'AddRow', @sp_owner=N'dbo', @sp_qualifier=N'sales'";
            using(var discover=new SqlCommand(routines,client))
            await using(var result=await discover.ExecuteReaderAsync(cancel)){
                Assert.True(await result.ReadAsync(cancel));
                Assert.Equal("AddRow;1",result.GetString(result.GetOrdinal("PROCEDURE_NAME")));
                Assert.False(await result.ReadAsync(cancel));
            }
            using(var discover=new SqlCommand(routines,reader))
            await using(var result=await discover.ExecuteReaderAsync(cancel)){
                Assert.False(await result.ReadAsync(cancel));
            }
            const string routineColumns="EXEC sys.sp_sproc_columns_100 N'AddRow;1',N'dbo',N'sales',N'@id',3";
            using(var describe=new SqlCommand(routineColumns,client))
            await using(var result=await describe.ExecuteReaderAsync(cancel)){
                Assert.True(await result.ReadAsync(cancel));
                Assert.Equal("@id",result.GetString(result.GetOrdinal("COLUMN_NAME")));
                Assert.Equal((short)4,result.GetInt16(result.GetOrdinal("DATA_TYPE")));
                Assert.False(await result.ReadAsync(cancel));
            }
            using(var describe=new SqlCommand(routineColumns,reader))
            await using(var result=await describe.ExecuteReaderAsync(cancel)){
                Assert.False(await result.ReadAsync(cancel));
            }
            const string routineSource="USE [sales]; EXEC sp_helptext N'sales.dbo.AddRow'";
            using(var describe=new SqlCommand(routineSource,client)){
                Assert.Contains("CREATE PROCEDURE dbo.AddRow",(string)(await describe.ExecuteScalarAsync(cancel))!,StringComparison.Ordinal);
            }
            using(var describe=new SqlCommand(routineSource,reader)){
                Assert.Equal(15197,(await Assert.ThrowsAsync<SqlException>(()=>describe.ExecuteScalarAsync(cancel))).Number);
            }
            using(var invoke=new SqlCommand("dbo.ReturnStatus",client){CommandType=CommandType.StoredProcedure}){
                invoke.Parameters.Add("@id",SqlDbType.Int).Value=5;
                var output=invoke.Parameters.Add("@work",SqlDbType.Int);
                output.Direction=ParameterDirection.InputOutput;
                output.Value=0;
                var status=invoke.Parameters.Add("@RETURN_VALUE",SqlDbType.Int);
                status.Direction=ParameterDirection.ReturnValue;
                await using(var result=await invoke.ExecuteReaderAsync(cancel)){
                    Assert.True(await result.ReadAsync(cancel));
                    Assert.Equal(5,result.GetInt32(0));
                    Assert.True(await result.NextResultAsync(cancel));
                    Assert.True(await result.ReadAsync(cancel));
                    Assert.Equal(6,result.GetInt32(0));
                    Assert.False(await result.NextResultAsync(cancel));
                }
                Assert.Equal(6,output.Value);
                Assert.Equal(7,status.Value);
            }
            using(var invoke=new SqlCommand("DECLARE @status int, @work int=0; EXEC @status=dbo.ReturnStatus @id=5,@work=@work OUTPUT; SELECT @status AS Status,@work AS Work",client))
            await using(var result=await invoke.ExecuteReaderAsync(cancel)){
                Assert.True(await result.NextResultAsync(cancel));
                Assert.True(await result.NextResultAsync(cancel));
                Assert.True(await result.ReadAsync(cancel));
                Assert.Equal(7,result.GetInt32(0));
                Assert.Equal(6,result.GetInt32(1));
                Assert.False(await result.NextResultAsync(cancel));
            }
            using(var invoke=new SqlCommand("EXEC @status=dbo.ReturnStatus @id=5,@work=@work OUTPUT",client)){
                var status=invoke.Parameters.Add("@status",SqlDbType.Int);
                status.Direction=ParameterDirection.Output;
                var output=invoke.Parameters.Add("@work",SqlDbType.Int);
                output.Direction=ParameterDirection.InputOutput;
                output.Value=0;
                await invoke.ExecuteNonQueryAsync(cancel);
                Assert.Equal(7,status.Value);
                Assert.Equal(6,output.Value);
            }

            // SqlClientの取引管理要求と、SQL文のセーブポイントを同じ認可リースで実行する。
            await using(var tx=(SqlTransaction)await client.BeginTransactionAsync(cancel)){
                using var insert=new SqlCommand("INSERT INTO dbo.Rows VALUES (@id)",client,tx);
                var id=insert.Parameters.Add("@id",SqlDbType.Int);
                id.Value=1;insert.Prepare();
                Assert.Equal(1,await insert.ExecuteNonQueryAsync(cancel));
                using(var dynamicRead=new SqlCommand("EXEC N'SELECT COUNT(*) FROM dbo.Rows'",client,tx)){
                    Assert.Equal(1,await dynamicRead.ExecuteScalarAsync(cancel));
                }
                await AssertMetadata(client,tx);
                await Sql(client,"SAVE TRANSACTION before_extra",tx);
                await Sql(client,"INSERT INTO dbo.Rows VALUES (99)",tx);
                await Sql(client,"ROLLBACK TRANSACTION before_extra",tx);
                policy.PublishPolicy(Policy(2,false));
                Assert.Equal(1,await Sql(client,"EXEC dbo.AddRow @id=2",tx));
                await tx.CommitAsync(cancel);
                insert.Transaction=null;
                id.Value=3;
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>insert.ExecuteNonQueryAsync(cancel))).Number);
            }
            Assert.Equal(2,await Count(reader));
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Sql(client,"EXEC(N'INSERT INTO dbo.Rows VALUES (77)')"))).Number);
            await AssertOutputs(client,reader);
            await AssertReadTwice(client,2,2);
            Assert.Equal(8134,(await Assert.ThrowsAsync<SqlException>(()=>Sql(client,"EXEC dbo.ReadFault @id=2"))).Number);
            await AssertReadTwice(client,2,2);
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Sql(client,"EXEC dbo.AddRow @id=3"))).Number);
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Sql(reader,"EXEC dbo.AddRow @id=3"))).Number);
            await AssertMetadata(reader);
            await AssertColumnMetadataBudget(client);
            await AssertTableAndKeyMetadataBudget(client);
            Assert.Equal(2,await Count(reader));
            await using(var tx=(SqlTransaction)await client.BeginTransactionAsync(cancel)){
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Sql(client,"INSERT INTO dbo.Rows VALUES (3)",tx))).Number);
                await tx.RollbackAsync(cancel);
            }
            policy.PublishPolicy(Policy(3,true));
            await Sql(client,"BEGIN TRANSACTION");
            using(var insert=new SqlCommand("dbo.AddRow",client){CommandType=CommandType.StoredProcedure}){
                insert.Parameters.Add("@id",SqlDbType.Int).Value=3;
                Assert.Equal(1,await insert.ExecuteNonQueryAsync(cancel));
            }
            await Sql(client,"ROLLBACK TRANSACTION");
            await AssertRolledBack(reader,3);
            Assert.Equal(1,await Sql(client,"EXEC dbo.AddRow @id=8"));
            Assert.Equal(3,await Count(reader));
            Assert.Equal(1,await Sql(client,"EXEC dbo.MoveRow @id=8"));
            Assert.Equal(0,await Sql(client,"EXEC dbo.RemoveRow @id=8"));
            Assert.Equal(1,await Sql(client,"EXEC dbo.RemoveRow @id=9"));
            Assert.Equal(2,await Count(reader));

            Assert.Equal(2,await Sql(client,"EXEC dbo.AddPair @id=10"));
            Assert.Equal(4,await Count(reader));
            Assert.Equal(2,await Sql(reader,"DELETE FROM dbo.Rows WHERE Id IN (10,11)"));
            Assert.Equal(2627,(await Assert.ThrowsAsync<SqlException>(()=>Sql(client,"EXEC dbo.FailPair @id=12"))).Number);
            await AssertRolledBack(reader,12);
            await using(var tx=(SqlTransaction)await client.BeginTransactionAsync(cancel)){
                Assert.Equal(1,await Sql(client,"INSERT INTO dbo.Rows VALUES (13)",tx));
                await AssertReadTwice(client,13,3,tx);
                using var fail=new SqlCommand("dbo.FailPair",client,tx){CommandType=CommandType.StoredProcedure};
                fail.Parameters.Add("@id",SqlDbType.Int).Value=14;
                Assert.Equal(2627,(await Assert.ThrowsAsync<SqlException>(()=>fail.ExecuteNonQueryAsync(cancel))).Number);
                Assert.Equal(1,await Sql(client,"INSERT INTO dbo.Rows VALUES (15)",tx));
                await tx.CommitAsync(cancel);
            }
            await AssertRolledBack(reader,14);
            Assert.Equal(2,await Sql(reader,"DELETE FROM dbo.Rows WHERE Id IN (13,15)"));
            await AssertMixed(client,16,2);
            Assert.Equal(3,await Count(reader));
            Assert.Equal(1,await Sql(reader,"DELETE FROM dbo.Rows WHERE Id=16"));
            using(var failing=new SqlCommand("EXEC dbo.FailMixed @id=16",client)){
                Assert.Equal(2627,(await Assert.ThrowsAsync<SqlException>(()=>failing.ExecuteReaderAsync(cancel))).Number);
            }
            await AssertRolledBack(reader,16);
            await using(var tx=(SqlTransaction)await client.BeginTransactionAsync(cancel)){
                await AssertMixed(client,16,2,tx);
                using var failing=new SqlCommand("EXEC dbo.FailMixed @id=18",client,tx);
                Assert.Equal(2627,(await Assert.ThrowsAsync<SqlException>(()=>failing.ExecuteReaderAsync(cancel))).Number);
                Assert.Equal(1,await Sql(client,"INSERT INTO dbo.Rows VALUES (19)",tx));
                await tx.CommitAsync(cancel);
            }
            await AssertRolledBack(reader,18);
            Assert.Equal(2,await Sql(reader,"DELETE FROM dbo.Rows WHERE Id IN (16,19)"));
            Assert.Equal(2,await Count(client));
            var procedureSpool=Path.Combine(root,"db","transactions","query-spool");
            Assert.True(Directory.Exists(procedureSpool));
            Assert.Empty(Directory.EnumerateFileSystemEntries(procedureSpool,"scope-*"));
            using(var storage=budget.ReserveTemporaryStorage(budget.TemporaryStorageLimitBytes-budget.TemporaryStorageBytes-(16<<10))){
                using var limited=new SqlCommand("EXEC dbo.SpoolMixed @id=20",client);
                var failure=await Assert.ThrowsAsync<SqlException>(()=>limited.ExecuteReaderAsync(cancel));
                Assert.Contains("Resource limit exceeded: TemporaryStorage",failure.Message);
                Assert.Equal(2,await Count(client));
                Assert.Empty(Directory.EnumerateFileSystemEntries(procedureSpool,"scope-*"));
                await using var tx=(SqlTransaction)await client.BeginTransactionAsync(cancel);
                limited.Transaction=tx;
                var inside=await Assert.ThrowsAsync<SqlException>(()=>limited.ExecuteReaderAsync(cancel));
                Assert.Contains("Resource limit exceeded: TemporaryStorage",inside.Message);
                using var inspect=new SqlCommand("SELECT Id FROM dbo.Rows WHERE Id=20",client,tx);
                Assert.Null(await inspect.ExecuteScalarAsync(cancel));
                await tx.RollbackAsync(cancel);
            }
            await AssertRolledBack(reader,20);
            using(var retry=new SqlCommand("EXEC dbo.SpoolMixed @id=20",client)){
                using var results=await retry.ExecuteReaderAsync(cancel);
                Assert.True(await results.ReadAsync(cancel));
                Assert.Equal(20,results.GetInt32(0));
                Assert.True(await results.NextResultAsync(cancel));
                Assert.True(await results.ReadAsync(cancel));
                Assert.Equal(new string('x',65536),results.GetString(0));
                Assert.False(await results.NextResultAsync(cancel));
            }
            Assert.Equal(1,await Sql(client,"DELETE FROM dbo.Rows WHERE Id=20"));
            Assert.Empty(Directory.EnumerateFileSystemEntries(procedureSpool,"scope-*"));
            await AssertResultSendStops(procedureSpool,disconnect:true);
            await AssertResultSendStops(procedureSpool,disconnect:false);
            await AssertMixedOutputs();
            Assert.Equal(40515,(await Assert.ThrowsAsync<SqlException>(()=>Sql(client,"EXEC dbo.UnsupportedPair @id=16"))).Number);
            await AssertRolledBack(reader,16);
            policy.PublishPolicy(Policy(4,true,delete:false));
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Sql(client,"EXEC dbo.DeleteAfterInsert @id=17"))).Number);
            await AssertRolledBack(reader,17);
            Assert.Equal(2,await Count(reader));

            using(var text=new SqlCommand("SELECT @value",reader)){
                const string value="'; DELETE FROM dbo.Rows; --";
                var input=text.Parameters.Add("@value",SqlDbType.NVarChar,80);
                input.Value=value;
                Assert.Equal(value,await text.ExecuteScalarAsync(cancel));
                input.Value=DBNull.Value;
                Assert.Equal(DBNull.Value,await text.ExecuteScalarAsync(cancel));
            }
            using(var unsupported=new SqlCommand("dbo.unknown",reader){CommandType=CommandType.StoredProcedure}){
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>unsupported.ExecuteNonQueryAsync(cancel))).Number);
            }
            // 明示の準備と破棄を通し、破棄後に同じハンドルが再利用できないことを確認する。
            using(var prepare=new SqlCommand("sp_prepare",reader){CommandType=CommandType.StoredProcedure}){
                var handle=prepare.Parameters.Add("@handle",SqlDbType.Int);
                handle.Direction=ParameterDirection.Output;
                prepare.Parameters.Add("@params",SqlDbType.NVarChar,80).Value="@value int";
                prepare.Parameters.Add("@stmt",SqlDbType.NVarChar,80).Value="SELECT @value";
                prepare.Parameters.Add("@options",SqlDbType.Int).Value=0;
                await prepare.ExecuteNonQueryAsync(cancel);
                var preparedHandle=Assert.IsType<int>(handle.Value);
                using var execute=new SqlCommand("sp_execute",reader){CommandType=CommandType.StoredProcedure};
                execute.Parameters.Add("@handle",SqlDbType.Int).Value=preparedHandle;
                execute.Parameters.Add("@value",SqlDbType.Int).Value=37;
                Assert.Equal(37,await execute.ExecuteScalarAsync(cancel));
                using(var release=new SqlCommand("sp_unprepare",reader){CommandType=CommandType.StoredProcedure}){
                    release.Parameters.Add("@handle",SqlDbType.Int).Value=preparedHandle;
                    await release.ExecuteNonQueryAsync(cancel);
                }
                Assert.Equal(8179,(await Assert.ThrowsAsync<SqlException>(()=>execute.ExecuteScalarAsync(cancel))).Number);
            }

            // プロキシのサーバー側TCPを先に閉じ、SqlClientの取消要求を経由しない切断を再現する。
            using(var relay=new TcpListener(IPAddress.Loopback,0)){
                relay.Start();
                using var upstream=new TcpClient();await upstream.ConnectAsync(IPAddress.Loopback,server.Port,cancel);
                await using var cut=Connect(((IPEndPoint)relay.LocalEndpoint).Port,writer);
                var opening=cut.OpenAsync(cancel);
                using var downstream=await relay.AcceptTcpClientAsync(cancel);
                var forwarded=Task.WhenAll(downstream.GetStream().CopyToAsync(upstream.GetStream(),cancel),upstream.GetStream().CopyToAsync(downstream.GetStream(),cancel));
                try{
                    await opening;
                    await using var tx=(SqlTransaction)await cut.BeginTransactionAsync(cancel);
                    await Sql(cut,"INSERT INTO dbo.Rows VALUES (4)",tx);
                    upstream.Dispose();downstream.Dispose();
                    await AssertRolledBack(reader,4);
                }finally{
                    upstream.Dispose();downstream.Dispose();
                    try{await forwarded;}catch(IOException){}catch(ObjectDisposedException){}
                }
            }

            // 操作者が無効化された時点で、本人が確定や切断を送る前に書き込みを解放する。
            await using(var tx=(SqlTransaction)await client.BeginTransactionAsync(cancel)){
                await Sql(client,"INSERT INTO dbo.Rows VALUES (5)",tx);
                policy.SetDisabled(writer,true);
                await AssertRolledBack(reader,5);
                var rejected=await Record.ExceptionAsync(()=>tx.CommitAsync(cancel));
                Assert.True(rejected is SqlException or InvalidOperationException,rejected?.Message);
            }
            policy.SetDisabled(writer,false);

            // 期限切れの取引も、次の要求を待たずにロールバックする。
            await using var expires=Connect(server.Port,writer);await expires.OpenAsync(cancel);
            await using(var tx=(SqlTransaction)await expires.BeginTransactionAsync(cancel)){
                await Sql(expires,"INSERT INTO dbo.Rows VALUES (6)",tx);
                await AssertRolledBack(reader,6);
            }
            Assert.Equal(2,await Count(reader));

            // 取引期限内ならサインイン期限切れ後も開始済み取引を確定できる。
            await using var shortSignIn=Connect(server.Port,writer,TimeSpan.FromMinutes(2));
            await shortSignIn.OpenAsync(cancel);
            clock.Freeze();
            clock.Advance(TimeSpan.FromSeconds(114));
            await using(var tx=(SqlTransaction)await shortSignIn.BeginTransactionAsync(cancel)){
                await Sql(shortSignIn,"INSERT INTO dbo.Rows VALUES (7)",tx);
                clock.Advance(TimeSpan.FromSeconds(8));
                await tx.CommitAsync(cancel);
            }
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>Count(shortSignIn))).Number);
            Assert.Equal(3,await Count(reader));

            SqlConnection Connect(int port,SecuritySubjectId subject,TimeSpan? lifetime=null){
                var builder=new SqlConnectionStringBuilder{DataSource=$"tcp:127.0.0.1,{port}",InitialCatalog="sales",
                    Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,ConnectTimeout=5,ConnectRetryCount=0};
                builder["Server Certificate"]=pin;
                return new(builder.ConnectionString){AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database",lifetime:lifetime)};
            }
            async Task<int> Sql(SqlConnection connection,string text,SqlTransaction? transaction=null){
                using var command=new SqlCommand(text,connection,transaction){CommandTimeout=20};
                return await command.ExecuteNonQueryAsync(cancel);
            }
            async Task<int> Count(SqlConnection connection){
                using var command=new SqlCommand("SELECT COUNT(*) FROM dbo.Rows",connection){CommandTimeout=20};
                return (int)(await command.ExecuteScalarAsync(cancel))!;
            }
            async Task AssertMetadata(SqlConnection connection,SqlTransaction? transaction=null){
                using var command=new SqlCommand("SET FMTONLY ON SELECT Id FROM dbo.Rows\nSET FMTONLY OFF",connection,transaction);
                using var columns=await command.ExecuteReaderAsync(cancel);
                Assert.Equal("Id",columns.GetName(0));
                Assert.False(await columns.ReadAsync(cancel));
            }
            async Task AssertColumnMetadataBudget(SqlConnection connection){
                using var command=new SqlCommand(ColumnCatalogStatement+"SELECT COLUMN_NAME FROM @cols;",connection);
                command.Parameters.Add("@table",SqlDbType.NVarChar,128).Value="Rows";
                using(var held=budget.ReserveMemory(budget.AvailableMemoryBytes-512)){
                    var error=await Assert.ThrowsAsync<SqlException>(()=>command.ExecuteScalarAsync(cancel));
                    Assert.Equal(50000,error.Number);
                    Assert.Contains("Resource limit exceeded: Memory",error.Message);
                }
                Assert.Equal("Id",await command.ExecuteScalarAsync(cancel));
            }
            async Task AssertTableAndKeyMetadataBudget(SqlConnection connection){
                var errors=new List<Exception?>();
                foreach(var (procedure,column,value) in new[]{("sys.sp_tables","TABLE_NAME","Rows"),("sys.sp_pkeys","COLUMN_NAME","Id")}){
                    using var command=new SqlCommand(procedure,connection){CommandType=CommandType.StoredProcedure};
                    command.Parameters.Add("@table_name",SqlDbType.NVarChar,128).Value="Rows";
                    command.Parameters.Add("@table_owner",SqlDbType.NVarChar,128).Value="dbo";
                    command.Parameters.Add("@table_qualifier",SqlDbType.NVarChar,128).Value="sales";
                    if(procedure=="sys.sp_tables"){
                        command.Parameters.Add("@table_type",SqlDbType.NVarChar,128).Value="TABLE";
                    }
                    using(var held=budget.ReserveMemory(budget.AvailableMemoryBytes-64)){
                        errors.Add(await Record.ExceptionAsync(async()=>{
                            await using var unexpected=await command.ExecuteReaderAsync(cancel);
                            await unexpected.ReadAsync(cancel);
                        }));
                    }
                    await using var rows=await command.ExecuteReaderAsync(cancel);
                    Assert.True(await rows.ReadAsync(cancel));
                    Assert.Equal(value,rows.GetString(rows.GetOrdinal(column)));
                    Assert.False(await rows.ReadAsync(cancel));
                }
                Assert.All(errors,error=>{
                    var sqlError=Assert.IsType<SqlException>(error);
                    Assert.Equal(50000,sqlError.Number);
                    Assert.Contains("Resource limit exceeded: Memory",sqlError.Message);
                });
            }
            async Task AssertReadTwice(SqlConnection connection,int id,int count,SqlTransaction? transaction=null){
                using var command=new SqlCommand("dbo.ReadTwice",connection,transaction){CommandType=CommandType.StoredProcedure};
                command.Parameters.Add("@id",SqlDbType.Int).Value=id;
                using var rows=await command.ExecuteReaderAsync(cancel);
                Assert.Equal("Id",rows.GetName(0));
                Assert.True(await rows.ReadAsync(cancel));
                Assert.Equal(id,rows.GetInt32(0));
                Assert.False(await rows.ReadAsync(cancel));
                Assert.True(await rows.NextResultAsync(cancel));
                Assert.Equal(1,rows.FieldCount);
                Assert.True(await rows.ReadAsync(cancel));
                Assert.Equal(count,rows.GetInt32(0));
                Assert.False(await rows.ReadAsync(cancel));
                Assert.False(await rows.NextResultAsync(cancel));
            }
            async Task AssertOutputs(SqlConnection connection,SqlConnection forbidden){
                using var command=new SqlCommand("dbo.SetOutputs",connection){CommandType=CommandType.StoredProcedure};
                var description=command.Parameters.Add("@label",SqlDbType.NVarChar,20);description.Direction=ParameterDirection.Output;
                var id=command.Parameters.Add("@id",SqlDbType.Int);id.Value=2;
                var total=command.Parameters.Add("@total",SqlDbType.BigInt);total.Direction=ParameterDirection.InputOutput;total.Value=4294967296L;
                await command.ExecuteNonQueryAsync(cancel);
                Assert.Equal("集計",description.Value);
                Assert.Equal(4294967298L,total.Value);
                id.Value=3;
                await command.ExecuteNonQueryAsync(cancel);
                Assert.Equal(DBNull.Value,description.Value);
                Assert.Equal(4294967300L,total.Value);
                id.Direction=ParameterDirection.InputOutput;
                Assert.Equal(201,(await Assert.ThrowsAsync<SqlException>(()=>command.ExecuteNonQueryAsync(cancel))).Number);
                id.Direction=ParameterDirection.Input;
                command.Connection=forbidden;
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>command.ExecuteNonQueryAsync(cancel))).Number);
                using var wrapper=new SqlCommand("EXEC dbo.SetOutputs @id, @count OUTPUT, @name OUTPUT",connection);
                wrapper.Parameters.Add("@id",SqlDbType.Int).Value=2;
                var count=wrapper.Parameters.Add("@count",SqlDbType.BigInt);count.Direction=ParameterDirection.InputOutput;count.Value=4294967296L;
                var name=wrapper.Parameters.Add("@name",SqlDbType.NVarChar,20);name.Direction=ParameterDirection.Output;
                await wrapper.ExecuteNonQueryAsync(cancel);
                Assert.Equal(4294967298L,count.Value);
                Assert.Equal("集計",name.Value);
                wrapper.CommandText="SELECT @count";
                Assert.Equal(40515,(await Assert.ThrowsAsync<SqlException>(()=>wrapper.ExecuteNonQueryAsync(cancel))).Number);
                wrapper.CommandText="EXEC dbo.SetOutputs @id, @count OUTPUT, @count OUTPUT";
                Assert.Equal(201,(await Assert.ThrowsAsync<SqlException>(()=>wrapper.ExecuteNonQueryAsync(cancel))).Number);
                const string localBatch="DECLARE @id int=2,@total bigint=4294967296; DECLARE @label nvarchar(20); "+
                    "EXEC dbo.SetOutputs @id, @total OUTPUT, @label OUTPUT; SELECT @total AS Total, @label AS Label;";
                using(var batch=new SqlCommand(localBatch,connection)){
                    using var rows=await batch.ExecuteReaderAsync(cancel);
                    Assert.Equal("Total",rows.GetName(0));
                    Assert.Equal("Label",rows.GetName(1));
                    Assert.True(await rows.ReadAsync(cancel));
                    Assert.Equal(4294967298L,rows.GetInt64(0));
                    Assert.Equal("集計",rows.GetString(1));
                    Assert.False(await rows.ReadAsync(cancel));
                    Assert.False(await rows.NextResultAsync(cancel));
                }
                using(var denied=new SqlCommand(localBatch,forbidden)){
                    Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>denied.ExecuteReaderAsync(cancel))).Number);
                }
                using(var nullOutput=new SqlCommand(localBatch.Replace("@id int=2","@id int=3",StringComparison.Ordinal),connection)){
                    using var rows=await nullOutput.ExecuteReaderAsync(cancel);
                    Assert.True(await rows.ReadAsync(cancel));
                    Assert.Equal(4294967298L,rows.GetInt64(0));
                    Assert.True(rows.IsDBNull(1));
                }
                Assert.Equal(137,(await Assert.ThrowsAsync<SqlException>(()=>Sql(connection,"SELECT @total"))).Number);
                using(var unsupported=new SqlCommand(localBatch.Replace("SELECT @total AS Total, @label AS Label","SELECT Id FROM dbo.Rows",StringComparison.Ordinal),connection)){
                    Assert.Equal(40515,(await Assert.ThrowsAsync<SqlException>(()=>unsupported.ExecuteReaderAsync(cancel))).Number);
                }
                using(var invalid=new SqlCommand(localBatch.Replace("@label OUTPUT","@total OUTPUT",StringComparison.Ordinal),connection)){
                    Assert.Equal(201,(await Assert.ThrowsAsync<SqlException>(()=>invalid.ExecuteReaderAsync(cancel))).Number);
                }
            }
            async Task AssertMixed(SqlConnection connection,int id,int count,SqlTransaction? transaction=null){
                using var command=new SqlCommand("dbo.ReadMutateRead",connection,transaction){CommandType=CommandType.StoredProcedure};
                command.Parameters.Add("@id",SqlDbType.Int).Value=id;
                using var rows=await command.ExecuteReaderAsync(cancel);
                Assert.True(await rows.ReadAsync(cancel));
                Assert.Equal(count,rows.GetInt32(0));
                Assert.False(await rows.ReadAsync(cancel));
                Assert.True(await rows.NextResultAsync(cancel));
                Assert.True(await rows.ReadAsync(cancel));
                Assert.Equal(id,rows.GetInt32(0));
                Assert.False(await rows.ReadAsync(cancel));
                Assert.False(await rows.NextResultAsync(cancel));
                Assert.Equal(1,rows.RecordsAffected);
            }
            async Task AssertMixedOutputs(){
                using(var write=new SqlCommand("dbo.WriteOutput",client){CommandType=CommandType.StoredProcedure}){
                    write.Parameters.Add("@id",SqlDbType.Int).Value=22;
                    var work=write.Parameters.Add("@work",SqlDbType.Int);work.Direction=ParameterDirection.Output;
                    using(var rows=await write.ExecuteReaderAsync(cancel)){
                        Assert.True(await rows.ReadAsync(cancel));
                        Assert.Equal(23,rows.GetInt32(0));
                        Assert.False(await rows.NextResultAsync(cancel));
                        Assert.Equal(1,rows.RecordsAffected);
                    }
                    Assert.Equal(123,work.Value);
                }
                Assert.Equal(1,await Sql(reader,"DELETE FROM dbo.Rows WHERE Id=23"));
                using(var fail=new SqlCommand("dbo.FailOutput",client){CommandType=CommandType.StoredProcedure}){
                    fail.Parameters.Add("@id",SqlDbType.Int).Value=22;
                    var work=fail.Parameters.Add("@work",SqlDbType.Int);work.Direction=ParameterDirection.InputOutput;work.Value=-1;
                    Assert.Equal(8134,(await Assert.ThrowsAsync<SqlException>(()=>fail.ExecuteReaderAsync(cancel))).Number);
                    Assert.Equal(-1,work.Value);
                    await using var tx=(SqlTransaction)await client.BeginTransactionAsync(cancel);
                    fail.Transaction=tx;
                    Assert.Equal(8134,(await Assert.ThrowsAsync<SqlException>(()=>fail.ExecuteReaderAsync(cancel))).Number);
                    Assert.Equal(1,await Sql(client,"INSERT INTO dbo.Rows VALUES (23)",tx));
                    await tx.CommitAsync(cancel);
                }
                Assert.Equal(1,await Sql(reader,"DELETE FROM dbo.Rows WHERE Id=23"));
                const string overflow="DECLARE @work tinyint; EXEC dbo.WriteOutput 200, @work OUTPUT; SELECT @work AS Value;";
                Assert.Equal(8115,(await Assert.ThrowsAsync<SqlException>(()=>Sql(client,overflow))).Number);
                await AssertRolledBack(reader,201);
                const string read="DECLARE @work int=9; EXEC dbo.ReadOutput 22, @work OUTPUT; SELECT @work AS Value;";
                using var command=new SqlCommand(read,client);
                using var result=await command.ExecuteReaderAsync(cancel);
                foreach(var expected in new[]{("BeforeValue",9),("AfterValue",23),("Value",23)}){
                    Assert.Equal(expected.Item1,result.GetName(0));
                    Assert.True(await result.ReadAsync(cancel));
                    Assert.Equal(expected.Item2,result.GetInt32(0));
                    if(expected.Item1!="Value"){Assert.True(await result.NextResultAsync(cancel));}
                }
                Assert.False(await result.NextResultAsync(cancel));
            }
            async Task AssertResultSendStops(string spool,bool disconnect){
                using var relay=new TcpListener(IPAddress.Loopback,0);
                relay.Start();
                using var upstream=new TcpClient{ReceiveBufferSize=4096};
                await upstream.ConnectAsync(IPAddress.Loopback,server.Port,cancel);
                await using var receiving=Connect(((IPEndPoint)relay.LocalEndpoint).Port,writer);
                var opening=receiving.OpenAsync(cancel);
                using var downstream=await relay.AcceptTcpClientAsync(cancel);
                var paused=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                long sent=0,stopAt=long.MaxValue;
                var forwarded=Task.WhenAll(downstream.GetStream().CopyToAsync(upstream.GetStream(),cancel),ForwardResponse());
                SqlDataReader? result=null;
                try{
                    await opening;
                    Volatile.Write(ref stopAt,Volatile.Read(ref sent)+(32<<10));
                    using var command=new SqlCommand("EXEC dbo.StreamMixed @id=21",receiving);
                    result=await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess,cancel);
                    Assert.True(await result.ReadAsync(cancel));
                    Assert.Equal(21,result.GetInt32(0));
                    await paused.Task.WaitAsync(TimeSpan.FromSeconds(8),cancel);
                    Assert.Single(Directory.EnumerateFileSystemEntries(spool,"scope-*"));
                    if(!disconnect){
                        using var writing=CancellationTokenSource.CreateLinkedTokenSource(cancel);
                        writing.CancelAfter(TimeSpan.FromSeconds(1));
                        while(pendingWrites.UsedBytes==0){await Task.Delay(10,writing.Token);}
                    }
                    using var inspect=new SqlCommand("SELECT Id FROM dbo.Rows WHERE Id=21",reader);
                    Assert.Equal(21,await inspect.ExecuteScalarAsync(cancel));
                    if(disconnect){
                        upstream.LingerState=new LingerOption(true,0);
                        upstream.Dispose();
                        downstream.Dispose();
                        await Assert.ThrowsAsync<SqlException>(async()=>{
                            Assert.True(await result.NextResultAsync(cancel));
                            Assert.True(await result.ReadAsync(cancel));
                            _=await result.GetFieldValueAsync<string>(0,cancel);
                        });
                    }
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    while(Directory.EnumerateFileSystemEntries(spool,"scope-*").Any()||pendingWrites.UsedBytes!=0){
                        await Task.Delay(20,deadline.Token);
                    }
                    if(!disconnect){
                        // 読み取りを再開する前に資源が戻り、サーバーが結果の途中で接続を閉じたことを確認する。
                        var buffer=new byte[4096];
                        long received=0;
                        try{
                            var source=upstream.GetStream();
                            int length;
                            while((length=await source.ReadAsync(buffer,deadline.Token))!=0){received+=length;}
                        }catch(IOException error)when(error.InnerException is SocketException{SocketErrorCode:SocketError.ConnectionReset or SocketError.ConnectionAborted}){}
                        Assert.InRange(Volatile.Read(ref sent)+received,1,(4L<<20)-1);
                    }
                    Assert.Equal(1,await Sql(reader,"DELETE FROM dbo.Rows WHERE Id=21"));
                }finally{
                    upstream.Dispose();downstream.Dispose();
                    result?.Dispose();
                    try{await forwarded;}catch(IOException){}catch(ObjectDisposedException){}
                }
                async Task ForwardResponse(){
                    var source=upstream.GetStream();
                    var target=downstream.GetStream();
                    var buffer=new byte[4096];
                    while(true){
                        var remaining=Volatile.Read(ref stopAt)-sent;
                        if(remaining<=0){paused.TrySetResult();return;}
                        var length=await source.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,remaining)),cancel);
                        if(length==0){return;}
                        await target.WriteAsync(buffer.AsMemory(0,length),cancel);
                        Volatile.Write(ref sent,sent+length);
                    }
                }
            }
            async Task AssertRolledBack(SqlConnection connection,int key){
                Assert.Equal(1,await Sql(connection,$"INSERT INTO dbo.Rows VALUES ({key})"));
                Assert.Equal(1,await Sql(connection,$"DELETE FROM dbo.Rows WHERE Id={key}"));
            }
        }finally{File.Delete(pin);}

        Seamless.Security.AuthorizationPolicySnapshot Policy(long version,bool insert,bool delete=true)=>new(version,
            [new(serverId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,serverId,SecurityResourceKind.Database,"sales"),
                new(schemaId,databaseId,SecurityResourceKind.Schema,"dbo"),new(tableId,schemaId,SecurityResourceKind.Table,"Rows"),
                ..procedures.Select(pair=>new SecurityResource(pair.Value,schemaId,SecurityResourceKind.Procedure,pair.Key))],
            [new(writerRole,"writer",[new(databaseId,SecurityPermission.Discover),
                ..procedures.Select(pair=>new PermissionRule(pair.Value,SecurityPermission.Execute|
                    (pair.Key=="AddRow"?SecurityPermission.Discover|SecurityPermission.ReadSource:SecurityPermission.None))),
                new(tableId,SecurityPermission.Read|(insert?SecurityPermission.Insert|SecurityPermission.Update:SecurityPermission.None)
                    |(insert&&delete?SecurityPermission.Delete:SecurityPermission.None),delete?SecurityPermission.None:SecurityPermission.Delete)]),
                new(observerRole,"observer",[new(databaseId,SecurityPermission.Discover),new(tableId,SecurityPermission.Read|SecurityPermission.Insert|SecurityPermission.Delete,SecurityPermission.Discover),
                    new(procedures["AddRow"],SecurityPermission.None,SecurityPermission.Discover)])],
            [new(writer,SecurityPrincipalKind.User,writerRole),new(observer,SecurityPrincipalKind.User,observerRole)]);
    },includeLoopbackAddress:true);

    private static GeneratedAssemblyBuilder CreateCompiler(string root){
        var references=global::Seamless.Database.Gateway.Hosting.GeneratedAssemblyBuilder.RuntimeReferences();
        var dotnet=Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet","dotnet.exe");
        return new(new(Path.Combine(root,"w"),Path.Combine(root,"c"),dotnet,
            typeof(global::Seamless.Database.Generator.DatabaseSchemaGenerator).Assembly.Location,references));
    }

    private sealed class ObservedCatalogSession(IAuthorizationSession inner,Action<CancellationToken> observe):IAuthorizationSession{
        public SecuritySubjectId Subject=>inner.Subject;
        public AuthorizationLease BeginOperation(CancellationToken token=default){observe(token);return inner.BeginOperation(token);}
        public AuthorizationLease BeginTransaction(CancellationToken token=default)=>inner.BeginTransaction(token);
        public void UpdateValidatedIdentity(AuthenticatedIdentity identity)=>inner.UpdateValidatedIdentity(identity);
        public void MarkMembershipUnavailable()=>inner.MarkMembershipUnavailable();
        public void Dispose()=>inner.Dispose();
    }

    private sealed class CatalogWriteGate(PipeWriter inner):PipeWriter{
        private sealed record Pause(TaskCompletionSource Reached,TaskCompletionSource Released);
        private Pause? pause;
        private Memory<byte> pending;
        private bool row;
        public Task PauseNextRow(){
            var next=new Pause(new(TaskCreationOptions.RunContinuationsAsynchronously),new(TaskCreationOptions.RunContinuationsAsynchronously));
            if(Interlocked.CompareExchange(ref this.pause,next,null) is not null){throw new InvalidOperationException("The previous catalog write is still paused.");}
            return next.Reached.Task;
        }
        public void Resume()=>Volatile.Read(ref this.pause)?.Released.TrySetResult();
        public override Memory<byte> GetMemory(int sizeHint=0)=>this.pending=inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint=0)=>this.GetMemory(sizeHint).Span;
        public override void Advance(int bytes){
            this.row=bytes>8&&this.pending.Span[0]==TdsConstants.PacketTypeTabularResult&&this.pending.Span[8]==TdsConstants.TokenRow;
            this.pending=default;
            inner.Advance(bytes);
        }
        public override void Complete(Exception? exception=null)=>inner.Complete(exception);
        public override void CancelPendingFlush()=>inner.CancelPendingFlush();
        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken=default){
            var flushed=await inner.FlushAsync(cancellationToken);
            if(this.row&&!flushed.IsCanceled&&!flushed.IsCompleted&&Volatile.Read(ref this.pause) is{} current){
                current.Reached.TrySetResult();
                try{await current.Released.Task.WaitAsync(cancellationToken);}
                finally{Interlocked.CompareExchange(ref this.pause,null,current);}
            }
            return flushed;
        }
    }

    private sealed class AuthorizationClock:TimeProvider{
        private long utcTicks;
        public override DateTimeOffset GetUtcNow(){
            var ticks=Interlocked.Read(ref this.utcTicks);
            return ticks==0?DateTimeOffset.UtcNow:new(ticks,TimeSpan.Zero);
        }
        public void Freeze()=>Interlocked.Exchange(ref this.utcTicks,DateTime.UtcNow.Ticks);
        public void Advance(TimeSpan duration)=>Interlocked.Add(ref this.utcTicks,duration.Ticks);
    }
}
