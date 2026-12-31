using Seamless.Database;
namespace Management.Tests.SchemaConflict{
    internal static partial class DatabaseGenerator;
    public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
    public sealed class SchemaConflictTests{
        [Fact]
        public async Task CascadeRollsBackWhenChildWasUpdated(){
            var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
            var optimistic=DatabaseContainerOptions.OnStorage(Path.Combine(root,"concurrent")) with{
                TemporaryDirectory=Path.Combine(root,"temp"),RecordSerialization=DatabaseRecordSerialization.CanonicalV1,IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,TransactionConcurrency=Seamless.Transactions.TransactionConcurrencyMode.Optimistic,
                TransactionHistory=new(){MaxRetainedMemoryBytes=1<<20,MaxRetainedStorageBytes=8<<20,MaxMetadataBytes=2<<20,
                    MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=1<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(10)}};
            using var db=new Db(optimistic);
            try{
                await Compete(db);
                Assert.Fail("競合する連鎖削除が確定しました。");
            }catch(Seamless.Transactions.TransactionAbortedException error){
                Assert.Equal(Seamless.Transactions.TransactionAbortReason.Conflict,error.Reason);
            }
            Assert.True(Winner(db));
        }
        private static async Task Compete(Db db){
            using(var seed=db.BeginTransaction()){
                seed.Owner.Insert(new(new(8)));
                seed.Detail.Insert(new(new(1),8,57));
                seed.Note.Insert(new(new(2),8));
                seed.Line.Insert(new(new(8,9),61));
                seed.Part.Insert(new(new(5),9,8));
                seed.Commit();
            }
            using var first=db.BeginTransaction();
            first.Owner.Delete(new(8));
            if(first.Detail.Any()||first.Line.Any()||first.Part.Any()||first.Note.Single().OwnerId!=null)throw new System.InvalidOperationException("Incomplete cascade.");
            System.Threading.Tasks.Task writer;
            using(System.Threading.ExecutionContext.SuppressFlow()){
                writer=System.Threading.Tasks.Task.Run(()=>{
                    using var second=db.BeginTransaction();
                    second.Detail.Update(new(1),row=>new(new(1),row.OwnerId,73));
                    second.Commit();
                });
            }
            await writer;
            await first.CommitAsync();
        }
        private static bool Winner(Db db){
            using var read=db.BeginTransaction();
            var detail=read.Detail.Single();
            return read.Owner.Single().Id==8&&detail.OwnerId==8&&detail.Amount==73&&read.Note.Single().OwnerId==8
                &&read.Line.Single().OwnerId==8&&read.Part.Single().OwnerId==8;
        }
    }
}
namespace Management.Tests.SchemaConflict.Tables{
    public partial struct Owner{[Key]public partial int Id{get;}}
    public partial struct Detail{
        [Key]public partial int Id{get;}
        [ForeignKey<Owner>(OnDelete=ForeignKeyAction.Cascade,OnUpdate=ForeignKeyAction.Cascade)]public partial int OwnerId{get;}
        public partial int Amount{get;}
    }
    public partial struct Line{
        [Key][ForeignKey<Owner>(OnDelete=ForeignKeyAction.Cascade,OnUpdate=ForeignKeyAction.Cascade)]public partial int OwnerId{get;}
        [Key]public partial int Number{get;}
        public partial int Amount{get;}
    }
    public partial struct Part{
        [Key]public partial int Id{get;}
        [ForeignKey<Line>(nameof(Line.Number),OnDelete=ForeignKeyAction.Cascade)]public partial int Number{get;}
        [ForeignKey<Line>(nameof(Line.OwnerId),OnUpdate=ForeignKeyAction.Cascade)]public partial int OwnerId{get;}
    }
    public partial struct Note{
        [Key]public partial int Id{get;}
        [ForeignKey<Owner>(OnDelete=ForeignKeyAction.SetNull,OnUpdate=ForeignKeyAction.SetNull)]public partial int? OwnerId{get;}
    }
}
