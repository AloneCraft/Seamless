using Seamless.Collections.Persisted;
using CommonStore=Seamless.Execution.Store;
namespace Test.Persisted.Collections.Work;
public class SortedList{
    [Fact]public void DuplicateRowsAndQueryExamples(){
        using var owner=CommonStore.CreateTemporary();
        var comparer=Comparer<(int Key,int Amount)>.Create(static (left,right)=>left.Key.CompareTo(right.Key));
        using var rows=owner.CreatePersistedSortedList<(int Key,int Amount)>("rows",comparer,sortMemoryBytes:64);
        rows.Add((2,5));rows.Add((1,10));rows.Add((1,20));rows.Add((2,7));
        Assert.Equal((2,5),rows[0]);Assert.Throws<InvalidOperationException>(()=>rows.IndexOf((1,0)));
        rows.CompleteAdding();
        Assert.Equal(new[]{(1,10),(1,20),(2,5),(2,7)},System.Linq.Enumerable.ToArray(rows));
        Assert.Equal(4,rows.Count);Assert.Equal(0,rows.IndexOf((1,999)));
        // GROUP BY は比較順を逐次集計し、全グループをメモリへ保持しない。
        var totals=new List<(int Key,int Sum)>();
        int key=-1,sum=0;
        foreach(var row in rows){
            if(key!=row.Key&&key>=0){totals.Add((key,sum));sum=0;}
            key=row.Key;sum+=row.Amount;
        }
        if(key>=0){totals.Add((key,sum));}
        Assert.Equal(new[]{(1,30),(2,12)},totals);
        // JOIN の同一キー行を失わず、範囲検索から全一致行を逐次消費する。
        var matches=0;
        foreach(var row in rows.Range((1,0),(2,0))){Assert.Equal(1,row.Key);matches++;}
        Assert.Equal(2,matches);
    }
    [Fact]public void EnumerationRejectsChanges(){
        using var owner=CommonStore.CreateTemporary();
        using var rows=owner.CreatePersistedSortedList<int>("rows");
        rows.Add(2);rows.Add(1);
        using var enumerator=rows.GetEnumerator();Assert.True(enumerator.MoveNext());
        rows.CompleteAdding();Assert.Throws<InvalidOperationException>(()=>enumerator.MoveNext());
    }

    [Fact]public void OrdinalSearchKeepsValuesDuplicatesAndOrderAfterReopen(){
        var path=Path.Combine(Path.GetTempPath(),"persisted-ordinal-"+Guid.NewGuid().ToString("N"));
        try{
            string?[] input=[null,"","A","a","a","a ","é","e\u0301","a\0","\U0001f642","\ue000",
                new string('x',4084),new string('x',8192)+"é",new string('x',8192)+"\U0001f642"];
            using(var owner=CommonStore.Open(path)){
                using var rows=owner.CreatePersistedSortedList<string?>("values",sortMemoryBytes:64);
                foreach(var value in input){rows.Add(value);}
                rows.CompleteAdding();
                owner.Save();
            }
            using var reopened=CommonStore.Open(path);
            using var sorted=reopened.CreatePersistedSortedList<string?>("values",sortMemoryBytes:64);
            var expected=System.Linq.Enumerable.ToArray(System.Linq.Enumerable.OrderBy(input,static x=>x,StringComparer.Ordinal));
            Assert.Equal(expected,System.Linq.Enumerable.ToArray(sorted));
            foreach(var value in input){
                Assert.True(sorted.Contains(value));
                Assert.Equal(Array.IndexOf(expected,value),sorted.IndexOf(value));
                if(value is not null){
                    var matches=System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(expected,x=>StringComparer.Ordinal.Equals(x,value)));
                    Assert.Equal(matches,System.Linq.Enumerable.ToArray(sorted.Range(value,value+"\0")));
                }
            }
            Assert.False(sorted.Contains("absent"));
            Assert.Equal(-1,sorted.IndexOf("É"));
            Assert.Equal(new[]{"a","a"},System.Linq.Enumerable.ToArray(sorted.Range("a","a\0")));
        }finally{if(Directory.Exists(path)){Directory.Delete(path,true);}}
    }

    [Fact]public void StringFrameComparisonAgreesWithMemoryPack(){
        var values=new string?[]{null,"","A","a ","a\0","é","e\u0301","\U0001f642","\ue000",new string('x',8192)+"é"};
        foreach(var options in new[]{global::MemoryPack.MemoryPackSerializerOptions.Utf8,global::MemoryPack.MemoryPackSerializerOptions.Utf16}){
            foreach(var text in values){
                var bytes=global::MemoryPack.MemoryPackSerializer.Serialize(text,options);
                foreach(var probe in values){
                    Assert.True(global::Seamless.Collections.SerializedList<string?>.TryCompareMemoryPackString(bytes,probe,out var comparison));
                    Assert.Equal(Math.Sign(string.CompareOrdinal(text,probe)),Math.Sign(comparison));
                }
            }
        }
        var utf16=global::MemoryPack.MemoryPackSerializer.Serialize("\ud800",global::MemoryPack.MemoryPackSerializerOptions.Utf16);
        Assert.True(global::Seamless.Collections.SerializedList<string?>.TryCompareMemoryPackString(utf16,"\ud800",out var equal));
        Assert.Equal(0,equal);

        var legacy=global::MemoryPack.MemoryPackSerializer.Serialize("é",global::MemoryPack.MemoryPackSerializerOptions.Utf8);
        legacy.AsSpan(4,4).Clear();
        Assert.False(global::Seamless.Collections.SerializedList<string?>.TryCompareMemoryPackString(legacy,"é",out _));
        Assert.Equal("é",global::MemoryPack.MemoryPackSerializer.Deserialize<string>(legacy));

        byte[] malformed=[0xfd,0xff,0xff,0xff,1,0,0,0,0xc3,0xff];
        Assert.False(global::Seamless.Collections.SerializedList<string?>.TryCompareMemoryPackString(malformed,"a",out _));
        Assert.Throws<global::MemoryPack.MemoryPackSerializationException>(()=>global::MemoryPack.MemoryPackSerializer.Deserialize<string>(malformed));
    }

    [Fact]public void CustomStringComparerKeepsItsOwnEquality(){
        using var owner=CommonStore.CreateTemporary();
        using var list=owner.CreatePersistedSortedList<string>("strings",StringComparer.OrdinalIgnoreCase);
        list.Add("A");list.Add("a");list.Add("B");
        list.CompleteAdding();
        Assert.True(list.Contains("b"));
        Assert.Equal(0,list.IndexOf("a"));
        Assert.Equal(new[]{"A","a"},System.Linq.Enumerable.ToArray(list.Range("A","b")));
    }

}
