using Seamless.Collections.Tsavorite;
using Tsavorite.core;
namespace Seamless.Database;

/// <summary>
/// ビュー・関数を名前で呼ぶための入口。DB生成器が、生成される <c>IReader</c> への拡張メンバー(ビューはプロパティ、関数はメソッド)ごとに作る。
/// </summary>
/// <remarks>
/// 利用者のコードはビュー・関数を拡張メンバーとして直接呼び、FLinq が呼び出し側へ展開する。
/// この入口は、名前と引数を実行時に受け取る Manager・Gateway のためだけにある。
/// 呼ぶたびに読み込み専用の入口(<c>BeginRead</c>)を開き、結果を読み終えて <see cref="DatabaseQueryResult.Dispose"/> するまで開いたままにする。
/// </remarks>
public sealed class DatabaseQuery{
    private readonly Func<DatabaseContainer,object?[],DatabaseQueryResult> execute;

    public DatabaseQuery(string name,global::Seamless.Database.System.DatabaseObjectKind kind,Type resultType,DatabaseQueryParameter[] parameters,
        Func<DatabaseContainer,object?[],DatabaseQueryResult> execute){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);ArgumentNullException.ThrowIfNull(resultType);
        ArgumentNullException.ThrowIfNull(parameters);ArgumentNullException.ThrowIfNull(execute);
        if(kind is not(global::Seamless.Database.System.DatabaseObjectKind.View or global::Seamless.Database.System.DatabaseObjectKind.TableFunction or global::Seamless.Database.System.DatabaseObjectKind.ScalarFunction or global::Seamless.Database.System.DatabaseObjectKind.Property)){
            throw new ArgumentOutOfRangeException(nameof(kind),kind,"A query is a view, a function or a property.");
        }
        if((kind is global::Seamless.Database.System.DatabaseObjectKind.View or global::Seamless.Database.System.DatabaseObjectKind.Property)&&parameters.Length!=0){throw new ArgumentException("A view or property has no parameters.",nameof(parameters));}
        this.Name=name;this.Kind=kind;this.ResultType=resultType;this.Parameters=parameters;this.execute=execute;
    }

    private readonly Func<DatabaseContainer,global::Seamless.Transactions.TransactionScope?,global::System.Collections.IEnumerable>? readInSql;

    /// <summary>生成されたビューに、SQL セッションが所有する読み取りコンテキストから呼ぶ入口を設定する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public DatabaseQuery(string name,global::Seamless.Database.System.DatabaseObjectKind kind,Type resultType,DatabaseQueryParameter[] parameters,
        Func<DatabaseContainer,object?[],DatabaseQueryResult> execute,
        Func<DatabaseContainer,global::Seamless.Transactions.TransactionScope?,global::System.Collections.IEnumerable> readInSql)
        :this(name,kind,resultType,parameters,execute,readInSql,null,null){}

    /// <summary>生成されたビューの実行入口と、同じビルドに含まれるC#実装を登録する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public DatabaseQuery(string name,global::Seamless.Database.System.DatabaseObjectKind kind,Type resultType,DatabaseQueryParameter[] parameters,
        Func<DatabaseContainer,object?[],DatabaseQueryResult> execute,
        Func<DatabaseContainer,global::Seamless.Transactions.TransactionScope?,global::System.Collections.IEnumerable> readInSql,
        string? originalCSharp,string? optimizedCSharp)
        :this(name,kind,resultType,parameters,execute){
        ArgumentNullException.ThrowIfNull(readInSql);
        if(kind!=global::Seamless.Database.System.DatabaseObjectKind.View){throw new ArgumentException("Only views support SQL session reads.",nameof(kind));}
        this.readInSql=readInSql;
        this.OriginalCSharp=originalCSharp;
        this.OptimizedCSharp=optimizedCSharp;
    }

    internal string? OriginalCSharp{get;}
    internal string? OptimizedCSharp{get;}
    internal bool SupportsSqlRead=>this.readInSql is not null;
    internal global::System.Collections.IEnumerable ReadInSql(DatabaseContainer database,global::Seamless.Transactions.TransactionScope? scope)=>
        global::Seamless.Database.SqlServer.Functions.SqlProjection.ReadSqlRows(this.readInSql!(database,scope));

    /// <summary>目録(<c>DatabaseObjects</c>)と同じ名前。スキーマに属するものは「スキーマ.名前」。</summary>
    public string Name{get;}
    public global::Seamless.Database.System.DatabaseObjectKind Kind{get;}
    /// <summary>ビュー・テーブル関数は行型、スカラー関数は戻り値の型。</summary>
    public Type ResultType{get;}
    public IReadOnlyList<DatabaseQueryParameter> Parameters{get;}

    /// <summary>結果を JSON へ書く、生成した処理。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public QueryValues? Values{get;init;}

    /// <summary>生成された段階比較用の読み取り口を一度だけ開く。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public Func<DatabaseContainer,CancellationToken,DatabaseQueryStageSession>? OpenStageSession{get;init;}

    /// <summary>検証済み下書きの読み取り口を段階別実行に使用する。読み取り口の寿命はその呼び出し元が管理する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public Func<object,DatabaseQueryStageSession>? BindProjectedStages{get;init;}

    /// <summary>生成済み計画の演算 ID と校正可能な結合箇所。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public Func<(int OperatorId,string Site)[]>? GetCalibrationSites{get;init;}

    /// <summary>読み込み専用の入口を開いて呼ぶ。引数は <see cref="Parameters"/> の型の値で、数と順を合わせる。</summary>
    public DatabaseQueryResult Execute(DatabaseContainer database,params object?[] arguments){
        ArgumentNullException.ThrowIfNull(database);ArgumentNullException.ThrowIfNull(arguments);
        if(arguments.Length!=this.Parameters.Count){throw new ArgumentException($"'{this.Name}' takes {this.Parameters.Count} argument(s).",nameof(arguments));}
        return this.execute(database,arguments);
    }
}

