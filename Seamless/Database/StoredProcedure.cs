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
public readonly record struct ProcedureResult<TResult>(TResult Results,int ReturnStatus):IProcedureResult{
    object? IProcedureResult.Results=>this.Results;
}

/// <summary>結果の型を知らない所で <see cref="ProcedureResult{TResult}"/> を読む。</summary>
internal interface IProcedureResult{
    object? Results{get;}
    int ReturnStatus{get;}
}

/// <summary>行の型を知らない所で <see cref="ResultSet{TRow}"/> を書き出す。</summary>
internal interface ITypedResultSet{
    void WriteTo(IProcedureOutput output);
}

/// <summary>C# の拡張メソッドを SQL のストアドプロシージャとして公開する。</summary>
[AttributeUsage(AttributeTargets.Method,Inherited=false)]
public sealed class ProcedureAttribute:Attribute;

/// <summary>
/// 結果の行を、その型のまま返す。列の名前は、行の型のプロパティか、<see cref="ResultSet.Of"/> に渡した列で決まる。
/// </summary>
public sealed record ResultSet<TRow>(IEnumerable<TRow> Rows):ITypedResultSet{
    void ITypedResultSet.WriteTo(IProcedureOutput output)=>output.Write(this);
    /// <summary>行が値の組か1つの値のときの、列の名前と型。名前付きのプロパティを持つ行では null。</summary>
    public IReadOnlyList<ResultColumn>? Columns{get;internal init;}
    internal bool SuppressRowCountNotification{get;init;}

    /// <summary>結果の行を返し、クライアントへの行数通知を抑える。</summary>
    public ResultSet<TRow> WithoutRowCountNotification()=>this with{SuppressRowCountNotification=true};

    /// <summary>取り込んだ SQL の ORDER BY を、列の位置と並び順で保持する。</summary>
    public ResultSet<TRow> WithSqlOrder(params (int Column,bool Descending)[] order){
        var columns=this.Described;
        var types=new SqlType[order.Length];
        for(var index=0;index<order.Length;index++){
            types[index]=columns[order[index].Column].SqlType??throw new ArgumentException("ORDER BY の結果列には SQL 型が必要です。",nameof(order));
        }
        return this with{Rows=new OrderedRows(this.Rows,Array.ConvertAll(order,static key=>key.Column),new(Array.ConvertAll(order,static key=>key.Descending),types))};
    }

    /// <summary>並べ替えてから、先頭の列だけを結果に残す。後ろの列は、並べ替えだけに使う。</summary>
    /// <param name="shown">1行から、結果に残す先頭の列を、同じ順に取り出す。</param>
    public ResultSet<TResult> WithSqlOrder<TResult>(Func<TRow,TResult> shown,params (int Column,bool Descending)[] order){
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(RowValues<TResult>.Count,this.Described.Count,nameof(shown));
        var ordered=this.WithSqlOrder(order);
        return new(new ShownRows<TResult>((ISqlScopedRows<TRow>)ordered.Rows,shown)){
            Columns=[..this.Described.Take(RowValues<TResult>.Count)],SuppressRowCountNotification=this.SuppressRowCountNotification
        };
    }

    /// <summary>取り込んだ手続きの SET ROWCOUNT を、この結果セットの行数に適用する。0 は無制限。</summary>
    public ResultSet<TRow> WithSqlRowCount(int count){
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if(count==0){return this;}
        return this with{Rows=this.Rows is ISqlScopedRows<TRow> scoped?new LimitedRows(scoped,count):this.Rows.Take(count)};
    }

    /// <summary>取り込んだ SELECT TOP の行数制限を適用する。TOP (0) は空の結果を返す。</summary>
    public ResultSet<TRow> WithSqlTop(int count)=>count==0?this with{Rows=[]}:this.WithSqlRowCount(count);

    private IReadOnlyList<ResultColumn> Described=>this.Columns??throw new InvalidOperationException("並べ替えには、ResultSet.Of で列を付けた結果が必要です。");

