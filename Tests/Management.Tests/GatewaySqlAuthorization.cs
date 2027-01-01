using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Seamless.Authentication;
using Seamless.Management;
using Seamless.Database.Gateway;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Authorization;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Rdbms;
using Seamless.Database.Server;
using Seamless.Management.Server;
using Seamless.Security;
using Policy=Seamless.Security.AuthorizationPolicySnapshot;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class GatewaySqlAuthorization{
    [Fact]
    public Task GatewayCommandUsesPersistedIssuerAndWalBoundResources()=>ManagementTransport.WithServerCertificate(async certificate=>{
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var managementRoot=Path.Combine(directory,"m");var storage=Path.Combine(directory,"db");
        var databaseId=Guid.NewGuid();var schemaId=Guid.NewGuid();var ordersId=Guid.NewGuid();var payrollId=Guid.NewGuid();var roleId=Guid.NewGuid();
        var viewId=Guid.NewGuid();var restrictedViewId=Guid.NewGuid();var scoreId=Guid.NewGuid();var wrapperId=Guid.NewGuid();var restrictedScoreId=Guid.NewGuid();
        var outerViewId=Guid.NewGuid();var delegatedCountId=Guid.NewGuid();var procedureId=Guid.NewGuid();
        var readOrdersId=Guid.NewGuid();var readPayrollId=Guid.NewGuid();
        var originalLoginId=Guid.NewGuid();
        var actor=new SecuritySubjectId(issuer.Id,"admin");var reader=new SecuritySubjectId(issuer.Id,"reader");var discoverRole=Guid.NewGuid();var now=DateTimeOffset.UtcNow;
        var writer=new SecuritySubjectId(issuer.Id,"writer");var writerRole=Guid.NewGuid();
        Guid instance;
        using(var store=ManagementStore.Initialize(managementRoot,"admin","TestPassword-123")){
            instance=store.InstanceId;
            var policy=new Policy(1,
                [new(instance,null,SecurityResourceKind.Server,"gateway"),new(databaseId,instance,SecurityResourceKind.Database,"sales"),
                    new(schemaId,databaseId,SecurityResourceKind.Schema,"dbo"),new(ordersId,schemaId,SecurityResourceKind.Table,"Orders"),new(payrollId,schemaId,SecurityResourceKind.Table,"Payroll"),
                    new(viewId,schemaId,SecurityResourceKind.View,"OrderView"),new(restrictedViewId,schemaId,SecurityResourceKind.View,"PayrollView"),
                    new(outerViewId,schemaId,SecurityResourceKind.View,"OuterView"),new(delegatedCountId,schemaId,SecurityResourceKind.ScalarFunction,"DelegatedCount"),
                    new(scoreId,schemaId,SecurityResourceKind.ScalarFunction,"ApprovedScore"),new(wrapperId,schemaId,SecurityResourceKind.ScalarFunction,"ScoreWrapper"),
                    new(restrictedScoreId,schemaId,SecurityResourceKind.ScalarFunction,"RestrictedScore"),
                    new(procedureId,schemaId,SecurityResourceKind.Procedure,"ReadOrder"),
                    new(readOrdersId,schemaId,SecurityResourceKind.TableFunction,"ReadOrders"),
                    new(readPayrollId,schemaId,SecurityResourceKind.TableFunction,"ReadPayroll"),
                    new(originalLoginId,schemaId,SecurityResourceKind.TableFunction,"ReadOriginalLogin")],
                [new(roleId,"operator",[new(instance,SecurityPermission.ManageServer),new(databaseId,SecurityPermission.Discover|SecurityPermission.ManagePermissions),
                    new(ordersId,SecurityPermission.Discover|SecurityPermission.Read),new(payrollId,SecurityPermission.None,SecurityPermission.Discover|SecurityPermission.Read),
                    new(viewId,SecurityPermission.Read),new(restrictedViewId,SecurityPermission.Read),new(scoreId,SecurityPermission.Execute),new(wrapperId,SecurityPermission.Execute),
                    new(readPayrollId,SecurityPermission.Read),new(originalLoginId,SecurityPermission.Read)]),
                    new(discoverRole,"catalogue reader",[new(databaseId,SecurityPermission.Discover),new(viewId,SecurityPermission.Read),
                        new(restrictedViewId,SecurityPermission.Read),new(outerViewId,SecurityPermission.Read),new(delegatedCountId,SecurityPermission.Execute),
                        new(procedureId,SecurityPermission.Execute),new(readOrdersId,SecurityPermission.Read),new(readPayrollId,SecurityPermission.Read),new(originalLoginId,SecurityPermission.Read)]),
                    new(writerRole,"orders writer",[new(databaseId,SecurityPermission.Discover),new(ordersId,SecurityPermission.Read|SecurityPermission.Insert|SecurityPermission.Update|SecurityPermission.Delete),new(originalLoginId,SecurityPermission.Read)])],
                [new(actor,SecurityPrincipalKind.User,roleId),new(reader,SecurityPrincipalKind.User,discoverRole),new(writer,SecurityPrincipalKind.User,writerRole)]);
            using var authorization=StoredAuthorization.Initialize(store,policy,new(actor,actor.Value,[],now.AddMinutes(5),now),issuer.Settings);
        }
        var number=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var catalog=new DatabaseCatalog("sales",[new("dbo",[Table("Orders"),Table("Payroll")],
            [View("OrderView","Orders"),View("PayrollView","Payroll"),View("OuterView","OrderView")],
            [Scalar("ApprovedScore","7"),Scalar("ScoreWrapper","dbo.RestrictedScore()"),Scalar("RestrictedScore","9"),
                new("dbo","DelegatedCount",RoutineKind.ScalarFunction,number,[new(1,"@bonus",number,false)],[],
                    "CREATE FUNCTION dbo.DelegatedCount(@bonus int) RETURNS int AS BEGIN DECLARE @n int; SELECT @n=COUNT(*) FROM dbo.Payroll; RETURN @n+@bonus; END",false,0,1),
                new("dbo","ReadOrder",RoutineKind.StoredProcedure,null,[new(1,"@id",number,false)],[],
                    "CREATE PROCEDURE dbo.ReadOrder @id int AS BEGIN SELECT Id FROM dbo.Orders WHERE Id=@id; END",false,1,0),
                Readers("ReadOrders","Orders"),Readers("ReadPayroll","Payroll"),
                new("dbo","ReadOriginalLogin",RoutineKind.TableFunction,null,[],[
                    new(0,"LoginName",new(DatabaseTypeKind.String,true,128,SqlTypeName:"nvarchar",Collation:"Japanese_CI_AS"),false)],
                    "CREATE FUNCTION dbo.ReadOriginalLogin() RETURNS TABLE AS RETURN SELECT ORIGINAL_LOGIN() AS LoginName;",false,0,1)
            ])],"Japanese_CI_AS");
        TableCatalog Table(string name)=>new(name,[new(0,"Id",number,false)],new("PK_"+name,[new("Id",false)],1));
        ViewCatalog View(string name,string table)=>new(name,[new(0,"Id",number,false)],null,$"CREATE VIEW dbo.{name} AS SELECT Id FROM dbo.{table}");
        RoutineCatalog Scalar(string name,string expression)=>new("dbo",name,RoutineKind.ScalarFunction,number,[],[],$"CREATE FUNCTION dbo.{name}() RETURNS int AS BEGIN RETURN {expression}; END",false,0,1);
        RoutineCatalog Readers(string name,string table)=>new("dbo",name,RoutineKind.TableFunction,null,[new(1,"@minimum",number,false)],
            [new(0,"Id",number,false)],$"CREATE FUNCTION dbo.{name}(@minimum int) RETURNS @rows TABLE(Id int NOT NULL) AS BEGIN INSERT @rows SELECT Id FROM dbo.{table} WHERE Id>=@minimum; RETURN; END",false,0,1);
        var certificatePassword=Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(Path.Combine(directory,"gateway.pfx"),certificate.Export(X509ContentType.Pfx,certificatePassword));
        var tdsPin=Path.Combine(directory,"gateway.cer");
        await File.WriteAllBytesAsync(tdsPin,certificate.Export(X509ContentType.Cert));
        var configuration=Path.Combine(directory,"gateway.json");
        var ready=Path.Combine(directory,"ready.json");var stop=Path.Combine(directory,"stop");

        Guid wal=default,generation=default;
        await RunAsync(null,true,record=>{
            Assert.InRange(record.GetProperty("TdsPort").GetInt32(),1,65535);
            Assert.False(record.GetProperty("TdsAuthenticated").GetBoolean());
            Assert.InRange(record.GetProperty("NativePort").GetInt32(),1,65535);
            wal=record.GetProperty("GatewayWalId").GetGuid();
            generation=Assert.Single(record.GetProperty("Databases").EnumerateArray()).GetProperty("GenerationId").GetGuid();
            return Task.CompletedTask;
        });
        Assert.NotEqual(Guid.Empty,wal);
        Assert.NotEqual(Guid.Empty,generation);
        var mapped=new GatewayDatabaseResource(1,databaseId,[new(1000,ordersId),new(1001,payrollId)]){
            SqlObjects=[new(generation,SecurityResourceKind.View,"dbo","OrderView",viewId),new(generation,SecurityResourceKind.View,"dbo","PayrollView",restrictedViewId){DelegatedReadResources=[payrollId]},
                new(generation,SecurityResourceKind.View,"dbo","OuterView",outerViewId){DelegatedReadResources=[ordersId]},
                new(generation,SecurityResourceKind.ScalarFunction,"dbo","DelegatedCount",delegatedCountId){DelegatedReadResources=[payrollId]},
                new(generation,SecurityResourceKind.ScalarFunction,"dbo","ApprovedScore",scoreId),new(generation,SecurityResourceKind.ScalarFunction,"dbo","ScoreWrapper",wrapperId),
                new(generation,SecurityResourceKind.ScalarFunction,"dbo","RestrictedScore",restrictedScoreId),
                new(generation,SecurityResourceKind.Procedure,"dbo","ReadOrder",procedureId){DelegatedReadResources=[ordersId]},
                new(generation,SecurityResourceKind.TableFunction,"dbo","ReadOrders",readOrdersId){DelegatedReadResources=[ordersId]},
                new(generation,SecurityResourceKind.TableFunction,"dbo","ReadPayroll",readPayrollId){DelegatedReadResources=[payrollId]},
                new(generation,SecurityResourceKind.TableFunction,"dbo","ReadOriginalLogin",originalLoginId)]
        };
        var settings=new GatewayAuthorizationConfiguration("m",instance,wal,[mapped]){
            ProtectTds=true,ManagementEndpoint=new("127.0.0.1",0),SqlLogins=[new("Website",reader),new("SalesAdmin",actor)]
        };
        var revokedOperation=Guid.NewGuid();
        await RunAsync(settings,false,useTdsCertificate:false);
        await RunAsync(settings with{ManagementInstanceId=Guid.NewGuid()},false);
        await RunAsync(settings with{GatewayWalId=Guid.NewGuid()},false);
        await RunAsync(settings with{SqlLogins=[new("Website",reader),new("website",actor)]},false);
        await RunAsync(settings with{SqlLogins=[new("Website",new(Guid.NewGuid(),reader.Value))]},false);
        await RunAsync(settings with{ManagementEndpoint=new("not-an-address",0)},false);
        var invalid=mapped with{SqlObjects=mapped.SqlObjects!.Select(item=>item.ResourceId==restrictedViewId?item with{DelegatedReadResources=[viewId]}:item).ToArray()};
        await RunAsync(settings with{Databases=[invalid]},false);
        using(var locked=new ManagementStore(managementRoot)){await RunAsync(settings,false);}
        // 認可する窓口が無い設定と、廃止した別名は、認可なしで開かずに起動を止める。
        await RunAsync(settings with{ProtectTds=false},false);
        await RunAsync(settings,false,useAlias:true);
        await RunAsync(settings,false,tdsEnabled:false);
        var requestLog=Path.Combine(directory,"protected-tds.jsonl");
        await RunAsync(settings,false,requestLog:requestLog);
        Assert.False(File.Exists(requestLog));

        await RunAsync(settings,true,async record=>{
            Assert.True(record.GetProperty("TdsAuthenticated").GetBoolean());
            Assert.Equal(JsonValueKind.Null,record.GetProperty("NativePort").ValueKind);
            await using var administrator=await OpenAsync(record,actor);
            Assert.Equal("sales",Assert.Single(await ValuesAsync(administrator,"SELECT name FROM sys.databases")));
            await ExecuteAsync(administrator,"USE sales");
            const string allowed="WITH OrderRows AS (SELECT Id FROM sales.dbo.Orders) SELECT COUNT(*) AS Total FROM OrderRows";
            await ValuesAsync(administrator,allowed);
            await ValuesAsync(administrator,"SELECT Id FROM dbo.OrderView");
            Assert.Equal(7,Assert.Single(await ValuesAsync(administrator,"SELECT dbo.ApprovedScore() AS Score")));
            // 公開された C# の読み取り関数は、DB を閲覧できる全員が実行できる。引数や表の直接参照には呼び出し元の権限が要る。
            Assert.Equal(0,Assert.Single(await ValuesAsync(administrator,"SELECT COUNT(*) AS Total FROM dbo.ReadPayroll(0)")));
            Assert.Equal(9,Assert.Single(await ValuesAsync(administrator,"SELECT dbo.RestrictedScore() AS Total")));
            Assert.Equal(9,Assert.Single(await ValuesAsync(administrator,"SELECT dbo.ScoreWrapper() AS Total")));
            await DeniedAsync(administrator,"SELECT * FROM dbo.Payroll","SELECT * FROM dbo.Orders CROSS JOIN dbo.Payroll",
                "SELECT * FROM dbo.PayrollView","SELECT * FROM dbo.ReadPayroll((SELECT MIN(Id) FROM dbo.Payroll))","SELECT dbo.DelegatedCount((SELECT COUNT(*) FROM dbo.Payroll))",
                "SELECT * FROM master.sys.databases","SELECT dbo.UnregisteredFunction()",
                "INSERT INTO dbo.Orders VALUES (1)","USE master",
                "SELECT * FROM dbo.Orders; DELETE FROM dbo.Orders");

            // 保護した TDS は SELECT INTO を実行しない(権限の確認より前に、対応していない文として拒否する)。
            Assert.Equal(40515,(await Assert.ThrowsAsync<SqlException>(()=>ExecuteAsync(administrator,"SELECT Id INTO dbo.Copy FROM dbo.Orders"))).Number);

            await using var viewer=await OpenAsync(record,reader);
            await DeniedAsync(viewer,allowed);
            await ValuesAsync(viewer,"SELECT Id FROM dbo.PayrollView");
            Assert.Equal(0,Assert.Single(await ValuesAsync(viewer,"SELECT COUNT(*) AS Total FROM dbo.ReadPayroll(0)")));
            Assert.Equal(5,Assert.Single(await ValuesAsync(viewer,"SELECT dbo.DelegatedCount(5) AS Total")));
            await DeniedAsync(viewer,"SELECT Id FROM dbo.Payroll","SELECT * FROM dbo.PayrollView CROSS JOIN dbo.Payroll",
                "SELECT Id FROM dbo.OuterView","SELECT dbo.DelegatedCount((SELECT COUNT(*) FROM dbo.Payroll))");

            await using var editor=await OpenAsync(record,writer);
            foreach(var query in new[]{"INSERT INTO dbo.Orders VALUES (1),(2)","UPDATE sales.dbo.Orders SET Id=Id+2 WHERE Id=1","DELETE FROM dbo.Orders WHERE Id=2",
                "DELETE FROM dbo.Orders WHERE dbo.RestrictedScore()=1"}){await ExecuteAsync(editor,query);}
            await DeniedAsync(editor,"INSERT INTO dbo.Payroll VALUES (9)");
            // 次の書き方は保護した TDS が対応しておらず、権限の確認より前に拒否する。どれもデータを変えない。
            foreach(var query in new[]{"INSERT INTO dbo.Orders VALUES (8),(dbo.DelegatedCount((SELECT COUNT(*) FROM dbo.Payroll)))",
                "UPDATE dbo.Orders SET Id=dbo.DelegatedCount((SELECT COUNT(*) FROM dbo.Payroll))",
                "DELETE FROM dbo.Orders WHERE dbo.DelegatedCount((SELECT COUNT(*) FROM dbo.Payroll))=0",
                "WITH Orders AS (SELECT Id FROM dbo.Payroll) DELETE FROM Orders","INSERT INTO master.dbo.Orders VALUES (7)"}){
                Assert.Equal(40515,(await Assert.ThrowsAsync<SqlException>(()=>ExecuteAsync(editor,query))).Number);
            }
            Assert.Equal(3,Assert.Single(await ValuesAsync(editor,"SELECT Id FROM dbo.Orders")));

            var management=new ManagementClient("localhost",record.GetProperty("AuthorizationManagementPort").GetInt32(),certificate);
            var access=Token(actor);
            var before=await management.DatabaseAuthorizationAsync(access,databaseId);
            var change=new DatabaseAuthorizationEdit(revokedOperation,databaseId,before.Version){Unassign=[new(reader,SecurityPrincipalKind.User,discoverRole)]};
            var revoked=await management.ChangeDatabaseAuthorizationAsync(access,change);
            Assert.Equal(before.Version+1,revoked.Version);
            Assert.Equal(revoked,await management.AuthorizationChangeResultAsync(access,revokedOperation));
            await Assert.ThrowsAsync<SqlException>(()=>ValuesAsync(viewer,"SELECT Id FROM dbo.PayrollView"));
            Assert.Equal(18456,(await Assert.ThrowsAsync<SqlException>(()=>OpenAsync(record,reader))).Number);
            await management.ChangeDatabaseAuthorizationAsync(access,new(Guid.NewGuid(),databaseId,revoked.Version){Assign=[new(reader,SecurityPrincipalKind.User,discoverRole)]});
            await using var restored=await OpenAsync(record,reader);
        });
        var stale=mapped with{SqlObjects=mapped.SqlObjects!.Select(item=>item with{GenerationId=Guid.NewGuid()}).ToArray()};
        await RunAsync(settings with{Databases=[stale]},true,async record=>{
            var management=new ManagementClient("localhost",record.GetProperty("AuthorizationManagementPort").GetInt32(),certificate);
            Assert.Equal(revokedOperation,(await management.AuthorizationChangeResultAsync(Token(actor),revokedOperation)).OperationId);
            await using var administrator=await OpenAsync(record,actor);
            // 古い世代への対応付けは SQL 定義のビューだけに影響し、公開された関数の実行は個別の対応付けを使わない。
            await DeniedAsync(administrator,"SELECT Id FROM dbo.OrderView");
            Assert.Equal(7,Assert.Single(await ValuesAsync(administrator,"SELECT dbo.ApprovedScore()")));
            Assert.Equal(3,Assert.Single(await ValuesAsync(administrator,"SELECT Id FROM dbo.Orders")));
        });

        await RunAsync(settings,true,async record=>{
            await using(var denied=ConnectTds(record,issuer.CreateToken(OidcDevelopmentIssuer.ClientId,writer.Value))){
                var rejected=await Assert.ThrowsAsync<SqlException>(()=>denied.OpenAsync());
                Assert.True(rejected.Number==18456,rejected.ToString());
            }
            await using var connection=await OpenAsync(record,writer);
            using var select=new SqlCommand("SELECT Id FROM dbo.Orders WHERE Id=@id",connection);
            select.Parameters.AddWithValue("@id",3);
            Assert.Equal(3,await select.ExecuteScalarAsync());
            await using var caller=await OpenAsync(record,reader);
            await using var administrator=await OpenAsync(record,actor);
            const string originalLogin="SELECT LoginName FROM dbo.ReadOriginalLogin()";
            using(var readerLogin=new SqlCommand(originalLogin,caller)){Assert.Equal("Website",await readerLogin.ExecuteScalarAsync());}
            using(var adminLogin=new SqlCommand(originalLogin,administrator)){Assert.Equal("SalesAdmin",await adminLogin.ExecuteScalarAsync());}
            using(var writerLogin=new SqlCommand(originalLogin,connection)){
                Assert.Equal(40515,(await Assert.ThrowsAsync<SqlException>(()=>writerLogin.ExecuteScalarAsync())).Number);
            }
            using var invoke=ReadOrder(caller);
            Assert.Equal(3,await invoke.ExecuteScalarAsync());
            using var tableFunction=new SqlCommand("SELECT Id FROM dbo.ReadOrders(@minimum)",caller);
            tableFunction.Parameters.AddWithValue("@minimum",3);
            Assert.Equal(3,await tableFunction.ExecuteScalarAsync());
            await DeniedAsync(caller,"SELECT Id FROM dbo.ReadOrders((SELECT MIN(Id) FROM dbo.Orders))","SELECT Id FROM dbo.Orders");
        });

        var staleProcedure=mapped with{SqlObjects=mapped.SqlObjects!.Select(item=>item.ResourceId==procedureId?item with{GenerationId=Guid.NewGuid()}:item).ToArray()};
        await RunAsync(settings with{Databases=[staleProcedure]},true,async record=>{
            await using var caller=ConnectTds(record,Token(reader));
            await caller.OpenAsync();
            using var invoke=ReadOrder(caller);
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>invoke.ExecuteScalarAsync())).Number);
        });

        await RunAsync(settings,true,async record=>{
            Assert.True(record.GetProperty("TdsAuthenticated").GetBoolean());
            Assert.Equal(JsonValueKind.Null,record.GetProperty("NativePort").ValueKind);
            var writerToken=Token(writer);
            var management=new ManagementClient("localhost",record.GetProperty("AuthorizationManagementPort").GetInt32(),certificate);
            await using var connection=ConnectTds(record,writerToken);await connection.OpenAsync();
            await using var pending=(SqlTransaction)await connection.BeginTransactionAsync();
            using(var insert=new SqlCommand("INSERT INTO dbo.Orders VALUES (10)",connection,pending)){Assert.Equal(1,await insert.ExecuteNonQueryAsync());}
            var change=new AuthorizationSubjectChange(Guid.NewGuid(),writer,true){ExpectedInstanceId=instance};
            var stopped=await management.ChangeAuthorizationSubjectAsync(Token(actor),change);
            Assert.True(stopped.Disabled);
            Assert.Equal(18456,(await Assert.ThrowsAsync<SqlException>(()=>OpenAsync(record,writer))).Number);
            var deniedCommit=await Record.ExceptionAsync(()=>pending.CommitAsync());
            Assert.True(deniedCommit is SqlException or InvalidOperationException,deniedCommit?.Message);
            var enabled=await management.ChangeAuthorizationSubjectAsync(Token(actor),change with{OperationId=Guid.NewGuid(),Disabled=false});
            Assert.False(enabled.Disabled);
            await using var reopened=ConnectTds(record,writerToken);await reopened.OpenAsync();
            await using var rollback=(SqlTransaction)await reopened.BeginTransactionAsync();
            using(var insert=new SqlCommand("INSERT INTO dbo.Orders VALUES (10)",reopened,rollback)){Assert.Equal(1,await insert.ExecuteNonQueryAsync());}
            await rollback.RollbackAsync();
        });

        async Task<SqlConnection> OpenAsync(JsonElement record,SecuritySubjectId subject){
            var connection=ConnectTds(record,Token(subject));
            try{await connection.OpenAsync();return connection;}
            catch{await connection.DisposeAsync();throw;}
        }
        static async Task ExecuteAsync(SqlConnection connection,string sql){
            using var command=new SqlCommand(sql,connection);
            await command.ExecuteNonQueryAsync();
        }
        static async Task<object?[]> ValuesAsync(SqlConnection connection,string sql){
            using var command=new SqlCommand(sql,connection);
            await using var reader=await command.ExecuteReaderAsync();
            var values=new List<object?>();
            while(await reader.ReadAsync()){values.Add(reader.GetValue(0));}
            return values.ToArray();
        }
        static async Task DeniedAsync(SqlConnection connection,params string[] queries){
            var failures=new List<string>();
            foreach(var query in queries){
                try{await ExecuteAsync(connection,query);failures.Add("allowed: "+query);}
                catch(SqlException error){if(error.Number!=229){failures.Add(error.Number+": "+query+" / "+error.Message);}}
            }
            Assert.True(failures.Count==0,string.Join(Environment.NewLine,failures));
        }
        string Token(SecuritySubjectId subject)=>issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database");
        static SqlCommand ReadOrder(SqlConnection connection){
            var command=new SqlCommand("dbo.ReadOrder",connection){CommandType=global::System.Data.CommandType.StoredProcedure};
            command.Parameters.Add("@id",global::System.Data.SqlDbType.Int).Value=3;
            return command;
        }
        SqlConnection ConnectTds(JsonElement record,string token){
            var builder=new SqlConnectionStringBuilder{DataSource=$"tcp:127.0.0.1,{record.GetProperty("TdsPort").GetInt32()}",InitialCatalog="sales",
                Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,ConnectTimeout=5,ConnectRetryCount=0};
            builder["Server Certificate"]=tdsPin;
            return new(builder.ConnectionString){AccessToken=token};
        }

        async Task RunAsync(GatewayAuthorizationConfiguration? protection,bool expectReady,Func<JsonElement,Task>? inspect=null,
            bool useTdsCertificate=true,bool tdsEnabled=true,string? requestLog=null,bool useAlias=false){
            File.Delete(ready);File.Delete(stop);
            var dotnet=Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet","dotnet.exe");
            var config=new{
                StorageDirectory=storage,WorkingDirectory=Path.Combine(directory,"w"),CacheDirectory=Path.Combine(directory,"c"),DotNetExecutable=dotnet,
                GeneratorAssemblyPath=typeof(global::Seamless.Database.Generator.DatabaseSchemaGenerator).Assembly.Location,
                InitialCatalogs=new[]{catalog},TdsCertificatePath=protection is not null&&useTdsCertificate?"gateway.pfx":null,
                Authorization=useAlias?null:protection,HttpAuthorization=useAlias?protection:null,
                DatabaseOptions=new{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20},
                Endpoints=new{TdsPort=0,TdsEnabled=tdsEnabled,NativePort=0,RequestLogPath=requestLog}
            };
            await File.WriteAllTextAsync(configuration,JsonSerializer.Serialize(config));
            var start=new ProcessStartInfo(dotnet){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,RedirectStandardOutput=true,RedirectStandardError=true};
            start.Environment["SEAMLESS_GATEWAY_TDS_CERT_PASSWORD"]=certificatePassword;
            if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_PACKAGED_GATEWAY") is{} packaged){
                Assert.True(Path.IsPathFullyQualified(packaged)&&File.Exists(packaged),"The specified Gateway package entry point is missing.");
                start.ArgumentList.Add(packaged);
            }else{
                start.ArgumentList.Add(typeof(CrashProbe).Assembly.Location);start.ArgumentList.Add("--gateway-cli");
            }
            foreach(var argument in new[]{"--gateway",configuration,"--ready-file",ready,"--stop-file",stop}){start.ArgumentList.Add(argument);}
            using var process=Process.Start(start)!;var created=process.StartTime.ToUniversalTime();
            var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(110));
            try{
                if(expectReady){
                    while(!File.Exists(ready)&&!process.HasExited){await Task.Delay(50,timeout.Token);}
                    if(process.HasExited){Assert.Fail((await output)+(await error));}
                    using var record=JsonDocument.Parse(StartupFile.Read(ready)!);
                    Assert.Equal(process.Id,record.RootElement.GetProperty("Pid").GetInt32());
                    ProcessStartTime.AssertSame(created,record.RootElement.GetProperty("CreatedUtc").GetDateTime());
                    await inspect!(record.RootElement);await File.WriteAllTextAsync(stop,"stop",timeout.Token);
                }
                await process.WaitForExitAsync(timeout.Token);
                Assert.True(process.ExitCode==(expectReady?0:1),(await output)+(await error));
                Assert.Equal(expectReady,File.Exists(ready));
            }finally{
                if(!process.HasExited&&process.StartTime.ToUniversalTime()==created){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();}
            }
        }
    },includeLoopbackAddress:true);

    [Fact]
    public Task AuthorizedTdsCannotBeOpenedWithAnUnauthorizedNativeEndpoint()=>ManagementTransport.WithServerCertificate(async certificate=>{
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var registry=new DatabaseRegistry();registry.Register("visible",new CatalogueAdapter("visible"));
        var protection=new SqlGatewayAuthorization(verifier,_=>null);
        var options=new GatewayServerOptions{TdsPort=0,NativePort=0,TdsAuthorization=new(certificate,protection,(_,_)=>throw new InvalidOperationException("Not connected."))};
        Assert.Contains("unauthenticated native",Assert.Throws<ArgumentException>(()=>new GatewayServer(registry,options)).Message);
    });

    [Fact]
    public Task NextTdsConnectionUsesCommittedPolicyFromManagementStore()=>ManagementTransport.WithServerCertificate(async certificate=>{
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        var databaseId=Guid.NewGuid();
        var admin=new SecuritySubjectId(issuer.Id,"policy-admin");
        var group=new SecuritySubjectId(issuer.Id,"developers");
        var serverRole=new SecurityRole(Guid.NewGuid(),"admin",[new(store.InstanceId,SecurityPermission.All)]);
        var readerRole=new SecurityRole(Guid.NewGuid(),"reader",[new(databaseId,SecurityPermission.Discover)]);
        var readerBinding=new RoleBinding(group,SecurityPrincipalKind.Group,readerRole.Id);
        var policy=new Policy(1,
            [new(store.InstanceId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,store.InstanceId,SecurityResourceKind.Database,"visible")],
            [serverRole,readerRole],[new(admin,SecurityPrincipalKind.User,serverRole.Id),readerBinding]);
        var now=DateTimeOffset.UtcNow;
        var administrator=new AuthenticatedIdentity(admin,admin.Value,[],now.AddHours(1),now);
        using var writer=StoredAuthorization.Initialize(store,policy,administrator);
        using var reader=StoredAuthorization.Open(store);
        var registry=new DatabaseRegistry();
        registry.Register("visible",new CatalogueAdapter("visible"));
        var protection=new SqlGatewayAuthorization(verifier,
            name=>string.Equals(name,"visible",StringComparison.OrdinalIgnoreCase)?databaseId:null);
        using var server=TdsServer.CreateAuthenticated(0,new(registry),certificate,protection,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(reader.CreateSession(identity)));
        server.Start();
        var pin=await PinAsync(root,certificate);
        var access=issuer.CreateToken(OidcDevelopmentIssuer.Audience,"alice",scope:"seamless.database");
        await using(var before=Connect(server.Port,"visible",pin,access)){await before.OpenAsync();}
        using(var operation=writer.CreateSession(administrator).BeginOperation()){
            Assert.Equal(2,writer.ApplyDatabaseChange(operation,new(databaseId,1,unassign:[readerBinding])).Version);
        }
        await using var after=Connect(server.Port,"visible",pin,access);
        Assert.Equal(18456,(await Assert.ThrowsAsync<SqlException>(()=>after.OpenAsync())).Number);
    },includeLoopbackAddress:true);

    [Fact]
    public Task TdsTablesUseStableIdentityAndEnforceObjectPermissions()=>ManagementTransport.WithServerCertificate(async certificate=>{
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var serverId=Guid.NewGuid();var databaseId=Guid.NewGuid();var schemaId=Guid.NewGuid();var otherSchema=Guid.NewGuid();
        var visibleId=Guid.NewGuid();var deniedId=Guid.NewGuid();var wrongSchemaId=Guid.NewGuid();
        SecurityResource[] resources=[new(serverId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,serverId,SecurityResourceKind.Database,"sales"),
            new(schemaId,databaseId,SecurityResourceKind.Schema,"dbo"),new(otherSchema,databaseId,SecurityResourceKind.Schema,"other"),
            new(visibleId,schemaId,SecurityResourceKind.Table,"orders"),new(deniedId,schemaId,SecurityResourceKind.Table,"payroll"),new(wrongSchemaId,otherSchema,SecurityResourceKind.Table,"archive")];
        var rights=SecurityPermission.Discover|SecurityPermission.Read;
        var role=new SecurityRole(Guid.NewGuid(),"reader",[new(databaseId,rights),new(deniedId,SecurityPermission.None,rights)]);
        using var policy=new AuthorizationManager(new(1,resources,[role],[new(new(issuer.Id,"developers"),SecurityPrincipalKind.Group,role.Id)]));
        var tables=new List<TableMetadata>{Table("orders",11),Table("payroll",12),Table("archive",13),Table("unregistered",null)};
        var adapter=new CatalogueAdapter("sales",tables);
        var registry=new DatabaseRegistry();registry.Register("sales",adapter);
        var mapping=new Dictionary<int,Guid>{{11,visibleId},{12,deniedId},{13,wrongSchemaId}};
        var protection=new SqlGatewayAuthorization(verifier,
            name=>name=="sales"?databaseId:null,(target,id)=>ReferenceEquals(target,adapter)&&mapping.TryGetValue(id,out var resource)?resource:null);
        using var server=TdsServer.CreateAuthenticated(0,new(registry),certificate,protection,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        server.Start();
        var pin=await PinAsync(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,certificate);
        await using var connection=Connect(server.Port,"sales",pin,issuer.CreateToken(OidcDevelopmentIssuer.Audience,"alice",scope:"seamless.database"));
        await connection.OpenAsync();
        Assert.Equal(42,await ReadAsync("orders"));
        foreach(var name in new[]{"payroll","archive","unregistered"}){
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>ReadAsync(name))).Number);
        }
        tables[0]=Table("orders",14);
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>ReadAsync("orders"))).Number);
        Assert.Equal(1,adapter.SelectCalls);

        async Task<object?> ReadAsync(string name){
            using var command=new SqlCommand("SELECT * FROM dbo."+name,connection);
            return await command.ExecuteScalarAsync();
        }
        static TableMetadata Table(string name,int? id)=>new("dbo",name,[new("id",typeof(int),"int",false,true,0)],null,id);
    },includeLoopbackAddress:true);

    private static async Task<string> PinAsync(string directory,X509Certificate2 certificate){
        Directory.CreateDirectory(directory);
        var pin=Path.Combine(directory,Guid.NewGuid().ToString("N")+".cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        return pin;
    }
    private static SqlConnection Connect(int port,string database,string pin,string access){
        var builder=new SqlConnectionStringBuilder{DataSource=$"tcp:127.0.0.1,{port}",InitialCatalog=database,
            Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,ConnectTimeout=5,ConnectRetryCount=0};
        builder["Server Certificate"]=pin;
        return new(builder.ConnectionString){AccessToken=access};
    }

    [Fact]
    public Task StrictTdsValidatesOidcAndChecksEachSqlOperation()=>ManagementTransport.WithServerCertificate(async certificate=>{
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var serverId=Guid.NewGuid();var databaseId=Guid.NewGuid();var schemaId=Guid.NewGuid();var orders=Guid.NewGuid();var payroll=Guid.NewGuid();
        SecurityResource[] resources=[new(serverId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,serverId,SecurityResourceKind.Database,"sales"),
            new(schemaId,databaseId,SecurityResourceKind.Schema,"dbo"),new(orders,schemaId,SecurityResourceKind.Table,"orders"),new(payroll,schemaId,SecurityResourceKind.Table,"payroll")];
        var role=new SecurityRole(Guid.NewGuid(),"orders-reader",[new(databaseId,SecurityPermission.Discover|SecurityPermission.Read),new(payroll,SecurityPermission.None,SecurityPermission.Read)]);
        using var policy=new AuthorizationManager(new(1,resources,[role],[new(new(issuer.Id,"developers"),SecurityPrincipalKind.Group,role.Id)]));
        var column=new ColumnMetadata("Id",typeof(int),"int",false,false,0);
        var adapter=new CatalogueAdapter("sales",[new("dbo","orders",[column],null,11),new("dbo","payroll",[column],null,12)],allowMutationPreparation:true);
        var registry=new DatabaseRegistry();registry.Register("sales",adapter);
        var protection=new SqlGatewayAuthorization(verifier,name=>name=="sales"?databaseId:null,(target,id)=>ReferenceEquals(target,adapter)?id switch{11=>orders,12=>payroll,_=>(Guid?)null}:null);
        using var server=TdsServer.CreateAuthenticated(0,new(registry),certificate,protection,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        server.Start();
        var directory=Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!;
        var pin=Path.Combine(directory,Guid.NewGuid().ToString("N")+".cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        try{
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var access=issuer.CreateToken(OidcDevelopmentIssuer.Audience,"alice",scope:"seamless.database");
            var idToken=issuer.CreateToken(OidcDevelopmentIssuer.ClientId,"alice");
            await using(var invalid=Connect(idToken,"sales")){
                Assert.Equal(18456,(await Assert.ThrowsAsync<SqlException>(()=>invalid.OpenAsync(timeout.Token))).Number);
            }
            await using(var unknown=Connect(access,"unknown")){
                Assert.Equal(18456,(await Assert.ThrowsAsync<SqlException>(()=>unknown.OpenAsync(timeout.Token))).Number);
            }
            await using(var password=Connect(null,"sales")){
                Assert.Equal(18456,(await Assert.ThrowsAsync<SqlException>(()=>password.OpenAsync(timeout.Token))).Number);
            }
            await using var accepted=Connect(access,"sales");
            await accepted.OpenAsync(timeout.Token);
            using(var metadata=new SqlCommand("SET FMTONLY ON SELECT Id AS ItemId FROM dbo.orders\nSET FMTONLY OFF",accepted)){
                using var columns=await metadata.ExecuteReaderAsync(timeout.Token);
                Assert.Equal("ItemId",columns.GetName(0));
                Assert.Equal(typeof(int),columns.GetFieldType(0));
                Assert.False(await columns.ReadAsync(timeout.Token));
            }
            using(var metadata=new SqlCommand("sp_prepare",accepted){CommandType=global::System.Data.CommandType.StoredProcedure}){
                var handle=metadata.Parameters.Add("@handle",global::System.Data.SqlDbType.Int);
                handle.Direction=global::System.Data.ParameterDirection.Output;
                metadata.Parameters.Add("@params",global::System.Data.SqlDbType.NVarChar,80).Value="@id int";
                metadata.Parameters.Add("@stmt",global::System.Data.SqlDbType.NVarChar,160).Value="SELECT Id FROM dbo.orders WHERE Id=@id";
                metadata.Parameters.Add("@options",global::System.Data.SqlDbType.Int).Value=1;
                using(var columns=await metadata.ExecuteReaderAsync(timeout.Token)){
                    Assert.Equal("Id",columns.GetName(0));
                    Assert.Equal(typeof(int),columns.GetFieldType(0));
                    Assert.False(await columns.ReadAsync(timeout.Token));
                }
                Assert.IsType<int>(handle.Value);
                metadata.Parameters["@stmt"].Value="SELECT Id FROM dbo.payroll";
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>metadata.ExecuteNonQueryAsync(timeout.Token))).Number);
                metadata.Parameters["@stmt"].Value="INSERT INTO dbo.orders VALUES (3)";
                Assert.Equal(40515,(await Assert.ThrowsAsync<SqlException>(()=>metadata.ExecuteNonQueryAsync(timeout.Token))).Number);
                metadata.Parameters["@stmt"].Value="SELECT Id FROM dbo.orders";
                metadata.Parameters["@options"].Value=2;
                Assert.Equal(40515,(await Assert.ThrowsAsync<SqlException>(()=>metadata.ExecuteNonQueryAsync(timeout.Token))).Number);
            }
            using(var denied=new SqlCommand("SET FMTONLY ON SELECT Id FROM dbo.payroll\nSET FMTONLY OFF",accepted)){
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>denied.ExecuteNonQueryAsync(timeout.Token))).Number);
            }
            using(var malformed=new SqlCommand("SET FMTONLY ON SELECT Id FROM dbo.orders; DELETE FROM dbo.orders; SET FMTONLY OFF",accepted)){
                Assert.Equal(102,(await Assert.ThrowsAsync<SqlException>(()=>malformed.ExecuteNonQueryAsync(timeout.Token))).Number);
            }
            Assert.Equal(0,adapter.SelectCalls);
            using var command=accepted.CreateCommand();
            command.CommandText="SELECT Id FROM dbo.orders";
            Assert.Equal(42,await command.ExecuteScalarAsync(timeout.Token));
            command.CommandText="SELECT Id FROM dbo.payroll";
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>command.ExecuteScalarAsync(timeout.Token))).Number);
            command.CommandText="INSERT INTO dbo.orders VALUES (3)";
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>command.ExecuteNonQueryAsync(timeout.Token))).Number);
            command.CommandText="BEGIN TRANSACTION";
            Assert.Equal(40515,(await Assert.ThrowsAsync<SqlException>(()=>command.ExecuteNonQueryAsync(timeout.Token))).Number);
            policy.SetDisabled(new(issuer.Id,"alice"),true);
            command.CommandText="SELECT Id FROM dbo.orders";
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>command.ExecuteScalarAsync(timeout.Token))).Number);
            Assert.Equal(1,adapter.SelectCalls);

            SqlConnection Connect(string? token,string database){
                var builder=new SqlConnectionStringBuilder{DataSource=$"tcp:127.0.0.1,{server.Port}",InitialCatalog=database,
                    Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,ConnectTimeout=5,ConnectRetryCount=0};
                builder["Server Certificate"]=pin;
                if(token is null){builder.UserID="local-test";builder.Password="local-test";}
                return new(builder.ConnectionString){AccessToken=token};
            }
        }finally{File.Delete(pin);}
    },includeLoopbackAddress:true);

    [Fact]
    public Task ProtectedTdsProcedureRequiresExecuteAndLimitsDelegatedRead()=>ManagementTransport.WithServerCertificate(async certificate=>{
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var serverId=Guid.NewGuid();var database=Guid.NewGuid();var schema=Guid.NewGuid();var ledger=Guid.NewGuid();var payroll=Guid.NewGuid();
        var allowed=Guid.NewGuid();var denied=Guid.NewGuid();var restricted=Guid.NewGuid();var multi=Guid.NewGuid();
        SecurityResource[] resources=[
            new(serverId,null,SecurityResourceKind.Server,"gateway"),new(database,serverId,SecurityResourceKind.Database,"sales"),
            new(schema,database,SecurityResourceKind.Schema,"dbo"),new(ledger,schema,SecurityResourceKind.Table,"ledger"),
            new(payroll,schema,SecurityResourceKind.Table,"payroll"),new(allowed,schema,SecurityResourceKind.Procedure,"read_ledger"),
            new(denied,schema,SecurityResourceKind.Procedure,"denied"),new(restricted,schema,SecurityResourceKind.Procedure,"read_payroll"),
            new(multi,schema,SecurityResourceKind.Procedure,"multi")];
        var role=new SecurityRole(Guid.NewGuid(),"procedure-user",[
            new(database,SecurityPermission.Discover),new(allowed,SecurityPermission.Execute),new(restricted,SecurityPermission.Execute),
            new(multi,SecurityPermission.Execute),new(payroll,SecurityPermission.None,SecurityPermission.Read)]);
        using var policy=new AuthorizationManager(new(1,resources,[role],[new(new(issuer.Id,"developers"),SecurityPrincipalKind.Group,role.Id)]));
        var column=new ColumnMetadata("Id",typeof(int),"int",false,false,0);
        var adapter=new CatalogueAdapter("sales",[new("dbo","ledger",[column],null,11),new("dbo","payroll",[column],null,12)]);
        var registry=new DatabaseRegistry();
        registry.Register("sales",adapter,routines:[
            Procedure("read_ledger","SELECT Id FROM dbo.ledger WHERE Id=@id"),Procedure("denied","SELECT Id FROM dbo.ledger"),
            Procedure("read_payroll","SELECT Id FROM dbo.payroll"),Procedure("multi","SELECT Id FROM dbo.ledger; SELECT Id FROM dbo.payroll")]);
        var access=new SqlGatewayAuthorization(verifier,name=>name=="sales"?database:null,(target,id)=>ReferenceEquals(target,adapter)?id switch{11=>ledger,12=>payroll,_=>(Guid?)null}:null,
            (target,kind,_,name)=>ReferenceEquals(target,adapter)&&kind==SecurityResourceKind.Procedure?name switch{
                "read_ledger"=>new(allowed,[ledger]),"denied"=>new(denied,[ledger]),"read_payroll"=>new(restricted,[payroll]),"multi"=>new(multi,[ledger,payroll]),_=>null}:null);
        using var server=TdsServer.CreateAuthenticated(0,new(registry),certificate,access,(identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        server.Start();
        var pin=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N")+".cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        try{
            var builder=new SqlConnectionStringBuilder{DataSource=$"tcp:127.0.0.1,{server.Port}",InitialCatalog="sales",
                Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,ConnectTimeout=5,ConnectRetryCount=0};
            builder["Server Certificate"]=pin;
            await using var connection=new SqlConnection(builder.ConnectionString){AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,"alice",scope:"seamless.database")};
            await connection.OpenAsync();
            using(var invoke=new SqlCommand("[dbo].[read_ledger]",connection){CommandType=global::System.Data.CommandType.StoredProcedure}){
                invoke.Parameters.Add("@id",global::System.Data.SqlDbType.Int).Value=42;
                Assert.Equal(42,await invoke.ExecuteScalarAsync());
                invoke.Parameters.Clear();
                Assert.Equal(201,(await Assert.ThrowsAsync<SqlException>(()=>invoke.ExecuteScalarAsync())).Number);
            }
            foreach(var name in new[]{"dbo.denied","dbo.read_payroll","dbo.missing"}){
                using var invoke=new SqlCommand(name,connection){CommandType=global::System.Data.CommandType.StoredProcedure};
                invoke.Parameters.Add("@id",global::System.Data.SqlDbType.Int).Value=42;
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>invoke.ExecuteScalarAsync())).Number);
            }
            using(var invoke=new SqlCommand("dbo.multi",connection){CommandType=global::System.Data.CommandType.StoredProcedure}){
                invoke.Parameters.Add("@id",global::System.Data.SqlDbType.Int).Value=42;
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>invoke.ExecuteReaderAsync())).Number);
                Assert.Equal(1,adapter.SelectCalls);
            }
            using(var direct=new SqlCommand("SELECT Id FROM dbo.ledger",connection)){
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>direct.ExecuteScalarAsync())).Number);
            }
            using(var execute=new SqlCommand("EXEC dbo.read_ledger @id=42",connection)){
                Assert.Equal(42,await execute.ExecuteScalarAsync());
            }
            using(var dynamicSql=new SqlCommand("EXEC ('SELECT Id FROM dbo.ledger')",connection)){
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>dynamicSql.ExecuteScalarAsync())).Number);
            }
            policy.PublishPolicy(new(2,resources,[new(role.Id,role.Name,[new(database,SecurityPermission.Discover)])],
                [new(new(issuer.Id,"developers"),SecurityPrincipalKind.Group,role.Id)]));
            using(var revoked=new SqlCommand("dbo.read_ledger",connection){CommandType=global::System.Data.CommandType.StoredProcedure}){
                revoked.Parameters.Add("@id",global::System.Data.SqlDbType.Int).Value=42;
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>revoked.ExecuteScalarAsync())).Number);
            }
            Assert.Equal(2,adapter.SelectCalls);
        }finally{File.Delete(pin);}
        static DatabaseRoutineDefinition Procedure(string name,string body){
            var definition=$"CREATE PROCEDURE dbo.{name} @id int AS {body}";
            var parameter=new ParameterCatalog(1,"@id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
            return new("dbo",name,definition,new("dbo",name,RoutineKind.StoredProcedure,null,[parameter],[],definition,false,1,0));
        }
    },includeLoopbackAddress:true);

    private sealed class CatalogueAdapter(string name,IReadOnlyList<TableMetadata>? tables=null,bool allowMutationPreparation=false):IDatabaseAdapter{
        private int selectCalls;
        public int SelectCalls=>Volatile.Read(ref this.selectCalls);
        public string DatabaseName=>name;
        public IReadOnlyList<TableMetadata> GetTables()=>tables??[];
        public TableMetadata? FindTable(string name)=>this.GetTables().SingleOrDefault(table=>table.FullName==name||table.IdentifierKey==name);
        public QueryResult ExecuteSelect(string tableName,IReadOnlyList<string>? columns,Func<object,bool>? predicate,SessionContext session){
            Interlocked.Increment(ref this.selectCalls);
            var table=this.FindTable(tableName)??throw new InvalidOperationException("Unexpected table lookup.");
            return new(table.Columns,[[42]],-1);
        }
        public int ExecuteInsert(string tableName,IReadOnlyDictionary<string,object?>values,SessionContext session)=>throw new NotSupportedException();
        public int ExecuteUpdate(string tableName,IReadOnlyDictionary<string,object?>values,Func<object,bool>? predicate,SessionContext session)=>throw new NotSupportedException();
        public int ExecuteDelete(string tableName,Func<object,bool>? predicate,SessionContext session)=>throw new NotSupportedException();
        public void BeginTransaction(SessionContext session){
            if(!allowMutationPreparation){throw new NotSupportedException();}
            // このアダプターは認可検査前の準備だけを許し、行更新の呼び出しは拒否する。
        }
        public void CommitTransaction(SessionContext session)=>throw new NotSupportedException();
        public void RollbackTransaction(SessionContext session)=>throw new NotSupportedException();
    }
}
