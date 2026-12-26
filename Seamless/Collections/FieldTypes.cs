using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Seamless.Collections.Partitioned;
namespace Seamless.Collections;
/// <summary><see cref="FieldSet{TKey,T}"/> の要素とキーに使える型の決まりと、型の中の列。型ごとに1回だけ、使い始めるときに調べる。</summary>
internal static class FieldTypes{
    private const BindingFlags Declared=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
    /// <summary>構造体やクラスの中の列と、その場所。宣言した順で、継承元の列が先。</summary>
    internal static IEnumerable<(FieldInfo Field,int At)> Fields(Type type)=>Fields(type,type);
    /// <summary><paramref name="made"/> は、場所を調べるために作るクラス。継承元は abstract かもしれないので、継承した側を作る。</summary>
    private static IEnumerable<(FieldInfo Field,int At)> Fields(Type type,Type made){
        if(type.GetCustomAttribute<InlineArrayAttribute>() is {} array){
            var field=type.GetFields(Declared)[0];
            var size=Padding.SizeOf(field.FieldType);
            for(var i=0;i<array.Length;i++){
                yield return (field,i*size);
            }
            yield break;
        }else if(!type.IsValueType&&type.BaseType is {} parent&&parent!=typeof(object)){
            foreach(var inherited in Fields(parent,made)){
                yield return inherited;
            }
        }else{
        }
        foreach(var field in type.GetFields(Declared).OrderBy(static field=>field.MetadataToken)){
            yield return (field,OffsetOf(made,field));
        }
    }
    private static int OffsetOf(Type type,FieldInfo field){
        if(type.IsValueType){
            return Padding.OffsetOf(type,field);
        }else{
        }
        var method=new DynamicMethod("OffsetOf",typeof(int),[typeof(object)],typeof(FieldTypes).Module,true);
        var il=method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda,field);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda,typeof(FieldMemory.Raw).GetField(nameof(FieldMemory.Raw.First),BindingFlags.Instance|BindingFlags.NonPublic)!);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ret);
        // 場所はどのオブジェクトでも同じで、中身は読まない。abstract なクラスは作れないので、別のオブジェクトを渡す
        return (int)method.Invoke(null,[type.IsAbstract?new FieldMemory.Raw():RuntimeHelpers.GetUninitializedObject(type)])!;
    }
    internal static bool IsSystem(Type type)=>type.Namespace=="System"||type.Namespace is {} space&&space.StartsWith("System.",StringComparison.Ordinal);
    /// <summary>1つの要素から調べる型の数の上限。型引数が膨らみ続ける型（<c>A&lt;T&gt;</c> の中の <c>A&lt;T[]&gt;</c>）で止まるため。</summary>
    private const int MaximumTypes=256;
    /// <summary>使えない理由。使える型では null。</summary>
    internal static string? Refusal(Type type){
        var known=new global::System.Collections.Generic.HashSet<Type>();
        var found=Refusal(type,[],known);
        if(known.Count>=MaximumTypes){
            return $"{type} cannot be used in a FieldSet because it contains {MaximumTypes} or more types.";
        }else{
            return found;
        }
    }
    /// <summary><paramref name="outer"/> は、この型を中に持つ型。<paramref name="known"/> は、調べ始めた型。</summary>
    private static string? Refusal(Type type,Type[] outer,global::System.Collections.Generic.HashSet<Type> known){
        string reason;
        if(type==typeof(string)||type.IsEnum||type.IsPrimitive){
            return null;
        }else if(type.IsPointer||type.IsFunctionPointer){
            reason="is a pointer";
        }else if(type.IsSZArray){
            return Refusal(type.GetElementType()!,outer,known);
        }else if(type.IsArray){
            reason="is an array with more than one dimension";
        }else if(typeof(Delegate).IsAssignableFrom(type)){
            reason="is a delegate";
        }else if(!type.IsValueType&&!type.IsSealed){
            reason="is not a sealed class, so the parts added by derived classes would be lost";
        }else if(!type.IsValueType&&HasSystemPart(type)){
            reason="is a class of .NET, whose inner data is not decided by its contents alone";
        }else if(IsFloatingVector(type)){
            reason="hides floating-point numbers that cannot be normalized";
        }else if(outer.Contains(type)){
            reason="contains itself";
        }else if(known.Count>=MaximumTypes||!known.Add(type)){
            return null;
        }else{
            // 中の列を先に調べる。使えない列があると、重なりは調べられない
            Type[] inner=[..outer,type];
            for(var part=type;part is not null&&part!=typeof(object)&&part!=typeof(ValueType);part=part.BaseType){
                foreach(var field in part.GetFields(Declared)){
                    if(Refusal(field.FieldType,inner,known) is {} found){
                        return found;
                    }else{
                    }
                }
            }
            if(RefusedOverlap(type) is {} overlap){
                reason=overlap;
            }else{
                return null;
            }
        }
        return $"{type} cannot be used in a FieldSet because it {reason}.";
    }
    private static bool HasSystemPart(Type type){
        for(var part=type;part!=typeof(object);part=part.BaseType!){
            if(IsSystem(part)){
                return true;
            }else{
            }
        }
        return false;
    }
    /// <summary>中の列が整数だけに見えるので、小数を見つけられない型。</summary>
    internal static bool IsFloatingVector(Type type){
        if(!type.IsGenericType||type.Namespace is not ("System.Numerics" or "System.Runtime.Intrinsics")||type.Name is not ("Vector`1" or "Vector64`1" or "Vector128`1" or "Vector256`1" or "Vector512`1")){
            return false;
        }else{
            var element=type.GetGenericArguments()[0];
            return element==typeof(float)||element==typeof(double)||element==typeof(Half);
        }
    }
    /// <summary>
    /// フィールドの重なりが原因で使えない理由。重なりがないか、重なっていても使えるなら null。
    /// 参照型を持つフィールドは、同じ型どうしでも重ねられない。書き出したバイトを違う中身として読み戻すと、メモリが壊れるかもしれないため。
    /// </summary>
    internal static string? RefusedOverlap(Type type){
        if(!IsExplicitlyPlaced(type)){
            return null;
        }else{
        }
        var fields=Fields(type).Select(static place=>(place.At,End:place.At+Padding.SizeOf(place.Field.FieldType),HoldsReference:HoldsReference(place.Field.FieldType),Normalized:NeedsSteps(place.Field))).ToArray();
        string? found=null;
        for(var i=0;i<fields.Length;i++){
            for(var other=0;other<i;other++){
                if(fields[i].At<fields[other].End&&fields[other].At<fields[i].End){
                    if(fields[i].HoldsReference||fields[other].HoldsReference){
                        return "has overlapping fields and at least one of them holds a reference, so the same memory could be read as different contents";
                    }else if(fields[i].Normalized||fields[other].Normalized){
                        found="has overlapping fields and at least one of them has to be normalized";
                    }else{
                    }
                }else{
                }
            }
        }
        return found;
    }
    /// <summary>自分か継承元が、フィールドの場所を指定しているか。</summary>
    private static bool IsExplicitlyPlaced(Type type){
        for(var part=type;part is not null;part=part.BaseType){
            if(part.IsExplicitLayout){
                return true;
            }else{
            }
        }
        return false;
    }
    private static bool HoldsReference(Type type)=>!type.IsPointer&&!type.IsFunctionPointer&&(!type.IsValueType||Padding.ContainsReferences(type));
    private static bool NeedsSteps(FieldInfo field){
        if(!field.FieldType.IsValueType){
            return false;
        }else if(Padding.ContainsReferences(field.FieldType)){
            return Fields(field.FieldType).Any(static place=>NeedsSteps(place.Field));
        }else{
            var steps=new ValueSteps();
            steps.Collect(field.FieldType,field,0);
            return !steps.IsEmpty;
        }
    }
}
/// <summary>構造体とオブジェクトの中を、同じ書き方で、場所から読み書きする。</summary>
internal static class FieldMemory{
    internal sealed class Raw{
        internal byte First=0;
    }
    /// <summary>オブジェクトの列が始まる場所。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static ref byte StartOf(object value)=>ref Unsafe.As<Raw>(value).First;
    /// <summary>構造体なら値の先頭、クラスならオブジェクトの列が始まる場所。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static ref byte Start<T>(ref T value){
        if(typeof(T).IsValueType){
            return ref Unsafe.As<T,byte>(ref value);
        }else{
            return ref StartOf(value!);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static ref object? Reference(ref byte start,int at)=>ref Unsafe.As<byte,object?>(ref Unsafe.Add(ref start,at));
    /// <summary>どの列も空の値。コンストラクターは呼ばない。</summary>
    internal static T Empty<T>(){
        if(typeof(T).IsValueType){
            return default!;
        }else{
            return (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        }
    }
}
/// <summary>型を入れ子の構造体の中まで開いた、1つの列。長さ0は参照型。<paramref name="At"/> は、値の中の場所。</summary>
internal readonly record struct FieldLeaf(Type Type,FieldInfo? Field,int At,int Length){
    /// <summary>構造体かクラスの中の列を、宣言した順に並べる。</summary>
    internal static List<FieldLeaf> Open(Type type){
        var leaves=new List<FieldLeaf>();
        Open(type,0,leaves);
        return leaves;
    }
    /// <summary>1つの値。構造体なら中を開き、参照型なら開かない。</summary>
    internal static List<FieldLeaf> Of(Type type){
        var leaves=new List<FieldLeaf>();
        Add(type,null,0,leaves);
        return leaves;
    }
    private static void Open(Type type,int at,List<FieldLeaf> leaves){
        foreach(var (field,place) in FieldTypes.Fields(type)){
            Add(field.FieldType,field,at+place,leaves);
        }
    }
    private static void Add(Type type,FieldInfo? field,int at,List<FieldLeaf> leaves){
        if(!type.IsValueType){
            leaves.Add(new(type,field,at,0));
        }else if(IsWhole(type,field)){
            leaves.Add(new(type,field,at,Padding.SizeOf(type)));
        }else{
            Open(type,at,leaves);
        }
    }
    /// <summary>中を開かずに、1つの値として扱う型。null になる値型や decimal は、中の列が揃って初めて意味を持つ。</summary>
    private static bool IsWhole(Type type,FieldInfo? field){
        if(type.IsPrimitive||type.IsEnum||field is not null&&field.IsDefined(typeof(FixedBufferAttribute),false)){
            return true;
        }else if(Padding.ContainsReferences(type)){
            return false;
        }else if(type.IsDefined(typeof(InlineArrayAttribute),false)){
            return !ValueSteps.HasGap(type,field);
        }else{
            // 組（ValueTuple）は、メモリの中の順が宣言した順と違うので開く
            return FieldTypes.IsSystem(type)&&!typeof(ITuple).IsAssignableFrom(type);
        }
    }
    /// <summary><see cref="Fill"/> に渡す、正しいバイトの並びが決まっている場所。</summary>
    internal SampleValue[] Samples(){
        if(this.Type.IsValueType){
            return SampleValue.Of(this.Type,this.Field);
        }else{
            return [];
        }
    }
    /// <summary>ほかと重ならない値を入れる。キーがどの列から来たかを調べるために使う。利用者の計算に渡すので、その型として正しい値だけを入れる。</summary>
    internal void Fill(ref byte start,SampleValue[] samples,Random random,bool small){
        if(this.Type==typeof(string)){
            // 大文字と小文字、前後の空白を変える計算も見つける
            FieldMemory.Reference(ref start,this.At)=" Aあb"+random.Next()+" ";
        }else if(this.Type.IsArray){
            FieldMemory.Reference(ref start,this.At)=Array.CreateInstance(this.Type.GetElementType()!,1);
        }else if(!this.Type.IsValueType){
            FieldMemory.Reference(ref start,this.At)=RuntimeHelpers.GetUninitializedObject(this.Type);
        }else{
            // どんなバイトの並びでも正しい場所だけを、でたらめなバイトのままにする。壊れた decimal を足すと、戻ってこないことがある
            ref var place=ref Unsafe.Add(ref start,this.At);
            var bytes=System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref place,this.Length);
            random.NextBytes(bytes);
            if(small){
                var number=(byte)(bytes[0]%100+1);
                bytes.Clear();
                bytes[0]=number;
                foreach(var sample in samples){
                    sample.WriteSmall(ref place,number,random);
                }
            }else{
                foreach(var sample in samples){
                    sample.Write(ref place,(byte)random.Next(256),random);
                }
            }
            if(Nullable.GetUnderlyingType(this.Type) is not null&&random.Next(2)==0){
                // null
                bytes.Clear();
            }else{
            }
        }
    }
}
