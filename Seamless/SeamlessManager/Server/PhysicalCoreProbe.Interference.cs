using System.Diagnostics;

namespace Seamless.Management.Server;

internal static partial class PhysicalCoreProbe{
    internal static PhysicalInterferenceReport Survey(string root,string? fingerprint,PhysicalInterferenceRequest request,CancellationToken token){
        if(request.Steps is <0 or >16||request.OfferedLoadPercent is not (50 or 100)){
            throw new ManagementException("InvalidRequest","要求件数は0〜16件、負荷は50%または100%です。");
        }
        var cpus=AllowedProcessors();
        if(cpus.Length<4){throw new ManagementException("Unsupported","2ペアの性能計測には利用可能な論理 CPU が4つ以上必要です。");}
        if(fingerprint is null){throw new ManagementException("Unavailable","物理構成を読み込んでから探索してください。");}
        if(request.Source is not null&&request.Destination is not null&&
            (request.Source==request.Destination||!cpus.Contains(request.Source)||!cpus.Contains(request.Destination))){
            throw new ManagementException("InvalidRequest","異なる論理 CPU を送信元と受信先に指定してください。");
        }
        try{
            if(!HostSlot.Value.WaitOne(0)){throw new ManagementException("Busy","別の物理計測が実行中です。");}
        }catch(AbandonedMutexException){}
        try{
            var load=request.Steps>0?ReadHostLoad(token):null;
            return new PhysicalInterferenceSurvey(root,fingerprint,cpus).Run(request,load,token);
        }finally{HostSlot.Value.ReleaseMutex();}
    }

    internal static PhysicalInterferenceCpuProfile ProfileCpu(string processor,CancellationToken token){
        var cpu=int.Parse(processor.AsSpan(2),System.Globalization.CultureInfo.InvariantCulture);
        var small=CreateRing(2048);
        var large=CreateRing(65536);
        var prior=Pin(cpu);
        try{
            uint value=1;
            var iterations=0;
            var start=Stopwatch.GetTimestamp();
            var duration=TimeSpan.FromMilliseconds(4);
            do{
                token.ThrowIfCancellationRequested();
                for(var i=0;i<512;i++){value=unchecked(value*1664525+1013904223);}
                iterations+=512;
            }while(Stopwatch.GetElapsedTime(start)<duration);
            var rate=iterations/Stopwatch.GetElapsedTime(start).TotalSeconds;
            var smallLatency=Latency(small);
            var largeLatency=Latency(large);
            VerifyProcessor(cpu);
            return new(processor,rate,smallLatency,largeLatency);

            double Latency(int[] ring){
                var index=(int)(value&(uint)(ring.Length-1));
                var count=ring.Length*4;
                var begin=Stopwatch.GetTimestamp();
                for(var i=0;i<count;i++){index=ring[index];}
                var elapsed=Stopwatch.GetElapsedTime(begin).TotalNanoseconds;
                GC.KeepAlive(index);
                return elapsed/count;
            }
        }finally{SetThreadAffinityMask(GetCurrentThread(),prior);}

        static int[] CreateRing(int length){
            var order=Enumerable.Range(0,length).ToArray();
            new Random(length).Shuffle(order.AsSpan());
            var ring=new int[length];
            for(var i=0;i<length;i++){ring[order[i]]=order[(i+1)%length];}
            return ring;
        }
    }
    internal static PhysicalInterferenceSample[] MeasureInterference(PhysicalInterferenceRoute[] routes,double load,int offeredLoad,CancellationToken cancellation){
        var bytes=4*1024;
        var completed=new int[routes.Length];
        var sent=new int[routes.Length];
        var received=new int[routes.Length];
        var buffers=routes.Select(_=>new byte[bytes]).ToArray();
        var latencies=routes.Select(_=>new List<double>()).ToArray();
        var elapsed=new double[routes.Length];
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(1));
        var token=limit.Token;
        using var barrier=new Barrier(routes.Length*2);
        var started=DateTimeOffset.UtcNow;
        long epoch=0,until=0;
        Exception? failure=null;
        var workers=Enumerable.Range(0,routes.Length*2).Select(role=>new Thread(()=>Run(role)){
            IsBackground=true,Name="Seamless interference measurement"
        }).ToArray();
        var count=0;
        try{
            for(;count<workers.Length;count++){workers[count].Start();}
            for(var i=0;i<count;i++){workers[i].Join();}
        }finally{
            limit.Cancel();
            for(var i=0;i<count;i++){workers[i].Join();}
        }
        cancellation.ThrowIfCancellationRequested();
        if(failure is not null){System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();}
        return routes.Select((route,index)=>{
            var duration=elapsed[index];
            var transferred=(long)completed[index]*bytes;
            var times=latencies[index];
            times.Sort();
            return new PhysicalInterferenceSample(route,routes.Length==2?routes[1-index]:null,started,bytes,transferred,duration,
                duration>0?transferred/(duration/1000):0,times.Count>0?times[times.Count/2]:0,load,offeredLoad);
        }).ToArray();

        void Run(int role){
            var index=role/2;
            var source=role%2==0;
            var cpu=int.Parse((source?routes[index].Source:routes[index].Destination).AsSpan(2),System.Globalization.CultureInfo.InvariantCulture);
            try{
                Pin(cpu);
                barrier.SignalAndWait(token);
                if(role==0){
                    epoch=Stopwatch.GetTimestamp();
                    until=epoch+Stopwatch.Frequency/100;
                }
                barrier.SignalAndWait(token);
                var start=Stopwatch.GetTimestamp();
                for(var sequence=1;Stopwatch.GetTimestamp()<until;sequence++){
                    if(source){
                        if(offeredLoad==50){
                            var halfPeriod=Math.Max(1,Stopwatch.Frequency/4000);
                            // Both conditions use the same fixed on/off period.
                            while(Stopwatch.GetTimestamp()<until&&((Stopwatch.GetTimestamp()-epoch)/halfPeriod)%2==1){
                                token.ThrowIfCancellationRequested();
                                Thread.SpinWait(4);
                            }
                            if(Stopwatch.GetTimestamp()>=until){break;}
                        }
                        buffers[index].AsSpan().Fill((byte)sequence);
                        var before=Stopwatch.GetTimestamp();
                        Volatile.Write(ref sent[index],sequence);
                        if(!Wait(ref received[index],sequence)){break;}
                        latencies[index].Add(Stopwatch.GetElapsedTime(before).TotalNanoseconds);
                        completed[index]++;
                    }else{
                        if(!Wait(ref sent[index],sequence)){break;}
                        if(buffers[index].AsSpan().IndexOfAnyExcept((byte)sequence)>=0){throw new InvalidDataException("転送データが一致しません。");}
                        Volatile.Write(ref received[index],sequence);
                    }
                }
                if(source){elapsed[index]=Stopwatch.GetElapsedTime(start).TotalMilliseconds;}
                VerifyProcessor(cpu);
            }catch(OperationCanceledException)when(token.IsCancellationRequested){}
            catch(Exception error){
                Interlocked.CompareExchange(ref failure,error,null);
                limit.Cancel();
            }
        }

        bool Wait(ref int value,int expected){
            while(Volatile.Read(ref value)!=expected){
                if(Stopwatch.GetTimestamp()>=until){return false;}
                token.ThrowIfCancellationRequested();
                Thread.SpinWait(4);
            }
            return true;
        }
    }
}
