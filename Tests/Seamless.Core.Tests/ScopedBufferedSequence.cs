using Enumerable=System.Linq.Enumerable;
using Scope=Seamless.Execution.ExecutionScope;
namespace Execution.Tests;
public sealed class ScopedBufferedSequence{
    [Fact]public void BufferedRowsSpillAndCanBeEnumeratedAgainBeforeDisposal(){
        using var scope=new Scope(new(){MemoryLimitBytes=4096,TemporaryStorageLimitBytes=1<<20});
        var expected=Enumerable.ToArray(Enumerable.Range(0,256));
        using var rows=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<int>(scope);
        foreach(var row in expected){rows.Append(row);}
        rows.Seal();
        Assert.True(scope.Budget.TemporaryStorageBytes>0);
        Assert.Equal(expected.Length,rows.LongCount);
        Assert.Equal(expected,Enumerable.ToArray(rows));
        Assert.Equal(expected,Enumerable.ToArray(rows));
        Assert.Equal(expected[^1],rows[expected.Length-1]);
        using var retained=rows.GetEnumerator();
        Assert.True(retained.MoveNext());
        rows.Dispose();
        Assert.Throws<ObjectDisposedException>(()=>retained.MoveNext());
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }
    [Fact]public void BufferedRowsOwnMutableValuesDuringCaptureAndRead(){
        using var scope=new Scope(new(){MemoryLimitBytes=32768,TemporaryStorageLimitBytes=1<<20});
        using var rows=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<byte[]>(scope);
        byte[] row=[1,2,3];
        rows.Append(row);
        row[0]=255;
        rows.Seal();
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
        var first=Assert.Single(rows);
        Assert.Equal(new byte[]{1,2,3},first);
        first[1]=255;
        Assert.Equal(new byte[]{1,2,3},Assert.Single(rows));
    }
}
