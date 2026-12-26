using System.Collections.Immutable;
using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.PostgreSql;

// トリガーを書く。SQL Server と同じく、1つの文につき1回だけ動かし、変わった行は inserted と deleted の表で読む。
internal sealed partial class PostgreSqlWriter{
    /// <summary>今動いているトリガーの印を置く設定の名前。自分の書き込みで、自分をもう一度動かさないために使う。</summary>
    private const string runningTrigger="seamless_trigger.running";
    private const string updatedColumns="\"@@updated\"";
    // 問い合わせの中で読める行。外側の問い合わせほど前にある。
    private sealed record TriggerRow(string Schema,string Table,string Alias,string? Qualifier,string? QualifierSchema);
    private readonly List<List<TriggerRow>> triggerScopes=[];
    private readonly List<string> testedColumns=[];
    private TriggerActionType triggerEvent;
    private (string Schema,string Table) triggerTable;
    private int triggerValues;

    /// <summary>書いたトリガー。Columns は、更新する列に入っているかを調べる列。</summary>
    internal sealed record TriggerFunction(string Sql,TriggerActionType Event,IReadOnlyList<string> Columns);
    internal static string EventName(TriggerActionType action)=>action switch{
        TriggerActionType.Insert=>"INSERT",TriggerActionType.Update=>"UPDATE",TriggerActionType.Delete=>"DELETE",
        _=>throw new NotSupportedException("この種類のトリガーは、PostgreSQL の形で書けません。")
    };
    /// <summary>消す行があれば必ず取り消すトリガー(INSTEAD OF DELETE)の本体。</summary>
    internal string RejectingTrigger(string function,SqlServerImportedDeleteTriggers.Rejection rejection)=>
        "CREATE FUNCTION "+function+"() RETURNS trigger LANGUAGE plpgsql AS "+Quoted("\nBEGIN\n    "+Raise(TextLiteral(rejection.Message),rejection.State)+"\nEND ")+";";
    private static string Raise(string message,int state)=>FormattableString.Invariant($"RAISE EXCEPTION USING MESSAGE={message},DETAIL='Number 50000, State {state}';");
    private static string Quoted(string text){
        var tag="$trigger$";
        while(text.Contains(tag,StringComparison.Ordinal)){tag=tag[..^1]+"_$";}
        return tag+text+tag;
    }
    /// <summary>書き込みの後に動くトリガーを、1つの操作の分だけ書く。</summary>
    /// <param name="mark">トリガーごとに違う印。</param>
    internal TriggerFunction Trigger(string schema,string table,SqlServerTriggerProgram program,TriggerActionType action,string function,string mark){
        this.Begin([]);
        this.declarations.Clear();
        this.body.Clear();
        this.triggerScopes.Clear();
        this.testedColumns.Clear();
        this.triggerValues=0;
        this.countRows=null;
        (this.triggerEvent,this.triggerTable)=(action,(schema,table));
        this.indent=1;
        var statements=program.Body;
        // 「行が無ければ終わる」という決まった始まりと、失敗を記録する決まった TRY。どちらも、C# で動かせる形のときに確かめてある。
        if(statements is [{Kind:StatementKind.Declare},{Kind:StatementKind.SetVariable,Assignments:[{Name:var count,Value.Kind:ExpressionKind.RowCount}]},{Kind:StatementKind.If},{Kind:StatementKind.SetNoCount},..]){
            this.TriggerStatement(statements[0]);
            var name=this.Parameter(count);
            this.Line(name+":=(SELECT count(*) FROM "+(action==TriggerActionType.Delete?"deleted":"inserted")+");");
            this.Line("IF "+name+"=0 THEN RETURN NULL; END IF;");
            statements=statements[4..];
        }
        if(statements is [{Kind:StatementKind.TryCatch,Steps:{} guarded}]){statements=guarded;}
        foreach(var statement in statements){this.TriggerStatement(statement);}
        this.Line("RETURN NULL;");
        if(this.testedColumns.Count>0){
            // 更新する列の印は、行の数を調べて終わるより前に、必ず読んで消す。
            this.Declare(updatedColumns+" text;");
            this.body.InsertRange(0,["    "+updatedColumns+":=coalesce(pg_catalog.current_setting('"+PostgreSqlSupport.UpdatedColumns+"',true),'');",
                "    PERFORM pg_catalog.set_config('"+PostgreSqlSupport.UpdatedColumns+"','',true);"]);
        }
        var text="\n#variable_conflict use_column\n"+(this.declarations.Count>0?"DECLARE\n"+string.Concat(this.declarations.Select(static line=>"    "+line+"\n")):"")
            +"BEGIN\n"+string.Concat(this.body.Select(static line=>line+"\n"))+"END ";
        return new("CREATE FUNCTION "+function+"() RETURNS trigger LANGUAGE plpgsql SET "+runningTrigger+" TO "+TextLiteral(mark)+" AS "+Quoted(text)+";",action,[..this.testedColumns]);
    }
    /// <summary>自分の書き込みから直接起こされたときは動かない、という条件。</summary>
    internal static string NotNested(string mark)=>"WHEN (pg_catalog.current_setting('"+runningTrigger+"',true) IS DISTINCT FROM "+TextLiteral(mark)+")";

