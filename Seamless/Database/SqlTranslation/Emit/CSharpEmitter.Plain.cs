using System.Globalization;
using System.Text.RegularExpressions;
using Seamless.Database.SqlServer.Functions;
namespace Seamless.Database.SqlTranslation;
// 値と条件を、人が書くような普通の C# にする部分。
// SQL と C# の違いは、ここで式の形にする。NULL の比較は「選ばれない」になるように、桁あふれはエラーになるように書く。
internal sealed partial class CSharpEmitter{
    // 式の結び付きの強さ。小さいほど強い。
    private const int Primary=0,Unary=1,Multiplicative=2,Additive=3,Relational=4,Equality=5,And=6,Or=7,Coalesce=8,Conditional=9;
    /// <summary>
    /// C# の式と、その C# の型。Type は NULL 許容の印を除いた型の名前。Nullable は C# の型が NULL 許容か。
    /// Overflows は、桁あふれをエラーにするために checked で囲む必要がある式。
    /// Chained は、NULL になるのが途中の ?. だけの式。
    /// Stored は、小数の列そのもの。C# の型は、decimal へ自動で変わる専用の型のことがある。
    /// </summary>
    private readonly record struct Term(string Code,int Level,string Type,bool Nullable,bool Overflows=false,bool Chained=false,bool Stored=false){
        /// <summary>続けてメンバーを読む書き方。x?.Name の後ろは、名前に必ず値があるなら . でつなぐ。</summary>
        internal string Access=>this.Nullable&&!this.Chained?"?.":".";
    }
    private static string Wrap(Term term,int level)=>term.Level<=level?term.Code:$"({term.Code})";
    private static string Clr(SqlTypeDescriptor type)=>SqlTypeRules.ClrType(type).TrimEnd('?');
    private static Term Checked(Term term)=>term.Overflows?new($"checked({term.Code})",Primary,term.Type,term.Nullable):term;
    /// <summary>この DB の文字の比べ方を書いた型の名前と、DB の既定の照合順序。</summary>
    internal TextRuleSource TextRules{get;init;}=TextRuleSource.Default;

    // ---- 条件 ----
    /// <summary>条件が真になる行だけで true になる bool の式。</summary>
    internal string ConditionResult(BoundExpression expression)=>this.Condition(expression,new Context(),true).Code;
    private string Test(BoundExpression expression,Context context)=>this.Condition(expression,context,true).Code;

    // SQL の条件は真・偽・不明の3つ。truth が true なら「真のとき」、false なら「偽のとき」だけ true になる式を作る。
    // 否定は比較の中へ移す。C# の !(null>1) は true になり、SQL では選ばれない行まで選んでしまう。
    private Term Condition(BoundExpression expression,Context context,bool truth){
        switch(expression){
            case BoundNot not:
                return this.Condition(not.Operand,context,!truth);
            case BoundLogical logical:{
                var and=(logical.Operation=='&')==truth;
                return Join(and,[this.Condition(logical.Left,context,truth),this.Condition(logical.Right,context,truth)]);
            }
            case BoundIsNull isNull:{
                if(isNull.Operand is BoundScalarSubquery or BoundCase){return Bool($"({this.Expression(isNull.Operand,context)}){(isNull.Negated==truth?"!=":"==")}null",Equality);}
                var operand=this.Value(isNull.Operand,context);
                // 値が必ずある列でも、元の条件を読み取れるように NULL 許容の型にして比べる。
                var code=operand.Nullable||operand.Type=="string"?Wrap(operand,Relational):$"({operand.Type}?){Wrap(operand,Unary)}";
                return Bool($"{code}{(isNull.Negated==truth?"!=":"==")}null",Equality);
            }
            case BoundComparison comparison:
                return this.Compare(truth?comparison.Operation:Opposite(comparison.Operation),comparison.Left,comparison.Right,comparison.Collation,context,context);
            case BoundLike like:{
                var escape=like.Escape is{} character?$"(char?){CharLiteral(character[0])}":"null";
                // どちらかが nvarchar なら、値の後ろの空白も照合する。
                var unicode=IsUnicode(like.Value)||IsUnicode(like.Pattern);
                return Bool($"{F}.SqlLike.{(unicode?"IsUnicodeMatch":"IsMatch")}({this.Expression(like.Value,context)},{this.Expression(like.Pattern,context)},{Collation(like.Collation)},{escape})=={(like.Negated==truth?"false":"true")}",Equality);
            }
            case BoundIn @in:{
                var any=@in.Negated!=truth;
                return Join(!any,[..@in.Items.Select(item=>this.Compare(any?"Equal":"NotEqual",@in.Value,item,@in.Collation,context,context))]);
            }
            case BoundInSubquery inSubquery:{
                var source=this.Filtered(inSubquery.Query,context,out var y);
                var inner=context.With(inSubquery.Query.Scope,new(y,[]));
                var item=inSubquery.Query.SelectItems[0].Expression;
                var any=inSubquery.Negated!=truth;
                var match=any?this.Compare("Equal",inSubquery.Value,item,inSubquery.Collation,context,inner).Code
                    :this.EqualOrUnknown(inSubquery.Value,item,inSubquery.Collation,context,inner).Code;
                return Bool($"{(any?"":"!")}{Enumerable}.Any({Step(source,this.Repeats(inSubquery.Query),"Where",$"{y}=>{match}")})",any?Primary:Unary);
            }
            case BoundExists exists:{
                var source=this.Filtered(exists.Query,context,out _);
                return Bool($"{(exists.Negated==truth?"!":"")}{Enumerable}.Any({source})",Unary);
            }
            default:
                return Bool($"{Wrap(this.Value(expression,context),Relational)}=={(truth?"true":"false")}",Equality);
        }
    }
    private static Term Bool(string code,int level)=>new(code,level,"bool",false);
    private static Term Join(bool and,IReadOnlyList<Term> terms){
        if(terms.Count==1){return terms[0];}
        var level=and?And:Or;
        return Bool(string.Join(and?"&&":"||",terms.Select(term=>Wrap(term,level))),level);
    }
    private static string Opposite(string operation)=>operation switch{
        "Equal"=>"NotEqual","NotEqual"=>"Equal","Less"=>"GreaterOrEqual","LessOrEqual"=>"Greater","Greater"=>"LessOrEqual",_=>"Less"
    };
    private static string Operator(string operation)=>operation switch{
        "Equal"=>"==","NotEqual"=>"!=","Less"=>"<","LessOrEqual"=>"<=","Greater"=>">",_=>">="
    };
    private static int OperatorLevel(string operation)=>operation is "Equal" or "NotEqual"?Equality:Relational;

