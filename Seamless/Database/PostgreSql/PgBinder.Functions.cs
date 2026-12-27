using System.Globalization;
using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

internal sealed partial class PgBinder{
    private PgValue Function(Pg.FuncCall call,BoundScope? scope){
        string[] parts=[..call.Funcname.Select(static part=>part.String.Sval)];
        var name=parts[^1];
        if(call.AggOrder.Count>0||call.AggWithinGroup||call.FuncVariadic){throw this.Unsupported(call.Location,$"関数 {name} のこの呼び方は、変換できません。");}
        if(parts.Length>1&&parts[0]!="pg_catalog"){return call.Over is null?this.Imported(call,parts,scope):throw this.Unsupported(call.Location,$"OVER を付けた {name} は、変換できません。");}
        if(call.Over is not null){return this.Window(name,call,scope);}
        if(name is "now" or "transaction_timestamp"&&call.Args.Count==0&&this.Clock is not null){return this.Moment(Pg.SQLValueFunctionOp.SvfopCurrentTimestamp)!;}
        if(name is "count" or "sum" or "avg" or "min" or "max" or "bool_and" or "bool_or" or "every"){return this.Aggregate(name,call,scope);}
        if(call.AggStar||call.AggDistinct||call.AggFilter is not null){throw this.Unsupported(call.Location,$"集約 {name} は、変換できません。");}
        PgValue[] values=[..call.Args.Select(argument=>argument.NamedArgExpr is null?this.Value(argument,scope):throw this.Unsupported(call.Location,"名前を付けた引数は、変換できません。"))];
        return this.Numbers(name,values,call.Location)??this.Texts(name,values,call.Location)??this.Times(name,values,call.Location)
            ??(parts.Length==1&&catalog.ScalarRoutines.Any(routine=>routine.Name==name)?this.Imported(call,parts,scope):throw this.Unsupported(call.Location,Reason(name)));
    }
    private static string Reason(string name)=>name switch{
        "upper" or "lower" or "initcap"=>$"関数 {name} の答えは、元の DB の言語の設定で変わるため、変換できません。",
        "now" or "transaction_timestamp" or "statement_timestamp" or "clock_timestamp"=>$"今の日時を返す {name}() は、元の DB の時刻の設定で変わるため、変換できません。",
        "random" or "gen_random_uuid"=>$"呼ぶたびに答えが変わる {name}() は、変換できません。",
        "to_char" or "to_date" or "to_number" or "to_timestamp"=>$"書式を使う {name} は、変換できません。",
        "string_agg" or "array_agg" or "json_agg" or "jsonb_agg"=>$"集約 {name} は、つなぐ順を同じにできないため、変換できません。",
        _=>$"関数 {name} は、変換できません。"
    };
    // 取り込んだ関数を呼ぶ。
    private PgValue Imported(Pg.FuncCall call,string[] parts,BoundScope? scope){
        var schema=parts.Length>1?parts[^2]:this.SearchPath.FirstOrDefault(name=>catalog.ScalarRoutines.Any(routine=>routine.Name==parts[0]&&routine.Schema==name));
        var routines=catalog.ScalarRoutines.Where(routine=>routine.Name==parts[^1]&&routine.Schema==schema&&routine.Parameters.Length==call.Args.Count).ToArray();
        if(routines is not [var routine]||call.AggStar||call.AggDistinct||call.AggFilter is not null||PgType.Of(routine.ReturnType) is not{} type){
            throw this.Unsupported(call.Location,$"関数 {string.Join(".",parts)} は、取り込む物の中に無いか、変換した式から呼べません。");
        }
        var arguments=call.Args.Select((argument,index)=>new BoundArgument(this.Cast(this.Value(argument,scope),PgType.Of(routine.Parameters[index])??throw this.Unsupported(call.Location,"引数の型を、変換できません。"),call.Location,true).Expression,null,null)).ToArray();
        return new(new BoundCall(routine.Access,arguments,routine.ReturnType),type);
    }

