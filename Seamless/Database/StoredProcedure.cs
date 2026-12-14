using Seamless.Collections.Tsavorite;
using Seamless.Database.Query;
using Seamless.Execution;
using Tsavorite.core;
namespace Seamless.Database;

/// <summary>呼び出し時に実行済みとなるストアドプロシージャの結果。</summary>
public sealed class StoredProcedure<TResult> {
    internal StoredProcedure(TResult result,string name) {
        this.Result=result;
        this.Name=name;
    }

    public string Name { get; }
    public TResult Result { get; }
}

/// <summary>固定個数の結果セットと SQL の整数終了コードを返すプロシージャの戻り値。</summary>
public readonly record struct ProcedureResult<TResult>(TResult Results,int ReturnStatus);

/// <summary>C# の拡張メソッドを SQL のストアドプロシージャとして公開する。</summary>
[AttributeUsage(AttributeTargets.Method,Inherited=false)]
public sealed class ProcedureAttribute:Attribute;

/// <summary>名前付きの列を持つ型で結果行を返す。</summary>
public sealed record ResultSet<TRow>(IEnumerable<TRow> Rows);

/// <summary>実行時に見出しと型を決める結果セットの列。</summary>
public sealed record ResultColumn(string Name,Type Type,bool IsNullable=false){
    /// <summary>取り込んだ SQL の結果列の型。省略時は CLR の型から求める。</summary>
    public global::Seamless.Database.Query.SqlType? SqlType{get;private init;}

    /// <summary>取り込んだ結果列を、元の SQL 型と生成コードの CLR 型から作る。</summary>
    public static ResultColumn FromSql<T>(string name,bool nullable,string sqlType,int? length,byte? precision,byte? scale,string? collation)=>
        new(name,typeof(T),nullable){SqlType=new(sqlType,typeof(T),length,precision,scale,collation)};
}

/// <summary>実行時に列が決まる結果セット。</summary>
public sealed record ResultSet(IReadOnlyList<ResultColumn> Columns,IEnumerable<object?[]> Rows){
    internal bool SuppressRowCountNotification{get;private init;}

    /// <summary>結果の行を返し、クライアントへの行数通知を抑える。</summary>
    public ResultSet WithoutRowCountNotification()=>this with{SuppressRowCountNotification=true};

    /// <summary>取り込んだ SQL の ORDER BY を、結果列の位置と並び順で保持する。</summary>
    public ResultSet WithSqlOrder(params (int Column,bool Descending)[] order)=>this.WithSqlOrder(this.Columns.Count,order);

    /// <summary>末尾の並べ替え専用列を除き、SQL の結果を元の列数で返す。</summary>
    public ResultSet WithSqlOrder(int resultColumns,params (int Column,bool Descending)[] order){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resultColumns);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(resultColumns,this.Columns.Count);
        var types=new SqlType[order.Length];
        for(var index=0;index<order.Length;index++){
            var column=this.Columns[order[index].Column];
            types[index]=column.SqlType??throw new ArgumentException("ORDER BY の結果列には SQL 型が必要です。",nameof(order));
        }
        var visible=resultColumns==this.Columns.Count?this.Columns:this.Columns.Take(resultColumns).ToArray();
        return this with{
            Columns=visible,
            Rows=new OrderedRows(this.Rows,order.Select(key=>key.Column).ToArray(),new(order.Select(key=>key.Descending).ToArray(),types),resultColumns)
        };
    }

    /// <summary>取り込んだ手続きの SET ROWCOUNT を、この結果セットの行数に適用する。0 は無制限。</summary>
    public ResultSet WithSqlRowCount(int count){
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if(count==0){return this;}
        if(this.Rows is OrderedRows ordered){return this with{Rows=ordered.WithLimit(count)};}
        if(this.Rows is ISqlScopedResultRows scoped){return this with{Rows=new LimitedRows(scoped,count)};}
        return this with{Rows=this.Rows.Take(count)};
    }

    /// <summary>取り込んだ SELECT TOP の行数制限を適用する。TOP (0) は空の結果を返す。</summary>
    public ResultSet WithSqlTop(int count)=>count==0?this with{Rows=Array.Empty<object?[]>()}:this.WithSqlRowCount(count);

    internal IEnumerable<object?[]> ReadRows(ExecutionScope scope)=>ReadInScope(this.Rows,scope);
    private static IEnumerable<object?[]> ReadInScope(IEnumerable<object?[]> rows,ExecutionScope scope)=>
        rows is ISqlScopedResultRows scoped?scoped.Read(scope):rows;

    private sealed class OrderedRows(IEnumerable<object?[]> source,int[] columns,SqlRowComparer comparer,int resultColumns,int limit=0):ISqlScopedResultRows{
        public IEnumerator<object?[]> GetEnumerator()=>this.Read(null).GetEnumerator();
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();

        internal OrderedRows WithLimit(int count)=>new(source,columns,comparer,resultColumns,limit==0?count:Math.Min(limit,count));

        public IEnumerable<object?[]> Read(ExecutionScope? parent){
            using var scope=parent?.CreateChild()??new ExecutionScope();
            var rows=SqlBoundedOperators.SortInScope(scope,ReadInScope(source,scope),row=>columns.Select(column=>row[column]).ToArray(),comparer);
            if(limit>0){rows=rows.Take(limit);}
            foreach(var row in rows){
                yield return row.Length==resultColumns?row:row[..resultColumns];
            }
        }
    }

    private sealed class LimitedRows(ISqlScopedResultRows source,int count):ISqlScopedResultRows{
        public IEnumerable<object?[]> Read(ExecutionScope scope)=>source.Read(scope).Take(count);
        public IEnumerator<object?[]> GetEnumerator()=>source.Take(count).GetEnumerator();
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }
}

