using System.Globalization;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Seamless.Authentication;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.MySql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Security;
using Xunit.Abstractions;
using SqlParameter=Microsoft.Data.SqlClient.SqlParameter;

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
        // パスワードは保存しない。前に保存した物があっても、使わない。
        var kept=new Credentials();
        kept.Write("Seamless.Manager/MySql/db1:3306/reader","reader",password);
        Assert.Equal("Credential",Assert.Throws<ManagementException>(()=>vendor.Resolve(new("MySql","Server=db1;User ID=reader"),kept)).Code);
        var refused=Assert.Throws<ManagementException>(()=>vendor.Resolve(new("MySql","Server=db1;User ID=reader",password,SavePassword:true),new Credentials()));
        Assert.Equal("InvalidRequest",refused.Code);
        Assert.Contains("保存しません",refused.Message,StringComparison.Ordinal);
        Assert.DoesNotContain(password,refused.Message,StringComparison.Ordinal);
    }

    [Fact]public async Task AnUnreachableServerIsExplained(){
        // 誰も待っていない番号へつなぐ。
        using var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
        listener.Start();
        var port=((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        Assert.StartsWith("MySQL の返事が時間内に来ませんでした。",(await Fails($"Server=127.0.0.1;Port={port};User ID=reader;Connection Timeout=1")).Message,StringComparison.Ordinal);
        if(OperatingSystem.IsLinux()){
            // 受け付けを待つ列がいっぱいで、通信もつながらない番号。Windows では、すぐに断られる。
            using var full=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
            full.Start(0);
            var busy=((System.Net.IPEndPoint)full.LocalEndpoint).Port;
            var waiting=Enumerable.Range(0,4).Select(static _=>new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream,System.Net.Sockets.ProtocolType.Tcp)).ToArray();
            try{
                foreach(var socket in waiting){
                    _=socket.ConnectAsync("127.0.0.1",busy).ContinueWith(static task=>task.Exception,TaskScheduler.Default);
                    await Task.Delay(50);
                }
                Assert.StartsWith("MySQL の返事が時間内に来ませんでした。",(await Fails($"Server=127.0.0.1;Port={busy};User ID=reader;Connection Timeout=1")).Message,StringComparison.Ordinal);
            }finally{foreach(var socket in waiting){socket.Dispose();}}
        }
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
                    Assert.StartsWith("この利用者は、MySQL に関数とトリガーを作れません。",vendor.Reason(refused),StringComparison.Ordinal);
                    // 書き出しの失敗では、どの定義かと、作りかけの DB が残ったことも消さずに見せる。
                    var named=new InvalidDataException("`one` を書き出せません。",refused);
                    Assert.StartsWith("`one` を書き出せません。 この利用者は、MySQL に関数とトリガーを作れません。",vendor.Reason(named),StringComparison.Ordinal);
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
        // 使った番号は、行を消しても、もう1度は使わない。TRUNCATE では、始めに戻る。
        string[] numbered=["unused","emptied","behind","truncated","ahead"];
        foreach(var table in numbered){
            await server.Run($"CREATE TABLE {table}(id int AUTO_INCREMENT PRIMARY KEY,v int)");
            if(table!="unused"){await server.Run($"INSERT INTO {table}(v) VALUES(1),(2),(3),(4),(5)");}
        }
        await server.Run("DELETE FROM emptied;DELETE FROM behind WHERE id>3;TRUNCATE TABLE truncated;ALTER TABLE ahead AUTO_INCREMENT=1000");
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
        Assert.Equal([("ahead",5L),("behind",3L),("class",3L),("emptied",0L),("items",900L),("lines",900L),("truncated",0L),("unused",0L),("zoned",1L)],status.Report!.Tables.Select(static table=>(table.Name,table.Rows)).Order());

        await using var copy=new Server();
        var published=service.GetDefinition(owner,status.Report.DefinitionId);
        var request=new DatabaseExportRequest("Shop",published.Definition.Id,published.Version,published.ArtifactHash,true,connection,copy.Name);
        var preview=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.True(preview.CanExport,string.Join("\n",preview.Notices.Select(static notice=>notice.ToString())));
        // timestamp の列は、書き戻すと世界標準時の日時になる。断らずに、時差が消えることを知らせる。
        Assert.DoesNotContain(preview.Notices,static notice=>notice.CanOmit);
        Assert.Contains("元の時差は消えます",Assert.Single(preview.Issues,static issue=>issue.Name=="zoned"&&issue.Code=="MYSQL_TIME_OFFSET").Difference);
        Assert.Equal(["dbo.ahead","dbo.behind","dbo.class","dbo.emptied","dbo.items","dbo.lines","dbo.truncated","dbo.unused","dbo.zoned"],preview.Tables.Order());
        var written=await transfer.ExportAsync(service,owner,request,preview.Token,true,default);
        Assert.Equal([("dbo.ahead",5L),("dbo.behind",3L),("dbo.class",3L),("dbo.emptied",0L),("dbo.items",900L),("dbo.lines",900L),("dbo.truncated",0L),("dbo.unused",0L),("dbo.zoned",1L)],written.Rows.Select(static table=>(table.Key,table.Value)).Order());
        foreach(var (table,columns) in new[]{("items","id,note,price,made,HEX(bin),flag+0,code"),("`lines`","id,item,ratio"),("class","id,namespace,note")}){
            var all=$"SELECT CONCAT(COUNT(*),' ',SUM(CRC32(CONCAT_WS('|',{string.Join(",",columns.Split(',').Select(static column=>$"IFNULL({column},'なし')"))})))) FROM {table}";
            Assert.Equal(await server.Read(all),await copy.Read(all));
        }
        Assert.Equal(await server.Read("SELECT CONCAT(CONVERT_TZ(at,@@session.time_zone,'+00:00'),'') FROM zoned"),(await copy.Read("SELECT CONCAT(at,'') FROM zoned"))!.Replace(".000000","",StringComparison.Ordinal));
        Assert.Equal(MySqlErrorCode.NoReferencedRow2,(await Assert.ThrowsAsync<MySqlException>(()=>copy.Run("INSERT INTO `lines`(item) VALUES(0)"))).ErrorCode);
        foreach(var (table,next) in numbered.Zip(["1","6","6","1","1000"])){
            foreach(var target in new[]{server,copy}){Assert.Equal((table,next),(table,await target.Read($"INSERT INTO {table}(v) VALUES(9);SELECT MAX(id) FROM {table}")));}
        }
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
    internal sealed class Server:IAsyncDisposable{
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
        /// <summary>この DB への、まだ開いていない接続。</summary>
        internal MySqlConnection Connect()=>new(new MySqlConnectionStringBuilder(settings.ConnectionString){Database=this.Name,AllowUserVariables=true}.ConnectionString);
        public async ValueTask DisposeAsync()=>await Execute(null,$"DROP DATABASE IF EXISTS {this.Name}");
    }
    private sealed class Credentials:IExternalCredentialStore{
        private readonly Dictionary<string,string> kept=[];
        public string? Read(string target)=>this.kept.GetValueOrDefault(target);
        public void Write(string target,string userName,string password)=>this.kept[target]=password;
    }
}
/// <summary>実物の MySQL のビュー・関数・手続きを取り込み、C# の答えが実物と同じことを確かめる。</summary>
public sealed class ExternalMySqlDefinitions(ITestOutputHelper output){
    private static readonly string[] tables=[
        """
        CREATE TABLE customers(id int PRIMARY KEY,name varchar(20) NOT NULL,city varchar(20),born date,code char(5) COLLATE utf8mb4_bin,parent int,
            CONSTRAINT to_parent FOREIGN KEY(parent) REFERENCES customers(id),CONSTRAINT name_given CHECK(name<>''),CONSTRAINT city_known CHECK(city IN('Tokyo','osaka','Kyoto','') OR city IS NULL),CONSTRAINT off CHECK(id<0) NOT ENFORCED)
        """,
        """
        CREATE TABLE orders(id int AUTO_INCREMENT PRIMARY KEY,customer int,total decimal(9,2),qty int,small tinyint,flag bit(1),wide bigint unsigned,rate double,at datetime,exact datetime(3),note varchar(30),bin varbinary(8),
            CONSTRAINT qty_range CHECK(qty BETWEEN -5 AND 100))
        """,
        "INSERT INTO customers VALUES(1,'Alice','Tokyo','1990-02-28','A1',NULL),(2,'bob','osaka','2000-02-29','b ',1),(3,'Émile','','0001-01-01','a1',1),(4,'日本 太郎',NULL,NULL,'😀',2),(5,'ALICE','tokyo','9999-12-31',NULL,4)",
        """
        INSERT INTO orders(customer,total,qty,small,flag,wide,rate,at,exact,note,bin) VALUES
            (1,10.00,3,1,b'1',18446744073709551615,0.1,'2024-01-31 10:20:30','2024-01-31 10:20:30.123','abc',X'0102'),(1,2.55,2,-2,b'0',0,2.5,'2024-02-29 00:00:00','2024-02-29 23:59:59.999','a_c%',X''),
            (2,-7.35,0,0,NULL,5,-2.5,'2023-12-31 23:59:59','9999-12-31 23:59:59.999','A\\b',NULL),(2,9999999.99,NULL,NULL,b'1',NULL,NULL,NULL,NULL,NULL,X'FF'),(3,0.05,-5,127,b'0',7,1e3,'0001-01-01 00:00:00','2000-02-29 12:00:00.500',' x ',X'0102'),
            (NULL,NULL,7,-128,b'1',1,0,'9999-12-31 23:59:59','2024-03-31 00:00:00.000','ABC😀',X'00'),(4,-0.01,1,2,b'1',2,-0.1,'2024-12-30 01:02:03','2024-12-30 01:02:03.004','it''s "q"',X'41')
        """
    ];
    // 元の答えと同じになるビュー。
    private static readonly (string Name,string Sql)[] views=[
        ("numbers","SELECT id,total*qty a,total/3 b,qty DIV 2 c,qty%3 d,total%0.7 e,-qty f,qty/0 g,total/qty h,wide+0 i,small*small j,qty+total k,ROUND(total) l,ROUND(total,1) m,ROUND(total,-2) n,TRUNCATE(total,1) o,FLOOR(total) p,CEIL(total) q,ABS(total) r,SIGN(total) s,MOD(qty,4) t,ROUND(total/3,1) u,total/3*1.0 IS NULL v,ROUND(qty,-1) w FROM orders"),
        ("floats","SELECT id,rate*2 a,rate+qty b,FLOOR(rate) c,CEIL(rate) d,ABS(rate) e,POW(qty,2) f,SQRT(qty) g,LN(qty) h,EXP(small/100) i,rate>0 j,rate=0.1 k,rate IN(2.5,1000) l,SIGN(rate) m,rate/3 n,rate/0 o FROM orders"),
        ("logic","SELECT id,qty>1 AND small<2 a,qty>1 OR small<2 b,NOT qty c,!small d,qty IS TRUE e,qty IS NOT FALSE f,qty IS UNKNOWN g,qty<=>NULL h,qty<=>3 i,qty XOR small j,qty BETWEEN 1 AND 3 k,qty NOT BETWEEN 1 AND 3 l,qty IN(1,2,NULL) m,qty NOT IN(1,2) n,flag o,flag+1 p,flag=1 q,ISNULL(note) r,qty=2.0 s,(qty,small)=(3,1) t FROM orders"),
        ("chosen","SELECT id,IF(qty>1,'big','small') a,IFNULL(note,'none') b,COALESCE(NULL,note,'z') c,CASE qty WHEN 1 THEN 'one' WHEN 2 THEN 'two' END d,CASE WHEN qty>2 THEN total ELSE 0 END e,NULLIF(qty,0) f,NULLIF(note,'ABC') g,GREATEST(qty,small) h,LEAST(total,qty) i,IF(qty,1,NULL) j,IF(NULL,1,2) k,IFNULL(qty,'n') l,COALESCE(qty,small,0) m FROM orders"),
        ("texts","SELECT id,CONCAT(name,'-',city) a,CONCAT_WS(',',name,city,NULL,id) b,UPPER(name) c,LOWER(name) d,CHAR_LENGTH(name) e,LEFT(name,2) f,RIGHT(name,2) g,SUBSTRING(name,2,3) h,SUBSTRING(name,-3) i,SUBSTRING(name,0) j,REPLACE(name,'l','L') k,TRIM(name) l,LPAD(name,8,'*') m,RPAD(name,3,'*') n,REPEAT(name,2) o,LOCATE('I',name) q,INSTR(name,'') r,name='alice' s,name LIKE 'a%' t,name<'b' u,code='a1' v,code>'A' w,CONCAT(id,name) x,name COLLATE utf8mb4_0900_as_cs='alice' y,LTRIM(code) z,SPACE(2) aa,CONCAT(name,NULL) ab FROM customers"),
        ("likes","SELECT id,note LIKE 'a%' a,note LIKE '%\\_%' b,note LIKE 'A\\\\\\\\b' c,note LIKE '%|%%' ESCAPE '|' d,note NOT LIKE '%b%' e,note LIKE '_b_' f,note LIKE '%\"%' g,note LIKE '%[%' h,note LIKE '%''%' i FROM orders"),
        ("dates","SELECT id,YEAR(at) a,MONTH(at) b,DAY(at) c,HOUR(at) d,MINUTE(at) e,SECOND(at) f,QUARTER(at) g,DAYOFYEAR(at) h,DAYOFWEEK(at) i,WEEKDAY(at) j,DATE(at) k,LAST_DAY(at) l,TO_DAYS(at) m,DATEDIFF(at,'2024-01-01') n,DATE_FORMAT(at,'%Y/%m/%d %H:%i:%s') o,DATE_FORMAT(at,'%y-%c-%e %k %%') p,EXTRACT(YEAR_MONTH FROM at) q,at>'2024-01-01' r,at=DATE'2024-02-29' s,DATE(at)='2024-02-29' t,at BETWEEN '2024-01-01' AND '2024-12-31' u,exact v,DATE_FORMAT(exact,'%T') w FROM orders"),
        ("moved","SELECT id,at+INTERVAL 1 DAY a,DATE_ADD(at,INTERVAL qty MONTH) b,DATE_SUB(DATE(at),INTERVAL 1 HOUR) c,at+INTERVAL 1 YEAR d,DATE(at)+INTERVAL 2 WEEK e,at+INTERVAL 1 QUARTER f,TIMESTAMPDIFF(MONTH,'2024-01-31',at) g,TIMESTAMPDIFF(YEAR,DATE(at),'2024-02-28') h,TIMESTAMPDIFF(DAY,at,'2024-02-01 09:00:00') i,TIMESTAMPDIFF(HOUR,at,'2024-02-01') j,TIMESTAMPDIFF(SECOND,at,'2024-02-01') k,TIMESTAMPDIFF(MINUTE,'2024-02-01',at) l FROM orders WHERE at>'0002-01-01'"),
        ("casts","SELECT id,CAST(total AS SIGNED) a,CAST(total AS DECIMAL(10,1)) b,CAST(total AS DECIMAL(3,1)) c,CAST(qty AS CHAR) d,CAST(total AS CHAR) e,CAST(at AS DATE) f,CAST(at AS CHAR) g,CAST(note AS CHAR(2)) h,CAST(qty AS DECIMAL) i,CAST(qty AS DOUBLE) j,CAST(DATE(at) AS DATETIME) k,CAST('12' AS SIGNED) l,CAST('2024-01-02' AS DATE) m,CAST(exact AS DATETIME) n,CAST(wide AS CHAR) o,CONVERT(note USING utf8mb4) p FROM orders"),
        ("grouped","SELECT customer,COUNT(*) n,COUNT(qty) c,SUM(qty) s,AVG(qty) a,SUM(total) st,AVG(total) av,MIN(note) mn,MAX(at) mx,COUNT(DISTINCT qty) d,SUM(rate) r,AVG(DISTINCT small) ad,SUM(qty>1) k,MAX(flag) f FROM orders GROUP BY customer"),
        ("having_groups","SELECT c.city,COUNT(*) n,SUM(o.total) t FROM customers c JOIN orders o ON o.customer=c.id GROUP BY c.city HAVING n>1 OR SUM(o.qty)<0"),
        ("no_rows","SELECT COUNT(*) n,SUM(qty) s,AVG(qty) a,MAX(note) m FROM orders WHERE id<0"),
        ("dependent","SELECT c.id,c.name,c.city,COUNT(o.id) n FROM customers c LEFT JOIN orders o ON o.customer=c.id GROUP BY c.id"),
        ("dependent_joined","SELECT o.id,c.name,SUM(o.qty) n FROM orders o LEFT JOIN customers c ON c.id=o.customer GROUP BY o.id"),
        ("joined","SELECT o.id,c.name,p.name parent FROM orders o LEFT JOIN customers c ON c.id=o.customer LEFT JOIN customers p ON p.id=c.parent"),
        ("joined_right","SELECT o.id,c.id c FROM orders o RIGHT JOIN customers c ON c.id=o.customer AND o.qty>0"),
        ("trimmed_equal","SELECT a.id,b.id other,a.n=b.n exact,RTRIM(a.n)=RTRIM(b.n) same,RTRIM(a.n)<>RTRIM(b.n) differ,RTRIM(a.n)<=>RTRIM(b.n) safe FROM (SELECT id,CONCAT(name,IF(id>2,' ','')) n FROM customers) a JOIN (SELECT id,CONCAT(name,IF(id>2,' ','')) n FROM customers) b ON a.id<=b.id"),
        ("trimmed_joined","SELECT a.id,b.id other FROM (SELECT id,CONCAT(name,IF(id>2,' ','')) n FROM customers) a JOIN (SELECT id,CONCAT(name,IF(id>2,' ','')) n FROM customers) b ON RTRIM(a.n)=RTRIM(b.n)"),
        ("trimmed_grouped","SELECT COUNT(*) c,MIN(x.id) f FROM (SELECT id,CONCAT(name,IF(id>2,' ','')) n FROM customers) x GROUP BY RTRIM(x.n)"),
        ("trimmed_shown","SELECT RTRIM(x.n) n,COUNT(*) c FROM (SELECT CONCAT('x',IF(id>2,' ','')) n FROM customers) x GROUP BY RTRIM(x.n)"),
        ("joined_using","SELECT id,a.name,b.city FROM customers a JOIN customers b USING(id)"),
        ("joined_nested","SELECT a.id,b.id b,c.id c FROM customers a LEFT JOIN (orders b JOIN customers c ON c.id=b.customer) ON b.customer=a.parent"),
        ("crossed","SELECT a.id,b.id b FROM customers a,customers b WHERE a.id<b.id"),
        ("nested","SELECT t.city,t.n*2 m FROM (SELECT city,COUNT(*) n FROM customers GROUP BY city) t WHERE t.n>=1"),
        ("with_table","WITH x(k,v) AS(SELECT id,name FROM customers),y AS(SELECT k FROM x WHERE k>2) SELECT x.k,x.v FROM x JOIN y ON y.k=x.k"),
        ("unions","SELECT id,name FROM customers UNION SELECT id,note FROM orders"),
        ("unions_all","SELECT city c,1 k FROM customers UNION ALL SELECT note,2 FROM orders UNION ALL SELECT NULL,3"),
        ("excepts","SELECT id FROM customers EXCEPT SELECT customer FROM orders"),
        ("intersects","SELECT id FROM customers INTERSECT SELECT customer FROM orders"),
        ("queries","SELECT c.id,(SELECT COUNT(*) FROM orders o WHERE o.customer=c.id) n,(SELECT MAX(total) FROM orders o WHERE o.customer=c.id) m,EXISTS(SELECT 1 FROM orders o WHERE o.customer=c.id AND o.qty>2) e,c.id IN(SELECT customer FROM orders WHERE customer IS NOT NULL) i FROM customers c WHERE NOT EXISTS(SELECT 1 FROM orders o WHERE o.customer=c.id AND o.qty=1)"),
        ("distincts","SELECT DISTINCT city,parent IS NULL p FROM customers"),
        ("constants","SELECT 1 a,'x''y\\\\z' b,1.50 c,1e2 d,NULL e,TRUE f,DATE'2024-01-02' g,TIMESTAMP'2024-01-02 03:04:05' h,'' i,-(-1) j,1+1 k,'日本😀' l,X'4D' m,CEIL(PI()*100) n"),
        ("member_names","SELECT s FROM grouped"),
        ("on_views","SELECT n.customer,n.k+1 s,g.city FROM grouped n LEFT JOIN having_groups g ON g.n=n.n"),
        ("star","SELECT * FROM customers"),
        ("calls","SELECT id,add_tax(total) a,kind(qty) b,orders_of(customer) c,name_of(customer) d,divide(id,qty) e,total_of(customer) f,quoted() g,add_tax(add_tax(qty)) h,divide(NULL,qty) i FROM orders WHERE qty<>0 AND id<>4"),
        ("calls_texts","SELECT id,shout(name) s,CONCAT(shout(city),'?') c FROM customers"),
        ("calls_grouped","SELECT kind(qty) k,COUNT(*) n FROM orders GROUP BY kind(qty)"),
        ("calls_having","SELECT city,MAX(add_tax(id)) n FROM customers GROUP BY city HAVING add_tax(MIN(id))>1"),
        ("calls_exists","SELECT id FROM customers c WHERE EXISTS(SELECT 1 FROM orders o WHERE o.customer=c.id AND orders_of(c.id)>1)"),
        ("calls_derived","SELECT t.n FROM (SELECT orders_of(id) n FROM customers) t WHERE t.n>1"),
        ("calls_where","SELECT city,COUNT(*) n FROM customers WHERE orders_of(id)>0 GROUP BY city"),
        ("calls_in","SELECT c.id FROM customers c WHERE c.id IN(SELECT orders_of(o.id) FROM orders o)"),
        ("calls_joined","SELECT c.id,o.id o FROM customers c LEFT JOIN orders o ON o.customer=c.id AND kind(o.qty)='ONE'"),
        ("looked","SELECT id,orders_of(id) n,name_of(id) t FROM customers WHERE name_of(id)<>'x'"),
        ("looked_grouped","SELECT n+1 n,COUNT(*) c FROM looked WHERE n>0 GROUP BY n"),
        ("looked_distinct","SELECT DISTINCT n FROM looked"),
        ("looked_union","SELECT n FROM looked UNION SELECT qty FROM orders"),
        ("looked_joined","SELECT looked.id,o.id o FROM looked JOIN orders o ON o.qty=looked.n"),
        ("looked_outer","SELECT o.id,looked.n FROM orders o LEFT JOIN looked ON o.customer=looked.id AND looked.n>1"),
        ("looked_sum","SELECT MAX(n) m,SUM(n) s FROM looked"),
        ("calls_in_from","SELECT t.id,o.id o FROM (SELECT id FROM customers WHERE orders_of(id)>0) t JOIN orders o ON o.qty=t.id"),
        ("calls_grouped_from","SELECT city,COUNT(*) n FROM (SELECT city FROM customers WHERE orders_of(id)>0) t GROUP BY city"),
        ("calls_union_where","SELECT id FROM customers WHERE orders_of(id)>0 UNION SELECT id FROM orders WHERE name_of(customer)='bob'"),
        ("calls_distinct_where","SELECT DISTINCT city FROM customers WHERE orders_of(id)>0"),
        ("calls_aggregate","SELECT MAX(orders_of(id)) m FROM customers"),
        ("bit_texts","SELECT id,CONCAT(flag+0,'-') a,CONCAT(IFNULL(flag,0),'-') b,CONCAT(ABS(flag),'-') c,CONCAT(-flag,'-') d,CONCAT(LAG(flag,1,0) OVER(ORDER BY id),'-') e,CONCAT(GREATEST(flag,0),'-') f,IF(id>1,flag,0)+1 g,CONCAT(CAST(flag AS SIGNED),'-') h,CONCAT(CAST(MAX(flag) OVER() AS DECIMAL(3,1)),'-') i,CONCAT(ROUND(flag),'-') j,CONCAT(FLOOR(flag),'-') k FROM orders"),
        ("ranked","SELECT id,ROW_NUMBER() OVER(ORDER BY total DESC,id) a,ROW_NUMBER() OVER(PARTITION BY customer ORDER BY qty,id) b,RANK() OVER(ORDER BY customer) c,DENSE_RANK() OVER(PARTITION BY flag ORDER BY customer DESC) d,RANK() OVER(ORDER BY qty>1 ROWS 1 PRECEDING) e,RANK() OVER(ORDER BY rate) f,RANK() OVER(ORDER BY exact DESC) g FROM orders"),
        ("ranked_texts","SELECT id,RANK() OVER(ORDER BY name) a,DENSE_RANK() OVER(ORDER BY city DESC) b,COUNT(*) OVER(PARTITION BY name) c,RANK() OVER(PARTITION BY RTRIM(city) ORDER BY code) d,COUNT(*) OVER(PARTITION BY UPPER(city)) e,RANK() OVER(ORDER BY CONCAT(city,name)) f FROM customers"),
        ("ranked_calculated","SELECT id,-RANK() OVER(ORDER BY customer)*2 a,IF(RANK() OVER(ORDER BY id)>2,'late','early') b,CONCAT('No.',ROW_NUMBER() OVER(ORDER BY id)) c,(RANK() OVER(ORDER BY qty)-1)/NULLIF(COUNT(*) OVER()-1,0) d,RANK() OVER(ORDER BY id) BETWEEN 2 AND 4 e,ROW_NUMBER() OVER(ORDER BY id) MOD 2=0 f,ROUND(total/3,2)*RANK() OVER(ORDER BY id) g FROM orders"),
        ("ranked_first","SELECT t.customer,t.total FROM (SELECT customer,total,ROW_NUMBER() OVER(PARTITION BY customer ORDER BY total DESC,id) n FROM orders) t WHERE t.n=1"),
        ("ranked_joined","SELECT o.id,c.name,ROW_NUMBER() OVER(PARTITION BY c.id ORDER BY o.id) n,LAG(c.name) OVER(ORDER BY o.id) l FROM orders o LEFT JOIN customers c ON c.id=o.customer"),
        ("ranked_with","WITH x AS(SELECT id,DENSE_RANK() OVER(ORDER BY customer) n FROM orders) SELECT n,COUNT(*) c FROM x GROUP BY n HAVING n>1"),
        ("ranked_groups","SELECT customer,SUM(total) s,RANK() OVER(ORDER BY SUM(total) DESC) r,SUM(SUM(total)) OVER() w,COUNT(*) OVER() n,LAG(COUNT(*),1,0) OVER(ORDER BY customer) l,SUM(COUNT(*)) OVER(ORDER BY customer) c FROM orders GROUP BY customer HAVING COUNT(*)>0"),
        ("ranked_dependent","SELECT c.id,c.name,COUNT(o.id) n,RANK() OVER(ORDER BY COUNT(o.id) DESC,c.name) r FROM customers c LEFT JOIN orders o ON o.customer=c.id GROUP BY c.id"),
        ("ranked_distinct","SELECT DISTINCT customer,COUNT(*) OVER(PARTITION BY customer) n FROM orders"),
        ("ranked_unions","SELECT id,RANK() OVER(ORDER BY name) r FROM customers UNION ALL SELECT id,RANK() OVER(ORDER BY qty) FROM orders"),
        ("ranked_ordered","SELECT id,-qty q FROM orders ORDER BY RANK() OVER(ORDER BY qty),id"),
        ("neighbors","SELECT id,LAG(qty) OVER w a,LEAD(qty,2) OVER w b,LAG(qty,1,0) OVER w c,LAG(qty,1,2.5) OVER w d,LEAD(total,1,-1) OVER w e,LAG(note,1,'(there is nothing before this row)') OVER w f,LAG(qty,1,'none') OVER w g,LAG(flag) OVER w h,LEAD(flag,1,0) OVER w i,LAG(at) OVER w j,LAG(exact,1,at) OVER w k,LAG(rate,1,qty) OVER w l,total-LAG(total) OVER w m,LAG(qty,0) OVER w n,LAG(bin) OVER w o,LAG(small,1,wide) OVER w p,LAG(qty*2+1,1,NULL) OVER w q FROM orders WINDOW w AS(ORDER BY id)"),
        ("neighbors_texts","SELECT id,LAG(name) OVER(ORDER BY id)=name a,LAG(name) OVER(ORDER BY id)<name b,CONCAT(LAG(name,1,'') OVER(ORDER BY id),'>',name) c,LAG(code,1,'') OVER(ORDER BY id)='a1' d,LAG(born) OVER(ORDER BY id) e,DATEDIFF(born,LAG(born) OVER(ORDER BY id)) f FROM customers"),
        ("window_totals","SELECT id,SUM(qty) OVER() a,COUNT(qty) OVER(PARTITION BY customer) b,AVG(qty) OVER(PARTITION BY customer) c,AVG(total) OVER() d,MIN(total) OVER(PARTITION BY customer) e,MAX(at) OVER(PARTITION BY flag) f,SUM(qty>1) OVER() g,MAX(flag) OVER(PARTITION BY customer) h,SUM(small) OVER(PARTITION BY qty>1) i,COUNT(*) OVER(PARTITION BY total,qty) j FROM orders"),
        ("window_running","SELECT id,SUM(qty) OVER(ORDER BY id) a,SUM(qty) OVER(ORDER BY customer) b,COUNT(*) OVER(ORDER BY customer DESC) c,SUM(total) OVER(ORDER BY id ROWS UNBOUNDED PRECEDING) d,AVG(qty) OVER(ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) e,COUNT(*) OVER(ORDER BY id ROWS BETWEEN 3 PRECEDING AND 2 PRECEDING) f,SUM(qty) OVER(ORDER BY id ROWS BETWEEN 1 FOLLOWING AND UNBOUNDED FOLLOWING) g,MIN(qty) OVER(ORDER BY customer RANGE BETWEEN CURRENT ROW AND CURRENT ROW) h,MAX(qty) OVER(ORDER BY customer RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) i,SUM(rate) OVER(ORDER BY id) j,SUM(rate) OVER(ORDER BY id ROWS 1 PRECEDING) k,SUM(qty) OVER(PARTITION BY customer ORDER BY id) l FROM orders"),
        ("window_calculated","SELECT id,AVG(qty) OVER()*3 a,AVG(small) OVER(ORDER BY id)+qty b,ROUND(qty/SUM(qty) OVER()*100,1) c,qty/SUM(qty) OVER() d,qty/COUNT(*) OVER()*3 e,total*100/SUM(total) OVER(PARTITION BY customer) f,ROUND(AVG(total) OVER(),2) g,AVG(qty) OVER()>1.5 h,AVG(total) OVER(ORDER BY id)-AVG(total) OVER() i,ROUND(total/3,2)*COUNT(*) OVER() j,total/3 k FROM orders"),
        ("window_divided","SELECT id,qty/COUNT(*) OVER()*3 a,qty/COUNT(*) OVER()/7 b,COUNT(*) OVER()/3 c,ROUND(qty/COUNT(*) OVER(),2) d,ROUND(qty/COUNT(*) OVER(),6) e,IF(id>2,qty/SUM(qty) OVER(),0)*3 f,CAST(qty/COUNT(*) OVER() AS DECIMAL(20,10)) g,qty/COUNT(*) OVER()+0.00000001 h,(qty+RANK() OVER(ORDER BY id))/7 i,FLOOR(qty/COUNT(*) OVER()*100) j,qty/COUNT(*) OVER()>0.42858 k FROM orders"),
        ("window_named","SELECT id,SUM(qty) OVER(Later ROWS 1 PRECEDING) a,ROW_NUMBER() OVER later b,COUNT(*) OVER(whole) c,RANK() OVER(whole ORDER BY qty) d,SUM(qty) OVER(ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) e,SUM(qty) OVER(RANGE CURRENT ROW) f FROM orders WINDOW whole AS(PARTITION BY customer),later AS(whole ORDER BY id)"),
        ("window_queries","SELECT c.id,(SELECT MAX(t.r) FROM (SELECT RANK() OVER(ORDER BY o.qty) r FROM orders o) t) m,LAG((SELECT COUNT(*) FROM orders o WHERE o.customer=c.id)) OVER(ORDER BY c.id) l FROM customers c"),
        ("on_ranked","SELECT r.a+1 a,r.b,o.qty FROM ranked r JOIN orders o ON o.id=r.a"),
        ("calls_sum","SELECT city,SUM(orders_of(id)) m FROM customers GROUP BY city"),
        ("calls_group","SELECT id,orders_of(id) m FROM customers GROUP BY id"),
        ("calls_distinct","SELECT DISTINCT orders_of(id) n FROM customers"),
        ("calls_join","SELECT c.id,o.id o FROM customers c JOIN orders o ON orders_of(c.id)=o.qty"),
        ("calls_union","SELECT orders_of(id) n FROM customers UNION SELECT orders_of(customer) FROM orders"),
        ("calls_correlated","SELECT id,(SELECT MAX(orders_of(o.customer)) FROM orders o WHERE o.customer=c.id) n FROM customers c"),
        ("calls_nested","SELECT kind(orders_of(id)) k,add_tax(SUM(1)) n FROM customers GROUP BY id"),
        ("calls_from_group","SELECT u.n,COUNT(*) c FROM (SELECT orders_of(id) n FROM customers) u GROUP BY u.n"),
        ("calls_from_join","SELECT u.id,o.id o FROM (SELECT id,orders_of(id) n FROM customers) u JOIN orders o ON o.qty=u.n"),
        ("calls_from_outer","SELECT o.id,u.n FROM orders o LEFT JOIN (SELECT id,orders_of(id) n FROM customers) u ON o.customer=u.id"),
        ("calls_with","WITH x AS(SELECT id,orders_of(id) n FROM customers) SELECT a.id,b.n FROM x a JOIN x b ON a.n=b.id"),
        ("calls_having_only","SELECT city FROM customers GROUP BY city HAVING orders_of(MIN(id))>0"),
        ("calls_outer","SELECT c.id,o.id o FROM customers c LEFT JOIN orders o ON o.customer=c.id AND orders_of(c.id)>1"),
        ("calls_right","SELECT c.id,o.id o FROM customers c RIGHT JOIN orders o ON o.customer=c.id AND orders_of(o.id)>1"),
        ("on_calls","SELECT id,a+1 a,viewed_total(id) v FROM calls"),
        ("inner_first","SELECT t.id,o.id o,(SELECT MAX(id) FROM orders)+1 m,((SELECT MIN(id) FROM orders)-1)*2 k FROM (SELECT id FROM customers) t JOIN orders o ON o.customer=t.id LEFT JOIN (SELECT id FROM orders) u ON u.id=o.qty WHERE (SELECT COUNT(*) FROM orders)>t.id"),
    ];
    // 同じにならないので、理由を付けて断るビュー。
    private static readonly (string Name,string Sql,string Reason)[] refusedViews=[
        ("bad_group_concat","SELECT GROUP_CONCAT(name) g FROM customers","GROUP_CONCAT"),
        ("bad_limit","SELECT id FROM customers ORDER BY id LIMIT 2","LIMIT"),
        ("bad_bit_text","SELECT CONCAT(flag,'-') t FROM orders","0x01"),
        ("bad_bit_chosen","SELECT CONCAT(IF(id>1,flag,0),'-') t FROM orders","0x01"),
        ("bad_bit_cast","SELECT CAST(NULLIF(flag,3) AS CHAR) t FROM orders","0x01"),
        ("bad_bit_greatest","SELECT UPPER(MAX(flag)) t FROM orders","0x01"),
        ("bad_bit_window","SELECT CONCAT(LAG(flag) OVER(ORDER BY id),'-') t FROM orders","0x01"),
        ("bad_window","SELECT id,ROW_NUMBER() OVER(ORDER BY city) r FROM customers","行の順番が1つに決まらない"),
        ("bad_window_view","SELECT id,ROW_NUMBER() OVER(ORDER BY id) r FROM star","行の順番が1つに決まらない"),
        ("bad_window_free","SELECT id,ROW_NUMBER() OVER() r FROM customers","ORDER BY がありません"),
        ("bad_window_rows","SELECT id,SUM(id) OVER(ROWS 1 PRECEDING) r FROM customers","ORDER BY が無いのに"),
        ("bad_window_constant","SELECT id,RANK() OVER(ORDER BY 'x') r FROM customers","決まった値"),
        ("bad_window_value","SELECT id,FIRST_VALUE(name) OVER(ORDER BY id) r FROM customers","FIRST_VALUE"),
        ("bad_window_tile","SELECT id,NTILE(2) OVER(ORDER BY id) r FROM customers","NTILE"),
        ("bad_window_range","SELECT id,SUM(qty) OVER(ORDER BY id RANGE 2 PRECEDING) r FROM orders","値の差"),
        ("bad_window_interval","SELECT id,SUM(qty) OVER(ORDER BY at RANGE INTERVAL 1 DAY PRECEDING) r FROM orders","INTERVAL"),
        ("bad_window_division","SELECT id,total/3*RANK() OVER(ORDER BY id) r FROM orders","割り算があります"),
        ("bad_window_average","SELECT customer,MAX(total)/3*RANK() OVER(ORDER BY customer) r FROM orders GROUP BY customer","割り算があります"),
        ("bad_window_shown","SELECT id,LAG(total/3) OVER(ORDER BY id) r FROM orders","割り算の結果"),
        ("bad_window_order","SELECT id,RANK() OVER(ORDER BY total/3) r FROM orders","割り算の結果"),
        ("bad_window_bytes","SELECT id,COUNT(*) OVER(PARTITION BY bin) r FROM orders","バイト列"),
        ("bad_recursive","WITH RECURSIVE n(i) AS(SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<3) SELECT i FROM n",""),
        ("bad_bits","SELECT qty&1 b FROM orders",""),
        ("bad_text_number","SELECT id FROM customers WHERE name=0",""),
        ("bad_regexp","SELECT name REGEXP '^a' r FROM customers",""),
        ("bad_length","SELECT LENGTH(name) l FROM customers","CHAR_LENGTH"),
        ("bad_float_round","SELECT ROUND(rate,1) r FROM orders","半分"),
        ("bad_sum_division","SELECT SUM(total/3) s FROM orders","割り算"),
        ("bad_float_text","SELECT CONCAT(rate,'') s FROM orders",""),
        ("bad_on_bad","SELECT * FROM bad_length","bad_length"),
        ("bad_user","SELECT CURRENT_USER() u",""),
        ("bad_pi","SELECT PI() p","桁"),
        ("bad_reverse","SELECT REVERSE(name) r FROM customers","REVERSE"),
        ("bad_date_call","SELECT months(born,1) m FROM customers","date"),
    ];
    private static readonly string[] functions=[
        "CREATE FUNCTION add_tax(price decimal(9,2)) RETURNS decimal(9,2) DETERMINISTIC RETURN ROUND(price*1.1,2)",
        "CREATE FUNCTION shout(t varchar(30)) RETURNS varchar(40) DETERMINISTIC RETURN CONCAT(UPPER(t),'!')",
        "CREATE FUNCTION kind(n int) RETURNS varchar(10) DETERMINISTIC BEGIN DECLARE r varchar(10) DEFAULT 'none'; IF n IS NULL THEN RETURN 'null'; ELSEIF n<0 THEN SET r='minus'; ELSE CASE n WHEN 0 THEN RETURN 'zero'; WHEN 1 THEN SET r='one'; ELSE SET r='many'; END CASE; END IF; SET r=UPPER(r); RETURN r; END",
        "CREATE FUNCTION orders_of(who int) RETURNS int READS SQL DATA BEGIN DECLARE n int DEFAULT 0; SELECT COUNT(*) INTO n FROM orders WHERE customer=who; RETURN n; END",
        "CREATE FUNCTION name_of(who int) RETURNS varchar(20) READS SQL DATA BEGIN DECLARE n varchar(20) DEFAULT '?'; SELECT name INTO n FROM customers WHERE id=who; RETURN n; END",
        "CREATE FUNCTION divide(a int,b int) RETURNS decimal(10,4) DETERMINISTIC RETURN a/b",
        "CREATE FUNCTION months(d date,n int) RETURNS date DETERMINISTIC RETURN DATE_ADD(d,INTERVAL n MONTH)",
        "CREATE FUNCTION total_of(who int) RETURNS decimal(12,2) READS SQL DATA RETURN (SELECT SUM(total) FROM orders WHERE customer=who AND id<8)",
        "CREATE FUNCTION padded(c char(5)) RETURNS int DETERMINISTIC RETURN CHAR_LENGTH(c)",
        "CREATE FUNCTION quoted() RETURNS varchar(20) DETERMINISTIC RETURN 'a''\\\\n😀'",
        "CREATE FUNCTION viewed_total(which int) RETURNS decimal(12,2) READS SQL DATA RETURN (SELECT SUM(st) FROM grouped WHERE customer=which)",
        "CREATE FUNCTION counted_to(n int) RETURNS int DETERMINISTIC BEGIN DECLARE i int DEFAULT 0; WHILE i<n DO SET i=i+1; END WHILE; RETURN i; END",
        "CREATE FUNCTION first_power(least int,most int) RETURNS int DETERMINISTIC BEGIN DECLARE p int DEFAULT 1; IF least IS NULL THEN RETURN NULL; END IF; WHILE p<=most DO IF p>=least THEN RETURN p; END IF; SET p=p*3; END WHILE; RETURN -1; END",
        "CREATE FUNCTION odd_sum(n int) RETURNS bigint DETERMINISTIC BEGIN DECLARE i int DEFAULT 0; DECLARE total bigint DEFAULT 0; again: LOOP SET i=i+1; IF i>n THEN LEAVE again; END IF; IF i MOD 2=0 THEN ITERATE again; END IF; SET total=total+i; END LOOP again; RETURN total; END",
        "CREATE FUNCTION halved(n int) RETURNS varchar(20) DETERMINISTIC BEGIN DECLARE steps int DEFAULT 0; REPEAT SET n=n DIV 2; SET steps=steps+1; UNTIL n<=0 OR steps>=40 END REPEAT; CASE WHEN steps=1 THEN RETURN 'one'; WHEN steps>9 THEN RETURN 'many'; ELSE RETURN 'some'; END CASE; END",
        "CREATE FUNCTION grid(w int,h int) RETURNS int DETERMINISTIC BEGIN DECLARE y,total int DEFAULT 0; WHILE y<h DO BEGIN DECLARE x int DEFAULT 0; DECLARE seen int; WHILE x<w DO SET x=x+1; IF seen IS NULL THEN SET total=total+100; END IF; SET seen=x; SET total=total+1; END WHILE; END; SET y=y+1; END WHILE; RETURN total; END",
        "CREATE FUNCTION bad_falls(n int) RETURNS int DETERMINISTIC BEGIN DECLARE i int DEFAULT 0; WHILE i<n DO IF i=3 THEN RETURN i; END IF; SET i=i+1; END WHILE; END",
        "CREATE FUNCTION bad_leaves(n int) RETURNS int DETERMINISTIC main: BEGIN DECLARE i int DEFAULT 0; WHILE i<n DO SET i=i+1; END WHILE; IF i=3 THEN LEAVE main; END IF; RETURN i; END",
        "CREATE FUNCTION bad_loop_read(n int) RETURNS int READS SQL DATA BEGIN DECLARE i,q int DEFAULT 0; WHILE i<n DO SET i=i+1; SELECT COUNT(*) INTO q FROM orders WHERE customer=i; END WHILE; RETURN q; END",
        "CREATE FUNCTION bad_loop_value(n int) RETURNS int READS SQL DATA BEGIN DECLARE i,q int DEFAULT 0; WHILE i<n DO SET i=i+1; SET q=q+(SELECT COUNT(*) FROM orders WHERE customer=i); END WHILE; RETURN q; END",
        "CREATE FUNCTION bad_long(t varchar(30)) RETURNS varchar(5) DETERMINISTIC RETURN t"
    ];
    [ExternalMySqlFact]public async Task ImportedViewsGiveTheAnswersOfMySql(){
        await using var server=await Create([..tables,..functions,..views.Select(static view=>$"CREATE VIEW {view.Name} AS {view.Sql}"),..refusedViews.Select(static view=>$"CREATE VIEW {view.Name} AS {view.Sql}")]);
        using var imported=await Imported.CreateAsync(server);
        var problems=new List<string>();
        foreach(var (name,_) in views){
            var (expected,actual)=(await Imported.RunAsync(server,"SELECT * FROM "+name),imported.Run("SELECT * FROM dbo."+name));
            if(Sorted(expected)!=Sorted(actual)){problems.Add($"{name}\n{Difference(expected,actual)}{string.Concat(imported.Issues.Where(issue=>issue.Name==name).Select(static issue=>"  "+issue.Difference+"\n"))}");}
        }
        foreach(var (name,_,reason) in refusedViews){
            var issue=imported.Issues.FirstOrDefault(issue=>issue.Name==name&&(issue.Code=="MYSQL_VIEW"||issue.Code.StartsWith("SQLT",StringComparison.Ordinal)));
            if(issue?.Difference.Contains(reason,StringComparison.Ordinal)!=true){problems.Add($"{name} を断る理由が違います: {issue?.Difference}");}
        }
        Assert.True(problems.Count==0,string.Join("\n",problems));
    }
    // OVER の関数、分け方、並べ方、範囲、計算を、機械的に組み合わせた列。
    private static string Windowed(Random random){
        string Pick(params string[] items)=>items[random.Next(items.Length)];
        string Number()=>Pick("qty","total","small","customer","rate","flag","qty+small","total*2","wide","ROUND(total/3,2)","qty>1","IFNULL(qty,0)","-total","total/3");
        string Any()=>Pick("qty","total","note","at","exact","CONCAT(note,'x')","IF(qty>1,'a','b')","small","rate","DATE(at)","total/3");
        string Part()=>Pick("","PARTITION BY customer ","PARTITION BY qty>1 ","PARTITION BY note ","PARTITION BY customer,flag ","PARTITION BY RTRIM(note) ","PARTITION BY YEAR(at) ","PARTITION BY rate ");
        string Order(bool one)=>"ORDER BY "+(one?Pick("id","id DESC","total,id","note DESC,id","customer DESC,id DESC","rate,id","at,id","qty+small,id DESC"):Pick("customer","qty DESC","note","flag,qty","total/3","rate DESC","id"));
        string Rows()=>Pick("","ROWS UNBOUNDED PRECEDING","ROWS 1 PRECEDING","ROWS BETWEEN 2 PRECEDING AND 1 FOLLOWING","ROWS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING","ROWS BETWEEN 1 FOLLOWING AND 3 FOLLOWING","ROWS BETWEEN 0 PRECEDING AND 0 FOLLOWING","ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING","ROWS CURRENT ROW");
        string Range()=>Pick("","","RANGE UNBOUNDED PRECEDING","RANGE CURRENT ROW","RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING","RANGE BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING");
        string Total()=>$"{Pick("SUM","AVG","COUNT","MIN","MAX")}({Number()}) OVER({Part()}{(random.Next(3)==0?"":random.Next(2)==0?Order(true)+" "+Rows():Order(false)+" "+Range())})";
        string Near()=>$"{Pick("LAG","LEAD")}({Any()}{Pick("",",2",",1,0",",1,'none'",",0",",1,qty",",3,1.25",",1,NULL")}) OVER({Part()}{Order(true)})";
        string Rank()=>random.Next(3)==0?$"ROW_NUMBER() OVER({Part()}{Order(true)})":$"{Pick("RANK","DENSE_RANK")}() OVER({Part()}{Order(random.Next(2)==0)})";
        string One()=>random.Next(3) switch{0=>Total(),1=>Near(),_=>Rank()};
        return random.Next(16) switch{
            0=>$"{Total()}*{Pick("2","1.5","qty","total")}",1=>$"{Total()}/{Pick("3","qty","COUNT(*) OVER()")}",2=>$"{Number()}/{Total()}",3=>$"ROUND({Total()},1)",4=>$"{Total()}-{Total()}",5=>$"CONCAT({One()},'-',id)",
            6=>$"IF({Rank()}>2,{One()},NULL)",7=>$"{Rank()}+{Number()}",8=>$"IFNULL({Near()},{Any()})",9=>$"{One()}={One()}",
            10=>$"{Number()}/{Total()}*3",11=>$"ROUND({Number()}/{Total()}*100,{Pick("0","1","2")})",12=>$"{Total()}/7*7",13=>$"ROUND({Number()}/COUNT(*) OVER({Part()}),{Pick("1","2","4","6")})",_=>One()
        };
    }
    /// <summary>取り込んだビューは、必ず元と同じ答えになる。同じにできない形は、断ってよい。</summary>
    [ExternalMySqlFact]public async Task ImportedWindowsGiveTheAnswersOfMySql(){
        var random=new Random(int.Parse(Environment.GetEnvironmentVariable("WINDOW_SEED")??"20261226",global::System.Globalization.CultureInfo.InvariantCulture));
        var made=Enumerable.Range(0,240).Select(index=>(Name:"w"+index,Sql:"SELECT id,"+Windowed(random)+" x FROM orders")).ToArray();
        await using var server=await Create([..tables,..made.Select(static view=>$"CREATE VIEW {view.Name} AS {view.Sql}")]);
        using var imported=await Imported.CreateAsync(server);
        var problems=new List<string>();
        var reasons=new List<string>();
        var told=0;
        foreach(var (name,sql) in made){
            if(imported.Issues.FirstOrDefault(issue=>issue.Name==name&&(issue.Code=="MYSQL_VIEW"||issue.Code.StartsWith("SQLT",StringComparison.Ordinal))) is{} refused){
                reasons.Add(refused.Difference+"\n    "+sql);
                continue;
            }
            var (expected,actual)=(await Imported.RunAsync(server,"SELECT * FROM "+name),imported.Run("SELECT * FROM dbo."+name));
            // 順位は符号の無い数なので、負の数を足した答えが負になるか64ビットを超えると、MySQL だけがエラーになる。取り込みのときに知らせている。
            if(expected=="エラー 範囲の外"&&imported.Issues.Any(issue=>issue.Name==name&&issue.Code is "MYSQL_UNSIGNED" or "MYSQL_UNSIGNED_OVER")){told++;}
            else if(Sorted(expected)!=Sorted(actual)){problems.Add($"{name} {sql}\n{Difference(expected,actual)}{string.Concat(imported.Issues.Where(issue=>issue.Name==name).Select(static issue=>"  "+issue.Difference+"\n"))}");}
        }
        output.WriteLine($"同じ {made.Length-reasons.Count-problems.Count-told}、違う {problems.Count}、知らせのとおり MySQL だけがエラー {told}、断る {reasons.Count}\n{string.Join("\n",reasons.Order(StringComparer.Ordinal))}");
        Assert.True(problems.Count==0,string.Join("\n",problems));
        Assert.True(made.Length-reasons.Count-told>100,$"比べたビューが少なすぎます: {made.Length-reasons.Count-told}");
    }
    // 関数の呼び出し。MySQL と C# に、同じ文字を渡す。
    private static readonly string[] functionCalls=[
        "add_tax(10)","add_tax(0.05)","add_tax(-1.25)","add_tax(NULL)","add_tax(9999999.99)","shout('abc')","shout('É日本😀')","shout(NULL)","shout('')",
        "kind(NULL)","kind(-3)","kind(0)","kind(1)","kind(7)","orders_of(1)","orders_of(99)","orders_of(NULL)","name_of(1)","name_of(4)","name_of(99)","name_of(NULL)",
        "divide(10,3)","divide(-2,3)","divide(1,0)","divide(NULL,2)","divide(2147483647,7)","months('2024-01-31',1)","months('2024-02-29',-12)","months(NULL,1)","months('9999-12-31',1)","total_of(2)","total_of(NULL)","padded('ab  ')","padded(NULL)","quoted()",
        "counted_to(5)","counted_to(0)","counted_to(NULL)","first_power(5,100)","first_power(1,100)","first_power(82,100)","first_power(NULL,100)","first_power(5,NULL)","first_power(2147483647,2147483647)",
        "odd_sum(7)","odd_sum(0)","odd_sum(-1)","halved(1)","halved(100)","halved(2147483647)","halved(NULL)","halved(-5)","grid(3,2)","grid(0,4)","grid(2,NULL)"
    ];
    private const string logs="CREATE TABLE logs(id int AUTO_INCREMENT PRIMARY KEY,note varchar(20) NOT NULL,amount decimal(9,2),small smallint NOT NULL DEFAULT 3,day date,CONSTRAINT small_range CHECK(small<100))";
    private static readonly (string Name,string Sql,string[] Calls)[] procedures=[
        ("add_order","(who int,amount decimal(9,2),OUT new_id int) BEGIN INSERT INTO orders(customer,total,qty) VALUES(who,amount,1); SET new_id=LAST_INSERT_ID(); END",["1,5.50,@a","99,1,@a","NULL,NULL,@a"]),
        ("transfer","(source int,target int,amount decimal(9,2)) BEGIN DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN ROLLBACK; RESIGNAL; END; START TRANSACTION; UPDATE orders SET total=total-amount WHERE id=source; IF NOT EXISTS(SELECT 1 FROM orders WHERE id=source) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='元がありません'; END IF; UPDATE orders SET total=total+amount WHERE id=target; COMMIT; END",["1,2,3.25","99,1,1","1,4,5"]),
        ("cancel","(n int) BEGIN START TRANSACTION; UPDATE orders SET qty=n WHERE id=1; IF n<0 THEN ROLLBACK; ELSE COMMIT; END IF; END",["-1","4","1000"]),
        ("saved","(n int) BEGIN START TRANSACTION; UPDATE orders SET qty=1 WHERE id=2; SAVEPOINT here; UPDATE orders SET qty=n WHERE id=3; IF n>10 THEN ROLLBACK TO SAVEPOINT here; END IF; COMMIT; END",["20","5"]),
        ("refuse_minus","(n int) BEGIN IF n<0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='負の数です'; ELSEIF n=0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='0です',MYSQL_ERRNO=50001; ELSE SELECT n+1 next_number,n; END IF; END",["-1","0","3"]),
        ("loops","(n int) BEGIN DECLARE i,total int DEFAULT 0; WHILE i<n DO SET i=i+1; SET total=total+i; END WHILE; REPEAT SET total=total+100; SET i=i-1; UNTIL i<=0 END REPEAT; again: LOOP SET i=i+1; IF i>5 THEN LEAVE again; END IF; IF i MOD 2=0 THEN ITERATE again; END IF; SET total=total+1000; END LOOP again; SELECT total,i; END",["0","3"]),
        ("named","(n int) BEGIN CASE n WHEN 1 THEN SELECT 'one' a; WHEN 2 THEN SELECT 'two' a; END CASE; END",["1","2","3","NULL"]),
        ("person","(who int) BEGIN DECLARE a,b varchar(20) DEFAULT '-'; SELECT name,city INTO a,b FROM customers WHERE id=who; SELECT a,b; END",["1","4","99"]),
        ("many","(who int) BEGIN DECLARE x int DEFAULT -1; SELECT id INTO x FROM orders WHERE customer=who AND id<8; SELECT x; END",["1","4","99"]),
        ("removed","(who int) BEGIN DELETE FROM orders WHERE customer=who AND id>7; SELECT ROW_COUNT() n; END",["1","99"]),
        ("outer_call","(who int) BEGIN DECLARE v int; CALL add_order(who,ROUND(100*1.1,2),v); SELECT v,name n FROM customers WHERE id=who; END",["2","NULL"]),
        ("doubled","(INOUT x int) SET x=x*2",["@b"]),
        ("shortened","(t varchar(30)) BEGIN DECLARE s varchar(5); SET s=t; SELECT s; END",["'abc'","'abcdef'","'abcde  '"]),
        ("read_short","(t varchar(30)) BEGIN DECLARE f char(5) DEFAULT t; SELECT CONCAT(f,'|') f; END",["'abc  '","'abcde '","'あいうえおか'"]),
        ("by_zero","(n int) BEGIN INSERT INTO logs(note,amount) VALUES('z',10/n); UPDATE logs SET amount=1/n WHERE note='z'; SELECT 1/n q; END",["4","0","NULL"]),
        ("duplicate","(who int) BEGIN DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN SELECT 'だめでした' m; END; INSERT INTO customers(id,name) VALUES(who,'new'); SELECT 'できました' m; END",["1","50"]),
        ("raw_errors","(kind int) BEGIN IF kind=1 THEN INSERT INTO customers(id,name) VALUES(1,'x'); ELSEIF kind=2 THEN INSERT INTO customers(id,name,parent) VALUES(60,'x',999); ELSEIF kind=3 THEN INSERT INTO logs(note,small) VALUES('c',100); ELSEIF kind=4 THEN INSERT INTO logs(note) VALUES(NULL); ELSEIF kind=5 THEN INSERT INTO logs(note) VALUES('123456789012345678901'); ELSEIF kind=6 THEN INSERT INTO logs(note,small) VALUES('r',kind*10000); ELSEIF kind=7 THEN DELETE FROM customers WHERE id=1; ELSE UPDATE logs SET note='u',day='2024-02-29'; END IF; END",["1","2","3","4","5","6","7","8"]),
        ("listed","(n int) BEGIN SELECT id,total,note FROM orders WHERE id<=n ORDER BY total DESC,id LIMIT 2; SELECT COUNT(*) FROM orders WHERE id<=n; END",["5","0"]),
        ("added_blank","(kind int) BEGIN IF kind=1 THEN INSERT INTO blanks() VALUES(); ELSEIF kind=2 THEN INSERT INTO blanks VALUES(); ELSEIF kind=3 THEN INSERT INTO blanks(id,least) VALUES(DEFAULT,DEFAULT); ELSE INSERT INTO logs() VALUES(); END IF; SELECT id,least,note FROM blanks ORDER BY id; END",["1","2","3","4"]),
        ("counted_blank","() BEGIN INSERT INTO blanks() VALUES(); SELECT ROW_COUNT() n; INSERT INTO blanks VALUES(); SELECT LAST_INSERT_ID() i; END",[""]),
        ("copied","(least int) BEGIN INSERT INTO logs(note,amount,day) SELECT CONCAT('o',id),total,DATE(at) FROM orders WHERE id>=least AND id<8; SELECT ROW_COUNT() n; END",["6","100"]),
        ("left_early","(n int) main: BEGIN IF n IS NULL THEN LEAVE main; END IF; SELECT n; END main",["NULL","1"]),
        ("inner_catch","(n int) BEGIN DECLARE state varchar(10) DEFAULT 'none'; BEGIN DECLARE EXIT HANDLER FOR SQLEXCEPTION SET state='caught'; INSERT INTO logs(note,small) VALUES('i',n); SET state='added'; END; SELECT state; END",["1","100"]),
        ("rounded_days","(moment datetime(3)) BEGIN DECLARE d date; DECLARE s datetime; SET d=moment; SET s=moment; INSERT INTO logs(note,day) VALUES('m',moment); SELECT d,s,DATE(moment) t; END",["'2024-02-29 23:59:59.500'","'2024-02-29 23:59:59.499'","'9999-12-31 23:59:59.999'"]),
        ("spaces","(c char(5)) BEGIN DECLARE d char(5); SET d=CONCAT(c,'  '); SELECT CHAR_LENGTH(c) a,CHAR_LENGTH(d) b,CONCAT('[',d,']') e; END",["'ab '","''"]),
        ("wide_number","(n int) BEGIN DECLARE s smallint; SET s=n; SELECT s; END",["32767","32768"]),
        ("cursor_sum","(who int) BEGIN DECLARE n,total,seen int DEFAULT 0; DECLARE done int DEFAULT 0; DECLARE c CURSOR FOR SELECT qty FROM orders WHERE customer=who ORDER BY id; DECLARE CONTINUE HANDLER FOR NOT FOUND SET done=1; OPEN c; again: LOOP FETCH c INTO n; IF done THEN LEAVE again; END IF; SET seen=seen+1; IF n IS NULL THEN ITERATE again; END IF; SET total=total*10+n; UPDATE orders SET note='読んだ' WHERE customer=who AND qty=n; END LOOP again; CLOSE c; SELECT total,seen; END",["1","2","4","99"]),
        ("cursor_nested","() BEGIN DECLARE who int; DECLARE done bool DEFAULT FALSE; DECLARE c CURSOR FOR SELECT id FROM customers WHERE id<4 ORDER BY id DESC; DECLARE CONTINUE HANDLER FOR NOT FOUND SET done=TRUE; OPEN c; outside: LOOP FETCH c INTO who; IF done THEN LEAVE outside; END IF; BEGIN DECLARE one int; DECLARE ended int DEFAULT 0; DECLARE o CURSOR FOR SELECT id FROM orders WHERE customer=who ORDER BY total DESC,id; DECLARE CONTINUE HANDLER FOR NOT FOUND SET ended=1; OPEN o; inside: WHILE 1=1 DO FETCH o INTO one; IF ended=1 THEN LEAVE inside; END IF; INSERT INTO logs(note,small) VALUES(CONCAT(who,'-',one),1); END WHILE; CLOSE o; END; END LOOP; CLOSE c; END",[""]),
        ("cursor_narrow","() BEGIN DECLARE s smallint; DECLARE m decimal(5,1); DECLARE done int DEFAULT 0; DECLARE c CURSOR FOR SELECT IF(id=3,70000,id),total FROM orders WHERE id<8 ORDER BY id; DECLARE CONTINUE HANDLER FOR NOT FOUND SET done=1; OPEN c; a: LOOP FETCH c INTO s,m; IF done THEN LEAVE a; END IF; INSERT INTO logs(note,small,amount) VALUES('行',s,m); END LOOP; CLOSE c; END",[""]),
        ("cursor_commits","(n int) BEGIN DECLARE one int; DECLARE done int DEFAULT 0; DECLARE c CURSOR FOR SELECT id FROM orders WHERE id<=n ORDER BY id; DECLARE CONTINUE HANDLER FOR NOT FOUND SET done=1; OPEN c; a: LOOP FETCH c INTO one; IF done THEN LEAVE a; END IF; START TRANSACTION; UPDATE orders SET qty=one WHERE id=one; IF one=2 THEN ROLLBACK; ITERATE a; END IF; COMMIT; END LOOP; CLOSE c; END",["3","0"]),
        ("union_narrow","(n int) BEGIN DECLARE v varchar(3); SET v=(SELECT w FROM (SELECT 1 AS k,'up' AS w UNION ALL SELECT 2,'down') q WHERE k=n); SELECT v AS v; END",["1","2"]),
        ("counted_up","(n int) SELECT /*+ SET_VAR(cte_max_recursion_depth=5) */ i,s FROM (WITH RECURSIVE t(i,s) AS(SELECT 1,CAST(1 AS SIGNED) UNION ALL SELECT i+1,s+i FROM t WHERE i<n) SELECT i,s FROM t) q ORDER BY i",["1","5","6"]),
        ("ranked_page","(page int,size int) SELECT id,total,n FROM (SELECT id,total,ROW_NUMBER() OVER(ORDER BY total DESC,id) n FROM orders) t WHERE n>(page-1)*size AND n<=page*size ORDER BY n",["1,3","3,3","NULL,2"]),
        ("ranked_top","(who int) SELECT id,RANK() OVER(ORDER BY qty) r FROM orders WHERE customer<=who ORDER BY RANK() OVER(ORDER BY qty),id LIMIT 3",["1","4"]),
        ("ranked_kept","(who int) BEGIN DECLARE v,w int; SELECT n INTO v FROM (SELECT id,COUNT(*) OVER(PARTITION BY customer) n FROM orders) t WHERE id=who; SELECT SUM(COUNT(*)) OVER() INTO w FROM orders WHERE customer=who; SELECT v,w; END",["1","6","99"]),
        // 前の版の Seamless が書き出した MERGE。元からあった行を、初めに選ぶ文が無い。
        ("merged_before","(least int) MODIFIES SQL DATA BEGIN DECLARE `@@alone` int; DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN DROP TEMPORARY TABLE IF EXISTS `merged_before@@source1`,`merged_before@@write1`; RESIGNAL; END; DROP TEMPORARY TABLE IF EXISTS `merged_before@@source1`,`merged_before@@write1`; CREATE TEMPORARY TABLE `merged_before@@source1` (`id` int,`note` varchar(30) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci) ENGINE=InnoDB DEFAULT CHARACTER SET utf8mb4; CREATE TEMPORARY TABLE `merged_before@@write1` (`@@rule` int NOT NULL,`@@k1` int,`@@v1` varchar(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci,`@@v2` int,`@@v3` varchar(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci) ENGINE=InnoDB DEFAULT CHARACTER SET utf8mb4; SET `@@alone`=0; BEGIN DECLARE EXIT HANDLER FOR 1305 SET `@@alone`=1; SAVEPOINT `seamless__write`; RELEASE SAVEPOINT `seamless__write`; END; IF `@@alone`=1 THEN SET TRANSACTION ISOLATION LEVEL READ COMMITTED; START TRANSACTION; ELSE SAVEPOINT `seamless__write`; END IF; BEGIN DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN IF `@@alone`=1 THEN ROLLBACK; ELSE BEGIN DECLARE CONTINUE HANDLER FOR 1305 BEGIN END; ROLLBACK TO SAVEPOINT `seamless__write`; END; END IF; RESIGNAL; END; DELETE FROM `merged_before@@source1`; INSERT INTO `merged_before@@source1` (`id`,`note`) SELECT `id`,`note` FROM `orders` AS q WHERE `id`>=`least`; DELETE FROM `merged_before@@write1`; INSERT INTO `merged_before@@write1` (`@@rule`,`@@k1`,`@@v1`) SELECT 1,q.`id`,_utf8mb4'Kyoto' FROM `customers` AS q JOIN `merged_before@@source1` AS s ON (q.`id` = s.`id`) FOR UPDATE OF q; INSERT INTO `merged_before@@write1` (`@@rule`,`@@v2`,`@@v3`) SELECT 2,s.`id`,_utf8mb4'added' FROM `merged_before@@source1` AS s WHERE NOT EXISTS(SELECT 1 FROM `customers` AS q WHERE (q.`id` = s.`id`)); IF EXISTS(SELECT 1 FROM `merged_before@@write1` WHERE `@@k1` IS NOT NULL GROUP BY `@@k1` HAVING COUNT(*)>1 AND MAX(`@@rule` IN (1))=1) THEN SIGNAL SQLSTATE '21000' SET MYSQL_ERRNO=8672,MESSAGE_TEXT='MERGE が、同じ行を2回以上書き換えようとしました。'; END IF; UPDATE `customers` AS q JOIN `merged_before@@write1` AS m ON q.`id`=m.`@@k1` SET q.`city`=m.`@@v1` WHERE m.`@@rule`=1; INSERT INTO `customers` (`id`,`name`) SELECT m.`@@v2`,m.`@@v3` FROM `merged_before@@write1` AS m WHERE m.`@@rule`=2; END; IF `@@alone`=1 THEN COMMIT; ELSE RELEASE SAVEPOINT `seamless__write`; END IF; DROP TEMPORARY TABLE IF EXISTS `merged_before@@source1`,`merged_before@@write1`; END",["5","99"]),
        ("ranked_only","(who int) BEGIN DECLARE v int; SELECT COUNT(*) OVER() INTO v FROM orders WHERE customer=who; SELECT v; END",["1","3","99"]),
        ("ranked_copied","(least int) INSERT INTO logs(note,amount) SELECT CONCAT('n',ROW_NUMBER() OVER(ORDER BY id)),SUM(total) OVER(ORDER BY id) FROM orders WHERE id>=least AND id<>4",["2","99"]),
        ("ranked_written","(last int) UPDATE orders SET qty=(SELECT t.n FROM (SELECT id,ROW_NUMBER() OVER(ORDER BY total,id) n FROM orders) t WHERE t.id=orders.id) WHERE id<=last",["3","0"]),
        ("ranked_removed","() DELETE FROM orders WHERE id IN(SELECT id FROM (SELECT id,ROW_NUMBER() OVER(PARTITION BY customer ORDER BY id) n FROM orders) t WHERE n>1)",[""]),
        ("ranked_loop","() BEGIN DECLARE i int; DECLARE n bigint; DECLARE done int DEFAULT 0; DECLARE c CURSOR FOR SELECT id,LAG(id,1,0) OVER(ORDER BY id) FROM orders ORDER BY id; DECLARE CONTINUE HANDLER FOR NOT FOUND SET done=1; OPEN c; a: LOOP FETCH c INTO i,n; IF done THEN LEAVE a; END IF; INSERT INTO logs(note,amount) VALUES(i,n); END LOOP; CLOSE c; END",[""]),
        ("emoji","() SELECT '?😀日本?' e,'''' q",[""]),
        ("calls_function","(who int) BEGIN DECLARE t varchar(30); SET t=name_of(who); SELECT t,name_of(who) n,orders_of(who) c; END",["1","99","NULL"]),
        // 目録の表は、文字の中の '' や \\ をほどいて返す。
        ("written","(/* ') */ n int) COMMENT 'a\\'b\n    NO SQL' READS SQL DATA SQL SECURITY INVOKER SELECT 'a''b\\\\n' a,\"it's\" b,'%\\_' c,n",["1"]),
    ];
    private static readonly (string Name,string Sql,string Reason)[] refusedProcedures=[
        ("bad_cursor","() BEGIN DECLARE n int; DECLARE done int DEFAULT 0; DECLARE c CURSOR FOR SELECT id FROM orders; DECLARE CONTINUE HANDLER FOR NOT FOUND SET done=1; OPEN c; FETCH c INTO n; CLOSE c; END","カーソル"),
        ("bad_flag","() BEGIN DECLARE n int; DECLARE done int DEFAULT 0; DECLARE c CURSOR FOR SELECT id FROM orders; DECLARE CONTINUE HANDLER FOR NOT FOUND SET done=1; OPEN c; a: LOOP FETCH c INTO n; IF done THEN LEAVE a; END IF; IF n>3 THEN SET done=1; END IF; END LOOP; CLOSE c; END","印の変数 done"),
        ("bad_reopened","() BEGIN DECLARE n,i int DEFAULT 0; DECLARE done int DEFAULT 0; DECLARE c CURSOR FOR SELECT id FROM orders; DECLARE CONTINUE HANDLER FOR NOT FOUND SET done=1; WHILE i<2 DO SET i=i+1; OPEN c; a: LOOP FETCH c INTO n; IF done THEN LEAVE a; END IF; INSERT INTO logs(note) VALUES(n); END LOOP; CLOSE c; END WHILE; END","印の変数 done"),
        ("bad_shared_handler","() BEGIN DECLARE n,m int; DECLARE done int DEFAULT 0; DECLARE c CURSOR FOR SELECT id FROM orders; DECLARE CONTINUE HANDLER FOR NOT FOUND SET done=1; OPEN c; a: LOOP FETCH c INTO n; IF done THEN LEAVE a; END IF; SELECT id INTO m FROM customers WHERE id=n; END LOOP; CLOSE c; END","SELECT … INTO"),
        ("bad_endless","(n int) WITH RECURSIVE t(i) AS(SELECT 1 UNION ALL SELECT i+1 FROM t WHERE i<n) SELECT i FROM t","上限"),
        ("bad_union_recursion","(n int) SELECT /*+ SET_VAR(cte_max_recursion_depth=5) */ i FROM (WITH RECURSIVE t(i) AS(SELECT 1 UNION SELECT i+1 FROM t WHERE i<n) SELECT i FROM t) q","UNION ALL"),
        ("bad_setting","() SELECT /*+ SET_VAR(sql_mode='') */ id FROM orders","設定を変える"),
        ("bad_ranked_free","() SELECT id,LAG(id) OVER() l FROM orders","ORDER BY がありません"),
        ("bad_continue","() BEGIN DECLARE CONTINUE HANDLER FOR SQLEXCEPTION BEGIN END; DELETE FROM logs; END","CONTINUE"),
        ("bad_dynamic","() BEGIN SET @q='SELECT 1'; PREPARE s FROM @q; EXECUTE s; END",""),
        ("bad_upsert","() INSERT INTO customers(id,name) VALUES(1,'x') ON DUPLICATE KEY UPDATE name='y'",""),
        ("bad_blanks","() INSERT INTO blanks VALUES(),()","1行ずつ"),
        ("bad_ignore","() INSERT IGNORE INTO customers(id,name) VALUES(1,'x')",""),
        ("bad_temporary","() CREATE TEMPORARY TABLE t(a int)",""),
        ("bad_counted","(source int,target int,amount decimal(9,2)) BEGIN DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN ROLLBACK; RESIGNAL; END; START TRANSACTION; UPDATE orders SET total=total-amount WHERE id=source; IF ROW_COUNT()=0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='元がありません'; END IF; UPDATE orders SET total=total+amount WHERE id=target; COMMIT; END","ROW_COUNT"),
        ("bad_into","(t varchar(30)) BEGIN DECLARE s varchar(5); SELECT t INTO s; SELECT s; END","長さ"),
        ("bad_open","() BEGIN START TRANSACTION; DELETE FROM logs; END","取引"),
        ("bad_changed","() UPDATE orders SET qty=qty+1,total=qty","前の代入"),
        ("bad_modes","() CALL bad_cursor()","bad_cursor"),
    ];
    [ExternalMySqlFact]public Task ImportedRoutinesGiveTheAnswersOfMySql()=>ManagementTransport.WithServerCertificate(async certificate=>{
        await using var server=await Create([..tables,logs,"CREATE TABLE blanks(id int AUTO_INCREMENT PRIMARY KEY,least int NOT NULL DEFAULT 4,note varchar(5))",..functions,..procedures.Select(static item=>$"CREATE PROCEDURE {item.Name}{item.Sql}"),..refusedProcedures.Select(static item=>$"CREATE PROCEDURE {item.Name}{item.Sql}")]);
        await using var imported=await Published.CreateAsync(server,certificate);
        var problems=new List<string>();
        foreach(var call in functionCalls){
            Compare("関数 "+call,await Imported.RunAsync(server,$"SELECT {call} r"),await imported.RunAsync($"SELECT dbo.{call} r"));
        }
        foreach(var (name,_,calls) in procedures){
            foreach(var call in calls){
                var outputs=call.Contains("@a",StringComparison.Ordinal)?"@a":call.Contains("@b",StringComparison.Ordinal)?"@b":null;
                Compare($"手続き {name}({call})",await Imported.RunAsync(server,(outputs is null?"":"SET @a=NULL,@b=21; ")+$"CALL {name}({call})"+(outputs is null?"":$"; SELECT {outputs} r")),
                    await imported.CallAsync(name,call),ordered:true);
                // MySQL は呼び出しごとに新しい接続を使うので、失敗して残った取引は取り消される。こちらもそろえる。
                await imported.RunAsync("IF @@TRANCOUNT>0 ROLLBACK");
                // 失敗した INSERT と、まとめて入れた INSERT の後の番号の飛び方は、どちらの DB でも約束されていない。logs の番号は比べない。
                foreach(var table in new[]{"* FROM customers","* FROM orders","note,amount,small,day FROM logs"}){
                    var (expected,actual)=(await Imported.RunAsync(server,"SELECT "+table),await imported.RunAsync("SELECT "+table.Replace("FROM ","FROM dbo.",StringComparison.Ordinal)));
                    if(Sorted(expected)!=Sorted(actual)){problems.Add($"{name}({call}) の後の {table}\n{Difference(expected,actual)}");}
                }
            }
        }
        foreach(var (name,reason) in refusedProcedures.Select(static item=>(item.Name,item.Reason)).Concat([("bad_long","長さ"),("bad_falls","RETURN に届かない"),("bad_leaves","LEAVE main"),("bad_loop_read","表を読む"),("bad_loop_value","表を読む")])){
            var issue=imported.Issues.FirstOrDefault(issue=>issue.Name==name&&issue.Code=="MYSQL_ROUTINE");
            if(issue?.Difference.Contains(reason,StringComparison.Ordinal)!=true){problems.Add($"{name} を断る理由が違います: {issue?.Difference}");}
        }
        Assert.True(problems.Count==0,string.Join("\n",problems));

        void Compare(string title,string expected,string actual,bool ordered=false){
            if(ordered?expected==actual:Sorted(expected)==Sorted(actual)){return;}
            problems.Add($"{title}\n  MySQL {expected.Replace("\n"," / ",StringComparison.Ordinal)}\n  C#    {actual.Replace("\n"," / ",StringComparison.Ordinal)}"
                +string.Concat(imported.Issues.Where(issue=>title.Contains(issue.Name,StringComparison.Ordinal)&&issue.Code=="MYSQL_ROUTINE"||issue.Code.StartsWith("SQLT",StringComparison.Ordinal)).Select(static issue=>$"\n  {issue.Name}: {issue.Difference}")));
        }
    });
    // CHECK の条件と、入れてみる値。表 c1、c2 … を1つずつ作る。
    private static readonly (string Column,string Check,string[] Values)[] checks=[
        ("int","v>0",["1","0","-1","NULL"]),
        ("int","v IN(1,2,NULL)",["1","3","NULL"]),
        ("int","v NOT IN(1,2)",["1","3","NULL"]),
        ("int","v NOT BETWEEN 1 AND 5",["0","1","5","6","NULL"]),
        ("int","NOT(v>3)",["3","4","NULL"]),
        ("int","v IS NOT NULL",["1","NULL"]),
        ("decimal(9,2)","v>=0.05 AND v<1000",["0.05","0.04","999.99","1000","NULL"]),
        ("date","v>='2024-02-29'",["'2024-02-28'","'2024-02-29'","NULL"]),
        ("datetime(3)","v<'2024-03-01'",["'2024-02-29 23:59:59.999'","'2024-03-01'"]),
        ("varchar(20)","v IN('new','done','')",["'new'","'NEW'","'done '","''","'other'","'済み'","NULL"]),
        ("varchar(20) COLLATE utf8mb4_bin","v IN('new','done')",["'new'","'NEW'","'other'","'済み'","NULL"]),
        ("varchar(20) COLLATE utf8mb4_0900_bin","v='new' OR v IS NULL",["'new'","'New'","'new '","'済み'","NULL"]),
        ("varchar(20) COLLATE utf8mb4_bin","v IN('済み😀','未','it''s \\\\')",["'済み😀'","'済み?'","'未'","'it''s \\\\'","NULL"]),
        ("varchar(20) COLLATE utf8mb4_bin","v<>''",["'a'","''","' '","'日本😀'","NULL"]),
        ("char(5)","v IN('x','y')",["'x'","'X'","'z'","'済み'","NULL"]),
        ("varchar(20)","v<>''",["'a'","''","' '","'日本😀'","'é'","NULL"]),
        ("varchar(20)","v IN('済み','未','カード','É')",["'済み'","'未'","'かーど'","'ｶｰﾄﾞ'","'カート'","'e'","'済み '","'済'","NULL"]),
        ("varchar(20) COLLATE utf8mb4_0900_as_cs","v<>'済み' AND v>='あ'",["'済み'","'済み!'","'ア'","'a'","'ん'","NULL"]),
        ("varchar(20)","v LIKE 'a%'",["'abc'","'Ábc'","'日本'","'a日本'","''","NULL"]),
        ("varchar(20)","v LIKE '%み_'",["'済みだ'","'済ミだ'","'済み'","'み'","NULL"])
    ];
    private static readonly (string Column,string Check,string Reason)[] refusedChecks=[
        ("varchar(20)","v REGEXP '^a'",""),
        ("varchar(20)","CHAR_LENGTH(v)>2",""),
        ("int","v%2=0","")
    ];
    [ExternalMySqlFact]public Task ImportedChecksGiveTheAnswersOfMySql()=>ManagementTransport.WithServerCertificate(async certificate=>{
        await using var server=await Create([..checks.Select(static (item,index)=>$"CREATE TABLE c{index}(id int PRIMARY KEY,v {item.Column},CONSTRAINT check{index} CHECK({item.Check}))"),
            ..refusedChecks.Select(static (item,index)=>$"CREATE TABLE r{index}(id int PRIMARY KEY,v {item.Column},CONSTRAINT refused{index} CHECK({item.Check}))")]);
        await using var imported=await Published.CreateAsync(server,certificate);
        var problems=new List<string>();
        foreach(var (index,(column,check,values)) in checks.Index()){
            foreach(var (id,value) in values.Index()){
                var insert=$"(id,v) VALUES({id},{value})";
                var (expected,actual)=(await Imported.RunAsync(server,$"INSERT INTO c{index}{insert}"),await imported.RunAsync($"INSERT INTO dbo.c{index}{insert.Replace(",'",",N'",StringComparison.Ordinal).Replace(@"\\",@"\",StringComparison.Ordinal)}"));
                if(expected!=actual&&!(expected=="エラー 制約"&&actual.Contains("未対応",StringComparison.Ordinal))){problems.Add($"{column} CHECK({check}) に {value}\n  MySQL {expected}\n  C#    {actual}\n  {string.Join("\n  ",imported.Issues.Where(issue=>issue.Name=="check"+index).Select(static issue=>issue.Difference))}");}
            }
        }
        foreach(var (index,(_,check,reason)) in refusedChecks.Index()){
            var issue=imported.Issues.FirstOrDefault(issue=>issue.Name=="refused"+index&&issue.Code=="MYSQL_CONSTRAINT");
            if(issue?.Difference.Contains(reason,StringComparison.Ordinal)!=true){problems.Add($"CHECK({check}) を断る理由が違います: {string.Join(" / ",imported.Issues.Where(issue=>issue.Name=="refused"+index).Select(static issue=>issue.Code+" "+issue.Difference))}");}
        }
        Assert.True(problems.Count==0,string.Join("\n",problems));
    });
    // 計算列。取り込んだ後は、C# の計算が同じ値を返す。
    private const string operands="id int PRIMARY KEY,a int,b int NOT NULL,s smallint,t tinyint unsigned,m mediumint,u int unsigned,big bigint,wide bigint unsigned,n decimal(8,2),p decimal(6,4) NOT NULL,q decimal(12,2) unsigned,v varchar(6),w varchar(6) NOT NULL,c char(4) NOT NULL,d date";
    private static readonly (string Type,string Formula)[] computed=[
        ("int","a+b"),("int","b*2"),("int","s*t-m"),("bigint","u*b+m"),("bigint","u-t"),("int unsigned","t*2+1"),("bigint unsigned","wide-1"),("bigint","big+a"),("int","-s"),("int","IFNULL(a,0)+1"),("int","COALESCE(s*t,7)"),("int","a+3"),
        ("decimal(12,2)","n*b"),("decimal(12,2)","n-(m- -1)"),("decimal(9,2)","n+n"),("decimal(14,6)","n*p"),("decimal(20,6)","n*(1-p)*b"),("decimal(20,4)","n+1"),("decimal(22,0)","wide*10"),("decimal(12,2)","IFNULL(n,0)*2"),("decimal(12,3)","n*1.5"),("decimal(14,2)","CAST(n AS decimal(14,2))+CAST(a AS signed)"),
        ("decimal(12,2)","-n"),("decimal(16,2)","q-n"),
        ("varchar(20)","CONCAT(w,'-',w)"),("varchar(40)","CONCAT(IFNULL(v,''),'です😀''\\\\x',w,'  ')"),("text","CONCAT(w,c)"),
        ("int","s*s"),("int","t*t*t"),("int","t+t"),("int","IFNULL(s,0)+s"),("int","IFNULL(s*s,0)+1"),("decimal(12,2)","n+s*s"),("int","(s+s)*1000-(s-s)"),("int","2*(t*t)"),
        ("bit(1)","a IS NOT NULL"),("bit(1)","n IS NOT NULL"),("bit(1)","v IS NOT NULL"),("bit(1)","d IS NOT NULL"),("bit(1)","u IS NOT NULL")
    ];
    private static readonly (string Columns,string Reason)[] refusedComputed=[
        ("a int,g decimal(9,1) AS(a*1.55)","丸め"),("a int,b int,g bigint AS(a DIV b)","足し算"),("a int,b int,g decimal(20,4) AS(a/b)","足し算"),("a double,g double AS(a*2)","double の計算列"),("a double,g int AS(a*2)","列 a (double)"),
        ("a int,b int,g int AS(a*b-b)","int に入らない"),("a int,b int,g bigint AS(a*b)","64ビット"),("a bigint,g int AS(a+1)","列を bigint"),("a int,g int AS(IFNULL(a,-1))","0 以上"),("a decimal(20,4),b decimal(20,4),g decimal(28,8) AS(a*b-1)","途中の答え"),("a int,g smallint AS(a+1)","smallint の列"),("v varchar(5),g varchar(9) AS(CONCAT(v,'x'))","NULL になりうる"),
        ("v varchar(5) NOT NULL,g varchar(7) AS(CONCAT(v,'xyz'))","列の長さ 7"),("v varchar(5) NOT NULL,g char(9) AS(CONCAT(v,'x'))","char の列"),("v varchar(5) NOT NULL,g varchar(9) AS(UPPER(v))","CONCAT"),("a int,g varchar(20) AS(CONCAT('x',a))","文字の列と決まった文字"),
        ("a int,g int AS(a+1),h int AS(g+1)","別の計算列 g"),("a int,g int AS(a)","そのまま写す"),("a int,g tinyint(1) AS(a IS NOT NULL)","元の列を bit(1)"),("a int,g tinyint(1) AS(a+1)","元の列を int"),("a int,g bit(1) AS(a IS NULL)","NULL でないことを調べる"),("a int,g bit(1) AS(a>0)","NULL でないことを調べる"),("a int NOT NULL,g bit(1) AS(a IS NOT NULL)","いつも 1"),("d date,g int AS(YEAR(d))","足し算"),
        ("n decimal(8,2),g decimal(9,2) AS(CAST(n AS decimal(5,2)))","型の変換"),("n decimal(8,2),g decimal(12,3) AS(IFNULL(n,0.125))","NULL の代わり")
    ];
    /// <summary>取り込んだ行と、取り込んだ後に書いた行の計算列が、元の DB と同じ値になること。</summary>
    [ExternalMySqlFact]public Task ImportedComputedColumnsGiveTheAnswersOfMySql()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var random=new Random(20261226);
        string Any(params string[] values)=>values[random.Next(values.Length)];
        string Row(int id)=>$"({id},{Any("NULL","0","1","-1","7","40000")},{Any("0","1","-5","30000")},{Any("NULL","0","-32768","32767")},{Any("NULL","0","255")},{Any("NULL","-8388608","8388607")},{Any("NULL","255","4294967295")},{Any("NULL","-5000000001","5000000001")},"
            +$"{Any("NULL","1","9999999999999999999")},{Any("NULL","0","1.50","-0.05","999999.99","-999999.99")},{Any("0","0.0001","-99.9999","99.9999","0.125")},{Any("NULL","0","9999999999.99")},{Any("NULL","''","'abc'","'日本 '","'Aé'")},{Any("''","'x'","'あ い'","'abcdef'")},{Any("''","'ab'","'あ'")},{Any("NULL","'2024-02-29'")})";
        await using var server=await Create([$"CREATE TABLE g({operands},{string.Join(",",computed.Select(static (item,index)=>$"g{index} {item.Type} AS({item.Formula}) {(index%2==0?"STORED":"VIRTUAL")}"))},KEY by_sum(g0),KEY by_total(g12),CONSTRAINT not_big CHECK(g0<1000000),CONSTRAINT named CHECK(g24<>'z-z'))",
            "CREATE VIEW seen AS SELECT id,g12*2 a,g24 b,g0+1 c FROM g WHERE g12>0",
            ..refusedComputed.Select(static (item,index)=>$"CREATE TABLE r{index}(id int PRIMARY KEY,{item.Columns})"),"CREATE TABLE keyed(a int,g int AS(a+1) STORED PRIMARY KEY)","CREATE TABLE filled(id int PRIMARY KEY,a int,g int AS(a+3) NOT NULL)"]);
        const string written="(id,a,b,s,t,m,u,big,wide,n,p,q,v,w,c,d)";
        // 答えが列に入らない行は、元の DB が断る。
        var kept=0;
        await using(var connection=server.Connect()){
            await connection.OpenAsync();
            for(var id=1;id<=300;id++){
                await using var command=new MySqlCommand($"INSERT INTO g{written} VALUES{Row(id)}",connection);
                try{kept+=await command.ExecuteNonQueryAsync();}catch(MySqlException error) when(error.Number is 1264 or 1690 or 1048 or 3819){}
            }
        }
        output.WriteLine($"入った行 {kept}");
        Assert.InRange(kept,50,299);
        var problems=new List<string>();
        using(var imported=await Imported.CreateAsync(server)){
            foreach(var issue in imported.Issues){output.WriteLine($"{issue.Code}|{issue.Name}|{issue.Column}|{issue.Difference}");}
            foreach(var sql in new[]{"SELECT * FROM {0}g","SELECT * FROM {0}seen"}){
                var (expected,actual)=(await Imported.RunAsync(server,string.Format(CultureInfo.InvariantCulture,sql,"")),imported.Run(string.Format(CultureInfo.InvariantCulture,sql,"dbo.")));
                if(Sorted(expected)!=Sorted(actual)){problems.Add(sql+"\n"+Difference(expected,actual));}
            }
            foreach(var (index,(columns,reason)) in refusedComputed.Index()){
                var issue=imported.Issues.FirstOrDefault(issue=>issue.Name=="r"+index&&issue.Code=="MYSQL_TABLE");
                if(issue?.Difference.Contains(reason,StringComparison.Ordinal)!=true){problems.Add($"{columns} を断る理由が違います: {issue?.Difference}");}
            }
            Assert.Equal(["filled"],imported.Issues.Where(static issue=>issue.Code=="MYSQL_COMPUTED_NULL").Select(static issue=>issue.Name));
            Assert.Contains(imported.Issues,static issue=>issue.Name=="keyed"&&issue.Difference.Contains("主キー",StringComparison.Ordinal));
        }
        await using var published=await Published.CreateAsync(server,certificate);
        foreach(var sql in new[]{
            $"INSERT INTO g{written} VALUES(1001,5,6,7,8,9,10,11,12,13.25,1.5,14,N'v',N'日本',N'c','2024-01-02')",
            $"INSERT INTO g{written} VALUES(1002,NULL,6,NULL,NULL,NULL,NULL,NULL,NULL,NULL,1.5,NULL,NULL,N'',N'',NULL)",
            $"INSERT INTO g{written} VALUES(1003,2,6,NULL,NULL,NULL,NULL,NULL,NULL,NULL,1.5,NULL,NULL,N'',N'',NULL)",
            "UPDATE g SET a=a+100,n=n-0.5,w=N'new' WHERE id>=1001","UPDATE g SET n=NULL,a=3 WHERE id=1001",
            "UPDATE g SET a=1000000 WHERE id=1001","UPDATE g SET w=N'z' WHERE id=1001","UPDATE g SET a=2147483647 WHERE id=1001","UPDATE g SET n=999999.99,b=2000000000 WHERE id=1001","DELETE FROM g WHERE g0=9"}){
            var (expected,actual)=(await Imported.RunAsync(server,sql.Replace("N'","'",StringComparison.Ordinal)),await published.RunAsync(sql.Replace(" g"," dbo.g",StringComparison.Ordinal).Replace(" dbo.g0"," g0",StringComparison.Ordinal)));
            var (before,after)=(await Imported.RunAsync(server,"SELECT * FROM g WHERE id>1000"),await published.RunAsync("SELECT * FROM dbo.g WHERE id>1000"));
            output.WriteLine($"{sql}\n  MySQL {expected}\n  C#    {actual}");
            // 答えが列に入らない行は、どちらも断る。エラーの文は違う。
            if(expected!=actual&&!(expected=="エラー 範囲の外"&&actual.StartsWith("エラー ",StringComparison.Ordinal))||Sorted(before)!=Sorted(after)){problems.Add($"{sql}\n  MySQL {expected}\n  C#    {actual}\n{Difference(before,after)}");}
        }
        Assert.True(problems.Count==0,string.Join("\n",problems));
    });

    // 行の順は決まっていない。
    private static string Sorted(string text)=>string.Join("\n",text.Split('\n').Take(1).Concat(text.Split('\n').Skip(1).Order(StringComparer.Ordinal)));
    private static string Difference(string expected,string actual){
        var (left,right)=(Sorted(expected).Split('\n'),Sorted(actual).Split('\n'));
        var text=new global::System.Text.StringBuilder();
        if(left[0]!=right[0]){text.Append($"  MySQL {left[0]}\n  C#    {right[0]}\n");}
        var names=left[0].Split(',');
        foreach(var (first,second) in left.Skip(1).Zip(right.Skip(1)).Where(static pair=>pair.First!=pair.Second).Take(4)){
            var (a,b)=(first.Split('|'),second.Split('|'));
            if(a.Length!=b.Length){text.Append($"  MySQL {first}\n  C#    {second}\n");}
            else{text.Append("  "+string.Join(" ",a.Zip(b).Select((pair,index)=>pair.First==pair.Second?null:$"{names.ElementAtOrDefault(index)}: MySQL {pair.First} C# {pair.Second}").OfType<string>())+"\n");}
        }
        return text.Append($"  行の数 MySQL {left.Length-2} C# {right.Length-2}\n").ToString();
    }
    private static async Task<ExternalMySql.Server> Create(IEnumerable<string> statements){
        var server=await ExternalMySql.Server.CreateAsync();
        try{
            await using var connection=server.Connect();
            await connection.OpenAsync();
            foreach(var statement in statements){
                await using var command=new MySqlCommand(statement,connection);
                try{await command.ExecuteNonQueryAsync();}
                catch(MySqlException error){throw new InvalidOperationException(statement+"\n"+error.Message,error);}
            }
            return server;
        }catch{
            await server.DisposeAsync();
            throw;
        }
    }

    /// <summary>実物の MySQL から取り込んで公開した DB。製品と同じ、SQL Server の通信の口(TDS)から動かす。</summary>
    private sealed class Published:IAsyncDisposable{
        private const string name="imported";
        // 作った DLL は、使っている間は Windows では消せないので、置き場は残す。
        private readonly string root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),"mysql-published-"+Guid.NewGuid().ToString("N"));
        private readonly Stack<IDisposable> owned=new();
        private OidcDevelopmentIssuer? issuer;
        private SqlConnection? connection;
        private RoutineCatalog[] routines=[];
        internal IReadOnlyList<CompatibilityIssue> Issues{get;private set;}=[];

        internal static async Task<Published> CreateAsync(ExternalMySql.Server server,System.Security.Cryptography.X509Certificates.X509Certificate2 certificate){
            var published=new Published();
            try{
                await published.Open(server,certificate);
                return published;
            }catch{
                await published.DisposeAsync();
                throw;
            }
        }
        private T Own<T>(T value) where T:IDisposable{
            this.owned.Push(value);
            return value;
        }
        private async Task Open(ExternalMySql.Server server,System.Security.Cryptography.X509Certificates.X509Certificate2 certificate){
            var catalog=ExternalTransferService.GatewayCatalog(await MySqlCatalogReader.ReadAsync((sql,_)=>Imported.ReadText(server,sql)),name);
            this.Issues=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)){PreserveDuplicateRows=true}).Compatibility;
            this.routines=[..catalog.Schemas.SelectMany(static schema=>schema.Routines)];
            var configuration=new DirectoryInfo(AppContext.BaseDirectory).Name;
            var generator=Environment.GetEnvironmentVariable("SEAMLESS_TEST_GENERATOR_ASSEMBLY")??Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","Generator",configuration,"Seamless.Database.Generator.dll"));
            var compiler=new GeneratedAssemblyBuilder(new(Path.Combine(this.root,"generated"),Path.Combine(this.root,"cache"),Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet","dotnet.exe"),generator,[..GeneratedAssemblyBuilder.RuntimeReferences()]));
            var gateway=this.Own(await GatewayDatabaseHost.OpenAsync(Path.Combine(this.root,"data"),compiler,Seamless.Database.Gateway.Tests.GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=256L<<20},[]));
            this.issuer=await OidcDevelopmentIssuer.StartAsync();
            var tokens=this.Own(new OidcTokenVerifier(this.issuer.Settings));
            var subject=new SecuritySubjectId(this.issuer.Id,"importer");
            var (serverId,roleId)=(Guid.NewGuid(),Guid.NewGuid());
            // 作った利用者が DB の所有者になり、全部を使える。
            var policy=this.Own(new AuthorizationManager(new(1,[new(serverId,null,SecurityResourceKind.Server,"gateway")],
                [new(roleId,"creator",[new(serverId,SecurityPermission.CreateDatabase)])],[new(subject,SecurityPrincipalKind.User,roleId)])));
            using(var creating=policy.CreateSession(new AuthenticatedIdentity(subject,subject.Value,[],DateTimeOffset.UtcNow.AddHours(1),DateTimeOffset.UtcNow))){
                using var operation=creating.BeginOperation();
                await gateway.Transactions.CreateDatabaseAsync(catalog,operation,serverId);
            }
            var authorization=new HttpGatewayAuthorization(tokens,(identity,cancellation)=>{
                using var login=policy.CreateSession(identity);
                return ValueTask.FromResult<AuthorizationLease?>(login.BeginOperation(cancellation));
            },static _=>null){OwnerRegistry=gateway.Databases};
            var tds=this.Own(TdsServer.CreateAuthenticated(0,new(gateway.Databases),certificate,authorization,(identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity))));
            tds.Start();
            var pin=Path.Combine(this.root,"gateway.cer");
            await File.WriteAllBytesAsync(pin,certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert));
            var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog=name,Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=60};
            settings["Server Certificate"]=pin;
            this.connection=new(settings.ConnectionString){AccessToken=this.issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")};
            await this.connection.OpenAsync();
            foreach(var table in catalog.Schemas[0].Tables.OrderBy(static table=>table.ForeignKeys.Count)){await this.Fill(server,table);}
        }
        // 元の番号のまま入れる。続きの番号は、目録が持つ元の DB の続きになる。
        private async Task Fill(ExternalMySql.Server server,TableCatalog table){
            // 計算列には書けない。
            var filled=table.Columns.Where(static column=>column.ComputedDefinition is null).Select(static column=>column.Name).ToArray();
            var columns=string.Join(",",filled.Select(static name=>"["+name+"]"));
            var identity=table.Columns.Any(static column=>column.IsIdentity);
            await using var source=Imported.Prepared(server);
            await source.OpenAsync();
            await using var command=new MySqlCommand($"SELECT {string.Join(",",filled.Select(static name=>"`"+name+"`"))} FROM {table.Name} ORDER BY id",source);
            await using var reader=await command.ExecuteReaderAsync();
            if(identity){await this.Execute($"SET IDENTITY_INSERT dbo.{table.Name} ON");}
            while(await reader.ReadAsync()){
                var values=string.Join(",",Enumerable.Range(0,reader.FieldCount).Select(index=>Imported.Text(reader.IsDBNull(index)?null:reader.GetValue(index)) is var text&&text.StartsWith('\'')
                    ?"N'"+text[1..^1].Replace("'","''",StringComparison.Ordinal)+"'":text.Contains(':',StringComparison.Ordinal)||DateOnly.TryParseExact(text,"yyyy-MM-dd",out _)?"'"+text+"'":text));
                await this.Execute($"INSERT INTO dbo.{table.Name}({columns}) VALUES({values})");
            }
            if(identity){await this.Execute($"SET IDENTITY_INSERT dbo.{table.Name} OFF");}
        }
        private async Task Execute(string sql){
            await using var command=new SqlCommand(sql,this.connection);
            await command.ExecuteNonQueryAsync();
        }
        /// <summary>SQL を流し、結果の表を順に返す。</summary>
        internal async Task<string> RunAsync(string sql){
            await using var command=new SqlCommand(sql,this.connection);
            return await Answer(command,null);
        }
        /// <summary>手続きを呼ぶ。@ で始まる引数は、結果を受け取る変数である。</summary>
        internal async Task<string> CallAsync(string procedure,string text){
            await using var command=new SqlCommand("dbo."+procedure,this.connection){CommandType=System.Data.CommandType.StoredProcedure};
            var routine=this.routines.FirstOrDefault(routine=>routine.Name==procedure);
            if(routine is null){return "取り込んでいません";}
            SqlParameter? received=null;
            foreach(var (value,parameter) in (text.Length==0?[]:text.Split(',')).Zip(routine.Parameters)){
                var added=command.Parameters.Add(parameter.Name,Enum.Parse<System.Data.SqlDbType>(parameter.Type.SqlTypeName!,true));
                if(parameter.Type.MaximumLength is{} length){added.Size=length;}
                if(parameter.Type.Precision is{} precision&&added.SqlDbType==System.Data.SqlDbType.Decimal){(added.Precision,added.Scale)=(precision,parameter.Type.Scale??0);}
                added.Value=value switch{
                    "NULL" or "@a"=>DBNull.Value,
                    "@b"=>21,
                    ['\'',..var inner,'\'']=>added.SqlDbType==System.Data.SqlDbType.DateTime2?DateTime.Parse(inner,CultureInfo.InvariantCulture):inner,
                    _=>decimal.Parse(value,CultureInfo.InvariantCulture)
                };
                if(value.StartsWith('@')){
                    added.Direction=System.Data.ParameterDirection.InputOutput;
                    received=added;
                }
            }
            return await Answer(command,received);
        }
        private static async Task<string> Answer(SqlCommand command,SqlParameter? received){
            var results=new List<string>();
            try{
                await using(var reader=await command.ExecuteReaderAsync()){
                    do{
                        if(reader.FieldCount==0){continue;}
                        var text=new global::System.Text.StringBuilder(string.Join(",",Enumerable.Range(0,reader.FieldCount).Select(reader.GetName))+"\n");
                        while(await reader.ReadAsync()){text.AppendJoin("|",Enumerable.Range(0,reader.FieldCount).Select(index=>Imported.Text(reader.GetValue(index)))).Append('\n');}
                        results.Add(text.ToString());
                    }while(await reader.NextResultAsync());
                }
            }catch(SqlException error){
                return Imported.Failure(error.Number,error.Message);
            }
            if(received is not null){results.Add($"r\n{Imported.Text(received.Value)}\n");}
            return string.Join("----\n",results);
        }
        public async ValueTask DisposeAsync(){
            if(this.connection is not null){await this.connection.DisposeAsync();}
            while(this.owned.TryPop(out var item)){item.Dispose();}
            if(this.issuer is not null){await this.issuer.DisposeAsync();}
        }
    }
    /// <summary>実物の MySQL から、製品と同じ道で取り込んだメモリ上の DB。ビュー・関数・手続きを SQL で動かし、実物と同じ形の文字で答えを返す。</summary>
    private sealed class Imported:IDisposable{
        private readonly ManagedLoadContext context=new();
        private readonly DatabaseContainer database;
        private readonly GatewayTransactionManager transactions;
        private readonly SqlExecutionEngine engine;
        private readonly SessionContext session;
        internal DatabaseCatalog Catalog{get;}
        /// <summary>取り込めなかった物と、元の DB と違う所。</summary>
        internal IReadOnlyList<CompatibilityIssue> Issues{get;}
        internal IReadOnlyList<Seamless.Database.Rdbms.GeneratedSourceFile> Files{get;}
        private readonly string root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??Path.GetTempPath(),"mysql-imported-"+Guid.NewGuid().ToString("N"));

        internal static async Task<Imported> CreateAsync(ExternalMySql.Server server)=>new(server,await MySqlCatalogReader.ReadAsync((sql,_)=>ReadText(server,sql)));
        private Imported(ExternalMySql.Server server,DatabaseCatalog catalog){
            this.Catalog=catalog;
            var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)){PreserveDuplicateRows=true});
            this.Issues=generated.Compatibility;
            this.Files=generated.Files;
            using var build=new RuntimeCompiler().Compile(new("mysql-definitions",[..generated.Files.Select(static file=>new SourceFile(file.RelativePath,file.Content))],[]));
            Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Where(static item=>item.Severity=="Error").Select(item=>$"{item.Message} {item.Path} {generated.Files.FirstOrDefault(file=>file.RelativePath==item.Path)?.Content.Substring(item.Start,item.Length)}")));
            using var image=new MemoryStream(build.AssemblyBytes);
            var type=this.context.LoadFromStream(image).GetType(generated.TypeFullName,true)!;
            this.transactions=new(Path.Combine(this.root,"gateway"));
            this.database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.OnStorage(Path.Combine(this.root,"data")) with{TemporaryDirectory=Path.Combine(this.root,"temporary"),RecordSerialization=DatabaseRecordSerialization.CanonicalV1,GatewayProfile=this.transactions.Profile(1)}])!;
            using(var source=new MySqlImportSource(Prepared(server),generated.Tables,true,default)){
                source.StageForImport(catalog,static ()=>false,static (_,_)=>{},default);
                _=GeneratedDatabaseLoader.Load(this.database,generated.Tables,source);
            }
            var published=SeamlessCatalogReader.Read(type);
            var adapter=new InProcessDatabaseAdapter(this.database,catalog:published.Catalog);
            var registry=new DatabaseRegistry(transactions:this.transactions);
            registry.Register("imported",adapter,views:[..published.Views.Select(static view=>new DatabaseViewDefinition(view.Schema,view.Name,null,[]))],
                routines:[..catalog.Schemas.SelectMany(static schema=>schema.Routines).Select(static routine=>new DatabaseRoutineDefinition("dbo",routine.Name,null,routine))],defaultCollation:catalog.DefaultCollation);
            this.transactions.Recover();
            this.engine=new(registry);
            this.session=new(1,"imported");
        }
        // 目録と行の読み取りは、製品と同じ設定で行う。
        internal static MySqlConnection Prepared(ExternalMySql.Server server){
            var connection=server.Connect();
            connection.StateChange+=(_,change)=>{
                if(change.CurrentState!=System.Data.ConnectionState.Open){return;}
                foreach(var setting in MySqlCatalogReader.Settings){
                    using var command=new MySqlCommand(setting,connection);
                    command.ExecuteNonQuery();
                }
            };
            return connection;
        }
        internal static async Task<string> ReadText(ExternalMySql.Server server,string sql){
            await using var connection=Prepared(server);
            await connection.OpenAsync();
            await using var command=new MySqlCommand(sql,connection);
            return await MySqlCatalogReader.ReadTextAsync(command);
        }
        // エラーの番号は製品ごとに違うので、種類で比べる。
        private static string Kind(int number)=>number switch{
            2601 or 2627=>"同じ値",547=>"制約",515=>"NULL",2628 or 8152=>"長すぎる",8134=>"0で割る",8115 or 220 or 517 or 3623=>"範囲の外",530=>"再帰の上限",>=50000=>"利用者",_=>number.ToString(CultureInfo.InvariantCulture)
        };
        private static string Kind(MySqlException error)=>(error.Number,error.SqlState) switch{
            (1062,_)=>"同じ値",(1451 or 1452 or 3819,_)=>"制約",(1048 or 1364,_)=>"NULL",(1406 or 1265,_)=>"長すぎる",(1365,_)=>"0で割る",(3636,_)=>"再帰の上限",(1264 or 1690 or 1441 or 6527 or 3020,_)=>"範囲の外",(1172 or 1339,_) or (_,"45000")=>"利用者",_=>error.Number+" "+error.Message
        };
        internal static string Failure(int number,string message)=>number==50000&&message.StartsWith("Data too long",StringComparison.Ordinal)?"エラー 長すぎる"
            :Kind(number) is var kind&&int.TryParse(kind,out _)||number>=50000?$"エラー {kind} {message}":"エラー "+kind;
        /// <summary>T-SQL を流し、結果の表を順に返す。失敗したら、エラーの種類と文を返す。</summary>
        internal string Run(string sql){
            try{
                return string.Join("----\n",this.engine.ExecuteBatch(sql,this.session).Select(static result=>(Columns:result.Columns,Rows:result.Rows.ToArray())).Where(static result=>result.Columns.Count!=0)
                    .Select(static result=>string.Join(",",result.Columns.Select(static column=>column.Name))+"\n"+string.Concat(result.Rows.Select(static row=>string.Join("|",row.Select(Text))+"\n"))));
            }catch(SqlQueryException error){
                return Failure(error.Number,error.Message);
            }catch(SqlFunctionException error){
                return Failure(error.Number,error.Message);
            }
        }
        /// <summary>実物の MySQL へ同じことを頼んだ答え。</summary>
        internal static async Task<string> RunAsync(ExternalMySql.Server server,string sql){
            await using var connection=Prepared(server);
            await connection.OpenAsync();
            await using var command=connection.CreateCommand();
            command.CommandText="SET sql_mode=DEFAULT";
            await command.ExecuteNonQueryAsync();
            command.CommandText=sql;
            var results=new List<string>();
            try{
                await using var reader=await command.ExecuteReaderAsync();
                do{
                    if(reader.FieldCount==0){continue;}
                    var names=Enumerable.Range(0,reader.FieldCount).Select(reader.GetName);
                    var text=new global::System.Text.StringBuilder(string.Join(",",names)+"\n");
                    while(await reader.ReadAsync()){
                        text.AppendJoin("|",Enumerable.Range(0,reader.FieldCount).Select(index=>Text(reader.IsDBNull(index)?null:reader.GetDataTypeName(index)=="DECIMAL"?Number(reader.GetMySqlDecimal(index).ToString()):reader.GetValue(index)))).Append('\n');
                    }
                    results.Add(text.ToString());
                }while(await reader.NextResultAsync());
            }catch(MySqlException error){
                var user=error.SqlState=="45000";
                return $"エラー {Kind(error)}{(user||error.Number is 1172 or 1339?" "+error.Message:"")}";
            }
            return string.Join("----\n",results);
        }
        private static object Number(string text)=>decimal.TryParse(text,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var number)?number:text;
        internal static string Text(object? value)=>SqlServerImportSource.ToSqlValue(value) switch{
            null or DBNull=>"NULL",
            bool flag=>flag?"1":"0",
            string text=>"'"+text+"'",
            // SQL Server の決まりに合わせた部品は、-0 を 0 にする。どちらも同じ値である。
            0d or 0f=>"0",
            decimal number=>number.ToString("0.############################",CultureInfo.InvariantCulture),
            byte[] bytes=>"0x"+Convert.ToHexString(bytes),
            DateOnly day=>day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
            DateTime{TimeOfDay.Ticks:0} day=>day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
            DateTime moment=>moment.ToString("yyyy-MM-ddTHH:mm:ss.ffffff",CultureInfo.InvariantCulture),
            TimeOnly time=>time.ToTimeSpan().ToString("c",CultureInfo.InvariantCulture),
            TimeSpan time=>time.ToString("c",CultureInfo.InvariantCulture),
            DateTimeOffset moment=>Text(moment.UtcDateTime),
            double or float=>Convert.ToDouble(value,CultureInfo.InvariantCulture).ToString("G15",CultureInfo.InvariantCulture),
            IFormattable number=>number.ToString(null,CultureInfo.InvariantCulture),
            var other=>other.ToString()!
        };
        public void Dispose(){
            this.session.Dispose();
            this.transactions.Dispose();
            this.database.Dispose();
            this.context.Unload();
            if(Directory.Exists(this.root)){Directory.Delete(this.root,true);}
        }
    }
}
/// <summary>SQL Server から来たトリガーを MySQL へ書き出し、同じ書き込みを両方で動かして、全部の表の中身とエラーの文を比べる。</summary>
public sealed class ExternalMySqlTriggers(ITestOutputHelper output){
    private const string order="SQL_Latin1_General_CP1_CI_AS";
    private const string start="BEGIN DECLARE @Count int; SET @Count=@@ROWCOUNT; IF @Count=0 RETURN; SET NOCOUNT ON; ";
    private const string guarded=start+"BEGIN TRY ";
    private const string handler=" END TRY BEGIN CATCH EXECUTE [dbo].[uspPrintError]; IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END EXECUTE [dbo].[uspLogError]; END CATCH; END";
    private static ColumnCatalog Column(string name,string type,bool nullable=false,short length=4,byte precision=10,byte scale=0,string? preset=null)=>
        new(0,name,type.Contains("char",StringComparison.Ordinal)?new(DatabaseTypeKind.String,nullable,length,SqlTypeName:type,Collation:order):SqlServerTypeMapper.Map(type,nullable,length,precision,scale) with{RuntimeType=null},false,preset);
    private static ColumnCatalog Money(string name,bool nullable=false,string? preset=null)=>Column(name,"money",nullable,8,19,4,preset);
    private static ColumnCatalog Time(string name,bool nullable=false)=>Column(name,"datetime",nullable,8,23,3);
    private static ColumnCatalog Tiny(string name)=>Column(name,"tinyint",false,1,3,preset:"((0))");
    private static TableCatalog Table(string name,int keys,ColumnCatalog[] columns,params (string Name,string Text)[] triggers){
        columns=[..columns.Select(static (column,index)=>column with{Ordinal=index})];
        return new(name,columns,new("PK_"+name,[..columns.Take(keys).Select(static column=>new KeyColumnCatalog(column.Name,false))])){Triggers=[..triggers.Select(trigger=>{
            var instead=trigger.Text.StartsWith("INSTEAD",StringComparison.Ordinal);
            var sql="CREATE TRIGGER [dbo].["+trigger.Name+"] ON [dbo].["+name+"] "+trigger.Text;
            return new TriggerCatalog(trigger.Name,sql,instead,false){Program=SqlServerTriggerProgram.Parse("dbo",name,trigger.Name,instead,sql)??throw new InvalidDataException(trigger.Name)};
        })]};
    }
    private static DatabaseCatalog Catalog(){
        const string trail="INSERT INTO [dbo].[Trail]([Source],[Kind],[Quantity]) SELECT ";
        const string subtotal="UPDATE [dbo].[Orders] SET [dbo].[Orders].[SubTotal]=(SELECT SUM([dbo].[Lines].[Price]) FROM [dbo].[Lines] WHERE [dbo].[Orders].[Id]=[dbo].[Lines].[OrderId]) WHERE [dbo].[Orders].[Id] IN (SELECT inserted.[OrderId] FROM inserted);";
        TableCatalog[] tables=[
            Table("Trail",1,[Column("No","int") with{IsIdentity=true},Column("Source","int"),Column("Kind","nchar",false,1),Column("Quantity","int",preset:"((-1))"),Column("Extra","int",true)]),
            Table("Orders",1,[Column("Id","int"),Money("SubTotal",true,"((0.00))")]),
            // 合計と、変更した日時を直す。
            Table("Lines",2,[Column("OrderId","int"),Column("No","int"),Column("Quantity","smallint",false,2,5),Money("Price"),Time("Changed",true),Column("Note","nvarchar",true,20)],
                ("iLines","AFTER INSERT AS "+guarded+trail+"inserted.[OrderId],'P',inserted.[Quantity] FROM inserted INNER JOIN [dbo].[Orders] ON inserted.[OrderId]=[dbo].[Orders].[Id]; "+subtotal+handler),
                ("uLines","AFTER UPDATE AS "+guarded+subtotal+" UPDATE [dbo].[Lines] SET [dbo].[Lines].[Changed]=GETDATE() FROM inserted WHERE inserted.[OrderId]=[dbo].[Lines].[OrderId] AND inserted.[No]=[dbo].[Lines].[No];"+handler),
                ("dLines","AFTER DELETE AS "+guarded+subtotal.Replace("inserted","deleted",StringComparison.Ordinal)+handler)) with{ForeignKeys=[new("FK_Lines_Orders","dbo","Orders",[("OrderId","Id")],"NO_ACTION","NO_ACTION")]},
            // 版の番号を、書き換えるたびに1つ増やす。
            Table("Revised",1,[Column("Id","int"),Column("Name","nvarchar",true,20),Tiny("Revision")],
                ("uRevised","AFTER UPDATE AS "+start+"UPDATE [dbo].[Revised] SET [dbo].[Revised].[Revision]=[dbo].[Revised].[Revision]+1 WHERE [dbo].[Revised].[Id] IN (SELECT inserted.[Id] FROM inserted); END")),
            // 1つのトリガーが、いくつもの操作で動く。UPDATE(列) は、追加ではいつも真、削除ではいつも偽。
            Table("Works",1,[Column("Id","int"),Column("Product","int"),Column("Quantity","int"),Column("Note","nvarchar",true,20)],
                ("aWorks","AFTER INSERT, DELETE AS "+start+"IF UPDATE([Quantity]) BEGIN "+trail+"inserted.[Id],N'W',inserted.[Quantity] FROM inserted; END; "+trail+"deleted.[Id],N'D',deleted.[Quantity] FROM deleted WHERE deleted.[Note]=N'old' OR deleted.[Quantity]>5; END"),
                ("bWorks","AFTER UPDATE AS BEGIN INSERT INTO [dbo].[Trail]([Source],[Kind],[Quantity],[Extra]) SELECT d.[Id],N'B',i.[Quantity]+d.[Quantity],(SELECT COUNT(*) FROM [dbo].[Orders] o WHERE o.[Id]<i.[Product]) FROM inserted i INNER JOIN deleted d ON i.[Id]=d.[Id] WHERE NOT (i.[Quantity] BETWEEN 3 AND 4) AND i.[Note] IS NOT NULL; END")),
            // 別の表を直すと、その表のトリガーも動く。
            Table("Parts",1,[Column("Id","int"),Column("Stock","int")],("uParts","AFTER UPDATE AS BEGIN UPDATE [dbo].[Shelves] SET [Stock]=inserted.[Stock],[Moves]=[dbo].[Shelves].[Moves]+1 FROM inserted WHERE [dbo].[Shelves].[Id]=inserted.[Id] AND inserted.[Stock]<100; END")),
            Table("Shelves",1,[Column("Id","int"),Column("Stock","int"),Column("Moves","int",preset:"((0))")],("uShelves","AFTER UPDATE AS BEGIN "+trail+"inserted.[Id],N'S',inserted.[Stock]+deleted.[Stock] FROM inserted INNER JOIN deleted ON inserted.[Id]=deleted.[Id]; END")),
            // 自動の番号を持つ表の、既定値の入った列を読んで直す。別の表と結んで、もう1つの表も直す。
            Table("Stamped",1,[Column("Id","int") with{IsIdentity=true},Column("N","int",preset:"((5))"),Column("Copy","int",true),Column("Order","int")],
                ("iStamped","AFTER INSERT, UPDATE AS "+start+"UPDATE [dbo].[Stamped] SET [Copy]=[dbo].[Stamped].[N]+1 FROM inserted WHERE [dbo].[Stamped].[Id]=inserted.[Id] AND inserted.[N]>3; "
                    +"UPDATE [dbo].[Mirror] SET [N]=inserted.[N]+o.[Id],[Name]=N'日本' FROM inserted INNER JOIN [dbo].[Orders] o ON o.[Id]=inserted.[Order] WHERE [dbo].[Mirror].[Id]=inserted.[Id]; END")),
            // 型ごとの、写し方と比べ方。固定長の文字は、後ろの空白も値に入る。
            Table("Kinds",1,[Column("Id","int"),Column("Flag","bit",true,1,1),Column("Code","char",true,4),Time("At",true),Money("Price",true),Column("Mark","uniqueidentifier",true,16),Column("Small","tinyint",true,1,3),Column("Text","nvarchar",true,10)],
                ("iKinds","AFTER INSERT AS "+start+"INSERT INTO [dbo].[Copies]([Id],[Flag],[Code],[At],[Price],[Mark],[Text],[Number]) SELECT inserted.[Id],inserted.[Flag],inserted.[Code]+N'|',inserted.[At],inserted.[Price]+inserted.[Price],inserted.[Mark],inserted.[Text]+inserted.[Code]+N'|',inserted.[Small]+inserted.[Small] FROM inserted "
                    +"WHERE inserted.[Flag]=1 OR inserted.[Flag] IS NULL OR inserted.[Code]=N'AB' OR inserted.[Text]<>N'x'; END")),
            Table("Copies",1,[Column("Id","int"),Column("Flag","bit",true,1,1),Column("Code","nvarchar",true,10),Time("At",true),Money("Price",true),Column("Mark","uniqueidentifier",true,16),Column("Text","nvarchar",true,20),Column("Number","int",true)]),
            Table("Mirror",1,[Column("Id","int"),Column("N","int",true),Column("Name","nvarchar",true,20)]),
            Table("Vendors",1,[Column("Id","int"),Column("Name","nvarchar",false,20)],
                ("dVendors","INSTEAD OF DELETE NOT FOR REPLICATION AS "+guarded+"DECLARE @DeleteCount int; SELECT @DeleteCount=COUNT(*) FROM deleted; IF @DeleteCount>0 BEGIN RAISERROR(N'消せません。''印''だけを付けてください。',10,1); IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END END;"+handler)),
            Table("Jobs",1,[Column("Id","smallint",false,2,5),Tiny("Low"),Tiny("High")]),
            Table("Staff",1,[Column("Id","char",false,4),Column("Job","smallint",false,2,5),Tiny("Level")],
                ("staff_insupd","FOR INSERT, UPDATE AS DECLARE @low tinyint,@high tinyint,@level tinyint,@job smallint SELECT @low=j.[Low],@high=j.[High],@level=i.[Level],@job=i.[Job] FROM [dbo].[Staff] e,[dbo].[Jobs] j,inserted i WHERE e.[Id]=i.[Id] AND i.[Job]=j.[Id] "
                    +"IF (@job=1) AND (@level<>10) BEGIN RAISERROR('Job id 1 expects the default level of 10.',16,1) ROLLBACK TRANSACTION END ELSE IF NOT (@level BETWEEN @low AND @high) BEGIN RAISERROR('The level for job_id:%d should be between %d and %d.',16,1,@job,@low,@high) ROLLBACK TRANSACTION END")),
            // 引数の無い関数で期間を決め、別の表の合計を直す。
            Table("Sales",1,[Column("Id","int"),Tiny("Status"),Money("Amount"),Time("Day"),Column("Seller","int",true)],
                ("uSales","AFTER UPDATE NOT FOR REPLICATION AS "+guarded+"DECLARE @From datetime,@To datetime; SET @From=[dbo].[StartDay](); SET @To=[dbo].[EndDay](); UPDATE [dbo].[Sellers] SET [dbo].[Sellers].[Total]=(SELECT SUM([dbo].[Sales].[Amount]) FROM [dbo].[Sales] WHERE [dbo].[Sellers].[Id]=[dbo].[Sales].[Seller] AND ([dbo].[Sales].[Status]=5) AND ([dbo].[Sales].[Day] BETWEEN @From AND @To)) "
                    +"WHERE [dbo].[Sellers].[Id] IN (SELECT DISTINCT inserted.[Seller] FROM inserted);"+handler)),
            Table("Sellers",1,[Column("Id","int"),Money("Total",true)])];
        RoutineCatalog Day(string name,string day){
            var routine=new RoutineCatalog("dbo",name,RoutineKind.ScalarFunction,SqlServerTypeMapper.Map("datetime",true,8,23,3),[],[],"CREATE FUNCTION [dbo].["+name+"]() RETURNS [datetime] AS BEGIN RETURN CONVERT(datetime,'"+day+"',112); END",false,0,1);
            Assert.True(SqlServerRoutineCompiler.TryCompile(routine,order,out var body,out var reason),reason);
            return routine with{Implementation=body};
        }
        RoutineCatalog Routine(string name)=>new("dbo",name,RoutineKind.StoredProcedure,null,[],[],"CREATE PROCEDURE [dbo].["+name+"] AS BEGIN SET NOCOUNT ON; PRINT '"+name+"'; END",false,0,0);
        return new("Copy",[new("dbo",tables,[],[Routine("uspPrintError"),Routine("uspLogError"),Day("StartDay","20240101"),Day("EndDay","20241231")])],order);
    }
    // 書いた順に動かす。何行もまとめて書く文、0行の文、途中の行で失敗する文、値の変わらない文を入れる。
    private static readonly string[] scenario=[
        "INSERT INTO [dbo].[Orders]([Id]) VALUES(1),(2),(3)","INSERT INTO [dbo].[Lines]([OrderId],[No],[Quantity],[Price]) VALUES(1,1,2,1.25)","INSERT INTO [dbo].[Lines]([OrderId],[No],[Quantity],[Price]) VALUES(1,2,3,2.5),(2,3,1,9.99),(1,4,7,0.5)",
        "UPDATE [dbo].[Lines] SET [Quantity]=[Quantity]+5 WHERE [OrderId]<3","UPDATE [dbo].[Lines] SET [Changed]=NULL","UPDATE [dbo].[Lines] SET [Price]=[Price] WHERE [No]=3","UPDATE [dbo].[Lines] SET [Price]=1 WHERE [No]=99","INSERT INTO [dbo].[Lines]([OrderId],[No],[Quantity],[Price]) VALUES(3,9,1,1),(77,9,1,1)",
        "INSERT INTO [dbo].[Lines]([OrderId],[No],[Quantity],[Price]) VALUES(3,5,1,1),(1,1,1,1)","DELETE FROM [dbo].[Lines] WHERE [No] IN (1,3)","DELETE FROM [dbo].[Lines] WHERE [OrderId]=1",
        "INSERT INTO [dbo].[Revised]([Id],[Name]) VALUES(1,N'a'),(2,N'b'),(3,NULL)","UPDATE [dbo].[Revised] SET [Name]=N'c'","UPDATE [dbo].[Revised] SET [Name]=N'c' WHERE [Id]=2","UPDATE [dbo].[Revised] SET [Revision]=254 WHERE [Id]=3","UPDATE [dbo].[Revised] SET [Name]=N'd'","UPDATE [dbo].[Revised] SET [Revision]=NULL WHERE [Id]=1","UPDATE [dbo].[Revised] SET [Revision]=9,[Name]=N'e' WHERE [Id]<3",
        "INSERT INTO [dbo].[Works]([Id],[Product],[Quantity],[Note]) VALUES(1,1,2,N'old'),(2,4,6,NULL),(3,2,3,N'new')","UPDATE [dbo].[Works] SET [Note]=N'OLD ' WHERE [Id]=3","UPDATE [dbo].[Works] SET [Quantity]=[Quantity]+1","UPDATE [dbo].[Works] SET [Note]=N'x'","UPDATE [dbo].[Works] SET [Product]=2 WHERE [Id]=77","DELETE FROM [dbo].[Works] WHERE [Id]<3","DELETE FROM [dbo].[Works]",
        "INSERT INTO [dbo].[Parts]([Id],[Stock]) VALUES(1,10),(2,20),(3,30)","INSERT INTO [dbo].[Shelves]([Id],[Stock]) VALUES(1,10),(2,20)","UPDATE [dbo].[Parts] SET [Stock]=[Stock]+1","UPDATE [dbo].[Parts] SET [Stock]=[Stock]*5","UPDATE [dbo].[Parts] SET [Stock]=[Stock] WHERE [Id]=1","UPDATE [dbo].[Shelves] SET [Moves]=0",
        "INSERT INTO [dbo].[Sellers]([Id]) VALUES(1),(2),(3)","INSERT INTO [dbo].[Sales]([Id],[Status],[Amount],[Day],[Seller]) VALUES(1,5,10.5,'2024-01-01T00:00:00',1),(2,5,4,'2024-12-31T00:00:00',1),(3,1,7,'2024-06-01T00:00:00',2),(4,5,9,'2023-12-31T23:59:59',3),(5,5,1,'2024-02-02T00:00:00',NULL)",
        "UPDATE [dbo].[Sales] SET [Status]=5 WHERE [Id]=3","UPDATE [dbo].[Sales] SET [Amount]=[Amount]*2","UPDATE [dbo].[Sales] SET [Amount]=0,[Status]=1 WHERE [Seller]=2","UPDATE [dbo].[Sales] SET [Amount]=1 WHERE [Id]=2",
        "INSERT INTO [dbo].[Kinds]([Id],[Flag],[Code],[At],[Price],[Mark],[Small],[Text]) VALUES(1,1,'ab','2024-02-29T12:30:15',1.2345,'00112233-4455-6677-8899-AABBCCDDEEFF',100,N'x'),(2,0,'AB',NULL,-0.0001,NULL,0,N'x'),(3,NULL,'c',NULL,NULL,NULL,NULL,NULL),(4,0,'c','9999-12-31T23:59:59',0,NULL,1,N'X '),(5,0,NULL,NULL,1,NULL,1,N'日本 ')",
        "INSERT INTO [dbo].[Mirror]([Id]) VALUES(1),(2),(3),(4)","INSERT INTO [dbo].[Stamped]([Order]) VALUES(1),(2),(99)","INSERT INTO [dbo].[Stamped]([Order],[N]) VALUES(3,3)","UPDATE [dbo].[Stamped] SET [N]=[N]*2","UPDATE [dbo].[Stamped] SET [N]=1,[Copy]=NULL WHERE [Id]<3",
        "INSERT INTO [dbo].[Vendors]([Id],[Name]) VALUES(1,N'a'),(2,N'b')","DELETE FROM [dbo].[Vendors] WHERE [Id]=9","DELETE FROM [dbo].[Vendors] WHERE [Id]=1","DELETE FROM [dbo].[Vendors]","UPDATE [dbo].[Vendors] SET [Name]=N'c' WHERE [Id]=1",
        "INSERT INTO [dbo].[Jobs]([Id],[Low],[High]) VALUES(1,10,10),(2,20,30)","INSERT INTO [dbo].[Staff]([Id],[Job],[Level]) VALUES('A1',1,10)","INSERT INTO [dbo].[Staff]([Id],[Job],[Level]) VALUES('A2',1,11)","INSERT INTO [dbo].[Staff]([Id],[Job],[Level]) VALUES('A3',2,25),('A4',2,20)","UPDATE [dbo].[Staff] SET [Level]=31 WHERE [Id]='A3'","UPDATE [dbo].[Staff] SET [Level]=30 WHERE [Job]=2","INSERT INTO [dbo].[Staff]([Id],[Job],[Level]) VALUES('A5',9,1)"];
    // MySQL の側だけが断る文。違いとして知らせてある。
    private static readonly string[] stopped=["UPDATE [dbo].[Lines] SET [OrderId]=2 WHERE [No]=5","UPDATE [dbo].[Works] SET [Id]=[Id]+1","UPDATE [dbo].[Sales] SET [Seller]=3 WHERE [Id]=2"];

