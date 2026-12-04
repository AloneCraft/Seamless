using System;
namespace Seamless.Execution;
/*
候補 32j のうち、公開クエリの常駐・型付き複合キー等値結合。

校正案
同じ読取スナップショットで、通常入口から全行取得までの固定ハッシュ、型付き主キー探索、
予約付きハッシュを比較する。適用には計画で証明したキーの等値性と、実行条件に一致する校正が必要。
選択後、読取スナップショットで得た右入力の件数から必要量を求め、入力を消費する前に作業メモリを予約する。
予約や作業領域の確保に失敗したときは型付き主キー探索で続行する。

代表結果
実行 eebc079c-76ba-4af8-b7f0-59c30085c592。固定 Release、1 論理 CPU、各対照と交互に 8 組。
自動と固定の全行取得時間の組内差の中央値（自動 − 固定、ms）
                                  シード29・1,024結果行    シード17・3,584結果行
    固定ハッシュ                             -0.268                   -0.527
    固定主キー探索                           -3.823                   -1.616
    固定の予約付きハッシュ                   -0.036                   -0.034
両条件とも予約付きハッシュが発動し、全行と出現回数が一致した。
固定の予約付きハッシュとの組内差の範囲は両条件でゼロをまたいだ。

採否
この比較時点では未判定。正式な採否は採否台帳の候補 32j に記録する。
*/
internal static class 予約付きハッシュ戦略{
    internal static bool 校正を使用できるか(取り込み結合費用校正 校正,型付き複合キー結合費用校正 複合キー校正)=>有効な計測時間か(校正.HashMilliseconds)&&有効な計測時間か(校正.PrimaryKeyMilliseconds)&&有効な計測時間か(複合キー校正.ReservedMilliseconds)&&複合キー校正 is{ReservedBytes:>0,HashLookupPayloadBytes:>0};
    internal static ImportedJoinLookupRoute 方式を選択する(取り込み結合費用校正 校正,
        型付き複合キー結合費用校正 複合キー校正,double 許容遅延率){
        var ハッシュ時間=校正.HashMilliseconds;
        var 主キー探索時間=校正.PrimaryKeyMilliseconds;
        var 予約付きハッシュ時間=複合キー校正.ReservedMilliseconds;
        var 最速時間=Math.Min(予約付きハッシュ時間,Math.Min(ハッシュ時間,主キー探索時間));
        if(ImportedJoinComparison.相対遅延率を求める(主キー探索時間,最速時間)<=許容遅延率)
            return ImportedJoinLookupRoute.PrimaryKeyTypedCalibrated;
        if(予約付きハッシュ時間==最速時間&&予約付きハッシュ時間<ハッシュ時間||
            複合キー校正.ReservedBytes<複合キー校正.HashLookupPayloadBytes&&ImportedJoinComparison.相対遅延率を求める(予約付きハッシュ時間,最速時間)<=許容遅延率)
            return ImportedJoinLookupRoute.HashReservedTypedCalibrated;
        return ImportedJoinLookupRoute.HashCalibrated;
    }
    private static bool 有効な計測時間か(double 時間)=>double.IsFinite(時間)&&時間>0;
}
