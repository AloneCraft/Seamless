using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

/// <summary>GROUPING SETS、ROLLUP、CUBE を、組ごとの GROUP BY を UNION ALL でつないだ形へ直す部分。</summary>
internal sealed partial class PgBinder{
    // 組の数だけ、元の表を読み直す。
    private const int SetLimit=64;
    private const string GroupingMark="GROUPING";
    // GROUPING SETS の組を読んでいる所か。
    private bool grouping;

    private BoundQuery Sets(Pg.SelectStmt query,BoundScope? outer,BoundExpression? count){
        var keys=new List<Pg.Node>();
        // GROUP BY に並べた物どうしは、全部の組み合わせになる。
        var sets=query.GroupClause.Aggregate(new List<int[]>{Array.Empty<int>()},(left,node)=>{
            var right=this.Expand(node,keys);
            if((long)left.Count*right.Count>SetLimit){throw this.TooMany();}
            return [..left.SelectMany(a=>right.Select(b=>a.Concat(b).ToArray()))];
        });
        var (before,nested)=(this.aggregates,this.grouping);
        try{
            var branches=new List<BoundQuery>();
            var seen=new HashSet<string>();
            (List<PgType> Types,int Visible,int[] Positions)? first=null;
            foreach(var set in sets){
                (this.aggregates,this.grouping)=(0,true);
                var group=this.Group(query,outer,[..keys],set);
                // GROUP BY DISTINCT は、同じ組を1回だけにする。
                if(query.GroupDistinct&&!seen.Add(string.Join(",",set.Select(index=>group.Same[index]).Distinct().Order()))){continue;}
                var visible=group.Types.Count;
                int[] positions=count is null?[]:this.Positions(query,group);
                first??=(group.Types,visible,positions);
                branches.Add(this.Remember(group.Select,[..group.Types]));
            }
            var (types,shown,order)=first!.Value;
            var distinct=query.DistinctClause.Count>0;
            if(distinct&&branches.Count>1){foreach(var branch in branches){((BoundSelect)branch).Distinct=false;}}
            var rows=this.Union([..branches],[..types],!distinct);
            return count is null?rows:this.Sorted(query,rows,types,shown,order,count);
        }finally{(this.aggregates,this.grouping)=(before,nested);}
    }
    private TranslationUnsupportedException TooMany()=>this.Unsupported(-1,$"GROUPING SETS、ROLLUP、CUBE の組が、{SetLimit}個を超えます。");
    // GROUP BY の1つの部品が表す組。キーは keys へ足し、その番号で返す。
    private List<int[]> Expand(Pg.Node node,List<Pg.Node> keys){
        if(node.GroupingSet is not{} set){
            var start=keys.Count;
            keys.AddRange(Keys(node));
            return [[..Enumerable.Range(start,keys.Count-start)]];
        }
        if(set.Kind==Pg.GroupingSetKind.GroupingSetEmpty){return [[]];}
        if(set.Kind==Pg.GroupingSetKind.GroupingSetSets){
            var all=set.Content.SelectMany(item=>this.Expand(item,keys)).ToList();
            return all.Count<=SetLimit?all:throw this.TooMany();
        }
        // ROLLUP と CUBE の中の (a,b) は、まとめて足すか外す。
        int[][] units=[..set.Content.Select(item=>this.Expand(item,keys)[0])];
        if(set.Kind==Pg.GroupingSetKind.GroupingSetRollup){return [..Enumerable.Range(0,units.Length+1).Select(removed=>units.SkipLast(removed).SelectMany(static unit=>unit).ToArray())];}
        if(units.Length>6){throw this.TooMany();}
        return [..Enumerable.Range(0,1<<units.Length).Select(chosen=>units.Where((_,index)=>(chosen>>index&1)!=0).SelectMany(static unit=>unit).ToArray())];
    }
    private BoundQuery Union(ReadOnlySpan<BoundQuery> parts,PgType[] types,bool all=true)=>
        // 半分ずつに分けて、入れ子を浅くする。
        parts.Length==1?parts[0]:this.Remember(new BoundSetQuery(this.Union(parts[..(parts.Length/2)],types,all),this.Union(parts[(parts.Length/2)..],types,all),SetOperation.Union,all),types);

    // GROUPING(…)。どの組で使うキーかは、GROUP BY を読んだ後に決まる。
    private PgValue Grouping(Pg.GroupingFunc call,BoundScope? scope){
        // GROUPING SETS が無ければ、いつも全部のキーで組を作る。
        if(!this.grouping){return new(Integer(0),PgType.Int4);}
        return new(new BoundCall(GroupingMark,[..call.Args.Select(argument=>new BoundArgument(this.Known(this.Value(argument,scope)).Expression,null,null))],SqlTypeRules.Int),PgType.Int4);
    }
    // この組で使わないキーを NULL にする。キーと同じ式は、中を見る前に、その全体を1つのキーとして扱う。
    private BoundExpression Regrouped(BoundExpression expression,List<BoundExpression> keys,List<BoundExpression> active){
        if(active.Contains(expression)){return expression;}
        if(keys.Contains(expression)){return new BoundLiteral($"({SqlTypeRules.ClrType(expression.Type)})null",expression.Type);}
        switch(expression){
            case BoundCall{Method:GroupingMark} call:
                return Integer(call.Arguments.Aggregate(0,(bits,argument)=>bits<<1|(active.Contains(argument.Expression!)?0:1)));
            // 集約は、組の行の元の値から求める。
            case BoundAggregate or BoundLiteral or BoundColumn:return expression;
            case BoundConvert convert:return convert with{Operand=Next(convert.Operand)};
            case BoundArithmetic arithmetic:return arithmetic with{Left=Next(arithmetic.Left),Right=Next(arithmetic.Right)};
            case BoundConcat concat:return concat with{Left=Next(concat.Left),Right=Next(concat.Right)};
            case BoundNegate negate:return new BoundNegate(Next(negate.Operand));
            case BoundComparison comparison:return comparison with{Left=Next(comparison.Left),Right=Next(comparison.Right)};
            case BoundLogical logical:return logical with{Left=Next(logical.Left),Right=Next(logical.Right)};
            case BoundNot not:return new BoundNot(Next(not.Operand));
            case BoundIsNull test:return test with{Operand=Next(test.Operand)};
            case BoundLike like:return like with{Value=Next(like.Value),Pattern=Next(like.Pattern)};
            case BoundCase choice:return choice with{Branches=[..choice.Branches.Select(branch=>(Next(branch.When),Next(branch.Then)))],Else=choice.Else is{} other?Next(other):null};
            case BoundCoalesce coalesce:return coalesce with{Items=[..coalesce.Items.Select(Next)]};
            case BoundCall call:return call with{Arguments=[..call.Arguments.Select(argument=>argument.Expression is{} value?argument with{Expression=Next(value)}:argument)]};
            default:
                BoundTree.Visit(expression,inner=>{
                    if(inner is BoundCall{Method:GroupingMark}||keys.Contains(inner)&&!active.Contains(inner)){throw this.Unsupported(-1,"GROUPING SETS、ROLLUP、CUBE のキーを、副問い合わせの中で使う形は、変換できません。");}
                });
                return expression;
        }

        BoundExpression Next(BoundExpression inner)=>this.Regrouped(inner,keys,active);
    }
}
