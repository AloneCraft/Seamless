using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

// 文を1つずつ実行する手続きと関数を書く。
internal sealed partial class MySqlWriter{
    // 書く側で足す変数。元の名前とぶつからないように、@@ で始める。
    private const string rowCount="`@@rowcount`";
    private const string openTransactions="`@@trancount`";
    private const string status="`@@return`";
    private const string leaves="`@@leave`";
    private const string main="`@@main`";
    // UPDATE が当たった行を数える、接続の変数。ROW_COUNT() は、つなぎ方によって、値の変わらない行を数えない。
    private const string matchedRows="@seamless__rows";
    // SIGNAL の番号と文の上限。
    private const int maximumErrorNumber=65535;
    private const int maximumErrorMessage=128;
    private readonly List<string> declarations=[];
    private readonly List<string> body=[];
    // 今いる繰り返しのラベル。いちばん内側が後ろ。
    private readonly List<string> loops=[];
    private int indent;
    // 名前を分けるための番号。
    private int blocks;
    // 直前の文の行数を取る文を足す。@@ROWCOUNT を読めるのは、行数の決まる文のすぐ次だけ。
    private Action? countRows;
    private bool countsRows;
    // CATCH の中のラベル。CATCH の外では null。
    private string? handler;
    // CATCH に入ったときの、繰り返しの深さ。CATCH の中から、外の繰り返しへは抜けられない。
    private int handlerLoops;
    private bool handlerLeaves;
    private bool leavesMain;

    private IReadOnlyList<string> Procedure(NativeQueryDefinition definition){
        if(definition.ExecuteAsOwner){throw new NotSupportedException("所有者の権限で動く手続き(EXECUTE AS OWNER)は、まだ MySQL の形で書けません。");}
        if(!definition.ProcedurePrints.IsDefault||definition.EmptyResultCheck is not null||definition.Assignment is not null||definition.SqlRowCount is not null){
            throw new NotSupportedException("この手続きの形は、まだ MySQL の形で書けません。");
        }
        var statements=definition.ProcedureStatements;
        var enclosing=this.source.WorkTables;
        this.source.WorkTables=[..MySqlProcedureFlow.All(statements).Select(static statement=>statement is NativeProcedureNumberedWorkTable numbers?numbers.Table:statement).OfType<NativeProcedureWorkTable>()];
        try{return this.Procedure(definition,statements);}finally{this.source.WorkTables=enclosing;}
    }
    private IReadOnlyList<string> Procedure(NativeQueryDefinition definition,ImmutableArray<NativeScalarStatement> statements){
        this.BeginWorkTables(definition.Name);
        this.BeginBody(definition.Parameters,statements);
        this.BeginNumbers(statements);
        MySqlProcedureFlow.Check(statements,call=>this.Callee(call).Transacts,statement=>statement is NativeProcedureCall call?this.Callee(call).Fires:this.Fires(statement));
        this.fires=MySqlProcedureFlow.All(statements).Any(statement=>statement is NativeProcedureCall call?this.Callee(call).Fires:this.Fires(statement));
        var returns=MySqlProcedureFlow.ReturnsStatus(statements);
        if(returns){this.Line("SET "+status+"=0;");}
        this.indent=0;
        this.Statements(statements);
        this.indent=1;
        this.EndNumbers();
        // 最後の RETURN は、書かなくても同じ。
        if(this.body.Count>0&&this.body[^1]=="    LEAVE "+main+";"){this.body.RemoveAt(this.body.Count-1);}
        var start=new List<string>();
        var (create,drop)=this.CreateWorkTables();
        var transacts=this.transacts=this.declarations.Any(static line=>line.StartsWith("DECLARE "+openTransactions,StringComparison.Ordinal));
        if(transacts){
            // 取引を始めると、呼んだ側の開いている取引が、黙って確定してしまう。開いていれば、場所の名前を消せるので分かる。
            start.AddRange(["BEGIN","    DECLARE EXIT HANDLER FOR 1305 BEGIN END;","    SAVEPOINT seamless__probe;","    RELEASE SAVEPOINT seamless__probe;",
                "    "+RefusesOpenTransaction,"END;"]);
        }
        if(transacts||create.Count>0){
            // 受け止めないエラーで終わるときは、始めた取引を取り消し、手続きの中だけの表を消す。
            this.declarations.Add("DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN"+(transacts?" IF "+openTransactions+"<>0 THEN ROLLBACK; END IF;":"")+(create.Count>0?" "+drop:"")+" RESIGNAL; END;");
        }
        if(create.Count>0){
            // 呼び出しを途中で止められると、前の表が接続に残っている。
            start.AddRange([drop,..create]);
            // 途中で終わるときも、表を消す所へ来る。
            if(this.leavesMain){
                this.body.Insert(0,"    "+main+": BEGIN");
                this.body.Add("    END;");
            }
            this.body.Add("    "+drop);
        }
        var list=string.Join(",",definition.Parameters.Select(parameter=>(parameter.IsOutput?"INOUT ":"IN ")+this.names[parameter.Name]+" "+Wide(this.types.Variables[parameter.Name])));
        if(returns){list+=(list.Length==0?"":",")+"OUT "+status+" int";}
        return ["CREATE PROCEDURE "+this.Relation(definition.Schema,definition.Name)+"("+list+") MODIFIES SQL DATA"+Defaults(definition.Parameters,this)+" "+(this.leavesMain&&create.Count==0?main+": ":"")+this.Body(start)];
    }
    /// <summary>省けない引数の、元の既定値。MySQL の引数は省けないので、呼ぶ人が読める説明として残す。</summary>
    private static string Defaults(IEnumerable<NativeParameter> inputs,MySqlWriter writer){
        var defaults=inputs.Where(static parameter=>parameter.DefaultValue is not null).ToArray();
        return defaults.Length==0?"":OmittedDefaults+string.Join(", ",defaults.Select(parameter=>parameter.Name+"="+(parameter.DefaultValue!.Value is string text?"'"+text+"'":writer.Literal(parameter.DefaultValue.Value))))
            .Replace("\\","/",StringComparison.Ordinal).Replace("'","''",StringComparison.Ordinal)+"'";
    }
    /// <summary>既定値のある引数を持つ手続きに付ける説明の始まり。</summary>
    internal const string OmittedDefaults=" COMMENT '元の既定値: ";
    /// <summary>0 でない戻り値を返す手続きに足す、最後の引数。</summary>
    internal const string StatusParameter="OUT "+status+" int)";
    /// <summary>取引を使う手続きが、開いている取引の中から呼ばれたときに起こすエラー。</summary>
    internal const string RefusesOpenTransaction="SIGNAL SQLSTATE '25001' SET MESSAGE_TEXT='この手続きは、開いている取引の中からは呼べません。';";
    private string FunctionBody(NativeScalarFunction function){
        this.BeginBody(function.Parameters,function.Statements);
        this.answers=NativeTypeSource.Parse(function.ReturnSqlType);
        this.indent=0;
        this.Statements(function.Statements);
        this.indent=1;
        this.Return(function.Result);
        return this.Body([]);
    }
    // 書いている関数の、戻り値の型。
    private SqlTypeDescriptor answers=SqlTypeRules.Int;
    private void Return(NativeExpression value){
        _=this.types.Of(value);
        this.Line("RETURN "+this.ConvertTo(value,null,this.answers)+";");
    }
    private string Body(List<string> start){
        var text=new StringBuilder("BEGIN\n");
        foreach(var line in this.declarations.Concat(start)){text.Append("    "+line+"\n");}
        return text.AppendJoin("",this.body.Select(static line=>line+"\n")).Append("END").ToString();
    }
    private void BeginBody(ImmutableArray<NativeParameter> inputs,ImmutableArray<NativeScalarStatement> statements){
        this.Begin(inputs,assigns:true);
        this.declarations.Clear();
        this.body.Clear();
        this.loops.Clear();
        this.limits.Clear();
        this.blocks=0;
        this.passed=0;
        this.handler=null;
        this.leavesMain=false;
        this.indent=1;
        foreach(var input in inputs){
            var (name,type)=(this.names[input.Name],this.types.Variables[input.Name]);
            var exact=this.Declared(name,type);
            if(exact!=name){this.Line("SET "+name+"="+exact+";");}
        }
        // 列の名前と見分けられるかを、どの文でも調べられるように、変数の名前を先に決める。
        foreach(var name in MySqlProcedureFlow.All(statements).Select(static statement=>statement switch{NativeProcedureDeclare item=>item.Name,NativeScalarDeclare item=>item.Name,_=>null}).OfType<string>()){
            this.names[name]=Raw("v_"+name).ToLowerInvariant();
        }
    }

