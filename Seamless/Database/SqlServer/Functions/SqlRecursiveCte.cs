using System.Runtime.CompilerServices;
using Seamless.Collections.Persisted;
using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>生成された再帰 CTE を、直前の段の行だけを使って実行する。</summary>
public static class SqlRecursiveCte{
    /// <summary>段ごとの行をつないだ並びから、結果の行を作る。UNION ALL と同じく、値が同じ行も残す。</summary>
    public static IEnumerable<TRow> Project<T,TRow>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<T> anchor,
        [global::Seamless.Linq.UnorderedEnumerable]Func<IEnumerable<T>,IEnumerable<T>> step,
        [global::Seamless.Linq.UnorderedEnumerable]Func<IEnumerable<T>,IEnumerable<TRow>> project,int maxRecursion){
        ArgumentOutOfRangeException.ThrowIfNegative(maxRecursion);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRecursion,32767);
        return new ProjectedRows<T,TRow>(anchor,step,project,maxRecursion);
    }

    /// <summary>再帰クエリの直積で、左の行に到達するたびに右の集合を取得して組を作る。</summary>
    public static IEnumerable<(TLeft,TRight)> CrossJoin<TLeft,TRight>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TLeft> left,
        [global::Seamless.Linq.UnorderedEnumerable]Func<IEnumerable<TRight>> right)=>
        global::System.Linq.Enumerable.SelectMany(left,leftRow=>global::System.Linq.Enumerable.Select(right(),rightRow=>(leftRow,rightRow)));

    private sealed class ProjectedRows<T,TRow>(IEnumerable<T> anchor,Func<IEnumerable<T>,IEnumerable<T>> step,Func<IEnumerable<T>,IEnumerable<TRow>> project,int maxRecursion):ISqlScopedRows<TRow>{
        public IEnumerable<TRow> Read(ExecutionScope scope)=>project(new RecursiveRows<T>(scope,anchor,step,maxRecursion));
        public IEnumerator<TRow> GetEnumerator()=>this.ReadStandalone().GetEnumerator();
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
        private IEnumerable<TRow> ReadStandalone(){
            using var scope=new ExecutionScope();
            foreach(var row in this.Read(scope)){yield return row;}
        }
    }

    private sealed class Frontier<T>(ExecutionScope scope):IEnumerable<T>,IDisposable{
        private readonly ScopedBufferedSequence<T> rows=new(scope);
        public bool IsEmpty=>this.rows.LongCount==0;
        public IEnumerator<T> GetEnumerator()=>this.rows.GetEnumerator();
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
        public void Add(T row){
            scope.ThrowIfUnavailable();
            long bytes=checked(48L+2L*Unsafe.SizeOf<T>());
            if(row is ITuple tuple){
                for(var index=0;index<tuple.Length;index++){
                    bytes=checked(bytes+(tuple[index] switch{
                        string text=>24L+2L*text.Length,
                        byte[] binary=>24L+binary.Length,
                        _=>0L
                    }));
                }
            }
            this.rows.Append(row,bytes);
        }
        public void Seal()=>this.rows.Seal();
        public void Dispose()=>this.rows.Dispose();
    }

    private sealed class RecursiveRows<T>(ExecutionScope scope,IEnumerable<T> anchor,Func<IEnumerable<T>,IEnumerable<T>> step,int maxRecursion):IEnumerable<T>{
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
        public IEnumerator<T> GetEnumerator(){
            Frontier<T>? previous=null;
            try{
                var source=anchor;
                for(long depth=0;;depth++){
                    scope.ThrowIfUnavailable();
                    var current=new Frontier<T>(scope);
                    var retained=false;
                    try{
                        using(var currentSource=source.GetEnumerator()){
                            while(currentSource.MoveNext()){
                                if(maxRecursion!=0&&depth>maxRecursion){
                                    throw new SqlQueryException($"The maximum recursion {maxRecursion} has been exhausted before statement completion.",530);
                                }
                                var row=currentSource.Current;
                                current.Add(row);
                                yield return row;
                            }
                        }
                        if(current.IsEmpty){yield break;}
                        current.Seal();
                        previous?.Dispose();
                        previous=current;
                        retained=true;
                        source=step(current);
                    }finally{
                        if(!retained){current.Dispose();}
                    }
                }
            }finally{
                previous?.Dispose();
            }
        }
    }
}
