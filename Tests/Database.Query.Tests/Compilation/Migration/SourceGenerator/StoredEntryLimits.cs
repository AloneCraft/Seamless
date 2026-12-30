using System.Runtime.Loader;
using Microsoft.CodeAnalysis;

namespace Test.SourceGenerator;

/// <summary>
/// 版の履歴を持たない表は、長いキーと行も持てることを確かめる。版の履歴を持つ表は、長さの上限を超えるものを、
/// 「同じキーがある」という違う結果にせず、理由を出して断ることを確かめる。
/// </summary>
public sealed class StoredEntryLimits{
    private const string source="""
        #nullable enable
        using System;
        using Seamless.Database;
        namespace Sample{
            internal static partial class DatabaseGenerator;
            public sealed partial class Catalog:DatabaseContainer{
                private Catalog(DatabaseContainerOptions options):base(options){}
                private static readonly DatabaseContainerOptions Large=DatabaseContainerOptions.InMemory with{
                    RecordSerialization=DatabaseRecordSerialization.CanonicalV1,PageSize=1<<26,SegmentSize=1<<27,MemorySize=1<<28,ManagedMemoryLimitBytes=2L<<30,TransactionMemoryLimit=256L<<20};
                private static readonly DatabaseContainerOptions Versions=DatabaseContainerOptions.InMemory with{
                    RecordSerialization=DatabaseRecordSerialization.CanonicalV1,TransactionConcurrency=Seamless.Transactions.TransactionConcurrencyMode.Optimistic,TransactionMemoryLimit=1<<20,
                    IndexSize=16,PageSize=4096,SegmentSize=1<<16,MemorySize=1<<16,ManagedMemoryLimitBytes=32<<20,TemporaryStorageLimitBytes=32<<20,
                    TransactionHistory=new(){MaxRetainedMemoryBytes=64<<10,MaxRetainedStorageBytes=1<<20,MaxMetadataBytes=512<<10,MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=4<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(3)}};
                // 1つの文字の列のキーは、491文字で 1022 バイトになる。
                private static readonly string LongestKey=new('k',491);
                private static readonly string TooLongKey=new('k',492);
                private static readonly string LargeBody=new('x',8_300_000);
                private static readonly string TooLargeBody=new('x',8_400_000);

                public static void Writes(){
                    using var db=new Catalog(Large);
                    db.dbo.Item.Insert(new(new(LongestKey),LargeBody));
                    db.dbo.Item.Insert(new(new(TooLongKey),""));
                    db.dbo.Item.Insert(new(new("a"),TooLargeBody));
                    db.dbo.Item.Update(new(LongestKey),row=>row with{Body=TooLargeBody});
                    Same(db.dbo.Item.Count,3);
                    Same(db.dbo.Item[new(LongestKey)].Body.Length,TooLargeBody.Length);
                    Same(db.dbo.Item[new("a")].Body.Length,TooLargeBody.Length);
                }
                public static void Transactions(){
                    using var db=new Catalog(Large);
                    using(var tx=db.BeginTransaction()){
                        tx.dbo.Item.Insert(new(new(TooLongKey),""));
                        tx.dbo.Item.Insert(new(new("large"),TooLargeBody));
                    }
                    // 確定しなかった行は残らず、次の取引は使える。
                    Same(db.dbo.Item.Count,0);
                    using(var tx=db.BeginTransaction()){
                        tx.dbo.Item.Insert(new(new(TooLongKey),""));
                        tx.dbo.Item.Insert(new(new("large"),TooLargeBody));
                        tx.Commit();
                    }
                    Same(db.dbo.Item.Count,2);
                    Same(db.dbo.Item[new("large")].Body.Length,TooLargeBody.Length);
                }
                public static void Snapshots(){
                    using(var db=new Catalog(Large)){
                        using var snapshot=db.BeginUnpublishedSnapshot();
                        snapshot.Insert(db.dbo.Item,new Tables.dbo.Item(new(TooLongKey),""));
                        snapshot.Insert(db.dbo.Item,new Tables.dbo.Item(new("a"),TooLargeBody));
                        snapshot.Complete();
                    }
                    // 版の履歴を持つ保存だけは、長さの上限がある
                    Snapshot(Versions,"1022",new(new(TooLongKey),""));
                    using var versions=new Catalog(Versions);
                    using var fill=versions.BeginUnpublishedSnapshot();
                    fill.Insert(versions.dbo.Item,new Tables.dbo.Item(new(LongestKey),""));
                    fill.Complete();
                }
                private static void Snapshot(DatabaseContainerOptions options,string limit,Tables.dbo.Item row){
                    using var db=new Catalog(options);
                    using var snapshot=db.BeginUnpublishedSnapshot();
                    Fails("dbo.Item: ",()=>snapshot.Insert(db.dbo.Item,row));
                }
                private static void Fails(string text,Action write){
                    try{write();}
                    catch(Exception error){
                        for(var cause=error;cause is not null;cause=cause.InnerException!){if(cause.Message.Contains(text,StringComparison.Ordinal)&&cause.Message.Contains("バイトまで",StringComparison.Ordinal)){return;}}
                        throw new InvalidOperationException("違う理由で止まりました: "+error,error);
                    }
                    throw new InvalidOperationException("止まりませんでした: "+text);
                }
                private static void Same<T>(T actual,T expected){if(!Equals(actual,expected)){throw new InvalidOperationException($"{actual} は {expected} ではありません。");}}
            }
        }
        namespace Sample.Tables.dbo{
            public partial struct Item{
                [Key]
                public partial string Code{get;init;}
                public partial string Body{get;init;}
            }
        }
        """;

    [Theory,Trait("Category","Unit")]
    [InlineData("Writes")]
    [InlineData("Transactions")]
    [InlineData("Snapshots")]
    public void LongEntriesAreKeptOrRefusedWithTheReason(string method){
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",source)]);
        GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(compilation,out var output,out var diagnostics);
        Assert.DoesNotContain(diagnostics,static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        using var image=new MemoryStream();
        var emitted=output.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics.Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error)));
        image.Position=0;
        var context=new AssemblyLoadContext(nameof(StoredEntryLimits),isCollectible:true);
        try{context.LoadFromStream(image).GetType("Sample.Catalog",throwOnError:true)!.GetMethod(method)!.CreateDelegate<Action>()();}
        finally{context.Unload();}
    }
}
