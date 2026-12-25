using System.Collections;
using System.Data.Common;
using System.Reflection;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Transfer;

/// <summary>公開した表の行を、書き出し先へ一括で送れる値(SQL の型に合う .NET の型)にして渡す。</summary>
internal sealed class ExportRowReader(IEnumerable source,IReadOnlyList<ExportColumn> columns,IProgress<GeneratedTableLoadProgress>? progress,string name):DbDataReader{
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
        SqlServer.Types.Money money=>(decimal)money,
        SqlServer.Types.SmallMoney smallMoney=>(decimal)smallMoney,
        SqlServer.Types.IFixedDecimal fixedDecimal=>fixedDecimal.Value,
        Microsoft.SqlServer.Types.SqlHierarchyId or Microsoft.SqlServer.Types.SqlGeometry or Microsoft.SqlServer.Types.SqlGeography
            =>(object?)SqlServer.Functions.SqlServerUdtBinary.ToBinary(value)??DBNull.Value,
        Enum item=>Value(Convert.ChangeType(item,Enum.GetUnderlyingType(item.GetType()),global::System.Globalization.CultureInfo.InvariantCulture)),
        // bit(Seamless.Database.SqlServer.Types.Bit)と固定容量の文字列は、SQL の値へ直す。
        SqlServer.Types.Bit bit=>(bool)bit,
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
    /// <summary>DB の読み取りの入口。書き出しの間、同じ時点の中身を読む。</summary>
    internal static IDisposable BeginRead(DatabaseContainer database,CancellationToken token)=>
        (IDisposable)(database.GetType().GetMethod("BeginRead",[typeof(CancellationToken)])??throw new InvalidOperationException("DB に読み取りの入口(BeginRead)がありません。"))
            .Invoke(database,[token])!;
    internal static IEnumerable Rows(object root,string path){
        var current=root;
        foreach(var segment in path.Split('.')){
            var property=current.GetType().GetProperty(segment,BindingFlags.Public|BindingFlags.Instance)??throw new MissingMemberException(current.GetType().FullName,segment);
            current=property.GetValue(current)??throw new InvalidDataException($"表 '{path}' をたどる途中の '{segment}' が null です。");
        }
        return (IEnumerable)current;
    }
}
