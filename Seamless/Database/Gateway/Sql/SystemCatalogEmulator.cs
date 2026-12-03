using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Sql;

public static partial class SystemCatalogEmulator{
    internal const int ProfileEngineEdition=3;
    internal const int ProfileDboSchemaId=1;

    internal static Dictionary<string,int> CreateSchemaIds()=>new(StringComparer.OrdinalIgnoreCase){{"dbo",ProfileDboSchemaId},{"sys",4}};
    internal static int AddSchemaId(Dictionary<string,int> schemas,string name){
        var id=schemas.Count+3;
        schemas.Add(name,id);
        return id;
    }
    internal const int ProfileHadrEnabled=0;
    internal static string PropertySqlLiteral(string name){
        var property=EmulateServerPropertyQuery("SELECT SERVERPROPERTY(N'"+name.Replace("'","''",StringComparison.Ordinal)+"')");
        var column=property.Columns[0];var value=property.Rows.Single()[0];var type=column.SqlTypeName;
        if(column.ClrType==typeof(string)){type+="("+(column.MaximumLength??128).ToString(global::System.Globalization.CultureInfo.InvariantCulture)+")";}
        var literal="NULL";
        if(value is string text){literal="N'"+text.Replace("'","''",StringComparison.Ordinal)+"'";}
        else if(value is int number){literal=number.ToString(global::System.Globalization.CultureInfo.InvariantCulture);}
        else if(value is not null){throw new NotSupportedException("Unsupported catalog server-property value.");}
        return "CAST("+literal+" AS "+type+")";
    }
    public static bool TryEmulateBatch(string sql,IDatabaseAdapter adapter,out IReadOnlyList<QueryResult> results){
        var normalized=NormalizeSql(sql);

        // SSMS の接続時バッチの検出:
        // DECLARE @edition sysname; ... SELECT ... DatabaseEngineType ... select host_platform from sys.dm_os_host_info ... CONNECTIONPROPERTY ...
        if(SqlServerConnectionProbes.IsConnectionInitializationSql(sql)){
            var resList=new List<QueryResult>();

            // 1. サーバープロパティの SELECT 結果
            resList.Add(EmulateServerPropertyQuery(sql));

            // 2. sys.dm_os_host_info の SELECT 結果
            var hostCols=new[]{
                new ColumnMetadata("host_platform",typeof(string),"nvarchar",false,false,0),
                new ColumnMetadata("host_distribution",typeof(string),"nvarchar",false,false,1),
                new ColumnMetadata("host_release",typeof(string),"nvarchar",false,false,2),
                new ColumnMetadata("host_service_pack_level",typeof(string),"nvarchar",false,false,3),
                new ColumnMetadata("os_architecture",typeof(int),"int",false,false,4),
                new ColumnMetadata("host_sku",typeof(int),"int",false,false,5),
                new ColumnMetadata("os_language_version",typeof(int),"int",false,false,6)
            };
            var hostRows=new[]{
                new object?[]{"Windows","Microsoft Windows 11 Pro","10.0.22631","",64,48,1041}
            };
            resList.Add(new QueryResult(hostCols,hostRows,1));

            // 3. CONNECTIONPROPERTY('net_transport') の SELECT 結果
            var connCols=new[]{
                new ColumnMetadata("ConnectionProtocol",typeof(string),"nvarchar",false,false,0)
            };
            var connRows=new[]{
                new object?[]{"TCP"}
            };
            resList.Add(new QueryResult(connCols,connRows,1));

            results=resList;
            return true;
        }else{
        }

        if(TryEmulate(sql,adapter,out var singleResult)){
            results=new[]{singleResult};
            return true;
        }else{
        }

        results=Array.Empty<QueryResult>();
        return false;
    }

