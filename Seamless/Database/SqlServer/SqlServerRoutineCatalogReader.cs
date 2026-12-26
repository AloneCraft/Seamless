using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;
namespace Seamless.Database.SqlServer;

internal static class SqlServerRoutineCatalogReader {
    private const string RoutineQuery="""
        SELECT routine_definition.object_id,schema_definition.name,routine_definition.name,
            routine_definition.type,OBJECT_DEFINITION(routine_definition.object_id),USER_NAME(COALESCE(routine_definition.principal_id,schema_definition.principal_id)),
            CAST(OBJECTPROPERTY(routine_definition.object_id,'IsSchemaBound') AS bit)
        FROM sys.objects AS routine_definition
        INNER JOIN sys.schemas AS schema_definition ON schema_definition.schema_id=routine_definition.schema_id
        WHERE routine_definition.is_ms_shipped=0
            AND routine_definition.type IN ('IF','TF','FN','FS','FT','P','PC')
        ORDER BY schema_definition.name,routine_definition.name,routine_definition.object_id;
        """;

    private const string ParameterQuery="""
        SELECT parameter_definition.object_id,parameter_definition.parameter_id,parameter_definition.name,
            COALESCE(system_type.name,declared_type.name),parameter_definition.max_length,
            parameter_definition.precision,parameter_definition.scale,parameter_definition.is_output,
            parameter_definition.is_nullable,declared_type.is_table_type,SCHEMA_NAME(declared_type.schema_id)
        FROM sys.parameters AS parameter_definition
        INNER JOIN sys.objects AS routine_definition ON routine_definition.object_id=parameter_definition.object_id
        INNER JOIN sys.types AS declared_type ON declared_type.user_type_id=parameter_definition.user_type_id
        LEFT JOIN sys.types AS system_type
            ON system_type.user_type_id=declared_type.system_type_id
            AND system_type.user_type_id=system_type.system_type_id
        WHERE routine_definition.is_ms_shipped=0
            AND routine_definition.type IN ('IF','TF','FN','FS','FT','P','PC')
        ORDER BY parameter_definition.object_id,parameter_definition.parameter_id;
        """;

    private const string ResultQuery="""
        SELECT routine_definition.object_id,result_column.column_id,result_column.name,
            COALESCE(system_type.name,declared_type.name),result_column.max_length,
            result_column.precision,result_column.scale,result_column.is_nullable
        FROM sys.objects AS routine_definition
        INNER JOIN sys.columns AS result_column ON result_column.object_id=routine_definition.object_id
        INNER JOIN sys.types AS declared_type ON declared_type.user_type_id=result_column.user_type_id
        LEFT JOIN sys.types AS system_type
            ON system_type.user_type_id=declared_type.system_type_id
            AND system_type.user_type_id=system_type.system_type_id
        WHERE routine_definition.is_ms_shipped=0 AND routine_definition.type IN ('IF','TF','FT')
        ORDER BY routine_definition.object_id,result_column.column_id;
        """;

    public static async Task<IReadOnlyList<RoutineCatalog>> ReadAsync(
        SqlConnection connection,
        CancellationToken cancellationToken,bool analyzeRoutines=true,bool retainUnsupportedRoutines=false)=>
        await ReadAsync(connection,cancellationToken,analyzeRoutines,retainUnsupportedRoutines,null).ConfigureAwait(false);