    // ---- 文 ----
    private void TriggerSteps(IEnumerable<Statement> steps){
        this.indent++;
        var first=this.body.Count;
        foreach(var step in steps){this.TriggerStatement(step);}
        if(this.body.Count==first){this.Line("NULL;");}
        this.indent--;
    }
    private void TriggerStatement(Statement statement){
        switch(statement){
            case{Kind:StatementKind.SetNoCount}:return;
            case{Kind:StatementKind.Declare,Variables:{} variables}:
                foreach(var variable in variables){
                    var type=variable switch{
                        {Type:SqlDataTypeOption.Int,Special:null}=>SqlTypeRules.Int,
                        {Type:SqlDataTypeOption.SmallInt,Special:null}=>new("smallint"),
                        {Type:SqlDataTypeOption.TinyInt,Special:null}=>new("tinyint"),
                        {Type:SqlDataTypeOption.DateTime,Special:null}=>SqlTypeRules.DateTime,
                        _=>throw new NotSupportedException("変数 "+variable.Name+" の型は、トリガーの中では PostgreSQL の形で書けません。")
                    };
                    this.types.Variables[variable.Name]=type;
                    this.parameters[variable.Name]=Variable(variable.Name.TrimStart('@'));
                    this.Declare(this.Parameter(variable.Name)+" "+Type(type)+";");
                }
                return;
            case{Kind:StatementKind.Block,Steps:[{Kind:StatementKind.RaiseError,Arguments:[{Name:{} format},_,{Integer:var state},..var arguments]},{Kind:StatementKind.Rollback}]}:{
                // 失敗すると、書き込みも取引も取り消される。
                var parts=format.Split("%d",StringSplitOptions.None);
                var message=string.Join(",",parts.SelectMany((part,index)=>index==0?[TextLiteral(part)]
                    :new[]{"COALESCE("+this.Parameter(arguments[index-1].Name!)+"::text,'(null)')",TextLiteral(part)}));
                this.Line(Raise(parts.Length==1?message:"concat("+message+")",state));
                return;
            }
            case{Kind:StatementKind.Block,Steps:{} steps}:
                foreach(var step in steps){this.TriggerStatement(step);}
                return;
            case{Kind:StatementKind.If,Predicate:{} condition,Then:{} then}:
                this.Line("IF "+this.TriggerText(this.TriggerCondition(condition))+" THEN");
                this.TriggerSteps([then]);
                if(statement.Else is{} otherwise){
                    this.Line("ELSE");
                    this.TriggerSteps([otherwise]);
                }
                this.Line("END IF;");
                return;
            case{Kind:StatementKind.SetVariable,Assignments:[{XmlModify:false} assignment]}:{
                var value=this.TriggerScalar(assignment.Value);
                _=this.types.Of(value);
                this.Line(this.Parameter(assignment.Name)+":="+this.ConvertTo(value,null,this.types.Variables[assignment.Name])+";");
                return;
            }
            case{Kind:StatementKind.SelectIntoVariables,Assignments:{} assignments,Relations:{} relations}:{
                this.triggerScopes.Add([]);
                var from=string.Join(" CROSS JOIN ",relations.Select(this.TriggerRelation));
                var where=statement.Predicate is{} filter?" WHERE "+this.TriggerText(this.TriggerCondition(filter)):"";
                var values=assignments.Select((assignment,index)=>{
                    var value=this.TriggerScalar(assignment.Value);
                    _=this.types.Of(value);
                    return this.ConvertTo(value,null,this.types.Variables[assignment.Name])+FormattableString.Invariant($" AS v{index+1}");
                }).ToArray();
                this.triggerScopes.RemoveAt(this.triggerScopes.Count-1);
                var select="SELECT "+string.Join(",",values)+" FROM "+from+where;
                var targets=assignments.Select(assignment=>this.Parameter(assignment.Name)).ToArray();
                if(targets.Any(target=>select.Contains(target,StringComparison.Ordinal))){throw new NotSupportedException("代入する変数を、同じ文の中で読む SELECT は、PostgreSQL の形で書けません。");}
                // 行が無ければ変数は変わらず、行が多ければ最後の行の値になる。
                this.Declare(currentRow+" record;");
                this.Line("FOR "+currentRow+" IN "+select+" LOOP");
                for(var index=0;index<targets.Length;index++){this.Line("    "+targets[index]+":="+currentRow+FormattableString.Invariant($".v{index+1};"));}
                this.Line("END LOOP;");
                return;
            }
            case{Kind:StatementKind.InsertFromInserted,Relations:[var target],Columns:{} columns,Arguments:{} arguments}:{
                var (owner,table)=this.TriggerTarget(target,columns);
                this.RefuseLostDefaults(owner,table,columns);
                this.triggerScopes.Add([]);
                var from=this.TriggerFrom(statement.From??new(Table:new("inserted",null,null)));
                var values=columns.Select((column,index)=>this.TriggerStored(arguments[index],owner,table,column)).ToArray();
                var where=statement.Predicate is{} filter?" WHERE "+this.TriggerText(this.TriggerCondition(filter)):"";
                this.triggerScopes.RemoveAt(this.triggerScopes.Count-1);
                this.Line("INSERT INTO "+this.Relation(owner,table)+" ("+this.ColumnList(columns)+") SELECT "+string.Join(",",values)+" FROM "+from+where+";");
                return;
            }
            case{Kind:StatementKind.Update,Relations:[var target],Assignments:{} assignments,Predicate:{} predicate}:this.TriggerUpdate(target,assignments,statement.From,predicate);return;
            default:throw new NotSupportedException("トリガーの中のこの文は、まだ PostgreSQL の形で書けません。 "+statement.Kind);
        }
    }
    private void TriggerUpdate(Relation target,Assignment[] assignments,FromItem? source,Expression predicate){
        if(assignments.Any(static assignment=>assignment.XmlModify)){throw new NotSupportedException("xml の中身を書き換える UPDATE(modify)は、PostgreSQL にありません。");}
        var (owner,table)=this.TriggerTarget(target,assignments.Select(static assignment=>assignment.Name));
        var scope=new List<TriggerRow>();
        this.triggerScopes.Add(scope);
        var relation=this.TriggerRelation(target with{Schema=owner,Name=table});
        var row=scope[0];
        var from=source is null?"":" FROM "+this.TriggerFrom(source);
        // 相手の行が2つ以上あるとき、どの行の値を使うかは決まっていない。
        if(source is not null&&assignments.Any(assignment=>this.Reads(assignment.Value,scope[1..]))&&!(scope.Count==2&&this.IsSingle(predicate,scope[1]))){
            throw new NotSupportedException("更新する1行に、値の元の行が2つ以上あるとき、どの行の値になるかが決まらない UPDATE です。 "+table);
        }
        var values=assignments.Select(assignment=>{
            // PostgreSQL は、一意の制約を1行ごとに確かめる。
            if(assignment.Value.Kind is not (ExpressionKind.Integer or ExpressionKind.Text or ExpressionKind.Variable)&&this.IsUniqueColumn(owner,table,assignment.Name)){
                throw new NotSupportedException("一意の列を行ごとに違う値へ変える UPDATE は、途中でぶつかると PostgreSQL ではエラーになるため書けません。 "+table+"."+assignment.Name);
            }
            return this.Quote(assignment.Name)+"="+this.TriggerStored(assignment.Value,owner,table,assignment.Name);
        }).ToArray();
        var where=" WHERE "+this.TriggerText(this.TriggerCondition(predicate));
        this.triggerScopes.RemoveAt(this.triggerScopes.Count-1);
        this.Line("UPDATE "+relation+" SET "+string.Join(",",values)+from+where+";");
    }
    private bool IsUniqueColumn(string schema,string table,string column)=>source.IsUnique(schema,table,column)
        ||this.TriggerCatalog(schema,table).PrimaryKey?.Columns.Any(item=>item.Name==column)==true;
    // 変わった行の表か、主キーの全部の列が、条件の等号で1つに決まるか。変わった行の表は、元の表と同じ主キーで1行になる。
    private bool IsSingle(Expression predicate,TriggerRow row){
        var fixedColumns=new HashSet<string>(StringComparer.Ordinal);
        Read(predicate);
        return this.TriggerCatalog(row.Schema,row.Table).PrimaryKey is{} key&&key.Columns.All(column=>fixedColumns.Contains(column.Name));

        void Read(Expression part){
            if(part is{Kind:ExpressionKind.And,Operands:{} both}){foreach(var side in both){Read(side);}}
            if(part is not{Kind:ExpressionKind.Compare,Comparison:BooleanComparisonType.Equals,Operands:[var left,var right]}){return;}
            foreach(var (own,other) in new[]{(left,right),(right,left)}){
                if(own.Kind==ExpressionKind.Column&&this.TriggerColumn(own) is var (found,name)&&ReferenceEquals(found,row)&&!this.Reads(other,[row])){fixedColumns.Add(name);}
            }
        }
    }
    private bool Reads(Expression expression,IEnumerable<TriggerRow> rows){
        if(expression.Kind==ExpressionKind.Column&&rows.Contains(this.TriggerColumn(expression,optional:true).Row,ReferenceEqualityComparer.Instance)){return true;}
        // 内側の問い合わせの列は、内側の表の列かもしれない。はっきり外側を指す列だけを見る。
        return expression.Operands?.Any(operand=>this.Reads(operand,rows))==true;
    }

