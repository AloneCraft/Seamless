namespace Seamless.Database.MySql;

internal sealed partial class MySqlReader{
    private static MySqlValue Null()=>new("NULL",MySqlKind.Null,"");
    private static MySqlValue Integer(string sql,bool unsigned=false)=>new(sql,MySqlKind.Integer,"int"){Precision=10,Unsigned=unsigned};

    // ---- 型を変える ----
    private MySqlValue Cast(MySqlValue value,MySqlDeclaredType type){
        value=AsNumber(value);
        if(value.Kind==MySqlKind.Null){return value;}
        if(value.Kind==MySqlKind.Text&&value.Literal is{} literal){
            // 書かれた文字が、はっきり1通りに読めるときだけ、数や日付にする。
            if(type.Name is "bigint" or "decimal" or "double" or "float"&&PlainNumbers().IsMatch(literal.Text)){value=this.Expression(MySqlSyntax.Expression(literal.Text,default));}
            else if(type.Name=="date"&&Temporal(literal.Text,MySqlKind.Date) is{} date){return date;}
            else if(type.Name is "date" or "datetime"&&Temporal(literal.Text,MySqlKind.DateTime) is{} moment){value=moment;}
        }
        switch(type.Name){
            case "bigint" when value.Kind==MySqlKind.Integer:
                if(type.Unsigned&&!value.Unsigned&&value.Literal is null){throw Refuse("負かもしれない数の CAST(… AS UNSIGNED) は、大きな数に変わるため、変換できません。");}
                return value.SqlType=="decimal"&&!type.Unsigned?throw Refuse("符号の無い64ビットの数の CAST(… AS SIGNED) は、負の数に変わることがあるため、変換できません。"):AsDigits(value) with{Unsigned=type.Unsigned};
            case "bigint" when value.Kind==MySqlKind.Decimal&&!type.Unsigned:
                if(value.OnlyShown){throw Rounded();}
                return value.Precision-value.Scale>18?throw Refuse("CAST(… AS SIGNED) は、範囲の外の数を黙って変えるため、桁の多い小数を変換できません。")
                    :new($"CAST({Round(value,0).Sql} AS bigint)",MySqlKind.Integer,"bigint"){Precision=19};
            case "decimal" when value.IsExact:{
                var (precision,scale)=((int)(type.Length??10),type.Scale??0);
                // 桁を広げるだけなら、値は変わらない。
                if(precision>28&&value.Kind==MySqlKind.Decimal&&value.Scale==scale&&!value.OnlyShown&&value.Precision<=28&&value.Precision<=precision){return value with{Shown=null,Loose=false};}
                if(precision>28){throw Refuse("C# の decimal では、全部の桁を持てません。");}
                if(value.OnlyShown&&scale>value.Scale-1){throw Rounded();}
                var result=Fixed(value,precision,scale);
                if(value.Precision-value.Scale<=precision-scale-(scale<value.Scale?1:0)){return result;}
                // MySQL は、入らない数を、黙って一番大きいか小さい数にする。
                var limit=new string('9',precision-scale)+(scale==0?"":"."+new string('9',scale));
                if(limit.StartsWith('.')){limit="0"+limit;}
                var rounded=value.Scale>scale?Round(value,scale).Sql:value.Sql;
                return result with{Sql=$"CASE WHEN {rounded}>{limit} THEN {limit} WHEN {rounded}<-{limit} THEN -{limit} ELSE {result.Sql} END"};
            }
            case "double" when value.IsNumber:
                return value.OnlyShown?throw Rounded():Double(value);
            case "char" when type.CharacterSet is null or "utf8mb4":{
                value=this.AsText(value);
                if(value.Weakness==5){value=value with{Weakness=4};}
                return type.Length is{} length?this.Left(value,Integer(length.ToString(global::System.Globalization.CultureInfo.InvariantCulture)) with{Literal=new(MySqlLiteralKind.Integer,"")}):value;
            }
            case "date" when value.Kind is MySqlKind.Date or MySqlKind.DateTime:
                return value.Kind==MySqlKind.Date?value:new("CAST("+value.Sql+" AS date)",MySqlKind.Date,"date");
            case "datetime" when value.Kind is MySqlKind.Date or MySqlKind.DateTime:{
                var digits=(int)(type.Length??0);
                return value.Kind==MySqlKind.DateTime&&value.Scale==digits?value:this.Shorter(value,digits);
            }
        }
        throw Refuse($"この値を {type.Name} に変える決まりが、SQL Server と違います。");
    }
    /// <summary>日時の、秒より下の桁を変える。9999年の終わりを超える丸めは、元の DB では NULL か、エラーになる。</summary>
    private MySqlValue Shorter(MySqlValue value,int digits){
        var sql=$"CAST({value.Sql} AS datetime2({Text(digits)}))";
        if(value.Kind==MySqlKind.DateTime&&value.Scale>digits){
            var last=$"CAST('9999-12-31T23:59:59.{new string('9',digits)}5' AS datetime2({Text(digits+1)}))";
            sql=$"CASE WHEN {value.Sql}>={last} THEN {(this.fails?$"DATEADD(day,1,{value.Sql})":"NULL")} ELSE {sql} END";
        }
        return new(sql,MySqlKind.DateTime,"datetime2"){Scale=digits};
    }
    // 0 から遠い方へ丸める。桁が1つ増えても入るように、先に広げる。
    private static MySqlValue Round(MySqlValue value,int digits,bool truncates=false){
        if(digits>=value.Scale){return value;}
        var precision=Math.Min(38,value.Precision+1);
        var kept=Math.Max(0,digits);
        return Fixed(value with{Sql=$"ROUND(CAST({value.Sql} AS decimal({Text(precision)},{Text(value.Scale)})),{Text(digits)}{(truncates?",1":"")})"},Math.Max(1,precision-value.Scale+kept),kept);
    }

