using Database.Verification.Tests;
using Microsoft.Data.SqlClient;
using System.Security.Cryptography.X509Certificates;
using Seamless.Authentication;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Gateway.Tests;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Security;
using Xunit.Abstractions;
namespace Management.Tests;
/// <summary>製品をまたぐ共通の正解にある手続きを、変換した C# のままゲートウェイで動かし、SQL Server の答えと比べる。</summary>
public sealed class CrossGateway(ITestOutputHelper output){
    [Fact]
    public Task CSharpProceduresGiveTheSameAnswers()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var tables=CrossProductFiles.Tables();
        var sources=CrossProductFiles.Sources();
        await using var real=await CrossProductServer.CreateAsync(tables,sources.Select(static source=>source.Sql));
        var catalog=await new SqlServerCatalogReader(real.ConnectionString).ReadForTransferAsync();
        static DatabaseType Plain(DatabaseType type)=>type.SqlTypeName=="bit"?type with{Kind=DatabaseTypeKind.Boolean,RuntimeType=null}:type with{RuntimeType=null};
        static ColumnCatalog[] Columns(IEnumerable<ColumnCatalog> columns)=>[..columns.Select(static column=>column with{Type=Plain(column.Type)})];
        catalog=new DatabaseCatalog("CrossProduct",[..catalog.Schemas.Where(static schema=>schema.Name=="dbo").Select(static schema=>new SchemaCatalog(schema.Name,
            [..schema.Tables.Select(static table=>new TableCatalog(table.Name,Columns(table.Columns),table.PrimaryKey,table.UniqueKeys,table.ForeignKeys,table.CheckConstraints))],
            [..schema.Views.Select(static view=>view with{Columns=Columns(view.Columns)})],
            [..schema.Routines.Select(static routine=>routine with{ReturnType=routine.ReturnType is null?null:Plain(routine.ReturnType),ResultColumns=Columns(routine.ResultColumns),
                Parameters=[..routine.Parameters.Select(static parameter=>parameter with{Type=Plain(parameter.Type)})]})]))],catalog.DefaultCollation){
            ImportedSqlAliases=catalog.ImportedSqlAliases};
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"cross-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache"));
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=256L<<20,PageSize=64<<10,SegmentSize=1<<20,MemorySize=1<<20};
        using var gateway=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,options,[]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var tokens=new OidcTokenVerifier(issuer.Settings);
        using var store=ManagementStore.Initialize(Path.Combine(root,"management"),"admin","TestPassword-123");
        var server=store.InstanceId;
        var subject=new SecuritySubjectId(issuer.Id,"importer");
        var now=DateTimeOffset.UtcNow;
        var ownerRole=new SecurityRole(Guid.NewGuid(),"importer",[new(server,SecurityPermission.ManageServer|SecurityPermission.CreateDatabase)]);
        using var policy=StoredAuthorization.Initialize(store,new(1,[new(server,null,SecurityResourceKind.Server,"host")],[ownerRole],[new(subject,SecurityPrincipalKind.User,ownerRole.Id)]),new(subject,"importer",[],now.AddHours(1),now),issuer.Settings);
        var authorization=new HttpGatewayAuthorization(tokens,(identity,cancellation)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
        },static _=>null){OwnerRegistry=gateway.Databases};
        using var tds=TdsServer.CreateAuthenticated(0,new(gateway.Databases),certificate,authorization,(identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        using(var owner=policy.CreateSession(new AuthenticatedIdentity(subject,"importer",[],now.AddHours(1),now)))
        using(var operation=owner.BeginOperation()){await gateway.Transactions.CreateDatabaseAsync(catalog,operation,server);}
        var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog="CrossProduct",Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=30};
        settings["Server Certificate"]=pin;
        var token=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database");
        await using var original=new SqlConnection(real.ConnectionString);
        await original.OpenAsync();
        var client=new CrossProductServer(settings.ConnectionString,tables,true);
        await using(var seed=new SqlConnection(settings.ConnectionString){AccessToken=token}){
            await seed.OpenAsync();
            foreach(var table in tables){if(table.Name is not("Work" or "Journal")){await client.Fill(seed,table);}}
        }
        var (same,different,refused)=(0,new List<string>(),0);
        var answers=CrossProductFiles.Answers().Cases.ToDictionary(static item=>item.Name);
        foreach(var source in sources.Where(static source=>source.Kind=="procedure")){
            var item=answers[source.Name];
            if(item.Refused is not null&&!item.Refused.StartsWith("PROCEDURE_UNORDERED",StringComparison.Ordinal)){refused++;continue;}
            var parameters=await CrossProductServer.Parameters(original,source.Name);
            foreach(var call in item.Calls){
                await using var connection=new SqlConnection(settings.ConnectionString){AccessToken=token};
                await connection.OpenAsync();
                string? difference;
                try{difference=CrossProductFiles.Difference(call.Stopped??call.Answer,await client.Ask(connection,source,parameters,call.Arguments??[],false));}
                catch(Exception error){difference="例外 "+error.Message;}
                if(difference is null){same++;}else{different.Add($"{source.Name} {(call.Arguments is null?"":string.Join(",",call.Arguments))} {item.Differs}\n  {difference}");}
            }
        }
        output.WriteLine($"同じ {same}|違う {different.Count}|断る {refused}");
        Assert.True(different.Count==0,$"同じ {same}|違う {different.Count}|断る {refused}\n"+string.Join("\n",different));
    });
}
