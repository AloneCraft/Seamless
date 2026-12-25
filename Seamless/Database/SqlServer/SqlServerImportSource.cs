using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;
using System.Reflection;
using System.Text;

namespace Seamless.Database.SqlServer;

public sealed class SqlServerImportSource:Transfer.IExternalImportSource {
    private readonly SqlConnection connection;
    private readonly CancellationToken cancellationToken;
    private readonly IReadOnlySet<(string Schema,string Table,string Column)> encryptedColumns;
    private readonly IReadOnlySet<(string Schema,string Table)> memoryOptimizedTables;
    private readonly SqlTransaction transaction;
    private readonly IReadOnlyDictionary<string,GeneratedTableBinding> tables;
    private readonly Dictionary<string,long> rowsReadByTable=new(StringComparer.Ordinal);
    private Dictionary<(string Schema,string Table),string>? staged;
    private Func<bool>? interruptRead;
    private bool disposed;
    private bool completed;

    public long RowsRead { get; private set; }
    internal long CapturedRows{get;private set;}
    long Transfer.IExternalImportSource.CapturedRows=>this.CapturedRows;
    public IReadOnlyDictionary<string,long> RowsReadByTable=>this.rowsReadByTable;

    public SqlServerImportSource(string connectionString,IEnumerable<GeneratedTableBinding> tables,bool consistentRead=false):this(connectionString,tables,consistentRead,CancellationToken.None){}
    internal SqlServerImportSource(string connectionString,IEnumerable<GeneratedTableBinding> tables,bool consistentRead,CancellationToken cancellationToken) {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(tables);
        this.tables=tables.ToDictionary(static table=>table.ObjectName,StringComparer.Ordinal);
        var settings=new SqlConnectionStringBuilder(connectionString){ColumnEncryptionSetting=SqlConnectionColumnEncryptionSetting.Disabled};
        this.connection=new(settings.ConnectionString);
        this.cancellationToken=cancellationToken;
        try {
            this.connection.OpenAsync(cancellationToken).GetAwaiter().GetResult();
            this.encryptedColumns=ReadEncryptedColumns(this.connection);
            this.memoryOptimizedTables=ReadMemoryOptimizedTables(this.connection);
            var isolation=SelectIsolationLevel(this.memoryOptimizedTables.Count>0);
            if(consistentRead){using var check=this.connection.CreateCommand();check.CommandText="SELECT snapshot_isolation_state FROM sys.databases WHERE database_id=DB_ID();";var snapshot=Convert.ToInt32(check.ExecuteScalar())==1;isolation=IsolationLevel.Serializable;if(snapshot&&this.memoryOptimizedTables.Count==0){isolation=IsolationLevel.Snapshot;}}
            this.transaction=this.connection.BeginTransaction(isolation);
            if(consistentRead&&this.memoryOptimizedTables.Count>0){
                // Hekatonはsession SNAPSHOTを拒否する。全disk表のS lock取得後、mem表は同一txのSNAPSHOTで読む。
                foreach(var table in this.tables.Values.Where(t=>!this.memoryOptimizedTables.Contains((t.SourceSchema,t.SourceTable))).OrderBy(t=>t.SourceSchema,StringComparer.Ordinal).ThenBy(t=>t.SourceTable,StringComparer.Ordinal)){
                    using var hold=this.connection.CreateCommand();hold.Transaction=this.transaction;hold.CommandTimeout=0;hold.CommandText="SELECT COUNT_BIG(*) FROM "+Quote(table.SourceSchema)+"."+Quote(table.SourceTable)+" WITH (TABLOCK,HOLDLOCK);";hold.ExecuteScalarAsync(cancellationToken).GetAwaiter().GetResult();
                }
            }
        } catch {
            this.connection.Dispose();
            throw;
        }
    }

