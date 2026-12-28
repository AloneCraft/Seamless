using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
namespace Seamless.Execution;
/// <summary>保存に書く型の見分け。DLL の名前と型の名前だけを使い、ビルドするたびに変わる番号は使わない。</summary>
internal sealed record RecordGraphType(string Assembly,string Name){
    internal const int MaximumNameBytes=4096;
    private static readonly ConditionalWeakTable<Type,RecordGraphType> Known=new();
    private static readonly ConditionalWeakTable<Assembly,string> Names=new();
    /// <summary>ジェネリックの型では、型引数を入れる前の型を見分ける。型引数は、書く側が別に書く。</summary>
    internal static RecordGraphType Of(Type type)=>Known.GetValue(type,Create);
    private static RecordGraphType Create(Type type){
        if(type.IsGenericType){
            type=type.GetGenericTypeDefinition();
        }else{
        }
        var assembly=NameOf(type.Assembly);
        var name=type.FullName!;
        if(!IsPlain(name)||Encoding.UTF8.GetByteCount(name)>MaximumNameBytes||Encoding.UTF8.GetByteCount(assembly)>MaximumNameBytes){
            throw new NotSupportedException($"Record graph storage cannot identify '{type}' by its name.");
        }else{
        }
        return new(assembly,name);
    }
    /// <summary>読み込み済みの DLL から型を探す。なければ null。</summary>
    internal static Type? Find(AssemblyLoadContext context,string assembly,string name){
        if(!IsPlain(name)){
            throw new InvalidDataException("Invalid graph type name.");
        }else{
        }
        foreach(var candidate in context.Assemblies){
            if(!candidate.IsDynamic&&NameOf(candidate)==assembly&&candidate.GetType(name,false) is {} type){
                return type;
            }else{
            }
        }
        return null;
    }
    /// <summary>型引数や配列の記号がないか。あると、型を探すときに別の DLL が読み込まれるかもしれない。</summary>
    private static bool IsPlain(string name)=>name.AsSpan().IndexOfAny("[],*&\\")<0;
    private static string NameOf(Assembly assembly)=>Names.GetValue(assembly,static key=>key.GetName().Name!);
}
