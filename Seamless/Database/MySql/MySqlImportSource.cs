using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.MySql;

/// <summary>
/// MySQL の行を、ある時点の中身のまま読む。接続の部品は、渡された <see cref="DbConnection"/> で決まる。
/// 同じ値にできない値があれば、変えたり切ったりせず、表と列と行を示して止める。
/// </summary>
/// <remarks>
/// 先に写す行は、サーバーの一時表ではなく、手元の一時ファイルに置く。
/// MySQL の INSERT … SELECT は、取引を始めた時点ではなく今の行を読み、ほかの人の書き込みも待たせるため。
/// </remarks>
internal sealed class MySqlImportSource:Transfer.IExternalImportSource{
    // 写した行の数を知らせる間隔。
    private const int RowsPerReport=1000;
    // 同じ値にできない行を選ぶ条件と、その理由。
    private sealed record Check(GeneratedColumnBinding Column,string Condition,string Reason);
    // 一時ファイルの中の、1つの表の始まりと行の数。
    private sealed record Copy(long Start,long Count);
    private readonly DbConnection connection;
    private readonly CancellationToken cancellationToken;
    private readonly Dictionary<string,GeneratedTableBinding> tables;
    private readonly Dictionary<(string Schema,string Table),Copy> copies=[];
    private readonly Dictionary<string,long> rowsReadByTable=new(StringComparer.Ordinal);
    private readonly FileStream? file;
    private Func<bool>? interruptRead;
    private bool captured;
    private bool completed;
    private bool disposed;
    public long CapturedRows{get;private set;}
    public IReadOnlyDictionary<string,long> RowsReadByTable=>this.rowsReadByTable;

