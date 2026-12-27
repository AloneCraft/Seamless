using System.Data.Common;
using Oracle.ManagedDataAccess.Client;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Oracle;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;
using Xunit.Abstractions;

namespace Management.Tests;

/// <summary>Oracle との接続、取り込み、書き出しを、管理画面と同じ口から確かめる。</summary>
public sealed partial class ExternalOracle(ITestOutputHelper output){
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

    /// <summary>画面(tools/vscode-rel/ui/connection.js)が作る形の文で、実物につながる。文の形は、画面の試験(explorer.test.js)と同じにする。</summary>
    [ExternalOracleFact]public async Task TheConnectionTextOfTheScreenOpens(){
        var user=Server.Request.ConnectionString.Split("User Id=")[1];
        foreach(var (choice,encrypted) in new[]{("",true),(";Encrypt=False",false)}){
            var request=Server.Request with{ConnectionString=$"Data Source=\"{Server.Address}\";User Id=\"{user}\"{choice}"};
            await using var connection=OracleVendor.Connection(vendor.Resolve(request,new Credentials()).ConnectionString);
            await connection.OpenAsync();
            Assert.Equal(encrypted,connection.IsNNEEncrypted);
            // 画面の「接続」と同じ口。
            await new ExternalTransferService(null,null,new Credentials(),vendors:[vendor]).ConnectAsync(request,default);
        }
    }

    /// <summary>Oracle から取り込み、Oracle へ書き出し、もう一度取り込んでも、同じ行になること。</summary>
    [ExternalOracleFact]public async Task TablesComeInAndGoOutAgain(){
        await using var server=new Server();
        // 利用者の表を、書き出しと同じ形の名前で作る。終わったら、一緒に消える。
        var origin=server.Name+"_origin";
        string Named(string sql)=>sql.Replace("@","\""+origin+"\".",StringComparison.Ordinal);
        foreach(var sql in new[]{"CREATE USER \""+origin+"\" NO AUTHENTICATION","GRANT UNLIMITED TABLESPACE TO \""+origin+"\"",
            "CREATE TABLE @items(id NUMBER(9) PRIMARY KEY,note VARCHAR2(20 CHAR),price NUMBER(9,2),made TIMESTAMP(6),bin RAW(8),flag BOOLEAN,code CHAR(6),title VARCHAR2(20 CHAR),big CLOB)","COMMENT ON COLUMN @items.title IS 'SEAMLESS: NULL IS EMPTY'",
            "INSERT INTO @items SELECT LEVEL,'品'||LEVEL,LEVEL/4,TIMESTAMP '2024-02-29 12:30:15.123456',HEXTORAW(TO_CHAR(LEVEL,'FM0XXXXXXX')),MOD(LEVEL,3)=0,'c'||LEVEL,CASE WHEN MOD(LEVEL,2)=0 THEN '題'||LEVEL END,CASE WHEN MOD(LEVEL,5)>0 THEN TO_CLOB('長')||LEVEL END FROM dual CONNECT BY LEVEL<=900",
            "CREATE TABLE @lines(id NUMBER(18) GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,item NUMBER(9) NOT NULL REFERENCES @items(id),ratio BINARY_DOUBLE,other NUMBER(4) REFERENCES @items(id))","INSERT INTO @lines(item,ratio,other) SELECT id,id/3,CASE WHEN id>1 THEN id END FROM @items",
            "CREATE TABLE @\"class\"(id NUMBER(9) PRIMARY KEY,\"namespace\" NUMBER(9) NOT NULL REFERENCES @items(id))","INSERT INTO @\"class\" VALUES(1,10)",
            "CREATE TABLE @zoned(id NUMBER(9) PRIMARY KEY,at TIMESTAMP(3) WITH TIME ZONE)","INSERT INTO @zoned VALUES(1,TIMESTAMP '2024-02-29 12:30:15.123 -13:00')",
            "CREATE TABLE @loose(id INTEGER PRIMARY KEY,n NUMBER,w NUMBER(38,2),k INTEGER)","INSERT INTO @loose VALUES(1,1234567890123456789.123456789,12345678901234567890.25,-5)","INSERT INTO @loose VALUES(2,-0.1234567890123456789,NULL,9999999999999999999999999999)","INSERT INTO @loose VALUES(3,1/3,0,0)",
            "CREATE VIEW @seen AS SELECT i.id,i.note||'-'||RTRIM(i.code) k,TO_CHAR(i.made,'YYYY-MM') m,NVL(i.title,'なし') t,COUNT(*) n,ROUND(SUM(l.item)/3,2) a FROM @items i LEFT JOIN @lines l ON l.item=i.id WHERE i.price>1 GROUP BY i.id,i.note,i.code,i.made,i.title",
            "CREATE TABLE @odd(id NUMBER(9) PRIMARY KEY,j INTERVAL DAY TO SECOND)","CREATE TABLE @days(id NUMBER(9) PRIMARY KEY,d DATE)","INSERT INTO @days VALUES(1,DATE '-4712-01-01')"}){await server.Read(Named(sql));}
        // 表の形を変えた直後に始めた読むだけの取引は、ORA-01466 で断られる。
        await Task.Delay(2000);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),"oracle-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var transfer=new ExternalTransferService(service,null,new Credentials(),vendors:[vendor]);
        Assert.Contains(origin,(await transfer.ConnectAsync(Server.Request,default)).Databases);
        // 同じ値で入れられない行があれば、何も公開しない。
        var refused=await Import(origin,"Refused");
        Assert.Equal("Failed",refused.State);
        Assert.Contains("1年より前の日付",refused.Error);
        Assert.Null(service.FindDatabaseDefinition(owner,"Refused"));
        await server.Read(Named("DROP TABLE @days"));
        // 桁を書かない列に、C# の decimal に入らない値がある。
        refused=await Import(origin,"Refused");
        Assert.Equal("Failed",refused.State);
        Assert.Contains("C# の decimal(28桁)に、入りきらない値",refused.Error);
        await server.Read(Named("DELETE FROM @loose WHERE id=3"));
        var status=await Import(origin,"Shop");
        Assert.True(status.State=="Succeeded",status.Error);
        Assert.Equal([("ITEMS",900L),("LINES",900L),("LOOSE",2L),("ZONED",1L),("class",1L)],status.Report!.Tables.Select(static table=>(table.Name,table.Rows)).OrderBy(static table=>table.Name,StringComparer.Ordinal));

