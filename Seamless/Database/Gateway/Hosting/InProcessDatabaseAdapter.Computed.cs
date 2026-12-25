using System.Reflection;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.Gateway.Sql;
using Seamless.Execution;
using Seamless.Linq;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class InProcessDatabaseAdapter{
    private readonly Dictionary<TableBinding,(string Name,Func<object,object?> Get)[]> persistedComputed=[];
    [ThreadStatic]private static int computedDepth;
    internal void ConfigureComputed(DatabaseCatalog catalog,ISqlCatalog registry){
        foreach(var owner in catalog.Schemas){
            foreach(var table in owner.Tables){
                if(!table.Columns.Any(static column=>column.ComputedDefinition is not null)){continue;}
                var binding=this.tables[new TableMetadata(owner.Name,table.Name,[]).IdentifierKey];
                // SQL の列番号には欠番があり得る。レコードの getter は公開した列名で対応付ける。
                var getters=binding.Metadata.Columns.Select((column,index)=>(column.Name,Get:binding.ColumnGetters[index]))
                    .ToDictionary(static item=>item.Name,static item=>item.Get,StringComparer.OrdinalIgnoreCase);
                var bound=table.Columns.Where(static column=>column.ComputedDefinition is not null).Select(column=>{
                    var expression=GatewayComputedExpressions.Rewrite(column.ComputedDefinition!,table);
                    // DB の表や関数を使う列があっても、使わない列の計算が、DB の読み取りを始めないように、列ごとに分ける。
                    var queries=new SqlQueryEngine(new GatewayExpressionCatalog(catalog,registry,this),0);
                    return new ComputedBinding(column,queries,expression.Sql,expression.Inputs,
                        expression.Inputs.Select(input=>getters[input.Name]).ToArray(),
                        queries.Prepare(expression.Sql,catalog.Name,GatewayComputedExpressions.Parameters(expression.Inputs)));
                }).ToArray();
                typeof(InProcessDatabaseAdapter).GetMethod(nameof(RegisterComputed),BindingFlags.Static|BindingFlags.NonPublic)!
                    .MakeGenericMethod(binding.RecordType).Invoke(null,[this,bound,catalog.Name]);
                this.persistedComputed[binding]=table.Columns.Where(static column=>column.IsComputedPersisted)
                    .Select(column=>(column.Name,getters[column.Name])).ToArray();
            }
        }
    }
    private sealed record ComputedBinding(ColumnCatalog Column,SqlQueryEngine Queries,string Sql,ColumnCatalog[] Inputs,Func<object,object?>[] GetInputs,SqlQueryPlan Plan){internal SqlQueryPlan Current{get;set;}=Plan;}
    private static void RegisterComputed<TRow>(InProcessDatabaseAdapter adapter,ComputedBinding[] expressions,string database) where TRow:struct{
        GeneratedRowExpression<TRow>.Evaluate=(row,ordinal)=>{
            if(computedDepth>=32){throw new SqlQueryException("Computed column evaluation exceeded nesting limit 32.",217);}
            computedDepth++;
            try{
                var expression=expressions.Single(item=>item.Column.Ordinal==ordinal);
                var values=new Dictionary<string,object?>();
                for(var index=0;index<expression.GetInputs.Length;index++){
                    values.Add("@c"+index,NormalizeValue(expression.GetInputs[index](row)));
                }
                var session=DatabaseRegistry.CurrentSqlSession;
                var options=new ExecutionOptions{ParentBudget=adapter.database.Options.ParentBudget,
                    CancellationToken=session?.CancellationToken??default,StatementTimestamp=session?.StatementTimestamp};
                object? value;
                try{value=expression.Current.Execute(values,options).Rows.Single()[0];}
                catch(SqlQueryException error)when(error.Number==3961){
                    lock(expression){expression.Current=expression.Queries.Prepare(expression.Sql,database,GatewayComputedExpressions.Parameters(expression.Inputs));}
                    value=expression.Current.Execute(values,options).Rows.Single()[0];
                }
                if(value is null&&!expression.Column.Type.IsNullable){throw new SqlQueryException("Cannot insert NULL into a non-nullable computed column.",515);}
                return SqlScalarConversion.Assign(value,ComparisonHost.ToSqlType(expression.Column.Type));
            }finally{computedDepth--;}
        };
    }
    internal void NormalizePersistedComputed(SessionContext session){
        foreach(var (binding,columns) in this.persistedComputed){if(columns.Length==0){continue;}using var scope=new ExecutionScope(new(){ParentBudget=this.database.Options.ParentBudget,CancellationToken=session.CancellationToken});using var rows=scope.Query(binding.GetRows(this.database).Cast<object>()).Select(binding.Encode).ToStorage();foreach(var encoded in rows){session.CancellationToken.ThrowIfCancellationRequested();var row=binding.Decode(encoded);var values=columns.ToDictionary(column=>column.Name,column=>column.Get(row));var updated=binding.UpdateRecord(row,binding.MapValues(values));if(!encoded.AsSpan().SequenceEqual(binding.Encode(updated))){binding.SetOrUpdateRecord(this.database,row,updated);}}}
    }

    internal Func<TRow,TRow>? FullRowMigrationNormalizer<TRow>(string path) where TRow:struct{
        foreach(var (binding,columns) in this.persistedComputed){
            if(binding.StoragePath!=path||columns.Length==0){continue;}
            return row=>{
                var values=columns.ToDictionary(column=>column.Name,column=>column.Get(row));
                return (TRow)binding.UpdateRecord(row,binding.MapValues(values));
            };
        }
        return null;
    }
}
