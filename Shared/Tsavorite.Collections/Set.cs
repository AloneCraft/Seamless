using MemoryPack;
namespace Shared.Tsavorite.Collections;

[MemoryPackable]
public partial record struct ManagedSetRecord(int Key,string Name):global::Seamless.Collections.IRecord<int>{
    public int Key{get;init;}=Key;
}

public readonly record struct UnmanagedSetRecord(int Key,long Value):global::Seamless.Collections.IRecord<int>;

public class Set {
    [BenchFact,Benchmark]
    public void ManagedRecord_CopyWithKey_UsesUpdatedKeyWithoutChangingOriginal(){
        var original=new ManagedSetRecord(1,"alpha");
        var updated=CopyWithKey(original,2);

        Assert.Equal(1,original.Key);
        Assert.Equal(2,updated.Key);
        Assert.Equal(original.Name,updated.Name);

        using var store=Store.Create().CreateSet<int,ManagedSetRecord>();
        using var set=store.Create();
        Assert.True(set.Add(original));
        Assert.True(set.Add(updated));
        Assert.True(set.TryGetValue(1,out var first));
        Assert.True(set.TryGetValue(2,out var second));
        Assert.Equal(original,first);
        Assert.Equal(updated,second);
        Assert.Equal(2,set.Count);
    }

    [BenchFact,Benchmark]
    public void UnmanagedRecord_CopyWithKey_UsesUpdatedKeyWithoutChangingOriginal(){
        var original=new UnmanagedSetRecord(0,99);
        var updated=CopyWithKey(original,-1);

        Assert.Equal(0,original.Key);
        Assert.Equal(-1,updated.Key);
        Assert.Equal(original.Value,updated.Value);

        using var store=Store.Create().CreateSet<int,UnmanagedSetRecord>();
        using var set=store.Create();
        Assert.True(set.Add(original));
        Assert.True(set.Add(updated));
        Assert.True(set.TryGetValue(0,out var first));
        Assert.True(set.TryGetValue(-1,out var second));
        Assert.Equal(original,first);
        Assert.Equal(updated,second);
        Assert.Equal(2,set.Count);
    }

    private static TRecord CopyWithKey<TKey,TRecord>(TRecord record,TKey key)
        where TRecord:struct,global::Seamless.Collections.IRecord<TKey>{
        return record with{Key=key};
    }

    [BenchFact, Benchmark]
    public void ManagedSet_AddTryGetRemove_UsesRecordKey() {
        using var store = Store.Create().CreateSet<int,ManagedSetRecord>();
        using var set = store.Create();

        var record = new ManagedSetRecord(1,"alpha");

        Assert.True(set.Add(record));
        Assert.False(set.Add(record));
        var duplicate=Assert.Throws<global::Seamless.Database.PrimaryKeyViolationException>(
            ()=>set.Add(new ManagedSetRecord(1,"beta")));
        Assert.Equal(1,duplicate.Key);
        Assert.True(set.ContainsKey(1));
        Assert.True(set.Contains(record));
        Assert.False(set.Contains(new ManagedSetRecord(1,"ignored")));
        Assert.False(set.Remove(new ManagedSetRecord(1,"ignored")));
        Assert.True(set.ContainsKey(1));
        Assert.True(set.TryGetValue(1,out var found));
        Assert.Equal(record,found);
        Assert.True(set.Remove(1,out var removed));
        Assert.Equal(record,removed);
        Assert.False(set.ContainsKey(1));
    }

    [BenchFact, Benchmark]
    public void ManagedSet_UnionWith_RejectsDifferentRecordForDuplicateKey() {
        using var store = Store.Create().CreateSet<int,ManagedSetRecord>();
        using var otherStore = Store.Create().CreateSet<int,ManagedSetRecord>();
        using var conflictStore = Store.Create().CreateSet<int,ManagedSetRecord>();
        using var set = store.Create();
        using var other = otherStore.Create();
        using var conflict = conflictStore.Create();

        var original = new ManagedSetRecord(1,"alpha");
        var added = new ManagedSetRecord(2,"gamma");

        set.Add(original);
        other.Add(original);
        other.Add(added);
        conflict.Add(new ManagedSetRecord(1,"beta"));

        //同じキーで中身が違う行は、黙って捨てずに拒む。元の行は変わらない。
        var duplicate=Assert.Throws<global::Seamless.Database.PrimaryKeyViolationException>(()=>set.UnionWith(conflict));
        Assert.Equal(1,duplicate.Key);
        Assert.Equal(original,Assert.Single(set));

        set.UnionWith(other);

        Assert.Equal(2,set.Count);
        Assert.True(set.TryGetValue(1,out var foundOriginal));
        Assert.Equal(original,foundOriginal);
        Assert.True(set.TryGetValue(2,out var foundAdded));
        Assert.Equal(added,foundAdded);
    }

