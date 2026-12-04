using Xunit;
using CopyDatabase=Management.Tests.ExternalTableStorage.CopyDatabase;
using CopyRow=Management.Tests.ExternalTableStorage.CopyRow;

namespace Management.Tests.校正試験;

public sealed class DatabaseStorePlacementBenchmark{
    [Fact]
    public void StorePlacementComparisonUsesTheSameCommittedRowsAndKeepsTheOriginalStore(){
        var ルート=Path.Combine(Path.GetTempPath(),"placement-comparison-"+Guid.NewGuid().ToString("N"));
        var 元の入力=Directory.CreateDirectory(Path.Combine(ルート,"original")).FullName;
        var 基準方式=Path.Combine(ルート,"baseline");
        var 候補=Path.Combine(ルート,"candidate");
        var 構成=global::Seamless.Database.DatabaseContainerOptions.OnStorage(Path.Combine(ルート,"db")) with{
            SharedStoreOptions=new(){ComponentDirectories=new Dictionary<string,string>{{"Rows",元の入力}}},
            RecordSerialization=global::Seamless.Database.DatabaseRecordSerialization.CanonicalV1,
            IndexSize=64,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
        };
        try{
            using var データベース=new CopyDatabase(構成){DiscardOnDispose=true};
            using(var 取引=データベース.BeginTransaction()){
                データベース.Rows.Insert(new(1,10));
                データベース.Rows.Insert(new(2,20));
                データベース.Rows.Insert(new(3,30));
                取引.Commit();
            }
            using(var 取引=データベース.BeginTransaction()){
                データベース.Rows[1]=new(1,11);
                データベース.Rows.Delete(2);
                データベース.Other.Insert(new(99,99));
                取引.Commit();
            }
            var 結果=データベース.CompareStorePlacement(データベース.Rows,基準方式,候補,default);
            Assert.True(結果.ReadPosition>0);
            Assert.Equal(2,結果.Rows);
            Assert.Equal(14,結果.Trials.Length);
            Assert.Null(結果.ReadDiagnostics);
            Assert.Equal(Enumerable.Range(0,7),結果.Trials.Where(試行=>!試行.Candidate).Select(試行=>試行.Iteration));
            Assert.Equal(Enumerable.Range(0,7),結果.Trials.Where(試行=>試行.Candidate).Select(試行=>試行.Iteration));
            Assert.All(結果.Trials,試行=>Assert.True(double.IsFinite(試行.ReadMilliseconds)&&試行.ReadMilliseconds>=0));
            Assert.Empty(Directory.EnumerateFileSystemEntries(基準方式));
            Assert.Empty(Directory.EnumerateFileSystemEntries(候補));
            Assert.Equal(new CopyRow(1,11),データベース.Rows[1]);
            Assert.False(データベース.Rows.ContainsKey(2));
            Assert.Equal(new CopyRow(3,30),データベース.Rows[3]);
            Assert.Equal(new CopyRow(99,99),データベース.Other[99]);
        }finally{Directory.Delete(ルート,true);}
    }
}
