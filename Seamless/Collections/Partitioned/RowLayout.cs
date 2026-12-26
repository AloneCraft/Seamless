using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Seamless.Collections.Serializers;
namespace Seamless.Collections.Partitioned;
/// <summary>行の値の中の場所 <paramref name="From"/> と、書き出した固定長の部分の場所 <paramref name="To"/> の対応。</summary>
internal readonly record struct ColumnRange(int From,int To,int Length);
/// <summary>
/// 行の値の、キーのほかの部分の並び。型ごとに1つ作る。
/// 固定長の部分に、固定長の列と、可変長の列の [位置][長さ] を置く。可変長の列の中身は、その後ろに積む。長さ -1 は null。
/// 参照を含まない型では、値のバイトの並びがそのまま固定長の部分になる。
/// </summary>
internal sealed class RowLayout<TRow>{
    private const int SlotBytes=8;
    private readonly FieldInfo[] fields;
    private readonly int[] offsets;
    /// <summary>列ごとの、固定長の部分の中の場所。キーから戻す列は -1。</summary>
    private readonly int[] places;
    /// <summary>列ごとの、可変長の列としての番号。固定長の列は -1。</summary>
    private readonly int[] numbers;
    private readonly ColumnRange[] copies;
    private readonly VariableColumn[] variables;
    private readonly int slotsAt;
    /// <summary>固定長の部分の長さ。</summary>
    internal int FixedBytes{get;}
    private RowLayout(FieldInfo[] fields,Func<FieldInfo,bool> inKey){
        this.fields=fields;
        this.offsets=fields.Select(static field=>Padding.OffsetOf(typeof(TRow),field)).ToArray();
        this.places=new int[fields.Length];
        this.numbers=new int[fields.Length];
        this.numbers.AsSpan().Fill(-1);
        if(!RuntimeHelpers.IsReferenceOrContainsReferences<TRow>()){
            this.places=this.offsets;
            this.variables=[];
            this.FixedBytes=Unsafe.SizeOf<TRow>();
            this.copies=[new(0,0,this.FixedBytes)];
            return;
        }else{
        }
        // 値の中の順に並べると、続いた列を1回で写せる
        var end=0;
        var ranges=new List<ColumnRange>();
        var variables=new List<VariableColumn>();
        foreach(var i in Enumerable.Range(0,fields.Length).OrderBy(i=>this.offsets[i])){
            if(inKey(fields[i])){
                this.places[i]=-1;
            }else if(Padding.ContainsReferences(fields[i].FieldType)){
                this.numbers[i]=variables.Count;
                variables.Add(VariableColumn.Create(fields[i].FieldType,this.offsets[i]));
            }else{
                var size=Padding.SizeOf(fields[i].FieldType);
                this.places[i]=end;
                ranges.Add(new(this.offsets[i],end,size));
                end+=size;
            }
        }
        this.slotsAt=end;
        this.copies=Merge(ranges);
        this.variables=variables.ToArray();
        for(var i=0;i<fields.Length;i++){
            if(this.numbers[i]>=0){
                this.places[i]=end+this.numbers[i]*SlotBytes;
            }else{
            }
        }
        this.FixedBytes=end+this.variables.Length*SlotBytes;
    }
    /// <summary>列の並びを決められる型でなければ null。その型は MemoryPack でひとかたまりに書き、列だけの更新はできない。</summary>
    internal static RowLayout<TRow>? Create(Func<FieldInfo,bool> inKey){
        var type=typeof(TRow);
        if(!type.IsValueType||type.IsPrimitive||type.IsEnum){
            return null;
        }else{
        }
        var fields=type.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
        if(RuntimeHelpers.IsReferenceOrContainsReferences<TRow>()&&!PlainRecord.Is(type)){
            return null;
        }else{
            return new(fields,inKey);
        }
    }
    private static ColumnRange[] Merge(List<ColumnRange> ranges){
        ranges.Sort(static (a,b)=>a.To.CompareTo(b.To));
        var merged=new List<ColumnRange>();
        foreach(var range in ranges){
            if(merged.Count!=0&&merged[^1].To+merged[^1].Length==range.To&&merged[^1].From+merged[^1].Length==range.From){
                merged[^1]=merged[^1] with{Length=merged[^1].Length+range.Length};
            }else{
                merged.Add(range);
            }
        }
        return merged.ToArray();
    }
    // ---- 列の組 ----
    internal ColumnSet<TRow> Columns(IEnumerable<FieldInfo> chosen){
        var ranges=new List<ColumnRange>();
        var kept=new List<ColumnRange>();
        var numbers=new List<int>();
        var mask=new ulong[(this.fields.Length+63)/64];
        foreach(var field in chosen.Distinct()){
            var i=Array.IndexOf(this.fields,field);
            if(this.places[i]<0){
                // キーの列。更新する行とキーが同じなので、値も同じ
                continue;
            }else if(this.numbers[i]>=0){
                numbers.Add(this.numbers[i]);
                kept.Add(new(this.places[i],this.places[i],SlotBytes));
            }else{
                var size=Padding.SizeOf(field.FieldType);
                ranges.Add(new(this.offsets[i],this.places[i],size));
                kept.Add(new(this.places[i],this.places[i],size));
            }
            mask[i/64]|=1UL<<i;
        }
        numbers.Sort();
        return new(this,Merge(ranges),numbers.ToArray(),Merge(kept),mask);
    }
    internal FieldInfo? FieldOf(MemberInfo member){
        foreach(var field in this.fields){
            if(field.Name==member.Name||field.Name=="<"+member.Name+">k__BackingField"){
                return field;
            }else{
            }
        }
        return null;
    }
    // ---- 行全体 ----
    /// <summary>行を書き出す。返した場所は、同じスレッドで次に書き出すまで使える。</summary>
    internal ReadOnlySpan<byte> Encode(ref TRow row){
        var buffer=RowBuffer.Take(this.FixedBytes);
        Copy(this.copies,ref Unsafe.As<TRow,byte>(ref row),ref buffer[0]);
        var end=this.FixedBytes;
        for(var i=0;i<this.variables.Length;i++){
            var length=this.variables[i].Write(ref Unsafe.As<TRow,byte>(ref row),ref buffer,end);
            this.SetSlot(ref buffer[0],i,end,length);
            end+=Math.Max(length,0);
        }
        return buffer.AsSpan(0,end);
    }
    internal void Decode(ReadOnlySpan<byte> rest,ref TRow row){
        ref var from=ref MemoryMarshal.GetReference(rest);
        foreach(var range in this.copies){
            Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref Unsafe.As<TRow,byte>(ref row),range.From),ref Unsafe.Add(ref from,range.To),(uint)range.Length);
        }
        for(var i=0;i<this.variables.Length;i++){
            var (at,length)=this.Slot(ref from,i);
            if(length>=0){
                this.variables[i].Read(rest.Slice(at,length),ref Unsafe.As<TRow,byte>(ref row));
            }else{
            }
        }
    }
    internal static void Copy(ColumnRange[] ranges,ref byte from,ref byte to){
        foreach(var range in ranges){
            Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref to,range.To),ref Unsafe.Add(ref from,range.From),(uint)range.Length);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private (int At,int Length) Slot(ref byte rest,int number){
        ref var slot=ref Unsafe.Add(ref rest,this.slotsAt+number*SlotBytes);
        return (Unsafe.ReadUnaligned<int>(ref slot),Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref slot,4)));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private void SetSlot(ref byte rest,int number,int at,int length){
        ref var slot=ref Unsafe.Add(ref rest,this.slotsAt+number*SlotBytes);
        Unsafe.WriteUnaligned(ref slot,at);
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref slot,4),length);
    }
    // ---- 可変長の列だけ ----
    /// <summary>選んだ可変長の列の中身を続けて書き出す。返した場所は、同じスレッドで次に書き出すまで使える。</summary>
    internal ReadOnlySpan<byte> EncodeVariables(scoped ref TRow row,int[] numbers,scoped Span<int> lengths){
        var buffer=RowBuffer.Take(0);
        var end=0;
        for(var i=0;i<numbers.Length;i++){
            lengths[i]=this.variables[numbers[i]].Write(ref Unsafe.As<TRow,byte>(ref row),ref buffer,end);
            end+=Math.Max(lengths[i],0);
        }
        return buffer.AsSpan(0,end);
    }
    /// <summary>前の中身の場所に入らず、後ろの空きに書く量。</summary>
    internal int TailBytes(ref byte rest,int[] numbers,ReadOnlySpan<int> lengths,bool reuse){
        var tail=0;
        for(var i=0;i<numbers.Length;i++){
            if(!reuse||lengths[i]>this.Slot(ref rest,numbers[i]).Length){
                tail+=Math.Max(lengths[i],0);
            }else{
            }
        }
        return tail;
    }
    /// <summary>選んだ可変長の列を書き換える。<paramref name="reuse"/> なら、前の中身の場所に入る列はそこへ書く。使っている長さを返す。</summary>
    internal int WriteVariables(ref byte rest,int used,int[] numbers,ReadOnlySpan<int> lengths,ReadOnlySpan<byte> contents,bool reuse){
        for(var i=0;i<numbers.Length;i++){
            var before=this.Slot(ref rest,numbers[i]);
            int at;
            if(lengths[i]<0){
                at=0;
            }else if(reuse&&lengths[i]<=before.Length){
                at=before.At;
            }else{
                at=used;
                used+=lengths[i];
            }
            var length=Math.Max(lengths[i],0);
            contents[..length].CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref rest,at),length));
            contents=contents[length..];
            this.SetSlot(ref rest,numbers[i],at,lengths[i]);
        }
        return used;
    }
    /// <summary>選んだ列だけを新しい値にした行を、すき間なく書き出す。</summary>
    internal ReadOnlySpan<byte> Rebuild(scoped ReadOnlySpan<byte> rest,scoped ref TRow row,ColumnSet<TRow> columns,scoped ReadOnlySpan<int> lengths,scoped ReadOnlySpan<byte> contents){
        ref var from=ref MemoryMarshal.GetReference(rest);
        var buffer=RowBuffer.TakeSecond(rest.Length+contents.Length);
        rest[..this.FixedBytes].CopyTo(buffer);
        Copy(columns.Copies,ref Unsafe.As<TRow,byte>(ref row),ref buffer[0]);
        var end=this.FixedBytes;
        var next=0;
        for(var i=0;i<this.variables.Length;i++){
            scoped ReadOnlySpan<byte> content=default;
            int length;
            if(next<columns.Variables.Length&&columns.Variables[next]==i){
                length=lengths[next];
                content=contents[..Math.Max(length,0)];
                contents=contents[content.Length..];
                next++;
            }else{
                (var at,length)=this.Slot(ref from,i);
                if(length>0){
                    content=rest.Slice(at,length);
                }else{
                }
            }
            content.CopyTo(buffer.AsSpan(end));
            this.SetSlot(ref buffer[0],i,end,length);
            end+=content.Length;
        }
        return buffer.AsSpan(0,end);
    }
}
/// <summary>MemoryPack が全部の列をそのまま書く型か。書かない列や、専用の書き方のある型では、列ごとに書くと結果が変わる。</summary>
internal static class PlainRecord{
    internal static bool Is(Type type){
        var mark=type.GetCustomAttribute<global::MemoryPack.MemoryPackableAttribute>();
        if(mark is null||mark.GenerateType is not (global::MemoryPack.GenerateType.Object or global::MemoryPack.GenerateType.VersionTolerant)){
            return false;
        }else{
        }
        foreach(var method in type.GetMethods(BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)){
            if(HasMemoryPackMark(method)){
                return false;
            }else{
            }
        }
        foreach(var field in type.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)){
            MemberInfo member=field;
            bool isPublic;
            if(PropertyOf(type,field) is {} property){
                member=property;
                isPublic=property.GetMethod is {IsPublic:true};
            }else{
                isPublic=field.IsPublic;
            }
            if(!isPublic||HasMemoryPackMark(member)){
                return false;
            }else{
            }
        }
        return true;
        static bool HasMemoryPackMark(MemberInfo member)=>member.GetCustomAttributes().Any(static mark=>IsMemoryPack(mark.GetType()));
        static bool IsMemoryPack(Type? mark){
            for(;mark is not null;mark=mark.BaseType){
                if(mark.Namespace=="MemoryPack"&&mark.Name!="MemoryPackOrderAttribute"&&mark.Name!="MemoryPackConstructorAttribute"){
                    return true;
                }else{
                }
            }
            return false;
        }
    }
    internal static PropertyInfo? PropertyOf(Type type,FieldInfo field){
        if(field.Name.StartsWith('<')&&field.Name.EndsWith(">k__BackingField",StringComparison.Ordinal)){
            return type.GetProperty(field.Name[1..field.Name.IndexOf('>')],BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly);
        }else{
            return null;
        }
    }
}
/// <summary>書き出しに使う、スレッドごとの置き場。</summary>
internal static class RowBuffer{
    private const int KeptBytes=1<<20;
    [ThreadStatic]private static byte[]? first;
    [ThreadStatic]private static byte[]? second;
    internal static byte[] Take(int size)=>Take(ref first,size);
    internal static byte[] TakeSecond(int size)=>Take(ref second,size);
    private static byte[] Take(ref byte[]? kept,int size){
        if(kept is not null&&kept.Length>=size){
            return kept;
        }else{
        }
        var buffer=GC.AllocateUninitializedArray<byte>(Math.Max(size,512));
        if(buffer.Length<=KeptBytes){
            kept=buffer;
        }else{
        }
        return buffer;
    }
    /// <summary>書いた分を残して広げる。</summary>
    internal static void Ensure(ref byte[] buffer,int used,int more){
        if(buffer.Length-used<more){
            var larger=GC.AllocateUninitializedArray<byte>(Math.Max(checked(used+more),(int)Math.Min(buffer.Length*2L,Array.MaxLength)));
            buffer.AsSpan(0,used).CopyTo(larger);
            if(larger.Length<=KeptBytes){
                first=larger;
            }else{
            }
            buffer=larger;
        }else{
        }
    }
}
/// <summary>可変長の列1つの読み書き。null は長さ -1 にする。</summary>
internal abstract class VariableColumn(int offset){
    protected int Offset{get;}=offset;
    internal static VariableColumn Create(Type type,int offset){
        if(type==typeof(string)){
            return new TextColumn(offset);
        }else if(type==typeof(byte[])){
            return new BytesColumn(offset);
        }else{
            return (VariableColumn)Activator.CreateInstance(typeof(PackedColumn<>).MakeGenericType(type),offset)!;
        }
    }
    internal abstract int Write(ref byte row,ref byte[] buffer,int at);
    internal abstract void Read(ReadOnlySpan<byte> content,ref byte row);
    private sealed class TextColumn(int offset):VariableColumn(offset){
        internal override int Write(ref byte row,ref byte[] buffer,int at){
            var text=Unsafe.As<byte,string?>(ref Unsafe.Add(ref row,this.Offset));
            if(text is null){
                return -1;
            }else{
                RowBuffer.Ensure(ref buffer,at,checked(text.Length*3));
                return Encoding.UTF8.GetBytes(text,buffer.AsSpan(at));
            }
        }
        internal override void Read(ReadOnlySpan<byte> content,ref byte row)=>Unsafe.As<byte,string?>(ref Unsafe.Add(ref row,this.Offset))=Decode(content);
        /// <summary>英数字だけの文字列は、1バイトが1文字なので、数えずに広げるだけで済む。</summary>
        private static string Decode(ReadOnlySpan<byte> content){
            if(Ascii.IsValid(content)){
                return Encoding.Latin1.GetString(content);
            }else{
                return Encoding.UTF8.GetString(content);
            }
        }
    }
    private sealed class BytesColumn(int offset):VariableColumn(offset){
        internal override int Write(ref byte row,ref byte[] buffer,int at){
            var bytes=Unsafe.As<byte,byte[]?>(ref Unsafe.Add(ref row,this.Offset));
            if(bytes is null){
                return -1;
            }else{
                RowBuffer.Ensure(ref buffer,at,bytes.Length);
                bytes.CopyTo(buffer.AsSpan(at));
                return bytes.Length;
            }
        }
        internal override void Read(ReadOnlySpan<byte> content,ref byte row)=>Unsafe.As<byte,byte[]?>(ref Unsafe.Add(ref row,this.Offset))=content.ToArray();
    }
    /// <summary>文字列とバイト配列のほかの列。その列だけを MemoryPack で書く。</summary>
    private sealed class PackedColumn<T>(int offset):VariableColumn(offset){
        internal override int Write(ref byte row,ref byte[] buffer,int at){
            var bytes=Auto<T>.Serialize(ref Unsafe.As<byte,T>(ref Unsafe.Add(ref row,this.Offset)));
            RowBuffer.Ensure(ref buffer,at,bytes.Length);
            bytes.CopyTo(buffer.AsSpan(at));
            return bytes.Length;
        }
        internal override void Read(ReadOnlySpan<byte> content,ref byte row)=>Unsafe.As<byte,T>(ref Unsafe.Add(ref row,this.Offset))=Auto<T>.Deserialize(content);
    }
}
