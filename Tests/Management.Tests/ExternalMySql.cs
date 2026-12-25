using MySqlConnector;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>MySQL との接続、取り込み、書き出しを、管理画面と同じ口から確かめる。</summary>
public sealed class ExternalMySql{
    private const string password="ひみつ-7f3a";
    private static readonly MySqlVendor vendor=new();

    [Fact]public void ConnectionTextIsCheckedAndNeverShowsThePassword(){
        var endpoint=vendor.Resolve(new("MySql","Server=db1;User ID=reader;Database=shop",password),new Credentials());
        Assert.Equal(("db1:3306","reader","Seamless.Manager/MySql/db1:3306/reader"),(endpoint.Server,endpoint.UserName,endpoint.CredentialName));
        Assert.Contains(password,endpoint.ConnectionString,StringComparison.Ordinal);
        Assert.DoesNotContain(password,endpoint.PublicText+endpoint.CredentialName+endpoint.Server,StringComparison.Ordinal);
        Assert.DoesNotContain("shop",endpoint.PublicText,StringComparison.Ordinal);
        // 書かなければ証明書を確かめる。書いてあれば、そのとおりにする。
        Assert.Equal(MySqlSslMode.VerifyFull,new MySqlConnectionStringBuilder(endpoint.ConnectionString).SslMode);
        foreach(var key in new[]{"SSL Mode","SslMode","sslmode"}){
            endpoint=vendor.Resolve(new("MySql","Server=db1;User ID=reader;"+key+"=Required",password),new Credentials());
            Assert.Equal(MySqlSslMode.Required,new MySqlConnectionStringBuilder(endpoint.ConnectionString).SslMode);
        }
        foreach(var text in new[]{"Server=db1;User ID=reader;Password="+password,"Server=db1;User ID=reader;CertificatePassword="+password,"User ID=reader","Server=db1","Server=db1,db2;User ID=reader","Server=db1;User ID=reader;Port=0","Server=db1;User ID=reader;Port=99999","読めない文字"}){
            var error=Assert.Throws<ManagementException>(()=>vendor.Resolve(new("MySql",text,"p"),new Credentials()));
            Assert.Equal("InvalidRequest",error.Code);
            Assert.DoesNotContain(password,error.Message,StringComparison.Ordinal);
        }
        Assert.Equal("Credential",Assert.Throws<ManagementException>(()=>vendor.Resolve(new("MySql","Server=db1;User ID=reader"),new Credentials())).Code);
    }

