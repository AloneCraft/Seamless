using Seamless.Collections.Iteration;
using Seamless.Collections.Partitioned;
using Seamless.Database;
using Seamless.Execution;
using Seamless.FLinq;
using Seamless.Linq;
namespace WritePath.Shop;
public readonly record struct Order(int Id,int Customer,int Kind,int Amount,long A,long B,long C,long D,long E,long F);
public readonly record struct Customer(int Id,int Region,long Credit,long A,long B,long C,long D,long E,long F);
public readonly record struct Group(int Key,long Total,int Count);
internal static partial class DatabaseGenerator;
public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<int,Order> Orders=>this.Table<int,Order>(static row=>row.Id);
    public Table<int,Customer> Customers=>this.Table<int,Customer>(static row=>row.Id);
}
/// <summary>前の検証(版付き方式)と同じ形の3つ。</summary>
[LinqIntercept(true)]public sealed class Queries{
    public static long Sum(Database.TypedTransaction read)=>read.Orders.Where(static row=>row.Amount>=500).Select(static row=>row.Amount*3L).Sum();
    public static long Join(Database.TypedTransaction read)=>read.Orders.Join(read.Customers,static row=>row.Customer,static row=>row.Id,static(left,right)=>left.Amount*(long)right.Region).Sum();
    public static Group[] Groups(Database.TypedTransaction read)=>read.Orders.GroupBy(static row=>row.Customer).Select(static group=>new Group(group.Key,group.Sum(static row=>(long)row.Amount),group.Count())).ToArray();
}
/// <summary>手書きA。製品と同じ表を、1本のスレッドで、取引の層を通さずに読む。</summary>
internal sealed class Manual:IDisposable{
    private readonly Store store;
    private readonly RowTable<int,Order,KeyValuePair<int,Order>,PairRow<int,Order>,RangeLock> orders;
    private readonly RowTable<int,Customer,KeyValuePair<int,Customer>,PairRow<int,Customer>,RangeLock> customers;
    internal Manual(Order[] orders,Customer[] customers){
        this.store=Store.CreateMemory(new StoreLimits{MemoryBytes=1L<<30});
        this.orders=StoreExtensions.CreateTable<int,Order,KeyValuePair<int,Order>,PairRow<int,Order>,RangeLock>(this.store,"orders",0,PrefetchMode.Auto);
        this.customers=StoreExtensions.CreateTable<int,Customer,KeyValuePair<int,Customer>,PairRow<int,Customer>,RangeLock>(this.store,"customers",0,PrefetchMode.Auto);
        var use=this.orders.Begin(true,true);
        foreach(var row in orders){this.orders.Put(use,row.Id,row);}
        this.orders.End(use);
        var other=this.customers.Begin(true,true);
        foreach(var row in customers){this.customers.Put(other,row.Id,row);}
        this.customers.End(other);
        this.orders.EnsureScanReserve();
        this.customers.EnsureScanReserve();
    }
    private struct SumStep:IStrategy<SumStep,KeyValuePair<int,Order>>{
        internal long Value;
        public static bool Invoke(ref SumStep self,KeyValuePair<int,Order> item){
            if(item.Value.Amount>=500){self.Value+=item.Value.Amount*3L;}
            return true;
        }
    }
    private struct RegionStep:IStrategy<RegionStep,KeyValuePair<int,Customer>>{
        internal System.Collections.Generic.Dictionary<int,int> Regions;
        public static bool Invoke(ref RegionStep self,KeyValuePair<int,Customer> item){
            self.Regions.Add(item.Key,item.Value.Region);
            return true;
        }
    }
    private struct JoinStep:IStrategy<JoinStep,KeyValuePair<int,Order>>{
        internal System.Collections.Generic.Dictionary<int,int> Regions;
        internal long Value;
        public static bool Invoke(ref JoinStep self,KeyValuePair<int,Order> item){
            if(self.Regions.TryGetValue(item.Value.Customer,out var region)){self.Value+=item.Value.Amount*(long)region;}
            return true;
        }
    }
    private struct GroupStep:IStrategy<GroupStep,KeyValuePair<int,Order>>{
        internal System.Collections.Generic.Dictionary<int,(long Total,int Count)> Groups;
        public static bool Invoke(ref GroupStep self,KeyValuePair<int,Order> item){
            ref var group=ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(self.Groups,item.Value.Customer,out _);
            group.Total+=item.Value.Amount;
            group.Count++;
            return true;
        }
    }
    internal long Sum(){
        var step=default(SumStep);
        this.orders.IterateSnapshot(ref step);
        return step.Value;
    }
    /// <summary>同じ合計を、1件ずつの列挙で読む。列挙そのものの費用を分けるため。</summary>
    internal long SumEnumerated(){
        var sum=0L;
        using var rows=this.orders.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            var row=rows.Current.Value;
            if(row.Amount>=500){sum+=row.Amount*3L;}
        }
        return sum;
    }
    internal long Join(){
        var region=new RegionStep{Regions=[]};
        this.customers.IterateSnapshot(ref region);
        var step=new JoinStep{Regions=region.Regions};
        this.orders.IterateSnapshot(ref step);
        return step.Value;
    }
    internal Group[] Groups(){
        var step=new GroupStep{Groups=[]};
        this.orders.IterateSnapshot(ref step);
        return step.Groups.Select(static pair=>new Group(pair.Key,pair.Value.Total,pair.Value.Count)).ToArray();
    }
    public void Dispose(){
        this.orders.Dispose();
        this.customers.Dispose();
        this.store.Dispose();
    }
}
