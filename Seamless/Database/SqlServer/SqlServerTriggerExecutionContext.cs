using System.Globalization;
using System.Diagnostics.Tracing;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Query;

namespace Seamless.Database.SqlServer;

internal class SqlServerTriggerExecutionContext(int rowsAffected,TriggerActionType operation,
    IReadOnlySet<string>? setColumns,Action rollback):SqlServerTriggerContext{
    private (string Message,byte State)? notice;
    private (string Message,byte State)? error;
    private SqlQueryException? rollbackSignal;
    public override int RowsAffected=>rowsAffected;
    public override int TransactionCount=>1;
    public override bool Updated(string column)=>operation==TriggerActionType.Insert
        ||operation==TriggerActionType.Update&&(setColumns is null||setColumns.Contains(column));
    public override void SetNoCount(){}
    public override int CountDeleted()=>operation==TriggerActionType.Delete?rowsAffected:0;
    public override void MarkRollbackOnly()=>rollback();
    private int sqlSourceLine;
    public override void SetSqlSourceLine(int line)=>this.sqlSourceLine=line;
    public override bool IsCatchable(Exception error){
        if(!base.IsCatchable(error)||ReferenceEquals(error,this.rollbackSignal)){return false;}
        if(this.sqlSourceLine>0&&!error.Data.Contains(SqlServerTriggerProgram.TriggerFailureLine)){
            error.Data[SqlServerTriggerProgram.TriggerFailureLine]=this.sqlSourceLine;
        }
        return true;
    }

    internal void Invoke(Action<SqlServerTriggerContext> body){
        try{body(this);}
        finally{
            if(TriggerEvents.Log.IsEnabled()){TriggerEvents.Log.RanCompiledBody(body.Method.Name);}
        }
        this.Complete();
    }

    public override void Rollback(){
        rollback();
        this.rollbackSignal=new SqlQueryException(this.notice?.Message??"The transaction ended in the trigger. The batch has been aborted.",3609){
            TriggerRollbackNotice=this.notice,TriggerReportedError=this.error
        };
        throw this.rollbackSignal;
    }

    public override void RaiseError(string message,int severity,int state,params object?[] arguments){
        var parts=message.Split("%d",StringSplitOptions.None);
        if(parts.Length!=arguments.Length+1||parts.Any(part=>part.Contains('%'))){
            throw new SqlQueryException("Unsupported trigger message format.",40515);
        }
        message=parts[0]+string.Concat(arguments.Select((value,index)=>
            (value is null?"(null)":Convert.ToString(value,CultureInfo.InvariantCulture))+parts[index+1]));
        if(severity<=10){this.notice=(message,checked((byte)state));}
        else{this.error=(message,checked((byte)state));}
    }

    public override void RaiseAnsiError(string message,int severity,int state,params object?[] arguments)=>
        this.RaiseError(message,severity,state,arguments);

    private void Complete(){
        if(this.error is{} reported){throw new SqlQueryException(reported.Message,50000){TriggerReportedError=reported};}
    }

    public override T ReadLast<T>(Relation[] tables,Func<Row,bool> condition,Func<Row,T> select)=>
        throw new NotSupportedException("This delete trigger cannot read other tables.");

    public override void Update(Relation table,Relation source,Func<Row,bool> condition,Action<Row> write)=>
        throw new NotSupportedException("This delete trigger cannot update other tables.");

    [EventSource(Name="Seamless-Database-SqlServer-Triggers")]
    private sealed class TriggerEvents:EventSource{
        internal static readonly TriggerEvents Log=new();
        [Event(1,Level=EventLevel.Verbose)]
        public void RanCompiledBody(string method)=>this.WriteEvent(1,method);
    }
}