    public static bool TryEmulate(string sql,IDatabaseAdapter adapter,out QueryResult result){
        var normalized=NormalizeSql(sql);

        if(normalized.Contains("#SVer",StringComparison.OrdinalIgnoreCase)&&SqlServerConnectionProbes.IsServerInformationSql(sql)){
            // SSMS の SMO によるサーバー情報取得クエリ
            var cols=new[]{
                new ColumnMetadata("Server_Name",typeof(string),"nvarchar",false,false,0),
                new ColumnMetadata("Server_Urn",typeof(string),"nvarchar",false,false,1),
                new ColumnMetadata("Server_ServerType",typeof(int),"int",true,false,2),
                new ColumnMetadata("Server_Status",typeof(int),"int",false,false,3),
                new ColumnMetadata("Server_IsContainedAuthentication",typeof(int),"int",false,false,4),
                new ColumnMetadata("VersionMajor",typeof(int),"int",false,false,5),
                new ColumnMetadata("VersionMinor",typeof(int),"int",false,false,6),
                new ColumnMetadata("BuildNumber",typeof(int),"int",false,false,7),
                new ColumnMetadata("IsSingleUser",typeof(bool),"bit",false,false,8),
                new ColumnMetadata("Edition",typeof(string),"nvarchar",false,false,9),
                new ColumnMetadata("EngineEdition",typeof(int),"int",false,false,10),
                new ColumnMetadata("IsXTPSupported",typeof(bool),"bit",false,false,11),
                new ColumnMetadata("VersionString",typeof(string),"nvarchar",false,false,12),
                new ColumnMetadata("HostPlatform",typeof(string),"nvarchar",false,false,13),
                new ColumnMetadata("IsFullTextInstalled",typeof(bool),"bit",false,false,14)
            };
            var rows=new[]{
                new object?[]{
                    "127.0.0.1,14333",
                    "Server[@Name='127.0.0.1,14333']",
                    null, // CAST(NULL AS int) in the captured management query
                    1,
                    0,
                    (int)SqlServerVersion.Major,
                    (int)SqlServerVersion.Minor,
                    (int)SqlServerVersion.Build,
                    false,
                    "Enterprise Edition (64-bit)",
                    3,
                    false,
                    SqlServerVersion.ProductVersion,
                    "Windows",
                    false
                }
            };
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.StartsWith("SET ",StringComparison.OrdinalIgnoreCase)){
            result=QueryResult.NonQuery(0);
            return true;
        }else{
        }

        if(normalized.StartsWith("USE ",StringComparison.OrdinalIgnoreCase)){
            result=QueryResult.NonQuery(0);
            return true;
        }else{
        }

        if(normalized.Contains("DB_NAME()",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{
                new ColumnMetadata("",typeof(string),"nvarchar",false,false,0)
            };
            var rows=new[]{
                new object?[]{adapter.DatabaseName}
            };
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("sysdac_instances",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{
                new ColumnMetadata("",typeof(int),"int",false,false,0)
            };
            var rows=new[]{
                new object?[]{0}
            };
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("SERVERPROPERTY",StringComparison.OrdinalIgnoreCase)||normalized.Contains("DatabaseEngineType",StringComparison.OrdinalIgnoreCase)){
            result=EmulateServerPropertyQuery(sql);
            return true;
        }else{
        }

        if(normalized.Contains("@@VERSION",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{new ColumnMetadata("",typeof(string),"nvarchar",false,false,0)};
            var rows=new[]{new object?[]{SqlServerVersion.Banner}};
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("@@MAX_PRECISION",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{new ColumnMetadata("",typeof(byte),"tinyint",false,false,0)};
            var rows=new[]{new object?[]{(byte)38}};
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("@@OPTIONS",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{new ColumnMetadata("",typeof(int),"int",false,false,0)};
            var rows=new[]{new object?[]{5496}};
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("sys.dm_os_host_info",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{
                new ColumnMetadata("host_platform",typeof(string),"nvarchar",false,false,0),
                new ColumnMetadata("host_distribution",typeof(string),"nvarchar",false,false,1),
                new ColumnMetadata("host_release",typeof(string),"nvarchar",false,false,2),
                new ColumnMetadata("host_service_pack_level",typeof(string),"nvarchar",false,false,3),
                new ColumnMetadata("os_architecture",typeof(int),"int",false,false,4),
                new ColumnMetadata("host_sku",typeof(int),"int",false,false,5),
                new ColumnMetadata("os_language_version",typeof(int),"int",false,false,6)
            };
            var rows=new[]{
                new object?[]{"Windows","Microsoft Windows 11 Pro","10.0.22631","",64,48,1041}
            };
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("has_dbaccess",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{new ColumnMetadata("",typeof(int),"int",false,false,0)};
            var rows=new[]{new object?[]{1}};
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("suser_sname",StringComparison.OrdinalIgnoreCase)||normalized.Contains("suser_name",StringComparison.OrdinalIgnoreCase)||normalized.Contains("user_name()",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{new ColumnMetadata("",typeof(string),"nvarchar",false,false,0)};
            var rows=new[]{new object?[]{"sa"}};
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("is_srvrolemember",StringComparison.OrdinalIgnoreCase)||normalized.Contains("is_rolemember",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{new ColumnMetadata("",typeof(int),"int",false,false,0)};
            var rows=new[]{new object?[]{1}};
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("databasepropertyex",StringComparison.OrdinalIgnoreCase)){
            var val="ONLINE";
            if(normalized.Contains("collation",StringComparison.OrdinalIgnoreCase)){
                val="Japanese_CI_AS";
            }else if(normalized.Contains("version",StringComparison.OrdinalIgnoreCase)){
                val="904";
            }else{
            }
            var cols=new[]{new ColumnMetadata("",typeof(string),"nvarchar",false,false,0)};
            var rows=new[]{new object?[]{val}};
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("fn_listextendedproperty",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{
                new ColumnMetadata("objtype",typeof(string),"nvarchar",false,false,0),
                new ColumnMetadata("objname",typeof(string),"nvarchar",false,false,1),
                new ColumnMetadata("name",typeof(string),"nvarchar",false,false,2),
                new ColumnMetadata("value",typeof(string),"nvarchar",false,false,3)
            };
            result=new QueryResult(cols,Array.Empty<object?[]>(),0);
            return true;
        }else{
        }

        if(normalized.Contains("fn_my_permissions",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{
                new ColumnMetadata("entity_name",typeof(string),"nvarchar",false,false,0),
                new ColumnMetadata("subentity_name",typeof(string),"nvarchar",false,false,1),
                new ColumnMetadata("permission_name",typeof(string),"nvarchar",false,false,2)
            };
            var rows=new[]{
                new object?[]{"server","","CONTROL SERVER"}
            };
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.Contains("sys.configurations",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{
                new ColumnMetadata("configuration_id",typeof(int),"int",false,false,0),
                new ColumnMetadata("name",typeof(string),"nvarchar",false,false,1),
                new ColumnMetadata("value",typeof(int),"int",false,false,2),
                new ColumnMetadata("minimum",typeof(int),"int",false,false,3),
                new ColumnMetadata("maximum",typeof(int),"int",false,false,4),
                new ColumnMetadata("value_in_use",typeof(int),"int",false,false,5),
                new ColumnMetadata("description",typeof(string),"nvarchar",false,false,6),
                new ColumnMetadata("is_dynamic",typeof(bool),"bit",false,false,7),
                new ColumnMetadata("is_advanced",typeof(bool),"bit",false,false,8)
            };
            result=new QueryResult(cols,Array.Empty<object?[]>(),0);
            return true;
        }else{
        }

        if(normalized.Contains("CONNECTIONPROPERTY",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{
                new ColumnMetadata("ConnectionProtocol",typeof(string),"nvarchar",false,false,0)
            };
            var rows=new[]{
                new object?[]{"TCP"}
            };
            result=new QueryResult(cols,rows,1);
            return true;
        }else{
        }

        if(normalized.StartsWith("USE ",StringComparison.OrdinalIgnoreCase)){
            result=QueryResult.NonQuery(0);
            return true;
        }else{
        }

        if(normalized.Contains("sys.databases",StringComparison.OrdinalIgnoreCase)){
            ColumnMetadata[] cols=[
                new ColumnMetadata("name",typeof(string),"nvarchar",false,false,0),
                new ColumnMetadata("database_id",typeof(int),"int",false,false,1),
                new ColumnMetadata("collation_name",typeof(string),"nvarchar",true,false,2),
                new ColumnMetadata("state",typeof(byte),"tinyint",false,false,3),
                new ColumnMetadata("state_desc",typeof(string),"nvarchar",false,false,4),
                new ColumnMetadata("compatibility_level",typeof(byte),"tinyint",false,false,5),
                new ColumnMetadata("is_read_only",typeof(bool),"bit",false,false,6),
                new ColumnMetadata("user_access",typeof(byte),"tinyint",false,false,7),
                new ColumnMetadata("user_access_desc",typeof(string),"nvarchar",false,false,8),
                new ColumnMetadata("is_cleanly_shutdown",typeof(bool),"bit",false,false,9),
                new ColumnMetadata("recovery_model",typeof(byte),"tinyint",false,false,10),
                new ColumnMetadata("recovery_model_desc",typeof(string),"nvarchar",false,false,11),
                new ColumnMetadata("catalog_collation_type",typeof(int),"int",true,false,12),
                new ColumnMetadata("catalog_collation_type_desc",typeof(string),"nvarchar",true,false,13,60),
                new ColumnMetadata("containment",typeof(byte),"tinyint",false,false,14),
                new ColumnMetadata("containment_desc",typeof(string),"nvarchar",false,false,15,60),
                new ColumnMetadata("is_distributor",typeof(bool),"bit",false,false,16),
                new ColumnMetadata("source_database_id",typeof(int),"int",true,false,17),
                ..SqlServerDatabaseOptionCatalog.Columns,
                new ColumnMetadata("is_fulltext_enabled",typeof(bool),"bit",false,false,43),
                new ColumnMetadata("is_ledger_on",typeof(bool),"bit",false,false,44),
                new ColumnMetadata("owner_sid",typeof(byte[]),"varbinary",false,false,45,85)
            ];
            var rows=new List<object?[]>{
                new object?[]{"master",1,"Japanese_CI_AS",(byte)0,"ONLINE",SqlServerVersion.CompatibilityLevel,false,(byte)0,"MULTI_USER",true,(byte)1,"FULL",0,"DATABASE_DEFAULT",(byte)0,"NONE",false,null},
                new object?[]{"tempdb",2,"Japanese_CI_AS",(byte)0,"ONLINE",SqlServerVersion.CompatibilityLevel,false,(byte)0,"MULTI_USER",true,(byte)1,"FULL",0,"DATABASE_DEFAULT",(byte)0,"NONE",false,null},
                new object?[]{adapter.DatabaseName,5,"Japanese_CI_AS",(byte)0,"ONLINE",SqlServerVersion.CompatibilityLevel,false,(byte)0,"MULTI_USER",true,(byte)1,"FULL",0,"DATABASE_DEFAULT",(byte)0,"NONE",false,null}
            };
            result=new QueryResult(cols,rows.Select(SqlServerDatabaseOptionCatalog.Expand),rows.Count);
            return true;
        }else{
        }

        if(normalized.Contains("sys.database_principals",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{
                new ColumnMetadata("name",typeof(string),"nvarchar",false,false,0),
                new ColumnMetadata("principal_id",typeof(int),"int",false,false,1),
                new ColumnMetadata("type",typeof(string),"char",false,false,2),
                new ColumnMetadata("type_desc",typeof(string),"nvarchar",false,false,3),
                new ColumnMetadata("default_schema_name",typeof(string),"nvarchar",true,false,4)
            };
            var rows=new List<object?[]>{
                new object?[]{"dbo",1,"S ","SQL_USER","dbo"},
                new object?[]{"guest",2,"S ","SQL_USER","guest"}
            };
            result=new QueryResult(cols,rows,rows.Count);
            return true;
        }else{
        }

        if(normalized.Contains("sys.database_role_members",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{
                new ColumnMetadata("role_principal_id",typeof(int),"int",false,false,0),
                new ColumnMetadata("member_principal_id",typeof(int),"int",false,false,1)
            };
            result=new QueryResult(cols,Array.Empty<object?[]>(),0);
            return true;
        }else{
        }

        foreach(var catalogName in new[]{"schemas","tables","columns","types","indexes","index_columns","views","objects","procedures","sql_modules","parameters"}){
            if(normalized.Contains("sys."+catalogName,StringComparison.OrdinalIgnoreCase)&&TryCatalog(catalogName,adapter,adapter.GetViews(),out result)){return true;}
        }
        if(normalized.Contains("sys.systypes",StringComparison.OrdinalIgnoreCase)&&TryCatalog("types",adapter,adapter.GetViews(),out result)){return true;}
        if(normalized.Contains("sys.all_views",StringComparison.OrdinalIgnoreCase)&&TryCatalog("views",adapter,adapter.GetViews(),out result)){return true;}
        if(normalized.Contains("sys.all_objects",StringComparison.OrdinalIgnoreCase)&&TryCatalog("objects",adapter,adapter.GetViews(),out result)){return true;}
        if(normalized.Contains("sys.all_columns",StringComparison.OrdinalIgnoreCase)&&TryCatalog("columns",adapter,adapter.GetViews(),out result)){return true;}
        if(normalized.Contains("sys.triggers",StringComparison.OrdinalIgnoreCase)||
           normalized.Contains("sys.foreign_keys",StringComparison.OrdinalIgnoreCase)||normalized.Contains("sys.foreign_key_columns",StringComparison.OrdinalIgnoreCase)||
           normalized.Contains("sys.key_constraints",StringComparison.OrdinalIgnoreCase)||normalized.Contains("sys.default_constraints",StringComparison.OrdinalIgnoreCase)||
           normalized.Contains("sys.check_constraints",StringComparison.OrdinalIgnoreCase)||normalized.Contains("sys.synonyms",StringComparison.OrdinalIgnoreCase)){
            var cols=new[]{new ColumnMetadata("name",typeof(string),"nvarchar",false,false,0),new ColumnMetadata("object_id",typeof(int),"int",false,false,1),new ColumnMetadata("schema_id",typeof(int),"int",false,false,2),new ColumnMetadata("type",typeof(string),"char",false,false,3),new ColumnMetadata("type_desc",typeof(string),"nvarchar",false,false,4)};
            result=new QueryResult(cols,Array.Empty<object?[]>(),0);return true;
        }

        result=QueryResult.Empty;
        return false;
    }

    // SERVERPROPERTY normally returns sql_variant; this SSMS compatibility path exposes its base type until variant wire support exists.
    private readonly record struct PropertyValue(Type Type,string SqlType,object? Value,int? Length=null,bool UntypedNull=false);

    private static QueryResult EmulateServerPropertyQuery(string sql){
        var parser=new TSql160Parser(true);
        var fragment=parser.Parse(new StringReader(sql),out var errors);
        if(errors.Count>0){throw new NotSupportedException("Unsupported server property SQL syntax.");}
        if(fragment is not TSqlScript script){throw new NotSupportedException("Server property SQL was not parsed.");}
        var evaluator=new PropertyExpressionEvaluator();QuerySpecification? select=null;
        foreach(var statement in script.Batches.SelectMany(batch=>batch.Statements)){
            if(statement is DeclareVariableStatement declaration){evaluator.Declare(declaration);continue;}
            if(statement is SetVariableStatement assignment){evaluator.Assign(assignment);continue;}
            if(statement is SelectStatement{QueryExpression:QuerySpecification query}){select=query;break;}
            throw new NotSupportedException("Unsupported server property setup: "+statement.GetType().Name);
        }
        if(select is null||select.FromClause is not null||select.WhereClause is not null){throw new NotSupportedException("Unsupported server property SELECT.");}
        var columns=new List<ColumnMetadata>();var values=new List<object?>();
        foreach(var element in select.SelectElements){
            if(element is not SelectScalarExpression item){throw new NotSupportedException("Unsupported server property projection.");}
            var value=evaluator.EvaluatePropertyExpression(item.Expression);var name=item.ColumnName?.Value??"";
            columns.Add(new ColumnMetadata(name,value.Type,value.SqlType,true,false,columns.Count,value.Length));
            values.Add(value.Value);
        }
        if(columns.Count==0){throw new NotSupportedException("Empty server property SELECT.");}
        return new QueryResult(columns,[values.ToArray()],1);
    }

    private sealed class PropertyExpressionEvaluator{
        private readonly Dictionary<string,PropertyValue>variables=new(StringComparer.OrdinalIgnoreCase);
        internal void Declare(DeclareVariableStatement statement){
            foreach(var declaration in statement.Declarations){
                if(declaration.Value is not null){throw new NotSupportedException("Variable initializers are not supported in server property setup.");}
                var type=ConvertProperty(new(typeof(string),"nvarchar",null,128),declaration.DataType);
                if(!this.variables.TryAdd(declaration.VariableName.Value,type)){throw new NotSupportedException("Duplicate server property variable.");}
            }
        }
        internal void Assign(SetVariableStatement statement){
            if(statement.AssignmentKind!=AssignmentKind.Equals||statement.FunctionCallExists||!this.variables.TryGetValue(statement.Variable.Name,out var type)){throw new NotSupportedException("Unsupported server property variable assignment.");}
            this.variables[statement.Variable.Name]=ConvertPropertyValue(this.EvaluatePropertyExpression(statement.Expression),type);
        }
    internal PropertyValue EvaluatePropertyExpression(ScalarExpression expression){
        switch(expression){
            case ParenthesisExpression parenthesis:return EvaluatePropertyExpression(parenthesis.Expression);
            case NullLiteral:return new(typeof(string),"nvarchar",null,128,true);
            case StringLiteral text:return new(typeof(string),text.IsNational?"nvarchar":"varchar",text.Value,Math.Max(1,text.Value.Length));
            case IntegerLiteral integer:return new(typeof(int),"int",int.Parse(integer.Value,global::System.Globalization.CultureInfo.InvariantCulture));
            case VariableReference variable:return this.variables.TryGetValue(variable.Name,out var value)?value:throw new NotSupportedException("Unknown server property variable.");
            case GlobalVariableExpression global when string.Equals(global.Name,"@@MICROSOFTVERSION",StringComparison.OrdinalIgnoreCase):return new(typeof(int),"int",0x100003E8);
            case GlobalVariableExpression global when string.Equals(global.Name,"@@VERSION",StringComparison.OrdinalIgnoreCase):return new(typeof(string),"nvarchar",SqlServerVersion.Banner,128);
            case FunctionCall function when string.Equals(function.FunctionName.Value,"SERVERPROPERTY",StringComparison.OrdinalIgnoreCase):
                if(function.Parameters.Count!=1||function.Parameters[0] is not StringLiteral property){throw new NotSupportedException("SERVERPROPERTY requires a literal property name.");}
                return Property(property.Value);
            case CastCall cast:return ConvertProperty(EvaluatePropertyExpression(cast.Parameter),cast.DataType);
            case ConvertCall convert when convert.Style is null:return ConvertProperty(EvaluatePropertyExpression(convert.Parameter),convert.DataType);
            case SearchedCaseExpression conditional:{
                var candidates=conditional.WhenClauses.Select(item=>EvaluatePropertyExpression(item.ThenExpression)).ToList();
                if(conditional.ElseExpression is not null){candidates.Add(EvaluatePropertyExpression(conditional.ElseExpression));}
                var type=PropertyCaseType(candidates);
                for(var i=0;i<conditional.WhenClauses.Count;i++){if(EvaluatePropertyPredicate(conditional.WhenClauses[i].WhenExpression)==true){return ConvertPropertyValue(candidates[i],type);}}
                if(conditional.ElseExpression is not null){return ConvertPropertyValue(candidates[^1],type);}
                return type with{Value=null};
            }
            case SimpleCaseExpression conditional:{
                var input=EvaluatePropertyExpression(conditional.InputExpression);var candidates=conditional.WhenClauses.Select(item=>EvaluatePropertyExpression(item.ThenExpression)).ToList();
                if(conditional.ElseExpression is not null){candidates.Add(EvaluatePropertyExpression(conditional.ElseExpression));}
                var type=PropertyCaseType(candidates);
                for(var i=0;i<conditional.WhenClauses.Count;i++){if(PropertyEqual(input,EvaluatePropertyExpression(conditional.WhenClauses[i].WhenExpression))==true){return ConvertPropertyValue(candidates[i],type);}}
                if(conditional.ElseExpression is not null){return ConvertPropertyValue(candidates[^1],type);}
                return type with{Value=null};
            }
            default:throw new NotSupportedException("Unsupported server property expression: "+expression.GetType().Name);
        }
    }
    private static PropertyValue Property(string name)=>name.ToUpperInvariant() switch{
        "ENGINEEDITION"=>new(typeof(int),"int",ProfileEngineEdition),
        "PRODUCTVERSION"=>new(typeof(string),"nvarchar",SqlServerVersion.ProductVersion,128),
        "PRODUCTMAJORVERSION"=>new(typeof(string),"nvarchar",SqlServerVersion.Major.ToString(),128),
        "PRODUCTMINORVERSION"=>new(typeof(string),"nvarchar",SqlServerVersion.Minor.ToString(),128),
        "PRODUCTBUILD"=>new(typeof(string),"nvarchar",SqlServerVersion.Build.ToString(),128),
        "PRODUCTLEVEL"=>new(typeof(string),"nvarchar","RTM",128),
        "EDITION"=>new(typeof(string),"nvarchar","Enterprise Edition (64-bit)",128),
        "INSTANCENAME"=>new(typeof(string),"nvarchar",null,128),
        "SERVERNAME" or "MACHINENAME"=>new(typeof(string),"nvarchar","127.0.0.1,14333",128),
        "ISHADRENABLED"=>new(typeof(int),"int",ProfileHadrEnabled),
        "ISCLUSTERED" or "ISSINGLEUSER" or "ISFULLTEXTINSTALLED" or "ISXTPSUPPORTED" or "ISPOLYBASEINSTALLED"=>new(typeof(int),"int",0),
        "COLLATION"=>new(typeof(string),"nvarchar","Japanese_CI_AS",128),
        _=>new(typeof(string),"nvarchar",null,128)
    };
    private static PropertyValue ConvertProperty(PropertyValue input,DataTypeReference dataType){
        if(dataType is UserDataTypeReference user&&string.Equals(user.Name.BaseIdentifier.Value,"sysname",StringComparison.OrdinalIgnoreCase)&&user.Name.Identifiers.Count==1){return ConvertPropertyValue(input,new(typeof(string),"nvarchar",null,128));}
        if(dataType is not SqlDataTypeReference sql){throw new NotSupportedException("Unsupported server property CAST target.");}
        var type=sql.SqlDataTypeOption switch{
            SqlDataTypeOption.Bit=>new PropertyValue(typeof(bool),"bit",null),
            SqlDataTypeOption.Int=>new PropertyValue(typeof(int),"int",null),
            SqlDataTypeOption.BigInt=>new PropertyValue(typeof(long),"bigint",null),
            SqlDataTypeOption.NVarChar or SqlDataTypeOption.NChar=>new PropertyValue(typeof(string),sql.SqlDataTypeOption==SqlDataTypeOption.NChar?"nchar":"nvarchar",null,PropertyLength(sql)),
            SqlDataTypeOption.VarChar or SqlDataTypeOption.Char=>new PropertyValue(typeof(string),sql.SqlDataTypeOption==SqlDataTypeOption.Char?"char":"varchar",null,PropertyLength(sql)),
            _=>throw new NotSupportedException("Unsupported server property CAST target: "+sql.SqlDataTypeOption)
        };
        return ConvertPropertyValue(input,type);
    }
    private static int PropertyLength(SqlDataTypeReference type){
        if(type.Parameters.Count==0){return 30;}
        if(type.Parameters.Count!=1||type.Parameters[0] is not IntegerLiteral length||!int.TryParse(length.Value,out var result)||result<1||result>4000){throw new NotSupportedException("Unsupported server property string length.");}
        return result;
    }
    private static PropertyValue ConvertPropertyValue(PropertyValue value,PropertyValue target){
        if(value.Value is null){return target with{Value=null};}
        object converted=target.Type==typeof(bool)?Convert.ToBoolean(value.Value,global::System.Globalization.CultureInfo.InvariantCulture):
            target.Type==typeof(int)?Convert.ToInt32(value.Value,global::System.Globalization.CultureInfo.InvariantCulture):
            target.Type==typeof(long)?Convert.ToInt64(value.Value,global::System.Globalization.CultureInfo.InvariantCulture):
            Convert.ToString(value.Value,global::System.Globalization.CultureInfo.InvariantCulture)!;
        if(converted is string text&&target.Length is int length&&text.Length>length){converted=text[..length];}
        return target with{Value=converted};
    }
    private static PropertyValue PropertyCaseType(IReadOnlyList<PropertyValue> values){
        var nonNull=values.Where(value=>!value.UntypedNull).ToArray();
        if(nonNull.Length==0){throw new NotSupportedException("CASE requires a typed result.");}
        if(nonNull.Any(value=>value.Type==typeof(long))){return new(typeof(long),"bigint",null);}
        if(nonNull.Any(value=>value.Type==typeof(int))){return new(typeof(int),"int",null);}
        if(nonNull.Any(value=>value.Type==typeof(bool))){return new(typeof(bool),"bit",null);}
        var sqlType=nonNull.Any(value=>value.SqlType is "nvarchar" or "nchar")?"nvarchar":"varchar";
        return new(typeof(string),sqlType,null,nonNull.Max(value=>value.Length??128));
    }
    private static bool? PropertyEqual(PropertyValue left,PropertyValue right){
        if(left.Value is null||right.Value is null){return null;}
        if(left.Type==typeof(string)&&right.Type==typeof(string)){return string.Equals((string)left.Value,(string)right.Value,StringComparison.OrdinalIgnoreCase);}
        return Convert.ToInt64(left.Value,global::System.Globalization.CultureInfo.InvariantCulture)==Convert.ToInt64(right.Value,global::System.Globalization.CultureInfo.InvariantCulture);
    }
    private bool? EvaluatePropertyPredicate(BooleanExpression expression){
        switch(expression){
            case BooleanParenthesisExpression p:return EvaluatePropertyPredicate(p.Expression);
            case BooleanNotExpression n:return !EvaluatePropertyPredicate(n.Expression);
            case BooleanIsNullExpression n:return (EvaluatePropertyExpression(n.Expression).Value is null)!=n.IsNot;
            case BooleanBinaryExpression b:{var left=EvaluatePropertyPredicate(b.FirstExpression);var right=EvaluatePropertyPredicate(b.SecondExpression);return b.BinaryExpressionType==BooleanBinaryExpressionType.And?left&right:left|right;}
            case LikePredicate like:{
                if(like.EscapeExpression is not null){throw new NotSupportedException("Unsupported server property LIKE escape.");}
                var text=EvaluatePropertyExpression(like.FirstExpression).Value as string;
                var pattern=EvaluatePropertyExpression(like.SecondExpression).Value as string;
                if(text is null||pattern is null){return null;}
                if(!pattern.EndsWith('%')||pattern[..^1].Contains('%')||pattern.Contains('_')||pattern.Contains('[')){throw new NotSupportedException("Unsupported server property LIKE pattern.");}
                var matches=text.StartsWith(pattern[..^1],StringComparison.OrdinalIgnoreCase);return like.NotDefined?!matches:matches;
            }
            case BooleanComparisonExpression c:{
                if(c.ComparisonType is not (BooleanComparisonType.Equals or BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation)){throw new NotSupportedException("Unsupported server property comparison.");}
                var equal=PropertyEqual(EvaluatePropertyExpression(c.FirstExpression),EvaluatePropertyExpression(c.SecondExpression));
                return c.ComparisonType==BooleanComparisonType.Equals?equal:!equal;
            }
            default:throw new NotSupportedException("Unsupported server property predicate: "+expression.GetType().Name);
        }
    }

    }

    private static string NormalizeSql(string sql){
        if(string.IsNullOrWhiteSpace(sql)){
            return string.Empty;
        }else{
            return sql.Trim();
        }
    }

    public static QueryResult EmulateScalarSelect(string sql,IDatabaseAdapter adapter){
        var parser=new TSql160Parser(true);
        using var reader=new StringReader(sql);
        var fragment=parser.Parse(reader,out _);

        var cols=new List<ColumnMetadata>();
        var rowValues=new List<object?>();

        if(fragment is TSqlScript script){
            foreach(var batch in script.Batches){
                foreach(var statement in batch.Statements){
                    if(statement is SelectStatement sel&&sel.QueryExpression is QuerySpecification qs){
                        var idx=0;
                        foreach(var se in qs.SelectElements){
                            var colName=$"Col_{idx}";
                            object? val=1;
                            if(se is SelectScalarExpression sse){
                                if(sse.ColumnName is not null){
                                    colName=sse.ColumnName.Value;
                                }else if(sse.Expression is ColumnReferenceExpression cre){
                                    colName=cre.MultiPartIdentifier.Identifiers.Last().Value;
                                }else{
                                }
                                val=EvaluateScalarExpression(sse.Expression,adapter);
                            }else{
                            }
                            var clrType=val?.GetType()??typeof(int);
                            var sqlTypeName=clrType==typeof(string)?"nvarchar":(clrType==typeof(bool)?"bit":"int");
                            cols.Add(new ColumnMetadata(colName,clrType,sqlTypeName,false,false,idx));
                            rowValues.Add(val);
                            idx++;
                        }
                        if(cols.Count>0){
                            break;
                        }else{
                        }
                    }else{
                    }
                }
                if(cols.Count>0){
                    break;
                }else{
                }
            }
        }else{
        }

        if(cols.Count==0){
            cols.Add(new ColumnMetadata("",typeof(int),"int",false,false,0));
            rowValues.Add(1);
        }else{
        }

        return new QueryResult(cols,new List<object?[]>{rowValues.ToArray()},1);
    }

    private static object? EvaluateScalarExpression(ScalarExpression expr,IDatabaseAdapter adapter){
        if(expr is IntegerLiteral il){
            return int.TryParse(il.Value,out var v)?v:1;
        }else if(expr is StringLiteral sl){
            return sl.Value;
        }else if(expr is FunctionCall fc){
            var funcName=fc.FunctionName.Value;
            if(string.Equals(funcName,"has_dbaccess",StringComparison.OrdinalIgnoreCase)){
                return 1;
            }else if(string.Equals(funcName,"suser_sname",StringComparison.OrdinalIgnoreCase)||string.Equals(funcName,"suser_name",StringComparison.OrdinalIgnoreCase)){
                return "sa";
            }else if(string.Equals(funcName,"db_name",StringComparison.OrdinalIgnoreCase)){
                return adapter.DatabaseName;
            }else if(string.Equals(funcName,"is_srvrolemember",StringComparison.OrdinalIgnoreCase)||string.Equals(funcName,"is_rolemember",StringComparison.OrdinalIgnoreCase)){
                return 1;
            }else{
                return 1;
            }
        }else if(expr is GlobalVariableExpression gve){
            var varName=gve.Name;
            if(string.Equals(varName,"@@version",StringComparison.OrdinalIgnoreCase)){
                return SqlServerVersion.Banner;
            }else if(string.Equals(varName,"@@options",StringComparison.OrdinalIgnoreCase)){
                return 5496;
            }else{
                return 1;
            }
        }else{
            return 1;
        }
    }

    // 各カタログで同じ順序から ID を作り、世代内の参照を一致させる。
    private static readonly string[] MetadataSchemas=["INFORMATION_SCHEMA","DEFINITION_SCHEMA"];
    private static readonly SqlType MetadataText=new("nvarchar",typeof(string),128);
    private static readonly SqlType MetadataBody=new("nvarchar",typeof(string),-1);
    private static readonly SqlType MetadataTimestamp=new("datetime2",typeof(DateTime),Scale:7);
    private static readonly Dictionary<string,(string Name,SqlType Type,bool Nullable)[]> MetadataViews=new(StringComparer.OrdinalIgnoreCase){
        ["INFORMATION_SCHEMA_CATALOG_NAME"]=[("CATALOG_NAME",MetadataText,false)],
        ["CATALOG_NAME"]=[("CATALOG_NAME",MetadataText,false)],
        ["ENABLED_ROLES"]=[("ROLE_NAME",MetadataText,false)],
        ["SCHEMATA"]=[
            ("CATALOG_NAME",MetadataText,false),("SCHEMA_NAME",MetadataText,false),("SCHEMA_OWNER",MetadataText,true),
            ("DEFAULT_CHARACTER_SET_CATALOG",MetadataText,true),("DEFAULT_CHARACTER_SET_SCHEMA",MetadataText,true),
            ("DEFAULT_CHARACTER_SET_NAME",MetadataText,true),("SQL_PATH",MetadataBody,true)
        ],
        ["TABLES"]=[
            ("TABLE_CATALOG",MetadataText,false),("TABLE_SCHEMA",MetadataText,false),("TABLE_NAME",MetadataText,false),("TABLE_TYPE",MetadataText,false),
            ("SELF_REFERENCING_COLUMN_NAME",MetadataText,true),("REFERENCE_GENERATION",MetadataText,true),
            ("USER_DEFINED_TYPE_CATALOG",MetadataText,true),("USER_DEFINED_TYPE_SCHEMA",MetadataText,true),("USER_DEFINED_TYPE_NAME",MetadataText,true),
            ("IS_INSERTABLE_INTO",MetadataText,false),("IS_TYPED",MetadataText,false),("COMMIT_ACTION",MetadataText,true)
        ],
        ["VIEWS"]=[
            ("TABLE_CATALOG",MetadataText,false),("TABLE_SCHEMA",MetadataText,false),("TABLE_NAME",MetadataText,false),
            ("VIEW_DEFINITION",MetadataBody,true),("CHECK_OPTION",MetadataText,false),("IS_UPDATABLE",MetadataText,false),
            ("INSERTABLE_INTO",MetadataText,false),("IS_TRIGGER_UPDATABLE",MetadataText,false),
            ("IS_TRIGGER_DELETABLE",MetadataText,false),("IS_TRIGGER_INSERTABLE_INTO",MetadataText,false)
        ],
        ["VIEW_TABLE_USAGE"]=[
            ("VIEW_CATALOG",MetadataText,false),("VIEW_SCHEMA",MetadataText,false),("VIEW_NAME",MetadataText,false),
            ("TABLE_CATALOG",MetadataText,false),("TABLE_SCHEMA",MetadataText,false),("TABLE_NAME",MetadataText,false)
        ],
        ["VIEW_COLUMN_USAGE"]=[
            ("VIEW_CATALOG",MetadataText,false),("VIEW_SCHEMA",MetadataText,false),("VIEW_NAME",MetadataText,false),
            ("TABLE_CATALOG",MetadataText,false),("TABLE_SCHEMA",MetadataText,false),("TABLE_NAME",MetadataText,false),
            ("COLUMN_NAME",MetadataText,false)
        ],
        ["COLUMNS"]=[
            ("TABLE_CATALOG",MetadataText,false),("TABLE_SCHEMA",MetadataText,false),("TABLE_NAME",MetadataText,false),
            ("COLUMN_NAME",MetadataText,false),("ORDINAL_POSITION",SqlType.Int,false),
            ("COLUMN_DEFAULT",MetadataBody,true),("IS_NULLABLE",MetadataText,false),
            ("DATA_TYPE",MetadataText,false),("CHARACTER_MAXIMUM_LENGTH",SqlType.Int,true),
            ("CHARACTER_OCTET_LENGTH",SqlType.Int,true),("NUMERIC_PRECISION",SqlType.Int,true),
            ("NUMERIC_PRECISION_RADIX",SqlType.Int,true),("NUMERIC_SCALE",SqlType.Int,true),("DATETIME_PRECISION",SqlType.Int,true),
            ("INTERVAL_TYPE",MetadataText,true),("INTERVAL_PRECISION",SqlType.Int,true),
            ("CHARACTER_SET_CATALOG",MetadataText,true),("CHARACTER_SET_SCHEMA",MetadataText,true),("CHARACTER_SET_NAME",MetadataText,true),
            ("COLLATION_CATALOG",MetadataText,true),("COLLATION_SCHEMA",MetadataText,true),("COLLATION_NAME",MetadataText,true),
            ("DOMAIN_CATALOG",MetadataText,true),("DOMAIN_SCHEMA",MetadataText,true),("DOMAIN_NAME",MetadataText,true),
            ("UDT_CATALOG",MetadataText,true),("UDT_SCHEMA",MetadataText,true),("UDT_NAME",MetadataText,true),
            ("SCOPE_CATALOG",MetadataText,true),("SCOPE_SCHEMA",MetadataText,true),("SCOPE_NAME",MetadataText,true),
            ("MAXIMUM_CARDINALITY",SqlType.BigInt,true),("DTD_IDENTIFIER",MetadataText,true),
            ("IS_SELF_REFERENCING",MetadataText,false),("IS_IDENTITY",MetadataText,false),("IDENTITY_GENERATION",MetadataText,true),
            ("IDENTITY_START",MetadataText,true),("IDENTITY_INCREMENT",MetadataText,true),
            ("IDENTITY_MAXIMUM",MetadataText,true),("IDENTITY_MINIMUM",MetadataText,true),("IDENTITY_CYCLE",MetadataText,true),
            ("IS_GENERATED",MetadataText,false),("GENERATION_EXPRESSION",MetadataBody,true),("IS_SYSTEM_TIME_PERIOD_START",MetadataText,false),
            ("IS_SYSTEM_TIME_PERIOD_END",MetadataText,false),("SYSTEM_TIME_PERIOD_TIMESTAMP_GENERATION",MetadataText,true),
            ("IS_UPDATABLE",MetadataText,false),("DECLARED_DATA_TYPE",MetadataText,true),
            ("DECLARED_NUMERIC_PRECISION",SqlType.Int,true),("DECLARED_NUMERIC_SCALE",SqlType.Int,true)
        ],
        ["TABLE_CONSTRAINTS"]=[
            ("CONSTRAINT_CATALOG",MetadataText,false),("CONSTRAINT_SCHEMA",MetadataText,false),("CONSTRAINT_NAME",MetadataText,false),
            ("TABLE_CATALOG",MetadataText,false),("TABLE_SCHEMA",MetadataText,false),("TABLE_NAME",MetadataText,false),
            ("CONSTRAINT_TYPE",MetadataText,false),("IS_DEFERRABLE",MetadataText,false),("INITIALLY_DEFERRED",MetadataText,false),
            ("ENFORCED",MetadataText,false),("NULLS_DISTINCT",MetadataText,true)
        ],
        ["KEY_COLUMN_USAGE"]=[
            ("CONSTRAINT_CATALOG",MetadataText,false),("CONSTRAINT_SCHEMA",MetadataText,false),("CONSTRAINT_NAME",MetadataText,false),
            ("TABLE_CATALOG",MetadataText,false),("TABLE_SCHEMA",MetadataText,false),("TABLE_NAME",MetadataText,false),
            ("COLUMN_NAME",MetadataText,false),("ORDINAL_POSITION",SqlType.Int,false),
            ("POSITION_IN_UNIQUE_CONSTRAINT",SqlType.Int,true)
        ],
        ["CHECK_CONSTRAINTS"]=[
            ("CONSTRAINT_CATALOG",MetadataText,false),("CONSTRAINT_SCHEMA",MetadataText,false),("CONSTRAINT_NAME",MetadataText,false),
            ("CHECK_CLAUSE",MetadataBody,true)
        ],
        ["CONSTRAINT_TABLE_USAGE"]=[
            ("TABLE_CATALOG",MetadataText,false),("TABLE_SCHEMA",MetadataText,false),("TABLE_NAME",MetadataText,false),
            ("CONSTRAINT_CATALOG",MetadataText,false),("CONSTRAINT_SCHEMA",MetadataText,false),("CONSTRAINT_NAME",MetadataText,false)
        ],
        ["CONSTRAINT_COLUMN_USAGE"]=[
            ("TABLE_CATALOG",MetadataText,false),("TABLE_SCHEMA",MetadataText,false),("TABLE_NAME",MetadataText,false),("COLUMN_NAME",MetadataText,false),
            ("CONSTRAINT_CATALOG",MetadataText,false),("CONSTRAINT_SCHEMA",MetadataText,false),("CONSTRAINT_NAME",MetadataText,false)
        ],
        ["REFERENTIAL_CONSTRAINTS"]=[
            ("CONSTRAINT_CATALOG",MetadataText,false),("CONSTRAINT_SCHEMA",MetadataText,false),("CONSTRAINT_NAME",MetadataText,false),
            ("UNIQUE_CONSTRAINT_CATALOG",MetadataText,true),("UNIQUE_CONSTRAINT_SCHEMA",MetadataText,true),("UNIQUE_CONSTRAINT_NAME",MetadataText,true),
            ("MATCH_OPTION",MetadataText,false),("UPDATE_RULE",MetadataText,false),("DELETE_RULE",MetadataText,false)
        ],
        ["ROUTINES"]=[
            ("SPECIFIC_CATALOG",MetadataText,false),("SPECIFIC_SCHEMA",MetadataText,false),("SPECIFIC_NAME",MetadataText,false),
            ("ROUTINE_CATALOG",MetadataText,false),("ROUTINE_SCHEMA",MetadataText,false),("ROUTINE_NAME",MetadataText,false),
            ("ROUTINE_TYPE",MetadataText,false),("MODULE_CATALOG",MetadataText,true),("MODULE_SCHEMA",MetadataText,true),
            ("MODULE_NAME",MetadataText,true),("UDT_CATALOG",MetadataText,true),("UDT_SCHEMA",MetadataText,true),
            ("UDT_NAME",MetadataText,true),("DATA_TYPE",MetadataText,true),("CHARACTER_MAXIMUM_LENGTH",SqlType.Int,true),
            ("CHARACTER_OCTET_LENGTH",SqlType.Int,true),("CHARACTER_SET_CATALOG",MetadataText,true),("CHARACTER_SET_SCHEMA",MetadataText,true),
            ("CHARACTER_SET_NAME",MetadataText,true),("COLLATION_CATALOG",MetadataText,true),("COLLATION_SCHEMA",MetadataText,true),
            ("COLLATION_NAME",MetadataText,true),("NUMERIC_PRECISION",SqlType.Int,true),("NUMERIC_PRECISION_RADIX",SqlType.Int,true),
            ("NUMERIC_SCALE",SqlType.Int,true),("DATETIME_PRECISION",SqlType.Int,true),("INTERVAL_TYPE",MetadataText,true),
            ("INTERVAL_PRECISION",SqlType.Int,true),("TYPE_UDT_CATALOG",MetadataText,true),("TYPE_UDT_SCHEMA",MetadataText,true),
            ("TYPE_UDT_NAME",MetadataText,true),("SCOPE_CATALOG",MetadataText,true),("SCOPE_SCHEMA",MetadataText,true),
            ("SCOPE_NAME",MetadataText,true),("MAXIMUM_CARDINALITY",SqlType.BigInt,true),("DTD_IDENTIFIER",MetadataText,true),
            ("ROUTINE_BODY",MetadataText,true),("ROUTINE_DEFINITION",MetadataBody,true),("EXTERNAL_NAME",MetadataBody,true),
            ("EXTERNAL_LANGUAGE",MetadataText,true),("PARAMETER_STYLE",MetadataText,true),("IS_DETERMINISTIC",MetadataText,true),
            ("SQL_DATA_ACCESS",MetadataText,true),("IS_NULL_CALL",MetadataText,true),("SQL_PATH",MetadataBody,true),
            ("SCHEMA_LEVEL_ROUTINE",MetadataText,true),("MAX_DYNAMIC_RESULT_SETS",SqlType.Int,true),("IS_USER_DEFINED_CAST",MetadataText,true),
            ("IS_IMPLICITLY_INVOCABLE",MetadataText,true),("SECURITY_TYPE",MetadataText,true),("TO_SQL_SPECIFIC_CATALOG",MetadataText,true),
            ("TO_SQL_SPECIFIC_SCHEMA",MetadataText,true),("TO_SQL_SPECIFIC_NAME",MetadataText,true),("AS_LOCATOR",MetadataText,false),
            ("CREATED",MetadataTimestamp,true),("LAST_ALTERED",MetadataTimestamp,true),("NEW_SAVEPOINT_LEVEL",MetadataText,true),
            ("IS_UDT_DEPENDENT",MetadataText,true),("RESULT_CAST_FROM_DATA_TYPE",MetadataText,true),("RESULT_CAST_AS_LOCATOR",MetadataText,true),
            ("RESULT_CAST_CHAR_MAX_LENGTH",SqlType.Int,true),("RESULT_CAST_CHAR_OCTET_LENGTH",SqlType.Int,true),("RESULT_CAST_CHAR_SET_CATALOG",MetadataText,true),
            ("RESULT_CAST_CHAR_SET_SCHEMA",MetadataText,true),("RESULT_CAST_CHARACTER_SET_NAME",MetadataText,true),("RESULT_CAST_COLLATION_CATALOG",MetadataText,true),
            ("RESULT_CAST_COLLATION_SCHEMA",MetadataText,true),("RESULT_CAST_COLLATION_NAME",MetadataText,true),("RESULT_CAST_NUMERIC_PRECISION",SqlType.Int,true),
            ("RESULT_CAST_NUMERIC_RADIX",SqlType.Int,true),("RESULT_CAST_NUMERIC_SCALE",SqlType.Int,true),("RESULT_CAST_DATETIME_PRECISION",SqlType.Int,true),
            ("RESULT_CAST_INTERVAL_TYPE",MetadataText,true),("RESULT_CAST_INTERVAL_PRECISION",SqlType.Int,true),("RESULT_CAST_TYPE_UDT_CATALOG",MetadataText,true),
            ("RESULT_CAST_TYPE_UDT_SCHEMA",MetadataText,true),("RESULT_CAST_TYPE_UDT_NAME",MetadataText,true),("RESULT_CAST_SCOPE_CATALOG",MetadataText,true),
            ("RESULT_CAST_SCOPE_SCHEMA",MetadataText,true),("RESULT_CAST_SCOPE_NAME",MetadataText,true),("RESULT_CAST_MAX_CARDINALITY",SqlType.BigInt,true),
            ("RESULT_CAST_DTD_IDENTIFIER",MetadataText,true),("DECLARED_DATA_TYPE",MetadataText,true),("DECLARED_NUMERIC_PRECISION",SqlType.Int,true),
            ("DECLARED_NUMERIC_SCALE",SqlType.Int,true),("RESULT_CAST_FROM_DECLARED_DATA_TYPE",MetadataText,true),("RESULT_CAST_DECLARED_NUMERIC_PRECISION",SqlType.Int,true),
            ("RESULT_CAST_DECLARED_NUMERIC_SCALE",SqlType.Int,true),("RETURNS_ONLY_PASS_THROUGH",MetadataText,true),("DESCRIBE_PROCEDURE_SPECIFIC_CATALOG",MetadataText,true),
            ("DESCRIBE_PROCEDURE_SPECIFIC_SCHEMA",MetadataText,true),("DESCRIBE_PROCEDURE_SPECIFIC_NAME",MetadataText,true),("START_PROCEDURE_SPECIFIC_CATALOG",MetadataText,true),
            ("START_PROCEDURE_SPECIFIC_SCHEMA",MetadataText,true),("START_PROCEDURE_SPECIFIC_NAME",MetadataText,true),("FULFILL_PROCEDURE_SPECIFIC_CATALOG",MetadataText,true),
            ("FULFILL_PROCEDURE_SPECIFIC_SCHEMA",MetadataText,true),("FULFILL_PROCEDURE_SPECIFIC_NAME",MetadataText,true),("FINISH_PROCEDURE_SPECIFIC_CATALOG",MetadataText,true),
            ("FINISH_PROCEDURE_SPECIFIC_SCHEMA",MetadataText,true),("FINISH_PROCEDURE_SPECIFIC_NAME",MetadataText,true)
        ],
        ["PARAMETERS"]=[
            ("SPECIFIC_CATALOG",MetadataText,false),("SPECIFIC_SCHEMA",MetadataText,false),("SPECIFIC_NAME",MetadataText,false),
            ("ORDINAL_POSITION",SqlType.Int,false),("PARAMETER_MODE",MetadataText,true),("IS_RESULT",MetadataText,false),
            ("AS_LOCATOR",MetadataText,false),("PARAMETER_NAME",MetadataText,true),("FROM_SQL_SPECIFIC_CATALOG",MetadataText,true),
            ("FROM_SQL_SPECIFIC_SCHEMA",MetadataText,true),("FROM_SQL_SPECIFIC_NAME",MetadataText,true),("TO_SQL_SPECIFIC_CATALOG",MetadataText,true),
            ("TO_SQL_SPECIFIC_SCHEMA",MetadataText,true),("TO_SQL_SPECIFIC_NAME",MetadataText,true),("DATA_TYPE",MetadataText,false),
            ("CHARACTER_MAXIMUM_LENGTH",SqlType.Int,true),("CHARACTER_OCTET_LENGTH",SqlType.Int,true),("CHARACTER_SET_CATALOG",MetadataText,true),
            ("CHARACTER_SET_SCHEMA",MetadataText,true),("CHARACTER_SET_NAME",MetadataText,true),("COLLATION_CATALOG",MetadataText,true),
            ("COLLATION_SCHEMA",MetadataText,true),("COLLATION_NAME",MetadataText,true),("NUMERIC_PRECISION",SqlType.Int,true),
            ("NUMERIC_PRECISION_RADIX",SqlType.Int,true),("NUMERIC_SCALE",SqlType.Int,true),("DATETIME_PRECISION",SqlType.Int,true),
            ("INTERVAL_TYPE",MetadataText,true),("INTERVAL_PRECISION",SqlType.Int,true),("UDT_CATALOG",MetadataText,true),
            ("UDT_SCHEMA",MetadataText,true),("UDT_NAME",MetadataText,true),("SCOPE_CATALOG",MetadataText,true),
            ("SCOPE_SCHEMA",MetadataText,true),("SCOPE_NAME",MetadataText,true),("MAXIMUM_CARDINALITY",SqlType.BigInt,true),
            ("DTD_IDENTIFIER",MetadataText,true),("DECLARED_DATA_TYPE",MetadataText,true),("DECLARED_NUMERIC_PRECISION",SqlType.Int,true),
            ("DECLARED_NUMERIC_SCALE",SqlType.Int,true),("PARAMETER_DEFAULT",MetadataBody,true),("TABLE_SEMANTICS",MetadataText,true),
            ("IS_PRUNABLE",MetadataText,true),("HAS_PASS_THROUGH_COLUMNS",MetadataText,true)
        ]
    };

    internal static bool IsMetadataSchema(string schema)=>MetadataSchemas.Contains(schema,StringComparer.OrdinalIgnoreCase);

    private static bool IsMetadataViewInSchema(string view,string schema)=>
        !view.Equals("CATALOG_NAME",StringComparison.OrdinalIgnoreCase)||schema.Equals("DEFINITION_SCHEMA",StringComparison.OrdinalIgnoreCase);

    internal static SqlTable? FindMetadataTable(SqlObjectName requested,DatabaseRegistration database,SqlSchemaResolution resolution,
        Func<DatabaseRegistration,TableMetadata,bool>? visibleTable=null,Func<DatabaseRegistration,DatabaseViewDefinition,bool>? visibleView=null,
        Func<DatabaseRegistration,DatabaseViewDefinition,bool>? readViewSource=null,
        Func<DatabaseRegistration,DatabaseRoutineDefinition,bool,bool>? routineAccess=null,
        Func<DatabaseRegistration,string,bool>? visibleSchema=null,Func<DatabaseRegistration,TableMetadata,bool>? readTableSource=null,
        Func<IReadOnlyList<string>>? enabledRoles=null){
        if(!IsMetadataViewInSchema(requested.Name,requested.Schema)||!MetadataViews.TryGetValue(requested.Name,out var shape)){return null;}
        var name=new SqlObjectName(database.Name,requested.Schema.ToUpperInvariant(),requested.Name.ToUpperInvariant());
        var columns=shape.Select((column,index)=>new SqlColumn(column.Name,column.Type,column.Nullable,name,index)).ToArray();
        var ordinals=name.Name is "ROUTINES" or "PARAMETERS"
            ?columns.ToDictionary(column=>column.Name,column=>column.Ordinal,StringComparer.Ordinal):null;
        var allTables=database.Adapter.GetTables().Where(table=>!IsMetadataSchema(table.SchemaName)).ToArray();
        var allViews=database.Views.Where(view=>!IsMetadataSchema(view.Schema)).ToArray();
        var tables=allTables.Where(table=>visibleTable?.Invoke(database,table)!=false).ToArray();
        var views=allViews.Where(view=>visibleView?.Invoke(database,view)!=false).ToArray();
        var rows=ReadRows().ToArray();
        return new(name,columns,_=>rows);

        TableCatalog? Definition(TableMetadata table)=>(database.Adapter as InProcessDatabaseAdapter)?.SourceCatalog?.Schemas
            .FirstOrDefault(schema=>schema.Name.Equals(table.SchemaName,StringComparison.OrdinalIgnoreCase))
            ?.Tables.FirstOrDefault(item=>item.Name.Equals(table.TableName,StringComparison.OrdinalIgnoreCase));

        IEnumerable<(TableMetadata Table,string Constraint,string Kind,bool Disabled,IReadOnlyList<string> Columns,ForeignKeyCatalog? Foreign,CheckConstraintCatalog? Check)> ReadConstraints(){
            foreach(var table in tables){
                foreach(var constraint in ReadTableConstraints(table,Definition(table))){
                    yield return (table,constraint.Name,constraint.Kind,constraint.Disabled,constraint.Columns,constraint.Foreign,constraint.Check);
                }
            }
        }

        IEnumerable<DatabaseRoutineDefinition> Routines()=>database.Routines.Where(routine=>MetadataRoutineKind(routine) is not null
            &&!IsMetadataSchema(routine.Schema)&&routineAccess?.Invoke(database,routine,false)!=false);

        TableMetadata? ReferencedTable(ForeignKeyCatalog foreign)=>tables.FirstOrDefault(table=>table.SchemaName.Equals(foreign.ReferencedSchema,StringComparison.OrdinalIgnoreCase)
                &&table.TableName.Equals(foreign.ReferencedTable,StringComparison.OrdinalIgnoreCase));
        (string? Schema,string? Name,IReadOnlyList<string> Columns) ReferencedKey(ForeignKeyCatalog foreign){
            var target=ReferencedTable(foreign);
            if(target is null){return (null,null,[]);}
            var definition=Definition(target);
            var references=foreign.Columns.Select(column=>column.ReferencedColumn).ToArray();
            var candidates=new List<(string Name,string[] Columns)>();
            var primary=definition?.PrimaryKey??target.PrimaryKey;
            if(primary is not null){candidates.Add((primary.Name,primary.Columns.Select(column=>column.Name).ToArray()));}
            else{
                var keys=target.Columns.Where(column=>column.IsPrimaryKey).OrderBy(column=>column.Ordinal).Select(column=>column.Name).ToArray();
                if(keys.Length>0){candidates.Add(("PK_"+target.TableName,keys));}
            }
            if(definition is not null){
                candidates.AddRange(definition.UniqueKeys.Select(key=>(key.Name,key.Columns.Select(column=>column.Name).ToArray())));
            }
            var referencedColumns=references.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var matches=candidates.Where(key=>(foreign.ReferencedIndexName is null||key.Name.Equals(foreign.ReferencedIndexName,StringComparison.OrdinalIgnoreCase))
                &&key.Columns.Length==references.Length&&referencedColumns.SetEquals(key.Columns)).ToArray();
            if(matches.Length!=1){return (null,null,[]);}
            return (target.SchemaName,matches[0].Name,matches[0].Columns);
        }

        HashSet<SqlObjectName> VisibleRelations()=>views.Select(view=>new SqlObjectName(database.Name,view.Schema,view.Name))
            .Concat(tables.Select(table=>new SqlObjectName(database.Name,table.SchemaName,table.TableName))).ToHashSet();

        IEnumerable<object?[]> ViewTableUsage(){
            var visibleRelations=VisibleRelations();
            var relations=allViews.Select(view=>new SqlObjectName(database.Name,view.Schema,view.Name))
                .Concat(allTables.Select(table=>new SqlObjectName(database.Name,table.SchemaName,table.TableName)))
                .ToLookup(item=>item.Name,StringComparer.OrdinalIgnoreCase);
            SqlObjectName? Find(SqlObjectName candidate)=>relations[candidate.Name]
                .FirstOrDefault(item=>item.Schema.Equals(candidate.Schema,StringComparison.OrdinalIgnoreCase));
            foreach(var view in views){
                var seen=new HashSet<SqlObjectName>();
                foreach(var target in ViewTargets(view)){
                    if(visibleRelations.Contains(target)&&seen.Add(target)){
                        yield return [database.Name,view.Schema,view.Name,target.Database,target.Schema,target.Name];
                    }
                }
            }
            IEnumerable<SqlObjectName> ViewTargets(DatabaseViewDefinition view){
                if(view.NativeReferences is{} native){
                    foreach(var reference in native){
                        if(Find(new(database.Name,reference.Schema,reference.Name)) is{} result){yield return result;}
                    }
                    yield break;
                }
                if(view.Definition is not{} sql||ParseViewSelect(sql) is not{} select){yield break;}
                foreach(var reference in GatewayDdlCompiler.ViewRelationNames(select)){
                    if(reference.ServerIdentifier is not null||reference.DatabaseIdentifier is{} catalog
                        &&!catalog.Value.Equals(database.Name,StringComparison.OrdinalIgnoreCase)){continue;}
                    var candidate=new SqlObjectName(database.Name,reference.SchemaIdentifier?.Value??"",reference.BaseIdentifier.Value);
                    if(resolution.Find(candidate,reference.SchemaIdentifier is not null,Find,out _) is{} result){yield return result;}
                }
            }
        }

        IEnumerable<object?[]> ViewColumnUsage(){
            var visibleRelations=VisibleRelations();
            var relations=allViews.Select(view=>new SqlTable(new(database.Name,view.Schema,view.Name),view.Columns))
                .Concat(allTables.Select(table=>{
                    var identity=new SqlObjectName(database.Name,table.SchemaName,table.TableName);
                    var columns=table.Columns.Select(column=>new SqlColumn(column.Name,
                        new(column.SqlTypeName,column.ClrType,column.MaximumLength,column.Precision,column.Scale,column.Collation),
                        column.IsNullable,identity,column.Ordinal){IsSqlUnsupported=column.IsSqlUnsupported}).ToArray();
                    return new SqlTable(identity,columns);
                })).ToLookup(item=>item.Name.Name,StringComparer.OrdinalIgnoreCase);
            foreach(var view in views){
                var columns=new HashSet<(SqlObjectName Table,string Column)>();
                var sqlBound=false;
                if(view.Definition is{} sql&&ParseViewSelect(sql) is{} select){
                    var catalog=new MetadataColumnBindingCatalog(resolution,database.DefaultCollation,candidate=>{
                        if(!candidate.Database.Equals(database.Name,StringComparison.OrdinalIgnoreCase)){return null;}
                        return relations[candidate.Name].FirstOrDefault(item=>item.Name.Schema.Equals(candidate.Schema,StringComparison.OrdinalIgnoreCase))
                            is{} found?found with{
                                ProjectedRows=static (_,_)=>[],
                                ObserveColumnBinding=column=>{
                                    if(column.Source is{} target){columns.Add((target,column.Name));}
                                }
                            }:null;
                    });
                    // 参照先ビューは列形状で束縛し、定義の展開やデータの読み取りは行わない。
                    try{_=new QueryBinder(catalog,database.Name,[]).BindStatement(select);sqlBound=true;}
                    catch(SqlQueryException){columns.Clear();}
                }
                if(!sqlBound){
                    foreach(var reference in view.NativeColumnReferences??[]){
                        var relation=relations[reference.Name].FirstOrDefault(item=>item.Name.Schema.Equals(reference.Schema,StringComparison.OrdinalIgnoreCase));
                        var column=relation?.Columns.FirstOrDefault(item=>!item.IsSqlUnsupported&&item.Name.Equals(reference.Column,StringComparison.OrdinalIgnoreCase));
                        if(relation is not null&&column is not null){columns.Add((relation.Name,column.Name));}
                    }
                }
                foreach(var (table,column) in columns){
                    if(visibleRelations.Contains(table)){yield return [database.Name,view.Schema,view.Name,table.Database,table.Schema,table.Name,column];}
                }
            }
        }

        IEnumerable<object?[]> ReadRows(){
            switch(name.Name){
                case "INFORMATION_SCHEMA_CATALOG_NAME":
                case "CATALOG_NAME":
                    yield return [database.Name];
                    break;
                case "ENABLED_ROLES":
                    foreach(var role in enabledRoles?.Invoke()??[]){yield return [role];}
                    break;
                case "SCHEMATA":
                    var declaredSchemas=(database.Adapter as InProcessDatabaseAdapter)?.SourceCatalog?.Schemas
                        .Select(schema=>schema.Name).Where(schema=>visibleSchema?.Invoke(database,schema)!=false)??[];
                    foreach(var schema in declaredSchemas.Concat(tables.Select(table=>table.SchemaName)).Concat(views.Select(view=>view.Schema))
                        .Concat(Routines().Select(routine=>routine.Schema)).Concat(MetadataSchemas)
                        .Distinct(StringComparer.OrdinalIgnoreCase)){
                        yield return [database.Name,schema,null,null,null,null,null];
                    }
                    break;
                case "TABLES":
                    foreach(var table in tables){yield return TableRow(table.SchemaName,table.TableName,isView:false);}
                    foreach(var view in views){yield return TableRow(view.Schema,view.Name,isView:true);}
                    foreach(var schema in MetadataSchemas){
                        foreach(var view in MetadataViews.Keys.Where(view=>IsMetadataViewInSchema(view,schema))){yield return TableRow(schema,view,isView:true);}
                    }
                    break;
                case "COLUMNS":
                    foreach(var table in tables){
                        var canReadSource=readTableSource?.Invoke(database,table)!=false;
                        foreach(var column in table.Columns){
                            if(column.IsSqlUnsupported){continue;}
                            yield return ColumnRow(table.SchemaName,table.TableName,column.Name,column.Ordinal,column.IsNullable,
                                new SqlType(column.SqlTypeName,column.ClrType,column.MaximumLength,column.Precision,column.Scale,column.Collation),column,canReadSource);
                        }
                    }
                    foreach(var view in views){
                        foreach(var column in view.Columns){
                            if(column.IsSqlUnsupported){continue;}
                            yield return ColumnRow(view.Schema,view.Name,column.Name,column.Ordinal,column.IsNullable,column.Type,null);
                        }
                    }
                    foreach(var schema in MetadataSchemas){
                        foreach(var (view,definition) in MetadataViews){
                            if(!IsMetadataViewInSchema(view,schema)){continue;}
                            for(var ordinal=0;ordinal<definition.Length;ordinal++){
                                var column=definition[ordinal];
                                yield return ColumnRow(schema,view,column.Name,ordinal,column.Nullable,column.Type,null);
                            }
                        }
                    }
                    break;
                case "VIEWS":
                    foreach(var view in views){
                        string? definition=null;
                        if(!view.HideSqlDefinition&&view.Definition is{} sql&&readViewSource?.Invoke(database,view)!=false){definition=ReadViewDefinition(sql);}
                        yield return ViewRow(view.Schema,view.Name,definition);
                    }
                    foreach(var schema in MetadataSchemas){
                        foreach(var view in MetadataViews.Keys.Where(view=>IsMetadataViewInSchema(view,schema))){yield return ViewRow(schema,view,null);}
                    }
                    break;
                case "VIEW_TABLE_USAGE":
                    foreach(var row in ViewTableUsage()){yield return row;}
                    break;
                case "VIEW_COLUMN_USAGE":
                    foreach(var row in ViewColumnUsage()){yield return row;}
                    break;
                case "TABLE_CONSTRAINTS":
                    foreach(var (table,constraint,kind,disabled,_,_,_) in ReadConstraints()){
                        var enforced="YES";
                        if(disabled){enforced="NO";}
                        var nullsDistinct=kind=="UNIQUE"?"NO":null;
                        yield return [database.Name,table.SchemaName,constraint,database.Name,table.SchemaName,table.TableName,kind,"NO","NO",enforced,nullsDistinct];
                    }
                    break;
                case "KEY_COLUMN_USAGE":
                    foreach(var (table,constraint,_,_,members,foreign,_) in ReadConstraints()){
                        var referenced=foreign is null?[]:ReferencedKey(foreign).Columns;
                        for(var ordinal=0;ordinal<members.Count;ordinal++){
                            int? position=null;
                            if(foreign is not null){
                                for(var index=0;index<referenced.Count;index++){
                                    if(referenced[index].Equals(foreign.Columns[ordinal].ReferencedColumn,StringComparison.OrdinalIgnoreCase)){position=index+1;break;}
                                }
                            }
                            yield return [database.Name,table.SchemaName,constraint,database.Name,table.SchemaName,table.TableName,members[ordinal],ordinal+1,position];
                        }
                    }
                    break;
                case "CHECK_CONSTRAINTS":
                    foreach(var (table,constraint,_,_,_,_,check) in ReadConstraints()){
                        if(check is not null){yield return [database.Name,table.SchemaName,constraint,check.Definition];}
                    }
                    break;
                case "CONSTRAINT_TABLE_USAGE":
                    foreach(var (table,constraint,_,_,_,foreign,check) in ReadConstraints()){
                        if(check is not null&&!CheckColumns(check.Expression??SqlServer.SqlServerConstraintExpression.Parse(check.Definition,check:true)).Any()){continue;}
                        var target=table;
                        if(foreign is not null){
                            if(ReferencedTable(foreign) is not{} referenced){continue;}
                            target=referenced;
                        }
                        yield return [database.Name,target.SchemaName,target.TableName,database.Name,table.SchemaName,constraint];
                    }
                    break;
                case "CONSTRAINT_COLUMN_USAGE":
                    foreach(var (table,constraint,_,_,members,foreign,check) in ReadConstraints()){
                        var target=table;
                        IEnumerable<string> used=members;
                        if(foreign is not null){
                            if(ReferencedTable(foreign) is not{} referenced){continue;}
                            target=referenced;
                            used=foreign.Columns.Select(column=>column.ReferencedColumn);
                        }else if(check is not null){
                            var expression=check.Expression??SqlServer.SqlServerConstraintExpression.Parse(check.Definition,check:true);
                            used=CheckColumns(expression).Distinct(StringComparer.OrdinalIgnoreCase);
                        }
                        foreach(var column in used){
                            yield return [database.Name,target.SchemaName,target.TableName,column,database.Name,table.SchemaName,constraint];
                        }
                    }
                    break;
                case "REFERENTIAL_CONSTRAINTS":
                    foreach(var (table,constraint,_,_,_,foreign,_) in ReadConstraints()){
                        if(foreign is null){continue;}
                        var target=ReferencedKey(foreign);
                        yield return [database.Name,table.SchemaName,constraint,target.Name is null?null:database.Name,target.Schema,target.Name,"NONE",
                            ReferentialRule(foreign.UpdateAction),ReferentialRule(foreign.DeleteAction)];
                    }
                    break;
                case "ROUTINES":
                    foreach(var routine in Routines()){
                        var kind=MetadataRoutineKind(routine);
                        var type=RoutineResultType(routine);
                        string? definition=null;
                        if(routineAccess?.Invoke(database,routine,true)!=false){definition=routine.Definition??routine.Catalog?.Definition;}
                        var row=NamedRow(("SPECIFIC_CATALOG",database.Name),("SPECIFIC_SCHEMA",routine.Schema),("SPECIFIC_NAME",routine.Name),
                            ("ROUTINE_CATALOG",database.Name),("ROUTINE_SCHEMA",routine.Schema),("ROUTINE_NAME",routine.Name),
                            ("ROUTINE_TYPE",kind==RoutineKind.StoredProcedure?"PROCEDURE":"FUNCTION"),("ROUTINE_DEFINITION",definition),
                            ("SCHEMA_LEVEL_ROUTINE","YES"),("IS_USER_DEFINED_CAST","NO"),("AS_LOCATOR","NO"));
                        if(routine.Definition is not null||routine.Catalog?.Definition is not null){
                            row[ordinals!["ROUTINE_BODY"]]="SQL";
                        }else if(routine.Native is not null||routine.ScalarReader is not null||routine.TableReader is not null||routine.Author is not null){
                            row[ordinals!["ROUTINE_BODY"]]="EXTERNAL";
                            row[ordinals["EXTERNAL_LANGUAGE"]]="C#";
                        }
                        if(type is not null){SetStandardType(row,type);}
                        yield return row;
                    }
                    break;
                case "PARAMETERS":
                    foreach(var routine in Routines()){
                        if(MetadataRoutineKind(routine)==RoutineKind.ScalarFunction&&RoutineResultType(routine) is{} result){
                            yield return ParameterRow(routine,0,null,null,true,result);
                        }
                        if(routine.Catalog is{} catalog){
                            var ordinal=0;
                            foreach(var parameter in catalog.Parameters.OrderBy(parameter=>parameter.Ordinal)){
                                yield return ParameterRow(routine,++ordinal,parameter.Name,parameter.IsOutput?"INOUT":"IN",false,ComparisonHost.ToSqlType(parameter.Type));
                            }
                        }else if(routine.Native?.Parameters is{} parameters){
                            for(var index=0;index<parameters.Count;index++){
                                yield return ParameterRow(routine,index+1,parameters[index].Name,"IN",false,parameters[index].Type);
                            }
                        }
                    }
                    break;
            }
        }

        object?[] TableRow(string schema,string relation,bool isView)=>
            [database.Name,schema,relation,isView?"VIEW":"BASE TABLE",null,null,null,null,null,YesNo(!isView&&!database.IsReadOnly),"NO",null];

        object?[] ViewRow(string schema,string relation,string? definition)=>
            [database.Name,schema,relation,definition,"NONE","NO","NO","NO","NO","NO"];

        object?[] ColumnRow(string schema,string relation,string column,int ordinal,bool nullable,SqlType type,ColumnMetadata? metadata,bool readSource=true){
            var characterLength=type.ClrType==typeof(string)&&type.Length is>0?type.Length:null;
            int? octets=metadata?.SourceMaximumLength is>0 and var sourceLength&&characterLength is not null?sourceLength:null;
            if(octets is null&&characterLength is{} count&&type.Name.Equals("nvarchar",StringComparison.OrdinalIgnoreCase)&&count<=int.MaxValue/2){octets=count*2;}
            var (precision,radix,scale)=MetadataNumericParts(type);
            var identity=metadata?.IsIdentity==true;
            var generated=metadata is{IsComputed:true} or {IsRowVersion:true};
            var updatable=!database.IsReadOnly&&metadata is not null&&!identity&&!generated;
            return [database.Name,schema,relation,column,checked(ordinal+1),metadata?.DefaultDefinition,YesNo(nullable),MetadataTypeName(type),
                characterLength,octets,precision,radix,scale,
                MetadataDateTimePrecision(type),
                null,null,null,null,null,null,null,type.Collation,
                null,null,null,null,null,null,null,null,null,null,null,"NO",YesNo(identity),identity?"ALWAYS":null,
                identity?metadata!.IdentitySeed.ToString(global::System.Globalization.CultureInfo.InvariantCulture):null,
                identity?metadata!.IdentityIncrement.ToString(global::System.Globalization.CultureInfo.InvariantCulture):null,
                null,null,identity?"NO":null,generated?"ALWAYS":"NEVER",readSource?metadata?.ComputedDefinition:null,"NO","NO",null,YesNo(updatable),
                metadata?.SourceSqlTypeName,null,null];
        }

        static string YesNo(bool value)=>value?"YES":"NO";

        object?[] ParameterRow(DatabaseRoutineDefinition routine,int ordinal,string? parameter,string? mode,bool result,SqlType type){
            var row=NamedRow(("SPECIFIC_CATALOG",database.Name),("SPECIFIC_SCHEMA",routine.Schema),("SPECIFIC_NAME",routine.Name),
                ("ORDINAL_POSITION",ordinal),("PARAMETER_MODE",mode),("IS_RESULT",YesNo(result)),("AS_LOCATOR","NO"),("PARAMETER_NAME",parameter));
            SetStandardType(row,type);
            return row;
        }

        object?[] NamedRow(params (string Name,object? Value)[] fields){
            var row=new object?[shape.Length];
            foreach(var field in fields){row[ordinals![field.Name]]=field.Value;}
            return row;
        }

        void SetStandardType(object?[] row,SqlType type){
            var indexes=ordinals!;
            row[indexes["DATA_TYPE"]]=MetadataTypeName(type);
            if(type.ClrType==typeof(string)&&type.Length is>0 and var count){
                row[indexes["CHARACTER_MAXIMUM_LENGTH"]]=count;
                if(type.Name.Equals("nvarchar",StringComparison.OrdinalIgnoreCase)&&count<=int.MaxValue/2){
                    row[indexes["CHARACTER_OCTET_LENGTH"]]=count*2;
                }
            }
            var (precision,radix,scale)=MetadataNumericParts(type);
            row[indexes["NUMERIC_PRECISION"]]=precision;
            row[indexes["NUMERIC_PRECISION_RADIX"]]=radix;
            row[indexes["NUMERIC_SCALE"]]=scale;
            row[indexes["DATETIME_PRECISION"]]=MetadataDateTimePrecision(type);
            row[indexes["COLLATION_NAME"]]=type.Collation;
        }
    }

    private static int? MetadataDateTimePrecision(SqlType type)=>
        type.Name.ToLowerInvariant() is "time" or "datetime2" or "datetimeoffset"?type.Scale:null;

    private static (int? Precision,int? Radix,int? Scale) MetadataNumericParts(SqlType type)=>type.Name.ToLowerInvariant() switch{
        "tinyint" or "smallint" or "int" or "bigint" when type.Precision is{} stated=>(stated,10,0),
        "tinyint"=>(8,2,0),
        "smallint"=>(16,2,0),
        "int"=>(32,2,0),
        "bigint"=>(64,2,0),
        "decimal" or "numeric" or "money" or "smallmoney"=>(type.Precision,10,type.Scale),
        "real"=>(type.Precision??24,2,null),
        "float"=>(type.Precision??53,2,null),
        _=>(null,null,null)
    };

    internal static IEnumerable<(string Name,string Kind,bool Disabled,IReadOnlyList<string> Columns,ForeignKeyCatalog? Foreign,CheckConstraintCatalog? Check)>
        ReadTableConstraints(TableMetadata table,TableCatalog? definition){
        var primary=definition?.PrimaryKey??table.PrimaryKey;
        if(primary is not null){
            yield return (primary.Name,"PRIMARY KEY",false,primary.Columns.Select(column=>column.Name).ToArray(),null,null);
        }else{
            var keys=table.Columns.Where(column=>column.IsPrimaryKey).OrderBy(column=>column.Ordinal).Select(column=>column.Name).ToArray();
            if(keys.Length>0){yield return ("PK_"+table.TableName,"PRIMARY KEY",false,keys,null,null);}
        }
        if(definition is null){yield break;}
        foreach(var key in definition.UniqueKeys){
            yield return (key.Name,"UNIQUE",false,key.Columns.Select(column=>column.Name).ToArray(),null,null);
        }
        foreach(var key in definition.ForeignKeys){
            yield return (key.Name,"FOREIGN KEY",key.IsDisabled,key.Columns.Select(column=>column.Column).ToArray(),key,null);
        }
        foreach(var check in definition.CheckConstraints){
            yield return (check.Name,"CHECK",check.IsDisabled,[],null,check);
        }
    }

    private static IEnumerable<string> CheckColumns(SqlServer.SqlServerConstraintExpression? expression){
        if(expression is null){yield break;}
        if(expression.Column is{} column){yield return column;}
        foreach(var name in CheckColumns(expression.Left)){yield return name;}
        foreach(var name in CheckColumns(expression.Right)){yield return name;}
        foreach(var name in CheckColumns(expression.Alternative)){yield return name;}
        foreach(var argument in expression.Arguments??[]){
            foreach(var name in CheckColumns(argument)){yield return name;}
        }
    }

    internal static RoutineKind? MetadataRoutineKind(DatabaseRoutineDefinition routine)=>routine.Catalog?.Kind??routine.GeneratedMethod?.Kind
        ??(routine.Native is null?null:RoutineKind.ScalarFunction);

    private static SqlType? RoutineResultType(DatabaseRoutineDefinition routine){
        if(MetadataRoutineKind(routine)!=RoutineKind.ScalarFunction){return null;}
        if(routine.Catalog?.ReturnType is{} type){return ComparisonHost.ToSqlType(type);}
        return routine.Native?.ReturnType;
    }

    private static string ReferentialRule(string action)=>action.Replace('_',' ').ToUpperInvariant();

    private static string MetadataTypeName(SqlType type)=>type.Name.ToLowerInvariant() switch{
                "nvarchar"=>"NATIONAL CHARACTER VARYING",
                "nchar"=>"NATIONAL CHARACTER",
                "varchar"=>"CHARACTER VARYING",
                "char"=>"CHARACTER",
                "int"=>"INTEGER",
                "varbinary"=>"BINARY VARYING",
                _=>type.Name.ToUpperInvariant()
            };

    internal static DatabaseViewDefinition[] ValidateImportedViewDefinitions(string database,string? collation,SqlSchemaResolution resolution,
        IReadOnlyList<TableMetadata> tables,IReadOnlyList<DatabaseViewDefinition> views){
        var relations=views.Select(view=>new SqlTable(new(database,view.Schema,view.Name),view.Columns,null,view.Definition){
            NativeViewRows=view.NativeRows
        }).Concat(tables.Select(table=>{
            var name=new SqlObjectName(database,table.SchemaName,table.TableName);
            var columns=table.Columns.Select(column=>new SqlColumn(column.Name,
                new(column.SqlTypeName,column.ClrType,column.MaximumLength,column.Precision,column.Scale,column.Collation),
                column.IsNullable,name,column.Ordinal){IsSqlUnsupported=column.IsSqlUnsupported}).ToArray();
            return new SqlTable(name,columns,static _=>[]);
        })).ToLookup(table=>table.Name.Name,StringComparer.OrdinalIgnoreCase);
        var catalog=new MetadataColumnBindingCatalog(resolution,collation,name=>
            name.Database.Equals(database,StringComparison.OrdinalIgnoreCase)
                ?relations[name.Name].FirstOrDefault(table=>table.Name.Schema.Equals(name.Schema,StringComparison.OrdinalIgnoreCase))
                :null);
        var engine=new SqlQueryEngine(catalog,cacheCapacity:0);
        return views.Select(view=>view.Definition is{} sql&&!HasEquivalentSelect(sql,view)
            ?view with{HideSqlDefinition=true}:view).ToArray();

        bool HasEquivalentSelect(string sql,DatabaseViewDefinition view){
            if(ReadViewDefinition(sql) is not{} select){return false;}
            try{
                var columns=engine.Prepare(select,database).Columns;
                return columns.Select(column=>column.Name).SequenceEqual(view.Columns.Select(column=>column.Name),StringComparer.Ordinal);
            }catch(SqlQueryException){return false;}
        }
    }

    private static string? ReadViewDefinition(string sql)=>ParseViewSelect(sql) is{} select?sql.Substring(select.StartOffset,select.FragmentLength):null;

    private sealed class MetadataColumnBindingCatalog(SqlSchemaResolution resolution,string? collation,Func<SqlObjectName,SqlTable?> find):ISqlCatalog{
        public long Generation=>0;
        public SqlSchemaResolution SchemaResolution=>resolution;
        public string? GetDatabaseCollation(string database)=>collation;
        public SqlTable? FindTable(SqlObjectName name)=>find(name);
    }

    private static SelectStatement? ParseViewSelect(string sql){
        var parser=new TSql160Parser(true);
        var script=parser.Parse(new StringReader(sql),out var errors) as TSqlScript;
        if(errors.Count!=0||script is not {Batches.Count:1}||script.Batches[0].Statements is not {Count:1} statements){return null;}
        return statements[0] switch{
            ViewStatementBody view=>view.SelectStatement,
            SelectStatement body=>body,
            _=>null
        };
    }

    public static bool TryCatalog(string name,IDatabaseAdapter adapter,IReadOnlyList<DatabaseViewDefinition>views,out QueryResult result)=>TryCatalog(name,adapter,views,adapter.GetRoutines(),out result,adapter.DatabaseName);
    public static bool TryCatalog(string name,IDatabaseAdapter adapter,IReadOnlyList<DatabaseViewDefinition>views,IReadOnlyList<DatabaseRoutineDefinition>routines,out QueryResult result,string? sourceDatabase=null){
        if(name.Equals("database_mirroring",StringComparison.OrdinalIgnoreCase)){result=SqlServerDatabaseOptionCatalog.Mirroring();return true;}
        var tables=adapter.GetTables();
        var typedTableCount=tables.Count(table=>table.StableObjectId is null);
        var schemas=CreateSchemaIds();
        var declared=adapter is InProcessDatabaseAdapter{SourceCatalog:{} published}?published.Schemas.Select(schema=>schema.Name):[];
        foreach(var schema in tables.Select(t=>t.SchemaName).Concat(views.Select(v=>v.Schema)).Concat(routines.Select(r=>r.Schema)).Concat(declared)){
            if(!schemas.ContainsKey(schema)){AddSchemaId(schemas,schema);}
        }
        var rows=new List<object?[]>();
        ColumnMetadata[] columns;
        var ownerNames=views.Select(v=>v.OwnerName).Concat(routines.Select(r=>r.Catalog?.OwnerName)).Where(n=>n is not null).Distinct(StringComparer.Ordinal).OrderBy(n=>n,StringComparer.Ordinal).ToArray();
        int? OwnerId(string? owner){if(owner is null){return null;}return Array.IndexOf(ownerNames,owner)+1;}
        var catalogName=name.ToLowerInvariant() switch{"all_objects"=>"objects","all_views"=>"views","all_columns"=>"columns","all_sql_modules"=>"sql_modules",_=>name.ToLowerInvariant()};
        if(TryConstraintCatalog(catalogName,adapter,tables,schemas,out result)){return true;}
        switch(catalogName){
            case "database_principals":
                columns=[new ColumnMetadata("name",typeof(string),"nvarchar",false,false,0,128),Col("principal_id",typeof(int),"int",1)];
                foreach(var owner in ownerNames){rows.Add([owner,OwnerId(owner)]);}break;
            case "schemas":
                columns=[new ColumnMetadata("name",typeof(string),"nvarchar",false,false,0,128),Col("schema_id",typeof(int),"int",1)];
                foreach(var schema in schemas){rows.Add([schema.Key,schema.Value]);}break;
            case "tables":
                result=TableCatalogRows(tables,schemas);
                return true;
            case "views":case "objects":
                columns=ObjectCatalogColumns();
                if(catalogName=="views"){columns=[..columns,Col("is_dropped_ledger_view",typeof(bool),"bit",16)];}
                if(catalogName=="objects"){for(var i=0;i<tables.Count;i++){rows.Add(CatalogTableObject(tables[i],TableId(i),schemas[tables[i].SchemaName]));}}
                for(var i=0;i<views.Count;i++){var v=views[i];object?[] row=[v.Name,ViewId(i),schemas[v.Schema],"V ","VIEW",false,false,false,(byte)0,(byte)0,false,false,false,(byte)0,null,OwnerId(v.OwnerName)];rows.Add(catalogName=="views"?[..row,false]:row);}
                if(catalogName=="objects"){
                    for(var i=0;i<routines.Count;i++){var r=routines[i];var (type,description)=RoutineType(r);rows.Add([r.Name,RoutineId(i),schemas[r.Schema],type,description,false,false,false,(byte)0,(byte)0,false,false,false,(byte)0,null,OwnerId(r.Catalog?.OwnerName)]);}
                    columns=[..columns,Col("parent_object_id",typeof(int),"int",16)];for(var index=0;index<rows.Count;index++){rows[index]=[..rows[index],0];}
                    foreach(var item in ConstraintObjects(adapter,tables)){rows.Add([item.Name,item.Id,schemas[item.Schema],item.Type,ConstraintDescription(item.Type),false,false,false,(byte)0,(byte)0,false,false,false,(byte)0,item.Table.CreateDate,null,item.ParentId]);}
                }break;
            case "procedures":
                columns=[new ColumnMetadata("name",typeof(string),"nvarchar",false,false,0,128),Col("object_id",typeof(int),"int",1),Col("schema_id",typeof(int),"int",2),new ColumnMetadata("type",typeof(string),"char",true,false,3,2),new ColumnMetadata("type_desc",typeof(string),"nvarchar",true,false,4,60),Col("is_ms_shipped",typeof(bool),"bit",5)];
                for(var i=0;i<routines.Count;i++){var r=routines[i];if((r.Catalog?.Kind??r.GeneratedMethod?.Kind)==RoutineKind.StoredProcedure){var (type,description)=RoutineType(r);rows.Add([r.Name,RoutineId(i),schemas[r.Schema],type,description,false]);}}break;
            case "sql_modules":
                columns=[Col("object_id",typeof(int),"int",0),new ColumnMetadata("definition",typeof(string),"nvarchar",true,false,1,-1),new ColumnMetadata("is_schema_bound",typeof(bool),"bit",true,false,2),Col("uses_native_compilation",typeof(bool),"bit",3)];
                for(var i=0;i<views.Count;i++){rows.Add([ViewId(i),views[i].Definition,SqlServerObjectCatalogProfile.IsSchemaBound(views[i].Definition),false]);}
                for(var i=0;i<routines.Count;i++){rows.Add([RoutineId(i),routines[i].Definition,null,false]);}break;
            case "system_sql_modules":
                columns=[Col("object_id",typeof(int),"int",0),new ColumnMetadata("definition",typeof(string),"nvarchar",true,false,1,-1)];break;
            case "extended_properties":
                columns=[Col("major_id",typeof(int),"int",0),Col("minor_id",typeof(int),"int",1),Col("class",typeof(byte),"tinyint",2),new ColumnMetadata("name",typeof(string),"nvarchar",false,false,3,128)];break;
            case "data_spaces":
                columns=[new ColumnMetadata("type",typeof(string),"char",false,false,0,2),Col("data_space_id",typeof(int),"int",1)];break;
            case "parameters":
                columns=[Col("object_id",typeof(int),"int",0),new ColumnMetadata("name",typeof(string),"nvarchar",true,false,1,128),Col("parameter_id",typeof(int),"int",2),new ColumnMetadata("system_type_id",typeof(byte),"tinyint",true,false,3),new ColumnMetadata("user_type_id",typeof(int),"int",true,false,4),new ColumnMetadata("max_length",typeof(short),"smallint",true,false,5),new ColumnMetadata("precision",typeof(byte),"tinyint",true,false,6),new ColumnMetadata("scale",typeof(byte),"tinyint",true,false,7),Col("is_output",typeof(bool),"bit",8)];
                for(var i=0;i<routines.Count;i++){
                    var routine=routines[i].Catalog;if(routine is null){continue;}
                    if(routine.Kind==RoutineKind.ScalarFunction&&routine.ReturnType is not null){AddParameter(RoutineId(i),"",0,routine.ReturnType,false);}
                    foreach(var parameter in routine.Parameters){AddParameter(RoutineId(i),parameter.Name,parameter.Ordinal,parameter.Type,parameter.IsOutput);}
                }break;
            case "generated_methods":
                columns=[Col("object_id",typeof(int),"int",0),Col("source_database_name",typeof(string),"nvarchar",1),Col("source_schema_name",typeof(string),"nvarchar",2),Col("source_name",typeof(string),"nvarchar",3),new ColumnMetadata("routine_kind",typeof(string),"nvarchar",true,false,4),new ColumnMetadata("declaring_type_name",typeof(string),"nvarchar",true,false,5),new ColumnMetadata("method_name",typeof(string),"nvarchar",true,false,6),new ColumnMetadata("source_file",typeof(string),"nvarchar",true,false,7),new ColumnMetadata("csharp_source",typeof(string),"nvarchar",true,false,8,-1),new ColumnMetadata("is_stub",typeof(bool),"bit",true,false,9)];
                for(var i=0;i<routines.Count;i++){var r=routines[i];var method=r.GeneratedMethod;rows.Add([RoutineId(i),sourceDatabase??adapter.DatabaseName,r.Schema,r.Name,(r.Catalog?.Kind??method?.Kind)?.ToString(),method?.DeclaringTypeName,method?.MethodName,method?.SourceFile,method?.CSharpSource,method?.IsStub]);}break;
            case "columns":
                columns=[Col("object_id",typeof(int),"int",0),Col("name",typeof(string),"nvarchar",1),Col("column_id",typeof(int),"int",2),Col("system_type_id",typeof(byte),"tinyint",3),Col("max_length",typeof(short),"smallint",4),Col("precision",typeof(byte),"tinyint",5),Col("scale",typeof(byte),"tinyint",6),Col("is_nullable",typeof(bool),"bit",7),Col("user_type_id",typeof(int),"int",8),new ColumnMetadata("collation_name",typeof(string),"nvarchar",true,false,9),Col("is_sparse",typeof(bool),"bit",10),Col("is_identity",typeof(bool),"bit",11),Col("is_computed",typeof(bool),"bit",12)];
                for(var i=0;i<tables.Count;i++){foreach(var c in tables[i].Columns){AddColumn(TableId(i),c);}}
                for(var i=0;i<views.Count;i++){foreach(var c in views[i].Columns){if(c.IsSqlUnsupported){continue;}var source=views[i].SourceColumns?.FirstOrDefault(x=>x.Ordinal==c.Ordinal)?.Type;AddColumn(ViewId(i),new(c.Name,c.Type.ClrType,c.Type.Name,c.IsNullable,false,c.Ordinal,c.Type.Length,c.Type.Precision,c.Type.Scale,c.Type.Collation,source?.SourceMaximumLength,source?.SourcePrecision,source?.SourceScale,sourceSqlTypeName:source?.SqlTypeName));}}
                for(var i=0;i<routines.Count;i++){
                    var routine=routines[i].Catalog;if(routine?.Kind!=RoutineKind.TableFunction){continue;}
                    foreach(var c in routine.ResultColumns){var type=ComparisonHost.ToSqlType(c.Type);AddColumn(RoutineId(i),new(c.Name,type.ClrType,type.Name,c.Type.IsNullable,false,c.Ordinal,type.Length,type.Precision,type.Scale,type.Collation,c.Type.SourceMaximumLength,c.Type.SourcePrecision,c.Type.SourceScale,sourceSqlTypeName:c.Type.SqlTypeName));}
                }break;
            case "computed_columns":
                columns=[Col("object_id",typeof(int),"int",0),Col("name",typeof(string),"nvarchar",1),Col("column_id",typeof(int),"int",2),Col("is_nullable",typeof(bool),"bit",3),Col("definition",typeof(string),"nvarchar",4),Col("is_persisted",typeof(bool),"bit",5)];for(var index=0;index<tables.Count;index++){foreach(var column in tables[index].Columns.Where(static column=>column.IsComputed)){rows.Add([TableId(index),column.Name,column.StableColumnId??column.Ordinal+1,column.IsNullable,column.ComputedDefinition,column.IsComputedPersisted]);}}break;
            case "identity_columns":
                columns=[Col("object_id",typeof(int),"int",0),Col("name",typeof(string),"nvarchar",1),Col("column_id",typeof(int),"int",2),Col("seed_value",typeof(object),"sql_variant",3),Col("increment_value",typeof(object),"sql_variant",4),Col("last_value",typeof(object),"sql_variant",5)];
                for(var index=0;index<tables.Count;index++){foreach(var column in tables[index].Columns.Where(static column=>column.IsIdentity)){
                    var type=new Seamless.Database.Query.SqlType(column.SqlTypeName,column.ClrType,column.MaximumLength,column.Precision,column.Scale,column.Collation);object? last=null;
                    if(adapter is InProcessDatabaseAdapter{GatewayTransactions:{TypedDdlEnabled:true} manager}){var session=DatabaseRegistry.CurrentSqlSession??new SessionContext(0,sourceDatabase??adapter.DatabaseName);var current=manager.IdentityCurrent(session,sourceDatabase??adapter.DatabaseName,tables[index].SchemaName,tables[index].TableName,false);last=Seamless.Database.Query.SqlScalarConversion.Assign(current,type);}
                    rows.Add([TableId(index),column.Name,column.StableColumnId??column.Ordinal+1,Seamless.Database.Query.SqlScalarConversion.Assign(column.IdentitySeed,type),Seamless.Database.Query.SqlScalarConversion.Assign(column.IdentityIncrement,type),last]);
                }}break;
            case "types":
                columns=[Col("name",typeof(string),"nvarchar",0),Col("system_type_id",typeof(byte),"tinyint",1),Col("user_type_id",typeof(int),"int",2),Col("schema_id",typeof(int),"int",3),Col("max_length",typeof(short),"smallint",4),Col("precision",typeof(byte),"tinyint",5),Col("scale",typeof(byte),"tinyint",6),Col("is_nullable",typeof(bool),"bit",7),Col("is_user_defined",typeof(bool),"bit",8),Col("is_assembly_type",typeof(bool),"bit",9)];
                foreach(var type in TypeShapes){rows.Add([type.Name,type.Id,UserTypeId(type.Name,type.Id),4,type.Length,type.Precision,type.Scale,true,false,type.Id==240]);}
                rows.Add(["sysname",(byte)231,256,4,(short)256,(byte)0,(byte)0,false,false,false]);break;
            case "indexes":
                columns=[Col("object_id",typeof(int),"int",0),new ColumnMetadata("name",typeof(string),"nvarchar",true,false,1,128),Col("index_id",typeof(int),"int",2),Col("type",typeof(byte),"tinyint",3),Col("type_desc",typeof(string),"nvarchar",4),Col("is_unique",typeof(bool),"bit",5),Col("is_primary_key",typeof(bool),"bit",6),Col("data_space_id",typeof(int),"int",7),Col("is_unique_constraint",typeof(bool),"bit",8),Col("is_hypothetical",typeof(bool),"bit",9)];
                for(var i=0;i<tables.Count;i++){var key=tables[i].PrimaryKey;if(key is not null){var type=key.IndexType;string? description=type switch{1=>"CLUSTERED",2=>"NONCLUSTERED",_=>null};rows.Add([TableId(i),key.Name,1,type,description,true,true,0,false,false]);}else{rows.Add([TableId(i),null,0,(byte)0,"HEAP",false,false,0,false,false]);}}
                foreach(var item in ConstraintObjects(adapter,tables).Where(static item=>item.Type=="UQ")){rows.Add([item.ParentId,item.Name,item.IndexId,(byte)2,"NONCLUSTERED",true,false,0,true,false]);}break;
            case "index_columns":
                columns=[Col("object_id",typeof(int),"int",0),Col("index_id",typeof(int),"int",1),Col("index_column_id",typeof(int),"int",2),Col("column_id",typeof(int),"int",3),Col("key_ordinal",typeof(byte),"tinyint",4),Col("is_descending_key",typeof(bool),"bit",5)];
                for(var i=0;i<tables.Count;i++){var table=tables[i];var key=table.PrimaryKey;if(key is null){continue;}for(var j=0;j<key.Columns.Count;j++){var column=table.Columns.FirstOrDefault(c=>string.Equals(c.Name,key.Columns[j].Name,StringComparison.OrdinalIgnoreCase))??throw new InvalidDataException($"Primary key column missing: {key.Columns[j].Name}.");rows.Add([TableId(i),1,j+1,column.StableColumnId??column.Ordinal+1,(byte)(j+1),key.Columns[j].IsDescending]);}}
                foreach(var item in ConstraintObjects(adapter,tables).Where(static item=>item.Type=="UQ")){var keys=KeyColumns(item);for(var index=0;index<keys.Count;index++){var column=item.Metadata.Columns.Single(column=>column.Name.Equals(keys[index].Name,StringComparison.OrdinalIgnoreCase));rows.Add([item.ParentId,item.IndexId,index+1,column.StableColumnId??column.Ordinal+1,checked((byte)(index+1)),keys[index].IsDescending]);}}break;
            default:result=QueryResult.Empty;return false;
        }
        result=new(columns,rows,rows.Count);return true;
        int TableId(int index)=>tables[index].StableObjectId??(100+index);
        int ViewId(int index)=>views[index].StableObjectId??100+typedTableCount+index;
        int RoutineId(int index)=>100+typedTableCount+views.Count+index;
        void AddParameter(int objectId,string parameterName,int ordinal,DatabaseType dataType,bool output){
            var shape=TypeShapes.FirstOrDefault(t=>t.Name.Equals(dataType.SqlTypeName,StringComparison.OrdinalIgnoreCase));
            if(shape.Name is null){rows.Add([objectId,parameterName,ordinal,null,null,dataType.SourceMaximumLength,dataType.SourcePrecision,dataType.SourceScale,output]);return;}
            short length=shape.Length;
            if(dataType.MaximumLength is int max&&shape.Name is "nvarchar" or "nchar" or "varchar" or "char" or "varbinary" or "binary"){
                if(max<0){length=-1;}else{length=checked((short)(max*(shape.Name is "nvarchar" or "nchar"?2:1)));}
            }
            rows.Add([objectId,parameterName,ordinal,shape.Id,UserTypeId(shape.Name,shape.Id),dataType.SourceMaximumLength??length,dataType.SourcePrecision??dataType.Precision??shape.Precision,dataType.SourceScale??dataType.Scale??shape.Scale,output]);
        }
        void AddColumn(int objectId,ColumnMetadata c){
            if(c.IsSqlUnsupported){return;}
            var type=TypeShapes.FirstOrDefault(t=>t.Name.Equals(c.SourceSqlTypeName??c.SqlTypeName,StringComparison.OrdinalIgnoreCase));
            if(type.Name is null){throw new NotSupportedException($"SQL type '{c.SourceSqlTypeName??c.SqlTypeName}' is not supported by sys.columns.");}
            var length=type.Length;var precision=c.Precision??type.Precision;var scale=c.Scale??type.Scale;
            if(c.MaximumLength is int max&&(type.Name is "nvarchar" or "nchar" or "varchar" or "char" or "varbinary" or "binary")){
                if(max<0){length=-1;}else{var bytes=max;if(type.Name is "nvarchar" or "nchar"){bytes=checked(bytes*2);}length=checked((short)bytes);}
            }
            if(type.Name is "decimal" or "numeric"){length=(short)(precision<=9?5:precision<=19?9:precision<=28?13:17);}
            rows.Add([objectId,c.Name,c.StableColumnId??c.Ordinal+1,type.Id,c.SourceMaximumLength??length,c.SourcePrecision??precision,c.SourceScale??scale,c.IsNullable,UserTypeId(type.Name,type.Id),c.Collation,false,c.IsIdentity,c.IsComputed]);
        }
    }
    private static ColumnMetadata[] ObjectCatalogColumns()=>[
        new("name",typeof(string),"nvarchar",false,false,0,128),Col("object_id",typeof(int),"int",1),Col("schema_id",typeof(int),"int",2),
        new("type",typeof(string),"char",true,false,3,2),new("type_desc",typeof(string),"nvarchar",true,false,4,60),Col("is_ms_shipped",typeof(bool),"bit",5),
        Col("is_memory_optimized",typeof(bool),"bit",6),Col("is_filetable",typeof(bool),"bit",7),Col("temporal_type",typeof(byte),"tinyint",8),
        Col("ledger_type",typeof(byte),"tinyint",9),Col("is_external",typeof(bool),"bit",10),Col("is_node",typeof(bool),"bit",11),
        Col("is_edge",typeof(bool),"bit",12),Col("ledger_view_type",typeof(byte),"tinyint",13),new("create_date",typeof(DateTime),"datetime",true,false,14),
        new("principal_id",typeof(int),"int",true,false,15)];

    internal static ColumnMetadata[] TableCatalogColumns()=>[..ObjectCatalogColumns(),new("history_table_id",typeof(int),"int",true,false,16),
        Col("durability",typeof(byte),"tinyint",17),Col("is_dropped_ledger_table",typeof(bool),"bit",18)];

    internal static QueryResult TableCatalogRows(IReadOnlyList<TableMetadata> tables,IReadOnlyDictionary<string,int> schemas,Action<long>? reserve=null){
        var rows=new List<object?[]>();
        for(var index=0;index<tables.Count;index++){
            var table=tables[index];
            reserve?.Invoke(768);
            rows.Add([..CatalogTableObject(table,table.StableObjectId??100+index,schemas[table.SchemaName]),null,(byte)0,false]);
        }
        return new(TableCatalogColumns(),rows,rows.Count);
    }

    private static object?[] CatalogTableObject(TableMetadata table,int objectId,int schemaId)=>
        [table.TableName,objectId,schemaId,"U ","USER_TABLE",false,false,false,(byte)0,(byte)0,false,false,false,(byte)0,table.CreateDate,null];

    private static (string? Type,string? Description) RoutineType(DatabaseRoutineDefinition routine){
        var sourceType=routine.Catalog?.SourceObjectType;
        if(sourceType is not null){return sourceType.ToUpperInvariant() switch{
            "P"=>("P ","SQL_STORED_PROCEDURE"),"PC"=>("PC","CLR_STORED_PROCEDURE"),"FN"=>("FN","SQL_SCALAR_FUNCTION"),"FS"=>("FS","CLR_SCALAR_FUNCTION"),"IF"=>("IF","SQL_INLINE_TABLE_VALUED_FUNCTION"),"TF"=>("TF","SQL_TABLE_VALUED_FUNCTION"),"FT"=>("FT","CLR_TABLE_VALUED_FUNCTION"),_=>(null,null)
        };}
        return (routine.Catalog?.Kind??routine.GeneratedMethod?.Kind) switch{
            RoutineKind.StoredProcedure=>("P ","SQL_STORED_PROCEDURE"),RoutineKind.ScalarFunction=>("FN","SQL_SCALAR_FUNCTION"),RoutineKind.TableFunction=>("TF","SQL_TABLE_VALUED_FUNCTION"),_=>(null,null)
        };
    }
    private static int UserTypeId(string name,byte id)=>name switch{"hierarchyid"=>128,"geometry"=>129,"geography"=>130,_=>id};
    private static ColumnMetadata Col(string name,Type type,string sql,int ordinal)=>new(name,type,sql,false,false,ordinal);
    private static readonly (string Name,byte Id,short Length,byte Precision,byte Scale)[] TypeShapes=[
        ("tinyint",48,1,3,0),("smallint",52,2,5,0),("int",56,4,10,0),("bigint",127,8,19,0),("bit",104,1,1,0),
        ("char",175,8000,0,0),("varchar",167,8000,0,0),("nchar",239,8000,0,0),("nvarchar",231,8000,0,0),
        ("binary",173,8000,0,0),("varbinary",165,8000,0,0),("timestamp",189,8,0,0),("decimal",106,17,18,0),("numeric",108,17,18,0),
        ("float",62,8,53,0),("real",59,4,24,0),("date",40,3,10,0),("time",41,5,16,7),("datetime2",42,8,27,7),
        ("datetimeoffset",43,10,34,7),("smalldatetime",58,4,16,0),("datetime",61,8,23,3),("uniqueidentifier",36,16,0,0),
        ("money",60,8,19,4),("smallmoney",122,4,10,4),("xml",241,-1,0,0),("text",35,16,0,0),("ntext",99,16,0,0),("image",34,16,0,0),
        ("hierarchyid",240,892,0,0),("geometry",240,-1,0,0),("geography",240,-1,0,0)
    ];

    private static byte GetSystemTypeId(Type clrType){
        var u=Nullable.GetUnderlyingType(clrType)??clrType;
        if(u==typeof(int)) return 56;
        if(u==typeof(long)) return 127;
        if(u==typeof(short)) return 52;
        if(u==typeof(byte)) return 48;
        if(u==typeof(bool)) return 104;
        if(u==typeof(string)) return 231;
        if(u==typeof(DateTime)) return 42;
        if(u==typeof(double)) return 62;
        if(u==typeof(float)) return 59;
        return 231;
    }
}