    // ---- 表 ----
    private TableCatalog TriggerCatalog(string schema,string table)=>source.Catalog?.Schemas.FirstOrDefault(item=>item.Name.Equals(schema,StringComparison.OrdinalIgnoreCase))
        ?.Tables.FirstOrDefault(item=>item.Name.Equals(table,StringComparison.OrdinalIgnoreCase))??throw new NotSupportedException("トリガーの使う表 "+schema+"."+table+" を、書き出しません。");
    private (string Schema,string Table) TriggerTarget(Relation target,IEnumerable<string> columns){
        var owner=target.Schema??throw new NotSupportedException("書き込む表のスキーマが決まりません。 "+target.Name);
        var table=this.TriggerCatalog(owner,target.Name);
        foreach(var name in columns){
            if(table.Columns.FirstOrDefault(column=>column.Name==name) is not{IsIdentity:false,ComputedDefinition:null}){throw new NotSupportedException("値を書き込めない列です。 "+target.Name+"."+name);}
        }
        return(source.Catalog!.Schemas.First(schema=>schema.Tables.Contains(table)).Name,table.Name);
    }
    private string TriggerRelation(Relation relation){
        var scope=this.triggerScopes[^1];
        var alias=FormattableString.Invariant($"r{++this.triggerValues}");
        var changed=relation.Schema is null&&(relation.Name.Equals("inserted",StringComparison.OrdinalIgnoreCase)||relation.Name.Equals("deleted",StringComparison.OrdinalIgnoreCase));
        var owner=relation.Schema??"dbo";
        var table=changed?this.TriggerCatalog(this.triggerTable.Schema,this.triggerTable.Table):this.TriggerCatalog(owner,relation.Name);
        owner=source.Catalog!.Schemas.First(schema=>schema.Tables.Contains(table)).Name;
        scope.Add(new(owner,table.Name,alias,relation.Alias??relation.Name,relation.Alias is null&&!changed?owner:null));
        var text=this.Relation(owner,table.Name);
        if(changed){
            var name=relation.Name.ToLowerInvariant();
            // PostgreSQL では、追加に消した行の表は無く、削除に入れた行の表は無い。SQL Server では、どちらも空の表になる。
            text=this.triggerEvent==TriggerActionType.Insert&&name=="deleted"||this.triggerEvent==TriggerActionType.Delete&&name=="inserted"?"(SELECT * FROM "+text+" WHERE false)":name;
        }
        return text+this.As(alias);
    }
    private string TriggerFrom(FromItem item){
        if(item.Table is{} table){return this.TriggerRelation(table);}
        var (left,right)=(this.TriggerFrom(item.Left!),this.TriggerFrom(item.Right!));
        return "("+left+" JOIN "+right+" ON "+this.TriggerText(this.TriggerCondition(item.On!))+")";
    }
    private (TriggerRow? Row,string Name) TriggerColumn(Expression column,bool optional=false){
        for(var index=this.triggerScopes.Count-1;index>=0;index--){
            var found=(from row in this.triggerScopes[index]
                where column.Qualifier is null||row.Qualifier!.Equals(column.Qualifier,StringComparison.OrdinalIgnoreCase)
                    &&(column.Schema is null||row.QualifierSchema?.Equals(column.Schema,StringComparison.OrdinalIgnoreCase)==true)
                from own in this.TriggerCatalog(row.Schema,row.Table).Columns
                where own.Name.Equals(column.Name,StringComparison.OrdinalIgnoreCase)
                select (row,own.Name)).ToArray();
            if(found.Length==1){return found[0];}
            if(found.Length>1){throw new NotSupportedException("列 "+column.Name+" が、どの表の列か決まりません。");}
        }
        return optional?(null,""):throw new NotSupportedException("列 "+column.Name+" が見つかりません。");
    }