        var published=service.GetDefinition(owner,status.Report.DefinitionId);
        // 文字の長さは、キーや索引に使わない列にも残る。
        var written=string.Join("\n",published.Definition.Source.Files.Select(static file=>file.Text));
        foreach(var (column,length) in new[]{("NOTE",20),("CODE",6),("TITLE",20)}){Assert.Matches($@"MaxLength\({length}\)\]\s+public partial string\?? {column}\{{",written);}
        foreach(var column in new[]{"N","W","K"}){Assert.Matches($@"public partial (decimal|\S*FixedDecimal<\S+>)\? {column}\{{",written);}
        var request=new DatabaseExportRequest("Shop",published.Definition.Id,published.Version,published.ArtifactHash,true,Server.Request,server.Name);
        var preview=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.True(preview.CanExport,string.Join("\n",preview.Notices.Select(static notice=>notice.ToString())));
        // 時差のある日時の列は、まだ Oracle の形で書けない。その表だけを外せる。
        Assert.Equal("dbo.ZONED",Assert.Single(preview.Notices,static notice=>notice.CanOmit).Object);
        Assert.Equal(["dbo.ITEMS","dbo.LINES","dbo.LOOSE","dbo.class"],preview.Tables.Order(StringComparer.Ordinal));
        var sent=await transfer.ExportAsync(service,owner,request,preview.Token,true,default);
        Assert.Equal([("dbo.ITEMS",900L),("dbo.LINES",900L),("dbo.LOOSE",2L),("dbo.class",1L)],sent.Rows.Select(static table=>(table.Key,table.Value)).OrderBy(static table=>table.Key,StringComparer.Ordinal));
        var copy=server.Name+"_dbo";
        await Same(copy);
        Assert.Equal(2291,(await Assert.ThrowsAsync<OracleException>(()=>server.Read("INSERT INTO \""+copy+"\".\"LINES\"(\"ITEM\") VALUES(0)"))).Number);
        // 書き出した表の印を読んで、空の文字列に戻す。
        await Task.Delay(2000);
        status=await Import(copy,"Again");
        Assert.True(status.State=="Succeeded",status.Error);
        Assert.Equal([("ITEMS",900L),("LINES",900L),("LOOSE",2L),("class",1L)],status.Report!.Tables.Select(static table=>(table.Name,table.Rows)).OrderBy(static table=>table.Name,StringComparer.Ordinal));
        await using(var connection=OracleVendor.Connection(vendor.Resolve(Server.Request,new Credentials()).ConnectionString)){
            await connection.OpenAsync();
            var (first,second)=(await OracleCatalogReader.ReadAsync(connection,OracleVendor.Command,origin),await OracleCatalogReader.ReadAsync(connection,OracleVendor.Command,copy));
            Assert.Equal(Columns(first),Columns(second));
        }
        // 同じ名前の利用者がいれば、下見で断る。
        var blocked=await transfer.PreviewExportAsync(service,owner,request,default);
        Assert.False(blocked.CanExport);
        Assert.Contains(blocked.Notices,notice=>notice.Object==server.Name&&!notice.CanOmit);