    // ---- 先頭の行の数 ----
    // 数の式ごとの、数を入れた変数。
    private readonly Dictionary<string,string> limits=new(StringComparer.Ordinal);
    /// <summary>MySQL は、先頭の行の数に式を書けず、負の数と NULL もエラーにしない。文の前で数を調べ、変数に入れる。</summary>
    private NativeProcedureRows Limited(NativeProcedureRows rows){
        for(var index=0;index<rows.Source.Stages.Length;index++){
            if(rows.Source.Stages[index] is not NativeLimit{Percent:false,Count:not NativeConstantExpression} limit){continue;}
            _=this.types.Of(limit.Count);
            var count=this.ConvertTo(limit.Count,null,SqlTypeRules.BigInt);
            if(!this.limits.TryGetValue(count,out var variable)){
                this.limits.Add(count,variable=FormattableString.Invariant($"`@@limit{this.limits.Count+1}`"));
                this.Declare("DECLARE "+variable+" bigint;");
                this.types.Variables[variable]=SqlTypeRules.BigInt;
                this.parameters[variable]=variable;
            }
            this.Lines("SET "+variable+"="+count+";","IF "+variable+" IS NULL OR "+variable+"<0 THEN SIGNAL SQLSTATE '2201W' SET MESSAGE_TEXT='先頭の行の数が、NULL か負の数です。'; END IF;");
            rows=rows with{Source=rows.Source with{Stages=rows.Source.Stages.SetItem(index,limit with{Count=new NativeParameterExpression(variable)})}};
        }
        return rows;
    }

