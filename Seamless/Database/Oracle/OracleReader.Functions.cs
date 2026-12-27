using System.Globalization;

namespace Seamless.Database.Oracle;

internal sealed partial class OracleReader{
    // 括弧の無い関数と、読めない名前。
    private OracleValue Nameless(OracleName name)=>name.Parts is [var word]?word switch{
        "SYSDATE"=>this.procedural?throw Refuse("関数の中の SYSDATE は、まだ変換できません。今の時刻を引数で渡してください。"):Now,
        "SQLERRM"=>this.ErrorText(),
        "SQLCODE"=>this.ErrorCode(),
        "ROWNUM"=>throw Refuse("ROWNUM(行の番号)は、まだ変換できません。"),
        "ROWID" or "ORA_ROWSCN" or "LEVEL"=>throw Refuse($"{word} は、元の DB の中だけの値なので、変換できません。"),
        "USER" or "UID" or "SYSTIMESTAMP" or "CURRENT_DATE" or "CURRENT_TIMESTAMP" or "LOCALTIMESTAMP" or "SESSIONTIMEZONE" or "DBTIMEZONE"=>throw Refuse($"{word} は、つないだ人によって値が変わるか、時間帯を持つため、まだ変換できません。"),
        _=>context.Function(word) is{Parameters:[]} routine?this.Invoke(routine,[]):throw Refuse($"名前 {name} が見つかりません。")
    }:throw Refuse(name.Parts[^1] is "NEXTVAL" or "CURRVAL"?"表とは別に作った番号(SEQUENCE)は、まだ変換できません。":$"名前 {name} が見つかりません。");
    // サーバーの時刻。秒の小数は切り捨てる。
    private static readonly OracleValue Now=new("DATEADD(second,DATEDIFF(second,CAST('2000-01-01T00:00:00' AS datetime2(0)),SYSDATETIME()),CAST('2000-01-01T00:00:00' AS datetime2(0)))",OracleKind.Date,"datetime2"){NotNull=true};

