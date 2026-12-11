using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
namespace Test.Seamless.Database.Relational;

// 連携設計の段階5：論理最適化(言語仕様7.3)。最適化あり・なしで結果と公開する型が同じで、生成される C# が狙いの形になることを確かめる。
// 規則ごとに1つ以上の定義：自然結合の片側・両側への押し下げ、射影を越える押し下げ、条件つき結合への結合キーの取り出しと片側への押し下げ、
// 和・差への押し下げ、グループのキーだけの条件、商の左への押し下げ、例外になりうる条件を結合の上に残すこと。
public sealed partial class RelationalCSharpWriter{
    private const string OptimizationSource="""
        using System;using System.Collections.Generic;using System.Linq;using Seamless.Collections;using Seamless.Database;using Seamless.FLinq;using Seamless.Linq;
        namespace RelOpt{
         internal static partial class DatabaseGenerator;
         public sealed partial class 商店DB(DatabaseContainerOptions options):DatabaseContainer(options){}
         public sealed class Entry{
          [LinqIntercept(true)]public Views.高い商品の明細[] V01(商店DB.Reader r)=>r.高い商品の明細.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.商品1の明細[] V02(商店DB.Reader r)=>r.商品1の明細.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.金額の大きい明細[] V03(商店DB.Reader r)=>r.金額の大きい明細.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.東京の顧客の注文[] V04(商店DB.Reader r)=>r.東京の顧客の注文.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.東京か注文ありの一部[] V05(商店DB.Reader r)=>r.東京か注文ありの一部.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.注文の無い顧客の一部[] V06(商店DB.Reader r)=>r.注文の無い顧客の一部.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.商品ごとの大きい売上[] V07(商店DB.Reader r)=>r.商品ごとの大きい売上.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.高い商品を全部買った顧客の一部[] V08(商店DB.Reader r)=>r.高い商品を全部買った顧客の一部.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.在庫ありの割り算[] V09(商店DB.Reader r)=>r.在庫ありの割り算.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.明細と在庫[] V10(商店DB.Reader r)=>r.明細と在庫.AsEnumerable().ToArray();
          public static string[] Run(){
           using var db=new 商店DB(DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20});
           db.商品=[new(new(1),"りんご",100,5),new(new(2),"みかん",80,0),new(new(3),"ぶどう",300,2)];
           db.顧客=[new(new(1),"佐藤","東京"),new(new(2),"鈴木","大阪"),new(new(3),"田中","東京")];
           db.注文=[new(new(10),1),new(new(11),1),new(new(12),2)];
           db.注文明細=[new(new(10,1),1,2,200),new(new(10,2),2,1,80),new(new(10,3),3,1,300),new(new(11,1),1,1,100),new(new(12,1),1,3,300)];
           using var r=db.BeginRead();
           var e=new Entry();
           return [
            Text("高い商品の明細",e.V01(r)),Text("商品1の明細",e.V02(r)),Text("金額の大きい明細",e.V03(r)),Text("東京の顧客の注文",e.V04(r)),
            Text("東京か注文ありの一部",e.V05(r)),Text("注文の無い顧客の一部",e.V06(r)),Text("商品ごとの大きい売上",e.V07(r)),
            Text("高い商品を全部買った顧客の一部",e.V08(r)),Text("在庫ありの割り算",e.V09(r)),Text("明細と在庫",e.V10(r)),
           ];
          }
          private static string Text<T>(string name,T[] rows){
           var items=new List<string>();
           foreach(var row in rows){items.Add(row!.ToString()!);}
           items.Sort(StringComparer.Ordinal);
           return name+"="+string.Join(";",items);
          }
         }
        }
        namespace RelOpt.Relations{
         public partial struct 商品{[Key] public partial int 商品ID{get;}public partial string 名前{get;}public partial int 単価{get;}public partial int 在庫数{get;}}
         public partial struct 顧客{[Key] public partial int 顧客ID{get;}public partial string 名前{get;}public partial string 地域{get;}}
         public partial struct 注文{[Key] public partial int 注文ID{get;}public partial int 顧客ID{get;}}
         public partial struct 注文明細{[Key] public partial int 注文ID{get;}[Key] public partial int 行番号{get;}public partial int 商品ID{get;}public partial int 数量{get;}public partial long 小計{get;}}
        }
        """;