    // ---- 文 ----
    private void Line(string text){
        var (separated,copies)=this.Separate(text);
        this.Refresh(copies);
        this.body.Add(new string(' ',this.indent*4)+separated);
    }
    private void Lines(params string[] lines){foreach(var line in lines){this.Line(line);}}
    private void Statements(ImmutableArray<NativeScalarStatement> statements){
        this.indent++;
        this.countRows=null;
        foreach(var statement in statements){
            // WITH は、すぐ後の、行を読む文が書く。Reads は、次の文が読む表を示すだけの印。
            if(statement is NativeProcedurePosition or NativeProcedureWith or NativeScalarIf{Condition:NativeSqlOperator{Operator:NativeProcedureLocal.Reads}}){continue;}
            var start=this.body.Count;
            this.Statement(statement,out var next);
            this.RefuseUsedTables(statement,start);
            this.countRows=next;
        }
        this.countRows=null;
        this.indent--;
    }
    private void Declare(string line){
        if(!this.declarations.Contains(line)){this.declarations.Add(line);}
    }
    private void DeclareVariable(string name,string sqlType){
        var type=NativeTypeSource.Parse(sqlType);
        this.types.Variables[name]=type;
        this.parameters[name]=this.names[name];
        this.Declare("DECLARE "+this.names[name]+" "+Type(type)+";");
    }
    // 変数を、文のすぐ後ろで読む。
    private string ReadRowCount(){
        if(this.countRows is null){throw new NotSupportedException("@@ROWCOUNT は、行を書き込む文か変数へ入れる SELECT のすぐ次で変数に入れた形だけ、MySQL の形で書けます。");}
        if(!this.countsRows){
            this.countsRows=true;
            this.Declare("DECLARE "+rowCount+" int;");
            this.countRows();
        }
        return rowCount;
    }
    private string ReadTransactionCount(){
        this.Declare("DECLARE "+openTransactions+" int DEFAULT 0;");
        return openTransactions;
    }
    private Action After(Action count){
        this.countsRows=false;
        return count;
    }
    private Action AfterWrite(){
        var (end,spaces)=(this.body.Count,new string(' ',this.indent*4));
        return this.After(()=>this.body.Insert(end,spaces+"SET "+rowCount+"=ROW_COUNT();"));
    }
    private void Set(string name,NativeExpression value){
        _=this.types.Of(value);
        this.Line("SET "+this.Parameter(name)+"="+this.ConvertTo(value,null,this.types.Variables[name])+";");
    }
    private void Statement(NativeScalarStatement statement,out Action? counts){
        counts=null;
        this.called.Clear();
        switch(statement){
            case NativeProcedureCall call:this.Execute(call);return;
            // 行数の知らせは、結果に入らない。エラーで止まる決まりは、MySQL ではいつも同じ。
            case NativeProcedureOption:return;
            case NativeProcedureDeclare declaration:this.DeclareVariable(declaration.Name,declaration.SqlType);return;
            case NativeScalarDeclare declaration:
                this.DeclareVariable(declaration.Name,declaration.SqlType);
                this.Set(declaration.Name,declaration.Initial);
                return;
            case NativeScalarSet assignment:this.Set(assignment.Name,assignment.Value);return;
            case NativeScalarIf branch:{
                _=this.types.Of(branch.Condition);
                this.Line("IF "+this.Expression(branch.Condition)+" THEN");
                var first=this.body.Count;
                this.Statements(branch.WhenTrue);
                // 中の文が無い IF は書けない。
                if(this.body.Count==first){this.Line("    BEGIN END;");}
                if(!branch.WhenFalse.IsEmpty){
                    this.Line("ELSE");
                    first=this.body.Count;
                    this.Statements(branch.WhenFalse);
                    if(this.body.Count==first){this.Line("    BEGIN END;");}
                }
                this.Line("END IF;");
                return;
            }
            case NativeProcedureWhile loop:{
                this.countRows=null;
                _=this.types.Of(loop.Condition);
                var label=FormattableString.Invariant($"`@@loop{++this.blocks}`");
                var condition=this.Expression(loop.Condition);
                if(this.Separate(condition).Copies.Count>0){throw new NotSupportedException("繰り返しの条件の中で、手続きの中だけの表を2回以上読む手続きは、MySQL の形で書けません。");}
                this.Line(label+": WHILE "+condition+" DO");
                this.loops.Add(label);
                var first=this.body.Count;
                this.Statements(loop.Body);
                if(this.body.Count==first){this.Line("    BEGIN END;");}
                this.loops.RemoveAt(this.loops.Count-1);
                this.Line("END WHILE;");
                this.readsAll=loop.Body.FirstOrDefault() is NativeProcedureCursorFetch&&!Breaks(loop.Body);
                return;
            }
            case NativeProcedureLoopExit exit:
                if(this.handler is not null&&this.loops.Count<=this.handlerLoops){throw new NotSupportedException("CATCH の中から外の繰り返しを抜ける手続きは、MySQL の形で書けません。");}
                this.Line((exit.Continues?"ITERATE ":"LEAVE ")+this.loops[^1]+";");
                return;
            case NativeProcedureExit exit:{
                if(exit.Value is{} value&&!MySqlProcedureFlow.IsZero(value)){
                    _=this.types.Of(value);
                    // SQL Server は、NULL を返そうとすると 0 を返す。
                    this.Line("SET "+status+"=COALESCE("+this.ConvertTo(value,null,SqlTypeRules.Int)+",0);");
                }
                this.leavesMain=true;
                if(this.handler is null){this.Line("LEAVE "+main+";");}
                else{
                    // CATCH の中からは、外のラベルへ抜けられない。印を付けて、CATCH を出てから抜ける。
                    this.handlerLeaves=true;
                    this.Declare("DECLARE "+leaves+" int DEFAULT 0;");
                    this.Lines("SET "+leaves+"=1;","LEAVE "+this.handler+";");
                }
                return;
            }
            case NativeProcedureTransaction transaction:this.Transaction(transaction);return;
            case NativeProcedureCatch guarded:this.Guarded(guarded);return;
            case NativeProcedureThrow{Number:null}:this.Line("RESIGNAL;");return;
            case NativeProcedureThrow error:this.Throw(error.Number!,error.Message!,error.State!);return;
            case NativeProcedureResult result:{
                var types=result.Columns.Select(static column=>NativeTypeSource.Parse(column.SqlType)).ToArray();
                if(result.Columns.Any(static column=>column.Name.Length==0)){throw new NotSupportedException("名前の無い列を返す手続きは、MySQL の形で書けません。列に名前を付けてください。");}
                this.Line(this.RowsSql(this.Limited(result.Rows),types,[..result.Columns.Select(column=>" AS "+this.Quote(column.Name))],this.Returned)+";");
                return;
            }
            case NativeProcedureAssignment assignment:counts=this.Assign(assignment.Rows,assignment.Targets);return;
            case NativeScalarSelectAssignment assignment:
                counts=this.Assign(new(assignment.Query,[..this.types.Query(assignment.Query).Keys.Select(static name=>new NativeColumnExpression(name))]),assignment.Targets);
                return;
            case NativeProcedureInsertRows insert:counts=this.Insert(insert);return;
            case NativeProcedureUpdate update:counts=this.Update(update);return;
            case NativeProcedureMerge merge:counts=this.Merge(merge);return;
            case NativeProcedureDelete delete:{
                this.TableRow(delete.Schema,delete.Table,delete.Predicate is{} predicate?[predicate]:[]);
                if(!this.IsOneRow(delete.Schema,delete.Table,delete.Predicate)){this.RefuseSelfReference(delete.Schema,delete.Table);}
                var copies=new List<(string Copy,string Relation)>();
                var where=this.Where(delete.Predicate);
                if(!this.IsOneRow(delete.Schema,delete.Table,delete.Predicate)&&this.CallsReader(delete.Schema,delete.Table)){
                    counts=this.Staged(delete.Schema,delete.Table,[new("Delete",[],[]," FROM "+this.Relation(delete.Schema,delete.Table)+" AS q"+where)]);
                    return;
                }
                where=this.Mirror(delete.Schema,delete.Table,where,copies);
                this.Refill(copies);
                this.Line("DELETE FROM "+this.Relation(delete.Schema,delete.Table)+(this.ReadsRow(where,"q")?" AS q":"")+where+";");
                counts=this.AfterWrite();
                return;
            }
            case NativeProcedureLocal local:this.Statement(local.Statement,out counts);return;
            // 関数を、途中で値を返して終える。
            case NativeScalarReturn exit:this.Return(exit.Value);return;
            case NativeProcedureWorkTable table:
                // 手続きの初めに作ってある。繰り返しの中では、回ごとに空の表から始める。
                if(this.loops.Count>0){
                    this.Line("DELETE FROM "+this.WorkRelation(table.Name)+";");
                    this.RestartNumbers(table.Name);
                }
                return;
            case NativeProcedureNumberedWorkTable numbers:this.Statement(numbers.Table,out counts);return;
            case NativeProcedureExplicitNumbers numbers:this.AllowNumbers(numbers);return;
            case NativeProcedureTruncate{Table:var emptied}:
                throw new NotSupportedException($"TRUNCATE TABLE {emptied} は、MySQL の形で書けません。MySQL の TRUNCATE は、その場で取引を確定します。"
                    +$"たとえば、取引の中で {emptied} を空にしてから取り消すと、SQL Server では元に戻りますが、MySQL では、その前にほかの表へ書いた行も残ります。"
                    +$"DELETE FROM {emptied} に書き換えると、書き出せます。ただし、自動で付く番号は、初めに戻りません。");
            case NativeProcedureCursorOpen open:this.OpenCursor(open);return;
            case NativeProcedureCursorFetch fetch:this.FetchCursor(fetch);return;
            case NativeProcedureCursorClose close:counts=this.CloseCursor(close.Name);return;
            default:throw new NotSupportedException("この文は、まだ MySQL の形で書けません。 "+statement.GetType().Name["Native".Length..]);
        }
    }
    private void Transaction(NativeProcedureTransaction transaction){
        var count=this.ReadTransactionCount();
        switch(transaction.Action){
            case NativeTransactionAction.Begin:
                // SQL Server の初めの設定と同じく、文ごとに、その時の確定した行を読む。
                this.Lines("SET TRANSACTION ISOLATION LEVEL READ COMMITTED;","START TRANSACTION;","SET "+count+"=1;");
                return;
            case NativeTransactionAction.Commit:this.Lines("COMMIT;","SET "+count+"=0;");return;
            case NativeTransactionAction.Rollback:this.Lines("ROLLBACK;","SET "+count+"=0;");return;
            case NativeTransactionAction.Save:this.Line("SAVEPOINT "+Raw("s_"+transaction.Savepoint!)+";");return;
            default:this.Line("ROLLBACK TO SAVEPOINT "+Raw("s_"+transaction.Savepoint!)+";");return;
        }
    }
    private void Guarded(NativeProcedureCatch guarded){
        var label=FormattableString.Invariant($"`@@catch{++this.blocks}`");
        this.Line("BEGIN");
        this.indent++;
        this.Line("DECLARE EXIT HANDLER FOR SQLEXCEPTION");
        var start=this.body.Count;
        this.Line("BEGIN");
        (this.handler,this.handlerLoops,this.handlerLeaves)=(label,this.loops.Count,false);
        this.Statements(guarded.Handler);
        this.handler=null;
        var returns=this.handlerLeaves;
        if(returns){this.body[start]=this.body[start].Replace("BEGIN",label+": BEGIN",StringComparison.Ordinal);}
        this.Line("END;");
        this.indent--;
        this.Statements(guarded.Body);
        this.Line("END;");
        if(returns){this.Line("IF "+leaves+"=1 THEN LEAVE "+main+"; END IF;");}
    }
    private void Throw(NativeExpression number,NativeExpression message,NativeExpression state){
        foreach(var part in new[]{number,message,state}){_=this.types.Of(part);}
        if(number is NativeConstantExpression{Value:int constant}&&constant>maximumErrorNumber){throw new NotSupportedException(FormattableString.Invariant($"MySQL のエラーの番号は {maximumErrorNumber} までです。 {constant}"));}
        if(!(message is NativeConstantExpression{Value:string text}?text.Length<=maximumErrorMessage:this.types.Get(message) is{Length:>0 and<=maximumErrorMessage})){
            throw new NotSupportedException(FormattableString.Invariant($"MySQL のエラーの文は {maximumErrorMessage} 文字までです。長くなりうる文は書けません。"));
        }
        // SIGNAL には、値か変数しか書けない。
        this.Declare("DECLARE `@@number` int;");
        this.Declare(FormattableString.Invariant($"DECLARE `@@message` varchar({maximumErrorMessage}) CHARACTER SET utf8mb4;"));
        this.Declare("DECLARE `@@state` varchar(64) CHARACTER SET utf8mb4;");
        this.Lines("SET `@@number`="+this.ConvertTo(number,null,SqlTypeRules.Int)+",`@@message`="+this.ConvertTo(message,null,SqlTypeRules.NVarChar(maximumErrorMessage,null))+",`@@state`=CONCAT('State ',"+this.ConvertTo(state,null,SqlTypeRules.Int)+");",
            "SIGNAL SQLSTATE '45000' SET MYSQL_ERRNO=`@@number`,MESSAGE_TEXT=`@@message`,SUBCLASS_ORIGIN=`@@state`;");
    }

