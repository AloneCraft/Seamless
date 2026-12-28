using Seamless.Execution;
using Seamless.Linq;
namespace Seamless.Database.Query;
internal static class SqlBoundedOperators{
    /// <param name="first">呼び出し側が読む、先頭の行数。それより後ろは返さないことがある。</param>
    internal static IEnumerable<T>Sort<T>(QueryExecution execution,IEnumerable<T>source,Func<T,object?[]>selector,IComparer<object?[]>comparer,long first=long.MaxValue){
        var options=execution.Options??new ExecutionOptions();
        using var scope=new ExecutionScope(options with{ParentBudget=execution.Scope.Budget,MemoryLimitBytes=execution.Scope.Budget.MemoryLimitBytes,
            TemporaryStorageLimitBytes=execution.Scope.Budget.TemporaryStorageLimitBytes,CancellationToken=execution.Scope.CancellationToken,
            SequentialTemporaryFiles=execution.SequentialTemporaryFiles});
        foreach(var value in SortInScope(scope,source,selector,comparer,first)){yield return value;}
    }

    /// <param name="first">呼び出し側が読む、先頭の行数。それより後ろは返さないことがある。</param>
    internal static IEnumerable<T>SortInScope<T>(ExecutionScope scope,IEnumerable<T>source,Func<T,object?[]>selector,IComparer<object?[]>comparer,long first=long.MaxValue){
        if(!scope.Codecs.CanEncode<object?[]>()){scope.Codecs.Register<object?[]>(new SqlRowCodec());}
        var ordered=scope.Query(source).OrderBy(selector,comparer);
        if(first==long.MaxValue){
            return ordered;
        }else{
            return ordered.ReadFirst(first);
        }
    }
}
