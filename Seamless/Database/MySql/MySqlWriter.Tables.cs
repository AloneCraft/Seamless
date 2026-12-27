using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

// 表に付ける式。CHECK、既定値、計算列の中では、MySQL は自分で作った関数を呼べない。値の範囲はその場の式で確かめ、ほかの補助の関数が要る式は断る。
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
        // NULL でないことを調べる列は、MySQL の普通の書き方で書く。答えは同じで、もう一度取り込める。
        type.Name=="bit"&&expression is{Operation:SqlConstraintOperation.Conditional,Left:{Operation:SqlConstraintOperation.IsNull,Left:{Operation:SqlConstraintOperation.Column} tested},
            Right:{Operation:SqlConstraintOperation.ConvertBit,Left:{Operation:SqlConstraintOperation.Int32,Integer:0}},Alternative:{Operation:SqlConstraintOperation.ConvertBit,Left:{Operation:SqlConstraintOperation.Int32,Integer:1}}}
            ?this.InTable(schema,table,columns,tested,native=>this.Expression(native)+" IS NOT NULL")
            :this.InTable(schema,table,columns,expression,native=>this.ConvertTo(native,null,type));
    /// <summary>列の既定値を MySQL の形で書けない理由。書けるか、既定値が無ければ null。</summary>
    internal string? DefaultProblem(string schema,TableCatalog table,ColumnCatalog column){
        if(column.DefaultDefinition is null){return null;}
        try{
            // 手続きを書いている途中にも調べるので、型や引数を混ぜない。
            _=new MySqlWriter(this.source).Default(schema,table.Name,column,this.ColumnType(schema,table.Name,column.Name));
            return null;
        }catch(NotSupportedException error){return error.Message;}
    }
    /// <summary>既定値を外した列に、値を書かないで行を足す文を断る。黙って違う値が入るのを防ぐ。</summary>
    private void RefuseLostDefault(string schema,string table,IEnumerable<string> written){
        if(schema.Length==0||this.TableDefinition(schema,table) is not{} definition){return;}
        var lost=definition.Columns.FirstOrDefault(column=>column.DefaultDefinition is not null&&!written.Contains(column.Name)&&this.DefaultProblem(schema,definition,column) is not null);
        if(lost is not null){
            throw new NotSupportedException($"列 {lost.Name} の既定値 {lost.DefaultDefinition} を MySQL へ書き出せないので、この列に値を書かないで {table} へ行を足すと、元の DB と違う値が入るか、エラーになります。INSERT で {lost.Name} にも値を書くと、書き出せます。");
        }
    }
    /// <summary>列の既定値。書いても書かなくても同じ NULL は null を返す。</summary>
    internal string? Default(string schema,string table,ColumnCatalog column,SqlTypeDescriptor type)=>
        this.Default(schema,table,column.DefaultExpression??throw new NotSupportedException("既定値の式を読み取れません。"),type);
    private string? Default(string schema,string table,SqlServerConstraintExpression expression,SqlTypeDescriptor type){
        switch(expression.Operation){
            case SqlConstraintOperation.Null:return null;
            case SqlConstraintOperation.GetDate or SqlConstraintOperation.GetUtcDate or SqlConstraintOperation.SysDateTime or SqlConstraintOperation.SysUtcDateTime:{
                // smalldatetime は分までで、文字への直し方は設定で変わる。
                if(type.Name is not("date" or "datetime" or "datetime2" or "datetimeoffset")){throw new NotSupportedException("今の日時の既定値は、"+type+" の列には書けません。");}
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
        this.tabled=true;
        try{
            var native=this.Native(schema,table,columns,expression);
            this.types.Table(schema,table,columns,[native]);
            var text=Inline(write(native));
            if(text.Contains(MySqlSupport.Prefix,StringComparison.Ordinal)){throw new NotSupportedException("補助の関数が要る計算です。MySQL は、表の式の中から、作った関数を呼べません。");}
            // 式を2回ずつ書くので、重なるほど長くなる。
            return text.Length<=maximumFormula?text:throw new NotSupportedException("値の範囲を確かめる式が、長くなりすぎます。");
        }finally{this.tabled=false;}
    }
    private const int maximumFormula=16000;
    // 表の式を書いているところか。
    private bool tabled;
    /// <summary>整数の計算の答えが、型の範囲に入るかを確かめる。表の式では、入らない値だけ bigint もあふれる数を掛け、割って戻す。このエラーは sql_mode に依らない。</summary>
    /// <remarks>MySQL の掛け算は、答えがちょうど -2^63 でもエラーになる。2倍して1を足すと、範囲の両端が正と負で同じ大きさになり、そこに当たらない。</remarks>
    private string CheckedWhole(SqlTypeDescriptor type,string text)=>!this.tabled?Checked(type,text):type.Name switch{
        "int"=>"((("+text+"*2+1)*2147483648 DIV 2147483648-1) DIV 2)",
        "smallint"=>"((("+text+"*2+1)*140737488355328 DIV 140737488355328-1) DIV 2)",
        "tinyint"=>"((("+text+"*2-255)*36028797018963968 DIV 36028797018963968+255) DIV 2)",
        _=>Checked(type,text)
    };
    // 補助の関数の呼び出しを、同じ答えの式に置き換える。範囲の外では、大きすぎる EXP のエラーになる。このエラーも sql_mode に依らない。
    private static string Inline(string text){
        var result=new global::System.Text.StringBuilder();
        for(var index=0;index<text.Length;){
            if(text[index] is '\'' or '`'){
                var end=Quoted(text,index);
                result.Append(text,index,end-index);
                index=end;
                continue;
            }
            var open=text.AsSpan(index).StartsWith(MySqlSupport.Prefix,StringComparison.Ordinal)?text.IndexOf('(',index):-1;
            if(open<0){result.Append(text[index++]);continue;}
            var close=Closing(text,open);
            var name=text[(index+MySqlSupport.Prefix.Length)..open];
            result.Append(Inlined(name,Inline(text[(open+1)..close]))??text[index..(close+1)]);
            index=close+1;
            if(result.Length>maximumFormula){throw new NotSupportedException("値の範囲を確かめる式が、長くなりすぎます。");}
        }
        return result.ToString();
    }
    private static string? Inlined(string name,string value){
        switch(name){
            case "tinyint":return Ranged("0","255","SIGNED");
            case "smallint":return Ranged("-32768","32767","SIGNED");
            case "int":return Ranged("-2147483648","2147483647","SIGNED");
            case "bigint":return Ranged("-9223372036854775808","9223372036854775807","SIGNED");
            case "money":return Ranged("-922337203685477.5808","922337203685477.5807","DECIMAL(19,4)");
            case "smallmoney":return Ranged("-214748.3648","214748.3647","DECIMAL(10,4)");
        }
        if(name.Split('_') is not["decimal",var first,var second]){return null;}
        var (precision,scale)=(int.Parse(first,CultureInfo.InvariantCulture),int.Parse(second,CultureInfo.InvariantCulture));
        var most=(precision==scale?"0":new string('9',precision-scale))+(scale==0?"":"."+new string('9',scale));
        return Ranged("-"+most,most,"DECIMAL("+first+","+second+")");

        string Ranged(string low,string high,string type)=>
            "(CASE WHEN ROUND("+value+","+(type=="SIGNED"?"0":type.Split(',',')')[1])+") NOT BETWEEN "+low+" AND "+high+" THEN CAST(EXP(1000+ABS("+value+")) AS "+type+") ELSE CAST("+value+" AS "+type+") END)";
    }
    // 引用符の中を飛ばして、対応する括弧を探す。
    private static int Closing(string text,int open){
        var depth=0;
        for(var index=open;index<text.Length;index++){
            if(text[index] is '\'' or '`'){index=Quoted(text,index)-1;}
            else if(text[index]=='('){depth++;}
            else if(text[index]==')'&&--depth==0){return index;}
        }
        throw new InvalidDataException("表の式の形が正しくありません。");
    }
    private static int Quoted(string text,int start){
        var index=start+1;
        while(text[index]!=text[start]){index+=text[index]=='\\'&&text[start]=='\''?2:1;}
        return index+1;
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
