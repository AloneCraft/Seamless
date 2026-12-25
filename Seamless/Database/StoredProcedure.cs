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

/// <summary>
/// 文を1つずつ実行し、1つずつ確定する手続きの窓口。取引・TRY・エラーの扱いは、取り込み元の手続きと同じ順に C# の文で書く。
/// この型を2番目の引数に取る手続きは、手続き全体を1つの取引で包まない。
/// </summary>
public interface IProcedureExecution:IProcedureOutput{
    /// <summary>いま処理している CATCH のエラー。CATCH の外では null。</summary>
    SqlProcedureError? Error{get;}
    /// <summary>開いている取引の深さ。</summary>
    int TransactionCount{get;}
    /// <summary>取引の状態。0 は取引なし、1 は確定できる、-1 は取り消ししかできない。</summary>
    short TransactionState{get;}
    /// <summary>データベース内での利用者の名前。</summary>
    string CurrentUser{get;}
    /// <summary>この接続で最後に採番した値。トリガーや、呼んだ手続きの中の採番も含む。</summary>
    decimal? LastIdentity{get;}
    /// <summary>この手続きの中で最後に採番した値。</summary>
    decimal? ScopeIdentity{get;}
    /// <summary>直前の文が扱った行の数。</summary>
    int LastRowCount{get;}
    /// <summary>直前の文のエラー番号。成功していれば 0。</summary>
    int LastErrorNumber{get;}
    /// <summary>RETURN に値を書かないときの戻り値。この手続きで起きた一番重いエラーで決まる。</summary>
    int ReturnStatus{get;}
    /// <summary>時刻の関数が読む、いまの文の状態。1つの文の中では同じ時刻を返す。</summary>
    global::Seamless.Database.SqlServer.Functions.SqlSession Session{get;}
    /// <summary>取り込み元の行番号。エラーの行番号を結果に使う手続きだけが設定する。</summary>
    int Line{set;}
    /// <summary>エラーが起きたら、続きの文へ進まずに取引を取り消すか。</summary>
    bool StopOnError{set;}
    /// <summary>所有者の権限で動く手続きの先頭に書く。機能が有効になるまでは、何もせずに断る。</summary>
    void RunAsOwner();
    /// <summary>この手続きの以降の行数通知を抑える。</summary>
    void SuppressRowCountNotification();
    /// <summary>手続きの間だけ使える作業領域。表変数と一時表が、行とキーを置く。手続きが終わると、ファイルも含めて無くなる。</summary>
    global::Seamless.Execution.ExecutionScope WorkScope{get;}
    /// <summary>行数とエラー番号を、直前の文の結果として記録する。</summary>
    void Complete(int rowCount);
    /// <summary>行数を直前の文の結果として記録し、抑えていなければ行数の通知も出す。作業表へ書いた文の後に呼ぶ。</summary>
    void CompleteWrite(int rowCount);
    /// <summary>作業表が付けた番号を、最後に採番した値として記録する。番号の列が無い作業表へ入れたときは null を記録する。</summary>
    void RecordIdentity(decimal? value);
    /// <summary>番号の列へ、値を自分で書けるようにするか。手続きが終わると、始まる前の状態に戻る。</summary>
    void AllowExplicitIdentity(string schema,string table,bool allow);
    /// <summary>
    /// 表とは別に作った順序の、次の番号。順序の型(byte、short、int、long、decimal)で返す。
    /// 取引を取り消しても戻らない。直前の文の行数と、最後に採番した値は変えない。
    /// </summary>
    object NextValue(string schema,string sequence);
    /// <summary>
    /// 取引が取り消されたら <paramref name="restore"/> を行うように預ける。書き換える前に、いまの状態へ戻す処理を渡す。
    /// 途中の場所まで取り消すときは、その後に預けた分だけを行う。同じ <paramref name="owner"/> が続けて預けた分は、最も古いものだけを使う。取引の外では何もしない。
    /// </summary>
    void RestoreOnRollback(object owner,Action restore);
    /// <summary>行を順に読み、1行ごとに変数へ代入する。行が無ければ変数は変わらない。読んだ行の数を返す。</summary>
    int Assign<TRow>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRow> rows,Action<TRow> assign);
    /// <summary>並べ替えや行数の指定がある結果から、1行ごとに変数へ代入する。</summary>
    int Assign(ResultSet result,Action<object?[]> assign);
    /// <summary>TRY の範囲に入る。</summary>
    IDisposable EnterTry();
    /// <summary>CATCH で扱えるエラーか。中止や権限の拒否は扱えない。</summary>
    bool CanCatch(Exception error);
    /// <summary>CATCH の範囲に入り、エラーの内容を <see cref="Error"/> に出す。</summary>
    IDisposable EnterCatch(Exception error);
    /// <summary>取引を始める。すでに取引があれば深さを1つ増やす。</summary>
    void BeginTransaction();
    /// <summary>取引を確定する。深さが2以上なら1つ減らす。</summary>
    void CommitTransaction();
    /// <summary>取引の全体を取り消す。</summary>
    void RollbackTransaction();
    /// <summary>取引の途中に、戻れる場所を作る。</summary>
    void SaveTransaction(string name);
    /// <summary><see cref="SaveTransaction"/> で作った場所まで取り消す。</summary>
    void RollbackTransaction(string name);
    /// <summary>文字の通知を出す。</summary>
    void Print(string? text);
    /// <summary>番号を指定してエラーを起こす。TRY の外では一括処理を止める。</summary>
    void Throw(int number,string message,int state);
    /// <summary>CATCH で受けたエラーを、もう一度起こす。</summary>
    void Throw();
    /// <summary>重さを指定してエラーを起こす。10 以下は通知だけを出す。</summary>
    void RaiseError(string? message,int severity,int state);
    /// <summary>行を1つの文で挿入する。</summary>
    int Insert(string schema,string table,string[] columns,[global::Seamless.Linq.UnorderedEnumerable]IEnumerable<object?[]> rows);
    /// <summary>条件に一致する行の列を1つの文で更新する。列名には C# のプロパティ名を指定する。値は更新前の行から求める。</summary>
    int UpdateWhere<TRow>(string schema,string table,Func<TRow,bool> predicate,params (string Property,Func<TRow,object?> Value)[] values);
    /// <summary>行を更新しながら、更新前の行を1行ずつ <paramref name="read"/> へ渡す。変数へ値を取り出すのに使う。</summary>
    int UpdateWhere<TRow>(string schema,string table,Func<TRow,bool> predicate,Action<TRow> read,params (string Property,Func<TRow,object?> Value)[] values);
    /// <summary>行を更新しながら、更新した行ごとに1行を <paramref name="output"/> の表へ足す。更新と追加は、両方が成功するか、両方とも行われない。</summary>
    int UpdateWhere<TRow>(string schema,string table,Func<TRow,bool> predicate,Action<TRow>? read,(string Schema,string Table,string[] Columns,Func<TRow,object?[]> Row) output,
        params (string Property,Func<TRow,object?> Value)[] values);
    /// <summary>条件に一致する行を1つの文で削除する。</summary>
    int DeleteWhere<TRow>(string schema,string table,Func<TRow,bool> predicate);
    /// <summary>相手の行と照合しながら、追加・更新・削除を1つの文で行う。</summary>
    MergeTarget<TRow> Merge<TRow>(string schema,string table);
    /// <summary>別の手続きを呼び、戻り値を返す。引数の名前を null にすると、並び順で渡す。</summary>
    int Execute(string schema,string procedure,params (string? Name,object? Value)[] arguments);
    /// <summary>直前の <see cref="Execute"/> で、指定した位置の引数に返された値。</summary>
    T? Output<T>(int argument);
}
