using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

// 手続きを書く。結果の行は DBMS_SQL.RETURN_RESULT で返すので、呼ぶときは CALL でなく BEGIN … END; を使う。
// 値と条件は、いつも SQL の文で求める。PL/SQL の式では、比べ方の指定や問い合わせを書けない。
internal sealed partial class OracleWriter{
    // 元の変数は @ を付けた名前で書く。列の名前とぶつからない。書く側で足した変数は @@ を付ける。
    private const string rowCount="\"@@rowcount\"";
    private const string openTransactions="\"@@trancount\"";
    private const string status="\"@@return\"";
    private const string result="\"@@value\"";
    private const string condition="\"@@if\"";
    private const string currentRow="\"@@row\"";
    private const string cursor="\"@@result\"";
    // 取引の始まりを表す場所。同じ名前の場所を作ると、前の場所は消える。呼んだ先の場所とぶつからないように、呼び出しの深さを付ける。
    private string beginning="";
    // THROW で出したエラーの番号。元の番号は -20000 から -20999 までに入らないので、文の先頭に入れる。
    internal const int Thrown=-20998;
    // エラーの文は、呼んだ側へは2047バイトまで、CATCH へは番号と状態を合わせて1887バイトまでしか届かない。
    private const int maximumMessage=1850;
    private readonly List<string> declarations=[];
    private readonly List<string> body=[];
    private readonly Dictionary<string,OracleTextState> procedureResults=new(StringComparer.Ordinal);
    private int indent;
    // 直前の文の行数を取る文を足す。@@ROWCOUNT を読めるのは、行数の決まる文のすぐ次だけ。
    private Action? countRows;
    private bool countsRows;
    // 書いている関数の戻り値の型。手続きでは null。
    private SqlTypeDescriptor? resultType;
    // 終わる前に、出力引数へ値を戻す文。
    private string[] outputs=[];

