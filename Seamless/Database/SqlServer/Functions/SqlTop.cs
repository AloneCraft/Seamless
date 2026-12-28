using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>行を並べ替えて先頭だけを取る。並べ替えの指定が無ければ、読んだ順の先頭を取る。</summary>
public static class SqlTop{
    /// <summary>先頭の count 行を、重なりを残して返す。文字の並び順は、指定した照合順序で決まる。</summary>
    public static IEnumerable<TRow> Take<TRow>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRow> rows,long? count,
        params (Func<TRow,object?> Key,bool Descending,SqlCollation? Collation)[] order){
        var limit=count??throw new SqlFunctionException("A TOP or FETCH clause contains an invalid value.",1014){Severity=15};
        if(limit<0){throw new SqlFunctionException("A TOP N or FETCH rowcount value may not be negative.",127){Severity=15};}
        if(limit==0){yield break;}
        using var scope=new ExecutionScope();
        foreach(var row in Sort(scope,rows,order,limit)){
            yield return row;
            if(--limit==0){yield break;}
        }
    }

    /// <summary>全体の percent パーセントに当たる行を、重なりを残して先頭から返す。端数は切り上げる。</summary>
    public static IEnumerable<TRow> TakePercent<TRow>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRow> rows,double? percent,
        params (Func<TRow,object?> Key,bool Descending,SqlCollation? Collation)[] order){
        var part=percent??throw new SqlFunctionException("A TOP or FETCH clause contains an invalid value.",1014){Severity=15};
        if(part is <0 or >100||double.IsNaN(part)){throw new SqlFunctionException("Percent values must be between 0 and 100.",1031){Severity=15};}
        using var scope=new ExecutionScope();
        var all=Sort(scope,rows,order).ToList();
        var limit=(int)Math.Min(all.Count,Math.Ceiling(all.Count*part/100));
        for(var index=0;index<limit;index++){yield return all[index];}
    }

    internal static IEnumerable<TRow> Sort<TRow>(ExecutionScope scope,[global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRow> rows,(Func<TRow,object?> Key,bool Descending,SqlCollation? Collation)[] order,long first=long.MaxValue){
        // 順序の無い行も、ここで読んだ順に並んだ列として扱う。
        var read=rows.AsEnumerable();
        if(order.Length==0){return read;}
        return SqlBoundedOperators.SortInScope(scope,read,row=>Array.ConvertAll(order,key=>key.Key(row)),Comparer(order),first);
    }
    // 比べ方は値の型と照合順序で決まる。型の名前は、文字だけが照合順序を持つために要る。
    internal static SqlRowComparer Comparer<TRow>((Func<TRow,object?> Key,bool Descending,SqlCollation? Collation)[] order)=>new([..order.Select(static key=>key.Descending)],
        order.Select(static key=>key.Collation is{} collation?new SqlType("nvarchar",typeof(string),Collation:collation.Name):null!).ToArray());
}
