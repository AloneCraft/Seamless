using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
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
                internal static bool 売切れ(Relations.商品 row)=>row.在庫数==0;
                extension(商店DB.IReader reader){
                    public global::Seamless.Collections.ISet<Relations.商品> 欠品=>reader.商品.Where(row=>売切れ(row));
                    public string 在庫順()=>string.Join(",",reader.商品.OrderBy(row=>row.在庫数).ThenByDescending(row=>row.商品ID).Select(row=>row.商品ID));
                }
            }
            public static class Entry{
                public static string[] Run(){
                    using var db=new 商店DB(DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20});
                    db.商品=[new(new(1),5),new(new(2),0),new(new(3),2),new(new(4),2)];
                    db.部品構成=[new(new("a","b")),new(new("b","c"))];
                    string Read(string name,Func<object,string> format,params object?[] args){
                        using var result=db.Queries.Single(item=>item.Name==name).Execute(db,args);
                        return format(result.Value!);
                    }
                    static string Product(object value)=>((System.Collections.Generic.IEnumerable<Relations.商品>)value).Single().商品ID.ToString();
                    return [
                        #if DEBUG
                        "Debug",
                        #else
                        "Release",
                        #endif
                        Read("欠品",Product),
                        Read("在庫順",value=>(string)value),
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
    public static TheoryData<string,string,OptimizationLevel> Profiles{
        get{
            var cases=new TheoryData<string,string,OptimizationLevel>();
            foreach(var flavor in new[]{"Debug","Release"}){
                foreach(var level in new[]{"0","1","2","3"}){
                    cases.Add(flavor,level,OptimizationLevel.Debug);
                    cases.Add(flavor,level,OptimizationLevel.Release);
                }
            }
            return cases;
        }
    }
    [Theory]
    [MemberData(nameof(Profiles))]
    public void PublishedCatalogUsesTheRequestedStage(string flavor,string level,OptimizationLevel compiler){
        var stage=level switch{"0"=>"ReadQuery","1"=>"BindLogicalQuery","2"=>"BindPipelineQuery","3"=>"FinalQuery",_=>throw new ArgumentOutOfRangeException(nameof(level))};
        var (_,sources,output)=Generate(ProfileSource,"RelProfile"+flavor+level+compiler,[("C:/proj/商品.rel",ProfileRel)],level:level,debug:flavor=="Debug",compiler:compiler);
        Assert.Equal([flavor,"2","2,4,3,1","1","4","ab,ac,bc"],Run(output));
        VerifyRelationalSymbols(output,level);
        foreach(var tree in output.SyntaxTrees.Where(tree=>Path.GetFileName(tree.FilePath).StartsWith("StandaloneView",StringComparison.Ordinal))){
            var text=tree.GetText();
            var endings=text.Lines.Select(line=>line.SpanIncludingLineBreak.Length-line.Span.Length).Where(length=>length!=0);
            Assert.Single(endings.Distinct());
        }
        // 同値な結果だけでは、全構成で Final を呼んでいても判別できない。実際にビルドした通常入口も確認する。
        var catalog=Assert.Single(sources,text=>text.Contains("DatabaseQuery[] GeneratedQueries=",StringComparison.Ordinal));
        var calls=catalog.Split('\n').Where(line=>line.Contains("new global::Seamless.Database.DatabaseQueryResult(reader,",StringComparison.Ordinal)).ToArray();
        Assert.Equal(5,calls.Length);
        var selected=level is "1" or "2";
        Assert.All(calls,line=>Assert.Contains("DatabaseQueryResult(reader,"+(selected?"SelectedQuery":stage),line,StringComparison.Ordinal));
        if(selected){
            Assert.Equal(5,catalog.Split('\n').Count(line=>line.Contains("execute=null;"+stage,StringComparison.Ordinal)));
        }
    }
    // .rel の宣言に結び付く停止位置が、実際に実行する段階のメソッドに必要。生成 C# の本体は別に追えること。
    private static void VerifyRelationalSymbols(Compilation output,string level){
        using var image=new MemoryStream();
        using var pdb=new MemoryStream();
        var emitted=output.Emit(image,pdb,options:new EmitOptions(debugInformationFormat:DebugInformationFormat.PortablePdb));
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        image.Position=0;
        pdb.Position=0;
        using var pe=new PEReader(image);
        using var provider=MetadataReaderProvider.FromPortablePdbStream(pdb);
        var metadata=pe.GetMetadataReader();
        var symbols=provider.GetMetadataReader();
        var points=new List<(string Method,string Source,int Line,int Column)>();
        foreach(var handle in metadata.MethodDefinitions){
            var method=metadata.GetString(metadata.GetMethodDefinition(handle).Name);
            foreach(var point in symbols.GetMethodDebugInformation(handle).GetSequencePoints()){
                if(point.IsHidden){continue;}
                var source=symbols.GetString(symbols.GetDocument(point.Document).Name);
                points.Add((method,source,point.StartLine,point.StartColumn));
            }
        }
        var methodName=level switch{"0"=>"指定在庫","1"=>"LogicalQuery","2"=>"PipelineQuery","3"=>"OptimizeQuery",_=>throw new ArgumentOutOfRangeException(nameof(level))};
        var mapped=points.Where(point=>point.Method.StartsWith(methodName,StringComparison.Ordinal)&&point.Source.EndsWith("商品.rel",StringComparison.Ordinal)).ToArray();
        Assert.Contains(mapped,point=>point.Line==1);
        if(level!="0"){
            Assert.Equal(1,Assert.Single(mapped,point=>point.Line==1).Column);
            Assert.Equal(1,Assert.Single(mapped,point=>point.Line==5).Column);
        }
        if(level=="3"){
            Assert.Contains(points,point=>point.Method=="Read"&&point.Source.Contains("StandaloneView",StringComparison.Ordinal));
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
