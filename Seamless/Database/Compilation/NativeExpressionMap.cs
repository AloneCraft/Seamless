using System.Globalization;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Compilation;

/// <summary>式の中の一部を、別の式へ置き換える。</summary>
internal static class NativeExpressionMap{
    /// <summary>外側から順に replace へ渡す。null を返した式は、その中を調べる。もう1つの引数は、その式までに入った副問い合わせの数。</summary>
    internal static NativeExpression Map(NativeExpression expression,Func<NativeExpression,int,NativeExpression?> replace,int depth=0){
        return replace(expression,depth)??expression switch{
            NativeSqlOperator operation=>operation with{Operands=[..operation.Operands.Select(Read)]},
            NativeBinaryExpression binary=>binary with{Left=Read(binary.Left),Right=Read(binary.Right)},
            NativeUnaryExpression unary=>unary with{Operand=Read(unary.Operand)},
            NativeSqlConversion conversion=>conversion with{Operand=Read(conversion.Operand)},
            NativeGroupedAggregate{Operand:{} operand} aggregate=>aggregate with{Operand=Read(operand)},
            NativeWindowFunction window=>window with{Operands=[..window.Operands.Select(Read)],Partition=[..window.Partition.Select(Read)],
                Order=[..window.Order.Select(key=>key with{Expression=Read(key.Expression)})]},
            NativeScalarCall call=>call with{Arguments=[..call.Arguments.Select(Read)]},
            NativeScalarQuery scalar=>new NativeScalarQuery(Map(scalar.Query,replace,depth+1)),
            NativeLocalExpression local=>new NativeLocalExpression(Read(local.Expression)),
            _=>expression
        };

        NativeExpression Read(NativeExpression value)=>Map(value,replace,depth);
    }
    internal static NativeQuery Map(NativeQuery query,Func<NativeExpression,int,NativeExpression?> replace,int depth=0){
        return query with{
            Stages=[..query.Stages.Select(Stage)],SystemTimeAsOf=query.SystemTimeAsOf is{} time?Read(time):null,
            RecursiveCte=query.RecursiveCte is{} cte?cte with{Anchor=Map(cte.Anchor,replace,depth),Step=Map(cte.Step,replace,depth)}:null
        };

        NativeExpression Read(NativeExpression value)=>Map(value,replace,depth);
        NativeQueryStage Stage(NativeQueryStage stage)=>stage switch{
            NativeFilter filter=>new NativeFilter(Read(filter.Predicate)),
            NativeSelect select=>new NativeSelect([..select.Columns.Select(column=>column with{Expression=Read(column.Expression)})]),
            NativeOrder order=>order with{Ordering=order.Ordering with{Expression=Read(order.Ordering.Expression)}},
            NativeLimit limit=>limit with{Count=Read(limit.Count),Order=[..limit.Order.Select(key=>key with{Expression=Read(key.Expression)})]},
            NativeAggregate{Expression:{} operand} aggregate=>aggregate with{Expression=Read(operand)},
            NativeGroup group=>group with{Keys=[..group.Keys.Select(Read)]},
            NativeSetOperation set=>set with{Right=Map(set.Right,replace,depth)},
            NativeJoin join=>join with{Right=Map(join.Right,replace,depth),Keys=[..join.Keys.Select(key=>new NativeJoinKey(Read(key.Left),Read(key.Right)))],On=join.On is{} on?Read(on):null},
            _=>stage
        };
    }
    /// <summary>同じ式か。式の並びを持つ record は、並びの中身までは == で比べない。</summary>
    internal static bool Same(NativeExpression left,NativeExpression right)=>(left,right) switch{
        (NativeSqlOperator a,NativeSqlOperator b)=>a.Operator==b.Operator&&AllSame(a.Operands,b.Operands),
        (NativeScalarCall a,NativeScalarCall b)=>(a.Schema,a.Name)==(b.Schema,b.Name)&&AllSame(a.Arguments,b.Arguments),
        (NativeBinaryExpression a,NativeBinaryExpression b)=>Same(a.Left,b.Left)&&Same(a.Right,b.Right)&&a with{Left=b.Left,Right=b.Right}==b,
        (NativeUnaryExpression a,NativeUnaryExpression b)=>Same(a.Operand,b.Operand)&&a.Operator==b.Operator,
        (NativeSqlConversion a,NativeSqlConversion b)=>Same(a.Operand,b.Operand)&&a with{Operand=b.Operand}==b,
        (NativeGroupedAggregate{Operand:{} one} a,NativeGroupedAggregate{Operand:{} two} b)=>Same(one,two)&&a with{Operand=two}==b,
        (NativeWindowFunction a,NativeWindowFunction b)=>(a.Function,a.Offset,a.Frame)==(b.Function,b.Offset,b.Frame)&&AllSame(a.Operands,b.Operands)&&AllSame(a.Partition,b.Partition)
            &&a.Order.Select(static key=>key.Descending).SequenceEqual(b.Order.Select(static key=>key.Descending))&&AllSame([..a.Order.Select(static key=>key.Expression)],[..b.Order.Select(static key=>key.Expression)]),
        _=>left==right
    };
    private static bool AllSame(IReadOnlyList<NativeExpression> left,IReadOnlyList<NativeExpression> right)=>left.Count==right.Count&&left.Zip(right).All(static pair=>Same(pair.First,pair.Second));

