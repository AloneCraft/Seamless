#nullable enable
using System.Diagnostics;
using Seamless.Collections.Persisted;
using Seamless.Execution;
using Seamless.Linq;
using Storage=Seamless.Execution.Store;

internal sealed class GroupRun<TKey>:IDisposable{
    private readonly string method;
    private readonly IComparer<TKey> order;
    private readonly Func<TKey,TKey> canonical;
    private readonly Measurements probe;
    public ExecutionScope Scope{get;}
    public double IngestMs{get;private set;}
    public double SortMs{get;private set;}
    public double RangeMs{get;private set;}
    public long DiskPeak=>Scope.Budget.PeakTemporaryStorageBytes;

    public GroupRun(string method,long budget,IComparer<TKey> order,Func<TKey,TKey> canonical,Measurements probe){
        this.method=method;
        this.order=order;
        this.canonical=canonical;
        this.probe=probe;
        Scope=new(new ExecutionOptions{MemoryLimitBytes=budget,TemporaryStorageLimitBytes=4L<<30,TemporaryDirectory=probe.Directory});
    }

    public IEnumerable<IGrouping<TKey,string>> Build(IEnumerable<int> source,Func<int,TKey> key,Func<int,string> element,
        bool setOrder=false,IEqualityComparer<TKey>? equality=null){
        if(method=="scoped"){
            var grouping=Scope.Query(source).GroupBy(key,element,equality);
            return setOrder?NullLast(grouping):grouping;
        }
        var sequence=method switch{
            "memory"=>Memory(source,key,element,new KeyEquality(equality??EqualityComparer<TKey>.Default)),
            "sets"=>Sets(source,key,element,Scope.CreateWorkStore()),
            _=>Ranges(source,key,element,Scope.CreateWorkStore())
        };
        return setOrder?NullLast(sequence):sequence;
    }

    private static IEnumerable<IGrouping<TKey,string>> NullLast(IEnumerable<IGrouping<TKey,string>> source){
        IGrouping<TKey,string>? missing=null;
        foreach(var group in source){
            if(group.Key is null){missing=group;}else{yield return group;}
        }
        if(missing is not null){yield return missing;}
    }

    private IEnumerable<IGrouping<TKey,string>> Memory(IEnumerable<int> source,Func<int,TKey> key,Func<int,string> element,KeyEquality equality){
        var start=Stopwatch.GetTimestamp();
        var groups=new System.Collections.Generic.Dictionary<ValueTuple<TKey>,(TKey Key,List<string> Items)>(equality);
        foreach(var item in source){
            var groupKey=key(item);
            var wrapped=ValueTuple.Create(groupKey);
            if(!groups.TryGetValue(wrapped,out var group)){
                group=(groupKey,[]);
                groups.Add(wrapped,group);
            }
            group.Items.Add(element(item));
        }
        IngestMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        foreach(var group in groups.Values){
            yield return new GroupStorageCases.Group<TKey,string>(group.Key,()=>group.Items);
        }
    }

    private IEnumerable<IGrouping<TKey,string>> Sets(IEnumerable<int> source,Func<int,TKey> key,Func<int,string> element,Storage store){
        var start=Stopwatch.GetTimestamp();
        using var index=store.CreatePersistedDictionary<ValueTuple<TKey>,long>("group-index");
        var keys=store.CreatePersistedRandomAccessList<TKey>("first-keys");
        var open=new System.Collections.Generic.Dictionary<long,Set<(long,string)>>();
        var fifo=new Queue<long>();
        long ordinal=0;
        string PathFor(long group)=>Path.Combine(store.DirectoryPath!,$"group-{group}.dat");
        try{
            foreach(var item in source){
                var groupKey=key(item);
                var value=element(item);
                var wrapped=ValueTuple.Create(canonical(groupKey));
                if(!index.TryGetValue(wrapped,out var position)){
                    position=keys.Count;
                    keys.Add(groupKey);
                    index.Add(wrapped,position);
                }
                if(!open.TryGetValue(position,out var group)){
                    if(open.Count==32){
                        var oldest=fifo.Dequeue();
                        open[oldest].Dispose();
                        open.Remove(oldest);
                    }
                    group=new(PathFor(position),1,1);
                    open.Add(position,group);
                    fifo.Enqueue(position);
                    if(ordinal<32||open.Count>probe.ObservedSets){
                        probe.ObservedSets=open.Count;
                        probe.ObserveHandles();
                    }
                }
                group.Add((ordinal++,value));
            }
        }finally{
            foreach(var group in open.Values){group.Dispose();}
        }
        IngestMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        for(long i=0;i<keys.Count;i++){
            var groupPath=PathFor(i);
            yield return new GroupStorageCases.Group<TKey,string>(keys[i],()=>Read(groupPath));
        }
        static IEnumerable<string> Read(string path){
            using var group=new Set<(long,string)>(path,1,1);
            foreach(var row in group){yield return row.Item2;}
        }
    }

