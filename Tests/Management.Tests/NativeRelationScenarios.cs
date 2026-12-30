using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Transactions;

namespace Management.Tests;

public sealed class NativeRelationScenarios{
    // 複合キー(Tenant・Id)の列を nameof で明示する例。表ごとに行型を分け、入口は生成器が自動で宣言する。
    internal const string Composite="""
        using Seamless.Database;
        namespace Shapes{
        internal static partial class DatabaseGenerator;
        public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables{
            public partial struct As{[Key,ForeignKey<Bs>(nameof(Bs.Tenant))] public partial int Tenant{get;}[Key] public partial int Id{get;}[ForeignKey<Bs>(nameof(Bs.Id))] public partial int Other{get;}}
            public partial struct Bs{[Key,ForeignKey<Nested.Cs>(nameof(Nested.Cs.Tenant))] public partial int Tenant{get;}[Key] public partial int Id{get;}[ForeignKey<Nested.Cs>(nameof(Nested.Cs.Id))] public partial int Other{get;}}
        }
        namespace Tables.Nested{
            public partial struct Cs{[Key,ForeignKey<As>(nameof(As.Tenant))] public partial int Tenant{get;}[Key] public partial int Id{get;}[ForeignKey<As>(nameof(As.Id))] public partial int Other{get;}}
        }
        }
        """;
    private static DatabaseContainerOptions Options()=>new(){IndexSize=1024,PageSize=1<<20,SegmentSize=1<<24,MemorySize=1<<24,TemporaryDirectory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"))};
    private static (AssemblyLoadContext Context,System.Reflection.Assembly Assembly) Load(string source){var compiled=new RuntimeCompiler().Compile(new("1",[new("shape.cs",source)],[]));Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");var context=new AssemblyLoadContext("Shape_"+Guid.NewGuid(),true);return(context,context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes)));}
    // 自己参照にする(As の AB が As を指す)。
    private static string SelfReference(string source)=>source.Replace("[ForeignKey<Bs>(Name=\"AB\")]","[ForeignKey<As>(Name=\"AB\",Parent=\"Parent\",Children=\"Children\")]",StringComparison.Ordinal);
    [Fact]public async Task BatchInsertDefersSelfReferenceAndMultiTableCycles(){
        const string actions="""
            namespace Relations{
                public static class BatchWrites{
                    public static void AddToDatabase(Db db,Tables.As[] rows)=>db.As.InsertRange(rows);
                    public static void AddToTransaction(Db.TypedTransaction tx,Tables.As[] a,Tables.Bs[] b){
                        tx.As.InsertRange(a);
                        tx.Bs.InsertRange(b);
                    }
                }
            }
            """;
        var self=Load(SelfReference(NativeRelations.Source)+actions);
        var cycle=Load(NativeRelations.Source+actions);
        try{
            using(var database=(DatabaseContainer)Activator.CreateInstance(self.Assembly.GetType("Relations.Db")!,Options())!){
                var rows=Rows(self.Assembly,"As",(1,2),(2,1));
                CompiledFixtureCall.Invoke(self.Assembly.GetType("Relations.BatchWrites")!.GetMethod("AddToDatabase")!,null,[database,rows]);
                Assert.Equal(2,(int)((dynamic)database).As.Count);
            }
            using var explicitDatabase=(DatabaseContainer)Activator.CreateInstance(cycle.Assembly.GetType("Relations.Db")!,Options())!;
            dynamic db=explicitDatabase;
            var apply=cycle.Assembly.GetType("Relations.BatchWrites")!.GetMethod("AddToTransaction")!;
            dynamic successful=await db.BeginTransactionAsync();
            try{
                apply.Invoke(null,[(object)successful,Rows(cycle.Assembly,"As",(1,2)),Rows(cycle.Assembly,"Bs",(2,1))]);
                await successful.CommitAsync();
            }finally{await successful.DisposeAsync();}
            dynamic failing=await db.BeginTransactionAsync();
            try{
                apply.Invoke(null,[(object)failing,Rows(cycle.Assembly,"As",(3,4)),Rows(cycle.Assembly,"Bs",(4,99))]);
                await Assert.ThrowsAsync<ForeignKeyViolationException>(async()=>await failing.CommitAsync());
            }finally{await failing.DisposeAsync();}
            Assert.Equal(1,(int)db.As.Count);
            Assert.Equal(1,(int)db.Bs.Count);
        }finally{self.Context.Unload();cycle.Context.Unload();}

        static Array Rows(global::System.Reflection.Assembly assembly,string table,params (int Id,int Other)[] input){
            var result=Array.CreateInstance(assembly.GetType("Relations.Tables."+table)!,input.Length);
            for(var index=0;index<input.Length;index++){
                result.SetValue(NativeRelations.Row(assembly,table,input[index].Id,input[index].Other),index);
            }
            return result;
        }
    }
    [Fact]public void CompositeThreeCycleAndSavepoint(){
        var loaded=Load(Composite);try{
            var options=Options();
            using var database=(DatabaseContainer)Activator.CreateInstance(loaded.Assembly.GetType("Shapes.Db")!,options)!;dynamic db=database;
            dynamic row(string table,int id,int other,int tenant=3)=>Activator.CreateInstance(loaded.Assembly.GetType("Shapes.Tables."+table)!,key(table,id,tenant),other)!;
            dynamic key(string table,int id,int tenant=3)=>Activator.CreateInstance(loaded.Assembly.GetType("Shapes.Keys."+table)!,tenant,id)!;
            using(var tx=database.BeginTransaction()){db.As.Insert(row("As",1,2));db.Bs.Insert(row("Bs",2,3));db.Nested.Cs.Insert(row("Nested.Cs",3,1));tx.Commit();}
            using(var tx=database.BeginTransaction()){tx.CreateSavepoint("unchanged");db.Nested.Cs.Delete(key("Nested.Cs",3));tx.RollbackToSavepoint("unchanged");tx.Commit();}
            DatabaseAssertions.Throws<ForeignKeyViolationException>(()=>{db.As.Insert(row("As",8,2,4));});
            using(var tx=database.BeginTransaction()){Assert.True((bool)db.As.Replace(key("As",1),row("As",7,2)));Assert.True((bool)db.Nested.Cs.Replace(key("Nested.Cs",3),row("Nested.Cs",3,7)));tx.Commit();}
            using(var tx=database.BeginTransaction()){db.As.Delete(key("As",7));db.Bs.Delete(key("Bs",2));db.Nested.Cs.Delete(key("Nested.Cs",3));tx.Commit();}
            Assert.Equal(0,(int)db.As.Count+(int)db.Bs.Count+(int)db.Nested.Cs.Count);
        }finally{loaded.Context.Unload();}
    }
    [Fact]public async Task ConcurrentChildInsertPreventsParentDelete(){
        var loaded=Load(SelfReference(NativeRelations.Source));try{
            var options=Options() with{TransactionConcurrency=TransactionConcurrencyMode.Optimistic,TransactionHistory=new(){MaxRetainedMemoryBytes=4<<20,MaxRetainedStorageBytes=4<<20,MaxMetadataBytes=4<<20,MaintenanceReserveMemoryBytes=1<<20,MaintenanceReserveStorageBytes=4<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(5)}};
            using var database=(DatabaseContainer)Activator.CreateInstance(loaded.Assembly.GetType("Relations.Db")!,options)!;dynamic db=database;
            dynamic row(int id,int other)=>NativeRelations.Row(loaded.Assembly,"As",id,other);
            dynamic key(int id)=>NativeRelations.Key(loaded.Assembly,"As",id);
            dynamic seed=await db.BeginTransactionAsync();try{seed.As.Insert(row(1,1));await seed.CommitAsync();}finally{await seed.DisposeAsync();}
            dynamic delete=await db.BeginTransactionAsync();try{
                delete.As.Delete(key(1));Task writer;using(ExecutionContext.SuppressFlow()){writer=Task.Run(async()=>{dynamic insert=await db.BeginTransactionAsync();try{insert.As.Insert(row(2,1));await insert.CommitAsync();}finally{await insert.DisposeAsync();}});}await writer.WaitAsync(TimeSpan.FromSeconds(10));
                await Assert.ThrowsAsync<TransactionAbortedException>(async()=>{await delete.CommitAsync();});
            }finally{await delete.DisposeAsync();}
            dynamic read=await db.BeginReadOnlyTransactionAsync();try{Assert.True((bool)read.As.ContainsKey(key(1)));Assert.True((bool)read.As.ContainsKey(key(2)));}finally{await read.DisposeAsync();}
        }finally{loaded.Context.Unload();}
    }
    [Fact]public async Task OrderedTableLocksKeepDeferredValidationAndGeneratedNavigationInOneTransaction(){
        // 外部キーのたどりは外部キーの名前で作る。AB は As(子)→Bs(親)。子の行から親へ row.AB(q)、親の行から子の一覧へ row.AB(q)。
        var source=NativeRelations.Source+"""
            namespace Relations{
                public static class NavigationProbe{
                    public static int ParentId(Tables.As row,Db.IReader q)=>row.AB(q).Id;
                    public static int ChildCount(Tables.Bs row,Db.IReader q)=>row.AB(q).Count;
                }
            }
            """;
        var loaded=Load(source);
        try{
            using var database=(DatabaseContainer)Activator.CreateInstance(loaded.Assembly.GetType("Relations.Db")!,Options())!;
            dynamic db=database;
            dynamic A(int id,int other)=>NativeRelations.Row(loaded.Assembly,"As",id,other);
            dynamic B(int id,int other)=>NativeRelations.Row(loaded.Assembly,"Bs",id,other);
            dynamic KeyA(int id)=>NativeRelations.Key(loaded.Assembly,"As",id);
            dynamic KeyB(int id)=>NativeRelations.Key(loaded.Assembly,"Bs",id);
            var probe=loaded.Assembly.GetType("Relations.NavigationProbe")!;
            var seed=await db.BeginTransactionAsync(new string[0],new[]{"Bs","As"});
            try{
                seed.As.Insert(A(1,2));
                var missing=Assert.Throws<global::System.Reflection.TargetInvocationException>(()=>probe.GetMethod("ParentId")!.Invoke(null,[(object)A(1,2),(object)seed]));
                Assert.IsType<KeyNotFoundException>(missing.InnerException);
                seed.Bs.Insert(B(2,1));
                Assert.Equal(2,probe.GetMethod("ParentId")!.Invoke(null,[(object)A(1,2),(object)seed]));
                Assert.Equal(1,probe.GetMethod("ChildCount")!.Invoke(null,[(object)B(2,1),(object)seed]));
                await seed.CommitAsync();
            }finally{await seed.DisposeAsync();}
            dynamic keep=await db.BeginTransactionAsync(new[]{"Bs"},new[]{"As"});
            try{
                keep.As.Insert(A(3,99));
                keep.As.Delete(KeyA(3));
                using var cancel=new CancellationTokenSource();
                Task waiter;var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using(ExecutionContext.SuppressFlow()){
                    waiter=Task.Run(async()=>{
                        started.SetResult();
                        dynamic other=await db.BeginTransactionAsync(new string[0],new[]{"Bs"},cancel.Token);
                        await other.DisposeAsync();
                    });
                }
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await waiter.WaitAsync(TimeSpan.FromSeconds(10)));
                await keep.CommitAsync();
            }finally{await keep.DisposeAsync();}
            dynamic invalid=await db.BeginTransactionAsync(new string[0],new[]{"Bs"});
            try{
                invalid.Bs.Delete(KeyB(2));
                await Assert.ThrowsAsync<ForeignKeyViolationException>(async()=>await invalid.CommitAsync());
            }finally{await invalid.DisposeAsync();}
            Assert.True((bool)db.Bs.ContainsKey(KeyB(2)));
            Assert.False((bool)db.As.ContainsKey(KeyA(3)));
        }finally{loaded.Context.Unload();}
    }
    [Fact]public void UnpublishedSnapshotCannotBypassRelations(){
        var loaded=Load(NativeRelations.Source);try{
            using var database=(DatabaseContainer)Activator.CreateInstance(loaded.Assembly.GetType("Relations.Db")!,Options() with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1})!;dynamic db=database;dynamic row=NativeRelations.Row(loaded.Assembly,"As",1,99);
            dynamic snapshot=db.BeginUnpublishedSnapshot();try{snapshot.Insert(db.As,row);Assert.Throws<ForeignKeyViolationException>(()=>{snapshot.Complete();});}finally{snapshot.Dispose();}
        }finally{loaded.Context.Unload();}
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParentDeletionAndChildInsertionSerializeInEitherOrder(bool childFirst){
        var source=NativeRelations.Source.Replace("[ForeignKey<As>(Name=\"BA\")]","",StringComparison.Ordinal);
        var loaded=Load(source);
        try{
            using var database=(DatabaseContainer)Activator.CreateInstance(loaded.Assembly.GetType("Relations.Db")!,Options())!;
            dynamic db=database;
            dynamic KeyA(int id)=>NativeRelations.Key(loaded.Assembly,"As",id);
            dynamic KeyB(int id)=>NativeRelations.Key(loaded.Assembly,"Bs",id);
            db.Bs.Insert((dynamic)NativeRelations.Row(loaded.Assembly,"Bs",2,0));
            dynamic first=await db.BeginTransactionAsync(new string[0],new[]{childFirst?"As":"Bs"});
            try{
                Change(first,childFirst);
                var waiting=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task second;
                using(ExecutionContext.SuppressFlow()){
                    second=Task.Run(async()=>{
                        dynamic pending=db.BeginTransactionAsync(new string[0],new[]{childFirst?"Bs":"As"});
                        waiting.SetResult((bool)pending.IsCompleted);
                        dynamic tx=await pending;
                        try{
                            Change(tx,!childFirst);
                            await tx.CommitAsync();
                        }finally{await tx.DisposeAsync();}
                    });
                }
                Assert.False(await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10)));
                await first.CommitAsync();
                await Assert.ThrowsAsync<ForeignKeyViolationException>(async()=>await second.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal(childFirst,(bool)db.As.ContainsKey(KeyA(1)));
                Assert.Equal(childFirst,(bool)db.Bs.ContainsKey(KeyB(2)));
            }finally{await first.DisposeAsync();}

            void Change(dynamic tx,bool insert){
                if(insert){tx.As.Insert((dynamic)NativeRelations.Row(loaded.Assembly,"As",1,2));}
                else{Assert.True((bool)tx.Bs.Delete(KeyB(2)));}
            }
        }finally{loaded.Context.Unload();}
    }
    [Fact]public void HundredThousandChangesCheckDistinctParentKeysAndScanChildOnce(){
        const string source="""
            using Seamless.Database;
            using System.Linq;
            namespace BulkRelations{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options){
                    public Table<Keys.Parent,Tables.Parent> Parents=>this.Table<Keys.Parent,Tables.Parent>(row=>row.Key);
                    public Table<Keys.Child,Tables.Child> Children=>this.Table<Keys.Child,Tables.Child>(row=>row.Key);
                    public void Change(int step){
                        if(step==0){
                            this.Children.InsertRange(Enumerable.Range(0,100000).Select(static id=>new Tables.Child(new Keys.Child(id),1,0)));
                            this.Parents.InsertRange(Enumerable.Range(1,3).Select(static id=>new Tables.Parent(new Keys.Parent(id))));
                        }else if(step==3){
                            this.Parents.DeleteRange([new(1),new(3)]);
                        }else{
                            this.Children.UpdateRange(Enumerable.Range(0,100000).Select(static id=>new Keys.Child(id)),
                                row=>new Tables.Child(row.Key,step==2?2:1,step));
                        }
                    }
                }
                namespace Tables{
                    public partial struct Parent{[Key]public partial int Id{get;}}
                    public partial struct Child{[Key]public partial int Id{get;}[ForeignKey<Parent>(Name="FK_Child_Parent")]public partial int ParentId{get;}public partial int Value{get;}}
                }
            }
            """;
        var loaded=Load(source);
        try{
            using var database=(DatabaseContainer)Activator.CreateInstance(loaded.Assembly.GetType("BulkRelations.Db")!,Options() with{MemorySize=64<<20,SegmentSize=64<<20})!;
            var change=CompiledFixtureCall.Bind(database.GetType().GetMethod("Change")!,wrapTargetExceptions:false);
            void CommitStep(int step){using var transaction=database.BeginTransaction();change.Invoke(database,[step]);transaction.Commit();}
            var counts=new List<RelationValidationWork>();
            database.ObserveRelationValidation=counts.Add;
            CommitStep(0);
            Assert.Equal([RelationValidationWork.ParentLookup],counts);
            counts.Clear();
            CommitStep(1);
            Assert.Empty(counts);
            CommitStep(2);
            Assert.Equal([RelationValidationWork.ParentLookup],counts);
            counts.Clear();
            CommitStep(3);
            Assert.Equal([RelationValidationWork.ChildScan],counts);
            // 全件の検査も、10万行が同じ親を指すなら親を1回だけ探す。
            counts.Clear();
            database.ValidateRelations();
            Assert.Equal([RelationValidationWork.ParentLookup],counts);
        }finally{loaded.Context.Unload();}
    }
    private sealed class ImportSource(Dictionary<string,object[]> rows,bool fail=false):IDatabaseImportSource{
        public IEnumerable<TRecord> ReadTable<TRecord>(Seamless.Database.System.Keys.DatabaseObject key){if(fail&&key.Name=="Bs"){throw new InvalidOperationException("injected import failure");}if(rows.TryGetValue(key.Name,out var values)){return values.Cast<TRecord>();}return [];}
    }
    [Fact]public void GeneratedImportDefersRelationsAcrossAllTables(){
        var loaded=Load(NativeRelations.Source);try{
            var options=Options();using var database=(DatabaseContainer)Activator.CreateInstance(loaded.Assembly.GetType("Relations.Db")!,options)!;dynamic db=database;
            var source=new Dictionary<string,object[]>{{"As",[NativeRelations.Row(loaded.Assembly,"As",1,2)]},{"Bs",[NativeRelations.Row(loaded.Assembly,"Bs",2,1)]}};
            DatabaseAssertions.Throws<InvalidOperationException>(()=>{db.ImportTables(new ImportSource(source,true));});Assert.Equal(0,(int)db.As.Count+(int)db.Bs.Count);
            db.ImportTables(new ImportSource(source));Assert.Equal(1,(int)db.As.Count);Assert.Equal(1,(int)db.Bs.Count);
        }finally{loaded.Context.Unload();}
    }
}
