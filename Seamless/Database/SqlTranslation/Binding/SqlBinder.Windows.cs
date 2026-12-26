using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
namespace Seamless.Database.SqlTranslation;
internal sealed partial class SqlBinder{
    // ---- OVER ----
    // OVER を書ける所(SELECT の列と ORDER BY)を読んでいる間の、その SELECT の範囲。
    private BoundScope? windowScope;
    private T WithWindows<T>(BoundScope? scope,Func<T> read){
        var enclosing=this.windowScope;
        this.windowScope=scope;
        try{return read();}finally{this.windowScope=enclosing;}
    }
    private BoundWindow BindWindow(string name,FunctionCall call,OverClause over,BoundScope scope,bool aggregateAllowed){
        if(this.windowScope!=scope){throw Unsupported(call,"SQLT091","ここでは使えない OVER。使えるのは SELECT の列と ORDER BY だけで、別の集計や OVER の中には書けない(本物ではエラー 4108・4109)");}
        if(over.WindowName is not null){throw Unsupported(over,"SQLT091","WINDOW 句の名前を使う OVER。OVER の中に直接書けば変換できる");}
        if(call.IgnoreRespectNulls is{Count:>0}){throw Unsupported(call,"SQLT091",$"{name} の IGNORE NULLS・RESPECT NULLS");}
        if(call.WithinGroupClause is not null){throw Unsupported(call,"SQLT092","WITHIN GROUP(段階3)");}
        return this.WithWindows(null,Read);

        BoundWindow Read(){
            BoundExpression[] partition=[..over.Partitions.Select(item=>{
                var value=this.BindScalar(item,scope,aggregateAllowed);
                this.CollationOf(item,value);
                return value;
            })];
            var order=(over.OrderByClause?.OrderByElements??[]).Select(element=>{
                var key=this.BindScalar(element.Expression,scope,aggregateAllowed);
                var value=key;
                while(value is BoundConvert convert){value=convert.Operand;}
                if(value is BoundLiteral&&BoundTree.QueryOf(value) is null){throw Unsupported(element,"SQLT091","OVER の ORDER BY に書いた定数(本物ではエラー 5308・5309)");}
                this.CollationOf(element,key);
                return(key,element.SortOrder==SortOrder.Descending);
            }).ToArray();
            switch(name){
                case "ROW_NUMBER" or "RANK" or "DENSE_RANK":
                    if(order.Length==0||over.WindowFrameClause is not null||call.Parameters.Count!=0){throw Unsupported(over,"SQLT091",$"{name} の OVER。ORDER BY が要り、ROWS・RANGE は書けない(本物ではエラー 4112・10752)");}
                    return new(name,[],partition,order,null,SqlTypeRules.BigInt);
                case "LAG" or "LEAD":{
                    if(order.Length==0||over.WindowFrameClause is not null||call.Parameters.Count is not(1 or 2 or 3)){throw Unsupported(over,"SQLT091",$"{name} の OVER。ORDER BY が要り、ROWS・RANGE は書けない(本物ではエラー 4112・10752)");}
                    var value=this.BindScalar(call.Parameters[0],scope,aggregateAllowed);
                    if(SqlTypeRules.IsNull(value.Type)){throw Unsupported(call,"SQLT091",$"型の決まらない NULL の {name}");}
                    var offset=1;
                    if(call.Parameters.Count>1&&(Unwrap(call.Parameters[1]) is not IntegerLiteral number||!int.TryParse(number.Value,NumberStyles.None,CultureInfo.InvariantCulture,out offset))){
                        throw Unsupported(call.Parameters[1],"SQLT091",$"{name} の2つ目の値。0 以上の整数の定数だけを変換できる");
                    }
                    var missing=call.Parameters.Count>2?this.BindScalar(call.Parameters[2],scope,aggregateAllowed):new BoundLiteral("null",SqlTypeRules.Null);
                    return new(name,[value,this.Convert(missing,value.Type,call)],partition,order,null,value.Type){Offset=offset};
                }
                case "COUNT" or "COUNT_BIG" or "SUM" or "AVG" or "MIN" or "MAX":{
                    if(call.UniqueRowFilter==UniqueRowFilter.Distinct){throw Unsupported(call,"SQLT091","DISTINCT と OVER の組み合わせ(本物ではエラー 10759)");}
                    var aggregate=this.BindAggregate(name,call,scope,aggregateAllowed);
                    var frame=order.Length==0?null:this.Frame(over.WindowFrameClause);
                    return new(name=="COUNT_BIG"?"COUNT":name,aggregate.Argument is{} value?[value]:[],partition,frame is null?[]:order,frame,aggregate.Type);
                }
                default:throw Unsupported(call,"SQLT091",$"{name} の OVER。変換できるのは ROW_NUMBER・RANK・DENSE_RANK・LAG・LEAD と、COUNT・COUNT_BIG・SUM・AVG・MIN・MAX");
            }
        }
    }
    // ROWS・RANGE の範囲。組の全部を見る範囲は null。書かなければ、組の最初から、今の行と同じ順位の行まで。
    private BoundWindowFrame? Frame(WindowFrameClause? clause){
        if(clause is null){return new(false,null,0);}
        var rows=clause.WindowFrameType==WindowFrameType.Rows;
        var first=Edge(clause.Top);
        var last=clause.Bottom is{} bottom?Edge(bottom):0;
        return first is null&&last is null?null:new(rows,first,last);

        int? Edge(WindowDelimiter edge)=>edge.WindowDelimiterType switch{
            WindowDelimiterType.UnboundedPreceding or WindowDelimiterType.UnboundedFollowing=>null,
            WindowDelimiterType.CurrentRow=>0,
            WindowDelimiterType.ValuePreceding or WindowDelimiterType.ValueFollowing when rows&&Unwrap(edge.OffsetValue) is IntegerLiteral number
                &&int.TryParse(number.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var count)=>edge.WindowDelimiterType==WindowDelimiterType.ValuePreceding?-count:count,
            _=>throw Unsupported(edge,"SQLT091","OVER の範囲。行の数は整数の定数だけを変換できる")
        };
    }
    /// <summary>
    /// OVER のある SELECT を確かめ、番号や集計を付ける行がはっきりする形に分ける。
    /// SQL は、GROUP BY と HAVING の後、TOP の前に OVER を計算する。
    /// </summary>
    private BoundQuery SettleWindows(BoundQuery query,TSqlFragment at)=>query is BoundSelect select?this.SettleWindows(select,at):query;
    private BoundSelect SettleWindows(BoundSelect select,TSqlFragment at){
        var windows=select.SelectItems.Select(static item=>item.Expression).Concat((select.Top?.Order??[]).Select(static key=>key.Key)).SelectMany(BoundTree.Windows).ToArray();
        if(windows.Length==0){return select;}
        if(select.Scope.RollupKeys is not null){throw Unsupported(at,"SQLT091","ROLLUP と OVER の組み合わせ");}
        foreach(var window in windows){
            if(window.NeedsUniqueOrder&&!RowIdentity.Determines(select,[..window.Partition,..window.Order.Select(static key=>key.Key)])){
                throw Unsupported(at,"SQLT091",$"{window.Function} の OVER。PARTITION BY と ORDER BY の列だけでは、行の順番が1つに決まらない。"
                    +"同じ値の行の順番は SQL Server でも決まっていないので、ORDER BY の最後に主キーの列を足すと変換できる");
            }
        }
        if(select.Top is{} top){
            var inner=Copy(select,select.SelectItems);
            BoundExpression[] keys=[..top.Order.Select(static key=>key.Key)];
            inner.SelectItems.AddRange(keys.Select(static key=>new BoundSelectItem("",key)));
            var (outer,columns)=this.Around(this.SettleWindows(inner,at),select.Scope.Outer,at);
            var count=select.SelectItems.Count;
            outer.SelectItems.AddRange(select.SelectItems.Select((item,index)=>new BoundSelectItem(item.Name,columns[index])));
            outer.Top=top with{Order=[..top.Order.Select((key,index)=>((BoundExpression)columns[count+index],key.Descending))]};
            return outer;
        }
        if(select.GroupBy.Count==0&&!select.HasAggregates){return select;}
        // まとめた行の値を先に求めて、その行に番号や集計を付ける。
        var values=new List<BoundExpression>();
        foreach(var item in select.SelectItems){
            _=BoundTree.Map(item.Expression,value=>{
                if(BoundTree.QueryOf(value) is not null&&BoundTree.RowsOf(value,select.Scope).Count!=0){throw Unsupported(at,"SQLT091","まとめた行を読む副問い合わせと OVER の組み合わせ");}
                if(!IsGrouped(value)){return null;}
                if(!values.Contains(value)){values.Add(value);}
                return value;
            });
        }
        // 読む値が無くても、行の数は変わらない。
        if(values.Count==0){values.Add(new BoundLiteral("(int?)1",SqlTypeRules.Int));}
        var (over,read)=this.Around(Copy(select,values.Select(static value=>new BoundSelectItem("",value))),select.Scope.Outer,at);
        over.Distinct=select.Distinct;
        over.SelectItems.AddRange(select.SelectItems.Select(item=>item with{Expression=BoundTree.Map(item.Expression,value=>IsGrouped(value)?read[values.IndexOf(value)]:null)}));
        return over;

        bool IsGrouped(BoundExpression value)=>value is BoundAggregate||value is BoundColumn column&&column.Row.Scope==select.Scope||value is not BoundLiteral&&select.GroupBy.Contains(value);
        static BoundSelect Copy(BoundSelect source,IEnumerable<BoundSelectItem> items){
            var copy=new BoundSelect(source.Scope,source.From){Where=source.Where,Having=source.Having,HasAggregates=source.HasAggregates};
            copy.GroupBy.AddRange(source.GroupBy);
            copy.SelectItems.AddRange(items);
            return copy;
        }
    }
    // 問い合わせを派生表として読む、列のまだ無い SELECT。
    private (BoundSelect Select,BoundColumn[] Columns) Around(BoundSelect inner,BoundScope? outer,TSqlFragment at){
        var scope=new BoundScope(outer);
        var from=this.Derived(inner,"",[..inner.SelectItems.Select(static(_,index)=>"C"+(index+1).ToString(CultureInfo.InvariantCulture))],scope,at);
        BoundTree.AssignPaths(from,[],false);
        return(new(scope,from),[..from.Row.Relation.Columns.Select(column=>new BoundColumn(from.Row,column))]);
    }
}
