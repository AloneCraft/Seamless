using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
namespace Shared.Database.Generation;

/// <summary>
/// 論理最適化(言語仕様7.3)。論理プランを、同じ見出しと同じ行の集合を返す形に書き換える。規則は次の4つで、1つずつ独立している。
/// <list type="bullet">
/// <item>条件の分解：<c>a &amp;&amp; b</c> を別々の条件にする。</item>
/// <item>選択の押し下げ：条件を、使う列がそろう一番下へ移す。</item>
/// <item>結合キーの取り出し：条件つき結合のすぐ上の「左の列 <c>==</c> 右の列」を結合の条件に入れる(書き出しが結合のキーにする)。</item>
/// <item>射影と改名の合成：隣り合う <c>project</c>・<c>rename</c> を1つにする。</item>
/// </list>
/// 不要列の除去は行わない。書き出しは <c>project</c> の式を最後の <c>Select</c> でしか計算しないので、使われない計算列はもともと計算されない。
/// 例外になりうる条件(整数・decimal の算術、割り算)は、評価する行が増える所へは移さない(project・rename を越えるだけ)。
/// 例外にならない条件は、元より先に評価しても行が減るだけなので、どこへでも移す。
/// </summary>
internal static class RelationalOptimizer{
    public static ImmutableArray<RelationalBoundDeclaration> Optimize(ImmutableArray<RelationalBoundDeclaration> declarations)=>
        declarations.Select(static declaration=>declaration with{Plan=Optimize(declaration.Plan)}).ToImmutableArray();

    public static RelationalPlan Optimize(RelationalPlan plan){
        switch(plan){
            case RelationalFilterPlan filter:{
                var result=Optimize(filter.Input);
                foreach(var conjunct in Conjuncts(filter.Condition)){
                    result=Sink(result,conjunct,filter.Span);
                }
                return result;
            }
            case RelationalProjectPlan project:
                return Merge(project with{Input=Optimize(project.Input)});
            case RelationalRenamePlan rename:
                return Merge(rename with{Input=Optimize(rename.Input)});
            case RelationalJoinPlan join:
                return OptimizeJoin(join);
            case RelationalSetPlan set:
                return set with{Left=Optimize(set.Left),Right=Optimize(set.Right)};
            case RelationalDividePlan divide:
                return divide with{Left=Optimize(divide.Left),Right=Optimize(divide.Right)};
            case RelationalGroupPlan group:
                return group with{Input=Optimize(group.Input)};
            case RelationalRecursivePlan recursive:
                // 外の条件は rec の中へ移さない(Sink が止める)。基底と再帰項の中は、それぞれ独立に書き換えてよい。
                return recursive with{Base=Optimize(recursive.Base),Step=Optimize(recursive.Step)};
            default:
                return plan;
        }
    }

    // 条件つき結合の条件のうち、片側の列だけを使う例外にならない部分を、その側へ移す。
    private static RelationalPlan OptimizeJoin(RelationalJoinPlan join){
        var left=Optimize(join.Left);
        var right=Optimize(join.Right);
        if(join.Condition is null){
            return join with{Left=left,Right=right};
        }
        var count=join.Left.Heading.Columns.Length;
        var rest=new List<RelationalBoundExpression>();
        foreach(var conjunct in Conjuncts(join.Condition)){
            var columns=Columns(conjunct);
            if(MayThrow(conjunct)||columns.Count==0){
                rest.Add(conjunct);
            }else if(columns.All(index=>index<count)){
                left=Sink(left,conjunct,conjunct.Span);
            }else if(columns.All(index=>index>=count)){
                right=Sink(right,Remap(conjunct,index=>Column(join.Right.Heading,index-count,conjunct.Span)),conjunct.Span);
            }else{
                rest.Add(conjunct);
            }
        }
        return join with{Left=left,Right=right,Condition=And(rest,join.Condition.Span)};
    }

