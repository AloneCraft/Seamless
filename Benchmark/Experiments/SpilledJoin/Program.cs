using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
// 引数: 作業フォルダー direct|cached 相手の件数 引く件数 メモリMB 1つの方法の上限秒
// メモリに入り切らない相手の表と、キーで1対1に結合する。結果は、引く側の順番で受け取る
Console.OutputEncoding=System.Text.Encoding.UTF8;
if(args[0]=="product"){Product.Run(args);return;}
var folder=args[0];
var direct=args[1]=="direct";
var inner=int.Parse(args[2]);
var outer=int.Parse(args[3]);
var memory=long.Parse(args[4])<<20;
var limit=double.Parse(args[5]);
Directory.CreateDirectory(folder);
using var files=new Files(folder,direct);
Report("今の形: 1行ずつ引く",Joins.OneByOne);
Report("まとめて並べ替えて引く",Joins.Sorted);
Report("両方をキーで分けて書く",Joins.Partitioned);
void Report(string name,Func<Files,int,int,long,double,(double Build,double Probe,long Sum,int Done)> run){
    var (build,probe,sum,done)=run(files,inner,outer,memory,limit);
    if(done==outer&&sum!=Joins.Expected(inner,outer)){throw new InvalidDataException("結果が違います。");}
    // 途中で止めた分は、同じ速さが続くものとして伸ばす
    Console.WriteLine($"{Path.GetPathRoot(folder)} {args[1]} {inner} {outer} {args[4]}MB\t{name}\t書く {build:F2} 秒\t引く {probe*outer/done:F2} 秒\t計 {build+probe*outer/done:F2} 秒\t(実際に引いた {done} 件)");
}
[StructLayout(LayoutKind.Sequential)]internal struct Row{
    public long Key;
    public long Ordinal;
    public Rest Values;
}
[InlineArray(11)]internal struct Rest{
    private long first;
}
[StructLayout(LayoutKind.Sequential)]internal struct Slot{
    public long Key;
    public long Place;
}
[StructLayout(LayoutKind.Sequential)]internal struct Pair{
    public Row Outer;
    public Row Inner;
}
/// <summary>記憶を通すかどうかを選べる一時ファイル。通さないときは、4 KB の区切りでだけ読み書きできる。</summary>
internal sealed class Files(string folder,bool direct):IDisposable{
    private readonly List<(SafeFileHandle Handle,string Path)> opened=[];
    internal bool Direct=>direct;
    internal SafeFileHandle Create(){
        var path=Path.Combine(folder,"join-"+Guid.NewGuid().ToString("N"));
        var options=FileOptions.DeleteOnClose;
        if(direct){options|=(FileOptions)0x20000000;}
        var handle=File.OpenHandle(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,options);
        this.opened.Add((handle,path));
        return handle;
    }
    internal void Close(SafeFileHandle handle){
        this.opened.RemoveAll(each=>each.Handle==handle);
        handle.Dispose();
    }
    public void Dispose(){foreach(var (handle,_) in this.opened){handle.Dispose();}}
}
/// <summary>4 KB の区切りに置いたメモリ。</summary>
internal sealed unsafe class Block(int bytes):IDisposable{
    internal byte* Start{get;}=(byte*)NativeMemory.AlignedAlloc((nuint)bytes,4096);
    internal Span<byte> Bytes=>new(this.Start,bytes);
    internal Span<T> As<T>() where T:unmanaged=>MemoryMarshal.Cast<byte,T>(this.Bytes);
    public void Dispose()=>NativeMemory.AlignedFree(this.Start);
}
internal static class Joins{
    private const int Page=4096;
    private const int Chunk=1<<18;
    private static readonly int perPage=Page/Unsafe.SizeOf<Row>();
    // キーは、並びと関係のない場所に散らす
    private static long KeyOf(long i,long count)=>(long)((ulong)i*0x9E3779B97F4A7C15UL>>16)%int.MaxValue*count+i;
    private static Row InnerRow(long i,long count){
        var row=new Row{Key=KeyOf(i,count),Ordinal=i};
        row.Values[0]=i*3;
        return row;
    }
    private static long Target(long i,long count)=>(long)((ulong)i*0xD6E8FEB86659FD93UL%(ulong)count);
    private static Row OuterRow(long i,long count){
        var row=new Row{Key=KeyOf(Target(i,count),count),Ordinal=i};
        row.Values[0]=i;
        return row;
    }
    internal static long Expected(long inner,long outer){
        var sum=0L;
        for(var i=0L;i<outer;i++){sum=unchecked(sum*31+(i^Target(i,inner)*3));}
        return sum;
    }
    private static void Add(ref long sum,in Row outer,in Row inner)=>sum=unchecked(sum*31+(outer.Values[0]^inner.Values[0]));
    private static ulong HashOf(long key)=>unchecked((ulong)key*0x9E3779B97F4A7C15UL)>>20;
    /// <summary>今の検索表と同じ、ファイルに置いたハッシュの索引と、足した順の行。</summary>
    private static (SafeFileHandle Index,SafeFileHandle Rows,long Slots) Build(Files files,int inner){
        // 索引は、ここではメモリで作ってから書く。今の形に有利になる
        var slots=(long)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)inner*2);
        var index=files.Create();
        var rows=files.Create();
        using var buffer=new Block(Chunk);
        var table=new Slot[slots];
        var pages=(inner+perPage-1)/perPage;
        for(var page=0;page<pages;page+=Chunk/Page){
            buffer.Bytes.Clear();
            for(var i=0;i<Chunk/Page&&page+i<pages;i++){
                var to=MemoryMarshal.Cast<byte,Row>(buffer.Bytes.Slice(i*Page,Page));
                for(var j=0;j<perPage&&(page+i)*perPage+j<inner;j++){
                    var row=InnerRow((page+i)*perPage+j,inner);
                    to[j]=row;
                    var slot=(long)HashOf(row.Key)&slots-1;
                    while(table[slot].Place!=0){slot=slot+1&slots-1;}
                    table[slot]=new(){Key=row.Key,Place=row.Ordinal+1};
                }
            }
            RandomAccess.Write(rows,buffer.Bytes,(long)page*Page);
        }
        for(var at=0L;at<slots;at+=Chunk/16){
            table.AsSpan((int)at,(int)Math.Min(Chunk/16,slots-at)).CopyTo(buffer.As<Slot>());
            RandomAccess.Write(index,buffer.Bytes,at*16);
        }
        return (index,rows,slots);
    }
    internal static (double,double,long,int) OneByOne(Files files,int inner,int outer,long memory,double limit){
        var clock=Stopwatch.StartNew();
        var (index,rows,slots)=Build(files,inner);
        var build=clock.Elapsed.TotalSeconds;
        clock.Restart();
        using var page=new Block(Page);
        var sum=0L;
        var done=0;
        for(;done<outer&&(done%64!=0||clock.Elapsed.TotalSeconds<limit);done++){
            var row=OuterRow(done,inner);
            var slot=(long)HashOf(row.Key)&slots-1;
            var place=0L;
            for(var at=-1L;place==0;slot=slot+1&slots-1){
                if(slot/256!=at){at=slot/256;RandomAccess.Read(index,page.Bytes,at*Page);}
                var found=page.As<Slot>()[(int)(slot%256)];
                if(found.Key==row.Key){place=found.Place;}else if(found.Place==0){throw new InvalidDataException();}
            }
            RandomAccess.Read(rows,page.Bytes,(place-1)/perPage*Page);
            Add(ref sum,row,page.As<Row>()[(int)((place-1)%perPage)]);
        }
        var probe=clock.Elapsed.TotalSeconds;
        files.Close(index);files.Close(rows);
        return (build,probe,sum,done);
    }
    /// <summary>並べ替えた位置を、間が狭ければまとめて読む。</summary>
    private sealed class Sweep(SafeFileHandle handle,Block buffer){
        private long from;
        private long to;
        /// <param name="ends">この先に読むページ。小さい順。</param>
        internal unsafe byte* Read(ReadOnlySpan<long> pages){
            var page=pages[0];
            if(page<this.from||page>=this.to){
                var last=page;
                foreach(var next in pages){
                    // 64 KB より離れていれば、飛ばすほうが速い
                    if(next-last>16||next-page>=Chunk/Page){break;}
                    last=next;
                }
                this.from=page;
                this.to=last+1;
                RandomAccess.Read(handle,buffer.Bytes[..(int)((this.to-page)*Page)],page*Page);
            }
            return buffer.Start+(page-this.from)*Page;
        }
    }
    internal static unsafe (double,double,long,int) Sorted(Files files,int inner,int outer,long memory,double limit){
        var clock=Stopwatch.StartNew();
        var (index,rows,slots)=Build(files,inner);
        var build=clock.Elapsed.TotalSeconds;
        clock.Restart();
        using var buffer=new Block(Chunk+Page);
        // 引く行と相手の行を、結果を返すまで両方持つ
        var batch=(int)Math.Min(outer,memory/(Unsafe.SizeOf<Pair>()+32));
        var pairs=new Pair[batch];
        var pages=new long[batch];
        var order=new int[batch];
        var places=new long[batch];
        var sum=0L;
        var done=0;
        while(done<outer&&(done==0||clock.Elapsed.TotalSeconds<limit)){
            var count=Math.Min(batch,outer-done);
            for(var i=0;i<count;i++){
                pairs[i].Outer=OuterRow(done+i,inner);
                places[i]=(long)HashOf(pairs[i].Outer.Key)&slots-1;
            }
            Sort(256,count);
            var sweep=new Sweep(index,buffer);
            for(var i=0;i<count;i++){
                var to=order[i];
                var slot=places[to];
                var at=pages[i];
                var page=sweep.Read(pages.AsSpan(i,count-i));
                Slot next;
                Block? own=null;
                while(true){
                    next=((Slot*)page)[slot%256];
                    if(next.Key==pairs[to].Outer.Key){break;}else if(next.Place==0){throw new InvalidDataException();}
                    slot=slot+1&slots-1;
                    if(slot/256!=at){
                        // ページをまたぐのはまれ
                        at=slot/256;own??=new(Page);RandomAccess.Read(index,own.Bytes,at*Page);page=own.Start;
                    }
                }
                own?.Dispose();
                places[to]=next.Place-1;
            }
            Sort(perPage,count);
            sweep=new(rows,buffer);
            for(var i=0;i<count;i++){
                pairs[order[i]].Inner=((Row*)sweep.Read(pages.AsSpan(i,count-i)))[places[order[i]]%perPage];
            }
            for(var i=0;i<count;i++){Add(ref sum,pairs[i].Outer,pairs[i].Inner);}
            done+=count;
        }
        var probe=clock.Elapsed.TotalSeconds;
        files.Close(index);files.Close(rows);
        return (build,probe,sum,done);
        void Sort(int each,int count){
            for(var i=0;i<count;i++){order[i]=i;pages[i]=places[i]/each;}
            Array.Sort(pages,order,0,count);
        }
    }
    /// <summary>1本のファイルに、分けた先ごとのまとまりを、満ちた順に書く。</summary>
    private sealed class Parts<T>(Files files,int count,int chunk):IDisposable where T:unmanaged{
        private readonly int each=chunk/Unsafe.SizeOf<T>();
        private readonly SafeFileHandle handle=files.Create();
        private readonly Block[] buffers=Enumerable.Range(0,count).Select(_=>new Block(chunk)).ToArray();
        private readonly int[] used=new int[count];
        private readonly List<(long At,int Count)>[] places=Enumerable.Range(0,count).Select(_=>new List<(long,int)>()).ToArray();
        private long end;
        internal void Add(int part,in T row){
            this.buffers[part].As<T>()[this.used[part]++]=row;
            if(this.used[part]==this.each){this.Write(part);}
        }
        private void Write(int part){
            if(this.used[part]==0){return;}
            RandomAccess.Write(handle,this.buffers[part].Bytes,this.end);
            this.places[part].Add((this.end,this.used[part]));
            this.end+=chunk;
            this.used[part]=0;
        }
        internal void Finish(){
            for(var i=0;i<count;i++){this.Write(i);this.buffers[i].Dispose();}
        }
        internal int Chunks(int part)=>this.places[part].Count;
        internal long Rows(int part)=>this.places[part].Sum(static place=>(long)place.Count);
        internal ReadOnlySpan<T> Read(int part,int number,Block to){
            var (at,length)=this.places[part][number];
            RandomAccess.Read(handle,to.Bytes[..chunk],at);
            return to.As<T>()[..length];
        }
        public void Dispose()=>files.Close(handle);
    }
    internal static (double,double,long,int) Partitioned(Files files,int inner,int outer,long memory,double limit){
        var clock=Stopwatch.StartNew();
        // 1組の相手の行と、つなぐための表が、メモリの半分に入る数に分ける
        var count=(int)Math.Max(2,(long)inner*(Unsafe.SizeOf<Row>()+32)*2/memory+1);
        var chunk=(int)Math.Clamp(memory/2/count&~(Page-1L),1<<14,Chunk);
        using var left=new Parts<Row>(files,count,chunk);
        for(var i=0;i<inner;i++){var row=InnerRow(i,inner);left.Add((int)(HashOf(row.Key)%(ulong)count),row);}
        left.Finish();
        using var right=new Parts<Row>(files,count,chunk);
        for(var i=0;i<outer;i++){var row=OuterRow(i,inner);right.Add((int)(HashOf(row.Key)%(ulong)count),row);}
        right.Finish();
        var build=clock.Elapsed.TotalSeconds;
        clock.Restart();
        // 組の中は引く側の順番のままなので、組ごとの結果を、最後に番号で合わせて読む
        using var joined=new Parts<Pair>(files,count,chunk);
        using var buffer=new Block(Chunk);
        for(var part=0;part<count;part++){
            var rows=new Row[left.Rows(part)];
            var size=(int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(4,rows.Length*2));
            var heads=new int[size];
            var at=0;
            for(var i=0;i<left.Chunks(part);i++){
                foreach(var row in left.Read(part,i,buffer)){
                    var slot=(int)(HashOf(row.Key)>>24)&size-1;
                    while(heads[slot]!=0){slot=slot+1&size-1;}
                    rows[at]=row;
                    heads[slot]=++at;
                }
            }
            for(var i=0;i<right.Chunks(part);i++){
                foreach(var row in right.Read(part,i,buffer)){
                    var slot=(int)(HashOf(row.Key)>>24)&size-1;
                    while(rows[heads[slot]-1].Key!=row.Key){slot=slot+1&size-1;}
                    joined.Add(part,new(){Outer=row,Inner=rows[heads[slot]-1]});
                }
            }
        }
        joined.Finish();
        var sum=0L;
        var blocks=Enumerable.Range(0,count).Select(_=>new Block(chunk)).ToArray();
        var numbers=new int[count];
        var positions=new int[count];
        var lengths=new int[count];
        var queue=new PriorityQueue<int,long>();
        for(var part=0;part<count;part++){Next(part);}
        while(queue.TryPeek(out var part,out _)){
            ref var pair=ref blocks[part].As<Pair>()[positions[part]++];
            Add(ref sum,pair.Outer,pair.Inner);
            if(positions[part]<lengths[part]){queue.DequeueEnqueue(part,blocks[part].As<Pair>()[positions[part]].Outer.Ordinal);}else{queue.Dequeue();Next(part);}
        }
        foreach(var block in blocks){block.Dispose();}
        return (build,clock.Elapsed.TotalSeconds,sum,outer);
        void Next(int part){
            if(numbers[part]==joined.Chunks(part)){return;}
            lengths[part]=joined.Read(part,numbers[part]++,blocks[part]).Length;
            positions[part]=0;
            queue.Enqueue(part,blocks[part].As<Pair>()[0].Outer.Ordinal);
        }
    }
}
