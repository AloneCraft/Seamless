namespace Seamless.Database.SqlTranslation;
/// <summary>
/// 問い合わせの行が重なりうるかを決める。ビューと表を返す関数の戻り値、C# の演算の選び方、派生表の行の持ち方は、すべてここの答えに従う。
/// 根拠は Document/refactoring-designs/20261224-素直なCSharpへの変換.md の「行の重複と戻り値の型」。
/// </summary>
internal static class RowRepetition{
    /// <summary>
    /// 結果を ISet&lt;行&gt; にできるか。設計書の4つの形(DISTINCT、UNION、GROUP BY のキーを全部返す SELECT、
    /// 主キーの列を全部返す1つの表の SELECT)だけを、重ならないと証明できるものとする。
    /// </summary>
    /// <remarks>
    /// C# の行の等値は、SQL の等値と同じか、それより細かく分ける(大文字と小文字・全角と半角・後ろの空白だけが違う文字は、C# では違う行)。
    /// そのため、SQL で違う2つの行が C# で1つになることはない。
    /// </remarks>
    internal static bool ReturnsSet(BoundQuery query)=>query switch{
        BoundSetQuery set=>set.Operation==SetOperation.Union&&!set.All,
        BoundSelect{Top:not null}=>false,
        BoundSelect{Distinct:true}=>true,
        BoundSelect{GroupBy.Count:>0} select=>ReturnsEveryKey(select),
        BoundSelect select=>ReturnsPrimaryKey(select),
        _=>false
    };
    /// <summary>派生表の行が、元の行を表す目印なしで重ならないか。1行だけの集約、INTERSECT、EXCEPT も重ならない。</summary>
    internal static bool IsSet(BoundQuery query)=>query switch{
        BoundSetQuery set=>!set.All,
        BoundSelect{Top:null,Distinct:false,HasAggregates:true,GroupBy.Count:0}=>true,
        BoundSelect{Distinct:false,GroupBy.Count:0}=>false,
        _=>ReturnsSet(query)
    };
    /// <summary>
    /// 派生表の行に、元の行を表す目印を足せば重ならなくなるか。元の行そのものが重なりうるときは、目印も同じになるので使えない。
    /// </summary>
    internal static bool CanMark(BoundQuery query)=>query switch{
        BoundSetQuery{Operation:SetOperation.Union,All:true} set=>CanMark(set.Left)&&CanMark(set.Right),
        BoundSelect{Top:null,Distinct:false,HasAggregates:false,GroupBy.Count:0} select=>!Repeats(select.From),
        _=>false
    };
    /// <summary>FROM の行が重なりうるか。重ならないのは、物理表と、それだけから作った行。ビューは、戻り値の型によらず重なりうるものとして読む。手続きの中だけの表も、同じ値の行を別の行として持つ。</summary>
    internal static bool Repeats(BoundFrom from)=>from switch{
        BoundTableFrom table=>table.Row.Relation.IsWorkTable||table.Row is{LocalSource:null,Relation.IsView:true},
        BoundFilteredTableFrom filtered=>Repeats(filtered.Table),
        BoundExpandedViewFrom=>true,
        BoundDerivedFrom derived=>!derived.Identity&&!IsSet(derived.Query),
        BoundJoinFrom{Right:BoundNodesFrom} apply=>Repeats(apply.Left),
        BoundJoinFrom join=>Repeats(join.Left)||Repeats(join.Right),
        _=>false
    };
    // 1つの組から1行ができるので、キーの値が全部入っていれば重ならない。ROLLUP の小計の行は、キーが NULL の行と同じになりうる。
    private static bool ReturnsEveryKey(BoundSelect select)=>
        select.Scope.RollupKeys is null&&select.GroupBy.All(key=>select.SelectItems.Any(item=>Unchanged(item.Expression)==Unchanged(key)));
    private static bool ReturnsPrimaryKey(BoundSelect select)=>
        !select.HasAggregates&&select.From is BoundTableFrom{AsOf:null,Row:{LocalSource:null,Relation:{IsView:false,PrimaryKey:{Count:>0} keys}} row}
        &&keys.All(key=>select.SelectItems.Any(item=>Unchanged(item.Expression) is BoundColumn column&&ReferenceEquals(column.Row,row)&&column.Column.Name==key));
    // 照合順序の名札だけを付け替える変換は、値を変えない。ほかの変換は、違う値が同じになりうる。
    private static BoundExpression Unchanged(BoundExpression expression){
        while(expression is BoundConvert{Style:-1} relabel){expression=relabel.Operand;}
        return expression;
    }
}