public sealed record DatabaseQueryParameter(string Name,Type Type){
    /// <summary>JSON の引数を読む、生成した処理。無いときは、名前だけが分かる型(関係言語の引数など)。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public Func<global::System.Text.Json.JsonElement,object?>? Read{get;init;}
    /// <summary>名前と型で比べる。読む処理は、引数の意味に入らない。</summary>
    public bool Equals(DatabaseQueryParameter? other)=>other is not null&&this.Name==other.Name&&this.Type==other.Type;
    public override int GetHashCode()=>HashCode.Combine(this.Name,this.Type);
}

/// <summary>一回の段階比較で読み取り時点を保持する。各結果の列挙は破棄前に完了する。</summary>
[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
public sealed class DatabaseQueryStageSession(IDisposable? reader,Func<object?[],object?> original,Func<object?[],object?> final):IDisposable{
    private IDisposable? reader=reader;
    private int disposed;
    public Func<object?>? ExecuteLogical{get;init;}
    public Func<object?>? ExecutePipeline{get;init;}
    public Func<object?[],object?>? ExecuteLogicalWithArguments{get;init;}
    public Func<object?[],object?>? ExecutePipelineWithArguments{get;init;}
    public string? OptimizationTraceJson{get;init;}
    public Func<object?[],object?>? MeasureOriginal{get;init;}
    public Func<object?[],object?>? MeasureLogical{get;init;}
    public Func<object?[],object?>? MeasurePipeline{get;init;}
    public Func<object?[],object?>? MeasureFinal{get;init;}

    public object? ExecuteOriginal(object?[] arguments){
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed)!=0,this);
        return original(arguments);
    }

    public object? ExecuteFinal(object?[] arguments){
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed)!=0,this);
        return final(arguments);
    }

    public void Dispose(){
        if(Interlocked.Exchange(ref this.disposed,1)==0){Interlocked.Exchange(ref this.reader,null)?.Dispose();}
    }
}

/// <summary>ビュー・関数の結果と、それを読むために開いた読み込み専用の入口。</summary>
/// <remarks>ビュー・テーブル関数の <see cref="Value"/> は列挙できる集合で、列挙は入口を閉じる前に終える。</remarks>
public sealed class DatabaseQueryResult(IDisposable reader,object? value):IDisposable{
    private IDisposable? reader=reader;
    public object? Value{get;}=value;
    public void Dispose(){global::System.Threading.Interlocked.Exchange(ref this.reader,null)?.Dispose();}
}