    public IEnumerable<TRecord> ReadTable<TRecord>(global::Seamless.Database.System.Keys.DatabaseObject key) {
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(!this.tables.TryGetValue(key.Name,out var table)) {
            throw new KeyNotFoundException($"SQL Server table binding '{key.Name}' was not found.");
        }
        return this.Read<TRecord>(table);
    }

    private IEnumerable<TRecord> Read<TRecord>(GeneratedTableBinding table) {
        if(!this.rowsReadByTable.TryAdd(table.ObjectName,0)) {
            throw new InvalidOperationException($"SQL Server table '{table.ObjectName}' was read more than once during one import.");
        }
        // [行の作り方] 生成した行は、生成コンストラクターの列名の一覧から作る(キーの型とキー以外の列を受け取る)。手書きの行は列と同じ数の引数のコンストラクター。
        var shape=global::Seamless.Database.GeneratedRecordShape.TryCreate(typeof(TRecord));
        global::System.Reflection.ConstructorInfo? constructor=null;Type[] targetTypes;
        var ordinals=table.Columns.Select(static(column,index)=>(column.PropertyName,index)).ToDictionary(static item=>item.PropertyName,static item=>item.index,StringComparer.Ordinal);
        if(shape is null){constructor=FindConstructor<TRecord>(table.Columns.Count);targetTypes=constructor.GetParameters().Select(static parameter=>parameter.ParameterType).ToArray();}
        else{targetTypes=table.Columns.Select(column=>typeof(TRecord).GetProperty(column.PropertyName)?.PropertyType??throw new InvalidOperationException($"Record type '{typeof(TRecord)}' has no column '{column.PropertyName}'.")).ToArray();}
        using var command=this.connection.CreateCommand();
        command.Transaction=this.completed?null:this.transaction;
        if(this.staged is not null&&!this.staged.ContainsKey((table.SourceSchema,table.SourceTable))){yield break;}
        command.CommandText=this.staged is not null
            ?"SELECT "+string.Join(",",table.Columns.Where(column=>!column.IsSynthetic).Select(column=>Quote(column.SourceName)))+" FROM "+this.staged[(table.SourceSchema,table.SourceTable)]+" ORDER BY "+CaptureOrdinal(table)
            :CreateSelect(
            table,
            this.memoryOptimizedTables.Contains((table.SourceSchema,table.SourceTable)),
            this.encryptedColumns);
        this.cancellationToken.ThrowIfCancellationRequested();
        using var reader=command.ExecuteReaderAsync(CommandBehavior.SequentialAccess,this.cancellationToken).GetAwaiter().GetResult();
        using var registration=this.cancellationToken.Register(command.Cancel);
        var rowId=0L;
        while(ReadNext()) {
            this.cancellationToken.ThrowIfCancellationRequested();
            var values=new object?[table.Columns.Count];
            var sourceIndex=0;
            for(var index=0;index<values.Length;index++) {
                if(table.Columns[index].IsSynthetic){values[index]=checked(++rowId);continue;}
                var readerIndex=sourceIndex++;
                if(reader.IsDBNull(readerIndex)) {
                    values[index]=null;
                    continue;
                }
                var value=reader.GetValue(readerIndex);
                try {
                    values[index]=ConvertValue(value,targetTypes[index]);
                } catch(Exception exception) when(exception is InvalidCastException or FormatException or OverflowException) {
                    throw new InvalidOperationException(
                        $"SQL Server value '{table.SourceSchema}.{table.SourceTable}.{table.Columns[index].SourceName}' "
                        +$"could not be converted from '{value.GetType()}' to '{targetTypes[index]}'.",
                        exception);
                }
            }
            TRecord record;
            if(shape is null){record=(TRecord)constructor!.Invoke(values);}
            else{record=(TRecord)shape.Create(name=>values[ordinals[name]]);}
            this.RowsRead++;
            this.rowsReadByTable[table.ObjectName]++;
            yield return record;
        }
        this.cancellationToken.ThrowIfCancellationRequested();
        bool ReadNext(){
            if(this.interruptRead?.Invoke()==true){throw new OperationCanceledException("取り込みを中断しました。");}
            try{return reader.Read();}
            catch(SqlException)when(this.cancellationToken.IsCancellationRequested){throw new OperationCanceledException(this.cancellationToken);}
        }
    }