    private OracleValue Call(OracleCall call){
        var name=call.Name;
        if(name.StartsWith('%')){return this.Attribute(call);}
        if(call.Over is{} window){return this.Over(call,window);}
        if(name is "COUNT" or "SUM" or "AVG" or "MIN" or "MAX"){return this.Aggregate(call);}
        if(call.Distinct||call.Star){throw Refuse($"{name} のこの形は、変換できません。");}
        var values=call.Arguments.Select(this.Value).ToArray();
        bool Has(int least,int? most=null)=>values.Length>=least&&values.Length<=(most??least)?true:throw Refuse($"関数 {name} の引数の数が違うか、まだ変換できない形です。");
        // 引数のどれかが NULL なら NULL になる関数。
        OracleValue Strict(Func<OracleValue> made)=>values.Any(static value=>value.Kind==OracleKind.Null)?Null:made();
        OracleValue Numeric(int index)=>values[index] is{Kind:OracleKind.Number} number?number:throw Mixed(values[index]);
        OracleValue Words(int index)=>this.AsText(values[index]);
        int Count(int index)=>values[index] is{Kind:OracleKind.Number,Constant:{} number}&&number==decimal.Truncate(number)&&Math.Abs(number)<=4000?(int)number:throw Refuse($"{name} の桁や長さは、決まった整数だけを変換できます。");
        switch(name){
            // ---- 選ぶ ----
            case "NVL" when Has(2):return Coalesce(values);
            case "COALESCE" when Has(1,int.MaxValue):return Coalesce(values);
            case "NVL2" when Has(3):return values[0].Kind==OracleKind.Null?values[2]:this.Choose([$"{Whole(values[0]).Sql} IS NOT NULL"],[values[1],values[2]]);
            case "NULLIF" when Has(2):{
                if(values.Any(static value=>value.Kind==OracleKind.Null)){return values[0];}
                return values[0] with{Sql=$"CASE WHEN {this.Compare("=",values[0],values[1]).Sql} THEN NULL ELSE {values[0].Sql} END",NotNull=false,Open=null,Word=null,Constant=null};
            }
            case "DECODE" when Has(3,int.MaxValue):{
                var (conditions,results)=(new List<string>(),new List<OracleValue>());
                // CHAR の列も、VARCHAR2 として比べる。
                if(values[0].Padded){throw Refuse("DECODE は、CHAR の列の埋めた空白も区別します。RTRIM で空白を消してください。");}
                for(var index=1;index+1<values.Length;index+=2){
                    conditions.Add(this.Same(values[0],values[index]));
                    results.Add(values[index+1]);
                }
                results.Add(values.Length%2==0?values[^1]:Null);
                return this.Choose([..conditions],[..results]) is var chosen&&chosen.Kind==OracleKind.Text&&!chosen.Padded?chosen with{IsChar=false}:chosen;
            }
            case "GREATEST" or "LEAST" when Has(1,int.MaxValue):return Strict(()=>{
                var best=values[0];
                foreach(var next in values.Skip(1)){
                    if(best.Kind==OracleKind.Text||next.Kind==OracleKind.Text){throw Refuse($"文字の {name} は、まだ変換できません。");}
                    var (left,right)=this.Comparable("<",best,next);
                    best=this.Choose([$"{left.Sql} IS NULL OR {right.Sql} IS NULL",left.Sql+(name=="GREATEST"?">=":"<=")+right.Sql],[Null,left,right]);
                }
                return best;
            });

            // ---- 数 ----
            case "ROUND" or "TRUNC" when Has(1,2)&&values[0].Kind is OracleKind.Date or OracleKind.Timestamp:
                return name=="TRUNC"?Truncated(values[0],values.Length==1?"DD":values[1].Word??throw Refuse("日付の TRUNC の単位は、決まった文字だけを変換できます。")):throw Refuse("日付の ROUND は、まだ変換できません。");
            case "ROUND" or "TRUNC":return Strict(()=>Round(Numeric(0),values.Length==1?0:Count(1),name=="TRUNC"));
            case "FLOOR" or "CEIL" when Has(1):return Strict(()=>{
                var number=Numeric(0);
                if(number is{Ratio:null,Scale:0}){return number;}
                var function=name=="FLOOR"?"FLOOR":"CEILING";
                if(number.Ratio is{} ratio){
                    // 割り算は、0 の方へ切り捨てた値と、残りの正負から決まる。
                    var low=Round(number,0,true);
                    var exact=this.Arithmetic("-",ratio.Left,this.Arithmetic("*",low,ratio.Right));
                    var up=name=="FLOOR"?"<":">";
                    return this.Choose([$"({exact.Sql}{up}0 AND {ratio.Right.Sql}>0 OR {exact.Sql}{(up=="<"?">":"<")}0 AND {ratio.Right.Sql}<0)"],[this.Arithmetic(name=="FLOOR"?"-":"+",low,Fixed(1)),low]) with{NotNull=number.NotNull};
                }
                var whole=Math.Max(number.Whole+1,1);
                // T-SQL の結果の型は、元の数の全部の桁を持つ。
                return number.IsUnsized?Number($"CAST({function}({number.Sql}) AS decimal(19,0))",half,0) with{SqlType="decimal",Written=half,NotNull=number.NotNull,FromUnsized=true}
                    :Integral(Number($"{function}({number.Sql})",whole,0) with{SqlType="decimal",Written=Math.Max(whole,number.Written),NotNull=number.NotNull,FromUnsized=number.FromUnsized});
            });
            case "ABS" when Has(1):return Strict(()=>{
                var value=Whole(Numeric(0));
                if(value.SqlType=="smallint"){value=Typed(value,"int");}
                return value.Constant is{} number?Fixed(Math.Abs(number)):value with{Sql=$"ABS({value.Sql})",Least=value.Scale==0?0:null};
            });
            case "SIGN" when Has(1):return Strict(()=>{
                var number=Numeric(0);
                var (value,other)=number.Ratio is{} ratio?(ratio.Left,ratio.Right):(number,null);
                return other is null?this.Choose([$"{value.Sql}>0",$"{value.Sql}=0",$"{value.Sql}<0"],[Fixed(1),Fixed(0),Fixed(-1),Null]) with{NotNull=number.NotNull}:throw Unrounded();
            });
            case "MOD" when Has(2):return Strict(()=>{
                var (left,right)=(Whole(Numeric(0)),Whole(Numeric(1)));
                if(right.Constant==0){return left;}
                if(left.IsUnsized||right.IsUnsized){
                    var rest=this.Rough("%",left,right);
                    return right.Constant is not null?rest:this.Choose([$"{right.Sql}=0"],[left,rest]) with{NotNull=rest.NotNull};
                }
                var scale=Math.Max(left.Scale,right.Scale);
                var result=Number("",Math.Min(left.Whole,right.Whole)+scale,scale);
                var type=left.SqlType=="decimal"||right.SqlType=="decimal"?"decimal":left.SqlType=="bigint"||right.SqlType=="bigint"?"bigint":"int";
                result=result with{Sql=$"({(type!="decimal"&&Rank(left.SqlType)<Rank(type)&&Rank(right.SqlType)<Rank(type)?Typed(left,type):left).Sql}%{right.Sql})",SqlType=type,Written=type=="decimal"?Math.Min(38,Math.Max(left.Written-left.Scale,right.Written-right.Scale)+scale):type=="bigint"?19:10,NotNull=left.NotNull&&right.NotNull,FromUnsized=left.FromUnsized||right.FromUnsized,Least=left.Least>=0?0:null};
                // 0 で割った余りは、エラーではなく元の数になる。
                return right.Constant is not null?result:this.Choose([$"{right.Sql}=0"],[left,result]) with{NotNull=result.NotNull};
            });

            // ---- 文字 ----
            case "CONCAT" when Has(2,int.MaxValue):return values.Aggregate(this.Concat);
            case "LENGTH" when Has(1):return Strict(()=>{
                this.NoteWide(Words(0));
                return Number(Characters(Words(0)),9,0) with{NotNull=Words(0).NotNull,Least=1};
            });
            case "UPPER" or "LOWER" when Has(1):return Strict(()=>{
                var text=Words(0);
                if(text.Word?.All(char.IsAscii)==true){return text with{Sql=Literal(name=="UPPER"?text.Word.ToUpperInvariant():text.Word.ToLowerInvariant()),Word=name=="UPPER"?text.Word.ToUpperInvariant():text.Word.ToLowerInvariant()};}
                this.Notes["TEXT_CASE"]="大文字と小文字の直し方が、ı、İ と、新しい版の Unicode で増えた文字(合わせて18文字)だけ、元の DB と違います。";
                return text with{Sql=$"{name}({text.Sql})",Open=null,Word=null};
            });
            case "TRIM" or "LTRIM" or "RTRIM" when Has(1,2):return Strict(()=>{
                if(values.Length==2&&values[1].Word!=" "){throw Refuse($"{name} で、空白のほかの文字を消す形は、まだ変換できません。");}
                var text=values[0].Padded?values[0]:Words(0);
                // 後ろの空白を消すと、CHAR の埋めた空白も無くなる。残った文字は、後ろの空白も区別して比べる。
                if(text.Padded&&name=="LTRIM"){Words(0);}
                var sql=name=="TRIM"?$"LTRIM(RTRIM({text.Sql}))":$"{name}({text.Sql})";
                return Emptied(text.Padded?sql+" COLLATE Ordinal":sql,text,text.Length) with{Trimmed=name!="LTRIM"};
            });
            case "SUBSTR" when Has(2,3):return Strict(()=>this.Substring(Words(0),Whole(Numeric(1)),values.Length==3?Whole(Numeric(2)):null));
            case "INSTR" when Has(2,4):return Strict(()=>{
                var (text,part)=(Words(0),Words(1));
                var start=values.Length>2?Count(2):1;
                if(start<1||values.Length>3&&Count(3)!=1){throw Refuse("INSTR の、後ろから探す形と、2つ目以降を探す形は、まだ変換できません。");}
                this.NoteWide(text);
                return Number($"CHARINDEX({part.Sql},{text.Sql}{(start==1?"":","+Text(start))})",9,0) with{NotNull=text.NotNull&&part.NotNull,Least=0};
            });
            case "REPLACE" when Has(2,3):{
                if(values[0].Kind==OracleKind.Null){return Null;}
                var (text,from)=(Words(0),Words(1));
                if(from.Kind==OracleKind.Null){return text;}
                var to=values.Length==3?Words(2):Null;
                if(!from.NotNull){throw Refuse("REPLACE の、探す文字が NULL になることがあります。元の DB は、そのとき元の文字をそのまま返します。NVL などで、決まった文字にしてください。");}
                var sql=$"REPLACE({text.Sql},{from.Sql},{(to.Kind==OracleKind.Null?"N''":Opened(to))})";
                var length=to.Kind==OracleKind.Null||from.Word is not null&&to.Word?.Length<=from.Word.Length?text.Length:null;
                return to.NotNull?text with{Sql=sql,Open=null,Word=null,Length=length,IsChar=false,Trimmed=false,IsWide=text.IsWide||to.IsWide}:Emptied(sql,text with{IsWide=text.IsWide||to.IsWide},length);
            }
            case "LPAD" or "RPAD" when Has(2,3):return Strict(()=>{
                var (size,fill)=(Count(1),values.Length==2?" ":values[2].Word);
                // 元の DB は、全角の文字を2と数える。数を文字にした物なら、その違いが無い。
                if(values[0].Kind!=OracleKind.Number||fill is not [var mark]||!char.IsAscii(mark)||size<1){throw Refuse($"{name} は、整数を、決まった長さまで、決まった半角の1文字で埋める形だけを変換できます。元の DB は、全角の文字を2文字分と数えます。");}
                var text=Words(0);
                var padding=Literal(new(mark,size));
                // 長すぎる数は、どちらの関数も、先頭から決まった長さだけを返す。
                var filled=name=="RPAD"?$"LEFT({text.Sql}+{padding},{Text(size)})":$"RIGHT({padding}+{text.Sql},{Text(size)})";
                return text with{Sql=name=="LPAD"&&text.Length is not{} longest||name=="LPAD"&&text.Length>size?$"CASE WHEN {Characters(text)}>{Text(size)} THEN LEFT({text.Sql},{Text(size)}) ELSE {filled} END":filled,Length=size,Word=null,Open=null,Trimmed=false};
            });
            case "TO_CHAR" when Has(1,2):return Strict(()=>values.Length==1?this.AsText(values[0]) is var text&&text.Kind==OracleKind.Text?text with{IsChar=false}:text
                :values[0].Kind is OracleKind.Date or OracleKind.Timestamp?Formatted(values[0],values[1].Word??throw Refuse("TO_CHAR の書き方は、決まった文字だけを変換できます。")):throw Refuse("数を書き方に合わせて文字にする TO_CHAR は、まだ変換できません。"));
            case "TO_NCHAR" when Has(1):return Strict(()=>Words(0) with{National=true,IsChar=false});

            // ---- 日付 ----
            case "TO_DATE" when Has(2):return Strict(()=>values[0].Word is{} date&&values[1].Word is{} format&&Parsed(format) is{} exact&&Moment(date,exact,0) is{} moment?moment:throw Refuse("TO_DATE は、決まった日付を、YYYY、MM、DD、HH24、MI、SS の書き方で書いた形だけを変換できます。"));
            case "ADD_MONTHS" when Has(2):return Strict(()=>{
                var (date,months)=(Day(0),Whole(Numeric(1)));
                if(months.Scale!=0){throw Refuse("ADD_MONTHS の月の数は、整数だけを変換できます。");}
                var count=months.SqlType is "bigint" or "decimal"?$"CAST({months.Sql} AS int)":months.Sql;
                // 月の最後の日は、移った先の月でも、最後の日になる。
                return date with{Sql=$"CASE WHEN DAY(DATEADD(day,1,{date.Sql}))=1 THEN DATEADD(day,-1,DATEADD(month,{count},DATEADD(day,1,{date.Sql}))) ELSE DATEADD(month,{count},{date.Sql}) END",NotNull=date.NotNull&&months.NotNull};
            });
            case "LAST_DAY" when Has(1):return Strict(()=>Day(0) is var date?date with{Sql=$"DATEADD(day,-1,DATEADD(month,1,DATEADD(day,1-DAY({date.Sql}),{date.Sql})))"}:date);
            case "EXTRACT_YEAR" or "EXTRACT_MONTH" or "EXTRACT_DAY" or "EXTRACT_HOUR" or "EXTRACT_MINUTE" when Has(1):return Strict(()=>{
                var unit=name[8..].ToLowerInvariant();
                return values[0].Kind==OracleKind.Timestamp||values[0].Kind==OracleKind.Date&&unit is "year" or "month" or "day"?Part(unit,values[0]):throw Refuse($"{name.Replace('_','(')} FROM …) のこの形は、変換できません。");
            });
        }
        return context.Function(name) is{} routine?this.Invoke(routine,values):throw Refuse($"関数 {name} は、対応する物がないか、まだ変換できません。");

        OracleValue Day(int index)=>values[index] is{Kind:OracleKind.Date} date?date:throw Refuse($"{name} は、DATE の値だけを変換できます。");
    }
    // 後ろの空白も数える文字の数。LEN は後ろの空白を数えないので、空白でない1文字を足して数える。4000文字に足すと切れる。
    private static string Characters(OracleValue text)=>text.Trimmed?$"LEN({text.Sql})":text.Length<4000?$"(LEN({text.Sql}+N'|')-1)":$"DATALENGTH({text.Sql})/2";
    /// <summary>DECODE の比べ方。NULL どうしは、同じとみなす。</summary>
    private string Same(OracleValue left,OracleValue right){
        if(right.Kind==OracleKind.Null){return left.Kind==OracleKind.Null?"1=1":$"{Whole(left).Sql} IS NULL";}
        if(left.Kind==OracleKind.Null){return right.NotNull?"1=0":$"{Whole(right).Sql} IS NULL";}
        if(right.Padded){throw Refuse("DECODE は、CHAR の列の埋めた空白も区別します。RTRIM で空白を消してください。");}
        if(left.Kind==OracleKind.Text&&right.Kind==OracleKind.Text){(left,right)=(left with{IsChar=false},right with{IsChar=false});}
        var equal=this.Compare("=",left,right).Sql;
        return left.NotNull||right.NotNull?equal:$"({equal} OR {left.Sql} IS NULL AND {right.Sql} IS NULL)";
    }
    private OracleValue Substring(OracleValue text,OracleValue start,OracleValue? count){
        if(start.Scale!=0||count is{Scale:not 0}){throw Refuse("SUBSTR の位置と長さは、整数だけを変換できます。");}
        if(count?.Constant<1){return Null;}
        this.NoteWide(text);
        // 長さを書かなければ、終わりまで。
        var size=count?.Sql??(text.Length is{} all?Text(all):Characters(text));
        var length=count?.Constant is{} fixedLength&&fixedLength<=(text.Length??4000)?(int)fixedLength:text.Length;
        string sql;
        if(start.Constant is{} known){
            sql=known>=0?$"SUBSTRING({text.Sql},{Text((int)Math.Clamp(known,1,int.MaxValue))},{size})"
                // 後ろから数えた位置が、始めより前なら NULL になる。
                :$"CASE WHEN {Characters(text)}>={Fixed(-known).Sql} THEN {(count is null?$"RIGHT({text.Sql},{Fixed(-known).Sql})":$"LEFT(RIGHT({text.Sql},{Fixed(-known).Sql}),{size})")} END";
        }else if(start.Least is >=0){
            // 位置の 0 は、1 とみなす。
            sql=$"SUBSTRING({text.Sql},{(start.Least==0?$"CASE WHEN {start.Sql}=0 THEN 1 ELSE {start.Sql} END":start.Sql)},{size})";
        }else{throw Refuse("SUBSTR の位置が、負の数になることがあります。元の DB は、負の位置を後ろから数えます。");}
        if(count is{Constant:null}&&count.Least is not>=1){sql=$"CASE WHEN {count.Sql}>=1 THEN {sql} END";}
        return Emptied(sql,text,length);
    }