    private string Variable(string name)=>this.Quote("@"+name.TrimStart('@'));
    private static bool IsSelectOnly(NativeQueryDefinition definition)=>definition.ProcedureStatements.IsDefault;
    // 手続きの引数は、宣言の長さと桁にそろえた変数に1回だけ入れて使う。
    private IReadOnlyList<string> Procedure(NativeQueryDefinition definition,string select){
        if(definition.ExecuteAsOwner){throw new NotSupportedException("所有者の権限で動く手続き(EXECUTE AS OWNER)は、まだ Oracle の形で書けません。");}
        if(!definition.ProcedurePrints.IsDefault||definition.EmptyResultCheck is not null||definition.Assignment is not null||definition.SqlRowCount is not null){
            throw new NotSupportedException("この手続きの形は、まだ Oracle の形で書けません。");
        }
        this.declarations.Clear();
        this.body.Clear();
        this.indent=1;
        var returns=false;
        List<string> tables=[];
        if(IsSelectOnly(definition)){
            this.outputs=[];
            this.Return(select);
            this.shape=new(){Returns=true,Late=!new OracleProcedureFlow(source,this.types,this.states,this.Triggered,new Dictionary<string,SqlTypeDescriptor>()).IsSafe(definition.Query)};
        }else{
            this.Begin(definition.Schema,definition.Parameters);
            this.Bind(definition.Parameters);
            this.procedureResults.Clear();
            this.callees.Clear();
            this.merges.Clear();
            (this.passed,this.countReads)=(0,0);
            this.stopsOnError=this.inheritsStop||OracleProcedureFlow.Stops(definition.ProcedureStatements);
            this.states.Received=this.Received;
            var height=OracleProcedureFlow.All(definition.ProcedureStatements).OfType<NativeProcedureCall>().Select(call=>this.Callee(call).Height+1).DefaultIfEmpty().Max();
            this.beginning="\"@@begin"+(height==0?"":height.ToString(CultureInfo.InvariantCulture))+"\"";
            this.states.Variables(definition.ProcedureStatements);
            this.outputs=[..definition.Parameters.Where(static parameter=>parameter.IsOutput).Select(parameter=>this.Quote(parameter.Name)+":="+this.Parameter(parameter.Name)+";")];
            returns=OracleProcedureFlow.ReturnsStatus(definition.ProcedureStatements);
            this.BeginNumbers(definition.ProcedureStatements);
            this.EmptyWorkTables();
            if(returns){this.Line(status+":=0;");}
            this.indent=0;
            this.Statements(definition.ProcedureStatements);
            this.EndNumbers();
            this.indent=1;
            // 最後の RETURN は、書かなくても同じ。出力引数へは、もう値を戻してある。
            if(this.body.Count>0&&this.body[^1]=="    RETURN;"){this.body.RemoveAt(this.body.Count-1);}
            else{foreach(var output in this.outputs){this.Line(output);}}
            if(this.body.Count==0){this.Line("NULL;");}
            // 式の型は、書くときに決まる。失敗しうる文は、書いた後で調べる。
            this.shape=new OracleProcedureFlow(source,this.types,this.states,this.Triggered,this.NumberTypes(definition.ProcedureStatements),this.Callee,this.stopsOnError){Merges=this.merges}.Check(definition.ProcedureStatements);
            this.shape=this.shape with{ReturnsStatus=returns,Counts=this.shape.Counts||this.countReads>0,Height=height};
            tables=this.CreateWorkTables();
            foreach(var output in definition.Parameters.Where(static parameter=>parameter.IsOutput)){this.Result("@"+output.Name.TrimStart('@'),this.states.Parameters[output.Name]);}
            this.Results=new Dictionary<string,OracleTextState>(this.procedureResults);
        }
        this.shape=this.shape with{Parameters=[..definition.Parameters.Select(parameter=>(parameter.Name,this.types.Variables[parameter.Name]))],
            Outputs=definition.Parameters.Where(static parameter=>parameter.IsOutput).ToDictionary(static parameter=>parameter.Name,parameter=>this.states.Parameters[parameter.Name])};
        var parameters=definition.Parameters.Select(parameter=>{
            var type=this.types.Variables[parameter.Name];
            if(parameter.IsOutput){
                if(parameter.DefaultValue is not null){throw new NotSupportedException("既定値のある出力引数は、Oracle では書けません。 "+parameter.Name);}
                return this.Quote(parameter.Name)+" IN OUT "+Declared(type);
            }
            return this.ParameterList([parameter]);
        }).ToList();
        if(returns){parameters.Add(status+" OUT NUMBER");}
        var text=new StringBuilder("CREATE PROCEDURE "+this.Relation(definition.Schema,definition.Name)+(parameters.Count==0?"":"("+string.Join(",",parameters)+")")+" IS\n");
        foreach(var parameter in definition.Parameters){
            var type=this.types.Variables[parameter.Name];
            if(IsLarge(type)){throw new NotSupportedException("長い文字(CLOB)の引数は書けません。 "+parameter.Name);}
            text.Append("    "+this.Variable(parameter.Name)+" "+VariableType(type)+":="+this.Held(this.Quote(parameter.Name),type)+";\n");
        }
        text.AppendJoin("",this.declarations.Select(static line=>"    "+line+"\n")).Append("BEGIN\n").AppendJoin("",this.body.Select(static line=>line+"\n"));
        return [..tables,text.Append("END;").ToString()];
    }
    // 変数と分岐を使う関数。手続きと同じ文で書き、最後に値を返す。
    private IReadOnlyList<string> Steps(NativeScalarFunction function){
        this.declarations.Clear();
        this.body.Clear();
        this.procedureResults.Clear();
        this.outputs=[];
        this.Bind(function.Parameters);
        var statements=OracleTextStates.Steps(function);
        this.states.Variables(statements,function.Result);
        var type=NativeTypeSource.Parse(function.ReturnSqlType);
        if(IsLarge(type)){throw new NotSupportedException("長い文字(CLOB)を返す関数は書けません。");}
        this.Declare(result+" "+VariableType(type)+";");
        this.resultType=type;
        this.indent=0;
        this.Statements(statements.Add(new NativeScalarReturn(function.Result)));
        this.resultType=null;
        this.Results=new Dictionary<string,OracleTextState>(this.procedureResults);
        new OracleProcedureFlow(source,this.types,this.states,this.Triggered,new Dictionary<string,SqlTypeDescriptor>()).Check(statements);
        var text=new StringBuilder("CREATE FUNCTION "+this.Relation(function.Schema,function.Name)+(function.Parameters.IsEmpty?"":"("+this.ParameterList(function.Parameters)+")")+" RETURN "+Declared(type)+" IS\n");
        foreach(var parameter in function.Parameters){
            var given=this.types.Variables[parameter.Name];
            if(IsLarge(given)){throw new NotSupportedException("長い文字(CLOB)の引数は書けません。 "+parameter.Name);}
            text.Append("    "+this.Variable(parameter.Name)+" "+VariableType(given)+":="+this.Held(this.Quote(parameter.Name),given)+";\n");
        }
        text.AppendJoin("",this.declarations.Select(static line=>"    "+line+"\n")).Append("BEGIN\n").AppendJoin("",this.body.Select(static line=>line+"\n"));
        return [text.Append("END;").ToString()];
    }
    private void Bind(IEnumerable<NativeParameter> inputs){
        foreach(var input in inputs){this.parameters[input.Name]=this.Variable(input.Name);}
    }
    // 引数を、宣言の長さと桁にする。
    private string Held(string value,SqlTypeDescriptor type)=>SqlTypeRules.IsString(type)&&type.Length>0?FormattableString.Invariant($"SUBSTR({value},1,{type.Length})")
        :type.Name=="datetime"?this.Support("to_datetime",value):type.Name=="date"?"TRUNC("+value+")":value;
    private void Result(string name,OracleTextState state){
        if(this.procedureResults.TryGetValue(name,out var known)){state=OracleTextStates.Either(known,state);}
        this.procedureResults[name]=state.IsAmbiguous?throw Ambiguous(name):state;
    }

