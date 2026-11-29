namespace Seamless.Database.Query;

public sealed partial class SqlQueryEngine{
    /// <summary>OSSパーサーで基本SQLを準備する。現在の実行意味論はSQL Serverだけをサポートする。</summary>
    public SqlQueryPlan PrepareBasic(string sql,string database,SqlDialect dialect,IReadOnlyList<SqlParameter>?parameters=null){
        if(dialect!=SqlDialect.SqlServer){throw new SqlQueryException("Execution semantics for "+dialect+" are not implemented in the basic SQL path.",40515);}
        return this.PrepareOwnedSelect(sql,database,dialect,parameters,null,0);
    }

    internal SqlQueryPlan PrepareExecSelect(string sql,string database,SqlDialect dialect,IReadOnlyList<SqlParameter>? parameters,
        SqlSelectSyntax select,int statementNumber)=>this.PrepareOwnedSelect(sql,database,dialect,parameters,select,statementNumber);

    private SqlQueryPlan PrepareOwnedSelect(string sql,string database,SqlDialect dialect,IReadOnlyList<SqlParameter>? parameters,
        SqlSelectSyntax? syntax,int statementNumber){
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);ArgumentException.ThrowIfNullOrWhiteSpace(database);
        parameters??=[];
        if(sql.Length>1048576||parameters.Count>2100){throw new SqlQueryException("SQL text or parameter count exceeds the query limits.",103);}
        if(parameters.Any(parameter=>!ValidParameterName(parameter.Name,dialect))||parameters.Select(parameter=>parameter.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=parameters.Count){throw new SqlQueryException("Invalid or duplicate SQL parameter name.",137);}
        parameters=parameters.Select(parameter=>{
            var type=parameter.Type;
            if(type.ClrType==typeof(string)&&type.Name!="xml"){type=type with{Collation=type.Collation??this.catalog.GetDatabaseCollation(database),Coercibility=parameter.IsColumnValue?SqlCollationCoercibility.Implicit:SqlCollationCoercibility.CoercibleDefault};}
            return parameter with{Type=type};
        }).ToArray();
        var key=new CacheKey(this.catalog.Generation,database,sql,string.Join(";",parameters.Select(parameter=>parameter.Name+":"+parameter.Type+":"+parameter.IsNullable+":"+parameter.IsColumnValue)),"Owned:"+dialect+":"+statementNumber);
        if(this.catalog.CanCachePlans){
            SqlQueryPlan?cached;lock(this.gate){this.cache.TryGetValue(key,out cached);}
            if(cached is not null){if(cached.IsCurrent){return cached;}lock(this.gate){this.cache.Clear();this.cacheOrder.Clear();}}
        }
        var snapshot=new SqlCatalogSnapshot(this.catalog,database,key.Generation);
        if(syntax is null){
            var document=new SqlParserCsAdapter().Parse(sql,dialect);
            if(document.Statements.Count!=1||document.Statements[0] is not SqlSelectStatementSyntax select){throw new SqlQueryException("Exactly one SELECT statement is required in the basic SQL path.",102);}
            syntax=select.Query;
        }
        var specialize=statementNumber!=0;
        var bound=new QueryBinder(snapshot,database,parameters,specializeProjection:specialize).BindBasic(syntax,dialect,compileProjection:specialize);
        if(snapshot.Generation!=key.Generation){throw new SqlQueryException("Catalog generation changed while preparing the SQL statement.",3961);}
        var plan=new SqlQueryPlan(bound,parameters.ToArray(),snapshot,key.Generation);
        if(this.cacheCapacity>0&&this.catalog.CanCachePlans){
            lock(this.gate){
                if(!this.cache.ContainsKey(key)){
                    while(this.cache.Count>=this.cacheCapacity){this.cache.Remove(this.cacheOrder.Dequeue());}
                    this.cache.Add(key,plan);this.cacheOrder.Enqueue(key);
                }
            }
        }
        return plan;
    }

    internal static bool ValidParameterName(string name,SqlDialect dialect){
        if(dialect==SqlDialect.SqlServer){return name.StartsWith("@",StringComparison.Ordinal);}
        var marker='$';
        if(dialect==SqlDialect.MySql){marker='?';}
        if(name.Length<2||name[0]!=marker||name[1]<'1'||name[1]>'9'){return false;}
        return int.TryParse(name.AsSpan(1),global::System.Globalization.NumberStyles.None,global::System.Globalization.CultureInfo.InvariantCulture,out _);
    }
}