    /// <summary>行を、呼び出し側の作業領域で読む。</summary>
    internal IEnumerable<TRow> ReadRows(ExecutionScope scope)=>this.Rows is ISqlScopedRows<TRow> scoped?scoped.Read(scope):this.Rows;
    /// <summary>行を、列の順の値にして読む。</summary>
    internal IEnumerable<object?[]> ReadValues(ExecutionScope scope)=>ReadValues(this.Rows,scope);
    private static IEnumerable<object?[]> ReadValues(IEnumerable<TRow> rows,ExecutionScope scope)=>rows is ISqlScopedRows<TRow> scoped?scoped.ReadValues(scope):rows.Select(RowValues<TRow>.Read);

    private sealed class OrderedRows(IEnumerable<TRow> source,int[] columns,SqlRowComparer comparer):ISqlScopedRows<TRow>{
        public IEnumerator<TRow> GetEnumerator()=>this.Values(null).Select(RowValues<TRow>.Create).GetEnumerator();
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
        public IEnumerable<TRow> Read(ExecutionScope scope)=>this.Values(scope).Select(RowValues<TRow>.Create);
        public IEnumerable<object?[]> ReadValues(ExecutionScope scope)=>this.Values(scope);

        // 作業領域に入りきらない行は、SQL の値の並びとしてディスクへ書き出す。どの列の型でも書き出せる。
        private IEnumerable<object?[]> Values(ExecutionScope? parent){
            using var scope=parent?.CreateChild()??new ExecutionScope();
            foreach(var row in SqlBoundedOperators.SortInScope(scope,ResultSet<TRow>.ReadValues(source,scope),row=>Array.ConvertAll(columns,column=>row[column]),comparer)){yield return row;}
        }
    }

    private sealed class ShownRows<TResult>(ISqlScopedRows<TRow> source,Func<TRow,TResult> shown):ISqlScopedRows<TResult>{
        public IEnumerable<TResult> Read(ExecutionScope scope)=>source.Read(scope).Select(shown);
        public IEnumerator<TResult> GetEnumerator()=>source.Select(shown).GetEnumerator();
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }

    private sealed class LimitedRows(ISqlScopedRows<TRow> source,int count):ISqlScopedRows<TRow>{
        public IEnumerable<TRow> Read(ExecutionScope scope)=>source.Read(scope).Take(count);
        public IEnumerable<object?[]> ReadValues(ExecutionScope scope)=>source.ReadValues(scope).Take(count);
        public IEnumerator<TRow> GetEnumerator()=>source.Take(count).GetEnumerator();
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }
}

/// <summary>実行時に見出しと型を決める結果セットの列。</summary>
public sealed record ResultColumn(string Name,Type Type,bool IsNullable=false){
    /// <summary>取り込んだ SQL の結果列の型。省略時は CLR の型から求める。</summary>
    public global::Seamless.Database.Query.SqlType? SqlType{get;private init;}

    /// <summary>取り込んだ結果列を、元の SQL 型と生成コードの CLR 型から作る。</summary>
    public static ResultColumn FromSql<T>(string name,bool nullable,string sqlType,int? length,byte? precision,byte? scale,string? collation)=>
        new(name,typeof(T),nullable){SqlType=new(sqlType,typeof(T),length,precision,scale,collation)};
}

