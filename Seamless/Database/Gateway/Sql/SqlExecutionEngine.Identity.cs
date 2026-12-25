using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;

namespace Seamless.Database.Gateway.Sql;

public sealed partial class SqlExecutionEngine{
    internal IReadOnlyList<QueryResult> ExecuteModuleBatch(string sql,SessionContext session,IReadOnlyList<SqlParameter>? parameters=null,IReadOnlyDictionary<string,object?>? values=null){
        var scope=new SessionContext.IdentityScope();
        return session.Run(()=>{
            using var module=session.EnterIdentityScope(scope);var results=this.ExecuteBatch(sql,session,parameters,values);
            return(IReadOnlyList<QueryResult>)results.Select(result=>QueryResult.Defer(()=>session.Run(()=>{using var execution=session.EnterIdentityScope(scope);_=result.Columns;return result;}))).ToArray();
        });
    }
    private decimal? IdentityCurrent(SessionContext session,string name){
        if(this.registry.GatewayTransactions is not{TypedDdlEnabled:true} manager){throw new SqlQueryException("IDENT_CURRENT requires the typed Gateway profile.",40515);}
        var parsed=new TSql160Parser(true).Parse(new StringReader("SELECT 1 FROM "+name),out var errors);
        if(errors.Count!=0||parsed is not TSqlScript{Batches.Count:1} script||script.Batches[0].Statements is not{Count:1} statements||statements[0] is not SelectStatement{QueryExpression:QuerySpecification{FromClause.TableReferences.Count:1} query}||query.FromClause.TableReferences[0] is not NamedTableReference reference||reference.SchemaObject.ServerIdentifier is not null){return null;}
        var table=reference.SchemaObject;
        if(reference.Alias is not null||reference.TableHints.Count!=0||query.WhereClause is not null||query.OrderByClause is not null||query.GroupByClause is not null||query.HavingClause is not null||table.FragmentLength!=name.Trim().Length){return null;}
        // [名前] スキーマを書かなければ、方言の探す順に最初に見つかった表の値を返す。
        foreach(var schema in table.SchemaIdentifier is{} written?[written.Value]:this.registry.SchemaResolution.LookupSchemas()){
            try{return manager.IdentityCurrent(session,table.DatabaseIdentifier?.Value??session.DatabaseName,schema,table.BaseIdentifier.Value);}
            catch(SqlQueryException error)when(error.Number is 208 or 911){}
        }
        return null;
    }
    // 番号の列が無い表へ INSERT すると、入れた行が 0 件でも、最後の番号は NULL になる。番号の列がある表へ 0 件入れたときは変わらない。
    private static void ForgetNumbersWithoutIdentity(TableMetadata? table,SessionContext session){
        if(table is null||table.Columns.Any(static column=>column.IsIdentity)){return;}
        session.LastIdentity=null;
        session.CurrentIdentityScope.Value=null;
    }
    /// <summary>[名前] 書かれたスキーマ、無ければ方言の探す順で、最初に見つかった表。</summary>
    private TableMetadata? FindTable(IDatabaseAdapter adapter,SchemaObjectName name){
        foreach(var schema in name.SchemaIdentifier is{} written?[written.Value]:this.registry.SchemaResolution.LookupSchemas()){
            var found=adapter.FindTable(new TableMetadata(schema,name.BaseIdentifier.Value,[]).IdentifierKey);if(found is not null){return found;}
        }
        return null;
    }
}
