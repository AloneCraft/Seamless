using Seamless.Collections.Tsavorite;
using Seamless.Execution;
using Seamless.Transactions.Collections;
using Row=(int Id,long Value,string Name);
using Store=Seamless.Execution.Store;
namespace Seamless.Transactions.Tests;

/// <summary>保存点へ戻した中身を、保存点ごとに全件を写す方式と突き合わせる。</summary>
public sealed class TransactionChangeMap{
    // 退避なし、保存点を開いた途中での退避、最初からの退避を通る上限。
    public static TheoryData<bool,long> Limits=>new(){{false,1<<20},{false,3000},{false,1200},{false,1},{true,1<<20},{true,9000},{true,4000},{true,1}};

    [Theory,MemberData(nameof(Limits))]
    public void RandomPointsMatchCopies(bool graph,long limit){
        for(var seed=0;seed<60;seed++){
            using var resources=Scope(64<<20,64<<20);
            if(graph){resources.Codecs.UseRecordGraphSerialization(resources.Budget);}
            var random=new Random(seed);
            using(var actual=new TransactionChangeSet<int,Row>(resources,limit)){
                var expected=new TransactionChangeSet<int,Row>(resources,limit);
                var points=new List<(TransactionChangeSet<int,Row>.UndoPoint Point,TransactionChangeSet<int,Row> Copy)>();
                for(var step=0;step<150;step++){
                    var key=random.Next(20);
                    var index=random.Next(points.Count+1)-1;
                    switch(random.Next(10)){
                        case 0:case 1:points.Add((actual.CreateUndoPoint(),expected.CreateSnapshot()));break;
                        case 2 when index>=0:
                            points[index].Point.Dispose();points[index].Copy.Dispose();points.RemoveAt(index);
                            break;
                        case 3 when index>=0:
                            actual.RollbackToUndoPoint(points[index].Point);
                            expected.Dispose();expected=points[index].Copy.CreateSnapshot();
                            for(var last=points.Count-1;last>index;last--){points[last].Point.Dispose();points[last].Copy.Dispose();points.RemoveAt(last);}
                            break;
                        case 4:Write(key,new(true,default));break;
                        default:Write(key,new(false,(key,step,new string('x',random.Next(12)))));break;
                    }
                    Assert.Equal(expected.Enumerate(),actual.Enumerate());
                    Assert.Equal(expected.IsEmpty,actual.IsEmpty);
                    Assert.Equal(expected.TryGetValue(key,out var left),actual.TryGetValue(key,out var right));
                    Assert.Equal(left,right);
                }
                foreach(var point in points){point.Point.Dispose();point.Copy.Dispose();}
                expected.Dispose();
                void Write(int target,TransactionChange<Row> change){actual.Set(target,change);expected.Set(target,change);}
            }
            Assert.Equal(0,resources.Budget.MemoryBytes);Assert.Equal(0,resources.Budget.TemporaryStorageBytes);
        }
    }

    [Theory,InlineData(1<<20),InlineData(3000),InlineData(1)]
    public async Task RandomTransactionsMatchCopies(long limit){
        for(var seed=0;seed<40;seed++){
            using var resources=Scope(64<<20,64<<20);
            await using var owner=new TransactionCoordinator();
            var tables=new ITransactionalTable<int,Row>[3];var copies=new CopiedTable[3];
            for(var id=0;id<3;id++){
                var data=new Dictionary<int,Row>();
                tables[id]=new TransactionalTable<int,Row>(0,id,"undo-"+id,resources,limit,key=>(data.TryGetValue(key,out var row),row),(key,row)=>data[key]=row,key=>data.Remove(key),static row=>row.Id,()=>data);
                copies[id]=new(id+10,resources,limit);
                owner.Register(tables[id]);owner.Register(copies[id]);
            }
            await Compare(owner,tables,copies,new(seed));
        }
    }

