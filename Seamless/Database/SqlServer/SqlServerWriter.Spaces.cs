using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.SqlServer;

// 後ろの空白の違いを区別する文字を書く。SQL Server の比較、並べ替え、重複の除去は、どれも後ろの空白の違いを無視する。
// 文字コードの順で比べる Ordinal は、長さなどを足して同じ答えにする。ほかの比べ方(_NOPAD)は断る。
internal sealed partial class SqlServerWriter{
    private const string BinaryRule=" COLLATE Latin1_General_100_BIN2";
    // 後ろの空白の違いを区別する列が1つも無い DB では、型を調べない。
    private readonly NativeExpressionTypes? types=source?.Catalog is{} catalog&&(KeepsSpaces(source.DefaultCollation)
        ||catalog.Schemas.Any(static schema=>schema.Tables.Any(static table=>table.Columns.Any(static column=>SqlServerKeys.KeepsSpaces(column.Type)))))?new(source):null;

    private static bool KeepsSpaces(string collation)=>!SqlCollation.Get(collation).IgnoresTrailingSpaces;
    private bool KeepsSpaces(SqlTypeDescriptor type)=>SqlTypeRules.IsString(type)&&KeepsSpaces(type.Collation??source!.DefaultCollation);
    private bool IsOrdinal(SqlTypeDescriptor type)=>(type.Collation??source!.DefaultCollation).Equals("Ordinal",StringComparison.OrdinalIgnoreCase);
    /// <summary>後ろの空白の違いを区別する文字だと分かっている式か。</summary>
    private bool Keeps(NativeExpression expression)=>this.types?.Find(expression) is{} type&&this.KeepsSpaces(type);
    private static NotSupportedException NotPadded(string purpose)=>new($"SQL Server は後ろの空白の違いを無視するので、この文字の値を{purpose}と答えが変わります。両方の値に TrimEnd(' ') を付けると書けます。");

    private protected override void Enter(NativeQuery query){
        // 内側の問い合わせの型は、外側と一緒に決めてある。
        if(this.types is null||query.Stages.IsEmpty||this.types.Before(query.Stages[0]).Count!=0){return;}
        _=this.types.Query(query);
    }
    private protected override void Enter(NativeProcedureRows rows){
        if(this.types is null){return;}
        this.types.Rows(rows.Source,rows.Items);
        if(rows.Order.Any(key=>this.KeepsSpaces(this.types.Get(rows.Items[key.Column])))){throw NotPadded("並べる");}
    }
    private protected override string OrderKey(NativeExpression expression,string? qualifier=null){
        var text=base.OrderKey(expression,qualifier);
        if(this.types is null){return text;}
        var type=this.types.Get(expression);
        if(!this.KeepsSpaces(type)){return text;}
        if(!this.IsOrdinal(type)){throw NotPadded("並べる");}
        // 短い方の後ろに空白を足して比べるので、どの文字よりも小さい文字で終わらせる。
        return "(CONVERT(nvarchar(max),"+text+")+NCHAR(0))"+BinaryRule;
    }
    // 並べ替えのキーが式になると、DISTINCT や集合演算の結果には直接付けられない。
    private protected override string Ordered(string sql,string[] columns,IReadOnlyList<NativeOrdering> orders)=>
        orders.Any(order=>this.Keeps(order.Expression))?"SELECT "+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(this.RowAlias("o"))+this.Order(orders):base.Ordered(sql,columns,orders);

    private protected override bool SeparatesDistinct(NativeDistinct distinct)=>this.types is not null&&this.types.Before(distinct).Values.Any(this.MayKeep);
    private protected override string Distinct(NativeDistinct distinct,string sql,string[] columns)=>
        this.SeparatesDistinct(distinct)?this.Distinct(sql,columns,this.types!.Before(distinct)):base.Distinct(distinct,sql,columns);
    private bool MayKeep(SqlTypeDescriptor? type)=>type is null||this.KeepsSpaces(type);
    private string Distinct(string sql,string[] columns,IReadOnlyDictionary<string,SqlTypeDescriptor?> row){
        var kept=new HashSet<string>(StringComparer.Ordinal);
        foreach(var name in columns){
            var type=row.GetValueOrDefault(name)??throw new NotSupportedException("列の型が決まらないため、重複を除けません。 "+name);
            if(!this.KeepsSpaces(type)){continue;}
            if(!this.IsOrdinal(type)){throw NotPadded("重複を除く");}
            kept.Add(name);
        }
        var alias=this.RowAlias("d");
        string Value(string name)=>alias+"."+this.Quote(name)+(kept.Contains(name)?BinaryRule:"");
        return "SELECT "+string.Join(",",columns.Select(name=>Value(name)+(kept.Contains(name)?" AS "+this.Quote(name):"")))+" FROM ("+sql+")"+this.As(alias)
            +" GROUP BY "+string.Join(",",columns.Select(Value).Concat(columns.Where(kept.Contains).Select(name=>"DATALENGTH("+alias+"."+this.Quote(name)+")")));
    }
    private protected override string SetOperation(NativeSetOperation set,string left,string right,string[] columns){
        if(this.types is null||set.Operator=="Concat"){return base.SetOperation(set,left,right,columns);}
        var (row,other)=(this.types.Before(set),this.types.After(set.Right));
        if(!columns.Any(name=>this.MayKeep(row.GetValueOrDefault(name))||this.MayKeep(other.GetValueOrDefault(name)))){return base.SetOperation(set,left,right,columns);}
        if(set.Operator!="Union"){throw NotPadded("行どうしで比べる");}
        return this.Distinct(left+" UNION ALL "+right,columns,columns.ToDictionary(static name=>name,name=>row.GetValueOrDefault(name) is{} first&&other.GetValueOrDefault(name) is{} second
            ?this.KeepsSpaces(second)?second:first:null,StringComparer.Ordinal));
    }
}
