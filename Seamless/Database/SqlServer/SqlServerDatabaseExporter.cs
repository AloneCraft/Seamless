using Seamless.Database.Rdbms;
using System.Collections;
using System.IO;
using System.Data;
using System.Data.Common;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Seamless.Database.Transfer;

namespace Seamless.Database.SqlServer;

/// <summary>
/// SQL Server への書き出しの指定。<see cref="DatabaseName"/> の DB に書き出す(元と違う名前にできる)。
/// 同じ名前の DB があるときは、<see cref="ReplaceExisting"/> が true のときだけ消して作り直す。
/// <see cref="BackupFile"/> を指定すると、消す前にその場所(SQL Server の機械の上のパス)へバックアップを取る。
/// </summary>
public sealed record SqlServerExportOptions(string ConnectionString,string DatabaseName){
    public bool ReplaceExisting{get;init;}
    internal bool SchemaOnly{get;init;}
    internal bool RequireFullText{get;init;}
    public string? BackupFile{get;init;}
    /// <summary>書き出さない表(「スキーマ.表」、SQL の名前)。書き出せない表や、利用者が外すと選んだ表。</summary>
    public IReadOnlyCollection<string> ExcludedTables{get;init;}=[];
    /// <summary>作らないビュー(「スキーマ.ビュー」)。</summary>
    public IReadOnlyCollection<string> ExcludedViews{get;init;}=[];
    /// <summary>新しい DB のファイル(データと記録)を置くフォルダー(SQL Server の機械の上のパス)。無ければ SQL Server の既定の場所。</summary>
    public string? DataDirectory{get;init;}
}

/// <summary>書き出しの結果。表ごとの行数と、作れなかったビュー・トリガーと理由。</summary>
public sealed record SqlServerExportResult(string DatabaseName,IReadOnlyDictionary<string,long> Rows,IReadOnlyList<CompatibilityIssue> Issues,string? Backup);

/// <summary>
/// Seamless の DB を SQL Server へ書き出す。DB を用意し(無ければ作る・あれば確認の上で作り直す)、表と制約を作り、
/// 行を一括で入れ(SqlBulkCopy、IDENTITY の値は保つ)、件数を照合し、外部キー・CHECK・ビュー・トリガーを作る。
/// </summary>
public static partial class SqlServerDatabaseExporter{
    /// <summary>書き出す。<paramref name="database"/> はコンテナ(生成した DB)。</summary>
    public static Task<SqlServerExportResult> ExportAsync(DatabaseContainer database,SeamlessCatalog catalog,SqlServerExportOptions options,IProgress<GeneratedTableLoadProgress>? progress=null,CancellationToken cancellationToken=default)=>
        ExportAsync(database,catalog,options,progress,cancellationToken,null);

