using System.Collections.Immutable;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Seamless.Database.Generator;
using Seamless.FLinq.Generator;
namespace Test.Seamless.Database.Relational;

// 連携設計の段階3「縦に1本通す」：`.rel` を追加ファイルとして生成器に渡し、訳した C# のビュー・関数を C# から呼ぶ。
// FLinq が本体を呼び出し側へ取り込み(差し替えがある)、手書きの計算と同じ結果になることを確かめる。
// この試験のコード自体は展開しない(試験の対象は、試験の中で組み立てるコンパイルの展開)。
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed partial class RelationalCSharpWriter{
    private const string Source="""
        using System;using System.Collections.Generic;using System.Linq;using Seamless.Collections;using Seamless.Database;using Seamless.FLinq;using Seamless.Linq;
        namespace RelShop{
         internal static partial class DatabaseGenerator;
         // Relation は Manager が作る形(Relations 名前空間の行型から自動で宣言する)。行型の保存の部品も生成器が作る。
         public sealed partial class 商店DB(DatabaseContainerOptions options):DatabaseContainer(options){}
         public sealed class Entry{
          [LinqIntercept(true)]public Views.在庫切れ商品[] 在庫切れ(商店DB.Reader r)=>r.在庫切れ商品.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Relations.商品[] 単価以上(商店DB.Reader r,int 下限)=>r.単価以上(下限).AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.在庫切れの名前[] 名前(商店DB.Reader r)=>r.在庫切れの名前.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.値引き後[] 値引き(商店DB.Reader r)=>r.値引き後.AsEnumerable().ToArray();
          // 結果を「訳した物 | 手書き」の組で返す。手書きは行を1つずつ見て作る。
          public static string[] Run(){
           using var db=new 商店DB(DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20});
           db.商品=[new(new(1),"りんご",120,0),new(new(2),"みかん",80,5),new(new(3),"ぶどう",400,0),new(new(4),"なし",250,3),new(new(5),"もも",400,0)];
           using var r=db.BeginRead();
           var entry=new Entry();
           var rows=new List<Relations.商品>();
           foreach(var row in r.商品){rows.Add(row);}
           var results=new List<string>();
           results.Add(Text(entry.在庫切れ(r).Select(static x=>$"{x.商品ID}:{x.名前}:{x.在庫数}"))+"|"+
            Text(rows.Where(static x=>x.在庫数==0).Select(static x=>$"{x.商品ID}:{x.名前}:{x.在庫数}")));
           results.Add(Text(entry.単価以上(r,250).Select(static x=>$"{x.商品ID}:{x.名前}"))+"|"+Text(rows.Where(static x=>x.単価>=250).Select(static x=>$"{x.商品ID}:{x.名前}")));
           results.Add(Text(entry.名前(r).Select(static x=>x.名前))+"|"+Text(rows.Where(static x=>x.在庫数==0).Select(static x=>x.名前).Distinct()));
           results.Add(Text(entry.値引き(r).Select(static x=>$"{x.名前}:{x.値引き後単価}"))+"|"+
            Text(rows.Where(static x=>x.単価>100).Select(static x=>$"{x.名前}:{x.単価-x.単価/10}").Distinct()));
           return results.ToArray();
          }
          private static string Text(IEnumerable<string> items)=>string.Join(",",items.OrderBy(static x=>x,StringComparer.Ordinal));
         }
        }
        namespace RelShop.Relations{
         public partial struct 商品{[Key] public partial int 商品ID{get;}public partial string 名前{get;}public partial int 単価{get;}public partial int 在庫数{get;}}
        }
        """;

    private const string Views="""
        // 選択と射影
        在庫切れ商品 =
            商品
            where 在庫数 == 0
            project 商品ID, 名前, 在庫数

        // 引数があれば関数。行をそのまま通すので、結果は表の行型
        単価以上(下限: int) =
            商品
            where 単価 >= @下限

        // 別の定義を読み、射影で重複が消える(在庫切れの 400 円が2つ)
        在庫切れの名前 = 在庫切れ商品 |> project 名前

        // 計算した列
        値引き後 =
            商品
            where 単価 > 100
            project 名前, 値引き後単価 = 単価 - 単価 / 10
        """;

    [Fact]
    public void ScalarOperatorsReturnValuesAndCanBeUsedInRelations(){
        var source=Source.Replace("return results.ToArray();","""
            results.Add(r.税込価格(100m).ToString(System.Globalization.CultureInfo.InvariantCulture));
            results.Add(r.価格表.Single(static item=>item.商品ID==1).金額.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return results.ToArray();
            """,StringComparison.Ordinal);
        var additional="""
            decimal 税込価格(decimal 価格) = 金額計算(価格, 1.10m)
            decimal 金額計算(decimal 価格, decimal 倍率) = 価格 * 倍率
            価格表 = 商品 |> project 商品ID, 金額 = 税込価格(単価)
            """;
        var(diagnostics,_,output)=Generate(source,"RelScalarCase",[("C:/proj/移動先/在庫.rel",Views+"\n"+additional)]);
        Assert.DoesNotContain(diagnostics,static item=>item.Severity==DiagnosticSeverity.Error);
        var results=Run(output);
        Assert.Equal("110.00",results[4]);
        Assert.Equal("132.00",results[5]);
    }

    [Fact]
    public void RelationalViewsAreExpandedAndMatchHandWrittenResults(){
        var(diagnostics,generated,output)=Generate(Source,"RelShopCase",[("C:/proj/RelShop/商店DB/在庫.rel",Views)]);
        var report=string.Join(Environment.NewLine,diagnostics.Select(static item=>item.ToString()));
        Assert.DoesNotContain(diagnostics,static item=>item.Severity==DiagnosticSeverity.Error);
        var relational=Assert.Single(generated,static text=>text.Contains("public static partial class 商店DBの関係問い合わせ",StringComparison.Ordinal));
        Assert.Contains("#line 2 \"C:/proj/RelShop/商店DB/在庫.rel\"",relational,StringComparison.Ordinal);
        // 4つの呼び出しが差し替えられている(展開されずに元の Set の実装で動く空振りを防ぐ)。
        var interceptions=string.Join(Environment.NewLine,generated).Split("InterceptsLocationAttribute(1,").Length-1;
        Assert.True(interceptions>=4,$"差し替え {interceptions} 件"+Environment.NewLine+report);
        // 差し替え先にビューの本体(条件)が取り込まれている。ビューを呼ぶだけの差し替えではない。
        Assert.Contains(generated,static text=>!text.Contains("商店DBの関係問い合わせ",StringComparison.Ordinal)&&text.Contains("(行.在庫数==0)",StringComparison.Ordinal));
        Assert.Contains(generated,static text=>!text.Contains("商店DBの関係問い合わせ",StringComparison.Ordinal)&&text.Contains("(行.単価>=",StringComparison.Ordinal));
        if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") is{Length:>0} root){
            File.WriteAllText(Path.Combine(root,"relational-stage3.g.cs"),string.Join(Environment.NewLine,generated));
        }
        var results=Run(output);
        Assert.Equal(4,results.Length);
        foreach(var result in results){
            var pair=result.Split('|');
            Assert.Equal(pair[1],pair[0]);
            Assert.NotEqual("",pair[0]);
        }
    }

    // 呼び出し側のファイルに `using Seamless.Linq;` が無くても、ビューの本体は本体のファイルの using で結び付いて取り込まれる。
    // 直す前は、本体の .Where が呼び出し側では Enumerable.Where に結び付き、FLINQ007(呼び出し先が変わる)になっていた(2026-12-07、本当の組み立てで発見)。
    [Fact]
    public void ViewsExpandWithoutSeamlessLinqUsingInTheCaller(){
        var source=Source.Replace("using Seamless.Linq;","",StringComparison.Ordinal);
        Assert.DoesNotContain("Seamless.Linq",source,StringComparison.Ordinal);
        var(diagnostics,generated,output)=Generate(source,"RelShopNoUsingCase",[("C:/proj/RelShop/商店DB/在庫.rel",Views)],allowErrors:true);
        var report=string.Join(Environment.NewLine,diagnostics.Where(static item=>item.Severity==DiagnosticSeverity.Error).Select(static item=>item.ToString()));
        Assert.True(report.Length==0,report);
        var interceptions=string.Join(Environment.NewLine,generated).Split("InterceptsLocationAttribute(1,").Length-1;
        Assert.True(interceptions>=4,$"差し替え {interceptions} 件");
        Assert.Contains(generated,static text=>!text.Contains("商店DBの関係問い合わせ",StringComparison.Ordinal)&&text.Contains("(行.在庫数==0)",StringComparison.Ordinal));
        foreach(var result in Run(output)){
            var pair=result.Split('|');
            Assert.Equal(pair[1],pair[0]);
        }
    }

    // 未対応の再帰、見つからない DB 名、構文エラーをそれぞれ `.rel` の位置で知らせる。
    [Fact]
    public void RelationalErrorsPointIntoTheRelFile(){
        const string unsupported="""
            在庫切れ商品 =
                商品
                where 在庫数 == 0

            rec 全部 =
                商品
                union
                    全部
                    matching 在庫切れ商品
                    matching 商品
            """;
        var source=Source.Replace("[LinqIntercept(true)]public Views.","//",StringComparison.Ordinal);
        var(binding,_,_)=Generate(source,"RelBindingError",[("C:/proj/a.rel",unsupported)],allowErrors:true);
        var(target,_,_)=Generate(source,"RelTargetError",[("C:/proj/b.rel","database Unknown\n    x = 商品")],allowErrors:true);
        var(syntax,generated,_)=Generate(source,"RelSyntaxError",[("C:/proj/c.rel","y = 商品\n\nz =\n    商品\n    where (在庫数 == 0\n")],allowErrors:true);
        var rel=binding.Concat(target).Concat(syntax).Where(static item=>item.Id.StartsWith("REL",StringComparison.Ordinal)).ToArray();
        var report=string.Join(Environment.NewLine,rel.Select(static item=>item.ToString()));
        var join=Assert.Single(rel,static item=>item.Id=="REL0901");
        Assert.Contains("rec",join.GetMessage(),StringComparison.Ordinal);
        Assert.Equal("C:/proj/a.rel",join.Location.GetLineSpan().Path);
        Assert.InRange(join.Location.GetLineSpan().StartLinePosition.Line,4,8);
        var database=Assert.Single(rel,static item=>item.Id=="REL0002");
        Assert.Equal("C:/proj/b.rel",database.Location.GetLineSpan().Path);
        Assert.Contains(rel,static item=>item.Id=="REL0001"&&item.Location.GetLineSpan().Path=="C:/proj/c.rel");
        Assert.All(rel,static item=>Assert.Equal(DiagnosticSeverity.Error,item.Severity));
        // 構文の誤りがある DB には、訳した C# を足さない。
        Assert.DoesNotContain(generated,static text=>text.Contains("商店DBの関係問い合わせ",StringComparison.Ordinal));
        // 閉じない括弧は REL0001 が2つ出る(括弧と、足りない `)`)。番号の種類だけを確かめる。
        Assert.True(rel.Select(static item=>item.Id).Distinct().Order(StringComparer.Ordinal).SequenceEqual(["REL0001","REL0002","REL0901"]),report);
    }

    [Theory]
    [InlineData("b = 商品")]
    [InlineData("b = 商品\n    where (在庫数 == 0\n")]
    public void OneDatabaseCannotHaveTwoRelFiles(string second){
        var(diagnostics,generated,_)=Generate(Source,"RelDuplicateFiles",[
            ("C:/proj/a.rel","database RelShop.商店DB\n    a = 商品"),
            ("C:/other/b.rel",second),
        ],allowErrors:true);
        var duplicate=diagnostics.Where(item=>item.Id=="REL0002").ToArray();
        Assert.Equal(2,duplicate.Length);
        Assert.All(duplicate,item=>Assert.Contains("1ファイル",item.GetMessage(),StringComparison.Ordinal));
        Assert.DoesNotContain(generated,static text=>text.Contains("商店DBの関係問い合わせ",StringComparison.Ordinal));
    }

    // `.rel` が無ければ、DB の生成器の出力に関係代数言語の物は無い(連携設計 R6)。
    [Fact]
    public void ProjectsWithoutRelFilesGetNoRelationalOutput(){
        var(diagnostics,generated,_)=Generate(Source.Replace("[LinqIntercept(true)]public Views.","//",StringComparison.Ordinal)
            .Replace("[LinqIntercept(true)]public Relations.商品[] 単価以上","//",StringComparison.Ordinal)
            .Replace("results.Add(","//",StringComparison.Ordinal),"RelNoneCase",[],allowErrors:true);
        Assert.DoesNotContain(diagnostics,static item=>item.Id.StartsWith("REL",StringComparison.Ordinal));
        Assert.DoesNotContain(generated,static text=>text.Contains("関係問い合わせ",StringComparison.Ordinal));
    }

    // 訳した拡張メンバーには目印 RelationalDefinitionAttribute が付き、組み立てた DLL から読める(目録が出どころを見分ける。Manager 設計の6・段階8)。
    // 拡張メソッドの目印は実装の静的メソッドに、拡張プロパティの目印は拡張ブロックの印の型(入れ子の型)のプロパティに残る。
    [Fact]
    public void TranslatedMembersCarryTheRelationalDefinitionMarker(){
        var(_,_,output)=Generate(Source,"RelMarkerCase",[("C:/proj/RelShop/商店DB/在庫.rel",Views+"\n\nint 増分(int 値) = 値 + 1")]);
        using var image=new MemoryStream();
        var emitted=output.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        image.Position=0;
        var load=new AssemblyLoadContext("relational-marker-"+Guid.NewGuid(),isCollectible:true);
        load.Resolving+=static (_,name)=>AssemblyLoadContext.Default.LoadFromAssemblyName(name);
        try{
            var assembly=load.LoadFromStream(image);
            var marker=typeof(global::Seamless.Database.RelationalDefinitionAttribute);
            const System.Reflection.BindingFlags all=System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.DeclaredOnly;
            var statics=assembly.GetTypes().Where(static type=>type is{IsAbstract:true,IsSealed:true,IsNested:false}).ToArray();
            var methods=statics.SelectMany(type=>type.GetMethods(all)).Where(method=>method.IsDefined(marker,false)).Select(static method=>method.Name).Order(StringComparer.Ordinal).ToArray();
            var properties=statics.SelectMany(type=>type.GetNestedTypes(all)).SelectMany(type=>type.GetProperties(all)).Where(property=>property.IsDefined(marker,false))
                .Select(static property=>property.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(["単価以上","増分"],methods);
            Assert.Equal(["値引き後","在庫切れの名前","在庫切れ商品"],properties);
            // 手書きの C# のメンバーには付かない。
            Assert.DoesNotContain(assembly.GetTypes().SelectMany(type=>type.GetMethods(all)),method=>method.DeclaringType!.Name=="Entry"&&method.IsDefined(marker,false));
        }finally{
            load.Unload();
        }
    }

    private static string[] Run(Compilation output,string type="RelShop.Entry"){
        using var image=new MemoryStream();
        var emitted=output.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        image.Position=0;
        var load=new AssemblyLoadContext("relational-"+Guid.NewGuid(),isCollectible:true);
        load.Resolving+=static (_,name)=>AssemblyLoadContext.Default.LoadFromAssemblyName(name);
        try{
            var entry=load.LoadFromStream(image).GetType(type,throwOnError:true)!;
            return (string[])entry.GetMethod("Run")!.Invoke(null,null)!;
        }finally{
            load.Unload();
        }
    }

    private static (IReadOnlyList<Diagnostic> Diagnostics,string[] Sources,Compilation Output) Generate(string source,string name,
        IReadOnlyList<(string Path,string Text)> rel,bool allowErrors=false,bool optimize=true,string? level=null,bool debug=true,OptimizationLevel compiler=OptimizationLevel.Debug){
        var parse=new CSharpParseOptions(LanguageVersion.Preview).WithFeatures(
            [new KeyValuePair<string,string>("InterceptorsPreviewNamespaces","Intercept"),new KeyValuePair<string,string>("InterceptorsNamespaces","Intercept")]);
        if(debug){parse=parse.WithPreprocessorSymbols("DEBUG");}
        var paths=((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")??string.Empty).Split(Path.PathSeparator).Where(File.Exists)
            .Append(typeof(global::Seamless.Database.DatabaseContainer).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase);
        var references=paths.Select(static path=>(MetadataReference)MetadataReference.CreateFromFile(path));
        var compilation=CSharpCompilation.Create(name,[CSharpSyntaxTree.ParseText(source,parse,path:name+".cs",encoding:System.Text.Encoding.UTF8)],references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,optimizationLevel:compiler).WithNullableContextOptions(NullableContextOptions.Enable));
        // 試験のコードも FLinq が展開するので、生成器を作る文には LINQ を混ぜない。
        var texts=ImmutableArray.CreateBuilder<AdditionalText>();
        foreach(var item in rel){
            texts.Add(new RelText(item.Path,item.Text));
        }
        GeneratorDriver driver=CSharpGeneratorDriver.Create(
            [new DatabaseSchemaGenerator().AsSourceGenerator(),new DatabaseContainerGenerator().AsSourceGenerator(),new FLinqIncrementalGenerator().AsSourceGenerator()],
            additionalTexts:texts.ToImmutable(),parseOptions:parse,optionsProvider:level is not null?new DatabaseLevel(level):optimize?null:new RelOptimizationOff());
        driver=driver.RunGeneratorsAndUpdateCompilation(compilation,out var output,out var diagnostics);
        var generated=driver.GetRunResult().Results.SelectMany(static result=>result.GeneratedSources)
            .Where(static item=>item.HintName is not "InterceptsLocationAttribute.g.cs" and not "LinqRewriteAttributes.g.cs").Select(static item=>item.SourceText.ToString()).ToArray();
        var all=diagnostics.Concat(output.GetDiagnostics()).ToArray();
        if(!allowErrors){
            Assert.True(!all.Any(static item=>item.Severity==DiagnosticSeverity.Error),string.Join(Environment.NewLine,all.Where(static item=>item.Severity==DiagnosticSeverity.Error))
                +Environment.NewLine+string.Join(Environment.NewLine,generated.Where(static text=>text.Contains("関係問い合わせ",StringComparison.Ordinal))));
        }
        return(all,generated,output);
    }
}

// FLinq が試験のコードも展開するので、生成コードから見えるよう入れ子にしない(入れ子の private は CS0122)。
internal sealed class RelText(string path,string text):AdditionalText{
    public override string Path{get;}=path;
    public override SourceText GetText(CancellationToken cancellationToken=default)=>SourceText.From(text);
}
