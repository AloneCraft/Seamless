using Seamless.Collections;
using Seamless.Collections.Persisted;
using Seamless.Collections.Serializers;
namespace Seamless.Core.Tests.Persisted;
/// <summary>Persisted のコレクションを読んでいる最中に閉じたり伸ばしたりしても、解放した場所を読まない。守られていないと、試験のプロセスごと落ちる。</summary>
public sealed class ClosedWhileReading{
    private const int Length=1<<20;
    /// <summary>中身を読む途中で止まり、合図を待ってから残りを読む。</summary>
    private sealed class Pause{
        internal readonly ManualResetEventSlim Started=new(),Resume=new();
    }
    private static readonly AsyncLocal<Pause?> Pausing=new();
    private readonly struct SlowNumber:IStrategy<int>{
        public static ReadOnlySpan<byte> Serialize(ref int value){
            var bytes=new byte[Length];
            bytes.AsSpan().Fill((byte)value);
            return bytes;
        }
        public static int Deserialize(ReadOnlySpan<byte> bytes){
            var first=bytes[0];
            if(Pausing.Value is {} pause){
                pause.Started.Set();
                Assert.True(pause.Resume.Wait(TimeSpan.FromSeconds(30)));
            }else{
            }
            // 解放されていると、ここでプロセスごと落ちるか、違う値になる
            Assert.Equal(-1,bytes.IndexOfAnyExcept(first));
            Assert.Equal(Length,bytes.Length);
            return first;
        }
    }
    private static async Task During(Func<int> read,Action during,int expected){
        var pause=new Pause();
        var reading=Task.Run(()=>{
            Pausing.Value=pause;
            return read();
        });
        Assert.True(pause.Started.Wait(TimeSpan.FromSeconds(30)));
        // 閉じる側は、読み終わるのを待たない
        await Task.Run(during).WaitAsync(TimeSpan.FromSeconds(30));
        pause.Resume.Set();
        Assert.Equal(expected,await reading);
    }
    private static (string Path,Action Delete) Place(bool memory){
        if(memory){
            var root=PersistedVirtualFiles.CreateRoot();
            return (root+"\\items.dat",()=>PersistedVirtualFiles.DeleteRoot(root));
        }else{
            var folder=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"persisted-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return (Path.Combine(folder,"items.dat"),()=>Directory.Delete(folder,true));
        }
    }

    [Theory,InlineData(true),InlineData(false)]
    public async Task AListItemStaysReadableAfterAnotherThreadClosesTheList(bool memory){
        var place=Place(memory);
        var list=new SerializedList<int,SlowNumber>(place.Path);
        list.SetDisposeAction(place.Delete);
        list.Add(7);
        list.Add(8);
        await During(()=>list[1],list.Dispose,8);
        Assert.Throws<ObjectDisposedException>(()=>list[0]);
    }
    [Theory,InlineData(true),InlineData(false)]
    public async Task ADictionaryValueStaysReadableAfterAnotherThreadClosesTheDictionary(bool memory){
        var place=Place(memory);
        var dictionary=HashDictionary<int,int>.CreateWithSerializers<Auto<int>,SlowNumber>(place.Path);
        dictionary.SetDisposeAction(place.Delete);
        for(var key=0;key<5;key++){
            dictionary.Set(key,key+10);
        }
        await During(()=>dictionary[3],dictionary.Dispose,13);
        Assert.Throws<ObjectDisposedException>(()=>dictionary.ContainsKey(3));
        var other=Place(memory);
        using var second=HashDictionary<int,int>.CreateWithSerializers<Auto<int>,SlowNumber>(other.Path);
        second.SetDisposeAction(other.Delete);
        second.Set(1,21);
        await During(()=>second.Single().Value,()=>{
            for(var key=2;key<12;key++){
                second.Set(key,key);
            }
        },21);
    }
    /// <summary>1件を読んでいる間にファイルが伸びて、前の場所が解放されても、読み終えられる。</summary>
    [Theory,InlineData(true),InlineData(false)]
    public async Task AListItemStaysReadableWhileTheFileGrows(bool memory){
        var place=Place(memory);
        using var list=new SerializedList<int,SlowNumber>(place.Path);
        list.SetDisposeAction(place.Delete);
        list.Add(7);
        var capacity=list.DataCapacity;
        await During(()=>list[0],()=>{
            while(list.DataCapacity<capacity*8){
                list.Add(9);
            }
        },7);
        Assert.Equal(7,list[0]);
        Assert.Equal(9,list[list.Count-1]);
    }
    /// <summary>並べ替え、全件読み、検索、まとめて読む処理のどこで閉じても、正しい値か、閉じたという例外になる。</summary>
    [Theory,InlineData(true),InlineData(false)]
    public async Task ClosingAtAnyMomentNeverReadsReleasedMemory(bool memory){
        var outcomes=new int[2];
        for(var round=0;round<40;round++){
            const int count=4000;
            var random=new Random(round);
            var fixedPlace=Place(memory);
            var setPlace=Place(memory);
            var dictionaryPlace=Place(memory);
            var numbers=new BlittableList<(long Id,long Twice)>(fixedPlace.Path);
            var set=new Set<string>(setPlace.Path);
            var dictionary=new HashDictionary<int,string>(dictionaryPlace.Path);
            numbers.SetDisposeAction(fixedPlace.Delete);
            set.SetDisposeAction(setPlace.Delete);
            dictionary.SetDisposeAction(dictionaryPlace.Delete);
            for(var i=0;i<count;i++){
                numbers.Add((i,i*2L));
                set.Append("item-"+random.Next(count));
                dictionary.Set(i,"value-"+i);
            }
            using var ready=new Barrier(6);
            Task Read(Action work)=>Task.Run(()=>{
                ready.SignalAndWait();
                try{
                    while(true){
                        work();
                        Interlocked.Increment(ref outcomes[0]);
                    }
                }catch(ObjectDisposedException){
                    Interlocked.Increment(ref outcomes[1]);
                }
            });
            var work=new[]{
                Read(()=>{
                    var at=0L;
                    foreach(var number in numbers){
                        Assert.Equal((at,at*2),number);
                        at++;
                    }
                    Assert.Equal(count,at);
                }),
                Read(()=>{
                    var at=0L;
                    foreach(var number in numbers.AsSpan(0)){
                        Assert.Equal((at,at*2),number);
                        at++;
                    }
                }),
                // 並べ替えは、この集合を1人で使う
                Read(()=>{
                    set.CompactSave();
                    string? before=null;
                    foreach(var item in set){
                        Assert.StartsWith("item-",item);
                        Assert.NotEqual(before,item);
                        before=item;
                    }
                }),
                Read(()=>{
                    for(var key=0;key<count;key+=7){
                        Assert.True(dictionary.TryGetValue(key,out var value));
                        Assert.Equal("value-"+key,value);
                    }
                }),
                Read(()=>Assert.Equal(count,dictionary.Count(static pair=>pair.Value=="value-"+pair.Key))),
            };
            ready.SignalAndWait();
            Thread.SpinWait(random.Next(200_000));
            numbers.Dispose();
            set.Dispose();
            dictionary.Dispose();
            await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(30));
        }
        Assert.Equal(200,outcomes[1]);
    }
}
