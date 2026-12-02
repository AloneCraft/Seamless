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
