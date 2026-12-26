using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.SqlServer.Functions;
namespace Seamless.Database.SqlTranslation;
internal sealed partial class SqlBinder{
    // ---- 照合順序 ----
    /// <summary>
    /// 式の照合順序の強さ。強いものが、比較や関数の照合順序を決める(SQL Server の「照合順序の優先順位」)。
    /// Conflict は、照合順序の違う列を COLLATE なしでつないだ値。作るだけならよいが、比べるか結果の列にするとエラーになる。
    /// </summary>
    private enum CollationStrength{None,Constant,Column,Conflict,Explicit}
    private readonly record struct CollationLabel(CollationStrength Strength,string? Name);
    // 派生表の列の照合順序は、中の式の強さを引き継ぐ(定数の列は、列どうしの比較でも相手に従う)。
    private readonly Dictionary<CatalogColumn,CollationLabel> derivedLabels=new(ReferenceEqualityComparer.Instance);

    private BoundExpression Collate(BoundExpression value,Identifier collation){
        if(!SqlTypeRules.IsString(value.Type)||value.Type.Name=="xml"){
            throw Unsupported(collation,"SQLT078",$"{value.Type.Name} の COLLATE(本物ではエラー 447)");
        }
        var name=collation.Value.Equals("DATABASE_DEFAULT",StringComparison.OrdinalIgnoreCase)?this.catalog.DatabaseCollation:collation.Value;
        return new BoundConvert(value,value.Type with{Collation=Supported(name,collation)},-1){Collate=true};
    }
    private static string Supported(string name,TSqlFragment at){
        try{
            return SqlCollation.Get(name).Name;
        }catch(SqlFunctionException){
            throw Unsupported(at,"SQLT078",$"照合順序 {name}。同じ文字の比べ方を C# に持っていない");
        }
    }
    /// <summary>式を比べるときの照合順序。明示の COLLATE、列、定数と変数の順に選ぶ。列どうしで違い、COLLATE も無いときは決められない。</summary>
    private string CollationOf(TSqlFragment at,params IEnumerable<BoundExpression> expressions){
        var name=this.ArgumentCollation(at,expressions);
        return expressions.Any(static expression=>SqlTypeRules.IsString(expression.Type))?Supported(name,at):name;
    }
    // 文字を比べない関数の引数。C# に比べ方の無い照合順序でもよい。
    private string ArgumentCollation(TSqlFragment at,IEnumerable<BoundExpression> expressions){
        var label=this.Combine(expressions.Select(this.Label));
        if(label.Strength==CollationStrength.Conflict){
            throw Unsupported(at,"SQLT079","照合順序の違う文字の比較。どちらの照合順序で比べるかを COLLATE で指定する必要がある(本物ではエラー 468)");
        }
        return label.Name??this.catalog.DatabaseCollation;
    }
    // 文字をつないだり選んだりした結果の照合順序。決められないときも、比べるまではエラーにしない。
    private string ResultCollation(IEnumerable<BoundExpression> expressions)=>this.Combine(expressions.Select(this.Label)).Name??this.catalog.DatabaseCollation;
    // 結果として返す列は、比べなくても、照合順序が決まっていなければならない。
    private void CheckResultCollations(BoundQuery query){
        for(var index=0;index<query.Items.Count;index++){
            if(this.Label(query,index).Strength==CollationStrength.Conflict){
                throw new TranslationUnsupportedException("SQLT079",$"未対応: 結果の{index+1}番目の列の照合順序の競合。どちらの照合順序にするかを COLLATE で指定する必要がある(本物ではエラー 451)",0,0);
            }
        }
    }
    private CollationLabel Combine(IEnumerable<CollationLabel> labels){
        var result=default(CollationLabel);
        foreach(var label in labels){
            if(label.Strength==result.Strength&&label.Strength is CollationStrength.Column or CollationStrength.Explicit
                &&!string.Equals(label.Name,result.Name,StringComparison.OrdinalIgnoreCase)){
                if(label.Strength==CollationStrength.Explicit){
                    throw new TranslationUnsupportedException("SQLT079",$"未対応: COLLATE で指定した照合順序 {result.Name} と {label.Name} の競合(本物ではエラー 468)",0,0);
                }
                result=result with{Strength=CollationStrength.Conflict};
            }else if(label.Strength>result.Strength){
                result=label;
            }
        }
        return result;
    }
    private CollationLabel Label(BoundExpression expression){
        if(!SqlTypeRules.IsString(expression.Type)||SqlTypeRules.IsNull(expression.Type)){return default;}
        var constant=new CollationLabel(CollationStrength.Constant,this.catalog.DatabaseCollation);
        var label=expression switch{
            BoundConvert{Collate:true} collate=>new(CollationStrength.Explicit,collate.Target.Collation),
            BoundConvert convert=>this.Label(convert.Operand),
            BoundColumn column=>this.derivedLabels.TryGetValue(column.Column,out var derived)?derived
                :column.Type.Collation is{} name?new(CollationStrength.Column,name):constant,
            BoundConcat concat=>this.Combine([this.Label(concat.Left),this.Label(concat.Right)]),
            BoundCase @case=>this.Combine([..@case.Branches.Select(branch=>this.Label(branch.Then)),@case.Else is null?default:this.Label(@case.Else)]),
            // ISNULL の結果は、1つ目の値の型と照合順序になる。
            BoundCoalesce{IsSqlServerIsNull:true} isNull=>isNull.Items.Select(this.Label).FirstOrDefault(static item=>item.Strength!=CollationStrength.None),
            BoundCoalesce coalesce=>this.Combine(coalesce.Items.Select(this.Label)),
            BoundNullIf nullIf=>this.Label(nullIf.Left),
            // 利用者が作った関数の結果は、引数によらず、データベースの既定の照合順序の変数と同じ扱いになる。
            BoundCall call when !call.Method.StartsWith(FunctionsNamespace,StringComparison.Ordinal)=>constant,
            BoundCall call=>this.Combine(call.Arguments.Select(argument=>argument.Expression is null?default:this.Label(argument.Expression))),
            BoundAggregate{Argument:{} argument}=>this.Label(argument),
            BoundWindow{Arguments:[var value,..]}=>this.Label(value),
            BoundScalarSubquery scalar=>this.Label(scalar.Query.SelectItems[0].Expression),
            _=>constant
        };
        return label.Strength==CollationStrength.None?constant:label;
    }
    private CollationLabel Label(BoundQuery query,int column)=>query is BoundSetQuery set
        ?this.Combine([this.Label(set.Left,column),this.Label(set.Right,column)]):this.Label(query.Items[column].Expression);
}
