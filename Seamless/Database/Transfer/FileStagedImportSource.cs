using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.Transfer;

/// <summary>
/// 先に写す行を、サーバーの一時表ではなく、手元の一時ファイルに置く取り込み元。
/// 行の読み方と、値を変えずに取り込めるかの検査は、製品ごとの型が決める。
/// </summary>
/// <param name="columnNames">外部キーの列の名前の比べ方。</param>
internal abstract class FileStagedImportSource(IEnumerable<GeneratedTableBinding> tables,StringComparison columnNames,CancellationToken cancellationToken):IExternalImportSource{
    // 写した行の数を知らせる間隔。
    private const int RowsPerReport=1000;
    /// <summary>同じ値にできない行を選ぶ条件と、その理由。</summary>
    protected sealed record Check(GeneratedColumnBinding Column,string Condition,string Reason);
    // 一時ファイルの中の、1つの表の始まりと行の数。
    private sealed record Copy(long Start,long Count);
    private readonly Dictionary<string,GeneratedTableBinding> tables=tables.ToDictionary(static table=>table.ObjectName,StringComparer.Ordinal);
    private readonly Dictionary<(string Schema,string Table),Copy> copies=[];
    private readonly Dictionary<string,long> rowsReadByTable=new(StringComparer.Ordinal);
    private readonly CancellationToken cancellationToken=cancellationToken;
    private FileStream? file;
    private Func<bool>? interruptRead;
    private bool captured;
    private bool completed;
    private bool disposed;
    public long CapturedRows{get;private set;}
    public IReadOnlyDictionary<string,long> RowsReadByTable=>this.rowsReadByTable;
    protected IEnumerable<GeneratedTableBinding> Tables=>this.tables.Values;

    // ---- 製品ごとに決める所 ----
    /// <summary>元の表の行を、合成した列を除いた値の並びで返す。stop が真を返したら、そこで終わる。</summary>
    protected abstract IEnumerable<object?[]> Rows(GeneratedTableBinding table,Func<bool> stop,CancellationToken token);
    /// <summary>読んだ値を、行の型の値に直す。</summary>
    protected abstract object? ToRowValue(object value,DatabaseType type,Type target);
    /// <summary>元の DB の取引を終える。</summary>
    protected abstract void EndRead();
    /// <summary>元の DB との接続を閉じる。</summary>
    protected abstract void Close();

    /// <summary>行を先に写すためのファイルを作る。</summary>
    protected void PrepareFile()=>this.file=OpenFile();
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
                else if(source[position++] is{} value){values[index]=this.ToRowValue(value,column.Type,row.Types[index]);}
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
            case TimeSpan time:
                writer.Write((byte)8);
                writer.Write(time.Ticks);
                break;
            case ulong number:
                writer.Write((byte)9);
                writer.Write(number);
                break;
            case sbyte or byte or short or ushort or int or uint or long:
                writer.Write((byte)10);
                writer.Write(Convert.ToInt64(value,CultureInfo.InvariantCulture));
                break;
            default:throw new NotSupportedException("接続の部品が、写し方を決めていない型の値を返しました。 "+value.GetType());
        }

        void Bytes(ReadOnlySpan<byte> bytes){
            writer.Write7BitEncodedInt(bytes.Length);
            writer.Write(bytes);
        }
    }
    private static object? Read(BinaryReader reader)=>reader.ReadByte() switch{
        0=>null,1=>Encoding.Unicode.GetString(reader.ReadBytes(reader.Read7BitEncodedInt())),2=>reader.ReadBytes(reader.Read7BitEncodedInt()),3=>reader.ReadDecimal(),4=>reader.ReadDouble(),5=>reader.ReadSingle(),
        6=>new DateTime(reader.ReadInt64()),7=>new DateTimeOffset(reader.ReadInt64(),new(reader.ReadInt64())),8=>new TimeSpan(reader.ReadInt64()),9=>reader.ReadUInt64(),10=>reader.ReadInt64(),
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
            var positions=columns.Select(column=>Array.FindIndex(source,item=>item.SourceName.Equals(column,columnNames))).ToArray();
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
        this.EndRead();
        this.completed=true;
    }
    // 読むだけの取引なので、接続を閉じれば終わる。写した行のファイルも、閉じれば消える。
    public void Dispose(){
        if(this.disposed){return;}
        this.disposed=true;
        this.file?.Dispose();
        this.Close();
    }
    protected static T Run<T>(Func<T> action,CancellationToken token){
        // 取り消しを頼んだ後の失敗は、接続の部品ごとに形が違う。どの失敗も取り消しとして扱う。
        try{return action();}catch(DbException)when(token.IsCancellationRequested){throw new OperationCanceledException(token);}
    }
}
