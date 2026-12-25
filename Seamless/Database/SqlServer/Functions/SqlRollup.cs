using System.Collections;
using Seamless.Database.Query;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>SQL Server の ROLLUP の各集計レベルを列挙する。</summary>
public static class SqlRollup{
    /// <summary>集計対象の行と、集計に残した先頭キーの個数。</summary>
    public sealed class Level<T>(IEnumerable<T> rows,int keyCount):IEnumerable<T>{
        internal int KeyCount=>keyCount;
        public IEnumerator<T> GetEnumerator()=>rows.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }

    /// <summary>詳細、小計、総計を返す。入力が空でも総計は1組ある。キーは、2つ以上なら値の組、1つならその値そのもの。</summary>
    public static IEnumerable<Level<T>> Group<T,TKey>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<T> source,int keyCount,Func<T,TKey> key){
        // 小計は、先頭の何個かのキーだけでまとめる。個数が段ごとに違うので、値の並びにして比べる。
        var rows=global::System.Linq.Enumerable.Select(source,row=>(Row:row,Key:RowValues<TKey>.Read(key(row)))).ToArray();
        var structural=StructuralComparisons.StructuralEqualityComparer;
        var comparer=EqualityComparer<object?[]>.Create(structural.Equals,structural.GetHashCode);
        for(var length=keyCount;length>0;length--){
            var count=length;
            foreach(var group in global::System.Linq.Enumerable.GroupBy(rows,item=>item.Key[..count],comparer)){
                yield return new(global::System.Linq.Enumerable.Select(group,static item=>item.Row),count);
            }
        }
        yield return new(global::System.Linq.Enumerable.Select(rows,static item=>item.Row),0);
    }

    /// <summary>元の列が NULL でも、集計キーに含めていれば GROUPING は0。</summary>
    public static byte? Grouping<T>(Level<T> level,int key)=>key<level.KeyCount?(byte)0:(byte)1;

    /// <summary>小計で省略した列を SQL の NULL にする。</summary>
    public static TValue Value<T,TValue>(Level<T> level,int key,Func<TValue> value)=>key<level.KeyCount?value():default!;
}
