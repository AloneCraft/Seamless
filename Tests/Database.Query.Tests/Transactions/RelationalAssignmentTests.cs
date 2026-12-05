using MemoryPack;
using Seamless.Collections;
using Seamless.Database;
using Seamless.Transactions;
using Xunit.Abstractions;
namespace Seamless.Database.Transactions.Tests.Relational;

// 関係代入(Document/refactoring-designs/20261117-関係代入.md)の試験。
internal static partial class DatabaseGenerator;
[MemoryPackable]public readonly partial record struct Item(int Key,string Name,bool Active):IRecord<int>;
[MemoryPackable]public readonly partial record struct Tag(string Name);
public sealed partial class RelationShopDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public partial Relation<int,Item> Items{get;set;}
    public partial Relation<Tag> Tags{get;set;}
}

public sealed partial class WarehouseConstraintDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public partial Relation<int,Item> Stock{get;set;}
    public partial Relation<int,Item> Movements{get;set;}
    public Table<int,Item> Reservations=>this.Table<int,Item>(static row=>row.Key);
    public Table<Tag> Notes=>this.Table<Tag>();

    [DatabaseConstraint]
    private static bool StockMatchesMovements(IReader rows){
        var stock=rows.Stock.GroupBy(static row=>row.Name).ToDictionary(static group=>group.Key,static group=>group.Sum(row=>(long)row.Key));
        var movements=rows.Movements.GroupBy(static row=>row.Name).ToDictionary(static group=>group.Key,static group=>group.Sum(row=>(long)row.Key));
        return stock.Count==movements.Count&&stock.All(pair=>movements.TryGetValue(pair.Key,out var amount)&&amount==pair.Value);
    }

    [DatabaseConstraint]
    private static bool WarehouseCapacity(IReader rows)=>rows.Reservations.Count(static row=>row.Name=="east")<=1;
}

[MemoryPackable]public readonly partial record struct RelationLink(int Key,[property:ForeignKey<RelationParent>(Name="FK_Link_Parent")]int ParentKey):IRecord<int>;
[MemoryPackable]public readonly partial record struct RelationParentKey(int Key);
// 外部キーの参照先は行型で決まるので、親の表には専用の行型を使う。主キーの列に [Key] を付ける。
[MemoryPackable]public readonly partial record struct RelationParent([property:Key]int Key,string Name,bool Active);
public sealed partial class RelationBatchDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Relation<RelationParentKey,RelationParent> Parents{
        get=>this.Relation<RelationParentKey,RelationParent>(static row=>new(row.Key));
        set=>AssignRelation(this.Parents,value);
    }
    public partial Relation<int,RelationLink> Links{get;set;}
    public partial Relation<Tag> Notes{get;set;}

    internal (Relation<RelationParentKey,RelationParent> Parents,Relation<int,RelationLink> Links,Relation<Tag> Notes) In(TransactionScope scope)=>
        (this.GetRelationCollection(scope,this.Parents),this.GetRelationCollection(scope,this.Links),this.GetRelationCollection(scope,this.Notes));
}

public sealed partial class ScopedRelationDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Sales Sales=>new(this);
    public Archive Archive=>new(this);
}
// スキーマ名は型名から決まるので、同じ形の表を持つスキーマもスキーマごとに型を分ける。
public sealed partial class Sales(DatabaseContainer database):DatabaseSchema(database){
    public Relation<int,Item> Items{get=>this.Relation<int,Item>(static row=>row.Key);set=>AssignRelation(this.Items,value);}
    public Relation<Tag> Notes{get=>this.Relation<Tag>();set=>AssignRelation(this.Notes,value);}
}
public sealed partial class Archive(DatabaseContainer database):DatabaseSchema(database){
    public Relation<int,Item> Items{get=>this.Relation<int,Item>(static row=>row.Key);set=>AssignRelation(this.Items,value);}
    public Relation<Tag> Notes{get=>this.Relation<Tag>();set=>AssignRelation(this.Notes,value);}
}

