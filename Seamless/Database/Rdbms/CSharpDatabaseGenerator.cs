using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Rdbms;

public static partial class CSharpDatabaseGenerator {
    private const string SqlServerFunctions="global::Seamless.Database.SqlServer.Functions.";
    private const string SqlStatementSession=SqlServerFunctions+"SqlSession.ForCurrentStatement()";
    // SQL の文が始まった時刻。1つの文の中では、何度読んでも同じ値になる。
    private const string SqlGetDate=SqlServerFunctions+"DateAndTimeFunctions.GetDate("+SqlStatementSession+")";
    public static GeneratedDatabase Generate(DatabaseCatalog catalog,bool preserveSqlRows=false,bool executableViews=false)=>Generate(catalog,preserveSqlRows,executableViews,false);
    public static GeneratedDatabase Generate(DatabaseCatalog catalog,bool preserveSqlRows,bool executableViews,bool runtimeSql)=>Generate(catalog,preserveSqlRows,executableViews,runtimeSql,false);
    public static GeneratedDatabase Generate(DatabaseCatalog catalog,bool preserveSqlRows,bool executableViews,bool runtimeSql,bool collectible)=>
        Generate(catalog,preserveSqlRows,executableViews,runtimeSql,collectible,null);

    /// <summary>
    /// 取り込み用に生成する。ビューは <paramref name="views"/> の訳で C# のビューにし、訳せないビューは取り込まずに
    /// <see cref="GeneratedDatabase.Compatibility"/> へ回避策つきで入れる。
    /// </summary>
    public static GeneratedDatabase Generate(DatabaseCatalog catalog,ViewImportOptions views){
        ArgumentNullException.ThrowIfNull(views);
        return Generate(catalog,false,false,false,false,views);
    }

    internal static GeneratedDatabase GenerateManagedImport(DatabaseCatalog catalog,ViewImportOptions views)=>
        CombineImportedSource(Generate(catalog,false,false,false,false,views,managedImport:true));

    internal static GeneratedDatabase GenerateGatewayAuthorTables(DatabaseCatalog catalog,IReadOnlySet<(string Schema,string Table)> fullRowTables,
        IReadOnlySet<(string Schema,string Table)> relations)=>Generate(catalog,true,true,false,true,null,fullRowTables,relations);

