namespace Seamless.Database.SqlTranslation;
/// <summary>
/// いくつかの値が決まれば、問い合わせの行が1つに決まるかを調べる。同じ値の行があると答えが決まらない ROW_NUMBER などを、変換してよいかの判断に使う。
/// 根拠にするのは、主キー、GROUP BY のキー、DISTINCT と集合演算、番号を付けた列、等しいと決まっている列だけ。ビューの行は、決まらないものとする。
/// </summary>
internal sealed class RowIdentity{
    private readonly BoundScope scope;
    private readonly HashSet<BoundExpression> known;
    private readonly HashSet<RowBinding> settled=[];
    private RowIdentity(BoundSelect select,IEnumerable<BoundExpression> keys){
        this.scope=select.Scope;
        this.known=[..keys.Select(Plain)];
        while(this.Learn(select.From)|(select.Where is{} where&&BoundTree.Conjuncts(where).Aggregate(false,(changed,test)=>this.Equal(test,true)||changed))){}
    }
    /// <summary>keys の値が同じ行が、SELECT の並べる前の行(GROUP BY があれば、まとめた後の行)に2つ無いか。</summary>
    internal static bool Determines(BoundSelect select,IEnumerable<BoundExpression> keys){
        var identity=new RowIdentity(select,keys);
        if(select.GroupBy.Count!=0){return select.Scope.RollupKeys is null&&select.GroupBy.All(identity.Knows);}
        return select.HasAggregates||identity.Settled(select.From)
            ||identity.known.Any(value=>value is BoundWindow{Function:"ROW_NUMBER"} number&&number.Partition.All(identity.Knows));
    }
    // 結果の列 columns が決まれば、結果の行が1つに決まるか。
    private static bool Determines(BoundQuery query,IReadOnlyCollection<int> columns){
        if(query is BoundSetQuery set){return !set.All&&columns.Count==set.Items.Count;}
        var select=(BoundSelect)query;
        return select.Distinct&&columns.Count==select.Items.Count||Determines(select,columns.Select(index=>select.Items[index].Expression));
    }
    // 外側の問い合わせの行の列は、この問い合わせの間は変わらない。
    private bool Knows(BoundExpression value)=>Plain(value) is var plain&&(plain is BoundLiteral||this.known.Contains(plain)||plain is BoundColumn column&&(column.Row.Scope!=this.scope||this.settled.Contains(column.Row)));
    private bool Settled(BoundFrom from)=>from is BoundUnitFrom||from is BoundJoinFrom join&&this.Settled(join.Left)&&this.Settled(join.Right)
        ||BoundTree.RowsUnder(from) is{Count:>0} rows&&rows.All(this.settled.Contains);
    // 新しく分かったことがあれば true。
    private bool Learn(BoundFrom from){
        switch(from){
            case BoundTableFrom{AsOf:null,Row:var row}:
                return !row.Relation.IsView&&row.Relation.WorkKeys.Append(row.Relation.PrimaryKey).Any(keys=>keys.Count!=0
                    &&keys.All(key=>row.Relation.Columns.Any(column=>column.Name==key&&this.Knows(new BoundColumn(row,column)))))&&this.settled.Add(row);
            case BoundFilteredTableFrom filtered:return this.Learn(filtered.Table)|this.Equal(filtered.Predicate,true);
            case BoundDerivedFrom{Row:var row} derived:{
                int[] columns=[..row.Relation.Columns.Select(static(column,index)=>(column,index)).Where(item=>this.Knows(new BoundColumn(row,item.column))).Select(static item=>item.index)];
                return !this.settled.Contains(row)&&Determines(derived.Query,columns)&&this.settled.Add(row);
            }
            case BoundJoinFrom join:{
                var changed=this.Learn(join.Left)|this.Learn(join.Right);
                // 外部結合の右の行は、左の行が決まって初めて、結ぶ条件から決まる。
                if(join.Condition is{} condition&&(join.Kind!=JoinKind.Left||this.Settled(join.Left))){
                    foreach(var test in BoundTree.Conjuncts(condition)){changed|=this.Equal(test,join.Kind!=JoinKind.Left);}
                }
                return changed;
            }
            default:return false;
        }
    }
    // 等しいと決まっている列の、片方が決まれば、もう片方も決まる。
    private bool Equal(BoundExpression test,bool constants){
        if(test is not BoundComparison{Operation:"Equal"} equal){return false;}
        var (left,right)=(Plain(equal.Left),Plain(equal.Right));
        if(left is not(BoundColumn or BoundLiteral)||right is not(BoundColumn or BoundLiteral)||!constants&&(left is BoundLiteral||right is BoundLiteral)
            // 文字は、列と同じ比べ方で等しいときだけ、同じ値とみなせる。
            ||new[]{left,right}.Any(value=>value is BoundColumn&&SqlTypeRules.IsString(value.Type)&&value.Type.Collation!=equal.Collation)){return false;}
        var (first,second)=(this.Knows(left),this.Knows(right));
        return first!=second&&this.known.Add(first?right:left);
    }
    // 名札だけの変換と、同じ照合順序を書いた COLLATE は、値も比べ方も変えない。
    private static BoundExpression Plain(BoundExpression value){
        while(value is BoundConvert{Style:-1} convert&&convert.Operand.Type.Collation==convert.Target.Collation){value=convert.Operand;}
        return value;
    }
}
