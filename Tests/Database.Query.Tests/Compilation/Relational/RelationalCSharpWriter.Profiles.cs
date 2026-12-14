using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
namespace Test.Seamless.Database.Relational;
public sealed partial class RelationalCSharpWriter{
    private const string ProfileSource="""
        using System;
        using System.Linq;
        using Seamless.Database;
        using Seamless.Linq;
        namespace RelShop{
            internal static partial class DatabaseGenerator;
            public sealed partial class 商店DB(DatabaseContainerOptions options):DatabaseContainer(options){}
            public static class 定義{
                extension(商店DB.IReader reader){
                    public global::Seamless.Collections.ISet<Relations.商品> 欠品=>reader.商品.Where(row=>row.在庫数==0);
                }
            }
            public static class Entry{
                public static string[] Run(){
                    using var db=new 商店DB(DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20});
                    db.商品=[new(new(1),5),new(new(2),0)];
                    db.部品構成=[new(new("a","b")),new(new("b","c"))];
                    string Read(string name,Func<object,string> format,params object?[] args){
                        using var result=db.Queries.Single(item=>item.Name==name).Execute(db,args);
                        return format(result.Value!);
                    }
                    static string Product(object value)=>((System.Collections.Generic.IEnumerable<Relations.商品>)value).Single().商品ID.ToString();
                    return [
                        Read("欠品",Product),
                        Read("指定在庫",Product,5),
                        Read("増分",value=>value.ToString()!,3),
                        Read("含まれる部品",value=>string.Join(",",((System.Collections.Generic.IEnumerable<Views.含まれる部品>)value).Select(row=>row.親部品+row.子部品).Order()))
                    ];
                }
            }
        }
        namespace RelShop.Relations{
            public partial struct 商品{[Key] public partial int 商品ID{get;}public partial int 在庫数{get;}}
            public partial struct 部品構成{public partial string 親部品{get;}public partial string 子部品{get;}}
        }
        """;
    private const string ProfileRel="""
        指定在庫(int 数)
            商品
            where 在庫数 == 数
        int 増分(int 値) = 値 + 1
        rec 含まれる部品 =
            部品構成
            union
                含まれる部品
                join
                    部品構成
                    rename 親部品 -> 子部品, 子部品 -> 孫部品
                project 親部品, 子部品 = 孫部品
        """;
    [Theory]
    [InlineData("0","ReadQuery")]
    [InlineData("1","BindLogicalQuery")]
    [InlineData("2","BindPipelineQuery")]
    [InlineData("3","FinalQuery")]
    public void PublishedCatalogUsesTheRequestedStage(string level,string stage){
        var (_,sources,output)=Generate(ProfileSource,"RelProfile"+level,[("C:/proj/商品.rel",ProfileRel)],level:level);
        Assert.Equal(["2","1","4","ab,ac,bc"],Run(output));
        // 同値な結果だけでは、全構成で Final を呼んでいても判別できない。実際にビルドした通常入口も確認する。
        var catalog=Assert.Single(sources,text=>text.Contains("DatabaseQuery[] GeneratedQueries=",StringComparison.Ordinal));
        var calls=catalog.Split('\n').Where(line=>line.Contains("new global::Seamless.Database.DatabaseQueryResult(reader,",StringComparison.Ordinal)).ToArray();
        Assert.Equal(4,calls.Length);
        var selected=level is "1" or "2";
        Assert.All(calls,line=>Assert.Contains("DatabaseQueryResult(reader,"+(selected?"SelectedQuery":stage),line,StringComparison.Ordinal));
        if(selected){
            Assert.Equal(4,catalog.Split('\n').Count(line=>line.Contains("execute=null;"+stage,StringComparison.Ordinal)));
        }
    }
    [Fact]public void InvalidDatabaseLevelIsReported(){
        var (diagnostics,_,_)=Generate(ProfileSource,"RelProfileInvalid",[],allowErrors:true,level:"4");
        Assert.Contains(diagnostics,item=>item.Id=="SDB017"&&item.Severity==DiagnosticSeverity.Error);
    }
}
internal sealed class DatabaseLevel(string level):AnalyzerConfigOptionsProvider{
    public override AnalyzerConfigOptions GlobalOptions{get;}=new RelOption("build_property.SeamlessOptimizationLevel",level);
    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)=>new RelOption("","");
    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)=>new RelOption("","");
}