    private const string OptimizationViews="""
        // 条件の分解と自然結合の片側への押し下げ：単価は右(商品)だけ、数量は左(注文明細)だけ。
        高い商品の明細 =
            注文明細
            join 商品
            where 単価 >= 100 && 数量 >= 2
            project 注文ID, 行番号, 名前

        // 結合する列だけの条件は両側へ。
        商品1の明細 =
            注文明細
            join 商品
            where 商品ID == 1
            project 注文ID, 行番号, 数量

        // 射影を越えて計算列を式に置き換える。整数の掛け算(あふれると例外)を含むので、結合の下へは移さない。
        金額の大きい明細 =
            注文明細
            join 商品
            project 注文ID, 行番号, 金額 = 単価 * 数量
            where 金額 >= 200

        // 結合キーの取り出し(顧客ID == 客)と、条件つき結合の片側(地域)への押し下げ。
        東京の顧客の注文 =
            注文
            join on true
                顧客
                rename 顧客ID -> 客
            where 顧客ID == 客 && 地域 == "東京"
            project 注文ID, 名前

        // 和の両側へ。
        東京か注文ありの一部 =
            顧客
            where 地域 == "東京"
            union
                顧客
                matching 注文
            where 顧客ID != 1
            project 顧客ID, 名前

        // 差の両側へ。
        注文の無い顧客の一部 =
            顧客
            except
                顧客
                matching 注文
            where 顧客ID != 2

        // キーの列だけの条件はグループの前へ、集約の列を使う条件はグループの後に残す。
        商品ごとの大きい売上 =
            注文明細
            group 商品ID
                合計 = sum(小計)
            where 商品ID != 2 && 合計 > 100

        // 商の結果の列だけの条件は左へ(右へは移さない)。
        高い商品を全部買った顧客の一部 =
            注文明細
            join 注文
            project 顧客ID, 商品ID
            divide
                商品
                where 単価 >= 100
                project 商品ID
            where 顧客ID != 2

        // 例外になりうる条件(0 で割る)は、前の条件より先に評価しない。在庫数 0 の みかん がある。
        在庫ありの割り算 =
            商品
            where 在庫数 != 0 && 単価 / 在庫数 >= 50
            project 名前

        // 片方の条件は商品の側へ移り、割り算は結合の後に残る。
        明細と在庫 =
            注文明細
            join 商品
            where 在庫数 != 0 && 小計 / 在庫数 > 50
            project 注文ID, 行番号
        """;

    // 手で計算した答え(行は record struct の ToString を並べ替えて ; でつなぐ)。
    private static readonly string[] OptimizationAnswers=[
        "高い商品の明細=高い商品の明細 { 注文ID = 10, 行番号 = 1, 名前 = りんご };高い商品の明細 { 注文ID = 12, 行番号 = 1, 名前 = りんご }",
        "商品1の明細=商品1の明細 { 注文ID = 10, 行番号 = 1, 数量 = 2 };商品1の明細 { 注文ID = 11, 行番号 = 1, 数量 = 1 };商品1の明細 { 注文ID = 12, 行番号 = 1, 数量 = 3 }",
        "金額の大きい明細=金額の大きい明細 { 注文ID = 10, 行番号 = 1, 金額 = 200 };金額の大きい明細 { 注文ID = 10, 行番号 = 3, 金額 = 300 };金額の大きい明細 { 注文ID = 12, 行番号 = 1, 金額 = 300 }",
        "東京の顧客の注文=東京の顧客の注文 { 注文ID = 10, 名前 = 佐藤 };東京の顧客の注文 { 注文ID = 11, 名前 = 佐藤 }",
        "東京か注文ありの一部=東京か注文ありの一部 { 顧客ID = 2, 名前 = 鈴木 };東京か注文ありの一部 { 顧客ID = 3, 名前 = 田中 }",
        "注文の無い顧客の一部=注文の無い顧客の一部 { 顧客ID = 3, 名前 = 田中, 地域 = 東京 }",
        "商品ごとの大きい売上=商品ごとの大きい売上 { 商品ID = 1, 合計 = 600 };商品ごとの大きい売上 { 商品ID = 3, 合計 = 300 }",
        "高い商品を全部買った顧客の一部=高い商品を全部買った顧客の一部 { 顧客ID = 1 }",
        "在庫ありの割り算=在庫ありの割り算 { 名前 = ぶどう }",
        "明細と在庫=明細と在庫 { 注文ID = 10, 行番号 = 3 };明細と在庫 { 注文ID = 12, 行番号 = 1 }",
    ];