    [Theory,InlineData(1<<20),InlineData(3000),InlineData(1)]
    public async Task RandomVersionedTransactionsMatchCopies(long limit){
        for(var seed=0;seed<12;seed++){
            using var resources=Scope(128<<20,64<<20);
            using var store=Store.CreateMemory(new StoreLimits{MemoryBytes=64L<<20,DiskBytes=32L<<20},parentBudget:resources.Budget);
            await using var owner=new TransactionCoordinator(null,null,null,new(){Concurrency=TransactionConcurrencyMode.Optimistic,ParentBudget=resources.Budget,
                History=new(){MaxRetainedMemoryBytes=4<<20,MaxRetainedStorageBytes=8<<20,MaxMetadataBytes=4<<20,MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=64<<10,MaintenanceWaitTimeout=TimeSpan.FromSeconds(3)}});
            var tables=new ITransactionalTable<int,Row>[3];var copies=new CopiedTable[3];
            for(var id=0;id<3;id++){
                var history=store.CreateTsavoriteHistory("undo-"+id,new(){IndexSize=64,PageSize=4096,SegmentSize=1<<16,LogMemorySize=1<<16},VersionedTransactionalTable<int,Row>.StorageIdentity("undo-"+id,VersionedRecordEncoding.Canonical));
                tables[id]=new VersionedTransactionalTable<int,Row>(0,id,"undo-"+id,history,resources,limit,static row=>row.Id);
                copies[id]=new CopiedVersions(id+10,resources,limit);
                owner.Register(tables[id]);owner.Register(copies[id]);
            }
            await Compare(owner,tables,copies,new(seed));
            foreach(var table in tables){((IDisposable)table).Dispose();}
        }
    }

    /// <summary>表と、中身を写す参加者へ同じ操作をして、毎回、未確定の変更を並びまで比べる。</summary>
    private static async Task Compare(TransactionCoordinator owner,ITransactionalTable<int,Row>[] tables,CopiedTable[] copies,Random random){
        for(var round=0;round<3;round++){
            await using var root=await owner.BeginAsync();
            var scopes=new Stack<TransactionScope>([root]);var names=new List<string>();
            for(var step=0;step<100;step++){
                var scope=scopes.Peek();var table=random.Next(3);var rows=tables[table].For(scope);var copy=copies[table];
                var key=random.Next(16);var name="point-"+random.Next(3);
                switch(random.Next(14)){
                    case 0:case 1:scope.CreateSavepoint(name);names.Add(name);break;
                    case 2 when names.Contains(name):scope.ReleaseSavepoint(name);names.RemoveAt(names.LastIndexOf(name));break;
                    case 3:case 4:
                        if(!names.Contains(name)){Assert.Throws<KeyNotFoundException>(()=>scope.RollbackToSavepoint(name));break;}
                        scope.RollbackToSavepoint(name);
                        if(random.Next(2)==0){scope.RollbackToSavepoint(name);}
                        names.RemoveRange(names.LastIndexOf(name)+1,names.Count-names.LastIndexOf(name)-1);
                        break;
                    case 5 when scopes.Count<4:scopes.Push(scope.BeginNested());break;
                    case 6 when scopes.Count>1:await scopes.Pop().CommitAsync();break;
                    case 7:
                        // 文の途中の失敗は、文の始めまで戻す。
                        Assert.Throws<FormatException>(()=>rows.InsertRange(Failing(rows,step)));
                        break;
                    case 8:foreach(var target in new[]{key,key+1}){if(rows.Delete(target)){copy.Set(scope,target,new(true,default));}}break;
                    case 9:case 10:
                        if(rows.ContainsKey(key)){break;}
                        rows.Insert((key,step,"insert"));copy.Set(scope,key,new(false,(key,step,"insert")));
                        break;
                    default:
                        if(rows.Update(key,row=>(row.Id,row.Value+step,"update"))){copy.Set(scope,key,new(false,rows[key]));}
                        break;
                }
                scope=scopes.Peek();
                for(var index=0;index<3;index++){
                    var changes=new List<(int,bool,Row)>();
                    tables[index].For(scope).VisitFinalChanges((changed,_,after)=>changes.Add((changed,!after.Found,after.Row)));
                    Assert.Equal(copies[index].Pending(scope),changes);
                }
            }
            while(scopes.Count>1){await scopes.Pop().CommitAsync();}
            if(random.Next(3)==0){await root.RollbackAsync();}else{await root.CommitAsync();}
            await using var current=await owner.BeginAsync();
            for(var index=0;index<3;index++){Assert.Equal(copies[index].Data.Values.OrderBy(static row=>row.Id),tables[index].For(current).OrderBy(static row=>row.Id));}
        }
        static IEnumerable<Row> Failing(TransactionCollection<int,Row> rows,int step){
            yield return (100+step,step,"failed");
            throw new FormatException();
        }
    }

