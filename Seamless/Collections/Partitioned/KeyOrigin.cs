using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 行のキーが、行の列をそのまま渡しているだけかを、<c>Key</c> の IL を読んで確かめる。
/// 値を入れて試すだけでは、ある値のときだけ違う値になる計算を見落とす。見落とした列を行に書かないと、元の値に戻らない。
/// 読めるのは、列の読み取り、値の受け渡し、構造体の組み立てだけ。条件、計算、知らない命令が1つでもあれば「分からない」と答える。
/// </summary>
internal static class KeyOrigin{
    /// <summary>行の全体。</summary>
    internal sealed class WholeRow{
    }
    /// <summary>列から組み立てた構造体。列ごとの元を持つ。書かれていない列は入っていない。</summary>
    internal sealed class Made(Type type){
        private readonly global::System.Collections.Generic.Dictionary<int,(FieldInfo Field,object Origin)> fields=[];
        internal Type Type{get;}=type;
        internal IEnumerable<(FieldInfo Field,object Origin)> Fields=>this.fields.Values;
        internal void Set(FieldInfo field,object origin)=>this.fields[field.MetadataToken]=(field,origin);
    }
    /// <summary>行の場所。列を読むためだけに使う。</summary>
    private sealed class RowPlace{
    }
    private const int DeepestCall=8;
    /// <summary>
    /// キーの元。行の列1つなら <see cref="FieldInfo"/>、行の全体なら <see cref="WholeRow"/>、列から組み立てた構造体なら <see cref="Made"/>。
    /// 列をそのまま渡していると確かめられなければ null。
    /// </summary>
    internal static object? Of(Type row,Type key){
        var map=row.GetInterfaceMap(typeof(IRecord<>).MakeGenericType(key));
        var getter=map.TargetMethods[Array.FindIndex(map.InterfaceMethods,static method=>method.Name=="get_Key")];
        if(getter.DeclaringType!=row){
            // インターフェイスに書いた既定の実装
            return null;
        }else{
            return Run(row,getter,[new RowPlace()],0);
        }
    }
    /// <summary>メソッドを、値の代わりに値の元を使って実行する。値を返さないメソッドは、引数の1つ目を返す。</summary>
    private static object? Run(Type row,MethodBase method,object[] arguments,int depth){
        if(depth>=DeepestCall||method.GetMethodBody() is not {ExceptionHandlingClauses.Count:0} body||body.GetILAsByteArray() is not {} code){
            return null;
        }else{
        }
        var types=method.GetParameters().Select(static parameter=>parameter.ParameterType).ToArray();
        var own=arguments.Length-types.Length;
        for(var i=0;i<types.Length;i++){
            if(!IsExactly(arguments[own+i],types[i],row)){
                return null;
            }else{
            }
        }
        var locals=new object?[body.LocalVariables.Count];
        var stack=new Stack<object>();
        var at=0;
        while(at<code.Length){
            var operation=(ILOpCode)code[at++];
            switch(operation){
                case ILOpCode.Nop:
                    break;
                case ILOpCode.Ldarg_0 or ILOpCode.Ldarg_1 or ILOpCode.Ldarg_2 or ILOpCode.Ldarg_3:
                    stack.Push(arguments[operation-ILOpCode.Ldarg_0]);
                    break;
                case ILOpCode.Ldarg_s:
                    stack.Push(arguments[code[at++]]);
                    break;
                case ILOpCode.Ldloc_0 or ILOpCode.Ldloc_1 or ILOpCode.Ldloc_2 or ILOpCode.Ldloc_3:
                    if(locals[operation-ILOpCode.Ldloc_0] is {} held){
                        stack.Push(held);
                        break;
                    }else{
                        return null;
                    }
                case ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3:{
                    var local=operation-ILOpCode.Stloc_0;
                    var value=stack.Pop();
                    if(IsExactly(value,body.LocalVariables[local].LocalType,row)){
                        locals[local]=value;
                        break;
                    }else{
                        return null;
                    }
                }
                case ILOpCode.Br_s:{
                    // 後ろへ戻る繰り返しは読まない
                    var distance=(sbyte)code[at++];
                    if(distance<0){
                        return null;
                    }else{
                        at+=distance;
                        break;
                    }
                }
                case ILOpCode.Ldfld:
                    if(stack.Pop() is RowPlace&&method.Module.ResolveField(Token(),TypeArguments(),MethodArguments()) is {IsStatic:false} read&&read.DeclaringType==row){
                        stack.Push(read);
                        break;
                    }else{
                        return null;
                    }
                case ILOpCode.Ldobj:
                    if(stack.Pop() is RowPlace&&method.Module.ResolveType(Token(),TypeArguments(),MethodArguments())==row&&KeepsEveryField(row)){
                        stack.Push(new WholeRow());
                        break;
                    }else{
                        return null;
                    }
                case ILOpCode.Stfld:{
                    var value=stack.Pop();
                    if(stack.Pop() is Made made&&method.Module.ResolveField(Token(),TypeArguments(),MethodArguments()) is {IsStatic:false} written&&written.DeclaringType==made.Type&&IsExactly(value,written.FieldType,row)){
                        made.Set(written,value);
                        break;
                    }else{
                        return null;
                    }
                }
                case ILOpCode.Call:{
                    if(method.Module.ResolveMethod(Token(),TypeArguments(),MethodArguments()) is not {} called){
                        return null;
                    }else{
                    }
                    if(Run(row,called,Take(called,!called.IsStatic),depth+1) is not {} result){
                        return null;
                    }else if(called is MethodInfo{ReturnType:var returned}&&returned!=typeof(void)){
                        stack.Push(result);
                    }else{
                    }
                    break;
                }
                case ILOpCode.Newobj:{
                    if(method.Module.ResolveMethod(Token(),TypeArguments(),MethodArguments()) is ConstructorInfo{DeclaringType:{IsValueType:true} type} constructor&&KeepsEveryField(type)){
                        var made=new Made(type);
                        if(Run(row,constructor,[made,..Take(constructor,false)],depth+1) is null){
                            return null;
                        }else{
                            stack.Push(made);
                            break;
                        }
                    }else{
                        return null;
                    }
                }
                case ILOpCode.Ret:
                    if(method is MethodInfo{ReturnType:var expected}&&expected!=typeof(void)){
                        if(stack.TryPop(out var final)&&IsExactly(final,expected,row)){
                            return final;
                        }else{
                            return null;
                        }
                    }else{
                        return arguments.FirstOrDefault();
                    }
                default:
                    return null;
            }
        }
        return null;
        int Token(){
            var token=BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(at));
            at+=4;
            return token;
        }
        Type[]? TypeArguments()=>method.DeclaringType?.GetGenericArguments();
        Type[]? MethodArguments(){
            if(method.IsGenericMethod){
                return method.GetGenericArguments();
            }else{
                return null;
            }
        }
        object[] Take(MethodBase called,bool hasOwner){
            var given=new object[called.GetParameters().Length+Unsafe.As<bool,byte>(ref hasOwner)];
            for(var i=given.Length-1;i>=0;i--){
                given[i]=stack.Pop();
            }
            return given;
        }
    }
    /// <summary>値の型が <paramref name="type"/> と同じか。違う型の場所へ入れると、値が変わることがある。場所は値として渡せない。</summary>
    private static bool IsExactly(object value,Type type,Type row)=>value switch{
        FieldInfo field=>field.FieldType==type,
        ParameterInfo parameter=>parameter.ParameterType==type,
        Made made=>made.Type==type,
        WholeRow=>row==type,
        _=>false
    };
    /// <summary>書き出して読み戻しても、どの列も同じ値になる構造体か。値の変わる列は、キーから戻せない。</summary>
    private static bool KeepsEveryField(Type type){
        if(type.IsExplicitLayout){
            // 列の場所が重なっていると、後から書いた列だけが残る
            return false;
        }else if(!Padding.ContainsReferences(type)||FieldTypes.IsSystem(type)&&typeof(ITuple).IsAssignableFrom(type)){
            return true;
        }else if(!PlainRecord.Is(type)){
            return false;
        }else{
        }
        const BindingFlags All=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        // 書くときは get、読むときはコンストラクターと set を通る
        if(type.GetFields(All).Any(field=>PlainRecord.PropertyOf(type,field) is {} property&&!(IsAuto(property.GetMethod)&&IsAuto(property.SetMethod)))){
            return false;
        }else{
        }
        var constructors=type.GetConstructors(All);
        var chosen=constructors.Where(static constructor=>constructor.IsDefined(typeof(global::MemoryPack.MemoryPackConstructorAttribute),false)).ToArray();
        if(chosen.Length!=0){
            constructors=chosen;
        }else{
        }
        return constructors.All(constructor=>{
            var made=new Made(type);
            var parameters=constructor.GetParameters();
            return Run(type,constructor,[made,..parameters],0) is not null&&made.Fields.Count()==parameters.Length&&made.Fields.All(static pair=>pair.Origin is ParameterInfo parameter&&IsNamed(pair.Field,parameter.Name!));
        });
    }
    /// <summary>
    /// 列を1つずつ直接読み書きしても、MemoryPack で読み書きしたときと同じ値になる、利用者の構造体かクラスか。
    /// MemoryPack は、コンストラクターと set を通して値を戻す。そこで値を変えるかもしれない型と、戻せない列のある型では false。
    /// </summary>
    internal static bool RestoresEveryColumn(Type type){
        if(!PlainRecord.Is(type)){
            return false;
        }else{
        }
        const BindingFlags All=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        // record のクラスが持つ、写しを作るコンストラクターは使われない
        var constructors=type.GetConstructors(All).Where(constructor=>constructor.GetParameters() is not [{} only]||only.ParameterType!=type).ToArray();
        var chosen=constructors.Where(static constructor=>constructor.IsDefined(typeof(global::MemoryPack.MemoryPackConstructorAttribute),false)).ToArray();
        if(chosen.Length!=0){
            constructors=chosen;
        }else{
        }
        var given=new global::System.Collections.Generic.HashSet<int>();
        if(constructors.Length>1){
            return false;
        }else if(constructors.Length==1&&constructors[0].GetParameters() is {Length:not 0} parameters){
            var made=new Made(type);
            if(Run(type,constructors[0],[made,..parameters],0) is null||made.Fields.Count()!=parameters.Length||!made.Fields.All(static pair=>pair.Origin is ParameterInfo parameter&&IsNamed(pair.Field,parameter.Name!))){
                return false;
            }else{
                given.UnionWith(made.Fields.Select(static pair=>pair.Field.MetadataToken));
            }
        }else{
        }
        return type.GetFields(All).All(field=>{
            if(PlainRecord.PropertyOf(type,field) is {} property){
                return IsAuto(property.GetMethod)&&(given.Contains(field.MetadataToken)||property.SetMethod is not null&&IsAuto(property.SetMethod));
            }else{
                return given.Contains(field.MetadataToken)||!field.IsInitOnly;
            }
        });
    }
    private static bool IsAuto(MethodInfo? accessor)=>accessor is null||accessor.IsDefined(typeof(CompilerGeneratedAttribute),false);
    /// <summary>MemoryPack は、引数と列を名前で対応させる。</summary>
    private static bool IsNamed(FieldInfo field,string name)=>field.Name.Equals(name,StringComparison.OrdinalIgnoreCase)||field.Name.Equals("<"+name+">k__BackingField",StringComparison.OrdinalIgnoreCase);
}
