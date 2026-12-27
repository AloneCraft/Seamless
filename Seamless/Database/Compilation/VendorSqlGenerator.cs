using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Compilation;

/// <summary>ネイティブの意味モデルからSQLを生成する。元SQLの定義は入力にしない。</summary>
public sealed class VendorSqlGenerator{
    internal static string ObjectSql(NativeQueryDefinition definition,IEnumerable<NativeQueryDefinition>? queries=null)=>new SqlServer.SqlServerWriter().Object(definition,queries??[]).Single();
    internal static string SelectSql(NativeQuery query)=>new SqlServer.SqlServerWriter().Query(query);
    public GeneratedVendorDatabase Generate(NativeDatabaseDefinition database,SqlVendor vendor){
        ArgumentNullException.ThrowIfNull(database);
        var diagnostics=ImmutableArray.CreateBuilder<NativeDiagnostic>();
        var statements=ImmutableArray.CreateBuilder<string>();
        var available=new HashSet<NativeTable>();
        var writer=SqlWriter.Create(vendor,new(null,database));
        var tableSchemas=database.Tables.Select(static table=>table.Schema).Distinct(StringComparer.Ordinal).ToArray();
        statements.AddRange(writer.Schemas(tableSchemas));
        foreach(var table in database.Tables){
            try{
                var primaryKey=PrimaryKey(table,writer,vendor);
                var columns=table.Columns.Select(c=>{
                    var nullable=" NOT NULL";if(c.IsNullable){nullable=" NULL";}
                    var storage=c is{FixedDecimalPrecision:{} precision,FixedDecimalScale:{} scale}
                        ?FormattableString.Invariant($"decimal({precision},{scale})"):writer.Type(c.ClrType,c.LogicalMaximumLength);
                    return "    "+writer.Quote(c.Name)+" "+storage+nullable;
                }).ToList();
                if(primaryKey is not null){columns.Add(primaryKey);}
                statements.Add("CREATE TABLE "+writer.Relation(table.Schema,table.Name)+" (\n"+string.Join(",\n",columns)+"\n);");
                available.Add(table);
            }catch(NotSupportedException error){diagnostics.Add(new("SQL_UNSUPPORTED_TYPE",error.Message,NativeDiagnosticSeverity.Unsupported,table.Name,null));}
        }
        // 断った表を使う物は、作れない文になるので出さない。
        var refused=database.Tables.Where(table=>!available.Contains(table)).Select(static table=>(table.Schema,table.Name)).ToHashSet();
        var beforeObjects=statements.Count;
        var queries=ImmutableArray.CreateBuilder<GeneratedVendorQuery>();
        foreach(var query in database.Queries){
            if(query.Query.Table is{} table&&!available.Contains(table)){diagnostics.Add(new("SQL_DEPENDENCY_UNAVAILABLE","The source table could not be exported.",NativeDiagnosticSeverity.Unsupported,query.Name,query.Source));continue;}
            if(PublishedSqlObjects.TablesUsedBy(query).Where(refused.Contains).Distinct().ToArray() is{Length:>0} missing){
                diagnostics.Add(new("SQL_DEPENDENCY_UNAVAILABLE",
                    $"書き出せない表 {string.Join(", ",missing.Select(static item=>item.Schema+"."+item.Name))} を使うため、書き出せません。",
                    NativeDiagnosticSeverity.Unsupported,query.Name,query.Source));
                continue;
            }
            try{
                writer.RequireForm(query.Plpgsql);
                if(query.TransactionalProcedure is not null||query.TableFunction is not null||query.RoleMaintenance is not null||query.PolicyRemoval is not null||query.PolicyApplication is not null||query.AuditMaintenance is not null||
                    query.TemporalReactivation is not null||query.TemporalDeactivation is not null||query.SimulationCleanup is not null||query.ColumnstoreMaintenance is not null
                    ||query.TransactionPartitionMaintenance is not null||query.FullTextConfiguration is not null||query.SimulationInstallation is not null
                    ||query.WarehouseInMemoryConfiguration is not null){
                    if(vendor!=SqlVendor.SqlServer){throw new NotSupportedException("This routine can only be generated for SQL Server.");}
                    var procedure=ObjectSql(query,database.Queries);
                    queries.Add(new(query.Name,procedure,query.Parameters));
                    statements.Add(procedure);
                    continue;
                }
                var sql=writer.SelectOf(query);
                var routine=writer.Routine(query,sql);
                queries.Add(new(query.Name,sql,query.Parameters));
                statements.AddRange(routine);
            }catch(NotSupportedException error){diagnostics.Add(new("SQL_UNSUPPORTED_QUERY",error.Message,NativeDiagnosticSeverity.Unsupported,query.Name,query.Source));}
        }
        var types=writer.TableTypes;
        statements.InsertRange(beforeObjects,[..writer.Schemas(types.Select(static type=>type.Schema).Distinct(StringComparer.Ordinal).Except(tableSchemas,StringComparer.Ordinal)),
            ..types.Select(static type=>type.Sql)]);
        statements.InsertRange(0,writer.Prerequisites(statements));
        return new(vendor,database.SourceFingerprint,string.Join("\n\n",statements),queries.ToImmutable(),diagnostics.ToImmutable()){Statements=statements.ToImmutable()};
    }