    private static bool IsNullValue(BoundExpression expression)=>expression switch{
        BoundLiteral{Code:"null"}=>true,
        BoundConvert convert=>SqlTypeRules.IsNull(convert.Operand.Type)||IsNullValue(convert.Operand),
        _=>SqlTypeRules.IsNull(expression.Type)
    };
    // 比較が真になる行だけで true になる式。
    private Term Compare(string operation,BoundExpression left,BoundExpression right,string? collation,Context leftContext,Context rightContext){
        // NULL と比べた結果は、いつも不明になる。
        if(IsNullValue(left)||IsNullValue(right)){return Bool("false",Primary);}
        if(BitTest(operation,left,right) is var (flag,expected)){
            return Bool($"{Wrap(this.Value(flag,leftContext),Relational)}=={(expected?"true":"false")}",Equality);
        }
        if(BitTest(operation,right,left) is var (rightFlag,rightExpected)){
            return Bool($"{Wrap(this.Value(rightFlag,rightContext),Relational)}=={(rightExpected?"true":"false")}",Equality);
        }
        var text=SqlTypeRules.IsString(left.Type);
        if(!text&&!ComparesDirectly(left.Type,operation)){
            return Bool($"{F}.SqlCompare.{operation}({this.CompareCall(left,right,collation,leftContext,rightContext)})==true",Equality);
        }
        (left,right)=(Widened(left),Widened(right));
        var (a,b)=text?(this.Value(left,leftContext),this.Value(right,rightContext)):this.Pair(left,right,leftContext,rightContext);
        var nullableLeft=a.Nullable&&MayBeNull(left);
        var nullableRight=b.Nullable&&MayBeNull(right);
        // C# の比較が、NULL のときに SQL と違う答えになる側だけを確かめる。
        bool checkLeft,checkRight;
        if(operation=="NotEqual"){
            (checkLeft,checkRight)=(nullableLeft,nullableRight);
        }else if(operation=="Equal"){
            checkLeft=nullableLeft&&nullableRight&&(IsSimple(a.Code)||!IsSimple(b.Code));
            checkRight=nullableLeft&&nullableRight&&!checkLeft;
        }else{
            // string.Compare は、NULL をどの文字列よりも小さいとみなす。数や日付の < などは、NULL があれば false になる。
            checkLeft=text&&nullableLeft&&operation is "Less" or "LessOrEqual";
            checkRight=text&&nullableRight&&operation is "Greater" or "GreaterOrEqual";
        }
        var parts=new List<Term>();
        if(checkLeft){(a,var part)=this.NotNull(a);parts.Add(part);}
        if(checkRight){(b,var part)=this.NotNull(b);parts.Add(part);}
        parts.Add(text?this.CompareText(operation,a,b,collation):Bool($"{Wrap(a,OperatorLevel(operation))}{Operator(operation)}{Wrap(b,OperatorLevel(operation)-1)}",OperatorLevel(operation)));
        return Join(true,parts);
    }
    // 「等しい、またはどちらかが NULL」。NOT IN(副問い合わせ)で、1行でもあれば選ばれない行。
    private Term EqualOrUnknown(BoundExpression left,BoundExpression right,string? collation,Context leftContext,Context rightContext){
        if(IsNullValue(left)||IsNullValue(right)){return Bool("true",Primary);}
        var text=SqlTypeRules.IsString(left.Type);
        if(!text&&!ComparesDirectly(left.Type,"Equal")){
            return Bool($"{F}.SqlCompare.Equal({this.CompareCall(left,right,collation,leftContext,rightContext)})!=false",Equality);
        }
        (left,right)=(Widened(left),Widened(right));
        var (a,b)=text?(this.Value(left,leftContext),this.Value(right,rightContext)):this.Pair(left,right,leftContext,rightContext);
        var parts=new List<Term>();
        if(a.Nullable&&MayBeNull(left)){parts.Add(Bool($"{Wrap(a,Relational)}==null",Equality));}
        if(b.Nullable&&MayBeNull(right)){parts.Add(Bool($"{Wrap(b,Relational)}==null",Equality));}
        parts.Add(text?this.CompareText("Equal",a,b,collation):Bool($"{Wrap(a,Equality)}=={Wrap(b,Relational)}",Equality));
        return Join(false,parts);
    }
    // 比べるだけなら、値の変わらない型の変換は要らない。
    private static BoundExpression Widened(BoundExpression expression){
        while(expression is BoundConvert{Operand:var inner,Target:var target,Style:0 or -1}){
            var source=inner.Type;
            if(SqlTypeRules.IsExactNumeric(source)&&SqlTypeRules.IsExactNumeric(target)){
                var (from,to)=(SqlTypeRules.Shape(source),SqlTypeRules.Shape(target));
                // money の上限は、桁数が同じ decimal より小さい。
                if(from.Scale>to.Scale||from.Precision-from.Scale>to.Precision-to.Scale-(target.Name is "money" or "smallmoney"&&!SqlTypeRules.IsInteger(source)&&source.Name!="smallmoney"?1:0)){return expression;}
            }else if(SqlTypeRules.IsString(source)&&SqlTypeRules.IsString(target)&&source.Name!="xml"){
                if(SqlTypeRules.IsUnicode(source)&&!SqlTypeRules.IsUnicode(target)
                    ||target.Length!=-1&&(source.Length is null or -1||target.Length is null||source.Length>target.Length)){return expression;}
            }else{return expression;}
            expression=inner;
        }
        return expression;
    }
    // 何度書いても困らない式は、その式を NULL と比べる。計算の重い式は、1回だけ求めて名前を付ける。
    private (Term Value,Term Test) NotNull(Term value){
        if(IsSimple(value.Code)){return(value with{Nullable=false},Bool($"{Wrap(value,Relational)}!=null",Equality));}
        var name=this.Variable("v");
        return(new(name,Primary,value.Type,false),Bool($"{Wrap(value,Relational)} is {{}} {name}",Relational));
    }
    [GeneratedRegex(@"\A(\([A-Za-z:.]+\??\))?[\w@.?]+(\.ToString\(\))?\z",RegexOptions.CultureInvariant)]
    private static partial Regex SimpleCode{get;}
    private static bool IsSimple(string code)=>SimpleCode.IsMatch(code);

