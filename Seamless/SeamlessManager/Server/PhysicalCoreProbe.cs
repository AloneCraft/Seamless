using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;

namespace Seamless.Management.Server;

internal static partial class PhysicalCoreProbe{
    private const int BlockBytes=64*1024;
    private static readonly Lazy<Mutex> HostSlot=new(()=>new(false,@"Global\Seamless.PhysicalCoreProbe"));

    internal static string[] AllowedProcessors(){
        if(!OperatingSystem.IsWindows()||!Environment.Is64BitProcess||GetActiveProcessorGroupCount()!=1||
            !GetProcessAffinityMask(GetCurrentProcess(),out var mask,out _)){return [];}
        return Enumerable.Range(0,64).Where(number=>(mask&((nuint)1<<number))!=0).Select(number=>$"0,{number}").ToArray();
    }

    internal static PhysicalCoreMeasurement Measure(PhysicalCorePair pair,CancellationToken cancellation){
        if(!OperatingSystem.IsWindows()||!Environment.Is64BitProcess||GetActiveProcessorGroupCount()!=1){
            throw new ManagementException("Unsupported","コア間計測はプロセッサグループが1つの64ビット Windows に対応しています。");
        }
        if(pair.Source==pair.Destination){throw new ManagementException("InvalidRequest","別々の CPU を選んでください。");}
        if(!GetProcessAffinityMask(GetCurrentProcess(),out var allowed,out _)||allowed==0){
            throw new ManagementException("Unsupported","プロセスで許可されている CPU を確認できません。");
        }
        var cores=PhysicalProcessorInventory.Read([],cancellation);
        var source=Processor(pair.Source);
        var destination=Processor(pair.Destination);
        if(source.Number==destination.Number){throw new ManagementException("InvalidRequest","別々の論理 CPU を選んでください。");}
        if(MeasureSlot(false,source.Number,destination.Number,pair.LowLoadOnly,cancellation) is not {} latency){return Deferred();}
        if(MeasureSlot(true,source.Number,destination.Number,pair.LowLoadOnly,cancellation) is not {} bandwidth){return Deferred();}
        return new(source.Id,destination.Id,latency.Value,bandwidth.Value,bandwidth.Window.Started,latency.Window,bandwidth.Window);

        PhysicalCoreMeasurement Deferred()=>new(source.Id,destination.Id,0,0,DateTimeOffset.UtcNow,DeferredForHostLoad:true);

        (string Id,int Number) Processor(string id){
            var lane=cores.FirstOrDefault(value=>value.Kind=="PhysicalCore"&&value.Id==id);
            var members=lane is not null?lane.Topology!["Processors"].Split(';'):
                cores.SelectMany(core=>core.Topology!["Processors"].Split(';')).Where(member=>member==id);
            foreach(var member in members){
                if(member.StartsWith("0,",StringComparison.Ordinal)&&int.TryParse(member.AsSpan(2),out var number)&&
                    number is >=0 and <64&&(allowed&((nuint)1<<number))!=0){return (member,number);}
            }
            throw new ManagementException("Unsupported","選んだコアには、プロセスで許可された論理 CPU がありません。");
        }
    }

