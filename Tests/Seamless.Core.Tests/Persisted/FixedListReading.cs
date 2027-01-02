using System.Runtime.CompilerServices;
using Seamless.Collections;
namespace Seamless.Core.Tests.Persisted;
/// <summary>固定長の一覧を、先にまとめて読む列挙と、まとめて読む処理が、1件ずつ読むのと同じ値を返す。</summary>
public sealed class FixedListReading{
    [InlineArray(700)]
    private struct Large{
        private long first;
    }
    private static (BlittableList<T> List,Action Delete) Create<T>(bool memory) where T:unmanaged{
        if(memory){
            var root=PersistedVirtualFiles.CreateRoot();
            return (new(root+"\\items.dat"),()=>PersistedVirtualFiles.DeleteRoot(root));
        }else{
            var folder=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"persisted-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return (new(Path.Combine(folder,"items.dat")),()=>Directory.Delete(folder,true));
        }
    }
    [Theory,InlineData(true),InlineData(false)]
    public void EveryCountIsReadInOrder(bool memory){
        // 先に読む量の前後で、件数の端を確かめる
        foreach(var count in new[]{0,1,511,512,513,1024,5000}){
            var (list,delete)=Create<long>(memory);
            list.SetDisposeAction(delete);
            using(list){
                for(var i=0;i<count;i++){
                    list.Add(i*3L);
                }
                var expected=Enumerable.Range(0,count).Select(static i=>i*3L).ToArray();
                var read=new List<long>();
                foreach(var item in list){
                    read.Add(item);
                }
                Assert.Equal(expected,read);
                Assert.Equal(expected,list.AsSpan(0).ToArray());
                for(var start=0;start<count;start+=97){
                    var length=Math.Min(200,count-start);
                    Assert.Equal(expected[start..(start+length)],list.AsSpan(start,length).ToArray());
                }
            }
        }
    }
    /// <summary>先に読む量より大きい値も、1件ずつ読める。</summary>
    [Theory,InlineData(true),InlineData(false)]
    public void ValuesLargerThanTheWindowAreRead(bool memory){
        var (list,delete)=Create<Large>(memory);
        list.SetDisposeAction(delete);
        using(list){
            for(var i=0;i<20;i++){
                var item=default(Large);
                item[0]=i;
                item[699]=-i;
                list.Add(item);
            }
            var at=0;
            foreach(var item in list){
                Assert.Equal((at,-at),((int)item[0],(int)item[699]));
                at++;
            }
            Assert.Equal(20,at);
        }
    }
    /// <summary>列挙の途中で足した値は見え、写した列挙は別に進み、件数を戻して足し直した値も正しく、閉じた後は読めない。</summary>
    [Theory,InlineData(true),InlineData(false)]
    public void ReadingAheadDoesNotHideChanges(bool memory){
        var (list,delete)=Create<long>(memory);
        list.SetDisposeAction(delete);
        for(var i=0L;i<10;i++){
            list.Add(i);
        }
        var first=list.GetEnumerator();
        Assert.True(first.MoveNext());
        Assert.Equal(0,first.Current);
        for(var i=10L;i<3000;i++){
            list.Add(i);
        }
        var second=first;
        for(var i=1L;i<3000;i++){
            Assert.True(first.MoveNext());
            Assert.Equal(i,first.Current);
        }
        Assert.False(first.MoveNext());
        Assert.True(second.MoveNext());
        Assert.Equal(1,second.Current);

        list.RollbackTo(new(5,0));
        for(var i=5L;i<100;i++){
            list.Add(-i);
        }
        for(var i=2L;i<100;i++){
            Assert.True(second.MoveNext());
            var expected=i;
            if(i>=5){
                expected=-i;
            }else{
            }
            Assert.Equal(expected,second.Current);
        }
        second.Reset();
        Assert.True(second.MoveNext());
        Assert.Equal(0,second.Current);
        list.Dispose();
        Assert.Throws<ObjectDisposedException>(()=>second.Current);
    }
}
