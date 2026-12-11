using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Execution;
using Seamless.Security;

namespace Seamless.Database.Gateway.Tds;

public sealed partial class TdsSession{
    private SqlTable? FindProtectedMetadata(SqlObjectName name,AuthorizationLease authorization){
        if(!name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)){return null;}
        var policy=this.Protection!.Policy;
        if(name.Name.Equals("databases",StringComparison.OrdinalIgnoreCase)){
            return new(name,[new("name",MetadataName,false,name)],_=>this.sqlEngine.Databases.Databases
                .Where(database=>policy.CanDiscover(authorization,database.Name)).Select(database=>new object?[]{database.Name}));
        }
        if(name.Name.Equals("schemas",StringComparison.OrdinalIgnoreCase)){
            return new(name,[new("name",MetadataName,false,name),new("schema_id",SqlType.Int,false,name,1)],
                cancellation=>this.ReadProtectedSchemas(name.Database,authorization,cancellation));
        }
        if(!name.Database.Equals(this.sessionContext.DatabaseName,StringComparison.OrdinalIgnoreCase)){return null;}
        var catalog=name.Name.ToLowerInvariant();
        IReadOnlyList<ColumnMetadata> metadata;
        if(catalog=="tables"){metadata=SystemCatalogEmulator.TableCatalogColumns();}
        else if(SystemCatalogEmulator.TryConstraintCatalog(catalog,null,[],SystemCatalogEmulator.CreateSchemaIds(),out var constraints)){metadata=constraints.Columns;}
        else{return null;}
        var columns=metadata.Select(column=>new SqlColumn(column.Name,
            new(column.SqlTypeName,column.ClrType,column.MaximumLength,column.Precision,column.Scale,column.Collation),column.IsNullable,name,column.Ordinal)).ToArray();
        return new(name,columns,cancellation=>this.ReadProtectedTableCatalog(name.Database,catalog,authorization,cancellation));
    }

    private IEnumerable<object?[]> ReadProtectedTableCatalog(string database,string catalog,AuthorizationLease authorization,CancellationToken cancellation){
        using var memory=this.CreateMetadataBudget(cancellation).ReserveMemory(256);
        var policy=this.Protection!.Policy;
        var permissions=SecurityPermission.Discover;
        if(catalog!="tables"){permissions|=SecurityPermission.ReadSource;}
        var result=this.ReadMetadataDatabase(database,registration=>{
            var ids=SystemCatalogEmulator.CreateSchemaIds();
            var visible=new List<TableMetadata>();
            var tables=registration.Adapter is InProcessDatabaseAdapter native?native.EnumerateTables():registration.Adapter.GetTables();
            foreach(var table in tables){
                Register(table.SchemaName);
                if(policy.CanAccessTable(authorization,registration.Name,registration.Adapter,table,permissions)){
                    Reserve(32);
                    visible.Add(table);
                }
            }
            if(catalog=="tables"){return SystemCatalogEmulator.TableCatalogRows(visible,ids,Reserve);}
            SystemCatalogEmulator.TryConstraintCatalog(catalog,registration.Adapter,visible,ids,out var constraints,Reserve);
            return constraints;
            void Register(string schema){
                cancellation.ThrowIfCancellationRequested();
                if(!ids.ContainsKey(schema)){
                    Reserve(64);
                    SystemCatalogEmulator.AddSchemaId(ids,schema);
                }
            }
        });
        foreach(var row in result.Rows){
            cancellation.ThrowIfCancellationRequested();
            yield return row;
        }
        void Reserve(long bytes){
            cancellation.ThrowIfCancellationRequested();
            memory.Resize(checked(memory.Bytes+bytes));
        }
    }

    private IEnumerable<object?[]> ReadProtectedSchemas(string database,AuthorizationLease authorization,CancellationToken cancellation){
        using var memory=this.CreateMetadataBudget(cancellation).ReserveMemory(128);
        var policy=this.Protection!.Policy;
        var schemas=this.ReadMetadataDatabase(database,registration=>{
            var ids=SystemCatalogEmulator.CreateSchemaIds();
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ordered=new List<(string Name,int Id)>();
            var tables=registration.Adapter is InProcessDatabaseAdapter native?native.EnumerateTables():registration.Adapter.GetTables();
            foreach(var table in tables){
                var id=Register(table.SchemaName);
                if(policy.CanAccessTable(authorization,registration.Name,registration.Adapter,table,SecurityPermission.Discover)){List(table.SchemaName,id);}
            }
            foreach(var view in registration.Views){
                var id=Register(view.Schema);
                if(view.NativeRows is not null||policy.AccessSqlObject(authorization,registration.Adapter,new(registration.Name,view.Schema,view.Name),SecurityResourceKind.View,
                    SecurityPermission.Discover) is not null){List(view.Schema,id);}
            }
            foreach(var routine in registration.Routines){
                var id=Register(routine.Schema);
                if(routine.Catalog is{} definition&&(routine.IsPublishedReadFunction||policy.AccessSqlObject(authorization,registration.Adapter,
                    new(registration.Name,routine.Schema,routine.Name),RoutineSecurityKind(definition.Kind),
                    SecurityPermission.Discover) is not null)){List(routine.Schema,id);}
            }
            if(registration.Adapter is InProcessDatabaseAdapter{SourceCatalog:{} catalog}){
                foreach(var schema in catalog.Schemas){
                    var id=Register(schema.Name);
                    if(policy.CanDiscoverSchema(authorization,registration.Name,registration.Adapter,schema.Name)){List(schema.Name,id);}
                }
            }
            return ordered;
            int Register(string name){
                cancellation.ThrowIfCancellationRequested();
                if(ids.TryGetValue(name,out var id)){return id;}
                // 権限で絞る前のカタログの順序と同じ番号を使う。
                memory.Resize(checked(memory.Bytes+64));
                return SystemCatalogEmulator.AddSchemaId(ids,name);
            }
            void List(string name,int id){
                if(name.Length==0||seen.Contains(name)){return;}
                memory.Resize(checked(memory.Bytes+64));
                seen.Add(name);
                ordered.Add((name,id));
            }
        });
        foreach(var (name,id) in schemas){
            cancellation.ThrowIfCancellationRequested();
            yield return [name,id];
        }
    }

    private static bool IsSessionContextValue(string parameter,int index)=>parameter.Length==0?index==1:parameter.Equals("@value",StringComparison.OrdinalIgnoreCase);
    private static object? SessionContextArgument(object? value,SqlType type){
        if(value is not string text||type.Name is not("nvarchar" or "nchar" or "varchar" or "char")){return value;}
        var length=TdsPacketWriter.VariantTextLength(text,type.Name,type.Collation);
        return new SqlVariantText(text,type.Name,type.Collation,type.Length??Math.Max(1,length));
    }
    private QueryResult? ExecuteProtectedMetadataProcedure(SqlObjectName name,IEnumerable<(string Name,object? Value,bool Output)> arguments,AuthorizationLease authorization){
        var procedure=name.Name.ToLowerInvariant();
        if(name.Schema.ToLowerInvariant() is not("" or "dbo" or "sys")){return null;}
        if(procedure is "sp_helptext" or "sp_stored_procedures" or "sp_sproc_columns_100" or "sp_fkeys"
            or "sp_statistics" or "sp_statistics_100" or "sp_tables" or "sp_pkeys"){
            this.StartMetadataHistory(procedure,authorization);
        }
        if(procedure=="sp_seamless_script_schema"&&name.Schema.Equals("sys",StringComparison.OrdinalIgnoreCase)){
            return this.ScriptProtectedSchema(name,arguments,authorization);
        }
        if(procedure=="sp_set_session_context"&&name.Schema.ToLowerInvariant() is "" or "sys"){
            if(!name.Database.Equals(this.sessionContext.DatabaseName,StringComparison.OrdinalIgnoreCase)){
                throw new SqlQueryException("Session context must be set on the current connection.",229);
            }
            authorization.ThrowIfCancellationRequested();
            var contextArguments=BindNamedOrPositionalValues([
                new("@key",SqlType.String),new("@value",new("sql_variant",typeof(object))){HasDefault=true},
                new("@read_only",SqlType.Bit){HasDefault=true,DefaultValue=false}
            ],arguments);
            if(contextArguments["@key"] is null){throw new SqlQueryException("The session context key cannot be NULL.",225);}
            if(contextArguments["@key"] is not string key){throw new SqlQueryException("A session context key must be a string.",15666);}
            if(contextArguments["@read_only"] is null){throw new SqlQueryException("The read-only flag cannot be NULL.",15600);}
            var readOnly=SqlScalarConversion.Assign(contextArguments["@read_only"],SqlType.Bit) is true;
            this.sessionContext.SetSqlSessionValue(key,contextArguments["@value"],readOnly);
            return QueryResult.Empty;
        }
        if(procedure=="sp_helptext"){return this.ReadProtectedObjectSource(name,arguments,authorization);}
        if(procedure is "sp_stored_procedures" or "sp_sproc_columns_100"){return this.ReadProtectedRoutines(name,arguments,authorization,procedure=="sp_sproc_columns_100");}
        if(procedure=="sp_fkeys"){return this.ReadProtectedForeignKeys(name,arguments,authorization);}
        if(procedure is "sp_statistics" or "sp_statistics_100"){return this.ReadProtectedIndexes(name,arguments,authorization,procedure=="sp_statistics_100");}
        if(procedure is not("sp_tables" or "sp_pkeys")){return null;}
        var isTables=procedure=="sp_tables";
        var values=BindNamedOrPositionalValues(isTables?TableArguments:KeyArguments,arguments);
        var tableName=Text("@table_name");
        var schema=Text("@table_owner");
        var qualifier=Text("@table_qualifier");
        var policy=this.Protection!.Policy;
        if(qualifier is not null&&!qualifier.Equals(name.Database,StringComparison.OrdinalIgnoreCase)){
            // 一覧取得の呼び出しで接続先データベースを切り替えない。
            return isTables?TableResult([]):KeyResult([]);
        }
        if(!policy.CanDiscover(authorization,name.Database)){throw new SqlQueryException("The identity is not permitted to discover this database.",229);}
        var types=isTables?Text("@table_type")?.Split(',').Select(static type=>type.Trim().Trim('\'','"').Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase):null;
        var cancellation=this.sessionContext.CancellationToken;
        var memory=this.CreateMetadataBudget(cancellation).ReserveMemory(64);
        try{
            var result=this.ReadMetadataDatabase(name.Database,registration=>{
                var rows=new List<object?[]>();
                if(isTables){
                    if(types is null||types.Contains("TABLE")){
                        foreach(var table in VisibleTables(registration,authorization)){
                            if(Matches(table.SchemaName,schema,registration)&&Matches(table.TableName,tableName,registration)){
                                ReserveRow(5);
                                rows.Add([registration.Name,table.SchemaName,table.TableName,"TABLE",null]);
                            }
                        }
                    }
                    if(types is null||types.Contains("VIEW")){
                        foreach(var view in VisibleViews(registration,authorization)){
                            if(Matches(view.Schema,schema,registration)&&Matches(view.Name,tableName,registration)){
                                ReserveRow(5);
                                rows.Add([registration.Name,view.Schema,view.Name,"VIEW",null]);
                            }
                        }
                    }
                    return TableResult(rows);
                }
                if(tableName is null){return KeyResult(rows);}
                var tableWithKey=this.sqlEngine.Databases.SchemaResolution.Find(new(registration.Name,schema??"",tableName),
                    schema is not null,candidate=>this.VisibleTables(registration,authorization).FirstOrDefault(table=>
                        table.TableName.Equals(candidate.Name,StringComparison.OrdinalIgnoreCase)
                        &&table.SchemaName.Equals(candidate.Schema,StringComparison.OrdinalIgnoreCase)),out _);
                if(tableWithKey?.PrimaryKey is{} key){
                    for(var index=0;index<key.Columns.Count;index++){
                        ReserveRow(6);
                        rows.Add([registration.Name,tableWithKey.SchemaName,tableWithKey.TableName,key.Columns[index].Name,checked((short)(index+1)),key.Name]);
                    }
                }
                return KeyResult(rows);
            });
            this.sessionContext.RetainResults(memory);
            return result;
        }catch{
            memory.Dispose();
            throw;
        }
        void ReserveRow(int fields){
            cancellation.ThrowIfCancellationRequested();
            memory.Resize(checked(memory.Bytes+64L+fields*(IntPtr.Size+32L)));
        }
        string? Text(string key)=>values[key] switch{null=>null,string value when value.Length<=1024=>value,_=>throw ArgumentsDoNotMatch()};
    }

    private static readonly SqlParameter[] IndexArguments=[..KeyArguments,new("@index_name",MetadataName),
        new("@is_unique",MetadataName),new("@accuracy",MetadataName)];

    private QueryResult ReadProtectedIndexes(SqlObjectName target,IEnumerable<(string Name,object? Value,bool Output)> arguments,
        AuthorizationLease authorization,bool wideStatistics){
        var values=BindNamedOrPositionalValues(IndexArguments,arguments,allowOmitted:true);
        var tableName=Text("@table_name");var schema=Text("@table_owner");var database=Text("@table_qualifier");var indexName=Text("@index_name");
        var unique=Text("@is_unique")?.ToUpperInvariant();var accuracy=Text("@accuracy")?.ToUpperInvariant();
        if(unique is not(null or "Y" or "N")||accuracy is not(null or "Q" or "E")){throw ArgumentsDoNotMatch();}
        if(!this.Protection!.Policy.CanDiscover(authorization,target.Database)){throw new SqlQueryException("The identity is not permitted to discover this database.",229);}
        var statisticsType=wideStatistics?typeof(long):typeof(int);var statisticsSql=wideStatistics?"bigint":"int";
        ColumnMetadata[] columns=[NameColumn("TABLE_QUALIFIER",0),NameColumn("TABLE_OWNER",1),NameColumn("TABLE_NAME",2),
            new("NON_UNIQUE",typeof(short),"smallint",false,false,3),NameColumn("INDEX_QUALIFIER",4),NameColumn("INDEX_NAME",5),
            new("TYPE",typeof(short),"smallint",false,false,6),new("SEQ_IN_INDEX",typeof(short),"smallint",false,false,7),NameColumn("COLUMN_NAME",8),
            new("COLLATION",typeof(string),"varchar",false,false,9,1),new("CARDINALITY",statisticsType,statisticsSql,true,false,10),
            new("PAGES",statisticsType,statisticsSql,true,false,11),new("FILTER_CONDITION",typeof(string),"varchar",true,false,12,128)];
        if(tableName is not{} relation||database is not null&&!SameName(target.Database,database)){return new(columns,[],-1);}
        var cancellation=this.sessionContext.CancellationToken;
        var memory=this.CreateMetadataBudget(cancellation).ReserveMemory(64);
        try{
            var rows=this.ReadMetadataDatabase(target.Database,registration=>{
                var result=new List<object?[]>();
                if(registration.Adapter is not InProcessDatabaseAdapter{SourceCatalog:{} catalog}){return result;}
                var table=this.sqlEngine.Databases.SchemaResolution.Find(new(registration.Name,schema??"",relation),schema is not null,
                    candidate=>this.VisibleTables(registration,authorization).FirstOrDefault(item=>SameName(item.SchemaName,candidate.Schema)
                        &&SameName(item.TableName,candidate.Name)),out _);
                if(table is null){return result;}
                var definition=catalog.Schemas.Single(item=>SameName(item.Name,table.SchemaName)).Tables.Single(item=>SameName(item.Name,table.TableName));
                var indexes=definition.UniqueKeys.Select(key=>(key.Name,key.Columns,Type:(short)3,NonUnique:(short)0));
                if(definition.PrimaryKey is{} primary){indexes=indexes.Append((primary.Name,primary.Columns,primary.IndexType==1?(short)1:(short)3,(short)0));}
                if(unique!="Y"){
                    indexes=indexes.Concat(definition.SecondaryIndexes.Select(index=>(index.Name,
                        (IReadOnlyList<KeyColumnCatalog>)new KeyColumnCatalog[]{new(index.Column,false)},(short)3,(short)1)));
                }
                foreach(var index in indexes.OrderBy(item=>item.Type).ThenBy(item=>item.Name,StringComparer.OrdinalIgnoreCase)){
                    if(!Matches(index.Name,indexName,registration)){continue;}
                    for(var ordinal=0;ordinal<index.Columns.Count;ordinal++){
                        cancellation.ThrowIfCancellationRequested();
                        memory.Resize(checked(memory.Bytes+64L+columns.Length*(IntPtr.Size+32L)));
                        var column=index.Columns[ordinal];
                        result.Add([registration.Name,table.SchemaName,table.TableName,index.NonUnique,table.TableName,index.Name,index.Type,
                            checked((short)(ordinal+1)),column.Name,column.IsDescending?"D":"A",null,null,null]);
                    }
                }
                return result;
            });
            this.sessionContext.RetainResults(memory);
            return new(columns,rows,-1){StatementKind=SqlCommandKind.Select};
        }catch{memory.Dispose();throw;}
        string? Text(string key)=>values[key] switch{null=>null,string value when value.Length<=128=>value,_=>throw ArgumentsDoNotMatch()};
        static bool SameName(string left,string right)=>string.Equals(left,right,StringComparison.OrdinalIgnoreCase);
    }

    private QueryResult ReadProtectedForeignKeys(SqlObjectName target,IEnumerable<(string Name,object? Value,bool Output)> arguments,AuthorizationLease authorization,bool jdbc=false){
        var filters=BindNamedOrPositionalValues(ForeignKeyArguments,arguments,allowOmitted:true);
        var parentName=ReadName("@pktable_name");var parentSchema=ReadName("@pktable_owner");var parentDatabase=ReadName("@pktable_qualifier");
        var childName=ReadName("@fktable_name");var childSchema=ReadName("@fktable_owner");var childDatabase=ReadName("@fktable_qualifier");
        if(!this.Protection!.Policy.CanDiscover(authorization,target.Database)){throw new SqlQueryException("The identity is not permitted to discover this database.",229);}
        if(!MatchesName(target.Database,parentDatabase)||!MatchesName(target.Database,childDatabase)){return ForeignKeyResult([],jdbc);}
        var cancellation=this.sessionContext.CancellationToken;
        var memory=this.CreateMetadataBudget(cancellation).ReserveMemory(64);
        try{
            var rows=this.ReadMetadataDatabase(target.Database,registration=>{
                var result=new List<object?[]>();
                if(registration.Adapter is not InProcessDatabaseAdapter{SourceCatalog:{} catalog} adapter){return result;}
                bool Visible(string schema,string name)=>adapter.FindTable(Quote(schema)+"."+Quote(name)) is{} table
                    &&this.Protection!.Policy.CanAccessTable(authorization,registration.Name,adapter,table,SecurityPermission.Discover);
                foreach(var owner in catalog.Schemas.Where(owner=>MatchesName(owner.Name,childSchema))){
                    foreach(var child in owner.Tables.Where(child=>MatchesName(child.Name,childName)&&child.ForeignKeys.Count>0)){
                        cancellation.ThrowIfCancellationRequested();
                        if(!Visible(owner.Name,child.Name)){continue;}
                        foreach(var key in child.ForeignKeys){
                            if(!MatchesName(key.ReferencedSchema,parentSchema)||!MatchesName(key.ReferencedTable,parentName)||!Visible(key.ReferencedSchema,key.ReferencedTable)){continue;}
                            var parent=catalog.Schemas.Single(schema=>MatchesName(schema.Name,key.ReferencedSchema)).Tables.Single(table=>MatchesName(table.Name,key.ReferencedTable));
                            var primary=parent.PrimaryKey;
                            var referencedName=primary is not null&&References(primary.Columns)?primary.Name:parent.UniqueKeys.First(candidate=>References(candidate.Columns)).Name;
                            for(var index=0;index<key.Columns.Count;index++){
                                cancellation.ThrowIfCancellationRequested();
                                var pair=key.Columns[index];
                                memory.Resize(checked(memory.Bytes+64L+14*(IntPtr.Size+32L)));
                                result.Add([registration.Name,key.ReferencedSchema,parent.Name,pair.ReferencedColumn,registration.Name,owner.Name,child.Name,pair.Column,
                                    checked((short)(index+1)),ActionCode(key.UpdateAction),ActionCode(key.DeleteAction),key.Name,referencedName,(short)7]);
                            }
                            bool References(IReadOnlyList<KeyColumnCatalog> columns)=>columns.Select(static column=>column.Name)
                                .SequenceEqual(key.Columns.Select(static pair=>pair.ReferencedColumn),StringComparer.OrdinalIgnoreCase);
                        }
                    }
                }
                return result;
            });
            this.sessionContext.RetainResults(memory);
            return ForeignKeyResult(jdbc?rows.OrderBy(static row=>(string)row[1]!,StringComparer.OrdinalIgnoreCase)
                .ThenBy(static row=>(string)row[2]!,StringComparer.OrdinalIgnoreCase).ThenBy(static row=>(short)row[8]!):rows,jdbc);
        }catch{
            memory.Dispose();
            throw;
        }
        string? ReadName(string key)=>filters[key] switch{null=>null,string value when value.Length<=128=>value,_=>throw ArgumentsDoNotMatch()};
        static bool MatchesName(string value,string? filter)=>filter is null||value.Equals(filter,StringComparison.OrdinalIgnoreCase);
        static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
        object ActionCode(string action)=>jdbc
            ? (object)(action switch{"CASCADE"=>0,"NO_ACTION"=>3,"SET_NULL"=>2,"SET_DEFAULT"=>4,_=>throw new InvalidDataException("Unknown referential action.")})
            : (short)(action switch{"CASCADE"=>0,"NO_ACTION"=>1,"SET_NULL"=>2,"SET_DEFAULT"=>3,_=>throw new InvalidDataException("Unknown referential action.")});
    }

    private static QueryResult ForeignKeyResult(IEnumerable<object?[]> rows,bool jdbc){
        var columns=ForeignKeyShape.Select((column,index)=>{
            var name=jdbc?index switch{0=>"PKTABLE_CAT",1=>"PKTABLE_SCHEM",4=>"FKTABLE_CAT",5=>"FKTABLE_SCHEM",_=>column.Name}:column.Name;
            var type=jdbc&&index is 9 or 10?SqlType.Int:column.Type;
            return new ColumnMetadata(name,type.ClrType,type.Name,false,false,index,type.Length);
        }).ToArray();
        return new(columns,rows,-1){StatementKind=SqlCommandKind.Select};
    }

    private QueryResult? TryReadRoutineSourceBatch(string sql,AuthorizationLease authorization){
        if(sql.Length>4096||!sql.AsSpan().TrimStart().StartsWith("USE",StringComparison.OrdinalIgnoreCase)
            ||!sql.Contains("sp_helptext",StringComparison.OrdinalIgnoreCase)){return null;}
        var script=ScriptDomQuerySyntax.Parse(new TSql170Parser(true),sql,out var errors) as TSqlScript;
        if(errors.Count!=0||script?.Batches is not [{Statements:[UseStatement use,ExecuteStatement execute]}]
            ||!use.DatabaseName.Value.Equals(this.sessionContext.DatabaseName,StringComparison.OrdinalIgnoreCase)){return null;}
        var (target,arguments)=this.ReadProcedureInvocation(execute);
        if(!target.Name.Equals("sp_helptext",StringComparison.OrdinalIgnoreCase)){return null;}
        return this.ExecuteProtectedMetadataProcedure(target,arguments.Select(argument=>
            (argument.Variable?.Name??"",ReadProcedureArgument(argument.ParameterValue,null,null),argument.IsOutput)),authorization);
    }

    private QueryResult ReadProtectedObjectSource(SqlObjectName target,IEnumerable<(string Name,object? Value,bool Output)> arguments,AuthorizationLease authorization){
        var filters=BindNamedOrPositionalValues([new("@objname",MetadataName),new("@columnname",MetadataName)],arguments,allowOmitted:true);
        if(filters["@columnname"] is not null||filters["@objname"] is not string{Length:>0 and <=776} objectName){throw ArgumentsDoNotMatch();}
        var name=new TSql170Parser(true).ParseSchemaObjectName(new StringReader(objectName),out var errors);
        if(errors.Count!=0||name?.BaseIdentifier is null||name.ServerIdentifier is not null
            ||name.DatabaseIdentifier is{} database&&!database.Value.Equals(target.Database,StringComparison.OrdinalIgnoreCase)){
            throw new SqlQueryException("The routine must belong to the selected database.",229);
        }
        var policy=this.Protection!.Policy;
        var text=this.ReadMetadataDatabase(target.Database,registration=>{
            var written=new SqlObjectName(registration.Name,name.SchemaIdentifier?.Value??"",name.BaseIdentifier.Value);
            var view=this.sqlEngine.Databases.SchemaResolution.Find(written,name.SchemaIdentifier is not null,
                candidate=>registration.Views.FirstOrDefault(item=>item.Schema.Equals(candidate.Schema,StringComparison.OrdinalIgnoreCase)
                    &&item.Name.Equals(candidate.Name,StringComparison.OrdinalIgnoreCase)),out var viewName);
            if(view is not null){
                if(policy.AccessSqlObject(authorization,registration.Adapter,viewName,SecurityResourceKind.View,
                    SecurityPermission.Discover|SecurityPermission.ReadSource) is null){throw new SqlQueryException("The view source is unavailable.",15197);}
                return view.Definition??throw new SqlQueryException("The view source is unavailable.",15197);
            }
            var resolved=this.sqlEngine.Databases.ResolveRegisteredRoutineName(written,name.SchemaIdentifier is not null);
            var routine=registration.Routines.FirstOrDefault(candidate=>candidate.Name.Equals(resolved.Name,StringComparison.OrdinalIgnoreCase)
                &&candidate.Schema.Equals(resolved.Schema,StringComparison.OrdinalIgnoreCase));
            if(routine?.Catalog is not{} catalog
                ||policy.AccessSqlObject(authorization,registration.Adapter,resolved,RoutineSecurityKind(catalog.Kind),
                    SecurityPermission.Discover|SecurityPermission.ReadSource) is null){
                throw new SqlQueryException("The routine source is unavailable.",15197);
            }
            if(routine.Definition is{} definition){return definition;}
            if(routine.Author is{} author){
                const string header="-- Defined in the published C# schema assembly.";
                return author.Source is{} source?header+"\n"+string.Join("\n",source.Replace("\r\n","\n",StringComparison.Ordinal).Split('\n').Select(line=>"-- "+line)):header;
            }
            throw new SqlQueryException("The routine source is unavailable.",15197);
        });
        return new([new("Text",typeof(string),"nvarchar",false,false,0,255)],ReadSourceLines(text),-1){StatementKind=SqlCommandKind.Select};
    }

    private IEnumerable<object?[]> ReadSourceLines(string source){
        for(var start=0;start<source.Length;){
            this.sessionContext.CancellationToken.ThrowIfCancellationRequested();
            var length=Math.Min(255,source.Length-start);
            var lineFeed=source.AsSpan(start,length).IndexOf('\n');
            if(lineFeed>=0){length=lineFeed+1;}
            if(char.IsHighSurrogate(source[start+length-1])&&start+length<source.Length){length--;}
            yield return [source.Substring(start,length)];
            start+=length;
        }
    }

    private static SecurityResourceKind RoutineSecurityKind(RoutineKind kind)=>kind switch{
        RoutineKind.StoredProcedure=>SecurityResourceKind.Procedure,
        RoutineKind.ScalarFunction=>SecurityResourceKind.ScalarFunction,
        RoutineKind.TableFunction=>SecurityResourceKind.TableFunction,
        _=>throw new InvalidDataException("Unknown routine kind."),
    };

    private static readonly Lazy<SqlParameter[]> RoutineArguments=new(()=>[
        new("@sp_name",MetadataName),new("@sp_owner",MetadataName),new("@sp_qualifier",MetadataName),new("@fUsePattern",SqlType.Int)]);
    private static readonly Lazy<SqlParameter[]> RoutineColumnArguments=new(()=>[
        new("@procedure_name",MetadataName),new("@procedure_owner",MetadataName),new("@procedure_qualifier",MetadataName),
        new("@column_name",MetadataName),new("@ODBCVer",SqlType.Int),new("@fUsePattern",SqlType.Int)]);
    private QueryResult ReadProtectedRoutines(SqlObjectName target,IEnumerable<(string Name,object? Value,bool Output)> arguments,AuthorizationLease authorization,bool columns){
        var filters=BindNamedOrPositionalValues((columns?RoutineColumnArguments:RoutineArguments).Value,arguments,allowOmitted:true);
        var name=Pattern(columns?"@procedure_name":"@sp_name");
        var schema=Pattern(columns?"@procedure_owner":"@sp_owner");
        var database=Pattern(columns?"@procedure_qualifier":"@sp_qualifier");
        var column=columns?Pattern("@column_name"):null;
        var usePattern=filters["@fUsePattern"] switch{
            null or 1 or (short)1 or (byte)1 or 1m or "1" or true=>true,
            0 or (short)0 or (byte)0 or 0m or "0" or false=>false,
            _=>throw ArgumentsDoNotMatch(),
        };
        if(columns&&filters["@ODBCVer"] is not(null or 3 or (short)3 or (byte)3 or 3m or "3")){throw ArgumentsDoNotMatch();}
        if(database is not null&&!database.Equals(target.Database,StringComparison.OrdinalIgnoreCase)){return Result([]);}
        var policy=this.Protection!.Policy;
        if(!policy.CanDiscover(authorization,target.Database)){throw new SqlQueryException("The identity is not permitted to discover this database.",229);}
        var cancellation=this.sessionContext.CancellationToken;
        var memory=this.CreateMetadataBudget(cancellation).ReserveMemory(64);
        try{
            var result=this.ReadMetadataDatabase(target.Database,registration=>{
                var rows=new List<object?[]>();
                foreach(var routine in registration.Routines){
                    cancellation.ThrowIfCancellationRequested();
                    if(routine.Catalog is not{} catalog||!MatchesFilter(routine.Schema,schema,registration)){continue;}
                    var numberedName=routine.Name+(catalog.Kind==RoutineKind.StoredProcedure?";1":";0");
                    if(!MatchesFilter(routine.Name,name,registration)&&!(columns&&MatchesFilter(numberedName,name,registration))){continue;}
                    var kind=RoutineSecurityKind(catalog.Kind);
                    if(!routine.IsPublishedReadFunction&&policy.AccessSqlObject(authorization,registration.Adapter,new(registration.Name,routine.Schema,routine.Name),kind,SecurityPermission.Discover) is null){continue;}
                    if(!columns){Reserve(8);rows.Add([registration.Name,routine.Schema,numberedName,-1,-1,-1,null,(short)2]);continue;}
                    var returnType=catalog.Kind==RoutineKind.StoredProcedure?SqlType.Int:
                        catalog.ReturnType is{} returned?ComparisonHost.ToSqlType(returned):null;
                    if(returnType is not null){AddColumn("@RETURN_VALUE",0,5,returnType,catalog.Kind!=RoutineKind.StoredProcedure);}
                    foreach(var parameter in catalog.Parameters){
                        AddColumn(parameter.Name,parameter.Ordinal,parameter.IsOutput?(short)2:(short)1,ComparisonHost.ToSqlType(parameter.Type),parameter.Type.IsNullable);
                    }
                    void AddColumn(string parameterName,int ordinal,short columnKind,SqlType type,bool nullable){
                        cancellation.ThrowIfCancellationRequested();
                        if(!MatchesFilter(parameterName,column,registration)){return;}
                        Reserve(28);
                        rows.Add(RoutineColumnRow(registration.Name,routine.Schema,numberedName,parameterName,ordinal,columnKind,type,nullable));
                    }
                    void Reserve(int count)=>memory.Resize(checked(memory.Bytes+64L+count*(IntPtr.Size+32L)+2L*numberedName.Length));
                }
                return Result(rows);
            });
            this.sessionContext.RetainResults(memory);
            return result;
        }catch{
            memory.Dispose();
            throw;
        }
        QueryResult Result(IEnumerable<object?[]> rows)=>columns?RoutineColumnResult(rows):RoutineResult(rows);
        bool MatchesFilter(string value,string? pattern,DatabaseRegistration registration)=>usePattern?Matches(value,pattern,registration):
            pattern is null||value.Equals(pattern,StringComparison.OrdinalIgnoreCase);
        string? Pattern(string key)=>filters[key] switch{null=>null,string text when text.Length<=1024=>text,_=>throw ArgumentsDoNotMatch()};
    }

    private static object?[] RoutineColumnRow(string database,string schema,string routine,string parameter,int ordinal,short kind,SqlType type,bool nullable){
        var name=type.Name.ToLowerInvariant();
        var (code,size,radix,octets,wire)=ColumnType(new(parameter,type.ClrType,type.Name,nullable,false,ordinal,type.Length,type.Precision,type.Scale),name,type.Scale);
        if(name=="nchar"){code=-8;}
        var length=octets??(name switch{
            "bit" or "tinyint"=>1,"smallint"=>2,"int" or "real" or "smallmoney" or "smalldatetime"=>4,
            "bigint" or "float" or "money" or "datetime"=>8,"uniqueidentifier"=>16,_=>size,
        });
        var scale=name is "tinyint" or "smallint" or "int" or "bigint"?(short)0:(short?)type.Scale;
        return [database,schema,routine,parameter,kind,code,type.Name,size,length,scale,radix,nullable?(short)1:(short)0,
            null,null,code,null,octets,ordinal,nullable?"YES":"NO",null,null,null,null,null,null,null,null,wire];
    }

    private static readonly Lazy<ColumnMetadata[]> RoutineColumnShape=new(()=>new[]{
        ("PROCEDURE_QUALIFIER",MetadataName),("PROCEDURE_OWNER",MetadataName),("PROCEDURE_NAME",new SqlType("nvarchar",typeof(string),134)),
        ("COLUMN_NAME",MetadataName),("COLUMN_TYPE",MetadataSmallInt),
    }.Concat(ColumnProcedureShape[4..18]).Concat(new[]{
        ("SS_TYPE_CATALOG_NAME",MetadataName),("SS_TYPE_SCHEMA_NAME",MetadataName),
        ("SS_UDT_CATALOG_NAME",MetadataName),("SS_UDT_SCHEMA_NAME",MetadataName),
        ("SS_UDT_ASSEMBLY_TYPE_NAME",new SqlType("nvarchar",typeof(string),4000)),
        ("SS_XML_SCHEMACOLLECTION_CATALOG_NAME",MetadataName),("SS_XML_SCHEMACOLLECTION_SCHEMA_NAME",MetadataName),
        ("SS_XML_SCHEMACOLLECTION_NAME",MetadataName),("SS_DATA_TYPE",new SqlType("tinyint",typeof(byte))),
    }).Select((field,index)=>new ColumnMetadata(field.Item1,field.Item2.ClrType,field.Item2.Name,true,false,index,field.Item2.Length)).ToArray());

    private static QueryResult RoutineColumnResult(IEnumerable<object?[]> rows)=>new(RoutineColumnShape.Value,rows,-1){StatementKind=SqlCommandKind.Select};

    private static QueryResult RoutineResult(IEnumerable<object?[]> rows)=>new([
        NameColumn("PROCEDURE_QUALIFIER",0),NameColumn("PROCEDURE_OWNER",1),
        new("PROCEDURE_NAME",typeof(string),"nvarchar",false,false,2,134),
        new("NUM_INPUT_PARAMS",typeof(int),"int",false,false,3),
        new("NUM_OUTPUT_PARAMS",typeof(int),"int",false,false,4),
        new("NUM_RESULT_SETS",typeof(int),"int",false,false,5),
        new("REMARKS",typeof(string),"varchar",true,false,6,254),
        new("PROCEDURE_TYPE",typeof(short),"smallint",false,false,7)],rows,-1){StatementKind=SqlCommandKind.Select};

    private ResourceBudget CreateMetadataBudget(CancellationToken cancellation){
        var options=this.sqlEngine.Databases.GatewayTransactions?.QueryExecutionOptions(cancellation)??new ExecutionOptions{CancellationToken=cancellation};
        return options.ParentBudget?.CreateChild(options.MemoryLimitBytes,options.TemporaryStorageLimitBytes)
            ??new ResourceBudget(options.MemoryLimitBytes,options.TemporaryStorageLimitBytes);
    }

    private static bool Matches(string value,string? pattern,DatabaseRegistration registration)=>pattern is null||SqlScalarConversion.MatchesPattern(value,pattern,registration.DefaultCollation);
    private T ReadMetadataDatabase<T>(string database,Func<DatabaseRegistration,T> read)=>this.sessionContext.Run(()=>{
        using var context=DatabaseRegistry.EnterSqlSession(this.sessionContext);
        var registration=this.sqlEngine.Databases.Resolve(database);
        using var lease=DatabaseRegistry.ReadSqlDatabase(registration.Adapter,this.sessionContext);
        return read(registration);
    });
    private IEnumerable<TableMetadata> VisibleTables(DatabaseRegistration registration,AuthorizationLease authorization){
        var tables=registration.Adapter is InProcessDatabaseAdapter inProcess?inProcess.EnumerateTables():registration.Adapter.GetTables();
        return tables.Where(table=>{
            this.sessionContext.CancellationToken.ThrowIfCancellationRequested();
            return this.Protection!.Policy.CanAccessTable(authorization,registration.Name,registration.Adapter,table,SecurityPermission.Discover);
        });
    }
    private IEnumerable<DatabaseViewDefinition> VisibleViews(DatabaseRegistration registration,AuthorizationLease authorization)
        =>registration.Views.Where(view=>{
            this.sessionContext.CancellationToken.ThrowIfCancellationRequested();
            return view.NativeRows is not null||this.Protection!.Policy.AccessSqlObject(authorization,registration.Adapter,
                new(registration.Name,view.Schema,view.Name),SecurityResourceKind.View,SecurityPermission.Discover) is not null;
        });

    private static QueryResult TableResult(IEnumerable<object?[]> rows)=>new([
        NameColumn("TABLE_QUALIFIER",0),NameColumn("TABLE_OWNER",1),NameColumn("TABLE_NAME",2),NameColumn("TABLE_TYPE",3),
        new("REMARKS",typeof(string),"nvarchar",true,false,4,254)],rows,-1){StatementKind=SqlCommandKind.Select};
    private static QueryResult KeyResult(IEnumerable<object?[]> rows)=>new([
        NameColumn("TABLE_QUALIFIER",0),NameColumn("TABLE_OWNER",1),NameColumn("TABLE_NAME",2),NameColumn("COLUMN_NAME",3),
        new("KEY_SEQ",typeof(short),"smallint",false,false,4),NameColumn("PK_NAME",5)],rows,-1){StatementKind=SqlCommandKind.Select};
    private static ColumnMetadata NameColumn(string name,int ordinal)=>new(name,typeof(string),"nvarchar",false,false,ordinal,128);
}
