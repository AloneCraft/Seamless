using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>後ろの空白を区別する照合順序で、比べる値の片方だけにある TrimEnd を、SQL へ書くときに落とさないこと。</summary>
public sealed class TrimmedTextComparisons(ITestOutputHelper output){
    private static ColumnCatalog Text(int ordinal,string name)=>new(ordinal,name,new(DatabaseTypeKind.String,true,20,SqlTypeName:"nvarchar"),false);

    [Theory]
    [InlineData("row.A?.TrimEnd(' ') is{} text&&{0}(text,row.B?.TrimEnd(' '){1}",true)]
    [InlineData("{0}(row.A?.TrimEnd(' '),row.B?.TrimEnd(' '){1}",true)]
    [InlineData("{0}(row.A?.TrimEnd(' '),row.B{1}",false)]
    [InlineData("row.B is{} text&&{0}(row.A?.TrimEnd(' '),text{1}",false)]
    public void TrimsOnOneSideAreKept(string condition,bool ignored){
        var catalog=new DatabaseCatalog("Texts",[new("dbo",[new("Words",[new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),Text(1,"A"),Text(2,"B")],new("PK_Words",[new("Id",false)]))],
            [new("Same",[new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false)],null,"CREATE VIEW dbo.Same AS SELECT Id FROM dbo.Words WHERE A=B")])],"Latin1_General_100_CI_AS_NOPAD");
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(new SqlServerViewTranslator()));
        var written=0;
        generated=generated with{Files=[..generated.Files.Select(file=>file with{Content=Regex.Replace(file.Content,@"\(x1=>x1\.A!=null&&(?<call>[\w.:]*TextRules\.Compare)\(x1\.A,x1\.B(?<rules>\)==0)",match=>{
            written++;
            return "(x1=>"+condition.Replace("{0}",match.Groups["call"].Value,StringComparison.Ordinal).Replace("{1}",match.Groups["rules"].Value,StringComparison.Ordinal).Replace("row.","x1.",StringComparison.Ordinal);
        })})]};
        Assert.True(written==1,string.Join("\n",generated.Files.Where(static file=>file.Content.Contains("Same",StringComparison.Ordinal)).Select(static file=>file.Content)));
        var context=new AssemblyLoadContext(nameof(TrimmedTextComparisons),isCollectible:true);
        try{
            var type=TranslatedViewImport.Compile(context,generated).GetType(generated.TypeFullName,true)!;
            var restored=SeamlessCatalogReader.Read(type);
            var sql=PublishedSqlObjects.ReadObjects(type,restored.Catalog,[("dbo","Same")],[],default,vendor:SqlVendor.PostgreSql).Single().Definition.Definition;
            output.WriteLine(sql);
            // 両方にあるときは、後ろの空白を無視する比べ方にする。片方だけなら、その片方の rtrim だけを残す。
            Assert.Matches(@"rtrim\((?:[^()]|\([^()]*\))*""A""",sql);
            Assert.Equal(ignored,Regex.IsMatch(sql,@"rtrim\((?:[^()]|\([^()]*\))*""B"""));
        }finally{context.Unload();}
    }
}