    // ---- 式 ----
    private string TriggerText(NativeExpression expression){
        _=this.types.Of(expression);
        return this.Expression(expression);
    }
    private string TriggerStored(Expression value,string schema,string table,string column){
        var expression=this.TriggerScalar(value);
        _=this.types.Of(expression);
        return this.Stored(expression,this.Expression(expression),this.ColumnType(schema,table,column));
    }
    // 書き終えた式を、型の付いた引数として、外側の式の中で使う。
    private NativeParameterExpression Written(string text,SqlTypeDescriptor type){
        var name=FormattableString.Invariant($"#{++this.triggerValues}");
        this.types.Variables[name]=type;
        this.parameters[name]=text;
        return new(name);
    }
    private NativeExpression TriggerScalar(Expression expression){
        NativeSqlOperator Call(string name)=>new("Function",[new NativeConstantExpression(name)]);
        switch(expression){
            case{Kind:ExpressionKind.Integer}:return new NativeConstantExpression(expression.Integer);
            case{Kind:ExpressionKind.Text,Name:{} text}:return expression.Unicode||text.All(char.IsAscii)?new NativeConstantExpression(text)
                :throw new NotSupportedException("N の付いていない文字の定数に、英数字と記号のほかの文字があります。SQL Server では、文字コードによって値が変わります。");
            case{Kind:ExpressionKind.Variable,Name:{} name} when this.types.Variables.ContainsKey(name):return new NativeParameterExpression(name);
            case{Kind:ExpressionKind.Column}:{
                var (row,name)=this.TriggerColumn(expression);
                return this.Written(row!.Alias+"."+this.Quote(name),this.ColumnType(row.Schema,row.Table,name));
            }
            case{Kind:ExpressionKind.Add,Operands:[var left,var right]}:{
                var (first,second)=(this.TriggerScalar(left),this.TriggerScalar(right));
                var text=this.types.Of(first) is{} one&&this.types.Of(second) is{} two&&IsCharacters(one)&&IsCharacters(two);
                return new NativeSqlOperator(text?"Concat":"Add",[first,second]);
            }
            case{Kind:ExpressionKind.Convert,Operands:[var operand],Type:SqlServerTriggerProgram.SpecialType.NVarCharMax or SqlServerTriggerProgram.SpecialType.SysName}:
                return new NativeSqlConversion(expression.Type==SqlServerTriggerProgram.SpecialType.SysName?"nvarchar(128)":"nvarchar(max)",this.TriggerScalar(operand));
            case{Kind:ExpressionKind.GetDate}:return Call("GETDATE");
            case{Kind:ExpressionKind.CountAll}:return new NativeGroupedAggregate("COUNT",null,false);
            case{Kind:ExpressionKind.Sum,Operands:[var operand]}:return new NativeGroupedAggregate("SUM",this.TriggerScalar(operand),false);
            case{Kind:ExpressionKind.ScalarFunction,Schema:{} owner,Name:{} name}:return new NativeScalarCall(owner,name,[]);
            case{Kind:ExpressionKind.SelectValue}:{
                var (text,type)=this.TriggerSelect(expression);
                return this.Written("("+text+")",type);
            }
            default:throw new NotSupportedException("トリガーの中のこの式は、まだ PostgreSQL の形で書けません。 "+expression.Kind);
        }
    }
    private (string Sql,SqlTypeDescriptor Type) TriggerSelect(Expression select){
        this.triggerScopes.Add([]);
        try{
            var from=this.TriggerRelation(select.Source!);
            var value=this.TriggerScalar(select.Operands![0]);
            var type=this.types.Of(value)??throw new NotSupportedException("内側の問い合わせの値の型が決まりません。");
            if(select.Distinct&&(SqlTypeRules.IsString(type)||SqlTypeRules.IsBinary(type))){throw new NotSupportedException("文字の重複を除く内側の問い合わせは、トリガーの中では PostgreSQL の形で書けません。");}
            return("SELECT "+(select.Distinct?"DISTINCT ":"")+this.Expression(value)+" FROM "+from
                +(select.Operands is [_,var filter]?" WHERE "+this.TriggerText(this.TriggerCondition(filter)):""),type);
        }finally{this.triggerScopes.RemoveAt(this.triggerScopes.Count-1);}
    }
    private NativeExpression TriggerCondition(Expression expression){
        NativeBinaryExpression Both(string operation,NativeExpression left,NativeExpression right)=>new(operation,left,right){UsesSqlNullSemantics=true};
        switch(expression){
            case{Kind:ExpressionKind.And or ExpressionKind.Or,Operands:[var left,var right]}:
                return Both(expression.Kind==ExpressionKind.And?"&&":"||",this.TriggerCondition(left),this.TriggerCondition(right));
            case{Kind:ExpressionKind.Not,Operands:[var operand]}:return new NativeUnaryExpression("!",this.TriggerCondition(operand));
            case{Kind:ExpressionKind.Compare,Operands:[var left,var right]}:
                return Both(expression.Comparison switch{
                    BooleanComparisonType.Equals=>"==",BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation=>"!=",
                    BooleanComparisonType.LessThan=>"<",BooleanComparisonType.LessThanOrEqualTo=>"<=",
                    BooleanComparisonType.GreaterThan=>">",BooleanComparisonType.GreaterThanOrEqualTo=>">=",
                    _=>throw new NotSupportedException("この比較は、まだ PostgreSQL の形で書けません。 "+expression.Comparison)
                },this.TriggerScalar(left),this.TriggerScalar(right));
            case{Kind:ExpressionKind.Between or ExpressionKind.NotBetween,Operands:[var value,var from,var to]}:{
                var range=Both("&&",Both(">=",this.TriggerScalar(value),this.TriggerScalar(from)),Both("<=",this.TriggerScalar(value),this.TriggerScalar(to)));
                return expression.Kind==ExpressionKind.Between?range:new NativeUnaryExpression("!",range);
            }
            case{Kind:ExpressionKind.IsNull or ExpressionKind.IsNotNull,Operands:[var operand]}:{
                var missing=new NativeSqlOperator("IsNull",[this.TriggerScalar(operand)]);
                return expression.Kind==ExpressionKind.IsNull?missing:new NativeUnaryExpression("!",missing);
            }
            case{Kind:ExpressionKind.ColumnUpdated,Name:{} name}:{
                // 追加ではどの列も真、削除ではどの列も偽。更新では、SET に書いた列だけが真。値が変わったかどうかは見ない。
                if(this.triggerEvent!=TriggerActionType.Update){return this.Written(this.triggerEvent==TriggerActionType.Insert?"true":"false",NativeExpressionTypes.Condition);}
                var column=this.TriggerCatalog(this.triggerTable.Schema,this.triggerTable.Table).Columns.FirstOrDefault(item=>item.Name.Equals(name,StringComparison.OrdinalIgnoreCase))
                    ??throw new NotSupportedException("列 "+name+" が見つかりません。");
                if(column.ComputedDefinition is not null){throw new NotSupportedException("計算列が更新されたかを調べる UPDATE() は、PostgreSQL の形で書けません。 "+name);}
                if(!this.testedColumns.Contains(column.Name)){this.testedColumns.Add(column.Name);}
                return this.Written(FormattableString.Invariant($"(strpos({updatedColumns},',{this.testedColumns.IndexOf(column.Name)+1},')>0)"),NativeExpressionTypes.Condition);
            }
            case{Kind:ExpressionKind.InSubquery,Operands:[var value,var select]}:{
                var left=this.TriggerScalar(value);
                var type=this.types.Of(left)??throw new NotSupportedException("比べる値の型が決まりません。");
                var (text,other)=this.TriggerSelect(select);
                if(Type(type)!=Type(other)&&!(SqlTypeRules.IsInteger(type)&&SqlTypeRules.IsInteger(other))||SqlTypeRules.IsString(type)||SqlTypeRules.IsBinary(type)){
                    throw new NotSupportedException("IN の内側の問い合わせは、トリガーの中では、同じ型の数・日付・GUID どうしだけを書けます。 "+type+","+other);
                }
                return this.Written("("+this.Expression(left)+" IN ("+text+"))",NativeExpressionTypes.Condition);
            }
            default:throw new NotSupportedException("トリガーの中のこの条件は、まだ PostgreSQL の形で書けません。 "+expression.Kind);
        }
    }
}
