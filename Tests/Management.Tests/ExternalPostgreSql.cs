using Npgsql;
using Seamless.Database.PostgreSql;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>PostgreSQL との接続、取り込み、書き出しを、管理画面と同じ口から確かめる。</summary>
public sealed class ExternalPostgreSql{
    private const string password="ひみつ-7f3a";
    private static readonly PostgreSqlVendor vendor=new();

    [Fact]public void ConnectionTextIsCheckedAndNeverShowsThePassword(){
        var endpoint=vendor.Resolve(new("PostgreSql","Host=db1;Username=reader;Database=shop",password),new Credentials());
        Assert.Equal(("db1:5432","reader","Seamless.Manager/PostgreSql/db1:5432/reader"),(endpoint.Server,endpoint.UserName,endpoint.CredentialName));
        Assert.Contains(password,endpoint.ConnectionString,StringComparison.Ordinal);
        Assert.DoesNotContain(password,endpoint.PublicText+endpoint.CredentialName+endpoint.Server,StringComparison.Ordinal);
        Assert.DoesNotContain("shop",endpoint.PublicText,StringComparison.Ordinal);
        // 書かなければ証明書を確かめる。書いてあれば、そのとおりにする。
        Assert.Equal(SslMode.VerifyFull,new NpgsqlConnectionStringBuilder(endpoint.ConnectionString).SslMode);
        foreach(var key in new[]{"SSL Mode","SslMode","sslmode"}){
            endpoint=vendor.Resolve(new("PostgreSql","Host=db1;Username=reader;"+key+"=Prefer",password),new Credentials());
            Assert.Equal(SslMode.Prefer,new NpgsqlConnectionStringBuilder(endpoint.ConnectionString).SslMode);
        }
        foreach(var text in new[]{"Host=db1;Username=reader;Password="+password,"Host=db1;Username=reader;SSL Password="+password,"Username=reader","Host=db1","Host=db1,db2;Username=reader","読めない文字"}){
            var error=Assert.Throws<ManagementException>(()=>vendor.Resolve(new("PostgreSql",text,"p"),new Credentials()));
            Assert.Equal("InvalidRequest",error.Code);
            Assert.DoesNotContain(password,error.Message,StringComparison.Ordinal);
        }
        Assert.Equal("Credential",Assert.Throws<ManagementException>(()=>vendor.Resolve(new("PostgreSql","Host=db1;Username=reader"),new Credentials())).Code);
    }

