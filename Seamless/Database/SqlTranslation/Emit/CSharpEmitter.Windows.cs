using System.Globalization;
namespace Seamless.Database.SqlTranslation;
internal sealed partial class CSharpEmitter{
    // ---- OVER ----
    private static bool HasWindows(BoundSelect select)=>select.SelectItems.Any(static item=>BoundTree.Windows(item.Expression).Any());
    /// <summary>行に、OVER の組と並べ方を付ける。組と並べ方の違う OVER ごとに1回ずつ重ねる。</summary>
    private (string Rows,string Row,Context Context) Numbered(BoundSelect select,string rows,string row,Context context){
        // 並べ方の無い集計は、同じ組に分ける別の OVER と一緒に読む。
        var windows=new List<BoundWindow>();
        foreach(var window in select.SelectItems.SelectMany(static item=>BoundTree.Windows(item.Expression)).OrderBy(static window=>window.Order.Count==0)){
            if(!windows.Exists(known=>Holds(known,window))){windows.Add(window);}
        }
        var prefix="";
        foreach(var window in windows){
            var inner=context.With(select.Scope,new(row+prefix,[]));
            var partition=window.Partition.Count==0?"null":$"{row}=>{this.Key(window.Partition,inner)}";
            rows=$"{F}.SqlWindow.Over({rows},{partition}{string.Concat(window.Order.Select(key=>this.OrderKey(key,row,inner)))})";
            prefix+=".Row";
            row=this.Variable("w");
        }
        var count=windows.Count;
        return(rows,row,context.With(select.Scope,new(row+prefix,[])).WithWindows(select.Scope,[..windows.Select((window,index)=>
            (window,row+Rows(count-index-1)))]));
    }
    private static string Rows(int count)=>string.Concat(global::System.Linq.Enumerable.Repeat(".Row",count));
    private static bool Holds(BoundWindow known,BoundWindow window)=>known.Partition.SequenceEqual(window.Partition)&&(window.Order.Count==0||known.Order.SequenceEqual(window.Order));
    private string Window(BoundWindow window,Context context){
        var (scope,places)=context.Windows!.Value;
        var index=places.TakeWhile(known=>!Holds(known.Window,window)).Count();
        var place=places[index].Code;
        // 重ねた OVER の後の組には、番号の付いた行が並ぶ。
        var inside=Rows(index);
        var type=SqlTypeRules.ClrType(window.Type);
        switch(window.Function){
            case "ROW_NUMBER":return $"({type}){place}.RowNumber";
            case "RANK":return $"({type}){place}.Rank";
            case "DENSE_RANK":return $"({type}){place}.DenseRank";
            case "LAG" or "LEAD":{
                var row=this.Variable("y");
                return $"{place}.{(window.Function=="LAG"?"Lag":"Lead")}<{type}>({row}=>{this.Expression(window.Arguments[0],context.With(scope,new(row+inside,[])))},"
                    +$"{window.Offset.ToString(CultureInfo.InvariantCulture)},{this.Expression(window.Arguments[1],context)})";
            }
        }
        var rows=this.Variable("g");
        var grouped=context.WithGroup(scope,rows,context.Rows[scope] with{
            // 今の行が入る範囲には、必ず1行はある。
            HasRows=window.Frame is not{Rows:true,First:var first,Last:var last}||first is null or <=0&&last is null or >=0,Inside=inside
        });
        var value=this.Aggregate(new BoundAggregate(window.Function,window.Arguments.FirstOrDefault(),false,null,window.Type),grouped);
        return window.Frame switch{
            null=>$"{place}.Partition({rows}=>{value})",
            {Rows:true} frame=>$"{place}.Rows({Edge(frame.First)},{Edge(frame.Last)},{rows}=>{value})",
            {} frame=>$"{place}.Range({(frame.First is null?"true":"false")},{(frame.Last is null?"true":"false")},{rows}=>{value})"
        };

        static string Edge(int? edge)=>edge?.ToString(CultureInfo.InvariantCulture)??"null";
    }
}
