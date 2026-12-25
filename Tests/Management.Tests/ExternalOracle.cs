using System.Data.Common;
using Oracle.ManagedDataAccess.Client;
using Seamless.Database;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>Oracle との接続と書き出しを、管理画面と同じ口から確かめる。取り込みは、まだ無い。</summary>
public sealed class ExternalOracle{
    private const string password="ひみつ-7f3a";
    private static readonly OracleVendor vendor=new();

    [Fact]public void ConnectionTextIsCheckedAndNeverShowsThePassword(){
        var endpoint=vendor.Resolve(new("Oracle","Data Source=db1:1521/shop;User Id=writer",password),new Credentials());
        Assert.Equal(("db1:1521/shop","writer","Seamless.Manager/Oracle/db1:1521/shop/writer"),(endpoint.Server,endpoint.UserName,endpoint.CredentialName));
        Assert.Contains(password,endpoint.ConnectionString,StringComparison.Ordinal);
        Assert.DoesNotContain(password,endpoint.PublicText+endpoint.CredentialName+endpoint.Server,StringComparison.Ordinal);
        foreach(var text in new[]{"Password="+password,"Proxy Password="+password,"Wallet Password="+password}.Select(static secret=>"Data Source=db1/shop;User Id=writer;"+secret)
            .Concat(["User Id=writer","Data Source=db1/shop","Data Source=db1/shop;User Id=/","Data Source=db1/shop;User Id=writer;Foo=1","Data Source=db1/shop;User Id=writer;Pooling=abc","Data Source=db1/shop;User Id=writer;Encrypt=たぶん","読めない文字"])){
            var error=Assert.Throws<ManagementException>(()=>vendor.Resolve(new("Oracle",text,"p"),new Credentials()));
            Assert.Equal("InvalidRequest",error.Code);
            Assert.DoesNotContain(password,error.Message,StringComparison.Ordinal);
        }
        Assert.Equal("Credential",Assert.Throws<ManagementException>(()=>vendor.Resolve(new("Oracle","Data Source=db1/shop;User Id=writer"),new Credentials())).Code);
    }

    /// <summary>接続の部品の初めの設定では、通信が暗号化されない。証明書を使う通信のほかは、暗号化を必ず求める。</summary>
    [Theory]
    [InlineData("db1:1521/shop",true)]
    [InlineData("tcpserver:1521/shop",true)]
    [InlineData("tcp://db1:1521/tcps",true)]
    [InlineData("(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=tcps)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=shop)))",true)]
    [InlineData("(DESCRIPTION=(ADDRESS=(PROTOCOL=TCPS)(HOST=db1)(PORT=2484))(ADDRESS=(PROTOCOL = tcp)(HOST=db2)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=shop)))",true)]
    [InlineData("(DESCRIPTION=(ADDRESS=(PROTOCOL = tcps)(HOST=db1)(PORT=2484))(CONNECT_DATA=(SERVICE_NAME=shop)))",false)]
    [InlineData("tcps://db1:2484/shop",false)]
    public void EncryptionIsRequiredWithoutCertificates(string source,bool required){
        var settings=new OracleConnectionStringBuilder{DataSource=source,UserID="writer",Password="p"};
        using var connection=OracleVendor.Connection(settings.ConnectionString);
        Assert.Equal(required,connection.SqlNetEncryptionClient=="REQUIRED");
    }

    /// <summary>暗号化しないことも選べる。選んだことは、保存する文にも残る。</summary>
    [Theory]
    [InlineData("",true)]
    [InlineData(";Encrypt=True",true)]
    [InlineData(";encrypt=false",false)]
    public void EncryptionCanBeTurnedOff(string choice,bool required){
        var endpoint=vendor.Resolve(new("Oracle","Data Source=db1:1521/shop;User Id=writer"+choice,password),new Credentials());
        Assert.Equal(!required,endpoint.PublicText.Contains("Encrypt=False",StringComparison.Ordinal));
        Assert.DoesNotContain(password,endpoint.PublicText,StringComparison.Ordinal);
        using var connection=OracleVendor.Connection(endpoint.ConnectionString);
        Assert.Equal(required?"REQUIRED":"REJECTED",connection.SqlNetEncryptionClient);
        // 保存した文から、もう一度つないでも、同じ指定になる。
        Assert.Equal(endpoint,vendor.Resolve(new("Oracle",endpoint.PublicText,password),new Credentials()));
    }

