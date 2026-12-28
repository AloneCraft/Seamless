using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
[PartitionedContainer(ContainerLockKind.Database)]public sealed partial class DatabaseLockedShop{
    public interface ITables{
        Dictionary<int,long> Stock{get;}
        Set<int,Order> Orders{get;}
        HashSet<string> Names{get;}
    }
}
[PartitionedContainer]public sealed partial class TableLockedShop{
    public interface ITables{
        Dictionary<int,long> Stock{get;}
        [TableLock(TableLockKind.Table)]Set<int,Order> Orders{get;}
        HashSet<string> Names{get;}
    }
}
[PartitionedContainer]public sealed partial class RangeLockedShop{
    public interface ITables{
        [TableLock(TableLockKind.Range)]Dictionary<int,long> Stock{get;}
        [TableLock(TableLockKind.Table)]Set<int,Order> Orders{get;}
        [TableLock(TableLockKind.Range)]HashSet<string> Names{get;}
    }
}
[PartitionedContainer(ContainerLockKind.SingleUser)]public sealed partial class SingleUserShop{
    public interface ITables{
        Dictionary<int,long> Stock{get;}
        Set<int,Order> Orders{get;}
    }
}
public readonly record struct Order(int Id,int Item,long Amount):global::Seamless.Collections.IRecord<int>{
    public int Key{get=>this.Id;init=>this.Id=value;}
}
/// <summary>生成したコンテナー。複数の表を1つの使用区間で使っても、全部が同じ時点に見えることを確かめる。</summary>
public class PartitionedContainer{
    private const int Threads=6;
    private const int Items=2000;
    private const long Start=1000;
    private const long Large=1L<<28;
    private const long Small=1L<<20;
    private static CommonStore Create(long memory)=>CommonStore.CreateTemporary(new(){MemoryBytes=memory,DiskBytes=1L<<30});
    /// <summary>在庫を減らして注文に足す。在庫と注文の合計は、どの時点で読んでも変わらない。</summary>
    [Theory,InlineData(Large),InlineData(Small)]public void DatabaseLockKeepsTablesTogether(long memory){
        using var store=Create(memory);
        using var shop=new DatabaseLockedShop(store);
        using(var use=shop.BeginWrite(DatabaseLockedShop.Tables.Stock)){
            for(var i=0;i<Items;i++){
                use.Stock.Add(i,Start);
            }
        }
        Run(thread=>{
            var random=new Random(thread);
            for(var turn=0;turn<600;turn++){
                if(thread%2==0){
                    using var use=shop.BeginWrite(DatabaseLockedShop.Tables.Stock|DatabaseLockedShop.Tables.Orders,DatabaseLockedShop.Tables.Names);
                    for(var n=0;n<20;n++){
                        var item=random.Next(Items);
                        use.Stock[item]-=1;
                        use.Orders.Add(new((turn*20+n)*Threads+thread,item,1));
                    }
                    Assert.Empty(use.Names);
                }else{
                    using var use=shop.BeginRead(DatabaseLockedShop.Tables.Orders|DatabaseLockedShop.Tables.Stock);
                    if(turn%30==0){
                        Assert.Equal(Items*Start,Sum(use.Stock)+Sum(use.Orders));
                    }else{
                        Assert.True(use.Stock.ContainsKey(random.Next(Items)));
                    }
                }
            }
        });
        Assert.Equal(Threads/2*600*20,shop.Orders.ReadSnapshot().Count());
        Assert.Equal(memory==Small,store.Budget.TemporaryStorageBytes>0);
        Assert.True(store.Budget.PeakMemoryBytes<=memory);
    }
    /// <summary>表ごとの錠を、宣言と逆の順に選んでも、待ち合って止まらない。</summary>
    [Fact]public void TableLocksAreTakenInOneOrder(){
        using var store=Create(Large);
        using var shop=new TableLockedShop(store);
        using(var use=shop.BeginWrite(TableLockedShop.Tables.Stock)){
            for(var i=0;i<Items;i++){
                use.Stock.Add(i,Start);
            }
        }
        Run(thread=>{
            var random=new Random(thread);
            for(var turn=0;turn<600;turn++){
                switch((thread+turn)%4){
                    case 0:
                        using(var use=shop.BeginWrite(TableLockedShop.Tables.Orders|TableLockedShop.Tables.Stock)){
                            for(var n=0;n<20;n++){
                                var item=random.Next(Items);
                                use.Stock[item]-=1;
                                use.Orders.Add(new((turn*20+n)*Threads+thread,item,1));
                            }
                        }
                        break;
                    case 1:
                        // 前の表を読みながら、後の表を変える。逆の組み合わせも混ぜる
                        using(var use=shop.BeginWrite(TableLockedShop.Tables.Names,TableLockedShop.Tables.Stock)){
                            use.Names.Add("name"+use.Stock.Count+turn);
                        }
                        break;
                    case 2:
                        using(var use=shop.BeginWrite(TableLockedShop.Tables.Stock,TableLockedShop.Tables.Names)){
                            use.Stock[random.Next(Items)]+=use.Names.Count*0;
                        }
                        break;
                    default:
                        using(var use=shop.BeginRead(TableLockedShop.Tables.Stock|TableLockedShop.Tables.Orders)){
                            if(turn%10==0){
                                Assert.Equal(Items*Start,Sum(use.Stock)+Sum(use.Orders));
                            }else{
                                Assert.True(use.Stock.ContainsKey(random.Next(Items)));
                            }
                        }
                        break;
                }
            }
        });
    }
    /// <summary>範囲の錠の表と表の錠の表を、どの順に選び、どの始め方を混ぜても、止まらず、全体を押さえた変更は1つのまとまりに見える。</summary>
    [Theory,InlineData(Large),InlineData(Small*2)]public void RangeLocksMixWithTableLocks(long memory){
        using var store=Create(memory);
        using var shop=new RangeLockedShop(store);
        using(var use=shop.BeginExclusive(RangeLockedShop.Tables.Stock)){
            for(var i=0;i<Items;i++){
                use.Stock.Add(i,Start);
            }
        }
        Run(thread=>{
            var random=new Random(thread);
            for(var turn=0;turn<600;turn++){
                switch((thread+turn)%4){
                    case 0:
                        using(var use=shop.BeginExclusive(RangeLockedShop.Tables.Orders|RangeLockedShop.Tables.Stock,RangeLockedShop.Tables.Names)){
                            for(var n=0;n<20;n++){
                                var item=random.Next(Items);
                                use.Stock[item]-=1;
                                use.Orders.Add(new((turn*20+n)*Threads+thread,item,1));
                            }
                        }
                        break;
                    case 1:
                        using(var use=shop.BeginWrite(RangeLockedShop.Tables.Names,RangeLockedShop.Tables.Stock)){
                            for(var n=0;n<20;n++){
                                Assert.True(use.Names.Add("name"+thread+"-"+turn+"-"+n));
                                Assert.True(use.Stock.ContainsKey(random.Next(Items)));
                            }
                            if(turn%50==0){
                                Assert.True(use.Names.Count>=20);
                            }else{
                            }
                        }
                        break;
                    case 2:
                        // 自分の番号の行だけを足して消す。在庫と注文の合計には関わらない
                        using(var use=shop.BeginWrite(RangeLockedShop.Tables.Stock)){
                            use.Stock[-1-thread]=0;
                            Assert.True(use.Stock.Remove(-1-thread));
                        }
                        break;
                    default:
                        // 注文の表の錠を持つ間は、両方を変える人は入れない
                        using(var use=shop.BeginRead(RangeLockedShop.Tables.Stock|RangeLockedShop.Tables.Orders)){
                            if(turn%10==0){
                                Assert.Equal(Items*Start,Sum(use.Stock)+Sum(use.Orders));
                            }else{
                                Assert.True(use.Stock.ContainsKey(random.Next(Items)));
                            }
                        }
                        break;
                }
            }
        });
        Assert.Equal(Threads*600/4*20,shop.Names.ReadSnapshot().Count());
        Assert.True(store.Budget.PeakMemoryBytes<=memory);
    }
    [Fact]public void SingleUserRefusesOthers(){
        using var store=Create(Large);
        using var shop=new SingleUserShop(store);
        using(var use=shop.BeginWrite(SingleUserShop.Tables.Stock,SingleUserShop.Tables.Orders)){
            use.Stock[1]=1;
            Assert.Throws<InvalidOperationException>(()=>use.Orders.Clear());
            // 注文が使われているので始められない。先に始めた在庫の分も、始める前に戻る
            Assert.Throws<InvalidOperationException>(()=>shop.BeginRead(SingleUserShop.Tables.Orders));
        }
        using(var use=shop.Orders.BeginWrite()){
            Assert.Throws<InvalidOperationException>(()=>shop.BeginWrite(SingleUserShop.Tables.Stock|SingleUserShop.Tables.Orders));
        }
        using var again=shop.BeginRead(SingleUserShop.Tables.Stock|SingleUserShop.Tables.Orders);
        Assert.Equal(1,again.Stock[1]);
    }
    [Fact]public void MisuseIsRefused(){
        using var store=Create(Large);
        using var shop=new DatabaseLockedShop(store);
        Dictionary<int,long,GuardedByDatabase> stock;
        using(var use=shop.BeginWrite(DatabaseLockedShop.Tables.Stock,DatabaseLockedShop.Tables.Names)){
            stock=use.Stock;
            stock[1]=1;
            // 選んでいない表、読むだけの表、使用区間の重なり、表だけの破棄
            Assert.Throws<InvalidOperationException>(()=>use.Orders);
            Assert.Throws<InvalidOperationException>(()=>use.Names.Add("a"));
            Assert.Throws<InvalidOperationException>(()=>shop.BeginRead(DatabaseLockedShop.Tables.Orders));
            Assert.Throws<InvalidOperationException>(()=>shop.Orders.BeginRead());
            Assert.Throws<InvalidOperationException>(stock.Dispose);
            Assert.Equal(1,stock[1]);
            use.Dispose();
            Assert.Throws<ObjectDisposedException>(()=>use.Stock);
        }
        Assert.Throws<ObjectDisposedException>(()=>stock[1]);
        Assert.Throws<ArgumentException>(()=>shop.BeginRead(DatabaseLockedShop.Tables.None));
        Assert.Throws<NotSupportedException>(()=>store.CreatePartitioned<int,int,GuardedByDatabase>("alone"));
        using var read=shop.Stock.BeginRead();
        Assert.Equal(1,read[1]);
    }
    private static long Sum(IEnumerable<KeyValuePair<int,long>> stock){
        var sum=0L;
        foreach(var pair in stock){
            sum+=pair.Value;
        }
        return sum;
    }
    private static long Sum(IEnumerable<Order> orders){
        var sum=0L;
        foreach(var order in orders){
            sum+=order.Amount;
        }
        return sum;
    }
    private static void Run(Action<int> work){
        var tasks=new Task[Threads];
        for(var i=0;i<tasks.Length;i++){
            var thread=i;
            tasks[i]=Task.Factory.StartNew(()=>work(thread),TaskCreationOptions.LongRunning);
        }
        // どれかが止まったら、ほかの人を待たずに失敗にする
        for(var left=new List<Task>(tasks);left.Count!=0;){
            var at=Task.WaitAny([..left],TimeSpan.FromSeconds(100));
            Assert.True(at>=0,"The threads are waiting for each other.");
            left[at].GetAwaiter().GetResult();
            left.RemoveAt(at);
        }
    }
}
