using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

/// <summary>表の列、既定値、計算列、CHECK を書く。</summary>
internal sealed partial class PostgreSqlWriter{
    /// <summary>書いている表の決まり。表の決まりの中には、問い合わせを書けない。</summary>
    private enum TableRule{None,Default,Check,Computed,Function}
    private TableRule rule;
    // 今の時刻は、1つの文の中ではいつ読んでも同じ時刻になるように、問い合わせで包む。
    private string Now(string text)=>this.rule==TableRule.None?"(SELECT "+text+")":text;

    /// <summary>表の列の型。文字の列には、比べ方も付ける。</summary>
    internal string ColumnType(SqlTypeDescriptor type)=>type.Name=="time"?"time("+TimeDigits(type).ToString(CultureInfo.InvariantCulture)+")"
        :Type(type)+(IsCharacters(type)?" COLLATE "+PostgreSqlSupport.Collation(this.Collation(type)):"");
    /// <summary>時刻の、秒より下の桁。PostgreSQL は6桁まで。</summary>
    internal static int TimeDigits(SqlTypeDescriptor type)=>type.Name switch{"datetime"=>3,"smalldatetime" or "date"=>0,_=>Math.Min(type.Scale??7,(byte)6)};
    /// <summary>一意の決まりと索引で比べる値。文字は、後ろの空白の違いを無視する。</summary>
    internal string IndexKey(string column,SqlTypeDescriptor type)=>this.IgnoresTrailingSpaces(type)?"rtrim("+this.Quote(column)+")":this.Quote(column);
    /// <summary>後ろの空白の違いを、PostgreSQL が区別してしまう文字の列か。char は PostgreSQL も無視する。</summary>
    internal bool IgnoresTrailingSpaces(SqlTypeDescriptor type)=>IsCharacters(type)&&type.Name is not ("char" or "nchar")&&!this.IsOrdinal(type);

    /// <summary>列の既定値を PostgreSQL の形で書けない理由。書けるか、既定値が無ければ null。</summary>
    internal string? DefaultProblem(string schema,TableCatalog table,ColumnCatalog column){
        if(column.DefaultDefinition is null||column.IsIdentity){return null;}
        if(column.DefaultExpression is not{} value){return "既定値を表す C# の定義がありません。";}
        if(source.Column(schema,table.Name,column.Name) is not{} type){return "型が決まりません。";}
        // 手続きを書いている途中にも調べるので、型や引数を混ぜない。
        try{
            _=new PostgreSqlWriter(source).Default(schema,table.Name,value,type);
            return null;
        }catch(NotSupportedException error){return error.Message;}
    }
    // 外した既定値の代わりに NULL が入ると、黙って違う行になってしまう。columns は、値を書く列。
    private void RefuseLostDefaults(string schema,string name,IEnumerable<string> columns){
        if(this.TableDefinition(schema,name) is not{} table){return;}
        if(table.Columns.FirstOrDefault(column=>!columns.Contains(column.Name)&&this.DefaultProblem(schema,table,column) is not null) is{} lost){
            throw new NotSupportedException("既定値を書き出せなかった列を省く INSERT は、違う値が入るため書けません。 "+schema+"."+name+"."+lost.Name);
        }
    }
    internal string Default(string schema,string table,SqlServerConstraintExpression value,SqlTypeDescriptor type)=>value switch{
        {Operation:SqlConstraintOperation.Null}=>"NULL",
        {Operation:SqlConstraintOperation.NextSequence,SequenceSchema:{} owner,SequenceName:{} name}=>"nextval("+this.Literal(this.Relation(owner,name))+"::regclass)",
        // datetime の今の時刻を、桁の多い型の列へ入れる。
        {Operation:SqlConstraintOperation.GetDate or SqlConstraintOperation.GetUtcDate} when type.Name=="datetime2"=>this.Rule(TableRule.Default,schema,table,[],value,(expression,text)=>text+"::"+Type(type)),
        // 年月日の順に書いた定数は、どの製品も同じ値に読む。
        {Operation:SqlConstraintOperation.String,Literal:{} text} when type.Name is "date" or "time" or "datetime2"&&PostgreSqlTypes.Moment(text,new(DatabaseTypeKind.DateTime,true,Scale:type.Scale,SqlTypeName:type.Name)) is{} moment
            =>this.Literal(moment)+"::"+this.ColumnType(type),
        _ when type.Name=="time"=>throw new NotSupportedException("time の列の既定値は、まだ PostgreSQL の形で書けません。"),
        _=>this.Rule(TableRule.Default,schema,table,[],value,(expression,text)=>this.Stored(expression,text,type))
    };
    internal string Check(string schema,string table,IEnumerable<string> columns,SqlServerConstraintExpression condition)=>
        this.Rule(TableRule.Check,schema,table,columns,condition,static (_,text)=>text);
    internal string Computed(string schema,string table,IEnumerable<string> columns,SqlServerConstraintExpression value,SqlTypeDescriptor type){
        var text=this.Rule(TableRule.Computed,schema,table,columns,value,(expression,result)=>Exact(this.Stored(expression,result,type),type));
        RefuseVarying(text);
        return text;
    }
    // 計算列には、設定で答えが変わりうる関数を書けない。
    private static void RefuseVarying(string text){
        if(Varies(text)){throw new NotSupportedException("日付を文字にする式や、読むたびに値の変わる式は、PostgreSQL の計算列にできません。");}
    }
    /// <summary>書いた式が、設定や時刻で答えの変わりうる関数を使っているか。</summary>
    internal static bool Varies(string text)=>text.Contains("to_char(",StringComparison.Ordinal)||text.Contains("concat(",StringComparison.Ordinal)||text.Contains("clock_timestamp(",StringComparison.Ordinal)||text.Contains("gen_random_uuid(",StringComparison.Ordinal);

