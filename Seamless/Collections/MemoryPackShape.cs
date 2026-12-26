using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using MemoryPack;
using Seamless.Execution;
namespace Seamless.Collections;
/// <summary>
/// MemoryPack で書くと、黙って中身が消える型を見つける。<c>[InlineArray]</c> の構造体は、フィールドが先頭の1つしか見えないので、残りの要素が書かれない。
/// 参照を含まない構造体はメモリのまま全部書くので、断らない。
/// </summary>
internal static class MemoryPackShape{
    private const BindingFlags Declared=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
    /// <summary>要素が消える型を含むなら例外にする。表や保存先を作るときに呼ぶ。</summary>
    internal static void ThrowIfTruncated<T>(){
        if(Cache<T>.Truncated is {} type){
            throw new CodecUnavailableException(type,$"{type} は [InlineArray] の構造体で、MemoryPack では先頭の要素しか保存されないので保存できません。配列にするか、列に [MemoryPackCustomFormatter] の変換を付けてください。");
        }else{
        }
    }
    /// <summary>書き方が MemoryPack を使うときだけ調べる。登録した変換や、利用者が渡した書き方は、要素を全部書けるので調べない。</summary>
    internal static void ThrowIfTruncated<T,TSerializer>(){
        var serializer=typeof(TSerializer);
        if(serializer==typeof(Serializers.Auto<T>)||serializer==typeof(Serializers.MemoryPack<T>)
            ||serializer.IsGenericType&&serializer.GetGenericTypeDefinition()==typeof(Serializers.KeyedRecord<,>)){
            ThrowIfTruncated<T>();
        }else{
        }
    }
    private static class Cache<T>{
        internal static readonly Type? Truncated=Find(typeof(T),[]);
    }
    private static Type? Find(Type type,HashSet<Type> visited){
        if(type.IsPrimitive||type.IsPointer||type.IsFunctionPointer||type.IsByRefLike||type==typeof(string)||type==typeof(object)||!visited.Add(type)){
            return null;
        }else if(type.IsArray){
            return Find(type.GetElementType()!,visited);
        }else if(type.IsValueType&&!Partitioned.Padding.ContainsReferences(type)){
            return null;
        }else if(FieldTypes.IsSystem(type)){
            return FindFirst(type.GetGenericArguments(),visited);
        }else if(IsPacked(type)){
            if(type.IsDefined(typeof(InlineArrayAttribute),false)){
                return type;
            }else{
                return FindFirst(Members(type).Concat(Implementations(type)),visited);
            }
        }else{
            return FindFirst(Implementations(type).Concat(type.GetGenericArguments()),visited);
        }
    }
    private static Type? FindFirst(IEnumerable<Type> types,HashSet<Type> visited){
        foreach(var type in types){
            if(Find(type,visited) is {} found){
                return found;
            }else{
            }
        }
        return null;
    }
    /// <summary>MemoryPack が列を1つずつ書くコードを作る型か。</summary>
    internal static bool IsPacked(Type type)=>type.GetCustomAttribute<MemoryPackableAttribute>(false) is {GenerateType:GenerateType.Object or GenerateType.VersionTolerant or GenerateType.CircularReference};
    private static IEnumerable<Type> Implementations(Type type)=>type.GetCustomAttributes<MemoryPackUnionAttribute>(false).Select(static union=>union.Type);
    /// <summary>MemoryPack が書く列の型。公開の列と、含めると指定した列。変換を付けた列は、中身を MemoryPack が決めないので除く。</summary>
    private static IEnumerable<Type> Members(Type type){
        for(var part=type;part is not null&&part!=typeof(object)&&part!=typeof(ValueType);part=part.BaseType){
            foreach(var field in part.GetFields(Declared)){
                if(IsWritten(field,field.IsPublic)){
                    yield return field.FieldType;
                }else{
                }
            }
            foreach(var property in part.GetProperties(Declared)){
                if(property.GetMethod is {} read&&property.GetIndexParameters().Length==0&&IsWritten(property,read.IsPublic)){
                    yield return property.PropertyType;
                }else{
                }
            }
        }
        static bool IsWritten(MemberInfo member,bool isPublic)=>(isPublic||member.IsDefined(typeof(MemoryPackIncludeAttribute),false))&&!member.IsDefined(typeof(MemoryPackIgnoreAttribute),false)
            &&!member.GetCustomAttributes(false).Any(static attribute=>IsFormatter(attribute.GetType()));
        static bool IsFormatter(Type? attribute){
            for(;attribute is not null;attribute=attribute.BaseType){
                if(attribute.IsGenericType&&(attribute.GetGenericTypeDefinition()==typeof(MemoryPackCustomFormatterAttribute<>)||attribute.GetGenericTypeDefinition()==typeof(MemoryPackCustomFormatterAttribute<,>))){
                    return true;
                }else{
                }
            }
            return false;
        }
    }
}
