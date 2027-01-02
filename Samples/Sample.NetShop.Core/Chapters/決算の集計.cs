using Seamless.FLinq;

namespace Sample.NetShop.Core;

public sealed record 決算結果(月別売上[]月別,顧客別売上[]上位顧客){
    // Span の比較は FLinq の展開対象外なので、置き換えを止める(止めないと実行時に例外になる)。
    [LinqIntercept(false)]
    public bool 一致するか(決算結果 相手)=>
        this.月別.AsSpan().SequenceEqual(相手.月別)&&this.上位顧客.AsSpan().SequenceEqual(相手.上位顧客);
}

/// <summary>
/// 決算の集計(月別売上と売上上位10顧客)を2通りで書いたもの。
/// </summary>
public sealed class 決算の集計{
    public const int 上位件数=10;

    [LinqIntercept(false)]
    public 決算結果 通常LINQで集計(IEnumerable<注文イベント>注文)=>new(
        注文.GroupBy(x=>x.月,x=>x.金額).Select(g=>new 月別売上(g.Key,g.Sum())).OrderBy(x=>x.月).ToArray(),
        注文.GroupBy(x=>x.顧客ID,x=>x.金額).Select(g=>new 顧客別売上(g.Key,g.Sum()))
            .OrderByDescending(x=>x.金額).ThenBy(x=>x.顧客ID).Take(上位件数).ToArray());

    public 決算結果 FLinqで集計(IEnumerable<注文イベント>注文)=>new(
        注文.GroupBy(x=>x.月,x=>x.金額).Select(g=>new 月別売上(g.Key,g.Sum())).OrderBy(x=>x.月).ToArray(),
        注文.GroupBy(x=>x.顧客ID,x=>x.金額).Select(g=>new 顧客別売上(g.Key,g.Sum()))
            .OrderByDescending(x=>x.金額).ThenBy(x=>x.顧客ID).Take(上位件数).ToArray());

    public 計測結果<決算結果> FLinqで集計を計測(IEnumerable<注文イベント>注文,int 回数=3)=>
        計測.実行(()=>this.FLinqで集計(注文),回数);

    public 計測結果<決算結果> 通常LINQで集計を計測(IEnumerable<注文イベント>注文,int 回数=3)=>
        計測.実行(()=>this.通常LINQで集計(注文),回数);
}
