using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Seamless.Management.Server;

internal static partial class PhysicalCoreProbe{
    private const int CacheLineBytes=64;
    private const int CachePageBytes=4096;
    private const int MaxCacheProbeBytes=128*1024*1024;
    private const int MaxInstructionBytes=256*1024;
    // Accessed only while holding HostSlot. Commit/touch pages incrementally in probe windows.
    private static readonly CacheBuffer ProbeBuffer=new();
    private static readonly CacheBuffer PressureBuffer=new();

    internal static unsafe PhysicalCacheProbeReading MeasureCache(PhysicalCacheProbeRequest request,CancellationToken cancellation){
        if(!OperatingSystem.IsWindows()||RuntimeInformation.ProcessArchitecture!=Architecture.X64){
            throw new ManagementException("Unsupported","キャッシュ計測は x64 Windows に対応しています。");
        }
        var maximum=request.Instructions?MaxInstructionBytes:MaxCacheProbeBytes;
        if(!ValidSize(request.Bytes)||request.PressureProcessor is null&&request.PressureBytes!=0||
            request.PressureProcessor is not null&&(!ValidSize(request.PressureBytes)||request.Processor==request.PressureProcessor)||
            request.Trial is <0 or >1||request.AccessMiB is <1 or >1024){
            throw new ManagementException("InvalidRequest","キャッシュ計測の容量、累計アクセス量、または CPU の組が無効です。");
        }
        var allowed=AllowedProcessors();
        var observer=ProcessorNumber(request.Processor);
        var peer=request.PressureProcessor is {} peerId?ProcessorNumber(peerId):-1;
        var load=ReadHostLoad(cancellation);
        if(request.LowLoadOnly&&(!(load is {} percent)||percent>15)){
            return Result("HostLoad");
        }
        try{
            if(!HostSlot.Value.WaitOne(0)){throw new ManagementException("Busy","このホストでは別の物理計測が実行中です。");}
        }catch(AbandonedMutexException){}
        var reserved=Stopwatch.GetTimestamp();
        var milliseconds=request.AccessMiB is not null||Math.Max(request.Bytes,request.PressureBytes)>=8*1024*1024?25:5;
        long? target=request.AccessMiB is {} mib&&peer<0?Math.Max(request.Bytes,mib*1048576L):null;
        try{
            using var observerCode=request.Instructions?new InstructionBuffer(request.Bytes,request.Trial):null;
            using var peerCode=request.Instructions&&peer>=0?new InstructionBuffer(request.PressureBytes,request.Trial):null;
            using var ready=new ManualResetEventSlim();
            using var begin=new ManualResetEventSlim();
            using var finished=new ManualResetEventSlim();
            using var workerStop=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var done=false;
            Exception? workerError=null;
            long until=0;
            Thread? worker=null;
            if(peer>=0){
                worker=new Thread(()=>{
                    try{
                        Pin(peer);
                        ready.Set();
                        begin.Wait(workerStop.Token);
                        done=peerCode is not null?peerCode.RunBefore(until):PressureBuffer.Touch(request.PressureBytes,until)==request.PressureBytes;
                        VerifyProcessor(peer);
                    }catch(OperationCanceledException)when(workerStop.IsCancellationRequested){}
                    catch(Exception error){workerError=error;}
                    finally{ready.Set();finished.Set();}
                }){IsBackground=true,Name="Seamless cache pressure"};
                worker.Start();
            }
            try{
                if(worker is not null&&!ready.Wait(TimeSpan.FromMilliseconds(100),cancellation)){
                    return Result("Insufficient");
                }
                var prior=Pin(observer);
                try{
                    reserved=Stopwatch.GetTimestamp();
                    var started=DateTimeOffset.UtcNow;
                    until=reserved+(long)(Stopwatch.Frequency*(milliseconds/1000d));
                    if(!request.Instructions&&(!ProbeBuffer.Prepare(request.Bytes,until)||!PressureBuffer.Prepare(request.PressureBytes,until))){
                        return Result("Preparing",window:new(started,Stopwatch.GetElapsedTime(reserved).TotalMilliseconds,0,0,0,load,true));
                    }
                    var samples=new List<double>(64);
                    var iterations=0;
                    double? bandwidth=null;
                    long? accessed=null;
                    if(observerCode is not null){
                        observerCode.Run();
                    }else if(ProbeBuffer.Touch(request.Bytes,until)!=request.Bytes){
                        return Result("Insufficient",window:new(started,Stopwatch.GetElapsedTime(reserved).TotalMilliseconds,0,0,0,load,true));
                    }
                    if(worker is not null){
                        begin.Set();
                        while(!finished.IsSet&&Stopwatch.GetTimestamp()<until){
                            Thread.SpinWait(4);
                        }
                        if(workerError is not null){throw new ManagementException("Unavailable",workerError.Message);}
                        if(!finished.IsSet||!done){return Result("Insufficient",window:new(started,Stopwatch.GetElapsedTime(reserved).TotalMilliseconds,0,0,0,load,true));}
                    }
                    if(observerCode is not null){
                        var repeats=peer<0?Math.Clamp(262144/request.Bytes,1,64):1;
                        while((target is not null?iterations*(long)request.Bytes<target.Value:samples.Count<(peer<0?64:1))&&Stopwatch.GetTimestamp()<until){
                            cancellation.ThrowIfCancellationRequested();
                            var before=Stopwatch.GetTimestamp();
                            var batch=target is {} budget?(int)Math.Min(repeats,(budget-iterations*(long)request.Bytes+request.Bytes-1)/request.Bytes):repeats;
                            for(var i=0;i<batch;i++){observerCode.Run();}
                            samples.Add(Stopwatch.GetElapsedTime(before).TotalNanoseconds/(batch*(double)request.Bytes));
                            iterations+=batch;
                        }
                        if(target is not null){accessed=iterations*(long)request.Bytes;}
                    }else{
                        var latencyDeadline=until;
                        if(target is not null){
                            var now=Stopwatch.GetTimestamp();
                            latencyDeadline=now+Math.Max(0,until-now)/2;
                        }
                        iterations=ProbeBuffer.Measure(request.Bytes,request.Trial,peer>=0,latencyDeadline,samples,cancellation);
                        if(target is {} budget){
                            (bandwidth,accessed)=ProbeBuffer.MeasureReadBandwidth(request.Bytes,budget,until,cancellation);
                        }
                    }
                    VerifyProcessor(observer);
                    var elapsed=Stopwatch.GetElapsedTime(reserved).TotalMilliseconds;
                    if(samples.Count==0){return Result("Insufficient",window:new(started,elapsed,0,0,0,load,true));}
                    samples.Sort();
                    var median=samples[samples.Count/2];
                    if(peer>=0){
                        // The first pass after pressure is the observation. Later passes can refill the cache.
                        median=samples.Average();
                    }
                    var variation=median>0?100*(samples[(samples.Count-1)*9/10]-samples[(samples.Count-1)/10])/median:0;
                    var window=new PhysicalCoreWindow(started,elapsed,iterations,request.Bytes+(long)request.PressureBytes,variation,load,
                        samples.Count<(peer>=0&&request.Instructions?1:4)||variation>30||elapsed>milliseconds+2);
                    if(request.Instructions&&peer<0&&median>0){bandwidth=1e9/median;}
                    return Result("Measured",median,window) with{EffectiveBytesPerSecond=bandwidth,AccessBytes=accessed,TargetAccessBytes=target};
                }finally{SetThreadAffinityMask(GetCurrentThread(),prior);}
            }finally{
                workerStop.Cancel();
                worker?.Join();
            }
        }finally{
            try{
                var elapsed=Stopwatch.GetElapsedTime(reserved);
                var remaining=request.LowLoadOnly||request.AccessMiB is null
                    ?TimeSpan.FromSeconds(1)-elapsed:TimeSpan.FromMilliseconds(Math.Max(20,elapsed.TotalMilliseconds*4));
                if(remaining>TimeSpan.Zero){cancellation.WaitHandle.WaitOne(remaining);}
            }finally{HostSlot.Value.ReleaseMutex();}
        }

        bool ValidSize(int bytes)=>bytes>=4096&&bytes<=maximum&&bytes%CachePageBytes==0;
        int ProcessorNumber(string id){
            if(!allowed.Contains(id,StringComparer.Ordinal)||!int.TryParse(id.AsSpan(2),out var number)){
                throw new ManagementException("Unsupported","選んだ論理 CPU はこのプロセスで計測できません。");
            }
            return number;
        }
        PhysicalCacheProbeReading Result(string state,double? value=null,PhysicalCoreWindow? window=null)=>
            new(request.Processor,request.Bytes,request.Instructions,request.PressureProcessor,request.PressureBytes,value,window,state);
    }