    public IEnumerable<object?[]> ReadVerificationRows(GeneratedTableBinding table)=>this.ReadVerificationSql(CreateSelect(table,this.memoryOptimizedTables.Contains((table.SourceSchema,table.SourceTable)),this.encryptedColumns));

    void Transfer.IExternalImportSource.StageForImport(DatabaseCatalog catalog,Func<bool> stop,Action<string,long> progress,CancellationToken token,Action<string>? completed)=>
        this.StageForImport(catalog,stop,progress,token,completed);
    // 接続専用の一時表に確定したバッチだけを残す。利用者の判断を待つ前に元DBの読み取り取引を閉じる。
    internal void StageForImport(DatabaseCatalog catalog,Func<bool> stop,Action<string,long> progress,CancellationToken token,Action<string>? completed=null){
        this.staged=new();
        foreach(var binding in this.tables.Values){
            token.ThrowIfCancellationRequested();
            if(stop()){break;}
            var address=(binding.SourceSchema,binding.SourceTable);
            var columns=binding.Columns.Where(column=>!column.IsSynthetic).ToArray();
            var names=string.Join(",",columns.Select(column=>Quote(column.SourceName)));
            var fields=string.Join(",",columns.Select(column=>{
                var name=Quote(column.SourceName);
                // 元 DB の XML スキーマを tempdb から参照できないため、一時表ではスキーマ指定を外す。
                if(column.Type.XmlSchemaCollectionName is not null){return "CONVERT(xml,src."+name+") AS "+name;}
                return column.Type.Kind==DatabaseTypeKind.Binary&&!this.encryptedColumns.Contains((address.SourceSchema,address.SourceTable,column.SourceName))
                    ?"CONVERT(varbinary(max),src."+name+") AS "+name:"src."+name;
            }));
            var source=Quote(address.SourceSchema)+"."+Quote(address.SourceTable)+" AS src"+(this.memoryOptimizedTables.Contains(address)?" WITH (SNAPSHOT)":"");
            var target="#seamless_"+this.staged.Count.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
            using var command=this.connection.CreateCommand();
            command.Transaction=this.transaction;
            command.CommandTimeout=0;
            // UNION ALL の結果列には IDENTITY 属性が付かず、元の採番値をそのまま挿入できる。
            var ordinal=CaptureOrdinal(binding);
            command.CommandText="SELECT TOP (0) "+fields+",CONVERT(bigint,0) AS "+ordinal+" INTO "+target+" FROM "+source+" UNION ALL SELECT "+fields+",CONVERT(bigint,0) FROM "+source+" WHERE 1=0";
            command.ExecuteNonQueryAsync(token).GetAwaiter().GetResult();
            this.staged.Add(address,target);
            var primary=catalog.Schemas.Single(s=>s.Name==address.SourceSchema).Tables.SingleOrDefault(t=>t.Name==address.SourceTable)?.PrimaryKey;
            var keys=primary?.Columns.Select(key=>Quote(key.Name)).ToArray()??[];
            // キーのない表は一文で読み、途中で行順が変わるページングを避ける。
            string order=string.Join(",",keys.Select(key=>"src."+key));
            long total=0;
            const int batch=4096;
            var finished=false;
            do{
                token.ThrowIfCancellationRequested();
                if(stop()){break;}
                var rowOrder=keys.Length==0?"(SELECT NULL)":order;
                var query="INSERT INTO "+target+" ("+names+","+ordinal+") SELECT "+fields+",ROW_NUMBER() OVER (ORDER BY "+rowOrder+") FROM "+source;
                if(keys.Length!=0){
                    query+=" ORDER BY "+order+" OFFSET "+total.ToString(global::System.Globalization.CultureInfo.InvariantCulture)+" ROWS FETCH NEXT 4096 ROWS ONLY";
                }
                command.CommandText=query+"; SELECT ROWCOUNT_BIG()";
                long copied=Convert.ToInt64(command.ExecuteScalarAsync(token).GetAwaiter().GetResult());
                total=checked(total+copied);
                this.CapturedRows=checked(this.CapturedRows+copied);
                progress(binding.ObjectName,total);
                if(keys.Length==0||copied<batch){finished=true;break;}
            }while(true);
            if(finished){completed?.Invoke(binding.ObjectName);}
        }
        this.Complete();
    }

