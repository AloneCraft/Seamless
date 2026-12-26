using System.Globalization;
using System.Text;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

/// <summary>表の CHECK と計算列の式を、SeamlessDB の決まりの形へ直す。答えが元と変わる形は、理由を付けて断る。</summary>
/// <param name="subject">名前付きの型の CHECK で、VALUE と書いた所が指す列。</param>
internal sealed class PgRules(string text,IReadOnlyList<ColumnCatalog> columns,string? subject=null){
    private enum Kind{Null,Integer,Number,Text,Padded,Date,Moment,Today}
    private readonly record struct Term(SqlServerConstraintExpression Value,Kind Kind,ColumnCatalog? Column=null);
    private readonly PgSyntax syntax=new(text);
    private readonly HashSet<string> names=columns.Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);

    // ---- CHECK ----
    /// <summary>CHECK の条件。取り込んだ後の C# が、行を書くときに確かめられる形だけを返す。</summary>
    internal SqlServerConstraintExpression Check(){
        var result=this.Condition(this.syntax.Expression(),false);
        if(!result.CanApply(this.names,check:true)||!this.IsEnforced(result)){throw this.Unsupported(-1,"C# で確かめられない条件です。");}
        return result;
    }
    // LIKE は、文字の列と英数字の型だけを確かめられる。ほかの比較は、共通の部品が決める。
    private bool IsEnforced(SqlServerConstraintExpression rule)=>rule.Operation switch{
        SqlConstraintOperation.And or SqlConstraintOperation.Or=>this.IsEnforced(rule.Left!)&&this.IsEnforced(rule.Right!),
        SqlConstraintOperation.Like or SqlConstraintOperation.NotLike=>SqlServerImportedTableChecks.UnicodeLikeCollation(rule,name=>
            columns.First(column=>column.Name==name).Type is{SqlTypeName:"nvarchar"} type?SqlServerImportedTableChecks.ReadTextCollation(type.SqlTypeName,type.Collation):null) is not null,
        _=>SqlServerImportedTableChecks.CanApply(rule,columns)
    };
    // 条件に NOT は無いので、NOT は比較の向きを変えて中へ入れる。NULL があるときの「不明」は、向きを変えても不明のまま。
    private SqlServerConstraintExpression Condition(Pg.Node node,bool negated){
        switch(node.NodeCase){
            case Pg.Node.NodeOneofCase.BoolExpr:{
                var expression=node.BoolExpr;
                if(expression.Boolop==Pg.BoolExprType.NotExpr){return this.Condition(expression.Args[0],!negated);}
                return Join(expression.Boolop==Pg.BoolExprType.AndExpr!=negated,expression.Args.Select(argument=>this.Condition(argument,negated)));
            }
            case Pg.Node.NodeOneofCase.NullTest when !node.NullTest.Argisrow:{
                if(this.Operand(node.NullTest.Arg) is not{Column:not null} column){throw this.Unsupported(node.NullTest.Location,"列のほかの式が NULL かどうかは、確かめられません。");}
                return new(node.NullTest.Nulltesttype==Pg.NullTestType.IsNull!=negated?SqlConstraintOperation.IsNull:SqlConstraintOperation.IsNotNull,Left:column.Value);
            }
            case Pg.Node.NodeOneofCase.AExpr:{
                var expression=node.AExpr;
                var name=expression.Name is [{String:{} symbol}]?symbol.Sval:"";
                switch(expression.Kind){
                    case Pg.A_Expr_Kind.AexprDistinct or Pg.A_Expr_Kind.AexprNotDistinct when name=="=":
                        return this.Distinct(this.Operand(expression.Lexpr),this.Operand(expression.Rexpr),expression.Kind==Pg.A_Expr_Kind.AexprDistinct!=negated,expression.Location);
                    case Pg.A_Expr_Kind.AexprOp when expression.Lexpr?.FuncCall is{} call&&this.Emptiness(call,name,expression.Rexpr) is{} equals:
                        return this.Compare("=",this.Operand(call.Args[0]),new(new(SqlConstraintOperation.String,Literal:"",Unicode:true),Kind.Text),equals==negated,expression.Location);
                    case Pg.A_Expr_Kind.AexprOp or Pg.A_Expr_Kind.AexprLike when expression.Lexpr is not null:
                        return this.Compare(name,this.Operand(expression.Lexpr),this.Operand(expression.Rexpr),negated,expression.Location);
                    case Pg.A_Expr_Kind.AexprOpAny or Pg.A_Expr_Kind.AexprOpAll when Items(expression.Rexpr) is{} items:{
                        var left=this.Operand(expression.Lexpr);
                        return Join(expression.Kind==Pg.A_Expr_Kind.AexprOpAll!=negated,items.Select(item=>this.Compare(name,left,this.Operand(item),negated,expression.Location)));
                    }
                }
                throw this.Unsupported(expression.Location,$"演算子 {name} は使えません。");
            }
            default:throw this.Unsupported(-1,"比較、AND、OR、NOT、IS NULL、IN、LIKE のほかの条件です。");
        }

        static SqlServerConstraintExpression Join(bool and,IEnumerable<SqlServerConstraintExpression> parts)=>
            parts.Aggregate((left,right)=>new(and?SqlConstraintOperation.And:SqlConstraintOperation.Or,left,right));
        static IEnumerable<Pg.Node>? Items(Pg.Node node)=>node.AArrayExpr?.Elements??(node.TypeCast is{Arg:{} inner,TypeName.ArrayBounds.Count:1}?Items(inner):null);
    }
    // 文字の長さを 0 か 1 と比べて、空かどうかだけを見る条件か。空であることを求めるなら true、空でないことを求めるなら false。
    private bool? Emptiness(Pg.FuncCall call,string name,Pg.Node number)=>
        call.Funcname[^1].String.Sval is "length" or "char_length" or "character_length"&&call.Args is [var text]&&this.Operand(text) is{Kind:Kind.Text,Column:not null}&&number.AConst is{ValCase:Pg.A_Const.ValOneofCase.Ival} constant
            ?(name,constant.Ival.Ival) switch{(">",0) or("<>",0) or(">=",1)=>false,("=",0) or("<=",0) or("<",1)=>true,_=>null}:null;
    // NULL どうしを同じと見なす比べ方。答えは、必ず真か偽になる。
    private SqlServerConstraintExpression Distinct(Term left,Term right,bool distinct,int location){
        if(left.Column is null){(left,right)=(right,left);}
        if(left.Column is null){throw this.Unsupported(location,"IS DISTINCT FROM は、片方が列の形だけを確かめられます。");}
        if(right.Kind==Kind.Null){return Null(left,!distinct);}
        var compared=this.Compare("=",left,right,distinct,location);
        if(right.Column is null){return distinct?Or(Null(left,true),compared):And(Null(left,false),compared);}
        var both=And(And(Null(left,false),Null(right,false)),compared);
        return distinct?Or(Or(And(Null(left,true),Null(right,false)),And(Null(left,false),Null(right,true))),both):Or(And(Null(left,true),Null(right,true)),both);

        static SqlServerConstraintExpression Null(Term term,bool isNull)=>new(isNull?SqlConstraintOperation.IsNull:SqlConstraintOperation.IsNotNull,Left:term.Value);
        static SqlServerConstraintExpression And(SqlServerConstraintExpression first,SqlServerConstraintExpression second)=>new(SqlConstraintOperation.And,first,second);
        static SqlServerConstraintExpression Or(SqlServerConstraintExpression first,SqlServerConstraintExpression second)=>new(SqlConstraintOperation.Or,first,second);
    }
    private SqlServerConstraintExpression Compare(string name,Term left,Term right,bool negated,int location){
        var operation=name switch{
            "="=>negated?SqlConstraintOperation.NotEqual:SqlConstraintOperation.Equal,
            "<>"=>negated?SqlConstraintOperation.Equal:SqlConstraintOperation.NotEqual,
            "<"=>negated?SqlConstraintOperation.GreaterOrEqual:SqlConstraintOperation.Less,
            "<="=>negated?SqlConstraintOperation.Greater:SqlConstraintOperation.LessOrEqual,
            ">"=>negated?SqlConstraintOperation.LessOrEqual:SqlConstraintOperation.Greater,
            ">="=>negated?SqlConstraintOperation.Less:SqlConstraintOperation.GreaterOrEqual,
            "~~"=>negated?SqlConstraintOperation.NotLike:SqlConstraintOperation.Like,
            "!~~"=>negated?SqlConstraintOperation.Like:SqlConstraintOperation.NotLike,
            _=>throw this.Unsupported(location,$"演算子 {name} は使えません。")
        };
        if(operation is SqlConstraintOperation.Like or SqlConstraintOperation.NotLike){
            if(left is not{Kind:Kind.Text,Column:not null}||right is not{Kind:Kind.Text,Column:null}){throw this.Unsupported(location,"LIKE は、text か varchar の列と、決まった型だけを比べられます。");}
            return new(operation,left.Value,new(SqlConstraintOperation.String,Literal:this.Pattern(right.Value.Literal!,location),Unicode:true));
        }
        var same=left.Kind==Kind.Null||right.Kind==Kind.Null||left.Kind==right.Kind||IsNumber(left.Kind)&&IsNumber(right.Kind);
        if(!same&&(left.Kind==Kind.Date&&right.Kind==Kind.Today||left.Kind==Kind.Today&&right.Kind==Kind.Date)){
            // C# の決まりは、日付の午前0時を今の時刻と比べる。今日の日付と比べるのと同じ答えになる向きだけを通す。
            same=operation==(left.Kind==Kind.Date?SqlConstraintOperation.LessOrEqual:SqlConstraintOperation.GreaterOrEqual)
                ||operation==(left.Kind==Kind.Date?SqlConstraintOperation.Greater:SqlConstraintOperation.Less);
        }
        if(!same){throw this.Unsupported(location,"この2つの値の比べ方を、同じにできません。");}
        if(left.Kind is Kind.Text or Kind.Padded&&operation is not(SqlConstraintOperation.Equal or SqlConstraintOperation.NotEqual)){
            throw this.Unsupported(location,"文字の大小は、照合順序で変わります。");
        }
        return new(operation,left.Value,right.Value);
    }

    // 決まりの LIKE は、逆斜線が普通の文字で、角括弧が文字の組になる。元の型を、その書き方へ直す。
    private string Pattern(string pattern,int location){
        var result=new StringBuilder();
        for(var index=0;index<pattern.Length;index++){
            var letter=pattern[index];
            if(letter=='_'){throw this.Unsupported(location,"LIKE の _ は、文字の数え方が違います。");}
            if(letter=='\\'){
                if(++index==pattern.Length){throw this.Unsupported(location,"LIKE の型が、逆斜線で終わっています。");}
                letter=pattern[index];
                result.Append(letter is '%' or '_' or '['?$"[{letter}]":letter.ToString());
            }else{result.Append(letter=='['?"[[]":letter.ToString());}
        }
        return result.ToString();
    }

    // ---- 計算列 ----
    /// <summary>計算列の式。C# の getter が、元と同じ値を返せる形だけを返す。</summary>
    /// <param name="mayOverflow">元の DB なら断る大きさの値でも、C# の getter は答えを返すことがあるか。</param>
    internal SqlServerConstraintExpression Computed(DatabaseType type,out bool mayOverflow){
        mayOverflow=false;
        var node=this.syntax.Expression();
        if(type.SqlTypeName=="bit"){
            if(node.NullTest is{Nulltesttype:Pg.NullTestType.IsNotNull,Argisrow:false} test&&this.Operand(test.Arg) is{Column.Type.IsNullable:true} tested){
                return new(SqlConstraintOperation.Conditional,new(SqlConstraintOperation.IsNull,Left:tested.Value),Bit(0),Alternative:Bit(1));
            }
            throw this.Unsupported(-1,"真偽値の計算列は、NULL になれる列の IS NOT NULL だけを変換できます。");
        }
        if(type is{Kind:DatabaseTypeKind.String,RuntimeType:null}){return this.Joined(node,type);}
        if(type is not{RuntimeType:null,Kind:DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal}){throw this.Unsupported(-1,"この型の計算列は、まだ変換できません。");}
        var (value,kind,scale,digits)=this.Arithmetic(node);
        if(type.Kind==DatabaseTypeKind.Decimal){
            if(kind==Kind.Number&&scale>type.Scale){throw this.Unsupported(-1,$"式の小数の桁({scale})が列の桁({type.Scale})より多く、丸めが要ります。");}
            mayOverflow=digits>type.Precision-type.Scale;
        }else if(kind!=Kind.Integer||digits>Digits(type)){throw this.Unsupported(-1,"式の型と列の型が違い、丸めや範囲の確かめが要ります。");}
        if(value.Operation==SqlConstraintOperation.Column||!value.CanApplyComputed(this.names)){throw this.Unsupported(-1,"変換できない式です。");}
        return value;

        static SqlServerConstraintExpression Bit(int value)=>new(SqlConstraintOperation.ConvertBit,Left:new(SqlConstraintOperation.Int32,Integer:value));
    }
    // 整数の型の桁。大きいほど広い型。
    private static int Digits(DatabaseType type)=>type.Kind==DatabaseTypeKind.Int64?19:type.Kind==DatabaseTypeKind.Int32?10:5;
    // 足し算、引き算、掛け算。小数の桁と、整数の部分がとりうる桁も返す。
    private (SqlServerConstraintExpression Value,Kind Kind,int Scale,int Digits) Arithmetic(Pg.Node node){
        if(node.AExpr is{Kind:Pg.A_Expr_Kind.AexprOp,Lexpr:{} first,Rexpr:{} second,Name:[{String.Sval:"+" or "-" or "*"}]} expression){
            var left=this.Arithmetic(first);
            var right=this.Arithmetic(second);
            var kind=left.Kind==Kind.Integer&&right.Kind==Kind.Integer?Kind.Integer:Kind.Number;
            var symbol=expression.Name[0].String.Sval;
            if(symbol=="*"){
                // 整数どうしの答えの型は、広いほうの型。
                return(new(SqlConstraintOperation.Multiply,left.Value,right.Value),kind,left.Scale+right.Scale,kind==Kind.Integer?Math.Max(left.Digits,right.Digits):left.Digits+right.Digits);
            }
            return(new(symbol=="+"?SqlConstraintOperation.Add:SqlConstraintOperation.Subtract,left.Value,right.Value),kind,Math.Max(left.Scale,right.Scale),
                Math.Max(left.Digits,right.Digits)+(kind==Kind.Integer?0:1));
        }
        // 整数の答えを numeric へ直すだけの印は、C# では要らない。
        if(node.TypeCast is{TypeName:{} name,Arg:{AConst:null} inner}&&TypeName(name) is("numeric",false)){return this.Arithmetic(inner) with{Kind=Kind.Number};}
        var operand=node.AExpr is{Lexpr:not null}?default:this.Operand(node);
        if(operand.Column is{Type:var type}){
            if(operand.Kind==Kind.Integer&&type.Kind is DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64){return(operand.Value,Kind.Integer,0,Digits(type));}
            if(operand.Kind==Kind.Number){return(operand.Value,Kind.Number,type.Scale??0,(type.Precision??0)-(type.Scale??0));}
        }else if(operand.Kind is Kind.Integer or Kind.Number&&operand.Value.TryExactDecimal(out var number)){
            var literal=operand.Value.Operation==SqlConstraintOperation.Negate?operand.Value.Left!:operand.Value;
            var scale=literal.Literal is{} written&&written.IndexOf('.') is>=0 and var point?written.Length-point-1:0;
            return(operand.Value,operand.Kind,scale,operand.Kind==Kind.Integer?number is>=int.MinValue and<=int.MaxValue?10:19:decimal.Truncate(Math.Abs(number)).ToString(CultureInfo.InvariantCulture).Length);
        }
        throw this.Unsupported(-1,"整数と numeric の列と定数の、足し算、引き算、掛け算のほかの計算です。");
    }
    // 文字をつなぐ式。C# の側は NULL を空の文字と見なすので、NULL にならない部品だけを通す。
    private SqlServerConstraintExpression Joined(Pg.Node node,DatabaseType type){
        var parts=new List<SqlServerConstraintExpression>();
        var width=0;
        var unlimited=false;
        Add(node);
        if(parts.Count is<2 or>254){throw this.Unsupported(-1,"文字の計算列は、|| でつなぐ式だけを変換できます。");}
        if(!unlimited&&width>4000){throw this.Unsupported(-1,"つないだ文字が長くなりすぎます。");}
        if(type.MaximumLength is{} limit&&(unlimited||width>limit)){throw this.Unsupported(-1,"つないだ文字が、列の長さを超えることがあります。");}
        return new(SqlConstraintOperation.Concat,Arguments:[..parts]);

        void Add(Pg.Node part){
            if(part.AExpr is{Kind:Pg.A_Expr_Kind.AexprOp,Name:[{String.Sval:"||"}],Lexpr:{} left,Rexpr:{} right}){
                Add(left);
                Add(right);
                return;
            }
            var plain=part;
            while(plain.TypeCast is{} cast&&TypeName(cast.TypeName) is("text" or "varchar",false)){plain=cast.Arg;}
            var filled=plain.CoalesceExpr is{Args:[_,var fallback]}&&this.Operand(fallback) is{Kind:Kind.Text,Column:null,Value.Literal:""};
            var term=this.Operand(filled?plain.CoalesceExpr.Args[0]:part);
            if(term.Kind!=Kind.Text||term.Column is{Type.IsNullable:true}&&!filled){throw this.Unsupported(-1,"NULL になることがある値か、text と varchar のほかの値をつないでいます。");}
            unlimited|=term.Column is{Type.MaximumLength:null};
            width+=term.Column?.Type.MaximumLength??term.Value.Literal?.Length??0;
            parts.Add(term.Value);
        }
    }

    // ---- 値 ----
    private Term Operand(Pg.Node node){
        switch(node.NodeCase){
            case Pg.Node.NodeOneofCase.ColumnRef when node.ColumnRef.Fields is [{String:{} name}]&&columns.FirstOrDefault(item=>item.Name==(subject is not null&&name.Sval=="value"?subject:name.Sval)) is{ComputedDefinition:null} column:{
                Kind? kind=column.Type switch{
                    {RuntimeType:null,Kind:DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64}=>Kind.Integer,
                    {RuntimeType:null,Kind:DatabaseTypeKind.Decimal}=>Kind.Number,
                    {RuntimeType:null,Kind:DatabaseTypeKind.String,SqlTypeName:"nvarchar"}=>Kind.Text,
                    {RuntimeType:null,Kind:DatabaseTypeKind.String,SqlTypeName:"nchar"}=>Kind.Padded,
                    {RuntimeType:null,Kind:DatabaseTypeKind.Date}=>Kind.Date,
                    {RuntimeType:null,Kind:DatabaseTypeKind.DateTime}=>Kind.Moment,
                    _=>null
                };
                // ほかの型は、NULL かどうかだけを確かめられる。同じ型の列どうしと取り違えないよう、比べる所では断る。
                return new(new(SqlConstraintOperation.Column,Column:column.Name),kind??Kind.Today+1+column.Ordinal,column);
            }
            case Pg.Node.NodeOneofCase.AConst:return this.Constant(node.AConst);
            case Pg.Node.NodeOneofCase.SqlvalueFunction when node.SqlvalueFunction.Op==Pg.SQLValueFunctionOp.SvfopCurrentDate:return new(new(SqlConstraintOperation.GetDate),Kind.Today);
            case Pg.Node.NodeOneofCase.AExpr when node.AExpr is{Kind:Pg.A_Expr_Kind.AexprOp,Lexpr:null,Name:[{String.Sval:"-"}]}
                &&this.Operand(node.AExpr.Rexpr) is{Kind:Kind.Integer or Kind.Number,Value.Operation:SqlConstraintOperation.Int32 or SqlConstraintOperation.Number} positive:
                return positive with{Value=new(SqlConstraintOperation.Negate,Left:positive.Value)};
            case Pg.Node.NodeOneofCase.TypeCast:{
                var cast=node.TypeCast;
                var inner=this.Operand(cast.Arg);
                var (name,sized)=TypeName(cast.TypeName);
                if(inner.Kind==Kind.Null||inner.Column is{} source&&IsUnchanged(source.Type,name,cast.TypeName)){return inner;}
                var literal=inner is{Column:null,Kind:Kind.Text}?inner.Value.Literal:null;
                switch(name){
                    case "text" or "varchar" when !sized&&inner.Kind==Kind.Text:return inner;
                    case "bpchar" when !sized&&(literal is not null||inner.Kind==Kind.Padded):return inner with{Kind=Kind.Padded};
                    case "int2" or "int4" or "int8" when literal is not null&&long.TryParse(literal,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out _):return new(Numeric(literal),Kind.Integer);
                    case "int2" or "int4" or "int8" when inner is{Column:null,Kind:Kind.Integer}:return inner;
                    case "numeric" when !sized&&literal is not null&&decimal.TryParse(literal,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out _):return new(Numeric(literal),Kind.Number);
                    case "numeric" when !sized&&inner.Kind is Kind.Integer or Kind.Number:return inner with{Kind=Kind.Number};
                    case "date" when literal is not null&&inner.Value with{Unicode=false} is var date&&SqlServerImportedTableChecks.TryReadDate(date,out _):return new(date,Kind.Date);
                    case "date" when inner.Kind==Kind.Date:return inner;
                }
                throw this.Unsupported(cast.Location,$"型 {name} への変換は使えません。");
            }
            default:throw this.Unsupported(-1,"列と定数のほかの値です。");
        }
    }
    private Term Constant(Pg.A_Const constant)=>constant.Isnull?new(new(SqlConstraintOperation.Null),Kind.Null):constant.ValCase switch{
        Pg.A_Const.ValOneofCase.Ival=>new(new(SqlConstraintOperation.Int32,Integer:constant.Ival.Ival),Kind.Integer),
        // 大きい整数も、小数と同じ種類の定数として届く。
        Pg.A_Const.ValOneofCase.Fval when constant.Fval.Fval.All(static letter=>char.IsAsciiDigit(letter)||letter=='.')=>new(Numeric(constant.Fval.Fval),long.TryParse(constant.Fval.Fval,NumberStyles.None,CultureInfo.InvariantCulture,out _)?Kind.Integer:Kind.Number),
        Pg.A_Const.ValOneofCase.Sval=>new(new(SqlConstraintOperation.String,Literal:constant.Sval.Sval,Unicode:true),Kind.Text),
        _=>throw this.Unsupported(constant.Location,"この定数は使えません。")
    };
    internal static SqlServerConstraintExpression Numeric(string number){
        var digits=number.TrimStart('-','+');
        var value=int.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out var small)
            ?new SqlServerConstraintExpression(SqlConstraintOperation.Int32,Integer:small):new(SqlConstraintOperation.Number,Literal:digits);
        return number.StartsWith('-')?new(SqlConstraintOperation.Negate,Left:value):value;
    }
    // 列と同じ型か、広い整数の型への変換は、値を変えない。名前付きの型を重ねると、元の DB がこの変換を付ける。
    private static bool IsUnchanged(DatabaseType type,string name,Pg.TypeName target){
        int[] sizes=[..target.Typmods.Select(static size=>size.AConst?.Ival?.Ival??-1)];
        return type is{RuntimeType:null}&&(name,type.Kind) switch{
            ("int2" or "int4" or "int8",DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64)=>Digits(type)<=(name=="int8"?19:name=="int4"?10:5),
            ("numeric",DatabaseTypeKind.Decimal)=>sizes is [var precision,var scale]&&precision==type.Precision&&scale==type.Scale,
            ("varchar",DatabaseTypeKind.String)=>type.SqlTypeName=="nvarchar"&&sizes is [var length]&&length==type.MaximumLength,
            _=>false
        };
    }
    private static bool IsNumber(Kind kind)=>kind is Kind.Integer or Kind.Number;
    private static (string Name,bool Sized) TypeName(Pg.TypeName type)=>(type.ArrayBounds.Count>0?"[]":type.Names[^1].String.Sval,type.Typmods.Count>0);
    private TranslationUnsupportedException Unsupported(int location,string message)=>this.syntax.Unsupported(location,"PGR001",message);
}
