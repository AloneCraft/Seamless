using Seamless.Execution;
using Seamless.Linq;
namespace Seamless.Database.Query;
/// <summary>SQL上の実名。識別子のC#向け変換は行わない。</summary>
public sealed record SqlObjectName(string Database,string Schema,string Name);
/// <summary>スキーマを書かない名前をどの置き場から探すか。作る表や関数の置き場もこれで決まる。</summary>
public enum SqlSchemaResolution{
    /// <summary>SQL Server と同じ。dbo を先に探し、無ければ根(スキーマ名が空の置き場)を探す。作るときは dbo。</summary>
    SqlServer,
    /// <summary>根だけを探す。作るときも根。dbo へは dbo. と書いたときだけ届く。</summary>
    RootOnly
}
public static class SqlSchemaResolutionRules{
    /// <summary>スキーマを書かずに作るときの置き場。</summary>
    public static string CreateSchema(this SqlSchemaResolution resolution)=>resolution==SqlSchemaResolution.SqlServer?"dbo":"";
    /// <summary>スキーマを書かない名前を探す置き場の順。</summary>
    public static IReadOnlyList<string> LookupSchemas(this SqlSchemaResolution resolution)=>resolution==SqlSchemaResolution.SqlServer?["dbo",""]:[""];
    /// <summary>書かれたスキーマがあればそれだけ、無ければ探す順に、最初に見つかった置き場の名前を返す。どこにも無ければ作るときの置き場の名前を返す。</summary>
    public static T? Find<T>(this SqlSchemaResolution resolution,SqlObjectName name,bool schemaWritten,Func<SqlObjectName,T?> find,out SqlObjectName resolved) where T:class{
        if(schemaWritten){resolved=name;return find(name);}
        foreach(var schema in resolution.LookupSchemas()){var candidate=name with{Schema=schema};var found=find(candidate);if(found is not null){resolved=candidate;return found;}}
        resolved=name with{Schema=resolution.CreateSchema()};return null;
    }
}
/// <summary>SQL型と元の列順/照合順序を保持する。</summary>
public sealed record SqlType(string Name,Type ClrType,int? Length=null,byte? Precision=null,byte? Scale=null,string? Collation=null){
    internal bool IsUntypedNull{get;init;}
    internal byte?LiteralPrecision{get;init;}
    internal SqlCollationCoercibility Coercibility{get;init;}
    public static SqlType Int{get;}=new("int",typeof(int));
    public static SqlType BigInt{get;}=new("bigint",typeof(long));
    public static SqlType Bit{get;}=new("bit",typeof(bool));
    public static SqlType String{get;}=new("nvarchar",typeof(string),-1);
    public static SqlType Decimal{get;}=new("decimal",typeof(decimal),null,38,6);
}
internal enum SqlCollationCoercibility{Implicit,CoercibleDefault}
public sealed record SqlColumn(string Name,SqlType Type,bool IsNullable,SqlObjectName? Source=null,int Ordinal=0){
    internal bool IsSqlUnsupported{get;init;}
    /// <summary>浮動値の全生成経路が計算と確認できる場合だけtrue。直接値や不明な経路はfalse。</summary>
    public bool IsComputedFloatingPoint{get;init;}
}
/// <summary>
/// 表または定義から実行するビュー。ビューにRowsを指定する必要はない。
/// Rowsは毎回独立した走査を返し、列順に対応する所有配列とSQL NULLを表すnullを返す。
/// カタログ世代中はスキーマと定義を固定し、読取の一貫性は供給元が保証する。
/// </summary>
public sealed record SqlTable(SqlObjectName Name,IReadOnlyList<SqlColumn> Columns,Func<CancellationToken,IEnumerable<object?[]>>? Rows=null,string? ViewDefinition=null){
    internal Func<int,SqlEqualityIndex?>? FindEqualityIndex{get;init;}
    internal IReadOnlyList<SqlCompositeEqualityIndex> CompositeEqualityIndexes{get;init;}=[];
    internal Func<long?>? ReadKnownRowCount{get;init;}
    internal 整数グループ集計ストア条件? グループ集計のストア条件{get;init;}
    internal Func<整数存在判定校正,bool>? 存在判定のストア条件と一致するか{get;init;}
    internal Func<DB校正設定?>? DB校正設定を読む{get;init;}
    internal Func<IReadOnlySet<int>,ExecutionScope,IEnumerable<object?[]>>? ProjectedRows{get;init;}
    internal Action<SqlColumn>? ObserveColumnBinding{get;init;}
    internal Func<ExecutionScope,IEnumerable<object?[]>>? NativeViewRows{get;init;}
}
internal sealed record SqlEqualityIndex(string Collation,Func<string,CancellationToken,IEnumerable<object?[]>> Read);
internal sealed record SqlCompositeEqualityIndex(int[] Ordinals,string?[] Collations,Func<object?[],CancellationToken,IEnumerable<object?[]>> Read);
internal interface IKnownSnapshotRowCount{
    long? ReadKnownRowCount();
    bool 存在判定のストア条件と一致するか(整数存在判定校正 校正);
}
public sealed record SqlRoutine(SqlObjectName Name,string? Definition,SqlNativeRoutine? Native=null);
public enum SqlDefinitionKind{View,ScalarFunction}
/// <summary>生成済みスカラー関数の型契約と、世代に固定された呼出し先。</summary>
public sealed record SqlNativeRoutine(IReadOnlyList<SqlParameter> Parameters,SqlType ReturnType,bool IsNullable,Func<IReadOnlyList<object?>,object?> Invoke);
internal sealed record SqlNativeTableRoutine(IReadOnlyList<SqlParameter> Parameters,IReadOnlyList<SqlColumn> Columns,
    Func<IReadOnlyList<object?>,ExecutionScope,IEnumerable<object?[]>> Invoke){
    internal Func<IReadOnlyList<object?>,ExecutionScope,bool>? HasRows{get;init;}
}
public interface ISqlCatalog{
    long Generation{get;}
    long GetGeneration(string database)=>this.Generation;
    bool CanCachePlans=>true;
    IDisposable? AcquireRead(IReadOnlyCollection<string> databases,CancellationToken cancellationToken=default)=>null;
    void TrackPlan(SqlQueryPlan plan){}
    /// <summary>スキーマを書かない名前の探し方。既定は SQL Server と同じ。</summary>
    SqlSchemaResolution SchemaResolution=>SqlSchemaResolution.SqlServer;
    SqlTable? FindTable(SqlObjectName name);
    SqlRoutine? FindRoutine(SqlObjectName name)=>null;
    internal SqlNativeTableRoutine? FindTableRoutine(SqlObjectName name)=>null;
    IDisposable? EnterDefinition(SqlObjectName name,SqlDefinitionKind kind)=>null;
    string? GetDatabaseCollation(string database)=>null;
}
public sealed record SqlParameter(string Name,SqlType Type,bool IsNullable=true){
    internal bool HasDefault{get;init;}
    internal object? DefaultValue{get;init;}
    /// <summary>値の代わりに、行の並びを受け取る引数か。渡されなければ空の並びになる。</summary>
    internal bool IsTable{get;init;}
    internal static SqlParameter Table(string name)=>new(name,new("table type",typeof(object)),false){IsTable=true,HasDefault=true,DefaultValue=NoRows};
    /// <summary>表の形の引数が省かれたことを表す。NULL を渡すことはできない。</summary>
    internal static readonly object NoRows=new();
    /// <summary>生成した行の列値を束縛するときだけ true。列の照合優先度を保持し、変数・RPC 引数と区別する。</summary>
    public bool IsColumnValue{get;init;}
}
internal sealed record SqlVariantText(string Value,string BaseType,string? Collation,int Length);
public sealed class SqlQueryException(string message,int number=50000,int line=0):InvalidOperationException(message){
    /// <summary>計算や変換で起きたエラーを、SQL Server と同じ番号のエラーにする。番号の決まらないものは null。</summary>
    internal static SqlQueryException? FromCalculation(Exception error)=>error switch{
        SqlServer.Functions.SqlFunctionException function=>new(function.Message,function.Number){ProcedureState=function.State,ProcedureSeverity=function.Severity},
        DivideByZeroException=>new("Divide by zero error encountered.",8134),
        OverflowException=>new("Arithmetic overflow error.",8115),
        ArgumentOutOfRangeException range when SqlScalarConversion.IsDateOverflow(range)=>new("Adding a value to a 'datetime' column caused an overflow.",517),
        FormatException=>new("Conversion failed.",245),
        _=>null
    };
    internal static SqlQueryException UnsupportedColumnType(string name)=>new($"Column '{name}' has no SQL type mapping.",40515);
    public int Number{get;}=number;
    public int Line{get;}=line;
    internal int? ProcedureState{get;init;}
    internal int? ProcedureSeverity{get;init;}
    // 文ごとに実行する手続きで、エラーの起きた手続き。呼び出し元の CATCH も、起きた場所の名前と行を読む。
    internal string? ProcedureName{get;init;}
    // THROW や XACT_ABORT のように、呼び出し元も含めて一括処理を止めるエラー。
    internal bool StopsBatch{get;init;}
    // 計算エラーで止まる設定(ANSI_WARNINGS OFF と ARITHABORT ON)のエラー。TRY の外では、一括処理を止めて取引も全部取り消す。
    internal bool AbortsTransaction{get;private init;}
    // 止まる前に手続きが出した結果と通知(Gateway の QueryResult)。
    internal IReadOnlyList<object>? PrecedingResults{get;init;}
    internal SqlQueryException WithPrecedingResults(IReadOnlyList<object>? results)=>this.Copy(this.StopsBatch,results);
    internal SqlQueryException WithBatchStopped()=>this.Copy(true,this.PrecedingResults);
    internal SqlQueryException WithTransactionAborted()=>this.Copy(this.StopsBatch,this.PrecedingResults,true);
    private SqlQueryException Copy(bool stopsBatch,IReadOnlyList<object>? results,bool abortsTransaction=false)=>new(this.Message,this.Number,this.Line){
        AbortsTransaction=abortsTransaction||this.AbortsTransaction,
        ProcedureState=this.ProcedureState,ProcedureSeverity=this.ProcedureSeverity,ProcedureName=this.ProcedureName,
        TriggerInformation=this.TriggerInformation,StopsBatch=stopsBatch,PrecedingResults=results
    };
    internal (string Message,byte State)? TriggerRollbackNotice{get;init;}
    internal (string Message,byte State)? TriggerReportedError{get;init;}
    // トリガー内の PRINT は、失敗した書き込みのエラーより前に送信する。
    internal IReadOnlyList<string>? TriggerInformation{get;init;}
}
public sealed class SqlQueryResult{
    internal SqlQueryResult(IReadOnlyList<SqlColumn> columns,IEnumerable<object?[]> rows){this.Columns=columns;this.Rows=rows;}
    public IReadOnlyList<SqlColumn> Columns{get;}
    public IEnumerable<object?[]> Rows{get;}
    /// <summary>行を一時領域へ保存する。領域の所有者はスコープ。</summary>
    public static IEnumerable<object?[]> StoreRows(ExecutionScope scope,IEnumerable<object?[]> rows){
        if(!scope.Codecs.CanEncode<object?[]>()){scope.Codecs.Register<object?[]>(new SqlRowCodec());}
        using var operation=scope.Enter();
        var stored=new Seamless.Collections.Persisted.ScopedStoredSequence<object?[]>(scope);
        try{
            foreach(var row in rows){
                scope.ThrowIfUnavailable();
                stored.Append(row);
            }
            stored.Seal();
            return stored;
        }catch{stored.Dispose();throw;}
    }
}
