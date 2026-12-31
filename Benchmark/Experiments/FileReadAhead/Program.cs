using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
// 表の全件の列挙が、ファイルの塊をどう読むのが速いかを、ファイルだけで比べる。
// 引数: 作業フォルダー(調べるドライブ) direct|cached 1回の上限秒 回数
// 先頭が table なら、製品の表の列挙を測る。引数は TableScan.Run
Console.OutputEncoding=System.Text.Encoding.UTF8;
if(args[0]=="table"){
    TableScan.Run(args);
    return;
}
const int Block=1<<16;
const int Partitions=64;
var folder=args[0];
var direct=args[1]=="direct";
var limit=double.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture);
var repeats=int.Parse(args[3]);
const long Bytes=1L<<30;
const int Blocks=(int)(Bytes/Block);
const int PerPartition=Blocks/Partitions;
Directory.CreateDirectory(folder);
var path=Path.Combine(folder,"read-ahead-"+Guid.NewGuid().ToString("N")+".tmp");
try{
    using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,1<<20)){
        var data=new byte[1<<20];
        new Random(1).NextBytes(data);
        for(var i=0L;i<Bytes;i+=data.Length){
            BitConverter.TryWriteBytes(data,i);
            file.Write(data);
        }
        file.Flush(true);
    }
    var noCache=(FileOptions)0;
    if(direct){noCache=(FileOptions)0x20000000;}
    using var sync=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,FileOptions.RandomAccess|noCache);
    using var overlapped=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,FileOptions.RandomAccess|FileOptions.Asynchronous|noCache);
    // 表の順に回ったときの、ファイルの中の位置。溢れた塊は64区画が混ざって並ぶ
    var mixed=new int[Blocks];
    var inOrder=new int[Blocks];
    for(var i=0;i<Blocks;i++){
        mixed[i]=i%PerPartition*Partitions+i/PerPartition;
        inOrder[i]=i;
    }
    // 名前、読む順、1回に読む塊の数、先に出しておく数(0なら同期)
    (string Name,int[] Order,int Together,int Ahead)[] methods=[
        ("表の順・同期64KB(今)",mixed,1,0),("表の順・先読み1",mixed,1,1),("表の順・先読み4",mixed,1,4),("表の順・先読み16",mixed,1,16),("表の順・先読み32",mixed,1,32),
        ("並び順・同期64KB",inOrder,1,0),("並び順・先読み4",inOrder,1,4),("並び順・先読み16",inOrder,1,16),
        ("並び順・同期256KB",inOrder,4,0),("並び順・同期1MB",inOrder,16,0),
        ("並び順・256KBを先読み2",inOrder,4,2),("並び順・256KBを先読み4",inOrder,4,4),("並び順・1MBを先読み1",inOrder,16,1),("並び順・1MBを先読み2",inOrder,16,2)];
    foreach(var work in new[]{2,16}){
        var rates=methods.Select(_=>new List<double>()).ToArray();
        Run(sync,overlapped,methods[9],work,1);
        for(var r=0;r<=repeats;r++){
            foreach(var m in Enumerable.Range(0,methods.Length).OrderBy(_=>Random.Shared.Next())){
                var rate=Run(sync,overlapped,methods[m],work,limit);
                if(r!=0){rates[m].Add(rate);}
            }
        }
        for(var m=0;m<methods.Length;m++){
            rates[m].Sort();
            Console.WriteLine($"{Path.GetPathRoot(folder)}\t{args[1]}\t処理{work}\t{methods[m].Name}\t{rates[m][rates[m].Count/2]:F0}\t({rates[m][0]:F0}〜{rates[m][^1]:F0}) MB/s");
        }
    }
}finally{
    File.Delete(path);
}
static unsafe double Run(SafeFileHandle sync,SafeFileHandle overlapped,(string Name,int[] Order,int Together,int Ahead) method,int work,double limit){
    var size=method.Together*Block;
    var slots=Math.Max(1,method.Ahead+1);
    var memory=(byte*)NativeMemory.AlignedAlloc((nuint)size*(nuint)slots,4096);
    var sum=0L;
    var pending=new ValueTask<int>[slots];
    var issued=0;
    var taken=0;
    var count=method.Order.Length/method.Together;
    try{
        var clock=Stopwatch.StartNew();
        while(taken<count&&clock.Elapsed.TotalSeconds<limit){
            var slot=taken%slots;
            if(method.Ahead==0){
                RandomAccess.Read(sync,new Span<byte>(memory,size),(long)method.Order[taken*method.Together]*Block);
            }else{
                while(issued<count&&issued<=taken+method.Ahead-1+(taken==0?1:0)&&issued-taken<slots){
                    var to=issued%slots;
                    pending[to]=RandomAccess.ReadAsync(overlapped,new Pointer(memory+(long)to*size,size).Memory,(long)method.Order[issued*method.Together]*Block);
                    issued++;
                }
                var read=pending[slot];
                if(read.IsCompleted){read.GetAwaiter().GetResult();}else{read.AsTask().GetAwaiter().GetResult();}
                // 使っている間も、次の読み取りを出しておく
                while(issued<count&&issued-taken<slots){
                    var to=issued%slots;
                    pending[to]=RandomAccess.ReadAsync(overlapped,new Pointer(memory+(long)to*size,size).Memory,(long)method.Order[issued*method.Together]*Block);
                    issued++;
                }
            }
            sum+=Use(new((long*)(memory+(long)slot*size),size/8),work);
            taken++;
        }
        var elapsed=clock.Elapsed.TotalSeconds;
        GC.KeepAlive(sum);
        return (double)taken*size/elapsed/1e6;
    }finally{
        for(;method.Ahead!=0&&taken<issued;taken++){
            try{pending[taken%slots].AsTask().GetAwaiter().GetResult();}catch(InvalidOperationException){}
        }
        NativeMemory.AlignedFree(memory);
    }
}
[MethodImpl(MethodImplOptions.NoInlining)]static long Use(Span<long> data,int work){
    var sum=0L;
    for(var i=0;i<work;i++){
        foreach(var x in data){sum=(sum^x)*31;}
    }
    return sum;
}
/// <summary>固定した場所を、非同期の読み取りへ渡す。</summary>
internal sealed unsafe class Pointer(byte* start,int length):System.Buffers.MemoryManager<byte>{
    public override Span<byte> GetSpan()=>new(start,length);
    public override System.Buffers.MemoryHandle Pin(int elementIndex=0)=>new(start+elementIndex);
    public override void Unpin(){}
    protected override void Dispose(bool disposing){}
}
