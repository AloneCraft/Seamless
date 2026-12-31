using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>
/// ファイルの塊を並び順にまとめて読む列挙。表を変えながら読んでも、始めた時点の全件が1回ずつ返ることを確かめる。
/// </summary>
public class FileWindow{
    private const int Rows=120_000;
    private const long Small=16L<<20;
    private readonly record struct Row(long A,long B,long C,long D,long E,long F,long G,long H,long I,long J,long K,long L,long M,long N,long O,long P);
    private static Row RowOf(int key,int version)=>new(key,version,3,4,5,6,7,8,9,10,11,12,13,14,15,key^version);
    private static CommonStore Create()=>CommonStore.CreateTemporary(new(){MemoryBytes=Small,DiskBytes=1L<<30});
    private static void Fill(Dictionary<int,Row,RangeLock> rows){
        for(var i=0;i<Rows;i++){
            rows.Add(i,RowOf(i,0));
        }
    }
    /// <summary>読む人の順番で、消す、変える、足すを混ぜる。</summary>
    [Fact,Trait("Category","Unit")]public void OwnerChangesWhileReading(){
        using var store=Create();
        using var data=store.CreatePartitioned<int,Row>("rows");
        using var rows=data.Create();
        for(var i=0;i<Rows;i++){
            rows.Add(i,RowOf(i,0));
        }
        // 始める前から消えている行を、塊の終わりにも作る
        for(var i=0;i<Rows;i+=7){
            Assert.True(rows.Remove(i));
        }
        Assert.True(store.Budget.TemporaryStorageBytes>0);
        var random=new Random(5);
        var seen=new bool[Rows];
        var count=0;
        foreach(var (key,row) in rows){
            Assert.Equal(RowOf(key,0),row);
            Assert.False(seen[key]);
            Assert.NotEqual(0,key%7);
            seen[key]=true;
            count++;
            // いまの行と、まだ読んでいないかもしれない行を変える
            var other=random.Next(Rows);
            switch(count%4){
                case 0:rows.Remove(key);break;
                case 1:rows.Remove(other);break;
                case 2:if(rows.ContainsKey(other)){rows[other]=RowOf(other,1);}break;
                default:rows[Rows+count]=RowOf(Rows+count,2);break;
            }
        }
        Assert.Equal(Rows-(Rows+6)/7,count);
    }
    /// <summary>読んだ行を全部消すと、読んでいる途中の塊が片付く。</summary>
    [Fact,Trait("Category","Unit")]public void OwnerRemovesEverythingItReads(){
        using var store=Create();
        using var data=store.CreatePartitioned<int,Row>("rows");
        using var rows=data.Create();
        for(var i=0;i<Rows;i++){
            rows.Add(i,RowOf(i,0));
        }
        for(var i=0;i<Rows;i+=3){
            rows.Remove(i);
        }
        foreach(var row in rows){
            Assert.True(rows.Remove(row.Key));
        }
        Assert.Empty(rows);
    }
    /// <summary>何人かが同時に読み、ほかの人が変え続ける。分けて読む場合も含む。</summary>
    [Theory,InlineData(1),InlineData(6)]public void OthersChangeWhileReading(int workers){
        using var store=Create();
        using var data=store.CreatePartitioned<int,Row,RangeLock>("rows");
        using(var load=data.BeginExclusive()){
            Fill(load);
        }
        Assert.True(store.Budget.TemporaryStorageBytes>0);
        var stop=false;
        var writer=Task.Run(()=>{
            var random=new Random(9);
            while(!Volatile.Read(ref stop)){
                var from=random.Next(Rows);
                using(var one=data.BeginWrite()){
                    one[from]=one[from] with{C=random.Next()};
                }
                // 2つの行の合計を変えない。途中の時点を読めば、合計がずれる
                using var write=data.BeginExclusive();
                var to=(from+1+random.Next(Rows-1))%Rows;
                var (a,b)=(Math.Min(from,to),Math.Max(from,to));
                write[a]=write[a] with{B=write[a].B+1};
                write[b]=write[b] with{B=write[b].B-1};
            }
        });
        try{
            for(var i=0;i<6;i++){
                var sum=new Sum();
                if(workers==1){
                    foreach(var row in data.ReadSnapshot()){
                        Sum.Invoke(ref sum,row);
                    }
                }else{
                    data.IterateParallel(ref sum,workers);
                }
                Assert.Equal((Rows,(long)Rows*(Rows-1)/2,0L),(sum.Count,sum.Keys,sum.Balance));
            }
        }finally{
            Volatile.Write(ref stop,true);
            writer.Wait();
        }
    }
    private struct Sum:global::Seamless.Collections.Iteration.IParallelStrategy<Sum,KeyValuePair<int,Row>>{
        public int Count;
        public long Keys;
        public long Balance;
        public static bool Invoke(ref Sum self,KeyValuePair<int,Row> row){
            self.Count++;
            self.Keys+=row.Key;
            self.Balance+=row.Value.B;
            return true;
        }
        public static Sum CreatePartial(in Sum seed)=>default;
        public static void Merge(ref Sum result,in Sum partial){
            result.Count+=partial.Count;
            result.Keys+=partial.Keys;
            result.Balance+=partial.Balance;
        }
    }
    /// <summary>途中でやめても、借りたメモリとファイルの場所を返す。</summary>
    [Fact,Trait("Category","Unit")]public void StoppingReturnsTheMemory(){
        using var store=Create();
        using var data=store.CreatePartitioned<int,Row,RangeLock>("rows");
        using(var load=data.BeginExclusive()){
            Fill(load);
        }
        using(var all=data.ReadSnapshot().GetEnumerator()){
            while(all.MoveNext()){
            }
        }
        var before=store.Budget.MemoryBytes;
        foreach(var stop in new[]{1,Rows/2,Rows-2000}){
            var count=0;
            foreach(var row in data.ReadSnapshot()){
                if(++count==stop){
                    break;
                }else{
                }
            }
            Assert.Equal(before,store.Budget.MemoryBytes);
        }
        // 使用区間が先に終わった列挙。1回目は、使用区間の記録そのものの分が増える
        Leave();
        before=store.Budget.MemoryBytes;
        for(var i=0;i<5;i++){
            Leave();
            Assert.Equal(before,store.Budget.MemoryBytes);
        }
        void Leave(){
            using var rows=data.BeginRead();
            var left=rows.GetEnumerator();
            for(var i=0;i<Rows/2;i++){
                Assert.True(left.MoveNext());
            }
        }
    }
    /// <summary>ファイルを読めなければ、読んだスレッドが別でも、列挙する人に例外が届く。</summary>
    [Fact,Trait("Category","Unit")]public void ReadErrorReachesTheReader(){
        using var store=Create();
        using var data=store.CreatePartitioned<int,Row>("rows");
        using var rows=data.Create();
        for(var i=0;i<Rows;i++){
            rows.Add(i,RowOf(i,0));
        }
        using var reader=rows.GetEnumerator();
        Assert.True(reader.MoveNext());
        var owner=Environment.CurrentManagedThreadId;
        global::Seamless.Collections.Partitioned.SpillFile.BeforeAccess=()=>throw new IOException("試験の誤り");
        try{
            Assert.Equal("試験の誤り",Assert.Throws<IOException>(()=>{
                while(reader.MoveNext()){
                }
            }).Message);
        }finally{
            global::Seamless.Collections.Partitioned.SpillFile.BeforeAccess=null;
        }
    }
}
