namespace Management.Tests;

/// <summary>新しいビューの雛形の本体。空の集合を返し、書き方の例をコメントで示す。</summary>
internal static class StarterViewBody{
    internal static string Create(string name){
        var type=name.StartsWith("global::",StringComparison.Ordinal)?name:"@"+name;
        return "// メソッド構文\n"+
            "// return q.スキーマ名.テーブル名.Select(row => new "+type+"(row.Id));\n"+
            "// クエリ構文\n"+
            "// return from a in q.スキーマ名.テーブル名\n"+
            "//        select new "+type+"(a.Id);\n"+
            "return global::Seamless.Linq.Set.Empty<"+type+">();";
    }
}
