using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Seamless.Database;

/// <summary>
/// 名前で指した列を読む処理。生成した行は生成したコードで読む。結果の行など生成したコードがない型は、列ごとに1回だけ処理を組み立てて使い回す。
/// </summary>
internal static class RowGetters{
    private static readonly ConditionalWeakTable<Type,ConcurrentDictionary<string,Func<object,object?>>> Known=new();

    internal static Func<object,object?> Of(Type row,string name)=>Known.GetValue(row,static _=>new()).GetOrAdd(name,static (name,row)=>{
        if(IsGenerated(row)&&RowMembers.Of(row) is{} members&&members.IndexOf(name) is >=0 and var column){return item=>members.Get(item,column);}
        var item=Expression.Parameter(typeof(object));
        return Expression.Lambda<Func<object,object?>>(Read(Expression.Convert(item,row),name),item).Compile();
    },row);

    internal static bool IsGenerated(Type row)=>row.GetInterfaces().Any(static item=>item.IsGenericType&&item.GetGenericTypeDefinition()==typeof(IRowMembers<>));

    internal static Expression Read(Expression row,string name){
        const BindingFlags Declared=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        var member=row.Type.GetProperty(name,Declared) is{} property?Expression.Property(row,property)
            :Expression.Field(row,row.Type.GetField(name,Declared)??throw new MissingMemberException(row.Type.FullName,name));
        return Expression.Convert(member,typeof(object));
    }
}

/// <summary>行の型が分かっている所で使う <see cref="RowGetters"/>。行を object に入れない。</summary>
internal static class RowGetters<TRow>{
    private static readonly ConcurrentDictionary<string,Func<TRow,object?>> Known=new(StringComparer.Ordinal);

    internal static Func<TRow,object?> Of(string name)=>Known.GetOrAdd(name,static name=>{
        if(RowGetters.IsGenerated(typeof(TRow))&&RowMembers<TRow>.Current is var members&&members.IndexOf(name) is >=0 and var column){return row=>members.Get(in row,column);}
        var row=Expression.Parameter(typeof(TRow));
        return Expression.Lambda<Func<TRow,object?>>(RowGetters.Read(row,name),row).Compile();
    });
}
