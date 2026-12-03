using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Database;
using Service=Seamless.Management.Server.ManagementService;
using Server=Seamless.Management.Server.ManagementServer;

namespace Management.Tests;

public sealed class NativeDatabaseConstraintTests{
    private const string Source="""
        using Seamless.Database;
        using System.Linq;
        namespace Warehouse{
            internal static partial class DatabaseGenerator;
            public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options){
                public partial Relation<Keys.Stock,Tables.Stock> Stock{get;set;}
                public partial Relation<Keys.Movement,Tables.Movement> Movements{get;set;}
                [DatabaseConstraint]
                private static bool StockMatchesMovements(IReader rows){
                    var stock=rows.Stock.GroupBy(row=>row.Warehouse).ToDictionary(group=>group.Key,group=>group.Sum(row=>(long)row.Quantity));
                    var movement=rows.Movements.GroupBy(row=>row.Warehouse).ToDictionary(group=>group.Key,group=>group.Sum(row=>(long)row.Quantity));
                    return stock.Count==movement.Count&&stock.All(pair=>movement.TryGetValue(pair.Key,out var amount)&&pair.Value==amount);
                }
            }
            namespace Tables{
                public partial struct Stock{[Key] public partial int Id{get;}public partial int Warehouse{get;}public partial int Quantity{get;}}
                public partial struct Movement{[Key] public partial int Id{get;}public partial int Warehouse{get;}public partial int Quantity{get;}}
            }
        }
        """;

    [Fact]
    public async Task ManagerBuildsPublishesAndRejectsInvalidRowsAndMigratedData(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        var original=Definition(Source,"1");
        var draft=service.SaveDraft(owner,new(original,0,0));
        var key=new DraftKey(original.Id,draft.Revision);
        var build=service.Build(owner,key);
        Assert.DoesNotContain(build.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var validation=service.CreateValidationDraft(owner,key);
        Assert.True(validation.FromDraft);
        Assert.Equal(original.Source.Hash(),validation.SourceHash);
        service.SeedBatch(owner,new(validation.Id,[
            new("Stock",[ManagementJson.Element(new{Id=1,Warehouse=3,Quantity=7})]),
            new("Movements",[ManagementJson.Element(new{Id=1,Warehouse=3,Quantity=7})])
        ]));
        Assert.Equal("StockMatchesMovements",Assert.Throws<DatabaseConstraintViolationException>(()=>
            service.SeedBatch(owner,new(validation.Id,[new("Stock",[ManagementJson.Element(new{Id=2,Warehouse=3,Quantity=1})])]))).Constraint);
        var preview=service.Preview(owner,new(original.Id,draft.Revision));
        Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
        var published=service.Apply(owner,new(original.Id,draft.Revision,preview.Token,Guid.NewGuid()));
        Assert.True(published.State==OperationState.Succeeded,published.Error);

        await using var server=Server.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var success=await client.CommitRowsAsync(new("Warehouse",1,Guid.NewGuid(),[
            Insert("Stock",1,3,7),Insert("Movements",1,3,9),Insert("Movements",2,3,-2)
        ]));
        Assert.Equal(3,success.ChangedRows);
        var invalid=await Assert.ThrowsAsync<ManagementException>(()=>client.CommitRowsAsync(new("Warehouse",1,Guid.NewGuid(),[
            Insert("Stock",2,3,12),Insert("Movements",3,3,10)
        ])));
        Assert.Equal("Constraint",invalid.Code);
        Assert.Contains("StockMatchesMovements",invalid.Message);
        Assert.Single((await client.ReadRowsAsync(new("Warehouse","Stock"))).Rows);
        Assert.Equal(2,(await client.ReadRowsAsync(new("Warehouse","Movements"))).Rows.Length);

        var next=Definition(Source.Replace("pair.Value==amount","pair.Value==amount+1",StringComparison.Ordinal),"2");
        var changed=service.SaveDraft(owner,new(next,draft.Revision,1));
        var impact=service.Preview(owner,new(next.Id,changed.Revision));
        Assert.True(impact.CanApply,string.Join("\n",impact.Diagnostics.Select(item=>item.Message)));
        var rejected=service.Apply(owner,new(next.Id,changed.Revision,impact.Token,Guid.NewGuid()));
        Assert.Equal(OperationState.Failed,rejected.State);
        Assert.Contains("StockMatchesMovements",rejected.Error);
        Assert.Equal(1,service.GetDefinition(owner,original.Id).Version);
        Assert.Single((await client.ReadRowsAsync(new("Warehouse","Stock"))).Rows);
    }

    private static Definition Definition(string source,string revision)=>new("warehouse","Warehouse",DefinitionKind.Database,"Warehouse.Db","",
        new(revision,[new("warehouse.cs",source)],[]));

    private static TableRowChange Insert(string table,int id,int warehouse,int quantity)=>
        new(table,TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,Warehouse=warehouse,Quantity=quantity}));
}
