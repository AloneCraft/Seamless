using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

// 前の段の行から次の段の行を作る、再帰の問い合わせ(自分自身を使う WITH)を書く。
// 段の数の上限は、Oracle に指定が無いので、行に段の番号を持たせて確かめる。
internal sealed partial class OracleWriter{
    /// <summary>次の段が読む、前の段の行。普通の表と同じ形で読む。Oracle は、FROM に直に書いた名前だけを、前の段の行と見なす。</summary>
    internal const string Recursive="@@recursion";
    // 何段目の行か。元の列の名前と重ならないように、変数の印を付ける。
    private const string level="@@level";

    // 問い合わせの前に付ける WITH。
    private string Recursion(NativeRecursiveCte cte){
        if(cte.Columns.Contains(level)){throw new NotSupportedException("再帰の問い合わせに、"+level+" という名前の列があります。");}
        _=this.types.Query(cte.Anchor);
        var first=this.types.After(cte.Anchor);
        SqlTypeDescriptor[] kinds=[..cte.Columns.Select(name=>first.GetValueOrDefault(name) is{} type&&!SqlTypeRules.IsNull(type)?type:throw new NotSupportedException("再帰の問い合わせの列の型が決まりません。 "+name))];
        var previous=new NativeTable("",Recursive,Recursive,[..cte.Columns.Select(static name=>new NativeColumn(name,"System.Object",true)),new(level,"System.Int32",false)],[]);
        if(cte.Step.Stages is not[..var reading,NativeSelect select]||!cte.Columns.All(name=>select.Columns.Any(column=>column.Name==name))){throw Unknown();}
        var (stages,depth)=Read(cte.Step with{Stages=reading});
        // 段の番号は、WHERE でも読む。Oracle は、WHERE に書いた列だけを見て、前と同じ行に戻ったと決めて止める。
        var counted=new NativeColumnExpression(depth??throw Unknown());
        var previousRows=stages with{Stages=stages.Stages.Add(new NativeFilter(new NativeBinaryExpression(">=",counted,new NativeConstantExpression(0)){UsesSqlNullSemantics=true}))};
        NativeExpression[] values=[..cte.Columns.Select(name=>select.Columns.Single(column=>column.Name==name).Expression)];
        SqlTypeDescriptor[] types=[..kinds,SqlTypeRules.Int];
        string[] names=[..cte.Columns.Append(level).Select(this.Quote)];
        var enclosing=source.WorkTables;
        source.WorkTables=[..enclosing,new(Recursive,[..cte.Columns.Select((name,index)=>new NativeProcedureWorkColumn(name,kinds[index].ToString(),true,kinds[index].Collation)),new(level,"int",false,null)],[],[])];
        string anchor,step;
        try{
            this.states.Recursion(cte,kinds);
            anchor=this.Lines(new(cte.Anchor,[..cte.Columns.Select(static name=>new NativeColumnExpression(name)),new NativeConstantExpression(0)]),types,names,Kept);
            step=this.Lines(new(previousRows,[..values,counted]),types,names,(expression,text,type)=>ReferenceEquals(expression,counted)
                ?cte.MaxRecursion==0?text+"+1":this.Support("next_level",text+","+cte.MaxRecursion.ToString(CultureInfo.InvariantCulture)):Kept(expression,text,type));
            for(var index=0;index<kinds.Length;index++){
                // SQL Server は、始まりの行と次の段の行とで、列の型が同じでなければ作れない。
                if(Type(this.types.Get(values[index]))!=Type(kinds[index])){throw new NotSupportedException("再帰の問い合わせの列 "+cte.Columns[index]+" の型が、始まりの行と次の段の行とで違います。");}
            }
        }finally{source.WorkTables=enclosing;}
        // 前の段の行を読む所は1つだけで、入れ子の SELECT の中では読めない。
        if(!ReadsDirectly(step,this.RecursiveCteName)){throw Unknown();}
        return "WITH "+this.RecursiveCteName+"("+string.Join(",",names)+") AS ("+anchor+" UNION ALL "+step+") ";

        string Kept(NativeExpression expression,string text,SqlTypeDescriptor type)=>
            this.Typed(this.Enlarged(expression,this.ConvertValue(expression,text,this.types.Get(expression),type,this.states.Get(expression)),type,null),type);
        static NotSupportedException Unknown()=>new("再帰の問い合わせのうち、前の段の行をまとめたり、副問い合わせの中で読んだりする形は、Oracle の形で書けません。");
        // 前の段の行を表に置き換え、段の番号の列の名前を求める。
        (NativeQuery Query,string? Level) Read(NativeQuery query){
            var name=default(string);
            if(!query.RecursiveSourceColumns.IsDefault){
                query=query with{RecursiveSourceColumns=default,Table=previous};
                name=level;
            }
            for(var index=0;index<query.Stages.Length;index++){
                switch(query.Stages[index]){
                    case NativeFilter:break;
                    case NativeJoin join when name is not null:name="Item1."+name;break;
                    case NativeJoin join:
                        var (right,inner)=Read(join.Right);
                        if(inner is null){break;}
                        if(join.IsLeft){throw Unknown();}
                        query=query with{Stages=query.Stages.SetItem(index,join with{Right=right})};
                        name="Item2."+inner;
                        break;
                    default:if(name is not null){throw Unknown();}break;
                }
            }
            return (query,name);
        }
    }
    // 名前が1回だけ現れ、それを囲む括弧が、結合をまとめる括弧だけか。
    private static bool ReadsDirectly(string sql,string name){
        var at=sql.IndexOf(name,StringComparison.Ordinal);
        if(at<0||sql.IndexOf(name,at+1,StringComparison.Ordinal)>=0){return false;}
        var opened=new Stack<int>();
        for(var index=0;index<at;index++){
            switch(sql[index]){
                case '\'' or '"':index=sql.IndexOf(sql[index],index+1);break;
                case '(':opened.Push(index);break;
                case ')':opened.Pop();break;
            }
        }
        return opened.All(index=>!sql.AsSpan(index+1).StartsWith("SELECT ",StringComparison.Ordinal)&&!sql.AsSpan(index+1).StartsWith("WITH ",StringComparison.Ordinal));
    }
}