internal interface ISqlScopedResultRows:IEnumerable<object?[]>{
    IEnumerable<object?[]> Read(ExecutionScope scope);
}

/// <summary>一回の呼び出しで生成した結果セットを実行順に返す。</summary>
public interface IProcedureOutput{
    void Write<TRow>(ResultSet<TRow> result);
    void Write(ResultSet result);
}

/// <summary>取り込んだ SQL 手続きが参照する CATCH のエラー情報。</summary>
public sealed record SqlProcedureError(int Number,int Severity,int State,string? Procedure,int Line,string Message);

/// <summary>取り込んだ SQL 手続きの PRINT と呼び出し元の CATCH 情報。</summary>
public interface ISqlProcedureOutput{
    SqlProcedureError? Error{get;}
    void Print(string? text);
}

/// <summary>取り込んだ SQL 手続きが TRY と CATCH の有効範囲を呼び出し元と共有する。</summary>
public interface ISqlProcedureControl:ISqlProcedureOutput{
    short TransactionState{get;}
    string CurrentUser{get;}
    /// <summary>この手続きの以降の結果と終了時の行数通知を抑える。</summary>
    void SuppressRowCountNotification();
    IDisposable EnterTry();
    IDisposable EnterCatch(SqlQueryException error,int statementLine);
    void Execute(string schema,string procedure);
}

/// <summary>取り込んだ SQL 手続きの同一データベースへの挿入とセッション内の採番値。</summary>
public interface ISqlProcedureWriter:ISqlProcedureOutput{
    decimal? LastIdentity{get;}
    void Insert(string schema,string table,string[] columns,object?[] values);
}

/// <summary>取り込んだ書き込み手続きの行操作とエラー処理に使う。</summary>
public interface ISqlProcedureWriteControl:ISqlProcedureWriter,ISqlProcedureControl,IProcedureOutput{
    /// <summary>条件に一致する行を一つの文で削除する。</summary>
    int DeleteWhere<TRow>(string schema,string table,Func<TRow,bool> predicate);

    /// <summary>条件に一致する行の列を一つの文で更新する。列名には C# のプロパティ名を指定する。</summary>
    int UpdateWhere<TRow,TValue>(string schema,string table,string property,Func<TRow,bool> predicate,Func<TRow,TValue> value);

    /// <summary>SQL の ROLLBACK TRANSACTION として現在の取引全体を取り消す。</summary>
    void RollbackTransaction();

    /// <summary>ANSI_WARNINGS OFF の代入変換。算術エラー時は ARITHABORT に従う。</summary>
    T? AssignWithAnsiWarningsOff<T>(Func<T?> convert,int errorNumber,int errorState,int statementLine) where T:struct;
}
