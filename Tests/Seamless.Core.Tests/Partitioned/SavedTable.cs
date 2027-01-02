using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MemoryPack;
using Seamless.Execution;
using Seamless.Transactions.Tests;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
using Steps=global::Seamless.Collections.Partitioned.SavedTable.SaveStep;
/// <summary>独自の保存先の表を保存し、開き直す。壊れた保存は、何も変えずに断る。</summary>
public sealed partial class SavedTable{
    private const long Large=64L<<20;
    private const long Small=2L<<20;
    private const long Disk=1L<<30;
    /// <summary>12バイトなので、行の後ろに4バイトの余りができる。</summary>
    internal readonly record struct Number(int Key,int Version,byte Flag):global::Seamless.Collections.IRecord<int>;
    /// <summary>日時の列は、メモリと違う形で保存する。</summary>
    internal readonly record struct Dated(DateTimeOffset At,int Version);
    [MemoryPackable]internal readonly partial record struct Text(string Key,int Version,string? Note):global::Seamless.Collections.IRecord<string>;
    private static Number NumberOf(int i,int version)=>new(i,version,(byte)(i&1));
    private static Dated DatedOf(int i,int version)=>new(new(2026,12,27,0,0,i%60,TimeSpan.FromMinutes(-(i%600))),version);
    private static string KeyOf(int i)=>"行"+i;
    private static Text TextOf(int i,int version){
        if(i%5==0){
            return new(KeyOf(i),version,null);
        }else{
            return new(KeyOf(i),version,new('あ',(i+version*7)%40));
        }
    }
    /// <summary>3つのコレクションを同じ手順で試すための入口。行は番号で決まり、版で中身が変わる。</summary>
    private interface IRows:IDisposable{
        void Put(int i,int version,int? before);
        void Remove(int i,int version);
        void Clear();
        long Count{get;}
        void Check(int i,int version);
        /// <summary>全件の番号と版。</summary>
        IEnumerable<(int Number,int Version)> Read();
    }
    private sealed class Rows<TCollection>(TCollection target,IDisposable data,Action<TCollection,int,int,int?> put,Action<TCollection,int,int> remove,Action<TCollection> clear,Func<TCollection,long> count,Action<TCollection,int,int> check,Func<TCollection,IEnumerable<(int,int)>> read):IRows where TCollection:IDisposable{
        public void Put(int i,int version,int? before)=>put(target,i,version,before);
        public void Remove(int i,int version)=>remove(target,i,version);
        public void Clear()=>clear(target);
        public long Count=>count(target);
        public void Check(int i,int version)=>check(target,i,version);
        public IEnumerable<(int Number,int Version)> Read()=>read(target);
        public void Dispose(){
            target.Dispose();
            data.Dispose();
        }
    }
    private static IRows OpenDictionary<TKey,TValue>(CommonStore store,Func<int,TKey> keyOf,Func<int,int,TValue> valueOf,Func<TKey,int> numberOf,Func<TValue,int> versionOf) where TKey:notnull{
        var data=store.CreatePartitioned<TKey,TValue>("rows");
        return new Rows<global::Seamless.Collections.Partitioned.Dictionary<TKey,TValue>>(data.Create(),data,
            (rows,i,version,_)=>rows[keyOf(i)]=valueOf(i,version),
            (rows,i,_)=>Assert.True(rows.Remove(keyOf(i))),
            rows=>rows.Clear(),rows=>rows.Count,
            (rows,i,version)=>{
                Assert.True(rows.TryGetValue(keyOf(i),out var found));
                Assert.Equal(valueOf(i,version),found);
            },
            rows=>rows.Select(pair=>(numberOf(pair.Key),versionOf(pair.Value))));
    }
    private static IRows OpenSet<TKey,TRecord>(CommonStore store,Func<int,TKey> keyOf,Func<int,int,TRecord> rowOf,Func<TRecord,(int,int)> read) where TRecord:global::Seamless.Collections.IRecord<TKey>{
        var data=store.CreatePartitionedSet<TKey,TRecord>("rows");
        return new Rows<Set<TKey,TRecord>>(data.Create(),data,
            (rows,i,version,before)=>{
                Assert.Equal(before is not null,rows.Remove(keyOf(i)));
                Assert.True(rows.Add(rowOf(i,version)));
            },
            (rows,i,_)=>Assert.True(rows.Remove(keyOf(i))),
            rows=>rows.Clear(),rows=>rows.Count,
            (rows,i,version)=>{
                Assert.True(rows.TryGetValue(keyOf(i),out var found));
                Assert.Equal(rowOf(i,version),found);
            },
            rows=>rows.Select(read));
    }
    private static IRows OpenHashSet<T>(CommonStore store,Func<int,int,T> rowOf,Func<T,(int,int)> read){
        var data=store.CreatePartitionedHashSet<T>("rows");
        return new Rows<global::Seamless.Collections.Partitioned.HashSet<T>>(data.Create(),data,
            (rows,i,version,before)=>{
                if(before is {} old){
                    Assert.True(rows.Remove(rowOf(i,old)));
                }else{
                }
                Assert.True(rows.Add(rowOf(i,version)));
            },
            (rows,i,version)=>Assert.True(rows.Remove(rowOf(i,version))),
            rows=>rows.Clear(),rows=>rows.Count,
            (rows,i,version)=>Assert.True(rows.Contains(rowOf(i,version))),
            rows=>rows.Select(read));
    }
    private static int NumberOf(string key)=>int.Parse(key.AsSpan(1));
    private static IRows Open(CommonStore store,string kind)=>kind switch{
        "Dictionary"=>OpenDictionary(store,static i=>i,DatedOf,static key=>key,static value=>value.Version),
        "Set"=>OpenSet<int,Number>(store,static i=>i,NumberOf,static row=>(row.Key,row.Version)),
        "HashSet"=>OpenHashSet(store,NumberOf,static row=>(row.Key,row.Version)),
        "TextDictionary"=>OpenDictionary(store,KeyOf,TextOf,NumberOf,static value=>value.Version),
        "TextSet"=>OpenSet<string,Text>(store,KeyOf,TextOf,static row=>(NumberOf(row.Key),row.Version)),
        "TextHashSet"=>OpenHashSet(store,TextOf,static row=>(NumberOf(row.Key),row.Version)),
        _=>throw new ArgumentOutOfRangeException(nameof(kind)),
    };
    private static readonly string[] Kinds=["Dictionary","Set","HashSet","TextDictionary","TextSet","TextHashSet"];
    public static TheoryData<string,bool> Cases{
        get{
            var cases=new TheoryData<string,bool>();
            foreach(var kind in Kinds){
                cases.Add(kind,false);
                cases.Add(kind,true);
            }
            return cases;
        }
    }
    private static CommonStore OpenStore(string root,long memory=Large,long disk=Disk)=>CommonStore.Open(root,new(){MemoryBytes=memory,DiskBytes=disk});
    private static string FolderOf(string root)=>Path.Combine(root,"data","rows");
    private static string[] Names(string root,string pattern="*")=>[..Directory.EnumerateFiles(FolderOf(root),pattern).Select(path=>Path.GetFileName(path)!).Order(StringComparer.Ordinal)];
    /// <summary>全部のファイルとフォルダーの名前と中身。開いただけで作り直す、ストアの錠のファイルは除く。</summary>
    private static List<string> Snapshot(string root){
        var entries=new List<string>();
        foreach(var path in Directory.GetFileSystemEntries(root,"*",SearchOption.AllDirectories)){
            if(Directory.Exists(path)){
                entries.Add(path);
            }else if(Path.GetFileName(path)!="store.lock"){
                entries.Add(path+" "+Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
            }else{
            }
        }
        entries.Sort(StringComparer.Ordinal);
        return entries;
    }
    private static void WithRoot(Action<string> check){
        var root=TestPath.Directory(typeof(SavedTable),Guid.NewGuid().ToString("N"));
        try{
            check(root);
        }finally{
            Directory.Delete(root,true);
        }
    }
    private static void Compare(IRows rows,System.Collections.Generic.Dictionary<int,int> expected){
        Assert.Equal(expected.Count,rows.Count);
        var left=new System.Collections.Generic.Dictionary<int,int>(expected);
        foreach(var (number,version) in rows.Read()){
            Assert.True(left.Remove(number,out var wanted));
            Assert.Equal(wanted,version);
        }
        Assert.Empty(left);
        foreach(var (number,version) in expected){
            if(number%17==0){
                rows.Check(number,version);
            }else{
            }
        }
    }
    /// <summary>表を閉じたら、予算は全部戻る。</summary>
    private static void CheckReturned(CommonStore store){
        Assert.Equal(store.Limits.MemoryBytes,store.Budget.AvailableMemoryBytes);
        Assert.Equal(store.Limits.DiskBytes,store.Budget.AvailableTemporaryStorageBytes);
    }
    private static void Fill(string root,string kind,int count,int version=1){
        using var store=OpenStore(root);
        using var rows=Open(store,kind);
        for(var i=0;i<count;i++){
            rows.Put(i,version,null);
        }
        store.Save();
    }
    [Theory,MemberData(nameof(Cases)),Trait("Category","Integration")]public void Save(string kind,bool spills)=>WithRoot(root=>{
        var (memory,count)=(Large,3000);
        if(spills){
            (memory,count)=(Small,60000);
        }else{
        }
        var expected=new System.Collections.Generic.Dictionary<int,int>();
        var random=new Random(7);
        void Change(IRows rows,int version){
            for(var i=0;i<count;i++){
                var number=random.Next(count*5/4);
                var isKnown=expected.TryGetValue(number,out var before);
                if(!isKnown){
                    rows.Put(number,version,null);
                    expected[number]=version;
                }else if(i%4==0){
                    rows.Remove(number,before);
                    expected.Remove(number);
                }else if(before!=version){
                    rows.Put(number,version,before);
                    expected[number]=version;
                }else{
                }
            }
        }
        using(var store=OpenStore(root,memory)){
            using(var rows=Open(store,kind)){
                Change(rows,1);
                Change(rows,2);
                Assert.Equal(spills,Names(root,"spill-*").Length!=0);
                store.Save();
                Compare(rows,expected);
                //保存した後も使え、もう1度保存できる
                Change(rows,3);
                store.Save();
                //ファイルの大きさは、どれもディスクの上限で数える。一時ファイルの最後の塊だけは、中身より大きく数えることがある
                var over=store.Limits.DiskBytes-store.Budget.AvailableTemporaryStorageBytes-Directory.EnumerateFiles(FolderOf(root)).Sum(static path=>new FileInfo(path).Length);
                Assert.InRange(over,0,(1<<16)-1);
                Assert.True(spills||over==0);
                Compare(rows,expected);
            }
            CheckReturned(store);
        }
        //残すのは最新の1つだけ
        Assert.Equal(["list-0000000000000002.dat","rows-0000000000000002.dat"],Names(root));
        var saved=new System.Collections.Generic.Dictionary<int,int>(expected);
        for(var round=0;round<2;round++){
            using var store=OpenStore(root,memory);
            using(var rows=Open(store,kind)){
                Compare(rows,saved);
                //保存せずに閉じると、前の内容のまま
                Change(rows,4+round);
                Compare(rows,expected);
                expected=new(saved);
            }
            CheckReturned(store);
        }
        using(var store=OpenStore(root,memory)){
            using var rows=Open(store,kind);
            Change(rows,6);
            Change(rows,7);
            store.Save();
        }
        using(var store=OpenStore(root,memory)){
            using var rows=Open(store,kind);
            Compare(rows,expected);
            rows.Clear();
            expected.Clear();
            store.Save();
            Assert.Empty(Names(root,"rows-*"));
        }
        using(var store=OpenStore(root,memory)){
            using var rows=Open(store,kind);
            Compare(rows,expected);
            Change(rows,8);
            store.Save();
        }
        using(var store=OpenStore(root,memory)){
            using var rows=Open(store,kind);
            Compare(rows,expected);
        }
    });
    [Fact,Trait("Category","Integration")]public void DeadBytesAreCleared()=>WithRoot(root=>{
        //前に置いた長い値の残りは、保存したファイルに出ない
        using(var store=OpenStore(root)){
            using var rows=store.CreatePartitioned<int,string>("rows").Create();
            rows[1]="短い値のあとに秘密の文字";
            rows[1]="短い値";
            store.Save();
            Assert.Equal("短い値",rows[1]);
        }
        var bytes=File.ReadAllBytes(Path.Combine(FolderOf(root),Names(root,"rows-*").Single()));
        Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("短い値"))>0);
        Assert.Equal(-1,bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("秘密")));
    });
    [Fact,Trait("Category","Integration")]public void SaveWhileEnumerating()=>WithRoot(root=>{
        Fill(root,"Set",60000);
        using var store=OpenStore(root,16L<<20);
        using var rows=store.CreatePartitionedSet<int,Number>("rows").Create();
        using(var reader=rows.GetEnumerator()){
            Assert.True(reader.MoveNext());
            for(var i=0;i<60000;i+=2){
                Assert.True(rows.Remove(i));
            }
            store.Save();
            rows.Clear();
            rows.Add(NumberOf(-1,9));
            store.Save();
            //始めた時点の行が、前の保存のファイルを消した後も読める
            var read=1;
            while(reader.MoveNext()){
                Assert.Equal(1,reader.Current.Version);
                read++;
            }
            Assert.Equal(60000,read);
        }
        store.Save();
        Assert.Single(Names(root,"rows-*"));
        Assert.Equal([NumberOf(-1,9)],rows);
        //前の時点のために残した行は、保存に入らない
        store.Load();
        Assert.Equal([NumberOf(-1,9)],rows);
    });
    [Fact,Trait("Category","Integration")]public void Load()=>WithRoot(root=>{
        using var store=OpenStore(root,Small);
        using var rows=Open(store,"TextSet");
        var expected=new System.Collections.Generic.Dictionary<int,int>();
        for(var i=0;i<30000;i++){
            rows.Put(i,1,null);
            expected.Add(i,1);
        }
        var token=store.Save();
        for(var i=0;i<30000;i+=3){
            rows.Remove(i,1);
        }
        rows.Put(1,2,1);
        store.Load();
        Compare(rows,expected);
        rows.Clear();
        store.Load(token);
        Compare(rows,expected);
        //読めない保存なら、今の内容は変わらない
        rows.Put(1,2,1);
        expected[1]=2;
        //Windows では、表が開いている行のファイルは外から書けない。毎回読み直す一覧のファイルを壊す
        var path=Path.Combine(FolderOf(root),Names(root,OperatingSystem.IsWindows()?"list-*":"rows-*").Single());
        var bytes=File.ReadAllBytes(path);
        using(var file=new FileStream(path,new FileStreamOptions{Access=FileAccess.Write,Share=FileShare.ReadWrite|FileShare.Delete})){
            file.Position=bytes.Length-20;
            file.WriteByte((byte)(bytes[^20]^1));
        }
        Assert.Throws<InvalidDataException>(()=>store.Load());
        Assert.Throws<InvalidDataException>(()=>store.Load(token));
        rows.Check(1,2);
        Assert.Equal(expected.Count,rows.Count);
    });
    private static void Edit(string root,Action<JsonNode,JsonNode> change){
        var path=Path.Combine(root,"store.json");
        var manifest=JsonNode.Parse(File.ReadAllText(path))!;
        var components=manifest["Checkpoints"]![0]!["Components"]!;
        var state=JsonNode.Parse((string)components["rows"]!)!;
        change(manifest,state);
        components["rows"]=state.ToJsonString();
        File.WriteAllText(path,manifest.ToJsonString());
    }
    /// <summary>開けないことと、フォルダーの中身が変わらないことを確かめる。</summary>
    private static string Refuse(string root,Action<CommonStore> open){
        var before=Snapshot(root);
        var message=Assert.Throws<InvalidDataException>(()=>{
            using var store=OpenStore(root);
            open(store);
        }).Message;
        Assert.Equal(before,Snapshot(root));
        return message;
    }
    [Theory,InlineData("Dictionary"),InlineData("TextSet"),Trait("Category","Integration")]public void Broken(string kind)=>WithRoot(root=>{
        Fill(root,kind,2000);
        //前の実行が残したファイル。検査が通るまで消さない
        var leftovers=new[]{"spill-0.tmp","index-0.tmp","rows-00000000000000ff.dat","list-0000000000000100.dat"};
        foreach(var name in leftovers){
            File.WriteAllText(Path.Combine(FolderOf(root),name),"残り");
        }
        File.WriteAllText(Path.Combine(FolderOf(root),"利用者のメモ.txt"),"残す");
        foreach(var name in new[]{"rows-0000000000000001.dat","list-0000000000000001.dat"}){
            var path=Path.Combine(FolderOf(root),name);
            var bytes=File.ReadAllBytes(path);
            foreach(var at in new[]{0,8,16,32,bytes.Length/3,bytes.Length/2,bytes.Length-1}){
                var broken=(byte[])bytes.Clone();
                broken[at]^=1;
                File.WriteAllBytes(path,broken);
                Refuse(root,store=>Open(store,kind));
            }
            File.WriteAllBytes(path,bytes[..^1]);
            Assert.Contains("長さ",Refuse(root,store=>Open(store,kind)));
            File.WriteAllBytes(path,[]);
            Refuse(root,store=>Open(store,kind));
            File.Delete(path);
            Assert.Contains("ありません",Refuse(root,store=>Open(store,kind)));
            File.WriteAllBytes(path,bytes);
        }
        var folder=FolderOf(root);
        Directory.Move(folder,folder+"2");
        Assert.Contains("フォルダーがありません",Refuse(root,store=>Open(store,kind)));
        Directory.Move(folder+"2",folder);
        using(var store=OpenStore(root)){
            using var rows=Open(store,kind);
            Compare(rows,Enumerable.Range(0,2000).ToDictionary(static i=>i,static _=>1));
            Assert.Equal(["list-0000000000000001.dat","rows-0000000000000001.dat","利用者のメモ.txt"],Names(root));
        }
    });
    [Fact,Trait("Category","Integration")]public void Refused()=>WithRoot(root=>{
        Fill(root,"Set",100);
        var manifest=File.ReadAllText(Path.Combine(root,"store.json"));
        void Try(string message,Action<JsonNode,JsonNode> change,Action<CommonStore> open){
            Edit(root,change);
            Assert.Contains(message,Refuse(root,open));
            File.WriteAllText(Path.Combine(root,"store.json"),manifest);
        }
        void Same(CommonStore store)=>Open(store,"Set");
        void Nothing(JsonNode manifest,JsonNode state){}
        Try("形式の番号は 2",static (_,state)=>state["Format"]=2,Same);
        Try("保存ではありません",static (_,state)=>state["Mark"]="other",Same);
        Try("検査用の数",static (_,state)=>state["Hash"]="0000000000000000",Same);
        Try("目録の状態",static (_,state)=>state["List"]="../list-0000000000000001.dat",Same);
        Try("一覧の数",static (_,state)=>state["Rows"]=99,Same);
        Try($".NET {Environment.Version.Major+1} で保存",static (manifest,_)=>manifest["Saved"]!["Dotnet"]=Environment.Version.Major+1,Same);
        //行の形かコレクションの種類が違う
        Try("保存の形",Nothing,static store=>store.CreatePartitionedSet<int,Changed>("rows"));
        Try("保存の形",Nothing,static store=>store.CreatePartitionedHashSet<int>("rows"));
        Try("Dictionary として",static (_,state)=>state["Kind"]="Dictionary",Same);
        using var store=OpenStore(root);
        using var rows=Open(store,"Set");
        Assert.Equal(100,rows.Count);
    });
    internal readonly record struct Changed(int Key,long Version,byte Flag):global::Seamless.Collections.IRecord<int>;
    [Theory,MemberData(nameof(Cases)),Trait("Category","Integration")]public void Mixing(string kind,bool spills)=>WithRoot(root=>{
        var (memory,count)=(Large,3000);
        if(spills){
            (memory,count)=(Small,60000);
        }else{
        }
        Fill(root,kind,count);
        var expected=Enumerable.Range(0,count).ToDictionary(static i=>i,static _=>1);
        //混ぜ方の番号が違う保存は、1件ずつ入れ直す。次の保存で今の番号になる
        Edit(root,static (_,state)=>state["Mixing"]=0);
        using(var store=OpenStore(root,memory)){
            using var rows=Open(store,kind);
            Compare(rows,expected);
            store.Save();
        }
        Edit(root,static (_,state)=>Assert.Equal(RowBytes.Mixing,(int)state["Mixing"]!));
        using(var store=OpenStore(root,memory)){
            using var rows=Open(store,kind);
            Compare(rows,expected);
        }
    });
    [Fact,Trait("Category","Unit")]public void MixingNumber(){
        //この数が変わったら、RowBytes.Mixing を増やす
        Assert.Equal(1,RowBytes.Mixing);
        var number=1;
        var wide=1L;
        Assert.Equal((MixingOfInt,MixingOfLong,MixingOfBytes),(SavedForm<int>.Hash(ref number),SavedForm<long>.Hash(ref wide),RowBytes.Hash("混ぜ方の番号"u8)));
    }
    private const ulong MixingOfInt=12994781566227106604;
    private const ulong MixingOfLong=12994781566227106604;
    private const ulong MixingOfBytes=7599851927881716166;
    private sealed class Other(string name):IStoreComponent{
        public string Name{get;}=name;
        internal Action? OnFlush;
        internal Action? OnCommitted;
        public string Save()=>"other";
        public void Flush()=>this.OnFlush?.Invoke();
        public void Load(string state){}
        public void SaveCommitted()=>this.OnCommitted?.Invoke();
        public void Dispose(){}
    }
    [Fact,Trait("Category","Integration")]public void FailedSave()=>WithRoot(root=>{
        using(var store=OpenStore(root)){
            var other=store.Register(new Other("other"));
            using var rows=Open(store,"Set");
            rows.Put(1,1,null);
            store.Save();
            var before=Names(root);
            //目録を書く前に止まった保存は残らない
            rows.Put(1,2,1);
            other.OnFlush=static ()=>throw new IOException("止める");
            Assert.Throws<IOException>(()=>store.Save());
            Assert.Equal(before,Names(root));
            Assert.Throws<IOException>(()=>store.Save());
            Assert.Equal(before,Names(root));
            store.Load();
            rows.Check(1,1);
            Assert.Equal(before,Names(root));
            //確定した後に、ほかの子資源の後始末が例外になっても、確定した保存を消さない
            other.OnFlush=null;
            other.OnCommitted=static ()=>throw new IOException("止める");
            rows.Put(1,3,1);
            Assert.Throws<IOException>(()=>store.Save());
            rows.Put(1,4,3);
            other.OnCommitted=null;
            other.OnFlush=static ()=>throw new IOException("止める");
            Assert.Throws<IOException>(()=>store.Save());
        }
        using(var store=OpenStore(root)){
            using var rows=Open(store,"Set");
            rows.Check(1,3);
            Assert.Equal(2,Names(root).Length);
        }
    });
    [Fact,Trait("Category","Integration")]public void DiskLimit()=>WithRoot(root=>{
        Fill(root,"Set",20000);
        var before=Snapshot(root);
        var used=Directory.EnumerateFiles(FolderOf(root)).Sum(static path=>new FileInfo(path).Length);
        using(var store=OpenStore(root,disk:used+used/2)){
            using var rows=Open(store,"Set");
            for(var i=0;i<20000;i++){
                rows.Put(i,2,1);
            }
            Assert.Throws<ResourceLimitException>(()=>store.Save());
            Assert.Equal(before,Snapshot(root));
            Assert.Equal(20000,rows.Count);
            rows.Check(1,2);
        }
        //上限より大きい保存は開けない。ファイルは変わらない
        using(var store=OpenStore(root,disk:used-1)){
            Assert.Throws<ResourceLimitException>(()=>Open(store,"Set"));
        }
        Assert.Equal(before,Snapshot(root));
    });
    [Fact,Trait("Category","Integration")]public void TemporaryStore(){
        //一時ストアでも、保存した表を閉じて作り直せる
        using var store=CommonStore.CreateTemporary(new(){MemoryBytes=Large,DiskBytes=Disk});
        using(var rows=Open(store,"TextDictionary")){
            rows.Put(1,1,null);
            store.Save();
            rows.Put(2,1,null);
        }
        Assert.Throws<InvalidDataException>(()=>store.CreatePartitioned<int,int>("rows"));
        using(var rows=Open(store,"TextDictionary")){
            Compare(rows,new(){[1]=1});
        }
    }
    [Fact,Trait("Category","Integration")]public void OneRowBlocks()=>WithRoot(root=>{
        //塊より大きい行と、メモリマップした索引
        static string ValueOf(int i)=>new((char)('a'+i%26),100_000+i);
        using(var store=OpenStore(root)){
            using var rows=store.CreatePartitioned<int,string>("rows",index:global::Seamless.Collections.Partitioned.IndexPlacement.Mapped).Create();
            for(var i=0;i<50;i++){
                rows.Add(i,ValueOf(i));
            }
            store.Save();
        }
        using(var store=OpenStore(root,Small)){
            using var rows=store.CreatePartitioned<int,string>("rows",100_000,index:global::Seamless.Collections.Partitioned.IndexPlacement.Mapped).Create();
            for(var i=0;i<50;i++){
                Assert.Equal(ValueOf(i),rows[i]);
            }
        }
    });
    internal sealed class Pair<TLock>(CommonStore store):PartitionedContainer<TLock>(store,0) where TLock:struct,IContainerLock{
        internal global::Seamless.Collections.Partitioned.DictionaryStore<TKey,TValue,TTable> Add<TKey,TValue,TTable>(string name) where TTable:struct,ILockIn<TLock> =>this.CreateDictionary<TKey,TValue,TTable>(name);
        internal global::Seamless.Collections.Partitioned.SetStore<TKey,TRecord,TTable> AddSet<TKey,TRecord,TTable>(string name) where TRecord:global::Seamless.Collections.IRecord<TKey> where TTable:struct,ILockIn<TLock> =>this.CreateSet<TKey,TRecord,TTable>(name);
        internal TableGroup BeginBoth(bool whole=false)=>this.Begin(0,3,whole);
    }
    [Fact,Trait("Category","Integration")]public void SharedTables(){
        WithRoot(static root=>Share<SeparateLocks,TableLock,TableLock>(root));
        WithRoot(static root=>Share<SeparateLocks,RangeLock,TableLock>(root));
        WithRoot(static root=>Share<SeparateLocks,RangeLock,RangeLock>(root));
        WithRoot(static root=>Share<DatabaseLock,GuardedByDatabase,GuardedByDatabase>(root));
    }
    /// <summary>2つの表をまとめて変えている間に保存しても、2つは同じ時点の内容になる。</summary>
    private static void Share<TLock,TFirst,TSecond>(string root) where TLock:struct,IContainerLock where TFirst:struct,ILockIn<TLock> where TSecond:struct,ILockIn<TLock>{
        const int Keys=20000;
        for(var round=0;round<3;round++){
            using var store=OpenStore(root,4L<<20);
            using var pair=new Pair<TLock>(store);
            var first=pair.Add<int,long,TFirst>("rows");
            var second=pair.Add<string,long,TSecond>("other");
            Check(first,second);
            using var stop=new CancellationTokenSource();
            var writers=Enumerable.Range(0,3).Select(seed=>Task.Factory.StartNew(()=>{
                var random=new Random(seed);
                while(!stop.IsCancellationRequested){
                    using var both=pair.BeginBoth(true);
                    var one=both.Table<global::Seamless.Collections.Partitioned.Dictionary<int,long,TFirst>>(0);
                    var two=both.Table<global::Seamless.Collections.Partitioned.Dictionary<string,long,TSecond>>(1);
                    for(var i=0;i<20;i++){
                        var key=random.Next(Keys);
                        one.TryGetValue(key,out var value);
                        one[key]=value+1;
                        two[KeyOf(key)]=value+1;
                        //使いながらストアを呼んでも、保存と互いに待ち続けない
                        _=store.CurrentCheckpoint;
                    }
                }
            },TaskCreationOptions.LongRunning)).ToArray();
            for(var i=0;i<5;i++){
                Thread.Sleep(20);
                store.Save();
            }
            stop.Cancel();
            Task.WaitAll(writers);
            Check(first,second);
            using(first.BeginWrite()){
                Assert.Throws<InvalidOperationException>(()=>store.Save());
            }
        }
        static void Check(global::Seamless.Collections.Partitioned.DictionaryStore<int,long,TFirst> first,global::Seamless.Collections.Partitioned.DictionaryStore<string,long,TSecond> second){
            var one=first.ReadSnapshot().ToDictionary(static pair=>KeyOf(pair.Key),static pair=>pair.Value);
            var two=second.ReadSnapshot().ToDictionary();
            Assert.Equal(one.Count,two.Count);
            Assert.All(one,pair=>Assert.Equal(pair.Value,two[pair.Key]));
        }
    }
    // ---- 変わった塊だけを書く保存と、保存している間の同時利用 ----
    private static long SizeOf(string root,string pattern="*")=>Directory.EnumerateFiles(FolderOf(root),pattern).Sum(static path=>new FileInfo(path).Length);
    private static void AtStep(Action<Steps,string> action,Action body){
        global::Seamless.Collections.Partitioned.SavedTable.BeforeStep=action;
        try{
            body();
        }finally{
            global::Seamless.Collections.Partitioned.SavedTable.BeforeStep=null;
        }
    }
    [Fact,Trait("Category","Unit")]public void ChooseRewrites(){
        static long[] Choose(long unsaved,params (long,long,long)[] files)=>[..global::Seamless.Collections.Partitioned.SavedTable.ChooseRewrites(unsaved,files).Order()];
        //何も変わっていない
        Assert.Empty(Choose(0,(1,1000,1000),(2,400,400)));
        //半分以上が不要な行のファイルは、いつも写す
        Assert.Equal([1],Choose(0,(1,500,1000),(2,600,1000)));
        //少しだけ変えたときは、大きいファイルに触らない
        Assert.Empty(Choose(10,(1,1000,1000),(2,20,20)));
        Assert.Equal([2],Choose(20,(1,1000,1000),(2,20,20)));
        //小さい順に足していき、合計が次のファイルに届いたら一緒にまとめる
        Assert.Equal([1,2,3],Choose(1,(1,11,11),(2,6,6),(3,5,5)));
        //同じ量の保存をくり返しても、ファイルの数と、写した量の合計は対数で済む
        var files=new System.Collections.Generic.Dictionary<long,long>();
        var written=0L;
        for(var save=1L;save<=1000;save++){
            var chosen=global::Seamless.Collections.Partitioned.SavedTable.ChooseRewrites(1,files.Select(static file=>(file.Key,file.Value,file.Value)));
            var size=1L;
            foreach(var number in chosen){
                files.Remove(number,out var moved);
                size+=moved;
            }
            files.Add(save,size);
            written+=size;
            Assert.InRange(files.Count,1,10);
        }
        Assert.Equal(1000,files.Values.Sum());
        Assert.InRange(written,1000,10000);
    }
    [Theory,MemberData(nameof(Cases)),Trait("Category","Integration")]public void WritesOnlyChanges(string kind,bool spills)=>WithRoot(root=>{
        var (memory,count)=(Large,20000);
        if(spills){
            (memory,count)=(Small,80000);
        }else{
        }
        Fill(root,kind,count);
        var expected=Enumerable.Range(0,count).ToDictionary(static i=>i,static _=>1);
        using(var store=OpenStore(root,memory)){
            using var rows=Open(store,kind);
            var before=Snapshot(root).Where(static entry=>!entry.Contains("store.json")).ToArray();
            //読んだだけなら、保存しても何も書かない
            var random=new Random(3);
            for(var round=0;round<4;round++){
                for(var i=0;i<count;i++){
                    rows.Check(random.Next(count),1);
                }
                AtStep(static (step,_)=>Assert.Equal(Steps.Delete,step),()=>store.Save());
                Assert.Equal(before,Snapshot(root).Where(static entry=>!entry.Contains("store.json")));
            }
            //1行だけ変えると、その行の塊と、一覧だけを書く
            var list=SizeOf(root,"list-*");
            var first=SizeOf(root,"rows-*");
            for(var round=0;round<2;round++){
                rows.Put(5,2+round,1+round);
                expected[5]=2+round;
                var blocks=0;
                AtStep((step,_)=>{
                    if(step==Steps.Block){
                        blocks++;
                    }else{
                    }
                },()=>store.Save());
                Assert.Equal(1,blocks);
                Assert.InRange(SizeOf(root,"rows-*")-first,1,1000);
                Assert.InRange(SizeOf(root,"list-*")-list,0,2000);
                Assert.Equal(2,Names(root,"rows-*").Length);
            }
            //1行だけ消すと、一覧だけを書く
            rows.Remove(7,1);
            expected.Remove(7);
            AtStep(static (step,_)=>Assert.NotEqual(Steps.Block,step),()=>store.Save());
            Compare(rows,expected);
        }
        using(var store=OpenStore(root,memory)){
            using var rows=Open(store,kind);
            Compare(rows,expected);
        }
    });
    [Theory,MemberData(nameof(Cases)),Trait("Category","Integration")]public void RepeatedSaves(string kind,bool spills)=>WithRoot(root=>{
        var (memory,count)=(Large,5000);
        if(spills){
            (memory,count)=(Small,60000);
        }else{
        }
        Fill(root,kind,count);
        var full=SizeOf(root);
        var expected=Enumerable.Range(0,count).ToDictionary(static i=>i,static _=>1);
        var random=new Random(11);
        for(var part=0;part<2;part++){
            using var store=OpenStore(root,memory);
            using var rows=Open(store,kind);
            for(var save=0;save<50;save++){
                //1行、10行、3%の行を変える保存を混ぜる
                var changes=1;
                if(save%10==9){
                    changes=count*3/100;
                }else if(save%3==0){
                    changes=10;
                }else{
                }
                for(var i=0;i<changes;i++){
                    var number=random.Next(count);
                    var isKnown=expected.TryGetValue(number,out var before);
                    var version=2+part*50+save;
                    if(!isKnown){
                        rows.Put(number,version,null);
                        expected[number]=version;
                    }else if(i%5==4){
                        rows.Remove(number,before);
                        expected.Remove(number);
                    }else if(before!=version){
                        rows.Put(number,version,before);
                        expected[number]=version;
                    }else{
                    }
                }
                store.Save();
                //不要な行とファイルが増え続けない
                Assert.InRange(SizeOf(root,"rows-*"),1,full*5/2);
                Assert.InRange(Names(root,"rows-*").Length,1,20);
                Assert.Single(Names(root,"list-*"));
            }
            Compare(rows,expected);
            Assert.InRange(SizeOf(root,"list-*"),1,full/4);
        }
        using(var store=OpenStore(root,memory)){
            using var rows=Open(store,kind);
            Compare(rows,expected);
        }
    });
    [Fact,Trait("Category","Integration")]public void SavedBlocksLeaveMemoryWithoutWriting()=>WithRoot(root=>{
        using var store=OpenStore(root,8L<<20);
        using var pair=new Pair<SeparateLocks>(store);
        var first=pair.Add<int,long,TableLock>("rows");
        var second=pair.Add<int,long,TableLock>("other");
        using(var rows=first.BeginWrite()){
            for(var i=0;i<150_000;i++){
                rows[i]=i;
            }
        }
        Assert.Empty(Names(root,"spill-*"));
        store.Save();
        using(var rows=second.BeginWrite()){
            for(var i=0;i<200_000;i++){
                rows[i]=i;
            }
        }
        Assert.Empty(Names(root,"spill-*"));
        using(var rows=first.BeginRead()){
            for(var i=0;i<150_000;i++){
                Assert.Equal(i,rows[i]);
            }
        }
        //ディスクの上限に達していても、保存した塊は手放せる
        Assert.Equal(150_000,first.ReadSnapshot().Count());
    });
    [Theory,InlineData(false),InlineData(true),Trait("Category","Integration")]public void SaveWithOpenEnumerations(bool ranges){
        if(ranges){
            WithRoot(static root=>Enumerate<RangeLock>(root));
        }else{
            WithRoot(static root=>Enumerate<TableLock>(root));
        }
        static void Enumerate<TLock>(string root) where TLock:struct,ILockIn<SeparateLocks>{
            const int Count=60000;
            var expected=new System.Collections.Generic.Dictionary<int,int>();
            using(var store=OpenStore(root,4L<<20)){
                using var pair=new Pair<SeparateLocks>(store);
                var table=pair.AddSet<int,Number,TLock>("rows");
                using(var rows=table.BeginWrite()){
                    for(var i=0;i<Count;i++){
                        Assert.True(rows.Add(NumberOf(i,1)));
                        expected.Add(i,1);
                    }
                }
                store.Save();
                var readers=new List<(IEnumerator<Number> Rows,System.Collections.Generic.Dictionary<int,int> Expected)>();
                var random=new Random(5);
                for(var version=2;version<8;version++){
                    //開いた時点の内容を覚えておき、保存と変更の後で読み進める
                    var reader=table.ReadSnapshot().GetEnumerator();
                    var left=new System.Collections.Generic.Dictionary<int,int>(expected);
                    Read(reader,left,1000);
                    readers.Add((reader,left));
                    using(var rows=table.BeginWrite()){
                        for(var i=0;i<1500;i++){
                            var number=random.Next(Count);
                            if(expected.Remove(number)){
                                Assert.True(rows.Remove(number));
                            }else{
                            }
                            if(i%3!=0){
                                Assert.True(rows.Add(NumberOf(number,version)));
                                expected.Add(number,version);
                            }else{
                            }
                        }
                    }
                    store.Save();
                    foreach(var (each,wanted) in readers){
                        Read(each,wanted,5000);
                    }
                }
                foreach(var (each,wanted) in readers){
                    Read(each,wanted,int.MaxValue);
                    Assert.Empty(wanted);
                    each.Dispose();
                }
                store.Save();
                Check(table,expected);
            }
            using(var store=OpenStore(root,4L<<20)){
                using var pair=new Pair<SeparateLocks>(store);
                Check(pair.AddSet<int,Number,TLock>("rows"),expected);
                Assert.Empty(Names(root,"*.tmp"));
            }
        }
        static void Read(IEnumerator<Number> rows,System.Collections.Generic.Dictionary<int,int> expected,int count){
            for(var i=0;i<count&&rows.MoveNext();i++){
                Assert.True(expected.Remove(rows.Current.Key,out var version));
                Assert.Equal(version,rows.Current.Version);
            }
        }
        static void Check<TLock>(global::Seamless.Collections.Partitioned.SetStore<int,Number,TLock> table,System.Collections.Generic.Dictionary<int,int> expected) where TLock:struct,ILockStrategy{
            var left=new System.Collections.Generic.Dictionary<int,int>(expected);
            using var rows=table.ReadSnapshot().GetEnumerator();
            Read(rows,left,int.MaxValue);
            Assert.Empty(left);
        }
    }
    // ---- 同時利用 ----
    [Fact,Trait("Category","Integration")]public void SaveDoesNotBlockUsers(){
        WithRoot(static root=>Use<SeparateLocks,TableLock>(root));
        WithRoot(static root=>Use<SeparateLocks,RangeLock>(root));
        WithRoot(static root=>Use<DatabaseLock,GuardedByDatabase>(root));
        static void Use<TLock,TTable>(string root) where TLock:struct,IContainerLock where TTable:struct,ILockIn<TLock>{
            const int Count=20000;
            using(var store=OpenStore(root)){
                using var pair=new Pair<TLock>(store);
                var table=pair.Add<int,long,TTable>("rows");
                using(var rows=table.BeginWrite()){
                    for(var i=0;i<Count;i++){
                        rows[i]=1;
                    }
                }
                var tries=0;
                //塊を書いている間も、書き終えて目録を書く前も、ほかの人は読み書きできる。変えた内容は、途中の保存に入らない
                AtStep((step,path)=>{
                    if(step is Steps.Block or Steps.Sync&&tries<2&&path.Contains("rows")){
                        tries++;
                        var user=Task.Factory.StartNew(()=>{
                            using(var rows=table.BeginWrite()){
                                for(var i=0;i<Count;i+=3){
                                    Assert.True(rows.Remove(i)==(tries==1));
                                }
                                for(var i=1;i<Count;i+=3){
                                    rows[i]=1+tries;
                                }
                            }
                            using(var rows=table.BeginRead()){
                                Assert.False(rows.ContainsKey(0));
                                Assert.Equal(1+tries,rows[1]);
                                Assert.Equal(1,rows[2]);
                            }
                        },TaskCreationOptions.LongRunning);
                        Assert.True(user.Wait(TimeSpan.FromSeconds(30)));
                    }else{
                    }
                },()=>store.Save());
                Assert.Equal(2,tries);
                using(var rows=table.BeginRead()){
                    Assert.Equal(Count-(Count+2)/3,rows.Count);
                    Assert.Equal(3,rows[1]);
                }
            }
            using(var store=OpenStore(root)){
                using var pair=new Pair<TLock>(store);
                var rows=pair.Add<int,long,TTable>("rows").ReadSnapshot().ToArray();
                Assert.Equal(Count,rows.Length);
                Assert.All(rows,static pair=>Assert.Equal(1,pair.Value));
            }
        }
    }
    /// <summary>確定した保存のファイルだけを写す。表を使っている人がいる間に呼んでよい。</summary>
    private static void CopySaved(string from,string to){
        Directory.CreateDirectory(to);
        File.Copy(Path.Combine(from,"store.json"),Path.Combine(to,"store.json"));
        foreach(var folder in Directory.EnumerateDirectories(Path.Combine(from,"data"))){
            var target=Path.Combine(to,"data",Path.GetFileName(folder));
            Directory.CreateDirectory(target);
            foreach(var path in Directory.GetFiles(folder,"*.dat")){
                try{
                    File.Copy(path,Path.Combine(target,Path.GetFileName(path)));
                }catch(FileNotFoundException){
                    // 前の保存のファイルを、表を使う人が片付けた
                }
            }
        }
    }
    [Theory,InlineData("Table"),InlineData("Mixed"),InlineData("Range"),InlineData("Database"),InlineData("SingleUser"),Trait("Category","Integration")]public void TotalsStayEqual(string kind)=>WithRoot(root=>{
        switch(kind){
            case "Table":
                Move<SeparateLocks,TableLock,TableLock>(root,4);
                break;
            case "Mixed":
                Move<SeparateLocks,RangeLock,TableLock>(root,4);
                break;
            case "Range":
                Move<SeparateLocks,RangeLock,RangeLock>(root,4);
                break;
            case "Database":
                Move<DatabaseLock,GuardedByDatabase,GuardedByDatabase>(root,4);
                break;
            default:
                Move<SingleUser,SingleUser,SingleUser>(root,0);
                break;
        }
    });
    /// <summary>1つの表からもう1つの表へ数を移し続ける間に保存する。どの保存でも、2つの表の合計は変わらない。</summary>
    private static void Move<TLock,TFirst,TSecond>(string root,int threads) where TLock:struct,IContainerLock where TFirst:struct,ILockIn<TLock> where TSecond:struct,ILockIn<TLock>{
        const int Keys=30000;
        const long Total=Keys*100L;
        var live=Path.Combine(root,"live");
        using(var store=OpenStore(live,4L<<20)){
            using var pair=new Pair<TLock>(store);
            var first=pair.Add<int,long,TFirst>("rows");
            var second=pair.Add<string,long,TSecond>("other");
            using(var both=pair.BeginBoth(true)){
                var one=both.Table<global::Seamless.Collections.Partitioned.Dictionary<int,long,TFirst>>(0);
                for(var i=0;i<Keys;i++){
                    one[i]=100;
                }
            }
            using var stop=new CancellationTokenSource();
            void Step(Random random){
                using var both=pair.BeginBoth(true);
                var one=both.Table<global::Seamless.Collections.Partitioned.Dictionary<int,long,TFirst>>(0);
                var two=both.Table<global::Seamless.Collections.Partitioned.Dictionary<string,long,TSecond>>(1);
                for(var i=0;i<10;i++){
                    var from=random.Next(Keys);
                    var to=KeyOf(random.Next(Keys));
                    one.TryGetValue(from,out var left);
                    two.TryGetValue(to,out var right);
                    var amount=random.Next(-50,51);
                    if(left==amount){
                        one.Remove(from);
                    }else{
                        one[from]=left-amount;
                    }
                    two[to]=right+amount;
                }
            }
            var writers=Enumerable.Range(0,threads).Select(seed=>Task.Factory.StartNew(()=>{
                var random=new Random(seed);
                while(!stop.IsCancellationRequested){
                    Step(random);
                }
            },TaskCreationOptions.LongRunning)).ToArray();
            var own=new Random(99);
            for(var save=0;save<12;save++){
                if(threads==0){
                    for(var i=0;i<300;i++){
                        Step(own);
                    }
                }else{
                    Thread.Sleep(20);
                }
                store.Save();
                var copy=Path.Combine(root,"copy"+save);
                CopySaved(live,copy);
                using(var opened=OpenStore(copy)){
                    using var saved=new Pair<TLock>(opened);
                    var sum=0L;
                    foreach(var (_,value) in saved.Add<int,long,TFirst>("rows").ReadSnapshot()){
                        sum+=value;
                    }
                    foreach(var (_,value) in saved.Add<string,long,TSecond>("other").ReadSnapshot()){
                        sum+=value;
                    }
                    Assert.Equal(Total,sum);
                }
                Directory.Delete(copy,true);
            }
            stop.Cancel();
            Task.WaitAll(writers);
            Assert.Equal(Total,first.ReadSnapshot().Sum(static pair=>pair.Value)+second.ReadSnapshot().Sum(static pair=>pair.Value));
        }
    }
    [Theory,InlineData("Table",4),InlineData("Range",4),InlineData("Database",4),InlineData("Table",64),InlineData("Range",64),Trait("Category","Integration")]public void SaveWhileChanging(string kind,int megabytes)=>WithRoot(root=>{
        switch(kind){
            case "Table":
                ChangeWhileSaving<SeparateLocks,TableLock>(root,(long)megabytes<<20);
                break;
            case "Range":
                ChangeWhileSaving<SeparateLocks,RangeLock>(root,(long)megabytes<<20);
                break;
            default:
                ChangeWhileSaving<DatabaseLock,GuardedByDatabase>(root,(long)megabytes<<20);
                break;
        }
    });
    /// <summary>受け持ちのキーを決めた人たちが、読み、書き、消し、列挙を続ける間に、くり返し保存する。</summary>
    private static void ChangeWhileSaving<TLock,TTable>(string root,long memory) where TLock:struct,IContainerLock where TTable:struct,ILockIn<TLock>{
        const int Threads=4;
        const int Keys=40000;
        var models=new System.Collections.Generic.Dictionary<int,int>[Threads];
        for(var i=0;i<Threads;i++){
            models[i]=[];
        }
        for(var round=0;round<2;round++){
            using(var store=OpenStore(root,memory)){
                using var pair=new Pair<TLock>(store);
                var fixedRows=pair.Add<int,Number,TTable>("rows");
                var texts=pair.Add<string,Text,TTable>("other");
                using var stop=new CancellationTokenSource();
                void Work(int own,int seed){
                    var random=new Random(seed);
                    var model=models[own];
                    var version=random.Next(1000);
                    while(!stop.IsCancellationRequested){
                        version++;
                        for(var i=0;i<8;i++){
                            var key=random.Next(Keys/Threads)*Threads+own;
                            var isKnown=model.TryGetValue(key,out var known);
                            if(i%2==0){
                                using var one=fixedRows.BeginRead();
                                Assert.Equal(isKnown,one.TryGetValue(key,out var number));
                                Assert.True(!isKnown||number==NumberOf(key,known));
                            }else{
                                using var two=texts.BeginRead();
                                Assert.Equal(isKnown,two.TryGetValue(KeyOf(key),out var text));
                                Assert.True(!isKnown||text==TextOf(key,known));
                            }
                        }
                        var changed=random.Next(Keys/Threads)*Threads+own;
                        using(var one=fixedRows.BeginWrite()){
                            if(version%4==0){
                                Assert.Equal(model.ContainsKey(changed),one.Remove(changed));
                            }else{
                                one[changed]=NumberOf(changed,version);
                            }
                        }
                        using(var two=texts.BeginWrite()){
                            if(version%4==0){
                                Assert.Equal(model.Remove(changed),two.Remove(KeyOf(changed)));
                            }else{
                                two[KeyOf(changed)]=TextOf(changed,version);
                                model[changed]=version;
                            }
                        }
                        if(version%500==0){
                            //自分の行は、開いた時点のまま見える
                            var left=new System.Collections.Generic.Dictionary<int,int>(model);
                            foreach(var (key,number) in fixedRows.ReadSnapshot()){
                                if(key%Threads==own){
                                    Assert.True(left.Remove(key,out var wanted));
                                    Assert.Equal(NumberOf(key,wanted),number);
                                }else{
                                }
                            }
                            Assert.Empty(left);
                        }else{
                        }
                    }
                }
                var workers=new Task[Threads];
                for(var i=0;i<Threads;i++){
                    var own=i;
                    var seed=i+round*10;
                    workers[i]=Task.Factory.StartNew(()=>Work(own,seed),TaskCreationOptions.LongRunning);
                }
                //遅いディスクでも、変更と重なる保存を十分な回数だけ行う
                var start=DateTime.UtcNow;
                var end=start.AddSeconds(4);
                var limit=start.AddMinutes(2);
                var saves=0;
                while((DateTime.UtcNow<end||saves<=5&&DateTime.UtcNow<limit)&&!Array.Exists(workers,static worker=>worker.IsFaulted)){
                    store.Save();
                    saves++;
                    Thread.Sleep(saves%7);
                }
                stop.Cancel();
                Task.WaitAll(workers);
                Assert.True(saves>5);
                store.Save();
                Assert.InRange(Directory.GetFiles(FolderOf(root),"rows-*").Length,1,20);
            }
            using(var store=OpenStore(root,memory)){
                using var pair=new Pair<TLock>(store);
                var one=new System.Collections.Generic.Dictionary<int,Number>(pair.Add<int,Number,TTable>("rows").ReadSnapshot());
                var two=new System.Collections.Generic.Dictionary<string,Text>(pair.Add<string,Text,TTable>("other").ReadSnapshot());
                var count=0;
                foreach(var model in models){
                    count+=model.Count;
                    foreach(var (key,version) in model){
                        Assert.Equal(NumberOf(key,version),one[key]);
                        Assert.Equal(TextOf(key,version),two[KeyOf(key)]);
                    }
                }
                Assert.Equal(count,one.Count);
                Assert.Equal(count,two.Count);
            }
        }
    }
    // ---- 保存の途中で、プログラムが止まるか、ディスクに書けなくなる。前の保存か新しい保存の、どちらか1つが全部残る ----
    /// <summary>保存の途中で止める所。順番どおりに並ぶ。Published からは、新しい保存が確定している。</summary>
    private static readonly string[] Stops=["Block 0","Block 3","List","SecondBlock","Sync","SecondSync","Publish store manifest","Sync store manifest","Replace store manifest","Finalize store save","Delete","SecondDelete"];
    private static bool IsPublished(string stop)=>Array.IndexOf(Stops,stop)>=Array.IndexOf(Stops,"Finalize store save");
    /// <summary>止める所に着いたら <paramref name="action"/> を1回だけ呼ぶ。</summary>
    private static void WithStop(string stop,Action action,Action body){
        var reached=0;
        var blocks=0;
        void Reach(){
            if(Interlocked.Exchange(ref reached,1)==0){
                action();
            }else{
            }
        }
        using var listener=new ActivityListener{
            ShouldListenTo=static source=>source.Name=="Seamless.Checkpoint.Store",
            Sample=static (ref ActivityCreationOptions<ActivityContext> _)=>ActivitySamplingResult.AllData,
            ActivityStarted=activity=>{
                if(activity.OperationName==stop){
                    Reach();
                }else{
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        AtStep((step,path)=>{
            var isSecond=path.Contains("other");
            var name=step.ToString();
            if(isSecond){
                name="Second"+name;
            }else if(step==Steps.Block){
                name+=" "+blocks++;
            }else{
            }
            if(name==stop){
                Reach();
            }else{
            }
        },body);
        Assert.Equal(1,reached);
    }
    private const int StopKeys=12000;
    private const int Marker=-1;
    /// <summary>この版の保存で変わる行。消す行もある。</summary>
    private static IEnumerable<(int Number,bool Removes)> ChangesOf(int version){
        for(var i=0;i<StopKeys;i++){
            if(version==1||(i*7+version*13)%101==0){
                yield return (i,version!=1&&(i+version)%5==0);
            }else{
            }
        }
    }
    private static System.Collections.Generic.Dictionary<int,int> ContentOf(int version){
        var content=new System.Collections.Generic.Dictionary<int,int>();
        for(var each=1;each<=version;each++){
            foreach(var (number,removes) in ChangesOf(each)){
                if(removes){
                    content.Remove(number);
                }else{
                    content[number]=each;
                }
            }
            content[Marker]=each;
        }
        return content;
    }
    private static void Apply(global::Seamless.Collections.Partitioned.Dictionary<int,int> first,global::Seamless.Collections.Partitioned.Dictionary<string,Text> second,int version){
        foreach(var (number,removes) in ChangesOf(version)){
            if(removes){
                first.Remove(number);
                second.Remove(KeyOf(number));
            }else{
                first[number]=version;
                second[KeyOf(number)]=TextOf(number,version);
            }
        }
        first[Marker]=version;
        second[KeyOf(Marker)]=TextOf(Marker,version);
    }
    /// <summary>2つの表が、どちらも同じ版の内容かを確かめる。</summary>
    /// <returns>版。まだ何も保存していなければ0。</returns>
    private static int CheckVersion(global::Seamless.Collections.Partitioned.Dictionary<int,int> first,global::Seamless.Collections.Partitioned.Dictionary<string,Text> second){
        first.TryGetValue(Marker,out var version);
        var expected=ContentOf(version);
        Assert.Equal(expected.Count,first.Count);
        Assert.Equal(expected.Count,second.Count);
        foreach(var (number,wanted) in expected){
            Assert.Equal(wanted,first[number]);
            Assert.Equal(TextOf(number,wanted),second[KeyOf(number)]);
        }
        return version;
    }
    /// <summary>
    /// 強制終了したプロセスの錠が外れるまで待つ。Windows では、終了の知らせより少し後に外れることがある(20〜40 ミリ秒を観測した)。
    /// </summary>
    private static void WaitForRelease(string root){
        var path=Path.Combine(root,"store.lock");
        var waited=Stopwatch.StartNew();
        while(File.Exists(path)){
            try{
                using(new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){
                }
                break;
            }catch(IOException) when(waited.Elapsed<TimeSpan.FromSeconds(30)){
                Thread.Sleep(10);
            }
        }
    }
    private static int VersionOf(string root){
        WaitForRelease(root);
        using var store=OpenStore(root);
        using var first=store.CreatePartitioned<int,int>("rows").Create();
        using var second=store.CreatePartitioned<string,Text>("other").Create();
        var version=CheckVersion(first,second);
        //確定した保存のほかには、何も残らない。まだ1度も確定していなければ、書きかけのファイルには触らない
        foreach(var name in new[]{"rows","other"}){
            var files=Directory.GetFiles(Path.Combine(root,"data",name));
            Assert.True(version==0||Array.FindAll(files,static path=>Path.GetFileName(path).StartsWith("list-",StringComparison.Ordinal)).Length==1);
            Assert.True(version==0||Array.TrueForAll(files,static path=>path.EndsWith(".dat",StringComparison.Ordinal)));
        }
        return version;
    }
    /// <summary>子プロセスで保存し、決めた所で自分を強制終了する。所が「いつでも」なら、親に止められるまで保存をくり返す。</summary>
    internal static int RunStopProbe(string root,string stop){
        using var store=OpenStore(root,4L<<20);
        using var first=store.CreatePartitioned<int,int>("rows").Create();
        using var second=store.CreatePartitioned<string,Text>("other").Create();
        var version=CheckVersion(first,second);
        if(stop=="Any"){
            Console.WriteLine("ready");
            while(true){
                Apply(first,second,++version);
                store.Save();
            }
        }else{
        }
        Apply(first,second,version+1);
        WithStop(stop,static ()=>{
            Process.GetCurrentProcess().Kill();
            Thread.Sleep(Timeout.Infinite);
        },()=>store.Save());
        return 3;
    }
    private static Process StartProbe(string root,string stop){
        var host=Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if(host is null){
            host="dotnet";
        }else{
        }
        var start=new ProcessStartInfo(host){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var argument in new[]{typeof(ProcessEntryPoint).Assembly.Location,"partitioned-save-stop",root,stop}){
            start.ArgumentList.Add(argument);
        }
        return Process.Start(start)!;
    }
    [Fact,Trait("Category","Integration")]public async Task ProcessStops(){
        var root=TestPath.Directory(typeof(SavedTable),Guid.NewGuid().ToString("N"));
        try{
            Assert.Equal(0,VersionOf(root));
            var version=0;
            //1周目は、最初の保存の途中でも止まる
            for(var round=0;round<2;round++){
                foreach(var stop in Stops){
                    using var child=StartProbe(root,stop);
                    try{
                        var output=child.StandardOutput.ReadToEndAsync();
                        var error=child.StandardError.ReadToEndAsync();
                        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
                        Assert.True(child.ExitCode!=0&&child.ExitCode!=3&&(await error).Length==0,stop+" "+child.ExitCode+await output+await error);
                    }finally{
                        if(!child.HasExited){
                            child.Kill(true);
                        }else{
                        }
                    }
                    if(IsPublished(stop)){
                        version++;
                    }else{
                    }
                    Assert.Equal(version,VersionOf(root));
                }
            }
        }finally{
            Directory.Delete(root,true);
        }
    }
    [Fact,Trait("Category","Integration")]public async Task ProcessStopsAnytime(){
        var root=TestPath.Directory(typeof(SavedTable),Guid.NewGuid().ToString("N"));
        try{
            var random=new Random(1);
            var version=0;
            //遅いディスクでは、止めるまでの間に保存が終わらないことがある。何度か確定するまで、待つ幅を広げて続ける
            for(var round=0;round<8||version<=3&&round<40;round++){
                using var child=StartProbe(root,"Any");
                try{
                    Assert.Equal("ready",await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)));
                    await Task.Delay(random.Next(20,700*(1+round/8)));
                    Assert.False(child.HasExited);
                }finally{
                    child.Kill(true);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
                }
                var after=VersionOf(root);
                Assert.True(after>=version);
                version=after;
            }
            Assert.True(version>3);
        }finally{
            Directory.Delete(root,true);
        }
    }
    [Fact,Trait("Category","Integration")]public void DiskFull()=>WithRoot(root=>{
        using var store=OpenStore(root,4L<<20);
        using var first=store.CreatePartitioned<int,int>("rows").Create();
        using var second=store.CreatePartitioned<string,Text>("other").Create();
        var version=1;
        var saved=0;
        Apply(first,second,version);
        for(var round=0;round<2;round++){
            foreach(var stop in Stops.Where(static stop=>!IsPublished(stop))){
                var before=Names(root,"*.dat");
                var free=store.Budget.AvailableTemporaryStorageBytes;
                WithStop(stop,static ()=>throw new IOException("空き容量がありません"),()=>Assert.Throws<IOException>(()=>store.Save()));
                //書きかけのファイルは残らず、ディスクの予算も戻る。詰め直しで減ることはある
                Assert.Equal(before,Names(root,"*.dat"));
                Assert.InRange(store.Budget.AvailableTemporaryStorageBytes,free,long.MaxValue);
                //前の保存は開ける
                if(saved!=0){
                    var copy=Path.Combine(root,"copy");
                    CopySaved(root,copy);
                    Assert.Equal(saved,VersionOf(copy));
                    Directory.Delete(copy,true);
                }else{
                    Assert.False(File.Exists(Path.Combine(root,"store.json")));
                }
                //メモリの表はそのまま使える
                Assert.Equal(version,CheckVersion(first,second));
                Apply(first,second,++version);
                Assert.Equal(version,CheckVersion(first,second));
            }
            //空きができたら保存できる
            store.Save();
            saved=version;
            var after=Path.Combine(root,"copy");
            CopySaved(root,after);
            Assert.Equal(saved,VersionOf(after));
            Directory.Delete(after,true);
            Apply(first,second,++version);
        }
    });
}