    internal static async Task<SqlServerExportResult> ExportAsync(DatabaseContainer database,SeamlessCatalog catalog,SqlServerExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,CancellationToken cancellationToken,Action? finalizing){
        ArgumentNullException.ThrowIfNull(database);ArgumentNullException.ThrowIfNull(catalog);ArgumentNullException.ThrowIfNull(options);
        ValidateDestinationName(options.DatabaseName);
        var plan=Prepare(catalog,options,database.GetType(),cancellationToken);
        if(plan.Script.FullTextStatements.Count!=0){
            var masterSettings=new SqlConnectionStringBuilder(options.ConnectionString){InitialCatalog="master"};
            await using var master=new SqlConnection(masterSettings.ConnectionString);
            await master.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var installed=new SqlCommand("SELECT CONVERT(int,FULLTEXTSERVICEPROPERTY('IsFullTextInstalled'));",master);
            if(await installed.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not 1){
                if(options.RequireFullText){throw new InvalidDataException("出力先のSQL Serverで全文検索を利用できません。");}
                plan=UseFullTextScan(plan);
            }
        }
        var (target,script,tables,objects,issues)=plan;
        var ordered=OrderExportObjects(plan,cancellationToken);
        var encryption=target.ImportedSqlColumnEncryption;
        var encryptedTables=encryption?.Columns.Select(static column=>(column.Schema,column.Table)).ToHashSet()??[];
        var backup=await PrepareDatabaseAsync(options,target.DefaultCollation,target.ImportedSqlMemoryOptions,cancellationToken).ConfigureAwait(false);
        var builder=new SqlConnectionStringBuilder(options.ConnectionString){InitialCatalog=options.DatabaseName};
        if(encryptedTables.Count!=0){builder.ColumnEncryptionSetting=SqlConnectionColumnEncryptionSetting.Disabled;}
        await using var connection=new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection,SqlServerSchemaScript.IndexSessionOptions,cancellationToken).ConfigureAwait(false);
        foreach(var statement in script.Schemas){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var statement in script.AliasTypes){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var statement in script.ColumnEncryptionKeys){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var statement in script.XmlSchemaCollections){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var statement in script.TableTypes){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var statement in script.Sequences){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var item in ordered.Where(static item=>item.BeforeData)){
            await ExecuteRestoreObjectAsync(connection,item,cancellationToken).ConfigureAwait(false);
        }
        if(encryption is not null){
            var restored=await SqlServerColumnEncryptionReader.ReadAsync(connection,cancellationToken).ConfigureAwait(false);
            if(!SqlServerColumnEncryptionReader.Matches(encryption,restored)){
                throw new InvalidDataException("復元先の列暗号化定義が原本と一致しません。暗号化された行の書き出しを中止しました。");
            }
        }
        // 行は DB の読み取りの入口(BeginRead)から、同じ時点の中身を読む。
        var rows=new Dictionary<string,long>(StringComparer.Ordinal);
        if(!options.SchemaOnly){
            var read=database.GetType().GetMethod("BeginRead",[typeof(CancellationToken)])??throw new InvalidOperationException("DB に読み取りの入口(BeginRead)がありません。");
            using(global::Seamless.Collections.Tsavorite.Scans.Lookup.RequestSequential())
            using(var reader=(IDisposable)read.Invoke(database,[cancellationToken])!){
                foreach(var table in tables){
                    cancellationToken.ThrowIfCancellationRequested();
                    var catalogTable=target.Schemas.Single(schema=>schema.Name==table.Schema).Tables.Single(item=>item.Name==table.Name);
                    var source=(IEnumerable)Path(reader,table.ObjectName);
                    // 計算列と rowversion は SQL Server が値を作るので入れない。
                    var columns=table.Columns.Where(column=>catalogTable.Columns.Single(item=>item.Name==column.Name) is{ComputedDefinition:null} item&&item.Type.SqlTypeName is not ("timestamp" or "rowversion")).ToArray();
                    var dataOptions=SqlBulkCopyOptions.KeepIdentity|SqlBulkCopyOptions.KeepNulls;
                    if(encryptedTables.Contains((table.Schema,table.Name))){dataOptions|=SqlBulkCopyOptions.AllowEncryptedValueModifications;}
                    if(catalogTable.MemoryOptimized is null){dataOptions|=SqlBulkCopyOptions.TableLock;}
                    using var bulk=new SqlBulkCopy(connection,dataOptions,null){
                        DestinationTableName=SqlServerSchemaScript.Quote(table.Schema)+"."+SqlServerSchemaScript.Quote(table.Name),
                        BulkCopyTimeout=0,
                        BatchSize=10_000,
                    };
                    foreach(var column in columns){bulk.ColumnMappings.Add(column.Name,column.Name);}
                    using var data=new RowReader(source,columns,progress,table.Schema+"."+table.Name);
                    await bulk.WriteToServerAsync(data,cancellationToken).ConfigureAwait(false);
                    rows[table.Schema+"."+table.Name]=data.Count;
                    progress?.Report(new(table.Schema+"."+table.Name,data.Count,true));
                }
            }
        }
        // 件数を照合する。
        finalizing?.Invoke();
        foreach(var (name,count) in rows){
            var parts=name.Split('.',2);
            await using var command=new SqlCommand($"SELECT COUNT_BIG(*) FROM {SqlServerSchemaScript.Quote(parts[0])}.{SqlServerSchemaScript.Quote(parts[1])};",connection){CommandTimeout=0};
            var actual=(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            if(actual!=count){throw new InvalidDataException($"表 {name} の件数が合いません。書いた {count} 件、SQL Server {actual} 件。");}
        }
        foreach(var statement in script.Constraints){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var statement in script.TemporalStatements){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var statement in script.FullTextStatements){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var item in ordered.Where(static item=>!item.BeforeData)){
            await ExecuteRestoreObjectAsync(connection,item,cancellationToken).ConfigureAwait(false);
        }
        foreach(var statement in script.Triggers){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var statement in script.SequenceStates){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var statement in script.DatabaseTriggers){await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);}
        foreach(var statement in ExportAccessStatements(target,objects)){
            await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);
        }
        return new(options.DatabaseName,rows,issues,backup);
    }

    internal sealed record ExportPlan(DatabaseCatalog Target,SqlServerSchemaScript Script,ExportTable[] Tables,
        (ExportSourceDefinition Definition,CompatibilityObjectKind Kind)[] Objects,List<CompatibilityIssue> Issues);

    private static ExportPlan UseFullTextScan(ExportPlan plan){
        var fullText=plan.Target.ImportedSqlFullText!;
        if(fullText.Indexes.Any(static index=>(index.Schema,index.Table) is not
            (("HumanResources","JobCandidate") or ("Production","ProductReview") or ("Production","Document")))){
            throw new InvalidDataException("書き出し先に全文検索機能がなく、対象の索引を全行走査へ切り替えられません。");
        }
        var objects=plan.Objects.Select(item=>(SqlServerFullTextScan.Rewrite(item.Definition,plan.Target),item.Kind)).ToArray();
        var issues=new List<CompatibilityIssue>(plan.Issues){
            new(CompatibilityObjectKind.Constraint,"","",null,"FULLTEXT_SCAN",
                "全文索引を作成せず、履歴書の検索手続きは保存された XML のテキストを全行走査します。語形変化・類義語の展開と関連度計算は省略します。",[])
        };
        return plan with{Script=plan.Script with{FullTextStatements=[]},Objects=objects,Issues=issues};
    }

    internal static ExportPlan Prepare(SeamlessCatalog catalog,SqlServerExportOptions options,Type? database=null,CancellationToken cancellationToken=default,ICollection<string>? previewErrors=null){
        var excludedTables=new HashSet<string>(options.ExcludedTables,StringComparer.OrdinalIgnoreCase);
        var excludedViews=new HashSet<string>(options.ExcludedViews,StringComparer.OrdinalIgnoreCase);
        var tables=catalog.Tables.Where(table=>!excludedTables.Contains(table.Schema+"."+table.Name)).ToArray();
        var blocked=tables.Where(static table=>table.Blocked).Select(static table=>table.Schema+"."+table.Name).ToArray();
        if(blocked.Length>0){throw new InvalidOperationException("書き出せない表があります。回避策を選ぶか、外してください: "+string.Join(", ",blocked));}
        var exportCatalog=WithoutSourceAccessRestrictions(catalog.Catalog);
        var target=Filter(database is null?exportCatalog:Compilation.PublishedSqlObjects.BindAuthoredTableRules(database,exportCatalog,cancellationToken),excludedTables);
        var required=catalog.Views.Where(v=>!excludedViews.Contains(v.Schema+"."+v.Name)).Select(v=>(v.Schema,v.Name)).ToArray();
        if(database is null&&(required.Length>0||catalog.Routines.Count>0)){throw new InvalidDataException("書き出しには公開 DB の C# 定義が必要です。");}
        var objects=database is null?[]:Compilation.PublishedSqlObjects.ReadObjects(database,target,required,catalog.Routines.Select(r=>(r.Schema,r.Name)),cancellationToken,excludedViews,previewErrors).ToArray();
        var objectSchemas=objects.Select(item=>item.Definition.Schema)
            .Except(target.Schemas.Select(schema=>schema.Name),StringComparer.Ordinal).Order(StringComparer.Ordinal);
        target=target with{Schemas=[..target.Schemas,..objectSchemas.Select(name=>new SchemaCatalog(name,[]))]};
        var script=SqlServerSchemaScript.Create(target,deferPrimaryKeys:true);
        var issues=catalog.Issues.ToList();
        foreach(var table in catalog.Tables.Where(table=>excludedTables.Contains(table.Schema+"."+table.Name))){
            issues.Add(new(CompatibilityObjectKind.Table,table.Schema,table.Name,null,"EXCLUDED_TABLE","利用者の指定で表を外しました。",[]));
        }
        foreach(var view in catalog.Views.Where(view=>excludedViews.Contains(view.Schema+"."+view.Name))){
            issues.Add(new(CompatibilityObjectKind.View,view.Schema,view.Name,null,"EXCLUDED_VIEW","利用者の指定でビューを外しました。",[]));
        }
        foreach(var schema in catalog.Catalog.Schemas){
            foreach(var table in schema.Tables.Where(table=>!excludedTables.Contains(schema.Name+"."+table.Name))){
                foreach(var key in table.ForeignKeys.Where(key=>excludedTables.Contains(key.ReferencedSchema+"."+key.ReferencedTable))){
                    issues.Add(new(CompatibilityObjectKind.Constraint,schema.Name,table.Name,null,"EXCLUDED_FOREIGN_KEY",
                        $"参照先 {key.ReferencedSchema}.{key.ReferencedTable} を外したため、外部キー {key.Name} を作れません。",[]));
                }
            }
        }
        if(target.ImportedSqlAliases is{} importedTypes){issues.AddRange(importedTypes.TableTypeIssues());}
        issues.AddRange(script.TemporalIssues);
        issues.AddRange(script.IndexIssues);
        issues.AddRange(script.DatabaseTriggerIssues);
        issues.AddRange(script.TriggerIssues);
        var failures=issues.Where(issue=>!issue.Code.StartsWith("EXCLUDED_",StringComparison.Ordinal)&&
            !excludedTables.Contains(issue.Schema+"."+issue.Name)&&!excludedViews.Contains(issue.Schema+"."+issue.Name)).ToArray();
        if(failures.Length>0){throw new InvalidDataException(string.Join("\n",failures.Select(i=>$"{i.Schema}.{i.Name} {i.Column} — {i.Difference}")));}
        return new(target,script,tables,objects,issues);
    }

    internal static DatabaseCatalog WithoutSourceAccessRestrictions(DatabaseCatalog catalog)=>catalog with{
        ImportedSqlDatabaseSecurity=null,
        ImportedSqlSecurityPolicies=null,
    };

    internal static IEnumerable<string> ExportAccessStatements(DatabaseCatalog catalog,IEnumerable<(ExportSourceDefinition Definition,CompatibilityObjectKind Kind)> objects){
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                yield return Grant("SELECT, INSERT, UPDATE, DELETE",schema.Name,table.Name);
            }
        }
        foreach(var (definition,kind) in objects){
            switch(kind){
                case CompatibilityObjectKind.View:
                case CompatibilityObjectKind.TableFunction:
                    yield return Grant("SELECT",definition.Schema,definition.Name);
                    break;
                case CompatibilityObjectKind.ScalarFunction:
                    yield return Grant("EXECUTE",definition.Schema,definition.Name);
                    break;
            }
        }

        static string Grant(string permissions,string schema,string name)
            =>$"GRANT {permissions} ON OBJECT::{SqlServerSchemaScript.Quote(schema)}.{SqlServerSchemaScript.Quote(name)} TO [public];";
    }

    // 書き出さない表を目録から外す。外した表を参照する外部キーは作れないので、それも外す。
    private static DatabaseCatalog Filter(DatabaseCatalog catalog,HashSet<string> excluded){
        var schemas=catalog.Schemas.Select(schema=>new SchemaCatalog(schema.Name,schema.Tables.Where(table=>!excluded.Contains(schema.Name+"."+table.Name)).Select(table=>
            new TableCatalog(table.Name,table.Columns,table.PrimaryKey,table.UniqueKeys,table.ForeignKeys.Where(key=>!excluded.Contains(key.ReferencedSchema+"."+key.ReferencedTable)).ToArray(),table.CheckConstraints,table.Triggers){
                CreateDate=table.CreateDate,SecondaryIndexes=table.SecondaryIndexes,TemporalPeriod=table.TemporalPeriod,
                AdditionalIndexes=table.AdditionalIndexes,MemoryOptimized=table.MemoryOptimized
            }).ToArray())).ToArray();
        var encryption=catalog.ImportedSqlColumnEncryption;
        if(encryption is not null){
            encryption=encryption with{Columns=encryption.Columns.Where(column=>!excluded.Contains(column.Schema+"."+column.Table)).ToArray()};
        }
        var fullText=catalog.ImportedSqlFullText;
        if(fullText is not null){fullText=fullText with{Indexes=fullText.Indexes.Where(index=>!excluded.Contains(index.Schema+"."+index.Table)).ToArray()};}
        return catalog with{Schemas=schemas,ImportedSqlColumnEncryption=encryption,ImportedSqlFullText=fullText};
    }

    // DB を用意する。無ければ作る。あれば、作り直す指定のときだけ、(指定があれば)バックアップを取ってから消して作る。
    private static async Task<string?> PrepareDatabaseAsync(SqlServerExportOptions options,string? defaultCollation,SqlMemoryOptimizedDatabase? memoryOptions,CancellationToken cancellationToken){
        if(defaultCollation is not null&&(defaultCollation.Length is 0 or >128||defaultCollation.Any(static character=>!char.IsAsciiLetterOrDigit(character)&&character!='_'))){
            throw new InvalidDataException("SQL Server の既定の照合順序名が正しくありません。");
        }
        var builder=new SqlConnectionStringBuilder(options.ConnectionString){InitialCatalog="master"};
        await using var master=new SqlConnection(builder.ConnectionString);
        await master.OpenAsync(cancellationToken).ConfigureAwait(false);
        var name=SqlServerSchemaScript.Quote(options.DatabaseName);
        await using(var exists=new SqlCommand("SELECT database_id,source_database_id FROM sys.databases WHERE database_id=DB_ID(@name);",master)){
            exists.Parameters.AddWithValue("@name",options.DatabaseName);
            bool found;
            await using(var reader=await exists.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)){
                found=await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                if(found&&(reader.GetInt32(0)<=4||!reader.IsDBNull(1))){
                    throw new InvalidOperationException($"システム DB またはスナップショットには書き出せません: {options.DatabaseName}");
                }
            }
            string? backup=null;
            if(found){
                if(!options.ReplaceExisting){throw new InvalidOperationException($"SQL Server に DB '{options.DatabaseName}' が既にあります。置き換えるか、別の名前を指定してください。");}
                if(options.BackupFile is{} file){
                    await ExecuteAsync(master,$"BACKUP DATABASE {name} TO DISK=N'{file.Replace("'","''",StringComparison.Ordinal)}' WITH COPY_ONLY,INIT;",cancellationToken).ConfigureAwait(false);
                    backup=file;
                }
                await ExecuteAsync(master,$"ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {name};",cancellationToken).ConfigureAwait(false);
            }
            var create=$"CREATE DATABASE {name}";
            if(options.DataDirectory is{} directory){
                static string Literal(string text)=>"N'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
                var data=global::System.IO.Path.Combine(directory,options.DatabaseName+".mdf");var log=global::System.IO.Path.Combine(directory,options.DatabaseName+"_log.ldf");
                create+=$" ON PRIMARY (NAME={Literal(options.DatabaseName+"_data")},FILENAME={Literal(data)}) LOG ON (NAME={Literal(options.DatabaseName+"_log")},FILENAME={Literal(log)})";
            }
            if(defaultCollation is not null){create+=" COLLATE "+defaultCollation;}
            await ExecuteAsync(master,create+";",cancellationToken).ConfigureAwait(false);
            if(memoryOptions is not null){
                await using var path=new SqlCommand("SELECT physical_name FROM sys.master_files WHERE database_id=DB_ID(@name) AND file_id=1;",master);
                path.Parameters.AddWithValue("@name",options.DatabaseName);
                if(await path.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string dataFile){
                    throw new InvalidDataException("SQL Server が復元先データファイルの保存先を返さなかった。");
                }
                foreach(var statement in SqlServerSchemaScript.MemoryFileGroupStatements(memoryOptions,options.DatabaseName,dataFile)){
                    await ExecuteAsync(master,statement,cancellationToken).ConfigureAwait(false);
                }
            }
            return backup;
        }
    }

    internal static void ValidateDestinationName(string name){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if(name.Length>128||name.Contains('\0')){throw new ArgumentException("SQL Server の DB 名が正しくありません。",nameof(name));}
        if(name.Equals("master",StringComparison.OrdinalIgnoreCase)||name.Equals("tempdb",StringComparison.OrdinalIgnoreCase)
            ||name.Equals("model",StringComparison.OrdinalIgnoreCase)||name.Equals("msdb",StringComparison.OrdinalIgnoreCase)){
            throw new ArgumentException($"システム DB には書き出せません: {name}",nameof(name));
        }
    }

    private static async Task ExecuteRestoreObjectAsync(SqlConnection connection,SchemaScriptObject item,CancellationToken cancellationToken){
        try{
            foreach(var statement in item.Statements()){
                await ExecuteAsync(connection,statement,cancellationToken).ConfigureAwait(false);
            }
        }
        catch(SqlException error){throw new InvalidDataException($"{item.Schema}.{item.Name} — {error.Message}",error);}
    }

    private static object Path(object root,string path){
        var current=root;
        foreach(var segment in path.Split('.')){
            var property=current.GetType().GetProperty(segment,BindingFlags.Public|BindingFlags.Instance)??throw new MissingMemberException(current.GetType().FullName,segment);
            current=property.GetValue(current)??throw new InvalidDataException($"表 '{path}' をたどる途中の '{segment}' が null です。");
        }
        return current;
    }

    private static async Task ExecuteAsync(SqlConnection connection,string sql,CancellationToken cancellationToken){
        await using var command=new SqlCommand(sql,connection){CommandTimeout=0};
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // 行の型の値を、SqlBulkCopy が読める値(SQL の型に合う .NET の型)にして渡す。
    private sealed class RowReader(IEnumerable source,IReadOnlyList<ExportColumn> columns,IProgress<GeneratedTableLoadProgress>? progress,string name):DbDataReader{
        private readonly IEnumerator rows=source.GetEnumerator();
        private readonly object?[] values=new object?[columns.Count];
        private PropertyInfo[]? properties;
        public long Count{get;private set;}
        public override bool Read(){
            if(!this.rows.MoveNext()){return false;}
            var row=this.rows.Current!;
            this.properties??=columns.Select(column=>row.GetType().GetProperty(column.PropertyName,BindingFlags.Public|BindingFlags.Instance)!).ToArray();
            for(var index=0;index<this.values.Length;index++){this.values[index]=Value(this.properties[index].GetValue(row));}
            this.Count++;
            if(progress is not null&&this.Count%10_000==0){progress.Report(new(name,this.Count,false));}
            return true;
        }
        private static object? Value(object? value)=>value switch{
            null=>DBNull.Value,
            DateOnly date=>date.ToDateTime(TimeOnly.MinValue),
            TimeOnly time=>time.ToTimeSpan(),
            ulong number=>(decimal)number,
            uint number=>(long)number,
            ushort number=>(int)number,
            sbyte number=>(short)number,
            char character=>character.ToString(),
            SqlXmlValue xml=>xml.ToString(),
            ISchemaXmlValue xml=>xml.Value.ToString(),
            Types.Money money=>(decimal)money,
            Types.SmallMoney smallMoney=>(decimal)smallMoney,
            Types.IFixedDecimal fixedDecimal=>fixedDecimal.Value,
            Microsoft.SqlServer.Types.SqlHierarchyId or Microsoft.SqlServer.Types.SqlGeometry or Microsoft.SqlServer.Types.SqlGeography
                =>(object?)Functions.SqlServerUdtBinary.ToBinary(value)??DBNull.Value,
            Enum item=>Value(Convert.ChangeType(item,Enum.GetUnderlyingType(item.GetType()),global::System.Globalization.CultureInfo.InvariantCulture)),
            // bit(Seamless.Database.SqlServer.Types.Bit)と固定容量の文字列は、SQL の値へ直す。
            Types.Bit bit=>(bool)bit,
            global::Seamless.Collections.IFixedText text=>text.ToString(),
            _=>value,
        };
        public override int FieldCount=>columns.Count;
        public override object GetValue(int ordinal)=>this.values[ordinal]!;
        public override string GetName(int ordinal)=>columns[ordinal].Name;
        public override int GetOrdinal(string name){for(var index=0;index<columns.Count;index++){if(columns[index].Name==name){return index;}}throw new IndexOutOfRangeException(name);}
        public override bool IsDBNull(int ordinal)=>this.values[ordinal] is DBNull;
        public override int GetValues(object[] values){Array.Copy(this.values,values,this.values.Length);return this.values.Length;}
        public override object this[int ordinal]=>this.GetValue(ordinal);
        public override object this[string name]=>this.GetValue(this.GetOrdinal(name));
        public override bool HasRows=>true;
        public override bool IsClosed=>false;
        public override int RecordsAffected=>-1;
        public override int Depth=>0;
        public override bool NextResult()=>false;
        public override Type GetFieldType(int ordinal)=>this.values[ordinal]?.GetType()??typeof(object);
        public override string GetDataTypeName(int ordinal)=>this.GetFieldType(ordinal).Name;
        public override bool GetBoolean(int ordinal)=>(bool)this.values[ordinal]!;
        public override byte GetByte(int ordinal)=>(byte)this.values[ordinal]!;
        // 少しずつ読む形(バッファが null なら全体の長さを返す)。値は1行分を持っているので、そこから写す。
        public override long GetBytes(int ordinal,long dataOffset,byte[]? buffer,int bufferOffset,int length)=>Copy((byte[])this.values[ordinal]!,dataOffset,buffer,bufferOffset,length);
        public override char GetChar(int ordinal)=>(char)this.values[ordinal]!;
        public override long GetChars(int ordinal,long dataOffset,char[]? buffer,int bufferOffset,int length)=>Copy(((string)this.values[ordinal]!).ToCharArray(),dataOffset,buffer,bufferOffset,length);
        private static long Copy<T>(T[] source,long offset,T[]? buffer,int bufferOffset,int length){
            if(buffer is null){return source.Length;}
            var count=(int)Math.Max(0,Math.Min(length,source.Length-offset));
            Array.Copy(source,offset,buffer,bufferOffset,count);
            return count;
        }
        public override DateTime GetDateTime(int ordinal)=>(DateTime)this.values[ordinal]!;
        public override decimal GetDecimal(int ordinal)=>(decimal)this.values[ordinal]!;
        public override double GetDouble(int ordinal)=>(double)this.values[ordinal]!;
        public override float GetFloat(int ordinal)=>(float)this.values[ordinal]!;
        public override Guid GetGuid(int ordinal)=>(Guid)this.values[ordinal]!;
        public override short GetInt16(int ordinal)=>(short)this.values[ordinal]!;
        public override int GetInt32(int ordinal)=>(int)this.values[ordinal]!;
        public override long GetInt64(int ordinal)=>(long)this.values[ordinal]!;
        public override string GetString(int ordinal)=>(string)this.values[ordinal]!;
        public override IEnumerator GetEnumerator()=>throw new NotSupportedException();
        protected override void Dispose(bool disposing){if(disposing){(this.rows as IDisposable)?.Dispose();}base.Dispose(disposing);}
    }
}
