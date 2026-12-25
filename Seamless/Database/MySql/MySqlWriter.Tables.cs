using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

// 表に付ける式。CHECK、既定値、計算列の中では、MySQL は自分で作った関数を呼べない。補助の関数が要る式は断る。
internal sealed partial class MySqlWriter{
    // 1/300 秒ごとの時刻。補助の関数 datetime と同じ計算を、その場に書く。NOW は、1つの文の中では変わらない。
    private static string Ticks(string now)=>"DATE_ADD(DATE_SUB("+now+",INTERVAL MICROSECOND("+now+") MICROSECOND),INTERVAL (((MICROSECOND("+now+")*3+5000) DIV 10000)*20+3) DIV 6*1000 MICROSECOND)";
    // 版4の UUID。.NET の並びでは、版は8番目、種類は9番目のバイトに入る。
    private const string newIdentifier="UNHEX(CONCAT(HEX(RANDOM_BYTES(7)),'4',LEFT(HEX(RANDOM_BYTES(1)),1),ELT(1+FLOOR(RAND()*4),'8','9','A','B'),RIGHT(HEX(RANDOM_BYTES(8)),15)))";

    /// <summary>CHECK の条件。guarded は、SQL Server より多くの行を断る条件を足したか。</summary>
    internal string Check(string schema,string table,IReadOnlyList<string> columns,SqlServerConstraintExpression expression,out bool guarded){
        var added=this.guards=[];
        try{
            var text=this.InTable(schema,table,columns,expression,native=>this.Expression(native));
            guarded=added.Count!=0;
            return guarded?"("+text+") AND "+string.Join(" AND ",added.Distinct(StringComparer.Ordinal)):text;
        }finally{this.guards=null;}
    }
    /// <summary>計算列の式。</summary>
    internal string Computed(string schema,string table,IReadOnlyList<string> columns,SqlServerConstraintExpression expression,SqlTypeDescriptor type)=>
        this.InTable(schema,table,columns,expression,native=>this.ConvertTo(native,null,type));
    /// <summary>列の既定値。書いても書かなくても同じ NULL は null を返す。</summary>
    internal string? Default(string schema,string table,SqlServerConstraintExpression expression,SqlTypeDescriptor type){
        switch(expression.Operation){
            case SqlConstraintOperation.Null:return null;
            case SqlConstraintOperation.GetDate or SqlConstraintOperation.GetUtcDate or SqlConstraintOperation.SysDateTime or SqlConstraintOperation.SysUtcDateTime:{
                // smalldatetime は分までで、文字への直し方は設定で変わる。
                if(type.Name is not("date" or "datetime" or "datetime2")){throw new NotSupportedException("今の日時の既定値は、"+type+" の列には書けません。");}
                var now=expression.Operation is SqlConstraintOperation.GetDate or SqlConstraintOperation.SysDateTime?"NOW(6)":"UTC_TIMESTAMP(6)";
                return expression.Operation is SqlConstraintOperation.GetDate or SqlConstraintOperation.GetUtcDate||type.Name=="datetime"?Ticks(now):now;
            }
            case SqlConstraintOperation.NewId:
                return type.Name=="uniqueidentifier"?newIdentifier:throw new NotSupportedException("NEWID() の既定値は、"+type+" の列には書けません。");
        }
        if(expression.TryExactDecimal(out var number)){return this.Number(number,type);}
        if(expression is{Operation:SqlConstraintOperation.String,Literal:{} text}&&SqlTypeRules.IsString(type)){
            // 長すぎる既定値は、SQL Server では行を入れるときのエラーになる。varchar に入らない文字は、SQL Server では別の文字に変わる。
            if(type.Length>0&&text.Length>type.Length||!SqlTypeRules.IsUnicode(type)&&!text.All(char.IsAscii)){throw new NotSupportedException("既定値の文字が、列の型にそのまま入りません。");}
            return this.Literal(text);
        }
        return this.InTable(schema,table,[],expression,native=>this.ConvertTo(native,null,type));
    }
    // 数の既定値を、列の型の値にする。SQL Server は、整数への変換で小数を捨て、小数への変換で半分を0から遠い方へ丸める。
    private string Number(decimal number,SqlTypeDescriptor type){
        if(type.Name=="bit"){return number==0?"0":"1";}
        if(type.Name is "real" or "float"){return this.Literal((double)number);}
        if(SqlTypeRules.IsInteger(type)){
            number=decimal.Truncate(number);
            var (first,last)=type.Name switch{"tinyint"=>(0m,255m),"smallint"=>(short.MinValue,short.MaxValue),"int"=>(int.MinValue,int.MaxValue),_=>((decimal)long.MinValue,(decimal)long.MaxValue)};
            return number>=first&&number<=last?this.Literal(number):throw new NotSupportedException("既定値が、列の型の範囲に入りません。");
        }
        if(type.Name is not("decimal" or "money" or "smallmoney")){throw new NotSupportedException("数の既定値は、"+type+" の列には書けません。");}
        var scale=type.Name=="decimal"?type.Scale??0:4;
        if(scale<=28){number=decimal.Round(number,scale,MidpointRounding.AwayFromZero);}
        var digits=type.Name switch{"money"=>15,"smallmoney"=>6,_=>(type.Precision??18)-scale};
        if(digits<29&&decimal.Truncate(Math.Abs(number))>=(decimal)Math.Pow(10,digits)){throw new NotSupportedException("既定値が、列の型の範囲に入りません。");}
        return this.Literal(number);
    }