    [Fact]public async Task AnUnreachableServerIsExplained(){
        // 誰も待っていない番号へつなぐ。
        using var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
        listener.Start();
        var port=((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var service=new ExternalTransferService(null,null,new Credentials(),vendors:[vendor]);
        var error=await Assert.ThrowsAsync<ManagementException>(()=>service.ConnectAsync(new("PostgreSql",$"Host=127.0.0.1;Port={port};Username=reader",password),default));
        Assert.Equal("ExternalDatabase",error.Code);
        Assert.StartsWith("PostgreSQL につながりません。",error.Message,StringComparison.Ordinal);
    }

    /// <summary>画面には接続の文の欄が無いので、直し方は画面の選択の言葉で伝える。</summary>
    [Fact]public void EncryptionFailuresNameTheChoiceOnTheScreen(){
        foreach(var (error,choice) in new[]{
            (new NpgsqlException("Exception while performing SSL handshake",new System.Security.Authentication.AuthenticationException("証明書")),"「通信の暗号化」で「暗号化し、証明書は確かめない」を選んでください。"),
            (new NpgsqlException("SSL connection requested. No SSL enabled connection from this host is configured."),"「通信の暗号化」で「暗号化しない」を選んでください。")}){
            var message=vendor.Reason(error);
            Assert.EndsWith(choice,message,StringComparison.Ordinal);
            Assert.DoesNotContain("SSL Mode",message,StringComparison.Ordinal);
        }
    }

    [ExternalPostgreSqlFact]public async Task TablesComeInAndGoOutAgain(){
        await using var server=await Server.CreateAsync();
        await server.Run("""
            CREATE SCHEMA app;
            CREATE TABLE app.items(id integer PRIMARY KEY,note varchar(20),price numeric(9,2),made timestamp,bin bytea);
            INSERT INTO app.items SELECT i,'品'||i,i/4.0,'2024-02-29 12:30:15.123456',decode(lpad(to_hex(i),8,'0'),'hex') FROM generate_series(1,5000) i;
            CREATE TABLE app.lines(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,item integer NOT NULL REFERENCES app.items,ratio double precision);
            INSERT INTO app.lines(item,ratio) SELECT i,i/3.0 FROM generate_series(1,5000) i;
            CREATE TABLE public.class(id integer PRIMARY KEY,namespace integer NOT NULL REFERENCES app.items,note text);INSERT INTO public.class VALUES(1,10,'一'),(2,20,NULL),(3,20,'');
            CREATE TABLE app.zoned(id integer PRIMARY KEY,at timestamptz);INSERT INTO app.zoned VALUES(1,'2024-02-29 12:30:15+09');
            CREATE TABLE app.odd(id integer PRIMARY KEY,j jsonb);
            CREATE TABLE app.numbers(id integer PRIMARY KEY,n numeric(9,2));INSERT INTO app.numbers VALUES(1,'NaN');
            ANALYZE;
            """);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),"postgresql-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var transfer=new ExternalTransferService(service,null,new Credentials(),vendors:[vendor]);
        var connection=Server.Request;

        Assert.Contains(server.Name,(await transfer.ConnectAsync(connection,default)).Databases);
        // 同じ値で入れられない行があれば、何も公開しない。
        var refused=await Import("Refused");
        Assert.Equal("Failed",refused.State);
        Assert.Contains("NaN",refused.Error);
        Assert.Null(service.FindDatabaseDefinition(owner,"Refused"));
        await server.Run("DROP TABLE app.numbers;");
        var status=await Import("Shop");
        Assert.True(status.State=="Succeeded",status.Error);
        Assert.Equal([("class",3L),("items",5000L),("lines",5000L),("zoned",1L)],status.Report!.Tables.Select(static table=>(table.Name,table.Rows)).Order());

        await using var copy=new Server();
        var published=service.GetDefinition(owner,status.Report.DefinitionId);
        var request=new DatabaseExportRequest("Shop",published.Definition.Id,published.Version,published.ArtifactHash,true,connection,copy.Name);
        var preview=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.True(preview.CanExport,string.Join("\n",preview.Notices.Select(static notice=>notice.ToString())));
        Assert.Equal(("app.zoned",true),(Assert.Single(preview.Notices).Object,preview.Notices[0].CanOmit));
        Assert.Equal(["app.items","app.lines","public.class"],preview.Tables.Order());
        var written=await transfer.ExportAsync(service,owner,request,preview.Token,true,default);
        Assert.Equal([("app.items",5000L),("app.lines",5000L),("public.class",3L)],written.Rows.Select(static table=>(table.Key,table.Value)).Order());
        const string all="SELECT md5(string_agg(t::text,'|' ORDER BY id)) FROM ";
        foreach(var table in new[]{"app.items","app.lines","public.class"}){Assert.Equal(await server.Read(all+table+" t"),await copy.Read(all+table+" t"));}
        Assert.Equal("23503",(await Assert.ThrowsAsync<PostgresException>(()=>copy.Run("INSERT INTO app.lines(item) VALUES(0)"))).SqlState);
        Assert.Equal("23503",(await Assert.ThrowsAsync<PostgresException>(()=>copy.Run("INSERT INTO public.class(id,namespace) VALUES(4,0)"))).SqlState);
        // 同じ名前の DB があれば、下見で断る。
        var blocked=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.False(blocked.CanExport);
        Assert.Contains(blocked.Notices,notice=>notice.Object==copy.Name&&!notice.CanOmit);

        // SQL ファイルへの書き出しは、サーバーが無くてもできる。
        var file=new DatabaseExportRequest("Shop",published.Definition.Id,published.Version,published.ArtifactHash,true,null,null){Provider="PostgreSql"};
        preview=await transfer.PreviewExportAsync(service,owner,file,default);
        await using var script=(await transfer.ExportAsync(service,owner,file,preview.Token,true,default)).Script!;
        using var reader=new StreamReader(script);
        var text=await reader.ReadToEndAsync();
        Assert.Contains("COPY \"app\".\"items\"",text);
        Assert.EndsWith("COMMIT;\n",text);

        async Task<ExternalTransferStatus> Import(string target){
            var input=new ExternalImportPreviewRequest(connection,server.Name,target);
            var confirmed=await transfer.PreviewAsync(owner,input,default);
            Assert.Contains(confirmed.Issues,static issue=>issue.Name=="odd");
            var result=transfer.Start(owner,new(input,confirmed.Token,null,false,Guid.NewGuid()));
            var limit=DateTime.UtcNow.AddMinutes(5);
            while(result.State=="Running"){
                Assert.True(DateTime.UtcNow<limit,"取り込みが終わりません: "+result.Phase);
                await Task.Delay(100);
                result=transfer.Status(result.OperationId);
            }
            return result;
        }
    }

    [ExternalPostgreSqlFact]public async Task ServerFailuresAreExplained(){
        var service=new ExternalTransferService(null,null,new Credentials(),vendors:[vendor]);
        var missing=new NpgsqlConnectionStringBuilder(Server.Request.ConnectionString){Database="seamless_nothing_"+Guid.NewGuid().ToString("N")}.ConnectionString;
        var error=await Assert.ThrowsAsync<ManagementException>(()=>service.ConnectAsync(Server.Request with{ConnectionString=missing},default));
        Assert.Equal(("ExternalDatabase","DB を開けません。DB の名前を確かめてください。"),(error.Code,error.Message));
        // 書き出しの失敗は、どの表かが分かる文のまま出す。
        var reason="dbo.Items — PostgreSQL が断りました";
        Assert.Equal(reason,vendor.Reason(new InvalidDataException(reason,new PostgresException("duplicate key","ERROR","ERROR","23505"))));
    }

    /// <summary>使い捨ての DB。終わったら、自分の DB だけを消す。</summary>
    private sealed class Server:IAsyncDisposable{
        private static readonly NpgsqlConnectionStringBuilder settings=new(Environment.GetEnvironmentVariable(ExternalPostgreSqlFactAttribute.Variable)??""){Pooling=false};
        internal string Name{get;}="seamless_manager_"+Guid.NewGuid().ToString("N");
        /// <summary>管理画面に入れる形。パスワードは分けて渡す。</summary>
        internal static ExternalConnectionRequest Request{get;}=new("PostgreSql",new NpgsqlConnectionStringBuilder(settings.ConnectionString){Password=null,SslMode=settings.SslMode}.ConnectionString+";SSL Mode="+settings.SslMode,settings.Password??"unused");
        internal static async Task<Server> CreateAsync(){
            var result=new Server();
            await Execute(null,$"CREATE DATABASE {result.Name} TEMPLATE template0 ENCODING 'UTF8' LOCALE 'C'");
            return result;
        }
        internal async Task Run(string sql)=>await Execute(this.Name,sql);
        internal async Task<string?> Read(string sql)=>(await Execute(this.Name,sql))?.ToString();
        private static async Task<object?> Execute(string? database,string sql){
            await using var connection=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings.ConnectionString){Database=database??settings.Database??"postgres"}.ConnectionString);
            await connection.OpenAsync();
            await using var command=new NpgsqlCommand(sql,connection);
            return await command.ExecuteScalarAsync();
        }
        public async ValueTask DisposeAsync(){
            NpgsqlConnection.ClearAllPools();
            await Execute(null,$"DROP DATABASE IF EXISTS {this.Name} WITH (FORCE)");
        }
    }
    private sealed class Credentials:IExternalCredentialStore{
        public string? Read(string target)=>null;
        public void Write(string target,string userName,string password){}
    }
}
internal sealed class ExternalPostgreSqlFactAttribute:FactAttribute{
    internal const string Variable="SEAMLESS_POSTGRESQL_TEST_CONNECTION";
    public ExternalPostgreSqlFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))){this.Skip=Variable+"が未設定のため、実PostgreSQL連携は未検証です。";}
    }
}