    // 数・日付・GUID・bit は C# の演算子で比べる。GUID の大小、バイト列、階層型は SQL の並びが .NET と違う。
    private static bool ComparesDirectly(SqlTypeDescriptor type,string operation)=>SqlTypeRules.IsNumeric(type)||SqlTypeRules.IsTemporal(type)
        ||type.Name is "datetimeoffset" or "time"||type.Name is "uniqueidentifier" or "bit"&&operation is "Equal" or "NotEqual";
    // bit の列を 0・1 と比べる形は、true・false と比べる。
    private static (BoundExpression Flag,bool Expected)? BitTest(string operation,BoundExpression left,BoundExpression right){
        if(operation is not("Equal" or "NotEqual")){return null;}
        var flag=left;
        while(flag is BoundConvert{Operand:var inner}&&inner.Type.Name=="bit"){flag=inner;}
        if(flag.Type.Name!="bit"){return null;}
        var constant=right;
        while(constant is BoundConvert{Operand:var inner}){constant=inner;}
        if(constant is not BoundLiteral{Code:"(int?)0" or "(int?)1"} number){return null;}
        return(flag,(number.Code=="(int?)1")==(operation=="Equal"));
    }
    private Term CompareText(string operation,Term left,Term right,string? collation){
        var name=collation??this.TextRules.DatabaseCollation;
        var order=SqlCollation.Get(name);
        var (a,b)=order.IgnoresTrailingSpaces?(TrimEnd(left),TrimEnd(right)):(left.Code,right.Code);
        return Bool($"{this.TextRules.Compare(a,b,order)}{Operator(operation)}0",OperatorLevel(operation));

        static string TrimEnd(Term text){
            if(text.Code is ['"',..,not ' ','"'] or "\"\""){return text.Code;}
            return $"{Wrap(text,Primary)}{text.Access}TrimEnd(' ')";
        }
    }

    // ---- 値 ----
    // SQL の NULL になりうるか。はっきりしないものは、なりうるとみなす。
    private static bool MayBeNull(BoundExpression expression)=>expression switch{
        BoundLiteral literal=>!(literal.Code is ['"',..]||NumberLiteral.IsMatch(literal.Code)||NeverNullState.IsMatch(literal.Code)),
        BoundConvert convert=>MayBeNull(convert.Operand),
        BoundArithmetic arithmetic=>MayBeNull(arithmetic.Left)||MayBeNull(arithmetic.Right),
        BoundConcat concat=>MayBeNull(concat.Left)||MayBeNull(concat.Right),
        BoundNegate negate=>MayBeNull(negate.Operand),
        BoundColumn column=>IsNullable(column),
        BoundCase @case=>@case.Else is null||MayBeNull(@case.Else)||@case.Branches.Any(static branch=>MayBeNull(branch.Then)),
        BoundCoalesce coalesce=>coalesce.Items.All(MayBeNull),
        BoundAggregate aggregate=>aggregate.Kind is not("COUNT" or "COUNT_BIG"),
        BoundCall{Arguments:var arguments,Method:var method}=>!NeverNullCall.IsMatch(method)||arguments.Any(static argument=>argument.Expression is{} value&&MayBeNull(value)),
        BoundGrouping=>false,
        BoundWindow window=>window.Function is not("ROW_NUMBER" or "RANK" or "DENSE_RANK" or "COUNT"),
        _=>true
    };
    [GeneratedRegex(@"\A(\([a-z]+\??\))?-?[0-9.]+[md]?\z",RegexOptions.CultureInvariant)]
    private static partial Regex NumberLiteral{get;}
    [GeneratedRegex(@"\.(TransactionCount|TransactionState|LastRowCount|LastErrorNumber|NextValue<[a-z]+>\(""[^""]*"",""[^""]*""\))\)?\z",RegexOptions.CultureInvariant)]
    private static partial Regex NeverNullState{get;}
    [GeneratedRegex(@"\.(GetDate|GetUtcDate|SysDateTime|SysUtcDateTime|SysDateTimeOffset|NewId|Rand|Pi|Year|Month|Day|DatePart|DateName|DateAdd|DateDiff|Len|Upper|Lower|LTrim|RTrim|Round|Abs)\z",RegexOptions.CultureInvariant)]
    private static partial Regex NeverNullCall{get;}
    private static bool IsNullable(BoundColumn column)=>column.Column.IsNullable||column.Row.Relation.InternalValues||column.Row.Path.Any(static segment=>segment.Nullable);

    /// <summary>値の式。C# の型は、SQL の型に当たる型か、それより狭い型になる。桁あふれを確かめる式は checked で囲んである。</summary>
    private Term Value(BoundExpression expression,Context context)=>Checked(this.Raw(expression,context));

    // 比べる2つの値。日付だけの列どうしは DateOnly のまま比べる。
    private (Term Left,Term Right) Pair(BoundExpression left,BoundExpression right,Context leftContext,Context rightContext){
        var a=this.Value(left,leftContext);
        var b=this.Value(right,rightContext);
        if(a.Type==b.Type){return(a,b);}
        if(a.Type==DateOnly||b.Type==DateOnly){return(Date(a,left,leftContext),Date(b,right,rightContext));}
        return(a,b);

        Term Date(Term value,BoundExpression source,Context context)=>value.Type==DateOnly?new(this.Expression(source,context),Unary,DateTimeType,true):value;
    }
    private const string DateOnly="global::System.DateOnly";
    private const string DateTimeType="global::System.DateTime";