    private IEnumerable<IGrouping<TKey,string>> Ranges(IEnumerable<int> source,Func<int,TKey> key,Func<int,string> element,Storage store){
        bool hash=method.StartsWith("hash",StringComparison.Ordinal);
        bool sortKeys=method.StartsWith("keys",StringComparison.Ordinal);
        bool packed=method.EndsWith("packed",StringComparison.Ordinal);
        if(!hash&&!sortKeys&&!packed&&method!="ranges"){throw new ArgumentOutOfRangeException(nameof(method));}
        var start=Stopwatch.GetTimestamp();
        var rows=store.CreatePersistedSortedList<(TKey Key,long Ordinal,string Value)>("rows",
            Comparer<(TKey Key,long Ordinal,string Value)>.Create((a,b)=>order.Compare(a.Key,b.Key)),"group-key");
        using var seen=hash?store.CreatePersistedSet<ValueTuple<TKey>>("seen"):null;
        var firstKeys=hash?store.CreatePersistedRandomAccessList<TKey>("first-keys"):null;
        using var keys=sortKeys?store.CreatePersistedSortedSet<TKey>("all-keys",order,"group-key"):null;
        long ordinal=0;
        foreach(var item in source){
            var groupKey=key(item);
            var value=element(item);
            rows.Add((groupKey,ordinal++,value));
            keys?.Add(groupKey);
            if(seen is not null){
                var wrapped=ValueTuple.Create(canonical(groupKey));
                if(!seen.Contains(wrapped)){
                    seen.Add(wrapped);
                    firstKeys!.Add(groupKey);
                }
            }
        }
        IngestMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start=Stopwatch.GetTimestamp();
        rows.CompleteAdding();
        keys?.CompleteAdding();
        SortMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start=Stopwatch.GetTimestamp();
        var copied=packed?store.CreatePersistedRandomAccessList<string>("packed"):null;
        using var byKey=hash?store.CreatePersistedDictionary<ValueTuple<TKey>,(long Start,long Count)>("ranges-by-key"):null;
        using var byFirst=hash?null:store.CreatePersistedSortedList<(long First,TKey Key,long Start,long Count)>("ranges",
            Comparer<(long First,TKey Key,long Start,long Count)>.Create((a,b)=>a.First.CompareTo(b.First)),"first-position");
        using var keyCursor=keys?.GetEnumerator();
        using(var cursor=rows.GetEnumerator()){
            long position=0;
            var more=cursor.MoveNext();
            while(more){
                var row=cursor.Current;
                if(keyCursor is not null&&(!keyCursor.MoveNext()||order.Compare(row.Key,keyCursor.Current)!=0)){
                    throw new InvalidDataException("Independent sorted keys differ from sorted rows.");
                }
                var first=row;
                long offset=position;
                do{
                    copied?.Add(row.Value);
                    position++;
                    more=cursor.MoveNext();
                    if(more){row=cursor.Current;}
                }while(more&&order.Compare(first.Key,row.Key)==0);
                if(byKey is not null){byKey.Add(ValueTuple.Create(canonical(first.Key)),(offset,position-offset));}
                else{byFirst!.Add((first.Ordinal,first.Key,offset,position-offset));}
            }
        }
        if(keyCursor?.MoveNext()==true){throw new InvalidDataException("Unused sorted key.");}
        byFirst?.CompleteAdding();
        RangeMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if(copied is not null){rows.Dispose();}
        if(byKey is not null){
            foreach(var groupKey in firstKeys!){
                var range=byKey[ValueTuple.Create(canonical(groupKey))];
                yield return Group(groupKey,range.Start,range.Count);
            }
        }else{
            foreach(var range in byFirst!){yield return Group(range.Key,range.Start,range.Count);}
        }
        IGrouping<TKey,string> Group(TKey groupKey,long offset,long count)=>
            new GroupStorageCases.Group<TKey,string>(groupKey,()=>Slice(offset,count));
        IEnumerable<string> Slice(long offset,long count){
            for(long i=offset;i<offset+count;i++){yield return copied is null?rows[i].Value:copied[i];}
        }
    }

    public void Dispose()=>Scope.Dispose();

    private sealed class KeyEquality(IEqualityComparer<TKey> equality):IEqualityComparer<ValueTuple<TKey>>{
        public bool Equals(ValueTuple<TKey> a,ValueTuple<TKey> b)=>equality.Equals(a.Item1,b.Item1);
        public int GetHashCode(ValueTuple<TKey> key)=>key.Item1 is null?0:equality.GetHashCode(key.Item1);
    }
}
