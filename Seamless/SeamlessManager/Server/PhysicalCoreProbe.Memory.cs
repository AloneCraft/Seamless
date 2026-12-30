using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Seamless.Management.Server;

internal static partial class PhysicalCoreProbe{
    private const long MinimumMemoryBytes=256L<<20;
    private const long MaximumMemoryBytes=1L<<30;
    private const int ProbeSamples=5;
    private static nuint sink;

    /// <summary>キャッシュより十分に広い範囲を読み、メモリの遅れと、1つのコア・全部のコアで読める量を測る。</summary>
    internal static unsafe PhysicalMemoryProbeReading MeasureMemory(PhysicalMemoryProbeRequest request,CancellationToken cancellation){
        var allowed=AllowedProcessors();
        if(allowed.Length==0){throw new ManagementException("Unsupported","メモリの計測は、プロセッサグループが1つの64ビット Windows に対応しています。");}
        if(!allowed.Contains(request.Processor)){throw new ManagementException("InvalidRequest","計測に使える CPU を選んでください。");}
        var lanes=PhysicalProcessorInventory.Read([],cancellation);
        // 同じコアの2つのスレッドは同じ読み取り口を使うので、コアごとに1つだけ動かす。
        var workers=lanes.Where(lane=>lane.Kind=="PhysicalCore")
            .Select(lane=>lane.Topology!["Processors"].Split(';').FirstOrDefault(allowed.Contains)).OfType<string>().Select(Number).ToArray();
        var outer=lanes.Where(lane=>lane.Kind=="SharedCache").Sum(lane=>lane.Label.StartsWith("L3 ",StringComparison.Ordinal)&&long.TryParse(lane.Topology!["CacheSize"],out var size)?size:0);
        var bytes=Math.Clamp(outer*8,MinimumMemoryBytes,MaximumMemoryBytes);
        var free=GC.GetGCMemoryInfo() is var memory?memory.TotalAvailableMemoryBytes-memory.MemoryLoadBytes:0;
        if(workers.Length==0||free<bytes*4){throw new ManagementException("Unavailable","空いているメモリが少ないため、メモリの速さを測れません。");}
        var load=ReadHostLoad(cancellation);
        if(request.LowLoadOnly&&IsBusy(load)){return new(request.Processor,"HostLoad",load);}
        try{
            if(!HostSlot.Value.WaitOne(0)){throw new ManagementException("Busy","このホストでは別の物理計測が実行中です。");}
        }catch(AbandonedMutexException){}
        void* block=null;
        try{
            block=NativeMemory.AlignedAlloc((nuint)bytes,CachePageBytes);
            var data=(byte*)block;
            // 使う前に全部へ書き、ページの割り当てを計測から外す。
            for(var offset=0L;offset<bytes;offset+=1<<20){
                cancellation.ThrowIfCancellationRequested();
                new Span<byte>(data+offset,1<<20).Fill(1);
            }
            var observer=Number(request.Processor);
            var single=Sample(()=>ReadTogether(data,bytes,[observer],cancellation));
            var total=Sample(()=>ReadTogether(data,bytes,workers,cancellation));
            var prior=Pin(observer);
            PhysicalProbeValue latency;
            try{
                var position=Link(data,bytes,cancellation);
                latency=Sample(()=>{
                    cancellation.ThrowIfCancellationRequested();
                    const int steps=200_000;
                    var start=Stopwatch.GetTimestamp();
                    for(var step=0;step<steps;step++){position=*(nuint*)(data+position);}
                    return Stopwatch.GetElapsedTime(start).TotalNanoseconds/steps;
                });
                Volatile.Write(ref sink,position);
                VerifyProcessor(observer);
            }finally{SetThreadAffinityMask(GetCurrentThread(),prior);}
            return new(request.Processor,"Measured",load){
                Bytes=bytes,Threads=workers.Length,LatencyNanoseconds=latency,SingleBytesPerSecond=single,TotalBytesPerSecond=total,ObservedAt=DateTimeOffset.UtcNow
            };
        }finally{
            NativeMemory.AlignedFree(block);
            HostSlot.Value.ReleaseMutex();
        }

        static int Number(string id)=>int.Parse(id.AsSpan(2),System.Globalization.CultureInfo.InvariantCulture);
    }