    internal static async Task<IReadOnlyList<RoutineCatalog>> ReadAsync(
        SqlConnection connection,CancellationToken cancellationToken,bool analyzeRoutines,bool retainUnsupportedRoutines,string? databaseCollation){
        var builders=new Dictionary<int,RoutineBuilder>();
        await using(var command=new SqlCommand(RoutineQuery,connection)) {
            await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                var objectId=reader.GetInt32(0);
                builders.Add(objectId,new(objectId,reader.GetString(1),reader.GetString(2),
                    MapKind(reader.GetString(3).Trim()),reader.IsDBNull(4)?null:reader.GetString(4),reader.GetString(3).Trim()));
                builders[objectId].OwnerName=reader.IsDBNull(5)?null:reader.GetString(5);
                builders[objectId].IsSchemaBound=!reader.IsDBNull(6)&&reader.GetBoolean(6);
            }
        }
        await using(var command=new SqlCommand(ParameterQuery,connection)) {
            await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                if(!builders.TryGetValue(reader.GetInt32(0),out var routine)) {
                    continue;
                }
                var parameterId=reader.GetInt32(1);
                var isTableValued=reader.GetBoolean(9);
                var type=isTableValued
                    ?new DatabaseType(DatabaseTypeKind.Object,true)
                    :SqlServerTypeMapper.Map(reader.GetString(3),reader.GetBoolean(8),reader.GetInt16(4),
                        reader.GetByte(5),reader.GetByte(6));
                if(parameterId==0) {
                    routine.ReturnType=type;
                } else {
                    routine.Parameters.Add(new(parameterId,reader.IsDBNull(2)?$"parameter{parameterId}":reader.GetString(2),
                        type,reader.GetBoolean(7),isTableValued){TableType=isTableValued?new(reader.GetString(10),reader.GetString(3)):null});
                }
            }
        }
        await using(var command=new SqlCommand(ResultQuery,connection)) {
            await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                if(!builders.TryGetValue(reader.GetInt32(0),out var routine)) {
                    continue;
                }
                routine.ResultColumns.Add(new(reader.GetInt32(1)-1,reader.GetString(2),
                    SqlServerTypeMapper.Map(reader.GetString(3),reader.GetBoolean(7),reader.GetInt16(4),
                        reader.GetByte(5),reader.GetByte(6)),false));
            }
        }
        return builders.Values.OrderBy(static value=>value.SchemaName,StringComparer.Ordinal)
            .ThenBy(static value=>value.Name,StringComparer.Ordinal)
            .Select(value=>PrepareRoutine(value.Build(),analyzeRoutines,retainUnsupportedRoutines,databaseCollation)).ToArray();
    }

    internal static RoutineCatalog PrepareRoutine(RoutineCatalog routine,bool analyzeRoutines,bool retainUnsupportedRoutines,string? databaseCollation=null,bool keepsDecimals=false) {
        if(!analyzeRoutines){routine=routine with{HasMutation=routine.Kind==RoutineKind.StoredProcedure};}
        else if(routine.Definition is{} definition){
            try{
                var analysis=SqlServerRoutineAnalyzer.Analyze(definition);
                routine=routine with{HasMutation=analysis.HasMutation,ResultSetCount=analysis.ResultSetCount,ReturnCount=analysis.ReturnCount,RelationalAlgebra=analysis.RelationalAlgebra};
            }catch(Exception error) when(retainUnsupportedRoutines&&(error is NotSupportedException or FormatException)){
                // 元 SQL の保存・書き戻しはできるが、解析できないルーチンは実行用の C# に変換しない。
                return routine with{HasMutation=true,CompilationDiagnostic=error.Message};
            }
        }
        if(SqlServerRoutineCompiler.TryCompile(routine,databaseCollation,out var implementation,out var reason,keepsDecimals)){return routine with{Implementation=implementation};}
        return routine with{CompilationDiagnostic=reason};
    }

    private static RoutineKind MapKind(string type)=>type switch {
        "IF" or "TF" or "FT"=>RoutineKind.TableFunction,
        "FN" or "FS"=>RoutineKind.ScalarFunction,
        "P" or "PC"=>RoutineKind.StoredProcedure,
        _=>throw new ArgumentOutOfRangeException(nameof(type),type,"Unsupported SQL Server routine type."),
    };

    private sealed class RoutineBuilder(int objectId,string schemaName,string name,RoutineKind kind,string? definition,string sourceObjectType) {
        public int ObjectId { get; }=objectId;
        public string SchemaName { get; }=schemaName;
        public string Name { get; }=name;
        public RoutineKind Kind { get; }=kind;
        public string SourceObjectType{get;}=sourceObjectType;
        public string? Definition { get; }=definition;
        public string? OwnerName { get; set; }
        public bool IsSchemaBound {get;set;}
        public DatabaseType? ReturnType { get; set; }
        public List<ParameterCatalog> Parameters { get; }=[];
        public List<ColumnCatalog> ResultColumns { get; }=[];
        public RoutineCatalog Build()=>new(this.SchemaName,this.Name,this.Kind,this.ReturnType,
            this.Parameters.OrderBy(static value=>value.Ordinal).ToArray(),
            this.ResultColumns.OrderBy(static value=>value.Ordinal).ToArray(),this.Definition,
            false,0,0){SourceObjectType=this.SourceObjectType,OwnerName=this.OwnerName,IsSchemaBound=this.IsSchemaBound};
    }
}
