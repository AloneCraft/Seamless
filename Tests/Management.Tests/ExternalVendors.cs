using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>取り込みの流れは、製品の名前を見ずに <see cref="ExternalVendor"/> だけで動く。</summary>
public sealed class ExternalVendors{
    private const string Password="ひみつ-7f3a";

    [Fact]public async Task ServiceUsesOnlyTheRegisteredVendor(){
        var store=new Credentials();
        var vendor=new Sample();
        var service=new ExternalTransferService(null,null,store,vendors:[vendor]);
        var connection=new ExternalConnectionRequest("Sample","host=db1",Password,SavePassword:true);

        var info=await service.ConnectAsync(connection,default);
        Assert.Equal(("Sample","db1","reader",false,true),(info.Provider,info.Server,info.UserName,info.IntegratedSecurity,info.PasswordSaved));
        Assert.Equal(["shop"],info.Databases);
        Assert.Equal(Password,store.Saved["Sample/db1/reader"]);

        var (preview,source)=await service.PrepareIdeSchemaAsync(new(connection with{Password=null,SavePassword=false},"shop","Shop"),default);
        Assert.Equal(new("app","Items",42),Assert.Single(preview.Tables));
        Assert.Contains(preview.Issues,issue=>issue.Code=="SAMPLE_TYPE"&&issue.Column=="Shape");
        Assert.DoesNotContain(Password,source,StringComparison.Ordinal);
        Assert.DoesNotContain(Password,System.Text.Json.JsonSerializer.Serialize(preview),StringComparison.Ordinal);

        var error=await Assert.ThrowsAsync<ManagementException>(()=>service.ConnectAsync(connection with{Provider="SqlServer"},default));
        Assert.Equal(("Unsupported","対応している製品は 見本 だけです。"),(error.Code,error.Message));
    }

    [Fact]public void SqlServerNeverShowsThePassword(){
        var vendor=ExternalVendor.Get("SqlServer");
        var endpoint=vendor.Resolve(new("SqlServer","Server=db1;Database=shop;User ID=reader",Password),new Credentials());
        Assert.Contains(Password,endpoint.ConnectionString,StringComparison.Ordinal);
        Assert.DoesNotContain(Password,endpoint.PublicText+endpoint.CredentialName+endpoint.Server,StringComparison.Ordinal);
        var error=Assert.Throws<ManagementException>(()=>vendor.Resolve(new("SqlServer","Server=db1;User ID=reader;Password="+Password),new Credentials()));
        Assert.DoesNotContain(Password,error.Message,StringComparison.Ordinal);
    }

    [Fact]public void QueriesDistinguishTrailingSpacesInOrdinalColumns(){
        var table=new TableCatalog("Items",[new(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(2,"Code",new(DatabaseTypeKind.String,true,SqlTypeName:"nvarchar",Collation:"Ordinal"),false)],new("PK_Items",[new("Id",false)]));
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(new("OrdinalText",[new("dbo",[table])],"Ordinal"),new ViewImportOptions(new SqlServerViewTranslator()));
        var file=Assert.Single(generated.Files);
        using var build=new RuntimeCompiler().Compile(new("ordinal-text",[new(file.RelativePath,file.Content)],[]));
        Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Select(item=>item.Message)));
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(build.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType(generated.TypeFullName,throwOnError:true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            var engine=new SqlExecutionEngine(new InProcessDatabaseAdapter(database));
            using var session=new SessionContext(1,"OrdinalText");
            engine.Execute("INSERT INTO dbo.Items (Id,Code) VALUES (1,N'a'),(2,N'a '),(3,N'A'),(4,N'')",session);
            foreach(var (code,id) in new[]{("a",1),("a ",2),("A",3),("",4)}){
                var result=engine.Execute($"SELECT Id FROM dbo.Items WHERE Code=N'{code}'",session);
                Assert.Equal(id,Assert.Single(result.Rows)[0]);
            }
        }finally{context.Unload();}
    }

    private sealed class Credentials:IExternalCredentialStore{
        public Dictionary<string,string> Saved{get;}=new(StringComparer.Ordinal);
        public string? Read(string target)=>this.Saved.GetValueOrDefault(target);
        public void Write(string target,string userName,string password)=>this.Saved[target]=password;
    }

    private sealed class Sample:ExternalVendor{
        internal override string Id=>"Sample";
        internal override string Name=>"見本";
        internal override DatabaseExporter Exporter=>throw new NotSupportedException();
        internal override ExternalEndpoint Resolve(ExternalConnectionRequest request,IExternalCredentialStore credentials)=>
            new(request.ConnectionString+";password="+(request.Password??credentials.Read("Sample/db1/reader")),request.ConnectionString,"Sample/db1/reader","db1","reader");
        internal override Task<string[]> DatabasesAsync(ExternalEndpoint endpoint,CancellationToken token)=>Task.FromResult<string[]>(["shop"]);
        internal override bool IsCancellation(Exception error)=>false;
        internal override Task<DatabaseCatalog> ReadCatalogAsync(ExternalEndpoint endpoint,string database,Action<string>? phase,CancellationToken token)=>
            Task.FromResult(new DatabaseCatalog(database,[new("app",[new("Items",[new(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false)],new("PK_Items",[new("Id",false)]))])],"Ordinal"){
                ImportIssues=[new(CompatibilityObjectKind.Column,"app","Items","Shape","SAMPLE_TYPE","この型は取り込めません。",[])]
            });
        internal override Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(ExternalEndpoint endpoint,string database,CancellationToken token)=>
            Task.FromResult<IReadOnlyDictionary<(string,string),long>>(new Dictionary<(string,string),long>{[("app","Items")]=42});
        internal override Task<IReadOnlyDictionary<string,SqlServerImportSizing>> MeasureTablesAsync(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,
            Action<string>? measured,CancellationToken token)=>throw new NotSupportedException();
        internal override IExternalImportSource OpenRows(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,bool capture,CancellationToken token)=>
            throw new NotSupportedException();
        internal override Task<IReadOnlyList<string>> CheckDestinationAsync(ExternalEndpoint endpoint,string database,DatabaseExportPlan? plan,CancellationToken token)=>
            throw new NotSupportedException();
    }
}