    private static unsafe (double Value,PhysicalCoreWindow Window)? MeasureSlot(bool copy,int source,int destination,bool lowLoadOnly,CancellationToken cancellation){
        var load=ReadHostLoad(cancellation);
        if(lowLoadOnly&&IsBusy(load)){
            return null;
        }
        try{
            if(!HostSlot.Value.WaitOne(0)){throw new ManagementException("Busy","このホストでは別のコア間計測が実行中です。");}
        }catch(AbandonedMutexException){}
        var reservedAt=Stopwatch.GetTimestamp();
        try{
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            var token=deadline.Token;
            using var ready=new ManualResetEventSlim();
            using var begin=new ManualResetEventSlim(false,0);
            var block=new byte[BlockBytes];
            var input=new byte[BlockBytes];
            Random.Shared.NextBytes(input);
            var output=new byte[BlockBytes];
            // PhysicalSpec と同様に、往復の同期変数を専用のキャッシュラインに分離する。
            var gate=(int*)NativeMemory.AlignedAlloc(192,64)+16;
            *gate=0;
            var until=long.MaxValue;
            ExceptionDispatchInfo? failure=null;
            var receiver=new Thread(()=>{
                try{
                    Pin(destination);
                    ready.Set();
                    begin.Wait(token);
                    for(var round=1;Wait(round*2-1);round++){
                        if(copy){Buffer.BlockCopy(block,0,output,0,BlockBytes);}
                        Volatile.Write(ref *gate,round*2);
                    }
                    VerifyProcessor(destination);
                }catch(Exception error){
                    failure=ExceptionDispatchInfo.Capture(error);
                    deadline.Cancel();
                    ready.Set();
                }
            }){IsBackground=true,Name="Seamless core measurement receiver"};
            PhysicalCoreWindow window;
            double ticksPerIteration;
            try{
                receiver.Start();
                var prior=Pin(source);
                try{
                    ready.Wait(token);
                    reservedAt=Stopwatch.GetTimestamp();
                    var started=DateTimeOffset.UtcNow;
                    var samples=new List<double>();
                    var iterations=0;
                    var start=Stopwatch.GetTimestamp();
                    var batchStart=start;
                    until=start+Stopwatch.Frequency/200;
                    begin.Set();
                    while(Stopwatch.GetTimestamp()<until){
                        token.ThrowIfCancellationRequested();
                        if(copy){Buffer.BlockCopy(input,0,block,0,BlockBytes);}
                        Volatile.Write(ref *gate,iterations*2+1);
                        if(!Wait(iterations*2+2)){break;}
                        iterations++;
                        if(iterations%16==0){
                            var now=Stopwatch.GetTimestamp();
                            samples.Add((double)(now-batchStart)/16);
                            batchStart=now;
                        }
                    }
                    var elapsed=Stopwatch.GetElapsedTime(start);
                    VerifyProcessor(source);
                    samples.Sort();
                    ticksPerIteration=samples.Count==0?elapsed.TotalSeconds*Stopwatch.Frequency/Math.Max(1,iterations):
                        Math.Max(1,samples[samples.Count/2]);
                    var variation=samples.Count>1?100*(samples[(samples.Count-1)*9/10]-samples[(samples.Count-1)/10])/ticksPerIteration:0;
                    window=new(started,elapsed.TotalMilliseconds,iterations,copy?(long)iterations*BlockBytes:0,variation,load,
                        Provisional:IsBusy(load)||samples.Count<5||variation>20){
                        MinimumBatchNanoseconds=!copy&&samples.Count>0?samples[0]*1e9/Stopwatch.Frequency:null,
                        MaximumBatchNanoseconds=!copy&&samples.Count>0?samples[^1]*1e9/Stopwatch.Frequency:null
                    };
                }finally{SetThreadAffinityMask(GetCurrentThread(),prior);}
            }catch(OperationCanceledException)when(!cancellation.IsCancellationRequested){
                failure?.Throw();
                throw new ManagementException("Timeout","コア間計測が制限時間を超えました。");
            }finally{
                Volatile.Write(ref *gate,-1);
                begin.Set();
                if((receiver.ThreadState&System.Threading.ThreadState.Unstarted)==0){receiver.Join();}
                NativeMemory.AlignedFree(gate-16);
            }
            failure?.Throw();
            cancellation.ThrowIfCancellationRequested();
            if(window.Iterations==0){throw new ManagementException("Unavailable","コア間の試料を取得できませんでした。");}
            var value=copy?BlockBytes*Stopwatch.Frequency/ticksPerIteration:ticksPerIteration*1e9/Stopwatch.Frequency;
            return (value,window);

            bool Wait(int expected){
                var polls=0;
                while(true){
                    var current=Volatile.Read(ref *gate);
                    if(current==expected){return true;}
                    if(current<0||(++polls&31)==0&&Stopwatch.GetTimestamp()>=until){return false;}
                    token.ThrowIfCancellationRequested();
                    Thread.SpinWait(4);
                }
            }
        }finally{
            // 開始間隔もプロセスをまたいで守る。待機中は計測用 CPU を占有しない。
            try{
                var remaining=TimeSpan.FromSeconds(1)-Stopwatch.GetElapsedTime(reservedAt);
                if(remaining>TimeSpan.Zero){Thread.Sleep(remaining);}
            }finally{HostSlot.Value.ReleaseMutex();}
        }
    }

    /// <summary>ほかの処理が CPU を使っていて、確かな値を測れない。使用率を読めないときも、空いているとは見なさない。</summary>
    internal static bool IsBusy(double? hostCpuPercent)=>hostCpuPercent is not <=15;
    private static double? ReadHostLoad(CancellationToken cancellation){
        if(!GetSystemTimes(out var idleBefore,out var kernelBefore,out var userBefore)){return null;}
        if(cancellation.WaitHandle.WaitOne(150)){cancellation.ThrowIfCancellationRequested();}
        if(!GetSystemTimes(out var idleAfter,out var kernelAfter,out var userAfter)){return null;}
        if(idleAfter<idleBefore||kernelAfter<kernelBefore||userAfter<userBefore){return null;}
        var total=(kernelAfter-kernelBefore)+(userAfter-userBefore);
        return total==0?null:100*Math.Clamp(1-(double)(idleAfter-idleBefore)/total,0,1);
    }

    private static nuint Pin(int number){
        var prior=SetThreadAffinityMask(GetCurrentThread(),(nuint)1<<number);
        if(prior==0){throw new ManagementException("Unsupported","計測スレッドを選択した CPU に固定できません。");}
        try{VerifyProcessor(number);}
        catch{SetThreadAffinityMask(GetCurrentThread(),prior);throw;}
        return prior;
    }

    private static void VerifyProcessor(int number){
        if(GetCurrentProcessorNumber()!=number){throw new ManagementException("Unsupported","計測スレッドの CPU を確認できません。");}
    }

    [DllImport("kernel32.dll")]private static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool GetSystemTimes(out long idle,out long kernel,out long user);
    [DllImport("kernel32.dll")]private static extern uint GetCurrentProcessorNumber();
    [DllImport("kernel32.dll")]private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")]private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool GetProcessAffinityMask(IntPtr process,out nuint processMask,out nuint systemMask);
    [DllImport("kernel32.dll")]private static extern nuint SetThreadAffinityMask(IntPtr thread,nuint mask);
}