    // ---- 文 ----
    private void Line(string text)=>this.body.Add(this.Spaces()+text);
    private string Spaces(int more=0)=>new(' ',(this.indent+more)*4);
    private void Statements(ImmutableArray<NativeScalarStatement> statements){
        this.indent++;
        this.countRows=null;
        var first=this.body.Count;
        foreach(var statement in statements){
            if(OracleProcedureFlow.IsMark(statement)){continue;}
            this.Statement(statement,out var next);
            this.countRows=next;
        }
        if(this.body.Count==first){this.Line("NULL;");}
        this.countRows=null;
        this.indent--;
    }
    private void Declare(string line){
        if(!this.declarations.Contains(line)){this.declarations.Add(line);}
    }
    private string ReadRowCount(){
        if(this.countRows is null){throw new NotSupportedException("@@ROWCOUNT は、行を書き込む文か変数へ入れる SELECT のすぐ次で変数に入れた形だけ、Oracle の形で書けます。");}
        if(!this.countsRows){
            this.countsRows=true;
            this.countRows();
        }
        return rowCount;
    }
    private string CountTransactions(){
        this.countReads++;
        return this.ReadTransactionCount();
    }
    private string ReadTransactionCount(){
        this.Declare(openTransactions+" NUMBER(10):=0;");
        return openTransactions;
    }
    // すぐ後ろに足す行。読まれたときだけ足す。
    private Action After(params (int Index,string Line)[] lines){
        this.countsRows=false;
        return ()=>{
            this.Declare(rowCount+" NUMBER(10);");
            foreach(var (index,line) in lines.OrderByDescending(static item=>item.Index)){this.body.Insert(index,line);}
        };
    }
    private Action AfterWrite()=>this.After((this.body.Count,this.Spaces()+rowCount+":=SQL%ROWCOUNT;"));
    private void SetTransactionCount(int count)=>this.Line(this.ReadTransactionCount()+":="+count.ToString(CultureInfo.InvariantCulture)+";");
    // 条件を 1 か 0 にする。「不明」は 0。
    private string Test(NativeExpression expression){
        _=this.types.Of(expression);
        this.states.Row([],[expression]);
        this.Declare(condition+" NUMBER(1);");
        return "SELECT CASE WHEN "+this.Condition(()=>this.Expression(expression))+" THEN 1 ELSE 0 END INTO "+condition+" FROM dual;";
    }
    // 変数へ入れる値。長すぎる文字は後ろを切る。
    private string Value(NativeExpression expression,SqlTypeDescriptor type){
        _=this.types.Of(expression);
        this.states.Row([],[expression]);
        return this.Enlarged(expression,this.ConvertTo(expression,null,type),type,null);
    }
    // 長い文字の変数か列へ入れる値。長い文字は、NULL と長さ0を別に持てる。短い文字では NULL になっている空の文字列を、長さ0に戻す。
    private string Enlarged(NativeExpression expression,string text,SqlTypeDescriptor type,string? qualifier){
        var state=this.states.Get(expression);
        if(!IsLarge(type)||state.Large||SqlTypeRules.IsNull(this.types.Get(expression))){return text;}
        var convert=SqlTypeRules.IsUnicode(type)?"TO_NCLOB(":"TO_CLOB(";
        if(!state.Empty){return convert+text+")";}
        var filled="COALESCE("+convert+text+"),"+convert+"EMPTY_CLOB()))";
        return state.Null&&this.Present(expression,qualifier) is{} present?"(CASE WHEN "+present+" THEN "+filled+" END)":filled;
    }
    private void Return(string select){
        this.Declare(cursor+" SYS_REFCURSOR;");
        this.Line("OPEN "+cursor+" FOR "+select+";");
        this.Line("DBMS_SQL.RETURN_RESULT("+cursor+");");
    }
    private void Statement(NativeScalarStatement statement,out Action? counts){
        counts=null;
        switch(statement){
            // 行数の知らせは、結果に入らない。
            case NativeProcedureOption:return;
            case NativeProcedureDeclare declaration:{
                var type=this.types.Variables[declaration.Name];
                if(IsLarge(type)&&!SqlTypeRules.IsString(type)){throw new NotSupportedException("長いバイト列(BLOB)の変数は、まだ Oracle の形で書けません。 "+declaration.Name);}
                this.parameters[declaration.Name]=this.Variable(declaration.Name);
                this.Declare(this.Variable(declaration.Name)+" "+VariableType(type)+";");
                return;
            }
            case NativeScalarSet assignment:
                this.Line("SELECT "+this.Value(assignment.Value,this.types.Variables[assignment.Name])+" INTO "+this.Parameter(assignment.Name)+" FROM dual;");
                return;
            case NativeScalarIf branch:{
                var reads=this.countReads;
                this.Line(this.Test(branch.Condition));
                // 数と定数の比較は、文の流れと一緒に調べる。
                if(OracleProcedureFlow.IsCounted(branch)){this.countReads=reads;}
                this.Line("IF "+condition+"=1 THEN");
                var before=(this.knowsIdentity,this.unsettledIdentity);
                this.Statements(branch.WhenTrue);
                var first=(Known:this.knowsIdentity,Unsettled:this.unsettledIdentity);
                (this.knowsIdentity,this.unsettledIdentity)=before;
                if(!branch.WhenFalse.IsEmpty){
                    this.Line("ELSE");
                    this.Statements(branch.WhenFalse);
                }
                (this.knowsIdentity,this.unsettledIdentity)=(this.knowsIdentity&&first.Known,this.unsettledIdentity||first.Unsettled);
                this.Line("END IF;");
                return;
            }
            case NativeProcedureWhile loop:{
                this.countRows=null;
                this.Line("LOOP");
                var rows=ReadsRows(loop);
                if(!rows){
                    this.indent++;
                    this.Line(this.Test(loop.Condition));
                    this.Line("EXIT WHEN "+condition+"=0;");
                    this.indent--;
                }
                // 1周もしないことがある。
                var known=this.knowsIdentity;
                this.unsettledIdentity|=OracleProcedureFlow.All(loop.Body).Any(static inner=>inner is NativeProcedureCatch guarded&&Inserts(guarded.Body));
                var unsettled=this.unsettledIdentity;
                this.Statements(loop.Body);
                (this.knowsIdentity,this.unsettledIdentity)=(known,this.unsettledIdentity||unsettled);
                this.Line("END LOOP;");
                this.readsAll=rows&&!Breaks(loop.Body);
                return;
            }
            case NativeProcedureLoopExit exit:this.Line(exit.Continues?"CONTINUE;":"EXIT;");return;
            case NativeScalarReturn exit:
                this.Line("SELECT "+this.Value(exit.Value,this.resultType!)+" INTO "+result+" FROM dual;");
                this.Line("RETURN "+result+";");
                this.Result("Value",OracleTextStates.Held(this.states.Get(exit.Value),this.resultType!));
                return;
            case NativeProcedureExit exit:{
                // SQL Server は、NULL を返そうとすると 0 を返す。
                if(exit.Value is{} value&&!OracleProcedureFlow.IsZero(value)){this.Line("SELECT COALESCE("+this.Value(value,SqlTypeRules.Int)+",0) INTO "+status+" FROM dual;");}
                foreach(var output in this.outputs){this.Line(output);}
                this.Line("RETURN;");
                return;
            }
            case NativeProcedureTransaction transaction:this.Transaction(transaction);return;
            case NativeProcedureCatch guarded:{
                var before=(Known:this.knowsIdentity,Unsettled:this.unsettledIdentity);
                this.Line("BEGIN");
                this.Statements(guarded.Body);
                var completed=(Known:this.knowsIdentity,Unsettled:this.unsettledIdentity);
                // 失敗した追加も番号を使うことがあり、その後の番号は決まらない。
                (this.knowsIdentity,this.unsettledIdentity)=(before.Known,before.Unsettled||Inserts(guarded.Body));
                this.Line("EXCEPTION WHEN OTHERS THEN");
                this.Handler(guarded);
                // CATCH が必ず外へ出るなら、後の文へ来るのは、失敗しなかったときだけ。
                (this.knowsIdentity,this.unsettledIdentity)=Leaves(guarded.Handler)?completed:(this.knowsIdentity&&completed.Known,this.unsettledIdentity||completed.Unsettled);
                this.Line("END;");
                return;
            }
            case NativeProcedureThrow{Number:null}:this.Line("RAISE;");return;
            case NativeProcedureThrow error:this.Throw(error.Number!,error.Message!,error.State!);return;
            case NativeProcedureResult result:{
                var types=result.Columns.Select(static column=>NativeTypeSource.Parse(column.SqlType)).ToArray();
                if(result.Columns.Any(static column=>column.Name.Length==0)){throw new NotSupportedException("名前の無い列を返す手続きは、Oracle の形で書けません。列に名前を付けてください。");}
                this.Return(this.Lines(result.Rows,types,[..result.Columns.Select(column=>this.Quote(column.Name))],(expression,text,type)=>this.Typed(this.ConvertValue(expression,text,this.types.Get(expression),type,this.states.Get(expression)),type)));
                for(var index=0;index<types.Length;index++){this.Result(result.Columns[index].Name,this.states.Get(result.Rows.Items[index]) with{Long=false});}
                return;
            }
            case NativeProcedureCall call:this.Execute(call);return;
            case NativeProcedurePrint print:this.Print(print.Value);return;
            case NativeProcedureLocal local:this.Statement(local.Statement,out counts);return;
            // 表は、手続きの前に作り、手続きの初めに空にしてある。
            case NativeProcedureWorkTable or NativeProcedureNumberedWorkTable:return;
            case NativeProcedureExplicitNumbers numbers:this.AllowNumbers(numbers);return;
            case NativeProcedureTruncate{Schema:""} truncate:
                this.Line("DELETE FROM "+this.Relation("",truncate.Table)+";");
                if(this.numbered.TryGetValue(truncate.Table,out var restarted)){this.Line(this.LastNumber(restarted)+":=NULL;");}
                return;
            case NativeProcedureCursorOpen open:this.OpenCursor(open);return;
            case NativeProcedureCursorFetch fetch:this.FetchCursor(fetch);return;
            case NativeProcedureCursorClose close:counts=this.CloseCursor(close.Name);return;
            case NativeProcedureAssignment assignment:counts=this.Assign(assignment);return;
            case NativeProcedureInsertRows insert:counts=this.Insert(insert);return;
            case NativeProcedureUpdate update:{
                if(!update.Reads.IsEmpty||update.Output is not null){throw new NotSupportedException("更新前の値を変数や別の表へ入れる UPDATE は、まだ Oracle の形で書けません。");}
                this.TableRow(update.Schema,update.Table,[..update.Values,..update.Predicate is{} predicate?[predicate]:Array.Empty<NativeExpression>()]);
                var assignments=" SET "+string.Join(",",update.Columns.Select((column,index)=>this.Quote(column)+"="+this.Stored(update.Schema,update.Table,column,update.Values[index],this.Expression(update.Values[index]))));
                var where=this.Where(update.Predicate);
                this.Line("UPDATE "+this.Relation(update.Schema,update.Table)+(this.ReadsRow(assignments+where,"q")?this.As("q"):"")+assignments+where+";");
                counts=this.AfterWrite();
                return;
            }
            case NativeProcedureDelete delete:{
                this.TableRow(delete.Schema,delete.Table,delete.Predicate is{} predicate?[predicate]:[]);
                var where=this.Where(delete.Predicate);
                this.Line("DELETE FROM "+this.Relation(delete.Schema,delete.Table)+(this.ReadsRow(where,"q")?this.As("q"):"")+where+";");
                counts=this.AfterWrite();
                return;
            }
            case NativeProcedureMerge merge:counts=this.Merge(merge);return;
            default:throw new NotSupportedException("この文は、まだ Oracle の形で書けません。 "+statement.GetType().Name["Native".Length..]);
        }
    }
    // 取引は、呼んだ側の取引の中の場所として書く。確定は、呼び出しが終わった後に、呼んだ側がする。
    private void Transaction(NativeProcedureTransaction transaction){
        switch(transaction.Action){
            case NativeTransactionAction.Begin:
                this.Line("SAVEPOINT "+this.beginning+";");
                this.SetTransactionCount(1);
                return;
            case NativeTransactionAction.Commit:this.SetTransactionCount(0);return;
            case NativeTransactionAction.Rollback:
                this.Line("ROLLBACK TO SAVEPOINT "+this.beginning+";");
                this.SetTransactionCount(0);
                return;
            case NativeTransactionAction.Save:this.Line("SAVEPOINT "+this.Variable(transaction.Savepoint!)+";");return;
            default:this.Line("ROLLBACK TO SAVEPOINT "+this.Variable(transaction.Savepoint!)+";");return;
        }
    }
    private void Throw(NativeExpression number,NativeExpression message,NativeExpression state){
        _=this.types.Of(message);
        var type=this.types.Get(message);
        var fits=message is NativeConstantExpression{Value:string text}?Encoding.UTF8.GetByteCount(text)<=maximumMessage:type.Length>0&&type.Length*3<=maximumMessage;
        // 長くなりうる文は、実行したときに長さを調べる。
        if(!fits&&message is NativeConstantExpression){throw new NotSupportedException("長いエラーの文は、Oracle では途中で切れるため書けません。");}
        var parts=string.Join("||",TextLiteral("Number ",false),"TO_CHAR("+this.Value(number,SqlTypeRules.Int)+")",TextLiteral(", State ",false),"TO_CHAR("+this.Value(state,SqlTypeRules.Int)+")",TextLiteral(": ",false),fits?"TO_CHAR("+this.Value(message,SqlTypeRules.NVarChar(2000,null))+")":this.Support("thrown_text",this.Value(message,type)));
        const string variable="\"@@message\"";
        this.Declare(variable+" VARCHAR2(2000);");
        this.Line("SELECT "+parts+" INTO "+variable+" FROM dual;");
        this.Line(FormattableString.Invariant($"RAISE_APPLICATION_ERROR({Thrown},{variable});"));
    }

