namespace Management.Tests;

// 測定対象は同一スレッドで完結する処理に限る。初回はウォームアップとして別集計する。
internal static class ThreadMeasurement{
    internal static void Run(string name,Action run){
        using var process=System.Diagnostics.Process.GetCurrentProcess();
        for(var round=0;round<6;round++){
            var cpu=process.TotalProcessorTime;
            var pause=GC.GetTotalPauseDuration();
            var g0=GC.CollectionCount(0);var g1=GC.CollectionCount(1);var g2=GC.CollectionCount(2);
            var start=System.Diagnostics.Stopwatch.GetTimestamp();
            var bytes=GC.GetAllocatedBytesForCurrentThread();
            run();
            bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
            var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(start);
            process.Refresh();
            Console.WriteLine($"{name} {round} {bytes} {elapsed.TotalMilliseconds:F3} {(process.TotalProcessorTime-cpu).TotalMilliseconds:F3} {GC.CollectionCount(0)-g0}/{GC.CollectionCount(1)-g1}/{GC.CollectionCount(2)-g2} {(GC.GetTotalPauseDuration()-pause).TotalMilliseconds:F3} {process.PeakWorkingSet64}");
        }
    }
}