public sealed class RelationTypeTests{
    [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method,Name="__OpenProcedureReceiver")]
    private static extern object OpenProcedureReceiver(ScopedRelationDatabase database,Type receiver,TransactionScope scope,Action<string,bool> demand);

    [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method,Name="__OpenProcedureReceiver")]
    private static extern object OpenProcedureReceiver(RelationBatchDatabase database,Type receiver,TransactionScope scope,Action<string,bool> demand);

    [Fact]
    public async Task SchemaAssignmentUsesLocalTargetsAndTheirQualifiedRights(){
        using var database=new ScopedRelationDatabase(DatabaseContainerOptions.InMemory);
        database.Sales.Items=[new Item(1,"old",true)];
        database.Archive.Items=[new Item(7,"archive",true)];
        await using(var transaction=await database.BeginTransactionAsync()){
            this.AssignFromSales(transaction.Sales);
            Assert.Equal(2,transaction.Sales.Items.Count);
            Assert.Equal(new Tag("old"),DatabaseAssertions.Single(transaction.Sales.Notes));
            Assert.Equal(7,DatabaseAssertions.Single(transaction.Archive.Items).Key);
            DatabaseAssertions.Empty(transaction.Archive.Notes);
            await transaction.RollbackAsync();
        }

        await using var scope=await database.BeginTransactionScopeAsync();
        var demands=new List<(string,bool)>();
        var receiver=(ScopedRelationDatabase.ISalesTransaction)OpenProcedureReceiver(database,
            typeof(ScopedRelationDatabase.ISalesTransaction),scope,(path,write)=>demands.Add((path,write)));
        this.AssignFromSales(receiver);
        Assert.Equal(2,receiver.Items.Count);
        Assert.Equal(new Tag("old"),DatabaseAssertions.Single(receiver.Notes));
        Assert.Contains(("Sales.Items",false),demands);
        Assert.Contains(("Sales.Notes",true),demands);
        Assert.DoesNotContain(demands,static demand=>demand.Item1.StartsWith("Archive.",StringComparison.Ordinal));
        await scope.RollbackAsync();
        DatabaseAssertions.Single(database.Sales.Items);
        DatabaseAssertions.Empty(database.Sales.Notes);
    }

    [global::Seamless.FLinq.LinqIntercept(true)]
    public void AssignFromSales(ScopedRelationDatabase.ISalesTransaction sales){
        sales.AssignRelations(r=>new{
            Items=r.Items.Union(new[]{new Item(2,"new",true)}),
            Notes=r.Items.Select(static row=>new Tag(row.Name))
        });
    }

    [Fact]
    public async Task AssignRelationsOnProcedureReceiverRequiresReadAndWriteRights(){
        using var database=new RelationBatchDatabase(DatabaseContainerOptions.InMemory);
        database.Parents=[new RelationParent(1,"old",true)];
        await using var scope=await database.BeginTransactionScopeAsync();
        var original=database.In(scope);
        database.ApplyRelationAssignments(scope,batch=>
            batch.Prepare(database.Parents,[new RelationParent(1,"old",true),new RelationParent(2,"prior",true)]));
        var demands=new List<(string,bool)>();
        var allowRead=false;
        var allowWrite=true;
        var receiver=(RelationBatchDatabase.ITransaction)OpenProcedureReceiver(database,typeof(RelationBatchDatabase.ITransaction),scope,Demand);

        DatabaseAssertions.Throws<UnauthorizedAccessException>(()=>this.AssignFromProcedure(receiver));
        Assert.Contains(("Parents",false),demands);
        DatabaseAssertions.Empty(original.Links);
        Assert.Equal(2,original.Parents.Count);

        allowRead=true;
        allowWrite=false;
        DatabaseAssertions.Throws<UnauthorizedAccessException>(()=>this.AssignFromProcedure(receiver));
        Assert.Contains(("Links",true),demands);
        Assert.Contains(("Parents",true),demands);
        DatabaseAssertions.Empty(original.Links);
        Assert.Equal(2,original.Parents.Count);

        allowWrite=true;
        this.AssignFromProcedure(receiver);
        Assert.Equal(new[]{1,2},original.Links.Select(static row=>row.Key).Order());
        Assert.Equal(3,original.Parents.Count);
        await scope.RollbackAsync();
        DatabaseAssertions.Empty(database.Links);
        DatabaseAssertions.Single(database.Parents);

        void Demand(string path,bool write){
            demands.Add((path,write));
            if(write&&path=="Links"&&!allowWrite||!write&&!allowRead){throw new UnauthorizedAccessException(path);}
        }
    }

    [global::Seamless.FLinq.LinqIntercept(true)]
    public void AssignFromProcedure(RelationBatchDatabase.ITransaction transaction){
        transaction.AssignRelations(r=>new{
            Parents=r.Parents.Union(new[]{new RelationParent(3,"proposed",true)}),
            Links=r.Parents.Select(static row=>new RelationLink(row.Key,row.Key))
        });
    }

    [Fact]
    public async Task AssignRelationsFromGeneratedCallsUsesOneSnapshot(){
        using var database=new RelationBatchDatabase(DatabaseContainerOptions.InMemory);
        database.Parents=[new RelationParent(1,"old",true)];
        this.AssignFromDatabase(database);
        Assert.Equal(2,database.Parents.Count);
        Assert.Equal(new RelationLink(1,1),DatabaseAssertions.Single(database.Links));

        await using(var transaction=await database.BeginTransactionAsync()){
            transaction.Parents=transaction.Parents.Union([new RelationParent(3,"prior",true)]);
            this.AssignFromTransaction(transaction);
            Assert.Equal(new[]{1,2,3},transaction.Links.Select(static row=>row.Key).Order());
            this.ClearLinks(transaction);
            DatabaseAssertions.Empty(transaction.Links);
            Assert.Equal(3,transaction.Parents.Count);
            await transaction.RollbackAsync();
        }
        Assert.Equal(2,database.Parents.Count);
        Assert.Equal(new RelationLink(1,1),DatabaseAssertions.Single(database.Links));
    }

    [Fact]
    public async Task AssignRelationsRollsBackWhenLaterRightHandSideThrowsDuringEnumeration(){
        using var database=new RelationBatchDatabase(DatabaseContainerOptions.InMemory);
        database.Parents=[new RelationParent(1,"old",true)];
        database.Links=[new RelationLink(1,1)];

        await using(var transaction=await database.BeginTransactionAsync()){
            transaction.Parents=transaction.Parents.Union([new RelationParent(2,"prior",true)]);
            var failure=new InvalidOperationException("right-hand side");
            Assert.Same(failure,DatabaseAssertions.Throws<InvalidOperationException>(()=>this.AssignWithFailingLinks(transaction,FailingLinks())));

            Assert.Equal(new[]{1,2},transaction.Parents.Select(static row=>row.Key).Order());
            Assert.Equal(new RelationLink(1,1),DatabaseAssertions.Single(transaction.Links));
            this.AssignFromTransaction(transaction);
            await transaction.CommitAsync();

            IEnumerable<RelationLink> FailingLinks(){
                yield return new RelationLink(2,2);
                throw failure;
            }
        }

        Assert.Equal(new[]{1,2},database.Parents.Select(static row=>row.Key).Order());
        Assert.Equal(new[]{1,2},database.Links.Select(static row=>row.Key).Order());
    }

    [global::Seamless.FLinq.LinqIntercept(true)]
    private void AssignWithFailingLinks(RelationBatchDatabase.TypedTransaction transaction,IEnumerable<RelationLink> links){
        transaction.AssignRelations(r=>new{
            Parents=r.Parents.Union(new[]{new RelationParent(3,"uncommitted",true)}),
            Links=links
        });
    }


    [global::Seamless.FLinq.LinqIntercept(true)]
    public void AssignFromDatabase(RelationBatchDatabase database){
        database.AssignRelations(r=>new{
            Parents=r.Parents.Union(new[]{new RelationParent(2,"new",true)}),
            Links=r.Parents.Where(static row=>row.Active).Select(static row=>new RelationLink(row.Key,row.Key))
        });
    }

    [global::Seamless.FLinq.LinqIntercept(true)]
    public void AssignFromTransaction(RelationBatchDatabase.TypedTransaction transaction){
        transaction.AssignRelations(r=>new{
            Links=r.Parents.Select(static row=>new RelationLink(row.Key,row.Key))
        });
    }

    [global::Seamless.FLinq.LinqIntercept(true)]
    public void ClearLinks(RelationBatchDatabase.TypedTransaction transaction){
        transaction.AssignRelations(r=>new{Links=Array.Empty<RelationLink>()});
    }

    [Fact]
    public async Task PreparedRelationsReadTheOldRowsAndRollBackTogether(){
        using var database=new RelationBatchDatabase(DatabaseContainerOptions.InMemory);
        database.Parents=[new RelationParent(1,"old",true)];
        database.ApplyRelationAssignments(null,batch=>{
            batch.Prepare(database.Parents,[new RelationParent(1,"updated",false),new RelationParent(2,"new",true)]);
            batch.Prepare(database.Links,database.Parents.Where(static row=>row.Active).Select(static row=>new RelationLink(row.Key,row.Key)));
        });
        Assert.Equal(new RelationLink(1,1),DatabaseAssertions.Single(database.Links));
        Assert.Equal(2,database.Parents.Count);

        await using var scope=await database.BeginTransactionScopeAsync();
        var rows=database.In(scope);
        SetNotes(new Tag("before"));
        scope.CreateSavepoint("caller");
        SetNotes(new Tag("prior"));

        DatabaseAssertions.Throws<ForeignKeyViolationException>(()=>database.ApplyRelationAssignments(scope,batch=>{
            batch.Prepare(database.Parents,[new RelationParent(3,"orphan",false)]);
            batch.Prepare(database.Links,[new RelationLink(20,99)]);
        }));
        Assert.Equal("updated",rows.Parents[new(1)].Name);
        Assert.Equal(2,rows.Parents.Count);
        Assert.Equal(new RelationLink(1,1),DatabaseAssertions.Single(rows.Links));
        Assert.Equal(new Tag("prior"),DatabaseAssertions.Single(rows.Notes));

        database.ApplyRelationAssignments(scope,batch=>{
            batch.Prepare(database.Links,[new RelationLink(30,3)]);
            batch.Prepare(database.Parents,[new RelationParent(3,"kept",true)]);
        });
        Assert.Equal(new RelationLink(30,3),DatabaseAssertions.Single(rows.Links));
        Assert.Equal(new Tag("prior"),DatabaseAssertions.Single(rows.Notes));
        scope.RollbackToSavepoint("caller");
        scope.ReleaseSavepoint("caller");
        Assert.Equal(new RelationLink(1,1),DatabaseAssertions.Single(rows.Links));
        Assert.Equal(new Tag("before"),DatabaseAssertions.Single(rows.Notes));
        database.ApplyRelationAssignments(scope,batch=>{
            batch.Prepare(database.Links,[new RelationLink(40,4)]);
            batch.Prepare(database.Parents,[new RelationParent(4,"committed",true)]);
        });
        await scope.CommitAsync();
        Assert.Equal(new RelationLink(40,4),DatabaseAssertions.Single(database.Links));
        Assert.Equal(new Tag("before"),DatabaseAssertions.Single(database.Notes));

        void SetNotes(Tag row)=>database.ApplyRelationAssignments(scope,batch=>batch.Prepare(database.Notes,[row]));
    }

    [Fact]
    public async Task GeneratedTransactionKeepsRelationTypeAndPublishesItsAssignment(){
        using var database=new RelationShopDatabase(DatabaseContainerOptions.InMemory);
        var active=new Item(1,"active",true);
        await using(var transaction=await database.BeginTransactionAsync()){
            transaction.Items=[active,new Item(2,"inactive",false)];
            transaction.Items=transaction.Items.Where(static row=>row.Active);
            transaction.Tags=[new Tag("active"),new Tag("active")];
            await transaction.CommitAsync();
        }
        await using var reader=await database.BeginReadOnlyTransactionAsync();
        Assert.Equal(active,DatabaseAssertions.Single(reader.Items));
        Assert.Equal(new Tag("active"),DatabaseAssertions.Single(reader.Tags));
    }

    [Fact]
    public void ReplacementSpillsAndWritesOnlyThePreparedResult(){
        var options=DatabaseContainerOptions.InMemory with{
            TemporaryDirectory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"relation-replace-"+Guid.NewGuid().ToString("N"))
        };
        using var database=new RelationShopDatabase(options);
        var unchanged=new Item(3,"unchanged",false);
        database.Items=[new Item(1,"old",false),new Item(2,"remove",false),unchanged];
        var updated=new Item(1,"updated",true);
        var sample=new string('x',128);
        var budget=database.ExecutionResources.Budget;
        var initialStorage=budget.TemporaryStorageBytes;
        var enumerations=0;
        var spilled=false;
        database.Items=new Relation<int,Item>(Input());
        Assert.True(spilled);
        Assert.Equal(1,enumerations);
        Assert.Equal(initialStorage,budget.TemporaryStorageBytes);
        Assert.Equal(511,database.Items.Count);
        Assert.Equal(updated,database.Items[1]);
        Assert.Equal(unchanged,database.Items[3]);
        Assert.False(database.Items.Any(static row=>row.Key==2));
        Assert.Equal(new Item(512,sample,true),database.Items[512]);

        var conflict=DatabaseAssertions.Throws<PrimaryKeyViolationException>(()=>database.Items=new Relation<int,Item>([updated,updated with{Name="conflict"}]));
        Assert.Equal(1,conflict.Key);
        Assert.Equal(511,database.Items.Count);
        Assert.Equal(initialStorage,budget.TemporaryStorageBytes);

        IEnumerable<Item> Input(){
            enumerations++;
            using var pressure=budget.ReserveMemory(budget.AvailableMemoryBytes-(256<<10));
            yield return updated;
            yield return unchanged;
            for(var key=4;key<=512;key++){
                yield return new(key,sample,true);
                if(!spilled&&budget.TemporaryStorageBytes>initialStorage){
                    spilled=true;
                    pressure.Resize(0);
                }
            }
            yield return updated;
        }
    }
}

