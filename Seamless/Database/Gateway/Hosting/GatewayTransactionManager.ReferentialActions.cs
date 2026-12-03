using Seamless.Database.Query;
using Seamless.Database.Gateway.Sql;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class GatewayTransactionManager{
    internal void ApplyReferentialActions(SessionContext session,InProcessDatabaseAdapter adapter,TableMetadata parent,object oldRow,object? newRow){
        if(this.generationStore is null){return;}var database=this.databases[adapter.Database.Options.GatewayProfile!.DatabaseId].Name;var schema=this.TransactionSchema(session,database);var engine=new SqlExecutionEngine(this.generationRegistry!);
        foreach(var owner in schema.Definition.Schemas){foreach(var child in owner.Tables){foreach(var key in child.ForeignKeys.Where(key=>!key.IsDisabled&&key.ReferencedSchema.Equals(parent.SchemaName,StringComparison.OrdinalIgnoreCase)&&key.ReferencedTable.Equals(parent.TableName,StringComparison.OrdinalIgnoreCase))){
            var action=newRow is null?key.DeleteAction:key.UpdateAction;if(action=="NO_ACTION"){continue;}var parameters=new List<SqlParameter>();var values=new Dictionary<string,object?>();var predicates=new List<string>();var setters=new List<string>();var changed=newRow is null;
            for(var index=0;index<key.Columns.Count;index++){
                var mapping=key.Columns[index];var column=parent.Columns.Single(column=>column.Name.Equals(mapping.ReferencedColumn,StringComparison.OrdinalIgnoreCase));var oldValue=adapter.GetRecordValue(parent.FullName,column.Name,oldRow);var oldParameter="@old"+index;parameters.Add(new(oldParameter,new(column.SqlTypeName,column.ClrType,column.MaximumLength,column.Precision,column.Scale,column.Collation)));values.Add(oldParameter,oldValue);predicates.Add(Quote(mapping.Column)+"="+oldParameter);
                if(newRow is not null){var newValue=adapter.GetRecordValue(parent.FullName,column.Name,newRow);if(!StoredValuesEqual(oldValue,newValue)){changed=true;}var newParameter="@new"+index;parameters.Add(new(newParameter,parameters[^1].Type));values.Add(newParameter,newValue);if(action=="CASCADE"){setters.Add(Quote(mapping.Column)+"="+newParameter);}}
                if(action is "SET_NULL" or "SET_DEFAULT"){setters.Add(Quote(mapping.Column)+"="+(action=="SET_NULL"?"NULL":"DEFAULT"));}
            }
            if(!changed){continue;}var name=Quote(database)+"."+Quote(owner.Name)+"."+Quote(child.Name);var sql=newRow is null&&action=="CASCADE"?"DELETE FROM "+name:"UPDATE "+name+" SET "+string.Join(',',setters);sql+=" WHERE "+string.Join(" AND ",predicates);foreach(var row in engine.Execute(sql,session,parameters,values).Rows){}
        }}}
        static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
    }
    internal void ApplyReferentialUpdates(SessionContext session,InProcessDatabaseAdapter adapter,TableMetadata parent,IEnumerable<(object Before,object After)> changes){
        if(this.generationStore is null){return;}
        var database=this.databases[adapter.Database.Options.GatewayProfile!.DatabaseId].Name;
        var schema=this.TransactionSchema(session,database);
        var registry=this.generationRegistry!;
        var target=registry.Resolve(database);
        var engine=new SqlExecutionEngine(registry);
        using var resources=new global::Seamless.Execution.ExecutionScope(this.QueryExecutionOptions(session.CancellationToken));
        resources.Codecs.Register<object?[]>(new SqlRowCodec());
        foreach(var owner in schema.Definition.Schemas){
            foreach(var child in owner.Tables){
                foreach(var key in child.ForeignKeys){
                    var action=key.UpdateAction;
                    if(key.IsDisabled||action=="NO_ACTION"||!key.ReferencedSchema.Equals(parent.SchemaName,StringComparison.OrdinalIgnoreCase)
                       ||!key.ReferencedTable.Equals(parent.TableName,StringComparison.OrdinalIgnoreCase)){continue;}
                    var childTable=new TableMetadata(owner.Name,child.Name,[]).IdentifierKey;
                    var parentColumns=key.Columns.Select(mapping=>parent.Columns.Single(column=>column.Name.Equals(mapping.ReferencedColumn,StringComparison.OrdinalIgnoreCase))).ToArray();
                    var types=parentColumns.Select(column=>new SqlType(column.SqlTypeName,column.ClrType,column.MaximumLength,column.Precision,column.Scale,
                        column.Collation??schema.Definition.DefaultCollation)).ToArray();
                    using var transitions=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<object?[]>(resources);
                    foreach(var (before,after) in changes){
                        var pair=new object?[parentColumns.Length*2];
                        var changed=false;
                        for(var column=0;column<parentColumns.Length;column++){
                            var name=parentColumns[column].Name;
                            pair[column]=adapter.GetRecordValue(parent.FullName,name,before);
                            pair[column+parentColumns.Length]=adapter.GetRecordValue(parent.FullName,name,after);
                            changed|=!StoredValuesEqual(pair[column],pair[column+parentColumns.Length]);
                        }
                        if(changed){transitions.Append(pair);}
                    }
                    if(transitions.LongCount==0){continue;}
                    transitions.Seal();
                    object?[]? Find(object row){
                        var values=key.Columns.Select(mapping=>adapter.GetRecordValue(childTable,mapping.Column,row)).ToArray();
                        if(values.Any(static value=>value is null)){return null;}
                        foreach(var pair in transitions){
                            var column=0;
                            while(column<values.Length&&SqlValues.Compare(values[column],pair[column],SqlComparisonOperator.Equals,types[column])==true){column++;}
                            if(column==values.Length){return pair;}
                        }
                        return null;
                    }
                    var setters=key.Columns.Select((mapping,index)=>(mapping.Column,Index:index)).ToDictionary(static item=>item.Column,item=>
                        (Func<object,object?>)(row=>action switch{"CASCADE"=>Find(row)![item.Index+parentColumns.Length],"SET_DEFAULT"=>SqlDefaultValue.Instance,"SET_NULL"=>null,_=>throw new InvalidDataException("Unsupported referential update action.")}),
                        StringComparer.OrdinalIgnoreCase);
                    engine.ExecuteReferentialUpdate(target,childTable,setters,row=>Find(row) is not null,session);
                }
            }
        }
    }

    // SQL Server cascades case-only/zero-padding changes too; collation equality is insufficient here.
    internal static bool StoredValuesEqual(object? first,object? second)=>
        first is byte[] left&&second is byte[] right?left.AsSpan().SequenceEqual(right):
        first is DateTimeOffset leftOffset&&second is DateTimeOffset rightOffset?leftOffset.EqualsExact(rightOffset):Equals(first,second);
}
