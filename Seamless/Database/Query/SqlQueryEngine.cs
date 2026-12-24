using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Execution;
using System.Security.Cryptography;
using System.Text;
namespace Seamless.Database.Query;
/// <summary>カタログ世代と引数型で分離した有界計画キャッシュ。</summary>
public sealed partial class SqlQueryEngine{
    private readonly ISqlCatalog catalog;
    private readonly int cacheCapacity;
    internal 整数存在判定戦略? 存在判定の方式比較{get;init;}
    private readonly 整数存在判定校正? 存在判定校正;
    internal bool DiagnoseGroupBy{get;init;}
    internal 整数グループ集計校正? 整数グループ集計の校正{get;init;}
    internal Action<整数存在判定戦略.方式の観測結果>? 存在判定の判断を記録する{get;init;}
    private readonly object gate=new();
    private readonly Dictionary<CacheKey,(SqlQueryPlan Plan,LinkedListNode<CacheKey> Order)>cache=[];
    private readonly LinkedList<CacheKey>cacheOrder=new();
    private sealed record CacheKey(long Generation,string Database,string Sql,string Parameters,string Mode="ScriptDom");
    public SqlQueryEngine(ISqlCatalog catalog,int cacheCapacity=128){ArgumentNullException.ThrowIfNull(catalog);ArgumentOutOfRangeException.ThrowIfNegative(cacheCapacity);this.catalog=catalog;this.cacheCapacity=cacheCapacity;}
    /// <summary>実測済みのSQL整数リストの校正値を読み込む。各実行で適格な入力と予算を確認する。</summary>
    public SqlQueryEngine(ISqlCatalog catalog,Stream calibrationData,string comparisonId,int cacheCapacity=128):this(catalog,cacheCapacity){
        this.存在判定校正=整数存在判定校正.保存済みの校正を読む(calibrationData,comparisonId);
    }
    public SqlQueryPlan Prepare(string sql,string database,IReadOnlyList<SqlParameter>? parameters=null)
        =>this.Prepare(sql,database,parameters,compileProjection:false);
    internal SqlQueryPlan PrepareRuntimeCSharp(string sql,string database,IReadOnlyList<SqlParameter>? parameters=null,Action<string,string?>? observe=null)
        =>this.Prepare(sql,database,parameters,compileProjection:true,observe);
    internal SqlQueryPlan PrepareExecCSharp(string sql,string database,IReadOnlyList<SqlParameter>? parameters=null)
        =>this.Prepare(sql,database,parameters,compileProjection:true,specializeProjection:true);
    internal SqlQueryPlan PrepareExecCSharp(TSqlStatement statement,string sql,string database,IReadOnlyList<SqlParameter>? parameters=null)=>
        this.Prepare(sql,database,parameters,compileProjection:true,specializeProjection:true,parsedStatement:statement);
    internal SqlQueryPlan PrepareAuthorizedExecCSharp(string sql,string database,IReadOnlyList<SqlParameter>? parameters,
        CompiledSqlProjection.CodeCache codeCache,Action<string,string?>? observe=null)
        =>this.Prepare(sql,database,parameters,compileProjection:true,observe,specializeProjection:true,codeCache:codeCache);
    private SqlQueryPlan Prepare(string sql,string database,IReadOnlyList<SqlParameter>? parameters,bool compileProjection,Action<string,string?>? observe=null,
        bool specializeProjection=false,CompiledSqlProjection.CodeCache? codeCache=null,TSqlStatement? parsedStatement=null){
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);ArgumentException.ThrowIfNullOrWhiteSpace(database);
        parameters??=[];
        parameters=parameters.Select(parameter=>{var type=parameter.Type;if(type.ClrType==typeof(string)&&type.Name!="xml"){type=type with{Collation=type.Collation??this.catalog.GetDatabaseCollation(database),Coercibility=parameter.IsColumnValue?SqlCollationCoercibility.Implicit:SqlCollationCoercibility.CoercibleDefault};}return parameter with{Type=type};}).ToArray();
        if(sql.Length>1048576||parameters.Count>2100){throw new SqlQueryException("SQL text or parameter count exceeds the query limits.",103);}
        var generation=this.catalog.Generation;
        var parameterIdentity=this.cacheCapacity>0||codeCache is not null
            ?string.Join(";",parameters.Select(x=>x.Name+":"+x.Type+":"+x.IsNullable+":"+x.IsColumnValue))
            :"";
        var key=this.cacheCapacity>0?new CacheKey(generation,database,sql,parameterIdentity,
            specializeProjection?"ExecCSharpProjection":compileProjection?"CSharpProjection":"ScriptDom"):null;
        if(parameters.Any(x=>!x.Name.StartsWith("@",StringComparison.Ordinal))||parameters.Select(x=>x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=parameters.Count){throw new SqlQueryException("Invalid or duplicate SQL parameter name.",137);}
        if(key is not null&&this.TryGetCachedPlan(key) is{} cached){return cached;}
        var snapshot=new SqlCatalogSnapshot(this.catalog,database,generation);
        if(parsedStatement is null){observe?.Invoke("Parse",null);parsedStatement=Parse(sql);}
        observe?.Invoke("Translate",null);
        Func<string,CompiledSqlProjection.ProjectBoundRows>? compileCode=null;
        if(codeCache is not null){
            var codeKey=new CompiledSqlProjection.CodeKey(database,this.catalog.GetGeneration(database),
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql))),parameterIdentity);
            compileCode=source=>{
                observe?.Invoke("Compile",source);
                return codeCache.GetOrCompile(codeKey,source);
            };
        }
        var バインダー=new QueryBinder(snapshot,database,parameters,specializeProjection:specializeProjection,compileProjectionCode:compileCode){
            存在判定の方式比較=this.存在判定の方式比較,整数存在判定の校正=this.存在判定校正,存在判定の判断を記録する=this.存在判定の判断を記録する,
            DiagnoseGroupBy=this.DiagnoseGroupBy,整数グループ集計の校正=this.整数グループ集計の校正
        };
        var 上限=バインダー.BindStatement(parsedStatement,compileProjection,observe);
        if(snapshot.Generation!=generation){throw new SqlQueryException("Catalog generation changed while preparing the SQL statement.",3961);}
        var 計画=new SqlQueryPlan(上限,parameters.ToArray(),snapshot,generation){GroupByNodes=バインダー.GroupByNodes?.ToArray()??[]};
        if(key is not null){this.CachePlan(key,計画);}
        return 計画;
    }
    private SqlQueryPlan? TryGetCachedPlan(CacheKey key){
        if(!this.catalog.CanCachePlans){return null;}
        SqlQueryPlan cached;
        lock(this.gate){
            if(!this.cache.TryGetValue(key,out var entry)){return null;}
            cached=entry.Plan;
        }
        if(cached.IsCurrent){return cached;}
        lock(this.gate){
            // 世代の照合中に別の準備処理がこのキーを更新することがある。
            if(this.cache.TryGetValue(key,out var entry)&&ReferenceEquals(entry.Plan,cached)){
                this.RemoveCachedPlan(entry.Order);
            }
        }
        return null;
    }

    private void CachePlan(CacheKey key,SqlQueryPlan plan){
        if(this.cacheCapacity==0||!this.catalog.CanCachePlans){return;}
        lock(this.gate){
            if(this.cache.ContainsKey(key)){return;}
            while(this.cache.Count>=this.cacheCapacity){
                this.RemoveCachedPlan(this.cacheOrder.First!);
            }
            this.cache.Add(key,(plan,this.cacheOrder.AddLast(key)));
        }
    }

    private void RemoveCachedPlan(LinkedListNode<CacheKey> order){
        this.cache.Remove(order.Value);
        this.cacheOrder.Remove(order);
    }

    internal static TSqlStatement Parse(string sql){
        var parser=new TSql170Parser(true);
        var fragment=ScriptDomQuerySyntax.Parse(parser,sql,out var errors);
        if(errors.Count>0){throw new SqlQueryException(string.Join("; ",errors.Select(x=>x.Message)),102,errors[0].Line);}
        if(fragment is not TSqlScript script||script.Batches.Count!=1||script.Batches[0].Statements.Count!=1){throw new SqlQueryException("Exactly one SQL statement is required.",102);}
        return script.Batches[0].Statements[0];
    }
}
public sealed class SqlQueryPlan{
    private BoundQuery? query;
    private readonly SqlParameter[]parameters;
    private readonly ISqlCatalog catalog;
    private readonly long generation;
    internal SqlQueryPlan(BoundQuery query,SqlParameter[]parameters,ISqlCatalog catalog,long generation){this.query=query;this.parameters=parameters;this.catalog=catalog;this.generation=generation;this.Columns=Array.AsReadOnly(query.Columns.ToArray());this.catalog.TrackPlan(this);}
    public IReadOnlyList<SqlColumn>Columns{get;}
    internal (int Offset,int Length)[] GroupByNodes{get;init;}=[];
    internal string? GeneratedCSharp=>Volatile.Read(ref this.query)?.GeneratedCSharp;
    public SqlQueryResult Execute(IReadOnlyDictionary<string,object?>? parameters=null,ExecutionOptions? options=null){
        this.VerifyGeneration();
        var values=new Dictionary<string,object?>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string,object?> supplied=new(StringComparer.OrdinalIgnoreCase);if(parameters is not null){foreach(var entry in parameters){supplied.Add(entry.Key,entry.Value);}}
        foreach(var parameter in this.parameters){
            object? value=null;
            if(!supplied.TryGetValue(parameter.Name,out value)){throw new SqlQueryException("Missing parameter "+parameter.Name,137);}
            if(value is DBNull){value=null;}
            if(value is double real&&!double.IsFinite(real)||value is float single&&!float.IsFinite(single)){throw new SqlQueryException("SQL parameters cannot contain NaN or infinity.",8114);}
            if(value is null&&!parameter.IsNullable){throw new SqlQueryException("Parameter cannot be null: "+parameter.Name,515);}
            values.Add(parameter.Name,SqlValues.ConvertTo(value,parameter.Type));
        }
        return new(this.Columns,this.Enumerate(values,options??new()));
    }
    private IEnumerable<object?[]>Enumerate(IReadOnlyDictionary<string,object?> parameters,ExecutionOptions options){
        using var read=this.catalog.AcquireRead([],options.CancellationToken);
        this.VerifyGeneration();
        using var scope=new ExecutionScope(options);
        scope.Codecs.Register<object?[]>(new SqlRowCodec());
        var context=new QueryExecution(scope,parameters,options);
        using var iterator=(Volatile.Read(ref this.query)??throw new SqlQueryException("The SQL plan was invalidated by a schema change.",3961)).Rows(context,null).GetEnumerator();
        while(true){this.VerifyGeneration();bool next;try{next=iterator.MoveNext();}catch(DivideByZeroException){throw new SqlQueryException("Divide by zero error encountered.",8134);}catch(OverflowException exception){throw new SqlQueryException("Arithmetic overflow: "+exception.Message,8115);}catch(FormatException exception){throw new SqlQueryException("Conversion failed: "+exception.Message,245);}catch(ArgumentOutOfRangeException exception)when(SqlScalarConversion.IsDateOverflow(exception)){throw new SqlQueryException("Adding a value to a 'datetime' column caused an overflow.",517);}this.VerifyGeneration();if(!next){yield break;}scope.ThrowIfUnavailable();var row=iterator.Current;using var memory=scope.Budget.ReserveMemory(checked(96L+32L*row.Length+4L*new SqlRowCodec().GetEncodedLength(row)));yield return row;}
    }
    internal bool IsCurrent=>Volatile.Read(ref this.query) is not null&&this.catalog.Generation==this.generation;
    /// <summary>世代が変わった保持済み計画から、型・デリゲート・行ソースへの参照を解放する。</summary>
    public void ReleaseIfObsolete(){if(this.catalog.Generation!=this.generation){Interlocked.Exchange(ref this.query,null);}}
    private void VerifyGeneration(){if(!this.IsCurrent){throw new SqlQueryException("Catalog generation changed; prepare the SQL statement again.",3961);}}
}
internal sealed record BoundQuery(IReadOnlyList<SqlColumn>Columns,Func<QueryExecution,object?[]?,IEnumerable<object?[]>>Rows){
    internal string? GeneratedCSharp{get;init;}
    internal Func<QueryExecution,object?[]?,bool>? HasRows{get;init;}
}
internal sealed record QueryExecution(ExecutionScope Scope,IReadOnlyDictionary<string,object?>Parameters,ExecutionOptions?Options=null,int RoutineDepth=0,DateTime?InheritedTimestamp=null){
    internal DateTime Timestamp{get;}=InheritedTimestamp??Options?.StatementTimestamp??DateTime.Now;
    internal SequentialTemporaryFiles? SequentialTemporaryFiles{get;init;}
}
internal sealed record BindingColumn(SqlColumn Column,string? Qualifier){
    internal Action? MarkRead{get;init;}
}
internal sealed record BoundSource(IReadOnlyList<BindingColumn>Columns,Func<QueryExecution,object?[]?,IEnumerable<object?[]>>Rows){
    internal Func<整数存在判定校正,bool>? 存在判定のストア条件と一致するか{get;init;}
    internal Func<DB校正設定?>? DB校正設定を読む{get;init;}
    internal Func<long?>? ReadKnownRowCount{get;init;}
    internal 整数グループ集計ストア条件? グループ集計のストア条件{get;init;}
    internal Func<int,SqlEqualityIndex?>? FindEqualityIndex{get;init;}
    internal IReadOnlyList<SqlCompositeEqualityIndex> CompositeEqualityIndexes{get;init;}=[];
    internal Func<QueryExecution,object?[]?,bool>? HasRows{get;init;}
}
internal sealed record EvalFrame(object?[]Row,object?[]?Outer,QueryExecution Execution,object?[]?Aggregates=null);
internal sealed record BoundScalar(SqlType Type,bool Nullable,Func<EvalFrame,object?>Value,SqlColumn? Origin=null){
    internal bool IsComputedFloatingPoint{get;init;}=Origin?.IsComputedFloatingPoint==true;
    internal BoundArithmetic? Arithmetic{get;init;}
}
internal sealed record BoundArithmetic(BoundScalar Left,BoundScalar Right,Func<object?,object?,object?> Evaluate);
internal sealed record AggregateBinding(string Name,BoundScalar? Value,bool Distinct,SqlType Type);


