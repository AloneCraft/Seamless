using System;
using Garnet.common;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Seamless.Collections;
using Seamless.Collections.Persisted;
using Seamless.Collections.Tsavorite;
using Seamless.Execution;
using Tsavorite.core;
using AutoInt=Seamless.Collections.Serializers.Auto<int>;
using EqualityEmpty=Seamless.Collections.Tsavorite.EqualityEmpty;
using WorkStore=Seamless.Execution.Store;

namespace Test.Persisted.Collections.Work;

public class SerializedKeyComparison{
    [Fact]
    public void OrdinalFormatsAgreeWithManagedComparison(){
        string?[] input=[null,"","a","A","é","e\u0301","a\0b","😀","\ue000",new string('x',256)];
        var codec=new CodecRegistry().Get<string?>();
        var header=Convert.FromHexString(codec.FormatId["seamless-binary-v1:".Length..]);
        foreach(var left in input){
            var canonical=new byte[codec.GetEncodedLength(left)];
            codec.Encode(left,canonical);
            Assert.True(SerializedWorkKey.TryReadCanonical(canonical,header,SerializedWorkKeyKind.OrdinalString,out var scalar));
            Assert.True(scalar.TryHash(out var hash));
            Assert.Equal(left is null?0u:unchecked((uint)StringComparer.Ordinal.GetHashCode(left)),hash);
            foreach(var options in new[]{global::MemoryPack.MemoryPackSerializerOptions.Utf8,global::MemoryPack.MemoryPackSerializerOptions.Utf16}){
                foreach(var right in input){
                    var bytes=global::MemoryPack.MemoryPackSerializer.Serialize(right,options);
                    Assert.True(SerializedWorkKey.TryReadMemoryPack(bytes,SerializedWorkKeyKind.OrdinalString,false,out var stored));
                    Assert.True(stored.TryCompare(scalar,out var result));
                    Assert.Equal(Math.Sign(StringComparer.Ordinal.Compare(right,left)),Math.Sign(result));
                    Assert.True(stored.TryHash(out var fromDisk));
                    Assert.Equal(right is null?0u:unchecked((uint)StringComparer.Ordinal.GetHashCode(right)),fromDisk);
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingWorkOperationsReachTheRightComparison(bool legacy){
        WithCounters(legacy,counters=>{
            using var store=WorkStore.CreateTemporary();
            using var set=store.CreatePersistedHashSet<string?>("hash");
            Assert.True(set.Add(null));
            Assert.True(set.Add("😀"));
            Assert.False(set.Add("😀"));
            Assert.True(set.Contains(null));
            Assert.True(set.Contains("😀"));
            using var sorted=store.CreatePersistedSortedSet<string>("sorted",sortMemoryBytes:64);
            using var list=store.CreatePersistedSortedList<int>("list",sortMemoryBytes:64);
            using var strings=store.CreatePersistedSortedDictionary<string,int>("strings",sortMemoryBytes:64);
            using var ints=store.CreatePersistedSortedDictionary<int,string>("ints",sortMemoryBytes:64);
            using var hashInts=store.CreatePersistedHashSet<int>("hash-ints");
            Assert.True(hashInts.Add(int.MinValue));
            Assert.True(hashInts.Contains(int.MinValue));
            int[] numbers=[int.MaxValue,1,int.MinValue,256,1];
            foreach(var n in numbers){
                list.Add(n);
                ints.Add(n,(ints.AddedCount+1).ToString());
            }
            sorted.Add("\ue000");sorted.Add("😀");sorted.Add("😀");
            strings.Add("😀",1);strings.Add("a",2);strings.Add("😀",3);
            sorted.CompleteAdding();list.CompleteAdding();strings.CompleteAdding();ints.CompleteAdding();
            Assert.Equal(new[]{"😀","\ue000"},sorted.ToArray());
            Assert.Equal(new[]{1,1},list.Range(1,256).ToArray());
            Assert.Equal(3,strings["😀"]);
            Assert.Equal("5",ints[1]);
            Assert.True(ints.ContainsKey(256));
            Assert.False(ints.ContainsKey(255));
            if(legacy){Assert.True(counters.DecodedKeys>0);Assert.True(counters.DecodedValues>0);Assert.True(counters.DecodedHashes>0);}
            else{Assert.True(counters.Direct>0);Assert.Equal(0,counters.DecodedKeys);Assert.Equal(0,counters.DecodedValues);Assert.Equal(0,counters.DecodedHashes);}
        });
    }

    [Fact]
    public void CustomAndReferenceEqualityStayTyped(){
        WithCounters(false,counters=>{
            using var store=WorkStore.CreateTemporary();
            using var custom=store.CreatePersistedHashSet<string>("custom",StringComparer.OrdinalIgnoreCase);
            using var raw=store.CreatePersistedHashSet<byte[]>("raw");
            Assert.True(custom.Add("ABC"));
            Assert.True(custom.Contains("abc"));
            Assert.True(raw.Add([1,2]));
            _=raw.Contains([1,2]);
            Assert.Equal(0,counters.Direct);
            Assert.True(counters.DecodedHashes>0);
        });
    }

    [Fact]
    public void ReadsExistingSortedAndHashedFiles(){
        var root=Path.Combine(Path.GetTempPath(),"work-keys-"+Guid.NewGuid().ToString("N"));
        try{
            WithCounters(true,_=>{
                using var store=WorkStore.Open(root);
                using var set=store.CreatePersistedHashSet<int>("hash");
                using var dictionary=store.CreatePersistedSortedDictionary<string,int>("sorted");
                set.Add(int.MinValue);set.Add(256);
                dictionary.Add("😀",1);dictionary.Add("😀",5);dictionary.Add("\ue000",9);
                dictionary.CompleteAdding();
                store.Save();
            });
            WithCounters(false,counters=>{
                using var store=WorkStore.OpenExisting(root);
                using var set=store.CreatePersistedHashSet<int>("hash");
                using var dictionary=store.CreatePersistedSortedDictionary<string,int>("sorted");
                Assert.True(set.Contains(256));Assert.True(set.Contains(int.MinValue));
                Assert.Equal(5,dictionary["😀"]);
                Assert.Equal(new[]{"😀","\ue000"},dictionary.Keys.ToArray());
                Assert.True(counters.Direct>0);
            });
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}
    }

    [Fact]
    public void TsavoriteSessionsUseSharedComparer(){
        ExerciseTsavorite("😀","\ue000");
        ExerciseTsavorite(int.MinValue,256);
    }

    private static void ExerciseTsavorite<TKey>(TKey first,TKey second){
        var root=Path.Combine(Path.GetTempPath(),"tsavorite-work-keys-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
            using var log=Devices.CreateLogDevice(Path.Combine(root,"log"));
            using var settings=new KVSettings{IndexSize=1L<<12,LogMemorySize=1L<<20,PageSize=1L<<12,SegmentSize=1L<<20,LogDevice=log};
            using var store=new TsavoriteKV<StoreFunctions<CanonicalWorkKeyComparer<TKey>,DefaultRecordTriggers>,
                SpanByteAllocator<StoreFunctions<CanonicalWorkKeyComparer<TKey>,DefaultRecordTriggers>>>(
                settings,new(new(),static()=>null!,DefaultRecordTriggers.Instance),static (options,functions)=>new(options,functions));
            using var writer=store.NewSession<FixedSpanByteKey,int,bool,EqualityEmpty,Upsert<int,AutoInt>>(new());
            using var reader=store.NewSession<FixedSpanByteKey,EqualityEmpty,int,EqualityEmpty,Read<int,AutoInt>>(new());
            var codec=new CodecRegistry().Get<TKey>();
            byte[] Make(TKey key){
                var bytes=new byte[codec.GetEncodedLength(key)];
                codec.Encode(key,bytes);
                return bytes;
            }
            var firstBytes=Make(first);
            var lookupBytes=Make(first);
            var secondBytes=Make(second);
            var one=1;var two=2;var three=3;
            writer.BasicContext.Upsert((FixedSpanByteKey)(ReadOnlySpan<byte>)firstBytes,AutoInt.Serialize(ref one));
            writer.BasicContext.Upsert((FixedSpanByteKey)(ReadOnlySpan<byte>)secondBytes,AutoInt.Serialize(ref two));
            writer.BasicContext.Upsert((FixedSpanByteKey)(ReadOnlySpan<byte>)lookupBytes,AutoInt.Serialize(ref three));
            var result=0;
            Assert.True(reader.BasicContext.Read((FixedSpanByteKey)(ReadOnlySpan<byte>)firstBytes,ref result).Found);
            Assert.Equal(3,result);
            Assert.True(reader.BasicContext.Read((FixedSpanByteKey)(ReadOnlySpan<byte>)secondBytes,ref result).Found);
            Assert.Equal(2,result);
        }finally{Directory.Delete(root,true);}
    }

    private static void WithCounters(bool legacy,Action<WorkKeyComparisonCounters> action){
        WorkKeyComparison.UseLegacy=legacy;
        var counters=new WorkKeyComparisonCounters();
        WorkKeyComparison.Counters=counters;
        try{action(counters);}
        finally{WorkKeyComparison.UseLegacy=false;WorkKeyComparison.Counters=null;}
    }
}