    [Theory,InlineData(false),InlineData(true)]
    public void RetainedValuesUseTheBudget(bool graph){
        using var resources=Scope(16<<20,0);
        if(graph){resources.Codecs.UseRecordGraphSerialization(resources.Budget);}
        using var changes=new TransactionChangeSet<int,Row>(resources,8<<20);
        for(var key=0;key<100;key++){changes.Set(key,new(false,(key,1,"0123456789")));}
        var before=resources.Budget.MemoryBytes;
        using(var outer=changes.CreateUndoPoint()){
            var opened=resources.Budget.MemoryBytes;Assert.InRange(opened-before,1,256);
            changes.Set(0,new(false,(0,2,"0123456789")));
            var one=resources.Budget.MemoryBytes-opened;Assert.True(one>0);
            // 同じ行の上書きと、保存点の後に増えた行は、記録を増やさない。
            changes.Set(0,new(false,(0,3,"0123456789")));Assert.Equal(opened+one,resources.Budget.MemoryBytes);
            for(var key=1;key<100;key++){using var statement=changes.CreateUndoPoint();changes.Set(key,new(false,(key,2,"0123456789")));}
            Assert.Equal(opened+one*100,resources.Budget.MemoryBytes);
            // 予算を使い切っていても戻せる。
            using(resources.Budget.ReserveMemory(resources.Budget.AvailableMemoryBytes)){changes.RollbackToUndoPoint(outer);}
            Assert.Equal(opened,resources.Budget.MemoryBytes);
        }
        Assert.Equal(before,resources.Budget.MemoryBytes);Assert.All(changes.Enumerate(),static pair=>Assert.Equal(1,pair.Value.Record.Value));
    }

    [Theory,InlineData(false),InlineData(true)]
    public void FailedSpillKeepsPointsAndValues(bool graph){
        using var resources=Scope(16<<20,0);
        if(graph){resources.Codecs.UseRecordGraphSerialization(resources.Budget);}
        using var changes=new TransactionChangeSet<int,Row>(resources,6000);
        for(var key=0;key<4;key++){changes.Set(key,new(false,(key,1,"")));}
        using var outer=changes.CreateUndoPoint();changes.Set(0,new(false,(0,2,"")));changes.Set(4,new(false,(4,2,"")));
        using var inner=changes.CreateUndoPoint();changes.Set(0,new(false,(0,3,"")));changes.Set(4,new(true,default));
        var expected=changes.Enumerate().ToArray();var used=resources.Budget.MemoryBytes;
        Assert.Throws<ResourceLimitException>(()=>changes.Set(1,new(false,(1,9,new string('x',5000)))));
        Assert.Equal(expected,changes.Enumerate());Assert.Equal(used,resources.Budget.MemoryBytes);
        changes.RollbackToUndoPoint(inner);Assert.Equal([2L,1L,1L,1L,2L],changes.Enumerate().Select(static pair=>pair.Value.Record.Value));
        changes.RollbackToUndoPoint(outer);Assert.Equal([1L,1L,1L,1L],changes.Enumerate().Select(static pair=>pair.Value.Record.Value));
    }

    [Theory,InlineData(false),InlineData(true)]
    public void EnumerationContinuesAcrossSpillAndStopsAtRewind(bool graph){
        using var resources=Scope(16<<20,16<<20);
        if(graph){resources.Codecs.UseRecordGraphSerialization(resources.Budget);}
        using var changes=new TransactionChangeSet<int,Row>(resources,20000);
        for(var key=0;key<20;key++){changes.Set(key,new(false,(key,1,"")));}
        using var point=changes.CreateUndoPoint();
        var visited=new List<int>();
        // 読んだ行を大きくして、途中で退避させる。
        foreach(var pair in changes.Enumerate()){visited.Add(pair.Key);changes.Set(pair.Key,new(false,(pair.Key,2,new string('x',400))));}
        Assert.Equal(Enumerable.Range(0,20),visited);Assert.True(resources.Budget.TemporaryStorageBytes>0);
        Assert.All(changes.Enumerate(),static pair=>Assert.Equal(2,pair.Value.Record.Value));
        Assert.Throws<InvalidOperationException>(()=>{foreach(var _ in changes.Enumerate()){changes.RollbackToUndoPoint(point);}});
        Assert.All(changes.Enumerate(),static pair=>Assert.Equal(1,pair.Value.Record.Value));
    }

