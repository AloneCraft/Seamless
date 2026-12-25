using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.Oracle;

/// <summary>
/// Oracle の行を、ある時点の中身のまま読む。
/// 同じ値にできない値があれば、変えたり切ったりせず、表と列と行を示して止める。
/// </summary>
/// <remarks>
/// 読むだけの取引(READ ONLY)で読む。SERIALIZABLE は使わない。途中で表が空にされると、エラーにならずに0行になる。
/// 先に写す行は、手元の一時ファイルに置く。読むだけの取引の中では、サーバーの一時表に書けないため。
/// </remarks>
internal sealed class OracleImportSource:Transfer.IExternalImportSource{
    // 写した行の数を知らせる間隔。
    private const int RowsPerReport=1000;
    // 同じ値にできない行を選ぶ条件と、その理由。
    private sealed record Check(GeneratedColumnBinding Column,string Condition,string Reason);
    // 一時ファイルの中の、1つの表の始まりと行の数。
    private sealed record Copy(long Start,long Count);
    private readonly DbConnection connection;
    private readonly Func<DbConnection,DbCommand> create;
    private readonly string owner;
    private readonly CancellationToken cancellationToken;
    private readonly Dictionary<string,GeneratedTableBinding> tables;
    private readonly Dictionary<(string Schema,string Table),Copy> copies=[];
    private readonly Dictionary<string,long> rowsReadByTable=new(StringComparer.Ordinal);
    private readonly FileStream? file;
    private readonly DbTransaction transaction;
    private Func<bool>? interruptRead;
    private bool captured;
    private bool completed;
    private bool disposed;
    public long CapturedRows{get;private set;}
    public IReadOnlyDictionary<string,long> RowsReadByTable=>this.rowsReadByTable;