    // ---- 手続きの呼び出し ----
    /// <summary>書き出さない手続き。</summary>
    internal IReadOnlySet<string> Excluded{get;init;}=new HashSet<string>();
    /// <summary>書き込むとトリガーが動く表と、そのトリガーが書き込む表。</summary>
    internal IReadOnlyDictionary<(string Schema,string Table),IReadOnlySet<(string Schema,string Table)>> Fired{get;init;}=new Dictionary<(string Schema,string Table),IReadOnlySet<(string Schema,string Table)>>();
    // トリガーの動く表へ書き込むか。呼び出した先の分も入る。
    private bool fires;
    private static (string Schema,string Table)? WrittenTable(NativeScalarStatement statement)=>statement switch{
        NativeProcedureInsertRows{Schema.Length:>0} insert=>(insert.Schema,insert.Table),
        NativeProcedureUpdate{Schema.Length:>0} update=>(update.Schema,update.Table),
        NativeProcedureDelete{Schema.Length:>0} delete=>(delete.Schema,delete.Table),
        NativeProcedureMerge{Schema.Length:>0} merge=>(merge.Schema,merge.Table),
        _=>null
    };
    private bool Fires(NativeScalarStatement statement)=>WrittenTable(statement) is{} table&&this.Fired.ContainsKey(table);
    // MySQL は、文が読んでいる表へトリガーが書き込むと、エラーにする。
    private void RefuseUsedTables(NativeScalarStatement statement,int start){
        if(WrittenTable(statement) is not{} written||!this.Fired.TryGetValue(written,out var targets)||targets.Count==0){return;}
        var text=string.Concat(this.body.Skip(start));
        foreach(var (schema,table) in targets){
            if(text.Contains(this.Relation(schema,table),StringComparison.Ordinal)||this.Views().Any(view=>text.Contains(view,StringComparison.Ordinal))||this.CallsReader(schema,table)){
                throw new NotSupportedException($"表 {written.Schema}.{written.Table} へ書く文の中で、そのトリガーが書き込む表 {schema}.{table} を読むか、読むかもしれないビューを使っています。MySQL ではエラー 1442 になります。先に別の文で読んでください。");
            }
        }
    }
    // この手続きを呼んでいる途中の手続き。
    private ImmutableArray<NativeQueryDefinition> callers=[];
    private readonly Dictionary<NativeQueryDefinition,(bool ReturnsStatus,bool Transacts,bool Fires)> callees=[];
    // 出力引数を受け取る変数の数。
    private int passed;
    // 取引を使うか、開いている取引の数を読むか。開いている取引の中からは呼べない。
    private bool transacts;
    private NativeQueryDefinition Target(NativeProcedureCall call)=>this.source.Procedure(call.Schema,call.Name)??throw new NotSupportedException("呼び出す手続きの宣言が見つかりません。 "+call.Schema+"."+call.Name);
    private (bool ReturnsStatus,bool Transacts,bool Fires) Callee(NativeProcedureCall call){
        var target=this.Target(call);
        if(this.callees.TryGetValue(target,out var known)){return known;}
        var name=target.Schema+"."+target.Name;
        if(this.Excluded.Contains(name)){throw new NotSupportedException("呼び出す手続き "+name+" を、書き出しません。");}
        // MySQL は、初めの設定では、自分を呼ぶ手続きをエラーにする。手続きの中だけの表も、呼び出しごとに分けられない。
        if(this.callers.Contains(target)){throw new NotSupportedException("自分か、互いを呼び合う手続きは、MySQL の形で書けません。 "+name);}
        var writer=new MySqlWriter(this.source){Excluded=this.Excluded,Fired=this.Fired,callers=this.callers.Add(target)};
        try{_=writer.Routine(target,writer.SelectOf(target));}
        catch(NotSupportedException error){throw new NotSupportedException("呼び出す手続き "+name+" を書き出せません。 "+error.Message);}
        return this.callees[target]=(!target.ProcedureStatements.IsDefault&&MySqlProcedureFlow.ReturnsStatus(target.ProcedureStatements),writer.transacts,writer.fires);
    }
    private void Execute(NativeProcedureCall call){
        var target=this.Target(call);
        var given=new Dictionary<string,NativeProcedureArgument>(StringComparer.OrdinalIgnoreCase);
        for(var index=0;index<call.Arguments.Length;index++){
            var name=call.Arguments[index].Name?.TrimStart('@')??target.Parameters.ElementAtOrDefault(index)?.Name;
            if(name is null||!target.Parameters.Any(parameter=>parameter.Name.Equals(name,StringComparison.OrdinalIgnoreCase))||!given.TryAdd(name,call.Arguments[index])){
                throw new NotSupportedException("呼び出す手続きの引数と合いません。 "+target.Name+" "+name);
            }
        }
        var (items,received)=(new List<string>(),new List<string>());
        foreach(var parameter in target.Parameters){
            var argument=given.GetValueOrDefault(parameter.Name);
            // MySQL は引数を省けないので、宣言の既定値を書く。
            var value=argument?.Value??parameter.DefaultValue??throw new NotSupportedException("呼び出しに、省けない引数がありません。 "+target.Name+" "+parameter.Name);
            if(argument?.IsOutput==true&&!parameter.IsOutput){throw new NotSupportedException("出力でない引数から、値を受け取ろうとしています。 "+target.Name+" "+parameter.Name);}
            var type=this.ParameterType(parameter);
            _=this.types.Of(value);
            var text=this.ConvertTo(value,null,type);
            if(parameter.IsOutput){
                // 出力引数には変数が要る。受け取った値は、呼び出しの後で元の変数へ入れる。
                text=this.Receive(type,text);
                if(argument is{IsOutput:true,Value:NativeParameterExpression variable}){
                    received.Add("SET "+this.Parameter(variable.Name)+"="+this.ConvertValue(this.types.Add(new NativeColumnExpression(text),type),text,type,this.types.Variables[variable.Name])+";");
                }
            }
            items.Add(text);
        }
        var returned="0";
        if(this.Callee(call).ReturnsStatus){items.Add(returned=this.Receive(SqlTypeRules.Int,"0"));}
        this.Line("CALL "+this.Relation(target.Schema,target.Name)+"("+string.Join(",",items)+");");
        this.Lines([..received]);
        if(call.Status is{} result){this.Line("SET "+this.Parameter(result)+"="+this.ConvertValue(this.types.Add(new NativeColumnExpression(returned),SqlTypeRules.Int),returned,SqlTypeRules.Int,this.types.Variables[result])+";");}
    }
    private string Receive(SqlTypeDescriptor type,string initial){
        var variable=FormattableString.Invariant($"`@@out{++this.passed}`");
        this.Declare("DECLARE "+variable+" "+Type(type)+";");
        this.Line("SET "+variable+"="+initial+";");
        return variable;
    }

