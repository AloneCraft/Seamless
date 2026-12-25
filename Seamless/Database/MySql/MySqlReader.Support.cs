using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.MySql;

// Seamless が書き出した DB を、もう一度取り込むときの読み方。
// 補助の関数と、書き出しが決まって使う書き方を、元の T-SQL の書き方へ戻す。形が少しでも違えば、ふつうの式として読む。
internal sealed partial class MySqlReader{
    // 名前を大文字にそろえた、補助の関数の頭。
    private const string support="SEAMLESS__";
    // 絵文字などを2文字と数える LIKE。取り込んだ列の照合順序は、どれも1文字と数える。
    private static string? Halves(string collation)=>collation switch{"utf8mb4_0900_as_ci"=>"Latin1_General_100_CI_AS","utf8mb4_0900_bin"=>binary,_=>null};
    // 引数が1つの、中身も同じ補助の関数。違えば、普通の関数として読んで断る。
    private bool IsSupport(MySqlExpression expression,string name)=>expression is MySqlCall{Arguments.Length:1} call&&call.Name==support+name&&context.Support(name.ToLowerInvariant());
    private MySqlValue Support(MySqlCall call){
        var name=call.Name[support.Length..].ToLowerInvariant();
        if(call.Schema is not null&&!call.Schema.Equals(context.Database,StringComparison.OrdinalIgnoreCase)){throw Refuse($"別の DB の関数 {call.Schema}.{call.Name} を呼び出します。");}
        // 名前が同じでも、中身が違えば、意味は分からない。
        if(!context.Support(name)){throw Refuse($"補助の関数 {MySqlSupport.Prefix+name} が無いか、中身が Seamless の書いた物と違うため、意味が分かりません。書き出し直した DB から取り込んでください。");}
        var given=call.Arguments;
        if(given.Length!=MySqlSupport.ParameterCount(name)){throw Refuse($"補助の関数 {MySqlSupport.Prefix+name} の、引数の数が違います。");}
        if(name=="decimal_38_6"&&this.Average(given[0]) is{} average){return average;}
        if(name.StartsWith("like_",StringComparison.Ordinal)){return this.SupportLike(given[0],given[1],"utf8mb4"+name["like".Length..],IsOne(given[2]),IsOne(given[3]));}
        if(name.StartsWith("decimal_",StringComparison.Ordinal)){
            var digits=name["decimal_".Length..].Split('_').Select(static text=>int.Parse(text,global::System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            // C# の decimal に入る桁まで。入らない値は、エラーになる。
            var (precision,scale)=(Math.Min(28,digits[0]),digits[1]);
            if(scale>precision){throw Refuse("C# の decimal では、全部の桁を持てません。");}
            var shape=new MySqlValue("",MySqlKind.Decimal,"decimal"){Precision=precision,Scale=scale};
            return this.Converted(given[0],shape,"TEXT_TO_DECIMAL");
        }
        if(name.StartsWith("add_",StringComparison.Ordinal)||name.StartsWith("diff_",StringComparison.Ordinal)){
            var unit=name[(name.IndexOf('_',StringComparison.Ordinal)+1)..];
            var moment=AsMoment(this.Translate(given[0]));
            if(name[0]=='a'){
                var amount=this.Number(given[1]);
                if(moment.Kind==MySqlKind.Null||amount.Kind==MySqlKind.Null){return Empty("datetime2(6)",MySqlKind.DateTime,"datetime2") with{Scale=6};}
                return amount.Kind==MySqlKind.Integer?new($"DATEADD({unit},{amount.Sql},{Whole(moment).Sql})",MySqlKind.DateTime,"datetime2"){Scale=6}:throw Refuse("日付に足す数は、整数だけを変換できます。");
            }
            var later=AsMoment(this.Translate(given[1]));
            return moment.Kind==MySqlKind.Null||later.Kind==MySqlKind.Null?Empty("bigint",MySqlKind.Integer,"bigint") with{Precision=19}
                :new($"DATEDIFF_BIG({unit},{moment.Sql},{later.Sql})",MySqlKind.Integer,"bigint"){Precision=19};
        }
        if(name.StartsWith("datetime2_",StringComparison.Ordinal)){return this.Rounded(this.Translate(given[0]),name[^1]-'0');}
        switch(name){
            case "int" when this.Plain(given[0]) is{} plain:return plain;
            case "tinyint":return this.Converted(given[0],Shape(new("tinyint","tinyint unsigned")),"TEXT_TO_BIGINT");
            case "smallint" or "int" or "bigint":return this.Converted(given[0],Shape(new(name,name)),"TEXT_TO_BIGINT");
            case "bit":return this.Number(given[0]) is{OnlyShown:false,Kind:MySqlKind.Integer or MySqlKind.Decimal or MySqlKind.Double or MySqlKind.Null} flag?new($"CAST({flag.Sql} AS bit)",MySqlKind.Integer,"bit"){Precision=1,Unsigned=true}:throw Refuse("この値を bit に変える形は、まだ変換できません。");
            case "real":return this.Number(given[0]) is{OnlyShown:false,IsNumber:true} single?new($"CAST({single.Sql} AS real)",MySqlKind.Double,"real"):throw Refuse("この値を real に変える形は、まだ変換できません。");
            case "money" or "smallmoney":{
                var cash=this.Number(this.IsSupport(given[0],"TEXT_TO_DECIMAL")?((MySqlCall)given[0]).Arguments[0]:given[0]);
                if(cash.OnlyShown){throw Rounded();}
                // 範囲は decimal より狭い。
                return new($"CAST(CAST({cash.Sql} AS {name}) AS decimal({(name=="money"?"19":"10")},4))",MySqlKind.Decimal,"decimal"){Precision=name=="money"?19:10,Scale=4};
            }
            case "double_to_bigint":return new($"CAST({Double(this.Number(given[0])).Sql} AS bigint)",MySqlKind.Integer,"bigint"){Precision=19};
            case "text_to_bigint":return this.AsText(this.Translate(given[0])) is{Kind:MySqlKind.Text} text?new($"CAST({text.Sql} AS bigint)",MySqlKind.Integer,"bigint"){Precision=19}:Empty("bigint",MySqlKind.Integer,"bigint") with{Precision=19};
            case "quotient" or "remainder":return this.Exact(name=="quotient"?"/":"%",this.Number(given[0]),this.Number(given[1]));
            case "quotient_double":return new($"({Double(this.Number(given[0])).Sql}/{Double(this.Number(given[1])).Sql})",MySqlKind.Double,"float");
            case "round_double":return new($"ROUND({Double(this.Number(given[0])).Sql},{this.Number(given[1]).Sql}{(IsOne(given[2])?",1":"")})",MySqlKind.Double,"float");
            case "datetime":return AsMoment(this.Translate(given[0])) is{Kind:not MySqlKind.Null} exact?new($"CAST(CAST({exact.Sql} AS datetime) AS datetime2(3))",MySqlKind.DateTime,"datetime2"){Scale=3}:Empty("datetime2(3)",MySqlKind.DateTime,"datetime2") with{Scale=3};
            case "fit":{
                var size=this.Number(given[1]).Sql;
                var number=this.Number(given[0] is MySqlCast{Type:{Name:"char",Length:null}} shown?shown.Operand:given[0]);
                if(number.Kind!=MySqlKind.Integer&&number.Kind!=MySqlKind.Decimal||number.Loose||number.OnlyShown){throw Refuse("数を文字に直すこの形は、まだ変換できません。");}
                // 整数を varchar に直すときだけ、入らない数は * になる。
                var narrow=given[2] is MySqlLiteral{Kind:MySqlLiteralKind.Text};
                return new($"CAST({(narrow?$"CAST({number.Sql} AS varchar({size}))":number.Sql)} AS nvarchar({size}))",MySqlKind.Text,"nvarchar"){Length=int.Parse(size,global::System.Globalization.CultureInfo.InvariantCulture),Collation=connectionCollation,Weakness=4};
            }
        }
        var words=this.AsText(this.Translate(given[0]));
        if(words.Kind==MySqlKind.Null){words=Empty("nvarchar(1)",MySqlKind.Text,"nvarchar") with{Length=1,Collation=connectionCollation,Weakness=4};}
        MySqlValue Integral(int index)=>this.Number(given[index]) is{Kind:MySqlKind.Integer} number?number:throw Refuse("文字の位置と長さは、整数だけを変換できます。");
        switch(name){
            // 長さは、入れる先の列が調べる。
            case "utf16_fit":return words;
            case "upper" or "lower":return this.TextOf($"{name.ToUpperInvariant()}({words.Sql})",words.Length,words);
            case "utf16_substring":return this.TextOf($"SUBSTRING({words.Sql},{Integral(1).Sql},{Integral(2).Sql})",Shorter(Integral(2)),words);
            case "utf16_right":return this.TextOf($"RIGHT({words.Sql},{Integral(1).Sql})",Shorter(Integral(1)),words);
            case "windows1252":{
                if(MySqlTypes.Collation(words.Collation??"") is not{} collation||SqlCollation.Get(collation).CodePage==932){throw Refuse("varchar に直す文字の、文字コードが決まりません。");}
                this.Notes["VARCHAR"]="varchar に入らない文字(日本語など)は、元の DB ではエラーになり、取り込んだ後は ? になります。";
                var size=words.Length is <=4000 and >0 and var length?Text(length):"max";
                return words with{Sql=$"CAST(CAST({words.Sql} COLLATE Latin1_General_100_CI_AS AS varchar({size})) AS nvarchar({size}))",Literal=null};
            }
        }
        throw Refuse($"補助の関数 {MySqlSupport.Prefix+name} を使うこの形は、まだ変換できません。");

        int? Shorter(MySqlValue count)=>Count(count) is >0 and var limit?Math.Min(limit,words.Length??limit):words.Length;
        static MySqlValue Empty(string type,MySqlKind kind,string sqlType)=>new($"CAST(NULL AS {type})",kind,sqlType);
        static MySqlValue Whole(MySqlValue moment)=>moment.TypeText=="datetime2(6)"?moment:new($"CAST({moment.Sql} AS datetime2(6))",MySqlKind.DateTime,"datetime2"){Scale=6};
    }
    private static bool IsOne(MySqlExpression expression)=>expression is MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:"1"};
    private MySqlValue Rounded(MySqlValue value,int digits){
        value=AsMoment(value);
        var fails=this.fails;
        this.fails=true;
        try{return value.Kind==MySqlKind.Null?value:value.TypeText==$"datetime2({Text(digits)})"?value:this.Shorter(value,digits);}
        finally{this.fails=fails;}
    }
    /// <summary>範囲を出るとエラーになる、数の型への変換。</summary>
    private MySqlValue Converted(MySqlExpression expression,MySqlValue type,string reading){
        if(this.IsSupport(expression,reading)){
            return this.AsText(this.Translate(((MySqlCall)expression).Arguments[0])) is{Kind:MySqlKind.Text} text?type with{Sql=$"CAST({text.Sql} AS {type.TypeText})"}:type with{Sql=$"CAST(NULL AS {type.TypeText})"};
        }
        var value=this.Number(expression);
        if(value.Kind==MySqlKind.Null){return type with{Sql=$"CAST(NULL AS {type.TypeText})"};}
        if(value.OnlyShown){throw Rounded();}
        if(value.TypeText==type.TypeText&&value.Literal is null){return value with{Shown=null,Loose=false};}
        if(!value.IsNumber||value.Kind==MySqlKind.Double&&type.Kind==MySqlKind.Integer){throw Refuse($"この値を {type.TypeText} に変える形は、まだ変換できません。");}
        // SQL Server は、整数に直すときに切り捨てる。MySQL は丸める。
        return type with{Sql=$"CAST({(type.Kind==MySqlKind.Integer&&value.Scale>0?Round(value,0).Sql:value.Sql)} AS {type.TypeText})"};
    }
    // int どうしの計算。SQL Server の int の計算も、範囲を出るとエラーになる。
    private MySqlValue? Plain(MySqlExpression expression){
        var (operation,first,second)=expression switch{
            MySqlBinary{Operator:"+" or "-" or "*"} binary=>(binary.Operator,binary.Left,binary.Right),
            MySqlCall{Arguments:[var left,var right]} call when call.Name is support+"QUOTIENT" or support+"REMAINDER"&&context.Support(call.Name[support.Length..].ToLowerInvariant())=>(call.Name==support+"QUOTIENT"?"/":"%",left,right),
            _=>("",null,null)
        };
        if(first is null||second is null){return null;}
        var (one,other)=(this.Number(Bare(first)),this.Number(Bare(second)));
        return IsInt(one)&&IsInt(other)&&(one.SqlType=="int"||other.SqlType=="int")?Integer($"({one.Sql}{operation}{other.Sql})"):null;

        static bool IsInt(MySqlValue value)=>value is{Kind:MySqlKind.Integer,SqlType:"int" or "smallint" or "tinyint"};
        // 符号の無い数を、負になりうる計算に使うための CAST。
        static MySqlExpression Bare(MySqlExpression expression)=>expression is MySqlCast{Type:{Name:"bigint",Unsigned:false},Operand:MySqlName name}?name:expression;
    }
    // 0 で割るとエラーになる、整数の割り算と余り。
    private MySqlValue Exact(string operation,MySqlValue left,MySqlValue right){
        if(left.OnlyShown||right.OnlyShown){throw Rounded();}
        if(left.Kind==MySqlKind.Null||right.Kind==MySqlKind.Null){return Null();}
        if(!left.IsExact||!right.IsExact){throw Refuse("文字や日付を、数として計算する形は変換できません。");}
        if(left.SqlType!="decimal"&&right.SqlType!="decimal"){return new($"({Big(left)}{operation}{Big(right)})",MySqlKind.Integer,"bigint"){Precision=19};}
        if(operation=="/"){throw Refuse("大きな数の割り算のこの形は、まだ変換できません。");}
        var scale=Math.Max(left.Scale,right.Scale);
        return new($"({left.Sql}%{right.Sql})",MySqlKind.Decimal,"decimal"){Precision=Math.Min(left.Precision-left.Scale,right.Precision-right.Scale)+scale,Scale=scale};
    }
    /// <summary>
    /// 小数の割り算。書き出しでは「quotient(左*10^m, 右*10^n)*10^-桁」と、決まった桁で切り捨てる形になる。SQL Server の割り算も、途中の桁を切り捨てる。
    /// </summary>
    private MySqlValue? Fraction(MySqlBinary binary){
        if(binary is not{Operator:"*",Left:MySqlCall{Name:support+"QUOTIENT",Arguments:[var first,var second]},Right:MySqlLiteral{Kind:MySqlLiteralKind.Decimal,Text:var unit}}||Digits(unit) is not{} digits||!context.Support("quotient")){return null;}
        var (left,right)=(this.Shifted(first,out var up),this.Shifted(second,out var down));
        if(left is null||right is null||up-down!=digits){return null;}
        if(left.OnlyShown||right.OnlyShown){throw Rounded();}
        if(!left.IsExact||!right.IsExact||left.Scale>up||right.Scale>down){return null;}
        // 行の数は、SQL Server では int。bigint にして割ると、もう一度書き出すときに桁が合わない。
        if(second is MySqlCall{Name:"COUNT"}&&right.Sql.StartsWith("CAST(COUNT(",StringComparison.Ordinal)&&right.Sql.EndsWith(") AS bigint)",StringComparison.Ordinal)){right=right with{Sql=right.Sql["CAST(".Length..^" AS bigint)".Length],SqlType="int",Precision=10};}
        // 書かれた数の桁は、SQL Server では書いた文字の数になる。
        var wide=right.Literal is{Text:var written}?written.Length:right.Precision;
        var scale=Math.Max(6,left.Scale+wide+1);
        var integral=left.Precision-left.Scale+right.Scale;
        if(integral+scale>38){scale=Math.Min(scale,integral<32?38-integral:6);}
        if(scale<digits){throw Refuse("割り算の結果の桁が多すぎて、小数の桁を保てません。");}
        var dividend=left.SqlType=="decimal"?left.Sql:$"CAST({left.Sql} AS decimal({Text(left.Precision)},0))";
        var sql=$"({dividend}/{right.Sql})";
        var precision=Math.Min(38,integral+scale);
        return scale==digits?new(sql,MySqlKind.Decimal,"decimal"){Precision=precision,Scale=scale}
            :new($"CAST(ROUND({sql},{Text(digits)},1) AS decimal({Text(precision-scale+digits)},{Text(digits)}))",MySqlKind.Decimal,"decimal"){Precision=precision-scale+digits,Scale=digits};

        static int? Digits(string text)=>text.StartsWith("0.",StringComparison.Ordinal)&&text.EndsWith('1')&&text.AsSpan(2..^1).IndexOfAnyExcept('0')<0?text.Length-2:null;
    }
    // 10^digits を掛けた値の、掛ける前の値。
    private MySqlValue? Shifted(MySqlExpression expression,out int digits){
        digits=0;
        if(expression is MySqlBinary{Operator:"*",Left:var value,Right:MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:var factor}}&&factor.StartsWith('1')&&factor.AsSpan(1).IndexOfAnyExcept('0')<0&&factor.Length>1){
            digits=factor.Length-1;
            return this.Number(value);
        }
        return this.Number(expression);
    }
    // 平均。合計と行の数を求めて割る形になっている。
    private MySqlValue? Average(MySqlExpression expression){
        if(expression is not MySqlBinary{Operator:"*",Left:MySqlCall{Name:support+"QUOTIENT",Arguments:[MySqlBinary{Operator:"*",Left:MySqlCall{Arguments:[MySqlCall{Name:"SUM"} sum]} total},MySqlCall{Name:"COUNT"} count]}}
            ||sum.Distinct!=count.Distinct||!total.Name.StartsWith(support,StringComparison.Ordinal)||!total.Name.StartsWith(support+"DECIMAL_38_",StringComparison.Ordinal)
            ||!context.Support("quotient")||!context.Support(total.Name[support.Length..].ToLowerInvariant())){return null;}
        var scope=this.scope??throw Refuse("ここでは集計を使えません。");
        scope.Aggregated=true;
        scope.Aggregates++;
        MySqlValue value;
        try{
            value=this.Number(sum.Arguments[0]);
            if(this.Number(count.Arguments[0]).Sql!=value.Sql){return null;}
        }finally{scope.Aggregates--;}
        if(value is not{Kind:MySqlKind.Decimal,Scale:<=6,OnlyShown:false,Shown:null}||total.Name!=support+"DECIMAL_38_"+Text(value.Scale)){return null;}
        return new($"AVG({(sum.Distinct?"DISTINCT ":"")}{value.Sql})",MySqlKind.Decimal,"decimal"){Precision=28,Scale=6};
    }

