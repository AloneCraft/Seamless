using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.Rdbms;

public static partial class CSharpDatabaseGenerator {
    private const string SqlServerFunctions="global::Seamless.Database.SqlServer.Functions.";
    private const string SqlStatementSession=SqlServerFunctions+"SqlSession.ForCurrentStatement()";
    private const string SqlGetDate=SqlServerFunctions+"DateAndTimeFunctions.GetDate("+SqlStatementSession+")";
    public static GeneratedDatabase Generate(DatabaseCatalog catalog,bool preserveSqlRows=false,bool executableViews=false)=>Generate(catalog,preserveSqlRows,executableViews,false);
    public static GeneratedDatabase Generate(DatabaseCatalog catalog,bool preserveSqlRows,bool executableViews,bool runtimeSql)=>Generate(catalog,preserveSqlRows,executableViews,runtimeSql,false);
    public static GeneratedDatabase Generate(DatabaseCatalog catalog,bool preserveSqlRows,bool executableViews,bool runtimeSql,bool collectible)=>
        Generate(catalog,preserveSqlRows,executableViews,runtimeSql,collectible,null);

    /// <summary>
    /// 取り込み用に生成する。ビューは <paramref name="views"/> の訳で C# のビューにし、訳せないビューは取り込まずに
    /// <see cref="GeneratedDatabase.Compatibility"/> へ回避策つきで入れる。写しは利用者が選んだビューだけ。
    /// </summary>
    public static GeneratedDatabase Generate(DatabaseCatalog catalog,ViewImportOptions views){
        ArgumentNullException.ThrowIfNull(views);
        return Generate(catalog,false,false,false,false,views);
    }

    internal static GeneratedDatabase GenerateGatewayAuthorTables(DatabaseCatalog catalog,IReadOnlySet<(string Schema,string Table)> fullRowTables,
        IReadOnlySet<(string Schema,string Table)> relations)=>Generate(catalog,true,true,false,true,null,fullRowTables,relations);