/// <summary>実行時に列が決まる結果セット。列の数と型を書いた時に決められないので、行は値の並びで持つ。決められるなら <see cref="Of"/> を使う。</summary>
public sealed record ResultSet(IReadOnlyList<ResultColumn> Columns,IEnumerable<object?[]> Rows){
    /// <summary>行の型を残したまま、列の名前と型を付ける。行は、列が2つ以上なら値の組、1つならその値そのもの。</summary>
    public static ResultSet<TRow> Of<TRow>(IReadOnlyList<ResultColumn> columns,[global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRow> rows){
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        if(columns.Count!=RowValues<TRow>.Count){throw new ArgumentException($"列が {columns.Count} 個、行の値が {RowValues<TRow>.Count} 個です。",nameof(columns));}
        return new(rows){Columns=columns};
    }
}

/// <summary>読むときに作業領域が要る行。</summary>
internal interface ISqlScopedRows<TRow>:IEnumerable<TRow>{
    IEnumerable<TRow> Read(ExecutionScope scope);
    IEnumerable<object?[]> ReadValues(ExecutionScope scope)=>this.Read(scope).Select(RowValues<TRow>.Read);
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
    /// 表の行を全部消し、番号の列を最初の値から始め直す。トリガーは動かない。行数は 0 になり、知らせない。取引を取り消すと、行も番号も戻る。
    /// ほかの表の外部キーが指している表には使えない。
    /// </summary>
    void Truncate(string schema,string table);
    /// <summary>
    /// 表とは別に作った順序の、次の番号。<typeparamref name="T"/> には順序の型(byte、short、int、long、decimal)を書く。型が違えば例外になる。
    /// 取引を取り消しても戻らない。直前の文の行数と、最後に採番した値は変えない。
    /// </summary>
    T NextValue<T>(string schema,string sequence) where T:struct;
    /// <summary>
    /// 取引が取り消されたら <paramref name="restore"/> を行うように預ける。書き換える前に、いまの状態へ戻す処理を渡す。
    /// 途中の場所まで取り消すときは、その後に預けた分だけを行う。同じ <paramref name="owner"/> が続けて預けた分は、最も古いものだけを使う。取引の外では何もしない。
    /// </summary>
    void RestoreOnRollback(object owner,Action restore);
    /// <summary>行を順に読み、1行ごとに変数へ代入する。行が無ければ変数は変わらない。読んだ行の数を返す。</summary>
    int Assign<TRow>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRow> rows,Action<TRow> assign);
    /// <summary>並べ替えや行数の指定がある結果から、1行ごとに変数へ代入する。</summary>
    int Assign<TRow>(ResultSet<TRow> result,Action<TRow> assign);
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
    /// <summary>行を1つの文で挿入する。行は、列が2つ以上なら値の組、1つならその値そのもの、既定値だけの行なら <see cref="ValueTuple"/>。</summary>
    int Insert<TValues>(string schema,string table,string[] columns,[global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TValues> rows);
    /// <summary>条件に一致する行の列を1つの文で更新する。列名には C# のプロパティ名を指定する。値は更新前の行から求める。</summary>
    int UpdateWhere<TRow>(string schema,string table,Func<TRow,bool> predicate,params (string Property,Func<TRow,object?> Value)[] values);
    /// <summary>行を更新しながら、更新前の行を1行ずつ <paramref name="read"/> へ渡す。変数へ値を取り出すのに使う。</summary>
    int UpdateWhere<TRow>(string schema,string table,Func<TRow,bool> predicate,Action<TRow> read,params (string Property,Func<TRow,object?> Value)[] values);
    /// <summary>行を更新しながら、更新した行ごとに1行を <paramref name="output"/> の表へ足す。更新と追加は、両方が成功するか、両方とも行われない。</summary>
    int UpdateWhere<TRow,TValues>(string schema,string table,Func<TRow,bool> predicate,Action<TRow>? read,(string Schema,string Table,string[] Columns,Func<TRow,TValues> Row) output,
        params (string Property,Func<TRow,object?> Value)[] values);
    /// <summary>条件に一致する行を1つの文で削除する。</summary>
    int DeleteWhere<TRow>(string schema,string table,Func<TRow,bool> predicate);
    /// <summary>相手の行と照合しながら、追加・更新・削除を1つの文で行う。</summary>
    MergeTarget<TRow> Merge<TRow>(string schema,string table);
    /// <summary>別の手続きを呼び、戻り値を返す。引数の名前を null にすると、並び順で渡す。</summary>
    int Execute(string schema,string procedure,params (string? Name,object? Value)[] arguments);
    /// <summary>直前の <see cref="Execute"/> で、指定した位置の引数に返された値。</summary>
    T? Output<T>(int argument);
    /// <summary>直前の <see cref="Execute"/> で返された値を、桁の決まった decimal の変数で受ける。</summary>
    T? Output<T>(int argument,byte precision,byte scale);
}
