using Seamless.Database.Gateway.Sql;
namespace Seamless.Database.Gateway.Hosting;

public sealed class QueryResult{
    private readonly Lazy<QueryResult>? deferred;
    private readonly IReadOnlyList<ColumnMetadata>? columns;
    private readonly IEnumerable<object?[]>? rows;
    private readonly int affected;
    private readonly string? information;
    private readonly bool suppressRowCountNotification;
    public QueryResult(IReadOnlyList<ColumnMetadata>columns,IEnumerable<object?[]>rows,int rowsAffected){this.columns=columns;this.rows=rows;this.affected=rowsAffected;}
    private QueryResult(Func<QueryResult> execute){this.deferred=new(execute);}
    private QueryResult(string information):this(Array.Empty<ColumnMetadata>(),Array.Empty<object?[]>(),0){this.information=information;}
    public static QueryResult Message(string information){ArgumentNullException.ThrowIfNull(information);return new(information);}
    public static QueryResult Defer(Func<QueryResult> execute)=>new(execute);
    public static QueryResult Empty=>new(Array.Empty<ColumnMetadata>(),Array.Empty<object?[]>(),0);
    public static QueryResult NonQuery(int rowsAffected)=>new(Array.Empty<ColumnMetadata>(),Array.Empty<object?[]>(),rowsAffected);
    internal static QueryResult NonQuery(int rowsAffected,SqlCommandKind statementKind)
        =>new(Array.Empty<ColumnMetadata>(),Array.Empty<object?[]>(),rowsAffected){StatementKind=statementKind};
    internal static QueryResult Failed(Query.SqlQueryException error)=>new([],[],0){StatementError=error};
    public string?Information=>this.deferred is null?this.information:this.deferred.Value.Information;
    public IReadOnlyList<ColumnMetadata>Columns=>this.deferred?.Value.Columns??this.columns!;
    public IEnumerable<object?[]>Rows=>this.deferred?.Value.Rows??this.rows!;
    public int RowsAffected=>this.deferred?.Value.RowsAffected??this.affected;
    internal bool SuppressRowCountNotification{
        get=>this.deferred?.Value.SuppressRowCountNotification??this.suppressRowCountNotification;
        init=>this.suppressRowCountNotification=value;
    }
    internal (int Offset,int Length)[]? GroupByNodes{get;private set;}
    internal QueryResult WithGroupBy((int Offset,int Length)[] nodes){this.GroupByNodes=nodes;return this;}
    internal SqlCommandKind? StatementKind{get;init;}
    internal Query.SqlQueryException? StatementError{get;init;}
    /// <summary>行を読む途中でエラーになった結果。そこまでの行を返し、行数は 0 と知らせる。</summary>
    internal bool IsInterrupted{get;init;}
    /// <summary>行数の知らせを抑えた結果。</summary>
    internal QueryResult WithoutRowCount()=>this.SuppressRowCountNotification||this.Information is not null||this.StatementError is not null?this:new(this.Columns,this.Rows,this.RowsAffected){
        StatementKind=this.StatementKind,GroupByNodes=this.GroupByNodes,SuppressRowCountNotification=true
    };
    internal QueryResult WithRows(IEnumerable<object?[]> rows,int? rowsAffected=null,SqlCommandKind? statementKind=null)=>
        this.Information is not null||this.StatementError is not null?this:new(this.Columns,rows,rowsAffected??this.RowsAffected){
            StatementKind=statementKind??this.StatementKind,
            GroupByNodes=this.GroupByNodes,
            SuppressRowCountNotification=this.SuppressRowCountNotification
        };
}
