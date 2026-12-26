using System.Globalization;
using System.Text.RegularExpressions;
using Seamless.Database.SqlTranslation;
using Node=PgSqlParser.Node;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

internal sealed partial class PgBinder{
    private const string Functions="global::Seamless.Database.PostgreSql.PostgreSqlFunctions.";
    private static readonly BoundLiteral True=new("(bool?)true",SqlTypeRules.Bit),False=new("(bool?)false",SqlTypeRules.Bit);

    private static BoundCall Call(string name,PgType type,params object[] arguments)=>new(Functions+name,[..arguments.Select(static argument=>argument switch{
        BoundExpression expression=>new BoundArgument(expression,null,null),
        int number=>new(null,number.ToString(CultureInfo.InvariantCulture),null),
        long number=>new(null,number.ToString(CultureInfo.InvariantCulture)+"L",null),
        string text=>new(null,CSharpNames.String(text),null),
        _=>throw new ArgumentException(argument.GetType().Name)
    })],type.Descriptor);

    // ---- 値 ----
    /// <summary>値を1つ読む。</summary>
    internal PgValue Value(Node node,BoundScope? scope)=>this.Nested(()=>{
        switch(node.NodeCase){
            case Node.NodeOneofCase.ColumnRef:return this.Resolve(node.ColumnRef,scope);
            case Node.NodeOneofCase.ParamRef:
                return this.Parameters.TryGetValue("$"+node.ParamRef.Number.ToString(CultureInfo.InvariantCulture),out var parameter)?parameter:throw this.Unsupported(node.ParamRef.Location,"引数の番号が見つかりません。");
            case Node.NodeOneofCase.AConst:return this.Constant(node.AConst);
            case Node.NodeOneofCase.TypeCast:return this.Cast(this.Value(node.TypeCast.Arg,scope),this.TypeOf(node.TypeCast.TypeName),node.TypeCast.Location,true);
            case Node.NodeOneofCase.CollateClause:{
                var collate=node.CollateClause;
                var value=this.Known(this.Value(collate.Arg,scope));
                if(!value.Type.IsText||collate.Collname is not [..,{String.Sval:"C"}]){throw this.Unsupported(collate.Location,"COLLATE \"C\" のほかの照合順序は、同じ順にできません。");}
                return value with{ByteOrder=true};
            }
            case Node.NodeOneofCase.CaseExpr:return this.Case(node.CaseExpr,scope);
            case Node.NodeOneofCase.CoalesceExpr:{
                var values=this.Common([..node.CoalesceExpr.Args.Select(argument=>this.Value(argument,scope))],node.CoalesceExpr.Location,out var type);
                return new(values.Length==1?values[0]:new BoundCoalesce(values,type.Descriptor),type);
            }
            case Node.NodeOneofCase.MinMaxExpr:{
                var extreme=node.MinMaxExpr;
                var values=this.Common([..extreme.Args.Select(argument=>this.Value(argument,scope))],extreme.Location,out var type);
                if(!IsOrdered(type)){throw this.Unsupported(extreme.Location,$"{type} の GREATEST と LEAST は、同じ順で比べられません。");}
                return new(values.Aggregate((left,right)=>Call(extreme.Op==Pg.MinMaxOp.IsGreatest?"Greatest":"Least",type,left,right)),type);
            }
            case Node.NodeOneofCase.AExpr when node.AExpr.Kind==Pg.A_Expr_Kind.AexprNullif:{
                var left=this.Known(this.Value(node.AExpr.Lexpr,scope));
                var equal=this.Compare("=",left,this.Value(node.AExpr.Rexpr,scope),node.AExpr.Location);
                return left with{Expression=new BoundCase([(equal,new BoundLiteral($"({SqlTypeRules.ClrType(left.Type.Descriptor)})null",left.Type.Descriptor))],left.Expression,left.Type.Descriptor),Literal=null};
            }
            case Node.NodeOneofCase.AExpr when node.AExpr.Kind==Pg.A_Expr_Kind.AexprOp&&!IsPredicate(node.AExpr):return this.Operator(node.AExpr,scope);
            case Node.NodeOneofCase.FuncCall:return this.Function(node.FuncCall,scope);
            case Node.NodeOneofCase.GroupingFunc:return this.Grouping(node.GroupingFunc,scope);
            case Node.NodeOneofCase.SqlvalueFunction when this.Clock is not null&&node.SqlvalueFunction is{Typmod:-1} clock&&this.Moment(clock.Op) is{} moment:return moment;
            case Node.NodeOneofCase.SqlvalueFunction:throw this.Unsupported(node.SqlvalueFunction.Location,"今の日時や利用者の名前を返す式は、元の DB の時刻の設定で変わるため、変換できません。");
            case Node.NodeOneofCase.SubLink when node.SubLink.SubLinkType==Pg.SubLinkType.ExprSublink:{
                var query=this.Simple(this.Bind(node.SubLink.Subselect.SelectStmt,scope));
                if(this.types[query] is not [var type]){throw this.Unsupported(node.SubLink.Location,"列が1つでない副問い合わせは、値にできません。");}
                // NULL とだけ書いた副問い合わせは、値の型を C# が決められない。FROM が無ければ、NULL そのもの。
                if(query.SelectItems[0].Expression is BoundLiteral{Code:var code} nothing&&code.EndsWith(")null",StringComparison.Ordinal)){
                    return query is{From:BoundUnitFrom,Where:null}?new(nothing,type):throw this.Unsupported(node.SubLink.Location,"NULL だけを返す副問い合わせは、変換できません。");
                }
                return new(new BoundScalarSubquery(query,type.Descriptor),type);
            }
            case Node.NodeOneofCase.AExpr or Node.NodeOneofCase.BoolExpr or Node.NodeOneofCase.NullTest or Node.NodeOneofCase.BooleanTest or Node.NodeOneofCase.SubLink:{
                // 条件を値として使う。真でも偽でもなければ NULL になる。
                var condition=this.Condition(node,scope);
                return new(new BoundCase([(condition,True),(new BoundNot(condition),False)],new BoundLiteral("(bool?)null",SqlTypeRules.Bit),SqlTypeRules.Bit),PgType.Bool);
            }
            default:throw this.Unsupported(-1,$"{node.NodeCase} の形の式は、変換できません。");
        }
    });
    // 取引の始まりの日時。時差の無い型の答えは、サーバーの時差で決まる。
    private PgValue? Moment(Pg.SQLValueFunctionOp operation){
        PgValue now=new(new BoundLiteral($"(global::System.DateTimeOffset?){this.Clock}",PgType.TimestampTz.Descriptor),PgType.TimestampTz,Clock:this.Clock);
        return operation switch{
            Pg.SQLValueFunctionOp.SvfopCurrentTimestamp=>now,
            Pg.SQLValueFunctionOp.SvfopLocaltimestamp=>this.Cast(now,PgType.Timestamp,-1),
            Pg.SQLValueFunctionOp.SvfopCurrentDate=>this.Cast(now,PgType.Date,-1),
            _=>null
        };
    }
    // 型の決まらない定数は、文字にする。
    private PgValue Known(PgValue value)=>value.Type.IsUnknown?this.Cast(value,PgType.Text,-1):value;
    private PgValue Constant(Pg.A_Const constant){
        switch(constant.ValCase){
            case Pg.A_Const.ValOneofCase.Ival:return Whole(constant.Ival.Ival,PgType.Int4);
            case Pg.A_Const.ValOneofCase.Fval:{
                var text=constant.Fval.Fval;
                if(long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var large)){return Whole(large,PgType.Int8);}
                return this.Parse(text,PgType.Open,constant.Location);
            }
            case Pg.A_Const.ValOneofCase.Boolval:return new(constant.Boolval.Boolval?True:False,PgType.Bool);
            case Pg.A_Const.ValOneofCase.Sval:return new(new BoundLiteral(CSharpNames.String(constant.Sval.Sval),SqlTypeRules.NVarChar(-1,PostgreSqlTypes.TextCollation)),PgType.Unknown,constant.Sval.Sval);
            case Pg.A_Const.ValOneofCase.Bsval:throw this.Unsupported(constant.Location,"ビット列は、変換できません。");
            default:return new(new BoundLiteral("null",SqlTypeRules.Null),PgType.Unknown);
        }
    }
    private static PgValue Whole(long value,PgType type){
        var text=value.ToString(CultureInfo.InvariantCulture);
        // long の一番小さい値は、符号の無い数としては書けない。
        var code=value==long.MinValue?"long.MinValue":type.Name=="int8"?text+"L":text;
        return new(new BoundLiteral($"({SqlTypeRules.ClrType(type.Descriptor)})({code})",type.Descriptor),type,text);
    }
    private PgValue Case(Pg.CaseExpr expression,BoundScope? scope){
        var tested=expression.Arg is{} argument?this.Known(this.Value(argument,scope)):null;
        var conditions=new List<BoundExpression>();
        var results=new List<PgValue>();
        foreach(var node in expression.Args){
            var branch=node.CaseWhen;
            conditions.Add(tested is null?this.Condition(branch.Expr,scope):this.Compare("=",tested,this.Value(branch.Expr,scope),branch.Location));
            results.Add(this.Value(branch.Result,scope));
        }
        results.Add(expression.Defresult is{} other?this.Value(other,scope):new(new BoundLiteral("null",SqlTypeRules.Null),PgType.Unknown));
        var values=this.Common([..results],expression.Location,out var type);
        return new(new BoundCase([..conditions.Zip(values)],values[^1],type.Descriptor),type);
    }

    // ---- 型 ----
    internal PgType TypeOf(Pg.TypeName name){
        string[] parts=[..name.Names.Select(static part=>part.String.Sval)];
        if(name.ArrayBounds.Count>0||name.Setof||name.PctType||parts.Length>1&&parts[0]!="pg_catalog"){throw this.Unsupported(name.Location,$"型 {string.Join(".",parts)}{(name.ArrayBounds.Count>0?"[]":"")} は、変換できません。");}
        int[] modifiers=[..name.Typmods.Select(node=>node.AConst?.Ival is{} number?number.Ival:throw this.Unsupported(name.Location,"型の長さか桁を読めません。"))];
        switch(parts[^1],modifiers){
            case ("bool" or "int2" or "int4" or "int8" or "float4" or "float8" or "text" or "date" or "uuid" or "bytea",[]):return new(parts[^1]);
            // 小数の秒は6桁が上限。それより少ない指定は、丸め方をまだ作っていない。
            case ("time" or "timestamp" or "timestamptz",[] or [6]):return new(parts[^1]);
            case ("numeric",[]):return PgType.Open;
            case ("numeric",[var precision]) when precision<=28:return PgType.Numeric(precision,0);
            case ("numeric",[var precision,var scale]) when precision<=28&&scale>=0&&scale<=precision:return PgType.Numeric(precision,scale);
            case ("varchar",[]):return new("varchar");
            case ("varchar",[var length]):return new("varchar",length);
            case ("bpchar",[]):return new("bpchar");
            case ("bpchar",[var length]) when length<=4000:return new("bpchar",length);
            default:throw this.Unsupported(name.Location,$"型 {parts[^1]}{(modifiers.Length==0?"":"("+string.Join(",",modifiers)+")")} は、変換できません。");
        }
    }
    // 2つの型を、どちらの値も入る型へそろえる。
    private PgType Common(PgType left,PgType right,int location){
        if(left.IsUnknown){return right;}
        if(right.IsUnknown||left==right){return left;}
        if(left.IsNumber&&right.IsNumber){
            if(left.IsNumeric&&right.IsInteger){return Widest(left,right.AsNumeric());}
            if(right.IsNumeric&&left.IsInteger){return Widest(left.AsNumeric(),right);}
            if(left.IsNumeric&&right.IsNumeric){return Widest(left,right);}
            // 片方だけが real のときも、整数や numeric との計算は double precision で行われる。
            return left.Rank>right.Rank?left:right;
        }
        if(left.IsText&&right.IsText){return left.Name==right.Name?new(left.Name):PgType.Text;}
        if(left.Name=="date"&&right.Name=="timestamp"||left.Name=="timestamp"&&right.Name=="date"){return PgType.Timestamp;}
        throw this.Unsupported(location,$"{left} と {right} を、同じ型にそろえられません。");

        static PgType Widest(PgType a,PgType b)=>a.Scale<0||b.Scale<0?PgType.Open:PgType.Numeric(Math.Max(a.Precision-a.Scale,b.Precision-b.Scale)+Math.Max(a.Scale,b.Scale),Math.Max(a.Scale,b.Scale)) with{Varies=a.Varies||b.Varies||a.Scale!=b.Scale};
    }
    private BoundExpression[] Common(PgValue[] values,int location,out PgType type){
        var common=values.Select(static value=>value.Type).Aggregate((left,right)=>this.Common(left,right,location));
        if(common.IsUnknown){common=PgType.Text;}
        type=common;
        return [..values.Select(value=>this.Cast(value,common,location).Expression)];
    }
    /// <summary>値を別の型にする。</summary>
    /// <param name="written">SQL に書いてある変換か。長さの決まった文字へは、書いてあるときだけ切り詰める。</param>
    internal PgValue Cast(PgValue value,PgType target,int location,bool written=false){
        var source=value.Type;
        if(source.IsUnknown){
            return value.Literal is{} text?this.Parse(text,target,location):new(new BoundLiteral($"({SqlTypeRules.ClrType(target.Descriptor)})null",target.Descriptor),target);
        }
        if(source==target){return value;}
        var expression=value.Expression;
        if(target.IsText){
            if(source.IsText){
                // character の後ろの空白は、ほかの文字の型にすると消える。
                var plain=source.Name=="bpchar"&&target.Name!="bpchar"?Call("TrimEnd",PgType.Text,expression," "):expression;
                if(target.Length>0&&(source.Length<0||source.Length>target.Length)){
                    if(!written&&!this.ChecksLength){throw this.Unsupported(location,$"{source} を {target} へ入れると、長い文字がエラーになります。");}
                    plain=Call(written?"Left":"Fit",target,plain,target.Length);
                }
                // character は、決まった長さまで空白で埋める。
                if(target is{Name:"bpchar",Length:>0}&&source.Length!=target.Length){plain=Call("PadRight",target,plain,target.Length," ");}
                return new(new BoundConvert(plain,target.Descriptor,-1),target,value.Literal is{} constant&&target.Name=="text"&&source.Name!="bpchar"?constant:null,value.ByteOrder);
            }
            var converted=source.Name switch{
                "int2" or "int4" or "int8"=>new BoundConvert(expression,SqlTypeRules.NVarChar(-1,PostgreSqlTypes.TextCollation),0),
                "numeric" when source is{Scale:>=0,Varies:false}=>Call("ToText",PgType.Text,expression,source.Scale),
                "bool"=>(BoundExpression)Call("ToText",PgType.Text,expression),
                "uuid"=>throw this.Unsupported(location,"uuid を文字にする変換は、できません。"),
                "numeric"=>throw this.Unsupported(location,"小数の桁が値ごとに変わる numeric は、同じ文字にできません。"),
                _=>throw this.Unsupported(location,$"{source} を文字にすると、元の DB の表示の設定で変わるため、変換できません。")
            };
            return this.Cast(new(converted,PgType.Text),target,location,written);
        }
        if(target.IsInteger){
            var (minimum,maximum)=target.Name switch{"int2"=>((long)short.MinValue,(long)short.MaxValue),"int4"=>(int.MinValue,int.MaxValue),_=>(long.MinValue,long.MaxValue)};
            if(source.IsInteger){return new(new BoundConvert(expression,target.Descriptor,0),target,value.Literal);}
            // どちらも、切り捨てではなく丸める。numeric は四捨五入、浮動小数は偶数への丸め。
            if(source.IsNumeric){return new(new BoundConvert(source.Scale==0?expression:Call("Round",source,expression,0),target.Descriptor,0),target);}
            if(source.IsFloat){return this.Cast(new(Call("ToInteger",PgType.Int8,expression,minimum,maximum),PgType.Int8),target,location);}
            if(source.Name=="bool"&&target.Name=="int4"&&written){return new(new BoundConvert(expression,target.Descriptor,0),target);}
        }
        if(target.IsNumeric&&source.IsNumber){
            if(source.IsFloat){throw this.Unsupported(location,$"{source} を numeric にする変換は、できません。");}
            var number=source.AsNumeric();
            var exact=source.IsNumeric?expression:new BoundConvert(expression,number.Descriptor,0);
            // 桁の指定が無い変換は、値も桁も変えない。
            if(target.Scale<0){return new(exact,number,value.Literal);}
            if(number.Scale>=0&&number.Scale<=target.Scale&&number.Precision-number.Scale<=target.Precision-target.Scale){return new(new BoundConvert(exact,target.Descriptor,-1),target);}
            return new(Call("ToNumeric",target,exact,target.Precision,target.Scale),target);
        }
        if(target.IsFloat&&source.IsNumber){
            if(source.IsInteger){return new(new BoundConvert(expression,target.Descriptor,0),target);}
            if(source.IsNumeric){return new(Call(target.Name=="float4"?"ToSingle":"ToDouble",target,expression),target);}
            return new(target.Name=="float4"?Call("ToSingle",target,expression):new BoundConvert(expression,target.Descriptor,0),target);
        }
        if(target.Name=="bool"&&source.Name=="int4"&&written){return new(new BoundConvert(expression,target.Descriptor,0),target);}
        if(value.Clock is{} clock&&target.Name is "timestamp" or "date"){
            return new(new BoundLiteral($"(global::System.DateTime?){clock}.LocalDateTime{(target.Name=="date"?".Date":"")}",target.Descriptor),target);
        }
        if(target.Name=="timestamp"&&source.Name=="date"||target.Name=="date"&&source.Name=="timestamp"){return new(new BoundConvert(expression,target.Descriptor,0),target);}
        throw this.Unsupported(location,$"{source} から {target} への変換は、できません。");
    }
    [GeneratedRegex(@"\A(?<sign>-?)(?<whole>[0-9]*)(?:\.(?<part>[0-9]*))?\z",RegexOptions.CultureInvariant)]private static partial Regex Decimal();
    // 定数の文字を、その型の値として読む。どの設定でも同じ値になる書き方だけを通す。
    private PgValue Parse(string text,PgType type,int location){
        var culture=CultureInfo.InvariantCulture;
        if(type.IsText){
            PgValue literal=new(new BoundLiteral(CSharpNames.String(text),PgType.Text.Descriptor),PgType.Text,text);
            return this.Cast(literal,type,location,true) with{Literal=type.Name=="text"||type is{Name:"varchar",Length:<0}?text:null};
        }
        switch(type.Name){
            case "int2" when short.TryParse(text,NumberStyles.AllowLeadingSign,culture,out var small):return Whole(small,type);
            case "int4" when int.TryParse(text,NumberStyles.AllowLeadingSign,culture,out var number):return Whole(number,type);
            case "int8" when long.TryParse(text,NumberStyles.AllowLeadingSign,culture,out var large):return Whole(large,type);
            case "numeric" when Decimal().Match(text) is{Success:true} match&&match.Groups["whole"].Length+match.Groups["part"].Length is>0 and<=28:{
                var scale=match.Groups["part"].Length;
                var whole=match.Groups["whole"].Value.TrimStart('0');
                PgValue value=new(new BoundLiteral($"(decimal?)({text.TrimEnd('.')}m)",PgType.Numeric(whole.Length+scale,scale).Descriptor),PgType.Numeric(whole.Length+scale,scale),scale==0?text.TrimEnd('.'):null);
                return type.Scale<0?value:this.Cast(value,type,location,true);
            }
            case "float4" when float.TryParse(text,NumberStyles.Float,culture,out var single)&&float.IsFinite(single):
                return new(new BoundLiteral($"(float?)({single.ToString("R",culture)}f)",type.Descriptor),type);
            case "float8" when double.TryParse(text,NumberStyles.Float,culture,out var number)&&double.IsFinite(number):
                return new(new BoundLiteral($"(double?)({number.ToString("R",culture)}d)",type.Descriptor),type);
            case "bool" when text is "true" or "t" or "false" or "f":return new(text[0]=='t'?True:False,type);
            case "uuid" when Guid.TryParseExact(text,"D",out var id):return new(new BoundLiteral($"(global::System.Guid?)new global::System.Guid({CSharpNames.String(id.ToString("D"))})",type.Descriptor),type);
            case "date" when DateTime.TryParseExact(text,"yyyy-MM-dd",culture,DateTimeStyles.None,out var date):return Moment(date);
            case "timestamp" when DateTime.TryParseExact(text,["yyyy-MM-dd","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm:ss.FFFFFF"],culture,DateTimeStyles.None,out var time):return Moment(time);
            case "timestamptz" when DateTimeOffset.TryParseExact(text,["yyyy-MM-dd HH:mm:sszz","yyyy-MM-dd HH:mm:ss.FFFFFFzz","yyyy-MM-dd HH:mm:sszzz","yyyy-MM-dd HH:mm:ss.FFFFFFzzz"],culture,DateTimeStyles.None,out var moment):
                return new(new BoundLiteral(string.Create(culture,$"(global::System.DateTimeOffset?)new global::System.DateTimeOffset({moment.UtcTicks}L,global::System.TimeSpan.Zero)"),type.Descriptor),type);
            case "time" when TimeOnly.TryParseExact(text,["HH:mm:ss","HH:mm:ss.FFFFFF"],culture,DateTimeStyles.None,out var clock):
                return new(new BoundLiteral(string.Create(culture,$"(global::System.TimeOnly?)new global::System.TimeOnly({clock.Ticks}L)"),type.Descriptor),type);
        }
        throw this.Unsupported(location,$"定数 '{text}' を {type} の値として読めません。");

        PgValue Moment(DateTime value)=>new(new BoundLiteral(string.Create(culture,$"(global::System.DateTime?)new global::System.DateTime({value.Ticks}L)"),type.Descriptor),type);
    }

    // ---- 計算 ----
    private static string OperatorName(Pg.A_Expr expression)=>expression.Name is [{String:{} name}]?name.Sval:string.Join(".",expression.Name.Select(static part=>part.String?.Sval));
    private static bool IsPredicate(Pg.A_Expr expression)=>OperatorName(expression) is "=" or "<>" or "!=" or "<" or "<=" or ">" or ">=" or "~~" or "!~~" or "~~*" or "!~~*" or "~" or "~*" or "!~" or "!~*";
    private PgValue Operator(Pg.A_Expr expression,BoundScope? scope){
        var name=OperatorName(expression);
        var right=this.Value(expression.Rexpr,scope);
        if(expression.Lexpr is null){
            if(right.Type.IsNumber&&name=="+"){return right;}
            if(right.Type.IsNumber&&name=="-"){return this.Negate(right);}
            throw this.Unsupported(expression.Location,$"演算子 {name} は、変換できません。");
        }
        return this.Arithmetic(name,this.Value(expression.Lexpr,scope),right,expression.Location);
    }
    private PgValue Negate(PgValue value){
        // 定数は、符号の付いた定数にする。一番小さい整数は、そうしないと書けない。
        if(value is{Literal:{} text,Type.IsInteger:true}&&long.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var number)&&number>0){
            // 2147483648 は bigint だが、- を付けても bigint のまま。PostgreSQL も同じ。
            return Whole(-number,value.Type);
        }
        if(value.Type.IsNumeric){return new(Call("Negate",value.Type,value.Expression),value.Type);}
        if(value.Type.IsFloat){return this.Arithmetic("*",value,new(new BoundLiteral(value.Type.Name=="float4"?"(float?)(-1f)":"(double?)(-1d)",value.Type.Descriptor),value.Type),-1);}
        return this.Arithmetic("-",Whole(0,value.Type),value,-1);
    }
    private PgValue Arithmetic(string name,PgValue left,PgValue right,int location){
        if(name=="||"){
            if(!left.Type.IsText&&!left.Type.IsUnknown&&!right.Type.IsText&&!right.Type.IsUnknown){throw this.Unsupported(location,$"{left.Type} と {right.Type} の || は、変換できません。");}
            return new(new BoundConcat(this.Cast(left,PgType.Text,location).Expression,this.Cast(right,PgType.Text,location).Expression,PgType.Text.Descriptor),PgType.Text);
        }
        if(left.Type.IsUnknown){left=this.Cast(left,right.Type,location);}
        if(right.Type.IsUnknown){right=this.Cast(right,left.Type.Name is "date"?throw this.Unsupported(location,"日付と、型の無い定数の計算は、変換できません。"):left.Type,location);}
        if(left.Type.Name=="date"||right.Type.Name=="date"){
            if(name=="-"&&left.Type==right.Type){return new(Call("DaysBetween",PgType.Int4,left.Expression,right.Expression),PgType.Int4);}
            if(name=="+"&&right.Type.Name=="date"){(left,right)=(right,left);}
            if(name is "+" or "-"&&right.Type.Name is "int2" or "int4"){
                var days=this.Cast(right,PgType.Int4,location);
                return new(Call("AddDays",PgType.Date,left.Expression,(name=="-"?this.Negate(days):days).Expression),PgType.Date);
            }
        }
        if(name is not("+" or "-" or "*" or "/" or "%")||!left.Type.IsNumber||!right.Type.IsNumber){throw this.Unsupported(location,$"{left.Type} と {right.Type} の演算子 {name} は、変換できません。");}
        if(left.Type.IsFloat||right.Type.IsFloat){
            if(name=="%"){throw this.Unsupported(location,"浮動小数の余りは、変換できません。");}
            // real どうしのほかは、double precision で計算される。
            var floating=left.Type.Name=="float4"&&right.Type.Name=="float4"?PgType.Float4:PgType.Float8;
            return new(Call(name switch{"+"=>"Add","-"=>"Subtract","*"=>"Multiply",_=>"Divide"},floating,this.Cast(left,floating,location).Expression,this.Cast(right,floating,location).Expression),floating);
        }
        if(left.Type.IsInteger&&right.Type.IsInteger){
            var type=left.Type.Rank>right.Type.Rank?left.Type:right.Type;
            // smallint は integer で計算してから、範囲を確かめる。
            var wide=type.Name=="int2"?PgType.Int4:type;
            var (a,b)=(this.Cast(left,wide,location).Expression,this.Cast(right,wide,location).Expression);
            PgValue value=new(name=="%"&&right.Literal is null or "0" or "-1"?Call("Modulo",wide,a,b):new BoundArithmetic(name[0],a,b,wide.Descriptor),wide);
            return this.Cast(value,type,location);
        }
        {
            var (x,y)=(this.Cast(left,PgType.Open,location),this.Cast(right,PgType.Open,location));
            var (a,b)=(x.Type,y.Type);
            var known=a.Scale>=0&&b.Scale>=0;
            if(name=="/"){
                if(!known){throw this.Unsupported(location,"割り算や平均の結果をさらに割る計算は、答えの桁を同じにできません。先に ::numeric(p,s) か round で桁を決めると、変換できます。");}
                if(a.AffectsQuotient(b)){throw this.Unsupported(location,"小数の桁の違う numeric を混ぜた大きな数の割り算は、答えの桁を同じにできません。先に ::numeric(p,s) で桁を決めると、変換できます。");}
                return new(Call("Divide",PgType.Open,x.Expression,y.Expression,a.Scale,b.Scale),PgType.Open);
            }
            var type=!known?PgType.Open:name switch{
                "*"=>PgType.Numeric(a.Precision+b.Precision,a.Scale+b.Scale),
                "%"=>PgType.Numeric(Math.Max(a.Precision-a.Scale,b.Precision-b.Scale)+Math.Max(a.Scale,b.Scale),Math.Max(a.Scale,b.Scale)),
                _=>PgType.Numeric(Math.Max(a.Precision-a.Scale,b.Precision-b.Scale)+Math.Max(a.Scale,b.Scale)+1,Math.Max(a.Scale,b.Scale))
            };
            if(known){type=type with{Varies=a.Varies||b.Varies};}
            if(name=="%"&&!type.FitsDecimal){throw this.Unsupported(location,"桁の多い numeric の余りは、変換できません。");}
            return new(type.FitsDecimal?new BoundArithmetic(name[0],x.Expression,y.Expression,type.Descriptor)
                :Call(name switch{"+"=>"Add","-"=>"Subtract",_=>"Multiply"},type,x.Expression,y.Expression),type);
        }
    }

    // ---- 条件 ----
    /// <summary>条件を読む。</summary>
    internal BoundExpression Condition(Node node,BoundScope? scope)=>this.Nested(()=>{
        switch(node.NodeCase){
            case Node.NodeOneofCase.BoolExpr:{
                var expression=node.BoolExpr;
                if(expression.Boolop==Pg.BoolExprType.NotExpr){return new BoundNot(this.Condition(expression.Args[0],scope));}
                return expression.Args.Select(argument=>this.Condition(argument,scope)).Aggregate((left,right)=>new BoundLogical(expression.Boolop==Pg.BoolExprType.AndExpr?'&':'|',left,right));
            }
            case Node.NodeOneofCase.NullTest:{
                var test=node.NullTest;
                // (a,b) IS NULL は全部が NULL、IS NOT NULL は全部が NULL でないとき。
                if(test.Arg.RowExpr is{Args.Count:>0} row){
                    return row.Args.Select(item=>(BoundExpression)new BoundIsNull(this.Known(this.Value(item,scope)).Expression,test.Nulltesttype==Pg.NullTestType.IsNotNull)).Aggregate(static (left,right)=>new BoundLogical('&',left,right));
                }
                if(test.Argisrow){throw this.Unsupported(test.Location,"行の全体の IS NULL は、変換できません。");}
                return new BoundIsNull(this.Known(this.Value(test.Arg,scope)).Expression,test.Nulltesttype==Pg.NullTestType.IsNotNull);
            }
            case Node.NodeOneofCase.BooleanTest:{
                var test=node.BooleanTest;
                var condition=this.Condition(test.Arg,scope);
                var (value,negated)=test.Booltesttype switch{
                    Pg.BoolTestType.IsTrue=>(Definite((condition,True),False),false),
                    Pg.BoolTestType.IsNotTrue=>(Definite((condition,True),False),true),
                    Pg.BoolTestType.IsFalse=>(Definite((new BoundNot(condition),True),False),false),
                    Pg.BoolTestType.IsNotFalse=>(Definite((new BoundNot(condition),True),False),true),
                    Pg.BoolTestType.IsUnknown=>(Unknown(),false),
                    _=>(Unknown(),true)
                };
                return new BoundComparison(negated?"NotEqual":"Equal",value,True,null);

                static BoundCase Definite((BoundExpression,BoundExpression) branch,BoundExpression other)=>new([branch],other,SqlTypeRules.Bit);
                BoundCase Unknown()=>new([(condition,False),(new BoundNot(condition),False)],True,SqlTypeRules.Bit);
            }
            case Node.NodeOneofCase.SubLink when node.SubLink.SubLinkType!=Pg.SubLinkType.ExprSublink:return this.Subquery(node.SubLink,scope);
            case Node.NodeOneofCase.AExpr when node.AExpr.Kind!=Pg.A_Expr_Kind.AexprNullif&&(node.AExpr.Kind!=Pg.A_Expr_Kind.AexprOp||IsPredicate(node.AExpr)):return this.Comparison(node.AExpr,scope);
            default:{
                var value=this.Value(node,scope);
                if(value.Type.IsUnknown){value=this.Cast(value,PgType.Bool,-1);}
                if(value.Type.Name!="bool"){throw this.Unsupported(-1,$"{value.Type} の値を、条件にはできません。");}
                return new BoundComparison("Equal",value.Expression,True,null);
            }
        }
    });
    private BoundExpression Comparison(Pg.A_Expr expression,BoundScope? scope){
        var name=OperatorName(expression);
        switch(expression.Kind){
            case Pg.A_Expr_Kind.AexprOp when expression is{Lexpr.RowExpr:{} left,Rexpr.RowExpr:{} right}:return this.CompareRows(name,Items(left),Items(right),expression.Location);
            case Pg.A_Expr_Kind.AexprIn when expression.Lexpr.RowExpr is{} left&&expression.Rexpr.List.Items.All(static item=>item.RowExpr is not null):{
                var values=Items(left);
                return expression.Rexpr.List.Items.Select(item=>this.CompareRows(name,values,Items(item.RowExpr),expression.Location)).Aggregate((x,y)=>new BoundLogical(name=="="?'|':'&',x,y));
            }
            case Pg.A_Expr_Kind.AexprOp or Pg.A_Expr_Kind.AexprLike:return this.Predicate(name,this.Value(expression.Lexpr,scope),this.Value(expression.Rexpr,scope),expression.Location);
            case Pg.A_Expr_Kind.AexprDistinct or Pg.A_Expr_Kind.AexprNotDistinct:{
                var left=this.Value(expression.Lexpr,scope);
                var right=this.Value(expression.Rexpr,scope);
                var different=this.Compare("<>",left,right,expression.Location);
                var (a,b)=(this.Known(left).Expression,this.Known(right).Expression);
                BoundExpression result=new BoundLogical('|',new BoundLogical('|',new BoundLogical('&',new BoundIsNull(a,true),new BoundIsNull(b,false)),new BoundLogical('&',new BoundIsNull(a,false),new BoundIsNull(b,true))),
                    new BoundLogical('&',new BoundLogical('&',new BoundIsNull(a,true),new BoundIsNull(b,true)),different));
                return expression.Kind==Pg.A_Expr_Kind.AexprDistinct?result:new BoundNot(result);
            }
            case Pg.A_Expr_Kind.AexprIn:return this.Any(name=="="?"=":"<>",name!="=",this.Value(expression.Lexpr,scope),[..expression.Rexpr.List.Items.Select(item=>this.Value(item,scope))],expression.Location);
            case Pg.A_Expr_Kind.AexprOpAny or Pg.A_Expr_Kind.AexprOpAll:return this.Any(name,expression.Kind==Pg.A_Expr_Kind.AexprOpAll,this.Value(expression.Lexpr,scope),this.Items(expression.Rexpr,scope,expression.Location),expression.Location);
            case Pg.A_Expr_Kind.AexprBetween or Pg.A_Expr_Kind.AexprNotBetween:{
                var value=this.Value(expression.Lexpr,scope);
                var bounds=expression.Rexpr.List.Items;
                var between=new BoundLogical('&',this.Compare(">=",value,this.Value(bounds[0],scope),expression.Location),this.Compare("<=",value,this.Value(bounds[1],scope),expression.Location));
                return expression.Kind==Pg.A_Expr_Kind.AexprBetween?between:new BoundNot(between);
            }
            default:throw this.Unsupported(expression.Location,"この比べ方は、変換できません。");
        }

        PgValue[] Items(Pg.RowExpr row)=>[..row.Args.Select(item=>this.Value(item,scope))];
    }
    // (a,b) どうしの比べ方。大小は、前の値から順に比べ、違いが見つかった所で決まる。
    private BoundExpression CompareRows(string name,PgValue[] left,PgValue[] right,int location){
        if(left.Length!=right.Length||left.Length==0){throw this.Unsupported(location,"並べた値の数が違います。");}
        if(name is "=" or "<>" or "!="){return left.Zip(right,(a,b)=>this.Compare(name,a,b,location)).Aggregate((x,y)=>new BoundLogical(name=="="?'&':'|',x,y));}
        if(name is not("<" or "<=" or ">" or ">=")){throw this.Unsupported(location,$"演算子 {name} で、並べた値を比べることはできません。");}
        var result=this.Compare(name,left[^1],right[^1],location);
        for(var index=left.Length-2;index>=0;index--){
            result=new BoundLogical('|',this.Compare(name[..1],left[index],right[index],location),new BoundLogical('&',this.Compare("=",left[index],right[index],location),result));
        }
        return result;
    }
    // ARRAY[…] の中身。配列の全体に付けた型の変換は、中身の1つずつに付ける。
    private PgValue[] Items(Node node,BoundScope? scope,int location){
        if(node.AArrayExpr is{} array){return [..array.Elements.Select(item=>this.Value(item,scope))];}
        if(node.TypeCast is{} cast&&cast.TypeName.ArrayBounds.Count==1){
            var element=cast.TypeName.Clone();
            element.ArrayBounds.Clear();
            var type=this.TypeOf(element);
            return [..this.Items(cast.Arg,scope,location).Select(item=>this.Cast(item,type,location,true))];
        }
        throw this.Unsupported(location,"配列の値との比べ方は、ARRAY[…] と書いた物だけを変換できます。");
    }
    private BoundExpression Any(string name,bool all,PgValue value,PgValue[] items,int location){
        // 空の並びでは、ANY は偽、ALL は真になる。
        if(items.Length==0){return new BoundComparison(all?"Equal":"NotEqual",True,True,null);}
        return items.Select(item=>this.Predicate(name,value,item,location)).Aggregate((left,right)=>new BoundLogical(all?'&':'|',left,right));
    }
    private BoundExpression Predicate(string name,PgValue left,PgValue right,int location){
        if(name is not("~~" or "!~~")){return this.Compare(name,left,right,location);}
        if(left.Type.Name=="bpchar"){throw this.Unsupported(location,"character の LIKE は、後ろの空白の扱いが変わるため、変換できません。");}
        var value=this.Cast(left,PgType.Text,location);
        var pattern=this.Cast(right,PgType.Text,location);
        // 比べるのは、どの製品も同じ部品。[ だけは、元の DB ではただの文字なので、文字の集まりの始まりにならないように直す。
        BoundExpression form=pattern.Expression;
        var escape="\\";
        if(pattern.Literal is{} text){
            if(!text.Contains('\\')){escape=null;}
            form=new BoundLiteral(CSharpNames.String(escape is null?text.Replace("[","[[]",StringComparison.Ordinal):PostgreSqlFunctions.LikePattern(text)!),PgType.Text.Descriptor);
        }else if(!SqlTypeRules.IsNull(pattern.Expression.Type)){form=Call("LikePattern",PgType.Text,form);}
        return new BoundLike(value.Expression,form,escape,PostgreSqlTypes.TextCollation,name=="!~~");
    }
    private BoundExpression Compare(string name,PgValue left,PgValue right,int location){
        var operation=name switch{"="=>"Equal","<>" or "!="=>"NotEqual","<"=>"Less","<="=>"LessOrEqual",">"=>"Greater",">="=>"GreaterOrEqual",
            "~~*" or "!~~*"=>throw this.Unsupported(location,"大文字と小文字を区別しない ILIKE は、元の DB の言語の設定で変わるため、変換できません。"),
            "~" or "~*" or "!~" or "!~*"=>throw this.Unsupported(location,"正規表現は、書き方の決まりが違うため、変換できません。"),
            _=>throw this.Unsupported(location,$"演算子 {name} は、変換できません。")};
        var type=this.Common(left.Type,right.Type,location);
        if(type.IsUnknown){type=PgType.Text;}
        var equality=operation is "Equal" or "NotEqual";
        // 値を増やさない変換なので、長さは比べ方に関係しない。
        if(type.IsText){type=type.Name=="bpchar"?new("bpchar"):PgType.Text;}
        var (a,b)=(this.Cast(left,type,location).Expression,this.Cast(right,type,location).Expression);
        if(type.Name=="bytea"){throw this.Unsupported(location,"バイト列の比べ方は、変換できません。");}
        if(type.IsText&&!equality){
            if(!left.ByteOrder&&!right.ByteOrder||type.Name=="bpchar"){throw this.Unsupported(location,"文字の大小は、元の DB の言語の設定で変わります。COLLATE \"C\" を付けると、変換できます。");}
            return new BoundComparison(operation,Call("CompareCodePoints",PgType.Int4,a,b),Integer(0),null);
        }
        if(!equality&&!IsOrdered(type)){throw this.Unsupported(location,$"{type} の大小は、同じ順で比べられません。");}
        return new BoundComparison(operation,a,b,type.Descriptor.Collation);
    }

    // ---- 副問い合わせ ----
    private BoundExpression Subquery(Pg.SubLink link,BoundScope? scope){
        var query=this.Bind(link.Subselect.SelectStmt,scope);
        if(link.SubLinkType==Pg.SubLinkType.ExistsSublink){return new BoundExists(this.Simple(query,exists:true),false);}
        var name=link.OperName.Count==0?"=":link.OperName is [{String:{} single}]?single.Sval:"";
        var all=link.SubLinkType==Pg.SubLinkType.AllSublink;
        if(link.SubLinkType is not(Pg.SubLinkType.AnySublink or Pg.SubLinkType.AllSublink)||name!=(all?"<>":"=")||this.types[query].Length!=1||link.Testexpr.RowExpr is not null){
            throw this.Unsupported(link.Location,"この形の副問い合わせは、変換できません。IN、NOT IN、EXISTS と、値を1つ返す物だけを変換できます。");
        }
        var value=this.Known(this.Value(link.Testexpr,scope));
        var type=this.Common(value.Type,this.types[query][0],link.Location);
        if(type.IsText){type=type.Name=="bpchar"?new("bpchar"):PgType.Text;}
        if(type.Name=="bytea"){throw this.Unsupported(link.Location,"バイト列の比べ方は、変換できません。");}
        query=this.Retype(query,[type]);
        return new BoundInSubquery(this.Cast(value,type,link.Location).Expression,this.Simple(query),type.Descriptor.Collation,all);
    }
    // C# を書く部品は、副問い合わせの中の GROUP BY や UNION を見ない。それらは派生表に包む。
    private BoundSelect Simple(BoundQuery query,bool exists=false)=>
        query is BoundSelect{GroupBy.Count:0,Having:null,Distinct:false,Top:null} select&&!(exists&&select.HasAggregates)?select:this.Wrap(query);
}