    private string InTable(string schema,string table,IReadOnlyList<string> columns,SqlServerConstraintExpression expression,Func<NativeExpression,string> write){
        this.Begin([]);
        var native=this.Native(schema,table,columns,expression);
        this.types.Table(schema,table,columns,[native]);
        var text=write(native);
        return text.Contains(MySqlSupport.Prefix,StringComparison.Ordinal)?throw new NotSupportedException("値の範囲を確かめる関数が要る式です。MySQL は、表の式の中から、作った関数を呼べません。"):text;
    }
    private NativeExpression Native(string schema,string table,IReadOnlyList<string> columns,SqlServerConstraintExpression expression){
        NativeExpression Of(SqlServerConstraintExpression? operand)=>this.Native(schema,table,columns,operand??throw new InvalidDataException("表の式の形が正しくありません。"));
        NativeExpression[] Arguments()=>[..(expression.Arguments??[]).Select(Of)];
        SqlTypeDescriptor TypeOf(NativeExpression item){
            this.types.Table(schema,table,columns,[item]);
            return this.types.Get(item);
        }
        NativeBinaryExpression Binary(string operation)=>new(operation,Of(expression.Left),Of(expression.Right)){UsesSqlNullSemantics=true};
        NativeSqlOperator Like(){
            var (value,pattern)=(Of(expression.Left),Of(expression.Right));
            var ansi=!SqlTypeRules.IsUnicode(TypeOf(value))&&expression.Right is{Operation:SqlConstraintOperation.String,Unicode:false};
            return new(ansi?"AnsiLike":"Like",[value,pattern,new NativeConstantExpression(null),new NativeConstantExpression(null)]);
        }
        switch(expression.Operation){
            case SqlConstraintOperation.Column:return new NativeColumnExpression(expression.Column!);
            case SqlConstraintOperation.Int32:return new NativeConstantExpression(expression.Integer);
            case SqlConstraintOperation.String:return new NativeConstantExpression(expression.Literal);
            case SqlConstraintOperation.Null:return new NativeConstantExpression(null);
            case SqlConstraintOperation.Number or SqlConstraintOperation.Negate:
                return expression.TryExactDecimal(out var number)?new NativeConstantExpression(number):throw new NotSupportedException("28桁を超える数は書けません。");
            case SqlConstraintOperation.Equal:return Binary("==");
            case SqlConstraintOperation.NotEqual:return Binary("!=");
            case SqlConstraintOperation.Less:return Binary("<");
            case SqlConstraintOperation.LessOrEqual:return Binary("<=");
            case SqlConstraintOperation.Greater:return Binary(">");
            case SqlConstraintOperation.GreaterOrEqual:return Binary(">=");
            case SqlConstraintOperation.And:return Binary("&&");
            case SqlConstraintOperation.Or:return Binary("||");
            case SqlConstraintOperation.IsNull:return new NativeSqlOperator("IsNull",[Of(expression.Left)]);
            case SqlConstraintOperation.IsNotNull:return new NativeUnaryExpression("!",new NativeSqlOperator("IsNull",[Of(expression.Left)]));
            case SqlConstraintOperation.Like:return Like();
            case SqlConstraintOperation.NotLike:return new NativeUnaryExpression("!",Like());
            case SqlConstraintOperation.Add or SqlConstraintOperation.Subtract or SqlConstraintOperation.Multiply:{
                var (left,right)=(Of(expression.Left),Of(expression.Right));
                var joins=expression.Operation==SqlConstraintOperation.Add&&SqlTypeRules.IsString(TypeOf(left))&&SqlTypeRules.IsString(TypeOf(right));
                return new NativeSqlOperator(joins?"Concat":expression.Operation.ToString(),[left,right]);
            }
            case SqlConstraintOperation.ReplaceNull:return new NativeSqlOperator("IsNullValue",[Of(expression.Left),Of(expression.Right)]);
            case SqlConstraintOperation.Conditional:return new NativeSqlOperator("Case",[Of(expression.Left),Of(expression.Right),Of(expression.Alternative)]);
            case SqlConstraintOperation.ConvertBit:return new NativeSqlConversion("bit",Of(expression.Left));
            case SqlConstraintOperation.ConvertNVarChar:return new NativeSqlConversion(string.Create(CultureInfo.InvariantCulture,$"nvarchar({expression.Integer})"),Of(expression.Left));
            case SqlConstraintOperation.Concat:return new NativeSqlOperator("ConcatStrings",[..Arguments()]);
            case SqlConstraintOperation.GetDate or SqlConstraintOperation.GetUtcDate or SqlConstraintOperation.SysDateTime or SqlConstraintOperation.SysUtcDateTime or SqlConstraintOperation.NewId:
                throw new NotSupportedException("読むたびに変わる値は、MySQL では CHECK と計算列に書けません。");
            default:throw new NotSupportedException("この式は、MySQL の表にはまだ書けません。 "+expression.ToSql());
        }
    }
}