    private sealed unsafe class CacheBuffer{
        private static readonly int[][] Orders=[Order(6701),Order(113)];
        private byte* address;
        private int prepared;
        private int sink;

        internal bool Prepare(int bytes,long until){
            if(bytes<=this.prepared){return true;}
            if(this.address==null){
                this.address=(byte*)VirtualAlloc(0,MaxCacheProbeBytes,0x2000,0x04);
                if(this.address==null){throw new ManagementException("Unavailable","キャッシュ計測のアドレス範囲を確保できません。");}
            }
            while(this.prepared<bytes&&Stopwatch.GetTimestamp()<until){
                var batch=Math.Min(bytes-this.prepared,64*1024);
                if(VirtualAlloc((nint)(this.address+this.prepared),(nuint)batch,0x1000,0x04)==0){
                    throw new ManagementException("Unavailable","キャッシュ計測用のページを確保できません。");
                }
                for(var offset=0;offset<batch;offset+=CachePageBytes){
                    var page=this.address+this.prepared+offset;
                    for(var order=0;order<Orders.Length;order++){
                        var lines=Orders[order];
                        for(var i=0;i<lines.Length;i++){
                            *(int*)(page+lines[i]+order*sizeof(int))=lines[(i+1)%lines.Length];
                        }
                    }
                }
                this.prepared+=batch;
            }
            return this.prepared>=bytes;
        }