    private static GeneratedDatabase Generate(DatabaseCatalog catalog,bool preserveSqlRows,bool executableViews,bool runtimeSql,bool collectible,ViewImportOptions? viewImport,
        IReadOnlySet<(string Schema,string Table)>? fullRowTables=null,IReadOnlySet<(string Schema,string Table)>? relations=null) {
        ArgumentNullException.ThrowIfNull(catalog);
        var originalCatalog=catalog;
        if(preserveSqlRows||viewImport?.PreserveDuplicateRows==true){catalog=CreateImportCatalog(catalog,fullRowTables);}
        Validate(catalog);
        var databaseName = CSharpIdentifier.Normalize(catalog.Name);
        if(preserveSqlRows){databaseName+="_"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(catalog.Name)))[..8];}
        if(runtimeSql){databaseName=FileName(databaseName)+"_RuntimeSqlV1";}
        var typeNamespace=runtimeSql?"Seamless.Generated."+FileName(databaseName):databaseName;
        var schemas = CreateNames(catalog,databaseName);
        var fingerprint = CreateFingerprint(originalCatalog);
        if(preserveSqlRows||executableViews){fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|"+preserveSqlRows+"|"+executableViews)));}
        if(runtimeSql){fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|RuntimeSqlV1")));}
        if(collectible){fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|CollectibleV1")));}
        // [生成物の形] 行を Tables と [Key] で宣言する形(旧方式の Keys と Records の二重書きは廃止)。前の形の生成物を同じ指紋で使わない。
        var declarationVersion="|DeclaredTablesV1";
        if(schemas.Any(schema=>schema.Routines.Any(routine=>routine.Source.Kind!=RoutineKind.StoredProcedure))){
            declarationVersion+="|NamespaceExtensionsV1";
        }
        var editableRules=viewImport is not null;
        var authoredTriggersEnabled=editableRules||collectible&&executableViews;
        if(schemas.SelectMany(static schema=>schema.Tables).Any(static table=>table.Columns.Any(column=>SqlServerImportedDefaults.CanApply(column.Source)))){
            declarationVersion+=editableRules?"|ImportedDefaultRulesV3":"|ImportedDefaultInsertV2";
        }
        if(editableRules){declarationVersion+="|ImportedCheckRulesV5|ImportedAfterInsertRulesV1";}
        if(authoredTriggersEnabled){declarationVersion+="|ImportedTriggerSourcesV3";}
        if(viewImport is null&&catalog.XmlSchemaCollections.Count>0){declarationVersion+="|ImportedXmlSchemaCollectionsV1";}
        if(schemas.SelectMany(static schema=>schema.Routines).Any(static routine=>routine.Columns.Any(column=>column.Source.Type.SqlTypeName=="numeric"))){
            declarationVersion+="|ImportedNumericResultV1";
        }
        if(originalCatalog.DefaultCollation is not null){declarationVersion+="|ImportedDefaultCollationV1";}
        if(originalCatalog.Schemas.SelectMany(static schema=>schema.Tables).Any(static table=>table.PrimaryKey is null)){
            declarationVersion+="|SyntheticKeyMetadataV2";
            if(viewImport?.PreserveDuplicateRows==true){declarationVersion+="|PreserveDuplicateRowsV1";}
        }
        if(fullRowTables is {Count:>0}){
            declarationVersion+="|GatewayFullRowV1|"+global::System.Text.Json.JsonSerializer.Serialize(catalog.Schemas
                .SelectMany(schema=>schema.Tables.Where(table=>fullRowTables.Contains((schema.Name,table.Name)))
                    .Select(table=>new[]{schema.Name,table.Name})).ToArray());
        }
        if(relations is {Count:>0}){
            declarationVersion+="|GatewayRelationV1|"+global::System.Text.Json.JsonSerializer.Serialize(catalog.Schemas
                .SelectMany(schema=>schema.Tables.Where(table=>relations.Contains((schema.Name,table.Name)))
                    .Select(table=>new[]{schema.Name,table.Name})).ToArray());
        }
        fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+declarationVersion)));
        if(viewImport?.Translator is SqlServerViewTranslator||collectible&&executableViews){
            TranslateReaderRoutines(catalog,schemas,typeNamespace,databaseName);
            var bodies=schemas.SelectMany(schema=>schema.Routines).Where(routine=>routine.ReaderBody is not null)
                .Select(routine=>routine.Source.SchemaName+"."+routine.Source.Name+"|"+routine.ReaderBody).ToArray();
            if(bodies.Length>0){fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|ReaderScalarV1|"+string.Join("\n",bodies))));}
        }
        var views=viewImport is null?null:TranslateViews(catalog,schemas,typeNamespace,$"global::{typeNamespace}.{databaseName}",viewImport);
        if(views is not null){
            fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|ViewTranslation:"+viewImport!.Translator.Version+":"+string.Join(",",views.Snapshots.Order(StringComparer.OrdinalIgnoreCase)))));
        }
        GeneratedSourceFile? procedureFile=null;
        Dictionary<(string Schema,string Name),GeneratedRoutineBinding> procedures=[];
        if(viewImport?.Translator is SqlServerViewTranslator||collectible&&executableViews){
            procedures=TranslateProcedures(catalog,schemas,typeNamespace,databaseName,views?.Views??[],out procedureFile);
        }
        if(procedureFile is not null){
            fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|ImportedProceduresV1|"+procedureFile.Content)));
        }
        var routines=new List<GeneratedRoutineBinding>();
        var files = new List<GeneratedSourceFile> {
            new($"{FileName(databaseName)}.cs",CreateDatabaseSource(databaseName,typeNamespace,fingerprint,schemas,executableViews,catalog.Name,routines,runtimeSql,collectible,originalCatalog,procedures,fullRowTables,relations)),
        };
        if(procedureFile is not null){files.Add(procedureFile);}
        // [宣言の形] 表は Tables.<スキーマ> に [Key] 付きで書き、キーの型とコンテナの表のプロパティは DB の生成器が作る。
        // ビューは、訳す指定(ViewImportOptions)があれば C# のビューにし、写しは利用者が選んだものだけ(CSharpDatabaseGenerator.Views.cs)。
        // 指定が無ければ、取り込んだ時点の写しを表として出す(SQL Server へ直接問い合わせる実行用のビューは、行の型だけ Views.<スキーマ> に出す)。
        // 関数・手続きの結果の行は Functions・Procedures に出す。
        foreach(var schema in schemas) {
            foreach(var table in schema.Tables) {
                var checks=editableRules?EditableChecks(table):new Dictionary<string,string>(StringComparer.Ordinal);
                var triggers=EditableInsertTriggers(catalog,schemas,schema,table,typeNamespace,editableRules);
                var authoredTriggers=new Dictionary<string,AuthoredSqlTrigger>(StringComparer.Ordinal);
                if(authoredTriggersEnabled){
                    var body=CreateAuthoredTriggerSource(catalog,typeNamespace,schema,table,triggers,authoredTriggers,fullRowTables);
                    if(body is not null){
                        files.Add(new($"TableRules/{FileName(schema.Name)}/{FileName(table.Name)}.Triggers.cs",body));
                    }
                }
                files.Add(new(
                    $"Tables/{FileName(schema.Name)}/{FileName(table.Name)}.cs",
                    CreateTableSource(typeNamespace,schema,table,editableRules,checks,triggers,authoredTriggers)));
                if(checks.Count>0||triggers.Count>0||table.Columns.Any(static column=>SqlServerImportedDefaults.CanApply(column.Source))){
                    var source=editableRules?CreateEditableRules(typeNamespace,databaseName,schema,table,checks,triggers):CreateImportedDefaultsSource(typeNamespace,schema,table);
                    files.Add(new($"TableRules/{FileName(schema.Name)}/{FileName(table.Name)}.cs",source));
                }
            }
            foreach(var view in schema.Views) {
                if(views is not null){
                    // 訳したビューの行の型と入口は、まとめて1つのファイル(下)に出す。訳せないビューは出さない。
                    if(views.IsSnapshot(schema.Source.Name,view.Source.Name)){files.Add(new($"Tables/{FileName(schema.Name)}/{FileName(view.Name)}.cs",CreateTableSource(typeNamespace,schema,view)));}
                }else if(executableViews){
                    files.Add(new($"Views/{FileName(schema.Name)}/{FileName(view.Name)}.cs",CreateViewRowSource(typeNamespace,schema,view)));
                }else{
                    files.Add(new($"Tables/{FileName(schema.Name)}/{FileName(view.Name)}.cs",CreateTableSource(typeNamespace,schema,view)));
                }
            }
            foreach(var routine in schema.Routines.Where(static routine=>routine.Source.ResultColumns.Count>0)) {
                files.Add(new(
                    $"{RoutineRowQualifier(routine).Replace('.','/')}/{FileName(routine.TypeName)}.cs",
                    CreateRoutineRowSource(typeNamespace,routine)));
            }
        }
        var tables=schemas.SelectMany(schema=>
            schema.Tables.Select(table=>new GeneratedTableBinding(
                $"{FileName(schema.Name)}.{FileName(table.Name)}",
                schema.Source.Name,
                table.Source.Name,
                table.Columns.Select(static column=>new GeneratedColumnBinding(
                    column.Source.Name,
                    FileName(column.Name),
                    column.Source.Type,column.Source.IsSynthetic)).ToArray(),
                GeneratedRelationKind.Table))
             .Concat(schema.Views.Select(view=>new GeneratedTableBinding(
                 $"{FileName(schema.Name)}.{FileName(view.Name)}",
                schema.Source.Name,
                view.Source.Name,
                view.Columns.Select(static column=>new GeneratedColumnBinding(
                    column.Source.Name,
                    FileName(column.Name),
                    column.Source.Type,column.Source.IsSynthetic)).ToArray(),
                 GeneratedRelationKind.View)))).ToArray();
        if(executableViews){tables=tables.Where(static table=>table.Kind==GeneratedRelationKind.Table).ToArray();}
        var compatibility=new List<CompatibilityIssue>();
        if(views is not null){
            // 写しにするビューだけが行を取り込む表として残る。
            tables=tables.Where(table=>table.Kind==GeneratedRelationKind.Table||views.IsSnapshot(table.SourceSchema,table.SourceTable)).ToArray();
            if(views.Source is not null){files.Add(views.Source);}
            compatibility.AddRange(views.Issues);
        }
        // C# へ変換できなかったオブジェクトも名前を残し、書き出し時に欠落を検出する。
        IEnumerable<string> definitions=views is null?[]:catalog.Schemas.SelectMany(static schema=>schema.Views
                .Select(view=>$"[assembly: global::Seamless.Database.ImportedDatabaseSource(global::Seamless.Database.ImportedDatabaseSourceKind.View,{Literal(schema.Name)},{Literal(view.Name)})]"))
                .Concat(catalog.Schemas.SelectMany(static schema=>schema.Routines
                .Select(routine=>$"[assembly: global::Seamless.Database.ImportedDatabaseSource(global::Seamless.Database.ImportedDatabaseSourceKind.Routine,{Literal(schema.Name)},{Literal(routine.Name)})]")));
        // XML スキーマは書き込み時の検証にも使うため、ビューの翻訳オプションとは独立に保持する。
        static string Verbatim(string text)=>"@\""+text.Replace("\"","\"\"",StringComparison.Ordinal)+"\"";
        var sourceDefinitions=definitions.Concat(catalog.XmlSchemaCollections.Select(collection=>
            $"[assembly: global::Seamless.Database.ImportedDatabaseXmlSchemaCollection({Literal(collection.Schema)},{Literal(collection.Name)},{Verbatim(collection.Definition)})]")).ToArray();
        if(sourceDefinitions.Length>0){
            var builder=Header();
            foreach(var definition in sourceDefinitions){builder.AppendLine(definition);}
            files.Add(new("Queries/SourceDefinitions.cs",builder.ToString()));
        }
        if(views is not null||collectible&&executableViews){
            compatibility.AddRange(RoutineIssues(routines));
            compatibility.AddRange(TableRuleIssues(originalCatalog));
            if(originalCatalog.ImportedSqlAliases is{} importedTypes){compatibility.AddRange(importedTypes.TableTypeIssues());}
            foreach(var policy in originalCatalog.ImportedSqlSecurityPolicies??[]){
                var tablesAffected=string.Join("、",policy.Predicates.Select(predicate=>predicate.Schema+"."+predicate.Table).Distinct(StringComparer.Ordinal));
                var difference=policy.IsEnabled
                    ?"有効な行レベルセキュリティです。SeamlessDB では適用されません。書き出しには C# で表現できる述語が必要です。"
                    :"無効な行レベルセキュリティです。書き出しには C# で表現できる述語が必要です。";
                if(tablesAffected.Length>0){difference+=$" 対象表は {tablesAffected} です。";}
                if(policy.IsEnabled){
                    foreach(var predicate in policy.Predicates){
                        var action=predicate.BlocksWrite?predicate.Operation??"BLOCK":"FILTER";
                        if(SqlServerSecurityPredicateBinding.TryBind(originalCatalog,predicate,out var binding,out var reason)){
                            var routine=binding!.Routine;
                            var columns=string.Join(", ",binding.Arguments.Select(column=>column.Name));
                            difference+=$" {action} {predicate.Schema}.{predicate.Table} → {routine.SchemaName}.{routine.Name}({columns})。";
                        }else{
                            difference+=$" {action} {predicate.Schema}.{predicate.Table} の判定式を結び付けられません。{reason}";
                        }
                    }
                }
                compatibility.Add(new(CompatibilityObjectKind.Constraint,policy.Schema,policy.Name,null,"SQL_ROW_LEVEL_SECURITY",
                    difference,[]));
            }
            if(originalCatalog.ImportedSqlDatabaseSecurity is{} security){
                if(security.Complete){
                    compatibility.Add(new(CompatibilityObjectKind.Constraint,"",originalCatalog.Name,null,"SQL_DATABASE_SECURITY",
                        "SQL Server の DB ユーザー・ロール・権限の定義を保持します。SeamlessDB のアクセス権には適用されません。",[]));
                }
                compatibility.AddRange(SqlServerSchemaScript.DatabaseSecurity(security).Issues);
            }
            foreach(var trigger in originalCatalog.ImportedSqlDatabaseTriggers??[]){
                var description=trigger.Program is not null
                    ?"SQL Server への書き戻し用に型付き定義を保持します。SeamlessDB のスキーマ公開では SQL Server の DDL イベントが発生しないため、実行しません。"
                    :trigger.Definition is null?"SQL Server から DDL トリガーの本文を取得できない。"
                    :"DDL トリガーを型付き C# 定義へ変換できません。";
                compatibility.Add(new(CompatibilityObjectKind.Trigger,"",trigger.Name,null,"SQL_DATABASE_TRIGGER",description,[]));
            }
            compatibility.AddRange(XmlSchemaIssues(catalog));
            foreach(var index in originalCatalog.ImportedSqlFullText?.Indexes??[]){
                compatibility.Add(new(CompatibilityObjectKind.Constraint,index.Schema,index.Table,null,"SQL_FULLTEXT_INDEX",
                    "全文索引の定義を保存します。SeamlessDB 内での全文検索は未対応です。",[]));
            }
        }
        for(var index=0;index<files.Count;index++){
            var file=files[index];
            files[index]=file with{Content=FormatGeneratedSource(file.Content)};
        }
        return new(catalog.Name,FileName(databaseName),fingerprint,files.AsReadOnly(),tables){Routines=routines.AsReadOnly(),RootNamespace=runtimeSql?typeNamespace:null,IsCollectible=collectible,Compatibility=compatibility.AsReadOnly(),Views=views?.Views??[]};
    }

    private static IEnumerable<CompatibilityIssue> TableRuleIssues(DatabaseCatalog catalog){
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                var columns=table.Columns.Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
                foreach(var column in table.Columns){
                    if(column.DefaultDefinition is not{} sql){continue;}
                    var expression=column.DefaultExpression??SqlServerConstraintExpression.Parse(sql,check:false);
                    if(expression?.CanApply(columns,check:false)==true){
                        if(!SqlServerImportedDefaults.CanApply(column)){
                            yield return new(CompatibilityObjectKind.Column,schema.Name,table.Name,column.Name,"SQL_DEFAULT_WRITE_PATH",
                                $"既定値 {column.DefaultConstraintName??column.Name} は SQL Server へ書き戻せます。SeamlessDB の C# 挿入で列を省略したときの適用は未対応です。",[]);
                        }
                        continue;
                    }
                    yield return new(CompatibilityObjectKind.Column,schema.Name,table.Name,column.Name,"SQL_DEFAULT_EXPRESSION",
                        $"既定値 {column.DefaultConstraintName??column.Name} を型付き C# 定義で表現できません。",[]);
                }
                foreach(var check in table.CheckConstraints){
                    var expression=check.Expression??SqlServerConstraintExpression.Parse(check.Definition,check:true);
                    if(expression?.CanApply(columns,check:true)==true){
                        if(!check.IsDisabled&&!SqlServerImportedTableChecks.CanApply(expression,table.Columns)){
                            yield return new(CompatibilityObjectKind.Constraint,schema.Name,check.Name,null,"SQL_CHECK_WRITE_PATH",
                                $"{table.Name} の CHECK は SQL Server へ書き戻せます。SeamlessDB の C# 挿入・更新での検証は未対応です。",[]);
                        }
                        continue;
                    }
                    yield return new(CompatibilityObjectKind.Constraint,schema.Name,check.Name,null,"SQL_CHECK_EXPRESSION",
                        $"{table.Name} の CHECK を SQL の NULL 判定を保つ型付き C# 定義で表現できません。",[]);
                }
                foreach(var trigger in table.Triggers.Where(static trigger=>!trigger.IsDisabled||trigger.Program is null)){
                    if(SqlServerImportedInsertTriggers.CanApply(catalog,schema.Name,table,trigger)
                        ||SqlServerImportedDeleteTriggers.Bind(trigger) is not null){continue;}
                    if(SqlServerImportedAfterTriggers.CanBind(catalog,trigger)){
                        yield return new(CompatibilityObjectKind.Trigger,schema.Name,trigger.Name,null,"SQL_TABLE_TRIGGER",
                            $"{table.Name} のトリガーは Gateway と C# の書き込み経路に接続します。エラー処理用手続きが実行可能な C# として公開され、引数を省略できる場合は、通知と取引取消後のエラー記録を実行します。型付き定義は SQL Server への書き戻しに使えます。",[]);
                        continue;
                    }
                    var reason=trigger.Program is null
                        ?"本体と発火条件を型付き C# 定義で表現できません。"
                        :trigger.IsInsteadOf
                            ?"型付き定義は書き戻しに使えます。SeamlessDB が通常の DELETE を置き換えるのは、対象行があれば通知して取引を取り消す形に限ります。"
                            :"型付き定義は書き戻しに使えます。SeamlessDB では、追加された行を別表へ直接コピーする形に対応しています。この定義の発火条件または処理は実行できません。";
                    yield return new(CompatibilityObjectKind.Trigger,schema.Name,trigger.Name,null,"SQL_TABLE_TRIGGER",$"{table.Name} のトリガーです。{reason}",[]);
                }
            }
        }
    }

    private static DatabaseCatalog CreateImportCatalog(DatabaseCatalog catalog,IReadOnlySet<(string Schema,string Table)>? fullRowTables){
        var schemas=catalog.Schemas.Select(schema=>new SchemaCatalog(schema.Name,schema.Tables.Select(table=>{
            if(table.PrimaryKey is not null||fullRowTables?.Contains((schema.Name,table.Name))==true){return table;}
            var name="__SeamlessImportRowId";while(table.Columns.Any(c=>string.Equals(c.Name,name,StringComparison.OrdinalIgnoreCase))){name="_"+name;}
            var ordinal=0;if(table.Columns.Count>0){ordinal=table.Columns.Max(c=>c.Ordinal)+1;}
            var column=new ColumnCatalog(ordinal,name,new DatabaseType(DatabaseTypeKind.Int64,false),false,IsSynthetic:true);
            return new TableCatalog(table.Name,table.Columns.Append(column).ToArray(),new PrimaryKeyCatalog("__SeamlessImportKey",[new KeyColumnCatalog(name,false)]),table.UniqueKeys,table.ForeignKeys,table.CheckConstraints,table.Triggers){
                CreateDate=table.CreateDate,SecondaryIndexes=table.SecondaryIndexes,TemporalPeriod=table.TemporalPeriod,
                AdditionalIndexes=table.AdditionalIndexes,MemoryOptimized=table.MemoryOptimized
            };
        }).ToArray(),schema.Views,schema.Routines)).ToArray();
        return catalog with{Schemas=schemas};
    }

    private static IReadOnlyList<SchemaName> CreateNames(DatabaseCatalog catalog,string databaseName) {
        var schemaScope = new CSharpIdentifierScope();
        schemaScope.Reserve(databaseName);
        var typeScope = new CSharpIdentifierScope();
        var reservedSchemas=new CSharpIdentifierScope();
        reservedSchemas.Reserve(databaseName);
        foreach(var schema in catalog.Schemas.OrderBy(static value=>value.Name,StringComparer.Ordinal)){
            typeScope.Reserve(reservedSchemas.Get(schema.Name));
        }
        var schemas = new List<SchemaName>(catalog.Schemas.Count);
        foreach(var schema in catalog.Schemas.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
            var schemaName = schemaScope.Get(schema.Name);
            var relationScope = new CSharpIdentifierScope();
            relationScope.Reserve(schemaName);
            var tables = new List<TableName>(schema.Tables.Count);
            foreach(var table in schema.Tables.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
                var tableName=relationScope.Get(table.Name);
                var typeName=typeScope.Get(table.Name,$"{schema.Name}.{table.Name}");
                var columnScope = new CSharpIdentifierScope();
                columnScope.Reserve(tableName);
                ReserveDeclaredMembers(columnScope);
                var columns = table.Columns
                    .OrderBy(static value=>value.Ordinal)
                    .Select(column=>new ColumnName(column,columnScope.Get(column.Name)))
                    .ToArray();
                tables.Add(new(table,tableName,typeName,columns));
            }
            var views=new List<ViewName>(schema.Views.Count);
            foreach(var view in schema.Views.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
                var viewName=relationScope.Get(view.Name);
                var typeName=typeScope.Get(view.Name,$"{schema.Name}.{view.Name}");
                var columnScope=new CSharpIdentifierScope();
                columnScope.Reserve(viewName);
                ReserveDeclaredMembers(columnScope);
                var columns=view.Columns
                    .OrderBy(static value=>value.Ordinal)
                    .Select(column=>new ColumnName(column,columnScope.Get(column.Name)))
                    .ToArray();
                views.Add(new(view,viewName,typeName,columns));
            }
            var routines=new List<RoutineName>(schema.Routines.Count);
            foreach(var routine in schema.Routines.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
                var routineName=relationScope.Get(routine.Name);
                var typeName=routine.Kind==RoutineKind.TableFunction?routineName:typeScope.Get(routine.Name,$"{schema.Name}.{routine.Name}");
                var columnScope=new CSharpIdentifierScope();
                columnScope.Reserve(routineName);
                var columns=routine.ResultColumns
                    .OrderBy(static value=>value.Ordinal)
                    .Select(column=>new ColumnName(column,columnScope.Get(column.Name)))
                    .ToArray();
                routines.Add(new(routine,routineName,typeName,columns,schemaName));
            }
            schemas.Add(new(schema,schemaName,tables,views,routines));
        }
        return schemas;
    }

    private static string CreateDatabaseSource(
        string databaseName,string typeNamespace,
        string fingerprint,
        IReadOnlyList<SchemaName> schemas,bool executableViews,string sourceDatabaseName,List<GeneratedRoutineBinding> routines,bool runtimeSql,bool collectible,DatabaseCatalog originalCatalog,
        IReadOnlyDictionary<(string Schema,string Name),GeneratedRoutineBinding> importedProcedures,
        IReadOnlySet<(string Schema,string Table)>? fullRowTables,IReadOnlySet<(string Schema,string Table)>? relations) {
        var builder = Header();
        builder.AppendLine($"namespace {typeNamespace} {{");
        builder.AppendLine();
        // partial にする：Manager の内蔵のコンパイルが、同じ印のクラスに自分の部分を足す(取り込んだ DB を Manager の DB にする)。
        if(collectible){builder.AppendLine("internal static partial class DatabaseGenerator{public const bool Collectible=true;}");}
        else{builder.AppendLine("internal static partial class DatabaseGenerator;");}
        builder.AppendLine();
        if(runtimeSql){
            builder.AppendLine($"public sealed partial class {databaseName}:global::Seamless.Database.Query.RuntimeSqlDatabaseContainer {{");
            builder.AppendLine($"    public {databaseName}(global::Seamless.Database.DatabaseContainerOptions? options=null):base(options??(global::Seamless.Database.DatabaseContainerOptions.InMemory with{{}}),{Literal(fingerprint)}) {{");
            builder.AppendLine("        try {");
        }else{
            builder.AppendLine($"public sealed partial class {databaseName}:global::Seamless.Database.DatabaseContainer {{");
            builder.AppendLine($"    public {databaseName}(global::Seamless.Database.DatabaseContainerOptions? options=null):base(options) {{");
        }
        foreach(var schema in schemas) {
            builder.AppendLine($"        this.{schema.Name}=new(this);");
        }
        if(runtimeSql){
            builder.AppendLine("            this.EnsureTablesCreated();");
            builder.AppendLine("        }catch(global::System.Exception error){");
            builder.AppendLine("            try{this.Dispose();}catch(global::System.Exception cleanup){throw new global::System.AggregateException(error,cleanup);}throw;");
            builder.AppendLine("        }");
        }
        builder.AppendLine("    }");
        builder.AppendLine();
        if(executableViews){builder.AppendLine("    public global::System.Func<string,global::System.Collections.Generic.IEnumerable<object?[]>>? SqlViewRows{get;set;}");}
        builder.AppendLine($"    public const string GeneratedSchemaFingerprint=\"{fingerprint}\";");
        if(originalCatalog.DefaultCollation is{} defaultCollation){builder.AppendLine($"    internal const string ImportedDefaultCollation={Literal(defaultCollation)};");}
        if(originalCatalog.ImportedSqlAliases is{} aliases){builder.AppendLine($"    internal const string ImportedSqlAliasMetadata={Literal(global::System.Text.Json.JsonSerializer.Serialize(aliases))};");}
        if(originalCatalog.ImportedSqlSequences is{} sequences){builder.AppendLine($"    internal const string ImportedSqlSequenceMetadata={Literal(global::System.Text.Json.JsonSerializer.Serialize(sequences))};");}
        if(originalCatalog.ImportedSqlSecurityPolicies is{} policies){builder.AppendLine($"    internal const string ImportedSqlSecurityPolicyMetadata={Literal(global::System.Text.Json.JsonSerializer.Serialize(policies))};");}
        if(originalCatalog.ImportedSqlDatabaseSecurity is{} security){builder.AppendLine($"    internal const string ImportedSqlDatabaseSecurityMetadata={Literal(global::System.Text.Json.JsonSerializer.Serialize(security))};");}
        if(originalCatalog.ImportedSqlMemoryOptions is{} memoryOptions){builder.AppendLine($"    internal const string ImportedSqlMemoryOptions={Literal(global::System.Text.Json.JsonSerializer.Serialize(memoryOptions))};");}
        if(originalCatalog.ImportedSqlDatabaseTriggers is{} triggers){
            var published=triggers.Select(static trigger=>trigger with{Definition=null});
            builder.AppendLine($"    internal const string ImportedSqlDatabaseTriggerMetadata={Literal(global::System.Text.Json.JsonSerializer.Serialize(published))};");
        }
        if(originalCatalog.ImportedSqlFullText is{} fullText){builder.AppendLine($"    internal const string ImportedSqlFullTextMetadata={Literal(global::System.Text.Json.JsonSerializer.Serialize(fullText))};");}
        if(originalCatalog.ImportedSqlColumnEncryption is{} encryption){builder.AppendLine($"    internal const string ImportedSqlColumnEncryptionMetadata={Literal(global::System.Text.Json.JsonSerializer.Serialize(encryption))};");}
        foreach(var schema in schemas) {
            builder.AppendLine($"    public global::{typeNamespace}.Schemas.{schema.Name} {schema.Name} {{ get; }}");
        }
        builder.AppendLine("}");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine($"namespace {typeNamespace}.Schemas {{");
        foreach(var schema in schemas) {
            // [スキーマ/表] 表(とビューの写し)のプロパティは DB の生成器がこのクラスへ足すので partial にする。
            // [スキーマ/名前] スキーマ名は型名から決まる。SQL の名前が識別子と違うときだけ SqlName で持つ。
            if(schema.Source.Name!=schema.Name.TrimStart('@')){builder.AppendLine($"    [global::Seamless.Database.SqlName(\"{Escape(schema.Source.Name)}\")]");}
            builder.AppendLine($"    public sealed partial class {schema.Name}(global::Seamless.Database.DatabaseContainer database):global::Seamless.Database.DatabaseSchema(database) {{");
            if(executableViews){
                foreach(var view in schema.Views) {
                    builder.AppendLine($"        public global::System.Collections.Generic.IEnumerable<global::{typeNamespace}.Views.{schema.Name}.{view.Name}> {view.Name}=>global::Seamless.Database.Rdbms.GeneratedSqlViewReader.Read<global::{typeNamespace}.Views.{schema.Name}.{view.Name}>(((global::{typeNamespace}.{databaseName})database).SqlViewRows,\"{Escape("["+schema.Source.Name.Replace("]","]]")+"].["+view.Source.Name.Replace("]","]]")+"]")}\");");
                }
            }
            foreach(var routine in schema.Routines.Where(static routine=>routine.Source.Kind==RoutineKind.StoredProcedure)) {
                if(importedProcedures.TryGetValue((schema.Source.Name,routine.Source.Name),out var imported)){
                    routines.Add(imported);
                    continue;
                }
                var start=builder.Length;
                AppendRoutineSource(builder,typeNamespace,routine);
                routines.Add(new(sourceDatabaseName,schema.Source.Name,routine.Source.Name,routine.Source.Kind,
                    $"{FileName(typeNamespace)}.Schemas.{FileName(schema.Name)}",FileName(routine.Name),
                    $"{FileName(databaseName)}.cs",builder.ToString(start,builder.Length-start),!HasRoutineImplementation(routine.Source)){
                    CompilationDiagnostic=routine.Source.CompilationDiagnostic
                });
            }
            builder.AppendLine("    }");
        }
        builder.AppendLine("}");
        // ビューと関数はスキーマの入口への拡張メンバー。Extensions にスキーマごとの部分クラスを置く。
        // 呼び出し側は r.<スキーマ>.<関数>(…)・tx.<スキーマ>.<関数>(…) と書く。
        var functionSchemas=schemas.Where(static schema=>schema.Routines.Any(static routine=>routine.Source.Kind!=RoutineKind.StoredProcedure)).ToArray();
        if(functionSchemas.Length>0){
            builder.AppendLine();
            builder.AppendLine($"namespace {typeNamespace}.Extensions {{");
            builder.AppendLine("    using global::System.Linq;");
            builder.AppendLine("    using global::Seamless.Linq;");
            foreach(var schema in functionSchemas){
                builder.AppendLine($"    public static partial class {schema.Name} {{");
                builder.AppendLine($"        extension(global::{typeNamespace}.I{FileName(schema.Name)}Reader q) {{");
                foreach(var routine in schema.Routines.Where(static routine=>routine.Source.Kind!=RoutineKind.StoredProcedure)){
                    var start=builder.Length;
                    AppendRoutineSource(builder,typeNamespace,routine);
                    routines.Add(new(sourceDatabaseName,schema.Source.Name,routine.Source.Name,routine.Source.Kind,
                        $"{FileName(typeNamespace)}.Extensions.{FileName(schema.Name)}",FileName(routine.Name),
                        $"{FileName(databaseName)}.cs",builder.ToString(start,builder.Length-start),routine.ReaderBody is null&&!HasRoutineImplementation(routine.Source)){
                        RequiresReader=routine.ReaderBody is not null,
                        OwnerRestore=routine.OwnerRestore,
                        CompilationDiagnostic=routine.ReaderDiagnostic??routine.Source.CompilationDiagnostic
                    });
                }
                builder.AppendLine("        }");
                builder.AppendLine("    }");
            }
            builder.AppendLine("}");
        }
        return builder.ToString();
    }

    // 行の型の生成器が作るメンバー。列の名前と重なると宣言のエラー(SDB003)になるので、列の名前を付け替える。
    private static void ReserveDeclaredMembers(CSharpIdentifierScope scope){
        foreach(var name in new[]{"Key","_Key","_C","_S","C","S","Create","__NormalizeScalars","__ReadColumns","Strategy","Equals","GetHashCode"}){scope.Reserve(name);}
    }

    private static string RoutineRowNamespace(RoutineName routine)=>routine.Source.Kind==RoutineKind.StoredProcedure?"Procedures":"Functions";
    private static string RoutineRowQualifier(RoutineName routine)=>routine.Source.Kind==RoutineKind.TableFunction
        ?"Functions."+routine.Schema:RoutineRowNamespace(routine);

    private static string CreateTableSource(string databaseName,SchemaName schema,TableName table,bool editableDefaults,
        IReadOnlyDictionary<string,string> checks,IReadOnlyDictionary<string,string> triggers,IReadOnlyDictionary<string,AuthoredSqlTrigger> authoredTriggers)=>
        CreateDeclaredTableSource(databaseName,schema,table.Name,table.Source.Name,table.Columns,table.Source.PrimaryKey is null?[]:TableKeyColumns(table),
            $"[global::Seamless.Database.ImportedDatabaseObject({Literal(PreservedTableFeatures(table.Source,editableDefaults,checks,triggers,authoredTriggers))})]",true,table.Source.SecondaryIndexes);

    private static string? CreateAuthoredTriggerSource(DatabaseCatalog catalog,string databaseName,SchemaName schema,TableName table,
        IReadOnlyDictionary<string,string> insertRules,Dictionary<string,AuthoredSqlTrigger> bindings,
        IReadOnlySet<(string Schema,string Table)>? fullRowTables){
        var builder=Header();
        var scope=$"{databaseName}.TableRules.{schema.Name}.SqlServer";
        builder.AppendLine($"namespace {scope};");
        builder.AppendLine($"internal static class {table.Name}{{");
        foreach(var trigger in table.Source.Triggers){
            if(insertRules.ContainsKey(trigger.Name)||trigger.Program is not{} program
                ||!(SqlServerImportedDeleteTriggers.Bind(trigger) is not null||SqlServerImportedAfterTriggers.CanBind(catalog,trigger,fullRowTables))){continue;}
            var method=CSharpIdentifier.Normalize(trigger.Name);
            if(method.TrimStart('@')==table.Name.TrimStart('@')){continue;}
            if(AuthoredSqlTrigger.Render(program,method,catalog,schema.Source.Name,table.Source) is not{} source){continue;}
            builder.Append(source);
            var qualified=$"{scope}.{table.Name}.{method}".Replace("@","",StringComparison.Ordinal);
            bindings.Add(trigger.Name,new(qualified,program.Events,program.NotForReplication));
        }
        if(bindings.Count==0){return null;}
        builder.AppendLine("}");
        return builder.ToString();
    }

    private static Dictionary<string,string> EditableChecks(TableName table){
        var checks=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var check in table.Source.CheckConstraints){
            if(check.IsDisabled||check.IsNotTrusted||table.Name.TrimStart('@')=="Check"||check.Name=="Check"||
                CSharpIdentifier.Normalize(check.Name).TrimStart('@')!=check.Name){continue;}
            if((check.Expression??SqlServerConstraintExpression.Parse(check.Definition,check:true)) is not{} expression){continue;}
            if(EditablePredicate(table,expression,sqlNullable:false) is{} predicate){checks.Add(check.Name,predicate);}
            else if(CheckClockUses(expression)<=1&&EditablePredicate(table,expression,sqlNullable:true) is{} sqlPredicate){
                checks.Add(check.Name,$"({sqlPredicate}!=false)");
            }
        }
        return checks;
    }

    private static int CheckClockUses(SqlServerConstraintExpression expression){
        if(SqlServerImportedTableChecks.UsesClock(expression)){return 1;}
        return (expression.Left is{} left?CheckClockUses(left):0)+(expression.Right is{} right?CheckClockUses(right):0);
    }

    private static string? EditablePredicate(TableName table,SqlServerConstraintExpression candidate,bool sqlNullable){
        return Predicate(candidate,sqlNullable);

        string? Predicate(SqlServerConstraintExpression expression,bool threeValued){
            if(threeValued&&expression is{Operation:SqlConstraintOperation.IsNull or SqlConstraintOperation.IsNotNull,
                Left:{Operation:SqlConstraintOperation.Column,Column:{} name}}&&
                table.Columns.FirstOrDefault(column=>column.Source.Name==name) is{} column&&
                (column.Source.Type.IsNullable||column.Source.Type is{Kind:DatabaseTypeKind.String,RuntimeType:null})){
                var test=expression.Operation==SqlConstraintOperation.IsNull?"is null":"is not null";
                return $"((bool?)(row.{column.Name} {test}))";
            }
            if(expression.Left is not{} left||expression.Right is not{} right){return null;}
            if(expression.Operation is SqlConstraintOperation.And or SqlConstraintOperation.Or){
                if(Predicate(left,threeValued) is not{} first||Predicate(right,threeValued) is not{} second){return null;}
                var combine=expression.Operation==SqlConstraintOperation.And?"&":"|";
                if(!threeValued){combine+=combine;}
                return $"({first}{combine}{second})";
            }
            if(threeValued){
                if(expression.Operation is not (SqlConstraintOperation.Equal or SqlConstraintOperation.NotEqual or SqlConstraintOperation.Less
                    or SqlConstraintOperation.LessOrEqual or SqlConstraintOperation.Greater or SqlConstraintOperation.GreaterOrEqual)){return null;}
                const string sqlCompare="global::Seamless.Database.SqlServer.Functions.SqlCompare";
                if(Operand(left,threeValued:true) is{} numberLeft&&Operand(right,threeValued:true) is{} numberRight){
                    return $"{sqlCompare}.{expression.Operation}({sqlCompare}.Compare<decimal>({numberLeft},{numberRight}))";
                }
                if(SqlServerImportedTableChecks.IsDateComparison(left,right,DateColumnType)){
                    var useDateTime=SqlServerImportedTableChecks.UsesClock(left)||SqlServerImportedTableChecks.UsesClock(right);
                    if(DateValue(left,useDateTime) is{} dateLeft&&DateValue(right,useDateTime) is{} dateRight){
                        return $"{sqlCompare}.{expression.Operation}({sqlCompare}.Compare<global::System.DateTime>({dateLeft},{dateRight}))";
                    }
                }
                if(SqlServerImportedTableChecks.ComparisonCollation(expression,TextCollation) is{} collation&&
                    TextValue(left) is{} textLeft&&TextValue(right) is{} textRight){
                    var upperLeft=left.Operation==SqlConstraintOperation.Upper?"true":"false";
                    var upperRight=right.Operation==SqlConstraintOperation.Upper?"true":"false";
                    return $"{sqlCompare}.{expression.Operation}({sqlCompare}.CompareCheckText({textLeft},{textRight},global::Seamless.Database.SqlServer.Functions.SqlCollation.Get({Literal(collation.Name)}),{upperLeft},{upperRight}))";
                }
                return null;
            }
            var op=expression.Operation switch{
                SqlConstraintOperation.Equal=>"==",SqlConstraintOperation.NotEqual=>"!=",
                SqlConstraintOperation.Less=>"<",SqlConstraintOperation.LessOrEqual=>"<=",
                SqlConstraintOperation.Greater=>">",SqlConstraintOperation.GreaterOrEqual=>">=",
                _=>null
            };
            if(op is null||Operand(left,threeValued:false) is not{} a||Operand(right,threeValued:false) is not{} b){return null;}
            return $"({a}{op}{b})";
        }
        string? Operand(SqlServerConstraintExpression expression,bool threeValued){
            if(threeValued&&expression.Operation==SqlConstraintOperation.Null){return "null";}
            if(expression.Operation==SqlConstraintOperation.Column){
                var column=table.Columns.FirstOrDefault(column=>column.Source.Name==expression.Column);
                if(column?.Source.Type is{RuntimeType:null,Kind:
                    DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal} type
                    &&(threeValued||!type.IsNullable)){
                    return "row."+column.Name;
                }
                return null;
            }
            if(SqlServerImportedDefaults.TryInteger(expression,out var integer)){
                return integer.ToString(CultureInfo.InvariantCulture)+(integer is <int.MinValue or >int.MaxValue?"L":"");
            }
            if(expression.TryExactDecimal(out var number)){return number.ToString(CultureInfo.InvariantCulture)+"m";}
            return null;
        }
        Type? DateColumnType(string name)=>table.Columns.FirstOrDefault(column=>column.Source.Name==name)?.Source.Type switch{
            {RuntimeType:null,Kind:DatabaseTypeKind.Date}=>typeof(DateOnly),
            {RuntimeType:null,Kind:DatabaseTypeKind.DateTime}=>typeof(DateTime),
            _=>null
        };
        SqlCollation? TextCollation(string name){
            var type=table.Columns.FirstOrDefault(column=>column.Source.Name==name)?.Source.Type;
            if(type is not{RuntimeType:null,Kind:DatabaseTypeKind.String}){return null;}
            return SqlServerImportedTableChecks.ReadTextCollation(type.SqlTypeName,type.Collation);
        }
        string? TextValue(SqlServerConstraintExpression expression){
            if(expression.Operation==SqlConstraintOperation.Upper&&expression.Left is{Operation:SqlConstraintOperation.Column} operand){expression=operand;}
            return expression switch{
                {Operation:SqlConstraintOperation.Column,Column:{} name}=>table.Columns.FirstOrDefault(column=>column.Source.Name==name) is{} column?"row."+column.Name:null,
                {Operation:SqlConstraintOperation.Null}=>"null",
                {Operation:SqlConstraintOperation.String,Unicode:true,Literal:{} literal}=>Literal(literal),
                {Operation:SqlConstraintOperation.String,Literal:{} literal}=>$"global::Seamless.Database.SqlServer.Functions.SqlCompare.CheckAsciiLiteral({Literal(literal)})",
                _=>null
            };
        }
        string? DateValue(SqlServerConstraintExpression expression,bool useDateTime){
            const string temporal="global::Seamless.Database.SqlServer.Functions.SqlTemporal";
            const string now=SqlGetDate;
            const string functions="global::Seamless.Database.SqlServer.Functions.";
            if(expression.Operation==SqlConstraintOperation.Column){
                var column=table.Columns.First(item=>item.Source.Name==expression.Column);
                var member="row."+column.Name;
                if(column.Source.Type.Kind==DatabaseTypeKind.Date){
                    var date=$"{temporal}.FromDateOnly({member})";
                    return useDateTime?$"{temporal}.ToDateTime({date})":date;
                }
                return member;
            }
            if(expression.Operation==SqlConstraintOperation.Null){return "null";}
            if(expression.Operation==SqlConstraintOperation.GetDate){return now;}
            if(SqlServerImportedTableChecks.TryReadDateAdd(expression,out var part,out var increment)){
                return FormattableString.Invariant($"{temporal}.ToDateTime({functions}DateAndTimeFunctions.DateAdd({functions}SqlDatePart.{part},{increment},{now}))");
            }
            if(!expression.Unicode&&SqlServerImportedTableChecks.TryReadDate(expression,out var literal)){
                return FormattableString.Invariant($"{temporal}.FromDateOnly(new global::System.DateOnly({literal.Year},{literal.Month},{literal.Day}))");
            }
            return null;
        }
    }

    private static Dictionary<string,string> EditableInsertTriggers(DatabaseCatalog catalog,IReadOnlyList<SchemaName> schemas,
        SchemaName schema,TableName table,string typeNamespace,bool enabled){
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        if(!enabled||table.Name.TrimStart('@')=="AfterInsert"){return result;}
        foreach(var trigger in table.Source.Triggers){
            if(trigger.Name=="AfterInsert"||CSharpIdentifier.Normalize(trigger.Name).TrimStart('@')!=trigger.Name||
                SqlServerImportedInsertTriggers.BindProjection(catalog,schema.Source.Name,table.Source,trigger) is not{} projection){continue;}
            var owner=schemas.Single(item=>item.Source.Name==projection.Schema);
            var target=owner.Tables.Single(item=>item.Source.Name==projection.Table);
            var inputs=projection.TargetColumns.Select((name,index)=>(name,projection.SourceColumns[index]))
                .ToDictionary(static pair=>pair.name,static pair=>pair.Item2,StringComparer.Ordinal);
            var keys=target.Source.PrimaryKey is null?[]:TableKeyColumns(target);
            var prefix=$"global::{typeNamespace}";
            var key=$"new {prefix}.Keys.{owner.Name}.{target.Name}({string.Join(",",keys.Select(Argument))})";
            var rowArguments=target.Columns.Where(column=>!keys.Contains(column)).Select(Argument);
            if(keys.Count>0){rowArguments=rowArguments.Prepend(key);}
            var row=$"new {prefix}.Tables.{owner.Name}.{target.Name}({string.Join(",",rowArguments)})";
            var input="changes.Inserted";
            var filter="";
            if(projection.Filter is{} condition){
                if(EditablePredicate(table,condition,sqlNullable:true) is not{} predicate){continue;}
                filter=$"            var matching=global::System.Linq.Enumerable.Where(changes.Inserted,row=>({predicate})==true);\n";
                input="matching";
            }
            result.Add(trigger.Name,filter+$"            db.{owner.Name}.{target.Name}.InsertRange(global::System.Linq.Enumerable.Select({input},item=>{row}));");

            string Argument(ColumnName destination){
                var source=table.Columns.Single(column=>column.Source.Name==inputs[destination.Source.Name]);
                return $"{destination.Name}:item.{source.Name}";
            }
        }
        return result;
    }

    private static string CreateEditableRules(string databaseName,string databaseType,SchemaName schema,TableName table,
        IReadOnlyDictionary<string,string> checks,IReadOnlyDictionary<string,string> triggers){
        var builder=Header();
        builder.AppendLine($"namespace {databaseName}.TableRules.{schema.Name};");
        builder.AppendLine($"internal static partial class {table.Name}{{");
        var defaults=table.Columns.Where(static column=>SqlServerImportedDefaults.CanApply(column.Source)).ToArray();
        if(defaults.Length>0){builder.AppendLine("    private static class Default{");}
        foreach(var column in defaults){
            var source=column.Source;
            var expression=source.DefaultExpression??SqlServerConstraintExpression.Parse(source.DefaultDefinition!,check:false)!;
            var value=expression.Operation switch{
                SqlConstraintOperation.Null=>"null",
                SqlConstraintOperation.NewId=>SqlServerFunctions+"SystemFunctions.NewId()",
                SqlConstraintOperation.GetDate=>SqlGetDate,
                SqlConstraintOperation.SysDateTime=>SqlServerFunctions+"DateAndTimeFunctions.SysDateTime("+SqlStatementSession+")",
                SqlConstraintOperation.SysUtcDateTime=>SqlServerFunctions+"DateAndTimeFunctions.SysUtcDateTime("+SqlStatementSession+")",
                _=>Number(source.Type,expression)
            };
            builder.AppendLine($"        public static {TypeName(source.Type)} {column.Name}=>{value};");
        }
        if(defaults.Length>0){builder.AppendLine("    }");}
        if(checks.Count>0){
            builder.AppendLine("    private static class Check{");
            var row=$"global::{databaseName}.Tables.{schema.Name}.{table.Name}";
            foreach(var check in checks){
                builder.AppendLine($"        public static bool {CSharpIdentifier.Normalize(check.Key)}({row} row)=>{check.Value};");
            }
            builder.AppendLine("    }");
        }
        if(triggers.Count>0){
            builder.AppendLine("    private static class AfterInsert{");
            var row=$"global::{databaseName}.Tables.{schema.Name}.{table.Name}";
            foreach(var trigger in triggers){
                builder.AppendLine($"        public static void {CSharpIdentifier.Normalize(trigger.Key)}(global::{databaseName}.{databaseType} db,global::Seamless.Database.RowChanges<{row}> changes){{");
                builder.AppendLine(trigger.Value);
                builder.AppendLine("        }");
            }
            builder.AppendLine("    }");
        }
        builder.AppendLine("}");
        return builder.ToString();

        static string Number(DatabaseType type,SqlServerConstraintExpression expression){
            if(type.RuntimeType==typeof(global::Seamless.Database.SqlServer.Types.Bit)&&expression.TryExactDecimal(out var bit)){
                return bit==0?"global::Seamless.Database.SqlServer.Types.Bit.Zero":"global::Seamless.Database.SqlServer.Types.Bit.One";
            }
            if(type.Kind==DatabaseTypeKind.Decimal&&SqlServerImportedDefaults.TryDecimal(expression,type.SqlTypeName,type.Precision??-1,type.Scale??-1,out var amount)){
                if(expression.TryExactDecimal(out var literal)&&literal==amount){amount=literal;}
                return amount.ToString(CultureInfo.InvariantCulture)+"m";
            }
            if(SqlServerImportedDefaults.TryInteger(expression,out var integer)){
                return integer.ToString(CultureInfo.InvariantCulture)+(type.Kind==DatabaseTypeKind.Int64?"L":"");
            }
            throw new InvalidOperationException("実行可能と判定した SQL 既定値を C# で生成できません。");
        }
    }

    private static string CreateImportedDefaultsSource(string databaseName,SchemaName schema,TableName table){
        var builder=Header();
        var row=$"global::{databaseName}.Tables.{schema.Name}.{table.Name}";
        var key=$"global::{databaseName}.Keys.{schema.Name}.{table.Name}";
        var keys=table.Source.PrimaryKey is null?[]:TableKeyColumns(table);
        var columns=table.Columns.Select(column=>(Column:column,Optional:SqlServerImportedDefaults.CanApply(column.Source))).ToArray();
        var names=columns.Select(static item=>item.Column.Name.TrimStart('@')).ToHashSet(StringComparer.Ordinal);
        var receiver="__table";
        while(names.Contains(receiver)){receiver+="_";}
        builder.AppendLine($"namespace {databaseName}.TableRules.{schema.Name};");
        builder.AppendLine($"public static class {table.Name.TrimStart('@')}SqlInsertExtensions{{");
        var parameters=columns.OrderBy(static item=>item.Optional).Select(item=>item.Optional
            ?$"global::Seamless.Database.InsertValue<{TypeName(item.Column.Source.Type)}> {item.Column.Name}=default"
            :$"{TypeName(item.Column.Source.Type)} {item.Column.Name}");
        var keyArguments=columns.Where(item=>keys.Contains(item.Column)).Select(NamedValue);
        var rowArguments=columns.Where(item=>!keys.Contains(item.Column)).Select(NamedValue);
        if(keys.Count>0){rowArguments=rowArguments.Prepend($"new {key}({string.Join(",",keyArguments)})");}
        var arguments=keys.Count==0?row:$"{key},{row}";
        builder.AppendLine($"    public static void Insert(this global::Seamless.Database.Table<{arguments}> {receiver},{string.Join(",",parameters)})=>{receiver}.Insert(new {row}({string.Join(",",rowArguments)}));");
        builder.AppendLine("}");
        return builder.ToString();

        string NamedValue((ColumnName Column,bool Optional) item){
            var name=item.Column.Name;
            return item.Optional
                ?$"{name}:{name}.IsSpecified?{name}.Value:global::Seamless.Database.SqlServer.GeneratedSqlTableDefaults<{row}>.Read<{TypeName(item.Column.Source.Type)}>({Literal(item.Column.Source.Name)})"
                :$"{name}:{name}";
        }
    }

    // ビューの写し。キーはビューの一意キー(無ければすべての列)。
    private static string CreateTableSource(string databaseName,SchemaName schema,ViewName view)=>
        CreateDeclaredTableSource(databaseName,schema,view.Name,view.Source.Name,view.Columns,view.Source.UniqueKey is null?[]:ViewKeyColumns(view),null,false,[]);

    private static string CreateDeclaredTableSource(string databaseName,SchemaName schema,string name,string sqlName,IReadOnlyList<ColumnName> columns,IReadOnlyList<ColumnName> keys,string? objectAttribute,bool importedColumns,
        IReadOnlyList<SecondaryIndexCatalog> indexes){
        var builder=Header();
        builder.AppendLine($"namespace {databaseName}.Tables.{schema.Name};");
        builder.AppendLine();
        // [名前] 表・列の SQL の名前は識別子。識別子と違うときだけ SqlName で持つ。
        if(SqlNameAttribute(name,sqlName) is{Length:>0} tableName){builder.AppendLine(tableName);}
        if(objectAttribute is not null){builder.AppendLine(objectAttribute);}
        builder.AppendLine($"public partial struct {name} {{");
        foreach(var column in columns) {
            if(keys.Contains(column)){builder.AppendLine("    [global::Seamless.Database.Key]");}
            if(SqlNameAttribute(column.Name,column.Source.Name) is{Length:>0} columnName){builder.AppendLine("    "+columnName);}
            // [索引/宣言] 副索引は列に [Index] で書く。名前が自動の名前(IX_表_列)と違うときだけ Name= で残す。
            foreach(var index in indexes.Where(index=>index.Column==column.Source.Name).OrderBy(static index=>index.Name,StringComparer.Ordinal)){
                var arguments=new List<string>();
                if(index.Name!="IX_"+sqlName+"_"+column.Source.Name){arguments.Add("Name="+Literal(index.Name));}
                if(column.Source.Type.Kind==DatabaseTypeKind.String){arguments.Add("UseColumnCollation=true");}
                builder.AppendLine("    [global::Seamless.Database.Index"+(arguments.Count==0?"":"("+string.Join(",",arguments)+")")+"]");
            }
            if(importedColumns){
                // 書き出しで元の型(decimal(p,s)・datetime2(n) など)に戻せるよう、精度と小数部の桁も残す。
                var precision=column.Source.Type.Precision is{} p?$",Precision={p}":"";
                var scale=column.Source.Type.Scale is{} s?$",Scale={s}":"";
                // 型付きの xml の列は、従う XML スキーマコレクションも残す(書き出しで同じ型の列に戻す)。
                var xml=column.Source.Type.XmlSchemaCollectionName is{} collection
                    ?$",XmlSchemaCollectionSchema={Literal(column.Source.Type.XmlSchemaCollectionSchema)},XmlSchemaCollectionName={Literal(collection)},IsXmlDocument={column.Source.Type.IsXmlDocument.ToString().ToLowerInvariant()}":"";
                builder.AppendLine($"    [global::Seamless.Database.ImportedDatabaseColumn({column.Source.Type.MaximumLength??-1},{Literal(column.Source.Type.SqlTypeName)},{Literal(column.Source.Type.Collation)},IsSynthetic={column.Source.IsSynthetic.ToString().ToLowerInvariant()}{precision}{scale}{xml})]");
            }
            if(column.Source.ComputedDefinition is not null){builder.AppendLine($"    [global::Seamless.Database.ComputedColumn({column.Source.Ordinal})]");}
            builder.AppendLine($"    public partial {TypeName(column.Source.Type)} {column.Name} {{ get; }}");
        }
        builder.AppendLine("}");
        return builder.ToString();
    }

    // SQL Server へ直接問い合わせる実行用のビューの行。列の順に受け取るコンストラクターで作る(GeneratedSqlViewReader)。
    private static string CreateViewRowSource(string databaseName,SchemaName schema,ViewName view)=>
        CreateRowSource($"{databaseName}.Views.{schema.Name}",view.Name,view.Columns);

    private static string CreateRoutineRowSource(string databaseName,RoutineName routine)=>
        CreateRowSource($"{databaseName}.{RoutineRowNamespace(routine)}",routine.TypeName,routine.Columns,preserveSqlNames:true,
            containingClass:routine.Source.Kind==RoutineKind.TableFunction?routine.Schema:null);

    private static string CreateRowSource(string namespaceName,string name,IReadOnlyList<ColumnName> columns,bool preserveSqlNames=false,string? containingClass=null){
        var builder=Header();
        builder.AppendLine($"namespace {namespaceName};");
        builder.AppendLine();
        var parameters=columns.Select(column=>{
            var attribute="";
            if(preserveSqlNames){
                var type=column.Source.Type;
                if(FileName(column.Name)!=column.Source.Name){attribute=$"[property:global::Seamless.Database.SqlName({Literal(column.Source.Name)})] ";}
                if(type.SqlTypeName=="numeric"&&type.Precision is{} precision&&type.Scale is{} scale){
                    attribute+=$"[property:global::Seamless.Database.ImportedDatabaseColumn(-1,\"numeric\",Precision={precision},Scale={scale})] ";
                }
            }
            return $"{attribute}{TypeName(column.Source.Type)} {column.Name}";
        });
        if(containingClass is not null){builder.AppendLine($"public static partial class {containingClass}{{");}
        builder.AppendLine($"{(containingClass is null?"":"    ")}public readonly record struct {name}({string.Join(",",parameters)});");
        if(containingClass is not null){builder.AppendLine("}");}
        return builder.ToString();
    }

    private static void AppendRoutineSource(StringBuilder builder,string databaseName,RoutineName routine) {
        // [名前] 関数・手続きの名前はメソッド名、スキーマは受け手(I<スキーマ>Reader)。SQL の名前が違うときだけ SqlName で持つ。
        if(SqlNameAttribute(routine.Name,routine.Source.Name) is{Length:>0} sqlName){builder.AppendLine("        "+sqlName);}
        var parameterNames=RoutineParameterNames(routine.Source,hasReceiver:routine.ReaderBody is not null);
        var parameters=string.Join(",",routine.Source.Parameters.OrderBy(static value=>value.Ordinal)
            .Select(parameter=>$"{(parameter.IsOutput?"out ":string.Empty)}{TypeName(parameter.Type)} {parameterNames[parameter.Name]}"));
        var outputParameters=routine.Source.Parameters.Where(static parameter=>parameter.IsOutput).Select(parameter=>parameterNames[parameter.Name]).ToArray();
        switch(routine.Source.Kind) {
            // [関数/形] 関数は、生成される入口(I<スキーマ>Reader)への拡張メソッドとして書く(拡張ブロックの中に置く。CreateDatabaseSource)。
            case RoutineKind.TableFunction:
                if(routine.Columns.Count==0) {
                    throw new NotSupportedException($"Table function '{routine.Source.SchemaName}.{routine.Source.Name}' has no result columns.");
                }
                const string tableReturnType="global::Seamless.Collections.ISet";
                if(routine.ReaderBody is not null&&routine.InlineTableFunctionSchemaBinding is{} schemaBinding){
                    var ordered=routine.Source.Parameters.OrderBy(static value=>value.Ordinal).ToArray();
                    var types=string.Join(",",ordered.Select(static parameter=>Literal(SqlServerSchemaScript.TypeText(parameter.Type))));
                    var names=string.Join(",",ordered.Select(static parameter=>Literal(parameter.Name)));
                    var native=routine.NativeTableFunction?",IsNativeTableFunction=true":"";
                    builder.AppendLine($"        [global::Seamless.Database.ImportedDatabaseRoutine(ParameterTypes=new string[]{{{types}}},ParameterNames=new string[]{{{names}}},IsInlineTableFunction=true,IsSchemaBound={(schemaBinding?"true":"false")}{native})]");
                }
                if(routine.ReaderBody is not null&&routine.HasMultiStatementTableBody){
                    var ordered=routine.Source.Parameters.OrderBy(static value=>value.Ordinal).ToArray();
                    var types=string.Join(",",ordered.Select(static parameter=>Literal(SqlServerSchemaScript.TypeText(parameter.Type))));
                    var names=string.Join(",",ordered.Select(static parameter=>Literal(parameter.Name)));
                    var columns=string.Join(",",routine.Columns.Select(static column=>Literal(SqlServerSchemaScript.TypeText(column.Source.Type))));
                    builder.AppendLine($"        [global::Seamless.Database.ImportedDatabaseRoutine(ParameterTypes=new string[]{{{types}}},ParameterNames=new string[]{{{names}}},ReturnTableTypes=new string[]{{{columns}}})]");
                }
                AppendFunctionMethod(builder,
                    $"        public {tableReturnType}<global::{databaseName}.{RoutineRowQualifier(routine)}.{routine.TypeName}> {routine.Name}({parameters})",
                    routine.ReaderBody??$"throw new global::System.NotSupportedException({Literal($"Imported SQL Server table function '{routine.Source.SchemaName}.{routine.Source.Name}' requires relational-algebra execution.")});",
                    outputParameters);
                break;
            case RoutineKind.ScalarFunction:
                if(routine.Source.ReturnType is{} sqlReturn&&routine.Source.Parameters.All(static parameter=>!parameter.IsOutput&&!parameter.IsTableValued)){
                    var ordered=routine.Source.Parameters.OrderBy(static parameter=>parameter.Ordinal).ToArray();
                    var types=string.Join(",",ordered.Select(static parameter=>Literal(SqlServerSchemaScript.TypeText(parameter.Type))));
                    var names=string.Join(",",ordered.Select(static parameter=>Literal(parameter.Name)));
                    var scalarSchemaBinding=routine.Source.IsSchemaBound?",IsSchemaBound=true":"";
                    var nativeLanguage=SqlServerRoutineCompiler.NativeSnapshotLanguage(routine.Source) is{} language
                        ?",NativeSnapshotLanguage="+Literal(language):"";
                    builder.AppendLine($"        [global::Seamless.Database.ImportedDatabaseRoutine(ParameterTypes=new string[]{{{types}}},ParameterNames=new string[]{{{names}}},ReturnSqlType={Literal(SqlServerSchemaScript.TypeText(sqlReturn))}{scalarSchemaBinding}{nativeLanguage})]");
                }
                var scalarType=routine.Source.ReturnType is null
                    ?"object?"
                    :TypeName(routine.Source.ReturnType);
                var scalarBody=$"throw new global::System.NotSupportedException({Literal($"Imported SQL Server scalar function '{routine.Source.SchemaName}.{routine.Source.Name}' requires relational-algebra execution.")});";
                if(HasRoutineImplementation(routine.Source)){scalarBody=routine.Source.Implementation!.CSharpBody;}
                if(routine.ReaderBody is not null){scalarBody=routine.ReaderBody;}
                AppendFunctionMethod(builder,
                    $"        public {scalarType} {routine.Name}({parameters})",
                    scalarBody,
                    outputParameters);
                break;
            case RoutineKind.StoredProcedure:
                var resultType=routine.Columns.Count==0
                    ?"object?"
                    :$"global::System.Collections.Generic.IReadOnlyList<global::{databaseName}.{RoutineRowNamespace(routine)}.{routine.TypeName}>";
                AppendRoutineMethod(builder,
                    $"        public global::Seamless.Database.StoredProcedure<{resultType}> {routine.Name}({parameters})",
                    $"this.StoredProcedure<{resultType}>(()=>throw new global::System.NotSupportedException({Literal($"Imported SQL Server stored procedure '{routine.Source.SchemaName}.{routine.Source.Name}' requires relational-algebra execution.")}))",
                    outputParameters);
                break;
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private static bool HasRoutineImplementation(RoutineCatalog routine){
        if(routine.Definition is null||routine.Implementation is not{}implementation||!SqlServerRoutineCompiler.HasSupportedProfile(routine)||string.IsNullOrWhiteSpace(implementation.CSharpBody)){return false;}
        return string.Equals(implementation.SourceDefinitionSha256,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(routine.Definition))),StringComparison.OrdinalIgnoreCase);
    }

    private static void AppendFunctionMethod(StringBuilder builder,string signature,string body,IReadOnlyList<string> outputParameters){
        builder.AppendLine($"{signature} {{");
        foreach(var parameter in outputParameters) {
            builder.AppendLine($"            {parameter}=default!;");
        }
        builder.AppendLine($"            {body}");
        builder.AppendLine("        }");
    }

    private static void AppendRoutineMethod(
        StringBuilder builder,
        string signature,
        string expression,
        IReadOnlyList<string> outputParameters) {
        if(outputParameters.Count==0) {
            builder.AppendLine($"{signature}=>{expression};");
            return;
        }
        builder.AppendLine($"{signature} {{");
        foreach(var parameter in outputParameters) {
            builder.AppendLine($"            {parameter}=default!;");
        }
        builder.AppendLine($"            return {expression};");
        builder.AppendLine("        }");
    }

    private static IReadOnlyList<ColumnName> TableKeyColumns(TableName table)=>table.Source.PrimaryKey is null
        ?table.Columns
        :table.Source.PrimaryKey.Columns
            .Select(key=>table.Columns.Single(column=>column.Source.Name==key.Name))
            .ToArray();

    private static IReadOnlyList<ColumnName> ViewKeyColumns(ViewName view)=>view.Source.UniqueKey is null
        ?view.Columns
        :view.Source.UniqueKey.Columns
            .Select(key=>view.Columns.Single(column=>column.Source.Name==key.Name))
            .ToArray();

    private static string CreateFingerprint(DatabaseCatalog catalog) {
        var canonical = new StringBuilder();
        Append(canonical,catalog.Name);
        if(catalog.DefaultCollation is not null){Append(canonical,"DatabaseCollation");Append(canonical,catalog.DefaultCollation);}
        if(catalog.ImportedSqlAliases is{} aliases){Append(canonical,"SqlAliasTypes");Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(aliases));}
        if(catalog.ImportedSqlSequences is{} sequences){
            Append(canonical,"SqlSequences");
            foreach(var sequence in sequences){
                Append(canonical,sequence.Schema);Append(canonical,sequence.Name);
                Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(sequence.Options));
            }
        }
        if(catalog.ImportedSqlSecurityPolicies is{} policies){
            Append(canonical,"SqlSecurityPolicies");
            Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(policies));
        }
        if(catalog.ImportedSqlDatabaseSecurity is{} security){
            Append(canonical,"SqlDatabaseSecurity");
            Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(security));
        }
        if(catalog.ImportedSqlMemoryOptions is{} memoryOptions){
            Append(canonical,"SqlMemoryOptions");
            Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(memoryOptions));
        }
        if(catalog.ImportedSqlDatabaseTriggers is{} databaseTriggers){
            Append(canonical,"SqlDatabaseTriggers");
            Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(databaseTriggers.Select(static trigger=>
                trigger.Program is null?trigger:trigger with{Definition=null})));
        }
        if(catalog.ImportedSqlColumnEncryption is{} encryption){
            Append(canonical,"SqlColumnEncryption");
            Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(encryption));
        }
        if(catalog.ImportedSqlFullText is{} fullText){
            Append(canonical,"SqlFullText");
            Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(fullText));
        }
        // XML スキーマコレクションは、ある DB だけ指紋に混ぜる(無い DB の指紋は前と同じ)。
        foreach(var collection in catalog.XmlSchemaCollections.OrderBy(static value=>value.Schema,StringComparer.Ordinal).ThenBy(static value=>value.Name,StringComparer.Ordinal)){
            Append(canonical,"XmlSchemaCollection");Append(canonical,collection.Schema);Append(canonical,collection.Name);Append(canonical,collection.Definition);
        }
        foreach(var schema in catalog.Schemas.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
            Append(canonical,schema.Name);
            foreach(var table in schema.Tables.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
                Append(canonical,table.Name);
                if(table.TemporalPeriod is{} period){
                    Append(canonical,"TemporalPeriod");
                    Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(period));
                }
                if(table.AdditionalIndexes is{} additionalIndexes){
                    Append(canonical,"AdditionalIndexes");
                    Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(additionalIndexes));
                }
                if(table.MemoryOptimized is{} memory){
                    Append(canonical,"MemoryOptimized");
                    Append(canonical,global::System.Text.Json.JsonSerializer.Serialize(memory));
                }
                foreach(var column in table.Columns.OrderBy(static value=>value.Ordinal)) {
                    Append(canonical,column.Ordinal.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
                    Append(canonical,column.Name);
                    AppendType(canonical,column.Type);
                    Append(canonical,column.IsIdentity.ToString());
                    if(column.IsIdentity){
                        Append(canonical,column.IdentitySeed.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
                        Append(canonical,column.IdentityIncrement.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
                        if(column.IsIdentityNotForReplication){Append(canonical,"IdentityNotForReplication");}
                    }
                    Append(canonical,column.DefaultDefinition??string.Empty);
                    Append(canonical,column.ComputedDefinition??string.Empty);
                    if(column.ComputedDefinition is not null){Append(canonical,column.IsComputedPersisted.ToString());}
                }
                Append(canonical,table.PrimaryKey?.Name??string.Empty);
                Append(canonical,table.PrimaryKey?.IndexType?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??string.Empty);
                if(table.PrimaryKey?.Compression is{} compression){Append(canonical,compression.ToString());}
                if(table.PrimaryKey is not null) {
                    foreach(var column in table.PrimaryKey.Columns) {
                        Append(canonical,column.Name);
                        Append(canonical,column.IsDescending.ToString());
                    }
                }
                Append(canonical,"UniqueKeys");
                foreach(var key in table.UniqueKeys.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
                    AppendKey(canonical,key);
                }
                if(table.SecondaryIndexes.Count>0){
                    Append(canonical,"SecondaryIndexes");
                    foreach(var index in table.SecondaryIndexes.OrderBy(static value=>value.Name,StringComparer.Ordinal)){
                        Append(canonical,index.Name);
                        Append(canonical,index.Column);
                    }
                }
                Append(canonical,"ForeignKeys");
                foreach(var key in table.ForeignKeys.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
                    Append(canonical,key.Name);
                    Append(canonical,key.ReferencedSchema);
                    Append(canonical,key.ReferencedTable);
                    Append(canonical,key.DeleteAction);
                    Append(canonical,key.UpdateAction);
                    foreach(var column in key.Columns) {
                        Append(canonical,column.Column);
                        Append(canonical,column.ReferencedColumn);
                    }
                    if(key.IsDisabled){Append(canonical,"ForeignKeyDisabled");}
                    if(key.IsNotTrusted){Append(canonical,"ForeignKeyNotTrusted");}
                }
                Append(canonical,"Checks");
                foreach(var constraint in table.CheckConstraints.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
                    Append(canonical,constraint.Name);
                    Append(canonical,constraint.Definition);
                    Append(canonical,constraint.IsDisabled.ToString());
                    if(constraint.IsNotTrusted){Append(canonical,"CheckNotTrusted");}
                }
                Append(canonical,"Triggers");
                foreach(var trigger in table.Triggers.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
                    Append(canonical,trigger.Name);
                    Append(canonical,trigger.Program is{} program?global::System.Text.Json.JsonSerializer.Serialize(program):trigger.Definition);
                    Append(canonical,trigger.IsInsteadOf.ToString());
                    Append(canonical,trigger.IsDisabled.ToString());
                }
            }
            Append(canonical,"Views");
            foreach(var view in schema.Views.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
                Append(canonical,view.Name);
                foreach(var column in view.Columns.OrderBy(static value=>value.Ordinal)) {
                    Append(canonical,column.Ordinal.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
                    Append(canonical,column.Name);
                    AppendType(canonical,column.Type);
                }
                Append(canonical,view.UniqueKey?.Name??string.Empty);
                if(view.UniqueKey is not null) {
                    foreach(var column in view.UniqueKey.Columns) {
                        Append(canonical,column.Name);
                        Append(canonical,column.IsDescending.ToString());
                    }
                }
                Append(canonical,view.Definition??string.Empty);
                foreach(var dependency in (view.Dependencies??[]).OrderBy(static value=>value,StringComparer.Ordinal)) {
                    Append(canonical,dependency);
                }
            }
            Append(canonical,"Routines");
            foreach(var routine in schema.Routines.OrderBy(static value=>value.Name,StringComparer.Ordinal)
                .ThenBy(static value=>value.Kind)) {
                Append(canonical,routine.Name);
                Append(canonical,routine.Kind.ToString());
                Append(canonical,routine.SourceObjectType??string.Empty);
                Append(canonical,routine.Implementation?.CompilerProfile??string.Empty);
                Append(canonical,routine.Implementation?.SourceDefinitionSha256??string.Empty);
                Append(canonical,routine.Implementation?.CSharpBody??string.Empty);
                AppendType(canonical,routine.ReturnType);
                foreach(var parameter in routine.Parameters.OrderBy(static value=>value.Ordinal)) {
                    Append(canonical,parameter.Ordinal.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
                    Append(canonical,parameter.Name);
                    AppendType(canonical,parameter.Type);
                    Append(canonical,parameter.IsOutput.ToString());
                    Append(canonical,parameter.IsTableValued.ToString());
                }
                foreach(var column in routine.ResultColumns.OrderBy(static value=>value.Ordinal)) {
                    Append(canonical,column.Ordinal.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
                    Append(canonical,column.Name);
                    AppendType(canonical,column.Type);
                    Append(canonical,column.IsIdentity.ToString());
                }
                Append(canonical,routine.Definition??string.Empty);
                Append(canonical,routine.HasMutation.ToString());
                Append(canonical,routine.ResultSetCount.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
                Append(canonical,routine.ReturnCount.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
                if(routine.RelationalAlgebra is not null) {
                    foreach(var operation in routine.RelationalAlgebra.Operations) {
                        AppendRelationalAlgebra(canonical,operation);
                    }
                }
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    private static void AppendType(StringBuilder builder,DatabaseType? type) {
        if(type is null) {
            Append(builder,string.Empty);
            return;
        }
        Append(builder,type.Kind.ToString());
        Append(builder,type.IsNullable.ToString());
        Append(builder,type.MaximumLength?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??string.Empty);
        Append(builder,type.Precision?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??string.Empty);
        Append(builder,type.Scale?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??string.Empty);
        Append(builder,type.RuntimeType?.FullName??string.Empty);
        Append(builder,type.SqlTypeName??string.Empty);
        Append(builder,type.Collation??string.Empty);
        Append(builder,type.SourceMaximumLength?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??string.Empty);
        Append(builder,type.SourcePrecision?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??string.Empty);
        Append(builder,type.SourceScale?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??string.Empty);
        if(type.XmlSchemaCollectionName is not null){Append(builder,"XmlSchemaCollection");Append(builder,type.XmlSchemaCollectionSchema??string.Empty);Append(builder,type.XmlSchemaCollectionName);Append(builder,type.IsXmlDocument.ToString());}
        if(type.ResultSqlTypeName is not null||type.ResultMaximumLength is not null){Append(builder,"ResultSqlType");Append(builder,type.ResultSqlTypeName??string.Empty);Append(builder,type.ResultMaximumLength?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??string.Empty);}
    }

    private static void AppendKey(StringBuilder builder,UniqueKeyCatalog key) {
        Append(builder,key.Name);
        foreach(var column in key.Columns) {
            Append(builder,column.Name);
            Append(builder,column.IsDescending.ToString());
        }
    }

    private static void AppendRelationalAlgebra(
        StringBuilder builder,
        RelationalAlgebraNode operation) {
        Append(builder,operation.Operator.ToString());
        Append(builder,operation.RelationName??string.Empty);
        foreach(var input in operation.Inputs) {
            AppendRelationalAlgebra(builder,input);
        }
    }

    private static void Append(StringBuilder builder,string value) {
        builder.Append(value.Length);
        builder.Append(':');
        builder.Append(value);
        builder.Append(';');
    }

    private static void Validate(DatabaseCatalog catalog) {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalog.Name);
        var schemaNames=catalog.Schemas.Select(static schema=>schema.Name).ToHashSet(StringComparer.Ordinal);
        if(schemaNames.Count!=catalog.Schemas.Count) {
            throw new ArgumentException("The catalog contains duplicate schema names.",nameof(catalog));
        }
        foreach(var schema in catalog.Schemas) {
            ArgumentException.ThrowIfNullOrWhiteSpace(schema.Name);
            var relationNames=schema.Tables.Select(static table=>table.Name)
                .Concat(schema.Views.Select(static view=>view.Name))
                .Concat(schema.Routines.Select(static routine=>routine.Name))
                .ToHashSet(StringComparer.Ordinal);
            if(relationNames.Count!=schema.Tables.Count+schema.Views.Count+schema.Routines.Count) {
                throw new ArgumentException($"Schema '{schema.Name}' has duplicate relation names.",nameof(catalog));
            }
            foreach(var table in schema.Tables) {
                ArgumentException.ThrowIfNullOrWhiteSpace(table.Name);
                if(table.Columns.Count==0) {
                    throw new ArgumentException($"Table '{schema.Name}.{table.Name}' has no columns.",nameof(catalog));
                }
                var names = table.Columns.Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
                if(names.Count!=table.Columns.Count) {
                    throw new ArgumentException($"Table '{schema.Name}.{table.Name}' has duplicate columns.",nameof(catalog));
                }
                if(table.PrimaryKey is not null&&table.PrimaryKey.Columns.Any(column=>!names.Contains(column.Name))) {
                    throw new ArgumentException($"Table '{schema.Name}.{table.Name}' has an invalid primary key.",nameof(catalog));
                }
                foreach(var key in table.UniqueKeys) {
                    if(key.Columns.Count==0||key.Columns.Any(column=>!names.Contains(column.Name))) {
                        throw new ArgumentException($"Table '{schema.Name}.{table.Name}' has an invalid unique key '{key.Name}'.",nameof(catalog));
                    }
                }
                var indexNames=table.UniqueKeys.Select(static key=>key.Name).ToHashSet(StringComparer.Ordinal);
                if(table.PrimaryKey is{} primary){indexNames.Add(primary.Name);}
                foreach(var index in table.SecondaryIndexes){
                    if(string.IsNullOrWhiteSpace(index.Name)||!indexNames.Add(index.Name)||!table.Columns.Any(column=>column.Name==index.Column&&!column.IsSynthetic)){
                        throw new ArgumentException($"Table '{schema.Name}.{table.Name}' has an invalid secondary index '{index.Name}'.",nameof(catalog));
                    }
                }
                foreach(var foreignKey in table.ForeignKeys) {
                    if(foreignKey.Columns.Count==0
                        ||foreignKey.Columns.Any(column=>!names.Contains(column.Column))) {
                        throw new ArgumentException($"Table '{schema.Name}.{table.Name}' has an invalid foreign key '{foreignKey.Name}'.",nameof(catalog));
                    }
                    var referencedTable=catalog.Schemas
                        .SingleOrDefault(value=>value.Name==foreignKey.ReferencedSchema)?
                        .Tables.SingleOrDefault(value=>value.Name==foreignKey.ReferencedTable);
                    if(referencedTable is null
                        ||foreignKey.Columns.Any(column=>!referencedTable.Columns.Any(value=>value.Name==column.ReferencedColumn))) {
                        throw new ArgumentException($"Table '{schema.Name}.{table.Name}' has an unresolved foreign key '{foreignKey.Name}'.",nameof(catalog));
                    }
                }
                if(table.CheckConstraints.Any(static constraint=>string.IsNullOrWhiteSpace(constraint.Name)
                    ||string.IsNullOrWhiteSpace(constraint.Definition))) {
                    throw new ArgumentException($"Table '{schema.Name}.{table.Name}' has an invalid check constraint.",nameof(catalog));
                }
                if(table.Triggers.Any(static trigger=>string.IsNullOrWhiteSpace(trigger.Name))) {
                    throw new ArgumentException($"Table '{schema.Name}.{table.Name}' has an invalid trigger.",nameof(catalog));
                }
            }
            foreach(var view in schema.Views) {
                ArgumentException.ThrowIfNullOrWhiteSpace(view.Name);
                if(view.Columns.Count==0) {
                    throw new ArgumentException($"View '{schema.Name}.{view.Name}' has no columns.",nameof(catalog));
                }
                var names=view.Columns.Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
                if(names.Count!=view.Columns.Count) {
                    throw new ArgumentException($"View '{schema.Name}.{view.Name}' has duplicate columns.",nameof(catalog));
                }
                if(view.UniqueKey is not null
                    &&(view.UniqueKey.Columns.Count==0||view.UniqueKey.Columns.Any(column=>!names.Contains(column.Name)))) {
                    throw new ArgumentException($"View '{schema.Name}.{view.Name}' has an invalid unique key.",nameof(catalog));
                }
            }
            foreach(var routine in schema.Routines) {
                ArgumentException.ThrowIfNullOrWhiteSpace(routine.Name);
                if(routine.Kind==RoutineKind.TableFunction&&routine.ResultColumns.Count==0) {
                    throw new ArgumentException($"Table function '{schema.Name}.{routine.Name}' has no result columns.",nameof(catalog));
                }
                var names=routine.ResultColumns.Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
                if(names.Count!=routine.ResultColumns.Count) {
                    throw new ArgumentException($"Routine '{schema.Name}.{routine.Name}' has duplicate result columns.",nameof(catalog));
                }
            }
        }
    }

    private static StringBuilder Header() => new("#nullable enable\n#pragma warning disable CS8981\n");
    private static string Escape(string value)=>value.Replace("\\","\\\\",StringComparison.Ordinal).Replace("\"","\\\"",StringComparison.Ordinal);
    private static string Literal(string?value){if(value is null){return "null";}return $"\"{Escape(value)}\"";}
    private static string FileName(string identifier)=>identifier.TrimStart('@');
    /// <summary>識別子と SQL の名前が違うときだけの [SqlName]。同じなら空。</summary>
    internal static string SqlNameAttribute(string identifier,string sqlName)=>FileName(identifier)==sqlName?"":$"[global::Seamless.Database.SqlName({Literal(sqlName)})]";
    internal static IReadOnlyDictionary<string,string> RoutineParameterNames(RoutineCatalog routine,bool hasReceiver=false){
        var names=new CSharpIdentifierScope();
        if(hasReceiver||routine.Kind!=RoutineKind.StoredProcedure){names.Reserve("q");}
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var parameter in routine.Parameters.OrderBy(static value=>value.Ordinal)){
            result.Add(parameter.Name,names.Get(parameter.Name.TrimStart('@'),parameter.Name));
        }
        return result;
    }
    private static string TypeName(DatabaseType type) {
        var name=type.RuntimeType is null
            ?type.Kind switch {
            DatabaseTypeKind.Boolean=>"bool",
            DatabaseTypeKind.Byte=>"byte",
            DatabaseTypeKind.Int16=>"short",
            DatabaseTypeKind.Int32=>"int",
            DatabaseTypeKind.Int64=>"long",
            DatabaseTypeKind.Decimal=>"decimal",
            DatabaseTypeKind.Single=>"float",
            DatabaseTypeKind.Double=>"double",
            DatabaseTypeKind.String or DatabaseTypeKind.Xml=>"string",
            DatabaseTypeKind.Binary=>"byte[]",
            DatabaseTypeKind.Guid=>"global::System.Guid",
            DatabaseTypeKind.Date=>"global::System.DateOnly",
            DatabaseTypeKind.Time=>"global::System.TimeOnly",
            DatabaseTypeKind.DateTime=>"global::System.DateTime",
            DatabaseTypeKind.DateTimeOffset=>"global::System.DateTimeOffset",
            DatabaseTypeKind.Object=>"object",
                _=>throw new ArgumentOutOfRangeException(nameof(type)),
            }
            :RuntimeTypeName(type.RuntimeType);
        return type.IsNullable?$"{name}?":name;
    }

    private sealed record ColumnName(ColumnCatalog Source,string Name);
    private sealed record TableName(TableCatalog Source,string Name,string TypeName,IReadOnlyList<ColumnName> Columns);
    private sealed record ViewName(ViewCatalog Source,string Name,string TypeName,IReadOnlyList<ColumnName> Columns);
    private sealed record RoutineName(RoutineCatalog Source,string Name,string TypeName,IReadOnlyList<ColumnName> Columns,string Schema){
        internal string? ReaderBody{get;set;}
        internal string? ReaderDiagnostic{get;set;}
        internal bool OwnerRestore{get;set;}
        internal bool? InlineTableFunctionSchemaBinding{get;set;}
        internal bool NativeTableFunction{get;set;}
        internal bool HasMultiStatementTableBody{get;set;}
    }
    private sealed record SchemaName(
        SchemaCatalog Source,
        string Name,
        IReadOnlyList<TableName> Tables,
        IReadOnlyList<ViewName> Views,
        IReadOnlyList<RoutineName> Routines);
}
