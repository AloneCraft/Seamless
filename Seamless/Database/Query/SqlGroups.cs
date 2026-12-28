using System.Runtime.ExceptionServices;
using Seamless.Execution;
namespace Seamless.Database.Query;
/// <summary>
/// キーごとの集計。行を並べ替えずに、キーごとに最初の行と集計の途中の値だけを持つ。結果はキーの順に返す。
/// メモリに入るだけのキーを持ったら、それより後に初めて出たキーの行だけを一時ファイルへ書き、並べ替えて集計する。
/// 1つのキーの行は、必ず元の順番で足すので、浮動小数の丸めや桁あふれの起きる所も、全部の行を並べ替えて集計したときと同じになる。
/// </summary>
internal static class SqlGroups{
    /// <summary>集計の途中の値の大きさに上限があり、行を持たずに集計できるか。</summary>
    internal static bool CanRead(IReadOnlyList<AggregateBinding> aggregates)=>aggregates.All(static aggregate=>!aggregate.Distinct&&StateBytes(aggregate)>0);
    /// <summary>集計の途中の値1つに使うメモリの見積もり。決まらなければ0。</summary>
    private static long StateBytes(AggregateBinding aggregate){
        const long fixedBytes=64;
        if(aggregate.Name is "COUNT" or "COUNT_BIG"||aggregate.Type.ClrType.IsValueType){
            return fixedBytes;
        }else if(aggregate.Name is "MIN" or "MAX"&&(aggregate.Type.ClrType==typeof(string)||aggregate.Type.ClrType==typeof(byte[]))&&aggregate.Type.Length>0){
            return fixedBytes+2L*aggregate.Type.Length.Value;
        }else{
            return 0;
        }
    }
    internal static IEnumerable<(object?[] Values,object?[] Keys)> Read(IEnumerable<object?[]> rows,QueryExecution execution,object?[]? outer,
        Func<EvalFrame,object?[]> readKey,SqlType[] keyTypes,IReadOnlyList<AggregateBinding> bindings,Func<EvalFrame,(object?[] Values,object?[] Keys)?> project){
        var aggregates=bindings.ToArray();
        var states=aggregates.Sum(StateBytes);
        var comparer=new SqlRowComparer(types:keyTypes);
        var groups=new Table(keyTypes,comparer);
        var codec=new SqlRowCodec();
        var scope=execution.Scope;
        using var memory=scope.Budget.ReserveMemory(0);
        // 1行目を受け取るまでに、入力の全部を読み終える
        using var rest=SqlBoundedOperators.Sort(execution,AddRows(),row=>readKey(new(row,outer,execution)),comparer).GetEnumerator();
        var spilled=rest.MoveNext();
        using var kept=groups.InOrder().GetEnumerator();
        var more=kept.MoveNext();
        while(spilled){
            var group=new Group(readKey(new(rest.Current,outer,execution)),rest.Current,aggregates.Length);
            for(;more&&comparer.Compare(kept.Current.Key,group.Key)<0;more=kept.MoveNext()){
                if(Finish(kept.Current) is {} value){
                    yield return value;
                }else{
                }
            }
            do{
                group.Add(aggregates,new(rest.Current,outer,execution));
                spilled=rest.MoveNext();
            }while(spilled&&comparer.Compare(group.Key,readKey(new(rest.Current,outer,execution)))==0);
            if(Finish(group) is {} completed){
                yield return completed;
            }else{
            }
        }
        for(;more;more=kept.MoveNext()){
            if(Finish(kept.Current) is {} value){
                yield return value;
            }else{
            }
        }
        // 行をグループへ足し、メモリに入らなかったキーの行だけを、元の順番で返す
        IEnumerable<object?[]> AddRows(){
            var full=false;
            foreach(var row in rows){
                scope.ThrowIfUnavailable();
                var frame=new EvalFrame(row,outer,execution);
                var key=readKey(frame);
                var group=groups.Find(key);
                if(group is null){
                    // 一度入らなくなったら、後のキーは小さくても足さない。1つのキーの行が、両方に分かれるのを防ぐ
                    full=full||!TryReserve(key,row);
                    if(full){
                        yield return row;
                        continue;
                    }else{
                    }
                    group=new(key,row,aggregates.Length);
                    groups.Add(group);
                }else{
                }
                group.Add(aggregates,frame);
            }
        }
        bool TryReserve(object?[] key,object?[] row){
            var size=checked(memory.Bytes+256+32L*(key.Length+row.Length)+4L*(codec.GetEncodedLength(key)+(long)codec.GetEncodedLength(row))+states);
            if(scope.Budget.TemporaryStorageLimitBytes==0){
                memory.Resize(size);
                return true;
            }else{
                return size<=scope.Budget.MemoryLimitBytes/3&&memory.TryResize(size);
            }
        }
        (object?[] Values,object?[] Keys)? Finish(Group group){
            scope.ThrowIfUnavailable();
            return project(new(group.First,outer,execution,group.Finish(aggregates)));
        }
    }
    private sealed class Group(object?[] key,object?[] first,int aggregates){
        internal readonly object?[] Key=key;
        internal readonly object?[] First=first;
        private readonly AggregateValue[] values=new AggregateValue[aggregates];
        /// <summary>このグループの集計で最初に起きた例外。前のキーの結果を返し終えてから投げる。</summary>
        private ExceptionDispatchInfo? error;
        internal void Add(AggregateBinding[] aggregates,EvalFrame frame){
            if(this.error is not null){
                return;
            }else{
            }
            try{
                for(var i=0;i<aggregates.Length;i++){
                    this.values[i].Add(aggregates[i],frame);
                }
            }catch(Exception error) when(error is not (OperationCanceledException or ResourceLimitException)){
                this.error=ExceptionDispatchInfo.Capture(error);
            }
        }
        internal object?[] Finish(AggregateBinding[] aggregates){
            this.error?.Throw();
            var finished=new object?[aggregates.Length];
            for(var i=0;i<finished.Length;i++){
                finished[i]=this.values[i].Finish(aggregates[i]);
            }
            return finished;
        }
    }
    /// <summary>
    /// キーからグループを探す。まず、同じ型の同じ値かどうかで探す。照合順序などのために、違う値が同じキーになることがあるときだけ、
    /// 見つからなかったキーを、大小の比べ方を使う木でも探す。
    /// </summary>
    private sealed class Table{
        private readonly SqlType[] types;
        private readonly SqlRowComparer comparer;
        private readonly global::System.Collections.Generic.Dictionary<object?[],Group> same=new(new SameValues());
        /// <summary>null の間は、違う値が同じキーになることがない。</summary>
        private global::System.Collections.Generic.SortedDictionary<object?[],Group>? ordered;
        internal Table(SqlType[] types,SqlRowComparer comparer){
            this.types=types;
            this.comparer=comparer;
            if(!types.All(static type=>HasOneForm(type.ClrType))){
                this.ordered=new(comparer);
            }else{
            }
        }
        /// <summary>比べて等しい値は、必ず <see cref="object.Equals(object)"/> でも等しい型か。</summary>
        private static bool HasOneForm(Type type)=>type==typeof(int)||type==typeof(long)||type==typeof(short)||type==typeof(byte)||type==typeof(bool)
            ||type==typeof(decimal)||type==typeof(double)||type==typeof(float)||type==typeof(Guid)
            ||type==typeof(DateTime)||type==typeof(DateOnly)||type==typeof(TimeOnly)||type==typeof(TimeSpan)||type==typeof(DateTimeOffset);
        internal Group? Find(object?[] key){
            if(this.same.TryGetValue(key,out var group)){
                return group;
            }else{
            }
            if(this.ordered is null){
                if(this.HasDeclaredTypes(key)){
                    return null;
                }else{
                }
                this.ordered=new(this.comparer);
                foreach(var known in this.same.Values){
                    this.ordered.Add(known.Key,known);
                }
            }else{
            }
            this.ordered.TryGetValue(key,out group);
            return group;
        }
        /// <summary>列の型と違う型の値は、型が違っても等しいことがある。</summary>
        private bool HasDeclaredTypes(object?[] key){
            for(var i=0;i<key.Length;i++){
                if(key[i] is {} value&&value.GetType()!=this.types[i].ClrType){
                    return false;
                }else{
                }
            }
            return true;
        }
        internal void Add(Group group){
            this.same.Add(group.Key,group);
            this.ordered?.Add(group.Key,group);
        }
        internal IEnumerable<Group> InOrder(){
            if(this.ordered is null){
                var groups=this.same.Values.ToArray();
                Array.Sort(groups,(left,right)=>this.comparer.Compare(left.Key,right.Key));
                return groups;
            }else{
                return this.ordered.Values;
            }
        }
    }
    /// <summary>どの列も同じ型の同じ値か。</summary>
    private sealed class SameValues:IEqualityComparer<object?[]>{
        public bool Equals(object?[]? left,object?[]? right){
            for(var i=0;i<left!.Length;i++){
                if(!object.Equals(left[i],right![i])){
                    return false;
                }else{
                }
            }
            return true;
        }
        public int GetHashCode(object?[] key){
            var hash=0;
            foreach(var value in key){
                hash=HashCode.Combine(hash,value);
            }
            return hash;
        }
    }
}
