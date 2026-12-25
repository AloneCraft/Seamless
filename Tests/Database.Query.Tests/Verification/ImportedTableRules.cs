using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>
/// 取り込みが作る既定値・検査制約・計算列・トリガーの条件の C# が、SQL と同じ答えになることと、
/// その C# から同じ意味の SQL へ戻せることを確かめる。NULL は「不明」として扱う(検査は通す、トリガーは選ばない)。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class ImportedTableRules(ITestOutputHelper output){
    private const string TextOrder="SQL_Latin1_General_CP1_CI_AS";
    private const string BinaryOrder="Latin1_General_100_BIN2";
    private const string ReadOnlyConnection="SEAMLESS_SQLSERVER_TEST_CONNECTION";
    private static readonly string[] sampleDatabases=["AdventureWorks2016","AdventureWorks2016_EXT","Northwind","pubs","TPC_C","WideWorldImporters","WideWorldImportersDW"];

    /// <summary>手で書いた C# の条件を読む試験の行。</summary>
    public readonly record struct HandWritten(int? A,int? B,int C,string? S,string T,DateOnly? D,DateOnly E,DateTime? W){
        [Collation(TextOrder)]public string? S{get;init;}=S;
        [Collation(TextOrder)]public string T{get;init;}=T;
        [Collation(BinaryOrder)]public string V{get;init;}="i";
    }

    /// <summary>制約の意味を比べるための行。元の列を、値の種類ごとの入れ物へ割り当てる。</summary>
    public readonly record struct Cells(string? T0,string? T1,DateOnly? D0,DateOnly? D1,DateTime? W0,DateTime? W1,decimal? N0,decimal? N1,decimal? N2,decimal? N3){
        [Collation(TextOrder)]public string? T0{get;init;}=T0;
        [Collation(TextOrder)]public string? T1{get;init;}=T1;
    }

    /// <summary>2つの検査制約が、NULL を含むどの境界の値でも同じ行を通すか。upper や IS NULL の有無のような、書き方だけの違いを許す。</summary>
    internal static bool SameCheck(TableCatalog table,string before,string after){
        if(SqlServerConstraintExpression.Parse(before,check:true) is not{} first||SqlServerConstraintExpression.Parse(after,check:true) is not{} second){return before==after;}
        if(first.ToSql()==second.ToSql()){return true;}
        var used=Nodes(first).Where(static node=>node.Operation==SqlConstraintOperation.Column).Select(static node=>node.Column!).Distinct().Select(name=>table.Columns.Single(column=>column.Name==name)).ToArray();
        var slots=new Dictionary<string,ColumnCatalog>(StringComparer.Ordinal);
        foreach(var column in used){
            if(column.Type.Kind==DatabaseTypeKind.String&&!TextOrder.Equals(column.Type.Collation,StringComparison.Ordinal)){return false;}
            var prefix=column.Type.Kind switch{DatabaseTypeKind.String=>"T",DatabaseTypeKind.Date=>"D",DatabaseTypeKind.DateTime=>"W",_=>"N"};
            slots.Add(prefix+slots.Keys.Count(slot=>slot[0]==prefix[0]),column);
        }
        var names=slots.ToDictionary(static slot=>slot.Value.Name,static slot=>slot.Key,StringComparer.Ordinal);
        if(Nodes(second).Any(node=>node.Operation==SqlConstraintOperation.Column&&!names.ContainsKey(node.Column!))){return false;}
        var left=Bind(typeof(Cells),Rename(first));
        var right=Bind(typeof(Cells),Rename(second));
        return Boundaries(slots.Values.Select(column=>Values(column,first).Where(static value=>value is not string text||text.All(char.IsAscii)).ToArray()).ToArray()).All(values=>{
            object row=new Cells();
            foreach(var (slot,value) in slots.Keys.Zip(values)){
                var property=typeof(Cells).GetProperty(slot)!;
                property.SetValue(row,Convert(value,property.PropertyType));
            }
            return (left(row)??true)==(right(row)??true);
        });

        SqlServerConstraintExpression Rename(SqlServerConstraintExpression node)=>node with{
            Left=node.Left is{} l?Rename(l):null,Right=node.Right is{} r?Rename(r):null,Alternative=node.Alternative is{} a?Rename(a):null,
            Column=node.Column is{} name?names[name]:null};
    }

    [Fact]
    public void RandomChecksKeepSqlAnswersAndReturnToSql(){
        var random=new Random(20261224);
        var columns=RandomColumns();
        var checks=Enumerable.Range(0,250).Select(index=>new CheckConstraintCatalog("CK_"+index,RandomSql(random,columns,3,integersOnly:false),false)).ToArray();
        var table=new TableCatalog("Items",columns,new("PK_Items",[new("Id",false)]),checkConstraints:checks){
            SecondaryIndexes=[new("IX_Items_F","F"),new("IX_Items_G","G")]
        };
        var generated=Generate("RandomChecks",[table]);
        var context=new AssemblyLoadContext(nameof(RandomChecksKeepSqlAnswersAndReturnToSql),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var row=assembly.GetType("RandomChecks.Tables.dbo.Items",true)!;
            var restored=RestoredTable(assembly,generated,"dbo","Items");
            var rows=Rows(columns,random,150).Select(values=>Create(row,columns,values)).ToArray();
            var rules=assembly.GetType("RandomChecks.TableRules.dbo.Items",true)!.GetNestedType("Check",BindingFlags.NonPublic)!;
            foreach(var check in checks){
                var rule=rules.GetMethod(check.Name)??throw new InvalidOperationException("C# の検査が無い: "+check.Definition);
                var original=Bind(row,SqlServerConstraintExpression.Parse(check.Definition,check:true)!);
                var definition=Assert.Single(restored.CheckConstraints,item=>item.Name==check.Name).Definition;
                var returned=Bind(row,SqlServerConstraintExpression.Parse(definition,check:true)!);
                foreach(var item in rows){
                    var expected=original(item)!=false;
                    Assert.True(expected==(bool)rule.Invoke(null,[item])!,$"{check.Definition}\n{item}\nC# の答えが SQL と違う");
                    Assert.True(returned(item)!=false==expected,$"{check.Definition}\n{definition}\n{item}\n戻した SQL の答えが違う");
                }
            }
        }finally{context.Unload();}
    }

    // MySQL の照合順序。後ろの空白と、形の違う引用符を区別する。
    [Theory,InlineData("Latin1_General_100_CI_AI_NOPAD",true),InlineData("Latin1_General_100_CI_AI_NOPAD",false),InlineData("Latin1_General_100_CS_AS_KS_WS_NOPAD",true)]
    public void QuotesAndTrailingSpacesAreKeptApart(string order,bool isDefault){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var text=new ColumnCatalog(1,"T",new(DatabaseTypeKind.String,false,40,SqlTypeName:"nvarchar"){Collation=order},false);
        string[] conditions=["[T]<>N'\"'","[T]=N'a '","[T]=N'A'"];
        var table=new TableCatalog("Items",[id,text],new("PK_Items",[new("Id",false)]),checkConstraints:[..conditions.Select(static (sql,index)=>new CheckConstraintCatalog("CK_"+index,"("+sql+")",false))]);
        var view=new ViewCatalog("Quoted",[id],null,"CREATE VIEW dbo.Quoted AS SELECT Id FROM dbo.Items WHERE T=N'\"' OR T>N'a ';");
        var generated=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.Generate(new DatabaseCatalog("Quotes",[new("dbo",[table],views:[view])],isDefault?order:TextOrder),new ViewImportOptions(new SqlServerViewTranslator()));
        Assert.Empty(generated.Compatibility);
        // 比べ方は1か所に書き、どの条件もそれを使う。
        Assert.Contains(isDefault?"TextRules.Compare(":$"TextRules.{order}.Compare(",string.Concat(generated.Files.Select(static file=>file.Content)),StringComparison.Ordinal);
        var context=new AssemblyLoadContext(nameof(QuotesAndTrailingSpacesAreKeptApart),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var row=assembly.GetType("Quotes.Tables.dbo.Items",true)!;
            var restored=RestoredTable(assembly,generated,"dbo","Items");
            var rules=assembly.GetType("Quotes.TableRules.dbo.Items",true)!.GetNestedType("Check",BindingFlags.NonPublic)!;
            var collation=global::Seamless.Database.SqlServer.Functions.SqlCollation.Get(order);
            string[] values=["\"","“","”","'","’","a","a ","A","á","","“a"];
            Func<string,bool>[] answers=[value=>collation.Compare(value,"\"")!=0,value=>collation.Compare(value,"a ")==0,value=>collation.Compare(value,"A")==0];
            Assert.True(answers[0]("“"));
            Assert.False(answers[1]("a"));
            for(var index=0;index<conditions.Length;index++){
                var rule=rules.GetMethod("CK_"+index)??throw new InvalidOperationException("C# の検査が無い: "+conditions[index]);
                foreach(var value in values){Assert.True(answers[index](value)==(bool)rule.Invoke(null,[Create(row,[id,text],new Dictionary<string,object?>{["Id"]=1,["T"]=value})])!,conditions[index]+" / "+value);}
                Assert.True(SqlServerConstraintExpression.Parse(Assert.Single(restored.CheckConstraints,item=>item.Name=="CK_"+index).Definition,check:true)!.ToSql()==SqlServerConstraintExpression.Parse("("+conditions[index]+")",check:true)!.ToSql(),conditions[index]);
            }
        }finally{context.Unload();}
        var snapshot=NativeCompilationSnapshot.Create("quotes",generated.Files.Select(static file=>new NativeSourceFile(file.RelativePath,file.Content)));
        var analysis=new NativeDatabaseCompiler().Analyze(snapshot,generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics);
        Assert.Contains(analysis.Database.Queries,static query=>query.Name=="Quoted");
    }

    [Fact]
    public void RandomTriggerFiltersKeepSqlAnswersAndReturnToSql(){
        var random=new Random(7);
        var columns=RandomColumns().Where(static column=>column.Name is "Id" or "A" or "B" or "C1").ToArray();
        var filters=Enumerable.Range(0,40).Select(_=>RandomSql(random,columns,2,integersOnly:true)).ToArray();
        var id=columns[0];
        var targets=filters.Select((_,index)=>new TableCatalog("T"+index,[id],new("PK_T"+index,[new("Id",false)]))).ToArray();
        var triggers=filters.Select((filter,index)=>{
            var sql=$"CREATE TRIGGER dbo.TR_{index} ON dbo.Items AFTER INSERT AS INSERT dbo.T{index}(Id) SELECT inserted.Id FROM inserted WHERE {filter};";
            return new TriggerCatalog("TR_"+index,sql,false,false){Program=SqlServerTriggerProgram.Parse("dbo","Items","TR_"+index,false,sql)};
        }).ToArray();
        var table=new TableCatalog("Items",columns,new("PK_Items",[new("Id",false)]),triggers:triggers);
        var generated=Generate("RandomTriggers",[table,..targets]);
        var context=new AssemblyLoadContext(nameof(RandomTriggerFiltersKeepSqlAnswersAndReturnToSql),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var row=assembly.GetType("RandomTriggers.Tables.dbo.Items",true)!;
            var source=Assert.Single(generated.Files,static file=>file.RelativePath=="TableRules/dbo/Items.cs").Content;
            Assert.Equal(filters.Length,source.Split("var matching=").Length-1);
            var tree=CSharpSyntaxTree.ParseText(source);
            var restored=RestoredTable(assembly,generated,"dbo","Items");
            var rows=Rows(columns,random,60).Select(values=>Create(row,columns,values)).ToArray();
            var probe=CSharpCompilation(generated,tree);
            for(var index=0;index<filters.Length;index++){
                var original=Bind(row,SqlServerConstraintExpression.Parse(filters[index],check:true)!);
                var sql=Assert.Single(restored.Triggers,item=>item.Name=="TR_"+index).Definition;
                var where=sql[(sql.IndexOf("WHERE",StringComparison.OrdinalIgnoreCase)+5)..].Trim().TrimEnd(';').Replace("[inserted].","",StringComparison.OrdinalIgnoreCase).Replace("inserted.","",StringComparison.OrdinalIgnoreCase);
                if(where.EndsWith("END",StringComparison.OrdinalIgnoreCase)){where=where[..^3].Trim().TrimEnd(';');}
                var returned=Bind(row,SqlServerConstraintExpression.Parse(where,check:true)??throw new InvalidOperationException(sql));
                foreach(var item in rows){
                    Assert.True(returned(item)==true==(original(item)==true),$"{filters[index]}\n{where}\n{item}");
                }
                var filter=probe(index);
                foreach(var item in rows){
                    Assert.True((original(item)==true)==(bool)filter.DynamicInvoke(item)!,$"{filters[index]}\n{item}");
                }
            }

            Func<int,Delegate> CSharpCompilation(GeneratedDatabase database,SyntaxTree rules){
                // トリガーの条件だけを取り出し、同じ式を呼べる形にして組み立てる。
                var conditions=rules.GetRoot().DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Where(static lambda=>lambda.Parameter.Identifier.ValueText=="row").ToArray();
                Assert.Equal(filters.Length,conditions.Length);
                var code="public static class Filters{"+string.Concat(conditions.Select((lambda,index)=>
                    $"public static bool F{index}(global::RandomTriggers.Tables.dbo.Items row)=>{lambda.Body};"))+"}";
                var second=TranslatedViewImport.Compile(filterContext.Value,database with{Files=[..database.Files,new("Filters.cs",code)]});
                var names=conditions.Select((lambda,index)=>(Name:lambda.Ancestors().OfType<MethodDeclarationSyntax>().First().Identifier.ValueText,Index:index)).ToDictionary(static pair=>pair.Name,static pair=>pair.Index);
                var copy=second.GetType("RandomTriggers.Tables.dbo.Items",true)!;
                return index=>{
                    var method=second.GetType("Filters",true)!.GetMethod("F"+names["TR_"+index])!;
                    return (object item)=>(bool)method.Invoke(null,[Copy(item,row,copy,columns)])!;
                };
            }
        }finally{
            context.Unload();
            if(filterContext.IsValueCreated){filterContext.Value.Unload();}
        }
    }
    private readonly Lazy<AssemblyLoadContext> filterContext=new(static()=>new AssemblyLoadContext("Filters",isCollectible:true));

    [Theory,InlineData(true),InlineData(false)]
    public void HandWrittenConditionsAreReadWithTheSameAnswer(bool unknown){
        var random=new Random(unknown?11:12);
        string[] written=[
            "row.A==null||row.A>=1","row.A is null||row.A>=1&&row.A<=3","row.A!=null&&row.A.Value==1","row.A>=1","!(row.A>=1)","!(row.A==1&&row.B==2)","row.A==row.B","row.A!=row.B",
            "row.S==null||string.Compare(row.S.TrimEnd(' '),\"F\",TextRules.Culture,TextRules.Options)==0","string.Compare(row.S?.TrimEnd(' '),\"F\",TextRules.Culture,TextRules.Options)!=0",
            "row.D==null||row.D<=DateOnly.FromDateTime(DateTime.Now.AddYears(-18))","row.D!=null&&row.D.Value.ToDateTime(TimeOnly.MinValue)<DateTime.Now","row.W<=DateTime.Now.AddDays(1)",
            "row.E>=new DateOnly(1930,1,1)&&DateTime.Now>=row.E.ToDateTime(TimeOnly.MinValue)",
            "string.CompareOrdinal(row.V.ToUpper(System.Globalization.CultureInfo.GetCultureInfo(\"en-US\")).TrimEnd(' '),\"I\")==0",
            ..Enumerable.Range(0,600).Select(_=>RandomCSharp(random,3))];
        var source="""
            using System;
            public static class TextRules{
                public static readonly System.Globalization.CultureInfo Culture=System.Globalization.CultureInfo.GetCultureInfo("en-US");
                public const System.Globalization.CompareOptions Options=System.Globalization.CompareOptions.IgnoreCase|System.Globalization.CompareOptions.IgnoreKanaType|System.Globalization.CompareOptions.IgnoreWidth;
            }
            public static class Written{
            """+string.Concat(written.Select((text,index)=>$"public static bool M{index}(global::Database.Verification.Tests.ImportedTableRules.HandWritten row)=>{text};\n"))+"}";
        var (compilation,assembly,context)=CompileSource(source,"HandWritten"+unknown);
        try{
            var tree=compilation.SyntaxTrees.Single();
            var model=compilation.GetSemanticModel(tree);
            var native=new NativeTable("dbo","Items","Items",[new("A","int",true),new("B","int",true),new("C","int",false),
                new("S","string",true){SourceCollation=TextOrder},new("T","string",false){SourceCollation=TextOrder},
                new("D","System.DateOnly",true),new("E","System.DateOnly",false),new("W","System.DateTime",true),new("V","string",false){SourceCollation=BinaryOrder}],["C"]);
            var rows=HandWrittenRows();
            var read=0;
            foreach(var method in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()){
                var expression=PublishedTableRule.Condition(model.GetOperation(Body(method))!,native,unknown);
                if(expression is null){continue;}
                read++;
                var sql=expression.ToSql();
                var bound=Bind(typeof(HandWritten),SqlServerConstraintExpression.Parse(sql,check:true)??throw new InvalidOperationException(sql));
                var call=assembly.GetType("Written",true)!.GetMethod(method.Identifier.ValueText)!.CreateDelegate<Func<HandWritten,bool>>();
                foreach(var row in rows){
                    // 読めた式は、どの行でも例外にならず、不明を unknown とみなした SQL と同じ答えになる。
                    Assert.True(call(row)==(bound(row)??unknown),$"{Body(method)}\n{sql}\n{row}");
                }
            }
            output.WriteLine($"{read}/{written.Length} 件を SQL へ読み替えた");
            Assert.True(read>written.Length/3);
        }finally{context.Unload();}
    }

    [Fact]
    public void ConditionsWithADifferentMeaningInSqlAreRefused(){
        string[] refused=[
            // 後ろの空白を取らない、比べ方が違う、実行する PC の設定で比べる、先に NULL を確かめない。
            "string.Compare(row.T,\"F\",TextRules.Culture,TextRules.Options)==0","string.Compare(row.T.TrimEnd(' '),\"F \",TextRules.Culture,TextRules.Options)==0",
            "string.Compare(row.T.TrimEnd(' '),\"F\",TextRules.Culture,System.Globalization.CompareOptions.None)==0","string.Compare(row.T.TrimEnd(' '),\"F\")==0","row.T==\"F\"",
            "string.CompareOrdinal(row.T.TrimEnd(' '),\"F\")==0","string.Compare(row.S!.TrimEnd(' '),\"F\",TextRules.Culture,TextRules.Options)==0",
            "row.D.Value.ToDateTime(TimeOnly.MinValue)<DateTime.Now",
            // 列の照合順序と違う文化の大文字。
            "string.CompareOrdinal(row.V.ToUpper(System.Globalization.CultureInfo.GetCultureInfo(\"tr-TR\")).TrimEnd(' '),\"I\")==0",
            "string.Compare(row.T.ToUpper(System.Globalization.CultureInfo.GetCultureInfo(\"tr-TR\")).TrimEnd(' '),\"I\",TextRules.Culture,TextRules.Options)==0",
            // 時刻を切り捨てた日付との < と >= は、時刻のまま比べる SQL と答えが違う。
            "row.E<DateOnly.FromDateTime(DateTime.Now)","row.E>=DateOnly.FromDateTime(DateTime.Now)","row.W<=DateTime.UtcNow","row.W<=DateTime.Now.AddDays(1.5)","row.W<=DateTime.Now.AddHours(1)"];
        var source="""
            using System;
            public static class TextRules{
                public static readonly System.Globalization.CultureInfo Culture=System.Globalization.CultureInfo.GetCultureInfo("en-US");
                public const System.Globalization.CompareOptions Options=System.Globalization.CompareOptions.IgnoreCase|System.Globalization.CompareOptions.IgnoreKanaType|System.Globalization.CompareOptions.IgnoreWidth;
            }
            public static class Written{
            """+string.Concat(refused.Select((text,index)=>$"public static bool M{index}(global::Database.Verification.Tests.ImportedTableRules.HandWritten row)=>{text};\n"))+"}";
        var (compilation,_,context)=CompileSource(source,nameof(ConditionsWithADifferentMeaningInSqlAreRefused));
        context.Unload();
        var tree=compilation.SyntaxTrees.Single();
        var native=new NativeTable("dbo","Items","Items",[new("S","string",true){SourceCollation=TextOrder},new("T","string",false){SourceCollation=TextOrder},
            new("D","System.DateOnly",true),new("E","System.DateOnly",false),new("W","System.DateTime",true),new("V","string",false){SourceCollation=BinaryOrder}],["E"]);
        foreach(var method in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()){
            Assert.True(PublishedTableRule.Condition(compilation.GetSemanticModel(tree).GetOperation(Body(method))!,native,unknown:true) is null,Body(method).ToString());
        }
    }

    [Fact]
    public void DefaultsUseOrdinaryDotNetValuesAndKeepTheSqlClock(){
        ColumnCatalog Id()=>new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        ColumnCatalog Clock(int ordinal,string name,string type,string value)=>new(ordinal,name,new(DatabaseTypeKind.DateTime,false,Scale:type=="datetime2"?7:null,SqlTypeName:type),false,value);
        TableCatalog Table(string name,params ColumnCatalog[] columns)=>new(name,[Id(),..columns],new("PK_"+name,[new("Id",false)]));
        var generated=Generate("PlainDefaults",[
            Table("Old",new ColumnCatalog(1,"Token",new(DatabaseTypeKind.Guid,false,SqlTypeName:"uniqueidentifier"),false,"(newid())"),Clock(2,"Made","datetime","(getdate())")),
            Table("New",Clock(1,"Made","datetime2","(sysdatetime())")),
            Table("Utc",Clock(1,"Made","datetime2","(sysutcdatetime())")),
            Table("OldUtc",Clock(1,"Made","datetime","(getutcdate())")),
            // 時計を2つ以上読む表は、文の時刻を分け合う。
            // 列の型から元の関数が決まらない組(Mixed)は、C# の規則にせず、元の定義のまま持つ。
            Table("Items",Clock(1,"Old","datetime","(getdate())"),Clock(2,"New","datetime2","(sysdatetime())"),Clock(3,"Utc","datetime2","(sysutcdatetime())"),Clock(4,"Mixed","datetime2","(getdate())"),Clock(5,"OldUtc","datetime","(getutcdate())"))]);
        string Rules(string table)=>Assert.Single(generated.Files,file=>file.RelativePath=="TableRules/dbo/"+table+".cs").Content;
        Assert.Contains("Token=>global::System.Guid.NewGuid();",Rules("Old"),StringComparison.Ordinal);
        Assert.Contains("Made=>global::System.DateTime.Now;",Rules("Old"),StringComparison.Ordinal);
        Assert.Contains("Made=>global::System.DateTime.Now;",Rules("New"),StringComparison.Ordinal);
        Assert.Contains("Made=>global::System.DateTime.UtcNow;",Rules("Utc"),StringComparison.Ordinal);
        Assert.Contains("Made=>global::System.DateTime.UtcNow;",Rules("OldUtc"),StringComparison.Ordinal);
        var shared=Rules("Items");
        foreach(var (name,function) in new[]{("Old","GetDate"),("New","SysDateTime"),("Utc","SysUtcDateTime"),("OldUtc","GetUtcDate")}){
            Assert.Contains($"{name}=>global::Seamless.Database.SqlServer.Functions.DateAndTimeFunctions.{function}(global::Seamless.Database.SqlServer.Functions.SqlSession.ForCurrentStatement());",shared,StringComparison.Ordinal);
        }
        Assert.DoesNotContain("Mixed",shared,StringComparison.Ordinal);
        Assert.Contains(generated.Compatibility,static issue=>issue.Code=="SQL_DEFAULT_WRITE_PATH"&&issue.Column=="Mixed");
        var context=new AssemblyLoadContext(nameof(DefaultsUseOrdinaryDotNetValuesAndKeepTheSqlClock),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            string[] Defaults(string table)=>[..RestoredTable(assembly,generated,"dbo",table).Columns.Skip(1).Select(static column=>column.DefaultDefinition!)];
            Assert.Equal(["newid()","getdate()"],Defaults("Old"));
            Assert.Equal(["sysdatetime()"],Defaults("New"));
            Assert.Equal(["sysutcdatetime()"],Defaults("Utc"));
            Assert.Equal(["getutcdate()"],Defaults("OldUtc"));
            Assert.Equal(["getdate()","sysdatetime()","sysutcdatetime()","getdate()","getutcdate()"],Defaults("Items"));
        }finally{context.Unload();}
    }

    [Fact]
    public void RulesPublishedInTheOldFormAreStillRead(){
        // 前に取り込んで保存した C# は、組み立て直しや SQL への書き出しで、この形のまま読む。
        const string functions="global::Seamless.Database.SqlServer.Functions.";
        const string text=functions+"SqlCollation.Get(\"SQL_Latin1_General_CP1_CI_AS\")";
        string Equal(string value)=>$"{functions}SqlCompare.Equal({functions}SqlCompare.CompareCheckText(row.S,{functions}SqlCompare.CheckAsciiLiteral(\"{value}\"),{text},true,false))";
        (string Code,string Sql)[] old=[
            ($"(({Equal("F")}|{Equal("M")})!=false)","(upper([S])='F' OR upper([S])='M')"),
            ($"({functions}SqlLike.IsUnicodeMatch(row.S,{functions}SqlCompare.CheckAsciiLiteral(\"[A-Z]\"),{text})!=false)","[S] LIKE '[A-Z]'"),
            ($"({functions}SqlCompare.LessOrEqual({functions}SqlCompare.Compare<global::System.DateTime>({functions}SqlTemporal.FromDateOnly(row.D),{functions}SqlTemporal.FromDateOnly(new global::System.DateOnly(1996,7,1))))!=false)","[D]<='1996-07-01'")];
        var source="public static class Written{\n"+string.Concat(old.Select((item,index)=>$"public static bool M{index}(global::Database.Verification.Tests.ImportedTableRules.HandWritten row)=>{item.Code};\n"))+"}";
        var (compilation,_,context)=CompileSource(source,"OldForm");
        try{
            var tree=compilation.SyntaxTrees.Single();
            var model=compilation.GetSemanticModel(tree);
            var native=new NativeTable("dbo","Items","Items",[new("S","string",true){SourceCollation=TextOrder},new("D","System.DateOnly",true)],["C"]);
            foreach(var (method,item) in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Zip(old)){
                Assert.Equal(SqlServerConstraintExpression.Parse(item.Sql,check:true)!.ToSql(),PublishedTableRule.Condition(model.GetOperation(Body(method))!,native,unknown:true)?.ToSql());
            }
        }finally{context.Unload();}
    }

    [Fact]
    public void ClockChecksAcceptARowStampedJustBefore(){
        // datetime の値は約3.33ミリ秒刻みに丸める。検査の時計も同じ刻みにしないと、入れた直後の時刻が「未来」に見える。
        var generated=Generate("ClockChecks",[new("Items",[
            new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"Made",new(DatabaseTypeKind.DateTime,false,SqlTypeName:"datetime"),false,"(getdate())")],
            new("PK_Items",[new("Id",false)]),checkConstraints:[
                new("CK_Items_Made","([Made]<=getdate())",false),
                // C# の名前にできない検査は、式から実行時に組み立てる。
                new("CK Items Made","([Made]<=getdate())",false)])]);
        const string probe="""
            public static class Probe{
                public static void Run(){
                    using var db=new ClockChecks.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    for(var id=0;id<5000;id++){
                        db.dbo.Items.Insert(new(new(id),new global::System.Data.SqlTypes.SqlDateTime(global::System.DateTime.Now).Value));
                    }
                }
            }
            """;
        var context=new AssemblyLoadContext(nameof(ClockChecksAcceptARowStampedJustBefore),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("Probe.cs",probe)]});
            assembly.GetType("Probe",true)!.GetMethod("Run")!.CreateDelegate<Action>()();
            Assert.Contains("[Made]<=getdate()",Assert.Single(RestoredTable(assembly,generated,"dbo","Items").CheckConstraints,static check=>check.Name=="CK_Items_Made").Definition,StringComparison.Ordinal);
        }finally{context.Unload();}
    }

    [Theory,InlineData("Chinese_PRC_CI_AS"),InlineData("Turkish_CI_AS"),InlineData("SQL_Latin1_General_CP850_BIN"),InlineData(TextOrder),InlineData(BinaryOrder)]
    public void TextChecksDoNotNeedAReadableDatabaseCollation(string collation){
        var generated=CSharpDatabaseGenerator.Generate(new("TextDefault",[new("dbo",[new("Items",[
            new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"T",new(DatabaseTypeKind.String,true,40,SqlTypeName:"nvarchar",Collation:TextOrder),false),
            new(2,"B",new(DatabaseTypeKind.String,true,40,SqlTypeName:"nvarchar",Collation:BinaryOrder),false)],
            new("PK_Items",[new("Id",false)]),checkConstraints:[new("CK_T","([T]='F')",false),new("CK_B","([B]='F')",false)])])],collation),
            new ViewImportOptions(new SqlServerViewTranslator()));
        var context=new AssemblyLoadContext(nameof(TextChecksDoNotNeedAReadableDatabaseCollation),isCollectible:true);
        try{
            var checks=RestoredTable(TranslatedViewImport.Compile(context,generated),generated,"dbo","Items").CheckConstraints;
            Assert.Equal(["[B]=N'F'","[T]=N'F'"],checks.Select(static check=>check.Definition.Replace("(","",StringComparison.Ordinal).Replace(")","",StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        }finally{context.Unload();}
    }

    /// <summary>SQL Server にある見本の DB の、すべての既定値・検査・計算列。表は読むだけで、判定は一時表で行う。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task SampleDatabaseRulesMatchSqlServer(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ReadOnlyConnection)){InitialCatalog="tempdb"};
        await using var connection=new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        var failures=new List<string>();
        foreach(var name in sampleDatabases){
            await using(var find=new SqlCommand("SELECT DB_ID(@name)",connection)){
                find.Parameters.AddWithValue("@name",name);
                if(await find.ExecuteScalarAsync() is null or DBNull){output.WriteLine(name+" は無い");continue;}
            }
            var source=new SqlConnectionStringBuilder(settings.ConnectionString){InitialCatalog=name};
            var catalog=await new SqlServerCatalogReader(source.ConnectionString,analyzeRoutines:false).ReadAsync();
            var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()));
            var context=new AssemblyLoadContext(name,isCollectible:true);
            try{
                var assembly=TranslatedViewImport.Compile(context,generated);
                var restored=Restored(assembly,generated);
                var (checks,defaults,computed,answers)=(0,0,0,0);
                foreach(var schema in catalog.Schemas){
                    foreach(var table in schema.Tables){
                        var target=restored.Schemas.Single(item=>item.Name==schema.Name).Tables.Single(item=>item.Name==table.Name);
                        foreach(var column in table.Columns){
                            var returned=target.Columns.Single(item=>item.Name==column.Name);
                            if(column.DefaultDefinition is{} definition){
                                defaults++;
                                var expected=(column.DefaultExpression??SqlServerConstraintExpression.Parse(definition,check:false))?.ToSql()??definition;
                                if(returned.DefaultDefinition!=expected&&!await SameValue(column.Type,definition,returned.DefaultDefinition!)){failures.Add($"{name}.{schema.Name}.{table.Name}.{column.Name}: {definition} → {returned.DefaultDefinition}");}
                            }
                            if(column.ComputedDefinition is{} computedSql&&SqlServerConstraintExpression.ParseComputed(computedSql) is{} formula){
                                computed++;
                                if(formula.ToSql()!=(returned.ComputedExpression?.ToSql()??returned.ComputedDefinition)){failures.Add($"{name}.{schema.Name}.{table.Name}.{column.Name}: {computedSql} → {returned.ComputedExpression?.ToSql()??returned.ComputedDefinition}");}
                            }
                        }
                        var path=generated.Tables.Single(item=>item.SourceSchema==schema.Name&&item.SourceTable==table.Name).ObjectName.Replace("@","",StringComparison.Ordinal);
                        var rules=assembly.GetType($"{generated.TypeNamespace}.TableRules.{path}");
                        var row=assembly.GetType($"{generated.TypeNamespace}.Tables.{path}",true)!;
                        foreach(var check in table.CheckConstraints){
                            var returned=target.CheckConstraints.Single(item=>item.Name==check.Name);
                            if(rules?.GetNestedType("Check",BindingFlags.NonPublic)?.GetMethod(check.Name) is not{} rule){continue;}
                            checks++;
                            answers+=await Compare(table,check,returned.Definition,row,rule);
                        }
                    }
                }
                output.WriteLine($"{name}: 既定値 {defaults}、C# の検査 {checks}、計算列 {computed}、SQL Server と比べた行 {answers}");
            }finally{context.Unload();}

            async Task<int> Compare(TableCatalog table,CheckConstraintCatalog check,string returned,Type row,MethodInfo rule){
                var expression=check.Expression??SqlServerConstraintExpression.Parse(check.Definition,check:true)!;
                var used=Nodes(expression).Where(static node=>node.Operation==SqlConstraintOperation.Column).Select(static node=>node.Column!).Distinct().Select(column=>table.Columns.Single(item=>item.Name==column)).ToArray();
                var names=string.Join(",",used.Select(static column=>"["+column.Name+"]"));
                await Execute("IF OBJECT_ID('tempdb..#rows') IS NOT NULL DROP TABLE #rows;CREATE TABLE #rows(RowNumber int,"+string.Join(",",used.Select(static column=>
                    $"[{column.Name}] {SqlServerSchemaScript.TypeText(column.Type)}{(column.Type.Collation is{} collation?" COLLATE "+collation:"")} NULL"))+")");
                var rows=Boundaries(used.Select(column=>Values(column,expression)).ToArray());
                for(var index=0;index<rows.Count;index++){
                    await using var insert=new SqlCommand($"INSERT #rows(RowNumber,{names}) VALUES({index},{string.Join(",",used.Select(static (_,position)=>"@p"+position))})",connection);
                    for(var position=0;position<used.Length;position++){
                        var parameter=insert.Parameters.AddWithValue("@p"+position,rows[index][position] switch{null=>DBNull.Value,DateOnly date=>date.ToDateTime(TimeOnly.MinValue),var value=>value});
                        if(rows[index][position] is DateTime){parameter.SqlDbType=System.Data.SqlDbType.DateTime2;}
                        if(rows[index][position] is null){parameter.SqlDbType=System.Data.SqlDbType.NVarChar;}
                    }
                    await insert.ExecuteNonQueryAsync();
                }
                await using var command=new SqlCommand($"SELECT RowNumber,CASE WHEN NOT({check.Definition}) THEN 0 ELSE 1 END,CASE WHEN NOT({returned}) THEN 0 ELSE 1 END,{names} FROM #rows ORDER BY RowNumber",connection);
                await using var reader=await command.ExecuteReaderAsync();
                while(await reader.ReadAsync()){
                    var values=rows[reader.GetInt32(0)].ToArray();
                    // nchar の後ろの空白など、SQL Server が入れた値をそのまま C# の行へ渡す。
                    for(var position=0;position<used.Length;position++){
                        if(!reader.IsDBNull(position+3)&&values[position] is string or DateTime or decimal){values[position]=reader.GetValue(position+3);}
                    }
                    var expected=reader.GetInt32(1)==1;
                    var written=(bool)rule.Invoke(null,[Create(row,table.Columns,used.Zip(values).ToDictionary(static pair=>pair.First.Name,static pair=>pair.Second))])!;
                    if(written!=expected||reader.GetInt32(2)==1!=expected){
                        failures.Add($"{name}.{table.Name}.{check.Name} [{string.Join("|",values.Select(static value=>value??"NULL"))}] SQL={expected} C#={written} 戻した SQL={reader.GetInt32(2)==1} {check.Definition} → {returned}");
                    }
                }
                return rows.Count;
            }
        }
        Assert.True(failures.Count==0,string.Join("\n",failures.Take(40)));

        async Task Execute(string sql){
            await using var command=new SqlCommand(sql,connection);
            await command.ExecuteNonQueryAsync();
        }
        async Task<bool> SameValue(DatabaseType type,string first,string second){
            await using var command=new SqlCommand($"SELECT CASE WHEN CONVERT({SqlServerSchemaScript.TypeText(type)},{first})=CONVERT({SqlServerSchemaScript.TypeText(type)},{second}) THEN 1 ELSE 0 END",connection);
            return await command.ExecuteScalarAsync() is 1;
        }
    }

    // ---- 値と行 ----
    private static IEnumerable<SqlServerConstraintExpression> Nodes(SqlServerConstraintExpression expression)=>
        new[]{expression.Left,expression.Right,expression.Alternative}.OfType<SqlServerConstraintExpression>().SelectMany(Nodes).Prepend(expression);

    // 検査に出てくる定数の前後と、NULL、大文字小文字、前後の空白、幅の違い、点の無い i。
    private static object?[] Values(ColumnCatalog column,SqlServerConstraintExpression check){
        var values=new List<object?>();
        var type=column.Type;
        var now=DateTime.Today;
        if(type.Kind==DatabaseTypeKind.String){
            foreach(var literal in Nodes(check).Where(static node=>node.Operation==SqlConstraintOperation.String).Select(static node=>node.Literal!).Append("A")){
                values.AddRange([literal,literal.ToLowerInvariant(),literal+" "," "+literal,literal+"x",literal.Replace('I','ı'),literal.Replace('S','ſ'),
                    string.Concat(literal.Select(static letter=>letter is >'!' and <='~'?(char)(letter+0xFEE0):letter))]);
            }
            values.AddRange([""," ","5","Z","z "]);
            values.RemoveAll(value=>value is string text&&text.Length>(type.MaximumLength??int.MaxValue));
        }else if(type.Kind==DatabaseTypeKind.Date){
            foreach(var date in new[]{new DateOnly(1900,1,1),new(1930,1,1),new(1996,7,1),DateOnly.FromDateTime(now),DateOnly.FromDateTime(now.AddYears(-18)),DateOnly.FromDateTime(now.AddDays(1))}){
                values.AddRange([date,date.AddDays(1),date.AddDays(-1)]);
            }
        }else if(type.Kind==DatabaseTypeKind.DateTime){
            values.AddRange([new DateTime(2020,1,1),new DateTime(2020,1,1,0,0,1),new DateTime(2020,1,2)]);
        }else{
            var step=type.Kind==DatabaseTypeKind.Decimal?1m/(decimal)Math.Pow(10,type.Scale??0):1m;
            var numbers=Nodes(check).Select(static node=>node.TryExactDecimal(out var number)?number:(decimal?)null).OfType<decimal>().Append(0m).Append(1m);
            foreach(var number in numbers){values.AddRange([number,number+step,number-step]);}
            if(type.Kind==DatabaseTypeKind.Byte){values.RemoveAll(static value=>value is decimal number&&number is <0 or >255);}
        }
        if(type.IsNullable){values.Add(null);}
        return values.Distinct().ToArray();
    }

    private static List<object?[]> Boundaries(object?[][] columns){
        var rows=new List<object?[]>{Array.Empty<object?>()};
        foreach(var values in columns){rows=rows.SelectMany(row=>values.Select(value=>(object?[])[..row,value])).ToList();}
        if(rows.Count<=400){return rows;}
        var random=new Random(rows.Count);
        return rows.OrderBy(_=>random.Next()).Take(400).ToList();
    }

    private static object Create(Type row,IReadOnlyList<ColumnCatalog> columns,IReadOnlyDictionary<string,object?> values){
        var shape=GeneratedRecordShape.TryCreate(row)!;
        return shape.Create(member=>{
            var property=row.GetProperty(member,BindingFlags.Public|BindingFlags.Instance)!;
            return Convert(values.GetValueOrDefault(DatabaseNames.Of(property)),property.PropertyType);
        });
    }

    private static object? Convert(object? value,Type property){
        var type=Nullable.GetUnderlyingType(property)??property;
        if(value is null){return type.IsValueType&&type==property?Activator.CreateInstance(type):type==typeof(string)?null:null;}
        if(type.IsInstanceOfType(value)){return value;}
        if(global::Seamless.Database.SqlServer.Types.FixedDecimal.IsType(type)){return global::Seamless.Database.SqlServer.Types.FixedDecimal.FromValue(type,value);}
        if(type==typeof(global::Seamless.Database.SqlServer.Types.SmallMoney)){return new global::Seamless.Database.SqlServer.Types.SmallMoney(System.Convert.ToDecimal(value,CultureInfo.InvariantCulture));}
        if(type==typeof(DateOnly)&&value is DateTime date){return DateOnly.FromDateTime(date);}
        return value is string?Activator.CreateInstance(type,[value]):System.Convert.ChangeType(value,type,CultureInfo.InvariantCulture);
    }

    private static object Copy(object item,Type from,Type to,IReadOnlyList<ColumnCatalog> columns)=>
        Create(to,columns,columns.ToDictionary(static column=>column.Name,column=>from.GetProperty(column.Name)!.GetValue(item)));

    /// <summary>SQL の条件を、3つの値(真・偽・不明)のまま計算する。保存時の検査に使っている計算を基準にする。</summary>
    private static Func<object,bool?> Bind(Type row,SqlServerConstraintExpression expression){
        var properties=row.GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(static property=>property.GetIndexParameters().Length==0).ToDictionary(DatabaseNames.Of,StringComparer.Ordinal);
        var bound=(Delegate)typeof(SqlServerImportedTableChecks).GetNestedType("For`1",BindingFlags.NonPublic)!.MakeGenericType(row)
            .GetMethod("Bind",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[expression,properties])!;
        return (Func<object,bool?>)typeof(ImportedTableRules).GetMethod(nameof(Untyped),BindingFlags.NonPublic|BindingFlags.Static)!.MakeGenericMethod(row).Invoke(null,[bound])!;
    }
    private static Func<object,bool?> Untyped<TRow>(Func<TRow,bool?> bound)=>row=>bound((TRow)row);

    // ---- 組み立て ----
    private static ExpressionSyntax Body(MethodDeclarationSyntax method){
        var body=method.ExpressionBody!.Expression;
        while(body is ParenthesizedExpressionSyntax parentheses){body=parentheses.Expression;}
        return body;
    }
    private static GeneratedDatabase Generate(string name,IReadOnlyList<TableCatalog> tables)=>
        CSharpDatabaseGenerator.Generate(new(name,[new("dbo",tables)],TextOrder),new ViewImportOptions(new SqlServerViewTranslator()));

    private static DatabaseCatalog Restored(Assembly assembly,GeneratedDatabase generated){
        var type=assembly.GetType(generated.TypeFullName,true)!;
        return PublishedSqlObjects.BindAuthoredTableRules(type,SeamlessCatalogReader.Read(type).Catalog,CancellationToken.None);
    }
    private static TableCatalog RestoredTable(Assembly assembly,GeneratedDatabase generated,string schema,string table)=>
        Restored(assembly,generated).Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==table);

    private static (CSharpCompilation Compilation,Assembly Assembly,AssemblyLoadContext Context) CompileSource(string source,string name){
        var compilation=global::Test.SourceGenerator.GeneratorTestHelpers.CreateCompilation([("Rules.cs",source)]);
        if(!compilation.References.Any(static reference=>reference.Display?.EndsWith("Database.Query.Tests.dll",StringComparison.OrdinalIgnoreCase)==true)){
            compilation=compilation.AddReferences(MetadataReference.CreateFromFile(typeof(ImportedTableRules).Assembly.Location));
        }
        using var stream=new MemoryStream();
        var result=compilation.Emit(stream);
        Assert.True(result.Success,string.Join("\n",result.Diagnostics.Where(static issue=>issue.Severity==DiagnosticSeverity.Error).Take(20)));
        stream.Position=0;
        var context=new AssemblyLoadContext(name,isCollectible:true);
        return (compilation,context.LoadFromStream(stream),context);
    }

    // ---- でたらめな条件 ----
    private static ColumnCatalog[] RandomColumns(){
        DatabaseType Text(string type,bool nullable,int length)=>new(DatabaseTypeKind.String,nullable,length,SqlTypeName:type,Collation:TextOrder);
        return [
            new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"A",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false),
            new(2,"B",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false),
            new(3,"C1",new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint"),false),
            new(4,"M",SqlServerTypeMapper.Map("smallmoney",true,4,10,4),false),
            new(5,"N",SqlServerTypeMapper.Map("decimal",true,5,8,2),false),
            new(6,"O",SqlServerTypeMapper.Map("decimal",false,5,8,2),false),
            new(7,"S1",Text("nvarchar",true,40),false),
            new(8,"T",Text("nvarchar",false,40),false),
            // 索引のある短い文字列は、固定幅の文字列の型になる。
            new(9,"F",Text("nchar",true,2),false),
            new(10,"G",Text("nvarchar",false,8),false),
            new(11,"D",new(DatabaseTypeKind.Date,true,SqlTypeName:"date"),false),
            new(12,"E",new(DatabaseTypeKind.Date,false,SqlTypeName:"date"),false),
            new(13,"W",new(DatabaseTypeKind.DateTime,true,SqlTypeName:"datetime"),false),
            new(14,"X",new(DatabaseTypeKind.DateTime,false,SqlTypeName:"datetime"),false)];
    }

    private static string RandomSql(Random random,IReadOnlyList<ColumnCatalog> columns,int depth,bool integersOnly){
        // 時計を2回以上読む検査は、今までどおり C# の規則にしないので、1つの条件に1回だけ入れる。
        var clock=false;
        return "("+Condition(depth)+")";

        string Condition(int level){
            if(level>0&&random.Next(4)!=0){
                return "("+string.Join(random.Next(2)==0?" AND ":" OR ",Enumerable.Range(0,random.Next(2,4)).Select(_=>Condition(level-1)))+")";
            }
            var column=columns[random.Next(columns.Count)];
            var name="["+column.Name+"]";
            if(column.Type.IsNullable&&random.Next(4)==0){return name+(random.Next(2)==0?" IS NULL":" IS NOT NULL");}
            string[] all=["=","<>","<","<=",">",">="];
            var symbol=all[random.Next(6)];
            if(column.Type.Kind==DatabaseTypeKind.String){
                var literal=new[]{"'F'","'n/a'","N'IN'","'m '","NULL"}[random.Next(5)];
                var other=random.Next(4)==0?Other(DatabaseTypeKind.String):literal;
                return (random.Next(2)==0?$"upper({name})":name)+(random.Next(2)==0?"=":"<>")+other;
            }
            if(column.Type.Kind is DatabaseTypeKind.Date or DatabaseTypeKind.DateTime){
                var right=Other(column.Type.Kind);
                if(!clock&&random.Next(3)==0){
                    clock=true;
                    right=new[]{"getdate()","dateadd(year,(-18),getdate())","dateadd(day,(1),getdate())"}[random.Next(3)];
                    if(random.Next(2)==0){return right+symbol+name;}
                }else if(column.Type.Kind==DatabaseTypeKind.Date&&random.Next(2)==0){right="'1996-07-01'";}
                return name+symbol+right;
            }
            var number=integersOnly||random.Next(2)==0?$"({random.Next(4)})":new[]{"(1.00)","(-2)","(2.50)","NULL"}[random.Next(4)];
            return name+symbol+(random.Next(3)==0?Other(DatabaseTypeKind.Int32):number);
        }
        string Other(DatabaseTypeKind kind){
            var same=columns.Where(column=>column.Type.Kind==kind||kind==DatabaseTypeKind.Int32&&column.Type.Kind is DatabaseTypeKind.Int16 or DatabaseTypeKind.Decimal&&kind==DatabaseTypeKind.Int32).ToArray();
            return "["+same[random.Next(same.Length)].Name+"]";
        }
    }

    private static IEnumerable<Dictionary<string,object?>> Rows(IReadOnlyList<ColumnCatalog> columns,Random random,int count){
        var today=DateTime.Today;
        for(var index=0;index<count;index++){
            yield return columns.ToDictionary(static column=>column.Name,column=>column.Type.IsNullable&&random.Next(3)==0?null:column.Type.Kind switch{
                DatabaseTypeKind.String=>new object[]{"F","f ","N/A","in","M","m",""," F"}.Where(value=>((string)value).Length<=column.Type.MaximumLength).OrderBy(_=>random.Next()).First(),
                DatabaseTypeKind.Date=>new[]{new(1996,7,1),new(1996,6,30),DateOnly.FromDateTime(today),DateOnly.FromDateTime(today.AddYears(-18)),DateOnly.FromDateTime(today.AddDays(1)),DateOnly.FromDateTime(today.AddDays(2))}[random.Next(6)],
                DatabaseTypeKind.DateTime=>new[]{new DateTime(1996,7,1),today,today.AddDays(3),today.AddYears(-20)}[random.Next(4)],
                DatabaseTypeKind.Decimal=>new[]{0m,1m,2.5m,-2m,3m}[random.Next(5)],
                _=>(object)random.Next(-2,4)
            });
        }
    }

    private static HandWritten[] HandWrittenRows(){
        var today=DateOnly.FromDateTime(DateTime.Today);
        int?[] numbers=[null,0,1,2];
        string?[] texts=[null,"F","f ","x"];
        DateOnly?[] dates=[null,today,today.AddDays(2),new(1930,1,1)];
        return (from a in numbers from b in numbers from c in new[]{0,1,2} from text in texts from date in dates
            select new HandWritten(a,b,c,text,text??"m",date,date??today,date?.ToDateTime(TimeOnly.MinValue))).ToArray();
    }

    private static string RandomCSharp(Random random,int level){
        if(level>0&&random.Next(4)!=0){
            var text="("+string.Join(random.Next(2)==0?"&&":"||",Enumerable.Range(0,random.Next(2,4)).Select(_=>RandomCSharp(random,level-1)))+")";
            return random.Next(4)==0?"!"+text:text;
        }
        string[] symbols=["==","!=","<","<=",">",">="];
        var symbol=symbols[random.Next(6)];
        string[] numbers=["row.A","row.B","row.C","1","2"];
        var equality=symbols[random.Next(2)];
        const string rules=",TextRules.Culture,TextRules.Options)";
        return random.Next(9) switch{
            0=>$"row.{"ABSDW"[random.Next(5)]}{equality}null",
            1=>$"row.{"ABSDW"[random.Next(5)]} is {(random.Next(2)==0?"not ":"")}null",
            2=>$"string.Compare(row.S.TrimEnd(' '),\"f\"{rules}{equality}0",
            3=>$"string.Compare(row.S?.ToUpper(TextRules.Culture).TrimEnd(' '),row.T.TrimEnd(' '){rules}{equality}0",
            4=>$"string.Compare(row.T.TrimEnd(' '),\"M\"{rules}{equality}0",
            5=>$"row.D{new[]{"<=",">"}[random.Next(2)]}DateOnly.FromDateTime(DateTime.Now)",
            6=>$"row.{"DE"[random.Next(2)]}{symbol}row.{"DE"[random.Next(2)]}",
            _=>$"{numbers[random.Next(3)]}{symbol}{numbers[random.Next(5)]}"
        };
    }
}
