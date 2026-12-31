using Seamless.Collections;
using Seamless.Collections.Partitioned;
using Store=Seamless.Execution.Store;
namespace Benchmark.TpcC.Core;
/// <summary>Partitioned に置いた TPC-C の区画。表は <c>Set&lt;TKey,TRow&gt;</c>(FLinq の直接走査の起点)、索引は辞書。</summary>
public sealed class PartitionedTpcCPartition:TpcCPartitionBase{
    public PartitionedTpcCPartition(Store store,TpcCScale scale,int partition):base(store,scale,partition){
        this.Warehouse=this.Table<WarehouseKey,WarehouseRow>("warehouse");
        this.District=this.Table<DistrictKey,DistrictRow>("district");
        this.Customer=this.Table<CustomerKey,CustomerRow>("customer");
        this.History=this.Table<HistoryKey,HistoryRow>("history");
        this.NewOrder=this.Table<NewOrderKey,NewOrderRow>("new_order");
        this.Order=this.Table<OrderKey,OrderRow>("order");
        this.OrderLine=this.Table<OrderLineKey,OrderLineRow>("order_line");
        this.Item=this.Table<ItemKey,ItemRow>("item");
        this.Stock=this.Table<StockKey,StockRow>("stock");
        this.Initialize(this.Warehouse,this.District,this.Customer,this.History,this.NewOrder,this.Order,this.OrderLine,this.Item,this.Stock);
    }
    public new PartitionedTable<WarehouseKey,WarehouseRow> Warehouse{get;}
    public new PartitionedTable<DistrictKey,DistrictRow> District{get;}
    public new PartitionedTable<CustomerKey,CustomerRow> Customer{get;}
    public new PartitionedTable<HistoryKey,HistoryRow> History{get;}
    public new PartitionedTable<NewOrderKey,NewOrderRow> NewOrder{get;}
    public new PartitionedTable<OrderKey,OrderRow> Order{get;}
    public new PartitionedTable<OrderLineKey,OrderLineRow> OrderLine{get;}
    public new PartitionedTable<ItemKey,ItemRow> Item{get;}
    public new PartitionedTable<StockKey,StockRow> Stock{get;}
    private PartitionedTable<TKey,TRow> Table<TKey,TRow>(string table)
        where TKey:unmanaged
        where TRow:struct,IRecord<TKey>{
        var name=this.PhysicalName(table);
        try{
            var expected=TpcCSizing.ExpectedRows(table,this.Scale);
            var data=this.Store.CreatePartitionedSet<TKey,TRow>(name,expected);
            return this.AddTable(new PartitionedTable<TKey,TRow>(data,this.Log,this.NextTableId,name));
        }catch(Exception error){
            throw new InvalidOperationException("Partitioned table "+name+" could not be opened: "+error.Message,error);
        }
    }
    protected override IKeyValueStore<TKey,TValue> CreateKeyValueStore<TKey,TValue>(string name){
        try{
            var data=this.Store.CreatePartitioned<TKey,TValue>(name);
            return new PartitionedKeyValueStore<TKey,TValue>(data,name);
        }catch(Exception error){
            throw new InvalidOperationException("Partitioned store "+name+" could not be opened: "+error.Message,error);
        }
    }
}