    [Fact]public async Task AnUnreachableServerIsExplained(){
        // 誰も待っていない番号へつなぐ。
        using var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
        listener.Start();
        var port=((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Assert.StartsWith("Oracle につながりません。",await Refused($"Data Source=127.0.0.1:{port}/shop;User Id=writer"),StringComparison.Ordinal);
        Assert.StartsWith("Data Source のサーバーが見つかりません。",await Refused("Data Source=nosuchname;User Id=writer"),StringComparison.Ordinal);
    }

    [Fact]public async Task ImportsAreRefusedForNow(){
        var service=new ExternalTransferService(null,null,new Credentials(),vendors:[vendor]);
        var error=await Assert.ThrowsAsync<ManagementException>(()=>service.PrepareIdeSchemaAsync(new(new("Oracle","Data Source=db1/shop;User Id=writer",password),"SHOP","Shop"),default));
        Assert.Equal(("Unsupported","Oracle からの取り込みは、まだできません。"),(error.Code,error.Message));
    }

    [ExternalOracleFact]public async Task ServerFailuresAreExplained(){
        Assert.StartsWith("Oracle にログインできません。",await Refused($"Data Source={Server.Address};User Id=system"),StringComparison.Ordinal);
        Assert.Contains("指定したサービスがありません。",await Refused($"Data Source={Server.Address[..Server.Address.IndexOf('/')]}/nosuchservice;User Id=system"),StringComparison.Ordinal);
        // 接続の部品が、本当に暗号化した。
        await using var connection=OracleVendor.Connection(vendor.Resolve(Server.Request,new Credentials()).ConnectionString);
        await connection.OpenAsync();
        Assert.True(connection.IsNNEEncrypted);
        await using var plain=OracleVendor.Connection(vendor.Resolve(Server.Request with{ConnectionString=Server.Request.ConnectionString+";Encrypt=False"},new Credentials()).ConnectionString);
        await plain.OpenAsync();
        Assert.False(plain.IsNNEEncrypted);
    }

    [ExternalOracleFact]public async Task TablesGoOut(){
        await using var server=new Server();
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),"oracle-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var transfer=new ExternalTransferService(service,null,new Credentials(),vendors:[new Source(),vendor]);
        // Oracle からの取り込みがまだ無いので、試験の中の製品から表を入れる。
        var input=new ExternalImportPreviewRequest(new("Source","any","p"),"shop","Shop");
        var confirmed=await transfer.PreviewAsync(owner,input,default);
        var status=transfer.Start(owner,new(input,confirmed.Token,null,false,Guid.NewGuid()));
        var limit=DateTime.UtcNow.AddMinutes(5);
        while(status.State=="Running"){
            Assert.True(DateTime.UtcNow<limit,"取り込みが終わりません: "+status.Phase);
            await Task.Delay(100);
            status=transfer.Status(status.OperationId);
        }
        Assert.True(status.State=="Succeeded",status.Error);
        var published=service.GetDefinition(owner,status.Report!.DefinitionId);
        var request=new DatabaseExportRequest("Shop",published.Definition.Id,published.Version,published.ArtifactHash,true,Server.Request,server.Name);
        var preview=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.True(preview.CanExport,string.Join("\n",preview.Notices.Select(static notice=>notice.ToString())));
        Assert.Equal(["app.Items","app.Lines"],preview.Tables.Order());
        var written=await transfer.ExportAsync(service,owner,request,preview.Token,true,default);
        Assert.Equal([("app.Items",(long)Source.Count),("app.Lines",Source.Count)],written.Rows.Select(static table=>(table.Key,table.Value)).Order());
        var name="\""+server.Name+"_app\".";
        Assert.Equal(FormattableString.Invariant($"{Source.Count}|{Source.Count}"),await server.Read("SELECT COUNT(*)||'|'||SUM(CASE WHEN \"Note\"=N'品'||\"Id\" THEN 1 END) FROM "+name+"\"Items\""));
        Assert.Equal(2291,(await Assert.ThrowsAsync<OracleException>(()=>server.Read("INSERT INTO "+name+"\"Lines\"(\"Id\",\"Item\") VALUES(0,0)"))).Number);
        Assert.Contains(server.Name+"_app",(await transfer.ConnectAsync(Server.Request,default)).Databases);
        // 同じ名前の利用者がいれば、下見で断る。
        var blocked=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.False(blocked.CanExport);
        Assert.Contains(blocked.Notices,notice=>notice.Object==server.Name&&!notice.CanOmit);

        // SQL ファイルへの書き出しは、サーバーが無くてもできる。
        var file=new DatabaseExportRequest("Shop",published.Definition.Id,published.Version,published.ArtifactHash,true,null,null){Provider="Oracle"};
        preview=await transfer.PreviewExportAsync(service,owner,file,default);
        await using var script=(await transfer.ExportAsync(service,owner,file,preview.Token,true,default)).Script!;
        using var reader=new StreamReader(script);
        Assert.Contains("CREATE TABLE \"Shop_app\".\"Items\"",await reader.ReadToEndAsync(),StringComparison.Ordinal);
    }

    private static async Task<string> Refused(string connection){
        var service=new ExternalTransferService(null,null,new Credentials(),vendors:[vendor]);
        var error=await Assert.ThrowsAsync<ManagementException>(()=>service.ConnectAsync(new("Oracle",connection,password),default));
        Assert.Equal("ExternalDatabase",error.Code);
        Assert.DoesNotContain(password,error.Message,StringComparison.Ordinal);
        return error.Message;
    }

    /// <summary>1つの試験の書き出し先。終わったら、この名前で始まる利用者だけを消す。</summary>
    private sealed class Server:IAsyncDisposable{
        private static readonly DbConnectionStringBuilder settings=new(){ConnectionString=Environment.GetEnvironmentVariable(ExternalOracleFactAttribute.Variable)??""};
        internal static string Address=>(string)settings["Data Source"];
        internal static ExternalConnectionRequest Request=>new("Oracle",$"Data Source={Address};User Id={settings["User Id"]}",(string)settings["Password"]);
        internal string Name{get;}="seamless_"+Guid.NewGuid().ToString("N");
        internal async Task<string> Read(string sql){
            await using var connection=OracleVendor.Connection(vendor.Resolve(Request,new Credentials()).ConnectionString);
            await connection.OpenAsync();
            await using var command=new OracleCommand(sql,connection);
            return Convert.ToString(await command.ExecuteScalarAsync(),System.Globalization.CultureInfo.InvariantCulture)??"";
        }
        public async ValueTask DisposeAsync(){
            foreach(var user in (await this.Read("SELECT LISTAGG(username,',') FROM all_users WHERE username LIKE '"+this.Name.Replace("_","!_",StringComparison.Ordinal)+"%' ESCAPE '!'")).Split(',',StringSplitOptions.RemoveEmptyEntries)){
                await this.Read("DROP USER \""+user+"\" CASCADE");
            }
        }
    }

    private sealed class Credentials:IExternalCredentialStore{
        public string? Read(string target)=>null;
        public void Write(string target,string userName,string password)=>throw new InvalidOperationException();
    }

    /// <summary>表を2つだけ持つ、取り込み元の代わり。</summary>
    private sealed class Source:ExternalVendor{
        internal const int Count=300;
        internal override string Id=>"Source";
        internal override string Name=>"見本";
        internal override DatabaseExporter Exporter=>throw new NotSupportedException();
        internal override ExternalEndpoint Resolve(ExternalConnectionRequest request,IExternalCredentialStore credentials)=>new("any","any","any","any","reader");
        internal override Task<string[]> DatabasesAsync(ExternalEndpoint endpoint,CancellationToken token)=>Task.FromResult<string[]>(["shop"]);
        internal override bool IsCancellation(Exception error)=>false;
        internal override string? Explain(Exception error)=>null;
        internal override Task<DatabaseCatalog> ReadCatalogAsync(ExternalEndpoint endpoint,string database,Action<string>? phase,CancellationToken token){
            var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
            return Task.FromResult(new DatabaseCatalog(database,[new("app",[
                new("Items",[new(1,"Id",integer,false),new(2,"Note",new(DatabaseTypeKind.String,true,20,SqlTypeName:"nvarchar",Collation:"Ordinal"),false)],new("PK_Items",[new("Id",false)])),
                new("Lines",[new(1,"Id",integer,false),new(2,"Item",integer,false)],new("PK_Lines",[new("Id",false)]),foreignKeys:[new("FK_Lines","app","Items",[("Item","Id")],"NO_ACTION","NO_ACTION")])
            ])],"Ordinal"));
        }
        internal override Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(ExternalEndpoint endpoint,string database,CancellationToken token)=>
            Task.FromResult<IReadOnlyDictionary<(string,string),long>>(new Dictionary<(string,string),long>());
        internal override Task<IReadOnlyDictionary<string,SqlServerImportSizing>> MeasureTablesAsync(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,Action<string>? measured,CancellationToken token)=>
            Task.FromResult<IReadOnlyDictionary<string,SqlServerImportSizing>>(tables.ToDictionary(static table=>table.ObjectName,static _=>SqlServerImportSizer.Calculate(64,Count),StringComparer.Ordinal));
        internal override IExternalImportSource OpenRows(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,bool capture,CancellationToken token)=>new Rows(tables);
        internal override Task<IReadOnlyList<string>> CheckDestinationAsync(ExternalEndpoint endpoint,string database,DatabaseExportPlan? plan,CancellationToken token)=>throw new NotSupportedException();
    }
    private sealed class Rows(IReadOnlyList<GeneratedTableBinding> tables):IExternalImportSource{
        private readonly Dictionary<string,long> read=new(StringComparer.Ordinal);
        public long CapturedRows=>Source.Count*tables.Count;
        public IReadOnlyDictionary<string,long> RowsReadByTable=>this.read;
        public IEnumerable<TRow> ReadTable<TRow>(Seamless.Database.System.Keys.DatabaseObject key){
            var shape=GeneratedRecordShape.TryCreate(typeof(TRow))!;
            for(var id=1;id<=Source.Count;id++){
                yield return (TRow)shape.Create(column=>column=="Note"?"品"+id:id);
                this.read[key.Name]=id;
            }
        }
        public void StageForImport(DatabaseCatalog catalog,Func<bool> stop,Action<string,long> progress,CancellationToken token,Action<string>? completed=null){
            foreach(var table in tables){
                progress(table.ObjectName,Source.Count);
                completed?.Invoke(table.ObjectName);
            }
        }
        public void InterruptCapturedReadWhen(Func<bool> value){}
        public void KeepReadPrefix(CancellationToken token)=>throw new NotSupportedException();
        public long MissingReferences(string schema,string table,ForeignKeyCatalog key,CancellationToken token)=>0;
        public void Complete(){}
        public void Dispose(){}
    }
}

internal sealed class ExternalOracleFactAttribute:FactAttribute{
    internal const string Variable="SEAMLESS_ORACLE_TEST_CONNECTION";
    public ExternalOracleFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))){this.Skip=Variable+"が未設定のため、実Oracle連携は未検証です。";}
    }
}