    // ---- 表の決まりから呼ぶ関数 ----
    /// <summary>表の決まりから呼ぶ関数。使われる物が先になる順に並ぶ。表より先に作る。</summary>
    internal List<(NativeScalarFunction Function,string Sql)> RuleFunctions{get;private init;}=[];
    // PostgreSQL は、計算列の式が、同じ引数ならいつも同じ値になることを求める。関数にはその印を付け、本当にそうかを、ここで確かめる。
    private void RuleFunction(NativeScalarFunction function){
        if(this.RuleFunctions.Any(item=>item.Function==function)){return;}
        try{
            var sql=new PostgreSqlWriter(source){rule=TableRule.Function,RuleFunctions=this.RuleFunctions}.Scalar(function)[0];
            RefuseVarying(sql);
            if(SqlObjectOrder.References(sql).Any(name=>name!=(function.Schema,function.Name)&&!this.RuleFunctions.Any(item=>(item.Function.Schema,item.Function.Name)==name))){
                throw new NotSupportedException("表を読む関数は、PostgreSQL の表の決まりから呼べません。表の中身が変わっても、計算し直さないためです。");
            }
            this.RuleFunctions.Add((function,sql));
        }catch(NotSupportedException error){throw new NotSupportedException("関数 "+function.Schema+"."+function.Name+": "+error.Message);}
    }
    private string Rule(TableRule kind,string schema,string table,IEnumerable<string> columns,SqlServerConstraintExpression rule,Func<NativeExpression,string,string> finish){
        this.Begin([]);
        this.rule=kind;
        try{
            var expression=this.Meaning(schema,table,rule);
            this.types.Table(schema,table,columns,[expression]);
            return finish(expression,this.Expression(expression));
        }finally{this.rule=TableRule.None;}
    }