        internal int Touch(int bytes,long until){
            var offset=0;
            var sum=0;
            for(;offset<bytes&&Stopwatch.GetTimestamp()<until;offset+=CachePageBytes){
                for(var line=0;line<CachePageBytes;line+=CacheLineBytes){
                    sum+=*(int*)(this.address+offset+line);
                }
            }
            Volatile.Write(ref this.sink,sum);
            return offset;
        }

        internal int Measure(int bytes,int trial,bool afterPressure,long until,List<double> samples,CancellationToken cancellation){
            var pages=bytes/CachePageBytes;
            var stride=Math.Max(1,(int)(pages*0.61803398875));
            while(Gcd(stride,pages)!=1){stride++;}
            var page=trial*(pages/3);
            var sum=0;
            var total=0;
            // Batch many loads so a timer tick does not become an apparent cache transition.
            // With pressure the measurement traverses each sampled page at most once.
            const int PagesPerSample=128;
            var pagesPerSample=afterPressure?Math.Min(PagesPerSample,Math.Max(1,pages/4)):PagesPerSample;
            var maxSamples=afterPressure?Math.Min(8,pages/pagesPerSample):24;
            for(var sample=0;sample<maxSamples&&Stopwatch.GetTimestamp()<until;sample++){
                cancellation.ThrowIfCancellationRequested();
                var before=Stopwatch.GetTimestamp();
                for(var i=0;i<pagesPerSample;i++){
                    var start=this.address+page*CachePageBytes+trial*sizeof(int);
                    var next=Orders[trial][0];
                    for(var line=0;line<CachePageBytes/CacheLineBytes;line++){
                        next=*(int*)(start+next);
                    }
                    sum+=next;
                    page=(page+stride)%pages;
                }
                var steps=pagesPerSample*(CachePageBytes/CacheLineBytes);
                var after=Stopwatch.GetTimestamp();
                samples.Add((after-before)*(1e9/Stopwatch.Frequency)/steps);
                total+=steps;
            }
            Volatile.Write(ref this.sink,sum);
            return total;
        }

