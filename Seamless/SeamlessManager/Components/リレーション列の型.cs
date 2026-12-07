namespace Seamless.Management.Components;

/// <summary>
/// リレーションの列に画面で選べる型。リレーションの列は NULL を持たず、型は参照を含まない型(blittable)か string だけ
/// (Document/関係代数言語/RelationとManagerの設計.md の3b)。画面では ? を付けた型と配列を外す。
/// 候補に無い型を書いたときは、DB の生成器がビルドで止める(作成後に Table から切り替えた表も同じ)。
/// </summary>
internal static class リレーション列の型{
    public static bool 使えるか(string 型){
        var 文字=型.Trim();
        return !文字.EndsWith('?')&&!文字.EndsWith("[]",StringComparison.Ordinal);
    }
    public static string[] 候補(IEnumerable<string> 型候補)=>型候補.Where(使えるか).ToArray();
    public static string 使えない案内(string 列,string 型)=>表示文言.取得("リレーションの列 {0} の型 {1} は使えません。リレーションの列は NULL を持たず(? を付けない)、配列にできません。",列,型);
}