    // ---- LIKE ----
    /// <summary>付く文字のある値だけを補助の関数で比べる形。どちらも同じ LIKE の2つの書き方なので、1つに戻す。</summary>
    private MySqlValue? Divided(MySqlCase choice){
        if(choice is not{Input:null,Branches:[(MySqlCall{Name:"REGEXP_LIKE",Arguments:[var text,MySqlLiteral{Text:MySqlSupport.Joining},MySqlLiteral{Text:"c"}]},MySqlCall{Arguments:[var value,MySqlLiteral pattern,_,_]} helper)],Else:MySqlLike{Not:false,Escape:MySqlLiteral{Text:"|"}} native}
            ||!helper.Name.StartsWith(support+"LIKE_",StringComparison.Ordinal)){return null;}
        var other=native.Operand is MySqlCollate{Operand:var inner}?inner:native.Operand;
        if(this.IsSupport(other,"UTF16_UNITS")){other=((MySqlCall)other).Arguments[0];}
        return native.Pattern is MySqlLiteral{Text:var same}&&same==pattern.Text&&this.Translate(text).Sql==this.Translate(value).Sql&&this.Translate(other).Sql==this.Translate(value).Sql?this.Translate(helper):null;
    }
    /// <summary>絵文字などを2文字に分けてから比べる LIKE。</summary>
    private MySqlValue? Split(MySqlLike like){
        if(like is not{Escape:MySqlLiteral{Text:"|"},Operand:MySqlCollate{Operand:MySqlCall{Name:support+"UTF16_UNITS",Arguments:[var text]},Collation:var collation}}||!context.Support("utf16_units")){return null;}
        var pattern=this.IsSupport(like.Pattern,"UTF16_UNITS")?((MySqlCall)like.Pattern).Arguments[0]:like.Pattern;
        if(pattern is not MySqlLiteral{Kind:MySqlLiteralKind.Text,Text:var written}||written.Contains('[',StringComparison.Ordinal)){return null;}
        var result=this.SupportLike(text,pattern,collation,halves:true,splits:false);
        return like.Not?Negated(result):result;
    }
    private MySqlValue SupportLike(MySqlExpression text,MySqlExpression pattern,string collation,bool halves,bool splits){
        var value=this.AsText(this.Translate(text));
        var name=halves?Halves(collation)??throw Refuse($"照合順序 {collation} で、絵文字などを2文字と数える LIKE は変換できません。"):Known(collation);
        var splitting=SqlCollation.Get(name).SplitsLastCharacter;
        string sql;
        if(pattern is MySqlLiteral{Kind:MySqlLiteralKind.Text,Text:var written}){
            // splits が1なのは、元の LIKE に ESCAPE が無いとき。| は、書き出しのときに2つにしてある。
            if(splits&&(!splitting||written.Replace("||","",StringComparison.Ordinal).Contains('|',StringComparison.Ordinal))){throw Refuse("LIKE のこの形は、まだ変換できません。");}
            sql=splits?Literal(written.Replace("||","|",StringComparison.Ordinal)):Literal(written)+(splitting||written.Contains('|',StringComparison.Ordinal)?" ESCAPE N'|'":"");
        }else{
            // 決まった文字でない型は、| を2つにしただけの物なので、元に戻す。
            if(pattern is not MySqlCall{Name:"REPLACE",Arguments:[var inner,MySqlLiteral{Text:"|"},MySqlLiteral{Text:"||"}]}){throw Refuse("LIKE のこの形は、まだ変換できません。");}
            if(splits!=splitting){name=!splits&&halves&&collation=="utf8mb4_0900_as_ci"?"Latin1_General_CI_AS":throw Refuse("LIKE のこの形は、まだ変換できません。");}
            sql=this.AsText(this.Translate(inner)).Sql;
        }
        return value.Kind==MySqlKind.Null?Truth("1=NULL"):Truth($"{(value.Label==name?value.Sql:value.Sql+" COLLATE "+name)} LIKE {sql}");
    }