/// <summary>書き込みの回数を数える、試験用の表。差分が最小かを外から確かめる。</summary>
internal sealed class RecordingTable:Table<int,Item>{
    private readonly Dictionary<int,Item> rows=[];
    public int Adds,Removes,Sets,Scans;
    public RecordingTable(params Item[] items){foreach(var item in items){this.rows.Add(item.Key,item);}}
    public void ResetCounts()=>this.Adds=this.Removes=this.Sets=this.Scans=0;
    public IReadOnlyCollection<Item> Snapshot=>this.rows.Values.OrderBy(static row=>row.Key).ToArray();
    public override bool TryGetValue(int key,out Item row)=>this.rows.TryGetValue(key,out row);
    public override Item this[int key]{get=>this.rows[key];set{this.Sets++;this.rows[key]=value;}}
    internal override bool Add(Item row){this.Adds++;return this.rows.TryAdd(row.Key,row);}
    internal override bool Remove(int key){this.Removes++;return this.rows.Remove(key);}
    public override IEnumerator<Item> GetEnumerator(){this.Scans++;return this.rows.Values.ToList().GetEnumerator();}
    protected internal override int KeyOf(Item row)=>row.Key;
}

public sealed class RelationalAssignmentDifferenceTests{
    private static readonly Item A=new(1,"a",true),B=new(2,"b",false),C=new(3,"c",true);

