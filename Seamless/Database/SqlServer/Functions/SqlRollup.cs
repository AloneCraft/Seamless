using System.Collections;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>SQL Server の ROLLUP の各集計レベルを列挙する。</summary>
public static class SqlRollup{
    /// <summary>集計対象の行と、集計に残した先頭キーの個数。</summary>
    public sealed class Level<T>(IEnumerable<T> rows,int keyCount):IEnumerable<T>{
        internal int KeyCount=>keyCount;
        public IEnumerator<T> GetEnumerator()=>rows.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }

    /// <summary>詳細、小計、総計を返す。入力が空でも総計は1組ある。</summary>
    public static IEnumerable<Level<T>> Group<T>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<T> source,int keyCount,Func<T,object?[]> key){
        var rows=global::System.Linq.Enumerable.Select(source,row=>(Row:row,Key:key(row))).ToArray();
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
