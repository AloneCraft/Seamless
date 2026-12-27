using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Database.Verification.Tests;

/// <summary>
/// PostgreSQL から取り込んだビューと関数を、PostgreSQL へ書き戻し、元の DB と同じ答えになることを確かめる。
/// 元の DB と取り込んだ C# の答えは、同じ見本でほかの試験が比べている。合わせて、3つの答えが同じことになる。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlWriteBacks{
    // 時差の付いた日時は、書き出しで断ると決めてある。
    private static readonly string[] zoned=["moments","order_kinds"];
    // 2列以上の行の中に NULL と書いた物は、共通の読み取りがまだ読めない(設計書の「ルートへの頼み」)。
    private static readonly string[] untyped=["value_rows","value_top","unnest_list","grouping_top"];

    [PostgreSqlFact]public Task ViewsReturnTheSameRowsAfterWritingBack()=>Views(PostgreSqlViews.Tables+"ALTER TABLE app.orders DROP COLUMN moment;",[..PostgreSqlViews.translated.Where(static view=>!zoned.Contains(view.Name)&&!untyped.Contains(view.Name))]);
    [PostgreSqlFact]public Task WindowsReturnTheSameRowsAfterWritingBack()=>Views(PostgreSqlViews.Tables+"ALTER TABLE app.orders DROP COLUMN moment;",PostgreSqlViews.windows);
    [PostgreSqlFact]public Task CalculatedViewsReturnTheSameRowsAfterWritingBack(){
        var (tables,views)=PostgreSqlViews.Calculated();
        return Views(tables,views);
    }
    /// <summary>SQL Server の上限を超える桁と長さも、そのまま戻ること。</summary>
    [PostgreSqlFact]public Task LargeValuesReturnAfterWritingBack()=>Same("""
        CREATE SCHEMA app;CREATE TABLE app.w(id integer PRIMARY KEY,a varchar(3000),p numeric(10,8),q numeric(20,0));CREATE TABLE app.x(id integer PRIMARY KEY,b varchar(3000));
        INSERT INTO app.w VALUES(1,repeat('あ',1200),1.23456789,99999999999999999999),(2,NULL,0.00000001,1),(3,'',NULL,NULL);INSERT INTO app.x VALUES(1,repeat('😀',900)),(2,'x'),(3,'');
        """,["CREATE VIEW app.joined AS SELECT id,a||a||a||b AS ab,length(a||a||a||b) AS l,right(a||a||a||b,2) AS r,a||'-'||b AS c FROM app.w JOIN app.x USING(id)","CREATE VIEW app.sums AS SELECT sum(q) AS q,sum(p) AS p,count(*)*1.23456789 AS m,sum(id)*1.23456789012 AS n FROM app.w",
            "CREATE VIEW app.mixed AS SELECT id,CASE WHEN id=1 THEN q ELSE p END AS m,COALESCE(p/3,q) AS c,p/7 AS s FROM app.w","CREATE VIEW app.again AS SELECT id,CASE WHEN id=2 THEN q ELSE s END AS s,s+1 AS t FROM app.w JOIN app.mixed USING(id)",
            "CREATE FUNCTION app.pass(v numeric) RETURNS numeric LANGUAGE sql RETURN v","CREATE FUNCTION app.third(v numeric) RETURNS numeric LANGUAGE sql RETURN COALESCE(v,0)"],
        ["app.joined","app.sums","app.mixed","app.again","app.pass(1234567890123456789012.5)","app.pass(0.0000000000000000000000012345)","app.pass(NULL)","app.third(0.0000000000000000000000012345)"]);
    /// <summary>元の DB が失敗する計算は、書き戻した DB でも、同じ種類のエラーで失敗すること。</summary>
    [PostgreSqlFact]public Task CalculationsFailTheSameWayAfterWritingBack()=>Views(PostgreSqlViews.failingTables,[..PostgreSqlViews.failing.Select(static (calculation,index)=>("e"+index,$"SELECT {calculation} AS x FROM app.v"))]);
    [PostgreSqlFact]public Task FunctionsReturnTheSameAnswersAfterWritingBack()=>
        Same(PostgreSqlFunctionImports.tables,PostgreSqlFunctionImports.functions,[..PostgreSqlFunctionImports.calls.Select(static call=>"app."+call)]);
    [PostgreSqlFact]public Task PlpgsqlFunctionsReturnTheSameAnswersAfterWritingBack()=>
        Same(PostgreSqlProcedureImports.tables,PostgreSqlProcedureImports.Definitions(),[..PostgreSqlProcedureImports.calls.Select(static call=>"app."+call)]);
    /// <summary>まだ行の入っていない変数、使わない計算の失敗、飛び先の重なる繰り返しも、元と同じになること。文字の列が1つも無い DB で確かめる。</summary>
    [PostgreSqlFact]public Task UnusualFlowsReturnTheSameAnswersAfterWritingBack()=>Same("CREATE SCHEMA app;CREATE TABLE app.n(id integer PRIMARY KEY,v integer);INSERT INTO app.n VALUES(1,10),(2,NULL),(3,30);",[
        Body("app.unread(a integer) RETURNS integer","DECLARE r record; BEGIN IF a=1 THEN SELECT v INTO r FROM app.n WHERE id=1; END IF; RETURN r.v; END"),
        Body("app.unused(a integer) RETURNS integer","DECLARE x integer; BEGIN x:=1/a; RETURN 5; END"),
        Body("app.jumps(a integer) RETURNS integer","""
            DECLARE t integer:=0; r record;
            BEGIN
              <<outside>> FOR i IN 1..4 LOOP
                <<middle>> FOR j IN REVERSE 6..1 BY 2 LOOP
                  FOR r IN SELECT id,v FROM app.n ORDER BY id LOOP
                    CONTINUE middle WHEN r.v IS NULL AND i=2;
                    CONTINUE outside WHEN r.id=3 AND i=1;
                    EXIT outside WHEN t>a;
                    EXIT middle WHEN i=3 AND j=2;
                    t:=t+r.id*i+coalesce(r.v,j);
                  END LOOP;
                  t:=t+1;
                END LOOP;
                t:=t+100;
              END LOOP;
              RETURN t;
            END
            """),
        Body("app.caught(a integer) RETURNS TABLE(k integer,n bigint)","""
            BEGIN
              FOR i IN 1..3 LOOP
                BEGIN
                  RETURN QUERY SELECT i,count(*) FROM app.n WHERE id>i;
                  IF i=a THEN RAISE EXCEPTION 'stop'; END IF;
                  RETURN QUERY SELECT n.id,(n.v/(a-2))::bigint FROM app.n AS n WHERE n.id=i;
                EXCEPTION WHEN division_by_zero OR numeric_value_out_of_range THEN k:=-i;n:=NULL;RETURN NEXT;
                END;
              END LOOP;
            END
            """)],[..new[]{"unread(1)","unread(2)","unused(1)","unused(0)","jumps(0)","jumps(20)","jumps(1000)","caught(1)","caught(2)","caught(9)"}.Select(static call=>"app."+call)]);
    private static string Body(string head,string body)=>"CREATE FUNCTION "+head+" LANGUAGE plpgsql AS $body$\n"+body+"\n$body$";
    /// <summary>手続きを同じ順に呼び、出力の引数・通知・エラー・表の中身が、元の DB と同じになること。</summary>
    [PostgreSqlFact]public async Task ProceduresLeaveTheSameTablesAfterWritingBack(){
        var procedures=PostgreSqlProcedureSample.Procedures.Where(static procedure=>!procedure.Contains("app.clocked",StringComparison.Ordinal)).ToArray();
        await using var origin=await Create(PostgreSqlProcedureSample.Tables,procedures);
        using var source=await Published(origin);
        var refused=PostgreSqlExports.Refusals(source);
        Assert.True(refused.Count==0,string.Join("\n",refused.Select(static failure=>failure.Object+": "+failure.Reason)));
        var expected=new List<(string Call,string Result)>();
        foreach(var call in PostgreSqlProcedureSample.Calls.Where(static call=>call!="clocked()")){expected.Add((call,await Called(origin,call)));}
        await PostgreSqlExports.Both(source,async target=>{
            foreach(var (call,result) in expected){
                var actual=await Called(target,call);
                Assert.True(actual==result,call+"\n元:\n"+result+"\n書き戻し:\n"+actual);
            }
        });
    }
    /// <summary>取り込んだ C# の手続きを手で直して、PostgreSQL と違う動きになったら、書かずに断ること。</summary>
    [PostgreSqlFact]public async Task ChangedProceduresAreRefused(){
        await using var origin=await Create(PostgreSqlProcedureSample.Tables,[..PostgreSqlProcedureSample.Procedures.Where(static procedure=>procedure.Contains("app.keeps_going",StringComparison.Ordinal)||procedure.Contains("app.per_row",StringComparison.Ordinal))]);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        (string Procedure,string From,string To)[] changes=[
            ("keeps_going","sql.StopOnError=false;","sql.StopOnError=true;"),
            ("keeps_going","sql.StopOnError=true;\n                sql.BeginTransaction();","sql.BeginTransaction();"),
            ("keeps_going","sql.StopOnError=false;","sql.StopOnError=false;sql.Insert(\"app\",\"log\",[\"note\"],[\"between\"]);"),
            ("keeps_going","sql.SaveTransaction(\"point1\");","sql.SaveTransaction(\"point1\");sql.Insert(\"app\",\"log\",[\"note\"],[\"between\"]);"),
            ("keeps_going","sql.RollbackTransaction(\"point1\");",""),
            ("keeps_going","sql.RollbackTransaction(\"point1\");\n                        sql.StopOnError=true;","sql.RollbackTransaction(\"point1\");"),
            ("keeps_going","}catch{\n                        sql.StopOnError=true;\n                        throw;\n                    }","}"),
            ("keeps_going","sql.CommitTransaction();","sql.CommitTransaction();sql.Insert(\"app\",\"log\",[\"note\"],[\"after\"]);"),
            ("keeps_going","sql.CommitTransaction();",""),
            ("keeps_going","\"q\")]);\n                        sql.StopOnError=true;","\"q\")]);"),
            ("per_row","Enumerable.ToArray(","Enumerable.AsEnumerable(")];
        var made=0;
        using var source=PostgreSqlExports.Publish(catalog,null,managed:true,keepRows:true,edit:content=>{
            const string mark="            [global::Seamless.Database.Procedure]\n";
            content=content.ReplaceLineEndings("\n");
            if(!content.Contains(mark,StringComparison.Ordinal)){return content;}
            foreach(var (change,index) in changes.Select(static (change,index)=>(change,index))){
                var start=content.IndexOf(mark+"            public static int "+change.Procedure+"(",StringComparison.Ordinal);
                var end=content.IndexOf("\n            }\n",start,StringComparison.Ordinal)+"\n            }\n".Length;
                var original=content[start..end];
                var found=original.IndexOf(change.From,StringComparison.Ordinal);
                Assert.True(found>=0,change.From);
                var changed=original[..found]+change.To+original[(found+change.From.Length)..];
                content=content.Insert(start,changed.Replace(" "+change.Procedure+"("," changed"+index.ToString(CultureInfo.InvariantCulture)+"(",StringComparison.Ordinal));
                made++;
            }
            return content;
        });
        Assert.Equal(changes.Length,made);
        var refused=PostgreSqlExports.Refusals(source);
        Assert.Equal(Enumerable.Range(0,changes.Length).Select(static index=>"app.changed"+index.ToString(CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal),refused.Select(static failure=>failure.Object).Order(StringComparer.Ordinal));
        Assert.All(refused,static failure=>Assert.Contains("PL/pgSQL の文に戻せません",failure.Reason,StringComparison.Ordinal));
    }
    private static async Task<string> Called(PostgreSqlServer server,string call){
        await using var connection=server.Connect();
        await connection.OpenAsync();
        var lines=new List<string>();
        connection.Notice+=(_,notice)=>lines.Add("通知 "+notice.Notice.MessageText);
        await using(var command=connection.CreateCommand()){
            command.CommandText="CALL app."+call;
            try{
                await using var reader=await command.ExecuteReaderAsync();
                while(await reader.ReadAsync()){lines.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>PostgreSqlViews.Text(reader.IsDBNull(index)?null:reader.GetValue(index)))));}
            }catch(global::Npgsql.PostgresException error){lines.Add("エラー "+error.SqlState+(error.SqlState=="P0001"?" "+error.MessageText:""));}
        }
        // 番号の列は、失敗して取り消した分も進む。同じ番号になることも確かめる。
        foreach(var table in new[]{"items","log","pairs","empty","films"}){lines.Add(table+"\n"+await Answer(server,"app."+table));}
        return string.Join("\n",lines);
    }
    /// <summary>行の中に NULL と書いたビューは、書き戻せないことを、名前と理由を出して断ること。共通の読み取りが直ったら、上の比較へ移す。</summary>
    [PostgreSqlFact]public async Task RowsWithWrittenNullsAreRefused(){
        await using var origin=await Create(PostgreSqlViews.Tables,[..PostgreSqlViews.translated.Where(static view=>untyped.Contains(view.Name)).Select(static view=>$"CREATE VIEW app.\"{view.Name}\" AS {view.Query}")]);
        using var source=await Published(origin);
        var refused=PostgreSqlExports.Refusals(source).Where(static failure=>untyped.Any(name=>failure.Object=="app."+name)).ToArray();
        Assert.Equal(untyped.Select(static name=>"app."+name).Order(StringComparer.Ordinal),refused.Select(static failure=>failure.Object).Order(StringComparer.Ordinal));
        Assert.All(refused,static failure=>Assert.Contains("CastExpression",failure.Reason,StringComparison.Ordinal));
    }
    /// <summary>時差の付いた日時を使う表とビューは、名前と理由を出して断ること。</summary>
    [PostgreSqlFact]public async Task MomentsWithOffsetsAreRefused(){
        await using var origin=await Create(PostgreSqlViews.Tables,[..PostgreSqlViews.translated.Where(static view=>zoned.Contains(view.Name)).Select(static view=>$"CREATE VIEW app.\"{view.Name}\" AS {view.Query}")]);
        using var source=await Published(origin);
        var failures=PostgreSqlExports.Refusals(source);
        Assert.Equal(["app.moments","app.order_kinds","app.orders"],failures.Select(static failure=>failure.Object).Order(StringComparer.Ordinal));
        Assert.All(failures,static failure=>Assert.Contains("datetimeoffset",failure.Reason,StringComparison.Ordinal));
    }
    /// <summary>ほかの製品へは、名前と理由を日本語で出して断ること。どの製品でも同じ答えになる関数は、断らないこと。</summary>
    [PostgreSqlFact]public async Task OtherProductsRefuseWithReasons(){
        await using var origin=await Create("CREATE SCHEMA app;CREATE TABLE app.t(id integer PRIMARY KEY,name text,price numeric(8,2));",["CREATE VIEW app.halves AS SELECT id,round(price*0.5,1) AS h FROM app.t",
            "CREATE FUNCTION app.trimmed(v text) RETURNS text LANGUAGE sql RETURN btrim(v,'x')",Body("app.guarded(a integer) RETURNS integer","BEGIN RETURN 1/a; EXCEPTION WHEN division_by_zero THEN RETURN 0; END"),
            Body("app.many(n integer) RETURNS SETOF integer","BEGIN FOR i IN 1..n LOOP RETURN NEXT i; END LOOP; END"),
            "CREATE PROCEDURE app.parts(a integer) LANGUAGE plpgsql AS $$ BEGIN BEGIN INSERT INTO app.t(id) VALUES(1/a); EXCEPTION WHEN division_by_zero THEN INSERT INTO app.t(id) VALUES(0); END; END $$",
            "CREATE FUNCTION app.larger(a integer) RETURNS integer LANGUAGE sql RETURN a+1"]);
        using var source=await Published(origin);
        foreach(var vendor in new[]{SqlVendor.SqlServer,SqlVendor.MySql,SqlVendor.Oracle}){
            var errors=new List<string>();
            var written=PublishedSqlObjects.ReadObjects(source.Database.GetType(),SeamlessCatalogReader.Read(source.Database.GetType()).Catalog,[("app","halves")],[..new[]{"trimmed","guarded","many","parts","larger"}.Select(static name=>("app",name))],default,null,errors,vendor);
            Assert.Equal("larger",Assert.Single(written).Definition.Name);
            Assert.Equal(5,errors.Count);
            foreach(var (name,reason) in new[]{("halves","PostgreSql.Round"),("trimmed","PostgreSql.Trim"),("guarded","PostgreSQL の文としてだけ"),("many","PostgreSQL の文としてだけ"),("parts","PostgreSQL の文としてだけ")}){
                Assert.Contains(errors,error=>error.StartsWith("app."+name+" — ",StringComparison.Ordinal)&&error.Contains(reason,StringComparison.Ordinal)&&error.Contains("この製品では",StringComparison.Ordinal));
            }
        }
    }
    private static Task Views(string tables,(string Name,string Query)[] views)=>
        Same(tables,[..views.Select(static view=>$"CREATE VIEW app.\"{view.Name}\" AS {view.Query}")],[..views.Select(static view=>$"app.\"{view.Name}\"")]);
    /// <summary>取り込んだ DB を、PostgreSQL の DB と SQL ファイルの両方へ書き出し、同じ物を読んで比べる。</summary>
    internal static async Task Same(string tables,string[] definitions,string[] reads){
        await using var origin=await Create(tables,definitions);
        using var source=await Published(origin);
        var refused=PostgreSqlExports.Refusals(source);
        Assert.True(refused.Count==0,string.Join("\n",refused.Select(static failure=>failure.Object+": "+failure.Reason)));
        var expected=new List<string>();
        foreach(var read in reads){expected.Add(await Answer(origin,read));}
        await PostgreSqlExports.Both(source,async target=>{
            // 今日の日付などは、DB の時間帯で決まる。元の DB とそろえる。
            await target.Run($"ALTER DATABASE \"{target.Name}\" SET TimeZone='Asia/Tokyo'",administrator:true);
            var different=new List<string>();
            for(var index=0;index<reads.Length;index++){
                var actual=await Answer(target,reads[index]);
                if(actual==expected[index]){continue;}
                string[] before=expected[index].Split('\n'),after=actual.Split('\n');
                different.Add($"{reads[index]}\n  元:       {string.Join("\n            ",before.Except(after).DefaultIfEmpty("(行の数 "+before.Length+")").Take(4))}\n  書き戻し: {string.Join("\n            ",after.Except(before).DefaultIfEmpty("(行の数 "+after.Length+")").Take(4))}");
            }
            Assert.True(different.Count==0,string.Join("\n",different));
        });
    }
    private static async Task<PostgreSqlServer> Create(string tables,string[] definitions){
        var server=await PostgreSqlServer.CreateAsync([],[("tables",[tables]),..definitions.Select(static (definition,index)=>("d"+index.ToString(CultureInfo.InvariantCulture),new[]{definition+";"}))]);
        Assert.True(server.Failures.Count==0,string.Join("\n",server.Failures));
        return server;
    }
    private static async Task<PostgreSqlExports.Published> Published(PostgreSqlServer origin){
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        var source=PostgreSqlExports.Publish(catalog,tables=>new PostgreSqlImportSource(origin.Connect(),tables,false,default),managed:true,keepRows:true);
        // 取り込めなかったビュー・関数・手続きは、書き出しの断りには出ない。答えに関わらない知らせだけを除いて、1つも無いことを確かめる。
        var issues=catalog.ImportIssues!.Concat(source.Generated.Compatibility).Where(static issue=>issue.Kind is CompatibilityObjectKind.View or CompatibilityObjectKind.ScalarFunction or CompatibilityObjectKind.TableFunction or CompatibilityObjectKind.StoredProcedure&&issue.Code is not("PGT_ORDER" or "PGT_FLOAT_SUM")).Select(static issue=>$"{issue.Kind} {issue.Name} {issue.Code}: {issue.Difference}").ToArray();
        Assert.True(issues.Length==0,string.Join("\n",issues));
        return source;
    }
    // 行は順序を決めずに読む。エラーは、種類の番号で比べる。
    private static async Task<string> Answer(PostgreSqlServer server,string read){
        await using var connection=server.Connect();
        await connection.OpenAsync();
        await using var command=connection.CreateCommand();
        command.CommandText="SELECT * FROM "+read;
        try{
            await using var reader=await command.ExecuteReaderAsync();
            var rows=new List<string>();
            while(await reader.ReadAsync()){rows.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>PostgreSqlViews.Text(reader.IsDBNull(index)?null:reader.GetValue(index)))));}
            return string.Join("\n",rows.Order(StringComparer.Ordinal));
        }catch(global::Npgsql.PostgresException error){return "エラー "+error.SqlState;}
    }
}