    [Fact]
    public void UnionAddsOnlyMissingRowsWithoutScanningTheTable(){
        var table=new RecordingTable(A,B);
        Table<int,Item> target=table;
        target.Assign(target.Union([A,C]));
        Assert.Equal(new[]{A,B,C},table.Snapshot);
        Assert.Equal((1,0,0,0),(table.Adds,table.Removes,table.Sets,table.Scans));
    }

    [Fact]
    public void UnionOfExistingRowsWritesNothing(){
        var table=new RecordingTable(A,B);
        table.Assign(table.Union(new List<Item>{A,B,A}));
        Assert.Equal((0,0,0,0),(table.Adds,table.Removes,table.Sets,table.Scans));
    }

    [Fact]
    public void UnionThatLeavesTwoRowsWithTheSameKeyIsAPrimaryKeyViolationAndWritesNothing(){
        var table=new RecordingTable(A,B);
        var error=DatabaseAssertions.Throws<PrimaryKeyViolationException>(()=>table.Assign(table.Union([C,A with{Name="changed"}])));
        Assert.Equal(1,error.Key);
        Assert.Equal(new[]{A,B},table.Snapshot);
        Assert.Equal(0,table.Adds+table.Removes+table.Sets);
        // 右辺の中で同じキーの違う行が重なっても違反。
        DatabaseAssertions.Throws<PrimaryKeyViolationException>(()=>table.Assign(table.Union([C,C with{Name="other"}])));
        Assert.Equal(0,table.Adds+table.Removes+table.Sets);
    }

    [Fact]
    public void ExceptRemovesOnlyRowsThatAreEqualInEveryColumnWithoutScanningTheTable(){
        var table=new RecordingTable(A,B,C);
        table.Assign(table.Except([A,B with{Name="different"}]));
        Assert.Equal(new[]{B,C},table.Snapshot);
        Assert.Equal((0,1,0,0),(table.Adds,table.Removes,table.Sets,table.Scans));
    }

    [Fact]
    public void IntersectAndWhereRemoveRejectedRowsInOneScan(){
        var table=new RecordingTable(A,B,C);
        table.Assign(table.Intersect([A,B,new Item(9,"x",true)]));
        Assert.Equal(new[]{A,B},table.Snapshot);
        Assert.Equal((0,1,0,1),(table.Adds,table.Removes,table.Sets,table.Scans));
        table.ResetCounts();
        table.Assign(table.Where(static row=>row.Active).Except([new Item(7,"none",true)]));
        Assert.Equal(new[]{A},table.Snapshot);
        Assert.Equal((0,1,0,1),(table.Adds,table.Removes,table.Sets,table.Scans));
    }

    [Fact]
    public void ReplacementWritesOnlyTheDifferenceAndOverwritesChangedRows(){
        var table=new RecordingTable(A,B,C);
        var changedB=B with{Name="b2"};var d=new Item(4,"d",false);
        // 並べ替えは結果に影響しない。
        table.Assign(new(new[]{d,changedB,A}.OrderBy(static row=>row.Name)));
        Assert.Equal(new[]{A,changedB,d},table.Snapshot);
        Assert.Equal((1,1,1),(table.Adds,table.Removes,table.Sets));
    }

    [Fact]
    public void ReplacementWithTwoDifferentRowsForOneKeyIsAViolationAndWritesNothing(){
        var table=new RecordingTable(A,B);
        DatabaseAssertions.Throws<PrimaryKeyViolationException>(()=>table.Assign([C,C with{Active=false}]));
        Assert.Equal(new[]{A,B},table.Snapshot);
        Assert.Equal(0,table.Adds+table.Removes+table.Sets);
    }

    [Fact]
    public void AssigningTheSameTableOrEquivalentRowsWritesNothing(){
        var table=new RecordingTable(A,B);
        table.Assign(table);
        table.Assign(table.Union([]));
        table.Assign([B,A,A]);
        Assert.Equal(0,table.Adds+table.Removes+table.Sets);
    }

    [Fact]
    public void ShortFormsAllMeanReplacement(){
        var table=new RecordingTable(A);
        Table<int,Item> target=table;
        target=new List<Item>{B};Assert.True(target.IsExpression);
        table.Assign(target);Assert.Equal(new[]{B},table.Snapshot);
        target=new[]{C};table.Assign(target);Assert.Equal(new[]{C},table.Snapshot);
        IEnumerable<Item> query=new[]{A,B}.Where(static row=>row.Key>0);
        target=[..query];table.Assign(target);Assert.Equal(new[]{A,B},table.Snapshot);
        table.Assign([A]);Assert.Equal(new[]{A},table.Snapshot);
    }

    [Fact]
    public void AnExpressionCannotBeWrittenAndCannotBeSearchedByKey(){
        var table=new RecordingTable(A);
        var expression=table.Union([B]);
        DatabaseAssertions.Throws<InvalidOperationException>(()=>expression.Add(C));
        DatabaseAssertions.Throws<InvalidOperationException>(()=>expression.Remove(1));
        DatabaseAssertions.Throws<InvalidOperationException>(()=>expression[1]=A);
        DatabaseAssertions.Throws<InvalidOperationException>(()=>expression.Assign(table));
        Assert.Equal(2,expression.Count);
        Assert.True(expression.Contains(B));
        Assert.Equal(0,table.Adds+table.Removes+table.Sets);
    }
}