    /// <param name="connection">まだ開いていない接続。この型が閉じる。</param>
    /// <param name="create">接続から命令を作る。<see cref="OracleCatalogReader.ReadAsync"/> と同じ物。</param>
    /// <param name="owner">表の持ち主の利用者。</param>
    /// <param name="capture">行を先に写して、途中で止められるようにするか。</param>
    internal OracleImportSource(DbConnection connection,Func<DbConnection,DbCommand> create,string owner,IEnumerable<GeneratedTableBinding> tables,bool capture,CancellationToken cancellationToken){
        this.connection=connection;
        this.create=create;
        this.owner=owner;
        this.cancellationToken=cancellationToken;
        this.tables=tables.ToDictionary(static table=>table.ObjectName,StringComparer.Ordinal);
        try{
            connection.OpenAsync(cancellationToken).GetAwaiter().GetResult();
            // 接続の部品は、取引を始めないと1文ごとに確定する。読むだけの取引も、そこで終わってしまう。
            this.transaction=connection.BeginTransaction();
            using(var command=connection.CreateCommand()){
                command.CommandText="SET TRANSACTION READ ONLY";
                Run(command.ExecuteNonQuery,cancellationToken);
            }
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
                else if(source[position++] is{} value){values[index]=SqlServerImportSource.ConvertValue(value,row.Types[index]);}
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
    /// <summary>元の表の行を、合成した列を除いた値の並びで返す。stop が真を返したら、そこで終わる。</summary>
    private IEnumerable<object?[]> Rows(GeneratedTableBinding table,Func<bool> stop,CancellationToken token){
        var checks=Checks(table);
        var columns=table.Columns.Where(static column=>!column.IsSynthetic).ToArray();
        using var command=this.create(this.connection);
        command.CommandTimeout=0;
        command.CommandText="SELECT "+(checks.Length==0?"NULL":"CASE"+string.Concat(checks.Select(static (check,index)=>FormattableString.Invariant($" WHEN {check.Condition} THEN '{index} '||ROWID")))+" END")
            +","+string.Join(",",columns.Select(static column=>Read(Quote(column.SourceName),column.Type)))+" FROM "+Source(this.owner,table);
        token.ThrowIfCancellationRequested();
        using var reader=Run(command.ExecuteReader,token);
        using var registration=token.Register(command.Cancel);
        while(!stop()&&Run(reader.Read,token)){
            if(!reader.IsDBNull(0)){
                var found=reader.GetString(0).Split(' ');
                var check=checks[int.Parse(found[0],CultureInfo.InvariantCulture)];
                throw new NotSupportedException($"{table.SourceTable} の列 {check.Column.SourceName} に、同じ値のまま取り込めない値があります。{check.Reason}元の DB で、次の行を調べてください。 ROWID='{found[1]}'");
            }
            var values=new object?[columns.Length];
            for(var (index,position)=(0,1);index<values.Length;index++){values[index]=Value(reader,ref position,columns[index].Type);}
            yield return values;
        }
        token.ThrowIfCancellationRequested();
    }
    // 接続の部品は、-13:00 以下の時差を読めない。その場所の時刻と、時差の分に分けて受け取る。
    private static string Read(string name,DatabaseType type)=>type.SqlTypeName=="datetimeoffset"?$"CAST({name} AS TIMESTAMP(9)),{Offset(name)}":name;
    private static string Offset(string name)=>$"EXTRACT(TIMEZONE_HOUR FROM {name})*60+EXTRACT(TIMEZONE_MINUTE FROM {name})";
    // 部品に任せると、桁の少ない NUMBER が double になり、値が変わる。型を決めて読む。
    private static object? Value(DbDataReader reader,ref int position,DatabaseType type){
        var index=position++;
        if(type.SqlTypeName!="datetimeoffset"){return Value(reader,index,type);}
        position++;
        return reader.IsDBNull(index)?type.IsNullable?null:throw Missing():new DateTimeOffset(reader.GetDateTime(index),TimeSpan.FromMinutes((double)reader.GetDecimal(index+1)));
    }
    private static InvalidDataException Missing()=>new("NULL を許さない列に、NULL がありました。");
    private static object? Value(DbDataReader reader,int index,DatabaseType type)=>reader.IsDBNull(index)
        // 空の文字列を NULL で持つ列。NULL を許さない列は、印のある列だけが NULL を返す。
        ?type.IsNullable?null:type.Kind==DatabaseTypeKind.String?Padded("",type):type.Kind==DatabaseTypeKind.Binary?Array.Empty<byte>():throw Missing()
        :type.SqlTypeName switch{
            "smallint" or "int" or "bigint"=>reader.GetInt64(index),
            "decimal"=>reader.GetDecimal(index),
            "bit"=>reader.GetBoolean(index)?1L:0L,
            "real"=>reader.GetFloat(index),
            "float"=>reader.GetDouble(index),
            "datetime2"=>reader.GetDateTime(index),
            "nvarchar" or "nchar"=>Padded(reader.GetString(index),type),
            "varbinary"=>(byte[])reader.GetValue(index),
            var name=>throw new NotSupportedException("読み方を決めていない型です。 "+name)
        };
    // バイトで数える CHAR は、日本語が入ると、文字の数が長さより少ない。
    private static string Padded(string text,DatabaseType type)=>type.SqlTypeName!="nchar"?text:text.Length>type.MaximumLength?text[..type.MaximumLength.Value]:text.PadRight(type.MaximumLength!.Value);

    // ---- 同じにできない値 ----
    private static Check[] Checks(GeneratedTableBinding table){
        var checks=new List<Check>();
        foreach(var column in table.Columns.Where(static column=>!column.IsSynthetic)){
            var name=Quote(column.SourceName);
            switch(column.Type.SqlTypeName){
                case "datetime2":
                    Calendar(name);
                    Digits(name);
                    break;
                case "datetimeoffset":
                    Add($"EXTRACT(YEAR FROM SYS_EXTRACT_UTC({name})) NOT BETWEEN 1 AND 9999","世界共通の時刻に直すと、1年から9999年までに入りません。");
                    Calendar($"CAST({name} AS TIMESTAMP(9))");
                    Digits(name);
                    Add($"EXTRACT(TIMEZONE_REGION FROM {name})<>'UNKNOWN'","時差ではなく、地域の名前を持つ日時です。");
                    Add($"ABS({Offset(name)})>840","時差が14時間を超えます。");
                    break;
                case "real" or "float":
                    Add($"{name} IS NAN OR {name} IS INFINITE","無限大か、数でない値です。");
                    break;
                // LENGTH2 は、絵文字などを、C# と同じく2つに数える。
                case "nvarchar" when column.Type.MaximumLength is{} length:
                    Long($"LENGTH2({name})>{length.ToString(CultureInfo.InvariantCulture)}",length);
                    break;
                case "nchar":
                    Long($"LENGTH2(RTRIM({name}))>{column.Type.MaximumLength!.Value.ToString(CultureInfo.InvariantCulture)}",column.Type.MaximumLength.Value);
                    break;
            }

            void Add(string condition,string reason)=>checks.Add(new(column,condition,reason));
            void Long(string condition,int length)=>Add(condition,FormattableString.Invariant($"長さの上限 {length} を超えます。絵文字などは、取り込んだ後は2文字に数えるためです。"));
            // 1582年10月4日までは、100 で割り切れる年がいつもうるう年になる、別の暦で数えている。
            void Calendar(string value)=>Add($"EXTRACT(YEAR FROM {value})<1 OR EXTRACT(MONTH FROM {value})=2 AND EXTRACT(DAY FROM {value})=29 AND MOD(EXTRACT(YEAR FROM {value}),100)=0 AND MOD(EXTRACT(YEAR FROM {value}),400)<>0",
                "1年より前の日付か、C# の暦に無い日付です。");
            void Digits(string value){
                if(column.Type.Scale==7){Add($"TO_CHAR({value},'FF9') NOT LIKE '%00'","秒の小数の8桁目か9桁目が、0ではありません。");}
            }
        }
        return [..checks];
    }

    // ---- 先に写す ----
    public void StageForImport(DatabaseCatalog catalog,Func<bool> stop,Action<string,long> progress,CancellationToken token,Action<string>? completed=null){
        if(this.file is null){throw new InvalidOperationException("行を先に写す指定で開いていません。");}
        this.captured=true;
        using var writer=new BinaryWriter(this.file,Encoding.UTF8,leaveOpen:true);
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
        using var reader=new BinaryReader(this.file!,Encoding.UTF8,leaveOpen:true);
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
                Bytes(MemoryMarshal.AsBytes(text.AsSpan()));
                break;
            case byte[] bytes:
                writer.Write((byte)2);
                Bytes(bytes);
                break;
            case decimal number:
                writer.Write((byte)3);
                writer.Write(number);
                break;
            case double number:
                writer.Write((byte)4);
                writer.Write(number);
                break;
            case float number:
                writer.Write((byte)5);
                writer.Write(number);
                break;
            case DateTime time:
                writer.Write((byte)6);
                writer.Write(time.Ticks);
                break;
            case DateTimeOffset time:
                writer.Write((byte)7);
                writer.Write(time.Ticks);
                writer.Write(time.Offset.Ticks);
                break;
            case long number:
                writer.Write((byte)8);
                writer.Write(number);
                break;
            default:throw new NotSupportedException("写し方を決めていない型の値です。 "+value.GetType());
        }

        void Bytes(ReadOnlySpan<byte> bytes){
            writer.Write7BitEncodedInt(bytes.Length);
            writer.Write(bytes);
        }
    }
    private static object? Read(BinaryReader reader)=>reader.ReadByte() switch{
        0=>null,1=>Encoding.Unicode.GetString(reader.ReadBytes(reader.Read7BitEncodedInt())),2=>reader.ReadBytes(reader.Read7BitEncodedInt()),3=>reader.ReadDecimal(),4=>reader.ReadDouble(),5=>reader.ReadSingle(),
        6=>new DateTime(reader.ReadInt64()),7=>new DateTimeOffset(reader.ReadInt64(),new(reader.ReadInt64())),8=>reader.ReadInt64(),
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
        IEnumerable<string> Keys(string container,string name,string[] columns){
            if(this.tables.Values.SingleOrDefault(item=>item.SourceSchema==container&&item.SourceTable==name) is not{} binding){yield break;}
            var source=binding.Columns.Where(static column=>!column.IsSynthetic).ToArray();
            var positions=columns.Select(column=>Array.FindIndex(source,item=>item.SourceName==column)).ToArray();
            foreach(var row in this.Copied(binding)){
                token.ThrowIfCancellationRequested();
                if(positions.Any(position=>row[position] is null)){continue;}
                yield return string.Join(' ',positions.Select(position=>Text(row[position]!,source[position].Type)));
            }
        }
        // 等しい値が、同じ文字になる形。桁の違う数の列どうしも、参照できる。文字は、取り込んだ後の列と同じ比べ方にする。
        static string Text(object value,DatabaseType type)=>value switch{
            string text=>Convert.ToHexString(Encoding.Unicode.GetBytes(SqlCollation.Get(type.Collation!).GroupKey(text)!)),
            byte[] bytes=>Convert.ToHexString(bytes),
            DateTime time=>time.Ticks.ToString(CultureInfo.InvariantCulture),
            DateTimeOffset time=>time.UtcTicks.ToString(CultureInfo.InvariantCulture),
            decimal number=>number.ToString("0.############################",CultureInfo.InvariantCulture),
            float number=>((double)number+0.0).ToString("R",CultureInfo.InvariantCulture),
            double number=>(number+0.0).ToString("R",CultureInfo.InvariantCulture),
            _=>Convert.ToString(value,CultureInfo.InvariantCulture)!
        };
    }
    public void Complete(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.completed){throw new InvalidOperationException("元の DB の読み取りは、もう終わっています。");}
        this.transaction.Commit();
        this.completed=true;
    }
    // 読むだけの取引なので、接続を閉じれば終わる。写した行のファイルも、閉じれば消える。
    public void Dispose(){
        if(this.disposed){return;}
        this.disposed=true;
        this.file?.Dispose();
        this.transaction.Dispose();
        this.connection.Dispose();
    }

    // ---- SQL ----
    private static T Run<T>(Func<T> action,CancellationToken token){
        // 取り消しを頼んだ後は、どの失敗も取り消しとして扱う。
        try{return action();}catch(DbException)when(token.IsCancellationRequested){throw new OperationCanceledException(token);}
    }
    internal static string Quote(string name)=>"\""+name+"\"";
    internal static string Source(string owner,GeneratedTableBinding table)=>Quote(owner)+"."+Quote(table.SourceTable);
}
