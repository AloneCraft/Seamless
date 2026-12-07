using Microsoft.CodeAnalysis;
namespace Test.Seamless.Database.Relational;

// 連携設計の段階4：見本(Document/関係代数言語/見本.md)のデータと定義をそのまま訳して動かし、見本に手で計算して書いた答えと比べる。
// 演算ごとに1つ以上：選択・射影・関数・列を足す/除く・自然結合・グループ集約・改名・条件つきの結合・半結合・反結合・和・共通部分・差・商(除数が空を含む)・キーなしの集約(空の入力を含む)・再帰。
public sealed partial class RelationalCSharpWriter{
    private const string SampleSource="""
        using System;using System.Collections.Generic;using System.Linq;using Seamless.Collections;using Seamless.Database;using Seamless.FLinq;using Seamless.Linq;
        namespace RelSample{
         internal static partial class DatabaseGenerator;
         public sealed partial class 商店DB(DatabaseContainerOptions options):DatabaseContainer(options){}
         // FLinq は静的クラスの中を展開しないので、普通のクラスのインスタンスメソッドにする。
         public sealed class Entry{
          [LinqIntercept(true)]public Views.在庫切れ商品[] V01(商店DB.Reader r)=>r.在庫切れ商品.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Relations.注文[] V02(商店DB.Reader r)=>r.顧客の注文(1).AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.在庫金額一覧[] V03(商店DB.Reader r)=>r.在庫金額一覧.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.商品別売上[] V04(商店DB.Reader r)=>r.商品別売上.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.明細と商品名[] V05(商店DB.Reader r)=>r.明細と商品名.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.注文のある顧客[] V06(商店DB.Reader r)=>r.注文のある顧客.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.注文の無い顧客[] V07(商店DB.Reader r)=>r.注文の無い顧客.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.東京か注文あり[] V08(商店DB.Reader r)=>r.東京か注文あり.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.東京で注文あり[] V09(商店DB.Reader r)=>r.東京で注文あり.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.東京で注文なし[] V10(商店DB.Reader r)=>r.東京で注文なし.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.全商品を買った顧客[] V11(商店DB.Reader r)=>r.全商品を買った顧客.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.高い在庫の商品を全部買った顧客[] V12(商店DB.Reader r)=>r.高い在庫の商品を全部買った顧客.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.明細の集計[] V13(商店DB.Reader r)=>r.明細の集計.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.大口明細の集計[] V14(商店DB.Reader r)=>r.大口明細の集計.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.明細の件数[] V15(商店DB.Reader r)=>r.明細の件数.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.商品の種類[] V16(商店DB.Reader r)=>r.商品の種類.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.含まれる部品[] V17(商店DB.Reader r)=>r.含まれる部品.AsEnumerable().ToArray();
          public static string[] Run(){
           using var db=new 商店DB(DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20});
           db.商品=[new(new(1),"りんご",100,5),new(new(2),"みかん",80,0),new(new(3),"ぶどう",300,2)];
           db.顧客=[new(new(1),"佐藤","東京"),new(new(2),"鈴木","大阪"),new(new(3),"田中","東京")];
           db.注文=[new(new(10),1),new(new(11),1),new(new(12),2)];
           db.注文明細=[new(new(10,1),1,2,200),new(new(10,2),2,1,80),new(new(10,3),3,1,300),new(new(11,1),1,1,100),new(new(12,1),1,3,300)];
           // 全列がキーの Relation は、キーの型(全部の列)を1つ受け取って作る。
           db.部品構成=[new(new("車","車体")),new(new("車","エンジン")),new(new("エンジン","ピストン")),new(new("ピストン","リング"))];
           using var r=db.BeginRead();
           var entry=new Entry();
           return [
            "在庫切れ商品="+Text(entry.V01(r).Select(static x=>$"{x.商品ID} {x.名前} {x.在庫数}")),
            "顧客の注文(1)="+Text(entry.V02(r).Select(static x=>$"{x.注文ID} {x.顧客ID}")),
            "在庫金額一覧="+Text(entry.V03(r).Select(static x=>$"{x.商品ID} {x.名前} {x.在庫数} {x.在庫金額}")),
            "商品別売上="+Text(entry.V04(r).Select(static x=>$"{x.商品ID} {x.名前} {x.数量計} {x.売上}")),
            "明細と商品名="+Text(entry.V05(r).Select(static x=>$"{x.注文ID} {x.行番号} {x.商品名} {x.金額}")),
            "注文のある顧客="+Text(entry.V06(r).Select(static x=>$"{x.顧客ID} {x.名前} {x.地域}")),
            "注文の無い顧客="+Text(entry.V07(r).Select(static x=>$"{x.顧客ID} {x.名前} {x.地域}")),
            "東京か注文あり="+Text(entry.V08(r).Select(static x=>$"{x.顧客ID} {x.名前}")),
            "東京で注文あり="+Text(entry.V09(r).Select(static x=>$"{x.顧客ID} {x.名前}")),
            "東京で注文なし="+Text(entry.V10(r).Select(static x=>$"{x.顧客ID} {x.名前}")),
            "全商品を買った顧客="+Text(entry.V11(r).Select(static x=>$"{x.顧客ID}")),
            "高い在庫の商品を全部買った顧客="+Text(entry.V12(r).Select(static x=>$"{x.顧客ID}")),
            "明細の集計="+Text(entry.V13(r).Select(static x=>$"{x.件数} {x.合計}")),
            "大口明細の集計="+Text(entry.V14(r).Select(static x=>$"{x.件数} {x.合計}")),
            "明細の件数="+Text(entry.V15(r).Select(static x=>$"{x.件数}")),
            "商品の種類="+Text(entry.V16(r).Select(static x=>$"{x.件数}")),
            "含まれる部品="+Text(entry.V17(r).Select(static x=>$"{x.親部品} {x.子部品}")),
           ];
          }
          private static string Text(IEnumerable<string> items)=>string.Join(";",items.OrderBy(static x=>x,StringComparer.Ordinal));
         }
        }
        namespace RelSample.Relations{
         public partial struct 商品{[Key] public partial int 商品ID{get;}public partial string 名前{get;}public partial int 単価{get;}public partial int 在庫数{get;}}
         public partial struct 顧客{[Key] public partial int 顧客ID{get;}public partial string 名前{get;}public partial string 地域{get;}}
         public partial struct 注文{[Key] public partial int 注文ID{get;}public partial int 顧客ID{get;}}
         public partial struct 注文明細{[Key] public partial int 注文ID{get;}[Key] public partial int 行番号{get;}public partial int 商品ID{get;}public partial int 数量{get;}public partial long 小計{get;}}
         // [Key] が無いので全列がキー(見本の「全列がキー」の Relation)。
         public partial struct 部品構成{public partial string 親部品{get;}public partial string 子部品{get;}}
        }
        """;

