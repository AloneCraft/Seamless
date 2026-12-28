using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 参照を含まない型の、列と列のすき間。すき間のバイトの中身は決まっていないので、0 にしてから比べる。
/// すき間のない型では、判定ごと機械語から消える。
/// </summary>
internal static class Padding<T>{
    /// <summary>列のあるバイトは0xFF、すき間は0。すき間がなければ null。</summary>
    private static readonly byte[]? Mask=CreateMask();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static void Clear(ref T value){
        if(Mask is not null){
            ClearGaps(ref value);
        }else{
        }
    }
    private static void ClearGaps(ref T value){
        var bytes=MemoryMarshal.CreateSpan(ref Unsafe.As<T,byte>(ref value),Unsafe.SizeOf<T>());
        for(var i=0;i<bytes.Length;i++){
            bytes[i]&=Mask![i];
        }
    }
    private static byte[]? CreateMask(){
        if(RuntimeHelpers.IsReferenceOrContainsReferences<T>()){
            return null;
        }else{
        }
        var mask=new byte[Unsafe.SizeOf<T>()];
        Padding.Mark(typeof(T),mask);
        if(mask.AsSpan().Contains((byte)0)){
            return mask;
        }else{
            return null;
        }
    }
}
internal static class Padding{
    /// <summary>型の列があるバイトに印を付ける。</summary>
    internal static void Mark(Type type,Span<byte> mask){
        if(type.IsPrimitive||type.IsEnum||type.IsPointer||type.IsFunctionPointer){
            mask.Fill(0xFF);
            return;
        }else{
        }
        var fields=type.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
        if(type.GetCustomAttribute<InlineArrayAttribute>() is {} array){
            var size=mask.Length/array.Length;
            for(var i=0;i<array.Length;i++){
                Mark(fields[0].FieldType,mask.Slice(i*size,size));
            }
            return;
        }else{
        }
        foreach(var field in fields){
            var place=mask.Slice(OffsetOf(type,field),SizeOf(field.FieldType));
            if(field.IsDefined(typeof(FixedBufferAttribute),false)){
                place.Fill(0xFF);
            }else{
                Mark(field.FieldType,place);
            }
        }
    }
    internal static bool ContainsReferences(Type type)=>(bool)typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences))!.MakeGenericMethod(type).Invoke(null,[])!;
    internal static int OffsetOf(Type type,FieldInfo field){
        var method=new DynamicMethod("OffsetOf",typeof(int),[type.MakeByRefType()],typeof(Padding).Module,true);
        var il=method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda,field);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ret);
        return (int)method.Invoke(null,[null])!;
    }
    internal static int SizeOf(Type type){
        var method=new DynamicMethod("SizeOf",typeof(int),[],typeof(Padding).Module,true);
        var il=method.GetILGenerator();
        il.Emit(OpCodes.Sizeof,type);
        il.Emit(OpCodes.Ret);
        return (int)method.Invoke(null,[])!;
    }
}
