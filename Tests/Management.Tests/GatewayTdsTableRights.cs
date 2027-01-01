using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.SqlClient;
using Seamless.Authentication;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Authorization;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Rdbms;
using Seamless.Security;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class GatewayTdsTableRights{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TdsDeleteAllAndTruncateRequireDifferentTableRights(bool versioned)=>VerifyDeleteAllAndTruncateRights(versioned);

    static Task VerifyDeleteAllAndTruncateRights(bool versioned)=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var compiler=global::Seamless.Database.Gateway.Tests.GeneratedAssemblyBuilderTests.Compiler(Path.Combine(root,"w"),Path.Combine(root,"c"));
        var options=global::Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var number=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var definition=new DatabaseCatalog("sales",[new("dbo",[new TableCatalog("Rows",[
            new(0,"Id",number,true){IdentitySeed=10,IdentityIncrement=2},new(1,"Value",number,false)],new("PK_Rows",[new("Id",false)]))])],"Japanese_CI_AS");
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"db"),compiler,options,[definition]);
        Assert.Equal(versioned,host.Transactions.IsVersioned);
        var engine=new SqlExecutionEngine(host.Databases);
        var adapter=(InProcessDatabaseAdapter)host.Databases.Resolve("sales").Adapter;
        var table=Assert.Single(adapter.GetTables());
        using var owner=new SessionContext(67,"sales");
        engine.Execute("INSERT dbo.Rows(Value) VALUES(1),(2)",owner);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var serverId=Guid.NewGuid();var databaseId=Guid.NewGuid();var schemaId=Guid.NewGuid();var tableId=Guid.NewGuid();
        var deleteRole=Guid.NewGuid();var alterRole=Guid.NewGuid();
        var deleter=new SecuritySubjectId(issuer.Id,"deleter");var alterer=new SecuritySubjectId(issuer.Id,"alterer");
        using var policy=new AuthorizationManager(new Seamless.Security.AuthorizationPolicySnapshot(1,
            [new(serverId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,serverId,SecurityResourceKind.Database,"sales"),
                new(schemaId,databaseId,SecurityResourceKind.Schema,"dbo"),new(tableId,schemaId,SecurityResourceKind.Table,"Rows")],
            [new(deleteRole,"deleter",[new(databaseId,SecurityPermission.Discover),new(tableId,SecurityPermission.Delete)]),
                new(alterRole,"alterer",[new(databaseId,SecurityPermission.Discover),new(tableId,SecurityPermission.Edit|SecurityPermission.Apply)])],
            [new(deleter,SecurityPrincipalKind.User,deleteRole),new(alterer,SecurityPrincipalKind.User,alterRole)]));
        var protection=new SqlGatewayAuthorization(verifier,
            name=>name=="sales"?databaseId:null,(target,id)=>ReferenceEquals(target,adapter)&&id==table.StableObjectId?tableId:null);
            using var tds=TdsServer.CreateAuthenticated(0,engine,certificate,protection,
                (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
            tds.Start();
            var pin=Path.Combine(root,"gateway.cer");
            await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
            var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog="sales",
                Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=20};
            settings["Server Certificate"]=pin;
            await using var deleteConnection=Connect(settings,deleter);
            await using var alterConnection=Connect(settings,alterer);
            await deleteConnection.OpenAsync();
            await alterConnection.OpenAsync();
            await VerifyRights(async (subject,sql,allowed)=>{
                using var command=new SqlCommand(sql,subject==deleter?deleteConnection:alterConnection);
                if(allowed){
                    await command.ExecuteNonQueryAsync();
                }else{
                    Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>command.ExecuteNonQueryAsync())).Number);
                }
            });
        async Task VerifyRights(Func<SecuritySubjectId,string,bool,Task> execute){
            await execute(deleter,"SELECT Id FROM dbo.Rows",false);
            await execute(deleter,"DELETE FROM dbo.Rows WHERE Id=10",false);
            await execute(deleter,"TRUNCATE TABLE dbo.Rows",false);
            Assert.Equal(new object?[]{10,12},Ids());
            Assert.Equal(12m,CurrentIdentity());
            await execute(deleter,"DELETE FROM dbo.Rows",true);
            Assert.Empty(Ids());
            Assert.Equal(12m,CurrentIdentity());
            engine.Execute("INSERT dbo.Rows(Value) VALUES(3)",owner);
            Assert.Equal(14,Assert.Single(Ids()));
            await execute(alterer,"DELETE FROM dbo.Rows",false);
            Assert.Equal(14,Assert.Single(Ids()));
            Assert.Equal(14m,CurrentIdentity());
            await execute(alterer,"TRUNCATE TABLE dbo.Rows",true);
            Assert.Empty(Ids());
            engine.Execute("INSERT dbo.Rows(Value) VALUES(4)",owner);
            Assert.Equal(10,Assert.Single(Ids()));
        }
        object?[] Ids()=>engine.Execute("SELECT Id FROM dbo.Rows ORDER BY Id",owner).Rows.Select(static row=>row[0]).ToArray();
        object? CurrentIdentity()=>Assert.Single(engine.Execute("SELECT IDENT_CURRENT(N'dbo.Rows')",owner).Rows)[0];
        SqlConnection Connect(SqlConnectionStringBuilder settings,SecuritySubjectId subject)=>new(settings.ConnectionString){
            AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")
        };
    },includeLoopbackAddress:true);
}
