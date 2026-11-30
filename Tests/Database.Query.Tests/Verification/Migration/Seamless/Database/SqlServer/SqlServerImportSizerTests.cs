namespace Test.Seamless.Database.SqlServer;

public sealed class SqlServerImportSizerTests {
    [Theory,Trait("Category","Unit")]
    [InlineData(0,0,4096,1048576,64)]
    [InlineData(5000,1000,16384,1048576,256)]
    [InlineData(100000,3308,131072,1048576,1024)]
    [InlineData(0,2000000,4096,1048576,524288)]
    [InlineData(1048576,1,2097152,2097152,64)]
    public void Calculate_SelectsPowerOfTwoStoreSizes(
        long maximumRowBytes,
        long maximumTableRows,
        long expectedPageSize,
        long expectedSegmentSize,
        long expectedIndexSize) {
        var sizing=global::Seamless.Database.SqlServer.SqlServerImportSizer.Calculate(
            maximumRowBytes,maximumTableRows);

        Assert.Equal(expectedPageSize,sizing.PageSize);
        Assert.Equal(expectedSegmentSize,sizing.SegmentSize);
        Assert.Equal(expectedIndexSize,sizing.IndexSize);
        Assert.Equal(sizing.PageSize*2,sizing.MemorySize);
    }

    [Fact]
    public void CalculateRejectsIndexSizesThatCannotBeRepresented(){
        Assert.Throws<OverflowException>(()=>global::Seamless.Database.SqlServer.SqlServerImportSizer.Calculate(0,long.MaxValue));
    }
}
