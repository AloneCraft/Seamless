using Seamless.Execution;
using Seamless.Transactions.Collections;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>SQL Server の重複除去を伴わない射影を公開 C# に表す。</summary>
public static class SqlProjection{
    /// <summary>C# の集合ビューを公開し、SQL セッションでは射影した各行を返す。</summary>
    public static global::Seamless.Collections.ISet<TResult> ProjectRows<TSource,TResult>(
        global::Seamless.Collections.ISet<TSource> rows,Func<TSource,TResult> projection)=>
        ProjectRows((global::System.Collections.Generic.IEnumerable<TSource>)rows,projection);

    /// <summary>展開済みの行ストリームを射影し、集合と SQL の重複を保つ読み取りの両方を公開する。</summary>
    public static global::Seamless.Collections.ISet<TResult> ProjectRows<TSource,TResult>(
        global::System.Collections.Generic.IEnumerable<TSource> rows,Func<TSource,TResult> projection)=>
        new Projection<TSource,TResult>(rows,projection);

    /// <summary>生成SQLの相関COUNT(*)の整数等値条件を、一度準備したキーから計算する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public static global::Seamless.Collections.ISet<TResult> ProjectCorrelatedIntegerCount<TOuter,TInner,TResult>(
        global::Seamless.Collections.ISet<TOuter> outer,global::Seamless.Collections.ISet<TInner> inner,
        Func<TOuter,int?> outerKey,Func<TInner,int?> innerKey,Func<TOuter,int,TResult> project,
        Func<TOuter,TResult> scalarProject){
        return ProjectRows(Read(),static row=>row);

        IEnumerable<TResult> Read(){
            using var rows=outer.GetEnumerator();
            if(!rows.MoveNext()){yield break;}
            using var reservation=ReserveKeys(outer,inner,out var capacity,out var reason);
            if(reservation is null){
                QueryProfiler.Current?.RecordDecision(new("CorrelatedIntegerCount","28","Scalar",reason,[
                    new("Scalar","Selected",reason),new("SortedKeys","Excluded",reason)]));
                do{yield return scalarProject(rows.Current);}while(rows.MoveNext());
                yield break;
            }
            var keys=new int[capacity];
            var count=0;
            foreach(var row in inner){
                if(innerKey(row) is{} key){keys[count++]=key;}
            }
            Array.Sort(keys,0,count);
            QueryProfiler.Current?.RecordDecision(new("CorrelatedIntegerCount","28","SortedKeys","KnownRowsAndReserved",[
                new("Scalar","Available","SameIntegerEquality"),new("SortedKeys","Selected","KnownRowsAndReserved")]){
                Calibration=[new("InnerRows",capacity,"rows","SameReadSnapshot"),new("ReservedBytes",reservation.Bytes,"bytes","ActualReservation")]
            });
            do{
                var row=rows.Current;
                var matches=0;
                if(outerKey(row) is{} key){matches=Bound(keys,count,key,true)-Bound(keys,count,key,false);}
                yield return project(row,matches);
            }while(rows.MoveNext());
        }
    }

    private static ResourceReservation? ReserveKeys(object outer,object inner,out int count,out string reason){
        count=0;
        reason="UnknownInnerRows";
        if(outer is not IImportedJoinWorkload left||inner is not IImportedJoinWorkload right
            ||left.Scope is not{} scope||!ReferenceEquals(scope,right.Scope)||scope.QueryMemoryBudget is not{} budget
            ||right.TryGetJoinWorkload() is not{Rows:>=0} workload||workload.Rows>Array.MaxLength){
            return null;
        }
        count=(int)workload.Rows;
        try{
            reason="KnownRowsAndReserved";
            return budget.ReserveMemory(32+sizeof(int)*(long)count);
        }catch(ResourceLimitException error)when(error.Kind==ResourceLimitKind.Memory){
            reason="MemoryReservationRejected";
            return null;
        }
    }

    private static int Bound(int[] keys,int length,int key,bool upper){
        var first=0;
        var last=length;
        while(first<last){
            var middle=first+((last-first)>>1);
            if(keys[middle]<key||upper&&keys[middle]==key){first=middle+1;}
            else{last=middle;}
        }
        return first;
    }

    internal static global::System.Collections.IEnumerable ReadSqlRows(global::System.Collections.IEnumerable rows){
        if(rows is ISqlProjection projection){return projection.ReadSqlRows();}
        return rows;
    }

    private interface ISqlProjection{
        global::System.Collections.IEnumerable ReadSqlRows();
    }

    private sealed class Projection<TSource,TResult>(global::System.Collections.Generic.IEnumerable<TSource> rows,Func<TSource,TResult> project)
        :global::Seamless.Collections.ISet<TResult>,ISqlProjection{
        private readonly global::System.Collections.Generic.IEnumerable<TResult> projected=global::System.Linq.Enumerable.Select(rows,project);
        private global::System.Collections.Generic.IEnumerable<TResult> UniqueRows()=>global::System.Linq.Enumerable.Distinct(this.projected);
        public int Count=>global::System.Linq.Enumerable.Count(this.UniqueRows());
        public long GetLongCount()=>global::System.Linq.Enumerable.LongCount(this.UniqueRows());
        public bool Contains(TResult item)=>global::System.Linq.Enumerable.Contains(this.projected,item);
        public IEnumerator<TResult> GetEnumerator()=>this.UniqueRows().GetEnumerator();
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
        global::System.Collections.IEnumerable ISqlProjection.ReadSqlRows()=>this.projected;
    }
}
