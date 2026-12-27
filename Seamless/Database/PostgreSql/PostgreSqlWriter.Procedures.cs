using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

// 手続きを書く。行を返さない物は PROCEDURE、1種類の行を返す物は FUNCTION にする。
internal sealed partial class PostgreSqlWriter{
    // 元の変数は @ を付けた名前で書く。列の名前とぶつからない。書く側で足した変数は @@ を付ける。
    private const string rowCount="\"@@rowcount\"";
    private const string status="\"@@return\"";
    private const string currentRow="\"@@row\"";
    // 取引や、その途中からの取り消しを表すエラー。すぐ外側で受け取るので、外へは出ない。
    private const string undo="SL001";
    private readonly List<string> declarations=[];
    private readonly List<string> body=[];
    private int indent;
    // 直前の文の行数を取る文を足す。@@ROWCOUNT を読めるのは、行数の決まる文のすぐ次だけ。
    private Action? countRows;
    private bool countsRows;
    // 結果の表をカーソルの名前で返す形か。戻り値も、最後の表として返すか。
    private bool cursorResults,cursorStatus;
    private int results;

    private static string Variable(string name)=>"\"@"+name.Replace("\"","\"\"",StringComparison.Ordinal)+"\"";
    private IReadOnlyList<string> Procedure(NativeQueryDefinition definition,string select){
        if(definition.ExecuteAsOwner){throw new NotSupportedException("所有者の権限で動く手続き(EXECUTE AS OWNER)は、まだ PostgreSQL の形で書けません。");}
        if(!definition.ProcedurePrints.IsDefault){
            throw new NotSupportedException("この手続きの形は、まだ PostgreSQL の形で書けません。");
        }
        var name=this.Relation(definition.Schema,definition.Name);
        if(this.Program(definition.Plpgsql) is{} program){return this.Procedure(definition,name,program);}
        if(definition.ProcedureStatements.IsDefault){
            var limit="";
            // SET ROWCOUNT は、返す行の数だけに効く。0 は、数を決めない指定。
            if(definition.SqlRowCount is{} count and not 0){
                if(definition.Query.Stages.Any(static stage=>stage is NativeTake or NativeLimit)){throw new NotSupportedException("SET ROWCOUNT と TOP を両方使う手続きは、まだ PostgreSQL の形で書けません。");}
                limit=" LIMIT "+count.ToString(CultureInfo.InvariantCulture);
            }
            var steps=definition.Assignment is not null||definition.EmptyResultCheck is not null;
            if(steps){
                this.BeginBody(definition.Parameters);
                this.indent=0;
                if(definition.Assignment is{} edit){this.Statements([new NativeScalarIf(edit.Predicate,[new NativeScalarSet(edit.Parameter,edit.Value)],[])]);}
                this.indent=1;
                // 引数を変数として読むように、問い合わせを書き直す。
                this.Line("RETURN QUERY "+this.Select(definition)+limit+";");
                if(definition.EmptyResultCheck is{} check){
                    this.Line("IF NOT FOUND THEN");
                    this.Line("    RAISE NOTICE '%',"+this.Literal(check.Notice)+";");
                    this.Line(FormattableString.Invariant($"    RAISE EXCEPTION USING MESSAGE={this.Literal(check.Message)},DETAIL='Number {check.Number}, State {check.State}';"));
                    this.Line("END IF;");
                }
            }
            var row=this.returned.Select(static column=>(column.Key,Type(column.Value??throw new NotSupportedException("結果の列の型が決まりません。 "+column.Key)))).ToArray();
            this.Shape=new([..this.returned.Select(static column=>new NativeProcedureColumn(column.Key,Text(column.Value!)))],false,false,false,false);
            return ["CREATE FUNCTION "+name+"("+this.ParameterList(definition.Parameters,row)+") RETURNS TABLE("+this.ColumnTypes(row)+") LANGUAGE "
                +(steps?"plpgsql AS "+this.Body():"sql BEGIN ATOMIC "+select+limit+"; END;")];
        }
        this.procedure=definition.Schema+"."+definition.Name;
        this.BeginBody(definition.Parameters);
        this.BeginNumbers(definition.ProcedureStatements);
        var flow=new PostgreSqlProcedureFlow(definition.ProcedureStatements);
        this.cursorResults=flow.ChooseForm(this.Callee);
        this.cursorStatus=this.cursorResults&&flow.ReturnsStatus;
        this.CreateWorkTables();
        if(this.cursorStatus){this.Declare(status+" integer;");}
        if(flow.ReturnsStatus){this.Line(status+":=0;");}
        this.indent=0;
        this.Statements(definition.ProcedureStatements);
        this.indent=1;
        // 最後の文が RETURN なら、その前で片付けている。
        if(definition.ProcedureStatements.LastOrDefault() is not NativeProcedureExit){this.LeaveProcedure();}
        this.EndNumbers();
        // 式の型は、書くときに決まる。失敗しうる文は、書いた後で調べる。
        flow.Check(this.types,source,this.Triggered,this.Callee);
        this.Shape=new(flow.Columns,flow.ReturnsStatus,flow.Writes,flow.Transacts,flow.FiresTriggers){Cursors=this.cursorResults};
        var outputs=definition.Parameters.Any(static parameter=>parameter.IsOutput);
        if(this.cursorResults){
            if(outputs){throw new NotSupportedException("行を返しながら、出力引数も返す手続きは、PostgreSQL の形で書けません。");}
            // 取り消した区間で開いたカーソルは、閉じてしまう。
            if(flow.ReturnsUndone){throw new NotSupportedException("取り消す取引の中で行を返し、結果の表をカーソルで返す手続きは、PostgreSQL の形で書けません。");}
            return ["CREATE FUNCTION "+name+"("+this.ParameterList(definition.Parameters,[])+") RETURNS SETOF refcursor LANGUAGE plpgsql AS "+this.Body()];
        }
        if(flow.Columns is{} columns){
            if(outputs){throw new NotSupportedException("行を返しながら、出力引数も返す手続きは、PostgreSQL の形で書けません。");}
            var row=columns.Select(static column=>(column.Name,Type(NativeTypeSource.Parse(column.SqlType)))).ToArray();
            return ["CREATE FUNCTION "+name+"("+this.ParameterList(definition.Parameters,row)+") RETURNS TABLE("+this.ColumnTypes(row)+") LANGUAGE plpgsql AS "+this.Body()];
        }
        var list=this.ParameterList(definition.Parameters,[]);
        if(flow.ReturnsStatus){list+=(list.Length==0?"":",")+"INOUT "+status+" integer DEFAULT 0";}
        return ["CREATE PROCEDURE "+name+"("+list+") LANGUAGE plpgsql AS "+this.Body()];
    }
    // 変数を使う本体を書き始める。引数は、変数の名前で読む。
    private void BeginBody(ImmutableArray<NativeParameter> inputs){
        this.Begin(inputs,Variable);
        this.declarations.Clear();
        this.body.Clear();
        this.passed=0;
        this.results=0;
        (this.cursorResults,this.cursorStatus)=(false,false);
        this.openCursors.Clear();
        this.cursors.Clear();
        this.indent=1;
        for(var index=0;index<inputs.Length;index++){
            var variable=Variable(inputs[index].Name);
            this.declarations.Add(FormattableString.Invariant($"{variable} ALIAS FOR ${index+1};"));
            // PostgreSQL は、引数の長さと桁を無視する。初めに宣言の型へ直す。
            var type=this.types.Variables[inputs[index].Name];
            var exact=Declared(variable,type,this.CountsUtf16(type));
            if(exact!=variable){this.Line(variable+":="+exact+";");}
        }
    }
    private static string Text(SqlTypeDescriptor type)=>type.Name is "datetime2" or "time"&&type.Scale is{} scale?FormattableString.Invariant($"{type.Name}({scale})"):type.ToString();
    private string ColumnTypes(IReadOnlyList<(string Name,string Type)> columns){
        if(columns.Any(static column=>column.Name.Length==0)){throw new NotSupportedException("名前の無い列を返す手続きは、PostgreSQL の形で書けません。列に名前を付けてください。");}
        if(columns.Select(static column=>column.Name).Distinct(StringComparer.Ordinal).Count()!=columns.Count){throw new NotSupportedException("同じ名前の列を2つ返す手続きは、PostgreSQL の形で書けません。");}
        return string.Join(",",columns.Select(column=>this.Quote(column.Name)+" "+column.Type));
    }
    private string Body(){
        var text=new StringBuilder("\n#variable_conflict use_column\n");
        if(this.declarations.Count>0){text.Append("DECLARE\n").AppendJoin("",this.declarations.Select(static line=>"    "+line+"\n"));}
        text.Append("BEGIN\n").AppendJoin("",this.body.Select(static line=>line+"\n")).Append("END ");
        var tag="$procedure$";
        while(text.ToString().Contains(tag,StringComparison.Ordinal)){tag=tag[..^1]+"_$";}
        return tag+text+tag+";";
    }