    // ---- 日付 ----
    private static MySqlValue AsMoment(MySqlValue value)=>value.Kind switch{
        MySqlKind.Date or MySqlKind.DateTime or MySqlKind.Null=>value,
        MySqlKind.Text when value.Literal is{} literal&&(Temporal(literal.Text,MySqlKind.Date)??Temporal(literal.Text,MySqlKind.DateTime)) is{} moment=>moment,
        MySqlKind.Timestamp=>throw Refuse("timestamp の値は、接続の時間帯で年月日や時刻が変わるため、計算できません。"),
        _=>throw Refuse("日付でない値を、日付として使う形は変換できません。")
    };
    private MySqlValue Move(MySqlDateMove move){
        var value=AsMoment(this.Translate(move.Operand));
        var amount=this.Number(move.Amount);
        if(value.Kind==MySqlKind.Null||amount.Kind==MySqlKind.Null){return Null();}
        if(amount.Kind==MySqlKind.Text&&amount.Literal is{} written&&PlainNumbers().IsMatch(written.Text)){amount=this.Expression(MySqlSyntax.Expression(written.Text,default));}
        if(amount.Kind!=MySqlKind.Integer){throw Refuse("日付に足す数は、整数だけを変換できます。");}
        if(move.Subtract){amount=Negative(amount);}
        var (unit,times)=move.Unit switch{"WEEK"=>("day",7),"QUARTER"=>("month",3),"YEAR_MONTH" or "MICROSECOND"=>throw Refuse($"日付の単位 {move.Unit} の計算は、まだ変換できません。"),var name=>(name.ToLowerInvariant(),1)};
        if(times>1){amount=amount with{Sql=$"({Big(amount)}*{Text(times)})"};}
        // 日付に時刻を足すと、日時になる。
        if(value.Kind==MySqlKind.Date&&unit is "hour" or "minute" or "second"){value=new($"CAST({value.Sql} AS datetime2(0))",MySqlKind.DateTime,"datetime2");}
        var moved=$"DATEADD({unit},{amount.Sql},{value.Sql})";
        if(this.fails){return value with{Sql=moved,Literal=null};}
        // 9999年を超えると、MySQL は NULL を返す。SQL Server はエラーになる。
        var last=value.Kind==MySqlKind.Date?"CAST('9999-12-31' AS date)":"CAST('9999-12-31T23:59:59' AS datetime2(0))";
        return value with{Sql=$"CASE WHEN {amount.Sql}<=DATEDIFF_BIG({unit},{value.Sql},{last}) THEN {moved} END",Literal=null};
    }
    private static string Part(string unit,MySqlValue value)=>$"DATEPART({unit},{value.Sql})";
    private MySqlValue DatePart(string unit,MySqlValue value){
        if(value.Kind==MySqlKind.Null){return value;}
        if(value.Kind==MySqlKind.Time&&unit is "HOUR" or "MINUTE" or "SECOND"){return Integer(Part(unit.ToLowerInvariant(),value));}
        value=AsMoment(value);
        if(unit is "HOUR" or "MINUTE" or "SECOND"&&value.Kind==MySqlKind.Date){return Integer("0*"+Part("day",value));}
        return unit switch{
            "YEAR"=>Integer(Part("year",value),unsigned:true),
            "QUARTER" or "MONTH" or "DAY" or "HOUR" or "MINUTE" or "SECOND" or "DAYOFYEAR"=>Integer(Part(unit.ToLowerInvariant(),value)),
            "YEAR_MONTH"=>Integer($"({Part("year",value)}*100+{Part("month",value)})"),
            // 0001年1月1日は月曜日。
            "WEEKDAY"=>Integer($"(DATEDIFF(day,'0001-01-01',{value.Sql})%7)"),
            "DAYOFWEEK"=>Integer($"((DATEDIFF(day,'0001-01-01',{value.Sql})+1)%7+1)"),
            _=>throw Refuse($"日付の単位 {unit} は、数え方が違うため、変換できません。")
        };
    }
    // 満ちた単位の数。0 の方向へ切り捨てる。
    private MySqlValue Elapsed(string unit,MySqlValue first,MySqlValue second){
        (first,second)=(AsMoment(first),AsMoment(second));
        if(first.Kind==MySqlKind.Null||second.Kind==MySqlKind.Null){return Null();}
        if(first.Scale!=0||second.Scale!=0){throw Refuse("秒の小数のある日時の TIMESTAMPDIFF は、まだ変換できません。");}
        var seconds=$"DATEDIFF_BIG(second,{first.Sql},{second.Sql})";
        var both=first.Kind==MySqlKind.Date&&second.Kind==MySqlKind.Date;
        switch(unit){
            case "SECOND":return Big(seconds);
            case "MINUTE":return Big($"({seconds}/60)");
            case "HOUR":return Big($"({seconds}/3600)");
            case "DAY" or "WEEK":return Big(both?$"(CAST(DATEDIFF(day,{first.Sql},{second.Sql}) AS bigint)/{(unit=="DAY"?"1":"7")})":$"({seconds}/{(unit=="DAY"?"86400":"604800")})");
        }
        // 月の数。日と時刻が届いていなければ、1つ少ない。
        var (from,to)=(Within(first),Within(second));
        var months=$"(DATEDIFF(month,{first.Sql},{second.Sql})-CASE WHEN {first.Sql}<={second.Sql} AND {to}<{from} THEN 1 WHEN {first.Sql}>{second.Sql} AND {to}>{from} THEN -1 ELSE 0 END)";
        return Big(unit switch{"MONTH"=>months,"QUARTER"=>$"({months}/3)","YEAR"=>$"({months}/12)",_=>throw Refuse($"TIMESTAMPDIFF の単位 {unit} は、まだ変換できません。")});

        static MySqlValue Big(string sql)=>new("CAST("+sql+" AS bigint)",MySqlKind.Integer,"bigint"){Precision=19};
        string Within(MySqlValue value)=>both?Part("day",value):$"({Part("day",value)}*86400+{(value.Kind==MySqlKind.Date?"0":$"{Part("hour",value)}*3600+{Part("minute",value)}*60+{Part("second",value)}")})";
    }
    private MySqlValue Format(MySqlValue value,MySqlValue format){
        value=AsMoment(value);
        if(format.Literal is not{Kind:MySqlLiteralKind.Text} literal){throw Refuse("DATE_FORMAT の書式は、決まった文字だけを変換できます。");}
        if(value.Kind==MySqlKind.Null){return value;}
        var parts=new List<string>();
        var text=new global::System.Text.StringBuilder();
        var length=0;
        void Add(string unit,int digits,bool pads=true){
            Flush();
            var number=value.Kind==MySqlKind.Date&&unit is "hour" or "minute" or "second"?$"0*{Part("day",value)}":Part(unit,value);
            parts.Add(pads?$"RIGHT(N'000'+CAST({number} AS nvarchar(4)),{Text(digits)})":$"CAST({number} AS nvarchar(4))");
            length+=digits;
        }
        void Flush(){
            if(text.Length==0){return;}
            parts.Add(Literal(text.ToString()));
            length+=text.Length;
            text.Clear();
        }
        var pattern=literal.Text.Replace("%T","%H:%i:%s",StringComparison.Ordinal);
        for(var index=0;index<pattern.Length;index++){
            if(pattern[index]!='%'||index+1==pattern.Length){
                text.Append(pattern[index]);
                continue;
            }
            switch(pattern[++index]){
                case 'Y':Add("year",4);break;
                case 'y':Add("year",2);break;
                case 'm':Add("month",2);break;
                case 'c':Add("month",2,false);break;
                case 'd':Add("day",2);break;
                case 'e':Add("day",2,false);break;
                case 'H':Add("hour",2);break;
                case 'k':Add("hour",2,false);break;
                case 'i':Add("minute",2);break;
                case 's' or 'S':Add("second",2);break;
                case 'j':Add("dayofyear",3);break;
                case '%':text.Append('%');break;
                default:throw Refuse($"DATE_FORMAT の %{pattern[index]} は、変換できません。");
            }
        }
        // 書式が文字だけでも、日付が NULL なら NULL になる。
        Flush();
        if(parts.Count==0){return new("CASE WHEN "+value.Sql+" IS NOT NULL THEN N'' END",MySqlKind.Text,"nvarchar"){Length=1,Collation=connectionCollation,Weakness=4};}
        var sql=string.Join("+",parts);
        return new(literal.Text.Contains('%')?"("+sql+")":$"CASE WHEN {value.Sql} IS NOT NULL THEN {sql} END",MySqlKind.Text,"nvarchar"){Length=length,Collation=connectionCollation,Weakness=4};
    }