    // ---- 型を変える ----
    /// <summary>NUMBER(precision,scale) に入れたときの値にする。入らない値は、どちらの DB でもエラーになる。</summary>
    private static OracleValue Narrow(OracleValue value,int precision,int scale){
        var rounded=value.IsUnsized&&precision<=digits?value:Round(value,scale,false);
        // INTEGER の引数を、INTEGER にする。
        if(rounded.IsUnsized&&precision==38){return rounded;}
        return !rounded.IsUnsized&&precision-scale>=rounded.Whole?rounded:Number($"CAST({rounded.Sql} AS decimal({Text(precision)},{Text(scale)}))",precision,scale) with{SqlType="decimal",Written=precision,NotNull=value.NotNull} is var narrow&&scale==0?Integral(narrow):narrow;
    }
    private OracleValue Cast(OracleCast cast){
        var value=this.Value(cast.Operand);
        switch(cast.Type){
            case "NUMBER" or "NUMERIC" or "DECIMAL" or "DEC" or "INTEGER" or "INT" or "SMALLINT":{
                if(value.Kind==OracleKind.Null){return value;}
                if(value.Kind!=OracleKind.Number){throw Mixed(value);}
                if(cast is{Type:"NUMBER",First:null}){return value;}
                var (precision,scale)=(cast.First??38,cast.Second??0);
                if(scale<0){throw Refuse("CAST の小数の桁が、負の数です。");}
                return Narrow(value,precision,scale);
            }
            case "VARCHAR2" or "VARCHAR" or "NVARCHAR2" when cast.First is >0 and var size:{
                if(value.Kind==OracleKind.Null){return value;}
                var national=cast.Type=="NVARCHAR2";
                var text=this.AsText(value) with{IsChar=false,Trimmed=false,National=national};
                // 長さをバイトで数える型は、文字によって入る数が違う。どの文字でも入る長さだけを通す。数の文字は1バイトである。
                if(text.Length*(cast.CountsBytes&&!national&&value.Kind!=OracleKind.Number?3:1)<=size){return text;}
                if(value.Kind==OracleKind.Number){throw Refuse($"{Text(value.Precision)} 桁の数を {cast.Type}({Text(size)}) に直しています。入らない数を、元の DB はエラーにします。");}
                if(text.Word?.All(char.IsAscii)==true||cast.CountsBytes==false||national){
                    this.NoteWide(text);
                    return text with{Sql=$"LEFT({text.Sql},{Text(size)})",Length=size,Word=null,Open=null};
                }
                throw Refuse($"CAST の {cast.Type}({Text(size)}) は、長さをバイトで数えるため、どこで切れるかが文字によって変わります。{Text(size)} CHAR と書いてください。");
            }
            case "DATE" when value.Kind is OracleKind.Date or OracleKind.Null:return value;
            // 秒の小数は、切り捨てる。
            case "DATE" when value.Kind==OracleKind.Timestamp:return value.Scale==0?value with{Kind=OracleKind.Date}:throw Refuse("秒の小数のある TIMESTAMP を DATE にする CAST は、まだ変換できません。");
        }
        throw Refuse($"{cast.Type} への CAST は、まだ変換できません。");
    }