    [Fact]
    public async Task SingleRowStatementsDoNotCopyPendingRows(){
        using var resources=Scope(64<<20,0);await using var owner=new TransactionCoordinator();var data=new Dictionary<int,Row>();
        for(var key=0;key<2000;key++){data.Add(key,(key,0,"name"));}
        var table=new TransactionalTable<int,Row>(0,1,"undo-single",resources,64<<20,key=>(data.TryGetValue(key,out var row),row),(key,row)=>data[key]=row,key=>data.Remove(key),static row=>row.Id,()=>data);
        owner.Register(table);
        await using(var tx=await owner.BeginAsync()){
            var rows=table.For(tx);
            for(var key=0;key<1999;key++){Assert.True(rows.Update(key,static row=>row with{Value=1}));}
            var pending=resources.Budget.MemoryBytes;
            Assert.True(rows.Update(1999,static row=>row with{Value=1}));
            // 写す方式では、最後の1行のために未確定の行の全部と同じ大きさを使う。
            Assert.InRange(resources.Budget.PeakMemoryBytes,pending,pending+pending/4);
            await tx.CommitAsync();
        }
        Assert.All(data.Values,static row=>Assert.Equal(1,row.Value));Assert.Equal(0,resources.Budget.MemoryBytes);
    }

    private static ExecutionScope Scope(long memory,long storage){
        var root=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated test root.");
        return new(new(){TemporaryDirectory=Path.Combine(root,"undo-"+Guid.NewGuid().ToString("N")),MemoryLimitBytes=memory,TemporaryStorageLimitBytes=storage});
    }

    /// <summary>独自の参加者。保存点では <see cref="ITransactionChanges.CreateSnapshot"/> で全件を写す。</summary>
    private class CopiedTable(int id,ExecutionScope resources,long limit):ITransactionParticipant{
        protected ExecutionScope Resources{get;}=resources;
        protected long Limit{get;}=limit;
        internal SortedDictionary<int,Row> Data{get;}=[];
        public int Partition=>0;
        public int TableId=>id;
        public string CodecIdentity=>"undo-copied";
        public virtual ITransactionChanges CreateChanges()=>new CopiedChanges(this,new(this.Resources,this.Limit));
        public void Replay(WalEntry entry)=>throw new NotSupportedException();
        internal void Set(TransactionScope scope,int key,TransactionChange<Row> change)=>scope.Use<bool,CopiedChanges>(this,changes=>{changes.Stored.Set(key,change);return true;});
        internal List<(int,bool,Row)> Pending(TransactionScope scope)=>scope.Use<List<(int,bool,Row)>,CopiedChanges>(this,
            static changes=>changes.Stored.Enumerate().Select(static pair=>(pair.Key,pair.Value.Deleted,pair.Value.Record)).ToList());
    }
    private sealed class CopiedVersions(int id,ExecutionScope resources,long limit):CopiedTable(id,resources,limit),IVersionedTransactionParticipant{
        public long RecoveredVersion=>0;
        public override ITransactionChanges CreateChanges()=>throw new NotSupportedException();
        public IVersionedTransactionChanges CreateChanges(TransactionContext context)=>new CopiedChanges(this,new(this.Resources,this.Limit));
        public void Replay(WalEntry entry,TransactionInstallationContext context)=>throw new NotSupportedException();
    }
    private sealed class CopiedChanges(CopiedTable table,TransactionChangeSet<int,Row> stored):IVersionedTransactionChanges{
        internal TransactionChangeSet<int,Row> Stored{get;}=stored;
        public ITransactionChanges CreateSnapshot()=>new CopiedChanges(table,this.Stored.CreateSnapshot());
        public IReadOnlyList<WalEntry> Encode()=>[];
        public void Apply(){
            foreach(var pair in this.Stored.Enumerate()){if(pair.Value.Deleted){table.Data.Remove(pair.Key);}else{table.Data[pair.Key]=pair.Value.Record;}}
        }
        public ValueTask<PreparedTransactionParticipant> PrepareAsync(TransactionPreparationContext context,CancellationToken cancellationToken)=>ValueTask.FromResult<PreparedTransactionParticipant>(new Preparation());
        public void Install(TransactionInstallationContext context,PreparedTransactionParticipant preparation)=>this.Apply();
        public void Dispose()=>this.Stored.Dispose();
        private sealed class Preparation:PreparedTransactionParticipant{
            public override long MutationCount=>0;
            public override IEnumerable<WalEntry> Entries=>[];
            public override void Dispose(){}
        }
    }
}