    [GeneratedRegex(@"\A\((?<type>[\w:.]+)\?\)(?<value>-?[0-9.]+[md]?|@?\w+(\.\w+)?)\z",RegexOptions.CultureInvariant)]
    private static partial Regex CastValue{get;}
    private Term Raw(BoundExpression expression,Context context){
        var type=Clr(SqlTypeRules.IsNull(expression.Type)?SqlTypeRules.Int:expression.Type);
        switch(expression){
            case BoundLiteral literal when CastValue.Match(literal.Code) is{Success:true} cast&&cast.Groups["type"].Value==type&&type!="bool":{
                var value=cast.Groups["value"].Value;
                var number=NumberLiteral.IsMatch(value);
                return new(value,value[0]=='-'?Unary:Primary,type,!number);
            }
            case BoundLiteral{Code:['"',..]} literal:
                return new(literal.Code,Primary,type,false);
            case BoundLiteral literal when DateParameter.Match(literal.Code) is{Success:true} date:
                return new(date.Groups["name"].Value,Primary,DateOnly,true);
            case BoundColumn column when this.RawColumn(column,context) is{} raw:
                return raw;
            // float の割り算は、0 で割っても C# ではエラーにならない。
            case BoundArithmetic arithmetic when type is not("double" or "float")||arithmetic.Operation is '+' or '-' or '*':
                return this.Arithmetic(arithmetic,type,context);
            case BoundNegate negate when type is "short" or "int" or "long" or "decimal":{
                var operand=this.Raw(negate.Operand,context);
                if(type=="short"&&operand.Type is "byte" or "short"){
                    return new($"(short{(operand.Nullable?"?":"")})-{Wrap(operand,Unary)}",Unary,type,operand.Nullable,true);
                }
                if(Constant(operand) is{} constant){
                    if(type=="decimal"||InRange(-constant,type)){return Number(-constant,type);}
                    operand=AtRunTime(operand);
                }
                if(operand.Type!=type){operand=Cast(type=="decimal"?Checked(operand):operand,type);}
                // checked の中の -x?.y は、C# のコンパイラーの誤りで、動かないプログラムになる(.NET SDK 10.0.405)。引き算なら正しい。
                if(type is "int" or "long"&&operand.Code.Contains("?.",StringComparison.Ordinal)){return new("0-"+Wrap(operand,Multiplicative),Additive,type,operand.Nullable,true);}
                return new("-"+(operand.Code.StartsWith('-')?$"({operand.Code})":Wrap(operand,Unary)),Unary,type,operand.Nullable,type!="decimal"||operand.Overflows);
            }
            case BoundConvert{Style:-1} convert when Clr(convert.Operand.Type)==type:
                return this.Raw(convert.Operand,context);
            case BoundConvert convert when this.PlainConvert(convert,type,context) is{} converted:
                return converted;
            case BoundCoalesce{IsSqlServerIsNull:var isNull} coalesce when !(isNull&&tableRoutine)&&type!="byte[]":{
                var items=coalesce.Items.Select(item=>this.Value(item,context)).ToList();
                if(items.All(static item=>item.Type==DateOnly)){type=DateOnly;}
                if(items.Any(item=>item.Type!=type)){break;}
                if(items[^1].Stored){items[^1]=Cast(items[^1],type);}
                // 必ず値がある式より後ろは使われない。C# では書けないので落とさず、NULL 許容の型にする。
                var parts=items.Select((item,index)=>index==items.Count-1||item.Nullable?Wrap(item,index==items.Count-1?Coalesce:Or):$"({type}?){Wrap(item,Unary)}");
                return new(string.Join("??",parts),Coalesce,type,items[^1].Nullable);
            }
            case BoundCall{Method:F+".MathematicalFunctions.Round",Arguments:[{Expression:{} value},{Expression:{} digits},..] arguments} when type=="decimal"
                &&(arguments.Count==2||arguments[2].Expression is{} mode&&Integer(mode)==0)&&Integer(digits) is >=0 and <=28 and var scale:
                return this.Round(this.Value(value,context),scale,"AwayFromZero");
            case BoundCall{Method:F+".DateAndTimeFunctions.Year" or F+".DateAndTimeFunctions.Month" or F+".DateAndTimeFunctions.Day",Arguments:[{Expression:{} date}]} part:{
                var value=this.Value(date,context);
                if(value.Type is not(DateOnly or DateTimeType)){break;}
                return Member(value,part.Method[(part.Method.LastIndexOf('.')+1)..],type);
            }
            case BoundConcat concat:
                return this.Concatenate(concat,context);
            case BoundCall call when this.PlainCall(call,type,context) is{} plain:
                return plain;
        }
        var code=this.Code(expression,context);
        if(DateOnlyCode(code) is{} dateOnly){return new(dateOnly,Conditional,DateOnly,true);}
        return new(code,expression is BoundLiteral or BoundCall or BoundColumn or BoundConvert or BoundCase or BoundCoalesce or BoundNullIf?Unary:Conditional,type,true);
    }
    [GeneratedRegex(@"\A[\w:.]+\.SqlTemporal\.FromDateOnly\((?<name>@?\w+)\)\z",RegexOptions.CultureInvariant)]
    private static partial Regex DateParameter{get;}
    // 値に続けて読むメンバー。NULL なら結果も NULL になる。
    private static Term Member(Term value,string member,string type)=>new($"{Wrap(value,Primary)}{value.Access}{member}",Primary,type,value.Nullable,Chained:value.Nullable);
    // NULL を受け取らない .NET の関数。値があるときだけ呼ぶ。
    private Term Apply(Term value,string type,Func<string,string> call){
        if(!value.Nullable){return new(call(value.Code),Primary,type,false);}
        var name=this.Variable("v");
        return new($"{Wrap(value,Relational)} is {{}} {name}?{call(name)}:({type}?)null",Conditional,type,true);
    }
    // SQL の文字の + は、どれかが NULL なら NULL。C# の + は NULL を空の文字とみなすので、先に確かめる。
    private Term Concatenate(BoundConcat concat,Context context){
        var parts=new List<Term>();
        var tests=new List<Term>();
        Collect(concat);
        var code=string.Join("+",parts.Select(static part=>Wrap(part,Multiplicative)));
        return tests.Count==0?new(code,Additive,"string",false):new($"{Join(true,tests).Code}?{code}:null",Conditional,"string",true);

        void Collect(BoundExpression expression){
            while(expression is BoundConvert{Style:-1,Operand:var inner}){expression=inner;}
            if(expression is BoundConcat both){
                Collect(both.Left);
                Collect(both.Right);
                return;
            }
            var value=this.Value(expression,context);
            if(value.Nullable&&MayBeNull(expression)){
                var known=tests.FindIndex(test=>test.Code==$"{Wrap(value,Relational)}!=null");
                if(known<0){
                    (value,var test)=this.NotNull(value);
                    tests.Add(test);
                }
            }
            parts.Add(value);
        }
    }
    // .NET 標準の書き方で、同じ答えになる関数。ほかは null。
    private Term? PlainCall(BoundCall call,string type,Context context){
        if(!call.Method.StartsWith(F+".",StringComparison.Ordinal)){return null;}
        var name=call.Method[(F.Length+1)..];
        var arguments=call.Arguments;
        BoundExpression? Input(int index)=>arguments.ElementAtOrDefault(index)?.Expression;
        switch(name){
            case "DateAndTimeFunctions.GetDate" or "DateAndTimeFunctions.SysDateTime" when this.Clock is{} clock:return new(clock("Now"),Primary,DateTimeType,false);
            case "DateAndTimeFunctions.GetUtcDate" or "DateAndTimeFunctions.SysUtcDateTime" when this.Clock is{} clock:return new(clock("UtcNow"),Primary,DateTimeType,false);
            case "DateAndTimeFunctions.GetDate" or "DateAndTimeFunctions.GetUtcDate" or "DateAndTimeFunctions.SysDateTime" or "DateAndTimeFunctions.SysUtcDateTime" when arguments is [{Code:{} session}]:
                return new($"{call.Method}({session})",Primary,DateTimeType,false);
            case "StringFunctions.Len" when arguments.Count==1&&Text(0) is{} text:return Member(text,"TrimEnd(' ').Length",type);
            case "StringFunctions.LTrim" when arguments.Count==1&&Text(0) is{} text:return Member(text,"TrimStart(' ')",type);
            case "StringFunctions.RTrim" when arguments.Count==1&&Text(0) is{} text:return Member(text,"TrimEnd(' ')",type);
            case "StringFunctions.Upper" or "StringFunctions.Lower" when arguments is [_,{Code:{} lookup}]&&CollationName.Match(lookup) is{Success:true} collation
                &&!SqlCollation.Get(collation.Groups["name"].Value).IsBinary&&Text(0) is{} text:
                return Member(text,$"To{name[(name.IndexOf('.')+1)..]}({this.TextRules.Of(collation.Groups["name"].Value)}.Culture)",type);
            case "MathematicalFunctions.Abs" or "MathematicalFunctions.Floor" or "MathematicalFunctions.Ceiling" when arguments.Count==1&&Input(0) is{} number&&type is "int" or "long" or "decimal":{
                var value=this.Value(number,context);
                if(value.Type!=type){value=Cast(value,type);}
                // 整数の CEILING と FLOOR は、元の値のまま。
                if(type!="decimal"&&!name.EndsWith(".Abs",StringComparison.Ordinal)){return value;}
                if(Constant(value) is not null){return null;}
                return this.Apply(value,type,item=>$"global::System.Math.{name[(name.IndexOf('.')+1)..]}({item})");
            }
            case "DateAndTimeFunctions.DateAdd" when arguments is [{Code:{} part},{Expression:{} count},{Expression:{} date}]:{
                var value=this.Value(date,context);
                var (unit,factor)=part[(part.LastIndexOf('.')+1)..] switch{
                    "Year"=>("Years",1),"Quarter"=>("Months",3),"Month"=>("Months",1),"Week"=>("Days",7),"Day" or "DayOfYear" or "Weekday"=>("Days",1),
                    "Hour" when value.Type==DateTimeType=>("Hours",1),"Minute" when value.Type==DateTimeType=>("Minutes",1),
                    "Second" when value.Type==DateTimeType&&date.Type.Name!="smalldatetime"=>("Seconds",1),_=>(null,0)
                };
                if(unit is null||value.Type is not(DateOnly or DateTimeType)||call.Type.Name!=date.Type.Name){return null;}
                while(count is BoundConvert{Operand:var inner,Target.Name:"bigint" or "int"}&&SqlTypeRules.IsInteger(inner.Type)){count=inner;}
                var amount=this.Value(count,context);
                if(Constant(amount) is{} fixedCount){
                    return Math.Abs(fixedCount)<=int.MaxValue/7?Member(value,FormattableString.Invariant($"Add{unit}({fixedCount*factor})"),value.Type):null;
                }
                if(factor!=1||amount.Type is not("int" or "short" or "byte")){return null;}
                if(!amount.Nullable){return Member(value,$"Add{unit}({amount.Code})",value.Type);}
                var variable=this.Variable("v");
                return new($"{Wrap(amount,Relational)} is {{}} {variable}?{Member(value,$"Add{unit}({variable})",value.Type).Code}:({value.Type}?)null",Conditional,value.Type,true);
            }
            case "DateAndTimeFunctions.DateDiff" when arguments is [{Code:{} part},{Expression:{} start},{Expression:{} end}]:{
                var (first,second)=(this.Value(start,context),this.Value(end,context));
                if(first.Type!=second.Type||first.Type is not(DateOnly or DateTimeType)){return null;}
                switch(part[(part.LastIndexOf('.')+1)..]){
                    case "Year":return Minus(Member(second,"Year",type),Member(first,"Year",type),type);
                    case "Day" when first.Type==DateOnly:return Minus(Member(second,"DayNumber",type),Member(first,"DayNumber",type),type);
                    case "Day":return Member(Minus(Member(second,"Date",DateTimeType),Member(first,"Date",DateTimeType),"global::System.TimeSpan"),"Days",type);
                    default:return null;
                }
            }
            case "DateAndTimeFunctions.DatePart" when arguments is [_,{Code:{} part},{Expression:{} date}]:{
                var value=this.Value(date,context);
                var member=part[(part.LastIndexOf('.')+1)..];
                return member is "Year" or "Month" or "Day" or "DayOfYear"&&value.Type is DateOnly or DateTimeType||member is "Hour" or "Minute" or "Second"&&value.Type==DateTimeType
                    ?Member(value,member,type):null;
            }
            default:return null;
        }

        Term? Text(int index)=>Input(index) is{} input&&SqlTypeRules.IsString(input.Type)&&this.Value(input,context) is{Type:"string"} value?value:null;
        static Term Minus(Term left,Term right,string type)=>new($"{left.Code}-{right.Code}",Additive,type,left.Nullable||right.Nullable);
    }
    [GeneratedRegex("\\.SqlCollation\\.Get\\(\"(?<name>\\w+)\"\\)\\z",RegexOptions.CultureInvariant)]
    private static partial Regex CollationName{get;}
    /// <summary>手続きの文の中で、現在の日時を読む式。Now か UtcNow を渡すと、DateTime.Now か、文の前で1度だけ読んだ変数を返す。ビューと関数では null。</summary>
    internal Func<string,string>? Clock{private get;set;}
    private static bool IsUnicode(BoundExpression expression)=>(expression is BoundConvert{Style:-1,Operand:var original}?original:expression).Type.Name is "nvarchar" or "nchar" or "ntext" or "sysname";
    private static int? Integer(BoundExpression expression){
        while(expression is BoundConvert convert){expression=convert.Operand;}
        return expression is BoundLiteral literal&&NumberLiteral.IsMatch(literal.Code)
            &&int.TryParse(literal.Code.AsSpan(literal.Code.IndexOf(')')+1),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value)?value:null;
    }
    private Term? RawColumn(BoundColumn column,Context context){
        if(column.Column.IsTypedSqlServerValue||column.Column.IsXmlValue||column.Row.Relation.InternalValues&&column.Type.Name=="bit"
            ||column.Type.Name is "hierarchyid" or "geometry" or "geography" or "sql_variant"
            ||context.Rows.TryGetValue(column.Row.Scope,out var row)&&row.InRollup){return null;}
        var (path,pathNullable)=this.ColumnPath(column,context);
        var nullable=pathNullable||column.Column.IsNullable||column.Row.Relation.InternalValues;
        if(column.Row.Relation.InternalValues){return new(path,Primary,Clr(column.Type),true);}
        var chained=pathNullable&&!column.Column.IsNullable;
        return column.Type.Name switch{
            // bit の列は Bit 型で持つことがあり、C# の bool へは明示の変換が要る。
            "bit"=>new($"(bool{(nullable?"?":"")}){path}",Unary,"bool",nullable),
            "date"=>new(path,Primary,DateOnly,nullable,Chained:chained),
            _=>new(path,Primary,Clr(column.Type),nullable,Chained:chained,Stored:SqlTypeRules.IsDecimal(column.Type))
        };
    }
    private static Term Cast(Term value,string type)=>new($"({type}{(value.Nullable?"?":"")}){Wrap(value,Unary)}",Unary,type,value.Nullable);
    private static int Width(string type)=>type switch{"byte"=>1,"short"=>2,"int"=>4,"long"=>8,"decimal"=>16,_=>0};
    // NULL になりうる値の丸め。Math.Round は NULL を受け取らないので、値があるときだけ呼ぶ。
    private Term Round(Term value,int digits,string mode){
        string Call(string argument)=>$"global::System.Math.Round({argument},{digits.ToString(CultureInfo.InvariantCulture)},global::System.MidpointRounding.{mode})";
        if(value.Type!="decimal"){value=Cast(value,"decimal");}
        return this.Apply(value,"decimal",Call);
    }