    // ---- 文字 ----
    // 長さを決めずにつなぐ。4000 文字を超えても切れない。
    private MySqlValue Join(MySqlValue[] values){
        values=[..values.Select(this.AsText)];
        if(values.Any(static value=>value.Kind==MySqlKind.Null)){return Null();}
        var length=values.Any(static value=>value.Length is null)?null:values.Sum(static value=>value.Length);
        if(length>4000){length=null;}
        var first=length is null&&values.All(static value=>value.Length is not null)?"CAST("+values[0].Sql+" AS nvarchar(max))":values[0].Sql;
        return values.Length==1?values[0] with{Literal=null}:this.TextOf("("+string.Join("+",values.Skip(1).Select(static value=>value.Sql).Prepend(first))+")",length,values);
    }
    private static int? Count(MySqlValue value)=>value.Literal is{Kind:MySqlLiteralKind.Integer}&&int.TryParse(value.Sql,out var count)?count:null;
    private static string Positive(MySqlValue value)=>Count(value) is not null?value.Sql:$"CASE WHEN {value.Sql}<0 THEN 0 ELSE {value.Sql} END";
    private MySqlValue Left(MySqlValue text,MySqlValue count){
        this.NoteWide(text);
        return this.TextOf($"LEFT({text.Sql},{Positive(count)})",Count(count) is >0 and var length?Math.Min(length,text.Length??length):text.Length,text);
    }
    private static MySqlValue Characters(MySqlValue text)=>new($"(DATALENGTH({text.Sql})/2)",MySqlKind.Integer,"bigint"){Precision=19};
    private MySqlValue Pad(MySqlValue text,MySqlValue count,MySqlValue pad,bool left){
        if(Count(count) is not(>0 and <=4000 and var length)||pad.Literal is not{Text:{Length:1} mark}){throw Refuse("LPAD と RPAD は、長さと埋める1文字が決まっているときだけ変換できます。");}
        this.NoteWide(text);
        var fill=$"REPLICATE({Literal(mark)},{Text(length)}-DATALENGTH({text.Sql})/2)";
        return this.TextOf($"CASE WHEN DATALENGTH({text.Sql})/2>={Text(length)} THEN LEFT({text.Sql},{Text(length)}) ELSE {(left?fill+"+"+text.Sql:text.Sql+"+"+fill)} END",length,text,pad);
    }
    private MySqlValue Substring(MySqlValue text,MySqlValue start,MySqlValue? count){
        this.NoteWide(text);
        var size=count is null?"DATALENGTH("+text.Sql+")/2":Positive(count);
        var length=count is not null&&Count(count) is >0 and var limit?Math.Min(limit,text.Length??limit):text.Length;
        if(Count(start) is{} known){return this.TextOf(known==0?$"LEFT({text.Sql},0)":$"SUBSTRING({text.Sql},{Text(known)},{size})",length,text);}
        // 負の位置は後ろから数える。後ろから数えて始めより前なら、空になる。
        var place=$"CASE WHEN {start.Sql}>0 THEN {start.Sql} WHEN {start.Sql}<0 AND {start.Sql}>=-(DATALENGTH({text.Sql})/2) THEN DATALENGTH({text.Sql})/2+{start.Sql}+1 WHEN {start.Sql} IS NOT NULL THEN DATALENGTH({text.Sql})/2+1 END";
        return this.TextOf($"SUBSTRING({text.Sql},{place},{size})",length,text);
    }

