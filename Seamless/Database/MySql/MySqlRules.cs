using System.Globalization;
using System.Numerics;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.MySql;

/// <summary>計算列の式を、SeamlessDB の決まりの形へ直す。答えが元と変わる形は、理由を付けて断る。</summary>
internal sealed class MySqlRules(IReadOnlyList<(ColumnCatalog Catalog,MySqlColumnType Type)> columns){
    // C# の decimal が、丸めずに持てる桁の数。
    private const int decimalDigits=28;
    /// <summary>数の式と、とりうる値の範囲。値は、小数の桁の分だけ10を掛けた整数で持つ。</summary>
    /// <param name="Whole">MySQL が、整数として計算するか。</param>
    /// <param name="Kind">C# が計算する型。Int32、Int64、Decimal のどれか。</param>
    /// <param name="Unsigned">MySQL が、符号の無い整数として計算するか。負の答えはエラーになる。</param>
    private readonly record struct Term(SqlServerConstraintExpression Value,int Scale,BigInteger Low,BigInteger High,DatabaseTypeKind Kind,bool Whole,bool Unsigned,bool Nullable);
    private readonly HashSet<string> names=columns.Select(static column=>column.Catalog.Name).ToHashSet(StringComparer.Ordinal);
    // 元の DB なら行を断る大きさの答えを、C# の計算は返すことがあるか。
    private bool mayOverflow;
    // 計算列を、C# が持つ型。
    private DatabaseTypeKind target;

    /// <summary>計算列。C# の計算が、元と同じ値を返せる形だけを返す。</summary>
    /// <param name="mayOverflow">元の DB が断る値でも、C# の計算は答えを返すことがあるか。</param>
    internal ColumnCatalog Computed(ColumnCatalog column,MySqlColumnType type,string definition,bool stored,out bool mayOverflow){
        this.mayOverflow=false;
        var expression=MySqlSyntax.Expression(definition,default);
        bool nullable;
        SqlServerConstraintExpression value;
        if(column.Type.Kind==DatabaseTypeKind.String){(value,nullable)=(this.Joined(expression,column.Type,type),false);}
        else if(type.Name=="bit"){(value,nullable)=(this.Filled(expression),false);}
        else if(type.Name is "tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "decimal"){
            if(column.Type.Kind is not(DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal)){
                throw Refuse($"取り込んだ後の計算は、{type.Declared} の列には書けません。元の列を {(expression is MySqlIs{What:"NULL",Not:true,Operand:MySqlName}?"bit(1)":"int")} に変えると、取り込めることがあります。");
            }
            this.target=Kind(column.Type);
            var term=this.Arithmetic(expression);
            (value,nullable)=(this.Fit(term,column.Type,type),term.Nullable);
        }else{throw Refuse($"{type.Declared} の計算列は、同じ値を返す計算を作れません。");}
        if(value.Operation==SqlConstraintOperation.Column||!value.CanApplyComputed(this.names)){throw Refuse("列をそのまま写すだけの式は、取り込んだ後の計算にできません。");}
        mayOverflow=this.mayOverflow;
        // NOT NULL と書いてあっても、式の答えは NULL になりうる。元の DB は、そのとき行を断る。
        return column with{Type=column.Type with{IsNullable=column.Type.IsNullable||nullable},ComputedDefinition=value.ToSql(),ComputedExpression=value,IsComputedPersisted=stored};
    }

    // ---- はい・いいえ ----
    private SqlServerConstraintExpression Filled(MySqlExpression expression){
        if(expression is not MySqlIs{What:"NULL",Not:true,Operand:MySqlName name}){
            throw Refuse("bit の計算列は、列が NULL でないことを調べる式だけを変換できます。たとえば、a IS NOT NULL は取り込めますが、a IS NULL や a>0 は、同じ答えを返す計算を作れません。a IS NULL は、a IS NOT NULL の列に作り替えて、使う側で逆に読むと、取り込めます。");
        }
        var (column,_)=this.Find(name);
        if(!column.Type.IsNullable){throw Refuse($"列 {column.Name} は NOT NULL なので、答えはいつも 1 です。取り込んだ後の計算には、NULL になりうる列だけを書けます。計算列をやめて、使う側で 1 と書くと、取り込めます。");}
        return new(SqlConstraintOperation.Conditional,new(SqlConstraintOperation.IsNull,new(SqlConstraintOperation.Column,Column:column.Name)),
            Bit(0),Alternative:Bit(1));

        static SqlServerConstraintExpression Bit(int value)=>new(SqlConstraintOperation.ConvertBit,new(SqlConstraintOperation.Int32,Integer:value));
    }

