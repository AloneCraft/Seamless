using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

internal sealed partial class OracleWriter{
    private protected override string Expression(NativeExpression expression,string? qualifier=null){
        var text=expression switch{
            NativeConstantExpression constant=>this.Literal(constant.Value),
            NativeUnaryExpression{Operator:"!"} unary=>this.Not(unary,qualifier),
            NativeUnaryExpression{Operator:"-"} unary=>this.Within(unary,"(-"+this.Number(unary.Operand,qualifier)+")"),
            NativeUnaryExpression unary=>throw new NotSupportedException("この演算子は Oracle の形で書けません。 "+unary.Operator),
            NativeBinaryExpression binary=>this.BinaryText(binary,qualifier),
            NativeGroupedAggregate or NativeWindowFunction or NativeScalarQuery=>this.Ungrouped(()=>this.Condition(()=>base.Expression(expression,qualifier))),
            NativeScalarCall call=>this.Call(call,qualifier),
            NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"ROWCOUNT"}]}=>this.ReadRowCount(),
            NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"TRANCOUNT"}]}=>this.ReadTransactionCount(),
            NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"IDENTITY"}]}=>this.ReadIdentity(true),
            NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:"SCOPE_IDENTITY"}]}=>this.ReadIdentity(false),
            NativeSqlOperator{Operator:"ErrorNumber" or "ErrorState" or "ErrorMessage"} error=>this.ErrorValue(error.Operator),
            NativeLocalExpression local=>this.Expression(local.Expression,qualifier),
            _=>base.Expression(expression,qualifier)
        };
        return this.groupKeys?.GetValueOrDefault(text)??text;
    }
    private string Not(NativeUnaryExpression unary,string? qualifier){
        var enclosing=this.exact;
        this.exact=true;
        try{return "(NOT "+this.Expression(unary.Operand,qualifier)+")";}finally{this.exact=enclosing;}
    }
    // WHERE や CASE の条件のように、不明と偽が同じになる所を書く。
    private T Condition<T>(Func<T> write){
        var enclosing=this.exact;
        this.exact=false;
        try{return write();}finally{this.exact=enclosing;}
    }
    private string Call(NativeScalarCall call,string? qualifier){
        var function=source.Function(call.Schema,call.Name)??throw new NotSupportedException("呼び出す関数の宣言が見つかりません。 "+call.Schema+"."+call.Name);
        if(function.Parameters.Length!=call.Arguments.Length){throw new NotSupportedException("引数の数が宣言と違います。 "+call.Schema+"."+call.Name);}
        var arguments=call.Arguments.Select((argument,index)=>{
            var expected=OracleTextStates.Parameter(function.Parameters[index]);
            var state=this.states.Get(argument);
            // 渡した NULL が、呼ばれた側で別の意味に読まれる。
            if(state.IsAmbiguous||state.Empty&&!expected.Empty){throw Ambiguous(call.Schema+"."+call.Name+" の引数 "+function.Parameters[index].Name);}
            return this.ConvertTo(argument,qualifier,ParameterType(function.Parameters[index]));
        });
        return this.Relation(call.Schema,call.Name)+(call.Arguments.IsEmpty?"":"("+string.Join(",",arguments)+")");
    }

    // ---- 定数 ----
    internal override string Literal(object? value)=>value switch{
        null=>"NULL",
        string text=>TextLiteral(text,national:true),
        char character=>TextLiteral(character.ToString(),national:true),
        bool boolean=>boolean?"TRUE":"FALSE",
        byte or sbyte or short or ushort or int or uint or long or ulong or decimal=>Signed(Convert.ToString(value,CultureInfo.InvariantCulture)!),
        float number when float.IsFinite(number)=>Signed(number.ToString("E8",CultureInfo.InvariantCulture)+"F"),
        double number when double.IsFinite(number)=>Signed(number.ToString("E16",CultureInfo.InvariantCulture)+"D"),
        byte[] bytes when bytes.Length<=maximumRaw=>bytes.Length==0?"NULL":"HEXTORAW('"+Convert.ToHexString(bytes)+"')",
        _=>throw new NotSupportedException("定数を Oracle の形で書けません。 "+value.GetType())
    };
    private static string Signed(string number)=>number.StartsWith('-')?"("+number+")":number;
    private static string TextLiteral(string text,bool national){
        if(text.Contains('\0',StringComparison.Ordinal)){throw new NotSupportedException("番号0の文字を含む定数は、Oracle の形で書けません。");}
        if(text.Length>(national?maximumNational:maximumText)){throw new NotSupportedException("Oracle の文字の定数は、2000文字までです。");}
        // 1文字の途中で切れた文字は、そのままでは送れないので、番号で書く。
        for(var index=0;index<text.Length;index++){
            if(!char.IsSurrogate(text[index])){continue;}
            if(!char.IsSurrogatePair(text,index)){
                return "UNISTR('"+string.Concat(text.Select(static character=>character is>=' ' and<='~' and not('\'' or '\\')?character.ToString():"\\"+((int)character).ToString("X4",CultureInfo.InvariantCulture)))+"')";
            }
            index++;
        }
        return (national?"N'":"'")+text.Replace("'","''",StringComparison.Ordinal)+"'";
    }

    /// <summary>
    /// 行の文字の値を、短い定数に分ける。全部をつなぐと、元の値になる。
    /// 改行のような文字は、流す道具が読み違えないように、番号で書く。
    /// </summary>
    internal static IEnumerable<string> Pieces(string text,bool national){
        var start=0;
        while(start<text.Length){
            var end=start;
            var control=char.IsControl(text[start]);
            while(end<text.Length&&end-start<pieceLength&&char.IsControl(text[end])==control){end+=char.IsHighSurrogate(text[end])?2:1;}
            yield return !control?(national?"N'":"'")+text[start..end].Replace("'","''",StringComparison.Ordinal)+"'"
                :national?"UNISTR('"+string.Concat(text[start..end].Select(static character=>"\\"+((int)character).ToString("X4",CultureInfo.InvariantCulture)))+"')"
                :string.Join("||",text[start..end].Select(static character=>"CHR("+((int)character).ToString(CultureInfo.InvariantCulture)+")"));
            start=end;
        }
    }
    // 1つの定数に書く長さ。sqlplus が受け取れる1行の長さ(4999)を、日本語でも超えないようにする。
    private const int pieceLength=500;

    // ---- NULL と空の文字列 ----
    /// <summary>元の値が NULL でない、という条件。必ず値があれば null。</summary>
    private string? Present(NativeExpression expression,string? qualifier=null){
        var sources=new List<string>();
        this.Sources(expression,qualifier,sources);
        return sources.Count==0?null:string.Join(" AND ",sources.Distinct().Select(static text=>text+" IS NOT NULL"));
    }
    /// <summary>元の値が NULL である、という条件。</summary>
    private string IsNull(NativeExpression expression,string? qualifier){
        var sources=new List<string>();
        this.Sources(expression,qualifier,sources);
        return sources.Count==0?"(1=0)":"("+string.Join(" OR ",sources.Distinct().Select(static text=>text+" IS NULL"))+")";
    }
    /// <summary>どれかが NULL なら、元の値も NULL になる、という Oracle の式の並び。空の文字列になっただけの NULL は含めない。</summary>
    private void Sources(NativeExpression expression,string? qualifier,List<string> sources){
        var state=this.states.Get(expression);
        if(!state.Null){return;}
        // つないだ値は、どれかが NULL のときだけ NULL になる。つないだ形のまま調べると、つなぐたびに SQL が2倍になる。
        if(expression is NativeSqlOperator{Operator:"Concat"} joined){
            foreach(var operand in joined.Operands){this.Sources(operand,qualifier,sources);}
            return;
        }
        // 空の文字列にならない値の NULL は、元の NULL。
        if(!state.Empty){
            sources.Add(this.Expression(expression,qualifier));
            return;
        }
        switch(expression){
            case NativeSqlConversion conversion:
                this.Sources(conversion.Operand,qualifier,sources);
                return;
            case NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:"LTRIM" or "RTRIM" or "TRIM" or "UPPER" or "LOWER" or "SUBSTRING" or "LEFT" or "RIGHT" or "REPLACE" or "REPLICATE" or "SPACE"},..]} function:
                foreach(var operand in function.Operands[1..]){this.Strict(function,operand,qualifier,sources);}
                return;
            case NativeSqlOperator{Operator:"LTrim" or "RTrim" or "Substring" or "Left" or "Right" or "Replace" or "Replicate" or "Concat"} function:
                foreach(var operand in function.Operands){this.Strict(function,operand,qualifier,sources);}
                return;
            case NativeSqlOperator{Operator:"Collate" or "GroupCollation",Operands:[var operand,_]}:
                this.Sources(operand,qualifier,sources);
                return;
            case NativeSqlOperator{Operator:"Case" or "IntegerSwitch",Operands:var operands}:
                sources.Add("(CASE "+string.Concat(Enumerable.Range(0,operands.Length/2).Select(index=>"WHEN "+this.Condition(()=>this.Expression(operands[index*2],qualifier))+" THEN "+Mark(operands[index*2+1])+" "))+"ELSE "+Mark(operands[^1])+" END)");
                return;
            case NativeSqlOperator{Operator:"Coalesce" or "IsNullValue" or "NonNullLiteral",Operands:[var first,var second]}:
                sources.Add("COALESCE("+Mark(first)+","+Mark(second)+")");
                return;
            default:throw Ambiguous(expression is NativeColumnExpression column?column.Name:"");
        }
        // 元の値があれば 1、NULL なら NULL。
        string Mark(NativeExpression value)=>value is NativeConstantExpression{Value:null}?"NULL":this.Present(value,qualifier) is{} present?"(CASE WHEN "+present+" THEN 1 END)":"1";
    }
    // 引数のどれかが NULL なら NULL になる関数。負の回数のように、ほかの理由でも NULL になる形は断る。
    private void Strict(NativeSqlOperator function,NativeExpression operand,string? qualifier,List<string> sources){
        var name=function.Operator=="Function"?(string)((NativeConstantExpression)function.Operands[0]).Value!:function.Operator;
        if(name.ToUpperInvariant() is "REPLICATE" or "SPACE"&&operand==function.Operands[^1]&&OracleTextStates.Whole(operand) is not>=0){throw Ambiguous(name);}
        this.Sources(operand,qualifier,sources);
    }
    // 後ろの空白を落とした値が空なら、空白1つにして、NULL と分ける。空白を落とした値は空白で終わらないので、ほかの値とは重ならない。
    private string Filled(OracleTextState state,string text,string trimmed,Func<string?> present,bool national){
        var filled="NVL("+trimmed+","+(national?"N' '":"' '")+")";
        return !state.Null?filled:"(CASE WHEN "+(state.Empty?present():text+" IS NOT NULL")+" THEN "+filled+" END)";
    }
    // 後ろの空白も比べるとき。前に1文字足して、空の文字列と NULL を分ける。
    private string Marked(NativeExpression expression,string text)=>"(CASE WHEN "+(this.Present(expression)??"1=1")+" THEN N'x'||"+text+" END)";

    // ---- 比較 ----
    private string BinaryText(NativeBinaryExpression binary,string? qualifier){
        if(binary.Operator is "&&" or "||"){return "("+this.Expression(binary.Left,qualifier)+(binary.Operator=="&&"?" AND ":" OR ")+this.Expression(binary.Right,qualifier)+")";}
        if(!binary.UsesSqlNullSemantics&&binary.Operator is "==" or "!="){
            var operand=binary.Right is NativeConstantExpression{Value:null}?binary.Left:binary.Left is NativeConstantExpression{Value:null}?binary.Right:null;
            if(operand is not null){return binary.Operator=="=="?this.IsNull(operand,qualifier):"("+(this.Present(operand,qualifier)??"1=1")+")";}
        }
        if(binary.OrdinalText){return this.Same(binary.Operator=="!=",binary.Left,binary.Right,qualifier);}
        var operation=binary.Operator switch{"==" or "="=>"=","!="=>"<>","<" or "<=" or ">" or ">="=>binary.Operator,_=>throw new NotSupportedException("この演算子は Oracle の形で書けません。 "+binary.Operator)};
        if((this.ErrorComparison(operation,binary.Left,binary.Right)??this.ErrorComparison(operation switch{"<"=>">","<="=>">=",">"=>"<",">="=>"<=",_=>operation},binary.Right,binary.Left)) is{} known){return known;}
        return this.Comparison(operation,binary.Left,this.Expression(binary.Left,qualifier),binary.Right,this.Expression(binary.Right,qualifier),binary.SqlCollation??binary.Text?.Collation,binary.Text?.IgnoresTrailingSpaces,qualifier);
    }
    private protected override void Compare(NativeBinaryExpression binary,ref string left,ref string right)=>throw new InvalidOperationException();
    private protected override string SameText(string left,string right)=>throw new InvalidOperationException();
    // 結合のキーは、左右で別の行を読む。式はもう書いてあるので、NULL の意味が分かれば足りる。
    private protected override string KeyEquals(NativeJoinKey key,string left,string right)=>this.Condition(()=>this.Comparison("=",key.Left,left,key.Right,right,null,null,null));
    /// <summary>C# の == と同じ比べ方。空白や大文字・小文字も区別し、NULL どうしは等しい。答えは必ず真か偽になる。</summary>
    private string Same(bool different,NativeExpression left,NativeExpression right,string? qualifier){
        var (first,second)=(this.states.Get(left),this.states.Get(right));
        if(first.IsAmbiguous||second.IsAmbiguous){throw Ambiguous("");}
        if(first.Large||second.Large){throw new NotSupportedException("長い文字(CLOB)は、Oracle では比べることができません。");}
        var (a,b)=(this.Ordinal(left,qualifier),this.Ordinal(right,qualifier));
        // 比べ方は両側に書く。片側だけだと、Oracle が反対側の列を、比べ方の付いた索引の列に置き換えて、比べ方がぶつかったというエラーにすることがある。
        var rule=right is NativeConstantExpression?"":" COLLATE BINARY";
        // 空の文字列と NULL は、どちらも NULL になるが、等しくない。
        var together=first.Null&&second.Null||first.Empty&&second.Empty;
        var (x,y)=(first.Null||first.Empty,second.Null||second.Empty);
        // 否定の中では、不明を偽と区別しなければならない。
        string Known(string condition)=>this.exact&&(x||y)?"("+condition+" IS TRUE)":condition;
        if(!different){
            var equal=a+" COLLATE BINARY="+b+rule;
            if(together){return Known("("+equal+" OR "+a+" IS NULL AND "+b+" IS NULL)");}
            return Known("("+equal+")");
        }
        var result=a+" COLLATE BINARY<>"+b+rule;
        if(x&&y){return Known("("+result+" OR "+a+" IS NULL"+(together?" AND "+b+" IS NOT NULL OR "+a+" IS NOT NULL AND ":" OR ")+b+" IS NULL)");}
        return Known("("+result+(x?" OR "+a+" IS NULL":y?" OR "+b+" IS NULL":"")+")");
    }
    // 定数と長さの決まった文字どうしの比較では、Oracle は後ろの空白を無視する。長さの変わる文字にしてから比べる。
    private string Ordinal(NativeExpression expression,string? qualifier){
        var type=this.types.Get(expression);
        var text=this.Text(expression,this.Expression(expression,qualifier));
        return expression is NativeConstantExpression{Value:not null}||type.Name is "char" or "nchar"?"CAST("+text+" AS "+(SqlTypeRules.IsUnicode(type)?"NVARCHAR2(2000)":"VARCHAR2(4000)")+")":text;
    }
    private string Comparison(string operation,NativeExpression left,string leftText,NativeExpression right,string rightText,string? collation,bool? ignoresTrailingSpaces,string? qualifier){
        var (first,second)=(this.types.Get(left),this.types.Get(right));
        if(SqlTypeRules.IsNull(first)||SqlTypeRules.IsNull(second)){return "("+leftText+operation+rightText+")";}
        if(SqlTypeRules.IsString(first)&&SqlTypeRules.IsString(second)){return this.TextComparison(operation,left,leftText,right,rightText,collation,ignoresTrailingSpaces,qualifier);}
        // bit と 0・1 の比較は、真偽どうしの比較にする。
        if(first.Name=="bit"&&Flag(right) is{} flag){return "("+leftText+operation+flag+")";}
        if(second.Name=="bit"&&Flag(left) is{} other){return "("+other+operation+rightText+")";}
        var common=SqlTypeRules.Common(first,second);
        if(SqlTypeRules.IsBinary(common)||common.Name is "sql_variant" or "xml"){throw new NotSupportedException("比べ方が製品で違うため、比べられません。 "+common);}
        if(common.Name=="uniqueidentifier"&&operation is not ("=" or "<>")){throw new NotSupportedException("uniqueidentifier の大小は、製品で違います。");}
        if(!WholeSeconds(left)&&!WholeSeconds(right)){RequireSameDigits(left,first,right,second);}
        // 同じ種類の値は Oracle もそのまま比べる。浮動小数だけは、もう片方を同じ型にする。
        var plain=SqlTypeRules.IsExactNumeric(first)&&SqlTypeRules.IsExactNumeric(second)||SqlTypeRules.IsTemporal(first)&&SqlTypeRules.IsTemporal(second)||first.Name==second.Name;
        if(plain){return "("+leftText+operation+rightText+")";}
        if(SqlTypeRules.IsString(first)!=SqlTypeRules.IsString(second)&&!SqlTypeRules.IsInteger(common)&&common.Name!="float"
            &&(SqlTypeRules.IsString(first)?left:right) is var word&&word is not NativeConstantExpression{Value:string}&&!(SqlTypeRules.IsTemporal(common)&&Written(word) is not null)){
            throw new NotSupportedException("文字と "+common+" の比較は、文字の読み方が製品で違うため書けません。");
        }
        return "("+this.ConvertValue(left,leftText,first,common,this.states.Get(left))+operation+this.ConvertValue(right,rightText,second,common,this.states.Get(right))+")";

        static string? Flag(NativeExpression expression)=>expression is NativeConstantExpression{Value:var value}?value switch{true or 1=>"TRUE",false or 0=>"FALSE",_=>null}:null;
    }
    private string TextComparison(string operation,NativeExpression left,string leftText,NativeExpression right,string rightText,string? collation,bool? ignoresTrailingSpaces,string? qualifier){
        var (first,second)=(this.types.Get(left),this.types.Get(right));
        if(collation=="DATABASE_DEFAULT"){collation=source.DefaultCollation;}
        if(collation is null&&first.Collation is not null&&second.Collation is not null&&!first.Collation.Equals(second.Collation,StringComparison.OrdinalIgnoreCase)){
            throw new NotSupportedException("照合順序の違う文字どうしは比べられません。 "+first.Collation+","+second.Collation);
        }
        collation??=first.Collation??second.Collation??source.DefaultCollation;
        var trims=ignoresTrailingSpaces??SqlCollation.Get(collation).IgnoresTrailingSpaces;
        var rule=" COLLATE "+OracleCollation.Name(collation);
        // 定数は左に置かない形にそろえる。
        if(left is NativeConstantExpression&&right is not NativeConstantExpression){
            (left,leftText,right,rightText,first,second)=(right,rightText,left,leftText,second,first);
            operation=operation switch{"<"=>">","<="=>">=",">"=>"<",">="=>"<=",_=>operation};
        }
        var (a,b)=(this.states.Get(left),this.states.Get(right));
        // 空の文字列と等しいかは、長さで分かる。
        if(a.Large&&operation is "=" or "<>"&&right is NativeConstantExpression{Value:string blank}&&(trims?blank.TrimEnd(' '):blank).Length==0){
            return "(LENGTH("+(trims?"RTRIM("+leftText+")":leftText)+")"+operation+"0)";
        }
        if(a.Large||b.Large){throw new NotSupportedException("長い文字(CLOB)は、Oracle では比べることができません。");}
        // 片方だけでも切られない長さなら、違いは切られる前の所に必ずある。
        if(a.Long&&b.Long){(leftText,rightText)=(this.Comparable(a,leftText,OracleCollation.Name(collation)),this.Comparable(b,rightText,OracleCollation.Name(collation)));}
        var national=SqlTypeRules.IsUnicode(first)||SqlTypeRules.IsUnicode(second)&&!(right is NativeConstantExpression{Value:var known}&&known is string or char&&known.ToString()!.All(char.IsAscii));
        if(right is NativeConstantExpression{Value:string or char} constant){
            var text=trims?constant.Value.ToString()!.TrimEnd(' '):constant.Value.ToString()!;
            var value=trims?"RTRIM("+leftText+")":this.Text(left,leftText);
            var empties=a.Empty||trims;
            if(text.Length==0){return this.EmptyComparison(operation,left,value,a,qualifier);}
            // 定数は空でないので、空の行の答えは「偽」か「真」に決まっている。偽でよければ、NULL との比較のままでよい。
            if(!empties||!this.exact&&operation is "=" or ">" or ">="){
                return "("+(trims||left is NativeColumnExpression or NativeParameterExpression?value:"CAST("+value+" AS "+(SqlTypeRules.IsUnicode(first)?"NVARCHAR2(2000)":"VARCHAR2(4000)")+")")+rule+operation+TextLiteral(text,national)+")";
            }
            if(!trims){return "("+this.Prefixed(left,leftText,a,qualifier)+rule+operation+TextLiteral("x"+text,national:true)+")";}
            return "("+this.Filled(a,leftText,value,()=>this.Present(left,qualifier),SqlTypeRules.IsUnicode(first))+rule+operation+TextLiteral(text,national)+")";
        }
        // ここから先は、両側とも定数ではない。比べ方は両側に書く(理由は Same と同じ)。
        if(trims){return "("+Side(left,leftText,a,first)+rule+operation+Side(right,rightText,b,second)+rule+")";}
        if(!a.Empty&&!b.Empty){return "("+this.Text(left,leftText)+rule+operation+this.Text(right,rightText)+rule+")";}
        return "("+this.Prefixed(left,leftText,a,qualifier)+rule+operation+this.Prefixed(right,rightText,b,qualifier)+rule+")";

        string Side(NativeExpression expression,string text,OracleTextState state,SqlTypeDescriptor type)=>
            this.Filled(state,text,"RTRIM("+text+")",()=>this.Present(expression,qualifier),SqlTypeRules.IsUnicode(type));
    }
    private string Prefixed(NativeExpression expression,string text,OracleTextState state,string? qualifier){
        text="N'x'||"+this.Text(expression,text);
        return state.Null?"(CASE WHEN "+(this.Present(expression,qualifier)??"1=1")+" THEN "+text+" END)":"("+text+")";
    }
    // 空の文字列との比較。value は、比べる形にした値。
    private string EmptyComparison(string operation,NativeExpression left,string value,OracleTextState state,string? qualifier){
        var present=state.Null?this.Present(left,qualifier):null;
        if(this.exact&&present is not null){
            // 元が NULL なら「不明」になる形で書く。
            return "((CASE WHEN "+present+" THEN CASE WHEN "+value+" IS NULL THEN 0 ELSE 1 END END)"+operation+"0)";
        }
        var guard=present is null?"":present+" AND ";
        return operation switch{
            "=" or "<="=>"("+guard+value+" IS NULL)",
            "<>" or ">"=>"("+value+" IS NOT NULL)",
            ">="=>"("+(present??"1=1")+")",
            _=>"(1=0)"
        };
    }

    // ---- 文字の値 ----
    // 比べ方を書いた式の答えには、その比べ方が付いてくる。ビューの列にはできないので、既定に戻す。
    private const string plain=" COLLATE USING_NLS_COMP";
    private string Text(NativeExpression expression,string text){
        var type=this.types.Get(expression);
        return SqlTypeRules.IsString(type)||SqlTypeRules.IsNull(type)?text:throw new NotSupportedException("文字ではない値を、文字として使っています。 "+type);
    }
    // NVARCHAR2 は、文字数を UTF-16 で数える。補助文字(絵文字など)を1文字と数える照合順序(_SC、_140_)とは合わない。
    private void RequireUtf16(NativeExpression expression,string? collation=null){
        var type=this.types.Get(expression);
        collation??=this.Collation(type);
        if(SqlTypeRules.IsUnicode(type)&&(collation.Contains("_SC",StringComparison.OrdinalIgnoreCase)||collation.Contains("_140_",StringComparison.Ordinal))&&!this.IsAscii(expression)){
            throw new NotSupportedException("絵文字を1文字と数える照合順序の文字数は、Oracle の NVARCHAR2 とは数え方が違います。 "+collation);
        }
    }
    // 補助文字も、varchar に入らない文字も現れないと分かる値。
    private bool IsAscii(NativeExpression expression)=>expression switch{
        NativeConstantExpression{Value:var value}=>value is not (string or char)||value.ToString()!.All(char.IsAscii),
        NativeSqlConversion conversion=>!SqlTypeRules.IsString(this.types.Get(conversion.Operand))||this.IsAscii(conversion.Operand),
        NativeSqlOperator{Operator:"Case",Operands:[_,var first,var second]}=>this.IsAscii(first)&&this.IsAscii(second),
        NativeSqlOperator{Operator:"IntegerSwitch"} choice=>choice.Operands.Where((_,index)=>index%2==1||index==choice.Operands.Length-1).All(this.IsAscii),
        NativeSqlOperator{Operator:"Concat" or "ConcatStrings" or "Coalesce" or "IsNullValue" or "NonNullLiteral"} joined=>joined.Operands.All(this.IsAscii),
        _=>!SqlTypeRules.IsString(this.types.Get(expression))
    };
    // 補助の関数は NVARCHAR2 を返す。varchar の値は、VARCHAR2 に戻す。
    private static string Returned(string text,SqlTypeDescriptor type)=>SqlTypeRules.IsUnicode(type)?text:"TO_CHAR("+text+")";
    // どれかの引数が NULL のとき、Oracle の関数が NULL を返さない形を補う。
    private string Guarded(IEnumerable<NativeExpression> operands,string text,string? qualifier){
        var conditions=operands.Select(operand=>this.Present(operand,qualifier)).OfType<string>().Distinct().ToArray();
        return conditions.Length==0?text:"(CASE WHEN "+string.Join(" AND ",conditions)+" THEN "+text+" END)";
    }

    // ---- 計算 ----
    private string Number(NativeExpression expression,string? qualifier){
        var type=this.types.Get(expression);
        return SqlTypeRules.IsNumeric(type)?this.Expression(expression,qualifier):throw new NotSupportedException("数ではない値の計算は書けません。 "+type);
    }
    /// <summary>整数の式がとりうる範囲。桁あふれの確かめが要らない計算を見分ける。</summary>
    private (BigInteger Low,BigInteger High) Range(NativeExpression expression){
        if(expression is NativeConstantExpression{Value:byte or sbyte or short or ushort or int or uint or long or ulong} constant){
            var value=BigInteger.Parse(Convert.ToString(constant.Value,CultureInfo.InvariantCulture)!,CultureInfo.InvariantCulture);
            return(value,value);
        }
        var limits=Limits(this.types.Get(expression));
        var range=Calculated(expression) is{} found?found:limits;
        return(BigInteger.Max(range.Low,limits.Low),BigInteger.Min(range.High,limits.High));
    }
    private (BigInteger Low,BigInteger High)? Calculated(NativeExpression expression){
        switch(expression){
            case NativeUnaryExpression{Operator:"-"} unary when SqlTypeRules.IsInteger(this.types.Get(unary.Operand)):{
                var (low,high)=this.Range(unary.Operand);
                return(-high,-low);
            }
            case NativeSqlOperator{Operator:"Len"} or NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:"LEN" or "CHARINDEX"},..]}:return(0,1<<30);
            case NativeSqlOperator{Operator:"Add" or "Subtract" or "Multiply" or "Divide" or "Modulo",Operands:[var left,var right]} operation
                when SqlTypeRules.IsInteger(this.types.Get(left))&&SqlTypeRules.IsInteger(this.types.Get(right)):{
                var (a,b)=(this.Range(left),this.Range(right));
                switch(operation.Operator){
                    case "Add":return(a.Low+b.Low,a.High+b.High);
                    case "Subtract":return(a.Low-b.High,a.High-b.Low);
                    case "Multiply":{
                        BigInteger[] products=[a.Low*b.Low,a.Low*b.High,a.High*b.Low,a.High*b.High];
                        return(products.Min(),products.Max());
                    }
                    case "Modulo":return a.Low>=0?(0,a.High):(a.Low,BigInteger.Max(a.High,0));
                    default:
                        // -1 で割るときだけ、割る前より大きくなる。
                        return b.Low<=-1&&b.High>=-1?(BigInteger.Min(a.Low,-a.High),BigInteger.Max(a.High,-a.Low)):(BigInteger.Min(a.Low,0),BigInteger.Max(a.High,0));
                }
            }
            default:return null;
        }
    }
    private static (BigInteger Low,BigInteger High) Limits(SqlTypeDescriptor type)=>type.Name switch{
        "bit"=>(0,1),"tinyint"=>(byte.MinValue,byte.MaxValue),"smallint"=>(short.MinValue,short.MaxValue),"int"=>(int.MinValue,int.MaxValue),"bigint"=>(long.MinValue,long.MaxValue),
        _=>throw new NotSupportedException("整数ではありません。 "+type)
    };
    // 整数の計算が型の範囲を超えうるときだけ、確かめる関数で包む。Oracle の数は、範囲を超えても止まらない。
    private string Within(NativeExpression expression,string text){
        var type=this.types.Get(expression);
        if(SqlTypeRules.IsMoney(type)){return this.Money(text,type);}
        if(!SqlTypeRules.IsInteger(type)){return text;}
        var limits=Limits(type);
        return this.Calculated(expression) is{} range&&range.Low>=limits.Low&&range.High<=limits.High?text:this.Checked(text,type);
    }
    // 表の決まりの中では、パッケージの関数を呼べない。範囲を超えたら、大きすぎる数を作って、桁あふれ(ORA-01426)で止める。
    private static string Limited(string text,decimal low,decimal high)=>FormattableString.Invariant($"(CASE WHEN {text} NOT BETWEEN {low} AND {high} THEN (ABS({text})+10)*1E125 ELSE {text} END)");
    private string Checked(string text,SqlTypeDescriptor type)=>this.constraint?Limited(text,(decimal)Limits(type).Low,(decimal)Limits(type).High):this.Support(type.Name switch{"tinyint"=>"to_tinyint","smallint"=>"to_smallint","int"=>"to_int",_=>"to_bigint"},text);
    private string Money(string text,SqlTypeDescriptor type)=>this.constraint?type.Name=="money"?Limited("ROUND("+text+",4)",-922337203685477.5808m,922337203685477.5807m):Limited("ROUND("+text+",4)",-214748.3648m,214748.3647m):this.Support(type.Name=="money"?"to_money":"to_smallmoney",text);
    private static bool IsNonZero(NativeExpression expression)=>expression switch{
        NativeConstantExpression{Value:not null and not string and not bool and var value}=>Convert.ToDouble(value,CultureInfo.InvariantCulture)!=0,
        NativeSqlConversion{Operand:NativeConstantExpression{Value:int or long or short or byte} constant}=>Convert.ToInt64(constant.Value,CultureInfo.InvariantCulture)!=0,
        NativeUnaryExpression{Operator:"-"} unary=>IsNonZero(unary.Operand),
        _=>false
    };
    /// <summary>桁の決まりの無い数か。C# は、変数に入れるだけでは丸めないので、値が型の桁より細かいことがある。</summary>
    private static bool IsOpen(SqlTypeDescriptor type)=>type is{Name:"decimal",Precision:38,Scale:19};
    /// <summary>変数の型。桁の決まりの無い数は、桁を決めずに持つ。</summary>
    private static string VariableType(SqlTypeDescriptor type)=>IsOpen(type)?"NUMBER":Type(type);
    // 型の桁より細かい値になりうるか。列、変数、集計、関数の答えも、丸めない掛け算の答えを持っていることがある。
    private bool Keeps(NativeExpression value)=>value switch{
        NativeSqlOperator{Operator:NativeSqlOperator.OpenMultiply}=>true,
        NativeSqlOperator{Operator:"Add" or "Subtract",Operands:[var left,var right]} operation=>this.Keeps(operation,left,right),
        NativeSqlOperator{Operator:"Case" or "Coalesce"} operation=>operation.Operands.Any(this.Keeps),
        NativeUnaryExpression{Operator:"-"} unary=>this.Keeps(unary.Operand),
        NativeSqlConversion=>false,
        _=>IsOpen(this.types.Get(value))
    };
    // 小数の桁が減る足し引きは、C# に桁を決める変換が書いてある。
    private bool Keeps(NativeSqlOperator sum,NativeExpression left,NativeExpression right)=>
        (this.Keeps(left)||this.Keeps(right))&&SqlTypeRules.Shape(this.types.Get(sum)).Scale>=Math.Max(SqlTypeRules.Shape(this.types.Get(left)).Scale,SqlTypeRules.Shape(this.types.Get(right)).Scale);
    // Oracle の数は、掛け算の途中で小数の桁を減らさない。
    private protected override bool WritesOpenMultiply=>true;
    private string Arithmetic(string operation,NativeSqlOperator expression,string? qualifier){
        var type=this.types.Get(expression);
        var (left,right)=(expression.Operands[0],expression.Operands[1]);
        if(!SqlTypeRules.IsNumeric(type)){throw new NotSupportedException("数ではない値の計算は書けません。 "+type);}
        var approximate=type.Name is "float" or "real";
        if(approximate&&operation=="Modulo"){throw new NotSupportedException("float の余りは、書けません。");}
        var (a,b)=(Side(left),Side(right));
        if(operation==NativeSqlOperator.OpenMultiply){return "("+a+"*"+b+")";}
        var symbol=operation switch{"Add"=>"+","Subtract"=>"-","Multiply"=>"*","Divide"=>"/",_=>"%"};
        if(approximate){
            // 浮動小数は、0で割っても桁があふれても止まらず、無限大になる。
            return operation=="Divide"&&!IsNonZero(right)?this.Support(type.Name=="float"?"divide_double":"divide_real",a,b):this.Finite("("+a+symbol+b+")",type);
        }
        if(operation=="Modulo"){return IsNonZero(right)?"MOD("+a+","+b+")":this.Support("modulo",a,b);}
        var (first,second)=(this.types.Get(left),this.types.Get(right));
        if(operation=="Divide"){
            // 38桁までなら、割り算の丸めは切り捨てる桁に届かない。
            if(SqlTypeRules.IsInteger(type)){return this.Within(expression,"TRUNC("+a+"/"+b+")");}
            return this.Quotient(a,b,Digits(left,first),Digits(right,second),type);
        }
        var text="("+a+symbol+b+")";
        if(SqlTypeRules.IsInteger(type)){return this.Within(expression,text);}
        if(operation=="Multiply"){
            var (x,y)=(Digits(left,first),Digits(right,second));
            var scale=(int)(type.Scale??0);
            // Oracle の数は、小数点から2桁ずつ、20組まで持つ。答えの型に入る値が必ず20組に収まれば、丸める前の値は正確である。
            if(x.Precision+y.Precision>38&&(38-scale+1)/2+(x.Scale+y.Scale+1)/2>20){throw new NotSupportedException("掛け算の途中の桁が多すぎるため、Oracle では同じ答えになりません。 "+first+"×"+second);}
        }
        if(SqlTypeRules.IsMoney(type)){return this.Money(text,type);}
        // 38桁に入らない分は、SQL Server が小数の桁を減らす。
        return type.Precision==38&&!(operation is "Add" or "Subtract"&&this.Keeps(expression,left,right))?"CAST("+text+" AS "+Type(type)+")":text;
        string Side(NativeExpression operand){
            var from=this.types.Get(operand);
            var value=this.Expression(operand,qualifier);
            if(SqlTypeRules.IsNull(from)){return "NULL";}
            if(SqlTypeRules.IsString(from)&&!SqlTypeRules.IsInteger(type)&&!approximate){throw new NotSupportedException("文字と "+type+" の計算は、文字の読み方が製品で違うため書けません。");}
            if(SqlTypeRules.IsInteger(type)||approximate||from.Name=="bit"){return this.ConvertValue(operand,value,from,from.Name=="bit"&&!approximate?SqlTypeRules.Int:type,this.states.Get(operand));}
            return value;
        }
    }
    // 小数の、全体の桁と小数の桁。
    private static (int Precision,int Scale) Digits(NativeExpression expression,SqlTypeDescriptor type)=>OracleTextStates.Whole(expression) is{} number
        ?(Math.Abs(number).ToString(CultureInfo.InvariantCulture).Length,0):type.Name switch{
            "tinyint"=>(3,0),"smallint"=>(5,0),"int"=>(10,0),"bigint"=>(19,0),"bit" or "null"=>(1,0),"money"=>(19,4),"smallmoney"=>(10,4),_=>(type.Precision??18,type.Scale??0)
        };
    // SQL Server の小数の割り算は、決まった桁で切り捨てる。Oracle は約40桁で丸めるので、丸めが切り捨てる桁に届くときは、関数で確かめる。
    private string Quotient(string left,string right,(int Precision,int Scale) first,(int Precision,int Scale) second,SqlTypeDescriptor type){
        var scale=(int)(type.Scale??0);
        var exact=first.Precision-first.Scale+second.Scale+scale+second.Precision<=38;
        var text=exact?FormattableString.Invariant($"TRUNC({left}/{right},{scale})"):this.Support("divide",left,right,scale.ToString(CultureInfo.InvariantCulture));
        return SqlTypeRules.IsMoney(type)?this.Money(text,type):type.Precision==38?"CAST("+text+" AS "+Type(type)+")":text;
    }
    private string Finite(string text,SqlTypeDescriptor type)=>this.Support(type.Name=="real"?"finite_real":"finite",text);
    private protected override string PartitionKey(NativeExpression key,string? qualifier)=>this.RowKey(key,this.Expression(key,qualifier),"組に分ける");
    private protected override string Aggregate(string function,NativeExpression? operand,string text,bool distinct){
        if(function is "COUNT" or "COUNT_BIG"){
            if(operand is null){return "COUNT(*)"+this.Over;}
            var counted=this.states.Get(operand);
            // 空の文字列は NULL になっているので、そのまま数えると抜ける。
            // 後ろの空白を区別する比べ方では、空の文字列は NULL のままになり、数えられない。前に1文字を付けて数える。
            if(distinct&&counted.Empty&&!this.Trims(this.types.Get(operand))&&!counted.Large){return "COUNT(DISTINCT "+this.Marked(operand,text)+" COLLATE "+OracleCollation.Name(this.Collation(this.types.Get(operand)))+")";}
            return "COUNT("+(distinct?"DISTINCT "+this.RowKey(operand,text,"数える"):!counted.Empty?text:counted.Null?"CASE WHEN "+this.Present(operand)+" THEN 1 END":"*")+")"+this.Over;
        }
        var type=this.types.Get(operand!);
        var result=NativeExpressionTypes.Aggregate(function,type)??throw new NotSupportedException("この型は集約できません。 "+type);
        if(function is "MIN" or "MAX"){
            if(type.Name is "bit" or "uniqueidentifier"||SqlTypeRules.IsBinary(type)){throw new NotSupportedException("この型の最小と最大は、Oracle の形で書けません。 "+type);}
            if(!SqlTypeRules.IsString(type)){return function+"("+text+")"+this.Over;}
            var state=this.states.Get(operand!);
            if(state.Large){throw new NotSupportedException("長い文字(CLOB)は、Oracle では比べることができません。");}
            if(state.IsAmbiguous){throw Ambiguous(function);}
            text=this.Comparable(state,text,OracleCollation.Name(this.Collation(type)));
            var extreme="("+function+"("+text+" COLLATE "+OracleCollation.Name(this.Collation(type))+")"+this.Over+plain+")";
            // 空の文字列は一番小さい。NULL になっているので、そのままの MIN は飛ばして次の値を返す。
            return function=="MIN"&&state.Empty?"(CASE WHEN COUNT(*)"+this.Over+"=COUNT("+text+")"+this.Over+" THEN "+extreme+" END)":extreme;
        }
        if(type.Name=="real"){text="CAST("+text+" AS BINARY_DOUBLE)";}
        var values=(distinct?"DISTINCT ":"")+text;
        var (total,count)=("SUM("+values+")"+this.Over,"COUNT("+values+")"+this.Over);
        var sum=total;
        sum=result.Name switch{"int" or "bigint"=>this.Checked(sum,result),"money"=>this.Money(sum,result),"float"=>this.Finite(sum,result),_=>sum};
        if(function=="SUM"){return sum;}
        return result.Name switch{
            "int" or "bigint"=>"TRUNC("+sum+"/"+count+")",
            "float"=>"("+sum+"/NULLIF("+count+",0))",
            _=>this.Quotient(total,count,(38,type.Scale??4),(19,0),result)
        };
    }

    // ---- 演算と関数 ----
    private protected override string Operator(NativeSqlOperator expression,string? qualifier){
        var operands=expression.Operands;
        switch(expression.Operator){
            case "Add" or "Subtract" or "Multiply" or NativeSqlOperator.OpenMultiply or "Divide" or "Modulo" when operands.Length==2:return this.Arithmetic(expression.Operator,expression,qualifier);
            // Oracle の || は、片方が NULL でももう片方を返す。
            case "Concat" when operands.Length==2:{
                // 3つ以上をつなぐ形は、1つの並びにする。
                var parts=Parts(expression).ToArray();
                return this.Guarded(parts,this.Chain(parts,[..parts.Select(operand=>this.Joinable(operand,qualifier,this.types.Get(expression),parts.Any(IsFilled)))],expression),qualifier);

                static IEnumerable<NativeExpression> Parts(NativeExpression value)=>value is NativeSqlOperator{Operator:"Concat",Operands.Length:2} both?both.Operands.SelectMany(Parts):[value];
            }
            case "ConcatStrings" when operands.Length>=2:return this.Function("CONCAT",null,operands,expression,qualifier);
            case "Round" or "Substring" or "Len" or "Replicate" or "LTrim" or "RTrim" or "Replace" or "DataLength" or "Left" or "Right" or "Year" or "Month" or "Day" or "GetDate":
                return this.Function(expression.Operator.ToUpperInvariant(),null,operands,expression,qualifier);
            case "DatePartYear" or "DatePartMonth" or "DatePartDay":return this.Function("DATEPART",expression.Operator[8..].ToLowerInvariant(),operands,expression,qualifier);
            case "DatePartIsoWeek":return this.Function("DATEPART","iso_week",operands,expression,qualifier);
            case "DateDiffYear":return this.Function("DATEDIFF","year",operands,expression,qualifier);
            case "DateAddMillisecond":return this.Function("DATEADD","millisecond",operands,expression,qualifier);
            case "DateAddMonth":return this.Function("DATEADD","month",operands,expression,qualifier);
            case "Function" when operands is [NativeConstantExpression{Value:string name},NativeSqlOperator{Operator:"Keyword",Operands:[NativeConstantExpression{Value:string part}]},..]:
                return this.Function(name,DatePart(part),operands[2..],expression,qualifier);
            case "Function" when operands is [NativeConstantExpression{Value:string name},..]:return this.Function(name,null,operands[1..],expression,qualifier);
            case "Collate" or "GroupCollation" when operands is [var value,NativeConstantExpression{Value:string}]:
                // 比べ方は、比べる所で書く。値は変わらない。ここでは、同じ比べ方があることだけを確かめる。
                _=OracleCollation.Name(this.Collation(this.types.Get(expression)));
                return this.Text(value,this.Expression(value,qualifier));
            case "IsNull" when operands.Length==1:return this.IsNull(operands[0],qualifier);
            case "Exists" when operands is [NativeScalarQuery]:return "EXISTS "+this.Expression(operands[0],qualifier);
            case "BooleanValue" when operands.Length==1:return "(CASE WHEN "+this.Condition(()=>this.Expression(operands[0],qualifier))+" THEN TRUE ELSE FALSE END)";
            case "DecimalLiteral" when operands is [NativeConstantExpression{Value:decimal number}]:return this.Literal(number);
            case "Case" when this.states.NullIfEmpty(expression) is{} value:return this.ConvertTo(value,qualifier,this.types.Get(expression));
            case "Case" when operands.Length==3:return this.Choice(operands,expression,qualifier);
            case "IntegerSwitch" when operands.Length>=3&&operands.Length%2==1:return this.Choice(operands,expression,qualifier);
            case "Coalesce" or "IsNullValue" or "NonNullLiteral" when operands.Length==2:{
                var type=this.types.Get(expression);
                if(SqlTypeRules.IsNull(this.types.Get(operands[0]))){return this.ConvertTo(operands[1],qualifier,type);}
                var (first,second)=(this.Chosen(operands[0],expression,qualifier),this.Chosen(operands[1],expression,qualifier));
                // 空の文字列は NULL になっているので、COALESCE では次の値に置き換わってしまう。
                if(this.states.Get(operands[0]).Empty){return this.Present(operands[0],qualifier) is{} present?"(CASE WHEN "+present+" THEN "+first+" ELSE "+second+" END)":first;}
                return "COALESCE("+first+","+second+")";
            }
            case "Grouping" when operands.Length==1:return "GROUPING("+this.Ungrouped(()=>this.GroupKey(operands[0]))+")";
            case "Like" or "AnsiLike" when operands is [var value,var pattern,NativeConstantExpression{Value:null or string} rule,NativeConstantExpression{Value:null or char} escape]:
                return this.Like(value,pattern,(string?)rule.Value,(char?)escape.Value,expression.Operator=="AnsiLike",qualifier);
            default:throw new NotSupportedException("この演算は、Oracle の形で書けません。 "+expression.Operator);
        }
    }
    // つなぐ文字の種類を、結果にそろえる。
    private string Joinable(NativeExpression operand,string? qualifier,SqlTypeDescriptor result,bool filled){
        // 文が空のとき、Oracle では NULL になる。必ず何かの文字とつなぐ所だけは、空のままでも同じ答えになる。
        if(filled&&IsErrorText(operand)){return this.ReadError("ErrorMessage");}
        var type=this.types.Get(operand);
        var text=this.Text(operand,this.Expression(operand,qualifier));
        return !SqlTypeRules.IsUnicode(result)&&operand is NativeConstantExpression{Value:string or char} constant?TextLiteral(constant.Value.ToString()!,national:false)
            :SqlTypeRules.IsUnicode(result)&&!SqlTypeRules.IsUnicode(type)&&!SqlTypeRules.IsNull(type)&&!this.states.Get(operand).Large?"TO_NCHAR("+text+")":text;
    }
    private string Chain(IReadOnlyList<NativeExpression> parts,string[] texts,NativeExpression expression){
        var type=this.types.Get(expression);
        if(!this.states.Get(expression).Large){return "("+string.Join("||",texts)+")";}
        // 短い文字どうしをつないだ所で、短い文字の長さを超えないようにする。
        if(!this.states.Get(parts[0]).Large){texts[0]=(SqlTypeRules.IsUnicode(type)?"TO_NCLOB(":"TO_CLOB(")+texts[0]+")";}
        var text="("+string.Join("||",texts)+")";
        // 長さの決まった文字どうしをつなぐと、SQL Server は nvarchar なら4000文字で切る。
        return type.Length is>0 and var limit&&parts.Sum(part=>(long)(this.types.Get(part).Length??1))>limit?FormattableString.Invariant($"SUBSTR({text},1,{limit})"):text;
    }
    // 1つの式で選ぶ値。長い文字と短い文字があれば、短い文字を長い文字にそろえる。
    private string Chosen(NativeExpression value,NativeExpression expression,string? qualifier){
        var type=this.types.Get(expression);
        if(!this.states.Get(expression).Large){return this.ConvertTo(value,qualifier,type);}
        if(!SqlTypeRules.IsString(type)&&!this.states.Get(value).Large&&value is not NativeConstantExpression{Value:null}){throw new NotSupportedException("長いバイト列(BLOB)と短いバイト列は、1つの式で選べません。");}
        var wide=IsLarge(type)?type:Widened(type);
        return this.Enlarged(value,this.ConvertTo(value,qualifier,wide),wide,qualifier);
    }
    private string Choice(ImmutableArray<NativeExpression> operands,NativeExpression expression,string? qualifier){
        var text=string.Concat(Enumerable.Range(0,operands.Length/2).Select(index=>"WHEN "+this.Condition(()=>this.Expression(operands[index*2],qualifier))+" THEN "+Value(operands[index*2+1])+" "));
        return "(CASE "+text+"ELSE "+Value(operands[^1])+" END)";
        string Value(NativeExpression value)=>value is NativeConstantExpression{Value:null}?"NULL":this.Chosen(value,expression,qualifier);
    }
    private string Like(NativeExpression value,NativeExpression pattern,string? collation,char? escape,bool ansi,string? qualifier){
        var type=this.types.Get(value);
        var state=this.states.Get(value);
        var text=this.Text(value,this.Expression(value,qualifier));
        var wanted=collation is null?this.Collation(type):collation=="DATABASE_DEFAULT"?source.DefaultCollation:collation;
        var rule=state.Large&&SqlCollation.Get(wanted).IsBinary?"":" COLLATE "+OracleCollation.Name(wanted);
        var national=SqlTypeRules.IsUnicode(type);
        var rules=SqlCollation.Get(wanted);
        if(state.Large&&!rules.IsBinary){throw new NotSupportedException("長い文字(CLOB)は、大文字と小文字などを区別しない LIKE で比べられません。");}
        // 濁点を別の文字で書いた値などは、Oracle の LIKE では答えが変わる。そういう文字が入りえない値と、番号で比べるときは、調べない。
        var letters=!rules.IsBinary&&(national||rules.CodePage!=1252)&&!this.IsAscii(value);
        var splits=rules.SplitsLastCharacter&&escape is null&&!ansi;
        // _ が絵文字の全体に合う決まり。NVARCHAR2 の LIKE の _ は、絵文字の半分に合う。LIKE4 も、% や ESCAPE があると半分に合うことがある。
        var whole=rules is{IsBinary:true,KeepsSurrogatePairs:true}&&national&&!this.IsAscii(value);
        if(pattern is NativeConstantExpression{Value:string constant}){
            // 打ち消しの印は、Oracle では % と _ と印そのものの前にだけ書ける。ほかの文字の前の印は外す。
            var written=new global::System.Text.StringBuilder();
            var (escaped,blank)=(false,constant.Length!=0);
            // [%] と [_] は、書いた文字に無い印で打ち消す。
            var mark=escape??"\\!#~|".FirstOrDefault(character=>!constant.Contains(character,StringComparison.Ordinal));
            // 書いた文字の最後に続く、打ち消していない % の始まり。
            var wild=0;
            var last=' ';
            // 表の決まりだけは、合わない行を断るので、長さの決まった形なら1文字ずつ比べて書ける。
            var classes=this.constraint&&escape is null&&!state.Large&&HasSet(constant,rules.IsBinary);
            if(classes){(last,blank)=('x',false);}
            // _ が、絵文字の全体に合うか。
            var points=false;
            for(var index=classes?constant.Length:0;index<constant.Length;index++){
                var character=constant[index];
                if(character==escape){
                    if(++index==constant.Length){throw new NotSupportedException("LIKE の最後の文字が、打ち消しの印です。");}
                    last=constant[index]==' '?' ':'x';
                    blank=false;
                    if(constant[index] is '%' or '_'||constant[index]==escape){
                        written.Append(escape);
                        escaped=true;
                    }
                    written.Append(constant[index]);
                    wild=written.Length;
                    continue;
                }
                // 1文字だけの [ ] は、その文字に合う。
                if(character=='['&&escape is null&&index+2<constant.Length&&constant[index+2]==']'&&constant[index+1] is not('^' or ']') and var only){
                    if(only is '%' or '_'){
                        if(mark=='\0'){throw new NotSupportedException("LIKE の [%] と [_] を打ち消す印に使える文字が、残っていません。");}
                        written.Append(mark);
                        escaped=true;
                    }
                    written.Append(only);
                    (last,blank,wild)=(only==' '?' ':'x',false,written.Length);
                    // 文字の途中で切れても合うのは、[ ] を使わない形だけ。
                    splits=false;
                    index+=2;
                    continue;
                }
                if(character=='['){throw new NotSupportedException("LIKE の [ ] の指定は、Oracle にはありません。");}
                // 絵文字の数え方の違いは、1文字に合う _ だけに出る。
                if(character=='_'){
                    if(whole){points=true;}
                    else if(this.constraint){this.RequireUtf16(value,wanted);}
                }
                blank&=character=='%';
                last=character;
                // Oracle の LIKE は、% の直後の _ を、合うはずの値にも合わないとすることがある。同じ意味の _% の順にする。
                if(character=='_'){written.Insert(wild++,character);continue;}
                written.Append(character);
                if(character!='%'){wild=written.Length;}
            }
            if(ansi&&last!='%'){
                // varchar の LIKE は、値の後ろに余った空白を無視する。空白にも合う終わり方では、どこまで余りかが決まらない。
                if(last is ' ' or '_'&&constant.Length>0){throw new NotSupportedException("空白か _ で終わる varchar の LIKE は、後ろの空白の扱いが違うため書けません。");}
                text="RTRIM("+text+")";
                state=state with{Empty=!state.Large};
            }
            if(constant.Length==0){
                if(state.Large){throw new NotSupportedException("長い文字(CLOB)と空の LIKE は書けません。");}
                return this.EmptyComparison("=",value,text,state with{Empty=true},qualifier);
            }
            var match=points?"REGEXP_LIKE("+text+rule+","+Pattern()+",'cn')":classes?Classes(constant,text,rule,national):text+rule+" LIKE "+Form(written.ToString())+Mark();
            if(letters&&!classes&&!blank){
                if(this.constraint){match=Settled();}
                else{match=this.Exactly(text,match,Form(written.ToString()),escaped?TextLiteral(mark.ToString(),true):"NULL",wanted,splits,OracleLetters.Joins(constant));}
            }
            if(!state.Empty){return "("+match+")";}
            // 空の文字列は NULL になっている。% だけの形は空にも合い、ほかの形は合わない。
            var present=state.Null?this.Present(value,qualifier):null;
            if(blank){return "("+(present??"1=1")+")";}
            return this.exact?"("+match+" AND ("+text+" IS NOT NULL"+(present is null?"":" OR NOT ("+present+")")+"))":"("+match+")";

            string Form(string characters)=>TextLiteral(characters,national||!constant.All(char.IsAscii));
            string Mark()=>escaped?" ESCAPE "+TextLiteral(mark.ToString(),national):"";
            // 正規表現の . は、絵文字の全体に合う。$ は最後の改行の前にも合うので、\z を使う。
            string Pattern(){
                var form=new global::System.Text.StringBuilder(@"\A");
                for(var index=0;index<written.Length;index++){
                    var character=written[index];
                    if(escaped&&character==mark){character=written[++index];}
                    else if(character is '%' or '_'){
                        form.Append(character=='%'?".*":".");
                        continue;
                    }
                    if(@"\.*+?|()[]{}^$".Contains(character,StringComparison.Ordinal)){form.Append('\\');}
                    form.Append(character);
                }
                // Oracle の正規表現は、512 バイトまで。
                return form.Length<=250?TextLiteral(form.Append(@"\z").ToString(),true):throw new NotSupportedException("長すぎる LIKE の形は、Oracle の形で書けません。");
            }
            // 表の決まりの中では、補助の関数を呼べない。2つに分けて書いた文字を、1文字の形にまとめてから比べる。まとめられずに決まらない値は、行を断る。
            string Settled(){
                var composed=written.ToString().Normalize(global::System.Text.NormalizationForm.FormC);
                if(OracleLetters.Joins(composed)){throw new NotSupportedException("前の文字に付く文字のある LIKE は、制約と計算列では、Oracle の形で書けません。");}
                var special=OracleLetters.Special(text,false);
                var joined="COMPOSE("+text+")"+rule+" LIKE "+Form(composed)+Mark();
                var settled=OracleLetters.Special("COMPOSE("+text+")",false);
                // 「文字と最後の %」だけの型は、文字と、それに付く濁点などの間で切れても合う。
                var prefix=splits&&composed.Length>1&&composed.IndexOfAny(['%','_'])==composed.Length-1&&composed[^1]=='%';
                var cut=prefix?" OR "+text+" COLLATE BINARY LIKE "+Form(composed):"";
                this.unsettled.Add("NOT "+special+" OR NOT "+settled+(prefix?" AND (NOT "+text+rule+" LIKE "+Form(composed)+" OR "+joined+cut+")":""));
                return "(NOT "+special+" AND "+match+" OR "+special+" AND ("+joined+cut+"))";
            }
        }
        if(this.constraint){throw new NotSupportedException("定数でない形の LIKE は、制約と計算列では、Oracle の形で書けません。");}
        if(ansi||escape is not null){throw new NotSupportedException("定数でない形の varchar の LIKE は、後ろの空白の扱いが違うため書けません。");}
        // [ を文字として探すための置き換え。Oracle の [ は、初めから文字である。
        var literal=!letters&&pattern is NativeSqlOperator{Operator:"Replace" or "Function",Operands:[..,_,NativeConstantExpression{Value:"["},NativeConstantExpression{Value:"[[]"}]};
        if(literal){pattern=((NativeSqlOperator)pattern).Operands[^3];}
        var form=this.states.Get(pattern);
        if(form.Large){throw new NotSupportedException("長い文字(CLOB)は、LIKE の形に使えません。");}
        var given=this.Text(pattern,this.Expression(pattern,qualifier));
        // VARCHAR2 の _ は、絵文字の全体に合う。直した文字が 4000 バイトを超えると、Oracle がエラーにする。
        var simple=whole&&!state.Large?"TO_CHAR("+text+")"+rule+" LIKE TO_CHAR("+this.Support("like_pattern",given,literal?"1":"0")+")"
            :text+rule+" LIKE "+(whole?this.Support("like_pattern",given,literal?"1":"0","1"):literal?this.Support("like_pattern",given,"1"):this.Support("like_pattern",given));
        var variable="("+(letters?this.Exactly(text,simple,this.Support("like_pattern",given),"NULL",wanted,splits,false,this.IsAscii(pattern)?null:given):simple);
        if(!state.Empty&&!form.Empty){return variable+")";}
        if(this.exact||state.IsAmbiguous||form.IsAmbiguous){throw new NotSupportedException("空の文字列になりうる値の、定数でない LIKE の否定は書けません。");}
        // 空の値に合うのは、空の形か、% だけの形。
        return variable+(state.Empty?" OR "+text+" IS NULL AND RTRIM("+given+",N'%') IS NULL"+(form.Null?" AND "+given+" IS NOT NULL":""):"")+")";
    }
    // 決まりの変わる文字がある値だけを、C# と同じ決まりの補助の関数で比べる。ほかの値は、速い LIKE のまま。
    private string Exactly(string text,string simple,string pattern,string mark,string collation,bool splits,bool always,string? variable=null){
        var pairs=SqlCollation.Get(collation).KeepsSurrogatePairs;
        var exact=this.Support("like_text",text,pattern,mark,"'"+OracleCollation.Name(collation)+"'",pairs?"1":"0",splits?"1":"0")+"=1";
        if(always){return exact;}
        var special=OracleLetters.Special(text,pairs);
        if(variable is not null){special="("+special+" OR "+OracleLetters.Special(variable,pairs)+")";}
        return "(NOT "+special+" AND "+simple+" OR "+special+" AND "+exact+")";
    }
    // 1文字ずつ比べて書く [ ] があるか。文字の番号で比べるときの、1文字だけの [ ] は、Oracle の LIKE の ESCAPE で同じ答えになる。ほかの比べ方の LIKE は、x に Ⅹ も合わせてしまう。
    private static bool HasSet(string pattern,bool binary)=>(binary?Regex.Replace(pattern,@"\[[^\^\]]\]","",RegexOptions.CultureInvariant):pattern).Contains('[',StringComparison.Ordinal);
    // [ ] のある、長さの決まった LIKE。1文字ずつ、同じ比べ方で確かめる。
    // SQL Server は、後ろに付く濁点やアクセントを前の文字と合わせて1文字と数える。そういう値は長さが合わず、行を断る側に外れる。
    // 1文字に何でも合う _ と [^ ] は、濁点だけの文字にも合ってしまい、断るべき行を入れるので書かない。
    private static string Classes(string pattern,string text,string rule,bool national){
        var parts=new List<string>();
        for(var index=0;index<pattern.Length;index++){
            var one="SUBSTR("+text+FormattableString.Invariant($",{parts.Count+1},1)")+rule;
            if(pattern[index]!='['){
                if(pattern[index] is '%' or '_'||!char.IsAscii(pattern[index])){throw Unwritable();}
                parts.Add(one+"="+TextLiteral(pattern[index].ToString(),national));
                continue;
            }
            var close=pattern.IndexOf(']',Math.Min(index+2,pattern.Length));
            if(close<0){throw Unwritable();}
            var body=pattern[(index+1)..close];
            var choices=new List<string>();
            for(var position=0;position<body.Length;position++){
                var first=body[position];
                // 並びの順がどちらの製品でも同じなのは、英字と数字。
                if(!char.IsAsciiLetterOrDigit(first)){throw Unwritable();}
                if(position+2<body.Length&&body[position+1]=='-'){
                    var end=body[position+=2];
                    if(!char.IsAsciiLetterOrDigit(end)||char.IsAsciiDigit(first)!=char.IsAsciiDigit(end)){throw Unwritable();}
                    choices.Add(one+" BETWEEN "+TextLiteral(first.ToString(),national)+" AND "+TextLiteral(end.ToString(),national));
                }else{choices.Add(one+"="+TextLiteral(first.ToString(),national));}
            }
            parts.Add(choices.Count==1?choices[0]:"("+string.Join(" OR ",choices)+")");
            index=close;
        }
        return FormattableString.Invariant($"LENGTH({text})={parts.Count} AND ")+string.Join(" AND ",parts);

        static NotSupportedException Unwritable()=>new("LIKE の [ ] の指定は、表の決まりの、英字と数字だけの長さの決まった形のほかは、Oracle の形で書けません。");
    }
    private static string DatePart(string part)=>part.ToLowerInvariant() switch{
        "yy" or "yyyy" or "year"=>"year","qq" or "q" or "quarter"=>"quarter","mm" or "m" or "month"=>"month","dy" or "y" or "dayofyear"=>"dayofyear","dd" or "d" or "day"=>"day",
        "wk" or "ww" or "week"=>"week","hh" or "hour"=>"hour","mi" or "n" or "minute"=>"minute","ss" or "s" or "second"=>"second","ms" or "millisecond"=>"millisecond",
        "isowk" or "isoww" or "iso_week"=>"iso_week",_=>throw new NotSupportedException("日付のこの単位は、Oracle の形で書けません。 "+part)
    };
    private string Function(string name,string? part,ImmutableArray<NativeExpression> operands,NativeSqlOperator expression,string? qualifier){
        var type=this.types.Get(expression);
        string Value(int index)=>this.Expression(operands[index],qualifier);
        string Characters(int index)=>this.Text(operands[index],Value(index));
        string Whole(int index)=>this.ConvertTo(operands[index],qualifier,SqlTypeRules.Int);
        SqlTypeDescriptor Of(int index)=>this.types.Get(operands[index]);
        OracleTextState State(int index)=>this.states.Get(operands[index]);
        // 負でない定数。負の長さは、SQL Server ではエラーになる。
        int? Size(int index)=>OracleTextStates.Whole(operands[index]) is>=0 and<=int.MaxValue and var size?(int)size:null;
        bool Simple(int index)=>operands[index] is NativeColumnExpression or NativeParameterExpression or NativeConstantExpression;
        string Searched(int index,SqlTypeDescriptor rule)=>Characters(index)+" COLLATE "+OracleCollation.Name(this.Collation(rule));
        switch(name){
            case "LTRIM" or "RTRIM" when operands.Length==1:return name+"("+Characters(0)+")";
            case "TRIM" when operands.Length==1:return "TRIM("+Characters(0)+")";
            case "UPPER" or "LOWER" when operands.Length==1:
                // 制約の中では補助の関数を呼べない。直し方の違う文字を含む値は直さない。その文字を含まない定数とは、どちらでも等しくならない。
                return this.constraint?"(CASE WHEN INSTR("+Characters(0)+",UNISTR('"+(name=="UPPER"?@"\0131":@"\0130")+"'))>0 THEN "+Characters(0)+" ELSE NLS_"+name+"("+Characters(0)+",'NLS_SORT=BINARY') END)"
                    :this.Support(name.ToLowerInvariant()+"_text",Characters(0));
            case "LEN" when operands.Length==1:{
                this.RequireUtf16(operands[0]);
                var length="LENGTH(RTRIM("+Characters(0)+"))";
                return State(0).Large?length:this.Guarded(operands,"NVL("+length+",0)",qualifier);
            }
            case "DATALENGTH" when operands.Length==1:{
                var from=Of(0);
                if(SqlTypeRules.IsBinary(from)){return State(0).Large?"DBMS_LOB.GETLENGTH("+Value(0)+")":this.Guarded(operands,"NVL(UTL_RAW.LENGTH("+Value(0)+"),0)",qualifier);}
                // 長さの決まっていない C# の文字の列は、元が varchar だったかを持たない。バイト数が2倍違うので、決めつけない。
                if(SqlTypeRules.IsUnicode(from)&&from.Length is not>0){throw new NotSupportedException("元が varchar か nvarchar かが分からない文字は、バイト数を決められません。");}
                if(!SqlTypeRules.IsUnicode(from)&&SqlCollation.Get(this.Collation(from)).CodePage!=1252){throw new NotSupportedException("varchar の長さをバイトで数える文字コードは、Oracle にはありません。");}
                var characters=State(0).Large?"LENGTH("+Characters(0)+")":this.Guarded(operands,"NVL(LENGTH("+Characters(0)+"),0)",qualifier);
                return SqlTypeRules.IsUnicode(from)?"("+characters+"*2)":characters;
            }
            case "SUBSTRING" when operands.Length==3&&SqlTypeRules.IsString(Of(0)):
                this.RequireUtf16(operands[0]);
                return Size(1)>0&&Size(2) is not null&&(Size(2)>0||!State(0).Large)?"SUBSTR("+Characters(0)+","+Whole(1)+","+Whole(2)+")":this.Cut("substring",operands[0],Characters(0),Whole(1),Whole(2));
            case "LEFT" when operands.Length==2:
                this.RequireUtf16(operands[0]);
                return Size(1) is not null&&(Size(1)>0||!State(0).Large)?"SUBSTR("+Characters(0)+",1,"+Whole(1)+")":this.Cut("substring",operands[0],Characters(0),"1",Whole(1));
            case "RIGHT" when operands.Length==2:
                this.RequireUtf16(operands[0]);
                return Size(1) is not null&&Simple(0)?"SUBSTR("+Characters(0)+",GREATEST(LENGTH("+Characters(0)+")-"+Whole(1)+",0)+1)":this.Cut("right_text",operands[0],Characters(0),Whole(1));
            case "REPLICATE" when operands.Length==2:return this.Cut("replicate",operands[0],Characters(0),Whole(1));
            case "SPACE" when operands.Length==1&&Size(0) is <=maximumNational and var spaces:return TextLiteral(new(' ',spaces),national:false);
            case "REPLACE" when operands.Length==3:
                // Oracle の REPLACE は、探す文字か置き換える文字が NULL でも、NULL を返さない。
                return this.Guarded(operands[1..],"(REPLACE("+Searched(0,type)+","+Matching(1)+","+Matching(2)+")"+plain+")",qualifier);
            case "CHARINDEX" when operands.Length is 2 or 3:{
                this.RequireUtf16(operands[1]);
                if(State(0).Large){throw new NotSupportedException("長い文字(CLOB)は、探す文字に使えません。");}
                var start=operands.Length==2||Size(2) is 0 or 1?"":Size(2) is not null?","+Whole(2):",GREATEST("+Whole(2)+",1)";
                return this.Guarded(operands,"NVL(INSTR("+Searched(1,this.Joined(operands[0],operands[1]))+","+Characters(0)+start+"),0)",qualifier);
            }
            case "CONCAT" when operands.Length>=2:
                return this.Chain(operands,[..operands.Select((operand,index)=>SqlTypeRules.IsString(Of(index))||SqlTypeRules.IsNull(Of(index))?this.Joinable(operand,qualifier,type,operands.Any(IsFilled))
                    :this.ToText(Value(index),Of(index),SqlTypeRules.IsUnicode(type)?SqlTypeRules.NVarChar(-1,null):SqlTypeRules.VarChar(-1,null),null))],expression);
            case "ABS" when operands.Length==1:return this.Magnitude("ABS",operands[0],type,qualifier);
            case "FLOOR" when operands.Length==1:return this.Magnitude("FLOOR",operands[0],type,qualifier);
            case "CEILING" when operands.Length==1:return this.Magnitude("CEIL",operands[0],type,qualifier);
            case "SIGN" when operands.Length==1:{
                var sign=this.Magnitude("SIGN",operands[0],type,qualifier);
                return type.Name is "float"?"CAST("+sign+" AS BINARY_DOUBLE)":sign;
            }
            case "SQRT" when operands.Length==1:return this.Finite("SQRT("+this.ConvertTo(operands[0],qualifier,SqlTypeRules.Float)+")",type);
            case "ROUND" when operands.Length is 2 or 3&&operands.Skip(1).All(static operand=>OracleTextStates.Whole(operand) is not null):return this.Round(operands,type,qualifier);
            case "YEAR" or "MONTH" or "DAY" when operands.Length==1:return this.Extract(name.ToLowerInvariant(),operands[0],qualifier);
            case "DATEPART" when part is not null&&operands.Length==1:return this.Extract(part,operands[0],qualifier);
            case "DATEDIFF" or "DATEDIFF_BIG" when part is not null&&operands.Length==2:{
                if(part is not("year" or "quarter" or "month" or "week" or "day" or "hour" or "minute" or "second" or "millisecond")){throw new NotSupportedException("日付のこの単位の差は、Oracle の形で書けません。 "+part);}
                if(!SqlTypeRules.IsTemporal(Of(0))||!SqlTypeRules.IsTemporal(Of(1))){throw new NotSupportedException("日付でない値の差は書けません。");}
                var difference=this.Support("datediff","'"+part+"'",Value(0),Value(1));
                return name=="DATEDIFF"?this.Checked(difference,SqlTypeRules.Int):difference;
            }
            case "DATEADD" when part is not null&&operands.Length==2:return this.AddDate(part,operands[0],operands[1],qualifier);
            case "EOMONTH" when operands.Length==1&&SqlTypeRules.IsTemporal(Of(0)):return this.Support("last_day_of_month",Value(0));
            // 1つの文の中では、いつ読んでも同じ時刻になる。
            case "GETDATE" when operands.IsEmpty:return this.Support("to_datetime","CAST(SYSTIMESTAMP AS TIMESTAMP(9))");
            case "GETUTCDATE" when operands.IsEmpty:return this.Support("to_datetime","SYS_EXTRACT_UTC(SYSTIMESTAMP)");
            case "SYSUTCDATETIME" when operands.IsEmpty:return "CAST(SYS_EXTRACT_UTC(SYSTIMESTAMP) AS TIMESTAMP(7))";
            case "SYSDATETIME" when operands.IsEmpty:return "CAST(SYSTIMESTAMP AS TIMESTAMP(7))";
            default:throw new NotSupportedException("関数 "+name+" は、まだ Oracle の形で書けません。");
        }
        // 探す側と文字の種類をそろえる。
        string Matching(int index)=>this.Joinable(operands[index],qualifier,Of(0),filled:false);
    }
    // 補助の関数で切り出すか繰り返す。長い文字は、NVARCHAR2 の引数に入りきらない。
    private string Cut(string name,NativeExpression operand,params string[] arguments)=>this.states.Get(operand).Large
        ?throw new NotSupportedException("長い文字(CLOB)の、長さが1以上の定数でない切り出しは書けません。"):Returned(this.Support(name,arguments),this.types.Get(operand));
    private SqlTypeDescriptor Joined(NativeExpression first,NativeExpression second){
        var (left,right)=(this.types.Get(first),this.types.Get(second));
        if(left.Collation is not null&&right.Collation is not null&&left.Collation!=right.Collation){throw new NotSupportedException("照合順序の違う文字どうしは比べられません。 "+left.Collation+","+right.Collation);}
        return right with{Collation=left.Collation??right.Collation};
    }
    private string Magnitude(string function,NativeExpression operand,SqlTypeDescriptor type,string? qualifier){
        var from=this.types.Get(operand);
        var text=this.Number(operand,qualifier);
        if(from.Name!=type.Name){text=this.ConvertValue(operand,text,from,type,default);}
        // 整数の丸めは、値が変わらない。
        if(SqlTypeRules.IsInteger(type)&&function is "FLOOR" or "CEIL"){return text;}
        text=function+"("+text+")";
        // 一番小さい整数だけは、符号を変えると入らない。
        if(function=="ABS"&&SqlTypeRules.IsInteger(type)&&this.Range(operand).Low<=Limits(type).Low){return this.Checked(text,type);}
        return SqlTypeRules.IsMoney(type)&&function!="SIGN"?this.Money(text,type):text;
    }
    // 秒の小数が無い日時。
    private static bool WholeSeconds(NativeExpression expression)=>expression switch{
        NativeSqlConversion{Operand:NativeConstantExpression{Value:string text}}=>DateTime.TryParseExact(text,["yyyyMMdd","yyyy-MM-dd","yyyy-MM-ddTHH:mm:ss.FFFFFFF"],CultureInfo.InvariantCulture,DateTimeStyles.None,out var moment)&&moment.Ticks%TimeSpan.TicksPerSecond==0,
        NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:"DATEADD"},NativeSqlOperator{Operator:"Keyword",Operands:[NativeConstantExpression{Value:string part}]},_,var date]}=>DatePart(part) is not "millisecond"&&WholeSeconds(date),
        _=>false
    };
    private string Round(ImmutableArray<NativeExpression> operands,SqlTypeDescriptor type,string? qualifier){
        var digits=(int)OracleTextStates.Whole(operands[1])!.Value;
        var truncates=operands.Length==3&&OracleTextStates.Whole(operands[2])!=0;
        if(!SqlTypeRules.IsNumeric(this.types.Get(operands[0]))){throw new NotSupportedException("数ではない値の計算は書けません。");}
        var text=this.ConvertTo(operands[0],qualifier,type);
        var place=digits.ToString(CultureInfo.InvariantCulture);
        var rounded=(truncates?"TRUNC(":"ROUND(")+text+","+place+")";
        return type.Name switch{
            "float"=>this.Support("round_double",text,place,truncates?"1":"0"),
            // C# の丸めは、桁が1つ増えても入る。丸めた値を、もう一度丸めることもある。
            "decimal"=>"CAST("+rounded+" AS "+Type(type with{Precision=(byte)Math.Min((type.Precision??18)+1,38)})+")",
            "money" or "smallmoney"=>this.Money(rounded,type),
            _=>digits>=0?text:truncates?rounded:this.Checked(rounded,type)
        };
    }
    private string Extract(string part,NativeExpression operand,string? qualifier){
        var type=this.types.Get(operand);
        if(!SqlTypeRules.IsTemporal(type)){throw new NotSupportedException("日付でない値の、日付の部分は書けません。 "+type);}
        var text=this.Expression(operand,qualifier);
        if(type.Name=="date"&&part is "hour" or "minute" or "second" or "millisecond"){throw new NotSupportedException("date には時刻がありません。");}
        return part switch{
            "year" or "month" or "day" or "hour" or "minute"=>"EXTRACT("+part.ToUpperInvariant()+" FROM "+text+")",
            "quarter"=>"TRUNC((EXTRACT(MONTH FROM "+text+")+2)/3)",
            // Oracle の暦は、1582年10月より前が C# と違う。年の中の日と週は、補助の関数で数える。
            "dayofyear"=>this.Support("day_of_year",text),
            "iso_week"=>this.Support("iso_week",text),
            // 秒は小数も付いてくる。
            "second"=>"TRUNC(EXTRACT(SECOND FROM "+text+"))",
            "millisecond"=>"MOD(TRUNC(EXTRACT(SECOND FROM "+text+")*1000),1000)",
            _=>throw new NotSupportedException("日付のこの部分は、設定で答えが変わるため書けません。 "+part)
        };
    }
    private string AddDate(string part,NativeExpression count,NativeExpression operand,string? qualifier){
        var type=this.types.Get(operand);
        if(!SqlTypeRules.IsTemporal(type)){throw new NotSupportedException("日付でない値には、日付の足し算を書けません。 "+type);}
        var time=part is "hour" or "minute" or "second" or "millisecond";
        if(type.Name=="date"&&time||type.Name=="smalldatetime"||type.Name=="datetime2"&&(type.Scale??7)<3&&part=="millisecond"||part is not ("year" or "quarter" or "month" or "day" or "week" or "dayofyear" or "hour" or "minute" or "second" or "millisecond")){
            throw new NotSupportedException("この日付の足し算は、Oracle の形で書けません。 "+part+" "+type);
        }
        // 日付の範囲を超えたら、関数の中でエラーにする。datetime は 1753年より前もエラー。
        var moved=this.Support("dateadd","'"+(part=="dayofyear"?"day":part)+"'",this.ConvertTo(count,qualifier,SqlTypeRules.Int),this.Expression(operand,qualifier));
        return type.Name switch{"datetime"=>this.Support("to_datetime",moved),"date"=>"CAST("+moved+" AS DATE)",_=>moved};
    }
}
