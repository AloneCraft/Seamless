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
        Assert.Equal([new("app","Items",42),new("app","Notes",0)],preview.Tables);
        Assert.Contains(preview.Issues,issue=>issue.Code=="SAMPLE_TYPE"&&issue.Column=="Shape");
        Assert.DoesNotContain(Password,source,StringComparison.Ordinal);
        Assert.DoesNotContain(Password,System.Text.Json.JsonSerializer.Serialize(preview),StringComparison.Ordinal);

        var error=await Assert.ThrowsAsync<ManagementException>(()=>service.ConnectAsync(connection with{Provider="SqlServer"},default));
        Assert.Equal(("Unsupported","対応している製品は 見本 だけです。"),(error.Code,error.Message));
    }

    /// <summary>行の取り込み、途中で止めた取り込み、書けない表を外した書き出しが、見本の製品だけで通る。</summary>
    [Fact]public async Task RowsPassThroughTheRegisteredVendor(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),"vendor-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var vendor=new Sample();
        ExternalTransferService transfer=null!;
        transfer=new(service,null,new Credentials(),status=>{
            if(status is{State:"Running",Phase:"LoadingInterruptible",Rows:Sample.PauseAt}){transfer.Decide(owner,new(status.OperationId,ImportDecision.Pause));}
            else if(status is{State:"Running",Phase:"Paused"}){transfer.Decide(owner,new(status.OperationId,ImportDecision.KeepRows));}
        },[vendor]);
        var connection=new ExternalConnectionRequest("Sample","host=db1",Password);

        var part=await Import("Part",true);
        Assert.True(part.State=="Succeeded",part.Error);
        Assert.Equal([new("app","Items",Sample.PauseAt),new("app","Notes",0)],part.Report!.Tables);

        vendor.FailAfter=3;
        var failed=await Import("Broken",false);
        Assert.Equal(("Failed","見本の DB との通信が切れました。"),(failed.State,failed.Error));
        Assert.Null(service.FindDatabaseDefinition(owner,"Broken"));
        vendor.FailAfter=null;

        var whole=await Import("Whole",false);
        Assert.True(whole.State=="Succeeded",whole.Error);
        Assert.Equal([new("app","Items",Sample.ItemCount),new("app","Notes",2)],whole.Report!.Tables);

        var published=service.GetDefinition(owner,whole.Report.DefinitionId);
        var request=new DatabaseExportRequest("Whole",published.Definition.Id,published.Version,published.ArtifactHash,true,connection,"copy");
        var preview=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.Equal([new("app.Notes","見本には、長さの決まっていない文字の列がありません。",true)],preview.Notices);
        Assert.Equal(["app.Items"],preview.Tables);
        Assert.True(preview.CanExport);
        // 外す物があるときは、確かめるまで書かない。
        Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>transfer.ExportAsync(service,owner,request,preview.Token,false,default))).Code);
        // 書き出すと変わる所が、確かめた後に増えたときも書かない。
        vendor.Changed="空の文字は NULL になります。";
        Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>transfer.ExportAsync(service,owner,request,preview.Token,true,default))).Code);
        Assert.Empty(vendor.Written);
        preview=await transfer.PreviewExportAsync(service,owner,request,default);
        var issue=Assert.Single(preview.Issues);
        Assert.Equal(("app","Items","Id",vendor.Changed),(issue.Schema,issue.Name,issue.Column,issue.Difference));
        var written=await transfer.ExportAsync(service,owner,request,preview.Token,true,default);
        Assert.Equal(Sample.ItemCount,Assert.Single(written.Rows).Value);
        Assert.Equal(Enumerable.Range(1,Sample.ItemCount),vendor.Written.Order());

        vendor.Existing="copy";
        var blocked=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.False(blocked.CanExport);
        Assert.Contains(blocked.Notices,notice=>notice is{Object:"copy",CanOmit:false});

        async Task<ExternalTransferStatus> Import(string target,bool interruptible){
            var input=new ExternalImportPreviewRequest(connection,"shop",target);
            var confirmed=await transfer.PreviewAsync(owner,input,default);
            var status=transfer.Start(owner,new(input,confirmed.Token,null,false,Guid.NewGuid()){AllowPartialImport=interruptible});
            var limit=DateTime.UtcNow.AddMinutes(10);
            while(status.State=="Running"){
                Assert.True(DateTime.UtcNow<limit,"取り込みが終わりません: "+status.Phase);
                await Task.Delay(100);
                status=transfer.Status(status.OperationId);
            }
            return status;
        }
    }

    /// <summary>製品の失敗は、直し方の分かる文で返す。通信の失敗は、内側に OS の例外を持っていても同じ。</summary>
    [Fact]public async Task VendorFailuresAreExplained(){
        var service=new ExternalTransferService(null,null,new Credentials(),vendors:[new Sample{Refused=true}]);
        var error=await Assert.ThrowsAsync<ManagementException>(()=>service.ConnectAsync(new("Sample","host=db1",Password),default));
        Assert.Equal(("ExternalDatabase","見本の DB との通信が切れました。"),(error.Code,error.Message));

        // 誰も待っていない番号へつなぐ。
        using var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
        listener.Start();
        var port=((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var sql=new ExternalTransferService(null,null,new Credentials());
        error=await Assert.ThrowsAsync<ManagementException>(()=>sql.ConnectAsync(new("SqlServer",$"Server=tcp:127.0.0.1,{port};User ID=reader;Connect Timeout=5;ConnectRetryCount=0",Password),default));
        Assert.Equal("ExternalDatabase",error.Code);
        Assert.StartsWith("SQL Server につながりません。",error.Message,StringComparison.Ordinal);
    }

    /// <summary>Server が返す製品は、画面にも、接続の入力と文の作り方がある。</summary>
    [Fact]public void TheConnectionFormKnowsEveryVendor(){
        var directory=new DirectoryInfo(Environment.GetEnvironmentVariable("SEAMLESS_SOURCE_REPOSITORY")??AppContext.BaseDirectory);
        while(!File.Exists(Path.Combine(directory.FullName,"Seamless.slnx"))){directory=directory.Parent??throw new InvalidOperationException("リポジトリの場所が分かりません。");}
        var forms=File.ReadAllText(Path.Combine(directory.FullName,"tools","vscode-rel","ui","connection.js"));
        var written=System.Text.RegularExpressions.Regex.Matches(forms,@"^    (\w+): \{\r?$",System.Text.RegularExpressions.RegexOptions.Multiline).Select(static match=>match.Groups[1].Value);
        Assert.Equal(written.Order(StringComparer.Ordinal),ExternalVendor.All.Select(static vendor=>vendor.Id).Order(StringComparer.Ordinal));
    }

    [Fact]public void SqlServerNeverShowsThePassword(){
        var vendor=ExternalVendor.Get("SqlServer");
        var endpoint=vendor.Resolve(new("SqlServer","Server=db1;Database=shop;User ID=reader",Password),new Credentials());
        Assert.Contains(Password,endpoint.ConnectionString,StringComparison.Ordinal);
        Assert.DoesNotContain(Password,endpoint.PublicText+endpoint.CredentialName+endpoint.Server,StringComparison.Ordinal);
        var error=Assert.Throws<ManagementException>(()=>vendor.Resolve(new("SqlServer","Server=db1;User ID=reader;Password="+Password),new Credentials()));
        Assert.DoesNotContain(Password,error.Message,StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Ordinal",false)]
    [InlineData("Latin1_General_100_CI_AI_NOPAD",true)]
    [InlineData("Latin1_General_100_CI_AS_NOPAD",true)]
    [InlineData("Latin1_General_100_CS_AS_KS_WS_NOPAD",false)]
    [InlineData("Japanese_CS_AS_WS_NOPAD",false)]
    public void QueriesDistinguishTrailingSpaces(string collation,bool ignoresCase){
        var table=new TableCatalog("Items",[new(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(2,"Code",new(DatabaseTypeKind.String,true,SqlTypeName:"nvarchar",Collation:collation),false)],new("PK_Items",[new("Id",false)]));
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(new("OrdinalText",[new("dbo",[table])],collation),new ViewImportOptions(new SqlServerViewTranslator()));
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
                Assert.Equal(ignoresCase&&(id is 1 or 3)?[1,3]:[id],result.Rows.Select(static row=>(int)row[0]!).Order());
            }
        }finally{context.Unload();}
    }

    private sealed class Credentials:IExternalCredentialStore{
        public Dictionary<string,string> Saved{get;}=new(StringComparer.Ordinal);
        public string? Read(string target)=>this.Saved.GetValueOrDefault(target);
        public void Write(string target,string userName,string password)=>this.Saved[target]=password;
    }

    private sealed class SampleError(string message):Exception(message,new IOException("socket"));

    private sealed class Sample:ExternalVendor{
        internal const int PauseAt=10_000;
        internal const int ItemCount=10_500;
        internal bool Refused{get;init;}
        internal int? FailAfter{get;set;}
        internal string? Existing{get;set;}
        internal string? Changed{get;set;}
        internal List<int> Written{get;}=[];
        internal override string Id=>"Sample";
        internal override string Name=>"見本";
        internal override DatabaseExporter Exporter=>new SampleExporter(this.Written,this.Changed);
        internal override ExternalEndpoint Resolve(ExternalConnectionRequest request,IExternalCredentialStore credentials)=>
            new(request.ConnectionString+";password="+(request.Password??credentials.Read("Sample/db1/reader")),request.ConnectionString,"Sample/db1/reader","db1","reader");
        internal override Task<string[]> DatabasesAsync(ExternalEndpoint endpoint,CancellationToken token)=>
            this.Refused?throw new SampleError("closed"):Task.FromResult<string[]>(["shop"]);
        internal override bool IsCancellation(Exception error)=>false;
        internal override string? Explain(Exception error)=>error is SampleError?"見本の DB との通信が切れました。":null;
        internal override Task<DatabaseCatalog> ReadCatalogAsync(ExternalEndpoint endpoint,string database,Action<string>? phase,CancellationToken token)=>
            Task.FromResult(new DatabaseCatalog(database,[new("app",[
                new("Items",[new(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false)],new("PK_Items",[new("Id",false)])),
                new("Notes",[new(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),new(2,"Text",new(DatabaseTypeKind.String,true,SqlTypeName:"nvarchar",Collation:"Ordinal"),false)],
                    new("PK_Notes",[new("Id",false)])),
            ])],"Ordinal"){
                ImportIssues=[new(CompatibilityObjectKind.Column,"app","Items","Shape","SAMPLE_TYPE","この型は取り込めません。",[])]
            });
        internal override Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(ExternalEndpoint endpoint,string database,CancellationToken token)=>
            Task.FromResult<IReadOnlyDictionary<(string,string),long>>(new Dictionary<(string,string),long>{[("app","Items")]=42});
        internal override Task<IReadOnlyDictionary<string,SqlServerImportSizing>> MeasureTablesAsync(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,
            Action<string>? measured,CancellationToken token)=>
            Task.FromResult<IReadOnlyDictionary<string,SqlServerImportSizing>>(tables.ToDictionary(static table=>table.ObjectName,
                static _=>SqlServerImportSizer.Calculate(64,ItemCount),StringComparer.Ordinal));
        internal override IExternalImportSource OpenRows(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,bool capture,CancellationToken token)=>
            new SampleRows(tables,this.FailAfter);
        internal override Task<IReadOnlyList<string>> CheckDestinationAsync(ExternalEndpoint endpoint,string database,DatabaseExportPlan? plan,CancellationToken token)=>
            Task.FromResult<IReadOnlyList<string>>(database==this.Existing?["同じ名前の DB があります。"]:[]);
    }

    private sealed class SampleRows(IReadOnlyList<GeneratedTableBinding> tables,int? failAfter):IExternalImportSource{
        private readonly Dictionary<string,int> limits=tables.ToDictionary(static table=>table.ObjectName,static table=>table.SourceTable=="Items"?Sample.ItemCount:2,StringComparer.Ordinal);
        private readonly Dictionary<string,long> read=new(StringComparer.Ordinal);
        private Func<bool>? interrupt;
        public long CapturedRows=>this.limits.Values.Sum(static count=>(long)count);
        public IReadOnlyDictionary<string,long> RowsReadByTable=>this.read;
        public IEnumerable<TRow> ReadTable<TRow>(Seamless.Database.System.Keys.DatabaseObject key){
            var shape=GeneratedRecordShape.TryCreate(typeof(TRow))!;
            this.read[key.Name]=0;
            for(var id=1;id<=this.limits[key.Name];id++){
                if(this.interrupt?.Invoke()==true){throw new OperationCanceledException("取り込みを中断しました。");}
                if(id>failAfter){throw new SampleError("closed");}
                yield return (TRow)shape.Create(column=>column=="Id"?id:"備考"+id);
                this.read[key.Name]=id;
            }
        }
        public void StageForImport(DatabaseCatalog catalog,Func<bool> stop,Action<string,long> progress,CancellationToken token,Action<string>? completed=null){
            foreach(var (name,count) in this.limits){progress(name,count);completed?.Invoke(name);}
        }
        public void InterruptCapturedReadWhen(Func<bool> value)=>this.interrupt=value;
        public void KeepReadPrefix(CancellationToken token){
            this.interrupt=null;
            foreach(var name in this.limits.Keys.ToArray()){this.limits[name]=(int)this.read.GetValueOrDefault(name);}
            this.read.Clear();
        }
        public long MissingReferences(string schema,string table,ForeignKeyCatalog key,CancellationToken token)=>0;
        public void Complete(){}
        public void Dispose(){}
    }

    private sealed class SampleExporter(List<int> written,string? changed):DatabaseExporter{
        private static ExportTable[] Tables(SeamlessCatalog catalog,DatabaseExportOptions options)=>
            catalog.Tables.Where(table=>!options.ExcludedTables.Contains(table.Schema+"."+table.Name)).ToArray();
        internal override void ValidateName(string database){}
        internal override DatabaseExportPlan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures,CancellationToken token){
            var tables=Tables(catalog,options);
            foreach(var table in tables.Where(static table=>table.Name=="Notes")){failures.Add(new(table.Schema+"."+table.Name,"見本には、長さの決まっていない文字の列がありません。"));}
            return new(tables,[],changed is null?[]:[new(CompatibilityObjectKind.Column,"app","Items","Id","SAMPLE_CHANGE",changed,[])],null);
        }
        internal override Task<IReadOnlyDictionary<string,long>> ExportAsync(DatabaseContainer database,SeamlessCatalog catalog,DatabaseExportOptions options,
            IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token){
            var counts=new Dictionary<string,long>(StringComparer.Ordinal);
            // SDB010 は利用者のコードが DB を外部の処理へ渡すのを止める規則。書き出しの部品は DB を受け取る。
#pragma warning disable SDB010
            using var snapshot=ExportRowReader.BeginRead(database,token);
#pragma warning restore SDB010
            foreach(var table in Tables(catalog,options)){
                using var rows=new ExportRowReader(ExportRowReader.Rows(snapshot,table.ObjectName),table.Columns,progress,table.Schema+"."+table.Name);
                while(rows.Read()){written.Add(rows.GetInt32(0));}
                counts[table.Schema+"."+table.Name]=rows.Count;
            }
            finalizing?.Invoke();
            return Task.FromResult<IReadOnlyDictionary<string,long>>(counts);
        }
        internal override Task WriteScriptAsync(DatabaseContainer database,SeamlessCatalog catalog,string destination,DatabaseExportOptions options,
            IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token)=>throw new NotSupportedException();
    }
}