    // 条件1つを、使う列がそろう一番下へ移す。移せない所で Filter にする。
    private static RelationalPlan Sink(RelationalPlan plan,RelationalBoundExpression condition,RelationalSpan span){
        var throws=MayThrow(condition);
        switch(plan){
            case RelationalProjectPlan project:
                // 列を射影の式に置き換えて越える。射影は行の数を変えない(重複が消えても、同じ値の行は同じ答え)ので、例外になる条件も越えてよい。
                return project with{Input=Sink(project.Input,Remap(condition,index=>project.Columns[index].Expression),span)};
            case RelationalRenamePlan rename:
                return rename with{Input=Sink(rename.Input,Remap(condition,index=>Column(rename.Input.Heading,index,span)),span)};
        }
        if(throws){
            return new RelationalFilterPlan(plan,condition,span);
        }
        var columns=Columns(condition);
        switch(plan){
            case RelationalFilterPlan filter:
                return filter with{Input=Sink(filter.Input,condition,span)};
            case RelationalJoinPlan join when join.Condition is null:
                return SinkNatural(join,condition,columns,span);
            case RelationalJoinPlan join:{
                var count=join.Left.Heading.Columns.Length;
                if(columns.Count>0&&columns.All(index=>index<count)){
                    return join with{Left=Sink(join.Left,condition,span)};
                }
                if(columns.Count>0&&columns.All(index=>index>=count)){
                    return join with{Right=Sink(join.Right,Remap(condition,index=>Column(join.Right.Heading,index-count,span)),span)};
                }
                if(condition is RelationalBoundBinary{Operator:RelationalBinaryOperator.Equal,Left:RelationalBoundColumn a,Right:RelationalBoundColumn b}&&(a.Index<count)!=(b.Index<count)){
                    // 結合キーの取り出し：結合の条件に入れると、書き出しが結合のキーにする。
                    return join with{Condition=And([..Conjuncts(join.Condition!),condition],join.Condition!.Span)};
                }
                return new RelationalFilterPlan(plan,condition,span);
            }
            case RelationalSetPlan set:{
                // 和・共通部分・差のどれも、左右の両方に同じ条件をかけてよい(差は σ(L − R) = σL − σR)。
                var right=Remap(condition,index=>Column(set.Right.Heading,set.RightOrder[index],span));
                return set with{Left=Sink(set.Left,condition,span),Right=Sink(set.Right,right,span)};
            }
            case RelationalDividePlan divide:{
                // 条件が結果の列だけを使うときだけ、左へ移す。右へは移さない。
                var left=Remap(condition,index=>Column(divide.Left.Heading,divide.Left.Heading.IndexOf(divide.Heading.Columns[index].Name),span));
                return divide with{Left=Sink(divide.Left,left,span)};
            }
            case RelationalGroupPlan group when columns.All(index=>index<group.Keys.Length):
                // キーの列だけを使う条件は、グループを作る前にかけても同じ。集約の列を使う条件は越えない。
                return group with{Input=Sink(group.Input,Remap(condition,index=>Column(group.Input.Heading,group.Keys[index],span)),span)};
            default:
                // Relation・定義の呼び出し・再帰(中へは移さない)・集約の列を使う条件。
                return new RelationalFilterPlan(plan,condition,span);
        }
    }

    // 自然結合：左の列だけなら左へ。右でも読める列(右だけの列と、結合する列)だけなら右へ。結合する列だけなら両方へ。
    private static RelationalPlan SinkNatural(RelationalJoinPlan join,RelationalBoundExpression condition,HashSet<int> columns,RelationalSpan span){
        var count=join.Left.Heading.Columns.Length;
        var toLeft=columns.Count>0&&columns.All(index=>index<count);
        var toRight=columns.Count>0&&columns.All(index=>RightIndex(join,index)>=0);
        if(!toLeft&&!toRight){
            return new RelationalFilterPlan(join,condition,span);
        }
        var result=join;
        if(toLeft){
            result=result with{Left=Sink(result.Left,condition,span)};
        }
        if(toRight){
            result=result with{Right=Sink(result.Right,Remap(condition,index=>Column(join.Right.Heading,RightIndex(join,index),span)),span)};
        }
        return result;
    }

    private static int RightIndex(RelationalJoinPlan join,int index){
        var count=join.Left.Heading.Columns.Length;
        if(index>=count){
            return join.Right.Heading.IndexOf(join.Heading.Columns[index].Name);
        }
        foreach(var (left,right) in join.NaturalKeys){
            if(left==index){
                return right;
            }
        }
        return -1;
    }

