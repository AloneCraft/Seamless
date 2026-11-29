namespace Seamless.Database.SqlServer;

/// <summary>SQL Server から取り込んだトリガーが使う、書き込み文単位の操作。</summary>
public abstract class SqlServerTriggerContext{
    public sealed record Relation(string Name,string? Schema=null,string? Alias=null);
    public sealed record Assignment(string Column,string Expression,bool Xml=false);

    public abstract class Row{
        public abstract T Get<T>(string column,string? table=null,string? schema=null);
        public abstract void Set<T>(string column,T value);
        public abstract int? XmlExists(string column,string? table,string? schema,string xmlNamespace,params string[] path);
        public abstract void InsertFirstXml(string column,string xmlNamespace,string[] path,string name,string value);
    }

    public abstract int RowsAffected{get;}
    public abstract int TransactionCount{get;}
    public abstract bool Updated(string column);
    public abstract void SetNoCount();
    public abstract void Rollback();
    public abstract void RaiseError(string message,int severity,int state,params object?[] arguments);
    public abstract void RaiseAnsiError(string message,int severity,int state,params object?[] arguments);
    public abstract T ReadLast<T>(Relation[] tables,global::System.Func<Row,bool> condition,global::System.Func<Row,T> select);
    public abstract void Update(Relation table,Relation source,global::System.Func<Row,bool> condition,global::System.Action<Row> write);
    public virtual int CountDeleted()=>throw new NotSupportedException();
    public virtual DateTime? ReadDate(string schema,string routine)=>throw new NotSupportedException();
    public virtual void InsertSelect(Relation table,string[] columns,string[] values,string from,string? where)=>throw new NotSupportedException();
    /// <summary>取り込みトリガーの SELECT に、参照するローカル変数を実行時パラメーターとして渡す。</summary>
    public virtual void InsertSelect(Relation table,string[] columns,string[] values,string from,string? where,
        params (string Name,string SqlType,object? Value)[] variables){
        if(variables.Length!=0){throw new NotSupportedException();}
        this.InsertSelect(table,columns,values,from,where);
    }
    public virtual void UpdateSelect(Relation table,Assignment[] assignments,string? from,string where,params (string Name,DateTime? Value)[] dates)=>throw new NotSupportedException();
    public virtual void ReportError(string schema,string procedure,Exception error)=>throw new NotSupportedException();
    public virtual void MarkRollbackOnly()=>throw new NotSupportedException();
    /// <summary>生成された取り込みトリガーが、エラー報告に使う元の SQL 文の行を記録する。</summary>
    public virtual void SetSqlSourceLine(int line){}
    public virtual bool IsCatchable(Exception error)=>error is not OperationCanceledException;
}
