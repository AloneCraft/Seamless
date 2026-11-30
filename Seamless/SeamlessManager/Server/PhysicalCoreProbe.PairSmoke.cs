namespace Seamless.Management.Server;

internal static partial class PhysicalCoreProbe{
    internal static IEnumerable<(int A,int B,int C,int D)> PairSmokeCases(int count){
        for(var a=0;a<count-3;a++){
            for(var b=a+1;b<count-2;b++){
                for(var c=b+1;c<count-1;c++){
                    for(var d=c+1;d<count;d++){
                        yield return (a,b,c,d);
                        yield return (a,c,b,d);
                        yield return (a,d,b,c);
                    }
                }
            }
        }
    }

    internal static PhysicalPairSmokeResult MeasurePairSmoke(PhysicalPairSmokeRequest request,CancellationToken cancellation){
        var allowed=AllowedProcessors();
        if(allowed.Length==0){throw new ManagementException("Unsupported","このホストではコア間の動作確認に対応していません。");}
        if(request.Processors is not {Length:>=4 and <=28} processors||request.Start<0||request.Count is <1 or >128||
            processors.Distinct(StringComparer.Ordinal).Count()!=processors.Length||
            processors.Any(cpu=>!allowed.Contains(cpu,StringComparer.Ordinal))){
            throw new ManagementException("InvalidRequest","許可済みの論理 CPU から重複なしで4〜28個を指定してください。");
        }
        var n=processors.Length;
        var total=n*(n-1)*(n-2)*(n-3)/8;
        if(request.Start>=total){throw new ManagementException("InvalidRequest","試験の開始位置が範囲外です。");}
        try{
            if(!HostSlot.Value.WaitOne(0)){throw new ManagementException("Busy","このホストでは別の物理計測が実行中です。");}
        }catch(AbandonedMutexException){}
        try{
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var stop=limit.Token;
            var cpuNumbers=processors.Select(cpu=>int.Parse(cpu.AsSpan(2),System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            var cases=PairSmokeCases(n).Skip(request.Start).Take(request.Count).ToArray();
            var arrivals=new int[cases.Length];
            var completions=new int[cases.Length];
            var channels=new[]{new SmokeChannel(),new SmokeChannel()};
            Exception? failure=null;
            var workers=Enumerable.Range(0,4).Select(role=>new Thread(()=>Run(role)){
                IsBackground=true,Name="Seamless core-pair smoke check"
            }).ToArray();
            var started=0;
            try{
                for(;started<workers.Length;started++){workers[started].Start();}
                for(var i=0;i<started;i++){workers[i].Join();}
                cancellation.ThrowIfCancellationRequested();
                if(failure is not null){System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();}
                var incomplete=Array.FindIndex(completions,count=>count!=4);
                if(incomplete==0){
                    throw new ManagementException("Timeout","制限時間内に受け渡しを完了できませんでした。");
                }
                return new(total,incomplete<0?cases.Length:incomplete);
            }finally{
                limit.Cancel();
                for(var i=0;i<started;i++){workers[i].Join();}
            }

            void Run(int role){
                var source=role%2==0;
                var channel=channels[role/2];
                var previous=-1;
                try{
                    for(var i=0;i<cases.Length;i++){
                        stop.ThrowIfCancellationRequested();
                        var (a,b,c,d)=cases[i];
                        var cpu=cpuNumbers[role switch{0=>a,1=>b,2=>c,_=>d}];
                        if(cpu!=previous){
                            Pin(cpu);
                            previous=cpu;
                        }
                        var sequence=i+1;
                        if(source){channel.Publish(sequence);}
                        // Both paths have a live transfer before either receiver may acknowledge it.
                        Interlocked.Increment(ref arrivals[i]);
                        AwaitSmokeRound(ref arrivals[i],4,stop);
                        if(source){
                            AwaitSmokeRound(ref channel.Received,sequence,stop);
                        }else{
                            if(channel.Bytes.AsSpan().IndexOfAnyExcept((byte)sequence)>=0){
                                throw new ManagementException("Unavailable","コア間の試験データが一致しません。");
                            }
                            Volatile.Write(ref channel.Received,sequence);
                        }
                        VerifyProcessor(cpu);
                        Interlocked.Increment(ref completions[i]);
                    }
                }catch(OperationCanceledException)when(stop.IsCancellationRequested){}
                catch(Exception error){
                    Interlocked.CompareExchange(ref failure,error,null);
                    limit.Cancel();
                }
            }
        }finally{HostSlot.Value.ReleaseMutex();}
    }

    private static void AwaitSmokeRound(ref int value,int target,CancellationToken cancellation){
        var spin=new SpinWait();
        while(Volatile.Read(ref value)!=target){
            cancellation.ThrowIfCancellationRequested();
            spin.SpinOnce();
        }
    }

    private sealed class SmokeChannel{
        internal readonly byte[] Bytes=new byte[4096];
        internal int Received;

        internal void Publish(int sequence)=>this.Bytes.AsSpan().Fill((byte)sequence);
    }
}