    // ---- 日付 ----
    private static OracleValue Part(string unit,OracleValue date)=>Number(unit is "year" or "month" or "day"?$"{unit.ToUpperInvariant()}({date.Sql})":$"DATEDIFF({unit},CAST({date.Sql} AS date),{date.Sql}){(unit=="minute"?"%60":"")}",unit=="year"?4:2,0) with{NotNull=date.NotNull,Least=unit is "hour" or "minute"?0:1};
    private static OracleValue Truncated(OracleValue date,string unit){
        var day=$"CAST({date.Sql} AS date)";
        var sql=unit.ToUpperInvariant() switch{
            "DD" or "DDD" or "J"=>day,
            "MM" or "MON" or "MONTH" or "RM"=>$"DATEADD(day,1-DAY({date.Sql}),{day})",
            "YYYY" or "YYY" or "YY" or "Y" or "YEAR" or "SYYYY" or "SYEAR"=>$"DATEADD(month,1-MONTH({date.Sql}),DATEADD(day,1-DAY({date.Sql}),{day}))",
            _=>throw Refuse($"日付を {unit} の単位で切り捨てる形は、まだ変換できません。")
        };
        return new($"CAST({sql} AS datetime2(0))",OracleKind.Date,"datetime2"){NotNull=date.NotNull,WholeDay=true};
    }
    // 日数か秒数にした、足す時間。
    private OracleValue Interval(OracleInterval interval){
        var seconds=interval.Unit switch{"DAY"=>86400m,"HOUR"=>3600,"MINUTE"=>60,"SECOND"=>1,_=>throw Refuse($"INTERVAL の {interval.Unit} は、まだ変換できません。月と年は、無い日付になるとエラーになります。ADD_MONTHS で書いてください。")};
        return int.TryParse(interval.Text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var count)&&Math.Abs(count)<=99
            ?new("",OracleKind.Number,"decimal"){NotNull=true,Ratio=new(Fixed(count*seconds),Fixed(86400),2)}:throw Refuse("INTERVAL の値は、2桁までの整数だけを変換できます。");
    }
    private OracleValue Move(string operation,OracleValue left,OracleValue right){
        if(operation=="-"&&left.Kind==OracleKind.Date&&right.Kind==OracleKind.Date){
            var known=left.NotNull&&right.NotNull;
            if(left.WholeDay&&right.WholeDay){return Number($"DATEDIFF(day,{right.Sql},{left.Sql})",7,0) with{NotNull=known};}
            var seconds=Number($"DATEDIFF(second,{right.Sql},{left.Sql})",10,0) with{SqlType="int",Written=10,NotNull=known};
            return new("",OracleKind.Number,"decimal"){NotNull=known,Ratio=new(seconds,Fixed(86400),5)};
        }
        var (date,count)=left.Kind==OracleKind.Date?(left,right):(right,left);
        if(operation is not("+" or "-")||operation=="-"&&left.Kind!=OracleKind.Date||count.Kind!=OracleKind.Number){throw Refuse("日付のこの計算は、まだ変換できません。");}
        var minus=operation=="-";
        // 決まった端数の日数は、ちょうどの秒になるときだけ通す。
        var part=count.Ratio is{Left.Constant:{} upper,Right.Constant:{} lower}?upper*86400%lower==0?upper*86400/lower:null:count.Ratio is null&&count.Constant is{} days&&days!=decimal.Truncate(days)?days*86400:(decimal?)null;
        if(part is{} exact){
            return exact==decimal.Truncate(exact)&&Math.Abs(exact)<int.MaxValue?date with{Sql=$"DATEADD(second,{Fixed(minus?-exact:exact).Sql},{date.Sql})",WholeDay=date.WholeDay&&exact%86400==0}:throw Refuse("日付に足す時間が、ちょうどの秒になりません。");
        }
        if(count.Ratio is not null||count.Scale!=0){throw Refuse("日付に、端数のある日数を足しています。決まった数(1/24 など)だけを変換できます。");}
        if(count.Constant is{} whole){count=Fixed(minus?-whole:whole);}
        else if(minus){count=Negative(count);}
        return date with{Sql=$"DATEADD(day,{(count.SqlType is "bigint" or "decimal"?$"CAST({count.Sql} AS int)":count.Sql)},{date.Sql})",NotNull=date.NotNull&&count.NotNull};
    }
    // 日付の書き方の、1つずつの部分。長い物から調べる。
    private static readonly string[] parts=["YYYY","HH24","MM","DD","MI","SS"];
    private static IEnumerable<(string? Part,string Text)> Split(string format){
        for(var index=0;index<format.Length;){
            if(parts.FirstOrDefault(part=>string.Compare(format,index,part,0,part.Length,StringComparison.OrdinalIgnoreCase)==0) is{} found){
                yield return (found,"");
                index+=found.Length;
            }else if(format[index]=='"'&&format.IndexOf('"',index+1) is >0 and var end){
                yield return (null,format[(index+1)..end]);
                index=end+1;
            }else if(format[index] is '-' or '/' or ',' or '.' or ';' or ':' or ' '){
                yield return (null,format[index].ToString());
                index++;
            }else{throw Refuse($"日付の書き方 '{format}' は、まだ変換できません。変換できるのは YYYY、MM、DD、HH24、MI、SS と、記号です。");}
        }
    }
    private static string Parsed(string format)=>string.Concat(Split(format).Select(static part=>part.Part switch{
        null=>"'"+part.Text.Replace("'","\\'",StringComparison.Ordinal)+"'","YYYY"=>"yyyy","HH24"=>"HH","MM"=>"MM","DD"=>"dd","MI"=>"mm",_=>"ss"
    }));
    // T-SQL の CONVERT の、書き方の決まった形。
    private static readonly (int Style,(string? Part,string Text)[] Shape)[] styles=[(120,[..Split("YYYY-MM-DD HH24:MI:SS")]),(112,[..Split("YYYYMMDD")]),(111,[..Split("YYYY/MM/DD")]),(108,[..Split("HH24:MI:SS")])];
    private static OracleValue Formatted(OracleValue date,string format){
        var pieces=Split(format).ToArray();
        var made=new List<string>();
        for(var index=0;index<pieces.Length;){
            var rest=pieces[index..];
            var (style,shape)=styles.MaxBy(item=>Shared(item.Shape));
            var count=Shared(shape);
            if(count>0){
                made.Add($"CONVERT(nvarchar({Text(shape[..count].Sum(Width))}),{date.Sql},{Text(style)})");
                index+=count;
                continue;
            }
            made.Add(rest[0].Part switch{
                null=>Literal(rest[0].Text),
                "MM"=>$"SUBSTRING(CONVERT(nvarchar(8),{date.Sql},112),5,2)",
                "DD"=>$"SUBSTRING(CONVERT(nvarchar(8),{date.Sql},112),7,2)",
                "MI"=>$"SUBSTRING(CONVERT(nvarchar(8),{date.Sql},108),4,2)",
                _=>$"SUBSTRING(CONVERT(nvarchar(8),{date.Sql},108),7,2)"
            });
            index++;

            int Shared((string? Part,string Text)[] shape)=>rest.Zip(shape).TakeWhile(static pair=>pair.First==pair.Second).Count();
        }
        return made.Count==0?Null:new(made.Count==1?made[0]:"("+string.Join("+",made)+")",OracleKind.Text,"nvarchar"){Length=pieces.Sum(Width),NotNull=date.NotNull,Trimmed=!format.EndsWith(' ')};

        static int Width((string? Part,string Text) piece)=>piece.Part switch{null=>piece.Text.Length,"YYYY"=>4,_=>2};
    }

