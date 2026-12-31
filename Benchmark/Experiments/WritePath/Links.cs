// SDB010 は、DB へ触れる手段を外の API へ渡すのを止める規則。渡す先は、この測定用のメソッドだけなので止める。
#pragma warning disable SDB010
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Collections.Partitioned;
using Seamless.Database;
using Seamless.Execution;
using Seamless.Transactions;
namespace WritePath;
public readonly record struct ChildRow(int Parent,long Value);
/// <summary>親と子の表。親のない子は断り、親を消すと子も消す。</summary>
internal interface ILinks:IDisposable{
    void Fill(int parents,int children);
    void AddChild(int id,int parent);
    void UpdateChild(int id,long value);
    void RemoveChild(int id);
    void AddParent(int id);
    /// <returns>消した子の数。</returns>
    long RemoveParent(int id);
    void AddFamily(int parent,int[] children);
    (int Id,long Value)[] Parents();
    (int Id,int Parent,long Value)[] Children();
}
internal sealed class CheckedLinks(Links.Database db):ILinks{
    private void Commit(Action<Links.Database.TypedTransaction> action){
        using var tx=new Scope<Links.Database.TypedTransaction>(db.BeginTransactionAsync().AsTask().GetAwaiter().GetResult());
        action(tx.Value);
        tx.Value.CommitAsync().AsTask().GetAwaiter().GetResult();
    }
    public void Fill(int parents,int children){
        for(var start=0;start<parents;start+=4096){var from=start;this.Commit(tx=>tx.Parent.InsertRange(Enumerable.Range(from,Math.Min(4096,parents-from)).Select(static id=>new Links.Tables.Parent(new(id),id))));}
        for(var start=0;start<children;start+=4096){var from=start;this.Commit(tx=>tx.Child.InsertRange(Enumerable.Range(from,Math.Min(4096,children-from)).Select(static id=>new Links.Tables.Child(new(id),id/8,id))));}
    }
    public void AddChild(int id,int parent)=>this.Commit(tx=>tx.Child.Insert(new(new(id),parent,id)));
    public void UpdateChild(int id,long value)=>this.Commit(tx=>tx.Child.Update(new(id),row=>new(new(row.Id),row.ParentId,value)));
    public void RemoveChild(int id)=>this.Commit(tx=>tx.Child.Delete(new(id)));
    public void AddParent(int id)=>this.Commit(tx=>tx.Parent.Insert(new(new(id),id)));
    public long RemoveParent(int id){
        this.Commit(tx=>tx.Parent.Delete(new(id)));
        return 0;
    }
    public void AddFamily(int parent,int[] children)=>this.Commit(tx=>{
        tx.Parent.Insert(new(new(parent),parent));
        tx.Child.InsertRange(children.Select(id=>new Links.Tables.Child(new(id),parent,id)));
    });
    public (int,long)[] Parents()=>db.Parent.Select(static row=>(row.Id,row.Value)).ToArray();
    public (int,int,long)[] Children()=>db.Child.Select(static row=>(row.Id,row.ParentId,row.Value)).ToArray();
    public void Dispose()=>db.Dispose();
}
internal sealed class CascadeLinks(Cascades.Database db):ILinks{
    private void Commit(Action<Cascades.Database.TypedTransaction> action){
        using var tx=new Scope<Cascades.Database.TypedTransaction>(db.BeginTransactionAsync().AsTask().GetAwaiter().GetResult());
        action(tx.Value);
        tx.Value.CommitAsync().AsTask().GetAwaiter().GetResult();
    }
    public void Fill(int parents,int children){
        for(var start=0;start<parents;start+=4096){var from=start;this.Commit(tx=>tx.Parent.InsertRange(Enumerable.Range(from,Math.Min(4096,parents-from)).Select(static id=>new Cascades.Tables.Parent(new(id),id))));}
        for(var start=0;start<children;start+=4096){var from=start;this.Commit(tx=>tx.Child.InsertRange(Enumerable.Range(from,Math.Min(4096,children-from)).Select(static id=>new Cascades.Tables.Child(new(id),id/8,id))));}
    }
    public void AddChild(int id,int parent)=>this.Commit(tx=>tx.Child.Insert(new(new(id),parent,id)));
    public void UpdateChild(int id,long value)=>this.Commit(tx=>tx.Child.Update(new(id),row=>new(new(row.Id),row.ParentId,value)));
    public void RemoveChild(int id)=>this.Commit(tx=>tx.Child.Delete(new(id)));
    public void AddParent(int id)=>this.Commit(tx=>tx.Parent.Insert(new(new(id),id)));
    public long RemoveParent(int id){
        this.Commit(tx=>tx.Parent.Delete(new(id)));
        return 0;
    }
    public void AddFamily(int parent,int[] children)=>this.Commit(tx=>{
        tx.Parent.Insert(new(new(parent),parent));
        tx.Child.InsertRange(children.Select(id=>new Cascades.Tables.Child(new(id),parent,id)));
    });
    public (int,long)[] Parents()=>db.Parent.Select(static row=>(row.Id,row.Value)).ToArray();
    public (int,int,long)[] Children()=>db.Child.Select(static row=>(row.Id,row.ParentId,row.Value)).ToArray();
    public void Dispose()=>db.Dispose();
}
internal readonly struct Scope<T>(T value):IDisposable where T:IAsyncDisposable{
    internal T Value=>value;
    public void Dispose()=>value.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
/// <summary>手書き版。A は子の表を1回だけ全部読んで、消す子を集める。B は親ごとの子の一覧を持つ。</summary>
internal sealed class ManualLinks:ILinks{
    private readonly bool indexed;
    private readonly Store store;
    private readonly RowTable<int,long,KeyValuePair<int,long>,PairRow<int,long>,RangeLock> parents;
    private readonly RowTable<int,ChildRow,KeyValuePair<int,ChildRow>,PairRow<int,ChildRow>,RangeLock> children;
    private readonly System.Collections.Generic.Dictionary<int,System.Collections.Generic.HashSet<int>> index=[];
    private readonly ManualLog? log;
    private readonly Bytes bytes=new();
    private readonly object gate=new();
    private long lsn;
    private int count;
    internal ManualLinks(string root,bool indexed,bool memory){
        this.indexed=indexed;
        this.store=Store.CreateMemory(new StoreLimits{MemoryBytes=128L<<20});
        this.parents=StoreExtensions.CreateTable<int,long,KeyValuePair<int,long>,PairRow<int,long>,RangeLock>(this.store,"parents",0,PrefetchMode.Auto);
        this.children=StoreExtensions.CreateTable<int,ChildRow,KeyValuePair<int,ChildRow>,PairRow<int,ChildRow>,RangeLock>(this.store,"children",0,PrefetchMode.Auto);
        if(!memory){
            Directory.CreateDirectory(root);
            this.log=new(Path.Combine(root,"changes.log"),false,static _=>throw new NotSupportedException());
        }else{
        }
    }
    internal ManualLog? Log=>this.log;
    // ためた変更。記録へ書いてから反映する
    private readonly List<(int Kind,int Id,int Parent,long Value)> changes=[];
    private void Commit(Action action){
        lock(this.gate){
            this.changes.Clear();
            action();
            if(this.changes.Count==0){
                return;
            }else{
            }
            if(this.log is not null){
                this.bytes.Cut(0);
                this.bytes.Take(20);
                foreach(var (kind,id,parent,value) in this.changes){
                    var target=this.bytes.Take(17);
                    target[0]=(byte)kind;
                    BinaryPrimitives.WriteInt32LittleEndian(target[1..],id);
                    BinaryPrimitives.WriteInt32LittleEndian(target[5..],parent);
                    BinaryPrimitives.WriteInt64LittleEndian(target[9..],value);
                }
                ManualLog.Seal(this.bytes.Span,++this.lsn,this.changes.Count);
                this.log.Commit(this.bytes,this.lsn);
            }else{
            }
            // 1つのスレッドは、表を1つずつしか使えない。読む人は同じ錠で待つので、途中の状態は見えない
            var parents=this.parents.Begin(true,true);
            foreach(var (kind,id,_,value) in this.changes){
                if(kind==1){
                    this.parents.Put(parents,id,value);
                }else if(kind==2){
                    this.parents.Remove(parents,id);
                }else{
                }
            }
            this.parents.End(parents);
            var children=this.children.Begin(true,true);
            foreach(var (kind,id,parent,value) in this.changes){
                if(kind==3){
                    this.children.Put(children,id,new(parent,value));
                    if(this.indexed){(CollectionsMarshal.GetValueRefOrAddDefault(this.index,parent,out _)??=[]).Add(id);}
                }else if(kind==4){
                    this.children.Remove(children,id);
                    if(this.indexed&&this.index.TryGetValue(parent,out var keys)){
                        keys.Remove(id);
                        if(keys.Count==0){this.index.Remove(parent);}
                    }
                }else{
                }
            }
            this.children.End(children);
            this.parents.EnsureScanReserve();
            this.children.EnsureScanReserve();
        }
    }
    private bool HasParent(int id){
        var use=this.parents.Begin(false);
        try{
            return this.parents.Contains(use,id);
        }finally{
            this.parents.End(use);
        }
    }
    private bool TryChild(int id,out ChildRow row){
        var use=this.children.Begin(false);
        try{
            return this.children.TryGet(use,id,out row);
        }finally{
            this.children.End(use);
        }
    }
    private void InsertChild(int id,int parent,long value){
        if(this.TryChild(id,out _)){throw new PrimaryKeyViolationException(id,"exists");}
        if(!this.HasParent(parent)){throw new ForeignKeyViolationException("FK_Child_Parent","親がありません。");}
        this.changes.Add((3,id,parent,value));
    }
    public void Fill(int parents,int children){
        this.Commit(()=>{for(var id=0;id<parents;id++){this.changes.Add((1,id,0,id));}});
        this.Commit(()=>{for(var id=0;id<children;id++){this.InsertChild(id,id/8,id);}});
    }
    public void AddChild(int id,int parent)=>this.Commit(()=>this.InsertChild(id,parent,id));
    public void UpdateChild(int id,long value)=>this.Commit(()=>{
        if(this.TryChild(id,out var row)){this.changes.Add((3,id,row.Parent,value));}
    });
    public void RemoveChild(int id)=>this.Commit(()=>{
        if(this.TryChild(id,out var row)){this.changes.Add((4,id,row.Parent,0));}
    });
    public void AddParent(int id)=>this.Commit(()=>{
        if(this.HasParent(id)){throw new PrimaryKeyViolationException(id,"exists");}
        this.changes.Add((1,id,0,id));
    });
    private struct Finder(int parent,List<(int,int,int,long)> found):Seamless.Collections.Iteration.IStrategy<Finder,KeyValuePair<int,ChildRow>>{
        private readonly int parent=parent;
        private readonly List<(int,int,int,long)> found=found;
        public static bool Invoke(ref Finder self,KeyValuePair<int,ChildRow> item){
            if(item.Value.Parent==self.parent){self.found.Add((4,item.Key,self.parent,0));}
            return true;
        }
    }
    public long RemoveParent(int id){
        this.Commit(()=>{
            if(!this.HasParent(id)){return;}
            if(!this.indexed){
                var finder=new Finder(id,this.changes);
                this.children.IterateSnapshot(ref finder);
            }else if(this.index.TryGetValue(id,out var keys)){
                foreach(var key in keys){this.changes.Add((4,key,id,0));}
            }else{
            }
            this.count=this.changes.Count;
            this.changes.Add((2,id,0,0));
        });
        return this.count;
    }
    public void AddFamily(int parent,int[] children)=>this.Commit(()=>{
        this.changes.Add((1,parent,0,parent));
        foreach(var id in children){this.changes.Add((3,id,parent,id));}
    });
    public (int,long)[] Parents(){
        var all=new List<(int,long)>();
        using var rows=this.parents.GetSnapshotEnumerator();
        while(rows.MoveNext()){all.Add((rows.Current.Key,rows.Current.Value));}
        return all.ToArray();
    }
    public (int,int,long)[] Children(){
        var all=new List<(int,int,long)>();
        using var rows=this.children.GetSnapshotEnumerator();
        while(rows.MoveNext()){all.Add((rows.Current.Key,rows.Current.Value.Parent,rows.Current.Value.Value));}
        return all.ToArray();
    }
    public void Dispose(){
        this.log?.Dispose();
        this.parents.Dispose();
        this.children.Dispose();
        this.store.Dispose();
    }
}
internal static partial class Program{
    private static void Links(string root,string[] methods,int rounds,int operations,int children,bool memory){
        // 子は8個ずつ、前半の親だけに付く
        var parents=children/8*2;
        var engines=methods.Select<string,ILinks>(name=>name switch{
            "外部キー"=>new CheckedLinks(new Links.Database(Settings.Of(Path.Combine(root,name),false,memory))),
            "連鎖"=>new CascadeLinks(new Cascades.Database(Settings.Of(Path.Combine(root,name),false,memory))),
            "手書きA"=>new ManualLinks(Path.Combine(root,name),false,memory),
            "手書きB"=>new ManualLinks(Path.Combine(root,name),true,memory),
            _=>throw new ArgumentException(name)
        }).ToArray();
        foreach(var engine in engines){engine.Fill(parents,children);}
        var costs=new System.Collections.Generic.Dictionary<(string,int),(List<Cost> All,List<double> Each)>();
        var random=new Random(42);
        for(var round=-2;round<rounds;round++){
            var some=Enumerable.Range(0,children/8).OrderBy(_=>random.Next()).Take(operations).ToArray();
            foreach(var kind in new[]{"子を足す","子の値を変える","子を消す","子のいない親を消す","子が8つある親を消す"}){
                for(var n=0;n<methods.Length;n++){
                    var i=(n+round+2)%methods.Length;
                    var engine=engines[i];
                    if(kind=="子が8つある親を消す"&&methods[i]=="外部キー"){continue;}
                    var each=new double[operations];
                    var cost=Metrics.Measure(root,()=>engine is ManualLinks{Log:{} log}?(log.Bytes,log.Syncs):(Trial.Counted(Trial.Write),Trial.Counted(Trial.Flush)),()=>{
                        for(var k=0;k<operations;k++){
                            var began=System.Diagnostics.Stopwatch.GetTimestamp();
                            switch(kind){
                                case "子を足す":engine.AddChild(children+k,some[k]);break;
                                case "子の値を変える":engine.UpdateChild(children+k,round);break;
                                case "子を消す":engine.RemoveChild(children+k);break;
                                case "子のいない親を消す":engine.RemoveParent(children/8+some[k]);break;
                                default:engine.RemoveParent(some[k]);break;
                            }
                            each[k]=System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                        }
                    });
                    // 消した物を戻す
                    if(kind=="子のいない親を消す"){
                        foreach(var one in some){engine.AddParent(children/8+one);}
                    }else if(kind=="子が8つある親を消す"){
                        var left=engine.Children().Length;
                        if(left!=children-operations*8){throw new InvalidDataException($"{methods[i]}: 残った子の数が {left} です。");}
                        foreach(var one in some){engine.AddFamily(one,Enumerable.Range(one*8,8).ToArray());}
                    }else{
                    }
                    if(round>=0){
                        if(!costs.TryGetValue((kind,i),out var list)){costs.Add((kind,i),list=([],[]));}
                        list.All.Add(cost);
                        list.Each.AddRange(each);
                    }else{
                    }
                }
            }
        }
        foreach(var ((kind,i),(all,each)) in costs){Report($"子{children}行 {kind}",methods[i],all,operations,64,each);}
        var expectedParents=Enumerable.Range(0,parents).Select(static id=>(id,(long)id)).ToHashSet();
        var expectedChildren=Enumerable.Range(0,children).Select(static id=>(id,id/8,(long)id)).ToHashSet();
        for(var i=0;i<engines.Length;i++){
            if(!expectedParents.SetEquals(engines[i].Parents())||!expectedChildren.SetEquals(engines[i].Children())){throw new InvalidDataException(methods[i]+": 親か子が違います。");}
            var refused=false;
            try{
                engines[i].AddChild(children+1,parents+1);
            }catch(Exception e) when(e is ForeignKeyViolationException||e.InnerException is ForeignKeyViolationException){
                refused=true;
            }
            if(!refused||engines[i].Children().Length!=children){throw new InvalidDataException(methods[i]+": 親のない子が入りました。");}
            engines[i].Dispose();
        }
        Console.WriteLine("# 親と子の中身は一致。親のない子は、どれも断った");
    }
}