    // ---- 文 ----
    private void Line(string text)=>this.body.Add(new string(' ',this.indent*4)+text);
    private void Statements(ImmutableArray<NativeScalarStatement> statements)=>this.Statements(statements,0,statements.Length);
    private void Statements(ImmutableArray<NativeScalarStatement> statements,int start,int end){
        this.indent++;
        this.countRows=null;
        var first=this.body.Count;
        for(var index=start;index<end;index++){
            var statement=statements[index];
            if(PostgreSqlProcedureFlow.Undone(statements,index,end) is{} last){
                // 取り消すと決まっている区間。区間の終わりで必ずエラーにして、書いた分だけを取り消す。変数の値は残る。
                this.Line("BEGIN");
                this.Statements(statements,index+1,last);
                this.Line("    RAISE EXCEPTION USING ERRCODE='"+undo+"';");
                this.Line("EXCEPTION WHEN SQLSTATE '"+undo+"' THEN NULL;");
                this.Line("END;");
                this.countRows=null;
                index=last;
                continue;
            }
            // WITH は、すぐ後の、行を読む文が書く。Reads は、次の文が読む表を示すだけの印。
            if(statement is NativeProcedurePosition or NativeProcedureWith or NativeScalarIf{Condition:NativeSqlOperator{Operator:NativeProcedureLocal.Reads}}){continue;}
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
        if(this.countRows is null){throw new NotSupportedException("@@ROWCOUNT は、行を読み書きする文のすぐ次で変数に入れた形だけ、PostgreSQL の形で書けます。");}
        if(!this.countsRows){
            this.countsRows=true;
            this.countRows();
        }
        return rowCount;
    }
    // すぐ後ろに足す行。読まれたときだけ足す。
    private Action After(params (int Index,string Line)[] lines){
        this.countsRows=false;
        return ()=>{
            this.Declare(rowCount+" integer;");
            foreach(var (index,line) in lines.OrderByDescending(static item=>item.Index)){this.body.Insert(index,line);}
        };
    }
    private string Spaces(int more=0)=>new(' ',(this.indent+more)*4);
    private Action AfterWrite()=>this.After((this.body.Count,this.Spaces()+"GET DIAGNOSTICS "+rowCount+"=ROW_COUNT;"));
    private void Statement(NativeScalarStatement statement,out Action? counts){
        counts=null;
        switch(statement){
            // 行数の知らせは、結果に入らない。エラーで止まる決まりは、PostgreSQL ではいつも同じ。
            case NativeProcedureOption:return;
            case NativeProcedureDeclare declaration:{
                var type=NativeTypeSource.Parse(declaration.SqlType);
                this.types.Variables[declaration.Name]=type;
                this.parameters[declaration.Name]=Variable(declaration.Name);
                this.Declare(Variable(declaration.Name)+" "+Type(type)+";");
                return;
            }
            case NativeScalarSet assignment:{
                _=this.types.Of(assignment.Value);
                this.Line(this.Parameter(assignment.Name)+":="+this.ConvertTo(assignment.Value,null,this.types.Variables[assignment.Name])+";");
                return;
            }
            case NativeScalarIf branch:{
                _=this.types.Of(branch.Condition);
                this.Line("IF "+this.Expression(branch.Condition)+" THEN");
                var known=this.knowsIdentity;
                this.Statements(branch.WhenTrue);
                this.knowsIdentity=known;
                if(!branch.WhenFalse.IsEmpty){
                    this.Line("ELSE");
                    this.Statements(branch.WhenFalse);
                    this.knowsIdentity=known;
                }
                this.Line("END IF;");
                return;
            }
            case NativeProcedureWhile loop:{
                this.countRows=null;
                _=this.types.Of(loop.Condition);
                this.Line("WHILE "+this.Expression(loop.Condition)+" LOOP");
                var known=this.knowsIdentity;
                this.Statements(loop.Body);
                this.knowsIdentity=known;
                this.Line("END LOOP;");
                this.readsAll=loop.Body.FirstOrDefault() is NativeProcedureCursorFetch&&!Breaks(loop.Body);
                return;
            }
            case NativeProcedureLoopExit exit:this.Line(exit.Continues?"CONTINUE;":"EXIT;");return;
            case NativeProcedureExit exit:{
                if(exit.Value is{} value&&!PostgreSqlProcedureFlow.IsZero(value)){
                    _=this.types.Of(value);
                    // SQL Server は、NULL を返そうとすると 0 を返す。
                    this.Line(status+":=COALESCE("+this.ConvertTo(value,null,SqlTypeRules.Int)+",0);");
                }
                this.LeaveProcedure();
                this.Line("RETURN;");
                return;
            }
            // 確定する取引の始めと終わりは書かない。手続きの呼び出し全体が、PostgreSQL では1つの取引になる。
            case NativeProcedureTransaction{Action:NativeTransactionAction.Begin or NativeTransactionAction.Commit or NativeTransactionAction.Save}:return;
            case NativeProcedureTransaction:throw new NotSupportedException("取引の取り消しは、始めた所と同じ並びの中にある形だけ、PostgreSQL の形で書けます。");
            case NativeProcedureCatch guarded:{
                this.Line("BEGIN");
                var known=this.knowsIdentity;
                this.Statements(guarded.Body);
                this.knowsIdentity=known;
                this.Line("EXCEPTION WHEN OTHERS THEN");
                // TRY の中の書き込みは、CATCH に来た時に PostgreSQL が全部取り消している。
                this.Statements(PostgreSqlProcedureFlow.WithoutRollback(guarded.Handler));
                this.knowsIdentity=known;
                this.Line("END;");
                return;
            }
            case NativeProcedureThrow{Number:null}:this.Line("RAISE;");return;
            case NativeProcedureThrow error:{
                NativeExpression[] parts=[error.Number!,error.Message!,error.State!];
                foreach(var part in parts){_=this.types.Of(part);}
                // 番号は5文字の SQLSTATE に入らないので、補足の欄に入れる。
                this.Line("RAISE EXCEPTION USING MESSAGE="+this.ConvertTo(parts[1],null,SqlTypeRules.NVarChar(2048,null))
                    +",DETAIL=concat('Number ',"+this.ConvertTo(parts[0],null,SqlTypeRules.Int)+",', State ',"+this.ConvertTo(parts[2],null,SqlTypeRules.Int)+");");
                return;
            }
            case NativeProcedureResult result:{
                var types=result.Columns.Select(static column=>NativeTypeSource.Parse(column.SqlType)).ToArray();
                var query=this.Lines(result.Rows,types,this.Returned);
                if(!this.cursorResults){
                    this.Line("RETURN QUERY "+query+";");
                    counts=this.AfterWrite();
                    return;
                }
                if(result.Columns.Any(static column=>column.Name.Length==0)){throw new NotSupportedException("名前の無い列を返す手続きは、PostgreSQL の形で書けません。列に名前を付けてください。");}
                // 表の関数の形と違い、列の名前は問い合わせで決まる。
                counts=this.OpenResult("SELECT * FROM ("+query+") AS "+this.RowAlias("r")+"("+string.Join(",",result.Columns.Select(column=>this.Quote(column.Name)))+")");
                return;
            }
            case NativeProcedureAssignment assignment:counts=this.Assign(assignment);return;
            case NativeProcedureInsertRows{Columns.IsEmpty:true} insert:
                counts=this.InsertRows(insert,"INSERT INTO "+this.Relation(insert.Schema,insert.Table)+" DEFAULT VALUES");
                return;
            // 手続きの初めに作ってある。
            case NativeProcedureWorkTable or NativeProcedureNumberedWorkTable:return;
            case NativeProcedureExplicitNumbers numbers:this.AllowNumbers(numbers);return;
            case NativeProcedureMerge merge:counts=this.Merge(merge);return;
            case NativeProcedureLocal local:this.Statement(local.Statement,out counts);return;
            case NativeProcedureCursorOpen open:this.OpenCursor(open);return;
            case NativeProcedureCursorFetch fetch:this.FetchCursor(fetch);return;
            case NativeProcedureCursorClose close:counts=this.CloseCursor(close.Name);return;
            case NativeProcedureInsertRows insert:{
                var target="INSERT INTO "+this.Relation(insert.Schema,insert.Table)+" ("+this.ColumnList(insert.Columns)+")";
                var types=insert.Columns.Select(name=>this.ColumnType(insert.Schema,insert.Table,name)).ToArray();
                if(insert.Rows is{} rows){target+=" "+this.Lines(rows,types,this.Stored);}
                else{
                    target+=" VALUES "+string.Join(",",insert.Values.Select(row=>"("+string.Join(",",row.Values.Select((value,index)=>{
                        _=this.types.Of(value);
                        return this.Stored(value,this.Expression(value),types[index]);
                    }))+")"));
                }
                counts=this.InsertRows(insert,target);
                return;
            }
            case NativeProcedureUpdate update:{
                if(!update.Reads.IsEmpty||update.Output is not null){throw new NotSupportedException("更新前の値を変数や別の表へ入れる UPDATE は、まだ PostgreSQL の形で書けません。");}
                this.TableRow(update.Schema,update.Table,[..update.Values,..update.Predicate is{} predicate?[predicate]:Array.Empty<NativeExpression>()]);
                // PostgreSQL から取り込んだ更新は、元も1行ごとに確かめている。
                if(!this.isFlow){this.RefuseCollidingKeys(update);}
                var assignments=" SET "+string.Join(",",update.Columns.Select((column,index)=>this.Quote(column)+"="
                    +this.Stored(update.Values[index],this.Expression(update.Values[index]),this.ColumnType(update.Schema,update.Table,column))));
                var where=this.Where(update.Predicate);
                this.Line("UPDATE "+this.Relation(update.Schema,update.Table)+(this.ReadsRow(assignments+where,"q")?" AS q":"")+assignments+where+";");
                counts=this.AfterWrite();
                return;
            }
            case NativeProcedureDelete delete:{
                this.TableRow(delete.Schema,delete.Table,delete.Predicate is{} predicate?[predicate]:[]);
                var where=this.Where(delete.Predicate);
                this.Line("DELETE FROM "+this.Relation(delete.Schema,delete.Table)+(this.ReadsRow(where,"q")?" AS q":"")+where+";");
                counts=this.AfterWrite();
                return;
            }
            case NativeProcedureCall call:this.Execute(call);return;
            case NativeProcedureTypedWorkTable table:throw new NotSupportedException("表の型 "+table.Type+" の変数は、まだ PostgreSQL の形で書けません。 "+table.Name);
            default:
                if(this.Flowing(statement,out counts)){return;}
                throw new NotSupportedException("この文は、まだ PostgreSQL の形で書けません。 "+statement.GetType().Name["NativeProcedure".Length..]);
        }
    }

    // ---- 手続きの呼び出し ----
    /// <summary>書いた手続きの形。呼び出す側が、呼び方と、失敗したときに残る行を決めるのに使う。</summary>
    internal PostgreSqlProcedureShape? Shape{get;private set;}
    // この手続きを呼んでいる途中の手続き。
    private ImmutableArray<NativeQueryDefinition> callers=[];
    private readonly Dictionary<NativeQueryDefinition,PostgreSqlProcedureShape> callees=[];
    // 出力引数を受け取る変数の数。
    private int passed;
    private NativeQueryDefinition Target(NativeProcedureCall call)=>source.Procedure(call.Schema,call.Name)??throw new NotSupportedException("呼び出す手続きの宣言が見つかりません。 "+call.Schema+"."+call.Name);
    private PostgreSqlProcedureShape Callee(NativeProcedureCall call){
        var target=this.Target(call);
        if(this.callees.TryGetValue(target,out var known)){return known;}
        var name=target.Schema+"."+target.Name;
        if(this.Excluded.Contains(name)){throw new NotSupportedException("呼び出す手続き "+name+" を、書き出しません。");}
        if(this.callers.Contains(target)){throw new NotSupportedException("自分か、互いを呼び合う手続きは、まだ PostgreSQL の形で書けません。 "+name);}
        var writer=new PostgreSqlWriter(source){Triggered=this.Triggered,Excluded=this.Excluded,callers=this.callers.Add(target)};
        try{_=writer.Routine(target,writer.SelectOf(target));}
        catch(NotSupportedException error){throw new NotSupportedException("呼び出す手続き "+name+" を書き出せません。 "+error.Message);}
        var shape=writer.Shape! with{Parameters=[..target.Parameters.Select(parameter=>(parameter.Name,this.ParameterType(parameter)))]};
        this.callees.Add(target,shape);
        return shape;
    }
    private void Execute(NativeProcedureCall call){
        var (target,shape)=(this.Target(call),this.Callee(call));
        var given=new Dictionary<string,NativeProcedureArgument>(StringComparer.OrdinalIgnoreCase);
        for(var index=0;index<call.Arguments.Length;index++){
            var name=call.Arguments[index].Name?.TrimStart('@')??target.Parameters.ElementAtOrDefault(index)?.Name;
            if(name is null||!target.Parameters.Any(parameter=>parameter.Name.Equals(name,StringComparison.OrdinalIgnoreCase))||!given.TryAdd(name,call.Arguments[index])){
                throw new NotSupportedException("呼び出す手続きの引数と合いません。 "+target.Name+" "+name);
            }
        }
        if(shape.Cursors){throw new NotSupportedException("結果の表をカーソルで返す手続きを呼ぶ手続きは、PostgreSQL の形で書けません。 "+target.Schema+"."+target.Name);}
        var columns=shape.Columns?.Select(static column=>column.Name).ToArray()??[];
        var (items,received)=(new List<string>(),new List<Action>());
        foreach(var parameter in target.Parameters){
            var argument=given.GetValueOrDefault(parameter.Name);
            // 省いた引数は、宣言の既定値になる。
            var value=argument?.Value??parameter.DefaultValue??throw new NotSupportedException("呼び出しに、省けない引数がありません。 "+target.Name+" "+parameter.Name);
            if(argument is null&&!parameter.IsOutput){continue;}
            if(argument?.IsOutput==true&&!parameter.IsOutput){throw new NotSupportedException("出力でない引数から、値を受け取ろうとしています。 "+target.Name+" "+parameter.Name);}
            var type=this.ParameterType(parameter);
            _=this.types.Of(value);
            var text=this.ConvertTo(value,null,type);
            if(parameter.IsOutput){
                // PostgreSQL は、出力引数にいつも変数を求める。受け取った値は、呼び出しの後で元の変数へ入れる。
                text=this.Receive(type,text);
                if(argument is{IsOutput:true,Value:NativeParameterExpression variable}){
                    var from=text;
                    received.Add(()=>this.Line(this.Parameter(variable.Name)+":="+this.ConvertValue(variable,from,type,this.types.Variables[variable.Name])+";"));
                }
            }
            items.Add(this.ParameterName(parameter.Name,columns)+" => "+text);
        }
        var routine=this.Relation(target.Schema,target.Name);
        var returned="0";
        if(shape.Columns is not null){
            var rows="SELECT * FROM "+routine+"("+string.Join(",",items)+")";
            if(this.cursorResults){_=this.OpenResult(rows);}
            else{this.Line("RETURN QUERY "+rows+";");}
        }
        else{
            if(shape.ReturnsStatus){items.Add(status+" => "+(returned=this.Receive(SqlTypeRules.Int,"0")));}
            this.Line("CALL "+routine+"("+string.Join(",",items)+");");
            foreach(var item in received){item();}
        }
        if(call.Status is{} result){this.Line(this.Parameter(result)+":="+this.ConvertValue(new NativeParameterExpression(result),returned,SqlTypeRules.Int,this.types.Variables[result])+";");}
    }
    // 結果の表を1つ、カーソルで返す。全部の行を一度読んで戻すので、行を読むときのエラーは、ここで起きる。
    private Action OpenResult(string query){
        var cursor=FormattableString.Invariant($"\"@@result{++this.results}\"");
        this.Declare(cursor+" refcursor;");
        this.Line("OPEN "+cursor+" SCROLL FOR "+query+";");
        this.Line("MOVE FORWARD ALL FROM "+cursor+";");
        var after=this.body.Count;
        this.Line("MOVE ABSOLUTE 0 FROM "+cursor+";");
        this.Line("RETURN NEXT "+cursor+";");
        return this.After((after,this.Spaces()+"GET DIAGNOSTICS "+rowCount+"=ROW_COUNT;"));
    }
    private string Receive(SqlTypeDescriptor type,string initial){
        var variable=Variable(FormattableString.Invariant($"@out{++this.passed}"));
        this.Declare(variable+" "+Type(type)+";");
        this.Line(variable+":="+initial+";");
        return variable;
    }

    // ---- 行 ----
    private delegate string ValueWriter(NativeExpression expression,string text,SqlTypeDescriptor type);
    private string Returned(NativeExpression expression,string text,SqlTypeDescriptor type)=>Exact(this.ConvertValue(expression,text,this.types.Get(expression),type),type);
    /// <summary>行を読む SELECT。types より後ろの値は、並べ替えだけに使う。</summary>
    private string Lines(NativeProcedureRows rows,IReadOnlyList<SqlTypeDescriptor> types,ValueWriter convert){
        var recursion=rows.Source.RecursiveCte is{} cte?this.Recursion(cte):"";
        this.types.Rows(rows.Source,rows.Items);
        var (items,from)=this.Rows(rows with{Source=rows.Source with{RecursiveCte=null},Order=[],Top=null},[]);
        var values=types.Select((type,index)=>convert(rows.Items[index],items[index],type)).ToArray();
        var limit=rows.Top is{} top?" LIMIT "+top.ToString(CultureInfo.InvariantCulture):"";
        if(rows.Order.IsEmpty){return recursion+"SELECT "+string.Join(",",values)+from+limit;}
        var row=this.RowAlias("o");
        var keys=rows.Order.Select(key=>this.SortKey(rows.Items[key.Column],items[key.Column]));
        return recursion+"SELECT "+string.Join(",",values.Select((_,index)=>Name("v",index)))
            +" FROM (SELECT "+string.Join(",",values.Select(static (value,index)=>value+" AS "+Name("v",index)).Concat(keys.Select(static (key,index)=>key+" AS "+Name("k",index))))+from+")"+this.As(row)
            +" ORDER BY "+string.Join(",",rows.Order.Select((key,index)=>Name("k",index)+(key.Descending?" DESC":"")+this.NullOrder(key.Descending)))+limit;

        static string Name(string kind,int index)=>FormattableString.Invariant($"{kind}{index+1}");
    }
    private Action Assign(NativeProcedureAssignment assignment){
        var targets=assignment.Targets.Select(target=>this.Parameter(target)).ToArray();
        var types=assignment.Targets.Select(target=>this.types.Variables[target]).ToArray();
        var select=this.Lines(assignment.Rows,types,(expression,text,type)=>this.ConvertValue(expression,text,this.types.Get(expression),type));
        // SQL Server は1行ごとに変数を書き換えながら進む。PostgreSQL は、初めの値のまま全部の行を読む。
        if(targets.Any(target=>select.Contains(target,StringComparison.Ordinal))){throw new NotSupportedException("代入する変数を、同じ文の中で読む SELECT は、PostgreSQL の形で書けません。");}
        // 行が無ければ変数は変わらず、行が多ければ最後の行の値になる。
        this.Declare(currentRow+" record;");
        var start=this.body.Count;
        this.Line("FOR "+currentRow+" IN "+(assignment.Rows.Order.IsEmpty?Named(select,targets.Length):select)+" LOOP");
        for(var index=0;index<targets.Length;index++){this.Line("    "+targets[index]+":="+currentRow+FormattableString.Invariant($".v{index+1};"));}
        var end=this.body.Count;
        this.Line("END LOOP;");
        return this.After((start,this.Spaces()+rowCount+":=0;"),(end,this.Spaces(1)+rowCount+":="+rowCount+"+1;"));
    }
    private string SortKey(NativeExpression expression,string text){
        var type=this.types.Get(expression);
        if(type.Name=="uniqueidentifier"){throw new NotSupportedException("uniqueidentifier の並び順は、製品で違います。");}
        return this.IsUtf16Order(type)?Utf16Order(this.RowKey(type,text,"並べる")):this.RowKey(expression,text,"並べる");
    }

    // ---- 書き込み ----
    private void TableRow(string schema,string table,NativeExpression[] expressions)=>
        this.types.Table(schema,table,schema.Length==0?source.WorkTables.Single(item=>item.Name==table).Columns.Select(static column=>column.Name)
            :this.Table(schema,table).Columns.Select(static column=>column.Name),expressions);
    private NativeTable Table(string schema,string table)=>source.Table(schema,table)??throw new NotSupportedException("書き込む表の宣言が見つかりません。 "+schema+"."+table);
    private SqlTypeDescriptor ColumnType(string schema,string table,string column)=>
        source.Column(schema,table,column)??throw new NotSupportedException("書き込む列の型が決まりません。 "+table+"."+column);
    /// <summary>列へ入れる値。型の変換と違い、長すぎる文字は切らずに、実行したときのエラーにする。後ろの空白だけは切れる。</summary>
    private string Stored(NativeExpression expression,string text,SqlTypeDescriptor type){
        var from=this.types.Get(expression);
        if(SqlTypeRules.IsBinary(type)&&!SqlTypeRules.IsNull(from)&&type.Length is>0&&(type.Name!="varbinary"||from.Length is not>0||from.Length>type.Length)){
            throw new NotSupportedException("長さの決まったバイト列の列へは、長すぎる値のエラーを同じにできないため書けません。");
        }
        if(!IsCharacters(type)||!IsCharacters(from)){return this.ConvertValue(expression,text,from,type);}
        var limit=type.Length;
        text=this.ConvertValue(expression,text,from,type with{Name=SqlTypeRules.IsUnicode(type)?"nvarchar":"varchar",Length=-1});
        return limit is>0&&this.CountsUtf16(type)&&!this.IsAscii(expression)&&(from.Length is not>0||from.Length>limit)
            ?FormattableString.Invariant($"{Support}to_length({text},{limit})"):text;
    }
    // PostgreSQL は、一意の制約を1行ごとに確かめる。途中だけぶつかる更新は、SQL Server では通るのに、エラーになる。
    private void RefuseCollidingKeys(NativeProcedureUpdate update){
        ImmutableArray<string>[] keys=update.Schema.Length==0?[..source.WorkTables.Single(item=>item.Name==update.Table).Keys.Select(static key=>key.Columns)]:[this.Table(update.Schema,update.Table).PrimaryKey];
        if(keys.Any(columns=>columns.Length>0&&columns.All(key=>Fixes(update.Predicate,key)))){return;}
        for(var index=0;index<update.Columns.Length;index++){
            if(update.Values[index] is not (NativeConstantExpression or NativeParameterExpression)&&source.IsUnique(update.Schema,update.Table,update.Columns[index])){
                throw new NotSupportedException("一意の列を行ごとに違う値へ変える UPDATE は、途中でぶつかると PostgreSQL ではエラーになるため書けません。 "+update.Table+"."+update.Columns[index]);
            }
        }

        // 主キーの列が、決まった1つの値と等しいという条件。
        static bool Fixes(NativeExpression? predicate,string key)=>predicate switch{
            NativeBinaryExpression{Operator:"&&"} both=>Fixes(both.Left,key)||Fixes(both.Right,key),
            NativeBinaryExpression{Operator:"==" or "="} equal=>Is(equal.Left,equal.Right,key)||Is(equal.Right,equal.Left,key),
            _=>false
        };
        static bool Is(NativeExpression column,NativeExpression value,string key)=>
            column is NativeColumnExpression{OuterDepth:0} found&&found.Name==key&&value is NativeConstantExpression or NativeParameterExpression;
    }
}
