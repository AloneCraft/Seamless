using System;
using System.Buffers.Binary;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using Seamless.Collections.Serializers;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 参照を含む値の中身の書き方。長さの決まった列、可変長の列ごとの長さ（4バイト）、可変長の列の中身の順に置く。長さ -1 は null。
/// どちらの列も宣言した順に置く。長さの決まった列は、1つずつ <see cref="SavedLayout"/> の形にして、続けて置く。
/// </summary>
internal sealed class ContentLayout{
    private readonly SavedPlan plan;
    private readonly VariableColumn[] variables;
    private ContentLayout(List<PlacedColumn> columns,List<VariableColumn> variables,int fixedBytes){
        this.plan=SavedPlan.Of(columns,fixedBytes);
        this.variables=variables.ToArray();
    }
    /// <summary>値を1つ置く場所。</summary>
    internal static ContentLayout OfValue(Type type)=>Create(type,true);
    /// <summary>クラスの中の列。</summary>
    internal static ContentLayout OfFields(Type type)=>Create(type,false);
    private static ContentLayout Create(Type type,bool isValue){
        var columns=new List<PlacedColumn>();
        var variables=new List<VariableColumn>();
        var end=0;
        if(isValue){
            Add(type,null,0);
        }else{
            AddFields(type,0);
        }
        return new(columns,variables,end);
        void AddFields(Type owner,int at){
            foreach(var (field,place) in FieldTypes.Fields(owner)){
                Add(field.FieldType,field,at+place);
            }
        }
        void Add(Type part,FieldInfo? field,int at){
            if(!Padding.ContainsReferences(part)){
                columns.Add(new(part,field,at,end));
                end+=SavedPlan.LengthOf(field!);
            }else if(part.IsValueType&&Nullable.GetUnderlyingType(part) is null){
                AddFields(part,at);
            }else{
                variables.Add(VariableColumn.Create(part,at));
            }
        }
    }
    /// <summary>値を <paramref name="at"/> から書き、書いた長さを返す。</summary>
    internal int Write(ref byte value,ref byte[] buffer,int at){
        var lengths=at+this.plan.Length;
        var end=lengths+this.variables.Length*4;
        RowBuffer.Ensure(ref buffer,at,end-at);
        if(this.plan.Length!=0){
            this.plan.WriteWhole(ref value,ref buffer[at]);
        }else{
        }
        foreach(var variable in this.variables){
            var length=variable.Write(ref value,ref buffer,end);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(lengths),length);
            lengths+=4;
            end+=Math.Max(length,0);
        }
        return end-at;
    }
    /// <param name="value">どの列も空の値。</param>
    internal void Read(ReadOnlySpan<byte> from,ref byte value){
        var lengths=this.plan.Length;
        var end=lengths+this.variables.Length*4;
        if(from.Length<end){
            throw Broken();
        }else{
        }
        this.plan.Read(ref MemoryMarshal.GetReference(from),ref value);
        foreach(var variable in this.variables){
            var length=BinaryPrimitives.ReadInt32LittleEndian(from[lengths..]);
            lengths+=4;
            if(length!=-1){
                variable.Read(from.Slice(end,length),ref value);
                end+=length;
            }else{
            }
        }
    }
    internal static InvalidDataException Broken()=>new("保存した行のバイトが壊れています。長さが合いません。");
}
/// <summary>可変長の列1つの読み書き。null は長さ -1 にする。</summary>
internal abstract class VariableColumn(int offset){
    protected int Offset{get;}=offset;
    internal static VariableColumn Create(Type type,int offset){
        if(type==typeof(string)){
            return new TextColumn(offset);
        }else if(!SavedForm.IsDecided(type)){
            return Make(typeof(PackedColumn<>),type);
        }else if(type.IsArray){
            var element=type.GetElementType()!;
            if(Padding.ContainsReferences(element)){
                return Make(typeof(ListedColumn<>),element);
            }else{
                return Make(typeof(PlainArrayColumn<>),element);
            }
        }else if(Nullable.GetUnderlyingType(type) is {} underlying){
            return Make(typeof(OptionalColumn<>),underlying);
        }else if(type.IsValueType){
            return new StructColumn(type,offset);
        }else{
            return new ClassColumn(type,offset);
        }
        VariableColumn Make(Type column,Type argument)=>(VariableColumn)Activator.CreateInstance(column.MakeGenericType(argument),offset)!;
    }
    /// <summary>中身を <paramref name="at"/> から書き、長さを返す。</summary>
    internal abstract int Write(ref byte row,ref byte[] buffer,int at);
    internal abstract void Read(ReadOnlySpan<byte> content,ref byte row);
    private sealed class TextColumn(int offset):VariableColumn(offset){
        internal override int Write(ref byte row,ref byte[] buffer,int at){
            var text=Unsafe.As<byte,string?>(ref Unsafe.Add(ref row,this.Offset));
            if(text is null){
                return -1;
            }else{
            }
            RowBuffer.Ensure(ref buffer,at,checked(text.Length*3));
            // 直せない文字を置き換えると、違う文字列が同じバイトになる
            if(Utf8.FromUtf16(text,buffer.AsSpan(at),out _,out var length,false)==OperationStatus.Done){
                return length;
            }else{
                throw new ArgumentException("対になっていない代用文字を含む文字列は、保存できません。");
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
    /// <summary>要素が参照を含まない配列。要素を、決めた形で続けて置く。</summary>
    private sealed class PlainArrayColumn<T>(int offset):VariableColumn(offset){
        private static int Size=>SavedLayout<T,DetectedCopies>.Length;
        internal override int Write(ref byte row,ref byte[] buffer,int at){
            var values=Unsafe.As<byte,T[]?>(ref Unsafe.Add(ref row,this.Offset));
            if(values is null){
                return -1;
            }else{
            }
            var length=checked(values.Length*Size);
            RowBuffer.Ensure(ref buffer,at,length);
            if(SavedLayout<T,DetectedCopies>.IsSolid){
                Bytes(values).CopyTo(buffer.AsSpan(at));
            }else{
                for(var i=0;i<values.Length;i++){
                    SavedLayout<T,DetectedCopies>.Write(ref values[i],ref buffer[at+i*Size]);
                }
            }
            return length;
        }
        internal override void Read(ReadOnlySpan<byte> content,ref byte row){
            var (count,rest)=Math.DivRem(content.Length,Size);
            if(rest!=0){
                throw ContentLayout.Broken();
            }else{
            }
            var values=new T[count];
            if(SavedLayout<T,DetectedCopies>.IsSolid){
                content.CopyTo(Bytes(values));
            }else{
                for(var i=0;i<values.Length;i++){
                    values[i]=SavedLayout<T,DetectedCopies>.Read(ref Unsafe.AsRef(in content[i*Size]));
                }
            }
            Unsafe.As<byte,T[]?>(ref Unsafe.Add(ref row,this.Offset))=values;
        }
        private static Span<byte> Bytes(T[] values)=>MemoryMarshal.CreateSpan(ref Unsafe.As<T,byte>(ref MemoryMarshal.GetArrayDataReference(values)),checked(values.Length*Size));
    }
    /// <summary>要素が参照を含む配列。件数、要素ごとの終わり、要素の順に置く。</summary>
    private sealed class ListedColumn<T>(int offset):VariableColumn(offset){
        private readonly ContentLayout element=ContentLayout.OfValue(typeof(T));
        internal override int Write(ref byte row,ref byte[] buffer,int at){
            var values=Unsafe.As<byte,T[]?>(ref Unsafe.Add(ref row,this.Offset));
            if(values is null){
                return -1;
            }else{
            }
            var header=ListedPlaces.Header(values.Length);
            RowBuffer.Ensure(ref buffer,at,header);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(at),values.Length);
            var end=0;
            for(var i=0;i<values.Length;i++){
                end=checked(end+this.element.Write(ref Unsafe.As<T,byte>(ref values[i]),ref buffer,at+header+end));
                ListedPlaces.SetEnd(buffer.AsSpan(at),i,end);
            }
            return header+end;
        }
        internal override void Read(ReadOnlySpan<byte> content,ref byte row){
            var count=BinaryPrimitives.ReadInt32LittleEndian(content);
            if(count<0||!Fits(content,count)){
                throw ContentLayout.Broken();
            }else{
            }
            var values=new T[count];
            var elements=content[ListedPlaces.Header(count)..];
            for(var i=0;i<count;i++){
                this.element.Read(elements[ListedPlaces.End(content,i-1)..ListedPlaces.End(content,i)],ref Unsafe.As<T,byte>(ref values[i]));
            }
            Unsafe.As<byte,T[]?>(ref Unsafe.Add(ref row,this.Offset))=values;
        }
        private static bool Fits(ReadOnlySpan<byte> content,int count){
            if(count==0){
                return content.Length==ListedPlaces.Header(0);
            }else{
                return ListedPlaces.Fits(content,count);
            }
        }
    }
    /// <summary>参照を含む構造体の <see cref="Nullable{T}"/>。null の見えない中身は書かない。</summary>
    private sealed class OptionalColumn<T>(int offset):VariableColumn(offset) where T:struct{
        private readonly ContentLayout value=ContentLayout.OfValue(typeof(T));
        internal override int Write(ref byte row,ref byte[] buffer,int at){
            if(Unsafe.As<byte,T?>(ref Unsafe.Add(ref row,this.Offset)) is {} held){
                return this.value.Write(ref Unsafe.As<T,byte>(ref held),ref buffer,at);
            }else{
                return -1;
            }
        }
        internal override void Read(ReadOnlySpan<byte> content,ref byte row){
            var held=default(T);
            this.value.Read(content,ref Unsafe.As<T,byte>(ref held));
            Unsafe.As<byte,T?>(ref Unsafe.Add(ref row,this.Offset))=held;
        }
    }
    private sealed class StructColumn(Type type,int offset):VariableColumn(offset){
        private readonly ContentLayout value=ContentLayout.OfValue(type);
        internal override int Write(ref byte row,ref byte[] buffer,int at)=>this.value.Write(ref Unsafe.Add(ref row,this.Offset),ref buffer,at);
        internal override void Read(ReadOnlySpan<byte> content,ref byte row)=>this.value.Read(content,ref Unsafe.Add(ref row,this.Offset));
    }
    /// <summary>sealed なクラス。読み戻すときは、コンストラクターを呼ばずに列を入れる。</summary>
    private sealed class ClassColumn(Type type,int offset):VariableColumn(offset){
        private readonly ContentLayout fields=ContentLayout.OfFields(type);
        internal override int Write(ref byte row,ref byte[] buffer,int at){
            if(FieldMemory.Reference(ref row,this.Offset) is {} held){
                return this.fields.Write(ref FieldMemory.StartOf(held),ref buffer,at);
            }else{
                return -1;
            }
        }
        internal override void Read(ReadOnlySpan<byte> content,ref byte row){
            var held=RuntimeHelpers.GetUninitializedObject(type);
            this.fields.Read(content,ref FieldMemory.StartOf(held));
            FieldMemory.Reference(ref row,this.Offset)=held;
        }
    }
    /// <summary>形を決められない型の列。その列だけを MemoryPack で書く。null も MemoryPack が書く。</summary>
    private sealed class PackedColumn<T>(int offset):VariableColumn(offset){
        internal override int Write(ref byte row,ref byte[] buffer,int at){
            var bytes=Serialize(ref Unsafe.As<byte,T>(ref Unsafe.Add(ref row,this.Offset)));
            RowBuffer.Ensure(ref buffer,at,bytes.Length);
            bytes.CopyTo(buffer.AsSpan(at));
            return bytes.Length;
        }
        private static ReadOnlySpan<byte> Serialize(ref T value){
            using var apart=new RowBuffer.Apart();
            return Auto<T>.Serialize(ref value);
        }
        internal override void Read(ReadOnlySpan<byte> content,ref byte row)=>Unsafe.As<byte,T>(ref Unsafe.Add(ref row,this.Offset))=Auto<T>.Deserialize(content);
    }
}
/// <summary>書き出しに使う、スレッドごとの置き場。</summary>
internal static class RowBuffer{
    private const int KeptBytes=1<<20;
    [ThreadStatic]private static byte[]? row;
    [ThreadStatic]private static byte[]? second;
    [ThreadStatic]private static byte[]? key;
    /// <summary>行を書く所。</summary>
    internal static ref byte[]? Row=>ref row;
    /// <summary>行の写しを作る所。</summary>
    internal static ref byte[]? Second=>ref second;
    /// <summary>キーを書く所。行を書いている間も中身が残る。</summary>
    internal static ref byte[]? Key=>ref key;
    internal static byte[] Take(ref byte[]? kept,int size){
        if(kept is not null&&kept.Length>=size){
            return kept;
        }else{
        }
        var buffer=GC.AllocateUninitializedArray<byte>(Math.Max(size,512));
        Keep(ref kept,buffer);
        return buffer;
    }
    /// <summary>書いている途中で広げた置き場を、次も使う。</summary>
    internal static void Keep(ref byte[]? kept,byte[] buffer){
        if(kept!=buffer&&buffer.Length<=KeptBytes){
            kept=buffer;
        }else{
        }
    }
    /// <summary>書いた分を残して広げる。</summary>
    internal static void Ensure(ref byte[] buffer,int used,int more){
        if(buffer.Length-used<more){
            var larger=GC.AllocateUninitializedArray<byte>(Math.Max(checked(used+more),(int)Math.Min(buffer.Length*2L,Array.MaxLength)));
            buffer.AsSpan(0,used).CopyTo(larger);
            buffer=larger;
        }else{
        }
    }
    /// <summary>MemoryPack の中で利用者の処理が動く間、置き場を隠す。その処理が独自の保存先を使っても、書きかけの行とキーを壊さない。</summary>
    internal readonly ref struct Apart{
        private readonly byte[]? row=RowBuffer.row;
        private readonly byte[]? second=RowBuffer.second;
        private readonly byte[]? key=RowBuffer.key;
        public Apart(){
            RowBuffer.row=null;
            RowBuffer.second=null;
            RowBuffer.key=null;
        }
        public void Dispose(){
            RowBuffer.row=this.row;
            RowBuffer.second=this.second;
            RowBuffer.key=this.key;
        }
    }
}