    // ---- 集計 ----
    /// <param name="over">集計の後ろに書く OVER。まとめる集計なら空。</param>
    private OracleValue Aggregate(OracleCall call,string over=""){
        var scope=this.scope??throw Refuse($"ここでは集計の {call.Name} を使えません。");
        var groups=over.Length==0;
        scope.Aggregated|=groups;
        if(call.Star){return Number($"COUNT(*){over}",9,0) with{NotNull=true,Least=0};}
        if(call.Arguments.Length!=1){throw Refuse($"{call.Name} の引数の数が違います。");}
        // OVER の集計は、まとめた後の行を読む。
        scope.Aggregates+=groups?1:0;
        OracleValue value;
        try{value=Whole(this.Value(call.Arguments[0]));}finally{scope.Aggregates-=groups?1:0;}
        var distinct=call.Distinct?"DISTINCT ":"";
        if(call.Name=="COUNT"){
            if(value.Kind==OracleKind.Null){throw Refuse("COUNT(NULL) は変換できません。");}
            if(call.Distinct&&value.Kind is OracleKind.Bytes or OracleKind.Double or OracleKind.Zoned){throw Refuse("浮動小数、バイト列、時間帯のある日時の COUNT(DISTINCT …) は、まだ変換できません。");}
            return Number(!call.Distinct&&value.NotNull&&(value.Word is not null||value.Constant is not null)?$"COUNT(*){over}":$"COUNT({distinct}{value.Sql}){over}",9,0) with{NotNull=true,Least=0};
        }
        if(value.Kind==OracleKind.Null){return Null;}
        if(call.Name is "MIN" or "MAX"){
            if(value.Kind==OracleKind.Text&&(!value.National||value.Padded)){throw Refuse($"VARCHAR2 と CHAR の {call.Name} は、絵文字などの順が C# と違うため、変換できません。NVARCHAR2 なら変換できます。");}
            return value.Kind is OracleKind.Number or OracleKind.Date or OracleKind.Timestamp or OracleKind.Text?value with{Sql=$"{call.Name}({value.Sql}){over}",NotNull=false,Open=null,Word=null,Constant=null}:throw Refuse($"この種類の値の {call.Name} は、まだ変換できません。");
        }
        if(value.Kind!=OracleKind.Number){throw Mixed(value);}
        if(value.IsUnsized){
            var sum=value with{Sql=$"SUM({distinct}{value.Sql}){over}",NotNull=false};
            return call.Name=="SUM"?sum:new("",OracleKind.Number,"decimal"){Ratio=new(sum,Number($"NULLIF(COUNT({distinct}{value.Sql}){over},0)",9,0),half,$"AVG({distinct}{Widened(value,false).Sql}){over}",half)};
        }
        // 10億行までの合計が入る桁。入らなければ、黙って変わらずにエラーになる。
        var precision=Math.Min(digits,value.Precision+9);
        var total=Number("",precision,value.Scale);
        total=total.SqlType=="decimal"?total with{Sql=$"CAST(SUM({distinct}{Typed(value,"decimal").Sql}){over} AS decimal({Text(precision)},{Text(value.Scale)}))"}:total with{Sql=$"SUM({distinct}{Typed(value,"bigint").Sql}){over}"};
        if(call.Name=="SUM"){return total;}
        return new("",OracleKind.Number,"decimal"){Ratio=new(total,Number($"NULLIF(COUNT({distinct}{value.Sql}){over},0)",9,0),value.Whole,$"AVG({distinct}{Typed(value,"decimal").Sql}){over}",Math.Max(6,value.Scale))};
    }
}