    [ExternalMySqlFact]public Task TriggersLeaveTheSameTables()=>this.Compare(true);
    [ExternalMySqlFact]public Task TriggersLeaveTheSameTablesWithExclusiveTransactions()=>this.Compare(false);
    private async Task Compare(bool versioned){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),"seamless-mysql-triggers-"+Guid.NewGuid().ToString("N"));
        var (builder,options)=ExternalPostgreSqlProcedures.Host(root,versioned);
        await using var target=new ExternalMySql.Server();
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),builder,options,[Catalog()]);
        // 公開した DB は、ゲートウェイの取引でしか読めない。同じ型の空の DB から書き出す。
        using var database=(DatabaseContainer)Activator.CreateInstance(((InProcessDatabaseAdapter)host.Databases.Resolve("Copy").Adapter).Database.GetType(),[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
        var exported=SeamlessCatalogReader.Read(database.GetType());
        var request=new DatabaseExportOptions(new MySqlConnectionStringBuilder(target.Connect().ConnectionString){Database=""}.ConnectionString,target.Name){ExcludedViews=["dbo.uspPrintError","dbo.uspLogError"]};
        var exporter=new MySqlVendor().Exporter;
        // 書き出しの部品は、DB を受け取る製品の口。
#pragma warning disable SDB010
        var failures=new List<ExportFailure>();
        var plan=exporter.Prepare(exported,request,database,failures,default);
        Assert.True(failures.Count==0,string.Join("\n",failures.Select(static failure=>failure.Object+": "+failure.Reason)));
        await exporter.ExportAsync(database,exported,request,null,null,default);
#pragma warning restore SDB010
        foreach(var difference in plan.Differences){output.WriteLine(difference.Code+" "+difference.Name+": "+difference.Difference);}
        Assert.Equal(exported.Catalog.Schemas.SelectMany(static schema=>schema.Tables).Sum(static table=>table.Triggers.Count),plan.Differences.Count(static difference=>difference.Code=="MYSQL_TRIGGER_ROLLBACK"));
        await using var connection=target.Connect();
        await connection.OpenAsync();
        await using(var command=new MySqlCommand("SELECT GROUP_CONCAT(TRIGGER_NAME,'\n',ACTION_TIMING,' ',EVENT_MANIPULATION,'\n',ACTION_STATEMENT ORDER BY TRIGGER_NAME SEPARATOR '\n') FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=DATABASE()",connection)){output.WriteLine((string)(await command.ExecuteScalarAsync())!);}
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(1,"Copy");
        var different=new List<string>();
        foreach(var sql in scenario){
            var expected="";
            try{
                // 行を読み終えたときに、書き込みが確定する。
                foreach(var result in engine.ExecuteBatch(sql,session)){
                    _=result.Rows.Count();
                    if(result.StatementError is{} error){expected=Failure(error);}
                }
            }catch(SqlQueryException error){expected=Failure(error);}
            var actual=await Run(sql);
            output.WriteLine(sql+" → "+expected+" | "+actual);
            // トリガーが出す文は、同じ文がエラーに入る。ほかのエラーは、起きることだけを比べる。
            if(expected.Length==0!=(actual.Length==0)||expected.StartsWith('=')&&actual!=expected){different.Add($"{sql}: C# {expected} MySQL {actual}");}
            if(session.IsInTransaction){different.Add(sql+": 取引が残っています。");}
            await Same(sql);
            if(different.Count>8){break;}
        }
        Assert.True(different.Count==0,string.Join("\n",different));
        Assert.Empty(await Run("INSERT INTO [dbo].[Works]([Id],[Product],[Quantity]) VALUES(1,1,1)")+await Run("INSERT INTO [dbo].[Lines]([OrderId],[No],[Quantity],[Price]) VALUES(3,5,1,1)"));
        foreach(var sql in stopped){Assert.EndsWith("MySQL ではトリガーが同じ結果にならないため、できません。",await Run(sql),StringComparison.Ordinal);}

        async Task<string> Run(string sql){
            await using var command=new MySqlCommand(Named(sql),connection);
            try{
                await command.ExecuteNonQueryAsync();
                return "";
            }catch(MySqlException error){return(error.Number==50000?"=":"")+error.Message;}
        }
        async Task Same(string sql){
            foreach(var table in exported.Catalog.Schemas.Single(static schema=>schema.Name=="dbo").Tables){
                // 並べ替えの無い INSERT … SELECT で、どの行が先の番号になるかは、どの製品でも決まっていない。
                var names=table.Columns.Where(column=>table.Name!="Trail"||column.Name!="No").Select(static column=>column.Name=="Changed"?"CASE WHEN ["+column.Name+"] IS NULL THEN 0 ELSE 1 END AS ["+column.Name+"]":"["+column.Name+"]");
                var select="SELECT "+string.Join(",",names)+" FROM [dbo].["+table.Name+"]";
                string[] left=[..engine.Execute(select,session).Rows.Select(static row=>string.Join("|",row.Select(Text))).Order(StringComparer.Ordinal)];
                var right=new List<string>();
                await using var command=new MySqlCommand(Named(select),connection);
                await using var reader=await command.ExecuteReaderAsync();
                while(await reader.ReadAsync()){right.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>Text(reader.IsDBNull(index)?null:reader.GetValue(index)))));}
                if(!left.SequenceEqual(right.Order(StringComparer.Ordinal))){different.Add($"{sql} の後の {table.Name}: C# だけ {string.Join(" / ",left.Except(right))} MySQL だけ {string.Join(" / ",right.Except(left))}");}
            }
        }
        // 固定長の文字の後ろの空白は、MySQL では読むときに落ちる。
        static string Text(object? value)=>ExternalPostgreSqlProcedures.Text(value switch{string text=>text.TrimEnd(' '),byte[]{Length:16} mark=>new Guid(mark),_=>value});
        static string Named(string sql)=>global::System.Text.RegularExpressions.Regex.Replace(sql,"'([0-9A-F]{8}(?:-[0-9A-F]{4}){3}-[0-9A-F]{12})'",static match=>"X'"+Convert.ToHexString(Guid.Parse(match.Groups[1].Value).ToByteArray())+"'").Replace("[dbo].","",StringComparison.Ordinal).Replace('[','`').Replace(']','`').Replace("N'","'",StringComparison.Ordinal);
        static string Failure(SqlQueryException error)=>(error.TriggerReportedError?.Message??error.TriggerRollbackNotice?.Message) is{} text?"="+text:error.Number+" "+error.Message;
    }
}
internal sealed class ExternalMySqlFactAttribute:FactAttribute{
    internal const string Variable="SEAMLESS_MYSQL_TEST_CONNECTION";
    public ExternalMySqlFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))){this.Skip=Variable+"が未設定のため、実MySQL連携は未検証です。";}
    }
}
