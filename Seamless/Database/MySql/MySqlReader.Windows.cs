using System.Globalization;

namespace Seamless.Database.MySql;

// OVER の付いた関数を、T-SQL の OVER へ直す。
internal sealed partial class MySqlReader{
    // Seamless が書く OVER の、書き出し。
    private const string overClause=" OVER(";
    // 結果に出す桁に丸められていない割り算が、いま読んでいる式にあるか。
    private bool divided;
    private static bool IsWindowed(MySqlValue value)=>value.Sql.Contains(overClause,StringComparison.Ordinal);
    private MySqlValue Over(MySqlOver over){
        var call=over.Call;
        if(this.scope is not{} scope){throw Refuse($"ここでは {call.Name} の OVER を使えません。");}
        var window=Named(over.Window,scope.Windows);
        switch(call.Name){
            case "ROW_NUMBER" or "RANK" or "DENSE_RANK":
                // MySQL は、順位の関数に書いた範囲を見ない。
                return new($"{call.Name}(){this.Clause(call.Name,window with{Frame=null},scope)}",MySqlKind.Integer,"bigint"){Precision=19,Unsigned=true};
            case "LAG" or "LEAD":return this.Neighbor(call,this.Clause(call.Name,window with{Frame=null},scope));
            case "COUNT" or "SUM" or "AVG" or "MIN" or "MAX":return this.Aggregate(call,this.Clause(call.Name,window,scope));
            default:throw Refuse($"{call.Name} の OVER は、まだ変換できません。変換できるのは ROW_NUMBER、RANK、DENSE_RANK、LAG、LEAD、COUNT、SUM、AVG、MIN、MAX です。{(call.Name switch{
                "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE"=>"ROW_NUMBER で番号を付けた問い合わせを結び付けて、その番号の行の値を読む形に直してください。",
                "PERCENT_RANK"=>"(RANK() OVER (…)-1)/NULLIF(COUNT(*) OVER (…)-1,0) の形に直してください。",
                _=>"元の DB で、これらの関数だけを使う形に直してください。"
            })}");
        }
    }
    // 窓の名前を、書いてある中身に直す。中身を足して使う形は、MySQL が重なりを断っている。
    private static MySqlWindow Named(MySqlWindow window,IReadOnlyList<(string Name,MySqlWindow Window)> windows){
        if(window.Name is null){return window;}
        var found=windows.FirstOrDefault(item=>item.Name.Equals(window.Name,StringComparison.OrdinalIgnoreCase)).Window??throw Refuse($"WINDOW 句に、名前 {window.Name} がありません。");
        var original=Named(found,windows);
        return new(null,original.Partition,original.Order.Length==0?window.Order:original.Order,window.Frame??original.Frame);
    }
    private string Clause(string name,MySqlWindow window,Scope scope){
        var ranks=name is "ROW_NUMBER" or "RANK" or "DENSE_RANK" or "LAG" or "LEAD";
        if(ranks&&window.Order.Length==0){throw Refuse($"{name} の OVER に ORDER BY がありません。行の順番が決まらないので、答えも決まりません。ORDER BY の最後に、主キーの列を足してください。");}
        var aliases=scope.SeesAliases;
        // OVER の中から、選ぶ列の別名は見えない。
        scope.SeesAliases=false;
        try{
            var partition=window.Partition.Select(this.Part).ToArray();
            var order=window.Order.Select(key=>{
                var value=this.Compared(key.Expression,"ORDER BY");
                return Labeled(value).Sql+(key.Descending?" DESC":"");
            }).ToArray();
            return overClause+string.Join(" ",new[]{partition.Length==0?"":"PARTITION BY "+string.Join(",",partition),order.Length==0?"":"ORDER BY "+string.Join(",",order),Frame(window)}.Where(static part=>part.Length!=0))+")";
        }finally{scope.SeesAliases=aliases;}
    }
    private string Part(MySqlExpression key){
        var value=Labeled(this.Compared(key,"PARTITION BY"));
        return (IsTrimmed(key)?Unpadded(value)??value:value).Sql;
    }
    private MySqlValue Compared(MySqlExpression key,string place){
        var value=this.Number(key);
        if(value.Literal is not null||value.Kind==MySqlKind.Null){throw Refuse($"OVER の {place} に、決まった値を書いています。何も決めないので、消してください。");}
        if(value.Shown is not null||value.OnlyShown){throw Refuse($"OVER の {place} に、割り算の結果があります。先に ROUND か CAST で桁を決めてください。");}
        if(value.Kind==MySqlKind.Bytes){throw Refuse($"OVER の {place} に、バイト列があります。SQL Server では後ろの 0 を区別しないため、変換できません。");}
        return value;
    }
    private static string Frame(MySqlWindow window){
        if(window.Frame is not{} frame){return "";}
        if(!frame.Rows&&(frame.First.Count??frame.Last.Count) is not null){throw Refuse("OVER の範囲を、値の差(RANGE 数 PRECEDING)で書く形は、まだ変換できません。");}
        if(window.Order.Length==0){
            // 並べる値が無ければ、RANGE では組の全部の行が同じ順位になる。
            if(!frame.Rows||frame is{First.Place:"UNBOUNDED PRECEDING",Last.Place:"UNBOUNDED FOLLOWING"}){return "";}
            throw Refuse("OVER に、ORDER BY が無いのに ROWS の範囲があります。行の順番が決まらないので、答えも決まりません。ORDER BY の最後に、主キーの列を足してください。");
        }
        return $"{(frame.Rows?"ROWS":"RANGE")} BETWEEN {Edge(frame.First)} AND {Edge(frame.Last)}";

        static string Edge(MySqlEdge edge)=>edge.Count switch{
            null=>edge.Place,
            MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:var count} when int.TryParse(count,NumberStyles.None,CultureInfo.InvariantCulture,out var number)=>Text(number)+" "+edge.Place,
            _=>throw Refuse("OVER の範囲の行の数は、決まった整数だけを変換できます。")
        };
    }
    /// <summary>前か後の行の値。その行が無いときの値は、読む値と合わせて1つの型になる。</summary>
    private MySqlValue Neighbor(MySqlCall call,string over){
        var value=this.Number(call.Arguments[0]);
        if(value.Kind==MySqlKind.Null){throw Refuse($"{call.Name} で、決まった NULL を読んでいます。");}
        var missing=call.Arguments.Length>2?this.Number(call.Arguments[2]):Null();
        if(new[]{value,missing}.Any(static item=>item.Shown is not null||item.OnlyShown)){throw Rounded();}
        var offset="1";
        if(call.Arguments.Length>1){
            offset=call.Arguments[1] is MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:var count}&&int.TryParse(count,NumberStyles.None,CultureInfo.InvariantCulture,out var number)?Text(number):throw Refuse($"{call.Name} の行の数は、決まった整数だけを変換できます。");
        }
        if(value.SqlType=="bit"){value=AsDigits(value) with{IsBits=true};}
        if(missing.Kind==MySqlKind.Null){return value with{Sql=$"{call.Name}({value.Sql},{offset}){over}",Literal=null};}
        var type=this.Unified([value,missing],out var same);
        var read=same[0].TypeText==type.TypeText?same[0].Sql:$"CAST({same[0].Sql} AS {type.TypeText})";
        return type with{Sql=$"{call.Name}({read},{offset},{same[1].Sql}){over}",Loose=false};
    }
}