    // ---- 行 ----
    private delegate string ValueWriter(NativeExpression expression,string text,SqlTypeDescriptor type);
    /// <summary>行を読む SELECT。types より後ろの値は、並べ替えだけに使う。</summary>
    /// <param name="names">列の名前。必要なら、囲んでから渡す。</param>
    private string Lines(NativeProcedureRows rows,IReadOnlyList<SqlTypeDescriptor> types,IReadOnlyList<string> names,ValueWriter convert){
        var recursion=rows.Source.RecursiveCte is{} cte?this.Recursion(cte):"";
        this.types.Rows(rows.Source,rows.Items);
        this.states.Rows(rows.Source,rows.Items);
        var (items,from)=this.Rows(rows with{Source=rows.Source with{RecursiveCte=null},Order=[],Top=null},[]);
        if(from.Length==0){from=" FROM dual";}
        var values=types.Select((type,index)=>convert(rows.Items[index],items[index],type)).ToArray();
        var limit=rows.Top is{} top?" FETCH FIRST "+top.ToString(CultureInfo.InvariantCulture)+" ROWS ONLY":"";
        if(rows.Order.IsEmpty){return recursion+"SELECT "+string.Join(",",values.Select((value,index)=>value+" AS "+names[index]))+from+limit;}
        // 並べる値は、結果の列と同じ名前にならないように、内側で名前を付ける。比べ方は外側に書く。
        var row=this.RowAlias("o");
        var keys=rows.Order.Select(key=>this.SortKey(rows.Items[key.Column],items[key.Column])).ToArray();
        return recursion+"SELECT "+string.Join(",",values.Select((_,index)=>Name("v",index)+" AS "+names[index]))
            +" FROM (SELECT "+string.Join(",",values.Select(static (value,index)=>value+" AS "+Name("v",index)).Concat(keys.Select(static (key,index)=>key.Text+" AS "+Name("k",index))))+from+")"+this.As(row)
            +" ORDER BY "+string.Join(",",rows.Order.Select((key,index)=>Name("k",index)+keys[index].Collation+(key.Descending?" DESC":"")+this.NullOrder(key.Descending)))+limit;

        static string Name(string kind,int index)=>FormattableString.Invariant($"{kind}{index+1}");
    }
    private (string Text,string Collation) SortKey(NativeExpression expression,string text){
        var type=this.types.Get(expression);
        if(type.Name=="uniqueidentifier"){throw new NotSupportedException("uniqueidentifier の並び順は、製品で違います。");}
        if(!SqlTypeRules.IsString(type)){return (this.RowKey(type,this.states.Get(expression),text,null,"並べる"),"");}
        var collation=" COLLATE "+OracleCollation.Name(this.Collation(type));
        var state=this.states.Get(expression);
        // 空の文字列だけが NULL になる値は、NULL のまま先頭に並べればよい。
        var key=!state.Null&&!state.Large?(this.Trims(type)?"RTRIM("+this.Comparable(state,text,OracleCollation.Name(this.Collation(type)))+")":this.Comparable(state,text,OracleCollation.Name(this.Collation(type))))+collation
            :this.RowKey(type,state,text,null,"並べる");
        return key.EndsWith(collation,StringComparison.Ordinal)?(key[..^collation.Length],collation):throw new InvalidOperationException(key);
    }
    private Action Assign(NativeProcedureAssignment assignment){
        var targets=assignment.Targets.Select(target=>this.Parameter(target)).ToArray();
        var types=assignment.Targets.Select(target=>this.types.Variables[target]).ToArray();
        // 名前を囲むと、取り込みの文法が FOR … IN (SELECT …) を読めない。Oracle での意味は同じ。
        string[] names=[..targets.Select(static (_,index)=>FormattableString.Invariant($"V{index+1}"))];
        var select=this.Lines(assignment.Rows,types,names,(expression,text,type)=>this.Enlarged(expression,this.ConvertValue(expression,text,this.types.Get(expression),type,this.states.Get(expression)),type,null));
        // SQL Server は1行ごとに変数を書き換えながら進む。Oracle は、初めの値のまま全部の行を読む。
        if(targets.Any(target=>select.Contains(target,StringComparison.Ordinal))){throw new NotSupportedException("代入する変数を、同じ文の中で読む SELECT は、Oracle の形で書けません。");}
        // 行が無ければ変数は変わらず、行が多ければ最後の行の値になる。
        var start=this.body.Count;
        this.Line("FOR "+currentRow+" IN ("+select+") LOOP");
        for(var index=0;index<targets.Length;index++){this.Line("    "+targets[index]+":="+currentRow+"."+names[index]+";");}
        var end=this.body.Count;
        this.Line("END LOOP;");
        return this.After((start,this.Spaces()+rowCount+":=0;"),(end,this.Spaces(1)+rowCount+":="+rowCount+"+1;"));
    }