    // 見本の1〜11章の定義(書き方は見本のまま)。ファイルを2つに分け、別のファイルの定義を名前で使う。
    private const string SampleViews1="""
        在庫切れ商品 =
            商品
            where 在庫数 == 0
            project 商品ID, 名前, 在庫数

        顧客の注文(顧客ID: int) =
            注文
            where 顧客ID == @顧客ID

        在庫金額一覧 =
            商品
            extend 在庫金額 = 単価 * 在庫数
            remove 単価

        商品別売上 =
            注文明細
            join 商品
            group 商品ID, 名前
                数量計 = sum(数量)
                売上   = sum(小計)

        明細と商品名 =
            注文明細
            join on 商品ID == 品番
                商品
                rename 商品ID -> 品番, 名前 -> 商品名
            project 注文ID, 行番号, 商品名, 金額 = 単価 * 数量

        注文のある顧客 = 顧客 |> matching 注文
        注文の無い顧客 = 顧客 |> not matching 注文
        """;

    private const string SampleViews2="""
        東京の顧客 = 顧客 |> where 地域 == "東京"

        東京か注文あり = 東京の顧客 |> union 注文のある顧客
        東京で注文あり = 東京の顧客 |> intersect 注文のある顧客
        東京で注文なし = 東京の顧客 |> except 注文のある顧客

        全商品を買った顧客 =
            注文明細
            join 注文
            project 顧客ID, 商品ID
            divide
                商品
                project 商品ID

        高い在庫の商品を全部買った顧客 =
            注文明細
            join 注文
            project 顧客ID, 商品ID
            divide
                商品
                where 在庫数 > 100
                project 商品ID

        明細の集計 =
            注文明細
            group
                件数 = count()
                合計 = sum(小計)

        大口明細の集計 =
            注文明細
            where 数量 > 10
            group
                件数 = count()
                合計 = sum(小計)

        明細の件数 =
            注文明細
            group
                件数 = count()

        商品の種類 =
            注文明細
            project 商品ID
            group
                件数 = count()

        rec 含まれる部品 =
            部品構成
            union
                含まれる部品
                join
                    部品構成
                    rename 親部品 -> 子部品, 子部品 -> 孫部品
                project 親部品, 子部品 = 孫部品
        """;

