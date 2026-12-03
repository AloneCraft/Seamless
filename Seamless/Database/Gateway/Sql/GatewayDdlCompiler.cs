using System.Globalization;
using System.Collections;
using System.Reflection;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Sql;

internal sealed record GatewayDdlPlan(GatewaySchemaCatalog Schema,IReadOnlyDictionary<long,string?> FillDefaults);

/// <summary>SQL の変更を永続 ID の差分へ変換する。行のコピーや CLR 型の読込は行わない。</summary>
internal static partial class GatewayDdlCompiler{
    internal static IReadOnlyList<string> Databases(TSqlStatement statement,string database)=>Names(statement).Select(name=>Database(name,database)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static IEnumerable<SchemaObjectName> Names(TSqlStatement statement)=>statement switch{CreateTableStatement create=>[create.SchemaObjectName],AlterTableStatement alter=>[alter.SchemaObjectName],DropTableStatement drop=>drop.Objects,DropViewStatement drop=>drop.Objects,CreateIndexStatement index=>[index.OnName],CreateViewStatement view=>[view.SchemaObjectName],CreateProcedureStatement procedure=>[procedure.ProcedureReference.Name],FunctionStatementBody function=>[function.Name],DropFunctionStatement drop=>drop.Objects,_=>throw Unsupported("Unsupported typed DDL statement.")};
    private static string Database(SchemaObjectName name,string current){if(name.ServerIdentifier is not null){throw Unsupported("DDL on another server is not supported.");}return name.DatabaseIdentifier?.Value??current;}
    /// <summary>[名前] スキーマを書かない名前の置き場。作るときは方言の既定、既にある物は探す順で最初に見つかった置き場。どこにも無ければ作るときの置き場。</summary>
    internal static string SchemaOf(SchemaObjectName name,SqlSchemaResolution resolution,IEnumerable<SchemaCatalog> schemas,Func<SchemaCatalog,bool>? exists){
        if(name.SchemaIdentifier is{} written){return written.Value;}
        if(exists is not null){foreach(var candidate in resolution.LookupSchemas()){if(schemas.Any(schema=>schema.Name.Equals(candidate,StringComparison.OrdinalIgnoreCase)&&exists(schema))){return candidate;}}}
        return resolution.CreateSchema();
    }
    internal static GatewayDdlPlan Apply(GatewaySchemaCatalog original,TSqlStatement statement,string sql,string database,string? defaultDatabase=null,SqlSchemaResolution resolution=SqlSchemaResolution.SqlServer,SqlQueryEngine? viewBinder=null,Func<string,IReadOnlyList<NativeViewDependencies>,string>? removeAuthoredViews=null){
        foreach(var name in Names(statement)){
            if(name.SchemaIdentifier is{} schema&&SystemCatalogEmulator.IsMetadataSchema(schema.Value)){
                throw new SqlQueryException("The system schema '"+schema.Value+"' is read only.",40515);
            }
        }
        if(statement is FunctionStatementBody or DropFunctionStatement){return Function(original,statement,sql,database,resolution);}
        if(statement is CreateViewStatement view&&viewBinder is not null){return CreateView(original,view,sql,database,resolution,viewBinder);}
        if(statement is CreateProcedureStatement procedure&&viewBinder is not null){return CreateProcedure(original,procedure,sql,database,resolution,viewBinder);}
        if(statement is not CreateIndexStatement){
            Guard(statement,"Definition","SchemaObjectName","Objects","IsIfExists","AlterTableDropTableElements","ColumnIdentifier","DataType","AlterTableAlterColumnOption","Collation","ExistingRowsCheckEnforcement","OnFileGroupOrPartitionScheme","TextImageOn","ConstraintEnforcement","ConstraintNames","All");
        }
        var definition=original.Definition;var identities=original.Tables.ToList();var schemas=definition.Schemas.ToList();var nextTable=original.NextTableId;var nextColumn=original.NextColumnId;var defaults=new Dictionary<long,string?>();
        (int Schema,int Table,TableCatalog? Definition,GatewayTableIdentity? Identity)Find(SchemaObjectName name,bool creating=false){var schemaName=SchemaOf(name,resolution,schemas,creating?null:owner=>owner.Tables.Any(item=>item.Name.Equals(name.BaseIdentifier.Value,StringComparison.OrdinalIgnoreCase)));var schema=schemas.FindIndex(item=>item.Name.Equals(schemaName,StringComparison.OrdinalIgnoreCase));if(schema<0){throw new SqlQueryException("The schema '"+schemaName+"' does not exist.",2760);}var table=schemas[schema].Tables.ToList().FindIndex(item=>item.Name.Equals(name.BaseIdentifier.Value,StringComparison.OrdinalIgnoreCase));var identity=identities.SingleOrDefault(item=>item.Schema.Equals(schemaName,StringComparison.OrdinalIgnoreCase)&&item.Name.Equals(name.BaseIdentifier.Value,StringComparison.OrdinalIgnoreCase));return(schema,table,table<0?null:schemas[schema].Tables[table],identity);}
        void Replace(int schema,int position,TableCatalog? table){var old=schemas[schema];var tables=old.Tables.ToList();if(position<0){tables.Add(table!);}else if(table is null){tables.RemoveAt(position);}else{tables[position]=table;}schemas[schema]=new(old.Name,tables.ToArray(),old.Views,old.Routines);}
        var removed=new List<(string Schema,string Name)>();
        var authoredRemovals=new List<NativeViewDependencies>();
        switch(statement){
            case CreateIndexStatement index:{
                var columnName=IndexColumn(index);
                var found=Find(index.OnName);
                var table=found.Definition??throw new SqlQueryException("The index target table does not exist.",1088);
                var column=table.Columns.SingleOrDefault(column=>column.Name.Equals(columnName,StringComparison.OrdinalIgnoreCase))
                    ??throw new SqlQueryException("The index column '"+columnName+"' does not exist.",1911);
                var name=index.Name.Value;
                if(table.PrimaryKey?.Name.Equals(name,StringComparison.OrdinalIgnoreCase)==true
                    ||table.UniqueKeys.Any(key=>key.Name.Equals(name,StringComparison.OrdinalIgnoreCase))
                    ||table.SecondaryIndexes.Any(item=>item.Name.Equals(name,StringComparison.OrdinalIgnoreCase))){
                    throw new SqlQueryException("An index with the name '"+name+"' already exists on the table.",1913);
                }
                Replace(found.Schema,found.Table,table with{SecondaryIndexes=[..table.SecondaryIndexes,new(name,column.Name)]});
                break;
            }
            case CreateTableStatement create:{
                ValidateFileGroup(create.OnFileGroupOrPartitionScheme);
                ValidatePrimaryFileGroup(create.TextImageOn);
                Guard(create.Definition,"ColumnDefinitions","TableConstraints");
                var found=Find(create.SchemaObjectName,true);if(found.Definition is not null){throw new SqlQueryException("There is already an object named '"+create.SchemaObjectName.BaseIdentifier.Value+"'.",2714);}if(create.Definition.ColumnDefinitions.Count==0){throw Unsupported("A table needs columns.");}
                var columns=create.Definition.ColumnDefinitions.Select((column,index)=>Column(column,index,sql,definition.DefaultCollation)).ToArray();var constraints=create.Definition.TableConstraints.Concat(create.Definition.ColumnDefinitions.SelectMany(static column=>column.Constraints).Where(static constraint=>constraint is not NullableConstraintDefinition)).ToArray();
                var primary=Primary(constraints,create.Definition.ColumnDefinitions.ToArray(),columns,create.SchemaObjectName.BaseIdentifier.Value);ForcePrimaryNotNull(columns,primary,create.Definition.ColumnDefinitions.ToArray());
                if(columns.Count(static column=>column.IsIdentity)>1){throw new SqlQueryException("A table can have only one identity column.",2744);}if(columns.Select(static column=>column.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=columns.Length){throw new SqlQueryException("Column names must be unique.",2705);}var table=Constraints(new TableCatalog(create.SchemaObjectName.BaseIdentifier.Value,columns,primary){CreateDate=DateTime.UtcNow},constraints,create.Definition.ColumnDefinitions.ToArray(),sql,database,schemas,schemas[found.Schema].Name,resolution);var columnIds=new List<GatewayColumnIdentity>();foreach(var column in columns){columnIds.Add(new(nextColumn++,column.Ordinal+1,column.Name));}
                var identity=new GatewayTableIdentity(nextTable++,schemas[found.Schema].Name,table.Name,columnIds.ToArray(),columns.Length+1){CreatedBySchemaPublisher=true};identities.Add(identity);Replace(found.Schema,-1,table);break;
            }
            case AlterTableAddTableElementStatement add:{
                Guard(add.Definition,"ColumnDefinitions","TableConstraints");
                var found=Find(add.SchemaObjectName);var table=found.Definition??throw new SqlQueryException("The table does not exist.",4902);var identity=found.Identity!;var columns=table.Columns.ToList();var ids=identity.Columns.ToList();var nextSql=identity.NextSqlColumnId;
                foreach(var column in add.Definition.ColumnDefinitions){
                    if(columns.Any(item=>item.Name.Equals(column.ColumnIdentifier.Value,StringComparison.OrdinalIgnoreCase))
                        ||identity.AuthorColumnIds?.Keys.Contains(column.ColumnIdentifier.Value,StringComparer.OrdinalIgnoreCase)==true){throw new SqlQueryException("Column names must be unique.",2705);}
                    var added=Column(column,columns.Count,sql,definition.DefaultCollation);columns.Add(added);var id=nextColumn++;ids.Add(new(id,nextSql++,added.Name));defaults[id]=column.DefaultConstraint is{} value&&(value.WithValues||!added.Type.IsNullable)?added.DefaultDefinition:null;
                }
                if(columns.Count(static column=>column.IsIdentity)>1){throw new SqlQueryException("A table can have only one identity column.",2744);}identities[identities.IndexOf(identity)]=identity with{Columns=ids.ToArray(),NextSqlColumnId=nextSql};var addedConstraints=add.Definition.TableConstraints.Concat(add.Definition.ColumnDefinitions.SelectMany(static column=>column.Constraints).Where(static constraint=>constraint is not NullableConstraintDefinition)).ToArray();
                var changed=WithColumns(table,columns);var primary=Primary(addedConstraints,add.Definition.ColumnDefinitions.ToArray(),columns,table.Name);if(primary is not null){if(table.PrimaryKey is not null){throw new SqlQueryException("A table may have only one primary key.",1779);}if(primary.Columns.Any(key=>columns.Single(column=>column.Name.Equals(key.Name,StringComparison.OrdinalIgnoreCase)).Type.IsNullable)){throw new SqlQueryException("A primary key column cannot be nullable.",8111);}changed=new(changed.Name,changed.Columns,primary,changed.UniqueKeys,changed.ForeignKeys,changed.CheckConstraints,changed.Triggers){CreateDate=changed.CreateDate,SecondaryIndexes=changed.SecondaryIndexes};}
                var skipExisting=add.ExistingRowsCheckEnforcement==ConstraintEnforcement.NoCheck;
                if(skipExisting&&(add.Definition.ColumnDefinitions.Count>0
                    ||addedConstraints.Any(static constraint=>constraint is not(CheckConstraintDefinition or ForeignKeyConstraintDefinition)))){
                    throw Unsupported("WITH NOCHECK requires CHECK or FOREIGN KEY constraints.");
                }
                changed=Constraints(changed,addedConstraints,add.Definition.ColumnDefinitions.ToArray(),sql,database,schemas,schemas[found.Schema].Name,resolution,skipExisting);
                foreach(var added in add.Definition.ColumnDefinitions){var column=changed.Columns.Single(column=>column.Name==added.ColumnIdentifier.Value);if(column.DefaultDefinition is not null&&(!column.Type.IsNullable||addedConstraints.OfType<DefaultConstraintDefinition>().Any(value=>value.Column?.Value==column.Name&&value.WithValues))){defaults[ids.Single(id=>id.Name==column.Name).Id]=column.DefaultDefinition;}}
                Replace(found.Schema,found.Table,changed);break;
            }
            case AlterTableConstraintModificationStatement modify:{
                var found=Find(modify.SchemaObjectName);
                var table=found.Definition??throw new SqlQueryException("The table does not exist.",4902);
                var names=modify.ConstraintNames.Select(static item=>item.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if(names.Any(name=>!table.CheckConstraints.Any(check=>check.Name.Equals(name,StringComparison.OrdinalIgnoreCase))
                    &&!table.ForeignKeys.Any(key=>key.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))){
                    throw new SqlQueryException("The specified CHECK or FOREIGN KEY constraint does not exist.",4917);
                }
                var disabled=modify.ConstraintEnforcement==ConstraintEnforcement.NoCheck;
                var validate=modify.ExistingRowsCheckEnforcement==ConstraintEnforcement.Check;
                var checks=table.CheckConstraints.Select(check=>{
                    if(!modify.All&&!names.Contains(check.Name)){return check;}
                    return check with{IsDisabled=disabled,IsNotTrusted=disabled||!validate&&(check.IsDisabled||check.IsNotTrusted)};
                }).ToArray();
                var foreign=table.ForeignKeys.Select(key=>{
                    if(!modify.All&&!names.Contains(key.Name)){return key;}
                    return key with{IsDisabled=disabled,IsNotTrusted=disabled||!validate&&(key.IsDisabled||key.IsNotTrusted)};
                }).ToArray();
                Replace(found.Schema,found.Table,new(table.Name,table.Columns,table.PrimaryKey,table.UniqueKeys,foreign,checks,table.Triggers){CreateDate=table.CreateDate,SecondaryIndexes=table.SecondaryIndexes});
                break;
            }
            case AlterTableAlterColumnStatement alter:{
                var found=Find(alter.SchemaObjectName);var table=found.Definition??throw new SqlQueryException("The table does not exist.",4902);var columns=table.Columns.ToArray();var index=Array.FindIndex(columns,column=>column.Name.Equals(alter.ColumnIdentifier.Value,StringComparison.OrdinalIgnoreCase));if(index<0){throw new SqlQueryException("Column does not exist.",4924);}
                if(alter.AlterTableAlterColumnOption is not (AlterTableAlterColumnOption.NoOptionDefined or AlterTableAlterColumnOption.Null or AlterTableAlterColumnOption.NotNull)||alter.DataType is null||alter.StorageOptions is not null||alter.Options.Count!=0||alter.GeneratedAlways is not null||alter.IsHidden||alter.Encryption is not null||alter.IsMasked){throw Unsupported("This ALTER COLUMN attribute is not connected to migration yet.");}
                var nullable=alter.AlterTableAlterColumnOption!=AlterTableAlterColumnOption.NotNull;var previous=columns[index];var type=Type(alter.DataType,nullable,alter.Collation?.Value??previous.Type.Collation??definition.DefaultCollation);
                if(previous.Type.SqlTypeName is "rowversion" or "timestamp"||type.SqlTypeName is "rowversion" or "timestamp"){throw new SqlQueryException("A timestamp column cannot be altered.",4927);}
                if(table.PrimaryKey?.Columns.Any(column=>column.Name.Equals(previous.Name,StringComparison.OrdinalIgnoreCase))==true&&(nullable||previous.Type.Kind!=type.Kind||previous.Type.SqlTypeName!=type.SqlTypeName)){throw new SqlQueryException("The primary key depends on this column; change the constraint first.",5074);}
                columns[index]=previous with{Type=type};Replace(found.Schema,found.Table,WithColumns(table,columns));break;
            }
            case AlterTableDropTableElementStatement drop:{
                var found=Find(drop.SchemaObjectName);var table=found.Definition??throw new SqlQueryException("The table does not exist.",4902);var columns=table.Columns.ToList();var identity=found.Identity!;var ids=identity.Columns.ToList();
                foreach(var element in drop.AlterTableDropTableElements){if(element.TableElementType==TableElementType.Constraint){table=RemoveConstraint(table,element.Name.Value,element.IsIfExists);columns=table.Columns.ToList();continue;}if(element.TableElementType!=TableElementType.Column){throw Unsupported("Index/period removal is not connected yet.");}var index=columns.FindIndex(column=>column.Name.Equals(element.Name.Value,StringComparison.OrdinalIgnoreCase));if(index<0){if(element.IsIfExists){continue;}throw new SqlQueryException("Column does not exist.",4924);}var column=columns[index];if(table.SecondaryIndexes.FirstOrDefault(candidate=>candidate.Column.Equals(column.Name,StringComparison.OrdinalIgnoreCase)) is{} dependency){throw new SqlQueryException("The index "+dependency.Name+" depends on column "+column.Name+".",5074);}if(table.PrimaryKey?.Columns.Any(key=>key.Name.Equals(column.Name,StringComparison.OrdinalIgnoreCase))==true||table.UniqueKeys.Any(key=>key.Columns.Any(item=>item.Name.Equals(column.Name,StringComparison.OrdinalIgnoreCase)))||table.ForeignKeys.Any(key=>key.Columns.Any(item=>item.Column.Equals(column.Name,StringComparison.OrdinalIgnoreCase)))||table.CheckConstraints.Any(check=>ConstraintReferencesColumn(check.Definition,column.Name))||column.DefaultDefinition is not null){throw new SqlQueryException("A constraint depends on the column.",5074);}columns.RemoveAt(index);ids.RemoveAll(item=>item.Name==column.Name);}
                if(columns.Count==0){throw new SqlQueryException("ALTER TABLE cannot drop every column.",4923);}identities[identities.IndexOf(identity)]=identity with{Columns=ids.ToArray()};Replace(found.Schema,found.Table,WithColumns(table,columns.Select((column,index)=>column with{Ordinal=index}).ToArray()));break;
            }
            case DropTableStatement drop:{
                foreach(var name in drop.Objects.Where(name=>Database(name,defaultDatabase??database).Equals(database,StringComparison.OrdinalIgnoreCase))){var found=Find(name);if(found.Definition is null){if(drop.IsIfExists){continue;}throw new SqlQueryException("The table does not exist.",3701);}removed.Add((schemas[found.Schema].Name,found.Definition.Name));identities.Remove(found.Identity!);Replace(found.Schema,found.Table,null);}break;
            }
            case DropViewStatement drop:{
                foreach(var name in drop.Objects.Where(name=>Database(name,defaultDatabase??database).Equals(database,StringComparison.OrdinalIgnoreCase))){
                    var objectName=name.BaseIdentifier.Value;
                    var owner=SchemaOf(name,resolution,schemas,schema=>schema.Views.Any(view=>EqualName(view.Name,objectName))
                        ||(original.ViewDependencies??[]).Any(view=>EqualName(view.Schema,schema.Name)&&EqualName(view.Name,objectName)));
                    var authored=(original.ViewDependencies??[]).FirstOrDefault(view=>view.Declaration is not null
                        &&EqualName(view.Schema,owner)&&EqualName(view.Name,objectName));
                    if(authored is not null&&!authoredRemovals.Contains(authored)){
                        authoredRemovals.Add(authored);
                        removed.Add((authored.Schema,authored.Name));
                    }
                    var index=schemas.FindIndex(schema=>EqualName(schema.Name,owner));
                    if(index>=0&&schemas[index].Views.FirstOrDefault(candidate=>EqualName(candidate.Name,objectName)) is{} droppedView){
                        var schema=schemas[index];
                        if(authored is null){removed.Add((schema.Name,droppedView.Name));}
                        schemas[index]=new(schema.Name,schema.Tables,schema.Views.Where(candidate=>!ReferenceEquals(candidate,droppedView)).ToArray(),schema.Routines);
                    }else if(authored is null&&!drop.IsIfExists){throw new SqlQueryException("The view does not exist.",3701);}
                }
                break;
            }
            default:throw Unsupported("This DDL form is not connected to typed migration yet.");
        }
        var result=original with{Definition=new(definition.Name,schemas.ToArray(),definition.DefaultCollation){SqlOrigin=definition.SqlOrigin},Tables=identities.ToArray(),NextTableId=nextTable,NextColumnId=nextColumn};
        if(statement is DropViewStatement&&removed.Count!=0){
            result=result with{ViewDependencies=result.ViewDependencies?.Where(view=>!removed.Any(name=>EqualName(name.Schema,view.Schema)&&EqualName(name.Name,view.Name))).ToArray()};
        }
        ValidateDroppedRelations(original,result,removed,resolution);
        if(authoredRemovals.Count!=0){
            if(removeAuthoredViews is null||result.AuthorSource is null){throw Unsupported("The published C# definition is unavailable.");}
            result=result with{AuthorSource=removeAuthoredViews(result.AuthorSource,authoredRemovals),
                RetiredAuthoredViews=[..result.RetiredAuthoredViews??[],..authoredRemovals.Select(view=>new RetiredAuthoredView(view.Schema,view.Name,view.Declaration!.Sha256))]};
        }
        result=ResolveComputed(original,result);result.Validate();GatewayConstraintDefinitions.Validate(result);ValidateSchemaBinding(original,result);return new(result,defaults);
    }
    private static GatewayDdlPlan CreateProcedure(GatewaySchemaCatalog original,CreateProcedureStatement procedure,string sql,string database,SqlSchemaResolution resolution,SqlQueryEngine binder){
        Guard(procedure,"ProcedureReference","Parameters","StatementList");
        Guard(procedure.ProcedureReference,"Name");
        var name=procedure.ProcedureReference.Name;
        if(name.DatabaseIdentifier is not null||name.ServerIdentifier is not null){throw new SqlQueryException("CREATE PROCEDURE cannot specify a database or server name.",166);}
        var schemas=original.Definition.Schemas.ToArray();
        var owner=SchemaOf(name,resolution,schemas,null);
        var index=Array.FindIndex(schemas,schema=>schema.Name.Equals(owner,StringComparison.OrdinalIgnoreCase));
        if(index<0){throw new SqlQueryException("The schema '"+owner+"' does not exist.",2760);}
        var schema=schemas[index];
        var objectName=name.BaseIdentifier.Value;
        if(schema.Tables.Select(table=>table.Name).Concat(schema.Views.Select(item=>item.Name)).Concat(schema.Routines.Select(routine=>routine.Name))
            .Contains(objectName,StringComparer.OrdinalIgnoreCase)){throw new SqlQueryException("An object with this name already exists in the schema.",2714);}
        if(procedure.Parameters.Count>2100||procedure.Parameters.Select(parameter=>parameter.VariableName.Value).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=procedure.Parameters.Count){
            throw new SqlQueryException("Invalid or duplicate procedure parameter.",134);
        }
        var parameters=procedure.Parameters.Select((parameter,ordinal)=>{
            Guard(parameter,"VariableName","DataType","Value");
            var type=Type(parameter.DataType,true,original.Definition.DefaultCollation);
            _=SqlExecutionEngine.ProcedureDefault(parameter.Value,ComparisonHost.ToSqlType(type));
            return new ParameterCatalog(ordinal+1,parameter.VariableName.Value,type,false);
        }).ToArray();
        var inputs=parameters.Select(parameter=>new SqlParameter(parameter.Name,ComparisonHost.ToSqlType(parameter.Type))).ToArray();
        IReadOnlyList<SqlColumn>? firstResult=null;
        var resultSets=0;
        foreach(var statement in SqlExecutionEngine.ProcedureStatements(procedure)){
            if(SqlExecutionEngine.ProcedureRowCount(statement) is not null){continue;}
            if(SqlExecutionEngine.ConditionalProcedureAssignment(statement,sql) is{} assignment){
                if(!inputs.Any(input=>input.Name.Equals(assignment.Target,StringComparison.OrdinalIgnoreCase))){throw new SqlQueryException("Undeclared procedure variable.",137);}
                binder.Prepare(assignment.PredicateQuery,database,inputs);
                binder.Prepare(assignment.ValueQuery,database,inputs);
                continue;
            }
            if(statement is ReturnStatement returned){
                if(returned.Expression is{} expression){binder.Prepare("SELECT "+Text(sql,expression),database,inputs);}
                continue;
            }
            if(statement is ExecuteStatement{ExecuteSpecification.ExecutableEntity:ExecutableStringList} execute){
                foreach(var part in SqlExecutionEngine.DynamicSqlParts(execute)){
                    if(part is VariableReference variable&&!inputs.Any(input=>input.Name.Equals(variable.Name,StringComparison.OrdinalIgnoreCase))){
                        throw new SqlQueryException("Undeclared procedure variable.",137);
                    }
                }
                continue;
            }
            if(statement is not SelectStatement){throw Unsupported("Only read-only SQL procedure bodies are supported through CREATE PROCEDURE.");}
            var result=binder.Prepare(Text(sql,statement),database,inputs);
            firstResult??=result.Columns;
            resultSets++;
        }
        var columns=(firstResult??[]).Select((column,ordinal)=>new ColumnCatalog(ordinal,column.Name,
            GatewayComputedExpressions.InferResult(column.Type,column.IsNullable),false)).ToArray();
        var routine=new RoutineCatalog(schema.Name,objectName,RoutineKind.StoredProcedure,null,parameters,columns,Text(sql,procedure),false,resultSets,1){
            SourceObjectType="P",CreatedBySchemaPublisher=true
        };
        schemas[index]=new(schema.Name,schema.Tables,schema.Views,[..schema.Routines,routine]);
        var resultSchema=original with{Definition=new(original.Definition.Name,schemas,original.Definition.DefaultCollation){SqlOrigin=original.Definition.SqlOrigin}};
        GatewayConstraintDefinitions.Validate(resultSchema);
        return new(resultSchema,new Dictionary<long,string?>());
    }
    private static GatewayDdlPlan CreateView(GatewaySchemaCatalog original,CreateViewStatement view,string sql,string database,SqlSchemaResolution resolution,SqlQueryEngine binder){
        Guard(view,"SchemaObjectName","SelectStatement","Columns");
        var name=view.SchemaObjectName;
        if(name.DatabaseIdentifier is not null||name.ServerIdentifier is not null){throw new SqlQueryException("CREATE VIEW cannot specify a database or server name.",166);}
        var schemas=original.Definition.Schemas.ToArray();
        var owner=SchemaOf(name,resolution,schemas,null);
        var index=Array.FindIndex(schemas,schema=>schema.Name.Equals(owner,StringComparison.OrdinalIgnoreCase));
        if(index<0){throw new SqlQueryException("The schema '"+owner+"' does not exist.",2760);}
        var schema=schemas[index];
        var objectName=name.BaseIdentifier.Value;
        if(schema.Tables.Select(table=>table.Name).Concat(schema.Views.Select(item=>item.Name)).Concat(schema.Routines.Select(routine=>routine.Name))
            .Contains(objectName,StringComparer.OrdinalIgnoreCase)){throw new SqlQueryException("An object with this name already exists in the schema.",2714);}
        var projection=binder.Prepare(Text(sql,view.SelectStatement),database).Columns;
        if(view.Columns.Count!=0&&view.Columns.Count!=projection.Count){throw new SqlQueryException("View column count differs from its SELECT.",4502);}
        var columns=projection.Select((column,ordinal)=>new ColumnCatalog(ordinal,view.Columns.Count==0?column.Name:view.Columns[ordinal].Value,
            GatewayComputedExpressions.InferResult(column.Type,column.IsNullable),false)).ToArray();
        if(columns.Any(column=>string.IsNullOrEmpty(column.Name))||columns.Select(column=>column.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=columns.Length){
            throw new SqlQueryException("View columns must have distinct names.",4506);
        }
        var definition=new ViewCatalog(objectName,columns,null,Text(sql,view)){CreatedBySchemaPublisher=true};
        schemas[index]=new(schema.Name,schema.Tables,[..schema.Views,definition],schema.Routines);
        return new(original with{Definition=new(original.Definition.Name,schemas,original.Definition.DefaultCollation){SqlOrigin=original.Definition.SqlOrigin}},new Dictionary<long,string?>());
    }
    private static TableCatalog WithColumns(TableCatalog table,IReadOnlyList<ColumnCatalog> columns)=>new(table.Name,columns,table.PrimaryKey,table.UniqueKeys,table.ForeignKeys,table.CheckConstraints,table.Triggers){CreateDate=table.CreateDate,SecondaryIndexes=table.SecondaryIndexes};
    private static TableCatalog Constraints(TableCatalog table,IReadOnlyList<ConstraintDefinition> constraints,IReadOnlyList<ColumnDefinition> definitions,string sql,string database,IReadOnlyList<SchemaCatalog> schemas,string ownerSchema,SqlSchemaResolution resolution,bool skipExistingChecks=false){
        var columns=table.Columns.Select(column=>column.DefaultDefinition is not null&&column.DefaultConstraintName is null?column with{DefaultConstraintName="DF_"+table.Name+"_"+column.Name}:column).ToArray();var unique=table.UniqueKeys.ToList();var foreign=table.ForeignKeys.ToList();var checks=table.CheckConstraints.ToList();
        KeyColumnCatalog[] Keys(UniqueConstraintDefinition value){var keys=value.Columns.Select(column=>new KeyColumnCatalog(column.Column.MultiPartIdentifier.Identifiers.Last().Value,column.SortOrder==SortOrder.Descending)).ToArray();if(keys.Length==0){keys=[new(definitions.Single(column=>column.Constraints.Contains(value)).ColumnIdentifier.Value,false)];}if(keys.Any(key=>!columns.Any(column=>column.Name.Equals(key.Name,StringComparison.OrdinalIgnoreCase)))){throw new SqlQueryException("Constraint column does not exist.",1911);}return keys;}
        foreach(var constraint in constraints){
            switch(constraint){
                case UniqueConstraintDefinition{IsPrimaryKey:true}:break;
                case UniqueConstraintDefinition key:Guard(key,"ConstraintIdentifier","IsPrimaryKey","Columns","Clustered");unique.Add(new(key.ConstraintIdentifier?.Value??"UQ_"+table.Name+"_"+unique.Count,Keys(key)){IsSystemNamed=key.ConstraintIdentifier is null});break;
                case CheckConstraintDefinition check:Guard(check,"ConstraintIdentifier","CheckCondition");checks.Add(new(check.ConstraintIdentifier?.Value??"CK_"+table.Name+"_"+checks.Count,Text(sql,check.CheckCondition),false){IsNotTrusted=skipExistingChecks,IsSystemNamed=check.ConstraintIdentifier is null,ParentColumn=definitions.SingleOrDefault(column=>column.Constraints.Contains(check))?.ColumnIdentifier.Value});break;
                case ForeignKeyConstraintDefinition key:{
                    Guard(key,"ConstraintIdentifier","Columns","ReferenceTableName","ReferencedTableColumns","DeleteAction","UpdateAction");if(key.ReferenceTableName.DatabaseIdentifier is{} db&&!db.Value.Equals(database,StringComparison.OrdinalIgnoreCase)||key.ReferenceTableName.ServerIdentifier is not null){throw new SqlQueryException("Cross-database foreign keys are not supported by SQL Server.",1763);}
                    var child=key.Columns.Select(static column=>column.Value).ToArray();if(child.Length==0){child=[definitions.Single(column=>column.Constraints.Contains(key)).ColumnIdentifier.Value];}var parent=key.ReferencedTableColumns.Select(static column=>column.Value).ToArray();
                    // [名前] 参照先は、自分自身(作っている表)か、方言の探す順で最初に見つかった表。
                    var referenceName=key.ReferenceTableName.BaseIdentifier.Value;
                    bool Holds(SchemaCatalog owner)=>owner.Name.Equals(ownerSchema,StringComparison.OrdinalIgnoreCase)&&referenceName.Equals(table.Name,StringComparison.OrdinalIgnoreCase)||owner.Tables.Any(candidate=>candidate.Name.Equals(referenceName,StringComparison.OrdinalIgnoreCase));
                    var referenceSchema=SchemaOf(key.ReferenceTableName,resolution,schemas,Holds);
                    if(parent.Length==0){TableCatalog? reference;if(referenceSchema.Equals(ownerSchema,StringComparison.OrdinalIgnoreCase)&&key.ReferenceTableName.BaseIdentifier.Value.Equals(table.Name,StringComparison.OrdinalIgnoreCase)){reference=table;}else{reference=schemas.SingleOrDefault(schema=>schema.Name.Equals(referenceSchema,StringComparison.OrdinalIgnoreCase))?.Tables.SingleOrDefault(candidate=>candidate.Name.Equals(key.ReferenceTableName.BaseIdentifier.Value,StringComparison.OrdinalIgnoreCase));}if(reference is null){throw new SqlQueryException("Referenced table does not exist.",1767);}parent=reference.PrimaryKey?.Columns.Select(static column=>column.Name).ToArray()??throw new SqlQueryException("The referenced table has no primary key.",1776);}
                    if(child.Length!=parent.Length||child.Length==0){throw new SqlQueryException("Foreign key column counts differ.",1774);}
                    string Action(DeleteUpdateAction action)=>action.ToString() switch{"NotSpecified" or "NoAction"=>"NO_ACTION","Cascade"=>"CASCADE","SetNull"=>"SET_NULL","SetDefault"=>"SET_DEFAULT",_=>throw Unsupported("Unknown referential action.")};
                    foreign.Add(new(key.ConstraintIdentifier?.Value??"FK_"+table.Name+"_"+foreign.Count,referenceSchema,referenceName,child.Zip(parent,static (source,target)=>(source,target)).ToArray(),Action(key.DeleteAction),Action(key.UpdateAction)){IsNotTrusted=skipExistingChecks,IsSystemNamed=key.ConstraintIdentifier is null});break;
                }
                case DefaultConstraintDefinition value:{Guard(value,"ConstraintIdentifier","Column","Expression","WithValues");var index=Array.FindIndex(columns,column=>column.Name.Equals(value.Column.Value,StringComparison.OrdinalIgnoreCase));if(index<0){throw new SqlQueryException("DEFAULT column does not exist.",1752);}if(columns[index].DefaultDefinition is not null){throw new SqlQueryException("The column already has a DEFAULT.",1781);}columns[index]=columns[index] with{DefaultDefinition=Text(sql,value.Expression),DefaultConstraintName=value.ConstraintIdentifier?.Value??"DF_"+table.Name+"_"+columns[index].Name,IsDefaultSystemNamed=value.ConstraintIdentifier is null};break;}
                default:throw Unsupported("Unsupported constraint '"+constraint.GetType().Name+"'.");
            }
        }
        var names=unique.Select(static key=>key.Name).Concat(foreign.Select(static key=>key.Name)).Concat(checks.Select(static key=>key.Name)).Concat(columns.Where(static column=>column.DefaultConstraintName is not null).Select(static column=>column.DefaultConstraintName!)).ToList();if(table.PrimaryKey is{} primary){names.Add(primary.Name);}if(names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Count){throw new SqlQueryException("Constraint names must be unique.",2714);}
        return new(table.Name,columns,table.PrimaryKey,unique.ToArray(),foreign.ToArray(),checks.ToArray(),table.Triggers){CreateDate=table.CreateDate,SecondaryIndexes=table.SecondaryIndexes};
    }
    private static TableCatalog RemoveConstraint(TableCatalog table,string name,bool ifExists){
        var primary=table.PrimaryKey;var unique=table.UniqueKeys.ToList();var foreign=table.ForeignKeys.ToList();var checks=table.CheckConstraints.ToList();var columns=table.Columns.ToArray();var found=false;
        if(primary?.Name.Equals(name,StringComparison.OrdinalIgnoreCase)==true){primary=null;found=true;}found|=unique.RemoveAll(key=>key.Name.Equals(name,StringComparison.OrdinalIgnoreCase))!=0;found|=foreign.RemoveAll(key=>key.Name.Equals(name,StringComparison.OrdinalIgnoreCase))!=0;found|=checks.RemoveAll(key=>key.Name.Equals(name,StringComparison.OrdinalIgnoreCase))!=0;
        for(var index=0;index<columns.Length;index++){if(columns[index].DefaultConstraintName?.Equals(name,StringComparison.OrdinalIgnoreCase)==true){columns[index]=columns[index] with{DefaultDefinition=null,DefaultConstraintName=null,IsDefaultSystemNamed=false};found=true;}}
        if(!found&&!ifExists){throw new SqlQueryException("The constraint does not exist.",3728);}return new(table.Name,columns,primary,unique.ToArray(),foreign.ToArray(),checks.ToArray(),table.Triggers){CreateDate=table.CreateDate,SecondaryIndexes=table.SecondaryIndexes};
    }
    private static ColumnCatalog Column(ColumnDefinition column,int ordinal,string sql,string? collation){
        Guard(column,"ColumnIdentifier","DataType","Collation","Constraints","DefaultConstraint","IdentityOptions","ComputedColumnExpression","IsPersisted");if(column.DefaultConstraint is{} attached){Guard(attached,"Expression","WithValues","ConstraintIdentifier");}
        if(column.IsRowGuidCol||column.StorageOptions is not null||column.Index is not null||column.GeneratedAlways is not null||column.IsHidden||column.Encryption is not null||column.IsMasked){throw Unsupported("This column attribute requires generation and DML attribute handling.");}
        if(column.ComputedColumnExpression is{} computed){if(column.IdentityOptions is not null||column.DefaultConstraint is not null){throw new SqlQueryException("A computed column cannot have IDENTITY or DEFAULT.",1755);}var required=column.Constraints.OfType<NullableConstraintDefinition>().Any(static constraint=>!constraint.Nullable);if(required&&!column.IsPersisted){throw new SqlQueryException("NOT NULL requires a persisted computed column.",4936);}return new(ordinal,column.ColumnIdentifier.Value,new(DatabaseTypeKind.Int32,!required),false,ComputedDefinition:Text(sql,computed)){IsComputedPersisted=column.IsPersisted};}
        var nullability=column.Constraints.OfType<NullableConstraintDefinition>().ToArray();if(nullability.Length>1){throw new SqlQueryException("Duplicate nullability.",102);}var nullable=nullability.Length==0||nullability[0].Nullable;
        var identity=column.IdentityOptions;if(identity is not null){if(identity.IsIdentityNotForReplication){throw Unsupported("Replication identity semantics require a replication execution identity.");}if(nullability.Any(static constraint=>constraint.Nullable)){throw new SqlQueryException("An identity column cannot allow NULL.",8147);}if(column.DefaultConstraint is not null){throw new SqlQueryException("An identity column cannot have a DEFAULT.",1754);}nullable=false;}var type=Type(column.DataType,nullable,column.Collation?.Value??collation);
        if(type.SqlTypeName is "rowversion" or "timestamp"){if(column.DefaultConstraint is not null){throw new SqlQueryException("A timestamp column cannot have a DEFAULT.",1755);}if(nullability.Length==0){type=type with{IsNullable=false};}}
        decimal seed=1,increment=1;if(identity is not null){if(type.Kind is not (DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal)||type.Kind==DatabaseTypeKind.Decimal&&(type.SqlTypeName is not ("decimal" or "numeric")||type.Scale!=0)){throw new SqlQueryException("Invalid IDENTITY data type.",2749);}seed=IdentityNumber(identity.IdentitySeed);increment=IdentityNumber(identity.IdentityIncrement);if(increment==0){throw new SqlQueryException("The IDENTITY increment cannot be zero.",11719);}SqlScalarConversion.Assign(seed,ComparisonHost.ToSqlType(type));}
        return new(ordinal,column.ColumnIdentifier.Value,type,identity is not null,column.DefaultConstraint is{} value?Text(sql,value.Expression):null){DefaultConstraintName=column.DefaultConstraint?.ConstraintIdentifier?.Value,IsDefaultSystemNamed=column.DefaultConstraint is not null&&column.DefaultConstraint.ConstraintIdentifier is null,IdentitySeed=seed,IdentityIncrement=increment};
    }
    private static decimal IdentityNumber(ScalarExpression? expression)=>expression switch{null=>1,IntegerLiteral literal=>decimal.Parse(literal.Value,CultureInfo.InvariantCulture),NumericLiteral literal when decimal.TryParse(literal.Value,global::System.Globalization.NumberStyles.Number,CultureInfo.InvariantCulture,out var value)&&value==decimal.Truncate(value)=>value,UnaryExpression{UnaryExpressionType:UnaryExpressionType.Negative} unary=>-IdentityNumber(unary.Expression),UnaryExpression{UnaryExpressionType:UnaryExpressionType.Positive} unary=>IdentityNumber(unary.Expression),_=>throw new SqlQueryException("Invalid IDENTITY seed or increment.",102)};
    private static PrimaryKeyCatalog? Primary(IReadOnlyList<ConstraintDefinition> constraints,IReadOnlyList<ColumnDefinition> definitions,IReadOnlyList<ColumnCatalog> columns,string table){
        PrimaryKeyCatalog? result=null;foreach(var constraint in constraints){if(constraint is not UniqueConstraintDefinition{IsPrimaryKey:true} primary){continue;}ValidatePrimaryKeyOptions(primary);if(result is not null){throw new SqlQueryException("A table may have only one primary key.",1779);}var names=primary.Columns.Select(column=>new KeyColumnCatalog(column.Column.MultiPartIdentifier.Identifiers.Last().Value,column.SortOrder==SortOrder.Descending)).ToArray();if(names.Length==0){var owner=definitions.Single(definition=>definition.Constraints.Contains(primary));names=[new(owner.ColumnIdentifier.Value,false)];}if(names.Select(static column=>column.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Length||names.Any(name=>!columns.Any(column=>column.Name.Equals(name.Name,StringComparison.OrdinalIgnoreCase)))){throw new SqlQueryException("Primary key column is missing or repeated.",1911);}result=new(primary.ConstraintIdentifier?.Value??"PK_"+table,names,primary.Clustered==false?(byte)2:(byte)1){IsSystemNamed=primary.ConstraintIdentifier is null};}
        return result;
    }
    private static void ForcePrimaryNotNull(ColumnCatalog[] columns,PrimaryKeyCatalog? primary,IReadOnlyList<ColumnDefinition> definitions){if(primary is null){return;}foreach(var key in primary.Columns){var index=Array.FindIndex(columns,column=>column.Name.Equals(key.Name,StringComparison.OrdinalIgnoreCase));if(definitions[index].Constraints.OfType<NullableConstraintDefinition>().Any(static constraint=>constraint.Nullable)){throw new SqlQueryException("A primary key column cannot be NULL.",8111);}columns[index]=columns[index] with{Type=columns[index].Type with{IsNullable=false}};}}
    private static string Text(string sql,TSqlFragment expression)=>sql.Substring(expression.StartOffset,expression.FragmentLength);
    private static DatabaseType Type(DataTypeReference type,bool nullable,string? collation){
        string name;IReadOnlyList<Literal> parameters;if(type is SqlDataTypeReference scalar){name=scalar.SqlDataTypeOption.ToString().ToLowerInvariant();parameters=scalar.Parameters.ToArray();}else if(type is XmlDataTypeReference xml){Guard(xml,"Name");name="xml";parameters=[];}else if(type is UserDataTypeReference user&&user.Name.Identifiers.Count<=2&&(user.Name.SchemaIdentifier is null||user.Name.SchemaIdentifier.Value.Equals("sys",StringComparison.OrdinalIgnoreCase))){name=user.Name.BaseIdentifier.Value.ToLowerInvariant();parameters=[];}else{throw Unsupported("Unsupported SQL data type declaration.");}
        var maximumParameters=name is "decimal" or "numeric"?2:name is "char" or "varchar" or "nchar" or "nvarchar" or "binary" or "varbinary" or "float" or "datetime2" or "datetimeoffset" or "time"?1:0;if(parameters.Count>maximumParameters){throw new SqlQueryException("Invalid data type parameter count.",2716);}
        int Parameter(int index,int fallback)=>index>=parameters.Count?fallback:parameters[index] is MaxLiteral?-1:int.Parse(parameters[index].Value,CultureInfo.InvariantCulture);
        DatabaseTypeKind kind;int? length=null;byte? precision=null,scale=null;switch(name){
            case "bit":kind=DatabaseTypeKind.Boolean;break;case "tinyint":kind=DatabaseTypeKind.Byte;break;case "smallint":kind=DatabaseTypeKind.Int16;break;case "int":kind=DatabaseTypeKind.Int32;break;case "bigint":kind=DatabaseTypeKind.Int64;break;
            case "real":kind=DatabaseTypeKind.Single;break;case "float":var bits=Parameter(0,53);if(bits is<1 or>53){throw new SqlQueryException("Invalid float precision.",2750);}kind=bits<=24?DatabaseTypeKind.Single:DatabaseTypeKind.Double;if(bits<=24){name="real";}break;
            case "decimal":case "numeric":var p=Parameter(0,18);var s=Parameter(1,0);if(p is<1 or>38||s<0||s>p){throw new SqlQueryException("Invalid numeric precision/scale.",2750);}if(p>28){throw Unsupported("decimal/numeric precision above 28 needs a wider record representation before it can be stored.");}kind=DatabaseTypeKind.Decimal;precision=(byte)p;scale=(byte)s;break;
            case "money":case "smallmoney":kind=DatabaseTypeKind.Decimal;precision=(byte)(name=="money"?19:10);scale=4;break;
            case "char":case "varchar":case "nchar":case "nvarchar":case "sysname":kind=DatabaseTypeKind.String;length=name=="sysname"?128:Parameter(0,1);var limit=name.StartsWith('n')||name=="sysname"?4000:8000;if(length!= -1&&(length<1||length>limit)||length== -1&&name is "char" or "nchar"){throw new SqlQueryException("Invalid character length.",2717);}if(name=="sysname"){name="nvarchar";}break;
            case "text":case "ntext":kind=DatabaseTypeKind.String;length= -1;break;case "binary":case "varbinary":kind=DatabaseTypeKind.Binary;length=Parameter(0,1);if(length!= -1&&(length<1||length>8000)||length== -1&&name=="binary"){throw new SqlQueryException("Invalid binary length.",2717);}break;case "image":kind=DatabaseTypeKind.Binary;length= -1;break;
            case "rowversion":case "timestamp":kind=DatabaseTypeKind.Binary;length=8;name="timestamp";break;
            case "uniqueidentifier":kind=DatabaseTypeKind.Guid;break;case "xml":kind=DatabaseTypeKind.Xml;break;case "date":kind=DatabaseTypeKind.Date;break;case "time":kind=DatabaseTypeKind.Time;goto Temporal;case "datetime2":kind=DatabaseTypeKind.DateTime;goto Temporal;case "datetimeoffset":kind=DatabaseTypeKind.DateTimeOffset;goto Temporal;case "datetime":case "smalldatetime":kind=DatabaseTypeKind.DateTime;break;
            default:throw Unsupported("SQL type '"+name+"' requires its storage/conversion/TDS mapping before DDL can accept it.");
        }
        return new(kind,nullable,length,precision,scale,SqlTypeName:name,Collation:kind==DatabaseTypeKind.String?collation:null);
        Temporal:var fraction=Parameter(0,7);if(fraction is<0 or>7){throw new SqlQueryException("Invalid temporal scale.",2750);}return new(kind,nullable,Scale:(byte)fraction,SqlTypeName:name);
    }
    private static SqlQueryException Unsupported(string message)=>new(message,40515);
    private static string IndexColumn(CreateIndexStatement index){
        Guard(index,"Name","OnName","Columns","Clustered","OnFileGroupOrPartitionScheme","IndexOptions");
        if(index.Clustered==true
            ||index.Columns is not [{SortOrder:SortOrder.NotSpecified or SortOrder.Ascending,
                Column:{ColumnType:ColumnType.Regular,MultiPartIdentifier.Identifiers:[var column]}}]){
            throw Unsupported("Only nonclustered secondary indexes on one ascending column are supported.");
        }
        ValidateFileGroup(index.OnFileGroupOrPartitionScheme);
        var seen=new HashSet<IndexOptionKind>();
        foreach(var option in index.IndexOptions){
            if(option is not IndexStateOption state||!seen.Add(option.OptionKind)){
                throw Unsupported("Unsupported or repeated secondary index option: "+option.OptionKind);
            }
            Guard(state,"OptionKind","OptionState");
            var expected=state.OptionKind switch{
                IndexOptionKind.AllowRowLocks or IndexOptionKind.AllowPageLocks=>OptionState.On,
                IndexOptionKind.PadIndex or IndexOptionKind.StatisticsNoRecompute or IndexOptionKind.SortInTempDB
                    or IndexOptionKind.DropExisting or IndexOptionKind.Online or IndexOptionKind.OptimizeForSequentialKey=>OptionState.Off,
                _=>throw Unsupported("Unsupported secondary index option: "+state.OptionKind)
            };
            if(state.OptionState!=expected){throw Unsupported("Unsupported secondary index option value: "+state.OptionKind+" "+state.OptionState);}
        }
        return column.Value;
    }
    private static void ValidateFileGroup(FileGroupOrPartitionScheme? placement){
        if(placement is null){return;}
        if(placement.PartitionSchemeColumns.Count!=0){throw Unsupported("Partition scheme '"+placement.Name.Value+"' has no table placement in this database.");}
        ValidatePrimaryFileGroup(placement.Name);
    }
    private static void ValidatePrimaryFileGroup(IdentifierOrValueExpression? placement){
        if(placement is not null&&!string.Equals(placement.Value,"PRIMARY",StringComparison.OrdinalIgnoreCase)){
            throw Unsupported("Filegroup '"+placement.Value+"' has no table placement in this database.");
        }
    }
    private static void ValidatePrimaryKeyOptions(UniqueConstraintDefinition primary){
        Guard(primary,"ConstraintIdentifier","IsPrimaryKey","Columns","Clustered","IndexType","IndexOptions","OnFileGroupOrPartitionScheme");
        ValidateFileGroup(primary.OnFileGroupOrPartitionScheme);
        if(primary.IndexType is{} index&&index.IndexTypeKind!=(primary.Clustered==true?IndexTypeKind.Clustered:IndexTypeKind.NonClustered)){
            throw Unsupported("Unsupported primary key index type: "+index.IndexTypeKind);
        }
        // SMO が明記する SQL Server の標準値だけを受け入れる。
        var seen=new HashSet<IndexOptionKind>();
        foreach(var option in primary.IndexOptions){
            if(option is not IndexStateOption state||!seen.Add(option.OptionKind)
                ||option is IgnoreDupKeyIndexOption{SuppressMessagesOption:not null}){
                throw Unsupported("Unsupported or repeated primary key option: "+option.OptionKind);
            }
            var expected=state.OptionKind switch{
                IndexOptionKind.AllowRowLocks or IndexOptionKind.AllowPageLocks=>OptionState.On,
                IndexOptionKind.PadIndex or IndexOptionKind.StatisticsNoRecompute or IndexOptionKind.IgnoreDupKey or IndexOptionKind.OptimizeForSequentialKey=>OptionState.Off,
                _=>throw Unsupported("Unsupported primary key option: "+state.OptionKind)
            };
            if(state.OptionState!=expected){throw Unsupported("Unsupported primary key option value: "+state.OptionKind+" "+state.OptionState);}
        }
    }
    internal static void Guard(TSqlFragment fragment,params string[] consumed){
        foreach(var property in fragment.GetType().GetProperties(BindingFlags.Public|BindingFlags.Instance)){
            if(property.DeclaringType==typeof(TSqlFragment)||property.GetIndexParameters().Length!=0||consumed.Contains(property.Name,StringComparer.Ordinal)){continue;}var value=property.GetValue(fragment);if(value is null){continue;}
            if(Nullable.GetUnderlyingType(property.PropertyType) is null){if(value is bool flag&&!flag||value is Enum option&&Convert.ToInt64(option,CultureInfo.InvariantCulture)==0||value is string text&&text.Length==0){continue;}if(value is ICollection collection&&collection.Count==0){continue;}if(value is int number&&number==0){continue;}}
            throw Unsupported("The typed DDL path does not yet handle "+fragment.GetType().Name+"."+property.Name+".");
        }
    }
}
