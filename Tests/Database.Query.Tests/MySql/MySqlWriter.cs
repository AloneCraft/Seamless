using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests.MySql;

/// <summary>製品をまたぐ試験の C# から、今の MySQL の書き手が何を書けて、何を断るかを一覧にする。MySQL は要らない。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlWriter(ITestOutputHelper output){
    [Fact]public void SupportFunctionBodiesUseOneLineEnding(){
        // 読み戻すときは本文をそのまま比べる。ソースの改行(Windows は CRLF)が本文に入ると、別の環境で書き出した DB を見分けられない。
        foreach(var name in new[]{"like_0900_bin","like_0900_ai_ci","like_0900_as_ci","like_0900_as_cs","like_ja_0900_as_cs","round_double","datetime"}){
            var definition=Seamless.Database.MySql.MySqlSupport.Definition(name);
            Assert.NotNull(definition);
            Assert.DoesNotContain("\r",definition);
        }
    }
    [Fact,Trait("Category","Unit")]
    public void Object(){
        var tables=CrossProductFiles.Tables();
        var cases=CrossProductFiles.Answers().Cases.Where(static item=>item.Refused is null).ToArray();
        var problems=new List<string>();
        (string Name,string Sql)[] written;
        using(var csharp=new CrossProductCSharp([..CrossProductFiles.CSharp().Select(static file=>new GeneratedSourceFile(file.Path,file.Content))],tables)){
            var catalog=PublishedSqlObjects.BindAuthoredTableRules(csharp.DatabaseType,SeamlessCatalogReader.Read(csharp.DatabaseType).Catalog,default);
            written=[..PublishedSqlObjects.ReadObjects(csharp.DatabaseType,catalog,
                [..cases.Where(static item=>item.Kind=="view").Select(static item=>("dbo",item.Name))],[..cases.Where(static item=>item.Kind!="view").Select(static item=>("dbo",item.Name))],
                CancellationToken.None,previewErrors:problems,vendor:SqlVendor.MySql).Select(static item=>(item.Definition.Name,item.Definition.Definition))];
        }
        foreach(var item in written){output.WriteLine($"書ける|{Group(item.Name)}|{item.Name}|{item.Sql.ReplaceLineEndings(" ")}");}
        foreach(var problem in problems){output.WriteLine("断る|"+problem.ReplaceLineEndings(" "));}
        output.WriteLine($"書ける {written.Length}|断る {cases.Length-written.Length}|対象 {cases.Length}|元から変換できない {CrossProductFiles.Answers().Cases.Length-cases.Length}");
        // 書けない物は、必ず名前と理由が出る。黙って落とさない。
        var missing=cases.Select(static item=>item.Name).Except(written.Select(static item=>item.Name));
        Assert.All(missing,name=>Assert.Contains(problems,problem=>problem.Contains(name,StringComparison.Ordinal)));

        string Group(string name)=>cases.Single(item=>item.Name==name) is var item?item.Kind+"/"+item.Group:"";
    }
    [Fact,Trait("Category","Unit")]
    public void Type(){
        var files=CrossProductFiles.CSharp().Select(static file=>new NativeSourceFile(file.Path,file.Content));
        var analysis=new NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("cross-product",files,[typeof(DatabaseCatalog).Assembly.Location]),
            CrossProductFiles.DatabaseName+"."+GeneratedDatabase.ContainerClassName);
        // 目録の無い変換と同じ入口。1つの列でも型を書けなければ、表ごと断る。
        var generated=new VendorSqlGenerator().Generate(analysis.Database with{Queries=[]},SqlVendor.MySql);
        foreach(var statement in generated.Statements){output.WriteLine("書ける|"+statement.ReplaceLineEndings(" "));}
        foreach(var item in generated.Diagnostics){output.WriteLine($"断る|{item.ObjectName}|{item.Message}");}
        Assert.Equal(CrossProductFiles.Tables().Select(static table=>table.Name).Order(StringComparer.Ordinal),analysis.Database.Tables.Select(static table=>table.Name).Order(StringComparer.Ordinal));
        Assert.Equal(analysis.Database.Tables.Length,generated.Statements.Length+generated.Diagnostics.Length);
        // 列の型を1つずつ見る。表の中で最初の1列しか理由が出ないため。
        var writer=SqlWriter.Create(SqlVendor.MySql);
        foreach(var (table,column) in analysis.Database.Tables.SelectMany(static table=>table.Columns.Select(column=>(table,column))).DistinctBy(static item=>(item.column.ClrType,item.column.LogicalMaximumLength))){
            string result;
            try{result=writer.Type(column.ClrType,column.LogicalMaximumLength);}catch(NotSupportedException error){result="断る: "+error.Message;}
            output.WriteLine($"型|{table.Name}.{column.Name}|{column.ClrType}|{column.SourceSqlTypeName}|{column.FixedDecimalPrecision},{column.FixedDecimalScale}|{result}");
        }
    }
}
