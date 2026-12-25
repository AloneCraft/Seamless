using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Seamless.Database;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;

namespace Database.Verification.Tests;

/// <summary>実物の PostgreSQL の CHECK と計算列を取り込み、行ごとの答えを元の DB と比べる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlRules{
    private const string columns="id integer PRIMARY KEY,a integer,b integer NOT NULL,big bigint,n numeric(8,2),t varchar(20),u text NOT NULL,p character(4),d date,w timestamp,f double precision,x boolean,v varchar(20) NOT NULL,s smallint";
    private static readonly string[] conditions=[
        "a>0","a>=-1 AND a<=5","a BETWEEN 0 AND 5","NOT(a<b OR n IS NULL)","a IN(1,2,NULL)","a NOT IN(1,2)","n>1.5","n<=-0.5 OR a=b","big>5000000000","a<>big","n=a",
        "t='abc'","t<>'abc '","t IN('abc','あ')","t=u","p='ab'","p<>'ab  '","u<>''","t IS NOT NULL AND d IS NULL","f IS NOT NULL OR x IS NULL","d>='2024-02-29'","d<'2024-02-29' OR d>'2024-12-31'","w>=w","d<=CURRENT_DATE","NOT(d<=CURRENT_DATE)",
        "t LIKE 'a%'","t NOT LIKE '%c'","u LIKE '%[%'","u LIKE '%\\%%'","u LIKE '%\\\\%'","NOT(u LIKE '%b%')"];
    // 答えが変わるので断る条件と、理由に入っている言葉。
    private static readonly (string Rule,string Reason)[] refused=[("f>0","型 float8"),("x","ほかの条件"),("t>'a'","照合順序"),("length(t)>2","列と定数のほか"),("a+b>0","列と定数のほか"),("t ~ '^a'","演算子 ~"),("t LIKE '_b'","数え方"),
        ("d<CURRENT_DATE","比べ方"),("w>'2024-01-01'","型 timestamp"),("a%2=0","列と定数のほか"),("p='ab' COLLATE \"C\" OR p::text='ab '","ほかの値"),("n::integer=1","型 int4")];
    private static readonly (string Type,string Formula)[] computed=[("integer","a+b"),("integer","a*2-b"),("bigint","big+a"),("numeric(12,2)","n*b"),("numeric(12,2)","n-(a-1)"),("numeric(9,2)","n+n"),("text","COALESCE(t,'')||'/'||u"),("varchar(60)","v||'です'||'。'"),("boolean","a IS NOT NULL"),("smallint","s*s-s"),("integer","s*s*a")];

    [PostgreSqlFact]public async Task ChecksAndComputedColumnsReturnTheSameAnswers(){
        await using var origin=await PostgreSqlServer.CreateAsync([],[("table",[$"""
            CREATE SCHEMA app;CREATE TABLE app.items({columns},{string.Join(",",conditions.Select(static (condition,index)=>$"CONSTRAINT c{index} CHECK({condition})"))},
                {string.Join(",",computed.Select(static (item,index)=>$"g{index} {item.Type} GENERATED ALWAYS AS({item.Formula}) {(index%2==0?"STORED":"VIRTUAL")}"))});
            """])]);
        Assert.Empty(origin.Failures);
        // 今日の日付は時間帯で決まる。C# と同じ、このコンピューターの時間帯にそろえる。
        var zone=TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id,out var known)?known:TimeZoneInfo.Local.Id;
        await origin.Run($"ALTER DATABASE \"{origin.Name}\" SET TimeZone='{zone}'",administrator:true);
        // 答えが偽になる行も入れたいので、行は、CHECK の無い同じ形の表へ入れる。
        var random=new Random(20261225);
        string Any(params string[] values)=>values[random.Next(values.Length)];
        await origin.Run("CREATE TABLE app.plain(LIKE app.items INCLUDING GENERATED);INSERT INTO app.plain VALUES"+string.Join(",",Enumerable.Range(1,400).Select(id=>
            $"({id},{Any("NULL","0","1","2","-1","7")},{Any("0","1","5")},{Any("NULL","1","5000000001")},{Any("NULL","1.50","-0.5","2","7","999999.99")},{Any("NULL","''","'abc'","'abc '","'あ'","'ABC'","'axc'")},{Any("''","'abc'","'あ'","'a[b'","'5%'","'x\\y'")},"+
            $"{Any("NULL","''","'ab'","'abc'","' ab'")},{Any("NULL","'2024-02-29'","'2024-02-28'","'2025-01-01'","'9000-01-01'","CURRENT_DATE")},{Any("NULL","'2024-02-29 12:00:00'")},{Any("NULL","1.5")},{Any("NULL","true","false")},{Any("''","'あ い'")},{Any("NULL","0","3","-4","180")})"))+";");
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        AssertNone(string.Join("\n",catalog.ImportIssues!.Where(static issue=>issue.Code=="POSTGRESQL_TABLE").Select(static issue=>issue.Difference)));
        Assert.Equal(["COMPUTED_RANGE g3","COMPUTED_RANGE g4","COMPUTED_RANGE g3","COMPUTED_RANGE g4"],catalog.ImportIssues!.Where(static issue=>issue.Code!="POSTGRESQL_TEXT_ORDER").Select(static issue=>issue.Code["POSTGRESQL_".Length..]+" "+issue.Column));
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)));
        Assert.DoesNotContain(generated.Compatibility,static issue=>issue.Code is "COMPUTED_GETTER_NOT_TRANSLATED" or "SQL_CHECK_EXPRESSION");
        var items=catalog.Schemas.Single().Tables.Single(static table=>table.Name=="items");
        Assert.Equal(conditions.Length,items.CheckConstraints.Count);
        var context=new AssemblyLoadContext(nameof(PostgreSqlRules),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated,OptimizationLevel.Release);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            using(var rows=new PostgreSqlImportSource(origin.Connect(),generated.Tables,false,default)){GeneratedDatabaseLoader.Load(database,generated.Tables,rows);}
            using var read=(IDisposable)CompiledFixtureCall.Bind(type.GetMethod("BeginRead")!,wrapTargetExceptions:false).Invoke(database,[CancellationToken.None])!;
            var binding=generated.Tables.Single(static table=>table.SourceTable=="plain");
            var row=Row("plain");
            var properties=row.GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(static property=>property.GetIndexParameters().Length==0).ToDictionary(DatabaseNames.Of,StringComparer.Ordinal);
            var bind=typeof(SqlServerImportedTableChecks).GetNestedType("For`1",BindingFlags.NonPublic)!.MakeGenericType(row).GetMethod("Bind",BindingFlags.NonPublic|BindingFlags.Static)!;
            var checks=items.CheckConstraints.OrderBy(static check=>int.Parse(check.Name[1..],CultureInfo.InvariantCulture)).Select(check=>
                check.Expression!.Operation is SqlConstraintOperation.Like or SqlConstraintOperation.NotLike?null:(Delegate)bind.Invoke(null,[check.Expression,properties])!).ToArray();
            // LIKE は、生成した C# の決まりだけが確かめる。同じ行の型を受け取れるよう、CHECK のある表の行へ写す。
            var guarded=Row("items");
            var rules=assembly.GetTypes().Single(type=>type.Name=="Check"&&type.DeclaringType?.Name=="items");
            var answers=(await origin.Run("COPY (SELECT "+string.Join(",",conditions.Select(static condition=>$"COALESCE({condition},true)").Concat(computed.Select(static (_,index)=>"g"+index)))+" FROM app.plain ORDER BY id) TO STDOUT;"))
                .TrimEnd('\n').Split('\n').Select(static line=>line.Split('\t')).ToArray();
            var loaded=ExportRowReader.Rows(read,binding.ObjectName).Cast<object>().OrderBy(item=>(int)properties["id"].GetValue(item)!).ToArray();
            Assert.Equal(400,loaded.Length);
            var wrong=new List<string>();
            var enforced=new global::System.Collections.Generic.HashSet<int>();
            for(var index=0;index<loaded.Length;index++){
                var copy=Copy(loaded[index],guarded);
                for(var check=0;check<conditions.Length;check++){
                    var expected=answers[index][check]=="t";
                    if(checks[check] is{} bound&&((bool?)bound.DynamicInvoke(loaded[index])??true)!=expected){wrong.Add($"{conditions[check]} 行 {index+1}: 元 {expected}");}
                    if(rules.GetMethod("c"+check,BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Static) is not{} rule){continue;}
                    enforced.Add(check);
                    if((bool)rule.Invoke(null,[copy])!!=expected){wrong.Add($"C# の決まり {conditions[check]} 行 {index+1}: 元 {expected}");}
                }
                for(var item=0;item<computed.Length;item++){
                    var value=properties["g"+item].GetValue(loaded[index]);
                    var expected=answers[index][conditions.Length+item];
                    var same=value switch{
                        null=>expected=="\\N",
                        decimal number=>expected!="\\N"&&number==decimal.Parse(expected,CultureInfo.InvariantCulture),
                        Seamless.Database.SqlServer.Types.IFixedDecimal number=>expected!="\\N"&&number.Value==decimal.Parse(expected,CultureInfo.InvariantCulture),
                        Seamless.Database.SqlServer.Types.Bit bit=>expected==((bool)bit?"t":"f"),
                        string text=>expected==text.Replace("\\","\\\\",StringComparison.Ordinal),
                        _=>expected==Convert.ToString(value,CultureInfo.InvariantCulture)
                    };
                    if(!same){wrong.Add($"{computed[item].Formula} 行 {index+1}: 元 {expected} C# {value}");}
                }
            }
            AssertNone(string.Join("\n",wrong.Take(20)));
            // 条件は全部、保存時の検査か、生成した C# の決まりが確かめる。
            AssertNone(string.Join("\n",conditions.Where((_,index)=>checks[index] is null&&!enforced.Contains(index))));

            Type Row(string name)=>assembly.GetTypes().Single(item=>item.Name==name&&item.Namespace?.Contains(".Tables.",StringComparison.Ordinal)==true);
        }finally{context.Unload();}
    }
    [PostgreSqlFact]public async Task RulesThatWouldChangeAreRefused(){
        await using var origin=await PostgreSqlServer.CreateAsync([],[("table",[
            $"CREATE SCHEMA app;CREATE TABLE app.items({columns},{string.Join(",",refused.Select(static (item,index)=>$"CONSTRAINT c{index} CHECK({item.Rule})"))});",
            "CREATE TABLE app.g0(a integer,b integer GENERATED ALWAYS AS(a/2) STORED);CREATE TABLE app.g1(a varchar(5),b text GENERATED ALWAYS AS(a||'x') STORED);CREATE TABLE app.g2(a numeric(8,3),b numeric(8,2) GENERATED ALWAYS AS(a*2) STORED);",
            "CREATE TABLE app.g3(a smallint,b smallint GENERATED ALWAYS AS(a+1) STORED);CREATE TABLE app.g4(a integer,b integer GENERATED ALWAYS AS(a+1) STORED PRIMARY KEY);CREATE TABLE app.g5(a varchar(5) NOT NULL,b varchar(7) GENERATED ALWAYS AS(a||'xyz') STORED);"])]);
        Assert.Empty(origin.Failures);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        var table=Assert.Single(Assert.Single(catalog.Schemas).Tables);
        Assert.Empty(table.CheckConstraints);
        var issues=catalog.ImportIssues!.ToLookup(static issue=>issue.Name,static issue=>issue.Difference);
        AssertNone(string.Join("\n",refused.Select(static (item,index)=>(item.Rule,item.Reason,Name:"c"+index)).Where(item=>!issues[item.Name].Any(text=>text.Contains(item.Reason,StringComparison.Ordinal))).Select(item=>item.Rule+": "+string.Join("/",issues[item.Name]))));
        foreach(var (name,reason) in new[]{("g0","足し算"),("g1","NULL になる"),("g2","丸め"),("g3","範囲の確かめ"),("g4","主キー"),("g5","長さを超える")}){Assert.Contains(issues[name],text=>text.Contains(reason,StringComparison.Ordinal));}
    }
    private static object Copy(object source,Type target){
        var constructor=target.GetConstructors().OrderByDescending(static item=>item.GetParameters().Length).First();
        return constructor.Invoke([..constructor.GetParameters().Select(parameter=>Fit(source.GetType().GetProperties().Single(property=>property.Name.Equals(parameter.Name,StringComparison.OrdinalIgnoreCase)).GetValue(source),parameter.ParameterType))]);
        // 主キーは、表ごとに違う型になる。
        static object? Fit(object? value,Type type)=>value is null||type.IsInstanceOfType(value)||Nullable.GetUnderlyingType(type)?.IsInstanceOfType(value)==true?value:Copy(value,type);
    }
    // 違いを全部見せるために、文字の途中を省かない形で断る。
    private static void AssertNone(string differences)=>Assert.True(differences.Length==0,differences);
}
