namespace Seamless.Database;

/// <summary>保存された表。自分の型を知っているので、受け取った処理へ型付きで渡す。</summary>
internal interface IStoredTable{
    TResult Accept<TResult>(IStoredTableVisitor<TResult> visitor);
}

internal interface IStoredTableVisitor<TResult>{
    TResult Keyed<TKey,TRow>(StoredTable<TKey,TRow> table) where TKey:struct where TRow:struct;
    TResult FullRow<TRow>(StoredTable<TRow> table) where TRow:struct;
    /// <summary>生成した行ではない、クラスの行を持つ表。</summary>
    TResult Reference<TRow>(StoredTable<TRow> table) where TRow:notnull=>throw new NotSupportedException("行の型は構造体で宣言してください: "+typeof(TRow));
}

/// <summary>行全体をキーにする表の行は、構造体とは限らない。構造体なら、そのことが分かる入口を型ごとに1回だけ選ぶ。</summary>
internal abstract class FullRowDispatch<TRow> where TRow:notnull{
    internal static FullRowDispatch<TRow> Current{get;}=(FullRowDispatch<TRow>)Activator.CreateInstance(
        (typeof(TRow).IsValueType?typeof(StructDispatch<>):typeof(ReferenceDispatch<>)).MakeGenericType(typeof(TRow)))!;
    internal abstract TResult Accept<TResult>(StoredTable<TRow> table,IStoredTableVisitor<TResult> visitor);
}
internal sealed class StructDispatch<TRow>:FullRowDispatch<TRow> where TRow:struct{
    internal override TResult Accept<TResult>(StoredTable<TRow> table,IStoredTableVisitor<TResult> visitor)=>visitor.FullRow(table);
}
internal sealed class ReferenceDispatch<TRow>:FullRowDispatch<TRow> where TRow:notnull{
    internal override TResult Accept<TResult>(StoredTable<TRow> table,IStoredTableVisitor<TResult> visitor)=>visitor.Reference(table);
}