    // ---- 関数 ----
    private MySqlValue Call(MySqlCall call){
        if(call.Name.StartsWith(support,StringComparison.Ordinal)){return this.Support(call);}
        if(call.Schema is not null||context.Routine(call.Name) is not null){return this.Routine(call);}
        if(call.Name is "COUNT" or "SUM" or "AVG" or "MIN" or "MAX"){return this.Aggregate(call);}
        // まとめた行のどれか1つの値。取り込んだ後は、一番小さい値にする。
        if(call.Name=="ANY_VALUE"&&this.scope?.Keys is not null&&call.Arguments.Length==1){return this.Aggregate(call with{Name="MIN"});}
        if(call.Distinct){throw Refuse($"{call.Name} の DISTINCT は変換できません。");}
        var values=call.Arguments.Select(this.Translate).ToArray();
        MySqlValue Value(int index)=>AsNumber(values[index]);
        MySqlValue Words(int index)=>this.AsText(values[index]);
        bool Has(int count)=>values.Length==count?true:throw Refuse($"関数 {call.Name} の引数の数が違います。");
        // 引数のどれかが NULL なら NULL になる関数。
        MySqlValue Strict(Func<MySqlValue> made)=>values.Any(static value=>value.Kind==MySqlKind.Null)?Null():made();
        switch(call.Name){
            // ---- 選ぶ ----
            case "IF" when Has(3):return this.Choose([AsCondition(values[0]).Sql],[values[1],values[2]]);
            case "IFNULL" when Has(2):return this.Coalesce(values);
            case "COALESCE":return this.Coalesce(values);
            case "NULLIF" when Has(2):{
                var first=Value(0);
                if(first.Kind==MySqlKind.Null||Value(1).Kind==MySqlKind.Null){return first;}
                return first with{Sql=$"CASE WHEN {this.Compare("=",first,Value(1)).Sql} THEN NULL ELSE {first.Sql} END",Literal=null};
            }
            case "ISNULL" when Has(1):return Truth("("+Value(0).Sql+") IS NULL",true);
            case "GREATEST" or "LEAST" when values.Length>1:return Strict(()=>{
                var best=Value(0);
                for(var index=1;index<values.Length;index++){
                    var pair=this.Comparable(best,Value(index));
                    if(pair.Left.Kind==MySqlKind.Text){throw Refuse($"文字の {call.Name} は、同じと見なす文字のどちらを返すかが決まりません。");}
                    var shape=this.Unified([pair.Left,pair.Right],out var same);
                    best=shape with{Sql=$"CASE WHEN {same[0].Sql} IS NULL OR {same[1].Sql} IS NULL THEN NULL WHEN {same[0].Sql}{(call.Name=="GREATEST"?">=":"<=")}{same[1].Sql} THEN {same[0].Sql} ELSE {same[1].Sql} END"};
                }
                return best;
            });
            // ---- 数 ----
            case "MOD" when Has(2):return this.Arithmetic("%",Value(0),Value(1));
            case "ABS" when Has(1):return Strict(()=>Numeric(0) is{Kind:MySqlKind.Integer,SqlType:not "decimal"} whole?new($"ABS({Big(whole)})",MySqlKind.Integer,"bigint"){Precision=19}:Used(0) with{Sql=$"ABS({Value(0).Sql})",Literal=null});
            case "SIGN" when Has(1):return Strict(()=>Integer($"CAST(SIGN({Double(Used(0)).Sql}) AS int)"));
            case "CEIL" or "CEILING" or "FLOOR" when Has(1):return Strict(()=>{
                var number=Used(0);
                var name=call.Name=="FLOOR"?"FLOOR":"CEILING";
                return number.Kind==MySqlKind.Integer?AsDigits(number):number.Kind==MySqlKind.Double?number with{Sql=$"{name}({Double(number).Sql})",SqlType="float",Literal=null}
                    :number.Precision-number.Scale<18?new($"CAST({name}({number.Sql}) AS bigint)",MySqlKind.Integer,"bigint"){Precision=19}
                    :Fixed(number with{Sql=$"{name}({number.Sql})"},Math.Min(38,number.Precision-number.Scale+1),0) with{Kind=MySqlKind.Integer};
            });
            case "ROUND" or "TRUNCATE" when values.Length<=2:return Strict(()=>{
                var number=Numeric(0);
                var digits=values.Length==1?0:values[1].Sql is ['(','-',..,')'] negative&&int.TryParse(negative[1..^1],out var below)?below:Count(values[1])??throw Refuse($"{call.Name} の桁は、決まった数だけを変換できます。");
                if(number.Kind==MySqlKind.Double){throw Refuse($"浮動小数の {call.Name} は、ちょうど半分の値の丸め方が違います。");}
                if(number.OnlyShown&&digits>number.Scale-1){throw Rounded();}
                if(number.Kind==MySqlKind.Integer&&digits>=0){return AsDigits(number);}
                var rounded=Round(number.SqlType=="decimal"?number:number with{Sql=$"CAST({number.Sql} AS decimal({Text(number.Precision)},0))",SqlType="decimal"},digits,call.Name=="TRUNCATE");
                // 丸める桁の方が多ければ、桁は元のまま。割り算は、結果に出す桁までになる。
                return number.Shown is{} shown&&digits>=shown?rounded with{Shown=shown}:number.Kind==MySqlKind.Integer?new($"CAST({rounded.Sql} AS bigint)",MySqlKind.Integer,"bigint"){Precision=19}:rounded;
            });
            case "POW" or "POWER" when Has(2):return Strict(()=>Real($"POWER({Double(Used(0)).Sql},{Double(Used(1)).Sql})"));
            case "EXP" when Has(1):return Strict(()=>Real($"EXP({Double(Used(0)).Sql})"));
            case "SQRT" when Has(1):return Strict(()=>Limited("SQRT",Double(Used(0)),"<0"));
            case "LN" or "LOG" or "LOG10" when Has(1):return Strict(()=>Limited(call.Name=="LOG10"?"LOG10":"LOG",Double(Used(0)),"<=0"));
            case "PI" when Has(0):return Real("PI()");
            // ---- 文字 ----
            case "CONCAT" when values.Length>0:return this.Join(values);
            case "CONCAT_WS" when values.Length>1:{
                if(values[0].Literal is null){throw Refuse("CONCAT_WS の区切りは、決まった文字だけを変換できます。");}
                MySqlValue[] texts=[..Enumerable.Range(0,values.Length).Select(Words).Where(static value=>value.Kind!=MySqlKind.Null)];
                if(texts.Length<3){return texts.Length==1?texts[0] with{Sql="N''",Length=1,Literal=null}:this.Coalesce([texts[1],new("N''",MySqlKind.Text,"nvarchar"){Length=1,Collation=connectionCollation,Weakness=4}]);}
                var length=texts.Any(static value=>value.Length is null)?null:texts.Sum(static value=>value.Length)+values.Length*texts[0].Length;
                if(length is null or >4000){(length,texts[1])=(null,texts[1] with{Sql="CAST("+texts[1].Sql+" AS nvarchar(max))"});}
                return this.TextOf("CONCAT_WS("+string.Join(",",texts.Select(static text=>text.Sql))+")",length,texts);
            }
            case "UPPER" or "UCASE" or "LOWER" or "LCASE" when Has(1):return Strict(()=>{
                var text=Words(0);
                if(text.Collation?.Contains("_0900_",StringComparison.Ordinal)!=true){throw Refuse($"照合順序 {text.Collation} の大文字と小文字の直し方が、C# と違います。");}
                return this.TextOf($"{(call.Name is "UPPER" or "UCASE"?"UPPER":"LOWER")}({text.Sql})",text.Length,text);
            });
            case "TRIM" or "LTRIM" or "RTRIM" when Has(1):return Strict(()=>this.TextOf(call.Name=="TRIM"?$"LTRIM(RTRIM({Words(0).Sql}))":$"{call.Name}({Words(0).Sql})",Words(0).Length,Words(0)));
            case "CHAR_LENGTH" or "CHARACTER_LENGTH" when Has(1):return Strict(()=>{
                this.NoteWide(Words(0));
                return Characters(Words(0));
            });
            case "LENGTH" or "OCTET_LENGTH" or "BIT_LENGTH":throw Refuse($"{call.Name} は、文字コードのバイトの数を返します。文字の数は CHAR_LENGTH で書いてください。");
            case "LEFT" when Has(2):return Strict(()=>this.Left(Words(0),Whole(1)));
            case "RIGHT" when Has(2):return Strict(()=>this.Left(Words(0),Whole(1)) is var left?left with{Sql="RIGHT"+left.Sql[4..]}:left);
            case "SUBSTRING" when values.Length is 2 or 3:return Strict(()=>{
                var start=call.Arguments[1] is MySqlUnary{Operator:"-",Operand:MySqlLiteral{Kind:MySqlLiteralKind.Integer}}?Whole(1) with{Literal=null}:Whole(1);
                return this.Substring(Words(0),start,values.Length==3?Whole(2):null);
            });
            case "REPLACE" when Has(3):return Strict(()=>{
                // MySQL の REPLACE は、照合順序に関わらず、同じ文字だけを置き換える。
                var (text,from,to)=(Words(0),Words(1),Words(2));
                var result=this.TextOf("",from.Literal is not null&&to.Literal is not null&&to.Literal.Text.Length<=from.Literal.Text.Length?text.Length:null,text,from,to);
                return result with{Sql=$"REPLACE({(result.Length is null?$"CAST({text.Sql} AS nvarchar(max))":text.Sql)} COLLATE {binary},{from.Sql},{to.Sql})",Label=binary};
            });
            case "REPEAT" when Has(2):return Strict(()=>this.TextOf($"REPLICATE(CAST({Words(0).Sql} AS nvarchar(max)),{Positive(Whole(1))})",null,Words(0)));
            case "SPACE" when Has(1):return Strict(()=>new($"REPLICATE(CAST(N' ' AS nvarchar(max)),{Positive(Whole(0))})",MySqlKind.Text,"nvarchar"){Collation=connectionCollation,Weakness=4});
            case "LPAD" or "RPAD" when Has(3):return Strict(()=>this.Pad(Words(0),Whole(1),Words(2),call.Name=="LPAD"));
            case "LOCATE" or "INSTR" when Has(2):return Strict(()=>{
                var (part,text)=call.Name=="LOCATE"?(Words(0),Words(1)):(Words(1),Words(0));
                this.NoteWide(text);
                var collation=Known(this.Combined([part,text]).Collation);
                var place=$"CHARINDEX({part.Sql},{(text.Label==collation?text.Sql:text.Sql+" COLLATE "+collation)})";
                // 空の文字は、いつも先頭で見つかる。
                return new($"CAST({(part.Literal is{Text.Length:>0}?place:$"CASE WHEN DATALENGTH({part.Sql})=0 AND {text.Sql} IS NOT NULL THEN 1 ELSE {place} END")} AS bigint)",MySqlKind.Integer,"bigint"){Precision=19};
            });
            case "CONVERT_USING" when call.Unit is "utf8mb4" or "utf8mb3" or "utf8" or "utf16" or "utf32":return Strict(()=>Words(0) with{Collation=call.Unit=="utf8mb4"?"utf8mb4_0900_ai_ci":throw Refuse($"文字コード {call.Unit} への変換は、まだ対応していません。"),Weakness=2});
            // ---- 手続きの直前の文 ----
            case "LAST_INSERT_ID" when Has(0):return this.numbered?new("CAST(SCOPE_IDENTITY() AS bigint)",MySqlKind.Integer,"bigint"){Precision=19,Unsigned=true}
                :throw Refuse("LAST_INSERT_ID() は、同じ手続きが、番号を自動で付けた行を1つ足した後だけ変換できます。ほかでは、接続の前の文の番号になります。");
            case "ROW_COUNT" when Has(0):return this.counted?new("CAST(@@ROWCOUNT AS bigint)",MySqlKind.Integer,"bigint"){Precision=19}
                :throw Refuse("ROW_COUNT() は、INSERT か DELETE の次の文だけで変換できます。UPDATE では、値の変わらない行を数えないため、SQL Server の行の数と違います。");
            // ---- 日付 ----
            case "YEAR" or "MONTH" or "QUARTER" or "HOUR" or "MINUTE" or "SECOND" or "DAYOFYEAR" or "WEEKDAY" or "DAYOFWEEK" when Has(1):return this.DatePart(call.Name,values[0]);
            case "DAY" or "DAYOFMONTH" when Has(1):return this.DatePart("DAY",values[0]);
            case "EXTRACT":return this.DatePart(call.Unit!,values[0]);
            case "DATE" when Has(1):return Strict(()=>this.Cast(AsMoment(values[0]),new("date")));
            case "LAST_DAY" when Has(1):return Strict(()=>new($"EOMONTH({AsMoment(values[0]).Sql})",MySqlKind.Date,"date"));
            case "TO_DAYS" when Has(1):return Strict(()=>Integer($"(DATEDIFF(day,'0001-01-01',{AsMoment(values[0]).Sql})+366)"));
            case "DATEDIFF" when Has(2):return Strict(()=>Integer($"DATEDIFF(day,{AsMoment(values[1]).Sql},{AsMoment(values[0]).Sql})"));
            case "TIMESTAMPDIFF" when Has(2):return this.Elapsed(call.Unit!,values[0],values[1]);
            case "DATE_FORMAT" when Has(2):return this.Format(values[0],values[1]);
            // どちらも、サーバーの時刻。秒の小数は切り捨てる。
            case "NOW" or "CURRENT_TIMESTAMP" or "LOCALTIME" or "LOCALTIMESTAMP" or "SYSDATE" when Has(0):
                return new("DATEADD(second,DATEDIFF(second,'2000-01-01',GETDATE()),CAST('2000-01-01T00:00:00' AS datetime2(0)))",MySqlKind.DateTime,"datetime2");
            case "CURDATE" or "CURRENT_DATE" when Has(0):return new("CAST(GETDATE() AS date)",MySqlKind.Date,"date");
        }
        throw Refuse($"関数 {call.Name} は、対応する物がないか、まだ変換できません。");

        MySqlValue Numeric(int index)=>Value(index) is{IsNumber:true} number?number:throw Refuse("文字や日付を、数として計算する形は変換できません。");
        MySqlValue Used(int index)=>Numeric(index) is{OnlyShown:false} number?number:throw Rounded();
        MySqlValue Whole(int index)=>Value(index) is{Kind:MySqlKind.Integer} number?number:throw Refuse($"関数 {call.Name} の長さと位置は、整数だけを変換できます。");
        static MySqlValue Real(string sql)=>new(sql,MySqlKind.Double,"float");
        // 計算できない値は、MySQL では NULL になる。
        MySqlValue Limited(string name,MySqlValue number,string invalid)=>Real(this.fails?$"{name}({number.Sql})":$"CASE WHEN {number.Sql}{invalid} THEN NULL ELSE {name}({number.Sql}) END");
    }
    private MySqlValue Coalesce(MySqlValue[] values){
        var shape=this.Unified(values,out var converted);
        MySqlValue[] present=[..converted.Where(static value=>value.Kind!=MySqlKind.Null)];
        return present.Length==0?shape:present.Length==1?present[0]:shape with{Sql="COALESCE("+string.Join(",",present.Select(static value=>value.Sql))+")"};
    }
    private MySqlValue Routine(MySqlCall call){
        if(call.Schema is not null&&!call.Schema.Equals(context.Database,StringComparison.OrdinalIgnoreCase)||context.Routine(call.Name) is not{IsFunction:true,Returns:{} returns} routine){throw Refuse($"関数 {call.Schema}{(call.Schema is null?"":".")}{call.Name} が見つかりません。");}
        if(routine.Parameters.Length!=call.Arguments.Length){throw Refuse($"関数 {routine.Name} の引数の数が違います。");}
        if(this.viewing&&routine.Parameters.Any(static parameter=>parameter.Type.Name is "date" or "bit")){throw Refuse($"関数 {routine.Name} に date か bit の引数があります。ビューからの呼び出しは、まだ変換できません。");}
        if(routine.Reads){this.Reads=true;}
        var arguments=call.Arguments.Select((argument,index)=>this.Stored(this.Translate(argument),routine.Parameters[index].Type,strict:true,$"関数 {routine.Name} の引数 {routine.Parameters[index].Name}",out var check)
            is var sql&&!check?sql:throw Refuse($"関数 {routine.Name} の引数 {routine.Parameters[index].Name} へ、長さを超えうる文字を渡しています。"));
        return Shape(returns) with{Sql=$"[dbo].{Quote(routine.Name)}({string.Join(",",arguments)})"};
    }

