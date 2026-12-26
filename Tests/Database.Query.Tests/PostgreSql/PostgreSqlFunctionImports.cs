using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Seamless.Database;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlServer.Types;
using Seamless.Database.Transfer;

namespace Database.Verification.Tests;

/// <summary>SQL だけで書いた関数を取り込み、実物の PostgreSQL と同じ引数で呼んで、答えを比べる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlFunctionImports{
    internal const string tables="""
        CREATE SCHEMA app;CREATE SCHEMA other;
        CREATE TABLE app.items(id integer PRIMARY KEY,name varchar(20),price numeric(8,2),day date,active boolean);
        INSERT INTO app.items VALUES(1,'a',1.50,'2024-02-29',true),(2,'b',NULL,NULL,false),(3,NULL,10.25,'2020-01-01',NULL),(4,'a',1.50,'2024-02-29',true);
        CREATE TABLE other.items(id integer PRIMARY KEY);INSERT INTO other.items VALUES(100);
        CREATE TABLE public.plain(id integer PRIMARY KEY,v integer);INSERT INTO public.plain VALUES(1,5),(2,6);
        """;
    internal static readonly string[] functions=[
        "CREATE FUNCTION app.twice(a integer) RETURNS integer LANGUAGE sql RETURN a*2",
        "CREATE FUNCTION app.old_style(integer,integer) RETURNS integer LANGUAGE sql AS 'SELECT $1+$2*10'",
        "CREATE FUNCTION app.rounds(a numeric) RETURNS integer LANGUAGE sql AS 'SELECT a'",
        "CREATE FUNCTION app.strict_add(a integer,b integer) RETURNS integer LANGUAGE sql STRICT AS 'SELECT COALESCE(a,0)+COALESCE(b,0)'",
        "CREATE FUNCTION app.loose_add(a integer,b integer) RETURNS integer LANGUAGE sql AS 'SELECT COALESCE(a,0)+COALESCE(b,0);'",
        "CREATE FUNCTION app.is_big(a numeric) RETURNS boolean LANGUAGE sql BEGIN ATOMIC SELECT a>5;END",
        "CREATE FUNCTION app.flip(a boolean,d date) RETURNS text LANGUAGE sql RETURN CASE WHEN a THEN 'yes' WHEN d>'2024-01-01' THEN 'late' ELSE 'no' END",
        "CREATE FUNCTION app.next_day(d date) RETURNS date LANGUAGE sql RETURN d+1",
        "CREATE FUNCTION app.named(id integer) RETURNS text LANGUAGE sql SET search_path=app AS 'SELECT i.name FROM items i WHERE i.id=named.id'",
        "CREATE FUNCTION app.total(lowest numeric) RETURNS numeric LANGUAGE sql BEGIN ATOMIC SELECT sum(price) FROM app.items WHERE price>=lowest;END",
        "CREATE FUNCTION app.dearest() RETURNS text LANGUAGE sql AS 'SELECT name FROM app.items ORDER BY price DESC NULLS LAST,id DESC'",
        "CREATE FUNCTION app.calls(a integer) RETURNS integer LANGUAGE sql AS 'SELECT app.twice(a)+app.twice(1)'",
        "CREATE FUNCTION app.cheap(most numeric) RETURNS TABLE(id integer,label text,price numeric) LANGUAGE sql BEGIN ATOMIC SELECT i.id,i.name,i.price*2 FROM app.items i WHERE i.price<=most;END",
        "CREATE FUNCTION app.labels() RETURNS SETOF text LANGUAGE sql AS 'SELECT name FROM app.items'",
        "CREATE FUNCTION app.whole(a integer) RETURNS SETOF app.items LANGUAGE sql STRICT AS 'SELECT * FROM app.items WHERE id<>a'",
        "CREATE FUNCTION app.both() RETURNS TABLE(v integer) LANGUAGE sql AS 'SELECT id FROM app.items UNION ALL SELECT 1'",
        "CREATE FUNCTION app.first_ids(n bigint) RETURNS bigint LANGUAGE sql AS 'SELECT sum(id) FROM (SELECT id FROM app.items ORDER BY id LIMIT n) t'",
        "CREATE FUNCTION app.pairs_of(k integer) RETURNS TABLE(id integer,a text,b text) LANGUAGE sql AS 'SELECT * FROM (SELECT id,name AS a FROM app.items WHERE id<=k) x FULL JOIN (SELECT id,name AS b FROM app.items WHERE id>=k) y USING(id)'",
        "CREATE FUNCTION app.listed(k integer) RETURNS TABLE(n integer,t text) LANGUAGE sql AS 'SELECT * FROM (VALUES(k,''k''),(1,''one''),(k*2,''twice'')) v WHERE column1>1'",
        "CREATE FUNCTION app.other_items() RETURNS SETOF integer LANGUAGE sql SET search_path=other,app AS 'SELECT id FROM items'"];
    internal static readonly string[] calls=["twice(3)","twice(NULL)","old_style(1,2)","rounds(2.5)","rounds(-2.5)","rounds(2.4)","strict_add(1,NULL)","strict_add(1,2)","loose_add(1,NULL)","is_big(5.1)","is_big(1)","is_big(NULL)",
        "flip(true,NULL)","flip(NULL,'2024-02-29')","flip(false,'2020-01-01')","next_day('2024-02-28')","next_day(NULL)","named(1)","named(3)","named(99)","total(2)","total(1000)","dearest()","calls(5)",
        "cheap(5)","cheap(NULL)","labels()","whole(2)","whole(NULL)","both()","other_items()",
        "first_ids(2)","first_ids(0)","first_ids(NULL)","first_ids(-1)","pairs_of(2)","pairs_of(NULL)","listed(3)","listed(NULL)"];
    private static readonly (string Name,string Sql,string Reason)[] refused=[
        ("writes","CREATE FUNCTION app.writes() RETURNS integer LANGUAGE sql AS 'UPDATE app.items SET price=1 RETURNING id'","SELECT"),
        ("two","CREATE FUNCTION app.two() RETURNS integer LANGUAGE sql AS 'SELECT 1;SELECT 2'","1つの SELECT"),
        ("many","CREATE FUNCTION app.many(a integer) RETURNS integer LANGUAGE sql RETURN 1;CREATE FUNCTION app.many(a text) RETURNS integer LANGUAGE sql RETURN 2","同じ名前"),
        ("rest","CREATE FUNCTION app.rest(VARIADIC a integer[]) RETURNS integer LANGUAGE sql RETURN 1","引数の数"),
        ("outs","CREATE FUNCTION app.outs(OUT a integer,OUT b integer) LANGUAGE sql AS 'SELECT 1,2'","値を返す形"),
        ("cased","CREATE FUNCTION app.cased(a text) RETURNS text LANGUAGE sql RETURN upper(a)","言語の設定"),
        ("lost","CREATE FUNCTION app.lost() RETURNS bigint LANGUAGE sql SET search_path=app,other AS 'SELECT count(*) FROM shared'","取り違える"),
        ("ordered","CREATE FUNCTION app.ordered() RETURNS SETOF integer LANGUAGE sql AS 'SELECT id FROM app.items ORDER BY id'","順"),
        ("jitted","CREATE FUNCTION app.jitted() RETURNS integer LANGUAGE sql SET timezone='UTC' AS 'SELECT 1'","設定")];

    [PostgreSqlFact]public Task FunctionsReturnTheSameAnswers()=>Compare(tables,functions,calls);
    /// <summary>関数を取り込み、同じ引数で呼んで、答えを比べる。元の DB でエラーになる呼び出しは、取り込んだ後もエラーになること。</summary>
    internal static async Task Compare(string tables,string[] functions,string[] calls){
        await using var origin=await PostgreSqlServer.CreateAsync([],[("tables",[tables]),..functions.Select(static (function,index)=>("f"+index,new[]{function+";"}))]);
        Assert.Empty(origin.Failures);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        Assert.DoesNotContain(catalog.ImportIssues!,static issue=>issue.Kind is CompatibilityObjectKind.ScalarFunction or CompatibilityObjectKind.TableFunction);
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)));
        AssertNone(string.Join("\n",generated.Routines.Where(static routine=>routine.IsStub).Select(static routine=>routine.SourceName+": "+routine.CompilationDiagnostic)));
        await CheckPolicy(generated);
        var context=new AssemblyLoadContext(nameof(PostgreSqlFunctionImports),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated,OptimizationLevel.Release);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            using(var rows=new PostgreSqlImportSource(origin.Connect(),generated.Tables,false,default)){GeneratedDatabaseLoader.Load(database,generated.Tables,rows);}
            using var read=(IDisposable)CompiledFixtureCall.Bind(type.GetMethod("BeginRead")!,wrapTargetExceptions:false).Invoke(database,[CancellationToken.None])!;
            await using var connection=origin.Connect();
            await connection.OpenAsync();
            var different=new List<string>();
            foreach(var call in calls){
                var name=call[..call.IndexOf('(')];
                var binding=generated.Routines.Single(routine=>routine.SourceSchemaName=="app"&&routine.SourceName==name);
                var method=assembly.GetType(binding.DeclaringTypeName,true)!.GetMethods(BindingFlags.Public|BindingFlags.Static).Single(method=>method.Name==binding.MethodName);
                var schema=read.GetType().GetProperty("app")!.GetValue(read)!;
                await using var command=connection.CreateCommand();
                // 引数は、宣言した型で受け取ってから、C# の値にする。
                var written=call[(name.Length+1)..^1];
                object?[] arguments=[];
                if(written.Length>0){
                    var types=catalog.Schemas.Single(static item=>item.Name=="app").Routines.Single(routine=>routine.Name==name).Parameters.Select(static parameter=>parameter.Type.SqlTypeName switch{"decimal"=>"numeric","bit"=>"boolean","nvarchar"=>"text",var other=>other}).ToArray();
                    command.CommandText="SELECT "+string.Join(",",written.Split(',').Select((value,index)=>value+"::"+types[index]));
                    await using var values=await command.ExecuteReaderAsync();
                    Assert.True(await values.ReadAsync());
                    arguments=[..method.GetParameters().Skip(1).Select((parameter,index)=>Argument(values.IsDBNull(index)?null:values.GetValue(index),parameter.ParameterType))];
                }
                command.CommandText="SELECT * FROM app."+call;
                var expected=new List<string>();
                string? failure=null;
                try{
                    await using var reader=await command.ExecuteReaderAsync();
                    while(await reader.ReadAsync()){expected.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>PostgreSqlViews.Text(reader.IsDBNull(index)?null:reader.GetValue(index)))));}
                }catch(global::Npgsql.PostgresException error){failure=error.MessageText;}
                string[] actual;
                try{
                    var result=CompiledFixtureCall.Bind(method,wrapTargetExceptions:false).Invoke(null,[schema,..arguments]);
                    actual=binding.Kind==RoutineKind.ScalarFunction?[PostgreSqlViews.Text(result)]:[..SqlProjection.ReadSqlRows((System.Collections.IEnumerable)result!).Cast<object>().Select(PostgreSqlViews.Line)];
                }catch(Exception error) when(error is InvalidOperationException or ArgumentException or ArithmeticException or Seamless.Database.Query.SqlQueryException){
                    if(failure is null){different.Add($"{call}: {error}");}
                    continue;
                }
                if(failure is not null){
                    different.Add($"{call}: 元はエラー {failure} 変換 {string.Join(" / ",actual)}");
                    continue;
                }
                if(!expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal))){different.Add($"{call}: 元 {string.Join(" / ",expected)} 変換 {string.Join(" / ",actual)}");}
            }
            AssertNone(string.Join("\n",different));
        }finally{context.Unload();}
    }
    /// <summary>公開の時と同じ検査で、DB を読む手段を外の部品へ渡していないことを確かめる。</summary>
    internal static async Task CheckPolicy(GeneratedDatabase generated){
        global::Test.SourceGenerator.GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(
            global::Test.SourceGenerator.GeneratorTestHelpers.CreateCompilation(generated.Files.Select(static file=>(file.RelativePath,file.Content))),out var compilation,out _);
        var found=await new Microsoft.CodeAnalysis.Diagnostics.CompilationWithAnalyzers(compilation,[new global::Seamless.Database.Generator.DatabaseAccessPolicyAnalyzer()],(Microsoft.CodeAnalysis.Diagnostics.AnalyzerOptions?)null).GetAnalyzerDiagnosticsAsync();
        AssertNone(string.Join("\n",found.Select(static item=>item.Id+" "+item.Location.SourceTree!.GetText().Lines[item.Location.GetLineSpan().StartLinePosition.Line].ToString().Trim()+"\n    "+item.Location.SourceTree!.GetText().ToString(item.Location.SourceSpan)).Distinct()));
    }
    /// <summary>スキーマの付いていない名前を、元の DB の設定の順で探すこと。</summary>
    [PostgreSqlFact]public async Task UnqualifiedNamesFollowTheSettingsOfTheSource(){
        await using var origin=await PostgreSqlServer.CreateAsync([],[("tables",[tables])]);
        await using var connection=origin.Connect();
        await connection.OpenAsync();
        async Task<string> Execute(string sql){
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            return Convert.ToString(await command.ExecuteScalarAsync(),global::System.Globalization.CultureInfo.InvariantCulture)??"";
        }
        // Npgsql の接続は、DB の設定をそのまま使う。
        await Execute("SET check_function_bodies=off;CREATE FUNCTION public.by_path(a integer) RETURNS integer LANGUAGE sql AS 'SELECT v FROM plain WHERE id=a';CREATE FUNCTION public.lost() RETURNS integer LANGUAGE sql AS 'SELECT id FROM items WHERE id=1'");
        foreach(var statement in PostgreSqlCatalogReader.Begin){await Execute(statement);}
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>Execute(sql));
        Assert.Equal("pg_catalog",await Execute("SHOW search_path"));
        await Execute("COMMIT");
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)));
        Assert.EndsWith(" SET search_path TO \"public\"",catalog.Schemas.Single(static schema=>schema.Name=="public").Routines.Single(static routine=>routine.Name=="by_path").Definition,StringComparison.Ordinal);
        Assert.False(generated.Routines.Single(static routine=>routine.SourceName=="by_path").IsStub);
        var lost=generated.Routines.Single(static routine=>routine.SourceName=="lost");
        Assert.True(lost.IsStub);
        Assert.Contains("items",lost.CompilationDiagnostic,StringComparison.Ordinal);
    }
    [PostgreSqlFact]public async Task FunctionsThatWouldChangeAreRefused(){
        await using var origin=await PostgreSqlServer.CreateAsync([],[("tables",[tables,"CREATE TABLE app.shared(a json);CREATE TABLE other.shared(a integer);"]),..refused.Select(static function=>(function.Name,new[]{function.Sql+";"}))]);
        Assert.Empty(origin.Failures);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)));
        Assert.DoesNotContain(generated.Routines,static routine=>!routine.IsStub);
        var reasons=catalog.ImportIssues!.Select(static issue=>(issue.Name,Text:issue.Difference)).Concat(generated.Routines.Select(static routine=>(Name:routine.SourceName,Text:routine.CompilationDiagnostic??""))).ToLookup(static item=>item.Name,static item=>item.Text);
        AssertNone(string.Join("\n",refused.Where(item=>!reasons[item.Name].Any(text=>text.Contains(item.Reason,StringComparison.Ordinal))).Select(item=>item.Name+": "+string.Join(" / ",reasons[item.Name]))));
    }
    private static object? Argument(object? value,Type type){
        type=Nullable.GetUnderlyingType(type)??type;
        return value switch{
            bool flag when type==typeof(Bit)=>flag?Bit.One:Bit.Zero,
            DateTime day when type==typeof(DateOnly)=>DateOnly.FromDateTime(day),
            _=>value
        };
    }
    // 違いを全部見せるために、文字の途中を省かない形で断る。
    private static void AssertNone(string differences)=>Assert.True(differences.Length==0,differences);
}
