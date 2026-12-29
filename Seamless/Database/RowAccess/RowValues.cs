using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Microsoft.SqlServer.Types;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlServer.Types;

namespace Seamless.Database;

/// <summary>1つの値と JSON との読み書き。生成したコードが、列の型に合うものを直接呼ぶ。文字は文化圏に左右されない書き方で読む。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class RowValues{
    private const int MaximumDepth=64;
    private const int MaximumItems=10000;
    private static readonly string[] DateFormats=["yyyy-M-d","yyyy/M/d"];
    private static readonly string[] TimeFormats=["H:m","H:m:s","H:m:s.FFFFFFF"];
    private static readonly string[] DateTimeFormats=[..DateFormats,
        ..DateFormats.SelectMany(static date=>TimeFormats.SelectMany(time=>new[]{date+" "+time,date+"'T'"+time}))];
    private static readonly string[] OffsetFormats=[..DateTimeFormats.SelectMany(static format=>new[]{format,format+"zzz",format+" zzz",format+"K"})];

    public static void CheckDepth(int depth){
        if(depth>MaximumDepth){throw new RowValueException("入れ子が深すぎます。");}
    }
    public static void CheckCount(int count){
        if(count>MaximumItems){throw new RowValueException("要素は "+MaximumItems+" 個以下にしてください。");}
    }
    public static bool IsNull(JsonElement value)=>value.ValueKind==JsonValueKind.Null;
    public static RowValueException NotNull()=>new("NULL にできない列です。");
    public static RowValueException Unsupported(string type)=>new("この型の値は入力できません: "+type);
    public static RowValueException Expected(string shape)=>new(shape+"が必要です。");
    private static RowValueException Invalid(string type)=>new("型は "+type+" です。");

    // 画面は打った文字を、ほかの呼び出し元は JSON の数や真偽を送る。どちらも同じ文字にしてから読む。
    private static string Text(JsonElement value,string type)=>value.ValueKind switch{
        JsonValueKind.String=>value.GetString()!.Trim(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False=>value.GetRawText(),
        JsonValueKind.Null=>throw NotNull(),
        _=>throw Invalid(type)
    };

    private static T Number<T>(JsonElement value,NumberStyles style,string type) where T:struct,INumberBase<T>{
        if(!T.TryParse(Text(value,type),style,CultureInfo.InvariantCulture,out var number)||!T.IsFinite(number)){throw Invalid(type);}
        return number;
    }
    private static T Integer<T>(JsonElement value,string type) where T:struct,INumberBase<T> =>Number<T>(value,NumberStyles.AllowLeadingSign,type);

    public static sbyte ReadSByte(JsonElement value)=>Integer<sbyte>(value,"SByte");
    public static byte ReadByte(JsonElement value)=>Integer<byte>(value,"Byte");
    public static short ReadInt16(JsonElement value)=>Integer<short>(value,"Int16");
    public static ushort ReadUInt16(JsonElement value)=>Integer<ushort>(value,"UInt16");
    public static int ReadInt32(JsonElement value)=>Integer<int>(value,"Int32");
    public static uint ReadUInt32(JsonElement value)=>Integer<uint>(value,"UInt32");
    public static long ReadInt64(JsonElement value)=>Integer<long>(value,"Int64");
    public static ulong ReadUInt64(JsonElement value)=>Integer<ulong>(value,"UInt64");
    public static Int128 ReadInt128(JsonElement value)=>Integer<Int128>(value,"Int128");
    public static UInt128 ReadUInt128(JsonElement value)=>Integer<UInt128>(value,"UInt128");
    public static Half ReadHalf(JsonElement value)=>Number<Half>(value,NumberStyles.Float,"Half");
    public static float ReadSingle(JsonElement value)=>Number<float>(value,NumberStyles.Float,"Single");
    public static double ReadDouble(JsonElement value)=>Number<double>(value,NumberStyles.Float,"Double");
    public static decimal ReadDecimal(JsonElement value)=>Number<decimal>(value,NumberStyles.Float,"Decimal");

    public static bool ReadBoolean(JsonElement value)=>Truth(value,"Boolean");
    private static bool Truth(JsonElement value,string type){
        var text=Text(value,type);
        if(text=="1"||text.Equals("true",StringComparison.OrdinalIgnoreCase)){return true;}
        if(text=="0"||text.Equals("false",StringComparison.OrdinalIgnoreCase)){return false;}
        throw Invalid(type);
    }
    public static string ReadString(JsonElement value)=>value.ValueKind switch{
        JsonValueKind.String=>value.GetString()!,
        JsonValueKind.Null=>throw NotNull(),
        _=>throw Invalid("String")
    };
    public static char ReadChar(JsonElement value)=>value.ValueKind==JsonValueKind.String&&value.GetString() is{Length:1} text?text[0]
        :throw(IsNull(value)?NotNull():Invalid("Char"));
    public static Guid ReadGuid(JsonElement value)=>Guid.TryParse(Text(value,"Guid"),out var id)?id:throw Invalid("Guid");
    public static byte[] ReadBytes(JsonElement value){
        var text=Text(value,"Byte[]");
        try{return text.StartsWith("0x",StringComparison.OrdinalIgnoreCase)?Convert.FromHexString(text.AsSpan(2)):Convert.FromBase64String(text);}
        catch(FormatException){throw new RowValueException("0x で始まる16進数か、base64 で入力してください。");}
    }
    public static DateTime ReadDateTime(JsonElement value){
        // 標準の形(2026-01-02T03:04:05Z など)は、これまでと同じ読み方にする。
        if(value.ValueKind==JsonValueKind.String&&value.TryGetDateTime(out var standard)){return standard;}
        return DateTime.TryParseExact(Text(value,"DateTime"),DateTimeFormats,CultureInfo.InvariantCulture,DateTimeStyles.None,out var time)?time:throw Invalid("DateTime");
    }
    /// <summary>時差のない入力は、SQL Server と同じく時差 0 とする。この PC の時差は足さない。</summary>
    public static DateTimeOffset ReadDateTimeOffset(JsonElement value)=>
        DateTimeOffset.TryParseExact(Text(value,"DateTimeOffset"),OffsetFormats,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var time)?time:throw Invalid("DateTimeOffset");
    public static DateOnly ReadDateOnly(JsonElement value)=>
        DateOnly.TryParseExact(Text(value,"DateOnly"),DateFormats,CultureInfo.InvariantCulture,DateTimeStyles.None,out var day)?day:throw Invalid("DateOnly");
    public static TimeOnly ReadTimeOnly(JsonElement value)=>
        TimeOnly.TryParseExact(Text(value,"TimeOnly"),TimeFormats,CultureInfo.InvariantCulture,DateTimeStyles.None,out var time)?time:throw Invalid("TimeOnly");
    public static TimeSpan ReadTimeSpan(JsonElement value)=>
        TimeSpan.TryParse(Text(value,"TimeSpan"),CultureInfo.InvariantCulture,out var time)?time:throw Invalid("TimeSpan");
    public static T ReadEnum<T>(JsonElement value) where T:struct,Enum=>
        Enum.TryParse<T>(Text(value,typeof(T).Name),ignoreCase:true,out var item)?item:throw Invalid(typeof(T).Name);

    // SQL Server の型。小数の桁は SQL Server と同じく、列の桁へ丸める。範囲を超えた値は断る。
    public static Bit ReadBit(JsonElement value)=>Truth(value,"Bit")?Bit.One:Bit.Zero;
    public static Money ReadMoney(JsonElement value)=>Checked(ReadDecimal(value),"Money",static amount=>new Money(amount));
    public static SmallMoney ReadSmallMoney(JsonElement value)=>Checked(ReadDecimal(value),"SmallMoney",static amount=>new SmallMoney(amount));
    public static FixedDecimal<T> ReadFixedDecimal<T>(JsonElement value) where T:struct,IFixedDecimalFormat=>
        Checked(ReadDecimal(value),"decimal("+T.Precision+","+T.Scale+")",static amount=>new FixedDecimal<T>(amount));
    public static SqlXmlValue ReadXml(JsonElement value)=>Checked(ReadString(value),"XML",static text=>new SqlXmlValue(text));
    public static SqlHierarchyId ReadHierarchyId(JsonElement value)=>Checked(ReadBytes(value),"hierarchyid",SqlHierarchyFunctions.Read);
    public static SqlGeometry ReadGeometry(JsonElement value)=>Checked(ReadBytes(value),"geometry",static bytes=>SqlServerUdtBinary.Geometry(bytes)!);
    public static SqlGeography ReadGeography(JsonElement value)=>Checked(ReadBytes(value),"geography",static bytes=>SqlServerUdtBinary.Geography(bytes)!);
    private static TResult Checked<TInput,TResult>(TInput input,string type,Func<TInput,TResult> create){
        try{return create(input);}
        catch(Exception error)when(error is not (RowValueException or OperationCanceledException or OutOfMemoryException)){
            throw new RowValueException(type+" の値にできません: "+error.Message,inner:error);
        }
    }

    public static T ReadKey<T>(string text) where T:IParsable<T> =>T.TryParse(text,CultureInfo.InvariantCulture,out var key)?key:throw Invalid(typeof(T).Name);
    public static T ReadEnumKey<T>(string text) where T:struct,Enum=>Enum.TryParse<T>(text,out var key)?key:throw Invalid(typeof(T).Name);
    public static string KeyText<T>(T key) where T:IFormattable=>key.ToString(null,CultureInfo.InvariantCulture);

    public static void Write(Utf8JsonWriter writer,Int128 value)=>writer.WriteRawValue(value.ToString(CultureInfo.InvariantCulture));
    public static void Write(Utf8JsonWriter writer,UInt128 value)=>writer.WriteRawValue(value.ToString(CultureInfo.InvariantCulture));
    public static void Write(Utf8JsonWriter writer,Half value)=>writer.WriteRawValue(value.ToString("R",CultureInfo.InvariantCulture));
    public static void Write(Utf8JsonWriter writer,DateOnly value)=>writer.WriteStringValue(value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
    public static void Write(Utf8JsonWriter writer,TimeOnly value)=>Write(writer,value.ToTimeSpan());
    public static void Write(Utf8JsonWriter writer,TimeSpan value)=>writer.WriteStringValue(value.ToString("c",CultureInfo.InvariantCulture));
    public static void Write(Utf8JsonWriter writer,Bit value)=>writer.WriteBooleanValue(value.Value!=0);
    public static void Write(Utf8JsonWriter writer,Money value)=>writer.WriteNumberValue(value);
    public static void Write(Utf8JsonWriter writer,SmallMoney value)=>writer.WriteNumberValue(value);
    public static void Write<T>(Utf8JsonWriter writer,FixedDecimal<T> value) where T:struct,IFixedDecimalFormat=>writer.WriteNumberValue(value);
    public static void Write(Utf8JsonWriter writer,SqlXmlValue value)=>writer.WriteStringValue(value.ToString());
    // 次の3つは Write と同じ名前にしない。同じ名前だと、これらを使わない DB のコンパイルでも Microsoft.SqlServer.Types の参照が要る。
    public static void WriteHierarchyId(Utf8JsonWriter writer,SqlHierarchyId value)=>WriteBytes(writer,SqlServerUdtBinary.ToBinary(value));
    public static void WriteGeometry(Utf8JsonWriter writer,SqlGeometry? value)=>WriteBytes(writer,SqlServerUdtBinary.ToBinary(value));
    public static void WriteGeography(Utf8JsonWriter writer,SqlGeography? value)=>WriteBytes(writer,SqlServerUdtBinary.ToBinary(value));
    public static void WriteBytes(Utf8JsonWriter writer,byte[]? value){
        if(value is null){writer.WriteNullValue();}else{writer.WriteBase64StringValue(value);}
    }
}