    // ---- 集計 ----
    /// <param name="over">集計の後ろに書く OVER。まとめる集計なら空。</param>
    private MySqlValue Aggregate(MySqlCall call,string over=""){
        var scope=this.scope??throw Refuse($"ここでは集計の {call.Name} を使えません。");
        if(call.Arguments.Length!=1){throw Refuse($"{call.Name} の引数を2つ以上書く形は変換できません。");}
        var value=over.Length==0?this.Grouped(scope,call.Arguments[0]):this.Number(call.Arguments[0]);
        var distinct=call.Distinct?"DISTINCT ":"";
        // 途中の値を別の表に置くと、結果に出す桁へ丸められる。置くかどうかは、実行の仕方で変わる。
        if(call.Name!="COUNT"&&(value.OnlyShown||value.Shown is not null)||call.Distinct&&value.Shown is not null){throw Rounded();}
        if(call.Name=="COUNT"){
            if(call.Arguments[0] is MySqlLiteral{Kind:not MySqlLiteralKind.Null}){return new($"CAST(COUNT(*){over} AS bigint)",MySqlKind.Integer,"bigint"){Precision=19};}
            if(value.Kind==MySqlKind.Bytes&&call.Distinct){throw Refuse("バイト列の COUNT(DISTINCT …) は、SQL Server では後ろの 0 を区別しないため、変換できません。");}
            return new($"CAST(COUNT({distinct}{Labeled(value).Sql}){over} AS bigint)",MySqlKind.Integer,"bigint"){Precision=19};
        }
        if(call.Name is "MIN" or "MAX"){
            return value.Kind switch{
                MySqlKind.Null=>value,
                MySqlKind.Bytes=>throw Refuse($"バイト列の {call.Name} は、変換できません。"),
                MySqlKind.Integer when value.SqlType=="bit"=>Integer($"{call.Name}(CAST({value.Sql} AS int)){over}") with{IsBits=true},
                _=>Labeled(value) is var labeled?labeled with{Sql=$"{call.Name}({labeled.Sql}){over}",Literal=null}:value
            };
        }
        if(value.Kind==MySqlKind.Null){return value;}
        if(!value.IsNumber){throw Refuse($"文字や日付の {call.Name} は、変換できません。");}
        if(value.Kind==MySqlKind.Double){return new($"{call.Name}({distinct}{Double(value).Sql}){over}",MySqlKind.Double,"float");}
        // C# の decimal に入る桁まで。入らなければエラーになる。
        if(value.Precision-value.Scale>28-Math.Min(value.Scale,28)&&value.Precision>28){throw Refuse($"{call.Name} の結果の桁が多すぎます。");}
        var total=new MySqlValue($"CAST(SUM({distinct}{(value.Kind==MySqlKind.Integer?$"CAST({value.Sql} AS decimal(28,0))":value.Sql)}){over} AS decimal(28,{Text(value.Scale)}))",MySqlKind.Decimal,"decimal"){Precision=28,Scale=value.Scale,Loose=value.Loose};
        if(call.Name=="SUM"){return total;}
        // 数える行が無ければ、合計が NULL なので、結果も NULL になる。
        var average=this.Divide(total,new($"NULLIF(COUNT({distinct}{value.Sql}){over},0)",MySqlKind.Integer,"int"){Precision=10,Literal=new(MySqlLiteralKind.Integer,"1")});
        // OVER の平均は、結果に出す桁に丸めた値が、後の計算にも使われる。
        return over.Length==0?average:Show(average);
    }
    private MySqlValue Grouped(Scope scope,MySqlExpression argument){
        scope.Aggregated=true;
        scope.Aggregates++;
        try{return this.Number(argument);}
        finally{scope.Aggregates--;}
    }
    // 比べるときに、MySQL と同じ照合順序になる文字。
    private static MySqlValue Labeled(MySqlValue value)=>value.Kind==MySqlKind.Text?Collated(value,Known(value.Collation)):value;
}