    private static string CaptureOrdinal(GeneratedTableBinding binding){
        var name="__SeamlessImportOrdinal";
        while(binding.Columns.Any(column=>column.SourceName.Equals(name,StringComparison.OrdinalIgnoreCase))){name+="_";}
        return Quote(name);
    }

    void Transfer.IExternalImportSource.InterruptCapturedReadWhen(Func<bool> interrupt)=>this.InterruptCapturedReadWhen(interrupt);
    internal void InterruptCapturedReadWhen(Func<bool> interrupt)=>this.interruptRead=interrupt;

    void Transfer.IExternalImportSource.KeepReadPrefix(CancellationToken token)=>this.KeepReadPrefix(token);
    internal void KeepReadPrefix(CancellationToken token){
        if(this.staged is null||!this.completed){throw new InvalidOperationException("取り込むための行が確定していません。");}
        this.interruptRead=null;
        foreach(var binding in this.tables.Values){
            if(!this.staged.TryGetValue((binding.SourceSchema,binding.SourceTable),out var table)){continue;}
            using var command=this.connection.CreateCommand();
            command.CommandTimeout=0;
            command.CommandText="DELETE FROM "+table+" WHERE "+CaptureOrdinal(binding)+">@rows";
            command.Parameters.Add("@rows",SqlDbType.BigInt).Value=this.rowsReadByTable.GetValueOrDefault(binding.ObjectName);
            command.ExecuteNonQueryAsync(token).GetAwaiter().GetResult();
        }
        this.CapturedRows=this.RowsRead;
        this.rowsReadByTable.Clear();
        this.RowsRead=0;
    }

    long Transfer.IExternalImportSource.MissingReferences(string schema,string table,ForeignKeyCatalog key,CancellationToken token)=>this.MissingReferences(schema,table,key,token);
    internal long MissingReferences(string schema,string table,ForeignKeyCatalog key,CancellationToken token){
        if(!this.completed||this.staged is null){throw new InvalidOperationException("取り込み範囲が確定していません。");}
        if(!this.staged.TryGetValue((schema,table),out var child)){return 0;}
        var required=string.Join(" AND ",key.Columns.Select(pair=>"c."+Quote(pair.Column)+" IS NOT NULL"));
        var sql="SELECT COUNT_BIG(*) FROM "+child+" AS c WHERE "+required;
        if(this.staged.TryGetValue((key.ReferencedSchema,key.ReferencedTable),out var parent)){
            var match=string.Join(" AND ",key.Columns.Select(pair=>"p."+Quote(pair.ReferencedColumn)+"=c."+Quote(pair.Column)));
            sql+=" AND NOT EXISTS(SELECT 1 FROM "+parent+" AS p WHERE "+match+")";
        }
        using var command=this.connection.CreateCommand();
        command.CommandTimeout=0;
        command.CommandText=sql;
        return Convert.ToInt64(command.ExecuteScalarAsync(token).GetAwaiter().GetResult());
    }
    public IEnumerable<object?[]> ReadVerificationSql(string sql){
        ObjectDisposedException.ThrowIf(this.disposed,this);using var command=this.connection.CreateCommand();command.Transaction=this.transaction;command.CommandText=sql;command.CommandTimeout=0;using var reader=command.ExecuteReader(CommandBehavior.SequentialAccess);
        while(reader.Read()){var row=new object?[reader.FieldCount];for(var i=0;i<row.Length;i++){if(!reader.IsDBNull(i)){row[i]=reader.GetValue(i);}}yield return row;}
    }