    // ---- 集約 ----
    // OVER を付けた集約は行をまとめないので、まとめた値を引数にできる。
    private PgValue Aggregate(string name,Pg.FuncCall call,BoundScope? scope,bool over=false){
        var filter=call.AggFilter is{} condition?this.Condition(condition,scope):null;
        var before=this.aggregates;
        PgValue? argument=call.AggStar?null:call.Args is [var single]?this.Known(this.Value(single,scope)):throw this.Unsupported(call.Location,$"集約 {name} の引数の数が違います。");
        if(!over&&this.aggregates!=before){throw this.Unsupported(call.Location,"集約の中の集約は、変換できません。");}
        this.aggregates++;
        if(name=="count"){
            // 条件に合わない行を NULL にすると、数えられない。
            if(argument is null){argument=filter is null?null:new(Integer(1),PgType.Int4);}
            if(call.AggDistinct&&argument!.Type.Name=="bytea"){throw this.Unsupported(call.Location,"バイト列の種類を数える集約は、変換できません。");}
            return new(new BoundAggregate("COUNT",argument is null?null:Filtered(argument),call.AggDistinct,null,SqlTypeRules.BigInt),PgType.Int8);
        }
        var value=argument??throw this.Unsupported(call.Location,$"{name}(*) は、変換できません。");
        if(name is "bool_and" or "every" or "bool_or"){
            if(value.Type.Name!="bool"){throw this.Unsupported(call.Location,$"{name} の引数は、boolean だけです。");}
            var flag=new BoundConvert(Filtered(value),SqlTypeRules.Int,0);
            return new(new BoundConvert(new BoundAggregate(name=="bool_or"?"MAX":"MIN",flag,false,null,SqlTypeRules.Int),SqlTypeRules.Bit,0),PgType.Bool);
        }
        if(name is "min" or "max"){
            if(!IsOrdered(value.Type)){throw this.Unsupported(call.Location,$"{value.Type} の {name} は、同じ順で比べられません。");}
            return new(new BoundAggregate(name.ToUpperInvariant(),Filtered(value),false,null,value.Type.Descriptor),value.Type);
        }
        if(!value.Type.IsNumber){throw this.Unsupported(call.Location,$"{value.Type} の {name} は、変換できません。");}
        if(value.Type.IsFloat){
            if(value.Type.Name=="float4"&&name=="sum"){throw this.Unsupported(call.Location,"real の sum は、足す順で答えが変わるため、変換できません。double precision にすると、変換できます。");}
            this.Warnings.Add(new(TranslationSeverity.Warning,"PGT_FLOAT_SUM","浮動小数の合計と平均は、足す順によって、一番下の桁が元の DB と違うことがあります。",1,1));
            var number=this.Cast(value,PgType.Float8,call.Location);
            var total=new BoundAggregate("SUM",Filtered(number),call.AggDistinct,null,SqlTypeRules.Float);
            if(name=="sum"){return new(total,PgType.Float8);}
            var count=new BoundConvert(new BoundAggregate("COUNT",Filtered(number),call.AggDistinct,null,SqlTypeRules.BigInt),SqlTypeRules.Float,0);
            return new(Call("Divide",PgType.Float8,total,count),PgType.Float8);
        }
        // integer までの合計は bigint、それより広い数の合計は numeric になる。
        if(name=="sum"&&value.Type.Name is "int2" or "int4"){
            return new(new BoundAggregate("SUM",Filtered(this.Cast(value,PgType.Int8,call.Location)),call.AggDistinct,null,SqlTypeRules.BigInt),PgType.Int8);
        }
        var exact=this.Cast(value,PgType.Open,call.Location);
        if(exact.Type.Scale<0||exact.Type.Precision>20){throw this.Unsupported(call.Location,$"桁の多い numeric の {name} は、C# の decimal に入りきらないことがあります。先に ::numeric(p,s) で 20 桁までにすると、変換できます。");}
        var sum=PgType.Numeric(28,exact.Type.Scale) with{Varies=exact.Type.Varies};
        var added=new BoundAggregate("SUM",Filtered(exact),call.AggDistinct,null,sum.Descriptor);
        if(name=="sum"){return new(added,sum);}
        if(exact.Type.AffectsQuotient(PgType.Numeric(1,0))){throw this.Unsupported(call.Location,"小数の桁の違う numeric を混ぜた大きな数の平均は、答えの桁を同じにできません。先に ::numeric(p,s) で桁を決めると、変換できます。");}
        var rows=new BoundConvert(new BoundAggregate("COUNT",Filtered(exact),call.AggDistinct,null,SqlTypeRules.BigInt),SqlTypeRules.Decimal(19,0),0);
        return new(Call("Divide",PgType.Open,added,rows,exact.Type.Scale,0),PgType.Open);

        BoundExpression Filtered(PgValue item)=>filter is null?item.Expression
            :new BoundCase([(filter,item.Expression)],new BoundLiteral($"({SqlTypeRules.ClrType(item.Expression.Type)})null",item.Expression.Type),item.Expression.Type);
    }