    private Term Arithmetic(BoundArithmetic arithmetic,string type,Context context){
        var symbol=arithmetic.Operation;
        var a=Operand(arithmetic.Left);
        var b=Operand(arithmetic.Right);
        // C# が計算に使う型を、SQL の結果の型より狭くしない。
        if(Math.Max(Math.Max(Width(a.Type),Width(b.Type)),4)<Width(type)){a=Cast(a,type);}
        // 定数だけの計算は、C# の組み立て時に求められてエラーの出方が変わる。
        if(!a.Nullable&&IsNumber(a)&&(!b.Nullable&&IsNumber(b))||symbol is '/' or '%'&&IsNumber(b)&&b.Code.Trim('0','.','m')==""){
            if(symbol is '/' or '%'){b=new($"({b.Type}?){Wrap(b,Unary)}",Unary,b.Type,true);}else{a=new($"({a.Type}?){Wrap(a,Unary)}",Unary,a.Type,true);}
        }
        var level=symbol is '+' or '-'?Additive:Multiplicative;
        var right=Wrap(b,level-1);
        if(symbol=='-'&&right.StartsWith('-')){right=$"({right})";}
        var nullable=a.Nullable||b.Nullable;
        var result=new Term($"{Wrap(a,level)}{symbol}{right}",level,type,nullable,a.Overflows||b.Overflows||type!="decimal"&&symbol is '+' or '-' or '*'&&type!="decimal");
        if(type is "byte" or "short"){
            return new($"({type}{(nullable?"?":"")})({result.Code})",Unary,type,nullable,true);
        }
        if(type is "double" or "float"){return result with{Overflows=a.Overflows||b.Overflows};}
        if(type!="decimal"){return result;}
        var (precision,scale)=SqlTypeRules.Shape(arithmetic.Type);
        if(symbol=='/'){return this.Round(Checked(result),Math.Min(scale,28),"ToZero");}
        var (left,other)=(Scale(arithmetic.Left),Scale(arithmetic.Right));
        // 桁が削られない計算は、C# の decimal の計算と同じ値になる。
        var exact=symbol=='*'?left+other:Math.Max(left,other);
        if(arithmetic.Keeps||exact<=scale){return result;}
        if(arithmetic.Type.Name=="money"&&scale<=28){return this.Round(Checked(result),scale,"AwayFromZero");}
        return new($"{F}.SqlArithmetic.Fit({Checked(result).Code},{precision},{scale})",Primary,type,true);

        // 計算の前にそろえる型の変換は、C# の計算に任せる。
        Term Operand(BoundExpression operand)=>this.Raw(Implicit(operand),context);
        BoundExpression Implicit(BoundExpression operand)=>operand is BoundConvert{Target:{Name:"decimal",Precision:38} target,Style:0 or -1,Operand:var inner}
            &&SqlTypeRules.IsExactNumeric(inner.Type)&&SqlTypeRules.Shape(inner.Type).Scale<=(target.Scale??0)?inner:operand;
        int Scale(BoundExpression operand)=>Implicit(operand) is var value&&SqlTypeRules.IsExactNumeric(value.Type)?SqlTypeRules.Shape(value.Type).Scale:28;
        static bool IsNumber(Term value)=>NumberLiteral.IsMatch(value.Code);
    }
    // C# の普通の変換で、同じ値と同じエラーになるもの。ほかは null。
    private Term? PlainConvert(BoundConvert convert,string type,Context context){
        var (source,target)=(convert.Operand.Type,convert.Target);
        if(SqlTypeRules.IsNull(source)||convert.Style is not(0 or -1)&&!SqlTypeRules.IsTemporal(target)){return null;}
        if(SqlTypeRules.IsInteger(target)){
            if(SqlTypeRules.IsInteger(source)){
                var value=this.Raw(convert.Operand,context);
                if(SqlTypeRules.Precedence(source)<=SqlTypeRules.Precedence(target)){return value.Type==type?value:Cast(Checked(value),type);}
                if(Constant(value) is{} number&&InRange(number,type)){return Number(number,type);}
                return Cast(AtRunTime(value),type) with{Overflows=true};
            }
            // 数字だけを書いた文字は、組み立てる前に数にする。
            if(convert.Operand is BoundLiteral{Code:['"',..,'"'] digits}&&IntegerText.IsMatch(digits)&&decimal.Parse(digits.AsSpan(1,digits.Length-2),CultureInfo.InvariantCulture) is var read&&InRange(read,type)){
                return Number(read,type);
            }
            if(source.Name is "float" or "real"){return Cast(this.Value(convert.Operand,context),type) with{Overflows=true};}
            if(SqlTypeRules.IsDecimal(source)){
                var value=this.Value(convert.Operand,context);
                if(value.Type!="decimal"){return null;}
                // money は四捨五入、decimal は切り捨てで整数になる。
                if(Constant(value) is{} number){
                    var whole=source.Name=="decimal"?decimal.Truncate(number):Math.Round(number,0,MidpointRounding.AwayFromZero);
                    if(InRange(whole,type)){return Number(decimal.Truncate(whole),type);}
                    value=AtRunTime(value);
                }
                return source.Name=="decimal"?Cast(value,type):Cast(this.Round(value,0,"AwayFromZero"),type);
            }
            return null;
        }
        if(target.Name is "float" or "real"&&SqlTypeRules.IsNumeric(source)){
            var value=this.Value(convert.Operand,context);
            // 桁の決まった小数の列(FixedDecimal)は、decimal を通さないと double にできない。
            if(value is{Stored:true,Type:"decimal"}){value=Cast(value,"decimal");}
            return Constant(value) is{} number&&Math.Abs(number)<=1000000&&decimal.Truncate(number)==number
                ?new(decimal.Truncate(number).ToString(CultureInfo.InvariantCulture)+(type=="float"?"f":"d"),number<0?Unary:Primary,type,false):value.Type==type?value:Cast(value,type);
        }
        if(target.Name is "char" or "nchar"&&convert.Style is 0&&target.Length is{} fixedWidth&&SqlTypeRules.IsInteger(source)
            &&this.PlainConvert(new BoundConvert(convert.Operand,new(target.Name=="char"?"varchar":"nvarchar",fixedWidth),0),type,context) is{} characters){
            return new(FormattableString.Invariant($"{F}.ConversionFunctions.{FixedName(target)}({characters.Code},{fixedWidth})"),Primary,type,true);
        }
        if(target.Name is "varchar" or "nvarchar"&&convert.Style is 0){
            var width=target.Length is null or -1?int.MaxValue:target.Length.Value;
            if(SqlTypeRules.IsInteger(source)&&width>=(source.Name switch{"tinyint"=>3,"smallint"=>6,"int"=>11,_=>20})){
                var value=this.Value(convert.Operand,context);
                return Constant(value) is{} number?new($"\"{number.ToString(CultureInfo.InvariantCulture)}\"",Primary,type,false)
                    :Member(value,"ToString(global::System.Globalization.CultureInfo.InvariantCulture)",type);
            }
            if(source.Name=="uniqueidentifier"&&width>=36){return Member(this.Value(convert.Operand,context),"ToString().ToUpperInvariant()",type);}
            // 長さの足りる文字の定数。
            if(convert.Operand is BoundLiteral{Code:['"',..,'"'] literal}&&!literal.Contains('\\')&&literal.Length-2<=width&&(target.Name=="nvarchar"||literal.All(char.IsAscii))){return new(literal,Primary,type,false);}
            return null;
        }
        if(SqlTypeRules.IsTemporal(target)&&SqlTypeRules.IsTemporal(source)){
            var value=this.Value(convert.Operand,context);
            if(target.Name=="date"){
                return value.Type==DateOnly?value:value.Type==DateTimeType?this.Apply(value,DateOnly,static item=>$"{DateOnly}.FromDateTime({item})"):null;
            }
            // 細かさの足りる型への変換は、値が変わらない。
            var keeps=target.Name=="datetime"?source.Name is "datetime" or "smalldatetime":target.Name=="datetime2"&&(target.Scale is null or 7||source.Name is "date" or "smalldatetime"
                ||source.Name=="datetime2"&&(source.Scale??7)<=target.Scale);
            if(!keeps){return null;}
            return value.Type==DateTimeType?value:value.Type==DateOnly?Member(value,"ToDateTime(global::System.TimeOnly.MinValue)",DateTimeType):null;
        }
        if(target.Name is "money" or "smallmoney"&&SqlTypeRules.IsExactNumeric(source)){
            var from=SqlTypeRules.Shape(source);
            if(source.Name!=target.Name&&source.Name!="smallmoney"&&from.Precision-from.Scale>(target.Name=="money"?14:5)){return null;}
            var value=this.Value(convert.Operand,context);
            if(Constant(value) is{} number){return Number(Math.Round(number,4,MidpointRounding.AwayFromZero),type);}
            return from.Scale>4?this.Round(value,4,"AwayFromZero"):value.Type==type?value:Cast(value,type);
        }
        if(SqlTypeRules.IsDecimal(target)&&SqlTypeRules.IsExactNumeric(source)){
            var (from,to)=(SqlTypeRules.Shape(source),SqlTypeRules.Shape(target));
            if(target.Name!="decimal"||source.Name is "money" or "smallmoney"){return null;}
            // 桁が減らない変換は、値が変わらない。
            if(Constant(this.Raw(convert.Operand,context)) is{} exact&&decimal.Round(exact,Math.Min(to.Scale,28))==exact&&Math.Abs(exact)<(decimal)Math.Pow(10,Math.Min(28,to.Precision-to.Scale))){return Number(exact,type);}
            if(from.Scale>to.Scale||from.Precision-from.Scale>to.Precision-to.Scale){return null;}
            var value=this.Raw(convert.Operand,context);
            return value.Type==type?value:Constant(value) is{} number?Number(number,type):Cast(Checked(value),type);
        }
        if(SqlTypeRules.IsTemporal(target)&&convert.Operand is BoundLiteral{Code:['"',..]}&&Date(this.Code(convert,context),convert,target) is{} moment){
            return new(moment,Primary,DateTimeType,false);
        }
        return null;
    }
    private static decimal? Constant(Term value)=>NumberLiteral.IsMatch(value.Code)&&!value.Nullable&&value.Type is "byte" or "short" or "int" or "long" or "decimal"
        ?decimal.Parse(value.Code.AsSpan(value.Code.IndexOf(')',StringComparison.Ordinal)+1).TrimEnd("md"),NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture):null;
    private static bool InRange(decimal value,string type)=>type switch{
        "byte"=>value is >=byte.MinValue and <=byte.MaxValue,"short"=>value is >=short.MinValue and <=short.MaxValue,
        "int"=>value is >=int.MinValue and <=int.MaxValue,_=>value is >=long.MinValue and <=long.MaxValue
    };
    private static Term Number(decimal value,string type){
        var text=value.ToString(CultureInfo.InvariantCulture)+(type=="decimal"?"m":"");
        return type is "int" or "decimal"?new(text,value<0?Unary:Primary,type,false):new($"({type}){(value<0?$"({text})":text)}",Unary,type,false);
    }
    // 定数のままだと、範囲の外の値は組み立てのエラーになる。実行したときのエラーにする。
    private static Term AtRunTime(Term value)=>value.Nullable?value:value with{Code=$"({value.Type}?){Wrap(value,Unary)}",Level=Unary,Nullable=true};
    [GeneratedRegex("\\A\"-?[0-9]{1,18}\"\\z",RegexOptions.CultureInvariant)]
    private static partial Regex IntegerText{get;}
    // 日付の定数。今までと同じ関数で読み取り、読めないものは実行時のエラーに任せる。
    private static string? Date(string code,BoundConvert convert,SqlTypeDescriptor target){
        var literal=((BoundLiteral)convert.Operand).Code;
        if(literal.Contains('\\',StringComparison.Ordinal)||!code.Contains($"({F}.SqlSession.Default,",StringComparison.Ordinal)){return null;}
        DateTime? value;
        try{
            value=ConversionFunctions.StringToDateTime(SqlSession.Default,literal[1..^1],convert.Style,target.Name=="datetime"?SqlTemporalType.DateTime:target.Name=="smalldatetime"?SqlTemporalType.SmallDateTime:SqlTemporalType.DateTime2);
            value=target.Name switch{
                "datetime"=>SqlTemporal.ToDateTime(value),"smalldatetime"=>SqlTemporal.ToSmallDateTime(value),
                "date"=>SqlTemporal.ToDate(value),_=>SqlTemporal.ToDateTime2(value,target.Scale??7)
            };
        }catch(SqlFunctionException){return null;}
        // 時刻だけの文字は、日付の部分が決まりで補われる。普通の日付だけを定数にする。
        if(value is not{} date||literal.Length<8||date.Ticks%TimeSpan.TicksPerMillisecond!=0){return null;}
        var parts=FormattableString.Invariant($"{date.Year},{date.Month},{date.Day}");
        if(date.TimeOfDay!=TimeSpan.Zero){parts+=FormattableString.Invariant($",{date.Hour},{date.Minute},{date.Second}");}
        if(date.Millisecond!=0){parts+=FormattableString.Invariant($",{date.Millisecond}");}
        return $"new {DateTimeType}({parts})";
    }

