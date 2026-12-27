using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace Seamless.Collections.Partitioned;
/// <summary>値の中の場所 <paramref name="From"/> と、書き出した場所 <paramref name="To"/> の対応。</summary>
internal readonly record struct ColumnRange(int From,int To,int Length);
/// <summary>固定長の部分のうち、前の値を残す場所。</summary>
internal readonly record struct KeptRange(int At,int Length);
/// <summary>
/// 行の値の、キーのほかの部分の並び。型ごとに1つ作る。
/// 固定長の部分に、固定長の列と、可変長の列の [位置][長さ] を、どちらも宣言した順に置く。可変長の列の中身は、その後ろに積む。長さ -1 は null。
/// 固定長の列は、1つずつ <see cref="SavedLayout"/> の形にして続けて置く。形を決められない型の列だけは、メモリのまま置く。
/// 参照を含まない型では、<see cref="SavedForm{T}"/> の形がそのまま固定長の部分になる。
/// </summary>
internal sealed class RowLayout<TRow>{
    private const int SlotBytes=8;
    private readonly FieldInfo[] fields;
    private readonly int[] offsets;
    /// <summary>列ごとの、固定長の部分の中の長さ。可変長の列では0。</summary>
    private readonly int[] lengths;
    /// <summary>列ごとの、固定長の部分の中の場所。キーから戻す列は -1。</summary>
    private readonly int[] places;
    /// <summary>列ごとの、可変長の列としての番号。固定長の列は -1。</summary>
    private readonly int[] numbers;
    /// <summary>固定長の列を写す手順。参照を含まない型では使わない。</summary>
    private readonly SavedPlan? plan;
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
        this.lengths=new int[fields.Length];
        if(!RuntimeHelpers.IsReferenceOrContainsReferences<TRow>()){
            if(SavedForm.IsDecided(typeof(TRow))){
                this.places=SavedPlan.PlacesOf(typeof(TRow));
                this.lengths=fields.Select(SavedPlan.LengthOf).ToArray();
            }else{
                this.places=this.offsets;
                this.lengths=fields.Select(static field=>Padding.SizeOf(field.FieldType)).ToArray();
            }
            this.variables=[];
            this.FixedBytes=SavedForm<TRow>.Length;
            return;
        }else{
        }
        var end=0;
        var columns=new List<PlacedColumn>();
        var variables=new List<VariableColumn>();
        for(var i=0;i<fields.Length;i++){
            if(inKey(fields[i])){
                this.places[i]=-1;
            }else if(Padding.ContainsReferences(fields[i].FieldType)){
                this.numbers[i]=variables.Count;
                variables.Add(VariableColumn.Create(fields[i].FieldType,this.offsets[i]));
            }else{
                this.places[i]=end;
                this.lengths[i]=SavedPlan.LengthOf(fields[i]);
                columns.Add(new(fields[i].FieldType,fields[i],this.offsets[i],end));
                end+=this.lengths[i];
            }
        }
        this.slotsAt=end;
        this.plan=SavedPlan.Of(columns,end);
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
        if(RuntimeHelpers.IsReferenceOrContainsReferences<TRow>()&&!PlainRecord.Is(type)){
            return null;
        }else{
            return new(RowSamples.Fields(type).ToArray(),inKey);
        }
    }
    private static KeptRange[] Merge(List<KeptRange> ranges){
        ranges.Sort(static (a,b)=>a.At.CompareTo(b.At));
        var merged=new List<KeptRange>();
        foreach(var range in ranges){
            if(merged.Count!=0&&merged[^1].At+merged[^1].Length==range.At){
                merged[^1]=merged[^1] with{Length=merged[^1].Length+range.Length};
            }else{
                merged.Add(range);
            }
        }
        return merged.ToArray();
    }
    // ---- 列の組 ----
    internal ColumnSet<TRow> Columns(IEnumerable<FieldInfo> chosen){
        var columns=new List<PlacedColumn>();
        var kept=new List<KeptRange>();
        var numbers=new List<int>();
        var mask=new ulong[(this.fields.Length+63)/64];
        foreach(var field in chosen.Distinct()){
            var i=Array.IndexOf(this.fields,field);
            if(this.places[i]<0){
                // キーの列。更新する行とキーが同じなので、値も同じ
                continue;
            }else if(this.numbers[i]>=0){
                numbers.Add(this.numbers[i]);
                kept.Add(new(this.places[i],SlotBytes));
            }else{
                columns.Add(new(field.FieldType,field,this.offsets[i],this.places[i]));
                kept.Add(new(this.places[i],this.lengths[i]));
            }
            mask[i/64]|=1UL<<i;
        }
        numbers.Sort();
        return new(this,SavedPlan.Of(columns,0),numbers.ToArray(),Merge(kept),mask);
    }
    /// <summary>固定長の部分の中の、列の場所。</summary>
    internal int PlaceOf(FieldInfo field)=>this.places[Array.FindIndex(this.fields,own=>own.MetadataToken==field.MetadataToken)];
    /// <summary>形の記録に書く列。キーから戻す列と、MemoryPack で書く列は、型の前に印を付ける。可変長の列の場所と長さは、[位置][長さ] の枠のもの。</summary>
    internal RowColumn[] Describe()=>this.fields.Select((field,i)=>{
        var name=RowSamples.ColumnName(field);
        var type=RowSamples.NameOf(field.FieldType);
        if(this.places[i]<0){
            return new RowColumn(name,"Key:"+type);
        }else{
        }
        if(!SavedForm.IsDecided(field.FieldType)){
            type=SavedForm.PackedEncoding+":"+type;
        }else{
        }
        if(this.numbers[i]>=0){
            return new RowColumn(name,type,this.places[i],SlotBytes);
        }else{
            return new RowColumn(name,type,this.places[i],this.lengths[i]);
        }
    }).ToArray();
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
        var buffer=RowBuffer.Take(ref RowBuffer.Row,this.FixedBytes);
        this.plan!.WriteWhole(ref Unsafe.As<TRow,byte>(ref row),ref buffer[0]);
        var end=this.FixedBytes;
        for(var i=0;i<this.variables.Length;i++){
            var length=this.variables[i].Write(ref Unsafe.As<TRow,byte>(ref row),ref buffer,end);
            this.SetSlot(ref buffer[0],i,end,length);
            end+=Math.Max(length,0);
        }
        RowBuffer.Keep(ref RowBuffer.Row,buffer);
        return buffer.AsSpan(0,end);
    }
    internal void Decode(ReadOnlySpan<byte> rest,ref TRow row){
        ref var from=ref MemoryMarshal.GetReference(rest);
        this.plan!.Read(ref from,ref Unsafe.As<TRow,byte>(ref row));
        for(var i=0;i<this.variables.Length;i++){
            var (at,length)=this.Slot(ref from,i);
            if(length>=0){
                this.variables[i].Read(rest.Slice(at,length),ref Unsafe.As<TRow,byte>(ref row));
            }else{
            }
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
        var buffer=RowBuffer.Take(ref RowBuffer.Row,0);
        var end=0;
        for(var i=0;i<numbers.Length;i++){
            lengths[i]=this.variables[numbers[i]].Write(ref Unsafe.As<TRow,byte>(ref row),ref buffer,end);
            end+=Math.Max(lengths[i],0);
        }
        RowBuffer.Keep(ref RowBuffer.Row,buffer);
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
        var buffer=RowBuffer.Take(ref RowBuffer.Second,rest.Length+contents.Length);
        rest[..this.FixedBytes].CopyTo(buffer);
        columns.Write(ref row,ref buffer[0]);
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
