using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;

namespace Seamless.Database.PostgreSql;

/// <summary>前の段の行から次の段の行を作る、再帰の問い合わせを書く。</summary>
internal sealed partial class PostgreSqlWriter{
    // 何段目の行か。元の列の名前と重ならないように、変数の印を付ける。
    private const string depth="@@depth";

    // 問い合わせの前に付ける WITH RECURSIVE。段の数の上限は、PostgreSQL に指定が無いので、行に段の番号を持たせて確かめる。
    private string Recursion(NativeRecursiveCte cte){
        if(cte.Columns.Contains(depth)){throw new NotSupportedException("再帰の問い合わせに、"+depth+" という名前の列があります。");}
        var anchor=WithDepth(cte.Anchor,new NativeConstantExpression(0));
        var (step,_)=Carry(cte.Step) is{Name:not null} found?found:throw Unknown();
        this.types.Query(new(null,[]){RecursiveCte=cte with{Anchor=anchor,Step=step}});
        var first=this.types.After(anchor);
        var next=this.types.After(step);
        var body=this.Query(step);
        if(body.Split(this.RecursiveCteName).Length!=2){throw Unknown();}
        var columns=cte.Columns.Add(depth);
        var kinds=cte.Columns.Select(name=>first.GetValueOrDefault(name)??throw new NotSupportedException("再帰の問い合わせの列の型が決まりません。 "+name)).ToArray();
        for(var index=0;index<kinds.Length;index++){
            // SQL Server は、始まりの行と次の段の行とで、列の型が同じでなければ作れない。
            if(next.GetValueOrDefault(cte.Columns[index]) is not{} type||Type(type)!=Type(kinds[index])){
                throw new NotSupportedException("再帰の問い合わせの列 "+cte.Columns[index]+" の型が、始まりの行と次の段の行とで違います。");
            }
        }
        // PostgreSQL は、文字の列の長さと比べ方も、両方で同じことを求める。
        string Values(string alias)=>string.Join(",",cte.Columns.Select((name,index)=>alias+"."+this.Quote(name)+"::"+this.ColumnType(kinds[index])));
        var level="r."+this.Quote(depth);
        return "WITH RECURSIVE "+this.RecursiveCteName+"("+this.ColumnList(columns)+") AS (SELECT "+Values("a")+",a."+this.Quote(depth)+" FROM ("+this.Query(anchor)+") AS a UNION ALL SELECT "
            +Values("r")+","+(cte.MaxRecursion==0?level+"+1":FormattableString.Invariant($"{Support}next_depth({level},{cte.MaxRecursion})"))+" FROM ("+body+") AS r) ";

        static NotSupportedException Unknown()=>new("再帰の問い合わせのうち、前の段の行をまとめたり並べ替えたりする形は、PostgreSQL の形で書けません。");
        static NativeQuery WithDepth(NativeQuery query,NativeExpression value)=>query.Stages.LastOrDefault() is NativeSelect select
            ?query with{Stages=query.Stages.SetItem(query.Stages.Length-1,select with{Columns=select.Columns.Add(new(depth,value))})}:throw Unknown();
        // 前の段の行の番号を、結合と射影を通して最後の列まで運ぶ。
        static (NativeQuery Query,string? Name) Carry(NativeQuery query){
            var name=default(string);
            if(!query.RecursiveSourceColumns.IsDefault){
                query=query with{RecursiveSourceColumns=query.RecursiveSourceColumns.Add(depth)};
                name=depth;
            }
            for(var index=0;index<query.Stages.Length;index++){
                switch(query.Stages[index]){
                    case NativeJoin join when name is not null:name="Item1."+name;break;
                    case NativeJoin join:
                        var (right,inner)=Carry(join.Right);
                        if(inner is null){break;}
                        if(join.IsLeft){throw Unknown();}
                        query=query with{Stages=query.Stages.SetItem(index,join with{Right=right})};
                        name="Item2."+inner;
                        break;
                    case NativeSelect select when name is not null:
                        query=query with{Stages=query.Stages.SetItem(index,select with{Columns=select.Columns.Add(new(depth,new NativeColumnExpression(name)))})};
                        name=depth;
                        break;
                    case NativeSelect or NativeFilter:break;
                    default:if(name is not null){throw Unknown();}break;
                }
            }
            return (query,name);
        }
    }
}