    // ---- 数 ----
    private PgValue? Numbers(string name,PgValue[] values,int location){
        switch(name,values){
            case ("abs",[var value]) when value.Type.IsInteger:
                // 一番小さい整数の絶対値は、どちらも範囲を超えたエラーになる。
                return new(new BoundCase([(this.Compare("<",value,Whole(0,PgType.Int4),location),this.Negate(value).Expression)],value.Expression,value.Type.Descriptor),value.Type);
            case ("abs",[var value]) when value.Type.IsNumber:
                return new(new BoundCall("global::Seamless.Database.SqlServer.Functions.MathematicalFunctions.Abs",[new(value.Expression,null,null)],value.Type.Descriptor),value.Type);
            case ("sign",[var value]) when value.Type.IsInteger||value.Type.IsNumeric:
                return new(Call("Sign",PgType.Numeric(1,0),this.Cast(value,PgType.Open,location).Expression),PgType.Numeric(1,0));
            case ("mod",[var left,var right]) when !left.Type.IsFloat&&!right.Type.IsFloat:return this.Arithmetic("%",left,right,location);
            case ("sqrt",[var value]) when value.Type.IsFloat||value.Type.IsInteger:
                return new(Call("SquareRoot",PgType.Float8,this.Cast(value,PgType.Float8,location).Expression),PgType.Float8);
            // 整数だけは、PostgreSQL では double precision の関数が選ばれる。
            case ("round" or "trunc" or "ceil" or "ceiling" or "floor",[var value]) when value.Type.IsFloat||value.Type.IsInteger:{
                var number=this.Cast(value,PgType.Float8,location).Expression;
                return new(name switch{
                    "round"=>Call("RoundEven",PgType.Float8,number),
                    "trunc"=>Call("Truncate",PgType.Float8,number),
                    _=>new BoundCall("global::Seamless.Database.SqlServer.Functions.MathematicalFunctions."+(name=="floor"?"Floor":"Ceiling"),[new(number,null,null)],SqlTypeRules.Float)
                },PgType.Float8);
            }
            case ("ceil" or "ceiling" or "floor",[var value]) when value.Type.IsNumeric:{
                var type=value.Type.Scale<0?new("numeric",-1,PgType.OpenPrecision,0):PgType.Numeric(value.Type.Precision-value.Type.Scale+1,0);
                return new(new BoundCall("global::Seamless.Database.SqlServer.Functions.MathematicalFunctions."+(name=="floor"?"Floor":"Ceiling"),[new(value.Expression,null,null)],type.Descriptor),type);
            }
            case ("round" or "trunc",[var value]) when value.Type.IsNumeric:return this.Place(name,value,0);
            case ("round" or "trunc",[var value,var digits]) when value.Type.IsNumeric||value.Type.IsInteger:
                if(!int.TryParse(digits.Literal,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var count)||count>28){throw this.Unsupported(location,$"{name} の桁は、28 までの定数だけを変換できます。");}
                return this.Place(name,this.Cast(value,PgType.Open,location),count);
            default:return null;
        }
    }
    private PgValue Place(string name,PgValue value,int digits){
        var scale=Math.Max(digits,0);
        // 桁の分からない値も、丸めた後は小数の桁が決まる。
        var type=value.Type.Scale<0?new("numeric",-1,PgType.OpenPrecision,scale):PgType.Numeric(value.Type.Precision-value.Type.Scale+scale+1,scale);
        return new(Call(name=="round"?"Round":"Truncate",type,value.Expression,digits),type);
    }

