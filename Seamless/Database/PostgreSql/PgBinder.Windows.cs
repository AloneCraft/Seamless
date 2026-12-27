using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

internal sealed partial class PgBinder{
    // ---- OVER ----
    // OVER を書ける所(SELECT の列と ORDER BY)を読んでいる間の、その SELECT の範囲と、WINDOW 句の定義。
    private BoundScope? windowScope;
    private IReadOnlyList<Pg.WindowDef> named=[];
    private T WithWindows<T>(Pg.SelectStmt query,BoundScope scope,Func<T> read){
        var enclosing=(this.windowScope,this.named);
        (this.windowScope,this.named)=(scope,[..query.WindowClause.Select(static node=>node.WindowDef)]);
        try{return read();}finally{(this.windowScope,this.named)=enclosing;}
    }
    private static bool HasWindows(BoundExpression expression)=>BoundTree.Windows(expression).Any();

    private PgValue Window(string name,Pg.FuncCall call,BoundScope? scope){
        var location=call.Location;
        if(scope is null||this.windowScope!=scope){throw this.Unsupported(location,"ここでは OVER を使えません。使えるのは SELECT の列と ORDER BY だけで、別の集約や OVER の中には書けません。");}
        // 引数と OVER の中には、OVER を書けない。
        this.windowScope=null;
        try{return Read();}finally{this.windowScope=scope;}

        PgValue Read(){
            var over=call.Over.Name.Length>0?Find(call.Over.Name,this.named.Count).Definition:call.Over;
            var (partitions,sorts)=Parts(over,this.named.Count);
            BoundExpression[] partition=[..partitions.Select(node=>{
                var value=this.Known(this.Value(node,scope));
                return value.Type.Name!="bytea"?value.Expression:throw this.Unsupported(location,"バイト列で組を分ける OVER は、変換できません。");
            })];
            // OVER の中の定数は、列の番号ではない。どの行も同じ順位になるので、キーから外す。
            var order=Order(sorts.Where(static node=>!IsConstant(node.SortBy.Node)).Select(node=>this.SortKey(node.SortBy,this.Known(this.Value(node.SortBy.Node,scope)))).ToArray());
            var plain=!call.AggStar&&!call.AggDistinct&&call.AggFilter is null;
            switch(name){
                case "row_number" or "rank" or "dense_rank":
                    if(!plain||call.Args.Count!=0||order.Count==0){throw this.Unsupported(location,$"{name} の OVER には、ORDER BY が要ります。");}
                    return new(new BoundWindow(name.ToUpperInvariant(),[],partition,order,null,SqlTypeRules.BigInt),PgType.Int8);
                case "lag" or "lead":{
                    if(!plain||call.Args.Count is not(1 or 2 or 3)||order.Count==0){throw this.Unsupported(location,$"{name} の OVER には、ORDER BY が要ります。");}
                    var offset=call.Args.Count>1?Rows(call.Args[1],$"{name} の2つ目の値"):1;
                    var missing=call.Args.Count>2?call.Args[2]:new Pg.Node{AConst=new(){Isnull=true}};
                    var values=this.Common([this.Value(call.Args[0],scope),this.Value(missing,scope)],location,out var type);
                    return new(new BoundWindow(name.ToUpperInvariant(),values,partition,order,null,values[0].Type){Offset=offset},type);
                }
                case "count" or "sum" or "avg" or "min" or "max" or "bool_and" or "bool_or" or "every":{
                    if(call.AggDistinct){throw this.Unsupported(location,"DISTINCT と OVER の組み合わせは、変換できません。");}
                    // OVER を付けた集約は、行をまとめない。
                    var value=this.Aggregate(name,call,scope,over:true);
                    this.aggregates--;
                    var frame=this.Frame(over,order.Count!=0,location);
                    return value with{Expression=BoundTree.Map(value.Expression,part=>part is BoundAggregate total
                        ?new BoundWindow(total.Kind,total.Argument is{} argument?[argument]:[],partition,frame is null?[]:order,frame,total.ResultType):null)};
                }
                default:throw this.Unsupported(location,$"OVER を付けた {name} は、変換できません。変換できるのは row_number、rank、dense_rank、lag、lead と、count、sum、avg、min、max です。");
            }
        }
        static bool IsConstant(Pg.Node node)=>node.NodeCase==Pg.Node.NodeOneofCase.AConst||node.TypeCast is{} cast&&IsConstant(cast.Arg);
        // WINDOW 句の名前は、前に定義した物だけを使える。
        (Pg.WindowDef Definition,int Index) Find(string window,int count){
            for(var index=0;index<count;index++){
                if(this.named[index].Name==window){return(this.named[index],index);}
            }
            throw this.Unsupported(location,$"WINDOW 句に {window} がありません。");
        }
        (IEnumerable<Pg.Node> Partition,IEnumerable<Pg.Node> Order) Parts(Pg.WindowDef definition,int count){
            if(definition.Refname.Length==0){return(definition.PartitionClause,definition.OrderClause);}
            var (other,index)=Find(definition.Refname,count);
            var (partition,order)=Parts(other,index);
            return(partition,definition.OrderClause.Count>0?definition.OrderClause:order);
        }
        int Rows(Pg.Node? node,string what)=>node?.AConst is{Isnull:false,ValCase:Pg.A_Const.ValOneofCase.Ival} number&&number.Ival.Ival>=0?number.Ival.Ival
            :throw this.Unsupported(location,what+"は、0 以上の整数の定数だけを変換できます。");
    }
    // ROWS と RANGE の範囲。組の全部を見る範囲は null。値は、PostgreSQL の FRAMEOPTION_ の印。
    private BoundWindowFrame? Frame(Pg.WindowDef over,bool ordered,int location){
        const int rows=0x4,groups=0x8,startUnbounded=0x20,endUnbounded=0x100,startCurrent=0x200,endCurrent=0x400,startBefore=0x800,endBefore=0x1000,startAfter=0x2000,endAfter=0x4000,exclude=0x38000;
        var options=over.FrameOptions;
        if((options&(groups|exclude))!=0){throw this.Unsupported(location,"GROUPS と EXCLUDE を書いた範囲は、変換できません。");}
        var byRows=(options&rows)!=0;
        var first=Edge(startUnbounded,startCurrent,startBefore,startAfter,over.StartOffset);
        var last=Edge(endUnbounded,endCurrent,endBefore,endAfter,over.EndOffset);
        if(first is null&&last is null){return null;}
        // 並べ方が無ければ、RANGE では組の全部の行が同じ順位になる。
        if(!ordered){return byRows?throw this.Unsupported(location,"ORDER BY の無い ROWS は、数える行の順が決まらないため、変換できません。"):null;}
        return new(byRows,first,last);

        int? Edge(int unbounded,int current,int before,int after,Pg.Node? offset){
            if((options&unbounded)!=0){return null;}
            if((options&current)!=0){return 0;}
            if(byRows&&(options&(before|after))!=0&&offset?.AConst is{Isnull:false,ValCase:Pg.A_Const.ValOneofCase.Ival} number){
                return (options&before)!=0?-number.Ival.Ival:number.Ival.Ival;
            }
            throw this.Unsupported(location,"OVER の範囲は、行の数を整数の定数で書いた ROWS と、値の差を書かない RANGE だけを変換できます。");
        }
    }
    /// <summary>
    /// OVER のある SELECT を確かめ、番号や集約を付ける行がはっきりする形にする。
    /// SQL は、GROUP BY と HAVING の後、並べ替えと LIMIT の前に OVER を計算する。
    /// </summary>
    private BoundSelect Settle(BoundSelect select){
        BoundWindow[] windows=[..select.SelectItems.SelectMany(static item=>BoundTree.Windows(item.Expression))];
        if(windows.Length==0){return select;}
        foreach(var window in windows){
            if(window.NeedsUniqueOrder&&!RowIdentity.Determines(select,[..window.Partition,..window.Order.Select(static key=>key.Key)])){
                throw this.Unsupported(-1,$"{window.Function.ToLowerInvariant()} の OVER は、PARTITION BY と ORDER BY の列だけでは行の順番が1つに決まりません。"
                    +"同じ値の行の順番は元の DB でも決まっていないので、ORDER BY の最後に主キーの列を足すと変換できます。");
            }
        }
        if(select.GroupBy.Count==0&&!select.HasAggregates){return select;}
        // まとめた行の値を先に求めて、その行に番号や集約を付ける。
        var values=new List<BoundExpression>();
        foreach(var item in select.SelectItems){
            _=BoundTree.Map(item.Expression,value=>{
                if(BoundTree.QueryOf(value) is not null&&BoundTree.RowsOf(value,select.Scope).Count!=0){throw this.Unsupported(-1,"まとめた行を読む副問い合わせと OVER の組み合わせは、変換できません。");}
                if(!IsGrouped(value)){return null;}
                if(!values.Contains(value)){values.Add(value);}
                return value;
            });
        }
        // 読む値が無くても、行の数は変わらない。
        if(values.Count==0){values.Add(Integer(1));}
        var inner=new BoundSelect(select.Scope,select.From){Where=select.Where,Having=select.Having,HasAggregates=select.HasAggregates};
        inner.GroupBy.AddRange(select.GroupBy);
        inner.SelectItems.AddRange(values.Select(static value=>new BoundSelectItem("",value)));
        var scope=new BoundScope(select.Scope.Outer);
        SqlTypeDescriptor[] types=[..values.Select(static value=>value.Type)];
        var relation=new CatalogRelation("","","",CSharpEmitter.TupleType(types),
            [..types.Select(static (type,index)=>new CatalogColumn($"c{index+1}",$"Item{index+1}",type,true))]){InternalValues=true};
        var from=new BoundDerivedFrom(new(scope,"",relation),inner,types);
        BoundTree.AssignPaths(from,[],false);
        var outer=new BoundSelect(scope,from){Distinct=select.Distinct};
        outer.SelectItems.AddRange(select.SelectItems.Select(item=>item with{Expression=BoundTree.Map(item.Expression,
            value=>IsGrouped(value)?new BoundColumn(from.Row,relation.Columns[values.IndexOf(value)]):null)}));
        return outer;

        bool IsGrouped(BoundExpression value)=>value is BoundAggregate||value is BoundColumn column&&column.Row.Scope==select.Scope||value is not BoundLiteral&&select.GroupBy.Contains(value);
    }
}