    private static ConstructorInfo FindConstructor<TRecord>(int parameterCount) {
        var constructors=typeof(TRecord).GetConstructors(BindingFlags.Instance|BindingFlags.Public);
        return constructors.SingleOrDefault(constructor=>constructor.GetParameters().Length==parameterCount)
            ??throw new InvalidOperationException(
                $"Record type '{typeof(TRecord)}' does not have one public constructor with {parameterCount} parameters.");
    }

    internal static IsolationLevel SelectIsolationLevel(bool containsMemoryOptimizedTables)=>
        containsMemoryOptimizedTables?IsolationLevel.ReadCommitted:IsolationLevel.Snapshot;

    internal static string CreateSelect(GeneratedTableBinding table,bool isMemoryOptimized)=>
        CreateSelect(table,isMemoryOptimized,new HashSet<(string Schema,string Table,string Column)>());

    internal static string CreateSelect(
        GeneratedTableBinding table,
        bool isMemoryOptimized,
        IReadOnlySet<(string Schema,string Table,string Column)> encryptedColumns) {
        var builder=new StringBuilder("SELECT ");
        var selected=0;
        foreach(var field in table.Columns){
            if(field.IsSynthetic){continue;}
            if(selected++>0){builder.Append(',');}
            var column=Quote(field.SourceName);
            var isEncrypted=encryptedColumns.Contains((table.SourceSchema,table.SourceTable,field.SourceName));
            if(field.Type.Kind==DatabaseTypeKind.Binary&&!isEncrypted){builder.Append($"CONVERT(varbinary(max),{column})");}else{builder.Append(column);}
        }
        builder.Append(" FROM ");
        builder.Append(Quote(table.SourceSchema));
        builder.Append('.');
        builder.Append(Quote(table.SourceTable));
        if(isMemoryOptimized) {
            builder.Append(" WITH (SNAPSHOT)");
        }
        builder.Append(';');
        return builder.ToString();
    }

    private static HashSet<(string Schema,string Table,string Column)> ReadEncryptedColumns(SqlConnection connection) {
        using var command=connection.CreateCommand();
        command.CommandText="""
            SELECT SCHEMA_NAME(table_definition.schema_id),table_definition.name,column_definition.name
            FROM sys.tables AS table_definition
            INNER JOIN sys.columns AS column_definition
                ON column_definition.object_id=table_definition.object_id
            WHERE column_definition.encryption_type IS NOT NULL;
            """;
        using var reader=command.ExecuteReader();
        var columns=new HashSet<(string Schema,string Table,string Column)>();
        while(reader.Read()) {
            columns.Add((reader.GetString(0),reader.GetString(1),reader.GetString(2)));
        }
        return columns;
    }

    private static HashSet<(string Schema,string Table)> ReadMemoryOptimizedTables(SqlConnection connection) {
        using var command=connection.CreateCommand();
        command.CommandText="""
            SELECT SCHEMA_NAME(schema_id),name
            FROM sys.tables
            WHERE is_memory_optimized=1;
            """;
        using var reader=command.ExecuteReader();
        var tables=new HashSet<(string Schema,string Table)>();
        while(reader.Read()) {
            tables.Add((reader.GetString(0),reader.GetString(1)));
        }
        return tables;
    }