    // ---- 集約 ----
    // .NET 標準の集約で同じ答えになるもの。行が無いときや全部が NULL のときの SUM、割り算の残る AVG は、答えが違うので null を返す。
    private string? PlainAggregate(BoundAggregate aggregate,string group,string row,Context inner,bool hasRows){
        var argument=aggregate.Argument!;
        var type=Clr(argument.Type);
        var code=this.Expression(argument,inner);
        string Values()=>$"{Enumerable}.Select({group},{row}=>{code})";
        switch(aggregate.Kind){
            case "COUNT":{
                var count=aggregate.Type.Name=="bigint"?$"(long?){Enumerable}.LongCount":$"(int?){Enumerable}.Count";
                if(!MayBeNull(argument)){return aggregate.Distinct?null:$"{count}({group})";}
                if(!aggregate.Distinct){return $"{count}({group},{row}=>{this.Condition(new BoundIsNull(argument,true),inner,true).Code})";}
                return SqlTypeRules.IsString(argument.Type)||SqlTypeRules.IsBinary(argument.Type)?null:$"{count}({Enumerable}.Distinct({Values()}),{row}=>{row}!=null)";
            }
            case "MIN" or "MAX" when argument.Type.Name=="date"&&this.Value(argument,inner) is{Type:DateOnly} date:
                return $"{F}.SqlTemporal.FromDateOnly({Enumerable}.{(aggregate.Kind=="MIN"?"Min":"Max")}({Enumerable}.Select({group},{row}=>({DateOnly}?){Wrap(date,Unary)})))";
            case "MIN" or "MAX" when type is "byte" or "short" or "int" or "long" or "decimal" or DateTimeType or "global::System.DateTimeOffset":
                return $"{Enumerable}.{(aggregate.Kind=="MIN"?"Min":"Max")}({Values()})";
            case "AVG" when !aggregate.Distinct&&type=="int":
                return $"(int?){Enumerable}.Average({Values()})";
            // SQL の小数の平均は、6桁か元の桁の多いほう(money は4桁)で切り捨てる。
            case "AVG" when type=="decimal":{
                var scale=aggregate.Type.Name=="money"?4:Math.Min(SqlTypeRules.Shape(aggregate.Type).Scale,28);
                var name=this.Variable("v");
                var items=aggregate.Distinct?$"{Enumerable}.Distinct({Values()})":Values();
                return FormattableString.Invariant($"{Enumerable}.Average({items}) is {{}} {name}?global::System.Math.Round({name},{scale},global::System.MidpointRounding.ToZero):(decimal?)null");
            }
            case "SUM" when !aggregate.Distinct&&hasRows&&!MayBeNull(argument)&&type is "int" or "long" or "decimal":
                return $"{Enumerable}.Sum({Values()})";
            default:return null;
        }
    }

    // 「値の型そのもの(NULL 許容)」が要る場所の式。集合の行、関数の引数、型を推論させる場所で使う。
    private string Expression(BoundExpression expression,Context context){
        if(expression is BoundComparison or BoundLogical or BoundNot or BoundIsNull or BoundLike or BoundIn or BoundInSubquery or BoundExists){
            return $"({this.Condition(expression,context,true).Code})";
        }
        if(SqlTypeRules.IsNull(expression.Type)){return this.Code(expression,context);}
        var type=Clr(expression.Type);
        var term=this.Value(expression,context);
        if(term.Type==DateOnly){return $"{F}.SqlTemporal.FromDateOnly({term.Code})";}
        if(term.Type=="string"||term.Type==type&&term.Nullable&&!term.Stored){return Wrap(term,Unary);}
        return $"({type}?){Wrap(term,Unary)}";
    }
}
