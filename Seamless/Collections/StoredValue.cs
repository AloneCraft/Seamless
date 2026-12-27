using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Collections.Partitioned;
namespace Seamless.Collections;
/// <summary>
/// 保存先へ渡す値を、等しければ同じバイトになる1つの形にそろえる。手順は型ごとに1回だけ組み立てる。そろえる物のない型では、処理ごと機械語から消える。
/// 配列の要素、参照しているクラスの中、<c>Equals</c> を自分で書いた構造体の中はそろえない（.NET の数値の型は要素ごとにそろえる）。
/// </summary>
internal static class StoredValue<T>{
    /// <summary>保存できない理由。保存できる型では null。</summary>
    private static readonly string? Refusal;
    /// <summary>そろえる手順。すき間を汚すことがあるので、すき間を0にする手順を後に置く。</summary>
    private static readonly ValueStep[] Steps=[];
    /// <summary>NaN と null の文字列を見つける手順。</summary>
    private static readonly ValueStep[] Refusing=[];
    /// <summary>手順が触る範囲の長さ。</summary>
    private static readonly int Length;
    /// <summary>そろえる物があるか。</summary>
    internal static readonly bool HasSteps;
    /// <summary>そろえると壊れるので、保存を断る型か。</summary>
    internal static bool IsRefused=>Refusal is not null;
    /// <summary>そろえる物も、<see cref="HasNullOrNaN"/> で見つける物もない型か。</summary>
    internal static bool IsPlain=>!HasSteps&&Refusing.Length==0&&typeof(T).IsValueType;
    static StoredValue(){
        Refusal=StoredValue.Refusal(typeof(T));
        if(Refusal is not null){
            HasSteps=true;
            return;
        }else{
        }
        var steps=new ValueSteps(true);
        if(typeof(T).IsValueType){
            steps.AddOpen(typeof(T),null,0);
            Length=Unsafe.SizeOf<T>();
        }else if(typeof(T)!=typeof(string)&&!typeof(T).IsArray){
            foreach(var (field,at) in FieldTypes.Fields(typeof(T))){
                steps.AddOpen(field.FieldType,field,at);
                Length=Math.Max(Length,at+Padding.SizeOf(field.FieldType));
            }
        }else{
        }
        Steps=[..steps.Normalizing,..steps.Cleaning];
        Refusing=steps.Refusing;
        HasSteps=Steps.Length!=0;
    }
    /// <summary>保存できない型なら例外にする。保存先を作るときに呼ぶ。</summary>
    internal static void ThrowIfRefused(){
        if(Refusal is not null){
            Refuse();
        }else{
        }
    }
    [DoesNotReturn]private static void Refuse()=>throw new NotSupportedException(Refusal);
    /// <summary>そろえた値。クラスは、渡された物を書き換えないように写しをそろえる。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static T Normalize(T value){
        if(HasSteps){
            return Apply(value);
        }else{
            return value;
        }
    }
    /// <summary>値型だけをそろえる。クラスの写しを作ると、同じ物を指しているかが変わる場所で使う。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static T NormalizeStruct(T value){
        if(typeof(T).IsValueType){
            return Normalize(value);
        }else{
            return value;
        }
    }
    /// <summary>値の並びを、取り出すときに1つずつそろえる。クラスは <see cref="NormalizeStruct"/> と同じ。</summary>
    internal static IEnumerable<T> NormalizeStructs(IEnumerable<T> values){
        if(HasSteps&&typeof(T).IsValueType){
            return values.Select(NormalizeStruct);
        }else{
            return values;
        }
    }
    /// <summary>行からキーを取り出し、そろえる。行の型が自分で書いた <c>Equals</c> を持つと行の中はそろわないが、キーは必ずそろう。</summary>
    internal static Func<TRecord,T> Key<TRecord>(Func<TRecord,T> keyOf){
        if(!HasSteps||!typeof(T).IsValueType||keyOf.Target is KeyReader<TRecord>){
            // 整数などのキーは、元の関数のまま使う。同じ関数かどうかを比べて結合の方法を選ぶ所がある
            return keyOf;
        }else{
            return new KeyReader<TRecord>(keyOf).Read;
        }
    }
    private sealed class KeyReader<TRecord>(Func<TRecord,T> keyOf){
        internal T Read(TRecord record)=>Normalize(keyOf(record));
    }
    private static T Apply(T value){
        ThrowIfRefused();
        if(value is null){
            // null の Nullable は、見えない中身も0にする
            return default!;
        }else if(!typeof(T).IsValueType){
            value=(T)StoredValue.Clone(value);
        }else{
        }
        ValueStep.ApplyAll(Steps,MemoryMarshal.CreateSpan(ref FieldMemory.Start(ref value),Length),Length);
        return value;
    }
    /// <summary>null か、中に NaN か null の文字列があるか。<c>Equals</c> を自分で書いた構造体の中も調べる。</summary>
    internal static bool HasNullOrNaN(T value){
        if(value is null){
            return true;
        }else if(Refusing.Length==0){
            return false;
        }else{
            return ValueStep.AnyRefused(Refusing,MemoryMarshal.CreateReadOnlySpan(ref FieldMemory.Start(ref value),Length),Length);
        }
    }
}
internal static class StoredValue{
    internal static readonly Func<object,object> Clone=typeof(object).GetMethod("MemberwiseClone",BindingFlags.Instance|BindingFlags.NonPublic)!.CreateDelegate<Func<object,object>>();
    /// <summary>型か、中の構造体に、そろえる必要のあるフィールドの重なりがあれば、その理由。1つをそろえると、重なった値が壊れる。</summary>
    internal static string? Refusal(Type type){
        if(type.IsPrimitive||type.IsEnum||type.IsPointer||type.IsFunctionPointer||type==typeof(string)||type.IsArray){
            return null;
        }else{
        }
        for(var part=type;part is not null&&part!=typeof(object)&&part!=typeof(ValueType);part=part.BaseType){
            foreach(var field in part.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)){
                if(field.FieldType.IsValueType&&Refusal(field.FieldType) is {} found){
                    return found;
                }else{
                }
            }
        }
        if(FieldTypes.RefusedOverlap(type) is {} reason){
            return $"{type} cannot be stored because it {reason}.";
        }else{
            return null;
        }
    }
}
