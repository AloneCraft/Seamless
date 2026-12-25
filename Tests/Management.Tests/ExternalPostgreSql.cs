using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Npgsql;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.PostgreSql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Transactions;
using Xunit.Abstractions;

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

    /// <summary>ビューと関数は C# になって公開される。手続きは断り、DB の公開は止めない。</summary>
    [ExternalPostgreSqlFact]public async Task ViewsAndFunctionsArePublished(){
        await using var server=await Server.CreateAsync();
        await server.Run("""
            CREATE TABLE items(id integer PRIMARY KEY,name text,price numeric(9,2));
            INSERT INTO items SELECT i,'品'||i,i/4.0 FROM generate_series(1,20) i;
            CREATE VIEW dear AS SELECT id,name||'!' AS name,price*2 AS twice FROM items WHERE price>4;
            CREATE FUNCTION doubled(n integer) RETURNS integer LANGUAGE sql AS 'SELECT n*2';
            CREATE FUNCTION steps(n integer) RETURNS integer LANGUAGE plpgsql AS $$ DECLARE total integer := 0; BEGIN FOR i IN 1..n LOOP total := total + i; END LOOP; RETURN total; END $$;
            CREATE FUNCTION cheap(top numeric) RETURNS TABLE(id integer,label text) LANGUAGE plpgsql AS $$ BEGIN RETURN QUERY SELECT i.id, i.name || '?' FROM items i WHERE i.price < top; END $$;
            CREATE VIEW stepped AS SELECT id,steps(id) AS total FROM items WHERE id<4;
            CREATE PROCEDURE touch(a integer) LANGUAGE plpgsql AS $$ BEGIN UPDATE items SET price = 0 WHERE id = a; END $$;
            """);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),"postgresql-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var transfer=new ExternalTransferService(service,null,new Credentials(),vendors:[vendor]);
        var input=new ExternalImportPreviewRequest(Server.Request,server.Name,"Routines");
        var confirmed=await transfer.PreviewAsync(owner,input,default);
        Assert.Equal(["touch"],confirmed.Issues.Select(static issue=>issue.Name));
        var status=transfer.Start(owner,new(input,confirmed.Token,null,false,Guid.NewGuid()));
        var limit=DateTime.UtcNow.AddMinutes(5);
        while(status.State=="Running"){
            Assert.True(DateTime.UtcNow<limit,"取り込みが終わりません: "+status.Phase);
            await Task.Delay(100);
            status=transfer.Status(status.OperationId);
        }
        Assert.True(status.State=="Succeeded",status.Error);
        // 公開した DB で動かした答えを、元の DB の答えと比べる。
        foreach(var (id,sql,arguments) in new (string,string,object?[])[]{("public.dear","SELECT id,name,twice FROM dear",[]),("public.stepped","SELECT id,total FROM stepped",[]),("public.cheap","SELECT id,label FROM cheap(2)",[2]),("public.doubled","SELECT doubled(21)",[21]),("public.steps","SELECT steps(100)",[100]),("public.steps","SELECT steps(0)",[0])}){
            var result=await service.ExecuteObjectAsync(owner,new("Routines",id,[..arguments.Select(static value=>System.Text.Json.JsonSerializer.SerializeToElement(value))]));
            string[] actual=result.IsSequence?[..result.Rows.Select(static row=>string.Join("|",row.EnumerateObject().Select(static column=>column.Value.ToString())))]:[result.Value!.Value.ToString()];
            var expected=await server.Read("SELECT string_agg(v::text,E'\\n') FROM ("+sql+") v");
            Assert.Equal(expected!.Split('\n').Select(static row=>row.Trim('(',')').Replace(',','|')).Order(StringComparer.Ordinal),actual.Order(StringComparer.Ordinal));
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
    internal sealed class Server:IAsyncDisposable{
        private static readonly NpgsqlConnectionStringBuilder settings=new(Environment.GetEnvironmentVariable(ExternalPostgreSqlFactAttribute.Variable)??""){Pooling=false};
        internal string Name{get;}="seamless_manager_"+Guid.NewGuid().ToString("N");
        /// <summary>管理画面に入れる形。パスワードは分けて渡す。</summary>
        internal static ExternalConnectionRequest Request{get;}=new("PostgreSql",new NpgsqlConnectionStringBuilder(settings.ConnectionString){Password=null,SslMode=settings.SslMode}.ConnectionString+";SSL Mode="+settings.SslMode,settings.Password??"unused");
        internal static async Task<Server> CreateAsync(){
            var result=new Server();
            await Execute(null,$"CREATE DATABASE {result.Name} TEMPLATE template0 ENCODING 'UTF8' LOCALE 'C'");
            return result;
        }
        internal NpgsqlConnection Connect()=>new(new NpgsqlConnectionStringBuilder(settings.ConnectionString){Database=this.Name}.ConnectionString);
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
/// <summary>PostgreSQL の手続きを取り込み、実物と同じ順に同じ引数で動かして、出力の引数・通知・エラー・表の中身を比べる。</summary>
public sealed class ExternalPostgreSqlProcedures{
    private const string tables="""
        CREATE SCHEMA app;
        CREATE TABLE app.items(id integer PRIMARY KEY,name varchar(10),price numeric(8,2),day date,active boolean NOT NULL DEFAULT true);
        INSERT INTO app.items VALUES(1,'a',1.50,'2024-02-29',true),(2,'b',NULL,NULL,false),(3,NULL,10.25,'2020-01-01',true),(4,'a',1.50,'2024-02-29',true),(5,'e',99.99,'2023-12-31',false);
        CREATE TABLE app.log(no integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,note text,amount bigint,code varchar(3));
        CREATE TABLE app.pairs(a integer NOT NULL,b integer NOT NULL,t text,PRIMARY KEY(a,b));
        CREATE TABLE app.empty(id integer PRIMARY KEY,v text);
        """;
    private static string Body(string head,string body)=>head+" LANGUAGE plpgsql AS $body$\n"+body+"\n$body$";
    private static readonly string[] procedures=[
        Body("CREATE PROCEDURE app.add_log(p_note text,p_amount bigint)","BEGIN INSERT INTO app.log(note, amount) VALUES (p_note, p_amount); END"),
        Body("CREATE PROCEDURE app.add_code(p_code text,INOUT p_no integer)","BEGIN INSERT INTO app.log(note, amount, code) VALUES ('code', p_no, p_code) RETURNING no INTO p_no; RAISE NOTICE 'added % as %', p_code, p_no; END"),
        Body("CREATE PROCEDURE app.raise_prices(rate numeric,OUT changed integer,OUT most numeric)","""
            BEGIN
              UPDATE app.items SET price = price * rate, name = left(coalesce(name, '') || '+', 10) WHERE price IS NOT NULL AND active;
              GET DIAGNOSTICS changed = ROW_COUNT;
              SELECT max(price) INTO most FROM app.items;
            END
            """),
        Body("CREATE PROCEDURE app.remove(lowest integer,INOUT note text)","BEGIN DELETE FROM app.items i WHERE i.id >= lowest AND NOT EXISTS (SELECT 1 FROM app.pairs p WHERE p.a = i.id); IF FOUND THEN note := note || ' gone'; ELSE note := NULL; END IF; END"),
        Body("CREATE PROCEDURE app.fails_late(a integer)","BEGIN INSERT INTO app.empty VALUES (a, 'x'); UPDATE app.empty SET v = 'y'; IF a > 5 THEN RAISE EXCEPTION 'late %', a; END IF; INSERT INTO app.empty VALUES (100 / a, 'z'); END"),
        Body("CREATE PROCEDURE app.keeps_going(a integer)","""
            BEGIN
              INSERT INTO app.log(note) VALUES ('first');
              BEGIN
                INSERT INTO app.log(note, amount) VALUES ('second', a);
                INSERT INTO app.pairs VALUES (a, a, 'p');
                INSERT INTO app.pairs VALUES (a, 1, 'q');
              EXCEPTION
                WHEN unique_violation THEN INSERT INTO app.log(note) VALUES ('dup ' || a);
                WHEN not_null_violation THEN INSERT INTO app.log(note) VALUES ('null');
              END;
              INSERT INTO app.log(note) VALUES ('last');
            END
            """),
        Body("CREATE PROCEDURE app.inner_block(a integer)","""
            BEGIN
              INSERT INTO app.log(note) VALUES ('outer');
              BEGIN
                INSERT INTO app.log(note) VALUES ('middle');
                BEGIN
                  INSERT INTO app.log(note, code) VALUES ('inner', repeat('x', a));
                  IF a = 2 THEN RAISE EXCEPTION 'two'; END IF;
                  INSERT INTO app.log(note) VALUES ('after inner');
                EXCEPTION WHEN string_data_right_truncation THEN
                  INSERT INTO app.log(note) VALUES ('long');
                  RAISE EXCEPTION 'again';
                END;
                INSERT INTO app.log(note) VALUES ('after middle');
              EXCEPTION WHEN raise_exception THEN INSERT INTO app.log(note) VALUES ('caught');
              END;
              IF a = 0 THEN PERFORM 1 / a; END IF;
            END
            """),
        Body("CREATE PROCEDURE app.returns_early(a integer)","BEGIN BEGIN INSERT INTO app.log(note) VALUES ('early'); IF a = 1 THEN RETURN; END IF; INSERT INTO app.log(note) VALUES ('not early'); EXCEPTION WHEN OTHERS THEN RAISE; END; INSERT INTO app.log(note, amount) VALUES ('end', 1 / a); END"),
        Body("CREATE PROCEDURE app.calls_twice(a integer,OUT last_no integer)","DECLARE n integer := a; BEGIN CALL app.add_code('c' || a, n); CALL app.add_log('called', n + 1); last_no := n; IF a = 7 THEN CALL app.fails_late(9); END IF; END"),
        Body("CREATE PROCEDURE app.copies()","BEGIN INSERT INTO app.log(note, amount) SELECT name, count(*) FROM app.items GROUP BY name ORDER BY count(*) DESC, min(id); INSERT INTO app.log(note) SELECT note FROM app.log WHERE no < 3 ORDER BY no DESC; END"),
        Body("CREATE PROCEDURE app.per_row()","DECLARE r record; BEGIN FOR r IN SELECT id, price FROM app.items ORDER BY id DESC LOOP IF r.price IS NULL THEN DELETE FROM app.items WHERE id = r.id; ELSE UPDATE app.items SET price = r.price + r.id WHERE id = r.id; INSERT INTO app.log(note, amount) VALUES ('row', r.id); END IF; END LOOP; END"),
        Body("CREATE PROCEDURE app.commits(a integer)","BEGIN FOR i IN 1..4 LOOP INSERT INTO app.log(note, amount) VALUES ('commit', i); IF i % 2 = 0 THEN COMMIT; ELSIF i = 3 THEN ROLLBACK; END IF; END LOOP; INSERT INTO app.log(note, amount) VALUES ('tail', 10 / a); END"),
        Body("CREATE PROCEDURE app.many_values()","BEGIN INSERT INTO app.pairs(a, b, t) VALUES (50, 1, 'x'), (50, 2, DEFAULT), (51, 1.6, NULL); END".Replace("DEFAULT","'d'",StringComparison.Ordinal)),
        Body("CREATE PROCEDURE app.defaults(a integer)","BEGIN INSERT INTO app.items(id, name, active) VALUES (a, 'def', DEFAULT); INSERT INTO app.items VALUES (a + 1, 'pos', 3.14159); END"),
        Body("CREATE PROCEDURE app.too_long(a text)","BEGIN INSERT INTO app.items(id, name) VALUES (900, a); END"),
        Body("CREATE PROCEDURE app.notices(a boolean,b numeric,d date)","BEGIN RAISE INFO 'a=%', a; RAISE WARNING '% and %', round(b, 2), d IS NULL; RAISE NOTICE 'plain'; END"),
        "CREATE PROCEDURE app.plain_sql(a integer,b text) LANGUAGE sql AS $$ INSERT INTO app.log(note, amount) VALUES (b, a); UPDATE app.log SET amount = amount + 1 WHERE note = b; DELETE FROM app.log WHERE amount > 1000; $$",
        "CREATE PROCEDURE app.atomic_sql(a integer) LANGUAGE sql BEGIN ATOMIC INSERT INTO app.empty(id, v) VALUES (a, 'atomic'); INSERT INTO app.empty(id, v) VALUES (a + 1, 'more'); END",
        "CREATE PROCEDURE app.by_path() LANGUAGE plpgsql SET search_path=app AS $$ BEGIN UPDATE pairs SET t = 'path' WHERE a = 50; CALL add_log('path', 0); END $$",
        Body("CREATE PROCEDURE app.clocked()","DECLARE t timestamptz := now(); BEGIN IF t <> now() OR t <> CURRENT_TIMESTAMP OR now()::date <> CURRENT_DATE THEN RAISE EXCEPTION 'moved'; END IF; INSERT INTO app.log(note) VALUES ('clock'); END"),
        Body("CREATE PROCEDURE app.only_reads(INOUT n bigint)","BEGIN SELECT count(*) + n INTO n FROM app.log; END")];
    // 呼ぶ順に、表の中身が変わっていく。
    private static readonly string[] scenario=["add_log('one',1)","add_log(NULL,NULL)","add_code('A',5)","add_code('A',6)","add_code('ABCD',6)","add_code('AB   ',6)","raise_prices(1.155,NULL,NULL)","raise_prices(1000000,NULL,NULL)","keeps_going(1)","keeps_going(2)","keeps_going(2)","keeps_going(NULL)",
        "remove(4,'n')","remove(4,'n')","fails_late(3)","fails_late(3)","fails_late(6)","fails_late(0)","inner_block(1)","inner_block(2)","inner_block(9)","inner_block(0)","returns_early(1)","returns_early(2)","returns_early(0)",
        "calls_twice(1,NULL)","calls_twice(7,NULL)","calls_twice(1,NULL)","copies()","per_row()","commits(1)","commits(0)","many_values()","many_values()","defaults(30)","defaults(30)","too_long('0123456789   ')","too_long('01234567890')",
        "notices(true,1.50,'2024-01-02')","notices(NULL,NULL,NULL)","plain_sql(5,'sql')","plain_sql(1000,'sql')","atomic_sql(70)","atomic_sql(69)","by_path()","clocked()","only_reads(5)","only_reads(NULL)"];

    [ExternalPostgreSqlFact]public Task ProceduresLeaveTheSameTables()=>Compare(true);
    [ExternalPostgreSqlFact]public Task ProceduresLeaveTheSameTablesWithExclusiveTransactions()=>Compare(false);
    private static async Task Compare(bool versioned){
        await using var origin=await ExternalPostgreSql.Server.CreateAsync();
        // Npgsql は、BEGIN ATOMIC の中の ; で文を切ってしまう。文字にして渡す。
        await origin.Run(tables+string.Concat(procedures.Select(static procedure=>"DO $do$ BEGIN EXECUTE $create$"+procedure+"$create$; END $do$;\n")));
        var catalog=ExternalTransferService.GatewayCatalog(await PostgreSqlCatalogReader.ReadAsync(async (sql,_)=>(await origin.Read(sql))!),"Copy");
        Assert.DoesNotContain(catalog.ImportIssues!,static issue=>issue.Kind==CompatibilityObjectKind.StoredProcedure);
        var root=Directory.CreateTempSubdirectory("seamless-pg-procedures-").FullName;
        var (builder,options)=Host(root,versioned);
        var references=GeneratedAssemblyBuilder.RuntimeReferences();
        try{
            // 手続きを断った形で、DB の全体が公開できることも、ここで確かめている。
            using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),builder,options,[catalog],
                initialDataSource:(_,tables)=>new PostgreSqlImportSource(origin.Connect(),tables.Tables,false,default));
            var registration=host.Databases.Resolve("Copy");
            // 公開した DB の名前空間には、名前から作った印が付く。同じ名前で訳す。
            var published=((InProcessDatabaseAdapter)registration.Adapter).Database.GetType();
            var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog with{Name=published.Namespace!},new ViewImportOptions(new PostgreSqlViewTranslator{TranslatesProcedures=true}));
            AssertNone(string.Join("\n",generated.Routines.Where(static routine=>routine.IsStub).Select(static routine=>routine.SourceName+": "+routine.CompilationDiagnostic)));
            AssertNone(string.Join("\n",generated.Compatibility.Where(static issue=>issue.Kind==CompatibilityObjectKind.StoredProcedure&&issue.Code!="POSTGRESQL_PROCEDURE_CLOCK").Select(static issue=>issue.Name+": "+issue.Difference)));
            Bind(published.Assembly,generated,references,(DatabaseRoutineDefinition[])registration.Routines);
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(1,"Copy");
            await using var connection=origin.Connect();
            await connection.OpenAsync();
            var notices=new List<string>();
            connection.Notice+=(_,notice)=>notices.Add(notice.Notice.MessageText);
            var different=new List<string>();
            var detail="";
            await Tables("始め");
            foreach(var call in scenario){
                notices.Clear();
                var name=call[..call.IndexOf('(')];
                var routine=catalog.Schemas.Single(static schema=>schema.Name=="app").Routines.Single(routine=>routine.Name==name);
                var values=call[(name.Length+1)..^1] is{Length:>0} written?written.Split(','):[];
                var expected=new List<string>();
                try{
                    await using var command=connection.CreateCommand();
                    command.CommandText="CALL app."+name+"("+string.Join(",",values.Select((value,index)=>value+"::"+Origin(routine.Parameters[index].Type)))+")";
                    await using var reader=await command.ExecuteReaderAsync();
                    while(await reader.ReadAsync()){expected.AddRange(Enumerable.Range(0,reader.FieldCount).Select(index=>Text(reader.IsDBNull(index)?null:reader.GetValue(index))));}
                }catch(PostgresException error){expected.Add(error.SqlState=="P0001"?"エラー "+error.MessageText:"エラー");}
                expected.AddRange(notices.Select(static notice=>"通知 "+notice));
                var outputs=new List<string>();
                var messages=new List<string>();
                string? failure=null;
                detail="";
                try{
                    // 引数の値も、実物の PostgreSQL に作らせる。
                    var given=new object?[values.Length];
                    if(values.Length>0){
                        await using var command=connection.CreateCommand();
                        command.CommandText="SELECT "+string.Join(",",values.Select((value,index)=>value+"::"+Origin(routine.Parameters[index].Type)));
                        await using var reader=await command.ExecuteReaderAsync();
                        Assert.True(await reader.ReadAsync());
                        for(var index=0;index<given.Length;index++){given[index]=reader.IsDBNull(index)?null:reader.GetValue(index) is DateTime day?DateOnly.FromDateTime(day):reader.GetValue(index);}
                    }
                    foreach(var result in Call(engine,registration.Routines.Single(item=>item.Name==name),session,given,outputs)){
                        if(result.StatementError is{} error){failure??=Failure(error);}
                        else if(result.Information is{} text){messages.Add("通知 "+text);}
                    }
                }catch(SqlQueryException error){
                    failure=Failure(error);
                    messages.AddRange((error.PrecedingResults?.Cast<QueryResult>()??[]).Select(static result=>result.Information).OfType<string>().Select(static text=>"通知 "+text));
                }
                string[] actual=[..failure is null?outputs:[failure],..messages];
                if(!expected.SequenceEqual(actual)){different.Add($"{call}: 元 {string.Join(" / ",expected)} 変換 {string.Join(" / ",actual)} {detail}");}
                if(session.IsInTransaction){different.Add($"{call}: 取引が残っています。");}
                await Tables(call);
                if(different.Count>12){break;}
            }
            AssertNone(string.Join("\n",different));

            string Failure(SqlQueryException error){
                detail=error.Number+" "+error.Message;
                return error.Number==50000?"エラー "+error.Message:"エラー";
            }
            async Task Tables(string after){
                foreach(var (table,columns) in new[]{("items","id,name,price,day,active"),("log","no,note,amount,code"),("pairs","a,b,t"),("empty","id,v")}){
                    var expected=new List<string>();
                    await using(var command=connection.CreateCommand()){
                        command.CommandText=$"SELECT {columns} FROM app.{table}";
                        await using var reader=await command.ExecuteReaderAsync();
                        while(await reader.ReadAsync()){expected.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>Text(reader.IsDBNull(index)?null:reader.GetValue(index)))));}
                    }
                    string[] actual=[..engine.Execute($"SELECT {columns} FROM app.{table}",session).Rows.Select(static row=>string.Join("|",row.Select(static value=>Text(value))))];
                    var (missing,extra)=(expected.Except(actual).ToArray(),actual.Except(expected).ToArray());
                    if(missing.Length+extra.Length>0||expected.Count!=actual.Length){different.Add($"{after} の後の {table}: 元だけ {string.Join(" / ",missing)} 変換だけ {string.Join(" / ",extra)}");}
                }
            }
        }finally{Directory.Delete(root,true);}
    }
    /// <summary>本物の公開に使う、組み立ての部品と DB の設定。</summary>
    internal static (GeneratedAssemblyBuilder Builder,DatabaseContainerOptions Options) Host(string root,bool versioned){
        var dotnet=Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(),"..","..","..",OperatingSystem.IsWindows()?"dotnet.exe":"dotnet"));
        var generator=Environment.GetEnvironmentVariable("SEAMLESS_TEST_GENERATOR_ASSEMBLY")??Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","Generator",new DirectoryInfo(AppContext.BaseDirectory).Name,"Seamless.Database.Generator.dll"));
        var builder=new GeneratedAssemblyBuilder(new(Path.Combine(root,"generated"),Path.Combine(root,"cache"),dotnet,generator,GeneratedAssemblyBuilder.RuntimeReferences()));
        var options=new DatabaseContainerOptions{TransactionConcurrency=TransactionConcurrencyMode.Optimistic,
            TransactionHistory=new(){MaxRetainedMemoryBytes=1<<20,MaxRetainedStorageBytes=8<<20,MaxMetadataBytes=2<<20,MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=1<<20,MaintenanceWaitTimeout=TimeSpan.FromMinutes(1)},
            IndexSize=16,PageSize=4096,SegmentSize=65536,MemorySize=65536,ManagedMemoryLimitBytes=256L<<20,TemporaryStorageLimitBytes=256L<<20,TransactionMemoryLimit=1024};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=TransactionConcurrencyMode.Exclusive};}
        return(builder,options);
    }
    private static string Origin(DatabaseType type)=>type.SqlTypeName switch{"decimal"=>"numeric","bit"=>"boolean","nvarchar" or "varchar"=>"text",var other=>other??throw new InvalidDataException("列の型が決まっていません。")};
    // 手続きの中から手続きを呼ぶときと同じ入口。SQL の EXEC は、この入口の前で利用者の権限を確かめるだけが違う。
    private static IReadOnlyList<QueryResult> Call(SqlExecutionEngine engine,DatabaseRoutineDefinition routine,SessionContext session,object?[] values,List<string> outputs){
        Func<IReadOnlyList<SqlParameter>,IReadOnlySet<string>?,IReadOnlyDictionary<string,object?>> bind=(parameters,_)=>parameters.Select((parameter,index)=>(parameter.Name,Value:values[index])).ToDictionary(static item=>item.Name,static item=>item.Value);
        Action<IReadOnlyList<SqlParameter>,IReadOnlyDictionary<string,object?>> publish=(parameters,result)=>outputs.AddRange(parameters.Where(parameter=>result.ContainsKey(parameter.Name)).Select(parameter=>Text(result[parameter.Name])));
        return session.Run(()=>{
            using var context=DatabaseRegistry.EnterSqlSession(session);
            return (IReadOnlyList<QueryResult>)typeof(SqlExecutionEngine).GetMethod("ExecuteAuthorProcedure",BindingFlags.NonPublic|BindingFlags.Instance)!
                .Invoke(engine,BindingFlags.DoNotWrapExceptions,null,[new SqlObjectName("Copy",routine.Schema,routine.Name),routine.Author,routine,session,null,bind,publish,null],null)!;
        });
    }
    // 公開の部分は、まだ SQL Server の手続きしか読めない。公開した DB に合わせて手続きだけを組み立て、目録の引数から同じ物を作って差し替える。
    private static void Bind(Assembly published,GeneratedDatabase generated,string[] references,DatabaseRoutineDefinition[] routines){
        var root=CSharpSyntaxTree.ParseText(Assert.Single(generated.Files).Content).GetCompilationUnitRoot();
        var outer=(NamespaceDeclarationSyntax)Assert.Single(root.Members);
        var source=root.WithMembers([outer.WithMembers([outer.Members.OfType<NamespaceDeclarationSyntax>().Single(static space=>space.Name.ToString()=="Procedures")])]);
        var platform=((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(static path=>Path.GetFileName(path).StartsWith("System.",StringComparison.Ordinal));
        var usings=CSharpSyntaxTree.ParseText("global using System;global using System.Collections.Generic;global using System.Linq;");
        var compilation=CSharpCompilation.Create("ImportedProcedures",[usings,CSharpSyntaxTree.Create(source)],
            platform.Concat(references).Append(published.Location).Distinct().Select(static path=>MetadataReference.CreateFromFile(path)),
            new(OutputKind.DynamicallyLinkedLibrary,nullableContextOptions:NullableContextOptions.Enable));
        // 公開の時と同じ検査。DB を読む手段を外の部品へ渡さない。
        var policy=compilation.WithAnalyzers([new Seamless.Database.Generator.DatabaseAccessPolicyAnalyzer()]).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
        AssertNone(string.Join("\n",policy.Select(static item=>item.Id+" "+item.Location.SourceTree!.GetText().Lines[item.Location.GetLineSpan().StartLinePosition.Line].ToString().Trim()+"\n    "+item.Location.SourceTree!.GetText().ToString(item.Location.SourceSpan)).Distinct()));
        using var image=new MemoryStream();
        var emitted=compilation.Emit(image);
        Assert.True(emitted.Success,string.Join("\n",emitted.Diagnostics.Where(static item=>item.Severity==DiagnosticSeverity.Error)));
        image.Position=0;
        var assembly=AssemblyLoadContext.GetLoadContext(published)!.LoadFromStream(image);
        for(var index=0;index<routines.Length;index++){
            var routine=routines[index].Catalog!;
            var binding=generated.Routines.Single(item=>item.SourceName==routine.Name);
            var method=assembly.GetType(binding.DeclaringTypeName,true)!.GetMethod(binding.MethodName,BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly)!;
            var arguments=method.GetParameters();
            SqlParameter[] parameters=[..routine.Parameters.OrderBy(static parameter=>parameter.Ordinal).Select(static parameter=>new SqlParameter(parameter.Name,ComparisonHost.ToSqlType(parameter.Type with{RuntimeType=null}),true))];
            routines[index]=routines[index] with{Author=new(method,arguments[0].ParameterType,arguments[2..],1,binding.CSharpSource,parameters)};
        }
    }
    internal static string Text(object? value)=>value switch{
        null=>"NULL",
        bool flag=>flag?"true":"false",
        // 小数の末尾の 0 は、値の違いではない。
        decimal number=>number.ToString("0.############################",CultureInfo.InvariantCulture),
        DateOnly date=>date.ToString("O",CultureInfo.InvariantCulture),
        DateTime{TimeOfDay.Ticks:0} day=>day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
        string text=>"'"+text+"'",
        IFormattable other=>other.ToString(null,CultureInfo.InvariantCulture),
        _=>value.ToString()!
    };
    private static void AssertNone(string differences)=>Assert.True(differences.Length==0,differences);
}
/// <summary>SQL Server から来たトリガーを PostgreSQL へ書き出し、同じ書き込みを両方で動かして、表の中身を比べる。</summary>
public sealed class ExternalPostgreSqlTriggers(ITestOutputHelper output){
    private const string order="SQL_Latin1_General_CP1_CI_AS";
    private const string start="BEGIN DECLARE @Count int; SET @Count=@@ROWCOUNT; IF @Count=0 RETURN; SET NOCOUNT ON; ";
    private const string guarded=start+"BEGIN TRY ";
    private const string handler=" END TRY BEGIN CATCH EXECUTE [dbo].[uspPrintError]; IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END EXECUTE [dbo].[uspLogError]; END CATCH; END";
    private static readonly DatabaseType integer=new(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
    private static DatabaseType Kind(string type,bool nullable=true,short length=0,byte precision=0,byte scale=0)=>SqlServerTypeMapper.Map(type,nullable,length,precision,scale);
    private static readonly DatabaseType money=Kind("money",false,8,19,4),tiny=Kind("tinyint",false,1,3),small=Kind("smallint",false,2,5),time=Kind("datetime",true,8,23,3);
    private static DatabaseType Text(string type,int length,bool nullable=true)=>new(DatabaseTypeKind.String,nullable,length,SqlTypeName:type,Collation:order);
    private static PrimaryKeyCatalog Key(string table,params string[] columns)=>new("PK_"+table,[..columns.Select(static column=>new KeyColumnCatalog(column,false))]);
    private static TableCatalog With(TableCatalog table,params (string Name,string Text)[] triggers)=>table with{Triggers=[..triggers.Select(trigger=>{
        var instead=trigger.Text.StartsWith("INSTEAD",StringComparison.Ordinal);
        var sql="CREATE TRIGGER [dbo].["+trigger.Name+"] ON [dbo].["+table.Name+"] "+trigger.Text;
        return new TriggerCatalog(trigger.Name,sql,instead,false){Program=Seamless.Database.SqlServer.SqlServerTriggerProgram.Parse("dbo",table.Name,trigger.Name,instead,sql)??throw new InvalidDataException(trigger.Name)};
    })]};
    private static DatabaseCatalog Catalog(){
        var history=new TableCatalog("History",[new(0,"No",integer,true),new(1,"Product",integer,false),new(2,"OrderId",integer,false),new(3,"LineNumber",integer,false,"((0))"),new(4,"Kind",Text("nchar",1,false),false),new(5,"At",time,false),
            new(6,"Quantity",integer,false),new(7,"Cost",Kind("money",true,8,19,4),false)],Key("History","No"));
        var orders=With(new("Orders",[new(0,"Id",integer,false),new(1,"Status",tiny,false,"((1))"),new(2,"SubTotal",money,false,"((0.00))"),new(3,"Revision",tiny,false,"((0))")],Key("Orders","Id")),
            ("uOrders","AFTER UPDATE AS "+guarded+"IF NOT UPDATE([Status]) BEGIN UPDATE [dbo].[Orders] SET [dbo].[Orders].[Revision]=[dbo].[Orders].[Revision]+1 WHERE [dbo].[Orders].[Id] IN (SELECT inserted.[Id] FROM inserted); END;"+handler));
        const string insertHistory="INSERT INTO [dbo].[History]([Product],[OrderId],[LineNumber],[Kind],[At],[Quantity],[Cost]) SELECT ";
        const string subtotal="UPDATE [dbo].[Orders] SET [dbo].[Orders].[SubTotal]=(SELECT SUM([dbo].[Lines].[Total]) FROM [dbo].[Lines] WHERE [dbo].[Orders].[Id]=[dbo].[Lines].[OrderId]) WHERE [dbo].[Orders].[Id] IN (SELECT inserted.[OrderId] FROM inserted);";
        var lines=With(new("Lines",[new(0,"OrderId",integer,false),new(1,"No",integer,true),new(2,"Product",integer,false),new(3,"Quantity",small,false),new(4,"Price",money,false),new(5,"Total",money,false,ComputedDefinition:"(isnull([Quantity]*[Price],(0.00)))"),
                new(6,"Changed",time,false)],Key("Lines","OrderId","No"),foreignKeys:[new("FK_Lines_Orders","dbo","Orders",[("OrderId","Id")],"NO_ACTION","NO_ACTION")]),
            ("iLines","AFTER INSERT AS "+guarded+insertHistory+"inserted.[Product],inserted.[OrderId],inserted.[No],'P',GETDATE(),inserted.[Quantity],inserted.[Price] FROM inserted INNER JOIN [dbo].[Orders] ON inserted.[OrderId]=[dbo].[Orders].[Id]; "+subtotal+handler),
            ("uLines","AFTER UPDATE AS "+guarded+"IF UPDATE([Product]) OR UPDATE([Quantity]) OR UPDATE([Price]) BEGIN "+insertHistory+"inserted.[Product],inserted.[OrderId],inserted.[No],'P',GETDATE(),inserted.[Quantity],inserted.[Price] FROM inserted INNER JOIN [dbo].[Lines] ON inserted.[OrderId]=[dbo].[Lines].[OrderId]; "
                +subtotal+" UPDATE [dbo].[Lines] SET [dbo].[Lines].[Changed]=GETDATE() FROM inserted WHERE inserted.[OrderId]=[dbo].[Lines].[OrderId] AND inserted.[No]=[dbo].[Lines].[No]; END;"+handler));
        var works=With(new("Works",[new(0,"Id",integer,false),new(1,"Product",integer,false),new(2,"Quantity",integer,false),new(3,"Note",Text("nvarchar",20),false)],Key("Works","Id")),
            // 1つのトリガーが、3つの操作で動く。
            ("aWorks","AFTER INSERT, UPDATE, DELETE AS "+start+"IF UPDATE([Quantity]) BEGIN INSERT INTO [dbo].[History]([Product],[OrderId],[Kind],[Quantity]) SELECT inserted.[Product],inserted.[Id],N'W',inserted.[Quantity] FROM inserted; END; "
                +"INSERT INTO [dbo].[History]([Product],[OrderId],[Kind],[Quantity]) SELECT deleted.[Product],deleted.[Id],N'D',deleted.[Quantity] FROM deleted WHERE deleted.[Note]=N'old' OR deleted.[Quantity]>5; END"),
            ("bWorks","AFTER UPDATE AS BEGIN INSERT INTO [dbo].[History]([Product],[OrderId],[Kind],[Quantity],[Cost]) SELECT i.[Product],d.[Id],N'B',i.[Quantity]+d.[Quantity],(SELECT COUNT(*) FROM [dbo].[Works] w WHERE w.[Product]=i.[Product]) FROM inserted i INNER JOIN deleted d ON i.[Id]=d.[Id] WHERE NOT (i.[Quantity] BETWEEN 3 AND 4) AND i.[Note] IS NOT NULL; END"));
        // お互いを起こす2つのトリガー。自分から直接起こされたときだけ、動かない。
        TableCatalog Pair(string name,string other)=>With(new(name,[new(0,"Id",integer,false),new(1,"N",integer,false)],Key(name,"Id")),
            ("u"+name,$"AFTER UPDATE AS {start}UPDATE [dbo].[{name}] SET [N]=[dbo].[{name}].[N]+100 WHERE [dbo].[{name}].[Id] IN (SELECT inserted.[Id] FROM inserted); UPDATE [dbo].[{other}] SET [N]=inserted.[N]+1 FROM inserted WHERE [dbo].[{other}].[Id]=inserted.[Id] AND inserted.[N]<3; END"));
        var vendors=With(new("Vendors",[new(0,"Id",integer,false),new(1,"Name",Text("nvarchar",20),false)],Key("Vendors","Id")),
            ("dVendors","INSTEAD OF DELETE NOT FOR REPLICATION AS "+guarded+"DECLARE @DeleteCount int; SELECT @DeleteCount=COUNT(*) FROM deleted; IF @DeleteCount>0 BEGIN RAISERROR(N'消せません。''印''だけを付けてください。',10,1); IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END END;"+handler));
        var jobs=new TableCatalog("Jobs",[new(0,"Id",small,false),new(1,"Low",tiny,false),new(2,"High",tiny,false)],Key("Jobs","Id"));
        var staff=With(new("Staff",[new(0,"Id",Text("char",4,false),false),new(1,"Job",small,false),new(2,"Level",tiny,false)],Key("Staff","Id")),
            ("staff_insupd","FOR INSERT, UPDATE AS DECLARE @low tinyint,@high tinyint,@level tinyint,@job smallint SELECT @low=j.[Low],@high=j.[High],@level=i.[Level],@job=i.[Job] FROM [dbo].[Staff] e,[dbo].[Jobs] j,inserted i WHERE e.[Id]=i.[Id] AND i.[Job]=j.[Id] "
                +"IF (@job=1) AND (@level<>10) BEGIN RAISERROR('Job id 1 expects the default level of 10.',16,1) ROLLBACK TRANSACTION END ELSE IF NOT (@level BETWEEN @low AND @high) BEGIN RAISERROR('The level for job_id:%d should be between %d and %d.',16,1,@job,@low,@high) ROLLBACK TRANSACTION END"));
        // 引数の無い関数で期間を決め、別の表の合計を直す。
        var sales=With(new("Sales",[new(0,"Id",integer,false),new(1,"Status",tiny,false),new(2,"Amount",money,false),new(3,"Day",time with{IsNullable=false},false),new(4,"Seller",integer with{IsNullable=true},false),new(5,"Revision",tiny,false,"((0))")],Key("Sales","Id")),
            ("uSales","AFTER UPDATE NOT FOR REPLICATION AS "+guarded+"IF NOT UPDATE([Status]) BEGIN UPDATE [dbo].[Sales] SET [dbo].[Sales].[Revision]=[dbo].[Sales].[Revision]+1 WHERE [dbo].[Sales].[Id] IN (SELECT inserted.[Id] FROM inserted); END; "
                +"IF UPDATE([Amount]) BEGIN DECLARE @From datetime,@To datetime; SET @From=[dbo].[StartDay](); SET @To=[dbo].[EndDay](); UPDATE [dbo].[Sellers] SET [dbo].[Sellers].[Total]=(SELECT SUM([dbo].[Sales].[Amount]) FROM [dbo].[Sales] WHERE [dbo].[Sellers].[Id]=[dbo].[Sales].[Seller] AND ([dbo].[Sales].[Status]=5) AND [dbo].[Sales].[Day] BETWEEN @From AND @To) "
                +"WHERE [dbo].[Sellers].[Id] IN (SELECT DISTINCT inserted.[Seller] FROM inserted WHERE inserted.[Day] BETWEEN @From AND @To); END;"+handler));
        var sellers=new TableCatalog("Sellers",[new(0,"Id",integer,false),new(1,"Total",money with{IsNullable=true},false)],Key("Sellers","Id"));
        RoutineCatalog Day(string name,string day){
            var routine=new RoutineCatalog("dbo",name,RoutineKind.ScalarFunction,time,[],[],"CREATE FUNCTION [dbo].["+name+"]() RETURNS [datetime] AS BEGIN RETURN CONVERT(datetime,'"+day+"',112); END",false,0,1);
            Assert.True(SqlServerRoutineCompiler.TryCompile(routine,order,out var body,out var reason),reason);
            return routine with{Implementation=body};
        }
        RoutineCatalog Routine(string name)=>new("dbo",name,RoutineKind.StoredProcedure,null,[],[],"CREATE PROCEDURE [dbo].["+name+"] AS BEGIN SET NOCOUNT ON; PRINT '"+name+"'; END",false,0,0);
        return new("Copy",[new("dbo",[history,orders,lines,works,Pair("Left","Right"),Pair("Right","Left"),vendors,jobs,staff,sales,sellers],[],[Routine("uspPrintError"),Routine("uspLogError"),Day("StartDay","20240101"),Day("EndDay","20241231")])],order);
    }
    // 書いた順に動かす。[ ] は、PostgreSQL では " に直す。N'…' は末尾の空白が落ちる固定長の文字になるので、N を外す。
    private static readonly string[] scenario=[
        "INSERT INTO [dbo].[Orders]([Id]) VALUES(1),(2),(3)","INSERT INTO [dbo].[Lines]([OrderId],[Product],[Quantity],[Price]) VALUES(1,10,2,1.25)","INSERT INTO [dbo].[Lines]([OrderId],[Product],[Quantity],[Price]) VALUES(1,11,3,2.5),(2,12,1,9.99)",
        "UPDATE [dbo].[Lines] SET [Quantity]=5 WHERE [OrderId]=1","UPDATE [dbo].[Lines] SET [Changed]=NULL WHERE [OrderId]=2","UPDATE [dbo].[Lines] SET [Price]=[Price] WHERE [Product]=12","UPDATE [dbo].[Lines] SET [Price]=1 WHERE [Product]=99",
        "UPDATE [dbo].[Orders] SET [Status]=2 WHERE [Id]=1","UPDATE [dbo].[Orders] SET [Status]=3,[SubTotal]=7 WHERE [Id]=1","UPDATE [dbo].[Orders] SET [SubTotal]=[SubTotal]+1 WHERE [Id]<3","UPDATE [dbo].[Orders] SET [Revision]=255 WHERE [Id]=3","UPDATE [dbo].[Lines] SET [Quantity]=6 WHERE [OrderId]=1",
        "UPDATE [dbo].[Orders] SET [Revision]=254 WHERE [Id]=2","UPDATE [dbo].[Lines] SET [Quantity]=6 WHERE [OrderId]=2",
        "INSERT INTO [dbo].[Works]([Id],[Product],[Quantity],[Note]) VALUES(1,1,2,N'old'),(2,1,6,NULL),(3,2,3,N'new')","UPDATE [dbo].[Works] SET [Note]=N'OLD ' WHERE [Id]=3","UPDATE [dbo].[Works] SET [Quantity]=[Quantity]+1","UPDATE [dbo].[Works] SET [Product]=2 WHERE [Id]=77","DELETE FROM [dbo].[Works] WHERE [Id]<3","DELETE FROM [dbo].[Works] WHERE [Id]=77","DELETE FROM [dbo].[Works]",
        "INSERT INTO [dbo].[Left]([Id],[N]) VALUES(1,0),(2,0)","INSERT INTO [dbo].[Right]([Id],[N]) VALUES(1,0),(2,0)","UPDATE [dbo].[Left] SET [N]=1 WHERE [Id]=1","UPDATE [dbo].[Right] SET [N]=0","UPDATE [dbo].[Left] SET [N]=5",
        "INSERT INTO [dbo].[Sellers]([Id]) VALUES(1),(2),(3)","INSERT INTO [dbo].[Sales]([Id],[Status],[Amount],[Day],[Seller]) VALUES(1,5,10.5,'2024-01-01T00:00:00',1),(2,5,4,'2024-12-31T00:00:00',1),(3,1,7,'2024-06-01T00:00:00',2),(4,5,9,'2023-12-31T23:59:59',3),(5,5,1,'2024-02-02T00:00:00',NULL)",
        "UPDATE [dbo].[Sales] SET [Status]=5 WHERE [Id]=3","UPDATE [dbo].[Sales] SET [Amount]=[Amount]*2","UPDATE [dbo].[Sales] SET [Amount]=0,[Status]=1 WHERE [Seller]=2","UPDATE [dbo].[Sales] SET [Seller]=3 WHERE [Id]=2","UPDATE [dbo].[Sales] SET [Amount]=1 WHERE [Id]=2",
        "INSERT INTO [dbo].[Vendors]([Id],[Name]) VALUES(1,N'a'),(2,N'b')","DELETE FROM [dbo].[Vendors] WHERE [Id]=9","DELETE FROM [dbo].[Vendors] WHERE [Id]=1","UPDATE [dbo].[Vendors] SET [Name]=N'c' WHERE [Id]=1",
        "INSERT INTO [dbo].[Jobs]([Id],[Low],[High]) VALUES(1,10,10),(2,20,30)","INSERT INTO [dbo].[Staff]([Id],[Job],[Level]) VALUES('A1',1,10)","INSERT INTO [dbo].[Staff]([Id],[Job],[Level]) VALUES('A2',1,11)","INSERT INTO [dbo].[Staff]([Id],[Job],[Level]) VALUES('A3',2,25)","UPDATE [dbo].[Staff] SET [Level]=31 WHERE [Id]='A3'","UPDATE [dbo].[Staff] SET [Level]=30 WHERE [Id]='A3'","UPDATE [dbo].[Staff] SET [Job]=1 WHERE [Id]='nobody'"];

    [ExternalPostgreSqlFact]public Task TriggersLeaveTheSameTables()=>Compare(true);
    [ExternalPostgreSqlFact]public Task TriggersLeaveTheSameTablesWithExclusiveTransactions()=>Compare(false);
    private async Task Compare(bool versioned){
        var root=Directory.CreateTempSubdirectory("seamless-pg-triggers-").FullName;
        var (builder,options)=ExternalPostgreSqlProcedures.Host(root,versioned);
        await using var target=new ExternalPostgreSql.Server();
        try{
            using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),builder,options,[Catalog()]);
            // 公開した DB は、ゲートウェイの取引でしか読めない。同じ型の空の DB から書き出す。
            using var database=(DatabaseContainer)Activator.CreateInstance(((InProcessDatabaseAdapter)host.Databases.Resolve("Copy").Adapter).Database.GetType(),[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            var exported=SeamlessCatalogReader.Read(database.GetType());
            var request=new DatabaseExportOptions(new NpgsqlConnectionStringBuilder(target.Connect().ConnectionString){Database="postgres"}.ConnectionString,target.Name){ExcludedViews=["dbo.uspPrintError","dbo.uspLogError"]};
            // 書き出しの部品は、DB を受け取る製品の口。
#pragma warning disable SDB010
            var failures=new List<ExportFailure>();
            var plan=new PostgreSqlExporter().Prepare(exported,request,database,failures,default);
            Assert.True(failures.Count==0,string.Join("\n",failures.Select(static failure=>failure.Object+": "+failure.Reason)));
            foreach(var difference in plan.Differences){output.WriteLine(difference.Code+" "+difference.Name+": "+difference.Difference);}
            var file=Path.Combine(root,"copy.sql");
            await new PostgreSqlExporter().WriteScriptAsync(database,exported,file,request,null,null,default);
            await new PostgreSqlExporter().ExportAsync(database,exported,request,null,null,default);
#pragma warning restore SDB010
            Assert.Equal(4,plan.Differences.Count(static difference=>difference.Code=="POSTGRESQL_TRIGGER_ERROR_LOG"));
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(1,"Copy");
            var different=new List<string>();
            foreach(var sql in scenario){
                var (expected,actual)=("","");
                try{
                    // 行を読み終えたときに、書き込みが確定する。
                    foreach(var result in engine.ExecuteBatch(sql,session)){
                        _=result.Rows.Count();
                        if(result.StatementError is{} error){expected=Failure(error);}
                    }
                }catch(SqlQueryException error){expected=Failure(error);}
                try{await target.Run(sql.Replace('[','"').Replace(']','"').Replace("N'","'",StringComparison.Ordinal));}
                catch(PostgresException error){actual=error.SqlState=="P0001"?"エラー "+error.MessageText:"エラー";}
                output.WriteLine(sql+" → "+expected);
                if(expected!=actual&&!(expected.StartsWith("エラー",StringComparison.Ordinal)&&actual=="エラー")){different.Add($"{sql}: C# {expected} PostgreSQL {actual}");}
                if(session.IsInTransaction){different.Add(sql+": 取引が残っています。");}
                foreach(var table in exported.Catalog.Schemas.Single(static schema=>schema.Name=="dbo").Tables){
                    // 並べ替えの無い INSERT … SELECT で、どの行が先の番号になるかは、どの製品でも決まっていない。
                    var names=table.Columns.Where(column=>table.Name!="History"||column.Name!="No").Select(static column=>column.Name is "At" or "Changed"?"CASE WHEN ["+column.Name+"] IS NULL THEN 0 ELSE 1 END AS ["+column.Name+"]":"["+column.Name+"]");
                    var select="SELECT "+string.Join(",",names)+" FROM [dbo].["+table.Name+"]";
                    string[] left=[..engine.Execute(select,session).Rows.Select(static row=>string.Join("|",row.Select(ExternalPostgreSqlProcedures.Text))).Order(StringComparer.Ordinal)];
                    var right=new List<string>();
                    await using var connection=target.Connect();
                    await connection.OpenAsync();
                    await using var command=new NpgsqlCommand(select.Replace('[','"').Replace(']','"'),connection);
                    await using var reader=await command.ExecuteReaderAsync();
                    while(await reader.ReadAsync()){right.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>ExternalPostgreSqlProcedures.Text(reader.IsDBNull(index)?null:reader.GetValue(index)))));}
                    if(!left.SequenceEqual(right.Order(StringComparer.Ordinal))){different.Add($"{sql} の後の {table.Name}: C# だけ {string.Join(" / ",left.Except(right))} PostgreSQL だけ {string.Join(" / ",right.Except(left))}");}
                }
                if(different.Count>8){break;}
            }
            Assert.True(different.Count==0,string.Join("\n",different));
        }finally{Directory.Delete(root,true);}

        static string Failure(SqlQueryException error)=>"エラー "+(error.TriggerReportedError?.Message??error.TriggerRollbackNotice?.Message??error.Number+" "+error.Message);
    }
}
internal sealed class ExternalPostgreSqlFactAttribute:FactAttribute{
    internal const string Variable="SEAMLESS_POSTGRESQL_TEST_CONNECTION";
    public ExternalPostgreSqlFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))){this.Skip=Variable+"が未設定のため、実PostgreSQL連携は未検証です。";}
    }
}