    // 制約の式を、問い合わせと同じ意味の並びへ直す。
    private NativeExpression Meaning(string schema,string table,SqlServerConstraintExpression rule){
        NativeExpression Of(SqlServerConstraintExpression? part)=>this.Meaning(schema,table,part??throw Unknown());
        NativeSqlOperator Call(string name,params NativeExpression[] arguments)=>new("Function",[new NativeConstantExpression(name),..arguments]);
        NativeBinaryExpression Both(string operation)=>new(operation,Of(rule.Left),Of(rule.Right)){UsesSqlNullSemantics=true};
        switch(rule.Operation){
            case SqlConstraintOperation.Column when rule.Column is{} name:return new NativeColumnExpression(name);
            case SqlConstraintOperation.Int32 when rule.Integer is{} number:return new NativeConstantExpression(number);
            case SqlConstraintOperation.Number or SqlConstraintOperation.Negate when rule.TryExactDecimal(out var number):
                return new NativeConstantExpression(number);
            case SqlConstraintOperation.String when rule.Literal is{} text:
                return rule.Unicode||text.All(char.IsAscii)?new NativeConstantExpression(text)
                    :throw new NotSupportedException("N の付いていない文字の定数に、英数字と記号のほかの文字があります。SQL Server では、文字コードによって値が変わります。");
            case SqlConstraintOperation.Null:return new NativeConstantExpression(null);
            case SqlConstraintOperation.GetDate:return Call("GETDATE");
            case SqlConstraintOperation.GetUtcDate:return Call("GETUTCDATE");
            case SqlConstraintOperation.SysDateTime:return Call("SYSDATETIME");
            case SqlConstraintOperation.SysUtcDateTime:return Call("SYSUTCDATETIME");
            case SqlConstraintOperation.NewId when this.rule==TableRule.Default:return Call("NEWID");
            case SqlConstraintOperation.Upper:return Call("UPPER",Of(rule.Left));
            case SqlConstraintOperation.Replicate:return new NativeSqlOperator("Replicate",[Of(rule.Left),Of(rule.Right)]);
            case SqlConstraintOperation.Concat when rule.Arguments is{} parts:return Call("CONCAT",[..parts.Select(Of)]);
            case SqlConstraintOperation.IsJson:return Call("ISJSON",Of(rule.Left));
            case SqlConstraintOperation.JsonValue or SqlConstraintOperation.JsonQuery when rule.Arguments is{} parts:
                return Call(rule.Operation==SqlConstraintOperation.JsonValue?"JSON_VALUE":"JSON_QUERY",[..parts.Select(Of)]);
            case SqlConstraintOperation.TryConvertDateTime2 when rule is{Integer:{} scale,Right:{Operation:SqlConstraintOperation.Int32,Integer:126}}:
                return new NativeSqlConversion(FormattableString.Invariant($"datetime2({scale})"),Call("TRY_ISO_DATETIME2",Of(rule.Left)));
            case SqlConstraintOperation.ReplaceNull:return new NativeSqlOperator("IsNullValue",[Of(rule.Left),Of(rule.Right)]);
            case SqlConstraintOperation.DateAddDay or SqlConstraintOperation.DateAddYear:
                return Call("DATEADD",new NativeSqlOperator("Keyword",[new NativeConstantExpression(rule.Operation==SqlConstraintOperation.DateAddDay?"day":"year")]),Of(rule.Left),Of(rule.Right));
            case SqlConstraintOperation.ScalarFunction when rule is{FunctionSchema:{} owner,FunctionName:{} name}:
                // 名前の大文字と小文字は、宣言の書き方に合わせる。
                return source.Function(owner,name) is{} function?new NativeScalarCall(function.Schema,function.Name,[..(rule.Arguments??[]).Select(Of)])
                    :throw new NotSupportedException("表の決まりから呼ぶ関数 "+owner+"."+name+" を、書き出しません。");
            case SqlConstraintOperation.Conditional:return new NativeSqlOperator("Case",[Of(rule.Left),Of(rule.Right),Of(rule.Alternative)]);
            case SqlConstraintOperation.ConvertBit:return new NativeSqlConversion("bit",Of(rule.Left));
            case SqlConstraintOperation.ConvertNVarChar when rule.Integer is{} length:return new NativeSqlConversion(FormattableString.Invariant($"nvarchar({length})"),Of(rule.Left));
            case SqlConstraintOperation.Add:return new NativeSqlOperator(IsText(rule.Left)&&IsText(rule.Right)?"Concat":"Add",[Of(rule.Left),Of(rule.Right)]);
            case SqlConstraintOperation.Subtract:return new NativeSqlOperator("Subtract",[Of(rule.Left),Of(rule.Right)]);
            case SqlConstraintOperation.Multiply:return new NativeSqlOperator("Multiply",[Of(rule.Left),Of(rule.Right)]);
            case SqlConstraintOperation.IsNull:return new NativeSqlOperator("IsNull",[Of(rule.Left)]);
            case SqlConstraintOperation.IsNotNull:return new NativeUnaryExpression("!",new NativeSqlOperator("IsNull",[Of(rule.Left)]));
            case SqlConstraintOperation.And:return Both("&&");
            case SqlConstraintOperation.Or:return Both("||");
            case SqlConstraintOperation.Equal:return Both("==");
            case SqlConstraintOperation.NotEqual:return Both("!=");
            case SqlConstraintOperation.Less:return Both("<");
            case SqlConstraintOperation.LessOrEqual:return Both("<=");
            case SqlConstraintOperation.Greater:return Both(">");
            case SqlConstraintOperation.GreaterOrEqual:return Both(">=");
            case SqlConstraintOperation.Like or SqlConstraintOperation.NotLike:{
                // 両方が varchar のときだけ、値の後ろに余った空白を無視する。
                var ansi=!IsUnicode(rule.Left)&&!IsUnicode(rule.Right);
                var match=new NativeSqlOperator(ansi?"AnsiLike":"Like",[Of(rule.Left),Of(rule.Right),new NativeConstantExpression(null),new NativeConstantExpression(null)]);
                return rule.Operation==SqlConstraintOperation.Like?match:new NativeUnaryExpression("!",match);
            }
            default:throw Unknown();
        }
        SqlTypeDescriptor? ColumnOf(SqlServerConstraintExpression part)=>part is{Operation:SqlConstraintOperation.Column,Column:{} name}?source.Column(schema,table,name):null;
        SqlTypeDescriptor? Returned(SqlServerConstraintExpression part)=>source.Function(part.FunctionSchema??"",part.FunctionName??"") is{} function?NativeTypeSource.Parse(function.ReturnSqlType):null;
        bool IsText(SqlServerConstraintExpression? part)=>part?.Operation switch{
            SqlConstraintOperation.Column=>ColumnOf(part) is{} type&&IsCharacters(type),
            SqlConstraintOperation.String or SqlConstraintOperation.Concat or SqlConstraintOperation.Upper or SqlConstraintOperation.Replicate or SqlConstraintOperation.ConvertNVarChar
                or SqlConstraintOperation.JsonValue or SqlConstraintOperation.JsonQuery=>true,
            SqlConstraintOperation.ScalarFunction=>Returned(part) is{} type&&IsCharacters(type),
            SqlConstraintOperation.ReplaceNull=>IsText(part.Left),
            SqlConstraintOperation.Conditional=>IsText(part.Right),
            SqlConstraintOperation.Add=>IsText(part.Left)&&IsText(part.Right),
            _=>false
        };
        bool IsUnicode(SqlServerConstraintExpression? part)=>part switch{
            {Operation:SqlConstraintOperation.String}=>part.Unicode,
            {Operation:SqlConstraintOperation.Column}=>ColumnOf(part) is not{} type||SqlTypeRules.IsUnicode(type),
            {Operation:SqlConstraintOperation.Upper}=>IsUnicode(part.Left),
            {Operation:SqlConstraintOperation.ScalarFunction}=>Returned(part) is not{} type||SqlTypeRules.IsUnicode(type),
            _=>true
        };
        NotSupportedException Unknown()=>new("この式は、まだ PostgreSQL の形で書けません。 "+rule.Operation);
    }
}
