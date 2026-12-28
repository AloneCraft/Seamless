// 確認のために、表をそのまま渡す
#pragma warning disable SDB010
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Rdbms;
using Seamless.Transactions;
namespace Seamless.Database.Gateway.Tests;
public readonly record struct IndexedKey(decimal Price);
public readonly record struct IndexedRow(decimal Price,double Size,int Note);
public sealed partial class IndexedDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<IndexedKey,IndexedRow> Items=>this.Table<IndexedKey,IndexedRow>(static row=>new(row.Price));
}
/// <summary>手書きの行型でも、副索引と行は同じ形の値を使う。</summary>
public sealed class InProcessDatabaseAdapterEqualityIndexes{
    [Fact,Trait("Category","Integration")]public void ConfigureEqualityIndexes(){
        //手書きの行、decimal の主キー、小数の副索引。取引の途中でも確定した後でも、索引と行が同じ形のまま変わる
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"stored-index-"+Guid.NewGuid().ToString("N"));
        var number=new DatabaseType(DatabaseTypeKind.Decimal,false,Precision:18,Scale:4,SqlTypeName:"decimal");
        var catalog=new DatabaseCatalog("a",[new("",[new("Items",[new(0,"Price",number,false),new(1,"Size",new(DatabaseTypeKind.Double,false,SqlTypeName:"float"),false),new(2,"Note",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false)],
            new("PK_Items",[new("Price",false)])){AdditionalIndexes=[new("IX_Size",null,new(SqlAdditionalIndexKind.Nonclustered,false,[new("Size",false)],[],new(0,false,false,true,true)))]}])]);
        var options=DatabaseContainerOptions.OnStorage(root) with{
            RecordSerialization=DatabaseRecordSerialization.CanonicalV1,GatewayProfile=new(Guid.NewGuid(),1),IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
        };
        Directory.CreateDirectory(root);
        try{
            using(var database=new IndexedDatabase(options)){
                var adapter=new InProcessDatabaseAdapter(database);
                adapter.ApplyPersistentIdentities(GatewaySchemaCatalog.Create(catalog));
                adapter.ConfigureEqualityIndexes(catalog);
                database.CompleteGatewayRecovery();
                var index=Assert.Single(adapter.FindCompositeEqualityIndexes(new TableMetadata("","Items",[]).IdentifierKey));
                var lsn=0L;
                Run(()=>{
                    database.Items.InsertRange([new(1.00m,-0.0,1),new(2.0m,0.0,2)]);
                    Assert.Equal([1,2],Notes(0.0));
                });
                Assert.Equal([1,2],Notes(-0.0));
                Run(()=>{
                    Assert.Equal(1,database.Items.UpdateRange([new(1m)],static row=>new(1.0000m,-0.0,3)));
                    Assert.Equal([2,3],Notes(0.0));
                    Assert.True(database.Items.Replace(new(2.000m),new(2.00m,5,4)));
                });
                Assert.Equal([3],Notes(0.0));
                Assert.Equal([4],Notes(5.0));
                Run(()=>{
                    Assert.True(database.Items.Delete(new IndexedKey(1.0m)));
                    Assert.Empty(Notes(0.0));
                });
                Assert.Empty(Notes(0.0));
                Assert.Equal(new IndexedRow(2,5,4),Assert.Single(database.Items));
                int[] Notes(double size)=>index.Read([size],default).Select(static row=>(int)row[2]!).Order().ToArray();
                void Run(Action write){
                    var owner=new GatewayTransactionOwner(Guid.NewGuid(),1);
                    using var transaction=database.BeginGatewayTransaction(owner);
                    write();
                    _=transaction.PrepareGatewayCommit(owner).ToArray();
                    transaction.ApplyGatewayCommit(owner,++lsn);
                    transaction.Commit();
                }
            }
        }finally{
            Directory.Delete(root,true);
        }
    }
}