    private static string? PrimaryKey(NativeTable table,SqlWriter writer,SqlVendor vendor){
        if(table.SourceFeatures is null){
            if(table.PrimaryKey.Length==0){return null;}
            return "    PRIMARY KEY ("+string.Join(",",table.PrimaryKey.Select(writer.Quote))+")";
        }
        try{
            var options=new JsonSerializerOptions{UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
            using var payload=JsonDocument.Parse(table.SourceFeatures);
            var features=payload.RootElement;
            if(vendor!=SqlVendor.SqlServer||features.ValueKind!=JsonValueKind.Array||features.GetArrayLength()!=1){
                throw new NotSupportedException("Imported identity, defaults, computed columns or constraints require their exact SQL representation.");
            }
            var feature=features[0];
            if(feature.ValueKind!=JsonValueKind.Object||!feature.TryGetProperty("Kind",out var kind)
                ||kind.ValueKind!=JsonValueKind.String||kind.GetString()!="PrimaryKey"
                ||!feature.TryGetProperty("Definition",out var definition)||feature.EnumerateObject().Count()!=2){
                throw new NotSupportedException("The imported table contains unsupported constraint metadata.");
            }
            var key=definition.Deserialize<PrimaryKeyCatalog>(options);
            if(key is null||string.IsNullOrWhiteSpace(key.Name)||key.Columns is null||key.Columns.Count==0
                ||key.Columns.Any(static column=>column is null||string.IsNullOrWhiteSpace(column.Name))
                ||!key.Columns.Select(column=>column.Name).SequenceEqual(table.PrimaryKey,StringComparer.Ordinal)
                ||key.IndexType is not (null or 1 or 2)){
                throw new NotSupportedException("The imported primary key does not match the native table or its index type is unsupported.");
            }
            var name=string.Empty;
            if(!key.IsSystemNamed){name="CONSTRAINT "+writer.Quote(key.Name)+" ";}
            var indexType=string.Empty;
            if(key.IndexType==1){indexType=" CLUSTERED";}
            if(key.IndexType==2){indexType=" NONCLUSTERED";}
            var columns=key.Columns.Select(column=>{
                var direction=" ASC";
                if(column.IsDescending){direction=" DESC";}
                return writer.Quote(column.Name)+direction;
            });
            return "    "+name+"PRIMARY KEY"+indexType+" ("+string.Join(",",columns)+")";
        }catch(JsonException error){
            throw new NotSupportedException("The imported primary key metadata is invalid.",error);
        }
    }
}