    [BenchFact, Benchmark]
    public void UnmanagedSet_AddTryGetRemove_UsesRecordKey() {
        using var store = Store.Create().CreateSet<int,UnmanagedSetRecord>();
        using var set = store.Create();

        var record = new UnmanagedSetRecord(7,99);

        Assert.True(set.Add(record));
        Assert.False(set.Add(record));
        var duplicate=Assert.Throws<global::Seamless.Database.PrimaryKeyViolationException>(
            ()=>set.Add(new UnmanagedSetRecord(7,100)));
        Assert.Equal(7,duplicate.Key);
        Assert.True(set.ContainsKey(7));
        Assert.True(set.Contains(record));
        Assert.False(set.Contains(new UnmanagedSetRecord(7,100)));
        Assert.False(set.Remove(new UnmanagedSetRecord(7,100)));
        Assert.True(set.TryGetValue(7,out var found));
        Assert.Equal(record,found);
        Assert.True(set.Remove(7,out var removed));
        Assert.Equal(record,removed);
        Assert.False(set.ContainsKey(7));
    }

    [BenchFact, Benchmark]
    public void ManagedSet_EnumerationDoesNotReturnRemovedOrDuplicateRecords() {
        using var store = Store.Create().CreateSet<int,ManagedSetRecord>();
        using var set = store.Create();
        for(var i = 0;i<32;i++)
            set.Add(new(i,"n"+i));
        for(var i = 0;i<32;i+=2)
            Assert.True(set.Remove(i,out _));
        for(var i = 0;i<32;i+=4)
            Assert.True(set.Add(new(i,"r"+i)));

        var expectedKeys = Enumerable.Range(0,32).Where(static i => (i&1)!=0||(i&3)==0).ToHashSet();
        var actualKeys = new global::System.Collections.Generic.HashSet<int>();
        foreach(var record in set)
            Assert.True(actualKeys.Add(record.Key),$"Duplicate key {record.Key} was returned.");

        var copied = new ManagedSetRecord[expectedKeys.Count];
        set.CopyTo(copied,0);
        var copiedKeys = copied.Select(static record => record.Key).ToHashSet();

        Assert.Equal(expectedKeys.Count,set.Count);
        Assert.Equal(expectedKeys.Count,actualKeys.Count);
        Assert.Equal(expectedKeys.Count,copiedKeys.Count);
        Assert.All(expectedKeys,key => Assert.Contains(key,actualKeys));
        Assert.All(expectedKeys,key => Assert.Contains(key,copiedKeys));
        Assert.True(!actualKeys.Contains(2));
    }

    [BenchFact, Benchmark]
    public void ManagedSet_FunctionalOperations_WithManagedSet_KeepReturnTypesAndValues() {
        using var store = Store.Create().CreateSet<int,ManagedSetRecord>();
        using var otherStore = Store.Create().CreateSet<int,ManagedSetRecord>();
        using var set = store.Create();
        using var other = otherStore.Create();

        var alpha = new ManagedSetRecord(1,"alpha");
        var bravo = new ManagedSetRecord(2,"bravo");
        var differentBravo = new ManagedSetRecord(2,"shadow");
        var charlie = new ManagedSetRecord(3,"charlie");

        set.Add(alpha);
        set.Add(bravo);
        other.Add(differentBravo);
        other.Add(charlie);

        var duplicate=Assert.Throws<global::Seamless.Database.PrimaryKeyViolationException>(()=>set.Union(other));
        Assert.Equal(2,duplicate.Key);

        using var matchingStore = Store.Create().CreateSet<int,ManagedSetRecord>();
        using var matching = matchingStore.Create();
        matching.Add(bravo);
        matching.Add(charlie);
        using var union = set.Union(matching);
        Assert.IsType<Set<int,ManagedSetRecord>>(union);
        Assert.Equal(3,union.Count);
        Assert.True(union.TryGetValue(2,out var foundBravo));
        Assert.Equal(bravo,foundBravo);
        Assert.True(union.TryGetValue(3,out var foundCharlie));
        Assert.Equal(charlie,foundCharlie);

        using var intersect = (Set<int,ManagedSetRecord>)set.Intersect((global::Seamless.Collections.ISet<int,ManagedSetRecord>)other);
        Assert.Single(intersect);
        Assert.True(intersect.TryGetValue(2,out var intersected));
        Assert.Equal(bravo,intersected);

        using var except = set.Except(other);
        Assert.Equal(1L,except.GetLongCount());
        Assert.True(except.TryGetValue(1,out var excepted));
        Assert.Equal(alpha,excepted);

        using var symmetric = set.SymmetricExcept(other);
        Assert.Equal(2,symmetric.Count);
        Assert.True(symmetric.TryGetValue(1,out var symmetricAlpha));
        Assert.Equal(alpha,symmetricAlpha);
        Assert.True(symmetric.TryGetValue(3,out var symmetricCharlie));
        Assert.Equal(charlie,symmetricCharlie);

        Assert.Equal(2,set.Count);
        Assert.Equal(2,other.Count);
    }