    // 見本に手で計算して書いた答え(行は並べ替えて ; でつなぐ)。
    private static readonly string[] SampleAnswers=[
        "在庫切れ商品=2 みかん 0",
        "顧客の注文(1)=10 1;11 1",
        "在庫金額一覧=1 りんご 5 500;2 みかん 0 0;3 ぶどう 2 600",
        "商品別売上=1 りんご 6 600;2 みかん 1 80;3 ぶどう 1 300",
        "明細と商品名=10 1 りんご 200;10 2 みかん 80;10 3 ぶどう 300;11 1 りんご 100;12 1 りんご 300",
        "注文のある顧客=1 佐藤 東京;2 鈴木 大阪",
        "注文の無い顧客=3 田中 東京",
        "東京か注文あり=1 佐藤;2 鈴木;3 田中",
        "東京で注文あり=1 佐藤",
        "東京で注文なし=3 田中",
        "全商品を買った顧客=1",
        "高い在庫の商品を全部買った顧客=1;2",
        "明細の集計=5 980",
        "大口明細の集計=",
        "明細の件数=5",
        "商品の種類=3",
        "含まれる部品=エンジン ピストン;エンジン リング;ピストン リング;車 エンジン;車 ピストン;車 リング;車 車体",
    ];

    [Fact]
    public void SampleDefinitionsMatchTheHandComputedAnswers(){
        var(diagnostics,generated,output)=Generate(SampleSource,"RelSampleCase",[
            ("C:/proj/RelSample/商店DB/商品.rel",SampleViews1),
            ("C:/proj/RelSample/商店DB/顧客.rel",SampleViews2),
        ]);
        if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") is{Length:>0} root){
            File.WriteAllText(Path.Combine(root,"relational-stage4.g.cs"),string.Join(Environment.NewLine,generated));
        }
        Assert.DoesNotContain(diagnostics,static item=>item.Severity==DiagnosticSeverity.Error);
        // 17の呼び出しがどれも差し替えられている(展開されずに元の Set の実装で動く空振りを防ぐ)。
        var interceptions=string.Join(Environment.NewLine,generated).Split("InterceptsLocationAttribute(1,").Length-1;
        Assert.True(interceptions>=17,$"差し替え {interceptions} 件"+Environment.NewLine+string.Join(Environment.NewLine,diagnostics.Where(static item=>item.Severity>=DiagnosticSeverity.Warning).Select(static item=>item.ToString())));
        Assert.Equal(SampleAnswers,Run(output,"RelSample.Entry"));
    }
}
