using System.Runtime.CompilerServices;
using Seamless.Collections.Persisted;
using Seamless.Database.Query;
using Seamless.Execution;
using SeamlessSet=global::Seamless.Collections;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>生成された再帰 CTE を、直前の段の行だけを使って実行する。</summary>
public static class SqlRecursiveCte{
    /// <summary>各行は UNION ALL の重複を残すため、生成コードで個別の識別子を持つ。</summary>
    public static IEnumerable<object?[]> Project<T>(SeamlessSet.ISet<T> anchor,Func<SeamlessSet.ISet<T>,SeamlessSet.ISet<T>> step,
        [global::Seamless.Linq.UnorderedEnumerable]Func<SeamlessSet.ISet<T>,IEnumerable<object?[]>> project,int maxRecursion){
        ArgumentOutOfRangeException.ThrowIfNegative(maxRecursion);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRecursion,32767);
        return new ProjectedRows<T>(anchor,step,project,maxRecursion);
    }

    /// <summary>再帰クエリの直積で、左の行に到達するたびに右の集合を取得して組を作る。</summary>
    public static SeamlessSet.ISet<(TLeft,TRight)> CrossJoin<TLeft,TRight>(SeamlessSet.ISet<TLeft> left,Func<SeamlessSet.ISet<TRight>> right)=>
        global::Seamless.Linq.Set.SelectMany(left,leftRow=>global::Seamless.Linq.Set.Select(right(),rightRow=>(leftRow,rightRow)));

    private sealed class ProjectedRows<T>(SeamlessSet.ISet<T> anchor,Func<SeamlessSet.ISet<T>,SeamlessSet.ISet<T>> step,
        Func<SeamlessSet.ISet<T>,IEnumerable<object?[]>> project,int maxRecursion):ISqlScopedResultRows{
        public IEnumerable<object?[]> Read(ExecutionScope scope)=>project(new RecursiveRows<T>(scope,anchor,step,maxRecursion));
        public IEnumerator<object?[]> GetEnumerator()=>this.ReadStandalone().GetEnumerator();
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
        private IEnumerable<object?[]> ReadStandalone(){
            using var scope=new ExecutionScope();
            foreach(var row in this.Read(scope)){yield return row;}
        }
    }

    private abstract class CteRows<T>:SeamlessSet.ISet<T>{
        public abstract IEnumerator<T> GetEnumerator();
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
        public virtual int Count=>Enumerable.Count(this);
        public bool Contains(T item)=>Enumerable.Contains(this,item);
    }

    private sealed class Frontier<T>(ExecutionScope scope):CteRows<T>,IDisposable{
        private readonly ScopedBufferedSequence<T> rows=new(scope);
        public override int Count=>checked((int)this.rows.LongCount);
        public override IEnumerator<T> GetEnumerator()=>this.rows.GetEnumerator();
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

    private sealed class RecursiveRows<T>(ExecutionScope scope,SeamlessSet.ISet<T> anchor,Func<SeamlessSet.ISet<T>,SeamlessSet.ISet<T>> step,int maxRecursion):CteRows<T>{
        public override IEnumerator<T> GetEnumerator(){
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
                        if(current.Count==0){yield break;}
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