    [BenchFact, Benchmark]
    public void ManagedSet_FunctionalOperations_WithManagedHashSet_KeepReturnTypesAndValues() {
        using var store = Store.Create().CreateSet<int,ManagedSetRecord>();
        using var set = store.Create();
        using var keyStore = Store.Create().CreateHashSet<int>();
        using var keys = keyStore.Create();

        set.Add(new ManagedSetRecord(1,"alpha"));
        set.Add(new ManagedSetRecord(2,"bravo"));
        keys.Add(2);
        keys.Add(3);

        using var union = set.Union(keys);
        Assert.IsType<global::Seamless.Collections.Tsavorite.HashSet<int>>(union);
        Assert.Equal(3,union.Count);
        Assert.True(union.Contains(1));
        Assert.True(union.Contains(2));
        Assert.True(union.Contains(3));

        using IHashSet<int> intersect = set.Intersect((IHashSet<int>)keys);
        Assert.Single(intersect);
        Assert.True(intersect.Contains(2));

        using var except = set.Except(keys);
        Assert.Single(except);
        Assert.True(except.Contains(1));

        using var symmetric = set.SymmetricExcept(keys);
        Assert.Equal(2,symmetric.Count);
        Assert.True(symmetric.Contains(1));
        Assert.True(symmetric.Contains(3));
    }

    [BenchFact, Benchmark]
    public void UnmanagedSet_FunctionalOperations_WithUnmanagedSet_KeepReturnTypesAndValues() {
        using var store = Store.Create().CreateSet<int,UnmanagedSetRecord>();
        using var otherStore = Store.Create().CreateSet<int,UnmanagedSetRecord>();
        using var set = store.Create();
        using var other = otherStore.Create();

        var alpha = new UnmanagedSetRecord(1,10);
        var bravo = new UnmanagedSetRecord(2,20);
        var differentBravo = new UnmanagedSetRecord(2,99);
        var charlie = new UnmanagedSetRecord(3,30);

        set.Add(alpha);
        set.Add(bravo);
        other.Add(differentBravo);
        other.Add(charlie);

        var duplicate=Assert.Throws<global::Seamless.Database.PrimaryKeyViolationException>(()=>set.Union(other));
        Assert.Equal(2,duplicate.Key);

        using var matchingStore = Store.Create().CreateSet<int,UnmanagedSetRecord>();
        using var matching = matchingStore.Create();
        matching.Add(bravo);
        matching.Add(charlie);
        using var union = set.Union(matching);
        Assert.IsType<Set<int,UnmanagedSetRecord>>(union);
        Assert.Equal(3,union.Count);
        Assert.True(union.TryGetValue(2,out var foundBravo));
        Assert.Equal(bravo,foundBravo);
        Assert.True(union.TryGetValue(3,out var foundCharlie));
        Assert.Equal(charlie,foundCharlie);

        using var intersect = (Set<int,UnmanagedSetRecord>)set.Intersect((global::Seamless.Collections.ISet<int,UnmanagedSetRecord>)other);
        Assert.Single(intersect);
        Assert.True(intersect.TryGetValue(2,out var intersected));
        Assert.Equal(bravo,intersected);

        using var except = set.Except(other);
        Assert.Single(except);
        Assert.True(except.TryGetValue(1,out var excepted));
        Assert.Equal(alpha,excepted);

        using var symmetric = set.SymmetricExcept(other);
        Assert.Equal(2,symmetric.Count);
        Assert.True(symmetric.TryGetValue(1,out var symmetricAlpha));
        Assert.Equal(alpha,symmetricAlpha);
        Assert.True(symmetric.TryGetValue(3,out var symmetricCharlie));
        Assert.Equal(charlie,symmetricCharlie);
    }

    [BenchFact, Benchmark]
    public void UnmanagedSet_FunctionalOperations_WithUnmanagedHashSet_KeepReturnTypesAndValues() {
        using var store = Store.Create().CreateSet<int,UnmanagedSetRecord>();
        using var set = store.Create();
        using var keyStore = Store.Create().Create<int>(new global::Seamless.Collections.Serializers.Blittable());
        using var keys = keyStore.Create();

        set.Add(new UnmanagedSetRecord(1,10));
        set.Add(new UnmanagedSetRecord(2,20));
        keys.Add(2);
        keys.Add(3);

        using var union = set.Union(keys);
        Assert.IsType<global::Seamless.Collections.Tsavorite.HashSet<int>>(union);
        Assert.Equal(3,union.Count);
        Assert.True(union.Contains(1));
        Assert.True(union.Contains(2));
        Assert.True(union.Contains(3));

        using IHashSet<int> intersect = set.Intersect((IHashSet<int>)keys);
        Assert.Single(intersect);
        Assert.True(intersect.Contains(2));

        using var except = set.Except(keys);
        Assert.Single(except);
        Assert.True(except.Contains(1));

        using var symmetric = set.SymmetricExcept(keys);
        Assert.Equal(2,symmetric.Count);
        Assert.True(symmetric.Contains(1));
        Assert.True(symmetric.Contains(3));
    }

}