    // ---- 文字 ----
    private PgValue? Texts(string name,PgValue[] values,int location){
        BoundExpression Text(PgValue value)=>value.Type.IsText||value.Type.IsUnknown?this.Cast(value,PgType.Text,location).Expression:throw this.Unsupported(location,$"{value.Type} を渡す {name} は、変換できません。");
        BoundExpression Number(PgValue value)=>value.Type.Name is "int2" or "int4" or "unknown"?this.Cast(value,PgType.Int4,location).Expression:throw this.Unsupported(location,$"{value.Type} を渡す {name} は、変換できません。");
        PgValue Result(string method,PgType type,params object[] arguments)=>new(Call(method,type,arguments),type);
        switch(name,values){
            case ("length" or "char_length" or "character_length",[var text]):return Result("Length",PgType.Int4,Text(text));
            case ("octet_length",[var text]) when text.Type.Name!="bpchar":return Result("OctetLength",PgType.Int4,Text(text));
            case ("substring" or "substr",[var text,var start]) when start.Type.IsInteger:return Result("Substring",PgType.Text,Text(text),Number(start));
            case ("substring" or "substr",[var text,var start,var length]) when start.Type.IsInteger:return Result("Substring",PgType.Text,Text(text),Number(start),Number(length));
            case ("left" or "right",[var text,var count]):return Result(name=="left"?"Left":"Right",PgType.Text,Text(text),Number(count));
            case ("btrim" or "ltrim" or "rtrim",[var text]):return Result(Side(),PgType.Text,Text(text)," ");
            case ("btrim" or "ltrim" or "rtrim",[var text,var characters]):return Result(Side(),PgType.Text,Text(text),Text(characters));
            case ("replace",[var text,var from,var to]):return Result("Replace",PgType.Text,Text(text),Text(from),Text(to));
            case ("strpos" or "position",[var text,var part]):return Result("Position",PgType.Int4,Text(text),Text(part));
            case ("lpad" or "rpad",[var text,var length]):return Result(name=="lpad"?"PadLeft":"PadRight",PgType.Text,Text(text),Number(length)," ");
            case ("lpad" or "rpad",[var text,var length,var fill]):return Result(name=="lpad"?"PadLeft":"PadRight",PgType.Text,Text(text),Number(length),Text(fill));
            case ("repeat",[var text,var count]):return Result("Repeat",PgType.Text,Text(text),Number(count));
            case ("reverse",[var text]):return Result("Reverse",PgType.Text,Text(text));
            case ("split_part",[var text,var separator,var count]):return Result("SplitPart",PgType.Text,Text(text),Text(separator),Number(count));
            case ("starts_with",[var text,var part]):return Result("StartsWith",PgType.Bool,Text(text),Text(part));
            // どの型でも受け取り、画面に出すときの文字にしてからつなぐ。boolean は t か f になる。
            case ("concat",{Length:>0}) when !values.Any(static value=>value.Type.Name=="bool"):return Result("Concat",PgType.Text,[..values.Select(Shown)]);
            case ("concat_ws",[var separator,..{Length:>0} rest]) when !rest.Any(static value=>value.Type.Name=="bool"):return Result("ConcatWithSeparator",PgType.Text,[Text(separator),..rest.Select(Shown)]);
            default:return null;
        }

        string Side()=>name switch{"btrim"=>"Trim","ltrim"=>"TrimStart",_=>"TrimEnd"};
        // character は、つなぐときだけ後ろの空白が残る。
        object Shown(PgValue value)=>value.Type.Name=="bpchar"?value.Expression:this.Cast(value,PgType.Text,location).Expression;
    }

    // ---- 日付と時刻 ----
    private PgValue? Times(string name,PgValue[] values,int location){
        if(name is not("extract" or "date_part" or "date_trunc")){return null;}
        if(values is not [{Literal:{} written},var date]){throw this.Unsupported(location,$"{name} のこの呼び方は、変換できません。");}
        var field=written.ToLowerInvariant() switch{"years"=>"year","months"=>"month","days"=>"day","hours"=>"hour","minutes"=>"minute","seconds"=>"second",var other=>other};
        if(date.Type.Name is not("date" or "timestamp")){throw this.Unsupported(location,$"{date.Type} の {name} は、元の DB の時刻の設定で変わるか、対応する計算が無いため、変換できません。");}
        if(name=="date_trunc"){
            if(date.Type.Name!="timestamp"||field is not("year" or "quarter" or "month" or "week" or "day" or "hour" or "minute" or "second")){throw this.Unsupported(location,$"date_trunc('{written}', {date.Type}) は、変換できません。");}
            return new(Call("DateTruncate",PgType.Timestamp,date.Expression,field),PgType.Timestamp);
        }
        PgValue part;
        if(field=="second"&&date.Type.Name=="timestamp"){part=new(Call("Seconds",PgType.Numeric(8,6),date.Expression),PgType.Numeric(8,6));}
        else if(field is "year" or "quarter" or "month" or "week" or "day" or "dow" or "doy" or "isodow" or "isoyear" or "decade" or "century"||field is "hour" or "minute"&&date.Type.Name=="timestamp"){
            part=this.Cast(new(Call("DatePart",PgType.Int4,date.Expression,field),PgType.Int4),PgType.Open,location);
        }else{throw this.Unsupported(location,$"{name}('{written}', {date.Type}) は、変換できません。");}
        return name=="extract"?part:this.Cast(part,PgType.Float8,location);
    }
}
