using System.Globalization;

namespace Seamless.Database.Oracle;

// OVER の付いた関数を、T-SQL の OVER へ直す。
internal sealed partial class OracleReader{
    private OracleValue Over(OracleCall call,OracleWindow window){
        var scope=this.scope??throw Refuse($"ここでは {call.Name} の OVER を使えません。");
        if(call.Distinct){throw Refuse($"{call.Name}(DISTINCT …) の OVER は、まだ変換できません。");}
        // 0行の範囲は、元の DB では答えが NULL、SQL Server ではエラーになる。
        if(window.Frame is{} frame&&(frame.First??long.MinValue)>(frame.Last??long.MaxValue)){throw Refuse("OVER の範囲の始まりが、終わりより後にあります。");}
        switch(call.Name){
            case "ROW_NUMBER" or "RANK" or "DENSE_RANK":
                if(call.Arguments.Length!=0){throw Refuse($"{call.Name} に引数を書く形は、変換できません。");}
                return Number($"{call.Name}(){this.Clause(call.Name,window,scope)}",18,0) with{SqlType="bigint",NotNull=true,Least=1};
            case "LAG" or "LEAD":return this.Neighbor(call,this.Clause(call.Name,window,scope));
            case "COUNT" or "SUM" or "AVG" or "MIN" or "MAX":return this.Aggregate(call,this.Clause(call.Name,window,scope));
            default:throw Refuse($"{call.Name} の OVER は、まだ変換できません。変換できるのは ROW_NUMBER、RANK、DENSE_RANK、LAG、LEAD、COUNT、SUM、AVG、MIN、MAX です。{(call.Name switch{
                "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE"=>"ROW_NUMBER で番号を付けた問い合わせを結び付けて、その番号の行の値を読む形に直してください。",
                "RATIO_TO_REPORT"=>"値を SUM(…) OVER (…) で割り、ROUND で桁を決める形に直してください。",
                _=>"元の DB で、これらの関数だけを使う形に直してください。"
            })}");
        }
    }
    private string Clause(string name,OracleWindow window,Scope scope){
        var ranks=name is "ROW_NUMBER" or "RANK" or "DENSE_RANK" or "LAG" or "LEAD";
        // 決まった値は、組も順も分けない。
        var partition=window.Partition.Select(this.Part).Where(static key=>key.Length!=0).ToArray();
        var order=window.Order.Select(key=>this.Sorted(key,this.Translate(key.Value))).Where(static key=>key.Length!=0).ToArray();
        if(ranks&&order.Length==0){throw Refuse($"{name} の OVER に、行の順を決める ORDER BY がありません。答えが決まりません。ORDER BY の最後に、主キーの列を足してください。");}
        if(order.Length==0&&window.Frame is{Rows:true} rows&&(rows.First is not null||rows.Last is not null)){
            throw Refuse("OVER に ROWS の範囲がありますが、行の順が決まりません。ORDER BY の最後に、主キーの列を足してください。");
        }
        // 順が無ければ、RANGE では組の全部の行が同じ順位になる。
        return " OVER("+string.Join(" ",new[]{partition.Length==0?"":"PARTITION BY "+string.Join(",",partition),order.Length==0?"":"ORDER BY "+string.Join(",",order),
            order.Length==0||ranks||window.Frame is null?"":$"{(window.Frame.Rows?"ROWS":"RANGE")} BETWEEN {Edge(window.Frame.First,"UNBOUNDED PRECEDING")} AND {Edge(window.Frame.Last,"UNBOUNDED FOLLOWING")}"}.Where(static part=>part.Length!=0))+")";

        static string Edge(int? edge,string end)=>edge switch{null=>end,0=>"CURRENT ROW",<0=>Text(-edge.Value)+" PRECEDING",_=>Text(edge.Value)+" FOLLOWING"};
    }
    private string Part(OracleExpression key){
        var value=Whole(AsValue(this.Translate(key)));
        if(value.Kind is OracleKind.Bytes or OracleKind.Double or OracleKind.Zoned){throw Refuse("浮動小数、バイト列、時間帯のある日時での PARTITION BY は、まだ変換できません。");}
        return value.Kind==OracleKind.Null||value.Constant is not null||value.Word is not null?"":value.Sql;
    }
    /// <summary>前か後の行の値。その行が無いときの値は、読む値と合わせて1つの型になる。</summary>
    private OracleValue Neighbor(OracleCall call,string over){
        if(call.Arguments.Length is 0 or >3){throw Refuse($"{call.Name} の引数の数が違います。");}
        var value=Whole(this.Value(call.Arguments[0]));
        if(value.Kind==OracleKind.Null){throw Refuse($"{call.Name} で、決まった NULL を読んでいます。");}
        var missing=call.Arguments.Length>2?Whole(this.Value(call.Arguments[2])):Null;
        var offset=call.Arguments.Length<2?"1":call.Arguments[1] is OracleLiteral{Kind:OracleLiteralKind.Number,Text:var count}&&int.TryParse(count,NumberStyles.None,CultureInfo.InvariantCulture,out var number)?Text(number)
            :throw Refuse($"{call.Name} の行の数は、決まった整数だけを変換できます。");
        if(missing.Kind==OracleKind.Null){return value with{Sql=$"{call.Name}({value.Sql},{offset}){over}",NotNull=false,Open=null,Word=null,Constant=null};}
        // 元の DB は、行が無いときの値を、読む値の型に直す。長い文字は切れるか、エラーになる。
        if(value.Kind!=missing.Kind){throw Refuse($"{call.Name} で、読む値と、行が無いときの値の種類が違います。");}
        var type=Unified([value,missing]);
        return type with{Sql=$"{call.Name}({Same(value)},{offset},{Same(missing)}){over}",NotNull=value.NotNull&&missing.NotNull,Open=null,Word=null,Constant=null};

        string Same(OracleValue item)=>type.Kind==OracleKind.Text||item.TypeText==type.TypeText?item.Sql:$"CAST({item.Sql} AS {type.TypeText})";
    }
}
