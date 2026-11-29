using System.Runtime.Loader;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Seamless.Database.Query;

/// <summary>SQL の束縛済みの演算を渡し、行の絞り込みと結果列の組み立てをコンパイル済みの C# で実行する。</summary>
internal sealed class CompiledSqlProjection{
    private delegate IEnumerable<(object?[] Values,object?[] Keys)> ProjectRows(IEnumerable<EvalFrame> rows,
        Func<EvalFrame,bool?>? predicate,Func<EvalFrame,object?>[] values,Func<EvalFrame,object?>[] keys);
    internal delegate IEnumerable<(object?[] Values,object?[] Keys)> ProjectBoundRows(IEnumerable<EvalFrame> rows,
        Func<EvalFrame,bool?>? predicate,Func<EvalFrame,object?>[] leaves,Func<object?,object?,object?>[] operations);
    internal sealed record CodeKey(string Database,long Generation,string SqlSha256,string Parameters);
    internal sealed class CodeCache{
        private const int Capacity=128;
        private readonly object gate=new();
        private readonly Dictionary<(CodeKey Key,string Source),Lazy<ProjectBoundRows>> entries=[];
        private readonly Queue<(CodeKey Key,string Source)> order=[];
        private int compilations;
        internal int Compilations=>Volatile.Read(ref this.compilations);

        internal ProjectBoundRows GetOrCompile(CodeKey key,string source){
            var identity=(key,source);
            Lazy<ProjectBoundRows> entry;
            lock(this.gate){
                if(!this.entries.TryGetValue(identity,out entry!)){
                    if(this.entries.Count==Capacity){this.entries.Remove(this.order.Dequeue());}
                    entry=new(()=>{
                        Interlocked.Increment(ref this.compilations);
                        return CompileBound(source);
                    });
                    this.entries.Add(identity,entry);
                    this.order.Enqueue(identity);
                }
            }
            return entry.Value;
        }
    }
    private static readonly string filteredSource=CreateSource(true);
    private static readonly string unfilteredSource=CreateSource(false);
    private static readonly Lazy<CompiledSqlProjection> filtered=new(()=>Compile(filteredSource));
    private static readonly Lazy<CompiledSqlProjection> unfiltered=new(()=>Compile(unfilteredSource));
    private readonly ProjectRows project;

    private CompiledSqlProjection(string source,ProjectRows project){
        this.Source=source;
        this.project=project;
    }

    internal string Source{get;}
    internal static CompiledSqlProjection For(bool filter,Action<string,string?>? observe){
        observe?.Invoke("Compile",filter?filteredSource:unfilteredSource);
        return (filter?filtered:unfiltered).Value;
    }

    internal static CompiledSqlProjection ForBound(bool filter,IReadOnlyList<BoundScalar> values,IReadOnlyList<BoundScalar> keys,
        Func<string,ProjectBoundRows>? compile=null){
        var leaves=new List<Func<EvalFrame,object?>>();
        var operations=new List<Func<object?,object?,object?>>();
        var result=EmitArray(values);
        var order=EmitArray(keys);
        // SQLの意味は束縛済みの演算へ委ね、C#には評価順と結線だけを出力する。
        var source=$$"""
            #nullable enable
            using System;
            using System.Collections.Generic;

            public static class SqlBoundProjection
            {
                public static IEnumerable<(object?[] Values, object?[] Keys)> Run<T>(
                    IEnumerable<T> rows, Func<T, bool?>? predicate, Func<T, object?>[] leaves, Func<object?, object?, object?>[] operations)
                {
                    foreach (var row in rows)
                    {
            {{(filter?"            if (predicate!(row) != true) continue;\n":"")}}            yield return ({{result}}, {{order}});
                    }
                }
            }
            """;
        var compiled=compile is null?CompileBound(source):compile(source);
        var boundLeaves=leaves.ToArray();
        var boundOperations=operations.ToArray();
        return new(source,(rows,predicate,_,_)=>compiled(rows,predicate,boundLeaves,boundOperations));

        string EmitArray(IReadOnlyList<BoundScalar> expressions)=>"new object?[] { "+string.Join(", ",expressions.Select(Emit))+" }";
        string Emit(BoundScalar expression){
            if(expression.Arithmetic is{} arithmetic){
                var index=operations.Count.ToString(CultureInfo.InvariantCulture);
                operations.Add(arithmetic.Evaluate);
                return $"operations[{index}]({Emit(arithmetic.Left)}, {Emit(arithmetic.Right)})";
            }
            var leaf=leaves.Count.ToString(CultureInfo.InvariantCulture);
            leaves.Add(expression.Value);
            return $"leaves[{leaf}](row)";
        }
    }

    private static ProjectBoundRows CompileBound(string source)=>Compile<ProjectBoundRows>(source,"SqlBoundProjection",typeof(EvalFrame));

    internal IEnumerable<(object?[] Values,object?[] Keys)> Execute(IEnumerable<EvalFrame> rows,
        Func<EvalFrame,bool?>? predicate,Func<EvalFrame,object?>[] values,Func<EvalFrame,object?>[] keys)
        =>this.project(rows,predicate,values,keys);

    private static string CreateSource(bool filter){
        // SQL 本文、識別子、値をソースに埋め込まない。実行する演算は認可済みの束縛結果だけを受け取る。
        return $$"""
            #nullable enable
            using System;
            using System.Collections.Generic;

            public static class SqlProjection
            {
                public static IEnumerable<(object?[] Values, object?[] Keys)> Run<T>(
                    IEnumerable<T> rows, Func<T, bool?>? predicate, Func<T, object?>[] values, Func<T, object?>[] keys)
                {
                    foreach (var row in rows)
                    {
            {{(filter?"            if (predicate!(row) != true) continue;\n":"")}}            var result = new object?[values.Length];
                        for (var i = 0; i < values.Length; i++) result[i] = values[i](row);
                        var order = new object?[keys.Length];
                        for (var i = 0; i < keys.Length; i++) order[i] = keys[i](row);
                        yield return (result, order);
                    }
                }
            }
            """;
    }

    private static CompiledSqlProjection Compile(string source){
        return new(source,Compile<ProjectRows>(source,"SqlProjection",typeof(EvalFrame)));
    }

    internal static TDelegate Compile<TDelegate>(string source,string typeName,params Type[] typeArguments) where TDelegate:Delegate{
        var assemblyName="Seamless."+typeName;
        var compilation=CSharpCompilation.Create(assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            [MetadataReference.CreateFromFile(Seamless.Execution.CompilationReferences.PathFor(typeof(object).Assembly))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,optimizationLevel:OptimizationLevel.Release));
        using var image=new MemoryStream();
        if(!compilation.Emit(image).Success){throw new SqlQueryException("The generated SQL operator could not be compiled.",40515);}
        image.Position=0;
        var context=new AssemblyLoadContext(assemblyName,isCollectible:true);
        try{
            var assembly=context.LoadFromStream(image);
            var method=assembly.GetType(typeName,throwOnError:true)!.GetMethod("Run")!;
            if(typeArguments.Length>0){method=method.MakeGenericMethod(typeArguments);}
            return method.CreateDelegate<TDelegate>();
        }finally{context.Unload();}
    }
}