        // SQL ファイルへの書き出しは、サーバーが無くてもできる。
        var file=new DatabaseExportRequest("Shop",published.Definition.Id,published.Version,published.ArtifactHash,true,null,null){Provider="Oracle"};
        preview=await transfer.PreviewExportAsync(service,owner,file,default);
        await using var script=(await transfer.ExportAsync(service,owner,file,preview.Token,true,default)).Script!;
        using var reader=new StreamReader(script);
        Assert.Contains("CREATE TABLE \"Shop_dbo\".\"ITEMS\"",await reader.ReadToEndAsync(),StringComparison.Ordinal);

        // int は NUMBER(10) で書くので、取り込み直すと long になる。型の幅は比べない。
        static string[] Columns(DatabaseCatalog catalog)=>[..catalog.Schemas.SelectMany(static schema=>schema.Tables).Where(static table=>table.Name is not("ODD" or "ZONED")).OrderBy(static table=>table.Name,StringComparer.Ordinal)
            .SelectMany(static table=>table.Columns.Select(column=>table.Name+"."+column.Name+" "+(column.Type.IsNullable?"NULL ":"")+(column.IsIdentity?"番号":"")))];
        async Task Same(string user){
            foreach(var (table,columns) in new[]{("ITEMS","note;price;TO_CHAR(made,'YYYY-MM-DD HH24:MI:SS.FF7');RAWTOHEX(bin);TO_CHAR(flag);code;title;TO_CHAR(big)"),("LINES","item;TO_CHAR(ratio);other"),("LOOSE","n;w;k"),("class","\"namespace\""),("SEEN","k;m;t;n;a")}){
                foreach(var column in columns.Split(';')){
                    // 文字の種類が違っても、同じ文字なら同じ数になる形で比べる。
                    var all="SELECT COUNT(*)||' '||SUM(ORA_HASH(id||N'|'||NVL(TO_NCHAR("+column+"),N'なし'))) FROM ";
                    Assert.Equal(column+" "+await server.Read(all+"\""+origin+"\".\""+table+"\""),column+" "+await server.Read(all+"\""+user+"\".\""+table+"\""));
                }
            }
        }
        async Task<ExternalTransferStatus> Import(string user,string target){
            var input=new ExternalImportPreviewRequest(Server.Request,user,target);
            var confirmed=await transfer.PreviewAsync(owner,input,default);
            Assert.Equal(user==origin,confirmed.Issues.Any(static issue=>issue.Name=="ODD"));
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

    /// <summary>
    /// 同じ書き込みを、公開した C# の DB と実物の Oracle で順に流し、1つごとに全部の表の中身とエラーの文を比べる。
    /// 見本と書き込みは、PostgreSQL のトリガーの試験と同じ物を使う。互いに起こし合う2つの表だけは、Oracle では断る。
    /// </summary>
    [ExternalOracleFact]public Task TriggersLeaveTheSameTables()=>this.Compare(true);
    [ExternalOracleFact]public Task TriggersLeaveTheSameTablesWithExclusiveTransactions()=>this.Compare(false);
    private async Task Compare(bool versioned){
        const global::System.Reflection.BindingFlags hidden=global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic;
        var catalog=(DatabaseCatalog)typeof(ExternalPostgreSqlTriggers).GetMethod("Catalog",hidden)!.Invoke(null,null)!;
        var scenario=((string[])typeof(ExternalPostgreSqlTriggers).GetField("scenario",hidden)!.GetValue(null)!).Where(static sql=>!sql.Contains("[Left]",StringComparison.Ordinal)&&!sql.Contains("[Right]",StringComparison.Ordinal)).ToArray();
        Assert.True(scenario.Length>=39,"流す文が足りません。");
        catalog=catalog with{Schemas=[..catalog.Schemas.Select(static schema=>schema with{Tables=[..schema.Tables.Where(static table=>table.Name is not("Left" or "Right"))]})]};
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),"seamless-oracle-triggers-"+Guid.NewGuid().ToString("N"));
        var (builder,options)=ExternalPostgreSqlProcedures.Host(root,versioned);
        await using var target=new Server();
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),builder,options,[catalog]);
        // 公開した DB は、ゲートウェイの取引でしか読めない。同じ型の空の DB から書き出す。
        using var database=(DatabaseContainer)Activator.CreateInstance(((InProcessDatabaseAdapter)host.Databases.Resolve("Copy").Adapter).Database.GetType(),[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
        var exported=SeamlessCatalogReader.Read(database.GetType());
        var request=new DatabaseExportOptions(vendor.Resolve(Server.Request,new Credentials()).ConnectionString,target.Name){ExcludedViews=["dbo.uspPrintError","dbo.uspLogError"]};
        // 書き出しの部品は、DB を受け取る製品の口。
#pragma warning disable SDB010
        var failures=new List<ExportFailure>();
        var plan=vendor.Exporter.Prepare(exported,request,database,failures,default);
        Assert.True(failures.Count==0,string.Join("\n",failures.Select(static failure=>failure.Object+": "+failure.Reason)));
        await vendor.Exporter.ExportAsync(database,exported,request,null,null,default);
#pragma warning restore SDB010
        Assert.Equal(exported.Catalog.Schemas.SelectMany(static schema=>schema.Tables).Sum(static table=>table.Triggers.Count),plan.Differences.Count(static difference=>difference.Code=="ORACLE_TRIGGER_ROLLBACK"));
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(1,"Copy");
        var different=new List<string>();
        await using var connection=OracleVendor.Connection(request.ConnectionString);
        await connection.OpenAsync();
        foreach(var sql in scenario){
            var (expected,actual)=("","");
            try{
                // 行を読み終えたときに、書き込みが確定する。
                foreach(var result in engine.ExecuteBatch(sql,session)){
                    _=result.Rows.Count();
                    if(result.StatementError is{} error){expected=Failure(error);}
                }
            }catch(SqlQueryException error){expected=Failure(error);}
            await using(var command=new OracleCommand(Named(global::System.Text.RegularExpressions.Regex.Replace(sql,"'([0-9]{4}-[0-9]{2}-[0-9]{2})T([0-9:]{8})'","TIMESTAMP '$1 $2'")),connection)){
                try{await command.ExecuteNonQueryAsync();}catch(OracleException error){actual=error.Message;}
            }
            output.WriteLine(sql+" → "+expected+" | "+actual.Split('\n')[0]);
            // トリガーが出す文は、同じ文がエラーに入る。ほかのエラーは、起きることだけを比べる。
            if(expected.Length==0!=(actual.Length==0)||expected.StartsWith('=')&&!actual.Contains(expected[1..],StringComparison.Ordinal)){different.Add($"{sql}: C# {expected} Oracle {actual}");}
            if(session.IsInTransaction){different.Add(sql+": 取引が残っています。");}
            foreach(var table in exported.Catalog.Schemas.Single(static schema=>schema.Name=="dbo").Tables){
                // 並べ替えの無い INSERT … SELECT で、どの行が先の番号になるかは、どの製品でも決まっていない。
                var names=table.Columns.Where(column=>table.Name!="History"||column.Name!="No").Select(static column=>column.Name is "At" or "Changed"?"CASE WHEN ["+column.Name+"] IS NULL THEN 0 ELSE 1 END AS ["+column.Name+"]":"["+column.Name+"]");
                var select="SELECT "+string.Join(",",names)+" FROM [dbo].["+table.Name+"]";
                string[] left=[..engine.Execute(select,session).Rows.Select(static row=>string.Join("|",row.Select(ExternalPostgreSqlProcedures.Text))).Order(StringComparer.Ordinal)];
                var right=new List<string>();
                await using var reading=new OracleCommand(Named(select),connection);
                await using var reader=await reading.ExecuteReaderAsync();
                while(await reader.ReadAsync()){right.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>ExternalPostgreSqlProcedures.Text(reader.IsDBNull(index)?null:reader.GetValue(index)))));}
                if(!left.SequenceEqual(right.Order(StringComparer.Ordinal))){different.Add($"{sql} の後の {table.Name}: C# だけ {string.Join(" / ",left.Except(right))} Oracle だけ {string.Join(" / ",right.Except(left))}");}
            }
            if(different.Count>8){break;}
        }
        Assert.True(different.Count==0,string.Join("\n",different));

        string Named(string sql)=>sql.Replace("[dbo]","\""+target.Name+"_dbo\"",StringComparison.Ordinal).Replace('[','"').Replace(']','"');
        static string Failure(SqlQueryException error)=>(error.TriggerReportedError?.Message??error.TriggerRollbackNotice?.Message) is{} text?"="+text:error.Number+" "+error.Message;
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
}

internal sealed class ExternalOracleFactAttribute:FactAttribute{
    internal const string Variable="SEAMLESS_ORACLE_TEST_CONNECTION";
    public ExternalOracleFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))){this.Skip=Variable+"が未設定のため、実Oracle連携は未検証です。";}
    }
}