    // ---- 行 ----
    private delegate string ValueWriter(NativeExpression expression,string text,SqlTypeDescriptor type);
    private string Returned(NativeExpression expression,string text,SqlTypeDescriptor type)=>this.types.Get(expression)==type?this.Item(expression,text)
        :this.Item(this.types.Add(new NativeSqlConversion(type.ToString(),expression),type),this.ConvertValue(expression,text,this.types.Get(expression),type));
    /// <summary>行を読む SELECT。types より後ろの値は、並べ替えだけに使う。</summary>
    /// <param name="names">値の後ろに書く、列の名前。無ければ空。</param>
    /// <param name="into">値の並びのすぐ後ろに書く、入れ先。</param>
    /// <param name="limits">再帰の上限を、この SELECT に書くか。</param>
    /// <param name="first">SELECT のすぐ後ろに書く指定。</param>
    /// <param name="number">行の順番の式から、初めの列に足す番号の式を作る。</param>
    /// <param name="descends">番号が、行の順に減っていくか。</param>
    private string RowsSql(NativeProcedureRows rows,IReadOnlyList<SqlTypeDescriptor> types,IReadOnlyList<string> names,ValueWriter convert,string into="",bool limits=true,string first="",Func<string,string>? number=null,bool descends=false){
        this.types.Rows(rows.Source,rows.Items);
        var head="SELECT ";
        if(rows.Source.RecursiveCte is{} cte){
            head=this.Recursion(cte)+head+(limits?RecursionLimit(cte):"");
            this.types.Rows(rows.Source,rows.Items);
        }
        head+=first;
        var (items,from)=this.Rows(rows with{Order=[],Top=null},[]);
        var values=types.Select((type,index)=>convert(rows.Items[index],items[index],type)).ToArray();
        var limit=rows.Top is{} top?this.First(" LIMIT "+top.ToString(CultureInfo.InvariantCulture)).After:"";
        // 番号を付ける行は、並べる値ではなく番号の順に取り出す。
        var counted=" ORDER BY "+rowNumber+(descends?" DESC":"")+limit;
        if(rows.Order.IsEmpty&&number is not null){return head+string.Join(",",values.Prepend(number("ROW_NUMBER() OVER ()")+" AS "+rowNumber))+from+counted;}
        if(rows.Order.IsEmpty){return head+string.Join(",",values.Select((value,index)=>value+names[index]))+into+from+limit;}
        // 並べる値は、結果の列と同じ名前にならないように、内側で名前を付ける。
        var row=this.RowAlias("o");
        var keys=rows.Order.Select(key=>this.SortKey(rows.Items[key.Column],items[key.Column]));
        var order=" ORDER BY "+string.Join(",",rows.Order.Select((key,index)=>Name("k",index)+(key.Descending?" DESC":"")+this.NullOrder(key.Descending)));
        return head+string.Join(",",(number is null?[]:new[]{number("ROW_NUMBER() OVER ("+order[1..]+")")+" AS "+rowNumber}).Concat(values.Select((_,index)=>Name("v",index)+names[index])))+into
            +" FROM (SELECT "+string.Join(",",values.Select(static (value,index)=>value+" AS "+Name("v",index)).Concat(keys.Select(static (key,index)=>key+" AS "+Name("k",index))))+from+")"+this.As(row)
            +(number is null?order+limit:counted);

        static string Name(string kind,int index)=>FormattableString.Invariant($"`@@{kind}{index+1}`");
    }
    private string SortKey(NativeExpression expression,string text){
        var type=this.types.Get(expression);
        if(type.Name=="uniqueidentifier"){throw new NotSupportedException("uniqueidentifier の並び順は、製品で違います。");}
        this.NoteOrder(type);
        return this.IsUtf16Order(type)?Utf16Order(SqlCollation.Get(this.Collation(type)).IgnoresTrailingSpaces?"RTRIM("+text+")":text):this.RowKey(type,text,"並べる");
    }
    private Action Assign(NativeProcedureRows rows,ImmutableArray<string> names){
        rows=this.Limited(rows);
        var targets=names.Select(target=>this.Parameter(target)).ToArray();
        var types=names.Select(target=>this.types.Variables[target]).ToArray();
        string[] unnamed=[..targets.Select(static _=>"")];
        string Select(string into)=>this.RowsSql(rows,types,unnamed,(expression,text,type)=>this.ConvertValue(expression,text,this.types.Get(expression),type),into);
        var select=Select("");
        // SQL Server は1行ごとに変数を書き換えながら進む。MySQL は、初めの値のまま全部の行を読む。
        if(targets.Any(target=>select.Contains(target,StringComparison.Ordinal))){throw new NotSupportedException("代入する変数を、同じ文の中で読む SELECT は、MySQL の形で書けません。");}
        this.Refresh(this.Separate(select).Copies);
        var start=this.body.Count;
        // 行が無ければ変数は変わらない。
        if(this.IsOneRow(rows)){
            this.body.Add(new string(' ',this.indent*4)+this.Separate(Select(" INTO "+string.Join(",",targets))+";").Text);
            return this.After(()=>{
                // 行の数も、1 という値で一緒に入れる。
                var spaces=new string(' ',this.indent*4);
                this.body[start]=spaces+this.Separate(Select(",1 INTO "+string.Join(",",targets)+","+rowCount)+";").Text;
                this.body.Insert(start,spaces+"SET "+rowCount+"=0;");
            });
        }
        // 行が多ければ、最後の行の値になる。
        this.Line("BEGIN");
        this.indent++;
        this.Line("DECLARE `@@done` int DEFAULT 0;");
        for(var index=0;index<targets.Length;index++){this.Line(FormattableString.Invariant($"DECLARE `@@value{index+1}` {Type(types[index])};"));}
        this.Lines("DECLARE `@@rows` CURSOR FOR "+this.Separate(select).Text+";","DECLARE CONTINUE HANDLER FOR NOT FOUND SET `@@done`=1;","OPEN `@@rows`;","`@@each`: LOOP",
            "    FETCH `@@rows` INTO "+string.Join(",",targets.Select(static (_,index)=>FormattableString.Invariant($"`@@value{index+1}`")))+";",
            "    IF `@@done`=1 THEN LEAVE `@@each`; END IF;",
            "    SET "+string.Join(",",targets.Select(static (target,index)=>FormattableString.Invariant($"{target}=`@@value{index+1}`")))+";");
        var end=this.body.Count;
        this.Lines("END LOOP;","CLOSE `@@rows`;");
        this.indent--;
        this.Line("END;");
        var inner=new string(' ',this.indent*4);
        return this.After(()=>{
            this.body.Insert(end,inner+"        SET "+rowCount+"="+rowCount+"+1;");
            this.body.Insert(start,inner+"SET "+rowCount+"=0;");
        });
    }