    // ---- 数 ----
    private SqlServerConstraintExpression Fit(Term term,DatabaseType target,MySqlColumnType type){
        var scale=type.Name=="decimal"?type.Scale??0:0;
        if(term.Scale>scale){
            throw Refuse($"式の答えの小数は{term.Scale}桁まであり、列の{scale}桁に丸められます。取り込んだ後の計算は、丸めません。たとえば、1.005 を2桁の列に入れると、元の DB は 1.01、取り込んだ後は 1.005 になります。列の小数の桁を{term.Scale}桁以上に変えると、取り込めます。");
        }
        var kind=Kind(target);
        if(term.Kind>kind){throw Refuse($"式を {Shown(term.Kind)} で計算して、{target.SqlTypeName} の列に入れています。取り込んだ後の計算では、型を小さくできません。列を {Shown(term.Kind)} に変えると、取り込めます。");}
        // 答えそのものは、列に入る大きさだと分かっている。途中の答えは、列より大きくなりうる。
        if(term.Kind!=kind){Inside(term);}
        this.EnsureInside(term.Value);
        var (low,high)=Range(type);
        var factor=BigInteger.Pow(10,scale-term.Scale);
        this.mayOverflow|=term.Low*factor<low||term.High*factor>high;
        return term.Value;
    }
    private void EnsureInside(SqlServerConstraintExpression value){
        foreach(var part in new[]{value.Left,value.Right}.OfType<SqlServerConstraintExpression>()){
            // 負の定数の中は、計算の途中ではない。
            if(!this.terms.TryGetValue(part,out var term)){continue;}
            Inside(term);
            this.EnsureInside(part);
        }
    }
    private static void Inside(Term term){
        var (least,most)=term.Kind switch{
            DatabaseTypeKind.Int32=>(int.MinValue,int.MaxValue),
            DatabaseTypeKind.Int64=>(long.MinValue,long.MaxValue),
            _=>(1-BigInteger.Pow(10,decimalDigits),BigInteger.Pow(10,decimalDigits)-1)
        };
        if(term.Low>=least&&term.High<=most){return;}
        throw Refuse(term.Kind==DatabaseTypeKind.Decimal?$"途中の答えが、{decimalDigits}桁を超えることがあります。取り込んだ後の計算では、超えた分が丸められます。"
            :$"計算の答えが、{Shown(term.Kind)} に入らない大きさになることがあります。元の DB は整数をいつも64ビットで計算しますが、取り込んだ後は、計算に使う列の型で計算するので、エラーになります。"
                +(term.Kind==DatabaseTypeKind.Int32?"たとえば、int の 100000 と 100000 を掛ける式です。使う列を bigint に変えると、取り込めることがあります。":""));
    }
    private static DatabaseTypeKind Kind(DatabaseType type)=>type.Kind switch{
        DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32=>DatabaseTypeKind.Int32,
        DatabaseTypeKind.Int64=>DatabaseTypeKind.Int64,
        _=>DatabaseTypeKind.Decimal
    };
    private static string Shown(DatabaseTypeKind kind)=>kind==DatabaseTypeKind.Int32?"int":kind==DatabaseTypeKind.Int64?"bigint":"decimal";
    // 式の部分ごとの範囲。同じ式が2か所にあっても、範囲は同じになる。
    private readonly Dictionary<SqlServerConstraintExpression,Term> terms=new(ReferenceEqualityComparer.Instance);
    private Term Arithmetic(MySqlExpression expression){
        var term=this.Number(expression);
        this.terms[term.Value]=term;
        return term;
    }
    private Term Number(MySqlExpression expression){
        switch(expression){
            case MySqlLiteral{Kind:MySqlLiteralKind.Integer or MySqlLiteralKind.Decimal} literal:return Constant(literal.Text,false);
            case MySqlUnary{Operator:"-",Operand:MySqlLiteral{Kind:MySqlLiteralKind.Integer or MySqlLiteralKind.Decimal} literal}:return Constant(literal.Text,true);
            case MySqlUnary{Operator:"-"} minus:{
                // 符号を変えるだけの式は、C# の決まりに無い。0 から引いても同じ値になる。
                var zero=this.Arithmetic(new MySqlLiteral(MySqlLiteralKind.Integer,"0"));
                var operand=this.Arithmetic(minus.Operand);
                return this.Checked(new(new(SqlConstraintOperation.Subtract,zero.Value,operand.Value),operand.Scale,-operand.High,-operand.Low,operand.Kind,operand.Whole,false,operand.Nullable));
            }
            case MySqlName name:return this.Column(name);
            case MySqlBinary{Operator:"+" or "-" or "*"} binary:{
                var (left,right)=(this.Arithmetic(binary.Left),this.Arithmetic(binary.Right));
                var (whole,unsigned,nullable)=(left.Whole&&right.Whole,left.Unsigned||right.Unsigned,left.Nullable||right.Nullable);
                var kind=(DatabaseTypeKind)Math.Max((int)left.Kind,(int)right.Kind);
                left=this.Widened(binary.Operator switch{"*"=>SqlConstraintOperation.Multiply,"+"=>SqlConstraintOperation.Add,_=>SqlConstraintOperation.Subtract},left,right);
                if(binary.Operator=="*"){
                    BigInteger[] corners=[left.Low*right.Low,left.Low*right.High,left.High*right.Low,left.High*right.High];
                    return this.Checked(new(new(SqlConstraintOperation.Multiply,left.Value,right.Value),left.Scale+right.Scale,corners.Min(),corners.Max(),kind,whole,unsigned,nullable));
                }
                var scale=Math.Max(left.Scale,right.Scale);
                var (a,b)=(BigInteger.Pow(10,scale-left.Scale),BigInteger.Pow(10,scale-right.Scale));
                var plus=binary.Operator=="+";
                return this.Checked(new(new(plus?SqlConstraintOperation.Add:SqlConstraintOperation.Subtract,left.Value,right.Value),scale,
                    left.Low*a+(plus?right.Low:-right.High)*b,left.High*a+(plus?right.High:-right.Low)*b,kind,whole,unsigned,nullable));
            }
            case MySqlCall{Name:"IFNULL" or "COALESCE",Arguments:[var tested,var other]}:{
                var (left,right)=(this.Arithmetic(tested),this.Arithmetic(other));
                if(!right.Value.TryExactDecimal(out _)){throw Refuse("NULL の代わりに使えるのは、0 以上の決まった数だけです。");}
                // C# は、1つ目の値を、列の型に直してから使う。
                if(left.Kind>this.target){throw Refuse($"NULL を調べる値が、{Shown(this.target)} に入らないことがあります。");}
                // SQL Server の ISNULL は、2つ目の値を1つ目の型に直す。直しても変わらない値だけを通す。
                if(right.Scale>left.Scale||right.Low*BigInteger.Pow(10,left.Scale-right.Scale) is var filler&&(filler<left.Low||filler>left.High)){
                    throw Refuse("NULL の代わりの数が、もう1つの値の型にそのまま入りません。");
                }
                return new(new(SqlConstraintOperation.ReplaceNull,left.Value,right.Value),left.Scale,left.Low,left.High,this.target,left.Whole&&right.Whole,left.Unsigned&&right.Unsigned,false);
            }
            // 書き出しが足した、int の範囲の確かめ(MySqlWriter.CheckedWhole)。C# の int の計算も、範囲を出ればエラーになる。
            case MySqlBinary{Operator:"DIV",Left:MySqlBinary{Operator:"-",Left:MySqlBinary{Operator:"DIV",Left:MySqlBinary{Operator:"*",Left:MySqlBinary{Operator:"+",Left:MySqlBinary{Operator:"*",Right:MySqlLiteral{Text:"2"}} doubled,Right:MySqlLiteral{Text:"1"}},
                    Right:MySqlLiteral{Text:"2147483648"}},Right:MySqlLiteral{Text:"2147483648"}},Right:MySqlLiteral{Text:"1"}},Right:MySqlLiteral{Text:"2"}}
                when this.Arithmetic(doubled.Left) is{Kind:DatabaseTypeKind.Int32,Whole:true,Unsigned:false} term:
                return term with{Low=BigInteger.Max(term.Low,int.MinValue),High=BigInteger.Min(term.High,int.MaxValue)};
            // 広い型へ直すだけの印は、答えを変えない。
            case MySqlCast{Type:{Name:"decimal"} type} cast:{
                var term=this.Arithmetic(cast.Operand);
                var room=BigInteger.Pow(10,(int)(type.Length??10)-(type.Scale??0)+term.Scale);
                if(term.Scale>(type.Scale??0)||term.Low<=-room||term.High>=room){throw Refuse("値が変わることのある、型の変換が含まれています。");}
                return term with{Whole=false,Unsigned=false};
            }
            case MySqlCast{Type:{Name:"bigint",Unsigned:false}} cast when this.Arithmetic(cast.Operand) is{Scale:0} term&&term.Low>=long.MinValue&&term.High<=long.MaxValue:return term with{Whole=true,Unsigned=false};
        }
        throw Refuse("整数と decimal の列と定数の、足し算、引き算、掛け算、IFNULL のほかの計算が含まれています。");
    }
    // 取り込んだ後は、smallint や tinyint どうしの計算を同じ型で行い、範囲を超えると止める。MySQL は止めない。1を掛けると、答えを変えずに int の計算になる。
    private Term Widened(SqlConstraintOperation operation,Term left,Term right){
        if(SqlComputedTypes.Narrow(new(operation,left.Value,right.Value),name=>NativeTypeSource.Describe(columns.Single(item=>item.Catalog.Name==name).Catalog.Type,"")) is null){return left;}
        var result=left with{Value=new(SqlConstraintOperation.Multiply,left.Value,new(SqlConstraintOperation.Int32,Integer:1))};
        this.terms[result.Value]=result;
        return result;
    }
    // MySQL は、整数どうしを64ビットで計算し、入らなければエラーにする。符号の無い数が混じると、負の答えもエラーになる。
    private Term Checked(Term term){
        this.mayOverflow|=term.Whole&&(term.Low<(term.Unsigned?0:long.MinValue)||term.High>(term.Unsigned?ulong.MaxValue:long.MaxValue));
        return term;
    }
    private static Term Constant(string text,bool negative){
        var digits=text.StartsWith('.')?"0"+text:text;
        var point=digits.IndexOf('.');
        var scale=point<0?0:digits.Length-point-1;
        var number=BigInteger.Parse(digits.Replace(".","",StringComparison.Ordinal),NumberStyles.None,CultureInfo.InvariantCulture);
        if(BigInteger.Abs(number)>=BigInteger.Pow(10,decimalDigits)){throw Refuse($"定数 {text} の桁が多すぎます。");}
        var value=int.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out var small)?new SqlServerConstraintExpression(SqlConstraintOperation.Int32,Integer:small):new(SqlConstraintOperation.Number,Literal:digits);
        // C# の計算の部品は、負の定数を書けない。0 から引いても同じ値になる。
        if(negative){(value,number)=(new(SqlConstraintOperation.Subtract,new(SqlConstraintOperation.Int32,Integer:0),value),-number);}
        return new(value,scale,number,number,value.Operation==SqlConstraintOperation.Number||value.Right?.Operation==SqlConstraintOperation.Number?DatabaseTypeKind.Decimal:DatabaseTypeKind.Int32,point<0,false,false);
    }
    private Term Column(MySqlName name){
        var (column,type)=this.Find(name);
        if(type.Name is not("tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "decimal")){throw Refuse($"列 {column.Name} ({type.Declared}) を使う計算は、同じ値になると決められません。");}
        var (low,high)=Range(type);
        return new(new(SqlConstraintOperation.Column,Column:column.Name),type.Name=="decimal"?type.Scale??0:0,low,high,Kind(column.Type),type.Name!="decimal",IsUnsigned(type)&&type.Name!="decimal",column.Type.IsNullable);
    }
    private (ColumnCatalog Column,MySqlColumnType Type) Find(MySqlName name){
        var (column,type)=columns.Single(item=>item.Catalog.Name.Equals(name.Parts[^1],StringComparison.OrdinalIgnoreCase));
        return column.ComputedDefinition is null?(column,type):throw Refuse($"別の計算列 {column.Name} を使っています。計算列の式には、普通の列だけを書けます。");
    }
    private static bool IsUnsigned(MySqlColumnType type)=>type.Declared.Contains(" unsigned",StringComparison.Ordinal);
    private static (BigInteger Low,BigInteger High) Range(MySqlColumnType type){
        var count=type.Name switch{"tinyint"=>8,"smallint"=>16,"mediumint"=>24,"int"=>32,"bigint"=>64,_=>0};
        if(count==0){
            var most=BigInteger.Pow(10,type.Precision??10)-1;
            return(IsUnsigned(type)?0:-most,most);
        }
        var size=BigInteger.One<<count;
        return IsUnsigned(type)?(0,size-1):(-size/2,size/2-1);
    }

    // ---- 文字 ----
    // C# の側は、つなぐ値の NULL を空の文字と見なす。MySQL は、1つでも NULL なら答えも NULL にする。
    private SqlServerConstraintExpression Joined(MySqlExpression expression,DatabaseType target,MySqlColumnType type){
        if(expression is not MySqlCall{Name:"CONCAT",Arguments:{Length:>=2 and <=254} arguments}){throw Refuse("文字の計算列は、CONCAT で2つ以上をつなぐ式だけを変換できます。");}
        if(type.Name=="char"){throw Refuse("char の列では、元の DB は、つないだ文字の後ろの空白を消します。元の列を varchar に変えると、取り込めることがあります。");}
        if(type.Collation?.StartsWith("utf8",StringComparison.Ordinal)!=true){throw Refuse("つないだ文字を、Unicode でない文字コードの列に入れています。");}
        var parts=new List<SqlServerConstraintExpression>();
        var width=0;
        var unlimited=false;
        foreach(var argument in arguments){
            var filled=argument is MySqlCall{Name:"IFNULL" or "COALESCE",Arguments:[MySqlName,MySqlLiteral{Kind:MySqlLiteralKind.Text,Text:""}]}filler?filler.Arguments[0]:null;
            switch(filled??argument){
                case MySqlLiteral{Kind:MySqlLiteralKind.Text,Text:{} text}:
                    parts.Add(new(SqlConstraintOperation.String,Literal:text,Unicode:true));
                    width+=text.Length;
                    break;
                case MySqlName name when this.Find(name) is{Column:{Type.Kind:DatabaseTypeKind.String} column}:
                    if(column.Type.IsNullable&&filled is null){
                        throw Refuse($"NULL になりうる列 {column.Name} をつないでいます。たとえば 'a' と NULL をつなぐと、元の DB の答えは NULL ですが、取り込んだ後は 'a' になります。IFNULL({column.Name},'') と書くか、列を NOT NULL にすると、取り込めます。");
                    }
                    parts.Add(new(SqlConstraintOperation.Column,Column:column.Name));
                    unlimited|=column.Type.MaximumLength is null;
                    width+=column.Type.MaximumLength??0;
                    break;
                default:throw Refuse("つなぐ値に、文字の列と決まった文字のほかの物があります。");
            }
        }
        if(!unlimited&&width>4000){throw Refuse("つないだ文字が、4000 文字を超えることがあります。");}
        if(target.MaximumLength is{} limit&&(unlimited||width>limit)){throw Refuse($"つないだ文字が、列の長さ {limit} を超えることがあります。超えると、元の DB は行を断りますが、取り込んだ後は長いまま返します。列の長さを広げると、取り込めます。");}
        return new(SqlConstraintOperation.Concat,Arguments:[..parts]);
    }
    private static NotSupportedException Refuse(string reason)=>new(reason);
}
