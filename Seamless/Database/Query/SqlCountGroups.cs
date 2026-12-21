using Seamless.Collections.Persisted;

namespace Seamless.Database.Query;

internal static class SqlCountGroups{
    private sealed class Group(object?[] first){
        internal readonly object?[] First=first;
        internal long Count=1;
    }

    internal static IEnumerable<(object?[],object?[])> Read(IEnumerable<object?[]> rows,QueryExecution execution,
        object?[]? outer,Func<EvalFrame,object?[]> readKey,SqlRowComparer comparer,IReadOnlyList<AggregateBinding> aggregates,
        Func<EvalFrame,(object?[],object?[])?> project){
        var groups=new global::System.Collections.Generic.SortedDictionary<object?[],Group>(comparer);
        var scope=execution.Scope;
        using var memory=scope.Budget.ReserveMemory(0);
        ScopedStoredSequence<object?[]>? partials=null;
        var codec=new SqlRowCodec();
        var keySize=0;
        try{
            foreach(var row in rows){
                scope.ThrowIfUnavailable();
                var key=readKey(new(row,outer,execution));
                if(groups.TryGetValue(key,out var existing)){
                    existing.Count=checked(existing.Count+1);
                    continue;
                }
                var bytes=checked(128L+32L*(key.Length+row.Length)+4L*(codec.GetEncodedLength(key)+(long)codec.GetEncodedLength(row)));
                var retention=scope.Budget.TemporaryStorageLimitBytes==0?scope.Budget.MemoryLimitBytes:scope.Budget.MemoryLimitBytes/3;
                var total=checked(memory.Bytes+bytes);
                if(total>retention||!memory.TryResize(total)){
                    if(scope.Budget.TemporaryStorageLimitBytes==0){memory.Resize(total);}
                    else{
                        keySize=key.Length;
                        Flush();
                        if(bytes>retention||!memory.TryResize(bytes)){
                            Append(key,new(row));
                            continue;
                        }
                    }
                }
                groups.Add(key,new(row));
            }
            if(partials is null){
                foreach(var group in groups.Values){
                    if(Project(group.First,group.Count) is{} value){yield return value;}
                }
                yield break;
            }
            Flush();
            partials.Seal();
            object?[]? previous=null;
            object?[]? first=null;
            long count=0;
            foreach(var partial in SqlBoundedOperators.Sort(execution,partials,Key,comparer)){
                var key=Key(partial);
                if(previous is null||comparer.Compare(previous,key)!=0){
                    if(first is not null&&Project(first,count) is{} value){yield return value;}
                    previous=key;
                    first=partial.AsSpan(keySize+1).ToArray();
                    count=0;
                }
                count=checked(count+(long)partial[keySize]!);
            }
            if(first is not null&&Project(first,count) is{} last){yield return last;}
        }finally{partials?.Dispose();}

        object?[] Key(object?[] partial)=>partial.AsSpan(0,keySize).ToArray();
        (object?[],object?[])? Project(object?[] first,long count){
            var values=new object?[aggregates.Count];
            for(var index=0;index<values.Length;index++){
                values[index]=aggregates[index].Name=="COUNT"?(object)checked((int)count):count;
            }
            return project(new(first,outer,execution,values));
        }
        void Flush(){
            partials??=new(scope);
            foreach(var pair in groups){Append(pair.Key,pair.Value);}
            groups.Clear();
            memory.Resize(0);
        }
        void Append(object?[] key,Group group){
            var record=new object?[checked(key.Length+1+group.First.Length)];
            Array.Copy(key,record,key.Length);
            record[key.Length]=group.Count;
            Array.Copy(group.First,0,record,key.Length+1,group.First.Length);
            partials!.Append(record);
        }
    }
    private readonly record struct IntegerGroupKey(int? Value);
    internal static IEnumerable<(object?[],object?[])> ReadDirectHash(int keyPosition,IEnumerable<object?[]> rows,QueryExecution execution,
        object?[]? outer,SqlRowComparer comparer,IReadOnlyList<AggregateBinding> aggregates,
        Func<EvalFrame,(object?[],object?[])?> project){
        var groups=new global::System.Collections.Generic.Dictionary<IntegerGroupKey,Group>();
        var scope=execution.Scope;
        using var memory=scope.Budget.ReserveMemory(0);
        ScopedStoredSequence<object?[]>? partials=null;
        var codec=new SqlRowCodec();
        var keySize=0;
        try{
            foreach(var row in rows){
                scope.ThrowIfUnavailable();
                var candidate=new IntegerGroupKey((int?)row[keyPosition]);
                if(groups.TryGetValue(candidate,out var existing)){
                    existing!.Count=checked(existing.Count+1);
                    continue;
                }
                object?[] key=[row[keyPosition]];
                var bytes=checked(128L+32L*(key.Length+row.Length)+4L*(codec.GetEncodedLength(key)+(long)codec.GetEncodedLength(row)));
                var retention=scope.Budget.TemporaryStorageLimitBytes==0?scope.Budget.MemoryLimitBytes:scope.Budget.MemoryLimitBytes/3;
                var total=checked(memory.Bytes+bytes);
                if(total>retention||!memory.TryResize(total)){
                    if(scope.Budget.TemporaryStorageLimitBytes==0){memory.Resize(total);}
                    else{
                        keySize=key.Length;
                        Flush();
                        if(bytes>retention||!memory.TryResize(bytes)){
                            Append(key,new(row));
                            continue;
                        }
                    }
                }
                groups.Add(candidate,new(row));
            }
            if(partials is null){
                foreach(var pair in groups){
                    if(Project(pair.Value.First,pair.Value.Count) is{} value){yield return value;}
                }
                yield break;
            }
            Flush();
            partials.Seal();
            object?[]? previous=null;
            object?[]? first=null;
            long count=0;
            foreach(var partial in SqlBoundedOperators.Sort(execution,partials,Key,comparer)){
                var key=Key(partial);
                if(previous is null||comparer.Compare(previous,key)!=0){
                    if(first is not null&&Project(first,count) is{} value){yield return value;}
                    previous=key;
                    first=partial.AsSpan(keySize+1).ToArray();
                    count=0;
                }
                count=checked(count+(long)partial[keySize]!);
            }
            if(first is not null&&Project(first,count) is{} last){yield return last;}
        }finally{partials?.Dispose();}

        object?[] Key(object?[] partial)=>partial.AsSpan(0,keySize).ToArray();
        (object?[],object?[])? Project(object?[] first,long count){
            var values=new object?[aggregates.Count];
            for(var index=0;index<values.Length;index++){
                values[index]=aggregates[index].Name=="COUNT"?(object)checked((int)count):count;
            }
            return project(new(first,outer,execution,values));
        }
        void Flush(){
            partials??=new(scope);
            foreach(var pair in groups){Append([pair.Value.First[keyPosition]],pair.Value);}
            groups.Clear();
            memory.Resize(0);
        }
        void Append(object?[] key,Group group){
            var record=new object?[checked(key.Length+1+group.First.Length)];
            Array.Copy(key,record,key.Length);
            record[key.Length]=group.Count;
            Array.Copy(group.First,0,record,key.Length+1,group.First.Length);
            partials!.Append(record);
        }
    }
}