    // ---- 書き込み ----
    private NativeTable Table(string schema,string table)=>(schema.Length==0?source.WorkTables.Where(item=>item.Name==table).Select(WorkRow).SingleOrDefault():source.Table(schema,table))??throw new NotSupportedException("書き込む表の宣言が見つかりません。 "+schema+"."+table);
    private void TableRow(string schema,string table,NativeExpression[] expressions){
        var row=this.Table(schema,table);
        this.types.Table(schema,table,row.Columns.Select(static column=>column.Name),expressions);
        this.states.Row(this.states.Columns(row),expressions);
    }
    // 行を足すときに書かない列が、黙って違う値になる形を断る。
    private void RefuseLostColumns(NativeTable table,TableCatalog? known,IReadOnlyList<string> written){
        var columns=this.states.Columns(table);
        foreach(var column in table.Columns.Where(column=>!written.Contains(column.Name))){
            var stored=known?.Columns.FirstOrDefault(item=>item.Name==column.Name);
            // 外した既定値の代わりに NULL が入ると、黙って違う行になってしまう。
            if(stored is not null&&this.DefaultProblem(table.Schema,known!,stored) is not null){
                throw new NotSupportedException("既定値を書き出せなかった列を省く INSERT は、違う値が入るため書けません。 "+table.Name+"."+column.Name);
            }
            // 空の文字列を持てる列は、Oracle では NULL を許す。書かない列が NULL になると、黙って空の文字列になってしまう。
            if(columns[column.Name].Empty&&stored?.DefaultDefinition is null){
                throw new NotSupportedException("必ず値の要る文字の列を書かない INSERT は、Oracle の形で書けません。 "+table.Name+"."+column.Name);
            }
        }
    }
    private Action Insert(NativeProcedureInsertRows insert){
        var table=this.Table(insert.Schema,insert.Table);
        var known=source.Catalog?.Schemas.FirstOrDefault(schema=>schema.Name==insert.Schema)?.Tables.FirstOrDefault(item=>item.Name==insert.Table);
        this.RefuseLostColumns(table,known,insert.Columns);
        var numbers=insert.Schema.Length==0?this.numbered.GetValueOrDefault(insert.Table):null;
        if(insert.Columns.IsEmpty&&numbers is null){
            // DEFAULT VALUES の書き方は無い。計算列でない列の1つに DEFAULT と書くと、ほかの列も書かないので同じ行になる。
            var stored=known?.Columns.FirstOrDefault(static item=>item.ComputedDefinition is null)
                ??throw new NotSupportedException("既定値だけの行を入れる列が見つかりません。 "+insert.Table);
            return this.InsertPlain(insert.Schema,insert.Table,"INSERT INTO "+this.Relation(insert.Schema,insert.Table)+" ("+this.Quote(stored.Name)+") VALUES (DEFAULT)",true);
        }
        string? select=null;
        string[][]? values=null;
        if(insert.Rows is{} rows){
            var index=0;
            select=this.Lines(rows,[..insert.Columns.Select(name=>this.ColumnType(insert.Schema,insert.Table,name))],[..insert.Columns.Select(this.Quote)],(expression,text,_)=>this.Stored(insert.Schema,insert.Table,insert.Columns[index++],expression,text));
        }else{
            values=[..insert.Values.Select(row=>row.Values.Select((value,index)=>{
                _=this.types.Of(value);
                this.states.Row([],[value]);
                return this.Stored(insert.Schema,insert.Table,insert.Columns[index],value,this.Expression(value));
            }).ToArray())];
        }
        if(numbers is not null){return this.InsertNumbered(numbers,insert,values,select);}
        return this.InsertPlain(insert.Schema,insert.Table,"INSERT INTO "+this.Relation(insert.Schema,insert.Table)+" ("+this.ColumnList(insert.Columns)+") "
            +(select??"VALUES "+string.Join(",",values!.Select(static row=>"("+string.Join(",",row)+")"))),values is{Length:1});
    }
    private SqlTypeDescriptor ColumnType(string schema,string table,string column)=>
        source.Column(schema,table,column)??throw new NotSupportedException("書き込む列の型が決まりません。 "+table+"."+column);
    /// <summary>列へ入れる値。型の変換と違い、長すぎる文字は切らずに、実行したときのエラーにする。後ろの空白だけは切れる。</summary>
    private string Stored(string schema,string table,string column,NativeExpression expression,string text){
        var type=this.ColumnType(schema,table,column);
        var from=this.types.Get(expression);
        var state=this.states.Get(expression);
        var target=this.states.Columns(this.Table(schema,table))[column];
        if(IsLarge(type)&&!SqlTypeRules.IsString(type)){throw new NotSupportedException("長いバイト列(BLOB)の列へ書く手続きは、まだ Oracle の形で書けません。 "+table+"."+column);}
        if(SqlTypeRules.IsBinary(type)&&!SqlTypeRules.IsNull(from)&&type.Length is>0&&(type.Name!="varbinary"||from.Length is not>0||from.Length>type.Length)){
            throw new NotSupportedException("長さの決まったバイト列の列へは、長すぎる値のエラーを同じにできないため書けません。 "+table+"."+column);
        }
        if(SqlTypeRules.IsString(type)&&SqlTypeRules.IsString(from)){
            var limit=type.Length;
            var padded=type.Name is "char" or "nchar";
            var shortened=state.Large;
            if(padded&&(from.Length is not>0||from.Length>limit)&&!(expression is NativeConstantExpression{Value:string text0}&&text0.Length<=limit)){
                throw new NotSupportedException("長さの決まった文字の列へは、長すぎる値のエラーを同じにできないため書けません。 "+table+"."+column);
            }
            if(state.Large){
                // 長い文字は、列に入りきるかを先に調べる。CLOB の列は長さを持てないので、長い列へ入れるときも調べる。
                if(padded){throw new NotSupportedException("長い文字(CLOB)を、長さの決まった文字の列へ書く手続きは、Oracle の形で書けません。 "+table+"."+column);}
                if(SqlTypeRules.IsUnicode(from)&&!SqlTypeRules.IsUnicode(type)){throw new NotSupportedException("長い文字(NCLOB)を varchar の列へ書く書き方が、Oracle にありません。 "+table+"."+column);}
                var size=(limit is>0?limit.Value:0).ToString(CultureInfo.InvariantCulture);
                if(IsLarge(type)){return SqlTypeRules.IsUnicode(from)==SqlTypeRules.IsUnicode(type)&&(limit is not>0||from.Length is>0&&from.Length<=limit)?text:SqlTypeRules.IsUnicode(type)?this.Support("to_large",text,size):"TO_CLOB("+this.Support("to_large",text,size)+")";}
                text=Returned(this.Support("to_short",text,size),type);
                state=OracleTextStates.Shortened(state);
            }else{text=this.ConvertValue(expression,text,from,padded?type:type with{Length=from.Length is>0?Math.Max(from.Length.Value,Capacity(type)):-1},state);}
            // 短い文字は、長い文字の列に必ず入る。
            if(IsLarge(type)){return this.Enlarged(expression,text,type,null);}
            if(!state.Large&&!shortened&&!padded&&limit is>0&&(from.Length is not>0||from.Length>limit)&&expression is not NativeConstantExpression){text=Returned(this.Support("to_length",text,limit.Value.ToString(CultureInfo.InvariantCulture)),type);}
            if(padded){state=state with{Empty=false};}
        }else{text=this.ConvertValue(expression,text,from,type,state);}
        if(!SqlTypeRules.IsString(type)&&!SqlTypeRules.IsBinary(type)){return text;}
        if(state.Empty&&!target.Empty){throw new NotSupportedException("空の文字列になりうる値は、Oracle の "+(target.Null?"NULL を許す":"空の文字列を持てない")+"列へは書けません。 "+table+"."+column);}
        if(!target.Empty||!state.Null){return text;}
        if(state.Empty){throw Ambiguous(table+"."+column);}
        if(!SqlTypeRules.IsString(type)){throw new NotSupportedException("NULL になりうる値を、NULL を許さないバイト列の列へ書く手続きは、まだ Oracle の形で書けません。 "+table+"."+column);}
        // この列の NULL は、空の文字列として読まれる。元が NULL の値は、入れる前にエラーにする。
        return Returned(this.Support("required",text),type);
    }
}