    // 射影と改名の合成。間に集約・集合演算があれば隣り合わないので、まとめることもない。
    private static RelationalPlan Merge(RelationalPlan plan){
        switch(plan){
            case RelationalProjectPlan{Input:RelationalProjectPlan inner} outer:{
                var columns=outer.Columns.Select(column=>column with{Expression=Remap(column.Expression,index=>inner.Columns[index].Expression)}).ToImmutableArray();
                return outer with{Input=inner.Input,Columns=columns};
            }
            case RelationalProjectPlan{Input:RelationalRenamePlan inner} outer:{
                var columns=outer.Columns.Select(column=>column with{Expression=Remap(column.Expression,index=>Column(inner.Input.Heading,index,column.Expression.Span))}).ToImmutableArray();
                return Merge(outer with{Input=inner.Input,Columns=columns});
            }
            case RelationalRenamePlan{Input:RelationalRenamePlan inner} outer:
                return Merge(outer with{Input=inner.Input});
            case RelationalRenamePlan{Input:RelationalProjectPlan inner} outer:{
                var columns=inner.Columns.Select((column,index)=>column with{Name=outer.Heading.Columns[index].Name}).ToImmutableArray();
                return new RelationalProjectPlan(inner.Input,columns,outer.Heading,outer.Span);
            }
            default:
                return plan;
        }
    }

    private static RelationalBoundColumn Column(RelationalHeading heading,int index,RelationalSpan span)=>
        new(heading.Columns[index].Name,index,heading.Columns[index].Type,span);

    internal static IEnumerable<RelationalBoundExpression> Conjuncts(RelationalBoundExpression expression){
        if(expression is RelationalBoundBinary{Operator:RelationalBinaryOperator.And} and){
            return Conjuncts(and.Left).Concat(Conjuncts(and.Right));
        }
        return [expression];
    }

    // 条件の並びを && でつなぐ。空なら true(条件つき結合の条件は null にできない。null は自然結合)。
    private static RelationalBoundExpression And(IReadOnlyList<RelationalBoundExpression> conjuncts,RelationalSpan span){
        if(conjuncts.Count==0){
            return new RelationalBoundLiteral(true,RelationalType.Bool,span);
        }
        var result=conjuncts[0];
        for(var i=1;i<conjuncts.Count;i++){
            result=new RelationalBoundBinary(RelationalBinaryOperator.And,result,conjuncts[i],RelationalType.Bool,RelationalType.Bool,conjuncts[i].Span);
        }
        return result;
    }

    private static HashSet<int> Columns(RelationalBoundExpression expression){
        var result=new HashSet<int>();
        Collect(expression,result);
        return result;
    }

    private static void Collect(RelationalBoundExpression expression,HashSet<int> result){
        switch(expression){
            case RelationalBoundColumn column:
                result.Add(column.Index);
                break;
            case RelationalBoundUnary unary:
                Collect(unary.Operand,result);
                break;
            case RelationalBoundBinary binary:
                Collect(binary.Left,result);
                Collect(binary.Right,result);
                break;
            case RelationalBoundScalarCall call:
                foreach(var argument in call.Arguments){Collect(argument,result);}
                break;
        }
    }

    // 列を置き換える。置き換えた式の型は元の列の型と同じ(射影の式・改名の列・結合の片側の列)。
    private static RelationalBoundExpression Remap(RelationalBoundExpression expression,Func<int,RelationalBoundExpression> map){
        switch(expression){
            case RelationalBoundColumn column:
                return map(column.Index);
            case RelationalBoundUnary unary:
                return unary with{Operand=Remap(unary.Operand,map)};
            case RelationalBoundBinary binary:
                return binary with{Left=Remap(binary.Left,map),Right=Remap(binary.Right,map)};
            case RelationalBoundScalarCall call:
                return call with{Arguments=call.Arguments.Select(argument=>Remap(argument,map)).ToImmutableArray()};
            default:
                return expression;
        }
    }

    /// <summary>例外になりうる式か。整数と decimal の算術はあふれ(言語仕様6.6)、割り算・余りは 0 で割ると例外になる。double は例外にならない。</summary>
    internal static bool MayThrow(RelationalBoundExpression expression){
        switch(expression){
            case RelationalBoundScalarCall:
                return true;
            case RelationalBoundUnary unary:
                if(unary.Operator==RelationalUnaryOperator.Negate&&unary.Type.IsNumeric&&unary.Type.NumericRank<=2){
                    return true;
                }
                return MayThrow(unary.Operand);
            case RelationalBoundBinary binary:
                switch(binary.Operator){
                    case RelationalBinaryOperator.Add:
                    case RelationalBinaryOperator.Subtract:
                    case RelationalBinaryOperator.Multiply:
                    case RelationalBinaryOperator.Divide:
                    case RelationalBinaryOperator.Remainder:
                        if(binary.OperandType.IsNumeric&&binary.OperandType.NumericRank<=3){
                            return true;
                        }
                        break;
                }
                return MayThrow(binary.Left)||MayThrow(binary.Right);
            default:
                return false;
        }
    }
}
