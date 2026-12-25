using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

// PostgreSQL から取り込んだ関数と手続きを、元と同じ文の流れの PL/pgSQL に戻す。
internal sealed partial class PostgreSqlWriter{
    private bool isFlow;
    // RETURN の値の型と、RETURN QUERY の列の型。
    private SqlTypeDescriptor? returns;
    private SqlTypeDescriptor[] returnedRow=[];

    private NativePlpgsql? Program(NativePlpgsql? program)=>program is not null&&(program.IsOnlyForm||this.fromPostgreSql!=false)?program:null;
    private IReadOnlyList<string> Procedure(NativeQueryDefinition definition,string name,NativePlpgsql program){
        this.procedure=definition.Schema+"."+definition.Name;
        this.WriteFlow(definition.Parameters,program,null,[]);
        this.Shape=new(null,false,true,false,false);
        return ["CREATE PROCEDURE "+name+"("+this.ParameterList(definition.Parameters,[])+") LANGUAGE plpgsql AS "+this.Body()];
    }
    private string RowFunction(NativeQueryDefinition definition,NativePlpgsql program){
        var columns=(program.Columns??throw new NotSupportedException("結果の列が分からないため、PostgreSQL の形で書けません。 "+definition.Name)).Select(column=>(column.Name,Type:source.Settle(NativeTypeSource.Parse(column.SqlType)))).ToArray();
        this.WriteFlow(definition.Parameters,program,null,[..columns.Select(static column=>column.Type)]);
        var row=columns.Select(static column=>(column.Name,Type(column.Type))).ToArray();
        return "CREATE FUNCTION "+this.Relation(definition.Schema,definition.Name)+"("+this.ParameterList(definition.Parameters,row)+") RETURNS TABLE("+this.ColumnTypes(row)+") LANGUAGE plpgsql AS "+this.Body();
    }
    private void WriteFlow(ImmutableArray<NativeParameter> inputs,NativePlpgsql program,SqlTypeDescriptor? result,SqlTypeDescriptor[] row){
        this.isFlow=true;
        (this.returns,this.returnedRow)=(result,row);
        this.BeginBody(inputs);
        this.BeginNumbers(program.Statements);
        foreach(var variable in program.Variables){this.Declare(this.Variable(variable.Name,source.Settle(NativeTypeSource.Parse(variable.SqlType)))+" "+Type(this.types.Variables[variable.Name])+";");}
        this.indent=0;
        this.Statements(program.Statements);
        this.indent=1;
        this.EndNumbers();
    }
    private string Variable(string name,SqlTypeDescriptor type){
        this.types.Variables[name]=type;
        return this.parameters[name]=Variable(name);
    }
    /// <summary>行を読む SELECT。列の名前は v1 からの番号で、row があれば、その変数の列として読めるようにする。</summary>
    private string Read(NativeProcedureRows rows,string? row){
        this.types.Rows(rows.Source,rows.Items);
        var kinds=rows.Items.Select(this.types.Get).ToArray();
        var text=Named(this.Lines(rows,kinds,(expression,value,_)=>this.Item(expression,value)),kinds.Length);
        if(row is not null){
            this.Declare(Variable(row)+" record;");
            for(var index=0;index<kinds.Length;index++){
                var name=FormattableString.Invariant($"{row}.{index+1}");
                this.types.Variables[name]=SqlTypeRules.IsNull(kinds[index])?SqlTypeRules.Int:kinds[index];
                this.parameters[name]=Variable(row)+FormattableString.Invariant($".v{index+1}");
            }
        }
        return text;
    }
    private string Bound(NativeExpression value){
        _=this.types.Of(value);
        return this.ConvertTo(value,null,SqlTypeRules.Int);
    }
    private string Message(NativeExpression value){
        _=this.types.Of(value);
        return this.ConvertTo(value,null,SqlTypeRules.NVarChar(-1,null));
    }
    private bool Flowing(NativeScalarStatement statement,out Action? counts){
        counts=null;
        switch(statement){
            case NativePlpgsqlRead read:{
                var text=this.Read(read.Rows,read.Row);
                this.Line("SELECT * INTO "+(read.IsStrict?"STRICT ":"")+Variable(read.Row)+text["SELECT *".Length..]+";");
                counts=this.AfterWrite();
                if(!read.Assignments.IsEmpty){
                    this.Line("IF FOUND THEN");
                    this.Statements(read.Assignments);
                    this.Line("END IF;");
                }
                return true;
            }
            case NativePlpgsqlPerform perform:
                this.Line("PERFORM"+this.Read(perform.Rows,null)["SELECT".Length..]+";");
                counts=this.AfterWrite();
                return true;
            case NativePlpgsqlReturnRows added:
                if(added.Rows.Items.Length!=this.returnedRow.Length){throw new NotSupportedException("足す行の列の数が、結果の列と合いません。");}
                this.Line("RETURN QUERY "+this.Lines(added.Rows,this.returnedRow,this.Returned)+";");
                counts=this.AfterWrite();
                return true;
            case NativePlpgsqlCount count:
                this.Line(this.Parameter(count.Target)+":="+this.ReadRowCount()+(count.IsAny?">0":"")+";");
                return true;
            case NativePlpgsqlForRows loop:
                this.Line("FOR "+Variable(loop.Row)+" IN "+this.Read(loop.Rows,loop.Row)+" LOOP");
                this.Statements(loop.Body);
                this.Line("END LOOP;");
                return true;
            case NativePlpgsqlForRange loop:{
                var (from,to,step)=(this.Bound(loop.From),this.Bound(loop.To),this.Bound(loop.Step));
                this.Line("FOR "+this.Variable(loop.Variable,SqlTypeRules.Int)+" IN "+(loop.IsReverse?"REVERSE ":"")+from+".."+to+(loop.Step is NativeConstantExpression{Value:1}?"":" BY "+step)+" LOOP");
                this.Statements(loop.Body);
                this.Line("END LOOP;");
                return true;
            }
            case NativePlpgsqlLabel label:
                this.Line("<<"+Variable(label.Name)+">>");
                this.Line("BEGIN");
                this.Statements(label.Body);
                this.Line("END;");
                return true;
            case NativePlpgsqlLeave leave:this.Line("EXIT "+Variable(leave.Name)+";");return true;
            case NativePlpgsqlReturn{Value:null}:this.Line("RETURN;");return true;
            case NativePlpgsqlReturn{Value:{} value}:{
                var type=this.returns??throw new NotSupportedException("値を返さない本体に、値のある RETURN があります。");
                _=this.types.Of(value);
                this.Line("RETURN "+Exact(this.ConvertTo(value,null,type),type)+";");
                return true;
            }
            case NativePlpgsqlTry guarded:
                this.Line("BEGIN");
                this.Statements(guarded.Body);
                for(var index=0;index<guarded.Handlers.Length;index++){
                    var handler=guarded.Handlers[index];
                    this.Line((index==0?"EXCEPTION ":"")+"WHEN "+(handler.Conditions.IsEmpty?"OTHERS":string.Join(" OR ",handler.Conditions))+" THEN");
                    this.Statements(handler.Body);
                }
                this.Line("END;");
                return true;
            case NativePlpgsqlRaise{Message:null}:this.Line("RAISE;");return true;
            case NativePlpgsqlRaise{Message:{} message} error:
                this.Line("RAISE EXCEPTION USING "+(error.Condition is{} condition?"ERRCODE='"+condition+"',":"")+"MESSAGE=COALESCE("+this.Message(message)+",'');");
                return true;
            case NativePlpgsqlNotice notice:this.Line("RAISE NOTICE '%',"+this.Message(notice.Message)+";");return true;
            case NativePlpgsqlEndTransaction end:this.Line(end.IsCommit?"COMMIT;":"ROLLBACK;");return true;
            default:return false;
        }
    }
}