    // ---- まとめた行を外側として読む副問い合わせ ----
    /// <summary>
    /// GROUP BY の後の射影を足す。副問い合わせが、まとめた行の値を外側の値として読むときは、まとめた結果を先に1つの表にして、その外側で読む。
    /// まとめたキーを副問い合わせの中で読む書き方は製品ごとに違うが、表の列なら、どの製品でも同じに読める。
    /// </summary>
    internal static NativeQuery SelectGroups(NativeQuery query,ImmutableArray<NativeProjection> columns){
        var start=query.Stages.Length;
        while(start>0&&query.Stages[start-1] is NativeFilter){start--;}
        var having=query.Stages[start..].Cast<NativeFilter>().Select(static filter=>filter.Predicate).ToArray();
        if(start==0||query.Stages[start-1] is not NativeGroup group||!having.Concat(columns.Select(static column=>column.Expression)).Any(ReadsOutside)){
            return query with{Stages=query.Stages.Add(new NativeSelect(columns))};
        }
        var values=new List<NativeProjection>();
        var outside=new List<NativeQueryStage>();
        foreach(var predicate in having.Where(ReadsOutside)){outside.Add(new NativeFilter(Map(predicate,Replace)));}
        outside.Add(new NativeSelect([..columns.Select(column=>column with{Expression=Map(column.Expression,Replace)})]));
        return query with{Stages=[..query.Stages[..start],..having.Where(static predicate=>!ReadsOutside(predicate)).Select(static predicate=>new NativeFilter(predicate)),new NativeSelect([..values]),..outside]};

        NativeExpression? Replace(NativeExpression value,int depth){
            if(depth==0){return value is NativeColumnExpression{OuterDepth:0} or NativeGroupedAggregate or NativeSqlOperator{Operator:"Grouping"}||IsKey(value)?Column(value,0):null;}
            return Lifted(value,depth) is{} lifted&&(lifted is NativeColumnExpression||IsKey(lifted))?Column(lifted,depth):null;
        }
        bool IsKey(NativeExpression value)=>group.Keys.Any(key=>Same(value,key is NativeSqlOperator{Operator:"GroupCollation",Operands:[var operand,_]}?operand:key));
        NativeColumnExpression Column(NativeExpression value,int depth){
            var found=values.Find(item=>Same(item.Expression,value));
            if(found is null){
                var name=value is NativeColumnExpression column?column.Name:"Value";
                for(var number=1;values.Exists(item=>item.Name.Equals(name,StringComparison.OrdinalIgnoreCase));number++){name="Value"+number.ToString(CultureInfo.InvariantCulture);}
                values.Add(found=new(name,value));
            }
            return new(found.Name){OuterDepth=depth};
        }
    }
    private static bool ReadsOutside(NativeExpression expression){
        var found=false;
        _=Map(expression,(value,depth)=>{
            found|=depth!=0&&value is NativeColumnExpression column&&column.OuterDepth==depth;
            return null;
        });
        return found;
    }
    // 副問い合わせの中の式が、まとめた行の列だけで決まるなら、外側に書く形にする。
    private static NativeExpression? Lifted(NativeExpression expression,int depth){
        var (reads,others)=(false,false);
        var lifted=Map(expression,(value,level)=>{
            others|=value is NativeScalarQuery or NativeGroupedAggregate||value is NativeColumnExpression{OuterDepth:var other}&&other!=depth;
            if(others||value is not NativeColumnExpression column){return others?value:null;}
            reads=true;
            return column with{OuterDepth=0};
        });
        return reads&&!others?lifted:null;
    }
}