        internal (double? Rate,long Accessed) MeasureReadBandwidth(int bytes,long target,long until,CancellationToken cancellation){
            var started=Stopwatch.GetTimestamp();
            var total=0L;
            var offset=0;
            var checksum=Vector<ulong>.Zero;
            var width=Vector<ulong>.Count*sizeof(ulong);
            while(total<target&&Stopwatch.GetTimestamp()<until){
                cancellation.ThrowIfCancellationRequested();
                var end=offset+(int)Math.Min(Math.Min(bytes-offset,64*1024),target-total);
                total+=end-offset;
                for(;offset<end;offset+=width){checksum^=Unsafe.ReadUnaligned<Vector<ulong>>(this.address+offset);}
                if(offset==bytes){offset=0;}
            }
            var seconds=Stopwatch.GetElapsedTime(started).TotalSeconds;
            ulong folded=0;
            for(var i=0;i<Vector<ulong>.Count;i++){folded^=checksum[i];}
            Volatile.Write(ref this.sink,unchecked((int)folded));
            return (total>=bytes&&seconds>0?total/seconds:null,total);
        }

        private static int[] Order(int seed){
            var lines=Enumerable.Range(0,CachePageBytes/CacheLineBytes).Select(line=>line*CacheLineBytes).ToArray();
            new Random(seed).Shuffle(lines);
            return lines;
        }

        private static int Gcd(int left,int right){
            while(right!=0){(left,right)=(right,left%right);}
            return left;
        }
    }

    private sealed unsafe class InstructionBuffer:IDisposable{
        private readonly nint address;

        internal InstructionBuffer(int bytes,int trial){
            this.address=VirtualAlloc(0,(nuint)bytes,0x3000,0x04);
            if(this.address==0){throw new ManagementException("Unavailable","命令計測用のメモリを取得できません。");}
            try{
                // Fixed x64 NOP encodings, followed by RET. User inputs never become instructions.
                Span<byte> code=new((void*)this.address,bytes);
                code.Fill(0x90);
                if(trial==1){
                    for(var offset=0;offset<bytes-4;offset+=4){
                        code[offset]=0x0f;
                        code[offset+1]=0x1f;
                        code[offset+2]=0x40;
                        code[offset+3]=0;
                    }
                }
                code[^1]=0xc3;
                if(!VirtualProtect(this.address,(nuint)bytes,0x20,out _)||
                    !FlushInstructionCache(GetCurrentProcess(),this.address,(nuint)bytes)){
                    throw new ManagementException("Unsupported","命令キャッシュ計測を実行できるメモリ保護設定を確認できません。");
                }
            }catch{
                this.Dispose();
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void Run()=>((delegate* unmanaged<void>)this.address)();

        internal bool RunBefore(long until){
            if(Stopwatch.GetTimestamp()>=until){return false;}
            this.Run();
            return Stopwatch.GetTimestamp()<until;
        }

        public void Dispose()=>VirtualFree(this.address,0,0x8000);

        [DllImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool VirtualProtect(nint address,nuint bytes,uint protect,out uint oldProtect);
        [DllImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool FlushInstructionCache(nint process,nint address,nuint bytes);
        [DllImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool VirtualFree(nint address,nuint bytes,uint type);
    }

    [DllImport("kernel32.dll")]private static extern nint VirtualAlloc(nint address,nuint bytes,uint type,uint protect);
}
