using Microsoft.Data.SqlClient;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using System.Globalization;
using System.Text;

namespace Seamless.Database.SqlServer;

/// <summary>
/// 製品に依存しない目録(<see cref="DatabaseCatalog"/>)から、SQL Server の DB を作る文を作る。
/// 順番は「スキーマ → 表(列・IDENTITY・既定値・計算列・主キー・一意キー)」→(行を入れる)→「副索引・外部キー・CHECK → ビュー → トリガー」。
/// 外部キーと CHECK は行を入れた後に、原本の既存行検証状態と有効状態を保って付ける。
/// トリガーは行を入れた後に作る(行を入れるときに動かさない)。
/// </summary>
public sealed record SqlServerSchemaScript(IReadOnlyList<string> Schemas,IReadOnlyList<string> Tables,IReadOnlyList<string> Constraints,IReadOnlyList<string> Triggers){
    /// <summary>XML スキーマコレクションを作る文。スキーマの後、表の前に流す(型付きの xml の列が使う)。</summary>
    public IReadOnlyList<string> XmlSchemaCollections{get;init;}=[];
    internal IReadOnlyList<string> AliasTypes{get;init;}=[];
    internal IReadOnlyList<string> TableTypes{get;init;}=[];
    internal IReadOnlyList<string> Sequences{get;init;}=[];
    internal IReadOnlyList<string> SequenceStates{get;init;}=[];
    internal IReadOnlyList<string> TemporalStatements{get;init;}=[];
    internal IReadOnlyList<CompatibilityIssue> TemporalIssues{get;init;}=[];
    internal IReadOnlyList<string> SecurityPolicies{get;init;}=[];
    internal IReadOnlyList<string> DatabaseSecurityStatements{get;init;}=[];
    internal IReadOnlyList<CompatibilityIssue> DatabaseSecurityIssues{get;init;}=[];
    internal IReadOnlyList<CompatibilityIssue> IndexIssues{get;init;}=[];
    internal IReadOnlyList<string> DatabaseTriggers{get;init;}=[];
    internal IReadOnlyList<string> ColumnEncryptionKeys{get;init;}=[];
    internal IReadOnlyList<CompatibilityIssue> DatabaseTriggerIssues{get;init;}=[];
    internal IReadOnlyList<CompatibilityIssue> TriggerIssues{get;init;}=[];
    internal IReadOnlyList<string> FullTextStatements{get;init;}=[];
    internal const string IndexSessionOptions="SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON; SET QUOTED_IDENTIFIER ON; SET NUMERIC_ROUNDABORT OFF;";

    /// <summary>目録から文を作る。</summary>
    public static SqlServerSchemaScript Create(DatabaseCatalog catalog)=>Create(catalog,deferPrimaryKeys:false);

