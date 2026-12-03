using System.Text;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Execution;
using Seamless.Security;

namespace Seamless.Database.Gateway.Tds;

public sealed partial class TdsSession{
    private QueryResult ScriptProtectedSchema(SqlObjectName target,IEnumerable<(string Name,object? Value,bool Output)> arguments,AuthorizationLease authorization){
        if(arguments.Any()){throw ArgumentsDoNotMatch();}
        var policy=this.Protection!.Policy;
        if(!target.Database.Equals(this.sessionContext.DatabaseName,StringComparison.OrdinalIgnoreCase)||!policy.CanReadDatabaseSource(authorization,target.Database)){
            throw SchemaScriptDenied();
        }
        if(this.sessionContext.IsInTransaction){throw new SqlQueryException("Export the published schema outside an active transaction.",40515);}
        var cancellation=this.sessionContext.CancellationToken;
        var memory=this.CreateMetadataBudget(cancellation).ReserveMemory(256);
        try{
            var rows=this.ReadMetadataDatabase(target.Database,registration=>{
                if(registration.Adapter is not InProcessDatabaseAdapter{SourceCatalog:{} catalog} adapter){
                    throw new SqlQueryException("A published SQL Server schema is unavailable for this database.",40515);
                }
                const SecurityPermission required=SecurityPermission.Discover|SecurityPermission.ReadSource;
                foreach(var schema in catalog.Schemas.Select(schema=>schema.Name).Concat(catalog.XmlSchemaCollections.Select(collection=>collection.Schema)).Distinct(StringComparer.OrdinalIgnoreCase)){
                    cancellation.ThrowIfCancellationRequested();
                    if(!policy.CanReadSchemaSource(authorization,registration.Name,adapter,schema)){throw SchemaScriptDenied();}
                }
                foreach(var table in adapter.EnumerateTables()){
                    if(!policy.CanAccessTable(authorization,registration.Name,adapter,table,required)){throw SchemaScriptDenied();}
                }
                foreach(var view in registration.Views){
                    if(policy.AccessSqlObject(authorization,adapter,new(registration.Name,view.Schema,view.Name),SecurityResourceKind.View,required) is null){throw SchemaScriptDenied();}
                }
                foreach(var routine in registration.Routines){
                    if(routine.Catalog is not{} definition||policy.AccessSqlObject(authorization,adapter,new(registration.Name,routine.Schema,routine.Name),RoutineSecurityKind(definition.Kind),required) is null){throw SchemaScriptDenied();}
                }
                foreach(var table in adapter.EnumerateTables()){
                    foreach(var column in table.Columns){
                        if(column.IsAuthorFormula&&column.ComputedDefinition is null){
                            throw new SqlQueryException($"SQL Server cannot restore the C# formula {SqlServerSchemaScript.Quote(table.SchemaName)}.{SqlServerSchemaScript.Quote(table.TableName)}.{SqlServerSchemaScript.Quote(column.Name)}.",40515);
                        }
                    }
                }
                try{
                    catalog=Compilation.PublishedSqlObjects.BindTableExpressions(adapter.Database.GetType(),catalog);
                    catalog=Compilation.PublishedSqlObjects.BindAuthoredTableRules(adapter.Database.GetType(),catalog,cancellation);
                }
                catch(InvalidDataException error){throw new SqlQueryException(error.Message,40515);}
                SqlServerSchemaScript script;
                try{script=SqlServerSchemaScript.Create(catalog);}
                catch(InvalidDataException error){throw new SqlQueryException(error.Message,40515);}
                if(catalog.ImportedSqlDatabaseSecurity is not null&&!policy.CanExportDatabaseSecurity(authorization,registration.Name,adapter)){
                    throw SchemaScriptDenied();
                }
                if(script.DatabaseSecurityIssues.FirstOrDefault() is{} securityIssue){
                    throw new SqlQueryException($"{securityIssue.Name}: {securityIssue.Difference}",40515);
                }
                if(catalog.ImportedSqlMemoryOptions is not null){
                    throw new SqlQueryException("メモリ最適化ファイルグループの作成が必要です。SQL Server への直接書き出しを使ってください。",40515);
                }
                if(catalog.ImportedSqlColumnEncryption is not null){
                    throw new SqlQueryException("暗号化列の定義を照合して暗号文をコピーするには、SQL Server への直接書き出しを使ってください。",40515);
                }
                if(script.TemporalIssues.FirstOrDefault() is{} temporalIssue){
                    throw new SqlQueryException($"{temporalIssue.Schema}.{temporalIssue.Name}: {temporalIssue.Difference}",40515);
                }
                if(script.IndexIssues.FirstOrDefault() is{} indexIssue){
                    throw new SqlQueryException($"{indexIssue.Schema}.{indexIssue.Name}.{indexIssue.Column}: {indexIssue.Difference}",40515);
                }
                if(script.DatabaseTriggerIssues.FirstOrDefault() is{} triggerIssue){
                    throw new SqlQueryException($"{triggerIssue.Name}: {triggerIssue.Difference}",40515);
                }
                if(script.TriggerIssues.FirstOrDefault() is{} dmlTriggerIssue){
                    throw new SqlQueryException($"{dmlTriggerIssue.Schema}.{dmlTriggerIssue.Name}.{dmlTriggerIssue.Column}: {dmlTriggerIssue.Difference}",40515);
                }
                var objects=new List<SqlServerDatabaseExporter.SchemaScriptObject>();
                try{
                    var definitions=Compilation.PublishedSqlObjects.ReadObjects(adapter.Database.GetType(),catalog,registration.Views.Select(v=>(v.Schema,v.Name)),registration.Routines.Select(r=>(r.Schema,r.Name)),cancellation);
                    foreach(var (definition,kind) in definitions){
                        var resource=kind switch{
                            CompatibilityObjectKind.View=>SecurityResourceKind.View,
                            CompatibilityObjectKind.ScalarFunction=>RoutineSecurityKind(RoutineKind.ScalarFunction),
                            CompatibilityObjectKind.TableFunction=>RoutineSecurityKind(RoutineKind.TableFunction),
                            _=>SecurityResourceKind.Procedure
                        };
                        if(policy.AccessSqlObject(authorization,adapter,new(registration.Name,definition.Schema,definition.Name),resource,required) is null){throw SchemaScriptDenied();}
                        AddObject(definition.Schema,definition.Name,definition.Definition,kind==CompatibilityObjectKind.ScalarFunction,definition.OwnershipStatement);
                    }
                }catch(InvalidDataException error){throw new SqlQueryException(error.Message,40515);}
                var tableIndex=0;
                foreach(var schema in catalog.Schemas){
                    foreach(var table in schema.Tables){AddObject(schema.Name,table.Name,script.Tables[tableIndex++],true);}
                }
                IReadOnlyList<SqlServerDatabaseExporter.SchemaScriptObject> ordered;
                try{ordered=SqlServerDatabaseExporter.OrderSchemaObjects(objects,cancellation,Reserve);}
                catch(InvalidDataException error){throw new SqlQueryException(error.Message,40515);}
                var result=new List<object?[]>();
                string[] settings=[SqlServerSchemaScript.IndexSessionOptions];
                AddPhase("before_data",settings.Concat(script.Schemas).Concat(script.AliasTypes).Concat(script.XmlSchemaCollections).Concat(script.TableTypes)
                    .Concat(script.Sequences).Concat(ordered.Where(item=>item.BeforeData).SelectMany(item=>item.Statements())));
                AddPhase("after_data",script.TemporalStatements.Concat(ordered.Where(item=>!item.BeforeData).SelectMany(item=>item.Statements()))
                    .Concat(script.Constraints).Concat(script.FullTextStatements).Concat(script.Triggers).Concat(script.SequenceStates).Concat(script.SecurityPolicies)
                    .Concat(script.DatabaseSecurityStatements).Concat(script.DatabaseTriggers));
                return result;

                void AddObject(string schema,string name,string? sql,bool beforeData,string? ownershipStatement=null){
                    if(string.IsNullOrWhiteSpace(sql)){
                        throw new SqlQueryException($"SQL Server cannot restore {SqlServerSchemaScript.Quote(schema)}.{SqlServerSchemaScript.Quote(name)} without a SQL definition.",40515);
                    }
                    Reserve(checked(256+sql.Length*2L+(ownershipStatement?.Length??0)*2L));
                    objects.Add(new(schema,name,sql,beforeData,ownershipStatement));
                }
                void AddPhase(string phase,IEnumerable<string> statements){
                    var text=new StringBuilder();
                    foreach(var statement in statements){
                        Reserve(checked(128+statement.Length*4L));
                        text.Append(statement).Append("\nGO\n");
                    }
                    result.Add([phase,text.ToString()]);
                }
                void Reserve(long bytes){
                    cancellation.ThrowIfCancellationRequested();
                    memory.Resize(checked(memory.Bytes+bytes));
                }
            });
            this.sessionContext.RetainResults(memory);
            return new([new("phase",typeof(string),"nvarchar",false,false,0,12),
                new("ddl",typeof(string),"nvarchar",false,false,1,-1)],rows,rows.Count){StatementKind=SqlCommandKind.Select};
        }catch{memory.Dispose();throw;}
    }

    private static SqlQueryException SchemaScriptDenied()=>new("The identity is not permitted to export this database definition.",229);

}