    /// <param name="connection">まだ開いていない接続。この型が閉じる。</param>
    /// <param name="capture">行を先に写して、途中で止められるようにするか。</param>
    internal MySqlImportSource(DbConnection connection,IEnumerable<GeneratedTableBinding> tables,bool capture,CancellationToken cancellationToken){
        this.connection=connection;
        this.cancellationToken=cancellationToken;
        this.tables=tables.ToDictionary(static table=>table.ObjectName,StringComparer.Ordinal);
        try{
            connection.OpenAsync(cancellationToken).GetAwaiter().GetResult();
            foreach(var statement in MySqlCatalogReader.Settings){this.Execute(statement,cancellationToken);}
            this.Execute("START TRANSACTION WITH CONSISTENT SNAPSHOT,READ ONLY",cancellationToken);
            // 読む前に作り直されると、その表は読めなくなる。0行を読んで、取引が終わるまで作り直しを待たせる。
            // 読む権限の無い列は、目録にも出ない。* と書いて、その列があれば止める。
            foreach(var table in this.tables.Values){this.Execute("SELECT * FROM "+Source(table)+" LIMIT 0",cancellationToken);}
            if(capture){this.file=OpenFile();}
        }catch{
            connection.Dispose();
            throw;
        }
    }
    // 閉じると消えるファイル。ほかの利用者からは読めない。Windows でない所では先に名前を消し、途中で落ちても残らないようにする。
    private static FileStream OpenFile(){
        var directory=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"Seamless","Import"));
        var options=new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.ReadWrite,Share=FileShare.None,BufferSize=65536,Options=FileOptions.DeleteOnClose};
        var path=Path.Combine(directory.FullName,Guid.NewGuid().ToString("N"));
        if(OperatingSystem.IsWindows()){return new(path,options);}
        options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
        var file=new FileStream(path,options);
        File.Delete(path);
        return file;
    }

    // ---- 行を読む ----
    public IEnumerable<TRecord> ReadTable<TRecord>(global::Seamless.Database.System.Keys.DatabaseObject key){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(!this.tables.TryGetValue(key.Name,out var table)){throw new KeyNotFoundException($"取り込む表 {key.Name} が見つかりません。");}
        return this.Read<TRecord>(table);
    }
    private IEnumerable<TRecord> Read<TRecord>(GeneratedTableBinding table){
        if(!this.rowsReadByTable.TryAdd(table.ObjectName,0)){throw new InvalidOperationException($"表 {table.ObjectName} を2回読もうとしました。");}
        var row=RowShape<TRecord>(table);
        var rowId=0L;
        foreach(var source in this.captured?this.Copied(table):this.Rows(table,()=>this.interruptRead?.Invoke()==true?throw Interrupted():false,this.cancellationToken)){
            this.cancellationToken.ThrowIfCancellationRequested();
            if(this.captured&&this.interruptRead?.Invoke()==true){throw Interrupted();}
            var values=new object?[table.Columns.Count];
            var position=0;
            rowId++;
            for(var index=0;index<values.Length;index++){
                var column=table.Columns[index];
                if(column.IsSynthetic){values[index]=rowId;}
                else if(source[position++] is{} value){values[index]=Value(value,column.Type,row.Types[index]);}
            }
            var record=row.Create(values);
            this.rowsReadByTable[table.ObjectName]++;
            yield return record;
        }

        static OperationCanceledException Interrupted()=>new("取り込みを中断しました。");
    }
    // 生成した行は、列の名前から作る。手で書いた行は、列と同じ数の引数を持つコンストラクターで作る。
    private static (Type[] Types,Func<object?[],TRecord> Create) RowShape<TRecord>(GeneratedTableBinding table){
        if(global::Seamless.Database.GeneratedRecordShape.TryCreate(typeof(TRecord)) is{} shape){
            var ordinals=table.Columns.Select(static (column,index)=>(column.PropertyName,index)).ToDictionary(StringComparer.Ordinal);
            return ([..table.Columns.Select(static column=>typeof(TRecord).GetProperty(column.PropertyName)?.PropertyType??throw new InvalidOperationException($"行の型 {typeof(TRecord)} に列 {column.PropertyName} がありません。"))],
                values=>(TRecord)shape.Create(name=>values[ordinals[name]]));
        }
        var constructor=typeof(TRecord).GetConstructors(BindingFlags.Instance|BindingFlags.Public).SingleOrDefault(item=>item.GetParameters().Length==table.Columns.Count)
            ??throw new InvalidOperationException($"行の型 {typeof(TRecord)} に、引数が {table.Columns.Count} 個のコンストラクターがありません。");
        return ([..constructor.GetParameters().Select(static parameter=>parameter.ParameterType)],values=>(TRecord)constructor.Invoke(values));
    }
    // timestamp は、時差の無い時刻として渡ってくる。接続の時間帯は UTC に決めてある。
    private static object Value(object value,DatabaseType type,Type target)=>SqlServerImportSource.ConvertValue(
        type.SqlTypeName=="datetimeoffset"?new DateTimeOffset(DateTime.SpecifyKind((DateTime)value,DateTimeKind.Utc)):value,target);

    /// <summary>元の表の行を、合成した列を除いた値の並びで返す。stop が真を返したら、そこで終わる。</summary>
    private IEnumerable<object?[]> Rows(GeneratedTableBinding table,Func<bool> stop,CancellationToken token){
        var checks=Checks(table);
        var count=table.Columns.Count(static column=>!column.IsSynthetic);
        int? refused=null;
        using(var command=this.connection.CreateCommand()){
            command.CommandTimeout=0;
            command.CommandText="SELECT "+(checks.Length==0?"NULL":"CASE"+string.Concat(checks.Select(static (check,index)=>FormattableString.Invariant($" WHEN {check.Condition} THEN {index}")))+" END")
                +","+string.Join(",",table.Columns.Where(static column=>!column.IsSynthetic).Select(Expression))+" FROM "+Source(table);
            token.ThrowIfCancellationRequested();
            using var reader=Run(()=>command.ExecuteReaderAsync(token).GetAwaiter().GetResult(),token);
            using var registration=token.Register(command.Cancel);
            var finished=false;
            try{
                while(!stop()){
                    if(!Run(reader.Read,token)){
                        finished=true;
                        break;
                    }
                    if(!reader.IsDBNull(0)){
                        refused=Convert.ToInt32(reader.GetValue(0),CultureInfo.InvariantCulture);
                        break;
                    }
                    var values=new object?[count];
                    for(var index=0;index<count;index++){values[index]=reader.IsDBNull(index+1)?null:reader.GetValue(index+1);}
                    yield return values;
                }
            }finally{
                // 途中でやめるときは、残りの行を送らせない。
                if(!finished){command.Cancel();}
            }
        }
        token.ThrowIfCancellationRequested();
        if(refused is{} found){throw this.Refused(table,checks[found],token);}
    }

    // ---- 同じにできない値 ----
    private static Check[] Checks(GeneratedTableBinding table){
        var checks=new List<Check>();
        foreach(var column in table.Columns.Where(static column=>!column.IsSynthetic)){
            var name=Quote(column.SourceName);
            switch(column.Type.SqlTypeName){
                // 0000-00-00、2024-00-10、2024-02-31 も、設定によっては入っている。
                case "date" or "datetime2" or "datetimeoffset":
                    Add($"{name} IS NOT NULL AND (YEAR({name})>=1 AND DAY({name}) BETWEEN 1 AND DAY(LAST_DAY({name}))) IS NOT TRUE","暦に無い日付か、1年より前の日付です。");
                    break;
                case "time":
                    Add(name+" NOT BETWEEN TIME'00:00:00' AND TIME'23:59:59.999999'","0時から24時までに入らない時間です。");
                    break;
                case "nvarchar":
                    // MySQL の長さは文字の数。絵文字などは、UTF-16 では2つに数える。バイト数が上限以下なら、数えるまでもなく入る。
                    if(column.Type.MaximumLength is{} length){
                        Add(FormattableString.Invariant($"LENGTH({name})>{length} AND LENGTH(CONVERT({name} USING utf16)) DIV 2>{length}"),FormattableString.Invariant($"長さの上限 {length} を超えます。絵文字などは、取り込んだ後は2文字に数えるためです。"));
                    }
                    // Unicode に無い文字は、読むと ? に変わる。? の数が増えていないかを見る。
                    Add($"CHARSET({name}) NOT IN('utf8mb4','utf8mb3','ascii') AND {name} IS NOT NULL AND (CHAR_LENGTH(REPLACE(CONVERT({name} USING utf8mb4),'?',''))=CHAR_LENGTH(REPLACE({name},'?',''))) IS NOT TRUE",
                        "Unicode に直せない文字があります。");
                    break;
            }

            void Add(string condition,string reason)=>checks.Add(new(column,condition,reason));
        }
        return [..checks];
    }
    // 見つけた行を、主キーの値で示す。
    private NotSupportedException Refused(GeneratedTableBinding table,Check check,CancellationToken token){
        var keys=(string?)this.Scalar("SELECT CAST(JSON_ARRAYAGG(COLUMN_NAME) AS CHAR) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA="+Literal(table.SourceSchema)+" AND TABLE_NAME="+Literal(table.SourceTable)+" AND INDEX_NAME='PRIMARY'",token);
        var place=keys is null?"この表には主キーがありません。元の DB で、次の条件の行を調べてください。 "+check.Condition
            :"元の DB で、次の行を調べてください。 "+(string)this.Scalar("SELECT CONCAT_WS(' AND ',"+string.Join(",",JsonSerializer.Deserialize<string[]>(keys)!.Select(Condition))+") FROM "+Source(table)+" WHERE "+check.Condition+" LIMIT 1",token)!;
        return new($"{table.SourceSchema}.{table.SourceTable} の列 {check.Column.SourceName} に、同じ値のまま取り込めない値があります。{check.Reason}{place}");

        string Condition(string key)=>"CONCAT("+Literal(Quote(key)+"=")+","
            +(table.Columns.Any(column=>column.SourceName==key&&column.Type.Kind==DatabaseTypeKind.Binary)?"'0x',HEX("+Quote(key)+")":"QUOTE(CAST("+Quote(key)+" AS CHAR))")+")";
    }

    // ---- 先に写す ----
    public void StageForImport(DatabaseCatalog catalog,Func<bool> stop,Action<string,long> progress,CancellationToken token,Action<string>? completed=null){
        if(this.file is null){throw new InvalidOperationException("行を先に写す指定で開いていません。");}
        this.captured=true;
        using var writer=new BinaryWriter(this.file,new UTF8Encoding(false,true),leaveOpen:true);
        foreach(var table in this.tables.Values){
            token.ThrowIfCancellationRequested();
            if(stop()){break;}
            var start=this.file.Position;
            var stopped=false;
            var count=0L;
            foreach(var row in this.Rows(table,()=>stopped=stop(),token)){
                foreach(var value in row){Write(writer,value);}
                count++;
                this.CapturedRows++;
                if(count%RowsPerReport==0){progress(table.ObjectName,count);}
            }
            this.copies.Add((table.SourceSchema,table.SourceTable),new(start,count));
            progress(table.ObjectName,count);
            if(stopped){break;}
            completed?.Invoke(table.ObjectName);
        }
        writer.Flush();
        // 利用者の判断を待つ間、元の DB の取引を開いたままにしない。
        this.Complete();
    }
    private IEnumerable<object?[]> Copied(GeneratedTableBinding table){
        if(!this.copies.TryGetValue((table.SourceSchema,table.SourceTable),out var copy)){yield break;}
        using var reader=new BinaryReader(this.file!,new UTF8Encoding(false,true),leaveOpen:true);
        var count=table.Columns.Count(static column=>!column.IsSynthetic);
        var next=copy.Start;
        for(var row=0L;row<copy.Count;row++){
            // ほかの表を間に読んでも、続きから読む。
            this.file!.Position=next;
            var values=new object?[count];
            for(var index=0;index<count;index++){values[index]=Read(reader);}
            next=this.file.Position;
            yield return values;
        }
    }
    private static void Write(BinaryWriter writer,object? value){
        switch(value){
            case null:writer.Write((byte)0);break;
            case string text:
                writer.Write((byte)1);
                writer.Write(text);
                break;
            case byte[] bytes:
                writer.Write((byte)2);
                writer.Write7BitEncodedInt(bytes.Length);
                writer.Write(bytes);
                break;
            case decimal number:
                writer.Write((byte)3);
                writer.Write(number);
                break;
            case double number:
                writer.Write((byte)4);
                writer.Write(number);
                break;
            case DateTime time:
                writer.Write((byte)5);
                writer.Write(time.Ticks);
                break;
            case TimeSpan time:
                writer.Write((byte)6);
                writer.Write(time.Ticks);
                break;
            case ulong number:
                writer.Write((byte)7);
                writer.Write(number);
                break;
            case sbyte or short or ushort or int or uint or long or byte:
                writer.Write((byte)8);
                writer.Write(Convert.ToInt64(value,CultureInfo.InvariantCulture));
                break;
            default:throw new NotSupportedException("接続の部品が、写し方を決めていない型の値を返しました。 "+value.GetType());
        }
    }
    private static object? Read(BinaryReader reader)=>reader.ReadByte() switch{
        0=>null,1=>reader.ReadString(),2=>reader.ReadBytes(reader.Read7BitEncodedInt()),3=>reader.ReadDecimal(),4=>reader.ReadDouble(),
        5=>new DateTime(reader.ReadInt64()),6=>new TimeSpan(reader.ReadInt64()),7=>reader.ReadUInt64(),8=>reader.ReadInt64(),
        var kind=>throw new InvalidDataException("写した行を読めません。 "+kind)
    };
    public void InterruptCapturedReadWhen(Func<bool> interrupt)=>this.interruptRead=interrupt;
    public void KeepReadPrefix(CancellationToken token){
        if(!this.captured||!this.completed){throw new InvalidOperationException("取り込むための行が確定していません。");}
        this.interruptRead=null;
        foreach(var table in this.tables.Values){
            var address=(table.SourceSchema,table.SourceTable);
            if(this.copies.TryGetValue(address,out var copy)){this.copies[address]=copy with{Count=this.rowsReadByTable.GetValueOrDefault(table.ObjectName)};}
        }
        this.CapturedRows=this.rowsReadByTable.Values.Sum();
        this.rowsReadByTable.Clear();
    }
    public long MissingReferences(string schema,string table,ForeignKeyCatalog key,CancellationToken token){
        if(!this.captured||!this.completed){throw new InvalidOperationException("取り込み範囲が確定していません。");}
        var parents=Keys(key.ReferencedSchema,key.ReferencedTable,[..key.Columns.Select(static pair=>pair.ReferencedColumn)]).ToHashSet(StringComparer.Ordinal);
        return Keys(schema,table,[..key.Columns.Select(static pair=>pair.Column)]).LongCount(child=>!parents.Contains(child));

        // 写した行の、キーの値。1つでも NULL の列がある行は、参照を調べない。
        IEnumerable<string> Keys(string owner,string name,string[] columns){
            if(this.tables.Values.SingleOrDefault(item=>item.SourceSchema==owner&&item.SourceTable==name) is not{} binding){yield break;}
            var source=binding.Columns.Where(static column=>!column.IsSynthetic).ToArray();
            var positions=columns.Select(column=>Array.FindIndex(source,item=>item.SourceName.Equals(column,StringComparison.OrdinalIgnoreCase))).ToArray();
            foreach(var row in this.Copied(binding)){
                token.ThrowIfCancellationRequested();
                if(positions.Any(position=>row[position] is null)){continue;}
                yield return string.Join(' ',positions.Select(position=>Text(row[position]!,source[position].Type)));
            }
        }
        // 等しい値が、同じ文字になる形。文字は、取り込んだ後の列と同じ比べ方にする。
        static string Text(object value,DatabaseType type)=>value switch{
            string text=>SqlCollation.Get(type.Collation!).GroupKey(text)!,
            byte[] bytes=>Convert.ToHexString(bytes),
            DateTime time=>time.Ticks.ToString(CultureInfo.InvariantCulture),
            double number=>(number+0.0).ToString("R",CultureInfo.InvariantCulture),
            _=>Convert.ToString(value,CultureInfo.InvariantCulture)!
        };
    }
    public void Complete(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.completed){throw new InvalidOperationException("元の DB の読み取りは、もう終わっています。");}
        this.Execute("COMMIT",this.cancellationToken);
        this.completed=true;
    }
    // 読むだけの取引なので、接続を閉じれば終わる。写した行のファイルも、閉じれば消える。
    public void Dispose(){
        if(this.disposed){return;}
        this.disposed=true;
        this.file?.Dispose();
        this.connection.Dispose();
    }

    // ---- SQL ----
    private static T Run<T>(Func<T> action,CancellationToken token){
        // 取り消しを頼んだ後の失敗は、接続の部品ごとに形が違う。
        try{return action();}catch(DbException)when(token.IsCancellationRequested){throw new OperationCanceledException(token);}
    }
    private void Execute(string sql,CancellationToken token)=>this.Ask(sql,command=>command.ExecuteNonQueryAsync(token).GetAwaiter().GetResult(),token);
    private object? Scalar(string sql,CancellationToken token)=>this.Ask(sql,command=>command.ExecuteScalarAsync(token).GetAwaiter().GetResult() is{} value and not DBNull?value:null,token);
    private T Ask<T>(string sql,Func<DbCommand,T> action,CancellationToken token){
        using var command=this.connection.CreateCommand();
        command.CommandTimeout=0;
        command.CommandText=sql;
        return Run(()=>action(command),token);
    }
    internal static string Quote(string name)=>"`"+name.Replace("`","``",StringComparison.Ordinal)+"`";
    // 逆斜線の扱いは、接続先の設定で変わる。番号で書いて、いつも同じ文字にする。
    private static string Literal(string value)=>"_utf8mb4 X'"+Convert.ToHexString(Encoding.UTF8.GetBytes(value))+"'";
    internal static string Source(GeneratedTableBinding table)=>Quote(table.SourceSchema)+"."+Quote(table.SourceTable);
    // 接続の部品は、列の宣言によって、違う型で返すことがある(tinyint(1) を bool、char(36) を Guid など)。宣言の残らない式にして、いつも同じ型で受け取る。
    private static string Expression(GeneratedColumnBinding column)=>column.Type.SqlTypeName switch{
        "bit" or "tinyint" or "smallint" or "decimal"=>Quote(column.SourceName)+"+0",
        // float のまま読むと、6桁に丸めた文字で届く。
        "real"=>"CAST("+Quote(column.SourceName)+" AS DOUBLE)",
        "nvarchar" when column.Type.MaximumLength is 32 or 36=>"CONCAT("+Quote(column.SourceName)+")",
        _=>Quote(column.SourceName)
    };
}