    [Fact]
    public void OptimizationKeepsResultsAndTypes(){
        var rel=new[]{("C:/proj/RelOpt/商店DB/最適化.rel",OptimizationViews)};
        var(onDiagnostics,on,onOutput)=Generate(OptimizationSource,"RelOptOn",rel);
        var(offDiagnostics,off,offOutput)=Generate(OptimizationSource,"RelOptOff",rel,optimize:false);
        Assert.DoesNotContain(onDiagnostics,static item=>item.Severity==DiagnosticSeverity.Error);
        Assert.DoesNotContain(offDiagnostics,static item=>item.Severity==DiagnosticSeverity.Error);
        var onSource=Assert.Single(on,static text=>text.Contains("public static partial class 商店DBの関係問い合わせ",StringComparison.Ordinal));
        var offSource=Assert.Single(off,static text=>text.Contains("public static partial class 商店DBの関係問い合わせ",StringComparison.Ordinal));
        if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") is{Length:>0} root){
            File.WriteAllText(Path.Combine(root,"relational-stage5-on.g.cs"),onSource);
            File.WriteAllText(Path.Combine(root,"relational-stage5-off.g.cs"),offSource);
        }
        // 公開する型(行型とメンバーの宣言)は最適化で変わらない。
        Assert.Equal(Declarations(offSource),Declarations(onSource));
        // 10の呼び出しがどちらでも差し替えられている。
        foreach(var generated in new[]{on,off}){
            var interceptions=string.Join(Environment.NewLine,generated).Split("InterceptsLocationAttribute(1,").Length-1;
            Assert.True(interceptions>=10,$"差し替え {interceptions} 件");
        }
        Assert.Equal(OptimizationAnswers,Run(onOutput,"RelOpt.Entry"));
        Assert.Equal(OptimizationAnswers,Run(offOutput,"RelOpt.Entry"));
        // 狙いの形：条件が結合・グループ・集合演算・商の前(下)へ移る(結合の前の条件は行そのものを読み、結合の後の条件は組の Item1・Item2 を読む)。
        // 例外になりうる条件は結合の後に残る。
        Assert.Contains("(行.単価>=100)",Body(onSource,"高い商品の明細"),StringComparison.Ordinal);
        Assert.Contains("(行.数量>=2)",Body(onSource,"高い商品の明細"),StringComparison.Ordinal);
        Assert.Contains("行.Item2.単価>=100",Body(offSource,"高い商品の明細"),StringComparison.Ordinal);
        Assert.Equal(2,Count(Body(onSource,"商品1の明細"),"(行.商品ID==1)"));
        Assert.Contains("Item2.単価*行.Item1.数量)>=200",Body(onSource,"金額の大きい明細"),StringComparison.Ordinal);
        Assert.Contains("(行.地域==\"東京\")",Body(onSource,"東京の顧客の注文"),StringComparison.Ordinal);
        Assert.DoesNotContain("static 行=>0",Body(onSource,"東京の顧客の注文"),StringComparison.Ordinal);
        Assert.Contains("static 行=>0",Body(offSource,"東京の顧客の注文"),StringComparison.Ordinal);
        Assert.True(Count(Body(onSource,"東京か注文ありの一部"),"(行.顧客ID!=1)")>=2);
        Assert.True(Count(Body(onSource,"注文の無い顧客の一部"),"(行.顧客ID!=2)")>=2);
        Assert.True(Before(Body(onSource,"商品ごとの大きい売上"),"商品ID!=2","GroupBy"));
        Assert.True(Before(Body(onSource,"商品ごとの大きい売上"),"GroupBy",">100"));
        Assert.True(Before(Body(onSource,"高い商品を全部買った顧客の一部"),"顧客ID!=2","Except"));
        Assert.True(Before(Body(onSource,"在庫ありの割り算"),"在庫数!=0","/行.在庫数"));
        Assert.Contains("(行.在庫数!=0)",Body(onSource,"明細と在庫"),StringComparison.Ordinal);
        Assert.Contains("/行.Item2.在庫数",Body(onSource,"明細と在庫"),StringComparison.Ordinal);
    }

    // 最適化を止めても、見本の17の定義(再帰を含む)は見本の答えと同じ。
    [Fact]
    public void SampleDefinitionsMatchWithoutOptimization(){
        var(diagnostics,_,output)=Generate(SampleSource,"RelSampleOff",[
            ("C:/proj/RelSample/見本.rel",SampleViews1+"\n"+SampleViews2),
        ],optimize:false);
        Assert.DoesNotContain(diagnostics,static item=>item.Severity==DiagnosticSeverity.Error);
        Assert.Equal(SampleAnswers,Run(output,"RelSample.Entry"));
    }

    private static string[] Declarations(string source)=>source.Split('\n')
        .Where(static line=>line.Contains("record struct",StringComparison.Ordinal)||line.Contains("public global::Seamless.Collections.ISet<",StringComparison.Ordinal))
        .Select(static line=>line.Trim()).ToArray();

    // 定義1つの本体(#line から #line default まで)。
    private static string Body(string source,string name){
        foreach(var part in source.Split("#line default",StringSplitOptions.None)){
            if(part.Contains("> "+name+"=>",StringComparison.Ordinal)){
                return part;
            }
        }
        throw new InvalidOperationException("定義が無い: "+name);
    }

    private static bool Before(string text,string first,string second){
        var a=text.IndexOf(first,StringComparison.Ordinal);
        var b=text.IndexOf(second,StringComparison.Ordinal);
        Assert.True(a>=0,first+" が無い"+Environment.NewLine+text);
        Assert.True(b>=0,second+" が無い"+Environment.NewLine+text);
        return a<b;
    }

    private static int Count(string text,string value)=>text.Split(value).Length-1;
}

// 論理最適化を止める設定(MSBuild のプロパティ SeamlessRelationalOptimization=false と同じ)。
internal sealed class RelOptimizationOff:AnalyzerConfigOptionsProvider{
    public override AnalyzerConfigOptions GlobalOptions{get;}=new RelOption("build_property.SeamlessRelationalOptimization","false");

    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)=>new RelOption("","");

    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)=>new RelOption("","");
}

internal sealed class RelOption(string key,string value):AnalyzerConfigOptions{
    public override bool TryGetValue(string name,[System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? result){
        if(key.Length>0&&name==key){
            result=value;
            return true;
        }
        result=null;
        return false;
    }
}