    [Fact]public async Task AnUnreachableServerIsExplained(){
        // 誰も待っていない番号へつなぐ。
        using var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
        listener.Start();
        var port=((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        Assert.StartsWith("MySQL の返事が時間内に来ませんでした。",(await Fails($"Server=127.0.0.1;Port={port};User ID=reader;Connection Timeout=1")).Message,StringComparison.Ordinal);
        listener.Stop();
        Assert.StartsWith("MySQL につながりません。",(await Fails($"Server=127.0.0.1;Port={port};User ID=reader")).Message,StringComparison.Ordinal);
    }

    [ExternalMySqlFact]public async Task ServerFailuresAreExplained(){
        var text=Server.Request.ConnectionString;
        var user="seamless_"+Guid.NewGuid().ToString("N")[..12];
        await Server.Execute(null,$"CREATE USER '{user}'@'%' IDENTIFIED BY '{password}'");
        try{
            var limited=new MySqlConnectionStringBuilder(text){UserID=user}.ConnectionString;
            Assert.StartsWith("MySQL にログインできません。",(await Fails(limited,"違う")).Message,StringComparison.Ordinal);
            Assert.StartsWith("DB を開くか作る権限がありません。",(await Fails(new MySqlConnectionStringBuilder(limited){Database="mysql"}.ConnectionString,password)).Message,StringComparison.Ordinal);
            // 見えない DB は、一覧に出さない。
            Assert.Empty((await Service().ConnectAsync(new("MySql",limited,password),default)).Databases);
            // 初めの設定では、SUPER の無い利用者は関数を作れない。
            await using(var own=await Server.CreateAsync()){
                await Server.Execute(null,$"GRANT ALL ON {own.Name}.* TO '{user}'@'%'");
                await using var connection=new MySqlConnection(new MySqlConnectionStringBuilder(limited){Password=password,Database=own.Name,Pooling=false}.ConnectionString);
                await connection.OpenAsync();
                await using var command=new MySqlCommand("SELECT @@log_bin AND NOT @@log_bin_trust_function_creators",connection);
                if(Convert.ToInt32(await command.ExecuteScalarAsync())==1){
                    command.CommandText="CREATE FUNCTION one() RETURNS int DETERMINISTIC NO SQL RETURN 1";
                    var refused=await Assert.ThrowsAsync<MySqlException>(()=>command.ExecuteNonQueryAsync());
                    Assert.StartsWith("この利用者は、MySQL に関数を作れません。",vendor.Reason(refused),StringComparison.Ordinal);
                    // 書き出しの失敗では、どの定義かと、作りかけの DB が残ったことも消さずに見せる。
                    var named=new InvalidDataException("`one` を書き出せません。",refused);
                    Assert.StartsWith("`one` を書き出せません。 この利用者は、MySQL に関数を作れません。",vendor.Reason(named),StringComparison.Ordinal);
                    Assert.StartsWith("手で消してください。 `one` を書き出せません。 この利用者は、",vendor.Reason(new InvalidDataException("手で消してください。",named)),StringComparison.Ordinal);
                }
            }
            await Server.Execute(null,$"ALTER USER '{user}'@'%' ACCOUNT LOCK");
            Assert.StartsWith("この利用者は、MySQL で使えないように止められています。",(await Fails(limited,password)).Message,StringComparison.Ordinal);
            await Server.Execute(null,$"ALTER USER '{user}'@'%' ACCOUNT UNLOCK PASSWORD EXPIRE");
            Assert.StartsWith("この利用者のパスワードは、期限が切れています。",(await Fails(limited,password)).Message,StringComparison.Ordinal);
        }finally{await Server.Execute(null,$"DROP USER '{user}'@'%'");}
        Assert.Equal("DB を開けません。DB の名前を確かめてください。",(await Fails(new MySqlConnectionStringBuilder(text){Database="seamless_nothing_"+Guid.NewGuid().ToString("N")}.ConnectionString,Server.Request.Password)).Message);
        // 画面には接続の文の欄が無いので、直し方は画面の選択の言葉で伝える。試験のサーバーの証明書は、自分で作った物。
        var certificate=(await Fails(new MySqlConnectionStringBuilder(text){SslMode=MySqlSslMode.VerifyFull}.ConnectionString,Server.Request.Password)).Message;
        Assert.EndsWith("「通信の暗号化」で「暗号化し、証明書は確かめない」を選んでください。",certificate,StringComparison.Ordinal);
    }

    [ExternalMySqlFact]public async Task TablesComeInAndGoOutAgain(){
        await using var server=await Server.CreateAsync();
        await server.Run("CREATE TABLE items(id int PRIMARY KEY,note varchar(20),price decimal(9,2),made datetime(6),bin varbinary(8),flag tinyint(1),code char(36)) COLLATE utf8mb4_0900_ai_ci");
        await server.Run("INSERT INTO items WITH RECURSIVE n(i) AS(SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<900) SELECT i,CONCAT('品',i),i/4,'2024-02-29 12:30:15.123456',UNHEX(LPAD(HEX(i),8,'0')),i MOD 3,IF(i=1,'GUID でない文字',UUID()) FROM n");
        await server.Run("CREATE TABLE `lines`(id bigint AUTO_INCREMENT PRIMARY KEY,item int NOT NULL,ratio double,FOREIGN KEY(item) REFERENCES items(id))");
        await server.Run("INSERT INTO `lines`(item,ratio) SELECT id,id/3e0 FROM items");
        await server.Run("CREATE TABLE class(id int PRIMARY KEY,namespace int NOT NULL,note text,FOREIGN KEY(namespace) REFERENCES items(id))");
        await server.Run("INSERT INTO class VALUES(1,10,'一'),(2,20,NULL),(3,20,'')");
        await server.Run("CREATE TABLE zoned(id int PRIMARY KEY,at timestamp)");
        await server.Run("INSERT INTO zoned VALUES(1,'2024-02-29 12:30:15')");
        await server.Run("CREATE TABLE odd(id int PRIMARY KEY,j json)");
        await server.Run("CREATE TABLE days(id int PRIMARY KEY,d date)");
        await server.Run("INSERT INTO days VALUES(1,'0000-00-00')");
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),"mysql-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var transfer=Service(service);
        var connection=Server.Request;

        Assert.Contains(server.Name,(await transfer.ConnectAsync(connection,default)).Databases);
        // 同じ値で入れられない行があれば、何も公開しない。
        var refused=await Import("Refused");
        Assert.Equal("Failed",refused.State);
        Assert.Contains("暦に無い日付",refused.Error);
        Assert.Null(service.FindDatabaseDefinition(owner,"Refused"));
        await server.Run("DROP TABLE days");
        var status=await Import("Shop");
        Assert.True(status.State=="Succeeded",status.Error);
        Assert.Equal([("class",3L),("items",900L),("lines",900L),("zoned",1L)],status.Report!.Tables.Select(static table=>(table.Name,table.Rows)).Order());

        await using var copy=new Server();
        var published=service.GetDefinition(owner,status.Report.DefinitionId);
        var request=new DatabaseExportRequest("Shop",published.Definition.Id,published.Version,published.ArtifactHash,true,connection,copy.Name);
        var preview=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.True(preview.CanExport,string.Join("\n",preview.Notices.Select(static notice=>notice.ToString())));
        Assert.Equal(("dbo.zoned",true),(Assert.Single(preview.Notices,static notice=>notice.CanOmit).Object,preview.Notices.Single(static notice=>notice.CanOmit).CanOmit));
        Assert.Equal(["dbo.class","dbo.items","dbo.lines"],preview.Tables.Order());
        var written=await transfer.ExportAsync(service,owner,request,preview.Token,true,default);
        Assert.Equal([("dbo.class",3L),("dbo.items",900L),("dbo.lines",900L)],written.Rows.Select(static table=>(table.Key,table.Value)).Order());
        foreach(var (table,columns) in new[]{("items","id,note,price,made,HEX(bin),flag+0,code"),("`lines`","id,item,ratio"),("class","id,namespace,note")}){
            var all=$"SELECT CONCAT(COUNT(*),' ',SUM(CRC32(CONCAT_WS('|',{string.Join(",",columns.Split(',').Select(static column=>$"IFNULL({column},'なし')"))})))) FROM {table}";
            Assert.Equal(await server.Read(all),await copy.Read(all));
        }
        Assert.Equal(MySqlErrorCode.NoReferencedRow2,(await Assert.ThrowsAsync<MySqlException>(()=>copy.Run("INSERT INTO `lines`(item) VALUES(0)"))).ErrorCode);
        // 同じ名前の DB があれば、下見で断る。
        var blocked=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.False(blocked.CanExport);
        Assert.Contains(blocked.Notices,notice=>notice.Object==copy.Name&&!notice.CanOmit);

        // SQL ファイルへの書き出しは、サーバーが無くてもできる。
        var file=new DatabaseExportRequest("Shop",published.Definition.Id,published.Version,published.ArtifactHash,true,null,null){Provider="MySql"};
        preview=await transfer.PreviewExportAsync(service,owner,file,default);
        await using var script=(await transfer.ExportAsync(service,owner,file,preview.Token,true,default)).Script!;
        using var reader=new StreamReader(script);
        var text=await reader.ReadToEndAsync();
        Assert.Contains("INSERT INTO `items`",text);
        Assert.Contains("FOREIGN KEY",text);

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

    private static ExternalTransferService Service(Seamless.Management.Server.ManagementService? service=null)=>new(service,null,new Credentials(),vendors:[vendor]);
    private static async Task<ManagementException> Fails(string connection,string? secret=null){
        var error=await Assert.ThrowsAsync<ManagementException>(()=>Service().ConnectAsync(new("MySql",connection,secret??password),default));
        Assert.Equal("ExternalDatabase",error.Code);
        return error;
    }

    /// <summary>使い捨ての DB。終わったら、自分の DB だけを消す。</summary>
    private sealed class Server:IAsyncDisposable{
        private static readonly MySqlConnectionStringBuilder settings=new(Environment.GetEnvironmentVariable(ExternalMySqlFactAttribute.Variable)??""){Pooling=false};
        internal string Name{get;}="seamless_manager_"+Guid.NewGuid().ToString("N");
        /// <summary>管理画面に入れる形。パスワードは分けて渡す。</summary>
        internal static ExternalConnectionRequest Request{get;}=Split();
        private static ExternalConnectionRequest Split(){
            var shown=new MySqlConnectionStringBuilder(settings.ConnectionString){SslMode=settings.SslMode};
            shown.Remove("Password");
            return new("MySql",shown.ConnectionString,settings.Password);
        }
        internal static async Task<Server> CreateAsync(){
            var result=new Server();
            await Execute(null,$"CREATE DATABASE {result.Name}");
            return result;
        }
        // 0000-00-00 は、初めの sql_mode では入れられない。
        internal async Task Run(string sql)=>await Execute(this.Name,"SET SESSION sql_mode='',cte_max_recursion_depth=100000;"+sql);
        internal async Task<string?> Read(string sql)=>(await Execute(this.Name,sql))?.ToString();
        internal static async Task<object?> Execute(string? database,string sql){
            var builder=new MySqlConnectionStringBuilder(settings.ConnectionString);
            if(database is not null){builder.Database=database;}
            await using var connection=new MySqlConnection(builder.ConnectionString);
            await connection.OpenAsync();
            await using var command=new MySqlCommand(sql,connection);
            return await command.ExecuteScalarAsync();
        }
        public async ValueTask DisposeAsync()=>await Execute(null,$"DROP DATABASE IF EXISTS {this.Name}");
    }
    private sealed class Credentials:IExternalCredentialStore{
        public string? Read(string target)=>null;
        public void Write(string target,string userName,string password){}
    }
}
internal sealed class ExternalMySqlFactAttribute:FactAttribute{
    internal const string Variable="SEAMLESS_MYSQL_TEST_CONNECTION";
    public ExternalMySqlFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))){this.Skip=Variable+"が未設定のため、実MySQL連携は未検証です。";}
    }
}
