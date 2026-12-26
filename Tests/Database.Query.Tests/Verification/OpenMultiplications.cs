using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;

namespace Database.Verification.Tests;

/// <summary>桁の決まりの無い数(decimal(38,19))を、丸めずに掛ける C# を、書き出すときの扱い。</summary>
public sealed class OpenMultiplications{
    internal sealed record Result(SqlVendor Vendor,string[] Written,List<string> Errors);
    internal const string functions="global::Seamless.Database.SqlServer.Functions.SqlArithmetic.";
    private static readonly DatabaseType open=new(DatabaseTypeKind.Decimal,true,Precision:38,Scale:19,SqlTypeName:"decimal");
    // SQL Server へは、C# の decimal に入る28桁までの戻り値だけを書く。
    private static readonly DatabaseType returned=new(DatabaseTypeKind.Decimal,true,Precision:28,Scale:8,SqlTypeName:"decimal");
    private static readonly ColumnCatalog id=new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
    private static readonly TableCatalog pairs=new("Pairs",[id,Number(1,"A"),Number(2,"B")],new("PK_Pairs",[new("Id",false)]));
    private static ColumnCatalog Number(int ordinal,string name)=>new(ordinal,name,open,true);

    /// <summary>掛け算の途中で小数の桁を減らす製品へは、理由を出して書かない。</summary>
    [Theory]
    [InlineData("{0}")]
    [InlineData("{0}*2m")]
    [InlineData("{0}+x1.A")]
    [InlineData("-({0})")]
    [InlineData(functions+"Multiply(x1.A,x1.B)")]
    [InlineData(functions+"Multiply("+functions+"Multiply(x1.A,x1.B),x1.B)")]
    public void ProductsThatRoundAreNotWritten(string code)=>Refused(Write(code));
    private static void Refused(List<Result> results){
        foreach(var result in results){
            // Oracle は、桁を減らさない。
            if(result.Vendor==SqlVendor.Oracle){continue;}
            Assert.Empty(result.Written);
            Assert.Contains("小数の桁が丸められます",Assert.Single(result.Errors),StringComparison.Ordinal);
        }
    }
    /// <summary>桁を決めた掛け算は、SQL Server へはそのまま書く。Oracle は途中の桁が違うので断る。</summary>
    [Theory]
    [InlineData(functions+"Fit({0},38,6)")]
    [InlineData(functions+"Fit("+functions+"Multiply(x1.A,x1.B),38,6)")]
    public void FittedProductsFollowSqlServer(string code){
        foreach(var result in Write(code)){
            if(result.Vendor==SqlVendor.SqlServer){
                Assert.Empty(result.Errors);
                Assert.Contains("([A]*[B])",Regex.Replace(Assert.Single(result.Written),@"\[\w+\]\.(?=\[)",""),StringComparison.Ordinal);
            }
            if(result.Vendor==SqlVendor.Oracle){Assert.Contains("掛け算の途中の桁が多すぎる",Assert.Single(result.Errors),StringComparison.Ordinal);}
        }
    }
    /// <summary>関数の引数を、桁を決めずに掛けた C# も、黙って丸めた SQL にしない。</summary>
    [Theory]
    [InlineData("a*b")]
    [InlineData("(a??0m)*b")]
    [InlineData(functions+"Multiply(a,b)")]
    public void FunctionsAreNotWritten(string code)=>Refused(Parameters(code,new("dbo","Product",RoutineKind.ScalarFunction,returned,[new(1,"@a",open,false),new(2,"@b",open,false)],[],
        "CREATE FUNCTION dbo.Product(@a decimal(38,19),@b decimal(38,19)) RETURNS decimal(28,8) AS BEGIN RETURN @a*@b END",false,0,0){SourceObjectType="FN"}));
    /// <summary>表の関数の引数も、同じに扱う。</summary>
    [Fact]
    public void TableFunctionsAreNotWritten()=>Refused(Parameters("a*b",new("dbo","Product",RoutineKind.TableFunction,null,[new(1,"@a",open,false),new(2,"@b",open,false)],[id,Number(1,"P")],
        "CREATE FUNCTION dbo.Product(@a decimal(38,19),@b decimal(38,19)) RETURNS TABLE AS RETURN SELECT Id,@a*@b AS P FROM dbo.Pairs",false,1,0){SourceObjectType="IF"}));
    private static List<Result> Parameters(string code,RoutineCatalog routine){
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(new("Numbers",[new("dbo",[pairs],[],[Prepare(routine)])],"Latin1_General_100_CI_AS"),new ViewImportOptions(new SqlServerViewTranslator()));
        var changed=0;
        generated=generated with{Files=[..generated.Files.Select(file=>file with{Content=Regex.Replace(file.Content,@"[\w.:]*SqlArithmetic\.Fit\((?:[\w.:]*SqlArithmetic\.Multiply\([^()]*\)|[^,()]*\*[^,()]*),38,6\)",_=>{
            changed++;
            return code;
        })})]};
        Assert.True(changed>0,string.Join("\n",generated.Files.Where(static file=>file.Content.Contains("Product",StringComparison.Ordinal)).Select(static file=>file.Content)));
        return Each(generated,[],[("dbo","Product")]);
    }
    /// <summary>桁の決まりの無い引数の扱いは、その関数の中だけで使う。後の関数の、同じ名前の引数には使わない。</summary>
    [Fact]
    public void LaterFunctionsUseTheirOwnParameters(){
        var number=new DatabaseType(DatabaseTypeKind.Decimal,true,Precision:10,Scale:2,SqlTypeName:"decimal");
        var product=new DatabaseType(DatabaseTypeKind.Decimal,true,Precision:21,Scale:4,SqlTypeName:"decimal");
        var catalog=new DatabaseCatalog("Numbers",[new("dbo",[pairs],[],[
            Prepare(new("dbo","First",RoutineKind.ScalarFunction,returned,[new(1,"@a",open,false),new(2,"@b",open,false)],[],
                "CREATE FUNCTION dbo.First(@a decimal(38,19),@b decimal(38,19)) RETURNS decimal(28,8) AS BEGIN RETURN @a+@b END",false,0,0){SourceObjectType="FN"}),
            Prepare(new("dbo","Later",RoutineKind.TableFunction,null,[new(1,"@a",number,false),new(2,"@b",number,false)],[id,new(1,"P",product,true)],
                "CREATE FUNCTION dbo.Later(@a decimal(10,2),@b decimal(10,2)) RETURNS TABLE AS RETURN SELECT Id,@a*@b AS P FROM dbo.Pairs",false,1,0){SourceObjectType="IF"})
        ])],"Latin1_General_100_CI_AS");
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(new SqlServerViewTranslator()));
        foreach(var result in Each(generated,[],[("dbo","First"),("dbo","Later")])){
            if(result.Vendor is SqlVendor.SqlServer or SqlVendor.Oracle){
                Assert.Empty(result.Errors);
                Assert.Equal(2,result.Written.Length);
            }
            Assert.DoesNotContain(result.Errors,static error=>error.Contains("小数の桁が丸められます",StringComparison.Ordinal));
        }
    }
    private static RoutineCatalog Prepare(RoutineCatalog routine)=>
        SqlServerRoutineCatalogReader.PrepareRoutine(routine,analyzeRoutines:true,retainUnsupportedRoutines:true,"Latin1_General_100_CI_AS");
    internal static List<Result> Write(string code){
        var catalog=new DatabaseCatalog("Numbers",[new("dbo",[pairs],
            [new("Products",[id,Number(1,"P")],null,"CREATE VIEW dbo.Products AS SELECT Id,A*B AS P FROM dbo.Pairs WHERE A IS NOT NULL AND B IS NOT NULL")])],"Latin1_General_100_CI_AS");
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(new SqlServerViewTranslator()));
        var changed=0;
        generated=generated with{Files=[..generated.Files.Select(file=>file with{Content=Regex.Replace(file.Content,@"[\w.:]*SqlArithmetic\.Fit\((?<product>[^,()]*\*[^,()]*),38,6\)",match=>{
            changed++;
            return code.Replace("{0}",match.Groups["product"].Value,StringComparison.Ordinal);
        })})]};
        Assert.True(changed==1,string.Join("\n",generated.Files.Where(static file=>file.Content.Contains("Products",StringComparison.Ordinal)).Select(static file=>file.Content)));
        return Each(generated,[("dbo","Products")],[]);
    }
    private static List<Result> Each(GeneratedDatabase generated,IReadOnlyList<(string Schema,string Name)> views,IReadOnlyList<(string Schema,string Name)> routines){
        var context=new AssemblyLoadContext(nameof(OpenMultiplications),isCollectible:true);
        try{
            var results=new List<Result>();
            var type=TranslatedViewImport.Compile(context,generated).GetType(generated.TypeFullName,true)!;
            var restored=SeamlessCatalogReader.Read(type).Catalog;
            foreach(var vendor in Enum.GetValues<SqlVendor>()){
                var errors=new List<string>();
                var written=PublishedSqlObjects.ReadObjects(type,restored,views,routines,default,null,errors,vendor);
                string[] texts=[..written.Select(static item=>item.Definition.Definition)];
                results.Add(new(vendor,texts,errors));
            }
            return results;
        }finally{context.Unload();}
    }
}
