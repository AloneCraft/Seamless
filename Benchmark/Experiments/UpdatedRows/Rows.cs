using Seamless.Execution;
using Seamless.Transactions.Collections;
namespace UpdatedRows;

[MemoryPack.MemoryPackable]
public readonly partial record struct TextRow(int Id,long Amount,int? Count,string? Note,int Status,DateTime Changed):global::Seamless.Collections.IRecord<int>{
    int global::Seamless.Collections.IRecord<int>.Key{get=>this.Id;init=>this.Id=value;}
}
/// <summary>短い固定長の行。</summary>
[MemoryPack.MemoryPackable]
public readonly partial record struct ShortRow(int Id,int Status,long Amount,long Total,long Changed):global::Seamless.Collections.IRecord<int>{
    int global::Seamless.Collections.IRecord<int>.Key{get=>this.Id;init=>this.Id=value;}
}
/// <summary>24列。固定長16列と文字列8列が交ざる。</summary>
[MemoryPack.MemoryPackable]
public readonly partial record struct WideRow(int Id,long N1,string? S1,int N2,DateTime D1,string? S2,long N3,int? N4,string? S3,long N5,int N6,string? S4,DateTime D2,long N7,string? S5,int N8,long N9,string? S6,int? N10,DateTime D3,string? S7,long N11,int N12,string? S8):global::Seamless.Collections.IRecord<int>{
    int global::Seamless.Collections.IRecord<int>.Key{get=>this.Id;init=>this.Id=value;}
}
/// <summary>24列。すべて固定長。</summary>
[MemoryPack.MemoryPackable]
public readonly partial record struct WideFixedRow(int Id,int F1,long F2,long F3,int F4,int F5,long F6,long F7,long F8,int F9,int F10,long F11,long F12,long F13,int F14,int F15,long F16,long F17,int F18,int F19,long F20,long F21,long F22,long F23):global::Seamless.Collections.IRecord<int>{
    int global::Seamless.Collections.IRecord<int>.Key{get=>this.Id;init=>this.Id=value;}
}
/// <summary>どの列をどう変えるか。</summary>
internal sealed record Change<T>(string Name,Func<T,int,T> Next,string[] Columns);
internal static class Shapes{
    internal static readonly DateTime Day=new(2026,1,1,0,0,0,DateTimeKind.Utc);
    internal static string Text(int seed,int length)=>new((char)('a'+(uint)seed%26),Math.Max(length,0));
    internal static TextRow MakeText(int id,int text)=>new(id,id*10L,id%7,Text(id,text),1,Day);
    internal static ShortRow MakeShort(int id)=>new(id,1,id*10L,id*3L,Day.Ticks);
    internal static WideRow MakeWide(int id)=>new(id,id,Text(id,12),2,Day,Text(id+1,12),3,id%5,Text(id+2,12),5,6,Text(id+3,12),Day,7,Text(id+4,12),8,9,Text(id+5,12),null,Day,Text(id+6,12),11,12,Text(id+7,12));
    internal static WideFixedRow MakeWideFixed(int id)=>new(id,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23);
    internal static readonly Change<TextRow>[] TextChanges=[
        new("固定長1列",static(row,version)=>row with{Amount=row.Amount+version},["Amount"]),
        new("文字列・同じ長さ",static(row,version)=>row with{Note=Text(row.Id+version,row.Note!.Length)},["Note"]),
        new("文字列・伸びる",static(row,version)=>row with{Note=Text(row.Id+version,row.Note!.Length+1)},["Note"]),
        new("文字列・縮む",static(row,version)=>row with{Note=Text(row.Id+version,row.Note!.Length>1?row.Note.Length-1:40)},["Note"]),
        new("文字列・末尾に足す",static(row,version)=>row with{Note=row.Note+"z"},["Note"]),
        new("半分の列",static(row,version)=>row with{Amount=row.Amount+version,Note=Text(row.Id+version,row.Note!.Length),Changed=row.Changed.AddSeconds(1)},["Amount","Note","Changed"]),
        new("全部の列",static(row,version)=>row with{Amount=row.Amount+version,Count=row.Count+1,Note=Text(row.Id+version,row.Note!.Length),Status=row.Status+1,Changed=row.Changed.AddSeconds(1)},["Amount","Count","Note","Status","Changed"])];
    internal static readonly Change<ShortRow>[] ShortChanges=[
        new("固定長1列",static(row,version)=>row with{Amount=row.Amount+version},["Amount"]),
        new("半分の列",static(row,version)=>row with{Status=row.Status+1,Total=row.Total+version},["Status","Total"]),
        new("全部の列",static(row,version)=>row with{Status=row.Status+1,Amount=row.Amount+version,Total=row.Total+version,Changed=row.Changed+version},["Status","Amount","Total","Changed"])];
    internal static readonly Change<WideRow>[] WideChanges=[
        new("固定長1列",static(row,version)=>row with{N7=row.N7+version},["N7"]),
        new("離れた固定長2列",static(row,version)=>row with{N1=row.N1+version,N12=row.N12+1},["N1","N12"]),
        new("文字列・同じ長さ",static(row,version)=>row with{S3=Text(row.Id+version,row.S3!.Length)},["S3"]),
        new("文字列・伸びる",static(row,version)=>row with{S3=Text(row.Id+version,row.S3!.Length+1)},["S3"]),
        new("文字列・縮む",static(row,version)=>row with{S3=Text(row.Id+version,row.S3!.Length>1?row.S3.Length-1:12)},["S3"]),
        new("半分の列",static(row,version)=>row with{N1=row.N1+version,S1=Text(row.Id+version,12),D1=row.D1.AddSeconds(1),N3=row.N3+version,S3=Text(row.Id+version,12),N6=row.N6+1,D2=row.D2.AddSeconds(1),S5=Text(row.Id+version,12),N9=row.N9+version,N10=version,S7=Text(row.Id+version,12),N12=row.N12+1},["N1","S1","D1","N3","S3","N6","D2","S5","N9","N10","S7","N12"]),
        new("全部の列",static(row,version)=>new(row.Id,row.N1+version,Text(version,12),row.N2+1,row.D1.AddSeconds(1),Text(version,12),row.N3+version,version,Text(version,12),row.N5+version,row.N6+1,Text(version,12),row.D2.AddSeconds(1),row.N7+version,Text(version,12),row.N8+1,row.N9+version,Text(version,12),version,row.D3.AddSeconds(1),Text(version,12),row.N11+version,row.N12+1,Text(version,12)),
            ["N1","S1","N2","D1","S2","N3","N4","S3","N5","N6","S4","D2","N7","S5","N8","N9","S6","N10","D3","S7","N11","N12","S8"])];
    internal static readonly Change<WideFixedRow>[] WideFixedChanges=[
        new("固定長1列",static(row,version)=>row with{F12=row.F12+version},["F12"]),
        new("離れた固定長2列",static(row,version)=>row with{F2=row.F2+version,F22=row.F22+version},["F2","F22"]),
        new("半分の列",static(row,version)=>row with{F2=row.F2+version,F4=row.F4+1,F6=row.F6+version,F8=row.F8+version,F10=row.F10+1,F12=row.F12+version,F14=row.F14+1,F16=row.F16+version,F18=row.F18+1,F20=row.F20+version,F22=row.F22+version},["F2","F4","F6","F8","F10","F12","F14","F16","F18","F20","F22"]),
        new("全部の列",static(row,version)=>new(row.Id,row.F1+1,row.F2+version,row.F3+version,row.F4+1,row.F5+1,row.F6+version,row.F7+version,row.F8+version,row.F9+1,row.F10+1,row.F11+version,row.F12+version,row.F13+version,row.F14+1,row.F15+1,row.F16+version,row.F17+version,row.F18+1,row.F19+1,row.F20+version,row.F21+version,row.F22+version,row.F23+version),
            Enumerable.Range(1,23).Select(static number=>"F"+number).ToArray())];
    /// <summary>CanonicalV1 の、列の場所の求め方。既定の値を書き出した長さから、型の印の長さを求める。</summary>
    internal static RowColumns Canonical<T>()where T:struct{
        var length=new CodecRegistry().Get<T>().GetEncodedLength(default);
        var fields=typeof(T).GetFields(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Public).Sum(static field=>{
            if(!field.FieldType.IsValueType||Nullable.GetUnderlyingType(field.FieldType) is not null){return 1;}
            if(field.FieldType==typeof(DateTime)){return 10;}
            return 1+System.Runtime.InteropServices.Marshal.SizeOf(field.FieldType);
        });
        return RowColumns.Canonical<T>(length-1-fields);
    }
}
