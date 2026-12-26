namespace Seamless.Database.SqlTranslation;

/// <summary>束縛済みの木を調べて整える。どの製品の SQL から作った木でも同じ。</summary>
internal static class BoundTree{
    /// <summary>集約の外にあるのに、GROUP BY の式でない列。無ければ null。</summary>
    internal static BoundSelectItem? Ungrouped(BoundSelect select)=>select.SelectItems.FirstOrDefault(item=>!IsGroupedExpression(item.Expression,select));
    private static bool IsGroupedExpression(BoundExpression expression,BoundSelect select){
        if(expression is BoundAggregate or BoundGrouping||select.GroupBy.Contains(expression)){return true;}
        if(expression is BoundColumn column){return column.Row.Scope!=select.Scope;}
        if(!Children(expression).All(child=>IsGroupedExpression(child,select))){return false;}
        // 副問い合わせは、中で使う外側の列が GROUP BY にあればよい。
        var grouped=true;
        if(QueryOf(expression) is{} query){
            VisitQuery(query,node=>grouped&=node is not BoundColumn outer||outer.Row.Scope!=select.Scope||select.GroupBy.Contains(outer));
        }
        return grouped;
    }
    // 副問い合わせの中の集約は、副問い合わせの物。
    internal static bool ContainsAggregate(BoundExpression expression)=>expression is BoundAggregate||Children(expression).Any(ContainsAggregate);
    // 式のすぐ下の式。副問い合わせの中は含まない。
    private static IEnumerable<BoundExpression> Children(BoundExpression expression)=>expression switch{
        BoundConvert convert=>[convert.Operand],
        BoundArithmetic arithmetic=>[arithmetic.Left,arithmetic.Right],
        BoundConcat concat=>[concat.Left,concat.Right],
        BoundNegate negate=>[negate.Operand],
        BoundComparison comparison=>[comparison.Left,comparison.Right],
        BoundLogical logical=>[logical.Left,logical.Right],
        BoundNot not=>[not.Operand],
        BoundIsNull isNull=>[isNull.Operand],
        BoundLike like=>[like.Value,like.Pattern],
        BoundIn @in=>[@in.Value,..@in.Items],
        BoundInSubquery inSubquery=>[inSubquery.Value],
        BoundCase @case=>[..@case.Branches.SelectMany(static branch=>new[]{branch.When,branch.Then}),..@case.Else is{} other?[other]:Array.Empty<BoundExpression>()],
        BoundCoalesce coalesce=>coalesce.Items,
        BoundNullIf nullIf=>[nullIf.Left,nullIf.Right],
        BoundCall call=>call.Arguments.Where(static argument=>argument.Expression is not null).Select(static argument=>argument.Expression!),
        BoundAggregate aggregate=>new[]{aggregate.Argument,aggregate.Separator}.OfType<BoundExpression>(),
        BoundWindow window=>[..window.Arguments,..window.Partition,..window.Order.Select(static key=>key.Key)],
        BoundColumn or BoundLiteral or BoundGrouping or BoundExists or BoundScalarSubquery=>[],
        _=>throw new InvalidOperationException(expression.GetType().Name)
    };
    /// <summary>この行の集まりに付く OVER。副問い合わせの中の物は、副問い合わせの物なので含まない。</summary>
    internal static IEnumerable<BoundWindow> Windows(BoundExpression expression)=>expression is BoundWindow window?[window]:Children(expression).SelectMany(Windows);
    /// <summary>外側から順に replace へ渡す。null を返した式は、その中を調べる。副問い合わせの中は変えない。</summary>
    internal static BoundExpression Map(BoundExpression expression,Func<BoundExpression,BoundExpression?> replace){
        return replace(expression)??expression switch{
            BoundConvert convert=>convert with{Operand=Read(convert.Operand)},
            BoundArithmetic arithmetic=>arithmetic with{Left=Read(arithmetic.Left),Right=Read(arithmetic.Right)},
            BoundConcat concat=>concat with{Left=Read(concat.Left),Right=Read(concat.Right)},
            BoundNegate negate=>new BoundNegate(Read(negate.Operand)),
            BoundComparison comparison=>comparison with{Left=Read(comparison.Left),Right=Read(comparison.Right)},
            BoundLogical logical=>logical with{Left=Read(logical.Left),Right=Read(logical.Right)},
            BoundNot not=>new BoundNot(Read(not.Operand)),
            BoundIsNull isNull=>isNull with{Operand=Read(isNull.Operand)},
            BoundLike like=>like with{Value=Read(like.Value),Pattern=Read(like.Pattern)},
            BoundIn @in=>@in with{Value=Read(@in.Value),Items=All(@in.Items)},
            BoundInSubquery inSubquery=>inSubquery with{Value=Read(inSubquery.Value)},
            BoundCase @case=>@case with{Branches=[..@case.Branches.Select(branch=>(Read(branch.When),Read(branch.Then)))],Else=@case.Else is{} other?Read(other):null},
            BoundCoalesce coalesce=>coalesce with{Items=All(coalesce.Items)},
            BoundNullIf nullIf=>new BoundNullIf(Read(nullIf.Left),Read(nullIf.Right),nullIf.Collation),
            BoundCall call=>call with{Arguments=[..call.Arguments.Select(argument=>argument.Expression is{} value?argument with{Expression=Read(value)}:argument)]},
            BoundAggregate aggregate=>aggregate with{Argument=aggregate.Argument is{} value?Read(value):null,Separator=aggregate.Separator is{} separator?Read(separator):null},
            BoundWindow window=>window with{Arguments=All(window.Arguments),Partition=All(window.Partition),Order=[..window.Order.Select(key=>(Read(key.Key),key.Descending))]},
            _=>expression
        };

        BoundExpression Read(BoundExpression value)=>Map(value,replace);
        IReadOnlyList<BoundExpression> All(IReadOnlyList<BoundExpression> values)=>[..values.Select(Read)];
    }
    internal static BoundSelect? QueryOf(BoundExpression expression)=>expression switch{
        BoundInSubquery inSubquery=>inSubquery.Query,
        BoundExists exists=>exists.Query,
        BoundScalarSubquery scalar=>scalar.Query,
        _=>null
    };
    // ---- 条件の移動 ----
    /// <summary>
    /// WHERE の AND でつながった条件のうち、2つ以上の表にまたがるものを、それらを含む一番下の内部結合(またはクロス結合)の条件へ移す。
    /// 内部結合では WHERE に書いても ON に書いても結果は同じなので、等結合をハッシュ結合で出せるようにするため。
    /// 左外部結合の NULL になりうる側へは移さない。残った条件を返す(無ければ null)。
    /// </summary>
    internal static BoundExpression? PushDownJoinConditions(BoundExpression where,BoundFrom from,BoundScope scope){
        var remaining=new List<BoundExpression>();
        foreach(var conjunct in Conjuncts(where)){
            var rows=RowsOf(conjunct,scope);
            if(rows.Count<2||!Place(from,conjunct,rows)){
                remaining.Add(conjunct);
            }
        }
        if(remaining.Count==0){
            return null;
        }
        return remaining.Aggregate(static (left,right)=>new BoundLogical('&',left,right));
    }
    internal static IEnumerable<BoundExpression> Conjuncts(BoundExpression expression){
        if(expression is BoundLogical{Operation:'&'} and){
            return Conjuncts(and.Left).Concat(Conjuncts(and.Right));
        }
        return [expression];
    }
    // 条件が参照する、この範囲の表。
    internal static HashSet<RowBinding> RowsOf(BoundExpression expression,BoundScope scope){
        var rows=new HashSet<RowBinding>();
        Visit(expression,expression=>{
            if(expression is BoundColumn column&&column.Row.Scope==scope){
                rows.Add(column.Row);
            }
        });
        return rows;
    }
    internal static HashSet<RowBinding> RowsUnder(BoundFrom from){
        var rows=new HashSet<RowBinding>();
        void Walk(BoundFrom node){
            switch(node){
                case BoundTableFrom table:
                    rows.Add(table.Row);
                    break;
                case BoundFilteredTableFrom filtered:
                    rows.Add(filtered.Table.Row);
                    break;
                case BoundExpandedViewFrom expanded:
                    rows.Add(expanded.Row);
                    break;
                case BoundDerivedFrom derived:
                    rows.Add(derived.Row);
                    break;
                case BoundNodesFrom nodes:
                    rows.Add(nodes.Row);
                    break;
                case BoundJoinFrom join:
                    Walk(join.Left);
                    Walk(join.Right);
                    break;
            }
        }
        Walk(from);
        return rows;
    }
    private static bool Place(BoundFrom from,BoundExpression conjunct,HashSet<RowBinding> rows){
        // APPLY の右側(nodes)は左の行ごとに作るので、条件を移さない。
        if(from is not BoundJoinFrom join||join.Kind==JoinKind.Left||join.Right is BoundNodesFrom){
            return false;
        }
        if(rows.IsSubsetOf(RowsUnder(join.Left))){
            return Place(join.Left,conjunct,rows);
        }
        if(rows.IsSubsetOf(RowsUnder(join.Right))){
            return Place(join.Right,conjunct,rows);
        }
        if(!rows.IsSubsetOf(RowsUnder(join))){
            return false;
        }
        if(join.Condition is null){
            join.Condition=conjunct;
        }else{
            join.Condition=new BoundLogical('&',join.Condition,conjunct);
        }
        return true;
    }
    // 副問い合わせの中までたどる。
    internal static void Visit(BoundExpression expression,Action<BoundExpression> action){
        action(expression);
        foreach(var child in Children(expression)){Visit(child,action);}
        if(QueryOf(expression) is{} query){VisitQuery(query,action);}
    }
    private static void VisitQuery(BoundSelect query,Action<BoundExpression> action){
        if(query.Where is not null){
            Visit(query.Where,action);
        }
        foreach(var item in query.SelectItems){
            Visit(item.Expression,action);
        }
        foreach(var key in query.GroupBy){Visit(key,action);}
        if(query.Having is not null){Visit(query.Having,action);}
        foreach(var (key,_) in query.Top?.Order??[]){Visit(key,action);}
        void Walk(BoundFrom node){
            if(node is BoundJoinFrom join){
                if(join.Condition is not null){
                    Visit(join.Condition,action);
                }
                Walk(join.Left);
                Walk(join.Right);
            }
        }
        Walk(query.From);
    }
    internal static void AssignPaths(BoundFrom from,List<PathSegment> prefix,bool nullable){
        from.Prefix=prefix;
        switch(from){
            case BoundTableFrom table:
                table.Row.Path=prefix;
                table.Row.Nullable=nullable;
                break;
            case BoundDerivedFrom derived:
                derived.Row.Path=prefix;
                derived.Row.Nullable=nullable;
                break;
            case BoundNodesFrom nodes:
                nodes.Row.Path=prefix;
                nodes.Row.Nullable=nullable;
                break;
            case BoundJoinFrom join:{
                AssignPaths(join.Left,[..prefix,new("Item1",false)],nullable);
                var rightNullable=join.Kind==JoinKind.Left;
                AssignPaths(join.Right,[..prefix,new("Item2",rightNullable)],nullable||rightNullable);
                break;
            }
        }
    }
}
