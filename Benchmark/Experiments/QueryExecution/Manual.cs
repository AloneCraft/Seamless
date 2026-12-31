using System.Runtime.InteropServices;
using Seamless.Collections.Iteration;
using Seamless.Transactions.Collections;
namespace QueryExecution;
/// <summary>1行ごとの処理。Local は、1人分の途中の結果。</summary>
internal interface IStep<TLocal,TRow>{
    static abstract TLocal Create();
    static abstract void Add(TLocal local,in TRow row);
    static abstract void Merge(TLocal to,TLocal from);
}
internal struct Scan<TStep,TLocal,TRow>:IParallelStrategy<Scan<TStep,TLocal,TRow>,TRow> where TStep:struct,IStep<TLocal,TRow> where TLocal:class{
    internal TLocal Local;
    public static bool Invoke(ref Scan<TStep,TLocal,TRow> self,TRow row){
        TStep.Add(self.Local,in row);
        return true;
    }
    public static Scan<TStep,TLocal,TRow> CreatePartial(in Scan<TStep,TLocal,TRow> seed)=>new(){Local=TStep.Create()};
    public static void Merge(ref Scan<TStep,TLocal,TRow> result,in Scan<TStep,TLocal,TRow> partial)=>TStep.Merge(result.Local,partial.Local);
    internal static TLocal Run(TransactionRows<int,TRow> rows,bool parallel){
        var scan=new Scan<TStep,TLocal,TRow>{Local=TStep.Create()};
        if(parallel){
            rows.IterateParallel(ref scan);
        }else{
            rows.Iterate(ref scan);
        }
        return scan.Local;
    }
}
internal sealed class Total{internal long Value;}
internal struct SumStep:IStep<Total,Order>{
    public static Total Create()=>new();
    public static void Add(Total local,in Order row){
        if(row.Amount>=500){local.Value+=row.Amount*3L;}
    }
    public static void Merge(Total to,Total from)=>to.Value+=from.Value;
}
internal struct ArrayStep:IStep<List<Named>,Order>{
    public static List<Named> Create()=>[];
    public static void Add(List<Named> local,in Order row){
        if(row.Amount>=500){local.Add(new(row.Id,row.Customer,row.Amount));}
    }
    public static void Merge(List<Named> to,List<Named> from)=>to.AddRange(from);
}
/// <summary>相手の行は、使う1列だけを覚える。</summary>
internal struct RegionStep:IStep<Dictionary<int,int>,Customer>{
    public static Dictionary<int,int> Create()=>[];
    public static void Add(Dictionary<int,int> local,in Customer row)=>local.Add(row.Id,row.Region);
    public static void Merge(Dictionary<int,int> to,Dictionary<int,int> from){
        foreach(var (key,value) in from){to.Add(key,value);}
    }
}
internal sealed class Joined(Dictionary<int,int>? regions){
    internal readonly Dictionary<int,int> Regions=regions!;
    internal long Value;
}
/// <summary>大きい側を内側にしたまま、客ごとに金額の列だけを覚える。</summary>
internal sealed class Amounts{
    internal readonly Dictionary<int,int> Last=[];
    internal readonly List<(int Amount,int Previous)> Rows=[];
}
internal struct AmountStep:IStep<Amounts,Order>{
    public static Amounts Create()=>new();
    public static void Add(Amounts local,in Order row){
        ref var last=ref CollectionsMarshal.GetValueRefOrAddDefault(local.Last,row.Customer,out _);
        local.Rows.Add((row.Amount,last));
        last=local.Rows.Count;
    }
    public static void Merge(Amounts to,Amounts from)=>throw new NotSupportedException();
}
/// <summary>客ごとの合計と件数。</summary>
internal struct GroupStep:IStep<Dictionary<int,(long Total,int Count)>,Order>{
    public static Dictionary<int,(long,int)> Create()=>[];
    public static void Add(Dictionary<int,(long Total,int Count)> local,in Order row){
        ref var group=ref CollectionsMarshal.GetValueRefOrAddDefault(local,row.Customer,out _);
        group.Total+=row.Amount;
        group.Count++;
    }
    public static void Merge(Dictionary<int,(long Total,int Count)> to,Dictionary<int,(long Total,int Count)> from){
        foreach(var (key,value) in from){
            ref var group=ref CollectionsMarshal.GetValueRefOrAddDefault(to,key,out _);
            group.Total+=value.Total;
            group.Count+=value.Count;
        }
    }
}
/// <summary>小さい順の100行だけを残す。</summary>
internal sealed class Smallest{
    internal readonly PriorityQueue<Order,(int,int)> Rows=new(Comparer<(int,int)>.Create(static(a,b)=>b.CompareTo(a)));
    internal (int,int) Worst=(int.MaxValue,int.MaxValue);
    internal void Add(in Order row){
        var key=(row.Amount,row.Id);
        if(this.Rows.Count<100){
            this.Rows.Enqueue(row,key);
        }else if(key.CompareTo(this.Worst)<0){
            this.Rows.EnqueueDequeue(row,key);
        }else{
            return;
        }
        if(this.Rows.Count==100){
            this.Rows.TryPeek(out _,out this.Worst);
        }else{
        }
    }
}
internal struct FirstStep:IStep<Smallest,Order>{
    public static Smallest Create()=>new();
    public static void Add(Smallest local,in Order row)=>local.Add(in row);
    public static void Merge(Smallest to,Smallest from){
        foreach(var (row,_) in from.Rows.UnorderedItems){to.Add(in row);}
    }
}
internal struct DistinctStep:IStep<HashSet<int>,Order>{
    public static HashSet<int> Create()=>[];
    public static void Add(HashSet<int> local,in Order row)=>local.Add(row.Customer);
    public static void Merge(HashSet<int> to,HashSet<int> from)=>to.UnionWith(from);
}
/// <summary>人間が手で書いた物。A は1本のまま無駄だけを省き、B は手順も変えて並列に動かす。</summary>
internal static class Manual{
    private struct JoinStep:IParallelStrategy<JoinStep,Order>{
        internal Dictionary<int,int> Regions;
        internal int Least;
        internal long Value;
        public static bool Invoke(ref JoinStep self,Order row){
            if(row.Amount>=self.Least&&self.Regions.TryGetValue(row.Customer,out var region)){
                self.Value+=row.Amount*(long)region;
            }else{
            }
            return true;
        }
        public static JoinStep CreatePartial(in JoinStep seed)=>new(){Regions=seed.Regions,Least=seed.Least};
        public static void Merge(ref JoinStep result,in JoinStep partial)=>result.Value+=partial.Value;
    }
    private struct ReverseStep:IStrategy<ReverseStep,Customer>{
        internal Amounts Orders;
        internal long Value;
        public static bool Invoke(ref ReverseStep self,Customer row){
            if(self.Orders.Last.TryGetValue(row.Id,out var at)){
                for(;at!=0;at=self.Orders.Rows[at-1].Previous){self.Value+=row.Region*(long)self.Orders.Rows[at-1].Amount;}
            }else{
            }
            return true;
        }
    }
    private static TransactionRows<int,Order> Orders(Database.TypedTransaction read)=>((TransactionCollection<int,Order>)read.Orders).Rows;
    private static TransactionRows<int,Customer> Customers(Database.TypedTransaction read)=>((TransactionCollection<int,Customer>)read.Customers).Rows;
    private static object Join(Database.TypedTransaction read,int least,bool parallel){
        var step=new JoinStep{Regions=Scan<RegionStep,Dictionary<int,int>,Customer>.Run(Customers(read),parallel),Least=least};
        if(parallel){
            Orders(read).IterateParallel(ref step);
        }else{
            Orders(read).Iterate(ref step);
        }
        return step.Value;
    }
    internal static object Run(string query,Database.TypedTransaction read,bool parallel){
        switch(query){
            case "sum":
                return Scan<SumStep,Total,Order>.Run(Orders(read),parallel).Value;
            case "array":
                return Scan<ArrayStep,List<Named>,Order>.Run(Orders(read),parallel).ToArray();
            case "join":
                return Join(read,int.MinValue,parallel);
            case "view":
                return Join(read,500,parallel);
            case "lookup":
                if(parallel){
                    // 小さい側を覚える形へ、内側と外側を入れ替える
                    return Join(read,int.MinValue,parallel);
                }else{
                }
                var step=new ReverseStep{Orders=Scan<AmountStep,Amounts,Order>.Run(Orders(read),false)};
                Customers(read).Iterate(ref step);
                return step.Value;
            case "groups":
                var groups=Scan<GroupStep,Dictionary<int,(long Total,int Count)>,Order>.Run(Orders(read),parallel);
                var result=new Group[groups.Count];
                var at=0;
                foreach(var (key,value) in groups){result[at++]=new(key,value.Total,value.Count);}
                return result;
            case "first":
                var rows=Scan<FirstStep,Smallest,Order>.Run(Orders(read),parallel).Rows;
                var first=new Order[rows.Count];
                for(var i=first.Length-1;i>=0;i--){first[i]=rows.Dequeue();}
                return first;
            case "distinct":
                return Scan<DistinctStep,HashSet<int>,Order>.Run(Orders(read),parallel).Count;
            default:
                throw new ArgumentException(query);
        }
    }
}