    private static PhysicalProbeValue Sample(Func<double> measure){
        // 1回目は準備の影響を受けるので使わない。
        measure();
        return Summarize([..Enumerable.Range(0,ProbeSamples).Select(_=>measure())]);
    }
    private static PhysicalProbeValue Summarize(double[] values){
        Array.Sort(values);
        var last=values.Length-1;
        return new(values[values.Length/2],values[0],values[^1],values.Length,100*(values[last*9/10]-values[last/10])/values[values.Length/2]);
    }

    /// <summary>1つの輪になるように、64バイトごとの行をばらばらの順でつなぐ。先読みが効かず、1回ごとの遅れが分かる。</summary>
    private static unsafe nuint Link(byte* data,long bytes,CancellationToken cancellation){
        var lines=(int)(bytes/CacheLineBytes);
        for(var line=0;line<lines;line++){*(nuint*)(data+(long)line*CacheLineBytes)=(nuint)line*CacheLineBytes;}
        var random=new Random(7);
        for(var line=lines-1;line>0;line--){
            if((line&0xFFFF)==0){cancellation.ThrowIfCancellationRequested();}
            var left=(nuint*)(data+(long)line*CacheLineBytes);
            var right=(nuint*)(data+(long)random.Next(line)*CacheLineBytes);
            (*left,*right)=(*right,*left);
        }
        return 0;
    }

    /// <summary>それぞれの CPU が別の範囲を読み続け、1秒に読めた量の合計を返す。</summary>
    private static unsafe double ReadTogether(byte* data,long bytes,int[] processors,CancellationToken cancellation){
        const int chunk=1<<20;
        cancellation.ThrowIfCancellationRequested();
        var part=bytes/processors.Length/chunk*chunk;
        var speeds=new double[processors.Length];
        Exception? failure=null;
        using var ready=new CountdownEvent(processors.Length);
        using var begin=new ManualResetEventSlim();
        var threads=processors.Select((processor,index)=>new Thread(()=>{
            try{
                Pin(processor);
                ready.Signal();
                begin.Wait();
                var start=Stopwatch.GetTimestamp();
                var until=start+Stopwatch.Frequency/20;
                var own=data+index*part;
                var read=0L;
                long now;
                do{
                    Consume(own+read%part,chunk);
                    read+=chunk;
                    now=Stopwatch.GetTimestamp();
                }while(now<until);
                speeds[index]=read*(double)Stopwatch.Frequency/(now-start);
                VerifyProcessor(processor);
            }catch(Exception error){
                failure=error;
                if(!begin.IsSet){ready.Signal();}
            }
        }){IsBackground=true,Name="Seamless memory measurement"}).ToArray();
        foreach(var thread in threads){thread.Start();}
        ready.Wait(CancellationToken.None);
        begin.Set();
        foreach(var thread in threads){thread.Join();}
        if(failure is not null){throw new ManagementException("Unavailable",failure.Message);}
        return speeds.Sum();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void Consume(byte* data,int bytes){
        var width=Vector<byte>.Count;
        var (a,b,c,d)=(Vector<byte>.Zero,Vector<byte>.Zero,Vector<byte>.Zero,Vector<byte>.Zero);
        for(var end=data+bytes;data<end;data+=width*4){
            a^=Vector.Load(data);
            b^=Vector.Load(data+width);
            c^=Vector.Load(data+width*2);
            d^=Vector.Load(data+width*3);
        }
        Volatile.Write(ref sink,Vector.AsVectorUInt64(a^b^c^d)[0] is var value?(nuint)value:0);
    }
}