    private static string Quote(string value)=>$"[{value.Replace("]","]]",StringComparison.Ordinal)}]";

    /// <summary>行の型の値を、SQL の処理が扱う基本の型の値にする。<see cref="ConvertValue"/> の逆。</summary>
    internal static object? ToSqlValue(object? value){
        if(value is SqlXmlValue xml){return xml.ToString();}
        if(value is ISchemaXmlValue typedXml){return typedXml.Value.ToString();}
        if(value is Types.Money money){return (decimal)money;}
        if(value is Types.SmallMoney smallMoney){return (decimal)smallMoney;}
        if(value is Types.IFixedDecimal fixedDecimal){return fixedDecimal.Value;}
        if(value is global::Seamless.Collections.IFixedText text){return text.ToString();}
        if(value?.GetType().FullName=="Seamless.Database.SqlServer.Types.Bit"){return Convert.ToByte(value.GetType().GetProperty("Value")!.GetValue(value))!=0;}
        if(value is Microsoft.SqlServer.Types.SqlHierarchyId or Microsoft.SqlServer.Types.SqlGeometry or Microsoft.SqlServer.Types.SqlGeography){
            return Functions.SqlServerUdtBinary.ToBinary(value);
        }
        return value;
    }

    /// <summary><see cref="ToSqlValue"/> が別の型の値に直す行の型なら、直した後の型を返す。直さない型なら null。</summary>
    internal static Type? SqlValueType(Type type){
        if(type==typeof(Types.Money)||type==typeof(Types.SmallMoney)||Types.FixedDecimal.IsType(type)){return typeof(decimal);}
        if(type==typeof(SqlXmlValue)||SchemaXml.Binding(type) is not null
            ||type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(global::Seamless.Collections.FixedText<>)){return typeof(string);}
        if(type==typeof(Types.Bit)){return typeof(bool);}
        return Functions.SqlServerUdtBinary.IsUdt(type)?typeof(byte[]):null;
    }

    internal static object ConvertValue(object value,Type destinationType) {
        var type=Nullable.GetUnderlyingType(destinationType)??destinationType;
        if(type.IsInstanceOfType(value)) {
            return value;
        }
        if(Functions.SqlServerUdtBinary.IsUdt(type)&&value is byte[] bytes){
            return Functions.SqlServerUdtBinary.FromBinary(type,bytes);
        }
        if(type==typeof(SqlXmlValue)&&value is string xml){return new SqlXmlValue(xml);}
        if(value is string xmlText&&SchemaXml.Binding(type) is not null){return SchemaXml.Parse(type,xmlText);}
        if(type==typeof(Types.Money)){return new Types.Money(Convert.ToDecimal(value,global::System.Globalization.CultureInfo.InvariantCulture));}
        if(type==typeof(Types.SmallMoney)){return new Types.SmallMoney(Convert.ToDecimal(value,global::System.Globalization.CultureInfo.InvariantCulture));}
        if(Types.FixedDecimal.IsType(type)){return Types.FixedDecimal.FromValue(type,value);}
        if(type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(global::Seamless.Collections.FixedText<>)&&value is string text){return Activator.CreateInstance(type,[text])!;}
        if(type==typeof(global::Seamless.Database.SqlServer.Types.Bit)){return new global::Seamless.Database.SqlServer.Types.Bit(Convert.ToInt32(value,global::System.Globalization.CultureInfo.InvariantCulture));}
        if(type==typeof(DateOnly)&&value is DateTime dateTime) {
            return DateOnly.FromDateTime(dateTime);
        }
        if(type==typeof(TimeOnly)&&value is TimeSpan timeSpan) {
            return TimeOnly.FromTimeSpan(timeSpan);
        }
        return Convert.ChangeType(value,type,global::System.Globalization.CultureInfo.InvariantCulture);
    }

    public void Complete(){ObjectDisposedException.ThrowIf(this.disposed,this);if(this.completed){throw new InvalidOperationException("The source transaction is already complete.");}this.transaction.Commit();this.completed=true;}

    public void Dispose() {
        if(this.disposed) {
            return;
        }
        this.disposed=true;
        try {
            if(!this.completed){this.transaction.Rollback();}
        } finally {
            this.transaction.Dispose();
            this.connection.Dispose();
        }
    }
}
