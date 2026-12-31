using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using MemoryPack;
using Seamless.Collections;
using Seamless.Collections.Partitioned;
using Xunit;
using RowShapeType=Seamless.Collections.RowShape;
using StoreType=Seamless.Execution.Store;
namespace Test.Seamless;
/// <summary>版が違う保存を、ファイルを変える前に止める。</summary>
public sealed partial class SavedFormat{
    public readonly record struct Plain(byte Flag,long Value,DateTimeOffset At,decimal? Price):IRecord<byte>{
        public byte Key{get=>this.Flag;init=>this.Flag=value;}
    }
    public readonly record struct Renamed(byte First,long Second,DateTimeOffset Third,decimal? Fourth):IRecord<byte>{
        public byte Key{get=>this.First;init=>this.First=value;}
    }
    public readonly record struct Swapped(byte Flag,long Value,DateTimeOffset At,decimal? Price,int Left,int Right);
    public readonly record struct SwappedBack(byte Flag,long Value,DateTimeOffset At,decimal? Price,int Right,int Left);
    public class Parent{private int value=1;public int First=>this.value;}
    public sealed class Derived:Parent{private int value=2;public int Second=>this.value;}
    public readonly record struct Changed(byte Flag,int Value,DateTimeOffset At,decimal? Price);
    [MemoryPackable]public readonly partial record struct Address(string? City,int Number);
    [MemoryPackable]public sealed partial record Tree(int Id,Tree? Left,Tree?[]? Others);
    [MemoryPackable]public readonly partial record struct Rich(int Id,string? Name,Address Home,Tree? Tree,DateTimeOffset? At,FieldSet<int> Numbers,List<string>? Texts,System.Collections.Generic.Dictionary<string,int>? Counts,Guid[]? Marks,Uri? Unknown);
    [Fact,Trait("Category","Integration")]public void Check(){
        WithStore(directory=>{
            //記録する内容
            var saved=Read(directory)["Saved"]!;
            Assert.Equal(5,(int)saved["Number"]!);
            Assert.Equal(Environment.Version.Major,(int)saved["Dotnet"]!);
            Assert.Equal([Environment.Version.ToString()],saved["Runtimes"]!.AsArray().Select(static item=>(string)item!));
            Assert.Equal(["1.22.0"],saved["Libraries"]!["MemoryPack"]!.AsArray().Select(static item=>(string)item!));
            Assert.Equal(["plain","rich"],saved["Rows"]!.AsObject().Select(static row=>row.Key));
            var column=saved["Rows"]!["plain"]!["Row"]!["Columns"]![1]!;
            Assert.Equal(("Value","System.Int64",8),((string)column["Name"]!,(string)column["Type"]!,(int)column["Bytes"]!));
        });
        WithStore(directory=>{
            //違う大きい版
            Edit(directory,static root=>root["Saved"]!["Dotnet"]=Environment.Version.Major-1);
            File.Delete(Path.Combine(directory,"store.lock"));
            var message=RefuseUnchanged(directory,()=>StoreType.Open(directory));
            Assert.Contains($".NET {Environment.Version.Major-1} で保存",message);
            Assert.Contains($"今のアプリは .NET {Environment.Version.Major}",message);
            Assert.Contains("ツールはまだ用意されていません",message);
            RefuseUnchanged(directory,()=>StoreType.ReadPublishedComponentDirectories(directory));
            RefuseUnchanged(directory,()=>StoreType.CheckSavedUnder(Path.GetDirectoryName(directory)!));
        });
        WithStore(directory=>{
            Edit(directory,static root=>root["Saved"]!["Dotnet"]=Environment.Version.Major+1);
            RefuseUnchanged(directory,()=>StoreType.OpenExisting(directory));
        });
        WithStore(directory=>{
            //保存形式の番号と、記録のない保存
            Edit(directory,static root=>root["Saved"]!["Number"]=3);
            Assert.Contains("保存形式は 3",RefuseUnchanged(directory,()=>StoreType.Open(directory)));
            Edit(directory,static root=>root.AsObject().Remove("Saved"));
            Assert.Contains("作り直してください",RefuseUnchanged(directory,()=>StoreType.Open(directory)));
        });
    }
    [Fact,Trait("Category","Integration")]public void KnowsCurrentVersions(){
        WithStore(directory=>{
            //ライブラリと .NET の小さい版が違っても、見本が同じなら開き、使った版を足す
            Edit(directory,static root=>{
                root["Saved"]!["Runtimes"]=new JsonArray(Environment.Version.Major+".0.0");
                root["Saved"]!["Libraries"]!["MemoryPack"]=new JsonArray("1.21.0");
            });
            var checkedNames=new List<string>();
            StoreType.CheckSaved(directory,name=>{
                checkedNames.Add(name);
                return Shape(name);
            });
            Assert.Equal(["plain","rich"],checkedNames.Order());
            using(var store=StoreType.Open(directory)){
                CheckData(store);
                store.Save();
            }
            var saved=Read(directory)["Saved"]!;
            Assert.Equal([Environment.Version.Major+".0.0",Environment.Version.ToString()],saved["Runtimes"]!.AsArray().Select(static item=>(string)item!));
            Assert.Equal(["1.21.0","1.22.0"],saved["Libraries"]!["MemoryPack"]!.AsArray().Select(static item=>(string)item!));
            //知っている版だけなら、見本を先に全部は調べない
            StoreType.CheckSaved(directory,static _=>throw new InvalidOperationException());
        });
    }
    [Fact,Trait("Category","Integration")]public void CheckSamples(){
        WithStore(directory=>{
            //知っている版だけでも、全部の表の見本を確かめる
            var before=FolderContents.Read(directory);
            var checkedNames=new List<string>();
            Assert.Empty(StoreType.CheckSamples(directory,name=>{
                checkedNames.Add(name);
                return Shape(name);
            }));
            Assert.Equal(["plain","rich"],checkedNames.Order());
            //形の分からない表の名前を返す
            Assert.Equal(["rich"],StoreType.CheckSamples(directory,static name=>{
                if(name=="rich"){
                    return null;
                }else{
                    return Shape(name);
                }
            }));
            Assert.Equal(before,FolderContents.Read(directory));
            //読み戻せなかった見本がある表の名前を返す
            Edit(directory,static root=>root["Saved"]!["Rows"]!["plain"]!["Key"]!["Samples"]![0]!["Reads"]=false);
            Assert.Equal(["plain"],StoreType.CheckSamples(directory,Shape));
            //見本のバイトが違う
            Edit(directory,static root=>{
                var sample=root["Saved"]!["Rows"]!["rich"]!["Row"]!["Samples"]![2]!;
                sample["Bytes"]="00"+(string)sample["Bytes"]!;
            });
            Assert.Contains("見本の値 2",RefuseUnchanged(directory,()=>StoreType.CheckSamples(directory,Shape)));
            //大きい版の違いは、無視しない
            Edit(directory,static root=>root["Saved"]!["Dotnet"]=Environment.Version.Major-1);
            Assert.Contains($".NET {Environment.Version.Major-1} で保存",RefuseUnchanged(directory,()=>StoreType.CheckSamples(directory,Shape)));
            //保存がない
            File.Delete(Path.Combine(directory,"store.json"));
            Assert.Contains("保存の目録がない",RefuseUnchanged(directory,()=>StoreType.CheckSamples(directory,Shape)));
        });
    }
    [Fact,Trait("Category","Integration")]public void CheckRows(){
        WithStore(directory=>{
            //見本のバイトが違う
            Edit(directory,static root=>{
                root["Saved"]!["Libraries"]!["MemoryPack"]=new JsonArray("1.21.0");
                var sample=root["Saved"]!["Rows"]!["rich"]!["Row"]!["Samples"]![2]!;
                sample["Bytes"]="00"+(string)sample["Bytes"]!;
            });
            Assert.Contains("見本の値 2",RefuseUnchanged(directory,()=>StoreType.CheckSaved(directory,Shape)));
            Assert.Contains("MemoryPack 1.21.0",RefuseUnchanged(directory,()=>{
                using var store=StoreType.Open(directory);
                store.CreatePartitioned<int,Rich>("rich");
            }));
        });
        WithStore(directory=>{
            //行の型が違う。列は並んだ順の番号で見分けるので、名前だけの違いは読める
            Assert.Contains("列 Value が System.Int64",RefuseUnchanged(directory,()=>{
                using var store=StoreType.Open(directory);
                store.CreatePartitioned<byte,Changed>("plain");
            }));
            using(var store=StoreType.Open(directory)){
                using var rows=store.CreatePartitionedSet<byte,Renamed>("plain").Create();
                Assert.True(rows.TryGetValue(1,out var found));
                Assert.Equal(5,found.Second);
            }
        });
    }
    [Fact,Trait("Category","Integration")]public void OpenForReading(){
        WithStore(directory=>{
            var temporary=Path.Combine(Path.GetDirectoryName(directory)!,"temporary");
            StoreType OpenCopy()=>StoreType.OpenForReading(directory,temporaryDirectory:temporary);
            foreach(var dotnet in new[]{Environment.Version.Major-1,Environment.Version.Major,Environment.Version.Major+1}){
                //大きい版が違っても、元を変えずに読む。写しは破棄で消える
                Edit(directory,root=>root["Saved"]!["Dotnet"]=dotnet);
                var before=FolderContents.Read(directory);
                using(var store=OpenCopy()){
                    CheckData(store);
                    Assert.Empty(store.Unverified);
                    //保存にない名前は、空の表として作らずに断る
                    Assert.Contains("'other' はありません",Assert.Throws<InvalidDataException>(()=>store.CreatePartitionedSet<byte,Plain>("other")).Message);
                }
                using(var store=OpenCopy()){
                    //写しの中だけが変わり、保存はできない
                    using var plain=store.CreatePartitionedSet<byte,Plain>("plain").Create();
                    Assert.True(plain.Add(PlainRow with{Flag=2}));
                    Assert.Throws<NotSupportedException>(()=>store.Save());
                }
                Assert.Empty(Directory.EnumerateFileSystemEntries(temporary));
                Assert.Equal(before,FolderContents.Read(directory));
            }
            {
                //読み戻せなかった見本がある表と、行の形の記録がない表の名前を知らせる
                var original=File.ReadAllText(Path.Combine(directory,"store.json"));
                Edit(directory,static root=>{
                    root["Saved"]!["Rows"]!["plain"]!["Key"]!["Samples"]![0]!["Reads"]=false;
                    root["Saved"]!["Rows"]!.AsObject().Remove("rich");
                });
                using(var store=OpenCopy()){
                    Assert.Equal(["plain","rich"],store.Unverified.Order());
                }
                File.WriteAllText(Path.Combine(directory,"store.json"),original);
            }
            {
                //錠のファイルがないバックアップの写しも、作らずに読む
                File.Delete(Path.Combine(directory,"store.lock"));
                var before=FolderContents.Read(directory);
                using(var store=OpenCopy()){
                    CheckData(store);
                }
                Assert.Equal(before,FolderContents.Read(directory));
            }
            {
                //元の保存の中には写しを作らない
                var before=FolderContents.Read(directory);
                Assert.Throws<ArgumentException>(()=>StoreType.OpenForReading(directory,temporaryDirectory:directory));
                Assert.Throws<ArgumentException>(()=>StoreType.OpenForReading(directory,temporaryDirectory:Path.Combine(directory,"data","plain","temporary")));
                Assert.Equal(before,FolderContents.Read(directory));
            }
            {
                //行の形と見本の違いは、読むときも断る
                Assert.Contains("列 Value が System.Int64",RefuseUnchanged(directory,()=>{
                    using var store=OpenCopy();
                    store.CreatePartitioned<byte,Changed>("plain");
                }));
                //表のフォルダーがなければ、空の表として作らずに断る
                Directory.Delete(Path.Combine(directory,"data","plain"),true);
                Assert.Contains($"フォルダーがありません。場所: {directory}",RefuseUnchanged(directory,()=>{
                    using var store=OpenCopy();
                    store.CreatePartitionedSet<byte,Plain>("plain");
                }));
                Edit(directory,static root=>root["Saved"]!["Number"]=3);
                Assert.Contains("保存形式は 3",RefuseUnchanged(directory,()=>OpenCopy()));
                Edit(directory,static root=>root.AsObject().Remove("Saved"));
                Assert.Contains("作り直してください",RefuseUnchanged(directory,()=>OpenCopy()));
                File.Delete(Path.Combine(directory,"store.json"));
                Assert.Contains("保存の目録がない",RefuseUnchanged(directory,()=>OpenCopy()));
                Assert.Empty(Directory.EnumerateFileSystemEntries(temporary));
            }
        });
        WithStore(directory=>{
            //ほかで開いている保存は、写さない
            using(StoreType.Open(directory)){
                Assert.Throws<IOException>(()=>StoreType.OpenForReading(directory));
            }
            //外に置いた表のフォルダーも読む。元の置き場には書かない
            var outside=Path.Combine(Path.GetDirectoryName(directory)!,"outside");
            Directory.Move(Path.Combine(directory,"data","plain"),outside);
            Edit(directory,root=>{
                root["Saved"]!["Dotnet"]=Environment.Version.Major+1;
                foreach(var checkpoint in root["Checkpoints"]!.AsArray()){
                    checkpoint!["ComponentDirectories"]=new JsonObject{["plain"]=outside};
                }
            });
            var before=FolderContents.Read(directory)+FolderContents.Read(outside);
            using(var store=StoreType.OpenForReading(directory)){
                CheckData(store);
            }
            Assert.Equal(before,FolderContents.Read(directory)+FolderContents.Read(outside));
            Directory.Delete(outside,true);
            Assert.Throws<DirectoryNotFoundException>(()=>StoreType.OpenForReading(directory));
        });
    }
    [Fact,Trait("Category","Unit")]public void RowShape(){
        {
            //自動で作れる型では、どの見本も書いて読み戻せる
            foreach(var shape in new[]{RowShapeType.Of<byte,Plain>(),RowShapeType.Of<string,Rich>(),RowShapeType.Of<(int,string?),KeyValuePair<Guid,DateOnly?>>()}){
                Assert.All(shape.Key.Samples.Concat(shape.Row!.Samples),static sample=>Assert.True(sample.Reads,sample.Bytes));
            }
        }
        {
            //自分を中に持つ型は、中の自分を空にして止まる
            Assert.All(RowShapeType.Of<Tree>().Key.Samples,static sample=>Assert.NotNull(sample.Bytes));
            Assert.Equal("System.Collections.Generic.List<{System.String,System.Int32}>",RowSamples.NameOf(typeof(List<Address>)));
        }
        {
            //参照を含まない型は、すき間を0にして書くので、いつも同じバイトになる。.NET 9 の、時差が2バイトの並びは違いとして見つかる
            var shape=RowShapeType.Of<DateTimeOffset>();
            Assert.Null(shape.Difference(shape));
            var bytes=Convert.FromHexString(shape.Key.Samples[2].Bytes!);
            Assert.Equal(-300,BitConverter.ToInt32(bytes));
            bytes[2]=bytes[3]=0;
            var old=WithSample(shape,2,bytes);
            Assert.Contains("見本の値 2",old.Difference(shape));
        }
        {
            //同じ型の列の入れ替えは、配列や集合の中でも見つける。改名は読める
            Assert.Contains("列 .Left の並ぶ順",RowShapeType.Of<Swapped>().Difference(RowShapeType.Of<SwappedBack>()));
            Assert.Contains("列 <0>[].Left の並ぶ順",RowShapeType.Of<List<Swapped[]>>().Difference(RowShapeType.Of<List<SwappedBack[]>>()));
            Assert.Contains("列 <0>.Left の並ぶ順",RowShapeType.Of<FieldSet<Swapped>>().Difference(RowShapeType.Of<FieldSet<SwappedBack>>()));
            Assert.Null(RowShapeType.Of<Plain>().Difference(RowShapeType.Of<Renamed>()));
            //継承元と同じ名前の列があっても、自分とは同じ形
            Assert.Null(RowShapeType.Of<Derived>().Difference(RowShapeType.Of<Derived>()));
            Assert.Equal([".Id",".Left",".Others"],RowSamples.ColumnNames(typeof(Tree)));
        }
        {
            //すき間だけの違いは、同じ形とみなす
            var shape=RowShapeType.Of<Plain>();
            var bytes=Convert.FromHexString(shape.Key.Samples[1].Bytes!);
            var used=new bool[bytes.Length];
            foreach(var column in shape.Key.Columns){
                used.AsSpan(column.At!.Value,column.Bytes!.Value).Fill(true);
            }
            bytes[Array.IndexOf(used,false)]=0x55;
            Assert.Null(WithSample(shape,1,bytes).Difference(shape));
        }
    }
    private static RowShapeType WithSample(RowShapeType shape,int number,byte[] bytes){
        var samples=shape.Key.Samples.ToArray();
        samples[number]=samples[number] with{Bytes=Convert.ToHexString(bytes)};
        return shape with{Key=shape.Key with{Samples=samples}};
    }
    private static RowShapeType? Shape(string name){
        if(name=="plain"){
            return StoredShape.OfSet<byte,Plain>();
        }else{
            return StoredShape.OfDictionary<int,Rich>();
        }
    }
    private static readonly Plain PlainRow=new(1,5,new DateTimeOffset(2026,12,26,0,0,0,TimeSpan.FromHours(-5)),1.5m);
    private static readonly Rich RichRow=new(1,"名前",new("市",2),null,null,[1,2],["a"],null,null,null);
    private static void CheckData(StoreType store){
        using var plain=store.CreatePartitionedSet<byte,Plain>("plain").Create();
        Assert.True(plain.TryGetValue(1,out var found));
        Assert.Equal(PlainRow,found);
        using var rich=store.CreatePartitioned<int,Rich>("rich").Create();
        Assert.True(rich.TryGetValue(1,out var other));
        Assert.Equal((RichRow.Name,RichRow.Home,RichRow.Numbers),(other.Name,other.Home,other.Numbers));
    }
    private static void WithStore(Action<string> check){
        var root=TestPath.Directory(typeof(SavedFormat),Guid.NewGuid().ToString("N"));
        try{
            var directory=Path.Combine(root,"app");
            using(var store=StoreType.Open(directory)){
                using(var plain=store.CreatePartitionedSet<byte,Plain>("plain").Create()){
                    plain.Add(PlainRow);
                }
                using(var rich=store.CreatePartitioned<int,Rich>("rich").Create()){
                    rich.Add(1,RichRow);
                }
                store.Save();
            }
            //同じ版なら、今までどおり開く
            using(var store=StoreType.Open(directory)){
                CheckData(store);
            }
            check(directory);
        }finally{
            Directory.Delete(root,true);
        }
    }
    private static JsonNode Read(string directory)=>JsonNode.Parse(File.ReadAllText(Path.Combine(directory,"store.json")))!;
    private static void Edit(string directory,Action<JsonNode> change){
        var root=Read(directory);
        change(root);
        File.WriteAllText(Path.Combine(directory,"store.json"),root.ToJsonString());
    }
    /// <summary>例外で止まり、フォルダーの中のファイルが、増えも減りも変わりもしないこと。例外の文を返す。</summary>
    private static string RefuseUnchanged(string directory,Action open){
        var before=FolderContents.Read(directory);
        var error=Assert.Throws<InvalidDataException>(open);
        Assert.Equal(before,FolderContents.Read(directory));
        return error.Message;
    }
}
