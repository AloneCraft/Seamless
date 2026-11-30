using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Benchmark.Tsavorite.Linq.Enumerable.FLinq;

if(args is ["--placement-identity"]){
    Console.WriteLine(JsonSerializer.Serialize(new{
        Host=Environment.MachineName,
        Environment=Seamless.Execution.ProfileEnvironment.Current,
        F=Seamless.Execution.ProfileEnvironment.Storage("F:/"),
        G=Seamless.Execution.ProfileEnvironment.Storage("G:/")
    }));
    return;
}
if(args is ["--group-placement",var placementRoot]){
    GroupPlacementCase.Run(placementRoot);
    return;
}
if(args is ["--group-placement",var configuredRoot,var residencyMode,var rowCount,var keyMode]){
    GroupPlacementCase.Run(configuredRoot,residencyMode,int.Parse(rowCount),keyMode);
    return;
}
if(args is ["--flinq-placement",var flinqResidency,var flinqCount]){
    GroupPlacementCase.RunFlinq(flinqResidency,int.Parse(flinqCount));
    return;
}
if(args is ["--group-storage",..var groupArguments]){
    GroupStorageCases.Run(groupArguments);
    return;
}

if(args is ["--log",var residency,var size]){
    LogCases.Run(residency,int.Parse(size));
    return;
}
if(args is ["--supplement",var supplementResidency,var supplementSize]){
    LogCases.Run(supplementResidency,int.Parse(supplementSize),supplement:true);
    return;
}
if(args is ["--capacity",var cardinality,var capacityCount,var width]){
    CapacityCases.Run(cardinality,int.Parse(capacityCount),int.Parse(width));
    return;
}
if(args is ["--random",var randomResidency,_]){
    RandomPerformance.Run(Environment.GetEnvironmentVariable("SEAMLESS_RANDOM_PERF_INPUT")!,randomResidency);
    return;
}

const int iterations=24;
const int repetitions=9;
Console.WriteLine("FLinqInt32, 4096 elements, Release warm samples");
using var benchmark=new FLinqInt32();
Measure(nameof(benchmark.Count),benchmark.Count);
Measure(nameof(benchmark.Count_predicate),benchmark.Count_predicate);
Measure(nameof(benchmark.Sum_selector),benchmark.Sum_selector);
Measure(nameof(benchmark.Where_predicate),benchmark.Where_predicate);
Measure(nameof(benchmark.Average),benchmark.Average);

static void Measure(string name,Action operation)=>Sample.Measure(name,operation,iterations,repetitions,36);

static class Sample{
public static void Measure(string name,Action operation,int iterations,int repetitions,int warmups,int? inputRows=null){
    for(var warmup=0;warmup<warmups;warmup++){operation();}
    var ns=new double[repetitions];
    var bytes=new double[repetitions];
    var readBytes=new ulong[repetitions];
    var writeBytes=new ulong[repetitions];
    var peakWorkingSetBytes=new long[repetitions];
    using var process=Process.GetCurrentProcess();
    for(var sample=0;sample<ns.Length;sample++){
        var before=ProcessIo.Read(process.Handle);
        var startBytes=GC.GetAllocatedBytesForCurrentThread();
        var start=Stopwatch.GetTimestamp();
        for(var iteration=0;iteration<iterations;iteration++){operation();}
        ns[sample]=Stopwatch.GetElapsedTime(start).TotalNanoseconds/iterations;
        bytes[sample]=(double)(GC.GetAllocatedBytesForCurrentThread()-startBytes)/iterations;
        var after=ProcessIo.Read(process.Handle);
        readBytes[sample]=after.ReadBytes-before.ReadBytes;
        writeBytes[sample]=after.WriteBytes-before.WriteBytes;
        process.Refresh();
        peakWorkingSetBytes[sample]=process.PeakWorkingSet64;
    }
    Console.WriteLine(JsonSerializer.Serialize(new{name,iterations,inputRows,ns,bytes,readBytes,writeBytes,peakWorkingSetBytes}));
}
}

static class ProcessIo{
    [StructLayout(LayoutKind.Sequential)]
    public struct Counters{
        public ulong ReadOperations,WriteOperations,OtherOperations,ReadBytes,WriteBytes,OtherBytes;
    }

    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process,out Counters counters);

    public static Counters Read(IntPtr process)=>GetProcessIoCounters(process,out var counters)
        ?counters:throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
}