    private static GeneratedDatabase Generate(DatabaseCatalog catalog,bool preserveSqlRows,bool executableViews,bool runtimeSql,bool collectible,ViewImportOptions? viewImport,
        IReadOnlySet<(string Schema,string Table)>? fullRowTables=null,IReadOnlySet<(string Schema,string Table)>? relations=null,bool managedImport=false) {
        ArgumentNullException.ThrowIfNull(catalog);
        var originalCatalog=catalog;
        if(executableViews&&viewImport is null&&catalog.DefaultCollation is not null&&
            catalog.Schemas.Any(schema=>schema.Views.Count>0)){
            viewImport=new(IViewTranslator.For(catalog)){PreserveDuplicateRows=preserveSqlRows};
        }
        var translator=viewImport?.Translator??(collectible&&executableViews?IViewTranslator.For(catalog):null);
        if(preserveSqlRows||viewImport?.PreserveDuplicateRows==true){catalog=CreateImportCatalog(catalog,fullRowTables);}
        Validate(catalog);
        var databaseName = CSharpIdentifier.Normalize(catalog.Name);
        if(preserveSqlRows){databaseName+="_"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(catalog.Name)))[..8];}
        if(runtimeSql){databaseName=FileName(databaseName)+"_RuntimeSqlV1";}
        var typeNamespace=runtimeSql?"Seamless.Generated."+FileName(databaseName):databaseName;
        var xmlSchemas=CreateXmlSchemaSource(catalog,typeNamespace);
        if(viewImport is not null){catalog=MatchHistoryTextColumns(UseTypedSqlServerColumns(catalog,typeNamespace,managedImport,xmlSchemas.Names));}
        var schemas = CreateNames(catalog,databaseName);
        var fingerprint = CreateFingerprint(originalCatalog);
        if(preserveSqlRows||executableViews){fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|"+preserveSqlRows+"|"+executableViews)));}
        if(runtimeSql){fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|RuntimeSqlV1")));}
        if(collectible){fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|CollectibleV1")));}
        // [生成物の形] 行を Tables と [Key] で宣言する形(旧方式の Keys と Records の二重書きは廃止)。前の形の生成物を同じ指紋で使わない。
        var declarationVersion="|DeclaredTablesV8|OrderedPrimaryKeyAndMoneyV1|TypedForeignKeysV1";
        if(managedImport){declarationVersion+="|ManagedClrViewResultsV2|DeriveSecondaryIndexesV1|DeriveConventionalPrimaryKeysV1|ComputeByGetterV1|TypedSmallMoneyV1|DeriveScalarTypesV2|InlineUnreferencedScalarBodiesV1|DiagramTableRulesV1|FixedDecimalV1";}
        if(catalog.Schemas.Any(schema=>schema.Tables.Any(static table=>table.TemporalPeriod is not null))){
            declarationVersion+="|TypedTemporalPeriodV1";
        }
        if(schemas.Any(schema=>schema.Routines.Any(routine=>routine.Source.Kind!=RoutineKind.StoredProcedure))){
            declarationVersion+="|NamespaceExtensionsV1|TypedRoutineRulesV8|SingletonFunctionV1|QualifiedFunctionImportsV1";
        }
        var editableRules=viewImport is not null;
        var authoredTriggersEnabled=editableRules||collectible&&executableViews;
        if(schemas.SelectMany(static schema=>schema.Tables).Any(static table=>table.Columns.Any(column=>SqlServerImportedDefaults.CanApply(column.Source)))){
            declarationVersion+=editableRules?"|ImportedDefaultRulesV4":"|ImportedDefaultInsertV2";
        }
        if(editableRules){declarationVersion+="|ImportedCheckRulesV7|ImportedAfterInsertRulesV2|CalculatedGettersV6|TypedSqlServerValuesV1|TypedTableRulesV7|ProcedureDeclarationsV1";}
        if(schemas.Any(schema=>schema.Routines.Any(routine=>routine.Source.Kind==RoutineKind.StoredProcedure))){
            declarationVersion+="|ResultSetRowCountV1";
        }
        if(authoredTriggersEnabled){declarationVersion+="|TypedTriggerBindingsV1";}
        if(xmlSchemas.Source is not null){declarationVersion+="|CSharpXmlSchemasV1";}
        if(schemas.SelectMany(static schema=>schema.Routines).Any(static routine=>routine.Columns.Any(column=>column.Source.Type.SqlTypeName=="numeric"))){
            declarationVersion+="|ImportedNumericResultV1";
        }
        if(originalCatalog.DefaultCollation is not null){declarationVersion+="|ExplicitCollationV1";}
        if(originalCatalog.ImportedSqlMemoryOptions is not null){declarationVersion+="|SqlMemoryOptions";}
        if(originalCatalog.ImportedSqlSequences is not null){declarationVersion+="|SqlSequences";}
        if(originalCatalog.ImportedSqlFullText is not null){declarationVersion+="|SqlFullText";}
        if(originalCatalog.ImportedSqlAliases is not null){declarationVersion+="|SqlAliases";}
        if(originalCatalog.ImportedSqlDatabaseTriggers is not null){declarationVersion+="|SqlDatabaseTriggers";}
        if(originalCatalog.ImportedSqlSecurityPolicies is not null){declarationVersion+="|SqlSecurityPolicies";}
        if(originalCatalog.ImportedSqlDatabaseSecurity is not null){declarationVersion+="|SqlDatabaseSecurity";}
        if(originalCatalog.ImportedSqlColumnEncryption is not null){declarationVersion+="|SqlColumnEncryption";}
        if(originalCatalog.Schemas.SelectMany(static schema=>schema.Tables).Any(static table=>table.AdditionalIndexes?.Any(static index=>
            index.Definition is{Kind:SqlAdditionalIndexKind.Clustered or SqlAdditionalIndexKind.Nonclustered,Keys.Length:>0})==true)){
            declarationVersion+="|OrderedIndexDeclarationsV2";
        }
        if(originalCatalog.Schemas.Any(schema=>schema.Tables.Any(table=>table.AdditionalIndexes?.Any(CanDeclareIndex)==true))){
            declarationVersion+="|TypedIndexRulesV1";
        }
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
        if(translator is not null){
            TranslateReaderRoutines(translator,catalog,schemas,typeNamespace,GeneratedDatabase.ContainerClassName);
            if(viewImport is not null&&catalog.DefaultCollation is{} collation){
                TranslateStaticScalars(translator,catalog,schemas,typeNamespace,GeneratedDatabase.ContainerClassName,collation);
                var staticBodies=schemas.SelectMany(schema=>schema.Routines.Select(routine=>routine.StaticScalar is{} scalar
                    ?$"{schema.Name}.{scalar.Name}|{scalar.Body}":null)).OfType<string>().ToArray();
                if(staticBodies.Length>0){fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|StaticScalarsV1|"+string.Join("\n",staticBodies))));}
            }
            var bodies=Bodies();
            if(bodies.Length>0){fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|ReaderScalarV1|"+string.Join("\n",bodies))));}
        }
        string[] Bodies()=>schemas.SelectMany(static schema=>schema.Routines).Where(static routine=>routine.ReaderBody is not null)
            .Select(static routine=>routine.Source.SchemaName+"."+routine.Source.Name+"|"+routine.ReaderBody).ToArray();
        var views=viewImport is null?null:TranslateViews(catalog,schemas,typeNamespace,$"global::{typeNamespace}.{GeneratedDatabase.ContainerClassName}",viewImport,managedImport);
        if(views is not null&&translator is not null){
            // ビューを読む関数は、ビューの後に変換する。その関数を使うビューがあるので、増えなくなるまでくり返す。
            var known=Bodies();
            while(true){
                TranslateReaderRoutines(translator,catalog,schemas,typeNamespace,GeneratedDatabase.ContainerClassName,RoutineViewRelations(schemas,typeNamespace,views.Views,managedImport));
                var added=Bodies().Except(known).ToArray();
                if(added.Length==0){break;}
                known=[..known,..added];
                fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|ViewReaderRoutinesV1|"+string.Join("\n",added))));
                views=TranslateViews(catalog,schemas,typeNamespace,$"global::{typeNamespace}.{GeneratedDatabase.ContainerClassName}",viewImport!,managedImport);
            }
        }
        if(views is not null){
            fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|ViewTranslation:"+viewImport!.Translator.Version)));
        }
        GeneratedSourceFile? procedureFile=null;
        var sqlSignatures=new List<string>();
        var compatibility=new List<CompatibilityIssue>(originalCatalog.ImportIssues);
        var omittedProcedures=new HashSet<(string Schema,string Name)>();
        Dictionary<(string Schema,string Name),GeneratedRoutineBinding> procedures=[];
        if(translator is not null){
            procedures=TranslateProcedures(translator,catalog,schemas,typeNamespace,GeneratedDatabase.ContainerClassName,
                views?.Views??[],sqlSignatures,omittedProcedures,compatibility,managedImport,out procedureFile);
            if(omittedProcedures.Count>0){
                fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|OmitRestoreOnlyProceduresV1")));
            }
        }
        if(procedureFile is not null){
            fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint+"|ImportedProceduresV1|"+procedureFile.Content)));
        }
        var routines=new List<GeneratedRoutineBinding>();
        var sourceCatalog=managedImport?originalCatalog with{
            ImportedSqlDatabaseSecurity=null,ImportedSqlDatabaseTriggers=null,ImportedSqlFullText=null,
            ImportedSqlAliases=AliasesRequiredByManagedImport(originalCatalog)
        }:originalCatalog;
        var files = new List<GeneratedSourceFile>();
        if(procedureFile is not null){files.Add(procedureFile);}
        var decimalFormats=schemas.SelectMany(schema=>schema.Tables).SelectMany(table=>table.Columns).Select(column=>column.Source.Type)
            .Where(type=>type.DecimalFormatType is not null).Select(type=>(Precision:type.Precision!.Value,Scale:type.Scale!.Value)).Distinct().Order().ToArray();
        if(decimalFormats.Length>0){
            var source=Header();
            source.AppendLine($"namespace {typeNamespace}.DecimalFormats;");
            foreach(var (precision,scale) in decimalFormats){
                source.AppendLine(FormattableString.Invariant($"public readonly struct {DecimalFormatName(precision,scale)}:global::Seamless.Database.SqlServer.Types.IFixedDecimalFormat{{"));
                source.AppendLine(FormattableString.Invariant($"    public static byte Precision=>{precision};"));
                source.AppendLine(FormattableString.Invariant($"    public static byte Scale=>{scale};"));
                source.AppendLine("}");
            }
            files.Add(new("DecimalFormats.cs",source.ToString()));
        }
        // [宣言の形] 表は Tables.<スキーマ> に [Key] 付きで書き、キーの型とコンテナの表のプロパティは DB の生成器が作る。
        var tableTextRules=Seamless.Database.SqlTranslation.TextRuleSource.For(typeNamespace,catalog.DefaultCollation);
        // ビューを取り込む場合は、変換できた定義から型付きC#を生成する。
        // 指定が無ければ、取り込んだ時点の写しを表として出す(SQL Server へ直接問い合わせる実行用のビューは、行の型だけ Views.<スキーマ> に出す)。
        // 関数・手続きの結果の行は Functions・Procedures に出す。
        foreach(var schema in schemas) {
            foreach(var table in schema.Tables) {
                var getters=editableRules?ComputedGetters(table,schemas,typeNamespace):null;
                if(getters is not null){
                    foreach(var column in table.Columns.Where(column=>column.Source.ComputedDefinition is not null&&!getters.ContainsKey(column))){
                        compatibility.Add(new(CompatibilityObjectKind.Column,schema.Source.Name,table.Source.Name,column.Source.Name,
                            "COMPUTED_GETTER_NOT_TRANSLATED","計算式を C# の getter に変換できません。",[]));
                    }
                }
                var checks=editableRules?EditableChecks(table,tableTextRules):new Dictionary<string,string>(StringComparer.Ordinal);
                var triggers=EditableInsertTriggers(catalog,schemas,schema,table,typeNamespace,editableRules,tableTextRules);
                var authoredTriggers=new Dictionary<string,AuthoredSqlTrigger>(StringComparer.Ordinal);
                if(authoredTriggersEnabled){
                    var body=CreateAuthoredTriggerSource(catalog,typeNamespace,schema,table,triggers,authoredTriggers,fullRowTables);
                    if(body is not null){
                        files.Add(new($"TableRules/{FileName(schema.Name)}/{FileName(table.Name)}.Triggers.cs",body));
                    }
                }
                files.Add(new(
                    $"Tables/{FileName(schema.Name)}/{FileName(table.Name)}.cs",
                    CreateTableSource(typeNamespace,schema,table,editableRules,checks,triggers,authoredTriggers,getters,schemas,managedImport)));
                if(checks.Count>0||triggers.Count>0||table.Columns.Any(static column=>SqlServerImportedDefaults.CanApply(column.Source))){
                    var source=editableRules?CreateEditableRules(typeNamespace,GeneratedDatabase.ContainerClassName,schema,table,checks,triggers):CreateImportedDefaultsSource(typeNamespace,schema,table);
                    files.Add(new($"TableRules/{FileName(schema.Name)}/{FileName(table.Name)}.cs",source));
                }
            }
            foreach(var routine in schema.Routines.Where(routine=>routine.Source.ResultColumns.Count>0&&
                !omittedProcedures.Contains((schema.Source.Name,routine.Source.Name)))) {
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
                GeneratedRelationKind.Table))).ToArray();
        if(views is not null){
            if(views.Source is not null){files.Add(views.Source);}
            compatibility.AddRange(views.Issues);
        }else{
            foreach(var schema in schemas){
                foreach(var view in schema.Views){
                    compatibility.Add(new(CompatibilityObjectKind.View,schema.Source.Name,view.Source.Name,null,"VIEW_TRANSLATION_UNAVAILABLE",
                        "ビューを C# に変換するための SQL 方言または照合順序の情報がありません。",[]));
                }
            }
        }
        if(managedImport){InlineUnreferencedScalarBodies(schemas,typeNamespace,files);}
        files.Insert(0,new($"{FileName(databaseName)}.cs",CreateDatabaseSource(databaseName,typeNamespace,managedImport?null:fingerprint,
            schemas,executableViews,catalog.Name,routines,runtimeSql,collectible,sourceCatalog,procedures,omittedProcedures,editableRules,sqlSignatures,managedImport)));
        if(xmlSchemas.Source is{} xmlSource){files.Add(xmlSource);}
        if(sqlSignatures.Count>0){
            var builder=Header();
            builder.AppendLine($"namespace {typeNamespace};");
            builder.AppendLine($"public sealed partial class {GeneratedDatabase.ContainerClassName}{{");
            builder.AppendLine($"    internal static readonly global::Seamless.Database.SqlRoutineSignature[] {SqlRoutineSignatures.Field}=[{string.Join(",",sqlSignatures)}];");
            builder.AppendLine("}");
            files.Add(new("Queries/SourceDefinitions.cs",builder.ToString()));

        }
        if(views is not null||collectible&&executableViews){
            compatibility.AddRange(RoutineIssues(routines));
            compatibility.AddRange(TableRuleIssues(originalCatalog));
            if(managedImport){compatibility.AddRange(KeyIssues(catalog));}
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
                if(managedImport){
                    compatibility.Add(new(CompatibilityObjectKind.Constraint,"",originalCatalog.Name,null,"SQL_DATABASE_SECURITY",
                        "SQL Server の DB ユーザー・ロール・権限は、SeamlessDB のアクセス権には適用されないため、取り込み対象外です。",[]));
                }else{
                    if(security.Complete){
                        compatibility.Add(new(CompatibilityObjectKind.Constraint,"",originalCatalog.Name,null,"SQL_DATABASE_SECURITY",
                            "SQL Server の DB ユーザー・ロール・権限の定義を保持します。SeamlessDB のアクセス権には適用されません。",[]));
                    }
                    compatibility.AddRange(SqlServerSchemaScript.DatabaseSecurity(security).Issues);
                }
            }
            foreach(var trigger in originalCatalog.ImportedSqlDatabaseTriggers??[]){
                var description=managedImport
                    ?"SeamlessDB のスキーマ公開では SQL Server の DDL イベントが発生しないため、取り込み対象外です。"
                    :trigger.Program is not null
                    ?"SQL Server への書き戻し用に型付き定義を保持します。SeamlessDB のスキーマ公開では SQL Server の DDL イベントが発生しないため、実行しません。"
                    :trigger.Definition is null?"SQL Server から DDL トリガーの本文を取得できない。"
                    :"DDL トリガーを型付き C# 定義へ変換できません。";
                compatibility.Add(new(CompatibilityObjectKind.Trigger,"",trigger.Name,null,"SQL_DATABASE_TRIGGER",description,[]));
            }
            compatibility.AddRange(XmlSchemaIssues(catalog));
            if(originalCatalog.ImportedSqlFullText is{} fullText){
                if(managedImport){
                    foreach(var textCatalog in fullText.Catalogs){
                        compatibility.Add(new(CompatibilityObjectKind.Constraint,"",textCatalog.Name,null,"SQL_FULLTEXT_CATALOG",
                            "SeamlessDB は SQL Server の全文カタログを使用しないため、取り込み対象外です。",[]));
                    }
                }
                foreach(var index in fullText.Indexes){
                    compatibility.Add(new(CompatibilityObjectKind.Constraint,index.Schema,index.Table,null,"SQL_FULLTEXT_INDEX",
                        managedImport
                            ?"SeamlessDB 内での全文索引を使った検索は未対応のため、この索引は取り込み対象外です。"
                            :"全文索引の定義を保存します。SeamlessDB 内での全文検索は未対応です。",[]));
                }
            }
        }
        // DB の既定の照合順序を読めないときは、列の比べ方だけを書く。符号の順の照合順序を渡すと、DB の既定の比べ方は書かれない。
        var textCollation=catalog.DefaultCollation is{} defaultCollation&&!IsReadable(defaultCollation)?"Latin1_General_BIN2":catalog.DefaultCollation;
        if(Seamless.Database.SqlTranslation.TextRuleSource.Create(typeNamespace,textCollation,files.Select(static file=>file.Content)) is{} textRules){files.Add(new("TextRules.cs",Header()+textRules));}
        for(var index=0;index<files.Count;index++){
            var file=files[index];
            files[index]=file with{Content=FormatGeneratedSource(file.Content)};
        }
        return new(catalog.Name,FileName(databaseName),fingerprint,files.AsReadOnly(),tables){Routines=routines.AsReadOnly(),RootNamespace=runtimeSql?typeNamespace:null,IsCollectible=collectible,Compatibility=compatibility.AsReadOnly(),Views=views?.Views??[]};

        static bool IsReadable(string collation){
            try{SqlCollation.Get(collation);return true;}
            catch(SqlFunctionException){return false;}
        }
    }

    /// <summary>
    /// 取り込んだ DB の行の変更で、SQL Server と違う動きになる外部キーと一意の指定。
    /// 外部キーの条件は、実行時に検査できるかの判定(DatabaseContainer.CanCheck)と同じにする。
    /// </summary>
    // SSMS の図の表。図のための決まった採番と一意の指定は、生成しない。
    private static bool IsDiagramTable(string schema,string table)=>schema=="dbo"&&table=="sysdiagrams";
    private static bool IsDiagramKey(UniqueKeyCatalog key)=>key.Name=="UK_principal_name"&&key.Columns.SequenceEqual([new("principal_id",false),new("name",false)]);
    private static IEnumerable<CompatibilityIssue> KeyIssues(DatabaseCatalog catalog){
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                foreach(var key in table.ForeignKeys.Where(static key=>!key.IsDisabled)){
                    var target=$"{table.Name} から {key.ReferencedSchema}.{key.ReferencedTable} への外部キー {key.Name}";
                    var parent=catalog.Schemas.Where(item=>item.Name==key.ReferencedSchema).SelectMany(static item=>item.Tables).SingleOrDefault(item=>item.Name==key.ReferencedTable);
                    if(parent?.PrimaryKey is not{} primary||!primary.Columns.Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal).SetEquals(key.Columns.Select(static pair=>pair.ReferencedColumn))){
                        yield return new(CompatibilityObjectKind.Constraint,schema.Name,key.Name,null,"SQL_FOREIGN_KEY_WRITE_PATH",
                            target+" は、主キーではない列を指しています。定義は保持しますが、行の変更での検査は未対応です。",[]);
                        continue;
                    }
                    if(key.Columns.Any(pair=>TypeName(table.Columns.Single(column=>column.Name==pair.Column).Type with{IsNullable=false})!=
                        TypeName(parent.Columns.Single(column=>column.Name==pair.ReferencedColumn).Type with{IsNullable=false}))){
                        yield return new(CompatibilityObjectKind.Constraint,schema.Name,key.Name,null,"SQL_FOREIGN_KEY_WRITE_PATH",
                            target+" は、参照元と参照先の C# の型が違います。定義は保持しますが、行の変更での検査は未対応です。",[]);
                        continue;
                    }
                    if(key.DeleteAction!="NO_ACTION"||key.UpdateAction!="NO_ACTION"){
                        yield return new(CompatibilityObjectKind.Constraint,schema.Name,key.Name,null,"SQL_FOREIGN_KEY_ACTION",
                            target+" の連鎖動作は行いません。参照している行が残る削除とキーの変更は、エラーにして取り消します。",[]);
                    }
                }
                foreach(var key in table.UniqueKeys){
                    yield return IsDiagramTable(schema.Name,table.Name)&&IsDiagramKey(key)
                        ?new(CompatibilityObjectKind.Constraint,schema.Name,key.Name,null,"SQL_DIAGRAM_TABLE",$"{table.Name} は SSMS の図のための表です。一意の指定 {key.Name} は移しません。",[])
                        :Unique(key.Name);
                }
                foreach(var index in table.AdditionalIndexes??[]){if(index.Definition?.IsUnique==true){yield return Unique(index.Name);}}

                CompatibilityIssue Unique(string name)=>new(CompatibilityObjectKind.Constraint,schema.Name,name,null,"SQL_UNIQUE_WRITE_PATH",
                    $"{table.Name} の一意の指定 {name} は定義を保持します。行の変更で重複を断る検査は未対応です。",[]);
            }
        }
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
                                $"既定値 {column.DefaultConstraintName??column.Name} は 元と同じ製品の DB へは書き戻せます。SeamlessDB の C# 挿入で列を省略したときの適用は未対応です。",[]);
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
                                $"{table.Name} の CHECK は 元と同じ製品の DB へは書き戻せます。SeamlessDB の C# 挿入・更新での検証は未対応です。",[]);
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
        schemaScope.Reserve(GeneratedDatabase.ContainerClassName);
        var typeScope = new CSharpIdentifierScope();
        typeScope.Reserve(SqlColumnDeclarations.Field);
        var reservedSchemas=new CSharpIdentifierScope();
        reservedSchemas.Reserve(databaseName);
        reservedSchemas.Reserve(GeneratedDatabase.ContainerClassName);
        foreach(var schema in catalog.Schemas.OrderBy(static value=>value.Name,StringComparer.Ordinal)){
            typeScope.Reserve(reservedSchemas.Get(schema.Name));
        }
        var schemas = new List<SchemaName>(catalog.Schemas.Count);
        foreach(var schema in catalog.Schemas.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
            var schemaName = schemaScope.Get(schema.Name);
            var relationScope = new CSharpIdentifierScope();
            relationScope.Reserve(schemaName);
            relationScope.Reserve(SqlColumnDeclarations.Field);
            if(schema.Tables.Any(static table=>table.TemporalPeriod is not null)){
                relationScope.Reserve(SqlTableDeclarations.TemporalPeriodName);
            }
            var tables = new List<TableName>(schema.Tables.Count);
            foreach(var table in schema.Tables.OrderBy(static value=>value.Name,StringComparer.Ordinal)) {
                var tableName=relationScope.Get(table.Name);
                var typeName=typeScope.Get(table.Name,$"{schema.Name}.{table.Name}");
                var columnScope = new CSharpIdentifierScope();
                columnScope.Reserve(tableName);
                ReserveDeclaredMembers(columnScope);
                if(table.TemporalPeriod is not null){columnScope.Reserve(SqlTableDeclarations.TemporalPeriodName);}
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
                foreach(var member in SqlTranslation.ViewWriter.RowMembers){columnScope.Reserve(member);}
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

    private static SqlAliasCatalog? AliasesRequiredByManagedImport(DatabaseCatalog catalog){
        if(catalog.ImportedSqlAliases is not{} aliases){return null;}
        var tableTypes=aliases.TableTypes??[];
        var referencedTypes=tableTypes.SelectMany(static type=>type.Shape?.Columns??[])
            .Where(static column=>column.TypeSchema is not null)
            .Select(static column=>(Schema:column.TypeSchema!,Name:column.TypeName))
            .Concat((catalog.ImportedSqlSequences??[]).Select(static sequence=>sequence.Options).OfType<SqlSequenceOptions>()
                .Where(static options=>options.TypeSchema is not null)
                .Select(static options=>(Schema:options.TypeSchema!,Name:options.TypeName)))
            .ToHashSet();
        var types=aliases.Types.Where(type=>referencedTypes.Contains((type.Schema,type.Name))).ToArray();
        return types.Length==0&&tableTypes.Length==0?null:aliases with{Types=types,Columns=[]};
    }

    private static string CreateDatabaseSource(
        string databaseName,string typeNamespace,
        string? fingerprint,
        IReadOnlyList<SchemaName> schemas,bool executableViews,string sourceDatabaseName,List<GeneratedRoutineBinding> routines,bool runtimeSql,bool collectible,DatabaseCatalog originalCatalog,
        IReadOnlyDictionary<(string Schema,string Name),GeneratedRoutineBinding> importedProcedures,
        IReadOnlySet<(string Schema,string Name)> omittedProcedures,
        bool declareTableProperties,List<string> sqlSignatures,bool managedImport) {
        var builder = Header();
        builder.AppendLine($"namespace {typeNamespace} {{");
        builder.AppendLine();
        // partial にする：Manager の内蔵のコンパイルが、同じ印のクラスに自分の部分を足す(取り込んだ DB を Manager の DB にする)。
        if(collectible){builder.AppendLine("internal static partial class DatabaseGenerator{public const bool Collectible=true;}");}
        else{builder.AppendLine("internal static partial class DatabaseGenerator;");}
        builder.AppendLine();
        if(runtimeSql){
            builder.AppendLine($"public sealed partial class {GeneratedDatabase.ContainerClassName}:global::Seamless.Database.Query.RuntimeSqlDatabaseContainer {{");
            builder.AppendLine($"    public {GeneratedDatabase.ContainerClassName}(global::Seamless.Database.DatabaseContainerOptions? options=null):base(options??(global::Seamless.Database.DatabaseContainerOptions.InMemory with{{}}),{Literal(fingerprint)}) {{");
            builder.AppendLine("        try {");
        }else{
            builder.AppendLine($"public sealed partial class {GeneratedDatabase.ContainerClassName}:global::Seamless.Database.DatabaseContainer {{");
            builder.AppendLine($"    public {GeneratedDatabase.ContainerClassName}(global::Seamless.Database.DatabaseContainerOptions? options=null):base(options) {{");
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
        if(fingerprint is not null){builder.AppendLine($"    public const string GeneratedSchemaFingerprint=\"{fingerprint}\";");}
        if(originalCatalog.ImportedSqlAliases is{} aliases){
            builder.AppendLine($"    internal static readonly global::Seamless.Database.Rdbms.SqlAliasCatalog SqlAliases={AliasDeclaration(aliases)};");
        }
        if(originalCatalog.ImportedSqlSequences is{} sequences){
            builder.AppendLine("    internal static readonly global::Seamless.Database.Rdbms.SqlSequenceDefinition[] SqlSequences=[");
            foreach(var sequence in sequences){builder.AppendLine("        "+SequenceDeclaration(sequence)+",");}
            builder.AppendLine("    ];");
        }
        if(originalCatalog.ImportedSqlSecurityPolicies is{} policies){
            builder.AppendLine("    internal static readonly global::Seamless.Database.Rdbms.SqlSecurityPolicy[] SqlSecurityPolicies=[");
            foreach(var policy in policies){builder.AppendLine("        "+SecurityPolicyDeclaration(policy)+",");}
            builder.AppendLine("    ];");
        }
        if(originalCatalog.ImportedSqlDatabaseSecurity is{} security){
            builder.AppendLine($"    internal static readonly global::Seamless.Database.Rdbms.SqlDatabaseSecurity SqlDatabaseSecurity={DatabaseSecurityDeclaration(security)};");
        }
        if(originalCatalog.ImportedSqlMemoryOptions is{} memoryOptions){
            builder.AppendLine($"    internal static readonly global::Seamless.Database.Rdbms.SqlMemoryOptimizedDatabase SqlMemoryOptions=new({Literal(memoryOptions.FileGroup)},{(memoryOptions.ElevateToSnapshot?"true":"false")});");
        }
        if(originalCatalog.ImportedSqlDatabaseTriggers is{} triggers){
            builder.AppendLine("    internal static readonly global::Seamless.Database.Rdbms.SqlDatabaseTriggerDefinition[] SqlDatabaseTriggers=[");
            foreach(var trigger in triggers){builder.AppendLine("        "+DatabaseTriggerDeclaration(trigger)+",");}
            builder.AppendLine("    ];");
        }
        if(originalCatalog.ImportedSqlFullText is{} fullText){
            builder.AppendLine("    internal static readonly global::Seamless.Database.Rdbms.SqlFullTextCatalog SqlFullText=");
            builder.AppendLine(FullTextDeclaration(fullText)+";");
        }
        if(originalCatalog.ImportedSqlColumnEncryption is{} encryption){
            builder.AppendLine($"    internal static readonly global::Seamless.Database.Rdbms.SqlColumnEncryptionCatalog SqlColumnEncryption={ColumnEncryptionDeclaration(encryption)};");
        }
        foreach(var schema in schemas) {
            builder.AppendLine($"    public global::{typeNamespace}.Schemas.{schema.Name} {schema.Name} {{ get; }}");
        }
        builder.AppendLine("}");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine($"namespace {typeNamespace}.Schemas {{");
        foreach(var schema in schemas) {
            // 表の入口を定義に表示し、保存領域への接続は部分プロパティの実装に任せる。
            // [スキーマ/名前] スキーマ名は型名から決まる。SQL の名前が識別子と違うときだけ SqlName で持つ。
            if(schema.Source.Name!=schema.Name.TrimStart('@')){builder.AppendLine($"    [global::Seamless.Database.SqlName(\"{Escape(schema.Source.Name)}\")]");}
            builder.AppendLine($"    public sealed partial class {schema.Name}(global::Seamless.Database.DatabaseContainer database):global::Seamless.Database.DatabaseSchema(database) {{");
            if(declareTableProperties){
                foreach(var table in schema.Tables){
                    var key=$"global::{typeNamespace}.Keys.{schema.Name}.{table.Name}";
                    var row=$"global::{typeNamespace}.Tables.{schema.Name}.{table.Name}";
                    if(SqlNameAttribute(table.Name,table.Source.Name) is{Length:>0} name){builder.AppendLine("        "+name);}
                    builder.AppendLine($"        public partial global::Seamless.Database.Table<{key},{row}> {table.Name}{{get;}}");
                }
            }
            foreach(var routine in schema.Routines.Where(static routine=>routine.Source.Kind==RoutineKind.StoredProcedure)) {
                if(omittedProcedures.Contains((schema.Source.Name,routine.Source.Name))){continue;}
                if(importedProcedures.TryGetValue((schema.Source.Name,routine.Source.Name),out var imported)){
                    routines.Add(imported);
                    continue;
                }
                var start=builder.Length;
                AppendRoutineSource(builder,typeNamespace,routine,sqlSignatures,managedImport);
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
            if(functionSchemas.SelectMany(static schema=>schema.Routines).Any(static routine=>
                routine.Source.Kind!=RoutineKind.StoredProcedure&&!UsesOnlyQualifiedCalls(routine.StaticScalar?.Body??routine.ReaderBody))){
                builder.AppendLine("    using global::System.Linq;");
                builder.AppendLine("    using global::Seamless.Linq;");
            }
            foreach(var schema in functionSchemas){
                builder.AppendLine($"    public static partial class {schema.Name} {{");
                builder.AppendLine($"        extension(global::{typeNamespace}.{schema.Name}.IReader q) {{");
                foreach(var routine in schema.Routines.Where(static routine=>routine.Source.Kind!=RoutineKind.StoredProcedure)){
                    var start=builder.Length;
                    AppendRoutineSource(builder,typeNamespace,routine,sqlSignatures,managedImport);
                    routines.Add(new(sourceDatabaseName,schema.Source.Name,routine.Source.Name,routine.Source.Kind,
                        $"{FileName(typeNamespace)}.Extensions.{FileName(schema.Name)}",FileName(routine.Name),
                        $"{FileName(databaseName)}.cs",builder.ToString(start,builder.Length-start),routine.ReaderBody is null&&!HasRoutineImplementation(routine.Source)){
                        RequiresReader=routine.ReaderBody is not null,
                        OwnerRestore=routine.OwnerRestore,
                        CompilationDiagnostic=routine.ReaderDiagnostic??routine.Source.CompilationDiagnostic
                    });
                }
                builder.AppendLine("        }");
                foreach(var routine in schema.Routines){
                    if(routine.StaticScalar is not{DeclareSeparately:true} scalar){continue;}
                    var parameters=RoutineParameterNames(routine.Source);
                    var declaration=string.Join(",",routine.Source.Parameters.OrderBy(static parameter=>parameter.Ordinal)
                        .Select(parameter=>$"{TypeName(parameter.Type)} {parameters[parameter.Name]}"));
                    AppendFunctionMethod(builder,$"        internal static {TypeName(routine.Source.ReturnType!)} {scalar.Name}({declaration})",scalar.Body,[]);
                }
                builder.AppendLine("    }");
            }
            builder.AppendLine("}");
        }
        return builder.ToString();
    }

    // 行の型の生成器が作るメンバー。列の名前と重なると宣言のエラー(SDB003)になるので、列の名前を付け替える。
    private static void ReserveDeclaredMembers(CSharpIdentifierScope scope){
        foreach(var name in new[]{"Key","_Key","_C","_S","C","S","Create","__NormalizeScalars","__ReadColumns","Strategy","Equals","GetHashCode",SqlTableDeclarations.Name,
            SqlTableDeclarations.IdentityName,SqlTableDeclarations.ForeignKeyName,SqlTableDeclarations.PrimaryKeyName,SqlTableDeclarations.UniqueKeysName,
            SqlTableDeclarations.IndexesName,
            SqlTableDeclarations.DefaultsName,SqlTableDeclarations.ChecksName,SqlTableDeclarations.AfterTriggersName,SqlTableDeclarations.TriggersName,
            SqlColumnDeclarations.Field}){scope.Reserve(name);}
    }

    private static string RoutineRowNamespace(RoutineName routine)=>routine.Source.Kind==RoutineKind.StoredProcedure?"Procedures":"Functions";
    private static string RoutineRowQualifier(RoutineName routine)=>routine.Source.Kind==RoutineKind.TableFunction
        ?"Functions."+routine.Schema:RoutineRowNamespace(routine);

    /// <summary>外部キーの名前が、宣言から自動で決まる名前と違うか。違えば宣言に Name= を書く。</summary>
    private static bool NeedsForeignKeyName(TableName table,ForeignKeyCatalog key,IReadOnlyList<SchemaName> schemas){
        var automaticName=DatabaseNames.ForeignKeyName(table.Source.Name,key.ReferencedTable,key.Columns.Select(pair=>pair.Column));
        var conventionalName=key.Columns.Count==1&&key.Name=="FK_"+table.Source.Name+"_"+key.ReferencedTable
            &&!schemas.SelectMany(static item=>item.Tables).Any(otherTable=>otherTable.Source.ForeignKeys.Any(other=>
                !ReferenceEquals(other,key)&&(other.Name==automaticName||DatabaseNames.ForeignKeyName(otherTable.Source.Name,
                    other.ReferencedTable,other.Columns.Select(static pair=>pair.Column))==automaticName)));
        return key.Name!=automaticName&&!conventionalName||table.Source.ForeignKeys.Count(other=>
            other.ReferencedSchema==key.ReferencedSchema&&other.ReferencedTable==key.ReferencedTable)>1;
    }

    private static string CreateTableSource(string databaseName,SchemaName schema,TableName table,bool editableDefaults,
        IReadOnlyDictionary<string,string> checks,IReadOnlyDictionary<string,string> triggers,IReadOnlyDictionary<string,AuthoredSqlTrigger> authoredTriggers,
        IReadOnlyDictionary<ColumnName,string>? getters,IReadOnlyList<SchemaName> schemas,bool managedImport){
        var declaredForeignKeys=new HashSet<ForeignKeyCatalog>();
        var foreignKeyDeclarations=new Dictionary<string,List<string>>(StringComparer.Ordinal);
        if(editableDefaults){
            foreach(var key in table.Source.ForeignKeys){
                if(key is not{DeleteAction:"NO_ACTION",UpdateAction:"NO_ACTION",IsDisabled:false,IsNotTrusted:false,IsSystemNamed:false}){continue;}
                var parentSchema=schemas.SingleOrDefault(item=>item.Source.Name==key.ReferencedSchema);
                var parent=parentSchema?.Tables.SingleOrDefault(item=>item.Source.Name==key.ReferencedTable);
                if(parent?.Source.PrimaryKey is not{} primaryKey||parentSchema is null||
                    !primaryKey.Columns.Select(column=>column.Name).SequenceEqual(key.Columns.Select(pair=>pair.ReferencedColumn))){continue;}
                var keyColumns=primaryKey.Columns.Select(column=>column.Name).ToHashSet(StringComparer.Ordinal);
                if(!parent.Columns.Where(column=>keyColumns.Contains(column.Source.Name)).Select(column=>column.Source.Name)
                    .SequenceEqual(primaryKey.Columns.Select(column=>column.Name))){continue;}
                var pairs=key.Columns.Select(pair=>(Child:table.Columns.Single(column=>column.Source.Name==pair.Column),
                    Parent:parent.Columns.Single(column=>column.Source.Name==pair.ReferencedColumn))).ToArray();
                if(pairs.Any(pair=>pair.Child.Source.IsSynthetic||pair.Parent.Source.IsSynthetic||
                    pair.Child.Source.Type.Kind is DatabaseTypeKind.String or DatabaseTypeKind.Xml or DatabaseTypeKind.Binary||
                    TypeName(pair.Child.Source.Type with{IsNullable=false})!=TypeName(pair.Parent.Source.Type with{IsNullable=false}))){continue;}
                var parentType=$"global::{databaseName}.Tables.{parentSchema.Name}.{parent.Name}";
                var arguments=new List<string>();
                var needsName=NeedsForeignKeyName(table,key,schemas);
                // [外部キー/参照名] 省略時の参照名が、列や逆向きの外部キーの参照名と重なるときは、自己参照と同じ形の名前を書く。
                var self=ReferenceEquals(parent,table);
                var parentNameIsTaken=table.Columns.Any(column=>column.Name==(needsName?key.Name:parent.Name))||
                    !needsName&&parent.Source.ForeignKeys.Any(other=>other.ReferencedSchema==schema.Source.Name&&
                        other.ReferencedTable==table.Source.Name&&!NeedsForeignKeyName(parent,other,schemas));
                var childrenNameIsTaken=parent.Columns.Any(column=>column.Name==(needsName?key.Name:table.Name));
                foreach(var (child,referenced) in pairs){
                    if(!foreignKeyDeclarations.TryGetValue(child.Name,out var attributes)){attributes=[];foreignKeyDeclarations.Add(child.Name,attributes);}
                    arguments.Clear();
                    if(pairs.Length>1){arguments.Add($"nameof({parentType}.{referenced.Name})");}
                    if(needsName){arguments.Add($"Name={Literal(key.Name)}");}
                    if(child==pairs[0].Child){
                        var role=child.Name.TrimStart('@');
                        if(self||parentNameIsTaken){arguments.Add("Parent="+Literal("Parent_"+role));}
                        if(self||childrenNameIsTaken){arguments.Add("Children="+Literal("Children_"+role));}
                    }
                    var suffix=arguments.Count==0?string.Empty:$"({string.Join(",",arguments)})";
                    attributes.Add($"[global::Seamless.Database.ForeignKey<{parentType}>{suffix}]");
                }
                declaredForeignKeys.Add(key);
            }
        }
        var features=PreservedTableFeatures(table.Source,editableDefaults,checks,triggers,authoredTriggers);
        var otherForeignKeys=table.Source.ForeignKeys.Where(key=>!declaredForeignKeys.Contains(key)).Select(key=>{
            var parentSchema=schemas.Single(item=>item.Source.Name==key.ReferencedSchema);
            return (Key:key,Schema:parentSchema,Table:parentSchema.Tables.Single(item=>item.Source.Name==key.ReferencedTable));
        }).ToArray();
        var primaryRule=table.Source.PrimaryKey is{} primaryKeyRule&&!CanDerivePrimaryKey(schema.Source,table.Source,primaryKeyRule,managedImport)&&
            !primaryKeyRule.Columns.Any(part=>table.Columns.Any(column=>column.Source.Name==part.Name&&column.Source.IsSynthetic))?primaryKeyRule:null;
        return CreateDeclaredTableSource(databaseName,schema,table.Name,table.Source.Name,table.Columns,
            table.Source.PrimaryKey is null?[]:TableKeyColumns(table),features,table.Source,getters,foreignKeyDeclarations,editableDefaults,otherForeignKeys,primaryRule,
            checks.Keys.ToHashSet(StringComparer.Ordinal),triggers.Keys.Where(name=>!authoredTriggers.ContainsKey(name)).ToHashSet(StringComparer.Ordinal),
            managedImport,authoredTriggers);
    }

    private static bool IsExactDecimal(DatabaseType type)=>type is{RuntimeType:null,SqlTypeName:"decimal" or "numeric",Precision:not null};
    // 計算列の宣言の型が、SQL Server の決まりで式から決まる型と同じか。桁の宣言が無い小数は、式から決まる。
    private static bool DeclaresFormulaType(ColumnCatalog column,SqlServerConstraintExpression formula,Func<string,SqlTypeDescriptor?> columnType)=>
        SqlComputedTypes.Of(formula,columnType) is{} type&&(IsExactDecimal(column.Type)
            ?type.Name=="decimal"&&SqlTypeRules.Shape(type)==(column.Type.Precision!.Value,column.Type.Scale??0)
            :type.Name==(column.Type.SqlTypeName=="numeric"?"decimal":column.Type.SqlTypeName));
    private static Dictionary<ColumnName,string> ComputedGetters(TableName table,IReadOnlyList<SchemaName> schemas,string typeNamespace){
        const string functions="global::Seamless.Database.SqlServer.Functions.";
        var getters=new Dictionary<ColumnName,string>();
        foreach(var column in table.Columns){
            if(column.Source.ComputedDefinition is not{} sql
                ||table.Source.PrimaryKey?.Columns.Any(key=>key.Name==column.Source.Name)==true
                ||(column.Source.ComputedExpression??SqlServerConstraintExpression.ParseComputed(sql)) is not{} formula){continue;}
            // 元の式の途中で削られる小数の桁は、C# でも同じ桁に丸める。桁を削らない製品の列は、宣言の桁が式の桁と違うので、丸めない。
            var follows=DeclaresFormulaType(column.Source,formula,ColumnType);
            var rounds=Parts(formula).Any(part=>SqlComputedTypes.Rounds(part,ColumnType));
            if(rounds&&!follows&&!(column.Source.Type.Scale>=SqlComputedTypes.ExactScale(formula,ColumnType))){continue;}
            if(IsNumeric(column.Source.Type)&&Render(formula,TypeName(column.Source.Type with{IsNullable=false}),0,rounds&&follows) is{} expression){
                getters.Add(column,formula.Operation==SqlConstraintOperation.HierarchyLevel?expression:$"checked({expression})");
            }else if(column.Source.Type is {Kind:DatabaseTypeKind.String,RuntimeType:null}&&RenderText(formula) is{} text){
                getters.Add(column,text);
            }else if((column.Source.Type.RuntimeType==typeof(SqlServer.Types.Bit)||column.Source.Type is{Kind:DatabaseTypeKind.Boolean,RuntimeType:null})
                &&RenderBit(formula,column.Source.Type.RuntimeType is null) is{} bit){
                getters.Add(column,bit);
            }else if(column.Source.Type is {Kind:DatabaseTypeKind.DateTime,SqlTypeName:"datetime2",IsNullable:true}
                &&formula is {Operation:SqlConstraintOperation.TryConvertDateTime2,
                    Left:{Operation:SqlConstraintOperation.JsonValue} json,Right:{Operation:SqlConstraintOperation.Int32,Integer:126},Integer:{} scale}
                &&RenderJson(json) is{} scalar){
                getters.Add(column,$"{functions}ConversionFunctions.TryIsoDateTime2({scalar},{scale})");
            }
        }
        return getters;

        SqlTypeDescriptor? ColumnType(string name)=>table.Columns.FirstOrDefault(item=>item.Source.Name==name)?.Source.Type is{} type?NativeTypeSource.Describe(type,""):null;
        static IEnumerable<SqlServerConstraintExpression> Parts(SqlServerConstraintExpression expression)=>
            new[]{expression.Left,expression.Right}.OfType<SqlServerConstraintExpression>().SelectMany(Parts).Append(expression);
        bool MayBeNull(SqlServerConstraintExpression expression)=>expression.Operation!=SqlConstraintOperation.ReplaceNull&&(expression.Operation==SqlConstraintOperation.Column
            ?table.Columns.First(item=>item.Source.Name==expression.Column).Source.Type.IsNullable
            :new[]{expression.Left,expression.Right}.OfType<SqlServerConstraintExpression>().Any(MayBeNull));
        static bool IsNumeric(DatabaseType type)=>type.RuntimeType is null&&type.Kind is
            DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal;

        string? RenderText(SqlServerConstraintExpression expression){
            if(expression.Operation is SqlConstraintOperation.JsonValue or SqlConstraintOperation.JsonQuery){return RenderJson(expression);}
            if(expression is {Operation:SqlConstraintOperation.Concat,Arguments:{} arguments}){
                var values=new List<string>();
                var combinedWidth=0;
                var unlimited=false;
                foreach(var argument in arguments){
                    if(argument is {Operation:SqlConstraintOperation.String,Unicode:true,Literal:{} literal}){
                        combinedWidth+=literal.Length;
                        values.Add(Literal(literal));
                    }else if(argument is {Operation:SqlConstraintOperation.Column,Column:{} columnName}
                        &&table.Columns.FirstOrDefault(item=>item.Source.Name==columnName) is
                            {Source:{ComputedDefinition:null,Type:{Kind:DatabaseTypeKind.String,RuntimeType:null,SqlTypeName:"nvarchar" or "nchar"} type}} textColumn){
                        unlimited|=type.MaximumLength is null;
                        combinedWidth+=type.MaximumLength??0;
                        values.Add("this."+textColumn.Name);
                    }else{return null;}
                }
                return unlimited||combinedWidth<=4000?$"{functions}StringFunctions.Concat({string.Join(",",values)})":null;
            }
            if(expression is not {Operation:SqlConstraintOperation.ReplaceNull,
                Left:{Operation:SqlConstraintOperation.Add,Left:{Operation:SqlConstraintOperation.String,Unicode:var unicode,Literal:{} prefix},Right:{} right},
                Right:{Operation:SqlConstraintOperation.String,Unicode:var fallbackUnicode,Literal:{} fallback}}
                ||unicode!=fallbackUnicode){return null;}
            string converted;
            int width;
            if(unicode&&right is {Operation:SqlConstraintOperation.ConvertNVarChar,Integer:>=1 and <=4000 and var length,
                Left:{Operation:SqlConstraintOperation.Column,Column:{} column}}&&IntegerColumn(column) is{} input){
                width=length;
                converted=$"{functions}ConversionFunctions.IntegerToUnicodeString(this.{input.Name},{width})";
            }else if(!unicode&&prefix.All(char.IsAscii)&&fallback.All(char.IsAscii)&&right is {Operation:SqlConstraintOperation.ScalarFunction,
                FunctionSchema:{} sqlSchema,FunctionName:{} sqlName,Arguments:[{Operation:SqlConstraintOperation.Column,Column:{} argument}]}
                &&IntegerColumn(argument) is{} scalarInput){
                var schema=schemas.SingleOrDefault(item=>item.Source.Name==sqlSchema);
                var routine=schema?.Routines.SingleOrDefault(item=>item.Source.Name==sqlName&&item.StaticScalar is not null);
                if(schema is null||routine?.StaticScalar is not{} scalar||routine.Source.ReturnType is not
                    {Kind:DatabaseTypeKind.String,RuntimeType:null,SqlTypeName:"varchar",MaximumLength:>0 and var resultWidth}
                    ||routine.Source.Parameters is not [{Type:{} parameter}]||parameter.Kind!=scalarInput.Source.Type.Kind){return null;}
                width=resultWidth;
                converted=$"global::{typeNamespace}.Extensions.{schema.Name}.{scalar.Name}(this.{scalarInput.Name})";
            }else{return null;}
            if(prefix.Length+width>(unicode?4000:8000)||fallback.Length>prefix.Length+width){return null;}
            return $"{functions}SqlArithmetic.Concat({Literal(prefix)},{converted})??{Literal(fallback)}";

            ColumnName? IntegerColumn(string name)=>table.Columns.FirstOrDefault(item=>item.Source.Name==name&&item.Source is
                {ComputedDefinition:null,Type:{RuntimeType:null,Kind:DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64}});
        }

        string? RenderJson(SqlServerConstraintExpression expression){
            if(expression.Arguments is not [{Operation:SqlConstraintOperation.Column,Column:{} input},
                    {Operation:SqlConstraintOperation.String,Unicode:true,Literal:{} path}]
                ||!SqlServerConstraintExpression.TryJsonPropertyPath(path,out var property)
                ||table.Columns.FirstOrDefault(item=>item.Source.Name==input) is not
                    {Source:{ComputedDefinition:null,Type:{Kind:DatabaseTypeKind.String,RuntimeType:null}}} column){return null;}
            var method=expression.Operation==SqlConstraintOperation.JsonValue?"ValueProperty":"QueryProperty";
            return $"{functions}JsonFunctions.{method}(this.{column.Name},{Literal(property)})";
        }

        string? RenderBit(SqlServerConstraintExpression expression,bool plain){
            if(expression is not {Operation:SqlConstraintOperation.Conditional,
                    Left:{Operation:SqlConstraintOperation.IsNull,Left:{Operation:SqlConstraintOperation.Column,Column:{} name}},
                    Right:{Operation:SqlConstraintOperation.ConvertBit,Left:{Operation:SqlConstraintOperation.Int32,Integer:0}},
                    Alternative:{Operation:SqlConstraintOperation.ConvertBit,Left:{Operation:SqlConstraintOperation.Int32,Integer:1}}}
                ||table.Columns.FirstOrDefault(item=>item.Source.Name==name) is not
                    {Source:{ComputedDefinition:null,Type:{IsNullable:true}}} input){return null;}
            if(plain){return $"this.{input.Name} is not null";}
            const string bit="global::Seamless.Database.SqlServer.Types.Bit.";
            return $"this.{input.Name} is null?{bit}Zero:{bit}One";
        }

        // level は、括弧を付けずに書ける演算子の強さ(0 は ??、1 は + と -、2 は *、3 は値)。
        string? Render(SqlServerConstraintExpression expression,string resultType,int level,bool fits){
            if(expression is { Operation:SqlConstraintOperation.HierarchyLevel,Column:{} hierarchy }){
                var input=table.Columns.FirstOrDefault(item=>item.Source.Name==hierarchy);
                if(input?.Source.Type is not{} type||type.RuntimeType!=typeof(Microsoft.SqlServer.Types.SqlHierarchyId)){return null;}
                return $"global::Seamless.Database.SqlServer.Functions.SqlHierarchyFunctions.GetLevel(this.{input.Name})";
            }
            if(expression is { Operation:SqlConstraintOperation.Column,Column:{} name }){
                var input=table.Columns.FirstOrDefault(item=>item.Source.Name==name);
                return input?.Source is { ComputedDefinition:null } source&&IsNumeric(source.Type)?"this."+input.Name:null;
            }
            if(expression is { Operation:SqlConstraintOperation.Int32,Integer:{} value }){
                return value.ToString(CultureInfo.InvariantCulture);
            }
            if(expression is {Operation:SqlConstraintOperation.Number}&&expression.TryExactDecimal(out var number)){
                return number.ToString(CultureInfo.InvariantCulture)+"m";
            }
            if(expression is {Operation:SqlConstraintOperation.ReplaceNull,Left:{} nullableInput,Right:{} replacement}&&
               replacement.TryExactDecimal(out var filler)&&Render(nullableInput,resultType,3,fits) is{} nullable){
                var kept=fits&&SqlComputedTypes.Rounds(expression,ColumnType)
                    ?decimal.Round(filler,SqlTypeRules.Shape(SqlComputedTypes.Of(expression,ColumnType)!).Scale,MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)+"m":null;
                if((kept??Render(replacement,resultType,3,fits)) is not{} fallback){return null;}
                return Enclose($"({resultType}?){nullable}??({resultType}){fallback}",0);
            }
            var (symbol,strength)=expression.Operation switch{
                SqlConstraintOperation.Add=>("+",1),
                SqlConstraintOperation.Subtract=>("-",1),
                SqlConstraintOperation.Multiply=>("*",2),
                _=>("",0)
            };
            if(strength==0||expression.Left is not{} left||expression.Right is not{} right
                ||Render(left,resultType,strength,fits) is not{} a||Render(right,resultType,strength+1,fits) is not{} b){return null;}
            if(SqlComputedTypes.Narrow(expression,ColumnType) is{} narrow){return $"({narrow}{(MayBeNull(expression)?"?":"")})({a}{symbol}{b})";}
            if(!fits||!SqlComputedTypes.Rounds(expression,ColumnType)){return Enclose($"{a}{symbol}{b}",strength);}
            var (precision,scale)=SqlTypeRules.Shape(SqlComputedTypes.Of(expression,ColumnType)!);
            return $"{functions}SqlArithmetic.Fit({a}{symbol}{b},{precision},{scale}){(MayBeNull(expression)?"":"!.Value")}";

            string Enclose(string code,int own)=>own<level?$"({code})":code;
        }
    }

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
            var qualified=$"{scope}.{table.Name}.{method}";
            bindings.Add(trigger.Name,new(qualified,program.Events,program.NotForReplication));
        }
        if(bindings.Count==0){return null;}
        builder.AppendLine("}");
        return builder.ToString();
    }

    private static Dictionary<string,string> EditableChecks(TableName table,Seamless.Database.SqlTranslation.TextRuleSource rules){
        var checks=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var check in table.Source.CheckConstraints){
            if(check.IsDisabled||check.IsNotTrusted||table.Name.TrimStart('@')=="Check"||check.Name=="Check"||
                CSharpIdentifier.Normalize(check.Name).TrimStart('@')!=check.Name){continue;}
            if((check.Expression??SqlServerConstraintExpression.Parse(check.Definition,check:true)) is not{} expression){continue;}
            // 時計を2回以上読む式は、読むたびに時刻が変わるので C# の1つの式にしない。
            if(CheckClockUses(expression)<=1&&EditablePredicate(table,expression,unknown:true,rules) is{} predicate){checks.Add(check.Name,predicate);}
        }
        return checks;
    }

    private static int CheckClockUses(SqlServerConstraintExpression expression){
        if(SqlServerImportedTableChecks.UsesClock(expression)){return 1;}
        return (expression.Left is{} left?CheckClockUses(left):0)+(expression.Right is{} right?CheckClockUses(right):0);
    }

    /// <summary>
    /// SQL の条件を、普通の C# の条件にする。SQL の比較は、NULL があると「不明」になる。
    /// 検査は不明なら通り(unknown=true)、トリガーの条件は不明なら選ばない(unknown=false)。
    /// 条件に NOT は無いので、比較ごとに NULL の列を先に確かめれば、全体の答えも SQL と同じになる。
    /// </summary>
    private static string? EditablePredicate(TableName table,SqlServerConstraintExpression candidate,bool unknown,Seamless.Database.SqlTranslation.TextRuleSource rules){
        const int orLevel=1;
        const int andLevel=2;
        const int valueLevel=3;
        // Guards は先に NULL を確かめる列。どれかが NULL なら、条件の答えは unknown になる。
        return Predicate(candidate) is{} result?Write(result).Code:null;

        (string[] Guards,string? Body,int Level)? Predicate(SqlServerConstraintExpression expression){
            if(expression is{Operation:SqlConstraintOperation.IsNull or SqlConstraintOperation.IsNotNull,
                Left:{Operation:SqlConstraintOperation.Column,Column:{} name}}){
                if(table.Columns.FirstOrDefault(column=>column.Source.Name==name) is not{} column||
                    !column.Source.Type.IsNullable&&column.Source.Type is not{Kind:DatabaseTypeKind.String,RuntimeType:null}){return null;}
                var isNull=expression.Operation==SqlConstraintOperation.IsNull;
                var member="row."+column.Name;
                if(isNull==unknown){return ([member],null,valueLevel);}
                return ([],NullTest(member,isNull),valueLevel);
            }
            if(expression.Left is not{} left||expression.Right is not{} right){return null;}
            if(expression.Operation is SqlConstraintOperation.And or SqlConstraintOperation.Or){return Combine(expression);}
            if(SqlServerImportedTableChecks.UnicodeLikeCollation(expression,TextCollation) is{} likeCollation&&
                TextColumn(left) is{} likeText&&right.Literal is{} pattern){
                var match=$"global::Seamless.Database.SqlServer.Functions.SqlLike.IsUnicodeMatch({likeText.Optional},{Literal(pattern)},global::Seamless.Database.SqlServer.Functions.SqlCollation.Get({Literal(likeCollation.Name)}))";
                var expected=expression.Operation==SqlConstraintOperation.Like;
                // 結果の NULL は、検査では「偽でない」、トリガーでは「真でない」に入る。
                return ([],match+(unknown?"!=":"==")+(unknown!=expected?"true":"false"),valueLevel);
            }
            if(Symbol(expression.Operation) is not{} symbol){return null;}
            if(Operand(left) is{} numberLeft&&Operand(right) is{} numberRight){return Compare(numberLeft,symbol,numberRight);}
            if(SqlServerImportedTableChecks.IsDateComparison(left,right,DateColumnType)){return CompareDates(left,symbol,right);}
            if(SqlServerImportedTableChecks.ComparisonCollation(expression,TextCollation) is{} collation){return CompareText(left,symbol,right,collation);}
            return null;
        }

        // 同じ演算子の並びを平らにして、同じ列の NULL の確認を1つにまとめる。
        (string[] Guards,string? Body,int Level)? Combine(SqlServerConstraintExpression expression){
            var isOr=expression.Operation==SqlConstraintOperation.Or;
            var level=isOr?orLevel:andLevel;
            var parts=new List<(string[] Guards,string? Body,int Level)>();
            if(!Collect(expression)){return null;}
            var absorbing=isOr?"true":"false";
            if(parts.Any(part=>part.Guards.Length==0&&part.Body==absorbing)){return ([],absorbing,valueLevel);}
            var neutral=isOr?"false":"true";
            parts.RemoveAll(part=>part.Guards.Length==0&&part.Body==neutral);
            if(parts.Count==0){return ([],neutral,valueLevel);}
            var sameGuards=parts.All(part=>part.Guards.ToHashSet(StringComparer.Ordinal).SetEquals(parts[0].Guards));
            if(isOr!=unknown&&!sameGuards){
                return ([],string.Join(isOr?"||":"&&",parts.Select(part=>Enclose(Write(part),level))),parts.Count==1?Write(parts[0]).Level:level);
            }
            var guards=parts.SelectMany(static part=>part.Guards).Distinct(StringComparer.Ordinal).ToArray();
            if(isOr!=unknown&&parts.Any(static part=>part.Body is null)){return (guards,null,valueLevel);}
            var bodies=parts.Where(static part=>part.Body is not null).Select(static part=>(Code:part.Body!,part.Level)).ToArray();
            return bodies.Length switch{
                0=>(guards,null,valueLevel),
                1=>(guards,bodies[0].Code,bodies[0].Level),
                _=>(guards,string.Join(isOr?"||":"&&",bodies.Select(body=>Enclose(body,level))),level)
            };

            bool Collect(SqlServerConstraintExpression item){
                if(item.Operation==expression.Operation&&item is{Left:{} left,Right:{} right}){return Collect(left)&&Collect(right);}
                if(Predicate(item) is not{} part){return false;}
                parts.Add(part);
                return true;
            }
        }

        (string Code,int Level) Write((string[] Guards,string? Body,int Level) part){
            if(part.Guards.Length==0){return (part.Body!,part.Level);}
            var level=unknown?orLevel:andLevel;
            var tests=part.Guards.Select(guard=>NullTest(guard,isNull:unknown));
            if(part.Body is{} body){tests=tests.Append(Enclose((body,part.Level),level));}
            else if(part.Guards.Length==1){level=valueLevel;}
            return (string.Join(unknown?"||":"&&",tests),level);
        }

        static string Enclose((string Code,int Level) part,int level)=>part.Level<level?$"({part.Code})":part.Code;

        static string NullTest(string member,bool isNull)=>member+(isNull?"==null":"!=null");

        static string? Symbol(SqlConstraintOperation operation)=>operation switch{
            SqlConstraintOperation.Equal=>"==",SqlConstraintOperation.NotEqual=>"!=",
            SqlConstraintOperation.Less=>"<",SqlConstraintOperation.LessOrEqual=>"<=",
            SqlConstraintOperation.Greater=>">",SqlConstraintOperation.GreaterOrEqual=>">=",
            _=>null
        };

        (string[] Guards,string? Body,int Level) Unknown()=>([],unknown?"true":"false",valueLevel);

        // C# の比較は、NULL があると != だけが真、ほかは偽になる(両方 NULL の == は真、!= は偽)。答えが unknown と違う列だけ先に確かめる。
        (string[] Guards,string? Body,int Level) Compare((string Code,string? Nullable) left,string symbol,(string Code,string? Nullable) right){
            if(left.Code=="null"||right.Code=="null"){return Unknown();}
            var guards=new[]{left.Nullable,right.Nullable}.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            if(symbol=="!="){
                if(unknown&&guards.Length==1&&left.Code!=right.Code){guards=[];}
            }else if(!unknown){
                guards=symbol=="=="&&left.Nullable is not null&&right.Nullable is not null?guards[..1]:[];
            }
            return (guards,left.Code+symbol+right.Code,valueLevel);
        }

        (string Code,string? Nullable)? Operand(SqlServerConstraintExpression expression){
            if(expression.Operation==SqlConstraintOperation.Null){return ("null",null);}
            if(expression.Operation==SqlConstraintOperation.Column){
                var column=table.Columns.FirstOrDefault(column=>column.Source.Name==expression.Column);
                if(column?.Source.Type is not{} type){return null;}
                if(type.RuntimeType!=typeof(SqlServer.Types.SmallMoney)&&type.DecimalFormatType is null&&type is not{RuntimeType:null,Kind:
                    DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal}){return null;}
                return Member(column);
            }
            if(SqlServerImportedDefaults.TryInteger(expression,out var integer)){
                return (integer.ToString(CultureInfo.InvariantCulture)+(integer is <int.MinValue or >int.MaxValue?"L":""),null);
            }
            if(expression.TryExactDecimal(out var number)){return (number.ToString(CultureInfo.InvariantCulture)+"m",null);}
            return null;
        }

        static (string Code,string? Nullable) Member(ColumnName column)=>
            ("row."+column.Name,column.Source.Type.IsNullable?"row."+column.Name:null);

        (string[] Guards,string? Body,int Level)? CompareDates(SqlServerConstraintExpression left,string symbol,SqlServerConstraintExpression right){
            if(left.Operation!=SqlConstraintOperation.Column){
                (left,right)=(right,left);
                symbol=symbol switch{"<"=>">","<="=>">=",">"=>"<",">="=>"<=",_=>symbol};
            }
            var column=table.Columns.First(item=>item.Source.Name==left.Column);
            var value=Member(column);
            if(right.Operation==SqlConstraintOperation.Null){return Unknown();}
            if(right.Operation==SqlConstraintOperation.Column){
                return Compare(value,symbol,Member(table.Columns.First(item=>item.Source.Name==right.Column)));
            }
            if(SqlServerImportedTableChecks.TryReadDate(right,out var literal)){
                return right.Unicode?null:Compare(value,symbol,(FormattableString.Invariant($"new global::System.DateOnly({literal.Year},{literal.Month},{literal.Day})"),null));
            }
            // 時刻の列には、同じ文の GETDATE() や既定値の時刻が入る。後から時計を読むと答えが変わるので、文の時刻と比べる。
            var isTime=column.Source.Type.Kind!=DatabaseTypeKind.Date;
            var clock=isTime?SqlGetDate:"global::System.DateTime.Now";
            if(SqlServerImportedTableChecks.TryReadDateAdd(right,out var part,out var amount)){
                clock+=FormattableString.Invariant($".Add{part}s({amount})");
            }
            if(isTime){return Compare(value,symbol,(clock,null));}
            // 日付の列は、その日の午前0時として時刻と比べる。<= と > は、日付どうしで比べても同じ答えになる。
            if(symbol is "<=" or ">"){return Compare(value,symbol,($"global::System.DateOnly.FromDateTime({clock})",null));}
            var midnight=value.Code+(value.Nullable is null?"":".Value")+".ToDateTime(global::System.TimeOnly.MinValue)";
            return (value.Nullable is{} guard?[guard]:[],midnight+symbol+clock,valueLevel);
        }

        (string[] Guards,string? Body,int Level)? CompareText(SqlServerConstraintExpression left,string symbol,SqlServerConstraintExpression right,SqlCollation collation){
            if(left.Operation==SqlConstraintOperation.Null||right.Operation==SqlConstraintOperation.Null){return Unknown();}
            var guards=new List<string>();
            var type=rules.Of(collation.Name);
            if(Text(left,right) is not{} first||Text(right,left) is not{} second){return null;}
            return (guards.Distinct(StringComparer.Ordinal).ToArray(),rules.Compare(first,second,collation)+symbol+"0",valueLevel);

            string? Text(SqlServerConstraintExpression value,SqlServerConstraintExpression other){
                // 後ろの空白の違いを無視する比較では、定数の空白は書くときに取っておく。
                if(value is{Operation:SqlConstraintOperation.String,Literal:{} literal}){return Literal(collation.Significant(literal));}
                var upper=value.Operation==SqlConstraintOperation.Upper;
                if(TextColumn(upper?value.Left!:value) is not{} column){return null;}
                if(column.Nullable is{} guard){guards.Add(guard);}
                var code=column.Code;
                if(upper&&!UpperMakesNoDifference(collation,other)){
                    code+=".ToUpper("+(collation.IsBinary?$"global::System.Globalization.CultureInfo.GetCultureInfo({Literal(collation.CultureName)})":type+".Culture")+")";
                }
                return collation.IgnoresTrailingSpaces?code+".TrimEnd(' ')":code;
            }
        }

        // 大文字小文字を区別しない比較では、UPPER を付けてもほとんどの文字で答えが同じになる。
        // 答えが変わるのは ı(点の無い i)などで、比べる相手が下の英字を含むときだけ。SQL Server 2025 で全部の BMP の文字を調べた。
        static bool UpperMakesNoDifference(SqlCollation collation,SqlServerConstraintExpression other){
            if(collation.IsBinary||!collation.Options.HasFlag(CompareOptions.IgnoreCase)||other is not{Operation:SqlConstraintOperation.String,Literal:{} literal}){return false;}
            var letters="I";
            if(collation.Options.HasFlag(CompareOptions.IgnoreNonSpace)){letters="DEHILPRSW";}
            else if(collation.Name.Contains("_100_",StringComparison.Ordinal)){letters="IR";}
            else if(collation.Name.Contains("_140_",StringComparison.Ordinal)){letters="IS";}
            return literal.All(char.IsAscii)&&literal.ToUpperInvariant().IndexOfAny(letters.ToCharArray())<0;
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
        // Code は NULL を除いた後の値、Optional は NULL のままの値。
        (string Code,string? Nullable,string Optional)? TextColumn(SqlServerConstraintExpression expression){
            if(expression is not{Operation:SqlConstraintOperation.Column,Column:{} name}||table.Columns.FirstOrDefault(column=>column.Source.Name==name) is not{} column){return null;}
            var (code,nullable)=Member(column);
            return (code,nullable,code);
        }
    }

    private static Dictionary<string,string> EditableInsertTriggers(DatabaseCatalog catalog,IReadOnlyList<SchemaName> schemas,
        SchemaName schema,TableName table,string typeNamespace,bool enabled,Seamless.Database.SqlTranslation.TextRuleSource rules){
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
                if(EditablePredicate(table,condition,unknown:false,rules) is not{} predicate){continue;}
                filter=$"            var matching=global::System.Linq.Enumerable.Where(changes.Inserted,row=>{predicate});\n";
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

    [GeneratedRegex(@"\b(getdate|getutcdate|sysdatetime|sysutcdatetime|sysdatetimeoffset|current_timestamp)\b",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex ClockFunction{get;}

    private static string CreateEditableRules(string databaseName,string databaseType,SchemaName schema,TableName table,
        IReadOnlyDictionary<string,string> checks,IReadOnlyDictionary<string,string> triggers){
        var builder=Header();
        builder.AppendLine($"namespace {databaseName}.TableRules.{schema.Name};");
        builder.AppendLine($"internal static partial class {table.Name}{{");
        var defaults=table.Columns.Where(static column=>SqlServerImportedDefaults.CanApply(column.Source)).ToArray();
        var clocks=table.Columns.Count(static column=>column.Source.DefaultDefinition is{} definition&&ClockFunction.IsMatch(definition));
        if(defaults.Length>0){builder.AppendLine("    private static class Default{");}
        foreach(var column in defaults){
            var source=column.Source;
            var expression=source.DefaultExpression??SqlServerConstraintExpression.Parse(source.DefaultDefinition!,check:false)!;
            var value=expression.Operation switch{
                SqlConstraintOperation.Null=>"null",
                SqlConstraintOperation.NewId=>"global::System.Guid.NewGuid()",
                // ほかの時刻と比べることがある列は、同じ文の時刻をそろえる。
                SqlConstraintOperation.GetDate when SharesClock(source)=>SqlGetDate,
                SqlConstraintOperation.GetUtcDate or SqlConstraintOperation.SysDateTime or SqlConstraintOperation.SysUtcDateTime when SharesClock(source)
                    =>$"{SqlServerFunctions}DateAndTimeFunctions.{expression.Operation}({SqlStatementSession})",
                // GETDATE() は datetime の列、SYSDATETIME() は datetime2 の列だけがここへ来る。
                SqlConstraintOperation.GetDate or SqlConstraintOperation.SysDateTime=>"global::System.DateTime.Now",
                SqlConstraintOperation.GetUtcDate or SqlConstraintOperation.SysUtcDateTime=>"global::System.DateTime.UtcNow",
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

        // 時計を読む既定値がほかの列にもあるか、その列を検査が使う。DateTime.Now は読むたびに進むので、SQL なら通る行を検査が断ることがある。
        bool SharesClock(ColumnCatalog column)=>clocks>1||table.Source.CheckConstraints.Any(check=>check.Definition.Contains(column.Name.Replace("]","]]",StringComparison.Ordinal),StringComparison.OrdinalIgnoreCase));

        static string Number(DatabaseType type,SqlServerConstraintExpression expression){
            if(type.RuntimeType==typeof(global::Seamless.Database.SqlServer.Types.Bit)&&expression.TryExactDecimal(out var bit)){
                return bit==0?"global::Seamless.Database.SqlServer.Types.Bit.Zero":"global::Seamless.Database.SqlServer.Types.Bit.One";
            }
            if(type.Kind==DatabaseTypeKind.Decimal&&SqlServerImportedDefaults.TryDecimal(expression,type.SqlTypeName,type.Precision??-1,type.Scale??-1,out var amount)){
                if(expression.TryExactDecimal(out var literal)&&literal==amount){amount=literal;}
                var number=amount.ToString(CultureInfo.InvariantCulture)+"m";
                if(type.DecimalFormatType is not null){return $"new {TypeName(type with{IsNullable=false})}({number})";}
                return type.RuntimeType==typeof(SqlServer.Types.SmallMoney)
                    ?$"new global::Seamless.Database.SqlServer.Types.SmallMoney({number})":number;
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

    private static string CreateDeclaredTableSource(string databaseName,SchemaName schema,string name,string sqlName,IReadOnlyList<ColumnName> columns,IReadOnlyList<ColumnName> keys,string? tableFeatures,
        TableCatalog? table,IReadOnlyDictionary<ColumnName,string>? getters=null,IReadOnlyDictionary<string,List<string>>? foreignKeys=null,
        bool typedTableRules=false,IReadOnlyList<(ForeignKeyCatalog Key,SchemaName Schema,TableName Table)>? otherForeignKeys=null,PrimaryKeyCatalog? primaryRule=null,
        IReadOnlySet<string>? checkMethods=null,IReadOnlySet<string>? triggerMethods=null,bool managedImport=false,
        IReadOnlyDictionary<string,AuthoredSqlTrigger>? authoredTriggers=null){
        var builder=Header();
        var columnDefinitions=new StringBuilder();
        var keyPositions=keys.Select((column,index)=>(column,index)).ToDictionary(static item=>item.column,static item=>item.index);
        var indexes=table?.SecondaryIndexes??[];
        var orderedIndexes=table?.AdditionalIndexes?.Where(static index=>index.Definition is
            {Kind:SqlAdditionalIndexKind.Clustered or SqlAdditionalIndexKind.Nonclustered,Keys.Length:>0}).ToArray()??[];
        builder.AppendLine($"namespace {databaseName}.Tables.{schema.Name};");
        builder.AppendLine();
        // [名前] 表・列の SQL の名前は識別子。識別子と違うときだけ SqlName で持つ。
        if(SqlNameAttribute(name,sqlName) is{Length:>0} tableName){builder.AppendLine(tableName);}
        builder.AppendLine($"public partial struct {name} {{");
        foreach(var column in columns) {
            var isGetter=getters is not null&&column.Source.ComputedDefinition is not null;
            if(!isGetter&&keyPositions.TryGetValue(column,out var keyPosition)){
                var argument=keys.Count>1?$"({keyPosition.ToString(CultureInfo.InvariantCulture)})":"";
                builder.AppendLine($"    [global::Seamless.Database.Key{argument}]");
            }
            if(!isGetter&&foreignKeys?.TryGetValue(column.Name,out var references)==true){
                foreach(var reference in references){builder.AppendLine("    "+reference);}
            }
            if(SqlNameAttribute(column.Name,column.Source.Name) is{Length:>0} columnName){builder.AppendLine("    "+columnName);}
            // [索引/宣言] 副索引は列に [Index] で書く。名前が自動の名前(IX_表_列)と違うときだけ Name= で残す。
            foreach(var index in indexes.Where(index=>index.Column==column.Source.Name&&orderedIndexes.All(extra=>extra.Name!=index.Name))
                .OrderBy(static index=>index.Name,StringComparer.Ordinal)){
                var arguments=new List<string>();
                if(index.Name!="IX_"+sqlName+"_"+column.Source.Name){arguments.Add("Name="+Literal(index.Name));}
                if(column.Source.Type.Kind==DatabaseTypeKind.String){arguments.Add("UseColumnCollation=true");}
                builder.AppendLine("    [global::Seamless.Database.Index"+(arguments.Count==0?"":"("+string.Join(",",arguments)+")")+"]");
            }
            foreach(var index in orderedIndexes.OrderBy(static index=>index.Name,StringComparer.Ordinal)){
                var definition=index.Definition!;
                var order=Array.FindIndex(definition.Keys,key=>key.Name==column.Source.Name);
                if(order<0){continue;}
                var arguments=new List<string>{order.ToString(CultureInfo.InvariantCulture),"Name="+Literal(index.Name)};
                if(column.Source.Type.Kind==DatabaseTypeKind.String){arguments.Add("UseColumnCollation=true");}
                if(definition.IsUnique){arguments.Add("IsUnique=true");}
                if(definition.Keys[order].IsDescending){arguments.Add("IsDescending=true");}
                builder.AppendLine($"    [global::Seamless.Database.Index({string.Join(",",arguments)})]");
            }
            if(table is not null&&column.Source.Type is { Kind:DatabaseTypeKind.String,Collation:{} collation }){
                builder.AppendLine($"    [global::Seamless.Database.Collation({Literal(collation)})]");
            }
            if(column.Source.Type is{DeclaresLength:true} text){builder.AppendLine($"    [{MaxLength(text)}]");}
            if(isGetter){
                // 式から決まる桁と違う桁は、式だけでは戻せない。
                var formula=column.Source.ComputedExpression??SqlServerConstraintExpression.ParseComputed(column.Source.ComputedDefinition!);
                var digits=IsExactDecimal(column.Source.Type)&&!(formula is not null&&DeclaresFormulaType(column.Source,formula,name=>columns.FirstOrDefault(item=>item.Source.Name==name)?.Source.Type is{} type?NativeTypeSource.Describe(type,""):null));
                if(digits||column.Source.IsComputedPersisted&&!managedImport){
                    SqlColumnDeclarations.Append(columnDefinitions,column.Name,new(){IsComputedPersisted=column.Source.IsComputedPersisted&&!managedImport,
                        Precision=digits?column.Source.Type.Precision!.Value:-1,Scale=digits?column.Source.Type.Scale??0:-1},"        ");
                }
                if(getters!.TryGetValue(column,out var getter)){
                    builder.AppendLine($"    public {TypeName(column.Source.Type)} {column.Name} => {getter};");
                }else{
                    builder.AppendLine($"#error SQL の計算式を変換できません ({name}.{column.Name})");
                    builder.AppendLine($"    public {TypeName(column.Source.Type)} {column.Name} => throw new global::System.NotSupportedException();");
                }
                continue;
            }
            if(table is not null&&!HasNativeSqlType(column.Source,managedImport)){
                var type=column.Source.Type;
                var nativeText=type is{Kind:DatabaseTypeKind.String,RuntimeType:null,SqlTypeName:"nvarchar",ResultSqlTypeName:null};
                var storage=type.RuntimeType==typeof(SqlXmlValue)||nativeText?null:type.SqlTypeName;
                var definition=new SqlColumnDefinition(type.MaximumLength??-1,storage){
                    Precision=nativeText?-1:type.Precision??-1,Scale=nativeText?-1:type.Scale??-1,IsSynthetic=column.Source.IsSynthetic,
                    XmlSchemaCollectionSchema=type.XmlSchemaCollectionSchema,XmlSchemaCollectionName=type.XmlSchemaCollectionName,
                    IsXmlDocument=type.IsXmlDocument
                };
                SqlColumnDeclarations.Append(columnDefinitions,column.Name,definition,"        ");
            }
            if(column.Source.ComputedDefinition is not null){builder.AppendLine($"    [global::Seamless.Database.ComputedColumn({column.Source.Ordinal})]");}
            builder.AppendLine($"    public partial {TypeName(column.Source.Type)} {column.Name} {{ get; }}");
        }
        AppendSqlColumnDeclarations(builder,columnDefinitions,"    ");
        if(table?.AdditionalIndexes is{} additionalIndexes){
            AppendIndexRules(builder,columns,additionalIndexes,managedImport);
        }
        var diagramTable=managedImport&&IsDiagramTable(schema.Source.Name,sqlName);
        if(typedTableRules){
            var identities=columns.Where(column=>column.Source.IsIdentity&&
                !(diagramTable&&column.Source is{ Name:"diagram_id",IdentitySeed:1,IdentityIncrement:1,IsIdentityNotForReplication:false })).ToArray();
            if(identities.Length>0){
                builder.AppendLine($"    internal static readonly global::Seamless.Database.TableIdentity[] {SqlTableDeclarations.IdentityName}=[");
                foreach(var column in identities){
                    var fields=new List<string>{$"Column=nameof({column.Name})"};
                    if(column.Source.IdentitySeed!=1){fields.Add("Seed="+column.Source.IdentitySeed.ToString(CultureInfo.InvariantCulture)+"m");}
                    if(column.Source.IdentityIncrement!=1){fields.Add("Increment="+column.Source.IdentityIncrement.ToString(CultureInfo.InvariantCulture)+"m");}
                    if(column.Source.IsIdentityNotForReplication){fields.Add("NotForReplication=true");}
                    builder.AppendLine($"        new(){{{string.Join(",",fields)}}},");
                }
                builder.AppendLine("    ];");
            }
        }
        var uniqueKeys=table?.UniqueKeys.Where(key=>!diagramTable||!IsDiagramKey(key)).ToArray()??[];
        if(uniqueKeys.Length>0){
            var propertyNames=columns.ToDictionary(column=>column.Source.Name,column=>column.Name,StringComparer.Ordinal);
            builder.AppendLine($"    internal static readonly global::Seamless.Database.TableUniqueKey[] {SqlTableDeclarations.UniqueKeysName}=[");
            foreach(var key in uniqueKeys){
                var keyColumns=string.Join(",",key.Columns.Select(column=>$"new(nameof({propertyNames[column.Name]}){(column.IsDescending?",true":"")})"));
                var systemName=key.IsSystemNamed?",IsSystemNamed=true":string.Empty;
                builder.AppendLine($"        new(){{Name={Literal(key.Name)},Columns=[{keyColumns}]{systemName}}},");
            }
            builder.AppendLine("    ];");
        }
        if(otherForeignKeys is{Count:>0}){
            const string declarations="global::Seamless.Database.";
            builder.AppendLine($"    internal static readonly {declarations}TableForeignKey[] {SqlTableDeclarations.ForeignKeyName}=[");
            foreach(var (key,parentSchema,parentTable) in otherForeignKeys){
                var parentType=$"global::{databaseName}.Tables.{parentSchema.Name}.{parentTable.Name}";
                var childColumns=columns.ToDictionary(column=>column.Source.Name,column=>column.Name,StringComparer.Ordinal);
                var parentColumns=parentTable.Columns.ToDictionary(column=>column.Source.Name,column=>column.Name,StringComparer.Ordinal);
                var pairs=string.Join(",",key.Columns.Select(pair=>$"new(nameof({childColumns[pair.Column]}),nameof({parentType}.{parentColumns[pair.ReferencedColumn]}))"));
                var fields=new List<string>{$"Name={Literal(key.Name)}",$"Columns=[{pairs}]"};
                if(key.DeleteAction!="NO_ACTION"){fields.Add($"Delete={declarations}ForeignKeyAction.{Action(key.DeleteAction)}");}
                if(key.UpdateAction!="NO_ACTION"){fields.Add($"Update={declarations}ForeignKeyAction.{Action(key.UpdateAction)}");}
                if(key.IsDisabled){fields.Add("IsDisabled=true");}
                if(key.IsSystemNamed){fields.Add("IsSystemNamed=true");}
                if(key.IsNotTrusted){fields.Add("IsNotTrusted=true");}
                builder.AppendLine($"        new {declarations}TableForeignKey<{parentType}>(){{{string.Join(",",fields)}}},");
            }
            builder.AppendLine("    ];");
        }
        if(primaryRule is not null){
            const string declarations="global::Seamless.Database.";
            var propertyNames=columns.ToDictionary(column=>column.Source.Name,column=>column.Name,StringComparer.Ordinal);
            var fields=new List<string>{$"Name={Literal(primaryRule.Name)}"};
            if(primaryRule.Columns.Any(static column=>column.IsDescending)){
                var keyColumns=string.Join(",",primaryRule.Columns.Select(column=>$"new(nameof({propertyNames[column.Name]}){(column.IsDescending?",true":"")})"));
                fields.Add($"Columns=[{keyColumns}]");
            }
            if(primaryRule.IndexType is byte layout&&(!managedImport||layout!=(byte)TableKeyLayout.Clustered)){
                var keyLayout=Enum.IsDefined((TableKeyLayout)layout)?$"{declarations}TableKeyLayout.{(TableKeyLayout)layout}":$"({declarations}TableKeyLayout){layout}";
                fields.Add($"Layout={keyLayout}");
            }
            if(primaryRule.Compression is{} compression){fields.Add($"Compression={declarations}TableKeyCompression.{compression}");}
            if(primaryRule.IsSystemNamed){fields.Add("IsSystemNamed=true");}
            builder.AppendLine($"    internal static readonly {declarations}TablePrimaryKey {SqlTableDeclarations.PrimaryKeyName}=new(){{{string.Join(",",fields)}}};");
        }
        if(typedTableRules&&table is not null){
            AppendAuthoredRuleDeclarations(builder,table,columns,checkMethods!,triggerMethods!);
        }
        if(table is not null&&authoredTriggers is{Count:>0}){
            builder.AppendLine($"    internal static readonly global::Seamless.Database.TableTriggerRule[] {SqlTableDeclarations.TriggersName}=[");
            foreach(var trigger in table.Triggers){
                if(!authoredTriggers.TryGetValue(trigger.Name,out var body)){continue;}
                var events=string.Join(",",body.Events.Select(action=>$"global::Seamless.Database.TableTriggerEvent.{action}"));
                var settings=new List<string>();
                var methodName=body.Method[(body.Method.LastIndexOf('.')+1)..].TrimStart('@');
                if(trigger.Name!=methodName){settings.Add("Name="+Literal(trigger.Name));}
                if(trigger.IsInsteadOf){settings.Add("IsInsteadOf=true");}
                if(trigger.IsDisabled){settings.Add("IsDisabled=true");}
                if(body.NotForReplication){settings.Add("NotForReplication=true");}
                var initializer=settings.Count==0?"":$"{{{string.Join(",",settings)}}}";
                builder.AppendLine($"        new(global::{body.Method},[{events}]){initializer},");
            }
            builder.AppendLine("    ];");
        }
        if(table?.TemporalPeriod is{} period){
            var start=columns.Single(column=>column.Source.Name==period.StartColumn).Name;
            var end=columns.Single(column=>column.Source.Name==period.EndColumn).Name;
            var settings=new List<string>();
            if(period.StartHidden){settings.Add("StartHidden=true");}
            if(period.EndHidden){settings.Add("EndHidden=true");}
            if(period.HistorySchema is{} historySchema){settings.Add("HistorySchema="+Literal(historySchema));}
            if(period.HistoryTable is{} historyTable){settings.Add("HistoryTable="+Literal(historyTable));}
            if(period.RetentionPeriod is{} retention){settings.Add("RetentionPeriod="+retention.ToString(CultureInfo.InvariantCulture));}
            if(period.RetentionUnit is{} unit){settings.Add("RetentionUnit="+Literal(unit));}
            var options=settings.Count==0?"":$"{{{string.Join(",",settings)}}}";
            builder.AppendLine($"    internal static readonly global::Seamless.Database.TableTemporalPeriod {SqlTableDeclarations.TemporalPeriodName}=new(nameof({start}),nameof({end})){options};");
        }
        if(tableFeatures is not null){
            builder.AppendLine($"    internal static readonly object?[] {SqlTableDeclarations.Name}={TableRuleDeclarations(tableFeatures)};");
        }
        builder.AppendLine("}");
        return builder.ToString();

        static ForeignKeyAction Action(string name)=>name switch{
            "CASCADE"=>ForeignKeyAction.Cascade,"SET_DEFAULT"=>ForeignKeyAction.SetDefault,"SET_NULL"=>ForeignKeyAction.SetNull,
            _=>throw new InvalidDataException($"外部キーの参照動作 {name} を C# に変換できません。")
        };
    }

    private static void AppendIndexRules(StringBuilder builder,IReadOnlyList<ColumnName> columns,IReadOnlyList<SqlAdditionalIndex> indexes,bool managedImport){
        var declared=indexes.Where(index=>CanDeclareIndex(index)&&(!managedImport||!CanDeriveSecondaryIndex(index))).ToArray();
        if(declared.Length==0){return;}
        const string ns="global::Seamless.Database.";
        var properties=columns.ToDictionary(column=>column.Source.Name,column=>column.Name,StringComparer.Ordinal);
        builder.AppendLine($"    internal static readonly {ns}TableIndexRule[] {SqlTableDeclarations.IndexesName}=[");
        foreach(var index in declared){
            var definition=index.Definition!;
            var kind=definition.Kind==SqlAdditionalIndexKind.Nonclustered?"":$",{ns}TableIndexKind.{definition.Kind}";
            var settings=new List<string>();
            if(definition.IncludedColumns.Length>0){
                settings.Add($"IncludedColumns=[{string.Join(",",definition.IncludedColumns.Select(column=>$"nameof({properties[column]})"))}]");
            }
            if(definition.Options.FillFactor!=0){settings.Add("FillFactor="+definition.Options.FillFactor.ToString(CultureInfo.InvariantCulture));}
            if(definition.Options.PadIndex){settings.Add("PadIndex=true");}
            if(definition.Options.IgnoreDuplicateKeys){settings.Add("IgnoreDuplicateKeys=true");}
            if(!definition.Options.AllowRowLocks){settings.Add("AllowRowLocks=false");}
            if(!definition.Options.AllowPageLocks){settings.Add("AllowPageLocks=false");}
            if(definition.XmlColumn is{} xmlColumn){settings.Add($"XmlColumn=nameof({properties[xmlColumn]})");}
            if(definition.SecondaryXmlKind is{} secondary){settings.Add($"SecondaryXmlKind={ns}TableXmlIndexKind.{secondary}");}
            if(definition.PrimaryXmlIndex is{} primary){settings.Add("PrimaryXmlIndex="+Literal(primary));}
            var initializer=settings.Count==0?"":$"{{{string.Join(",",settings)}}}";
            builder.AppendLine($"        new({Literal(index.Name)}{kind}){initializer},");
        }
        builder.AppendLine("    ];");
    }

    private static void AppendAuthoredRuleDeclarations(StringBuilder builder,TableCatalog table,IReadOnlyList<ColumnName> columns,
        IReadOnlySet<string> checks,IReadOnlySet<string> triggers){
        var properties=columns.ToDictionary(column=>column.Source.Name,column=>column.Name,StringComparer.Ordinal);
        Append(nameof(TableDefaultRule),SqlTableDeclarations.DefaultsName,columns
            .Where(column=>SqlServerImportedDefaults.CanApply(column.Source))
            .Select(column=>$"new(nameof({column.Name}){Options(column.Source.DefaultConstraintName,column.Source.IsDefaultSystemNamed,Literal)})"));
        Append(nameof(TableCheckRule),SqlTableDeclarations.ChecksName,table.CheckConstraints
            .Where(check=>checks.Contains(check.Name))
            .Select(check=>$"new({Literal(check.Name)}{Options(check.ParentColumn,check.IsSystemNamed,name=>$"nameof({properties[name]})")})"));
        Append(nameof(TableAfterTriggerRule),SqlTableDeclarations.AfterTriggersName,table.Triggers
            .Where(trigger=>triggers.Contains(trigger.Name))
            .Select(trigger=>$"new({Literal(trigger.Name)}{(trigger.IsDisabled?",true":"")})"));

        void Append(string type,string field,IEnumerable<string> values){
            var rules=values.ToArray();
            if(rules.Length==0){return;}
            builder.AppendLine($"    internal static readonly global::Seamless.Database.{type}[] {field}=[{string.Join(",",rules)}];");
        }
        static string Options(string? name,bool systemNamed,Func<string,string> render){
            if(systemNamed){return ","+(name is null?"null":render(name))+",true";}
            return name is null?string.Empty:","+render(name);
        }
    }

    private static bool HasNativeSqlType(ColumnCatalog column,bool managedImport){
        if(column.IsSynthetic||column.Type is not { ResultSqlTypeName:null } type){return false;}
        if(type.DeclaresLength){return true;}
        if(type.DecimalFormatType is not null){return true;}
        if(type.XmlSchemaType is not null){return true;}
        if(type.RuntimeType==typeof(SqlXmlValue)){return type.XmlSchemaCollectionName is null;}
        if(type.RuntimeType==typeof(global::Seamless.Database.SqlServer.Types.Bit)){return type.SqlTypeName=="bit";}
        if(type.RuntimeType==typeof(SqlServer.Types.SmallMoney)){return type.SqlTypeName=="smallmoney";}
        if(type.RuntimeType is{} runtime){return SqlServerUdtBinary.SqlName(runtime)==type.SqlTypeName;}
        return (type.Kind,type.SqlTypeName) switch{
            (DatabaseTypeKind.Int16,"smallint") or (DatabaseTypeKind.Int32,"int") or (DatabaseTypeKind.Int64,"bigint")
                or (DatabaseTypeKind.Byte,"tinyint") or (DatabaseTypeKind.Guid,"uniqueidentifier")
                or (DatabaseTypeKind.Boolean,"bit") or (DatabaseTypeKind.Date,"date") or (DatabaseTypeKind.Single,"real")
                or (DatabaseTypeKind.Decimal,"money")=>true,
            (DatabaseTypeKind.Double,"float")=>type.Precision is null or 53,
            (DatabaseTypeKind.DateTime,"datetime" or "smalldatetime")=>managedImport,
            (DatabaseTypeKind.Time,"time") or (DatabaseTypeKind.DateTime,"datetime2")
                or (DatabaseTypeKind.DateTimeOffset,"datetimeoffset")=>type.Scale is null or 7,
            (DatabaseTypeKind.String,"nvarchar")=>managedImport||type.MaximumLength is null or -1,
            (DatabaseTypeKind.String,"char" or "varchar" or "text" or "nchar" or "ntext" or "sysname")=>managedImport,
            (DatabaseTypeKind.Binary,"varbinary")=>type.MaximumLength is null or -1,
            _=>false
        };
    }

    // SQL Server のキーは nvarchar(max) にできない。文字の計算列の長さは、読む列の長さで決まる。
    private static bool NeedsBoundedText(string name,TableCatalog table)=>
        table.PrimaryKey?.Columns.Any(key=>key.Name==name)==true||
        table.UniqueKeys.Any(index=>index.Columns.Any(key=>key.Name==name))||
        table.ForeignKeys.Any(index=>index.Columns.Any(key=>key.Column==name))||
        table.SecondaryIndexes.Any(index=>index.Column==name)||
        table.MemoryOptimized is not null||
        table.Columns.Any(column=>column is{ComputedDefinition:{} sql,Type.Kind:DatabaseTypeKind.String}
            &&(column.ComputedExpression??SqlServerConstraintExpression.ParseComputed(sql))?.ReferencedColumns().Contains(name)==true)||
        table.AdditionalIndexes?.Any(index=>index.Definition is{} definition&&
            (definition.Kind==SqlAdditionalIndexKind.ClusteredColumnstore||definition.Keys.Any(key=>key.Name==name)))==true;

    private static (Dictionary<(string Schema,string Name),string> Names,GeneratedSourceFile? Source) CreateXmlSchemaSource(
        DatabaseCatalog catalog,string typeNamespace){
        var names=new Dictionary<(string Schema,string Name),string>();
        if(catalog.XmlSchemaCollections.Count==0){return (names,null);}

        var source=Header();
        source.AppendLine($"namespace {typeNamespace}.XmlSchemas;");
        var schemas=new CSharpIdentifierScope();
        foreach(var group in catalog.XmlSchemaCollections.GroupBy(item=>item.Schema,StringComparer.Ordinal).OrderBy(group=>group.Key,StringComparer.Ordinal)){
            var schema=schemas.Get(group.Key);
            if(SqlNameAttribute(schema,group.Key) is{Length:>0} schemaName){source.AppendLine(schemaName);}
            source.AppendLine($"public static class {schema}{{");
            var collections=new CSharpIdentifierScope();
            collections.Reserve(schema);
            collections.Reserve(nameof(IXmlSchema.Definition));
            foreach(var collection in group.OrderBy(item=>item.Name,StringComparer.Ordinal)){
                var name=collections.Get(collection.Name);
                names.Add((group.Key,collection.Name),$"global::{typeNamespace}.XmlSchemas.{schema}.{name}");
                if(SqlNameAttribute(name,collection.Name) is{Length:>0} collectionName){source.AppendLine($"    {collectionName}");}
                source.AppendLine($"    public readonly struct {name}:global::Seamless.Database.IXmlSchema{{");
                source.AppendLine($"        public static string Definition=>{Literal(collection.Definition)};");
                source.AppendLine("    }");
            }
            source.AppendLine("}");
        }
        return (names,new("XmlSchemas.cs",source.ToString()));
    }

    // 履歴の表の文字の列は、今の表と同じ型と長さでないと SQL Server が組にできない(13525)。キーが今の表にだけあるので、今の表の決め方を写す。
    private static DatabaseCatalog MatchHistoryTextColumns(DatabaseCatalog catalog){
        var owners=catalog.Schemas.SelectMany(static schema=>schema.Tables).Where(static table=>table.TemporalPeriod is not null)
            .ToDictionary(static table=>(table.TemporalPeriod!.HistorySchema,table.TemporalPeriod.HistoryTable));
        return catalog with{
            Schemas=catalog.Schemas.Select(schema=>schema with{
                Tables=schema.Tables.Select(table=>!owners.TryGetValue((schema.Name,table.Name),out var owner)?table:table with{
                    Columns=table.Columns.Select(column=>column.Type.Kind==DatabaseTypeKind.String&&
                        owner.Columns.FirstOrDefault(item=>item.Name==column.Name) is{} current
                            // 今の表の計算列は、式から長さが決まる。履歴の表では普通の列なので、長さを書く。
                            ?column with{Type=column.Type with{DeclaresLength=current.Type.DeclaresLength||
                                current is{ComputedDefinition:not null,Type.MaximumLength:>0 and <=4000}}}
                            :column).ToArray()
                }).ToArray()
            }).ToArray()
        };
    }

    private static DatabaseCatalog UseTypedSqlServerColumns(DatabaseCatalog catalog,string typeNamespace,bool managedImport,
        IReadOnlyDictionary<(string Schema,string Name),string> xmlSchemas)=>catalog with{
        Schemas=catalog.Schemas.Select(schema=>schema with{
            Tables=schema.Tables.Select(table=>table with{
                Columns=table.Columns.Select(column=>{
                    if(SqlServerUdtBinary.ClrType(column.Type.SqlTypeName) is{} type){return column with{Type=column.Type with{RuntimeType=type}};}
                    if(column.Type.SqlTypeName=="xml"){
                        var xml=column.Type with{RuntimeType=typeof(SqlXmlValue)};
                        if(managedImport&&xml.XmlSchemaCollectionName is{} name&&
                            xmlSchemas.TryGetValue((xml.XmlSchemaCollectionSchema??"dbo",name),out var schemaType)){
                            xml=xml with{XmlSchemaType=schemaType};
                        }
                        return column with{Type=xml};
                    }
                    if(managedImport&&column.Type.SqlTypeName=="smallmoney"&&column.ComputedDefinition is null){
                        return column with{Type=column.Type with{RuntimeType=typeof(SqlServer.Types.SmallMoney)}};
                    }
                    if(managedImport&&column.ComputedDefinition is null&&column.Type is{
                        RuntimeType:null,SqlTypeName:"decimal",Precision:>=1 and <=28 and var precision,Scale:{} scale} fixedDecimal&&scale<=precision){
                        return column with{Type=fixedDecimal with{DecimalFormatType=$"global::{typeNamespace}.DecimalFormats.{DecimalFormatName(precision,scale)}"}};
                    }
                    if(column.Type is{Kind:DatabaseTypeKind.String,SqlTypeName:"char" or "varchar" or "nchar" or "nvarchar" or "sysname",
                        MaximumLength:>0 and <=4000} text&&
                       !column.IsSynthetic&&column.ComputedDefinition is null&&NeedsBoundedText(column.Name,table)){
                        return column with{Type=text with{DeclaresLength=true}};
                    }
                    // 計算列の長さが式から決まる長さと違うときは、長さを残す。
                    if(column is{ComputedDefinition:{} sql,Type:{Kind:DatabaseTypeKind.String,RuntimeType:null,SqlTypeName:"nvarchar",MaximumLength:>0 and <=4000} answer}
                        &&(column.ComputedExpression??SqlServerConstraintExpression.ParseComputed(sql)) is{} formula
                        &&SqlComputedTypes.Of(formula,name=>table.Columns.FirstOrDefault(item=>item.Name==name)?.Type is{} type?NativeTypeSource.Describe(type,""):null)?.Length!=answer.MaximumLength){
                        return column with{Type=answer with{DeclaresLength=true}};
                    }
                    return column;
                }).ToArray()
            }).ToArray()
        }).ToArray()
    };

    private static string CreateRoutineRowSource(string databaseName,RoutineName routine)=>
        CreateRowSource($"{databaseName}.{RoutineRowNamespace(routine)}",routine.TypeName,routine.Columns,preserveSqlNames:true,
            containingClass:routine.Source.Kind==RoutineKind.TableFunction?routine.Schema:null);

    private static string CreateRowSource(string namespaceName,string name,IReadOnlyList<ColumnName> columns,bool preserveSqlNames=false,string? containingClass=null){
        var builder=Header();
        var columnDefinitions=new StringBuilder();
        builder.AppendLine($"namespace {namespaceName};");
        builder.AppendLine();
        var parameters=columns.Select(column=>{
            var attribute="";
            if(column.Source.Type is { Kind:DatabaseTypeKind.String,Collation:{} collation }){
                attribute=$"[property:global::Seamless.Database.Collation({Literal(collation)})] ";
            }
            if(column.Source.Type is{DeclaresLength:true} text){attribute+=$"[property:{MaxLength(text)}] ";}
            if(preserveSqlNames){
                var type=column.Source.Type;
                if(FileName(column.Name)!=column.Source.Name){attribute+=$"[property:global::Seamless.Database.SqlName({Literal(column.Source.Name)})] ";}
                if(type.SqlTypeName=="numeric"&&type.Precision is{} precision&&type.Scale is{} scale){
                    SqlColumnDeclarations.Append(columnDefinitions,column.Name,new(SqlTypeName:"numeric"){Precision=precision,Scale=scale},"        ");
                }
            }
            return $"{attribute}{TypeName(column.Source.Type)} {column.Name}";
        });
        if(containingClass is not null){builder.AppendLine($"public static partial class {containingClass}{{");}
        var indent=containingClass is null?"":"    ";
        var declaration=$"{indent}public readonly record struct {name}({string.Join(",",parameters)})";
        if(columnDefinitions.Length==0){builder.AppendLine(declaration+";");}
        else{
            builder.AppendLine(declaration+"{");
            AppendSqlColumnDeclarations(builder,columnDefinitions,indent+"    ");
            builder.AppendLine(indent+"}");
        }
        if(containingClass is not null){builder.AppendLine("}");}
        return builder.ToString();
    }

    private static void AppendSqlColumnDeclarations(StringBuilder builder,StringBuilder fields,string indent){
        if(fields.Length==0){return;}
        builder.AppendLine($"{indent}internal static readonly global::Seamless.Database.TableColumnRule[] {SqlColumnDeclarations.Field}=[");
        builder.Append(fields);
        builder.AppendLine(indent+"];");
    }

    private static bool MatchesInferredRoutineSqlType(DatabaseType type,bool useClrDateTime=false,string? sqlType=null){
        var inferred=type.DeclaresLength&&type.MaximumLength is{} width?FormattableString.Invariant($"nvarchar({width})")
            :SqlRoutineSignatures.ScalarSqlType(TypeName(type with{IsNullable=false}));
        if(inferred is null){return false;}
        var original=sqlType??type.SqlTypeName;
        return original is null||string.Equals(inferred,sqlType??SqlServerSchemaScript.TypeText(type),StringComparison.OrdinalIgnoreCase)
            ||useClrDateTime&&inferred=="datetime2(7)"&&original is "datetime" or "smalldatetime";
    }

    private static string SqlSignature(RoutineCatalog routine,string types,string names,string settings)=>
        $"new({Literal(routine.SchemaName)},{Literal(routine.Name)},[{types}],[{names}])"+(settings.Length==0?"":$"{{{settings}}}");

    private static string RoutineTypeSource(string sqlType){
        var type=SqlRoutineType.Parse(sqlType);
        var options=new List<string>();
        if(type.Length is{} length){options.Add("Length="+length.ToString(CultureInfo.InvariantCulture));}
        if(type.Precision is{} precision){options.Add("Precision="+precision.ToString(CultureInfo.InvariantCulture));}
        if(type.Scale is{} scale){options.Add("Scale="+scale.ToString(CultureInfo.InvariantCulture));}
        if(type.Schema is{} schema){options.Add("Schema="+Literal(schema));}
        if(type.TypeName is{} name){options.Add("TypeName="+Literal(name));}
        if(type.IsXmlDocument){options.Add("IsXmlDocument=true");}
        if(type.IsNotNull){options.Add("IsNotNull=true");}
        var initializer=options.Count==0?string.Empty:$"{{{string.Join(",",options)}}}";
        return $"new(global::Seamless.Database.SqlColumnStorage.{type.Storage}){initializer}";
    }

    private static void AppendRoutineSource(StringBuilder builder,string databaseName,RoutineName routine,List<string> sqlSignatures,bool managedImport) {
        // [名前] 関数・手続きの名前はメソッド名、スキーマは受け手(<スキーマ>.IReader)。SQL の名前が違うときだけ SqlName で持つ。
        if(SqlNameAttribute(routine.Name,routine.Source.Name) is{Length:>0} sqlName){builder.AppendLine("        "+sqlName);}
        var parameterNames=RoutineParameterNames(routine.Source,hasReceiver:routine.ReaderBody is not null);
        var parameters=string.Join(",",routine.Source.Parameters.OrderBy(static value=>value.Ordinal)
            .Select(parameter=>$"{(parameter.IsOutput?"out ":string.Empty)}{TypeName(parameter.Type)} {parameterNames[parameter.Name]}"));
        var outputParameters=routine.Source.Parameters.Where(static parameter=>parameter.IsOutput).Select(parameter=>parameterNames[parameter.Name]).ToArray();
        switch(routine.Source.Kind) {
            // [関数/形] 関数は、生成される入口(<スキーマ>.IReader)への拡張メソッドとして書く(拡張ブロックの中に置く。CreateDatabaseSource)。
            case RoutineKind.TableFunction:
                if(routine.Columns.Count==0) {
                    throw new NotSupportedException($"Table function '{routine.Source.SchemaName}.{routine.Source.Name}' has no result columns.");
                }
                // 重ならないと証明できない行は、減らさずに IEnumerable で返す。
                var tableReturnType="global::System.Collections.Generic.IEnumerable";
                if(routine.ReaderBody is not null&&routine.ReturnsUniqueRows){tableReturnType="global::Seamless.Collections.ISet";}
                if(routine.ReaderBody is not null&&routine.InlineTableFunctionSchemaBinding is{} schemaBinding){
                    var ordered=routine.Source.Parameters.OrderBy(static value=>value.Ordinal).ToArray();
                    if(schemaBinding||routine.NativeTableFunction||ordered.Any(parameter=>
                        !MatchesInferredRoutineSqlType(parameter.Type)||parameter.Name!="@"+parameterNames[parameter.Name])){
                        var types=string.Join(",",ordered.Select(static parameter=>RoutineTypeSource(SqlServerSchemaScript.TypeText(parameter.Type))));
                        var names=string.Join(",",ordered.Select(static parameter=>Literal(parameter.Name)));
                        var native=routine.NativeTableFunction?",IsNativeTableFunction=true":"";
                        sqlSignatures.Add(SqlSignature(routine.Source,types,names,
                            $"IsInlineTableFunction=true,IsSchemaBound={(schemaBinding?"true":"false")}{native}"));
                    }
                }
                if(routine.ReaderBody is not null&&routine.HasMultiStatementTableBody
                    &&(!routine.Columns.All(column=>MatchesInferredRoutineSqlType(column.Source.Type))
                        ||routine.Source.Parameters.Any(parameter=>!MatchesInferredRoutineSqlType(parameter.Type)
                            ||parameter.Name!="@"+parameterNames[parameter.Name].TrimStart('@')))){
                    var ordered=routine.Source.Parameters.OrderBy(static value=>value.Ordinal).ToArray();
                    var types=string.Join(",",ordered.Select(static parameter=>RoutineTypeSource(SqlServerSchemaScript.TypeText(parameter.Type))));
                    var names=string.Join(",",ordered.Select(static parameter=>Literal(parameter.Name)));
                    var columns=string.Join(",",routine.Columns.Select(static column=>RoutineTypeSource(SqlServerSchemaScript.TypeText(column.Source.Type))));
                    sqlSignatures.Add(SqlSignature(routine.Source,types,names,$"ReturnColumns=[{columns}]"));
                }
                AppendFunctionMethod(builder,
                    $"        public {tableReturnType}<global::{databaseName}.{RoutineRowQualifier(routine)}.{routine.TypeName}> {routine.Name}({parameters})",
                    routine.ReaderBody??$"throw new global::System.NotSupportedException({Literal($"Imported SQL Server table function '{routine.Source.SchemaName}.{routine.Source.Name}' requires relational-algebra execution.")});",
                    outputParameters);
                break;
            case RoutineKind.ScalarFunction:
                var boundedAnsiBody=routine.Source.IsSchemaBound&&routine.Source.ReturnType is{SqlTypeName:"varchar",MaximumLength:int width}
                    &&routine.Source.Parameters.All(static parameter=>SqlServerRoutineCompiler.CanInferAnsiResultsFrom(parameter.Type.SqlTypeName))
                    &&routine.StaticScalar is{} candidate
                    &&Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseStatement("{"+candidate.Body+"}") is Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax block
                    &&SqlServerRoutineCompiler.BoundedAnsiResultWidth(block)==width;
                if(routine.Source.ReturnType is{} sqlReturn&&routine.Source.Parameters.All(static parameter=>!parameter.IsOutput&&!parameter.IsTableValued)
                    &&(!boundedAnsiBody&&(routine.Source.IsSchemaBound||SqlServerRoutineCompiler.NativeSnapshotLanguage(routine.Source) is not null
                        ||!MatchesInferredRoutineSqlType(sqlReturn,managedImport)&&!HasBoundedUnicodeCaseResult(sqlReturn))
                        ||routine.Source.Parameters.Any(parameter=>!MatchesInferredRoutineSqlType(parameter.Type,managedImport)
                            ||parameter.Name!="@"+parameterNames[parameter.Name].TrimStart('@')))){
                    var ordered=routine.Source.Parameters.OrderBy(static parameter=>parameter.Ordinal).ToArray();
                    var types=string.Join(",",ordered.Select(static parameter=>RoutineTypeSource(SqlServerSchemaScript.TypeText(parameter.Type))));
                    var names=string.Join(",",ordered.Select(static parameter=>Literal(parameter.Name)));
                    var scalarSchemaBinding=routine.Source.IsSchemaBound?",IsSchemaBound=true":"";
                    var nativeLanguage=SqlServerRoutineCompiler.NativeSnapshotLanguage(routine.Source) is{} language
                        ?",NativeSnapshotLanguage="+Literal(language):"";
                    sqlSignatures.Add(SqlSignature(routine.Source,types,names,
                        $"ReturnValue={RoutineTypeSource(SqlServerSchemaScript.TypeText(sqlReturn))}{scalarSchemaBinding}{nativeLanguage}"));
                }
                var scalarType=routine.Source.ReturnType is null
                    ?"object?"
                    :TypeName(routine.Source.ReturnType);
                var scalarBody=$"throw new global::System.NotSupportedException({Literal($"Imported SQL Server scalar function '{routine.Source.SchemaName}.{routine.Source.Name}' requires relational-algebra execution.")});";
                if(HasRoutineImplementation(routine.Source)){scalarBody=routine.Source.Implementation!.CSharpBody;}
                if(routine.ReaderBody is not null){scalarBody=routine.ReaderBody;}
                if(routine.StaticScalar is{} scalar){
                    scalarBody=scalar.Body;
                    if(scalar.DeclareSeparately){
                        var arguments=string.Join(",",routine.Source.Parameters.OrderBy(static parameter=>parameter.Ordinal)
                            .Select(parameter=>parameterNames[parameter.Name]));
                        scalarBody=$"return {scalar.Name}({arguments});";
                    }
                }
                AppendFunctionMethod(builder,
                    $"        public {scalarType} {routine.Name}({parameters})",
                    scalarBody,
                    outputParameters);
                break;
            case RoutineKind.StoredProcedure:
                // 本体を変換できなかった手続き。結果の列が分からなければ、どの手続きにもある終了コードの型にする。呼ぶと必ず例外になる。
                var resultType=routine.Columns.Count==0
                    ?"int"
                    :$"global::System.Collections.Generic.IReadOnlyList<global::{databaseName}.{RoutineRowNamespace(routine)}.{routine.TypeName}>";
                AppendRoutineMethod(builder,
                    $"        public global::Seamless.Database.StoredProcedure<{resultType}> {routine.Name}({parameters})",
                    $"this.StoredProcedure<{resultType}>(()=>throw new global::System.NotSupportedException({Literal($"Imported SQL Server stored procedure '{routine.Source.SchemaName}.{routine.Source.Name}' requires relational-algebra execution.")}))",
                    outputParameters);
                break;
            default:
                throw new ArgumentOutOfRangeException();
        }

        // この翻訳は全分岐の戻り値が元の文字幅に収まることを確認済み。
        bool HasBoundedUnicodeCaseResult(DatabaseType result)=>managedImport&&result is{SqlTypeName:"nvarchar",MaximumLength:>0}
            &&routine.Source.Implementation?.CompilerProfile==SqlServerRoutineCompiler.CompilerProfile
            &&HasRoutineImplementation(routine.Source);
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
    private static string Literal(string? value)=>value is null?"null":Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value,true);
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
    // using を足すと .NET の Key と重なるので、属性は完全な名前で書く。
    private static string MaxLength(DatabaseType type)=>
        $"global::System.ComponentModel.DataAnnotations.MaxLength({type.MaximumLength!.Value.ToString(CultureInfo.InvariantCulture)})";
    private static string TypeName(DatabaseType type) {
        if(type.DecimalFormatType is{} format){
            var number=$"global::Seamless.Database.SqlServer.Types.FixedDecimal<{format}>";
            return type.IsNullable?number+"?":number;
        }
        if(type.XmlSchemaType is{} schema){
            var kind=type.IsXmlDocument?nameof(SqlXmlDocument<>):nameof(SqlXmlContent<>);
            return $"global::Seamless.Database.{kind}<{schema}>"+(type.IsNullable?"?":"");
        }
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

    private static string DecimalFormatName(byte precision,byte scale)=>FormattableString.Invariant($"P{precision}S{scale}");

    private sealed record ColumnName(ColumnCatalog Source,string Name);
    private sealed record TableName(TableCatalog Source,string Name,string TypeName,IReadOnlyList<ColumnName> Columns);
    private sealed record ViewName(ViewCatalog Source,string Name,string TypeName,IReadOnlyList<ColumnName> Columns);
    private sealed record StaticScalar(string Name,string Body,bool DeclareSeparately=true);
    private sealed record RoutineName(RoutineCatalog Source,string Name,string TypeName,IReadOnlyList<ColumnName> Columns,string Schema){
        public IReadOnlyList<ColumnName> Columns{get;set;}=Columns;
        internal string? ReaderBody{get;set;}
        internal bool ReturnsUniqueRows{get;set;}
        internal StaticScalar? StaticScalar{get;set;}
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