    internal static SqlServerSchemaScript Create(DatabaseCatalog catalog,bool deferPrimaryKeys){
        ArgumentNullException.ThrowIfNull(catalog);
        var aliases=catalog.ImportedSqlAliases;
        var sequences=catalog.ImportedSqlSequences??[];
        var sequenceScripts=sequences.Select(sequence=>{
            var result=SqlServerSequenceCatalogReader.Render(sequence);
            if(result.Issue is{} issue){throw new InvalidDataException($"{sequence.Schema}.{sequence.Name} — {issue}");}
            return result;
        }).ToArray();
        var sequenceNames=sequences.Select(static sequence=>(sequence.Schema,sequence.Name)).ToHashSet();
        var policies=catalog.ImportedSqlSecurityPolicies??[];
        var encryption=catalog.ImportedSqlColumnEncryption;
        var encryptedColumns=encryption?.Columns.ToDictionary(static column=>(column.Schema,column.Table,column.Name))??[];
        var columnAliases=aliases?.Columns.ToDictionary(static column=>(column.Schema,column.Table,column.Column))??[];
        var schemas=catalog.Schemas.Select(static schema=>schema.Name).Concat(catalog.XmlSchemaCollections.Select(static collection=>collection.Schema))
            .Concat(aliases?.Types.Select(static type=>type.Schema)??[]).Concat(aliases?.TableTypes?.Select(static type=>type.Schema)??[])
            .Concat(sequences.Select(static sequence=>sequence.Schema))
            .Concat(policies.Select(static policy=>policy.Schema))
            .Where(static name=>!string.Equals(name,"dbo",StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(static name=>$"CREATE SCHEMA {Quote(name)};").ToArray();
        var tables=new List<string>();
        var indexes=new List<string>();
        var indexIssues=new List<CompatibilityIssue>();
        var constraints=new List<string>();
        var triggers=new List<string>();
        var triggerIssues=new List<CompatibilityIssue>();
        var temporalStatements=new List<string>();
        var temporalIssues=new List<CompatibilityIssue>();
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                var relation=Quote(schema.Name)+"."+Quote(table.Name);
                var lines=table.Columns.OrderBy(static column=>column.Ordinal).Select(column=>{
                    var name=(schema.Name,table.Name,column.Name);
                    foreach(var dependency in column.DefaultExpression?.ReferencedSequences()??[]){
                        if(!sequenceNames.Contains(dependency)){throw new InvalidDataException($"{schema.Name}.{table.Name}.{column.Name} — 既定値が参照するシーケンス {dependency.Schema}.{dependency.Name} がありません。");}
                    }
                    var persisted=column.ComputedDefinition is not null&&(column.IsComputedPersisted||IsIndexedOrReferenced(table,column.Name));
                    return Column(column,columnAliases.GetValueOrDefault(name),catalog.DefaultCollation,encryptedColumns.GetValueOrDefault(name),persisted);
                }).ToList();
                var suffix="";
                string? deferredPrimaryKey=null;
                if(table.MemoryOptimized is{} memory){
                    if(catalog.ImportedSqlMemoryOptions is null||memory.Durability is not ("SCHEMA_AND_DATA" or "SCHEMA_ONLY")){
                        throw new InvalidDataException($"メモリ最適化テーブル {relation} のファイルグループまたは永続化設定を特定できない。");
                    }
                    lines.AddRange(memory.Indexes.Select(MemoryIndex));
                    suffix=$" WITH (MEMORY_OPTIMIZED = ON, DURABILITY = {memory.Durability})";
                }else{
                    if(table.PrimaryKey is{} primaryKey){
                        var kind=primaryKey.IndexType==2?" NONCLUSTERED":" CLUSTERED";
                        var compression=primaryKey.Compression switch{
                            SqlRowstoreCompression.Row=>" WITH (DATA_COMPRESSION = ROW)",
                            SqlRowstoreCompression.Page=>" WITH (DATA_COMPRESSION = PAGE)",
                            null=>"",
                            _=>throw new InvalidDataException($"{relation} — 主キーのデータ圧縮設定が不正です。")
                        };
                        var definition=$"CONSTRAINT {Quote(primaryKey.Name)} PRIMARY KEY{kind} ({Keys(primaryKey.Columns)}){compression}";
                        if(deferPrimaryKeys&&(primaryKey.IndexType==2||primaryKey.Compression is not null)){
                            deferredPrimaryKey=$"ALTER TABLE {relation} ADD {definition};";
                        }else{
                            lines.Add("    "+definition);
                        }
                    }
                    foreach(var unique in table.UniqueKeys){
                        lines.Add($"    CONSTRAINT {Quote(unique.Name)} UNIQUE ({Keys(unique.Columns)})");
                    }
                }
                tables.Add($"CREATE TABLE {relation} (\n{string.Join(",\n",lines)}\n){suffix};");
                var additional=table.AdditionalIndexes??[];
                foreach(var index in additional.Where(static index=>index.Definition?.Kind is SqlAdditionalIndexKind.Clustered or SqlAdditionalIndexKind.ClusteredColumnstore)){
                    AddIndex(index);
                }
                if(deferredPrimaryKey is not null){indexes.Add(deferredPrimaryKey);}
                foreach(var index in table.MemoryOptimized is null?table.SecondaryIndexes:[]){
                    if(additional.All(item=>item.Name!=index.Name)){
                        indexes.Add($"CREATE NONCLUSTERED INDEX {Quote(index.Name)} ON {relation} ({Quote(index.Column)} ASC);");
                    }
                }
                foreach(var index in additional.Where(static index=>index.Definition?.Kind is not (SqlAdditionalIndexKind.Clustered or SqlAdditionalIndexKind.ClusteredColumnstore))
                    .OrderBy(static index=>index.Definition?.SecondaryXmlKind is not null)){
                    AddIndex(index);
                }
                void AddIndex(SqlAdditionalIndex index){
                    var (sql,error)=AdditionalIndex(relation,table,index);
                    if(sql is not null){indexes.Add(sql);}
                    else{indexIssues.Add(new(CompatibilityObjectKind.Constraint,schema.Name,table.Name,index.Name,"INDEX_RESTORE",error!,[]));}
                }
                foreach(var foreignKey in table.ForeignKeys){
                    var validation=ExistingRowValidation(foreignKey.IsNotTrusted,foreignKey.IsDisabled);
                    constraints.Add($"ALTER TABLE {relation} WITH {validation} ADD CONSTRAINT {Quote(foreignKey.Name)} FOREIGN KEY ({string.Join(",",foreignKey.Columns.Select(static pair=>Quote(pair.Column)))}) REFERENCES {Quote(foreignKey.ReferencedSchema)}.{Quote(foreignKey.ReferencedTable)} ({string.Join(",",foreignKey.Columns.Select(static pair=>Quote(pair.ReferencedColumn)))}) ON DELETE {Action(foreignKey.DeleteAction)} ON UPDATE {Action(foreignKey.UpdateAction)};");
                    if(foreignKey.IsDisabled){constraints.Add($"ALTER TABLE {relation} NOCHECK CONSTRAINT {Quote(foreignKey.Name)};");}
                }
                foreach(var check in table.CheckConstraints){
                    var validation=ExistingRowValidation(check.IsNotTrusted,check.IsDisabled);
                    constraints.Add($"ALTER TABLE {relation} WITH {validation} ADD CONSTRAINT {Quote(check.Name)} CHECK {check.Definition};");
                    if(check.IsDisabled){constraints.Add($"ALTER TABLE {relation} NOCHECK CONSTRAINT {Quote(check.Name)};");}
                }
                foreach(var trigger in table.Triggers){
                    try{
                        var program=trigger.Program??throw new NotSupportedException("トリガーを表す C# の型付き定義がありません。");
                        triggers.Add(program.ToSql(schema.Name,table.Name,trigger.Name,trigger.IsInsteadOf));
                        if(trigger.IsDisabled){triggers.Add($"DISABLE TRIGGER {Quote(schema.Name)}.{Quote(trigger.Name)} ON {relation};");}
                    }catch(NotSupportedException error){
                        triggerIssues.Add(new(CompatibilityObjectKind.Trigger,schema.Name,table.Name,trigger.Name,"TRIGGER_RESTORE",error.Message,[]));
                    }
                }
                if(table.TemporalPeriod is{} period){
                    var historyMissing=period.HistoryTable is{} history&&!catalog.Schemas.Any(item=>
                        item.Name==period.HistorySchema&&item.Tables.Any(candidate=>candidate.Name==history));
                    if(period.RetentionPeriod is>0||historyMissing){
                        var reason=historyMissing?"参照する履歴表が書き出し対象に無い。":"有限保持には元の履歴表のクラスタ化索引が必要。";
                        temporalIssues.Add(new(CompatibilityObjectKind.Table,schema.Name,table.Name,null,"TEMPORAL_RESTORE",reason,[]));
                        continue;
                    }
                    temporalStatements.Add($"ALTER TABLE {relation} ADD PERIOD FOR SYSTEM_TIME ({Quote(period.StartColumn)},{Quote(period.EndColumn)});");
                    if(period.StartHidden){temporalStatements.Add($"ALTER TABLE {relation} ALTER COLUMN {Quote(period.StartColumn)} ADD HIDDEN;");}
                    if(period.EndHidden){temporalStatements.Add($"ALTER TABLE {relation} ALTER COLUMN {Quote(period.EndColumn)} ADD HIDDEN;");}
                    if(period.HistorySchema is{} historySchema&&period.HistoryTable is{} historyTable){
                        temporalStatements.Add($"ALTER TABLE {relation} SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = {Quote(historySchema)}.{Quote(historyTable)}, DATA_CONSISTENCY_CHECK = ON));");
                    }
                }
            }
        }
        var collections=catalog.XmlSchemaCollections.Select(static collection=>$"CREATE XML SCHEMA COLLECTION {Quote(collection.Schema)}.{Quote(collection.Name)} AS N'{collection.Definition.Replace("'","''",StringComparison.Ordinal)}';").ToArray();
        var aliasStatements=aliases?.Types.Select(static alias=>$"CREATE TYPE {Quote(alias.Schema)}.{Quote(alias.Name)} FROM {TypeText(alias.BaseType)} {(alias.BaseType.IsNullable?"NULL":"NOT NULL")};").ToArray()??[];
        var databaseTriggers=catalog.ImportedSqlDatabaseTriggers??[];
        var databaseTriggerScript=DatabaseTriggerStatements(databaseTriggers);
        var fullText=SqlServerFullTextCatalog.Script(catalog.ImportedSqlFullText);
        var security=DatabaseSecurity(catalog.ImportedSqlDatabaseSecurity);
        return new(schemas,tables,[..indexes,..constraints],triggers){
            XmlSchemaCollections=collections,AliasTypes=aliasStatements,
            TableTypes=aliases?.TableTypes?.Select(RenderTableType).ToArray()??[],
            Sequences=sequenceScripts.Select(static sequence=>sequence.Definition!).ToArray(),
            SequenceStates=sequenceScripts.SelectMany(static sequence=>sequence.State).ToArray(),
            TemporalStatements=temporalStatements,TemporalIssues=temporalIssues,
            SecurityPolicies=policies.Select(SecurityPolicy).ToArray(),
            DatabaseSecurityStatements=security.Statements,DatabaseSecurityIssues=security.Issues,
            IndexIssues=[..indexIssues,..fullText.Issues],FullTextStatements=fullText.Statements,
            ColumnEncryptionKeys=EncryptionKeyStatements(encryption),
            DatabaseTriggers=databaseTriggerScript.Statements,TriggerIssues=triggerIssues,DatabaseTriggerIssues=databaseTriggerScript.Issues,
        };
    }

    internal static (string? Sql,string? Error) AdditionalIndex(string relation,TableCatalog table,SqlAdditionalIndex index){
        if(index.UnsupportedReason is{} reason){return(null,reason);}
        if(index.Definition is not{} definition){return(null,"索引を表す C# の構造化された定義がありません。");}
        var name=Quote(index.Name);
        var options=definition.Options;
        if(definition.Kind==SqlAdditionalIndexKind.ClusteredColumnstore){
            return($"CREATE CLUSTERED COLUMNSTORE INDEX {name} ON {relation};",null);
        }
        var clauses=new List<string>();
        if(options.FillFactor!=0){clauses.Add("FILLFACTOR = "+options.FillFactor.ToString(CultureInfo.InvariantCulture));}
        if(options.PadIndex){clauses.Add("PAD_INDEX = ON");}
        if(options.IgnoreDuplicateKeys){clauses.Add("IGNORE_DUP_KEY = ON");}
        if(!options.AllowRowLocks){clauses.Add("ALLOW_ROW_LOCKS = OFF");}
        if(!options.AllowPageLocks){clauses.Add("ALLOW_PAGE_LOCKS = OFF");}
        var settings=clauses.Count==0?"":" WITH ("+string.Join(",",clauses)+")";
        if(definition.Kind==SqlAdditionalIndexKind.Xml){
            if(definition.XmlColumn is not{} column||!table.Columns.Any(item=>item.Name==column)){
                return(null,"XML 索引の対象列が見つかりません。");
            }
            if(definition.SecondaryXmlKind is not{} secondary){
                return($"CREATE PRIMARY XML INDEX {name} ON {relation} ({Quote(column)}){settings};",null);
            }
            var primary=(table.AdditionalIndexes??[]).FirstOrDefault(item=>item.Name==definition.PrimaryXmlIndex);
            if(!Enum.IsDefined(secondary)||primary?.Definition is not {Kind:SqlAdditionalIndexKind.Xml,SecondaryXmlKind:null} parent||parent.XmlColumn!=column){
                return(null,"二次 XML 索引の種類または対応するプライマリ索引が見つかりません。");
            }
            return($"CREATE XML INDEX {name} ON {relation} ({Quote(column)}) USING XML INDEX {Quote(primary.Name)} FOR {secondary.ToString().ToUpperInvariant()}{settings};",null);
        }
        if(definition.Kind is not (SqlAdditionalIndexKind.Clustered or SqlAdditionalIndexKind.Nonclustered)){
            return(null,"未対応の索引の種類です。");
        }
        var columns=table.Columns.Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
        if(definition.Keys.Length==0||definition.Keys.Any(key=>!columns.Contains(key.Name))||
            definition.IncludedColumns.Any(column=>!columns.Contains(column))){
            return(null,"索引キーまたは付加列が見つかりません。");
        }
        var kind=definition.Kind==SqlAdditionalIndexKind.Clustered?"CLUSTERED":"NONCLUSTERED";
        var unique=definition.IsUnique?"UNIQUE ":"";
        var includes=definition.IncludedColumns.Length==0?"":" INCLUDE ("+string.Join(",",definition.IncludedColumns.Select(Quote))+")";
        return($"CREATE {unique}{kind} INDEX {name} ON {relation} ({Keys(definition.Keys)}){includes}{settings};",null);
    }

    internal static (IReadOnlyList<string> Statements,IReadOnlyList<CompatibilityIssue> Issues) DatabaseSecurity(SqlDatabaseSecurity? security){
        if(security is null){return([],[]);}
        if(!security.Complete){
            return([],[new(CompatibilityObjectKind.Constraint,"","",null,"SQL_DATABASE_SECURITY_RESTORE",
                "元の SQL Server で DB の CONTROL 権限がないため、DB 権限定義全体を確認できません。",[])]);
        }
        var statements=new List<string>();
        var issues=new List<CompatibilityIssue>();
        var roles=new HashSet<string>(StringComparer.Ordinal);
        var principals=new HashSet<string>(StringComparer.Ordinal);
        foreach(var principal in security.Principals){
            var name=Quote(principal.Name);
            if(principal is{Type:"R",Authentication:"NONE",Owner:"dbo",DefaultSchema:null}){
                statements.Add($"CREATE ROLE {name} AUTHORIZATION [dbo];");
                roles.Add(principal.Name);
            }else if(principal is{Type:"S",Authentication:"NONE",Owner:null}){
                var defaultSchema=principal.DefaultSchema is{} schema?$" WITH DEFAULT_SCHEMA = {Quote(schema)}":"";
                statements.Add($"CREATE USER {name} WITHOUT LOGIN{defaultSchema};");
            }else{
                Issue(principal.Name,$"DB 主体の種類または認証 ({principal.Type}/{principal.Authentication}) に対応していません。");
                continue;
            }
            principals.Add(principal.Name);
        }
        foreach(var member in security.Memberships){
            if(!(member.IsFixedRole||roles.Contains(member.Role))||!principals.Contains(member.Member)||roles.Contains(member.Member)){
                Issue(member.Role,"所属先のロールまたは所属する DB ユーザーを復元できません。");
                continue;
            }
            statements.Add($"ALTER ROLE {Quote(member.Role)} ADD MEMBER {Quote(member.Member)};");
        }
        foreach(var permission in security.Permissions){
            var target=permission switch{
                {Class:"DATABASE",Action:"CONNECT"}=>"",
                {Class:"OBJECT_OR_COLUMN",Schema:{} schema,ObjectName:{} name,Column:null,
                    Action:"SELECT" or "INSERT" or "UPDATE" or "DELETE" or "EXECUTE" or "REFERENCES"}=>$" ON OBJECT::{Quote(schema)}.{Quote(name)}",
                {Class:"SCHEMA",Schema:{} schema,Action:"SELECT" or "INSERT" or "UPDATE" or "DELETE" or "EXECUTE" or "REFERENCES"}=>$" ON SCHEMA::{Quote(schema)}",
                _=>null
            };
            if(target is null||permission.Grantor!="dbo"||permission.State is not ("G" or "W" or "D")||!principals.Contains(permission.Principal)){
                Issue(permission.Principal,$"権限 {permission.Class}/{permission.Action}/{permission.State} の対象・付与者・状態に対応していません。");
                continue;
            }
            var verb=permission.State=="D"?"DENY":"GRANT";
            var option=permission.State=="W"?" WITH GRANT OPTION":"";
            statements.Add($"{verb} {permission.Action}{target} TO {Quote(permission.Principal)}{option} AS [dbo];");
        }
        // 未対応の拒否だけが脱落すると元の許可範囲を超えるため、一部の権限だけを再現しない。
        if(issues.Count!=0||statements.Count==0){return([],issues);}
        var commands=string.Join("\n",statements);
        return([$"BEGIN TRY\nBEGIN TRANSACTION;\n{commands}\nCOMMIT TRANSACTION;\nEND TRY\nBEGIN CATCH\nIF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;\nTHROW;\nEND CATCH;"],issues);

        void Issue(string name,string reason)=>issues.Add(new(CompatibilityObjectKind.Constraint,"",name,null,
            "SQL_DATABASE_SECURITY_RESTORE","DB の権限定義は一括で扱います。"+reason,[]));
    }

    private static (IReadOnlyList<string> Statements,IReadOnlyList<CompatibilityIssue> Issues) DatabaseTriggerStatements(IReadOnlyList<SqlDatabaseTrigger> triggers){
        var statements=new List<string>();
        var issues=new List<CompatibilityIssue>();
        var enabled=new List<string>();
        foreach(var trigger in triggers){
            string definition;
            try{
                var program=trigger.Program??throw new NotSupportedException("DB トリガーを表す C# の型付き定義がありません。");
                definition=program.ToDatabaseSql(trigger.Name);
            }catch(NotSupportedException error){
                issues.Add(new(CompatibilityObjectKind.Trigger,"",trigger.Name,null,"DATABASE_TRIGGER_RESTORE",error.Message,[]));
                continue;
            }
            var name=Quote(trigger.Name);
            statements.Add($"SET ANSI_NULLS {(trigger.UsesAnsiNulls?"ON":"OFF")}; SET QUOTED_IDENTIFIER {(trigger.UsesQuotedIdentifier?"ON":"OFF")};");
            statements.Add(definition);
            // 後続の復元用 DDL に反応しないよう、全トリガーを作り終えてから有効状態を戻す。
            statements.Add($"DISABLE TRIGGER {name} ON DATABASE;");
            if(!trigger.IsDisabled){enabled.Add(name);}
        }
        if(statements.Count!=0){statements.Add("SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;");}
        if(enabled.Count!=0){statements.Add($"ENABLE TRIGGER {string.Join(",",enabled)} ON DATABASE;");}
        return (statements,issues);
    }

    private static string MemoryIndex(SqlMemoryOptimizedIndex index){
        var name=Quote(index.Name);
        var prefix=index.IsPrimaryKey?$"CONSTRAINT {name} PRIMARY KEY"
            :index.IsUniqueConstraint?$"CONSTRAINT {name} UNIQUE":$"INDEX {name}";
        if(index.IsUnique&&!index.IsPrimaryKey&&!index.IsUniqueConstraint){
            throw new NotSupportedException($"メモリ最適化テーブルの一意索引 {name} を復元できない。");
        }
        if(index.BucketCount is{} count){
            var columns=string.Join(",",index.Columns.Select(static column=>Quote(column.Name)));
            return $"    {prefix} NONCLUSTERED HASH ({columns}) WITH (BUCKET_COUNT = {count.ToString(CultureInfo.InvariantCulture)})";
        }
        return $"    {prefix} NONCLUSTERED ({Keys(index.Columns)})";
    }

    internal static IReadOnlyList<string> MemoryFileGroupStatements(SqlMemoryOptimizedDatabase memory,string database,string dataFile){
        var slash=Math.Max(dataFile.LastIndexOf('/'),dataFile.LastIndexOf('\\'));
        if(slash<0){throw new InvalidDataException("SQL Server のデータファイルの保存先を特定できない。");}
        var databaseName=Quote(database);
        var group=Quote(memory.FileGroup);
        var logicalName=database+"_xtp";
        var fileId=Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(dataFile)))[..16];
        var container=dataFile[..(slash+1)]+fileId+"_xtp";
        static string Literal(string value)=>"N'"+value.Replace("'","''",StringComparison.Ordinal)+"'";
        return [
            $"ALTER DATABASE {databaseName} ADD FILEGROUP {group} CONTAINS MEMORY_OPTIMIZED_DATA;",
            $"ALTER DATABASE {databaseName} ADD FILE (NAME={Literal(logicalName)},FILENAME={Literal(container)}) TO FILEGROUP {group};",
            $"ALTER DATABASE {databaseName} SET MEMORY_OPTIMIZED_ELEVATE_TO_SNAPSHOT = {(memory.ElevateToSnapshot?"ON":"OFF")};"
        ];
    }

    internal static string SecurityPolicy(SqlSecurityPolicy policy){
        var predicates=policy.Predicates.Select(predicate=>{
            var target=Quote(predicate.Schema)+"."+Quote(predicate.Table);
            if(predicate.Call is not {Schema.Length:>0,Function.Length:>0,Columns:not null} call||call.Columns.Any(string.IsNullOrEmpty)){
                throw new InvalidDataException($"{policy.Schema}.{policy.Name} ({predicate.Schema}.{predicate.Table}) — セキュリティ述語を表す型付き C# 定義がありません。");
            }
            var timing=predicate.Operation switch{
                null=>"",
                "AFTER INSERT" or "AFTER UPDATE" or "BEFORE UPDATE" or "BEFORE DELETE" when predicate.BlocksWrite=>" "+predicate.Operation,
                _=>throw new InvalidDataException($"{policy.Schema}.{policy.Name} — セキュリティ述語の操作が不正です。")
            };
            var function=Quote(call.Schema)+"."+Quote(call.Function)+"("+string.Join(",",call.Columns.Select(Quote))+")";
            return $"ADD {(predicate.BlocksWrite?"BLOCK":"FILTER")} PREDICATE {function} ON {target}{timing}";
        });
        var definitions=string.Join(",\n    ",predicates);
        var state=policy.IsEnabled?"ON":"OFF";
        var schemaBinding=policy.IsSchemaBound?"ON":"OFF";
        var replication=policy.NotForReplication?" NOT FOR REPLICATION":"";
        return $"CREATE SECURITY POLICY {Quote(policy.Schema)}.{Quote(policy.Name)}"+
            (definitions.Length==0?"":"\n    "+definitions)+$"\nWITH (STATE = {state}, SCHEMABINDING = {schemaBinding}){replication};";
    }

    private static bool IsIndexedOrReferenced(TableCatalog table,string name)=>
        table.PrimaryKey?.Columns.Any(key=>key.Name==name)==true
        ||table.UniqueKeys.Any(key=>key.Columns.Any(column=>column.Name==name))
        ||table.ForeignKeys.Any(key=>key.Columns.Any(pair=>pair.Column==name))
        ||table.SecondaryIndexes.Any(index=>index.Column==name)
        ||(table.AdditionalIndexes??[]).Any(index=>index.Definition is{} definition
            &&(definition.Keys.Any(key=>key.Name==name)||definition.IncludedColumns.Contains(name)))
        ||table.MemoryOptimized?.Indexes.Any(index=>index.Columns.Any(column=>column.Name==name))==true;

    private static string Column(ColumnCatalog column,SqlAliasColumn? alias,string? defaultCollation,SqlEncryptedColumn? encryption,bool persisted){
        if(column.ComputedDefinition is{} computed){
            return $"    {Quote(column.Name)} AS {computed}{(persisted?" PERSISTED":"")}";
        }
        var type=column.Type;
        if(encryption is not null){
            if(type.Kind!=DatabaseTypeKind.Binary||type.IsNullable!=encryption.IsNullable){
                throw new InvalidDataException($"暗号化列 {encryption.Schema}.{encryption.Table}.{encryption.Name} の格納定義が一致しません。");
            }
            type=SqlServerTypeMapper.Map(encryption.Type,encryption.IsNullable,encryption.Length,encryption.Precision,encryption.Scale,collation:encryption.Collation);
        }
        var sqlType=alias is null?TypeText(type):Quote(alias.TypeSchema)+"."+Quote(alias.TypeName);
        var builder=new StringBuilder("    ").Append(Quote(column.Name)).Append(' ').Append(sqlType);
        if(type.Collation is{} collation&&IsText(type)&&(alias is null||!string.Equals(collation,defaultCollation,StringComparison.OrdinalIgnoreCase))){
            if(encryption is not null&&(collation.Length==0||collation.Any(static character=>!char.IsAsciiLetterOrDigit(character)&&character!='_'))){
                throw new InvalidDataException("暗号化列の照合順序名が正しくありません。");
            }
            builder.Append(" COLLATE ").Append(CollationName(collation));
        }
        if(column.IsIdentity){
            builder.Append(" IDENTITY(").Append(column.IdentitySeed.ToString(CultureInfo.InvariantCulture)).Append(',').Append(column.IdentityIncrement.ToString(CultureInfo.InvariantCulture)).Append(')');
            if(column.IsIdentityNotForReplication){builder.Append(" NOT FOR REPLICATION");}
        }
        if(encryption is not null){
            var mode=encryption.EncryptionType switch{
                1=>"DETERMINISTIC",2=>"RANDOMIZED",
                _=>throw new InvalidDataException("不明な列暗号化方式です。"),
            };
            builder.Append(" ENCRYPTED WITH (COLUMN_ENCRYPTION_KEY=").Append(Quote(encryption.Key))
                .Append(", ENCRYPTION_TYPE=").Append(mode).Append(", ALGORITHM=").Append(QuoteText(encryption.Algorithm)).Append(')');
        }
        builder.Append(type.IsNullable?" NULL":" NOT NULL");
        if(column.DefaultDefinition is{} definition){
            if(column.DefaultConstraintName is{} name&&!column.IsDefaultSystemNamed){builder.Append(" CONSTRAINT ").Append(Quote(name));}
            builder.Append(" DEFAULT ").Append(definition);
        }
        return builder.ToString();
    }

    private static IReadOnlyList<string> EncryptionKeyStatements(SqlColumnEncryptionCatalog? encryption){
        if(encryption is null){return [];}
        var masterKeys=encryption.MasterKeys.Select(key=>{
            var enclave="";
            if(key.AllowsEnclave){
                if(key.Signature is not{Length:>0} signature){throw new InvalidDataException($"列マスター鍵 {key.Name} の署名がありません。");}
                enclave=", ENCLAVE_COMPUTATIONS (SIGNATURE = 0x"+Convert.ToHexString(signature)+")";
            }
            return $"CREATE COLUMN MASTER KEY {Quote(key.Name)} WITH (KEY_STORE_PROVIDER_NAME={QuoteText(key.Provider)}, KEY_PATH={QuoteText(key.Path)}{enclave});";
        });
        var keys=encryption.Keys.Select(key=>{
            if(key.Values.Length==0||key.Values.Any(value=>value.Value.Length==0||!encryption.MasterKeys.Any(master=>master.Name==value.MasterKey))){
                throw new InvalidDataException($"列暗号化鍵 {key.Name} の復元に必要な鍵メタデータがありません。");
            }
            var values=key.Values.Select(value=>$"(COLUMN_MASTER_KEY={Quote(value.MasterKey)}, ALGORITHM={QuoteText(value.Algorithm)}, ENCRYPTED_VALUE=0x{Convert.ToHexString(value.Value)})");
            return $"CREATE COLUMN ENCRYPTION KEY {Quote(key.Name)} WITH VALUES {string.Join(",",values)};";
        });
        return masterKeys.Concat(keys).ToArray();
    }

    private static string QuoteText(string value)=>"N'"+value.Replace("'","''",StringComparison.Ordinal)+"'";

    /// <summary>列の型の文(nvarchar(50)・decimal(19,4)・datetime2(7) など)。</summary>
    internal static string RenderTableType(SqlTableTypeDefinition item){
        string qualified=Quote(item.Schema)+"."+Quote(item.Name);
        try{
            if(item.UnsupportedReason is{} reason){throw new NotSupportedException(reason);}
            if(item.Shape is not {Columns.Length:>0,Indexes:not null} shape){throw new NotSupportedException("テーブル型を表す型付き C# 定義がありません。");}
            var columns=shape.Columns.Select(ColumnDefinition);
            var indexes=shape.Indexes.Select(index=>IndexDefinition(index,shape))
                .OrderBy(static index=>index.Kind!=1).ThenBy(static index=>index.Sql,StringComparer.Ordinal).Select(static index=>index.Sql);
            var suffix=shape.MemoryOptimized?" WITH (MEMORY_OPTIMIZED = ON)":"";
            return $"CREATE TYPE {qualified} AS TABLE (\n    {string.Join(",\n    ",columns.Concat(indexes))}\n){suffix};";
        }catch(NotSupportedException error){throw new InvalidDataException($"{item.Schema}.{item.Name} — {error.Message}",error);}

        static string ColumnDefinition(SqlTableTypeColumn column){
            string type;
            if(column.TypeSchema is{} schema){type=Quote(schema)+"."+Quote(column.TypeName);}
            else{
                var mapped=SqlServerTypeMapper.Map(column.TypeName,column.Nullable,column.MaximumLength,column.Precision,column.Scale);
                type=TypeText(mapped.SqlTypeName=="datetime2"?mapped with{Scale=column.Scale}:mapped);
            }
            var collation="";
            if(column.Collation is{} name){
                if(name.Length==0||name.Any(static character=>!char.IsAsciiLetterOrDigit(character)&&character!='_')){
                    throw new NotSupportedException($"列 {column.Name} の照合順序が不正です。");
                }
                collation=" COLLATE "+name;
            }
            var identity="";
            if(column.IdentitySeed is not null||column.IdentityIncrement is not null){
                if(!global::System.Numerics.BigInteger.TryParse(column.IdentitySeed,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var seed)
                    ||!global::System.Numerics.BigInteger.TryParse(column.IdentityIncrement,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var step)||step.IsZero){
                    throw new NotSupportedException($"列 {column.Name} の IDENTITY が不正です。");
                }
                identity=FormattableString.Invariant($" IDENTITY({seed},{step})");
            }
            var defaultValue="";
            if(column.Default is{} expression){
                if(!expression.CanApply(new HashSet<string>(StringComparer.Ordinal),check:false)||expression.ReferencedSequences().Any()){
                    throw new NotSupportedException($"列 {column.Name} の既定値を復元できません。");
                }
                defaultValue=" DEFAULT "+expression.ToSql();
            }
            return Quote(column.Name)+" "+type+collation+identity+(column.Nullable?" NULL":" NOT NULL")+defaultValue;
        }

        static (byte Kind,string Sql) IndexDefinition(SqlTableTypeIndex index,SqlTableTypeShape shape){
            if((shape.MemoryOptimized?index.Kind is not (2 or 7):index.Kind is not (1 or 2))||index.Columns.Length==0
                ||index.Columns.Any(key=>!shape.Columns.Any(column=>column.Name==key.Name))||index.PrimaryKey&&!index.Unique
                ||!index.Unique&&string.IsNullOrEmpty(index.Name)||(index.Kind==7?index.BucketCount is null or <=0:index.BucketCount is not null)){
                throw new NotSupportedException("テーブル型の索引の種類・列またはバケット数が不正です。");
            }
            var prefix=index.Unique?index.PrimaryKey?"PRIMARY KEY":"UNIQUE":"INDEX "+Quote(index.Name!);
            if(index.Kind==7){
                var hashKeys=string.Join(",",index.Columns.Select(static column=>Quote(column.Name)));
                return (index.Kind,FormattableString.Invariant($"{prefix} NONCLUSTERED HASH ({hashKeys}) WITH (BUCKET_COUNT = {index.BucketCount})"));
            }
            return (index.Kind,$"{prefix} {(index.Kind==1?"CLUSTERED":"NONCLUSTERED")} ({Keys(index.Columns)})");
        }
    }

    /// <summary>書き出す表の型と、C# の行の型に書いてある列・キー・番号の違い。同じなら null。</summary>
    /// <param name="checkNumber">番号も比べるか。引数の表は番号を付けないので、表の変数だけを比べる。</param>
    internal static string? TableTypeDifference(SqlTableTypeShape shape,IReadOnlyList<SqlAliasType> aliases,string? collation,NativeTableType written,
        NativeProcedureNumberedWorkTable? number,bool checkNumber){
        if(shape.Columns.Length!=written.Columns.Length){return $"列は {shape.Columns.Length} 個ですが、C# では {written.Columns.Length} 個です。";}
        foreach(var (column,other) in shape.Columns.Zip(written.Columns)){
            if(column.Name!=other.Name){return $"列 {column.Name} が、C# では {other.Name} です。";}
            var type=column.TypeSchema is{} schema?aliases.FirstOrDefault(item=>item.Schema==schema&&item.Name==column.TypeName)?.BaseType
                :SqlServerTypeMapper.Map(column.TypeName,column.Nullable,column.MaximumLength,column.Precision,column.Scale);
            if(type is null){return $"列 {column.Name} の型 {column.TypeSchema}.{column.TypeName} がありません。";}
            if(type.SqlTypeName=="datetime2"&&column.TypeSchema is null){type=type with{Scale=column.Scale};}
            var text=Plain(TypeText(type));
            if(text!=Plain(other.SqlType)){return $"列 {column.Name} の型は {text} ですが、C# では {other.SqlType} です。";}
            if(column.Nullable!=other.IsNullable){return $"列 {column.Name} が NULL を許すかどうかが違います。";}
            if(IsText(type)&&!string.Equals(column.Collation??collation,other.Collation??collation,StringComparison.OrdinalIgnoreCase)){
                return $"列 {column.Name} の照合順序は {column.Collation??collation} ですが、C# では {other.Collation??collation} です。";
            }
        }
        static string Key(IEnumerable<string> columns)=>string.Join(",",columns.Select(Quote));
        var keys=shape.Indexes.Where(static index=>index.Unique).Select(static index=>Key(index.Columns.Select(static column=>column.Name))).Order(StringComparer.Ordinal).ToArray();
        var writtenKeys=written.Keys.Select(static key=>Key(key.Columns)).Order(StringComparer.Ordinal).ToArray();
        if(!keys.SequenceEqual(writtenKeys)){return $"キーは {string.Join(" と ",keys)} ですが、C# では {string.Join(" と ",writtenKeys)} です。";}
        if(!checkNumber){return null;}
        var numbered=shape.Columns.FirstOrDefault(static column=>column.IdentitySeed is not null);
        var expected=numbered is null?null:$"{Quote(numbered.Name)} ({numbered.IdentitySeed},{numbered.IdentityIncrement})";
        var actual=number is null?null:FormattableString.Invariant($"{Quote(number.Column)} ({number.Start},{number.Step})");
        return expected==actual?null:$"番号を自動で付ける列は {expected??"ありません"} ですが、C# では {actual??"ありません"} です。";

        // 同じ型の別の書き方をそろえる。
        static string Plain(string text)=>text.ToLowerInvariant() switch{
            "sysname"=>"nvarchar(128)",
            "datetime2" or "time" or "datetimeoffset"=>text.ToLowerInvariant()+"(7)",
            var other=>other.StartsWith("numeric(",StringComparison.Ordinal)?"decimal"+other["numeric".Length..]:other
        };
    }

    public static string TypeText(DatabaseType type){
        var name=type.SqlTypeName??throw new InvalidOperationException("SQL Server の型名の無い列は書き出せない。");
        return name switch{
            "varchar" or "nvarchar" or "varbinary" or "char" or "nchar" or "binary"=>$"{name}({(type.MaximumLength is{} length?length.ToString(CultureInfo.InvariantCulture):"max")})",
            "decimal" or "numeric"=>$"{name}({type.Precision??18},{type.Scale??0})",
            "time" or "datetime2" or "datetimeoffset"=>type.Scale is{} scale?$"{name}({scale})":name,
            "float"=>"float",
            "timestamp" or "rowversion"=>"rowversion",
            "xml" when type.XmlSchemaCollectionName is{} collection=>$"xml({(type.IsXmlDocument?"DOCUMENT":"CONTENT")} {Quote(type.XmlSchemaCollectionSchema??"dbo")}.{Quote(collection)})",
            _=>name,
        };
    }

    /// <summary>
    /// 列に付ける照合順序の名前。ほかの製品から取り込んだ列の、後ろの空白を区別する比べ方は SQL Server に無いので、空白のほかが同じ物にする。
    /// 答えを決める比較は、書き出す文が後ろの空白も比べる。
    /// </summary>
    internal static string CollationName(string name)=>name.Equals("Ordinal",StringComparison.OrdinalIgnoreCase)?"Latin1_General_100_BIN2"
        :!name.EndsWith("_NOPAD",StringComparison.OrdinalIgnoreCase)?name
        // Japanese_CS_AS_WS などの古い物は、絵文字がどれも空の文字列と同じになる。
        :(name.StartsWith("Japanese_C",StringComparison.OrdinalIgnoreCase)?"Japanese_XJIS_100_"+name["Japanese_".Length..]:name)[..^"_NOPAD".Length];
    private static bool IsText(DatabaseType type)=>type.SqlTypeName is "varchar" or "nvarchar" or "char" or "nchar" or "text" or "ntext" or "sysname";
    private static string Keys(IReadOnlyList<KeyColumnCatalog> columns)=>string.Join(",",columns.Select(static column=>Quote(column.Name)+(column.IsDescending?" DESC":" ASC")));
    private static string Action(string action)=>action.Replace('_',' ');
    private static string ExistingRowValidation(bool isNotTrusted,bool isDisabled){
        if(isNotTrusted||isDisabled){return "NOCHECK";}
        return "CHECK";
    }
    /// <summary>名前を [] で囲む。</summary>
    public static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
}
