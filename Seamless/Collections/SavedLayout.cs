using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Seamless.Collections.Partitioned;
namespace Seamless.Collections;
/// <summary>
/// 決めた形の中の列1つ。<paramref name="Number"/> は、宣言した順に1から数えた番号。利用者の構造体と組は中の列まで開き、
/// <see cref="Nullable{T}"/>、<see cref="InlineArrayAttribute"/> の型、固定長の配列は、全体で1つの列にする。
/// </summary>
internal readonly record struct SavedColumn(int Number,string Name,string Type,int At,int Length);
/// <summary>まとめて写す列を、型ごとに静的に決める。</summary>
internal interface ISavedCopies{
    /// <summary>メモリの並びが決めた形と同じ列でも、まとめて写さずに1つずつ変換するか。</summary>
    static abstract bool AlwaysConverts{get;}
}
/// <summary>メモリの並びが決めた形と同じ列は、まとめて写す。</summary>
internal readonly struct DetectedCopies:ISavedCopies{
    public static bool AlwaysConverts=>false;
}
/// <summary>どの列も変換する。.NET の並びが変わったときの動きを、今の .NET で確かめるために使う。</summary>
internal readonly struct NoCopies:ISavedCopies{
    public static bool AlwaysConverts=>true;
}
/// <summary>
/// 型1つの、保存する形。列を宣言した順に、自然な位置合わせで置き、すき間は0にする。数は下の桁から書く。
/// 型ごとに1回だけ、今のメモリの並びが同じ形かを調べる。同じ列はまとめて写し、違う列だけを変換する。
/// </summary>
internal static class SavedLayout<T,TCopies> where TCopies:struct,ISavedCopies{
    /// <summary>形を決められない理由。決められる型では null。</summary>
    internal static readonly string? Refusal;
    internal static readonly SavedColumn[] Columns=[];
    internal static readonly int Length;
    /// <summary>列の場所と長さとバイトが、今のメモリと同じか。すき間や、null の <see cref="Nullable{T}"/> の見えない中身は、同じでなくてよい。</summary>
    internal static readonly bool IsPlain;
    /// <summary><see cref="IsPlain"/> のうち、すき間も <see cref="Nullable{T}"/> もなく、メモリをそのまま渡せるか。</summary>
    internal static readonly bool IsSolid;
    /// <summary>どの列もバイトを写すだけで、場所だけが違うか。書きかけの値を読んでも、例外にならない。</summary>
    internal static readonly bool IsCopied;
    private static readonly SavedPlan? Plan;
    static SavedLayout(){
        Refusal=SavedLayout.Refusal(typeof(T),BitConverter.IsLittleEndian);
        if(Refusal is null){
            Plan=SavedPlan.Create(typeof(T),TCopies.AlwaysConverts);
            Columns=Plan.Columns;
            Length=Plan.Length;
            IsPlain=Plan.IsPlain;
            IsSolid=Plan.IsSolid;
            IsCopied=Plan.IsCopied;
        }else{
        }
    }
    /// <summary>形を決められない型なら例外にする。</summary>
    internal static void ThrowIfRefused(){
        if(Refusal is not null){
            Refuse();
        }else{
        }
    }
    [DoesNotReturn]private static void Refuse()=>throw new NotSupportedException(Refusal);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static ReadOnlySpan<byte> Serialize(ref T value){
        if(IsSolid){
            return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T,byte>(ref value),Unsafe.SizeOf<T>());
        }else{
            return Convert(ref value);
        }
    }
    /// <summary>書いた長さがいつも <see cref="Length"/> なので、違う長さは別の形とみなして断る。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static T Deserialize(ReadOnlySpan<byte> bytes){
        if(!IsPlain){
            return ConvertBack(bytes);
        }else if(bytes.Length!=Length){
            RefuseLength(bytes.Length);
            return default;
        }else{
            return Unsafe.ReadUnaligned<T>(ref MemoryMarshal.GetReference(bytes));
        }
    }
    private static byte[] Convert(ref T value){
        ThrowIfRefused();
        var bytes=new byte[Length];
        Write(ref value,ref MemoryMarshal.GetArrayDataReference(bytes));
        return bytes;
    }
    /// <summary>配列を作らずに、<see cref="Length"/> バイトの場所へ直接書く。場所の前の中身は残らない。</summary>
    internal static void Write(ref T value,ref byte saved)=>Plan!.WriteWhole(ref Unsafe.As<T,byte>(ref value),ref saved);
    /// <summary>書いたときの長さだけ読める場所から、直接読む。値のすき間には、何が入るか決まっていない。</summary>
    internal static T Read(ref byte saved){
        T value=default!;
        Read(ref saved,ref value);
        return value;
    }
    /// <summary>受け取る場所へ直接読む。別の場所に作ってから写すと、小さく分けて書いた値をまとめて読むことになり、CPU が待つ。</summary>
    internal static void Read(ref byte saved,ref T value)=>Plan!.Read(ref saved,ref Unsafe.As<T,byte>(ref value));
    private static T ConvertBack(ReadOnlySpan<byte> bytes){
        ThrowIfRefused();
        if(bytes.Length!=Length){
            RefuseLength(bytes.Length);
        }else{
        }
        return Read(ref MemoryMarshal.GetReference(bytes));
    }
    [DoesNotReturn]private static void RefuseLength(int length)=>throw new ArgumentException($"{typeof(T)} の保存した形は {Length} バイトですが、{length} バイトが渡されました。","bytes");
}
internal static class SavedLayout{
    /// <summary>目録に書く、書き方の名前。</summary>
    internal const string Encoding="SavedValue";
    /// <summary>形を決められない理由。決められる型では null。</summary>
    internal static string? Refusal(Type type,bool isLittleEndian){
        if(!isLittleEndian){
            return "大きい桁を先に置く CPU では、決めた形で保存できません。";
        }else{
            return Refusal(type);
        }
    }
    private static string? Refusal(Type type){
        if(SavedScalar.Find(type) is not null){
            return null;
        }else if(type.IsPointer||type.IsFunctionPointer){
            return $"{type} はポインターなので、決めた形で保存できません。";
        }else if(!type.IsValueType||Padding.ContainsReferences(type)){
            return $"{type} は参照を含むので、固定長の決めた形では保存できません。";
        }else if(Nullable.GetUnderlyingType(type) is {} underlying){
            return Refusal(underlying);
        }else if(FieldTypes.IsSystem(type)&&!RowSamples.IsTuple(type)){
            return $"{type} は、中の持ち方が .NET の版で変わりうるので、決めた形で保存できません。";
        }else{
        }
        // 中の列を先に調べる。使えない列があると、重なりは調べられない
        foreach(var field in RowSamples.Fields(type)){
            if(Refusal(field.FieldType) is {} found){
                return found;
            }else{
            }
        }
        if(type.IsExplicitLayout&&HasOverlap(type)){
            return $"{type} は列が重なっているので、決めた形で保存できません。";
        }else{
            return null;
        }
    }
    internal static bool HasOverlap(Type type){
        var end=0;
        foreach(var (field,at) in FieldTypes.Fields(type).OrderBy(static place=>place.At)){
            if(at<end){
                return true;
            }else{
                end=at+Padding.SizeOf(field.FieldType);
            }
        }
        return false;
    }
}
/// <summary>値の中の場所 <paramref name="From"/> にある列を、書き出す場所 <paramref name="To"/> に置く。</summary>
internal readonly record struct PlacedColumn(Type Type,FieldInfo? Field,int From,int To);
/// <summary>メモリの場所から決めた形の場所へ、値を写す手順の組。型ごとに1回だけ組み立てるので、写すときに型では分岐しない。</summary>
internal sealed class SavedPlan{
    private readonly List<SavedColumn> columns=[];
    private readonly List<ColumnRange> copies=[];
    private readonly List<SavedStep> steps=[];
    private readonly List<EmptyValue> empties=[];
    private readonly List<SavedOffset> offsets=[];
    private readonly List<ColumnRange> reads=[];
    private readonly bool converts;
    /// <summary>型の全部の列を扱うか。違えば、読む先に、触ってはいけない列（参照や、先に戻したキー）がある。</summary>
    private readonly bool isWhole;
    /// <summary>全部のバイトを書く列の長さの合計。</summary>
    private int copied;
    private ColumnRange[] copyRanges=[];
    /// <summary>読むときに写す範囲。型の全部の列を読むときは、変換する列を後から上書きするので、間にある列とすき間もまとめて写す。</summary>
    private ColumnRange[] readRanges=[];
    private SavedStep[] convertSteps=[];
    private SavedOffset[] offsetPlaces=[];
    private EmptyValue[] emptyValues=[];
    internal SavedColumn[] Columns{get;private set;}=[];
    internal int Length{get;private set;}
    internal bool IsPlain{get;private set;}=true;
    internal bool IsCopied{get;private set;}=true;
    internal bool IsSolid=>this.IsPlain&&this.copied==this.Length&&this.emptyValues.Length==0;
    private SavedPlan(bool converts,bool isWhole){
        this.converts=converts;
        this.isWhole=isWhole;
    }
    internal static SavedPlan Create(Type type,bool converts){
        var plan=new SavedPlan(converts,true);
        plan.Length=Measure(type,null).Length;
        plan.Add(type,null,0,0,"",true);
        plan.IsPlain&=plan.Length==Padding.SizeOf(type);
        plan.Columns=[..plan.columns];
        plan.Finish();
        return plan;
    }
    /// <summary>選んだ列だけを写す手順。形を決められない型の列は、メモリのまま写す。<paramref name="length"/> は、書き出す場所の全体の長さ。</summary>
    internal static SavedPlan Of(IEnumerable<PlacedColumn> columns,int length){
        var plan=new SavedPlan(false,false){Length=length};
        foreach(var column in columns){
            if(SavedLayout.Refusal(column.Type,BitConverter.IsLittleEndian) is null){
                plan.Add(column.Type,column.Field,column.From,column.To,"",false);
            }else{
                plan.AddCopy(column.From,column.To,Padding.SizeOf(column.Type));
            }
        }
        plan.Finish();
        return plan;
    }
    private void Finish(){
        this.copyRanges=[..this.copies];
        this.readRanges=[..this.reads];
        this.convertSteps=[..this.steps];
        this.offsetPlaces=[..this.offsets];
        this.emptyValues=[..this.empties];
    }
    /// <summary>1つの列を書き出す長さ。形を決められない型では、メモリの長さ。</summary>
    internal static int LengthOf(FieldInfo field){
        if(SavedLayout.Refusal(field.FieldType,BitConverter.IsLittleEndian) is null){
            return Measure(field.FieldType,field).Length;
        }else{
            return Padding.SizeOf(field.FieldType);
        }
    }
    /// <summary>形を決められる構造体の中の、列ごとの場所。宣言した順。</summary>
    internal static int[] PlacesOf(Type type){
        var places=new List<int>();
        Place(type,(_,at)=>places.Add(at));
        return [..places];
    }
    /// <summary>前の中身を消してから書く。</summary>
    internal void WriteWhole(ref byte value,ref byte saved){
        if(this.copied!=this.Length){
            // すき間と、変換する列の余りには何も書かない
            Unsafe.InitBlockUnaligned(ref saved,0,(uint)this.Length);
        }else{
        }
        this.Write(ref value,ref saved);
    }
    /// <summary><paramref name="saved"/> は、0で埋めてあるか、同じ列の前の値を書いた場所であること。</summary>
    internal void Write(ref byte value,ref byte saved){
        foreach(var range in this.copyRanges){
            Copy(ref Unsafe.Add(ref value,range.From),ref Unsafe.Add(ref saved,range.To),range.Length);
        }
        foreach(var step in this.convertSteps){
            step.Write(ref value,ref saved);
        }
        foreach(var offset in this.offsetPlaces){
            offset.Write(ref value,ref saved);
        }
        foreach(var empty in this.emptyValues){
            empty.Clear(ref saved);
        }
    }
    internal void Read(ref byte saved,ref byte value){
        foreach(var range in this.readRanges){
            Copy(ref Unsafe.Add(ref saved,range.To),ref Unsafe.Add(ref value,range.From),range.Length);
        }
        foreach(var step in this.convertSteps){
            step.Read(ref saved,ref value);
        }
        foreach(var offset in this.offsetPlaces){
            offset.Read(ref saved,ref value);
        }
    }
    /// <summary>よくある長さは、写す命令を呼ばずに済ませる。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static void Copy(ref byte from,ref byte to,int length){
        if(length==8){
            Unsafe.WriteUnaligned(ref to,Unsafe.ReadUnaligned<long>(ref from));
        }else if(length==4){
            Unsafe.WriteUnaligned(ref to,Unsafe.ReadUnaligned<int>(ref from));
        }else{
            Unsafe.CopyBlockUnaligned(ref to,ref from,(uint)length);
        }
    }
    // ---- 置き場所 ----
    private static (int Length,int Align) Measure(Type type,FieldInfo? field){
        if(Repeated(type,field) is {} repeated){
            var (length,align)=Measure(repeated.Element,null);
            return (checked(length*repeated.Count),align);
        }else if(SavedScalar.Find(type) is {} scalar){
            return (scalar.Length,scalar.Align);
        }else{
            return Place(type,null);
        }
    }
    /// <summary>構造体の列を順に置き、全体の長さと位置合わせを返す。列のない構造体は、C# と同じ1バイトにする。</summary>
    private static (int Length,int Align) Place(Type type,Action<FieldInfo,int>? placed){
        var end=0;
        var align=1;
        foreach(var field in Fields(type)){
            var part=Measure(field.FieldType,field);
            var at=AlignUp(end,part.Align);
            placed?.Invoke(field,at);
            end=checked(at+part.Length);
            align=Math.Max(align,part.Align);
        }
        return (AlignUp(Math.Max(end,1),align),align);
    }
    private static int AlignUp(int at,int align)=>checked(at+align-1)/align*align;
    /// <summary><see cref="Nullable{T}"/> は、値があるかの印を必ず先に置く。</summary>
    private static IEnumerable<FieldInfo> Fields(Type type){
        if(Nullable.GetUnderlyingType(type) is null){
            return RowSamples.Fields(type);
        }else{
            return [Find("hasValue"),Find("value")];
        }
        FieldInfo Find(string name)=>type.GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)??throw new NotSupportedException($"{type} の中に {name} が見つかりません。");
    }
    /// <summary>同じ型の値を続けて置く列なら、要素の型と数。</summary>
    private static (Type Element,int Count)? Repeated(Type type,FieldInfo? field){
        if(field?.GetCustomAttribute<FixedBufferAttribute>() is {} buffer){
            return (buffer.ElementType,buffer.Length);
        }else if(type.GetCustomAttribute<InlineArrayAttribute>() is {} array){
            return (RowSamples.Fields(type).Single().FieldType,array.Length);
        }else{
            return null;
        }
    }
    /// <summary>列の種類。利用者の構造体は、型の名前でなく中の列で書く。</summary>
    private static string NameOf(Type type,FieldInfo? field){
        if(Repeated(type,field) is {} repeated){
            return NameOf(repeated.Element,null)+"["+repeated.Count+"]";
        }else if(Nullable.GetUnderlyingType(type) is {} underlying){
            return "System.Nullable<"+NameOf(underlying,null)+">";
        }else if(SavedScalar.Find(type) is not null){
            return RowSamples.NameOf(type);
        }else{
            return "{"+string.Join(",",RowSamples.Fields(type).Select(static field=>NameOf(field.FieldType,field)))+"}";
        }
    }
    // ---- 手順の組み立て ----
    /// <param name="listed">中の列を <see cref="Columns"/> に並べるか。</param>
    private void Add(Type type,FieldInfo? field,int from,int to,string name,bool listed){
        var isEmptiable=Nullable.GetUnderlyingType(type) is not null;
        var repeated=Repeated(type,field);
        var scalar=SavedScalar.Find(type);
        var length=Measure(type,field).Length;
        if(listed&&(isEmptiable||repeated is not null||scalar is not null)){
            this.columns.Add(new(this.columns.Count+1,name,NameOf(type,field),to,length));
            listed=false;
        }else{
        }
        if(repeated is {} items){
            this.AddRepeated(items.Element,items.Count,from,to);
        }else if(scalar is null){
            Place(type,(part,at)=>this.Add(part.FieldType,part,from+Padding.OffsetOf(type,part),to+at,Inner(name,part),listed));
        }else if(scalar.IsSame&&!this.converts){
            this.AddCopy(from,to,length);
        }else if(type==typeof(DateTimeOffset)&&SavedOffset.IsKnown&&!this.converts){
            this.IsPlain=false;
            this.IsCopied=false;
            this.copied+=length;
            this.offsets.Add(new(from,to));
        }else{
            this.IsPlain=false;
            this.IsCopied=false;
            this.steps.Add(scalar.Step(from,to));
        }
        if(isEmptiable){
            this.empties.Add(new(to,length));
        }else{
        }
    }
    private static string Inner(string name,FieldInfo field){
        if(name.Length==0){
            return RowSamples.ColumnName(field);
        }else{
            return name+"."+RowSamples.ColumnName(field);
        }
    }
    private void AddRepeated(Type element,int count,int from,int to){
        var plan=Create(element,this.converts);
        this.IsPlain&=plan.IsPlain;
        this.IsCopied&=plan.IsCopied;
        if(plan.IsSolid){
            this.AddCopy(from,to,checked(plan.Length*count));
        }else{
            this.steps.Add(new RepeatedStep(plan,count,Padding.SizeOf(element),from,to));
        }
    }
    private void AddCopy(int from,int to,int length){
        this.IsPlain&=from==to;
        this.copied+=length;
        if(this.copies.Count!=0&&this.copies[^1] is var last&&last.From+last.Length==from&&last.To+last.Length==to){
            this.copies[^1]=last with{Length=last.Length+length};
        }else{
            this.copies.Add(new(from,to,length));
        }
        // 場所のずれた列が前にあると、間に含めた所がその列の値を壊すかもしれない
        if(this.isWhole&&from==to&&this.reads.Count!=0&&this.reads.TrueForAll(static range=>range.From==range.To)){
            this.reads[^1]=this.reads[^1] with{Length=to+length-this.reads[^1].To};
        }else{
            this.reads.Add(new(from,to,length));
        }
    }
    /// <summary>null の <see cref="Nullable{T}"/> の見えない中身を、書いた後で0にする。</summary>
    private readonly record struct EmptyValue(int At,int Length){
        internal void Clear(ref byte saved){
            ref var place=ref Unsafe.Add(ref saved,this.At);
            if(place==0){
                Unsafe.InitBlockUnaligned(ref place,0,(uint)this.Length);
            }else{
            }
        }
    }
    /// <summary>続けて置いた、同じ型の値。</summary>
    private sealed class RepeatedStep(SavedPlan element,int count,int stride,int from,int to):SavedStep{
        internal override void Write(ref byte value,ref byte saved){
            for(var i=0;i<count;i++){
                element.Write(ref Unsafe.Add(ref value,from+i*stride),ref Unsafe.Add(ref saved,to+i*element.Length));
            }
        }
        internal override void Read(ref byte saved,ref byte value){
            for(var i=0;i<count;i++){
                element.Read(ref Unsafe.Add(ref saved,to+i*element.Length),ref Unsafe.Add(ref value,from+i*stride));
            }
        }
    }
}
/// <summary>
/// <see cref="DateTimeOffset"/> の列1つ。今のメモリの中の時刻と時差の場所を、見本の値で確かめた .NET だけで使う。
/// 保存先は時差を0にそろえるので、時差が0の値だけを速く読む。時差のある値と正しくない値は、公開された入口で変換する。
/// </summary>
internal readonly record struct SavedOffset(int From,int To){
    private const int Size=16;
    /// <summary>世界標準時の時刻が、メモリの前の8バイトにあるか。</summary>
    private static readonly bool TicksFirst=IsPlacedAt(0,8);
    /// <summary>時刻と時差の場所を確かめられたか。</summary>
    internal static readonly bool IsKnown=TicksFirst||IsPlacedAt(8,0);
    private static bool IsPlacedAt(int ticksAt,int minutesAt)=>Unsafe.SizeOf<DateTimeOffset>()==Size&&RowSamples.Values(typeof(DateTimeOffset)).Cast<DateTimeOffset>().All(value=>{
        ref var memory=ref Unsafe.As<DateTimeOffset,byte>(ref value);
        // 時差の上の桁とすき間は、時差が0なら0でよいことだけを確かめる
        if(Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref memory,ticksAt))!=value.UtcTicks||Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref memory,minutesAt))!=value.TotalOffsetMinutes){
            return false;
        }else{
        }
        var made=default(DateTimeOffset);
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref Unsafe.As<DateTimeOffset,byte>(ref made),ticksAt),value.UtcTicks);
        return made.EqualsExact(value.ToUniversalTime());
    });
    /// <summary>16バイト全部を書くので、書く場所を先に0にしなくてよい。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal void Write(ref byte value,ref byte saved){
        var at=Unsafe.ReadUnaligned<DateTimeOffset>(ref Unsafe.Add(ref value,this.From));
        ref var to=ref Unsafe.Add(ref saved,this.To);
        Unsafe.WriteUnaligned(ref to,at.UtcTicks);
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref to,8),(long)unchecked((ushort)at.TotalOffsetMinutes));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal void Read(ref byte saved,ref byte value){
        ref var from=ref Unsafe.Add(ref saved,this.To);
        ref var to=ref Unsafe.Add(ref value,this.From);
        // 前の8バイトは時刻、後ろの8バイトは時差。時差が0なら、後ろは全部0になる
        var halves=Vector128.LoadUnsafe(ref Unsafe.As<byte,long>(ref from));
        if((ulong)halves.ToScalar()>(ulong)DateTime.MaxValue.Ticks||halves.GetElement(1)!=0){
            Convert(ref from,ref to);
        }else{
            // 小さく分けて書いた直後に値をまとめて読むと CPU が待つので、16バイトを1回で書く
            if(!TicksFirst){
                halves=Vector128.Shuffle(halves,Vector128.Create(1L,0L));
            }else{
            }
            halves.StoreUnsafe(ref Unsafe.As<byte,long>(ref to));
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]private static void Convert(ref byte saved,ref byte value)=>Unsafe.WriteUnaligned(ref value,SavedScalar.DateTimeOffsetForm.Read(ref saved));
}
/// <summary>まとめて写せない値を変換する、1つの手順。</summary>
internal abstract class SavedStep{
    internal abstract void Write(ref byte value,ref byte saved);
    internal abstract void Read(ref byte saved,ref byte value);
}
/// <summary>値1つの書き方。.NET の中の持ち方を使わず、公開された入口だけで書く。null の <see cref="Nullable{T}"/> の中身も渡すので、書くときは例外にしない。</summary>
internal interface ISavedForm<T>{
    static abstract int Length{get;}
    static abstract int Align{get;}
    static abstract void Write(T value,ref byte saved);
    static abstract T Read(ref byte saved);
}
/// <summary>形を決めてある、値1つの型。</summary>
internal abstract class SavedScalar(int length,int align){
    private static readonly global::System.Collections.Generic.Dictionary<Type,SavedScalar> Known=new SavedScalar[]{
        new Scalar<bool,BitsForm<bool>>(),new Scalar<char,BitsForm<char>>(),
        new Scalar<byte,BitsForm<byte>>(),new Scalar<sbyte,BitsForm<sbyte>>(),
        new Scalar<short,BitsForm<short>>(),new Scalar<ushort,BitsForm<ushort>>(),
        new Scalar<int,BitsForm<int>>(),new Scalar<uint,BitsForm<uint>>(),
        new Scalar<long,BitsForm<long>>(),new Scalar<ulong,BitsForm<ulong>>(),
        new Scalar<nint,NativeForm>(),new Scalar<nuint,NativeForm>(),
        new Scalar<Int128,WideForm>(),new Scalar<UInt128,WideForm>(),
        new Scalar<Half,HalfForm>(),new Scalar<float,BitsForm<float>>(),new Scalar<double,BitsForm<double>>(),
        new Scalar<decimal,DecimalForm>(),new Scalar<Guid,GuidForm>(),
        new Scalar<DateTime,DateTimeForm>(),new Scalar<DateTimeOffset,DateTimeOffsetForm>(),
        new Scalar<TimeSpan,TicksForm>(),new Scalar<TimeOnly,TicksForm>(),new Scalar<DateOnly,DateOnlyForm>()
    }.ToDictionary(static scalar=>scalar.Type);
    protected abstract Type Type{get;}
    internal int Length=>length;
    internal int Align=>align;
    /// <summary>長さとバイトが、今のメモリと同じか。</summary>
    internal abstract bool IsSame{get;}
    internal abstract SavedStep Step(int from,int to);
    internal static SavedScalar? Find(Type type){
        if(type.IsEnum){
            return Known[Enum.GetUnderlyingType(type)];
        }else{
            return Known.GetValueOrDefault(type);
        }
    }
    private sealed class Scalar<T,TForm>():SavedScalar(TForm.Length,TForm.Align) where T:unmanaged where TForm:struct,ISavedForm<T>{
        protected override Type Type=>typeof(T);
        internal override bool IsSame{get;}=Unsafe.SizeOf<T>()==TForm.Length&&RowSamples.Values(typeof(T)).All(static sample=>IsSameValue((T)sample));
        internal override SavedStep Step(int from,int to)=>new ScalarStep<T,TForm>(from,to);
        private static bool IsSameValue(T value){
            Span<byte> saved=stackalloc byte[TForm.Length];
            saved.Clear();
            TForm.Write(value,ref MemoryMarshal.GetReference(saved));
            var read=TForm.Read(ref MemoryMarshal.GetReference(saved));
            return saved.SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)))&&saved.SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in read)));
        }
    }
    private sealed class ScalarStep<T,TForm>(int from,int to):SavedStep where T:unmanaged where TForm:struct,ISavedForm<T>{
        internal override void Write(ref byte value,ref byte saved)=>TForm.Write(Unsafe.ReadUnaligned<T>(ref Unsafe.Add(ref value,from)),ref Unsafe.Add(ref saved,to));
        internal override void Read(ref byte saved,ref byte value)=>Unsafe.WriteUnaligned(ref Unsafe.Add(ref value,from),TForm.Read(ref Unsafe.Add(ref saved,to)));
    }
    private static void Put<T>(ref byte saved,int at,T value)=>Unsafe.WriteUnaligned(ref Unsafe.Add(ref saved,at),value);
    private static T Get<T>(ref byte saved,int at)=>Unsafe.ReadUnaligned<T>(ref Unsafe.Add(ref saved,at));
    // ---- 決めた形 ----
    /// <summary>整数、真偽値、文字、小数。値のビットの並びそのもの。</summary>
    private readonly struct BitsForm<T>:ISavedForm<T> where T:unmanaged{
        public static int Length=>Unsafe.SizeOf<T>();
        public static int Align=>Unsafe.SizeOf<T>();
        public static void Write(T value,ref byte saved)=>Put(ref saved,0,value);
        public static T Read(ref byte saved)=>Get<T>(ref saved,0);
    }
    /// <summary>CPU によって幅が変わる整数。いつも8バイトで書く。</summary>
    private readonly struct NativeForm:ISavedForm<nint>,ISavedForm<nuint>{
        public static int Length=>8;
        public static int Align=>8;
        public static void Write(nint value,ref byte saved)=>Put(ref saved,0,(long)value);
        public static void Write(nuint value,ref byte saved)=>Put(ref saved,0,(ulong)value);
        static nint ISavedForm<nint>.Read(ref byte saved)=>checked((nint)Get<long>(ref saved,0));
        static nuint ISavedForm<nuint>.Read(ref byte saved)=>checked((nuint)Get<ulong>(ref saved,0));
    }
    /// <summary>下の8バイト、上の8バイト。</summary>
    private readonly struct WideForm:ISavedForm<Int128>,ISavedForm<UInt128>{
        public static int Length=>16;
        public static int Align=>16;
        public static void Write(Int128 value,ref byte saved)=>Write(unchecked((UInt128)value),ref saved);
        public static void Write(UInt128 value,ref byte saved){
            Put(ref saved,0,unchecked((ulong)value));
            Put(ref saved,8,unchecked((ulong)(value>>64)));
        }
        static Int128 ISavedForm<Int128>.Read(ref byte saved)=>new(Get<ulong>(ref saved,8),Get<ulong>(ref saved,0));
        static UInt128 ISavedForm<UInt128>.Read(ref byte saved)=>new(Get<ulong>(ref saved,8),Get<ulong>(ref saved,0));
    }
    private readonly struct HalfForm:ISavedForm<Half>{
        public static int Length=>2;
        public static int Align=>2;
        public static void Write(Half value,ref byte saved)=>Put(ref saved,0,BitConverter.HalfToUInt16Bits(value));
        public static Half Read(ref byte saved)=>BitConverter.UInt16BitsToHalf(Get<ushort>(ref saved,0));
    }
    /// <summary>符号と小数点の位置、上の4バイト、下の4バイト、中の4バイト。</summary>
    private readonly struct DecimalForm:ISavedForm<decimal>{
        public static int Length=>16;
        public static int Align=>8;
        public static void Write(decimal value,ref byte saved){
            Span<int> parts=stackalloc int[4];
            decimal.GetBits(value,parts);
            Put(ref saved,0,parts[3]);
            Put(ref saved,4,parts[2]);
            Put(ref saved,8,parts[0]);
            Put(ref saved,12,parts[1]);
        }
        public static decimal Read(ref byte saved)=>new([Get<int>(ref saved,8),Get<int>(ref saved,12),Get<int>(ref saved,4),Get<int>(ref saved,0)]);
    }
    /// <summary>下の桁から書いた4・2・2バイトの整数と、残りの8バイト。</summary>
    private readonly struct GuidForm:ISavedForm<Guid>{
        public static int Length=>16;
        public static int Align=>4;
        public static void Write(Guid value,ref byte saved)=>value.TryWriteBytes(MemoryMarshal.CreateSpan(ref saved,16));
        public static Guid Read(ref byte saved)=>new(MemoryMarshal.CreateReadOnlySpan(ref saved,16));
    }
    /// <summary>
    /// 下の62ビットに 0001-01-01 からの100ナノ秒の数、上の2ビットに種類（0は指定なし、1は世界標準時、2はその土地の時刻、3はその土地の時刻のうち、夏時間の終わりに2回ある時刻の夏時間の側）。
    /// 3 の印は公開された入口では見えない。メモリのまま写すときは残り、変換するときは2として書く。3を2として読むと値が変わるので、読むときは断る。
    /// </summary>
    private readonly struct DateTimeForm:ISavedForm<DateTime>{
        private const int KindShift=62;
        public static int Length=>8;
        public static int Align=>8;
        public static void Write(DateTime value,ref byte saved)=>Put(ref saved,0,(ulong)value.Ticks|(ulong)value.Kind<<KindShift);
        public static DateTime Read(ref byte saved){
            var bits=Get<ulong>(ref saved,0);
            // 種類が3なら、コンストラクターが例外にする
            return new((long)(bits&(1UL<<KindShift)-1),(DateTimeKind)(bits>>KindShift));
        }
    }
    /// <summary>世界標準時の時刻8バイト、時差（分）2バイト、残り6バイトは0。</summary>
    internal readonly struct DateTimeOffsetForm:ISavedForm<DateTimeOffset>{
        public static int Length=>16;
        public static int Align=>8;
        public static void Write(DateTimeOffset value,ref byte saved){
            Put(ref saved,0,value.UtcTicks);
            Put(ref saved,8,unchecked((short)value.TotalOffsetMinutes));
        }
        public static DateTimeOffset Read(ref byte saved){
            var offset=Get<short>(ref saved,8)*TimeSpan.TicksPerMinute;
            return new(Get<long>(ref saved,0)+offset,new TimeSpan(offset));
        }
    }
    /// <summary>100ナノ秒の数。</summary>
    private readonly struct TicksForm:ISavedForm<TimeSpan>,ISavedForm<TimeOnly>{
        public static int Length=>8;
        public static int Align=>8;
        public static void Write(TimeSpan value,ref byte saved)=>Put(ref saved,0,value.Ticks);
        public static void Write(TimeOnly value,ref byte saved)=>Put(ref saved,0,value.Ticks);
        static TimeSpan ISavedForm<TimeSpan>.Read(ref byte saved)=>new(Get<long>(ref saved,0));
        static TimeOnly ISavedForm<TimeOnly>.Read(ref byte saved)=>new(Get<long>(ref saved,0));
    }
    /// <summary>0001-01-01 からの日数。</summary>
    private readonly struct DateOnlyForm:ISavedForm<DateOnly>{
        public static int Length=>4;
        public static int Align=>4;
        public static void Write(DateOnly value,ref byte saved)=>Put(ref saved,0,value.DayNumber);
        public static DateOnly Read(ref byte saved)=>DateOnly.FromDayNumber(Get<int>(ref saved,0));
    }
}
