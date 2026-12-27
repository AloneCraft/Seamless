using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MemoryPack;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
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
        var path=Path.Combine(FolderOf(root),Names(root,"rows-*").Single());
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
            Assert.Equal(["list-0000000000000001.dat","list-0000000000000002.dat","rows-0000000000000001.dat","rows-0000000000000002.dat"],Names(root));
            Assert.Throws<IOException>(()=>store.Save());
            Assert.Equal(["list-0000000000000001.dat","list-0000000000000003.dat","rows-0000000000000001.dat","rows-0000000000000003.dat"],Names(root));
            store.Load();
            rows.Check(1,1);
            Assert.Equal(before,Names(root,"*1.dat"));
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
            rows.Put(1,2,1);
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
}
