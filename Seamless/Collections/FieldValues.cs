using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Seamless.Collections.Partitioned;
namespace Seamless.Collections;
/// <summary>書き出したバイトの上で、値を直す1つの手順。型ごとに1回だけ作る。渡された配列やオブジェクトには触らない。</summary>
internal abstract class ValueStep{
    /// <summary><paramref name="stride"/> バイトの値を続けて置いた範囲の、全部の値を直す。</summary>
    internal abstract void Apply(Span<byte> values,int stride);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static void ApplyAll(ValueStep[] steps,Span<byte> values,int stride){
        foreach(var step in steps){
            step.Apply(values,stride);
        }
    }
    /// <summary>NaN か、null の文字列があるか。<see cref="ValueSteps.Refusing"/> に入れた手順だけに聞く。</summary>
    internal abstract bool HasRefused(ReadOnlySpan<byte> values,int stride);
    internal static bool AnyRefused(ValueStep[] steps,ReadOnlySpan<byte> values,int stride){
        foreach(var step in steps){
            if(step.HasRefused(values,stride)){
                return true;
            }else{
            }
        }
        return false;
    }
}
/// <summary>
/// 値を直す手順の組。直す物がない型では、どれも空になる。
/// <see cref="Cleaning"/> は、値としては見えないバイト（列と列のすき間、null の <see cref="Nullable{T}"/> の中身）を0にする。書き出すたびに行う。
/// <see cref="Normalizing"/> は、等しいのにバイトが違う値を1つの形にそろえる。外から渡された値だけに行う。
/// <see cref="Refusing"/> は、<see cref="Seamless.Database.Relation{TRecord}"/> が断る値（NaN と null の文字列）を見つける。値は変えない。
/// <paramref name="keepsOwnEquality"/> が true なら、<c>Equals</c> を自分で書いた構造体の中はそろえない。
/// </summary>
internal sealed class ValueSteps(bool keepsOwnEquality=false){
    private readonly List<ValueStep> cleaning=[];
    private readonly List<ValueStep> normalizing=[];
    private readonly List<ValueStep> refusing=[];
    /// <summary><c>Equals</c> を自分で書いた構造体の中を調べているか。</summary>
    private bool isKept;
    internal ValueStep[] Cleaning=>this.cleaning.ToArray();
    internal ValueStep[] Normalizing=>this.normalizing.ToArray();
    internal ValueStep[] Refusing=>this.refusing.ToArray();
    internal bool IsEmpty=>this.cleaning.Count==0&&this.normalizing.Count==0;
    internal static ValueSteps Of(Type type){
        var steps=new ValueSteps();
        steps.Add(type,null,0);
        return steps;
    }
    /// <summary>値の全体の手順を、場所 <paramref name="at"/> に足す。</summary>
    internal void Add(Type type,FieldInfo? field,int at){
        this.Collect(type,field,at);
        var mask=Mask(type,field);
        if(mask.AsSpan().Contains((byte)0)){
            this.cleaning.Add(new Gaps(at,mask));
        }else{
        }
    }
    /// <summary>参照型を中に持つかもしれない値の手順を足す。参照型の先は見ない。すき間は、参照を含まないフィールドの中だけを0にする。</summary>
    internal void AddOpen(Type type,FieldInfo? field,int at){
        if(type==typeof(string)){
            this.refusing.Add(new MissingText(at));
        }else if(!type.IsValueType){
        }else if(!Padding.ContainsReferences(type)){
            this.Add(type,field,at);
        }else if(Nullable.GetUnderlyingType(type) is {} underlying){
            var inner=this.Inner();
            inner.AddOpen(underlying,null,0);
            // 参照を含むので、null のときに中身をまとめて0にはしない
            this.AddOptional(type,underlying,at,inner,false);
        }else{
            var outer=this.isKept;
            this.isKept|=keepsOwnEquality&&HasOwnEquality(type);
            foreach(var (part,place) in FieldTypes.Fields(type)){
                this.AddOpen(part.FieldType,part,at+place);
            }
            this.isKept=outer;
        }
    }
    internal static bool HasGap(Type type,FieldInfo? field)=>Mask(type,field).AsSpan().Contains((byte)0);
    private static byte[] Mask(Type type,FieldInfo? field){
        var mask=new byte[Padding.SizeOf(type)];
        if(field is not null&&field.IsDefined(typeof(FixedBufferAttribute),false)){
            mask.AsSpan().Fill(0xFF);
        }else{
            Padding.Mark(type,mask);
        }
        return mask;
    }
    /// <summary>すき間のほかの手順を足す。</summary>
    internal void Collect(Type type,FieldInfo? field,int at){
        if(type==typeof(double)){
            this.AddScalar(new Scalar<double>(at,ScalarNormalization.Normalize,double.IsNaN));
        }else if(type==typeof(float)){
            this.AddScalar(new Scalar<float>(at,ScalarNormalization.Normalize,float.IsNaN));
        }else if(type==typeof(Half)){
            this.AddScalar(new Scalar<Half>(at,ScalarNormalization.Normalize,Half.IsNaN));
        }else if(type==typeof(decimal)){
            this.AddScalar(new Scalar<decimal>(at,ScalarNormalization.Normalize,null));
        }else if(type==typeof(DateTimeOffset)){
            this.AddScalar(new Scalar<DateTimeOffset>(at,ScalarNormalization.Normalize,null));
        }else if(type==typeof(DateTime)){
            this.AddScalar(new Scalar<DateTime>(at,ScalarNormalization.Normalize,null));
        }else if(type.IsPrimitive||type.IsEnum){
        }else if(Nullable.GetUnderlyingType(type) is {} underlying){
            var inner=this.Inner();
            inner.Collect(underlying,null,0);
            this.AddOptional(type,underlying,at,inner,true);
        }else if(FieldTypes.IsFloatingVector(type)){
            // 中のフィールドは整数に見えるので、要素の型で調べる
            this.Repeat(type,type.GetGenericArguments()[0],at);
        }else if(field?.GetCustomAttribute<FixedBufferAttribute>() is {} buffer){
            this.Repeat(type,buffer.ElementType,at);
        }else{
            var outer=this.isKept;
            this.isKept|=keepsOwnEquality&&HasOwnEquality(type);
            if(type.IsDefined(typeof(InlineArrayAttribute),false)){
                this.Repeat(type,FieldTypes.Fields(type).First().Field.FieldType,at);
            }else{
                foreach(var (part,place) in FieldTypes.Fields(type)){
                    this.Collect(part.FieldType,part,at+place);
                }
            }
            this.isKept=outer;
        }
    }
    /// <summary>同じ決まりで、中の値を調べる組。</summary>
    private ValueSteps Inner()=>new(keepsOwnEquality){isKept=this.isKept};
    private void AddScalar<TValue>(Scalar<TValue> step){
        if(!this.isKept){
            this.normalizing.Add(step);
        }else{
        }
        if(step.CanRefuse){
            this.refusing.Add(step);
        }else{
        }
    }
    private void AddOptional(Type type,Type underlying,int at,ValueSteps inner,bool clears){
        var value=type.GetField("value",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var place=new Optional.Place(at,Padding.SizeOf(type),at+Padding.OffsetOf(type,value),Padding.SizeOf(underlying));
        if(clears||inner.cleaning.Count!=0){
            this.cleaning.Add(new Optional(place,inner.Cleaning,clears));
        }else{
        }
        if(inner.normalizing.Count!=0){
            this.normalizing.Add(new Optional(place,inner.Normalizing,false));
        }else{
        }
        if(inner.refusing.Count!=0){
            this.refusing.Add(new Optional(place,inner.Refusing,false));
        }else{
        }
    }
    /// <summary>
    /// <c>Equals</c> を自分で書いた構造体か。.NET の組と数値の型、コンパイラーが <c>Equals</c> を作った record、生成した行型は除く。
    /// </summary>
    internal static bool HasOwnEquality(Type type){
        if(FieldTypes.IsSystem(type)&&typeof(ITuple).IsAssignableFrom(type)){
            return false;
        }else if(IsNumericGroup(type)){
            return false;
        }else if(type.GetNestedType("Strategy") is {} strategy&&typeof(IRecordStrategy<>).MakeGenericType(type).IsAssignableFrom(strategy)){
            return false;
        }else if(IsWritten(type.GetMethod(nameof(object.Equals),[typeof(object)])!)){
            return true;
        }else{
            var equatable=typeof(IEquatable<>).MakeGenericType(type);
            return equatable.IsAssignableFrom(type)&&IsWritten(type.GetInterfaceMap(equatable).TargetMethods[0]);
        }
        bool IsWritten(MethodInfo method)=>method.DeclaringType==type&&!method.IsDefined(typeof(CompilerGeneratedAttribute),false);
    }
    /// <summary>小数を並べた .NET の数値の型。<c>Equals</c> を持つが、中の小数は要素ごとにそろえる。</summary>
    private static bool IsNumericGroup(Type type)=>type==typeof(Vector2)||type==typeof(Vector3)||type==typeof(Vector4)||type==typeof(Quaternion)
        ||type==typeof(Plane)||type==typeof(Matrix3x2)||type==typeof(Matrix4x4)||type==typeof(Complex);
    private void Repeat(Type type,Type element,int at){
        var inner=this.Inner();
        inner.Collect(element,null,0);
        if(inner.cleaning.Count!=0){
            this.cleaning.Add(new Repeated(at,Padding.SizeOf(type),Padding.SizeOf(element),inner.Cleaning));
        }else{
        }
        if(inner.normalizing.Count!=0){
            this.normalizing.Add(new Repeated(at,Padding.SizeOf(type),Padding.SizeOf(element),inner.Normalizing));
        }else{
        }
        if(inner.refusing.Count!=0){
            this.refusing.Add(new Repeated(at,Padding.SizeOf(type),Padding.SizeOf(element),inner.Refusing));
        }else{
        }
    }
    private sealed class Scalar<TValue>(int at,Func<TValue,TValue> normalize,Func<TValue,bool>? isRefused):ValueStep{
        internal bool CanRefuse=>isRefused is not null;
        internal override bool HasRefused(ReadOnlySpan<byte> values,int stride){
            for(;!values.IsEmpty;values=values[stride..]){
                if(isRefused!(Unsafe.ReadUnaligned<TValue>(ref MemoryMarshal.GetReference(values.Slice(at,Unsafe.SizeOf<TValue>()))))){
                    return true;
                }else{
                }
            }
            return false;
        }
        internal override void Apply(Span<byte> values,int stride){
            for(;!values.IsEmpty;values=values[stride..]){
                ref var place=ref MemoryMarshal.GetReference(values.Slice(at,Unsafe.SizeOf<TValue>()));
                Unsafe.WriteUnaligned(ref place,normalize(Unsafe.ReadUnaligned<TValue>(ref place)));
                // 構造体ごと書き戻すと、DateTimeOffset のすき間に、決まっていないバイトが戻る
                Padding<TValue>.Clear(ref Unsafe.As<byte,TValue>(ref place));
            }
        }
    }
    /// <summary><see cref="Nullable{T}"/>。値があるかの印は、先頭の1バイト。</summary>
    private sealed class Optional(Optional.Place place,ValueStep[] inner,bool clears):ValueStep{
        internal readonly record struct Place(int At,int Size,int ValueAt,int ValueSize);
        internal override bool HasRefused(ReadOnlySpan<byte> values,int stride){
            for(;!values.IsEmpty;values=values[stride..]){
                if(values[place.At]!=0&&AnyRefused(inner,values.Slice(place.ValueAt,place.ValueSize),place.ValueSize)){
                    return true;
                }else{
                }
            }
            return false;
        }
        internal override void Apply(Span<byte> values,int stride){
            for(;!values.IsEmpty;values=values[stride..]){
                if(values[place.At]!=0){
                    ApplyAll(inner,values.Slice(place.ValueAt,place.ValueSize),place.ValueSize);
                }else if(clears){
                    values.Slice(place.At,place.Size).Clear();
                }else{
                }
            }
        }
    }
    /// <summary>構造体の中に続けて置いた、同じ型の値。</summary>
    private sealed class Repeated(int at,int size,int elementSize,ValueStep[] inner):ValueStep{
        internal override bool HasRefused(ReadOnlySpan<byte> values,int stride){
            for(;!values.IsEmpty;values=values[stride..]){
                if(AnyRefused(inner,values.Slice(at,size),elementSize)){
                    return true;
                }else{
                }
            }
            return false;
        }
        internal override void Apply(Span<byte> values,int stride){
            for(;!values.IsEmpty;values=values[stride..]){
                ApplyAll(inner,values.Slice(at,size),elementSize);
            }
        }
    }
    /// <summary>null かもしれない文字列。値は変えない。</summary>
    private sealed class MissingText(int at):ValueStep{
        internal override void Apply(Span<byte> values,int stride){
        }
        internal override bool HasRefused(ReadOnlySpan<byte> values,int stride){
            for(;!values.IsEmpty;values=values[stride..]){
                if(FieldMemory.Reference(ref MemoryMarshal.GetReference(values),at) is null){
                    return true;
                }else{
                }
            }
            return false;
        }
    }
    /// <summary>列のあるバイトは0xFF、すき間は0の印で、すき間を消す。</summary>
    private sealed class Gaps(int at,byte[] mask):ValueStep{
        internal override bool HasRefused(ReadOnlySpan<byte> values,int stride)=>false;
        internal override void Apply(Span<byte> values,int stride){
            for(;!values.IsEmpty;values=values[stride..]){
                for(var i=0;i<mask.Length;i++){
                    values[at+i]&=mask[i];
                }
            }
        }
    }
}
/// <summary>
/// 参照型を持つ構造体や、クラスの中身の書き方。長さの決まった列、参照型の列ごとの長さ、それぞれの中身の順に置く。長さ -1 は null。
/// どちらの列も宣言した順に置く。参照を持つ型のメモリの中の順は .NET が決め、版で変わるかもしれないので、保存には使わない。
/// </summary>
internal sealed class ColumnLayout{
    private readonly ColumnRange[] copies;
    private readonly ValueStep[] cleaning;
    private readonly ValueStep[] normalizing;
    private readonly (int At,ReferenceCodec Codec)[] columns;
    /// <summary>列と、書き出した行の中の場所。</summary>
    private readonly global::System.Collections.Generic.Dictionary<(int At,int Length),KeyPart> parts=[];
    /// <summary>長さの決まった列の合計。この後ろに、参照型の列ごとの長さを置く。</summary>
    private readonly int fixedBytes;
    private readonly int contentsAt;
    /// <summary>そろえる物があるか。</summary>
    internal bool Normalizes{get;}
    private ColumnLayout(List<FieldLeaf> leaves){
        var copies=new List<ColumnRange>();
        var columns=new List<(int At,ReferenceCodec Codec)>();
        var steps=new ValueSteps();
        foreach(var leaf in leaves){
            if(leaf.Length==0){
                this.parts[(leaf.At,0)]=new(columns.Count,0);
                columns.Add((leaf.At,ReferenceCodec.Create(leaf.Type)));
                continue;
            }else{
            }
            this.parts[(leaf.At,leaf.Length)]=new(this.fixedBytes,leaf.Length);
            steps.Add(leaf.Type,leaf.Field,this.fixedBytes);
            // 宣言した順とメモリの中の順が両方続いていれば、1回で写せる
            if(copies.Count!=0&&copies[^1].From+copies[^1].Length==leaf.At){
                copies[^1]=copies[^1] with{Length=copies[^1].Length+leaf.Length};
            }else{
                copies.Add(new(leaf.At,this.fixedBytes,leaf.Length));
            }
            this.fixedBytes+=leaf.Length;
        }
        this.copies=copies.ToArray();
        this.columns=columns.ToArray();
        this.cleaning=steps.Cleaning;
        this.normalizing=steps.Normalizing;
        this.contentsAt=this.fixedBytes+this.columns.Length*4;
        this.Normalizes=this.normalizing.Length!=0||this.columns.Any(static column=>column.Codec.Normalizes);
    }
    /// <summary>構造体やクラスの中身。</summary>
    internal static ColumnLayout OfContent(Type type)=>new(FieldLeaf.Open(type));
    /// <summary>値を1つ置く場所。参照型の値は、列が1つの構造体と同じに書く。</summary>
    internal static ColumnLayout OfSlot(Type type)=>new(FieldLeaf.Of(type));
    /// <summary>値の中の列が、書き出した行のどこにあるか。</summary>
    internal KeyPart PartOf(int at,int length)=>this.parts[(at,length)];
    internal int Measure(ref byte row){
        var size=this.contentsAt;
        foreach(var column in this.columns){
            if(FieldMemory.Reference(ref row,column.At) is {} value){
                size=checked(size+column.Codec.Measure(value));
            }else{
            }
        }
        return size;
    }
    /// <summary>値を書き、書いた長さを返す。値はそろえない。</summary>
    internal int Write(ref byte row,Span<byte> to){
        var values=to[..this.fixedBytes];
        foreach(var copy in this.copies){
            MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref row,copy.From),copy.Length).CopyTo(values[copy.To..]);
        }
        ValueStep.ApplyAll(this.cleaning,values,this.fixedBytes);
        var end=this.contentsAt;
        for(var i=0;i<this.columns.Length;i++){
            var length=-1;
            if(FieldMemory.Reference(ref row,this.columns[i].At) is {} value){
                length=this.columns[i].Codec.Write(value,to[end..]);
                end+=length;
            }else{
            }
            BinaryPrimitives.WriteInt32LittleEndian(to[(this.fixedBytes+i*4)..],length);
        }
        return end;
    }
    /// <summary>書き出した行の値をそろえる。長さは変わらない。</summary>
    internal void Normalize(Span<byte> row){
        if(!this.Normalizes){
            return;
        }else{
        }
        ValueStep.ApplyAll(this.normalizing,row[..this.fixedBytes],this.fixedBytes);
        var end=this.contentsAt;
        for(var i=0;i<this.columns.Length;i++){
            var length=this.LengthOf(row,i);
            if(length==-1){
                continue;
            }else if(this.columns[i].Codec.Normalizes){
                this.columns[i].Codec.Normalize(row.Slice(end,length));
            }else{
            }
            end+=length;
        }
    }
    internal void Read(ReadOnlySpan<byte> from,ref byte row){
        foreach(var copy in this.copies){
            from.Slice(copy.To,copy.Length).CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref row,copy.From),copy.Length));
        }
        var end=this.contentsAt;
        for(var i=0;i<this.columns.Length;i++){
            var length=this.LengthOf(from,i);
            if(length!=-1){
                FieldMemory.Reference(ref row,this.columns[i].At)=this.columns[i].Codec.Read(from.Slice(end,length));
                end+=length;
            }else{
            }
        }
    }
    /// <summary>書き出した行の中の、参照型の列の中身。</summary>
    internal ReadOnlySpan<byte> Content(ReadOnlySpan<byte> row,int number){
        var at=this.contentsAt;
        for(var i=0;i<number;i++){
            at+=Math.Max(this.LengthOf(row,i),0);
        }
        return row.Slice(at,Math.Max(this.LengthOf(row,number),0));
    }
    private int LengthOf(ReadOnlySpan<byte> row,int number)=>BinaryPrimitives.ReadInt32LittleEndian(row[(this.fixedBytes+number*4)..]);
    /// <summary>参照型の列に null があるか。クラスの列の中も見る。配列の要素は見ない。</summary>
    internal bool HasNull(ref byte row){
        foreach(var column in this.columns){
            if(FieldMemory.Reference(ref row,column.At) is not {} value||column.Codec.HasNull(value)){
                return true;
            }else{
            }
        }
        return false;
    }
}
/// <summary>参照型の値の、中身の書き方。型ごとに1つ作る。null は、置く側が長さ -1 で表す。</summary>
internal abstract class ReferenceCodec{
    internal static ReferenceCodec Create(Type type){
        if(type==typeof(string)){
            return new Text();
        }else if(!type.IsArray){
            return new Class(type);
        }else if(Padding.ContainsReferences(type.GetElementType()!)){
            return (ReferenceCodec)Activator.CreateInstance(typeof(ListedArray<>).MakeGenericType(type.GetElementType()!))!;
        }else{
            return (ReferenceCodec)Activator.CreateInstance(typeof(PlainArray<>).MakeGenericType(type.GetElementType()!))!;
        }
    }
    /// <summary>そろえる物があるか。</summary>
    internal virtual bool Normalizes=>false;
    /// <summary>書き出す長さ。直せない文字列は、ここで例外になる。</summary>
    internal abstract int Measure(object value);
    /// <summary>値はそろえずに書き、書いた長さを返す。</summary>
    internal abstract int Write(object value,Span<byte> to);
    /// <summary>書き出した中身の値をそろえる。長さは変わらない。</summary>
    internal virtual void Normalize(Span<byte> content){
    }
    internal abstract object Read(ReadOnlySpan<byte> from);
    internal virtual bool HasNull(object value)=>false;
    private static InvalidDataException Broken()=>new("The bytes of a FieldSet are broken. The number of array elements does not match the length.");
    private sealed class Text:ReferenceCodec{
        /// <summary>直せない文字列を、別の文字に置き換えずに例外にする。置き換えると、違う文字列が同じバイトになる。</summary>
        private static readonly UTF8Encoding Strict=new(false,true);
        internal override int Measure(object value)=>Strict.GetByteCount(Unsafe.As<string>(value));
        internal override int Write(object value,Span<byte> to)=>Strict.GetBytes(Unsafe.As<string>(value),to);
        internal override object Read(ReadOnlySpan<byte> from)=>Strict.GetString(from);
    }
    /// <summary>sealed なクラス。読み戻すときは、コンストラクターを呼ばずに列を入れる。</summary>
    private sealed class Class(Type type):ReferenceCodec{
        private readonly ColumnLayout layout=ColumnLayout.OfContent(type);
        internal override bool Normalizes=>this.layout.Normalizes;
        internal override int Measure(object value)=>this.layout.Measure(ref FieldMemory.StartOf(value));
        internal override int Write(object value,Span<byte> to)=>this.layout.Write(ref FieldMemory.StartOf(value),to);
        internal override void Normalize(Span<byte> content)=>this.layout.Normalize(content);
        internal override object Read(ReadOnlySpan<byte> from){
            var value=RuntimeHelpers.GetUninitializedObject(type);
            this.layout.Read(from,ref FieldMemory.StartOf(value));
            return value;
        }
        internal override bool HasNull(object value)=>this.layout.HasNull(ref FieldMemory.StartOf(value));
    }
    /// <summary>要素が参照を含まない配列。要素を、メモリの中と同じ並びで続けて置く。</summary>
    private sealed class PlainArray<TElement>:ReferenceCodec{
        private readonly ValueStep[] cleaning=ValueSteps.Of(typeof(TElement)).Cleaning;
        private readonly ValueStep[] normalizing=ValueSteps.Of(typeof(TElement)).Normalizing;
        internal override bool Normalizes=>this.normalizing.Length!=0;
        private static Span<byte> Bytes(TElement[] values)=>MemoryMarshal.CreateSpan(ref Unsafe.As<TElement,byte>(ref MemoryMarshal.GetArrayDataReference(values)),checked(values.Length*Unsafe.SizeOf<TElement>()));
        internal override int Measure(object value)=>Bytes(Unsafe.As<TElement[]>(value)).Length;
        internal override int Write(object value,Span<byte> to){
            var bytes=Bytes(Unsafe.As<TElement[]>(value));
            bytes.CopyTo(to);
            ValueStep.ApplyAll(this.cleaning,to[..bytes.Length],Unsafe.SizeOf<TElement>());
            return bytes.Length;
        }
        internal override void Normalize(Span<byte> content)=>ValueStep.ApplyAll(this.normalizing,content,Unsafe.SizeOf<TElement>());
        internal override object Read(ReadOnlySpan<byte> from){
            var (count,rest)=Math.DivRem(from.Length,Unsafe.SizeOf<TElement>());
            if(rest!=0){
                throw Broken();
            }else{
            }
            var values=new TElement[count];
            from.CopyTo(Bytes(values));
            return values;
        }
    }
    /// <summary>要素が参照型か、参照を含む構造体の配列。集合と同じ形で、並べ替えずに置く。</summary>
    private sealed class ListedArray<TElement>:ReferenceCodec{
        private readonly ColumnLayout layout=ColumnLayout.OfSlot(typeof(TElement));
        internal override bool Normalizes=>this.layout.Normalizes;
        internal override int Measure(object value){
            var values=Unsafe.As<TElement[]>(value);
            var size=ListedPlaces.Header(values.Length);
            for(var i=0;i<values.Length;i++){
                size=checked(size+this.layout.Measure(ref Unsafe.As<TElement,byte>(ref values[i])));
            }
            return size;
        }
        internal override int Write(object value,Span<byte> to){
            var values=Unsafe.As<TElement[]>(value);
            BinaryPrimitives.WriteInt32LittleEndian(to,values.Length);
            var header=ListedPlaces.Header(values.Length);
            var end=0;
            for(var i=0;i<values.Length;i++){
                end+=this.layout.Write(ref Unsafe.As<TElement,byte>(ref values[i]),to[(header+end)..]);
                ListedPlaces.SetEnd(to,i,end);
            }
            return header+end;
        }
        internal override void Normalize(Span<byte> content){
            var count=BinaryPrimitives.ReadInt32LittleEndian(content);
            var elements=content[ListedPlaces.Header(count)..];
            for(var i=0;i<count;i++){
                this.layout.Normalize(elements[ListedPlaces.End(content,i-1)..ListedPlaces.End(content,i)]);
            }
        }
        internal override object Read(ReadOnlySpan<byte> from){
            var count=BinaryPrimitives.ReadInt32LittleEndian(from);
            if(count<0||!ListedPlaces.Fits(from,count)){
                throw Broken();
            }else{
            }
            var values=new TElement[count];
            var elements=from[ListedPlaces.Header(count)..];
            for(var i=0;i<count;i++){
                this.layout.Read(elements[ListedPlaces.End(from,i-1)..ListedPlaces.End(from,i)],ref Unsafe.As<TElement,byte>(ref values[i]));
            }
            return values;
        }
    }
}