public sealed class RelationalAssignmentDatabaseTests(ITestOutputHelper output){
    private static readonly Item A=new(1,"a",true),B=new(2,"b",false),C=new(3,"c",true);

    private static DatabaseContainerOptions Options(bool versioned){
        var options=DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        if(!versioned){return options;}
        return options with{TransactionConcurrency=TransactionConcurrencyMode.Optimistic,MemorySize=1<<16,SegmentSize=1<<16,IndexSize=16,
            TransactionMemoryLimit=1024,ManagedMemoryLimitBytes=64<<20,TemporaryStorageLimitBytes=32<<20,
            TemporaryDirectory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"relational-work"),
            TransactionHistory=new(){MaxRetainedMemoryBytes=64<<10,MaxRetainedStorageBytes=1<<20,MaxMetadataBytes=512<<10,MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=4<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(3)}};
    }

    private static async Task<Item[]> ReadItems(RelationShopDatabase db){
        await using var read=await db.BeginReadOnlyTransactionAsync();
        var rows=read.Items.OrderBy(static row=>row.Key).ToArray();
        await read.CommitAsync();
        return rows;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatabaseConstraintsCheckTheCompleteReplacementAndRollbackToItsSavepoint(bool versioned){
        using var database=new WarehouseConstraintDatabase(Options(versioned));
        await using(var tx=await database.BeginTransactionAsync()){
            this.ReplaceWarehouse(tx,2,2,reverse:false);
            this.ReplaceWarehouse(tx,3,3,reverse:true);
            tx.Notes.Insert(new("prior"));
            var error=DatabaseAssertions.Throws<DatabaseConstraintViolationException>(()=>this.ReplaceWarehouse(tx,7,8,reverse:true));
            Assert.Equal("StockMatchesMovements",error.Constraint);
            Assert.Equal(3,DatabaseAssertions.Single(tx.Stock).Key);
            Assert.Equal(3,DatabaseAssertions.Single(tx.Movements).Key);
            Assert.Equal("prior",DatabaseAssertions.Single(tx.Notes).Name);
            await tx.CommitAsync();
        }
        await using(var tx=await database.BeginTransactionAsync()){
            tx.Stock=tx.Stock.Union(new[]{new Item(9,"east",true)});
            var error=await DatabaseAssertions.ThrowsAsync<DatabaseConstraintViolationException>(async()=>await tx.CommitAsync());
            Assert.Equal("StockMatchesMovements",error.Constraint);
        }
        await using var read=await database.BeginReadOnlyTransactionAsync();
        Assert.Equal(3,DatabaseAssertions.Single(read.Stock).Key);
        Assert.Equal(3,DatabaseAssertions.Single(read.Movements).Key);
        Assert.Equal("prior",DatabaseAssertions.Single(read.Notes).Name);
    }

    [global::Seamless.FLinq.LinqIntercept(true)]
    private void ReplaceWarehouse(WarehouseConstraintDatabase.TypedTransaction transaction,int stock,int movements,bool reverse){
        if(reverse){
            transaction.AssignRelations(_=>new{Movements=new[]{new Item(movements,"east",true)},Stock=new[]{new Item(stock,"east",true)}});
        }else{
            transaction.AssignRelations(_=>new{Stock=new[]{new Item(stock,"east",true)},Movements=new[]{new Item(movements,"east",true)}});
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatabaseConstraintScanRejectsConcurrentInsertsWithDifferentKeys(bool readFirst){
        using var database=new WarehouseConstraintDatabase(Options(versioned:true));
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inserted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var winner=Task.Run(async()=>{
            await using var tx=await database.BeginTransactionAsync(timeout.Token);
            if(readFirst){Assert.Equal(0,tx.Reservations.Count);}
            tx.Reservations.Insert(new(1,"east",true));
            ready.SetResult();
            await inserted.Task.WaitAsync(timeout.Token);
            await tx.CommitAsync(timeout.Token);
            committed.SetResult();
        });
        var loser=Task.Run(async()=>{
            await ready.Task.WaitAsync(timeout.Token);
            await using var tx=await database.BeginTransactionAsync(timeout.Token);
            if(readFirst){Assert.Equal(0,tx.Reservations.Count);}
            tx.Reservations.Insert(new(2,"east",true));
            inserted.SetResult();
            await committed.Task.WaitAsync(timeout.Token);
            var error=await DatabaseAssertions.ThrowsAsync<TransactionAbortedException>(async()=>await tx.CommitAsync(timeout.Token));
            Assert.Equal(TransactionAbortReason.Conflict,error.Reason);
        });
        await Task.WhenAll(winner,loser);
        await using var read=await database.BeginReadOnlyTransactionAsync(timeout.Token);
        Assert.Equal(1,DatabaseAssertions.Single(read.Reservations).Key);
    }

    [Theory]
    [InlineData(128)]
    [InlineData(1024)]
    public async Task DatabaseConstraintReportsTheCostOfFullValidationForASmallReplacement(int count){
        using var database=new WarehouseConstraintDatabase(Options(versioned:false));
        var rows=Enumerable.Range(1,count).Select(key=>new Item(key,key%8+"",true)).ToArray();
        var replacement=rows.ToArray();
        replacement[^1]=replacement[^1] with{Key=count+8};
        database.ApplyRelationAssignments(null,batch=>{
            batch.Prepare(database.Stock,rows);
            batch.Prepare(database.Movements,rows);
        });
        var sample=new Dictionary<string,List<double>>(StringComparer.Ordinal);
        using var listener=new global::System.Diagnostics.ActivityListener{
            ShouldListenTo=source=>source.Name=="Seamless.Database.RelationAssignments",
            Sample=(ref global::System.Diagnostics.ActivityCreationOptions<global::System.Diagnostics.ActivityContext> _)=>global::System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped=activity=>{
                if(activity.Parent?.OperationName!="WarehouseConstraintTiming"){return;}
                if(!sample.TryGetValue(activity.OperationName,out var samples)){sample.Add(activity.OperationName,samples=[]);}
                samples.Add(activity.Duration.TotalMilliseconds);
            }
        };
        global::System.Diagnostics.ActivitySource.AddActivityListener(listener);
        await using var scope=await database.BeginTransactionScopeAsync();
        for(var index=0;index<7;index++){
            var input=index%2==0?replacement:rows;
            using var measurement=new global::System.Diagnostics.Activity("WarehouseConstraintTiming").Start();
            database.ApplyRelationAssignments(scope,batch=>{
                batch.Prepare(database.Stock,input);
                batch.Prepare(database.Movements,input);
            });
        }
        foreach(var name in new[]{"Prepare replacement","Apply differences","Evaluate database constraints"}){
            Assert.True(sample.TryGetValue(name,out var times),name);
            Assert.Equal(7,times.Count);
            var median=times.Skip(1).Order().ElementAt(3);
            output.WriteLine($"{count} rows/table, 2 tables, 2 keys replaced: {name} median {median:F4} ms");
        }
        await scope.CommitAsync();
    }

    private static async Task<string[]> ReadTags(RelationShopDatabase db){
        await using var read=await db.BeginReadOnlyTransactionAsync();
        var rows=read.Tags.Select(static tag=>tag.Name).Order(StringComparer.Ordinal).ToArray();
        await read.CommitAsync();
        return rows;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompoundAssignmentsUseSetSemanticsForKeyedAndKeylessTables(bool versioned){
        using var db=new RelationShopDatabase(Options(versioned));
        db.Items += [A,A,B];
        if(versioned){DatabaseAssertions.Throws<NotSupportedException>(()=>_=(db.Items+[C]).Count);}
        else{Assert.Equal(3,(db.Items+[C]).Count);}
        await using(var tx=await db.BeginTransactionAsync()){
            var expression=tx.Items+[C];
            Assert.Equal(3,expression.Count);
            Assert.Equal(2,tx.Items.Count);
            await tx.CommitAsync();
        }
        Assert.Equal(new[]{A,B},await ReadItems(db));
        DatabaseAssertions.Throws<PrimaryKeyViolationException>(()=>db.Items += [C,A with{Name="different"}]);
        Assert.Equal(new[]{A,B},await ReadItems(db));
        db.Items -= new List<Item>{A with{Name="different"},B};
        db.Tags += [new("x"),new("x"),new("y")];
        db.Tags -= [new("y")];
        db.Tags &= [new("x"),new("z")];
        db.Items &= [A,C];
        Assert.Equal(new[]{A},await ReadItems(db));

        await using(var tx=await db.BeginTransactionAsync()){
            tx.Items += new[]{B,C,C}.Where(static row=>row.Key>0);
            tx.Items -= [B,C with{Name="different"}];
            tx.Items &= [C with{Name="different"},A];
            tx.Tags += [new("y"),new("z")];
            tx.Tags -= [new("y")];
            tx.Tags &= [new("z")];
            await tx.CommitAsync();
        }
        Assert.Equal(new[]{A},await ReadItems(db));
        Assert.Equal(new[]{"z"},await ReadTags(db));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransactionTablesAcceptRelationalAssignmentInsideTheTransaction(bool versioned){
        using var db=new RelationShopDatabase(Options(versioned));
        await using(var tx=await db.BeginTransactionAsync()){
            tx.Items=tx.Items.Union([A,B,C]);
            tx.Items=tx.Items.Where(static row=>row.Active);
            Assert.Equal(2,tx.Items.Count);
            await tx.CommitAsync();
        }
        Assert.Equal(new[]{A,C},await ReadItems(db));
        await using(var tx=await db.BeginTransactionAsync()){
            tx.Items=tx.Items.Except([C]).Union([B]);
            // 確定しないで抜けると、関係代入の差分も取り消される。
        }
        Assert.Equal(new[]{A,C},await ReadItems(db));
        await using(var tx=await db.BeginTransactionAsync()){
            tx.Items=new(new[]{A with{Name="a2"},B});
            await tx.CommitAsync();
        }
        Assert.Equal(new[]{A with{Name="a2"},B},await ReadItems(db));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatabaseRelationsCommitEachAssignmentInAnImplicitTransaction(bool versioned){
        using var db=new RelationShopDatabase(Options(versioned));
        db.Items=[A];
        db.Items=db.Items.Union([B,C]);
        Assert.Equal(new[]{A,B,C},await ReadItems(db));
        db.Items=db.Items.Where(static row=>row.Active);
        Assert.Equal(new[]{A,C},await ReadItems(db));
        db.Items=[A with{Name="renamed"}];
        Assert.Equal(new[]{A with{Name="renamed"}},await ReadItems(db));
        // 主キーの違反では1行も書かない。
        DatabaseAssertions.Throws<PrimaryKeyViolationException>(()=>db.Items=db.Items.Union([C,A]));
        Assert.Equal(new[]{A with{Name="renamed"}},await ReadItems(db));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatabaseRelationsCannotBeUsedWhileATransactionIsOpenOnTheFlow(bool versioned){
        using var db=new RelationShopDatabase(Options(versioned));
        db.Items=[A];
        await using(var tx=await db.BeginTransactionAsync()){
            DatabaseAssertions.Throws<InvalidOperationException>(()=>db.Items=db.Items.Union([B]));
            DatabaseAssertions.Throws<InvalidOperationException>(()=>tx.Items=tx.Items.Union(db.Items));
            await tx.CommitAsync();
        }
        Assert.Equal(new[]{A},await ReadItems(db));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeylessTablesUseTheRowAsTheKey(bool versioned){
        using var db=new RelationShopDatabase(Options(versioned));
        db.Tags=db.Tags.Union([new("x"),new("y"),new("z")]);
        Assert.Equal(new[]{"x","y","z"},await ReadTags(db));
        db.Tags=db.Tags.Except([new("y")]).Where(static tag=>tag.Name!="z");
        Assert.Equal(new[]{"x"},await ReadTags(db));
        await using(var tx=await db.BeginTransactionAsync()){
            tx.Tags=tx.Tags.Intersect([new("x"),new("w")]).Union([new("v")]);
            await tx.CommitAsync();
        }
        Assert.Equal(new[]{"v","x"},await ReadTags(db));
        db.Tags=[new Tag("q")];
        Assert.Equal(new[]{"q"},await ReadTags(db));
    }
}

// FLinq が関係代入の文を書き換える経路と、実行時に式を読む経路。同じ書き方で同じ結果になることを比べる。
[global::Seamless.FLinq.LinqIntercept(true)]
public sealed class RewrittenWriter{
    public long UpdateFromOwnKeys(Table<int,Item> table,Func<Item,Item> update)=>
        table.UpdateRange(((IEnumerable<Item>)table).Select(static row=>row.Key).Concat(new[]{1,99}),update);
    public int KeyCalls;
    public void AddOrdered(RelationShopDatabase.TypedTransaction tx,Item[] rows){tx.Items=tx.Items.Union(rows.OrderBy(row=>{this.KeyCalls++;return row.Key;}));}
    public void ReplaceOrdered(RelationShopDatabase.TypedTransaction tx,Item[] rows){tx.Items=new(rows.OrderBy(row=>{this.KeyCalls++;return row.Name;}).Distinct());}
    public void KeepActive(RelationShopDatabase.TypedTransaction tx){tx.Items=tx.Items.Where(static row=>row.Active);}
    public void RemoveListed(RelationShopDatabase.TypedTransaction tx,Item[] rows){tx.Items=tx.Items.Except(rows);}
    public void AddOrderedToDatabase(RelationShopDatabase db,Item[] rows){db.Items=db.Items.Union(rows.OrderBy(row=>{this.KeyCalls++;return row.Key;}));}
    public void AddCompound(Func<RelationShopDatabase.TypedTransaction> receiver,Func<IEnumerable<Item>> rows){receiver().Items += rows();}
    public void RemoveCompound(RelationShopDatabase.TypedTransaction tx,Item first,Item second){tx.Items -= [first,second];}
    public void KeepCompound(RelationShopDatabase.TypedTransaction tx,Item[] rows){tx.Items &= rows;}
    public void UpdateTags(RelationShopDatabase db,Tag[] rows){db.Tags += rows;db.Tags -= [new("skip")];db.Tags &= [new("keep")];}
    public void UpdateTags(RelationShopDatabase.TypedTransaction tx,Tag[] rows){tx.Tags += rows;tx.Tags -= [new("keep")];tx.Tags &= [new("next")];}
}
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class RuntimeWriter{
    public long UpdateFromOwnKeys(Table<int,Item> table,Func<Item,Item> update)=>
        table.UpdateRange(((IEnumerable<Item>)table).Select(static row=>row.Key).Concat(new[]{1,99}),update);
    public int KeyCalls;
    public void AddOrdered(RelationShopDatabase.TypedTransaction tx,Item[] rows){tx.Items=tx.Items.Union(rows.OrderBy(row=>{this.KeyCalls++;return row.Key;}));}
    public void ReplaceOrdered(RelationShopDatabase.TypedTransaction tx,Item[] rows){tx.Items=new(rows.OrderBy(row=>{this.KeyCalls++;return row.Name;}).Distinct());}
    public void KeepActive(RelationShopDatabase.TypedTransaction tx){tx.Items=tx.Items.Where(static row=>row.Active);}
    public void RemoveListed(RelationShopDatabase.TypedTransaction tx,Item[] rows){tx.Items=tx.Items.Except(rows);}
    public void AddOrderedToDatabase(RelationShopDatabase db,Item[] rows){db.Items=db.Items.Union(rows.OrderBy(row=>{this.KeyCalls++;return row.Key;}));}
    public void AddCompound(Func<RelationShopDatabase.TypedTransaction> receiver,Func<IEnumerable<Item>> rows){receiver().Items += rows();}
    public void RemoveCompound(RelationShopDatabase.TypedTransaction tx,Item first,Item second){tx.Items -= [first,second];}
    public void KeepCompound(RelationShopDatabase.TypedTransaction tx,Item[] rows){tx.Items &= rows;}
    public void UpdateTags(RelationShopDatabase db,Tag[] rows){db.Tags += rows;db.Tags -= [new("skip")];db.Tags &= [new("keep")];}
    public void UpdateTags(RelationShopDatabase.TypedTransaction tx,Tag[] rows){tx.Tags += rows;tx.Tags -= [new("keep")];tx.Tags &= [new("next")];}
}

public sealed class RelationalAssignmentRewriteTests{
    private static readonly Item A=new(1,"a",true),B=new(2,"b",false),C=new(3,"c",true),D=new(4,"d",true);

    private static async Task<Item[]> Run(RelationShopDatabase db,Action? step=null){
        step?.Invoke();
        await using var read=await db.BeginReadOnlyTransactionAsync();
        var rows=read.Items.OrderBy(static row=>row.Key).ToArray();
        await read.CommitAsync();
        return rows;
    }

    private static DatabaseContainerOptions Options()=>DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};

    private sealed class RowOperationDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,Item> Items=>this.Table<int,Item>(static row=>row.Key);
        public Action<RowChanges<Item>>? ObserveUpdate{get;set;}
        protected override void EnsureTransactionSchema()=>_=this.Items;
        protected override Action<RowChanges<TRow>>? GetTableAfterUpdate<TRow>(string name)=>
            name==nameof(this.Items)&&this.ObserveUpdate is{} notify?changes=>notify((RowChanges<Item>)(object)changes):null;
    }

    [Fact]
    public async Task UpdateRangeReadsItsOwnOldKeysWithOrWithoutExpansion(){
        await Check(true);
        await Check(false);

        static async Task Check(bool expanded){
            using var database=new RowOperationDatabase(Options());
            var table=database.Items;
            table.InsertRange([A,B]);
            var swappedA=A with{Key=B.Key};
            var swappedB=B with{Key=A.Key};
            var originalRows=new List<Item>();
            var notifications=0;
            database.ObserveUpdate=changes=>{
                notifications++;
                Assert.Equal(new[]{A,B},changes.Deleted.OrderBy(static row=>row.Key));
                Assert.Equal(new[]{swappedB,swappedA},changes.Inserted.OrderBy(static row=>row.Key));
            };
            await using(var scope=await database.BeginTransactionScopeAsync()){
                var rows=database.GetTransactionCollection(scope,table);
                Item Update(Item row){
                    originalRows.Add(row);
                    return row with{Key=row.Key==A.Key?B.Key:A.Key};
                }
                var count=expanded?new RewrittenWriter().UpdateFromOwnKeys(rows,Update):new RuntimeWriter().UpdateFromOwnKeys(rows,Update);
                Assert.Equal(2L,count);
                Assert.Equal(new[]{A,B},originalRows.OrderBy(static row=>row.Key));
                Assert.Equal(1,notifications);
                Assert.Equal(swappedA,rows[B.Key]);
                Assert.Equal(swappedB,rows[A.Key]);
                await scope.CommitAsync();
            }
            Assert.Equal(swappedA,table[B.Key]);
            Assert.Equal(swappedB,table[A.Key]);
        }
    }

    [Fact]
    public async Task CompoundAssignmentsPreserveEvaluationAndResultsWithOrWithoutExpansion(){
        var rewritten=new RewrittenWriter();var runtime=new RuntimeWriter();
        using var first=new RelationShopDatabase(Options());using var second=new RelationShopDatabase(Options());
        var trace=new List<string>();
        IEnumerable<Item> Rows(){
            trace.Add("enumerate");yield return A;yield return B;yield return C;
        }
        RelationShopDatabase.TypedTransaction Receiver(RelationShopDatabase.TypedTransaction tx){trace.Add("receiver");return tx;}
        IEnumerable<Item> Right(){trace.Add("right");return Rows();}
        var actual=await Run(first,()=>{using var tx=first.BeginTransaction();rewritten.AddCompound(()=>Receiver(tx),Right);tx.Commit();});
        Assert.Equal(new[]{"receiver","right","enumerate"},trace);
        trace.Clear();
        Assert.Equal(actual,await Run(second,()=>{using var tx=second.BeginTransaction();runtime.AddCompound(()=>Receiver(tx),Right);tx.Commit();}));
        Assert.Equal(new[]{"receiver","right","enumerate"},trace);
        Assert.Equal(await Run(first,()=>{using var tx=first.BeginTransaction();rewritten.RemoveCompound(tx,B,C with{Name="different"});tx.Commit();}),
            await Run(second,()=>{using var tx=second.BeginTransaction();runtime.RemoveCompound(tx,B,C with{Name="different"});tx.Commit();}));
        Assert.Equal(new[]{C},await Run(first,()=>{using var tx=first.BeginTransaction();rewritten.KeepCompound(tx,[C,D]);tx.Commit();}));
        Assert.Equal(new[]{C},await Run(second,()=>{using var tx=second.BeginTransaction();runtime.KeepCompound(tx,[C,D]);tx.Commit();}));
        rewritten.UpdateTags(first,[new("keep"),new("skip"),new("keep")]);
        runtime.UpdateTags(second,[new("keep"),new("skip"),new("keep")]);
        Assert.Equal(new[]{new Tag("keep")},first.Tags.ToArray());
        Assert.Equal(first.Tags.ToArray(),second.Tags.ToArray());
        await Run(first,()=>{using var tx=first.BeginTransaction();rewritten.UpdateTags(tx,[new("next"),new("other")]);tx.Commit();});
        await Run(second,()=>{using var tx=second.BeginTransaction();runtime.UpdateTags(tx,[new("next"),new("other")]);tx.Commit();});
        Assert.Equal(new[]{new Tag("next")},first.Tags.ToArray());
        Assert.Equal(first.Tags.ToArray(),second.Tags.ToArray());
    }

    [Fact]
    public async Task RewrittenAndRuntimeAssignmentsLeaveTheSameRowsAndTheRewriteDropsOrdering(){
        var rewritten=new RewrittenWriter();var runtime=new RuntimeWriter();
        using var first=new RelationShopDatabase(Options());using var second=new RelationShopDatabase(Options());
        async Task Both(Action left,Action right,Item[] expected){
            Assert.Equal(expected,await Run(first,left));
            Assert.Equal(expected,await Run(second,right));
        }
        await Both(()=>{using var tx=first.BeginTransaction();rewritten.AddOrdered(tx,[C,A,B]);tx.Commit();},
            ()=>{using var tx=second.BeginTransaction();runtime.AddOrdered(tx,[C,A,B]);tx.Commit();},new[]{A,B,C});
        await Both(()=>{using var tx=first.BeginTransaction();rewritten.KeepActive(tx);tx.Commit();},
            ()=>{using var tx=second.BeginTransaction();runtime.KeepActive(tx);tx.Commit();},new[]{A,C});
        await Both(()=>{using var tx=first.BeginTransaction();rewritten.RemoveListed(tx,[C,A with{Name="other"}]);tx.Commit();},
            ()=>{using var tx=second.BeginTransaction();runtime.RemoveListed(tx,[C,A with{Name="other"}]);tx.Commit();},new[]{A});
        await Both(()=>{using var tx=first.BeginTransaction();rewritten.ReplaceOrdered(tx,[D,A with{Name="a2"},D]);tx.Commit();},
            ()=>{using var tx=second.BeginTransaction();runtime.ReplaceOrdered(tx,[D,A with{Name="a2"},D]);tx.Commit();},new[]{A with{Name="a2"},D});
        rewritten.AddOrderedToDatabase(first,[B]);runtime.AddOrderedToDatabase(second,[B]);
        Assert.Equal(await Run(first),await Run(second));
        // 代入先は集合なので、書き換えた経路は右辺の並べ替えを取り除く(鍵を求める関数を呼ばない)。実行時の経路は並べ替えを実行する。
        Assert.Equal(0,rewritten.KeyCalls);
        Assert.True(runtime.KeyCalls>0);
    }

    [Fact]
    public async Task RewrittenUnionStillRejectsAConflictingRowAndWritesNothing(){
        var rewritten=new RewrittenWriter();
        using var db=new RelationShopDatabase(Options());
        await Run(db,()=>{using var tx=db.BeginTransaction();rewritten.AddOrdered(tx,[A,B]);tx.Commit();});
        await using(var tx=await db.BeginTransactionAsync()){
            DatabaseAssertions.Throws<PrimaryKeyViolationException>(()=>rewritten.AddOrdered(tx,[C,A with{Name="conflict"}]));
            await tx.CommitAsync();
        }
        Assert.Equal(new[]{A,B},await Run(db));
    }
}