    // 再帰の WITH の、長さの決まっていない文字の列。型を決めるためだけに、longtext を返す関数と並べてある。
    private MySqlValue? Fixed(MySqlCall call)=>call is{Name:"IF",Arguments:[MySqlLiteral{Kind:MySqlLiteralKind.True},var text,MySqlCall{Name:"JSON_UNQUOTE",Arguments:[MySqlCall{Name:"JSON_ARRAY",Arguments:[]}]}]}?this.Translate(text):null;

    // ---- UTF-16 のバイト列 ----
    // 文字の符号の順に比べるときと、文字の数を UTF-16 で数えるときは、UTF-16 に直した形で書いてある。
    private MySqlValue? Utf16(MySqlExpression expression){
        switch(expression){
            case MySqlCast{Type:{Name:"char",CharacterSet:"binary",Length:null} or{Name:"binary",Length:null},Operand:MySqlCall{Name:"CONVERT_USING",Unit:"utf16",Arguments:[var text]}}:
                return this.AsText(this.Translate(text)) is{Kind:MySqlKind.Text} words?Collated(words with{Collation="utf8mb4_0900_bin",Weakness=0},"Ordinal"):null;
            case MySqlCall{Name:"CONVERT_USING",Unit:"utf8mb4",Arguments:[MySqlCall{Name:"CONVERT_USING",Unit:"utf16",Arguments:[MySqlCall{Name:"MIN" or "MAX",Arguments:[MySqlCast{Type.CharacterSet:"binary"} bytes]} extreme]}]}:
                return this.Utf16(bytes) is null?null:this.Translate(extreme) with{Collation="utf8mb4_0900_ai_ci",Weakness=2};
            case MySqlCall{Name:"LENGTH",Arguments:[MySqlCall{Name:"CONVERT_USING",Unit:"utf16",Arguments:[var text]}]}:
                return this.AsText(this.Translate(text)) is{Kind:MySqlKind.Text} counted?new($"CAST(DATALENGTH({counted.Sql}) AS bigint)",MySqlKind.Integer,"bigint"){Precision=19}:null;
        }
        return null;
    }
}