    // ---- 書き込み ----
    private NativeTable Table(string schema,string table)=>this.source.Table(schema,table)??throw new NotSupportedException("書き込む表の宣言が見つかりません。 "+schema+"."+table);
    private TableCatalog? TableDefinition(string schema,string table)=>this.source.Catalog?.Schemas.FirstOrDefault(item=>item.Name==schema)?.Tables.FirstOrDefault(item=>item.Name==table);
    private void TableRow(string schema,string table,NativeExpression[] expressions)=>
        this.types.Table(schema,table,schema.Length==0?this.source.WorkTables.Single(item=>item.Name==table).Columns.Select(static column=>column.Name):this.Table(schema,table).Columns.Select(static column=>column.Name),expressions);
    private SqlTypeDescriptor ColumnType(string schema,string table,string column)=>
        this.source.Column(schema,table,column)??throw new NotSupportedException("書き込む列の型が決まりません。 "+table+"."+column);
    // 多くても1行。元の表が無い SELECT か、キーの列を全部決めた SELECT。
    private bool IsOneRow(NativeProcedureRows rows)=>rows.Top==1||rows.Source.RecursiveCte is null&&rows.Source.Stages.All(static stage=>stage is NativeFilter or NativeSelect)
        &&(rows.Source.Singleton is not null||rows.Source.Table is{} table&&rows.Source.Stages.TakeWhile(static stage=>stage is NativeFilter).OfType<NativeFilter>().Any(filter=>this.IsOneRow(table.Schema,table.Name,filter.Predicate)));
    // 主キーの列が、どれも決まった1つの値と等しいという条件か。文字のキーは、比べ方が列と違うことがあるので数えない。
    private bool IsOneRow(string schema,string name,NativeExpression? predicate){
        ImmutableArray<string>[] keys=schema.Length==0?[..this.source.WorkTables.Single(item=>item.Name==name).Keys.Select(static key=>key.Columns)]:this.source.Table(schema,name) is{} table?[table.PrimaryKey]:[];
        return keys.Any(columns=>columns.Length>0&&columns.All(key=>this.source.Column(schema,name,key) is{} type&&!SqlTypeRules.IsString(type)&&Fixes(predicate,key)));

        static bool Fixes(NativeExpression? predicate,string key)=>predicate switch{
            NativeBinaryExpression{Operator:"&&"} both=>Fixes(both.Left,key)||Fixes(both.Right,key),
            NativeBinaryExpression{Operator:"==" or "="} equal=>Is(equal.Left,equal.Right,key)||Is(equal.Right,equal.Left,key),
            _=>false
        };
        static bool Is(NativeExpression column,NativeExpression value,string key)=>column is NativeColumnExpression{OuterDepth:0} found&&found.Name==key&&value is NativeConstantExpression or NativeParameterExpression;
    }
    // MySQL は、外部キーを1行ごとに確かめる。自分を参照する表では、文の終わりには合う変更でも、途中でエラーになる。
    private void RefuseSelfReference(string schema,string table){
        if(this.TableDefinition(schema,table)?.ForeignKeys.Any(key=>key.ReferencedSchema==schema&&key.ReferencedTable==table)==true){
            throw new NotSupportedException("自分を参照する表の行を、1つの文で2行以上変える手続きは、MySQL では途中でエラーになることがあるため書けません。 "+schema+"."+table);
        }
    }
    private static bool Reads(string relation,string text)=>Regex.IsMatch(text,@"\b(?:FROM|JOIN)[ (]+"+Regex.Escape(relation)+"(?!`)",RegexOptions.CultureInvariant);
    private Action Insert(NativeProcedureInsertRows insert){
        if(insert.Schema.Length==0&&this.numbered.TryGetValue(insert.Table,out var numbers)){return this.InsertNumbered(insert,numbers);}
        var counts=this.InsertRows(insert);
        this.Numbered(insert);
        return counts;
    }
    private Action InsertRows(NativeProcedureInsertRows insert){
        this.RefuseLostDefault(insert.Schema,insert.Table,insert.Columns);
        var types=insert.Columns.Select(name=>this.ColumnType(insert.Schema,insert.Table,name)).ToArray();
        // 上限は、文の最初の語のすぐ後ろに書いたときだけ効く。
        var target="INSERT "+(insert.Rows?.Source.RecursiveCte is{} cte?RecursionLimit(cte):"")+"INTO "+this.Relation(insert.Schema,insert.Table)+" ("+this.ColumnList(insert.Columns)+") ";
        if(insert.Columns.IsEmpty){
            this.Line(target+"VALUES ();");
            return this.AfterWrite();
        }
        if(insert.Rows is not null||insert.Values.Length>1){this.RefuseSelfReference(insert.Schema,insert.Table);}
        this.RefuseIdentity(insert.Schema,insert.Table,insert.Columns);
        // 関数は1行ごとに動き、この文がもう足した行を読む。全部の行を作り終えてから足すと、SQL Server と同じく、足す前の行を読む。
        const string buffer="SQL_BUFFER_RESULT ";
        if(insert.Rows is{} rows){
            rows=this.Limited(rows);
            string Select(string first)=>this.RowsSql(rows,types,[..types.Select(static _=>"")],this.Stored,limits:false,first:first);
            var select=Select("");
            target+=insert.Schema.Length!=0&&(this.called.Count!=0||this.Views().Any(view=>Reads(view,select)))?Select(buffer):select;
        }
        else{
            string[] values=[..insert.Values.Select(row=>string.Join(",",this.RowValues(row,types)))];
            // VALUES の中では、書き込む表を読めない。SELECT なら読める。
            var calls=insert.Schema.Length!=0&&values.Length>1&&this.called.Count!=0;
            target+=calls||insert.Schema.Length!=0&&values.Any(value=>Reads(this.Relation(insert.Schema,insert.Table),value))?string.Join(" UNION ALL ",values.Select((value,index)=>"SELECT "+(calls&&index==0?buffer:"")+value)):"VALUES "+string.Join(",",values.Select(static value=>"("+value+")"));
        }
        this.Line(target+";");
        return this.AfterWrite();
    }
    private Action Update(NativeProcedureUpdate update){
        if(!update.Reads.IsEmpty||update.Output is not null){throw new NotSupportedException("更新前の値を変数や別の表へ入れる UPDATE は、まだ MySQL の形で書けません。");}
        this.TableRow(update.Schema,update.Table,[..update.Values,..update.Predicate is{} predicate?[predicate]:Array.Empty<NativeExpression>()]);
        var whole=this.IsOneRow(update.Schema,update.Table,update.Predicate);
        var collides=!whole&&this.CollidesKeys(update);
        var values=update.Columns.Select((column,index)=>(Column:this.Quote(column),Value:this.Stored(update.Values[index],this.Expression(update.Values[index]),this.ColumnType(update.Schema,update.Table,column)))).ToList();
        var where=this.Where(update.Predicate);
        // 1行ごとに書くと答えが変わる文は、全部の行の値を先に求める。
        if(collides||!whole&&this.CallsReader(update.Schema,update.Table)){return Staged();}
        // MySQL は左から順に書き換え、右の式は書き換えた後の値を読む。ほかの式が読む列は、後で書き換える。
        var ordered=new List<(string Column,string Value)>();
        while(values.Count>0){
            var next=values.FindIndex(item=>values.All(other=>other==item||!other.Value.Contains(item.Column,StringComparison.Ordinal)));
            if(next<0){return update.Schema.Length!=0?Staged():throw new NotSupportedException("互いに相手の列を読む UPDATE は、MySQL では書き換えた後の値を読んでしまうため書けません。 "+update.Table);}
            ordered.Add(values[next]);
            values.RemoveAt(next);
        }
        var copies=new List<(string Copy,string Relation)>();
        ordered=[..ordered.Select(item=>(item.Column,this.Mirror(update.Schema,update.Table,item.Value,copies)))];
        where=this.Mirror(update.Schema,update.Table,where,copies);
        this.Refill(copies);
        this.Line(Text(ordered));
        var start=this.body.Count-1;
        return this.After(()=>{
            var spaces=new string(' ',this.indent*4);
            ordered[0]=(ordered[0].Column,"(CASE WHEN ("+matchedRows+":="+matchedRows+"+1) IS NULL THEN NULL ELSE "+ordered[0].Value+" END)");
            this.body[start]=spaces+this.Separate(Text(ordered)).Text;
            this.body.Insert(start+1,spaces+"SET "+rowCount+"="+matchedRows+";");
            this.body.Insert(start,spaces+"SET "+matchedRows+"=0;");
        });

        Action Staged()=>this.Staged(update.Schema,update.Table,[new("Update",update.Columns,[..update.Values.Select((value,index)=>this.Stored(value,this.Expression(value),this.ColumnType(update.Schema,update.Table,update.Columns[index])))],
            " FROM "+this.Relation(update.Schema,update.Table)+" AS q"+where)]);
        string Text(List<(string Column,string Value)> assignments){
            var list=" SET "+string.Join(",",assignments.Select(static item=>item.Column+"="+item.Value));
            return "UPDATE "+this.Relation(update.Schema,update.Table)+(this.ReadsRow(list+where,"q")?" AS q":"")+list+where+";";
        }
    }
    // MySQL は、一意の制約と外部キーを1行ごとに確かめる。途中だけぶつかる更新は、SQL Server では通るのに、エラーになる。
    private bool CollidesKeys(NativeProcedureUpdate update){
        var result=false;
        var table=this.TableDefinition(update.Schema,update.Table);
        for(var index=0;index<update.Columns.Length;index++){
            var column=update.Columns[index];
            if(update.Values[index] is not (NativeConstantExpression or NativeParameterExpression)&&this.source.IsUnique(update.Schema,update.Table,column)){
                result=update.Schema.Length!=0?true:throw new NotSupportedException("一意の列を行ごとに違う値へ変える UPDATE は、途中でぶつかると MySQL ではエラーになるため書けません。 "+update.Table+"."+column);
            }
            if(table?.ForeignKeys.Any(key=>key.ReferencedSchema==update.Schema&&key.ReferencedTable==update.Table&&key.Columns.Any(pair=>pair.Column==column||pair.ReferencedColumn==column))==true){
                this.RefuseSelfReference(update.Schema,update.Table);
            }
        }
        return result;
    }
    /// <summary>列へ入れる値。型の変換と違い、長すぎる文字は切らずに、実行したときのエラーにする。後ろの空白だけは切れる。</summary>
    private string Stored(NativeExpression expression,string text,SqlTypeDescriptor type){
        var from=this.types.Get(expression);
        // 長すぎるバイト列は、MySQL も同じくエラーにする。
        if(SqlTypeRules.IsBinary(type)&&SqlTypeRules.IsBinary(from)){return text;}
        if(!SqlTypeRules.IsString(type)||!SqlTypeRules.IsString(from)){return this.ConvertValue(expression,text,from,type);}
        var limit=type.Length;
        text=this.ConvertValue(expression,text,from,type with{Name=SqlTypeRules.IsUnicode(type)?"nvarchar":"varchar",Length=-1});
        // 絵文字などを2と数えるときの長さ。MySQL の列は、1と数えて入れてしまう。
        return limit is>0&&this.CountsUtf16(type)&&!this.IsAscii(expression)?Support("utf16_fit",text,limit.Value.ToString(CultureInfo.InvariantCulture)):text;
    }
}
