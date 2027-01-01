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
        scope.ThrowIfUnavailable();
        var input=CheckEachRow(scope,source);
        var storage=source as IQueryStorageSource;
        if(first==long.MaxValue){
            return SortAll(scope,input,selector,comparer,storage);
        }else if(first<1){
            return ExternalSort<T,object?[]>.Sort(scope,input,selector,comparer,storage);
        }else{
            return ExternalSort<T,object?[]>.SortFirst(scope,input,selector,comparer,first,storage);
        }
    }

    /// <summary>全部の行を返す間はスコープを使用中にし、1行返すごとに取消と期限を確かめる。</summary>
    private static IEnumerable<T>SortAll<T>(ExecutionScope scope,IEnumerable<T>input,Func<T,object?[]>selector,IComparer<object?[]>comparer,IQueryStorageSource? storage){
        using var operation=scope.Enter();
        foreach(var value in ExternalSort<T,object?[]>.Sort(scope,input,selector,comparer,storage)){
            scope.ThrowIfUnavailable();
            yield return value;
        }
    }

    private static IEnumerable<T>CheckEachRow<T>(ExecutionScope scope,IEnumerable<T>source){
        scope.ThrowIfUnavailable();
        foreach(var value in source){
            scope.ThrowIfUnavailable();
            yield return value;
        }
    }
}
