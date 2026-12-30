using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Seamless.Execution;

/// <summary>表の全件読みが、どの入力へ何行をいつ渡したかを、聞く相手がいる時だけ記録する。</summary>
internal sealed class ScanTimeline:IDisposable{
    internal const string ActivityName="Seamless.ScanTimeline";
    private const int EmissionLimit=256;
    private static readonly ActivitySource Source=new(ActivityName);
    private readonly Activity activity;
    private readonly List<long> emissionTicks=new();
    private long emitted;
    private bool closed;

    private ScanTimeline(Activity activity)=>this.activity=activity;

    /// <summary>聞く相手がいなければ null を返す。worker は1から数える。</summary>
    internal static ScanTimeline? Create(QueryScanInput? input,int? worker=null){
        if(!Source.HasListeners()){return null;}
        // 入力先の印を開いている間に作り、受け取り側が親子関係で結び付けられるようにする
        using var binding=input?.Open();
        // 区画に分けて並列に読む時は、索引の区画を読むので IndexedScan とする
        var activity=Source.CreateActivity(worker is null?"Scan":"IndexedScan",ActivityKind.Internal,Activity.Current?.Context??default);
        if(activity is null){return null;}
        if(!activity.IsAllDataRequested){activity.Dispose();return null;}
        if(worker is{} number){activity.SetTag("scan.worker",number);}
        return new(activity);
    }

    internal void Emit(){
        this.emitted++;
        if(this.emissionTicks.Count<EmissionLimit){this.emissionTicks.Add(Stopwatch.GetTimestamp());}
    }

    /// <summary>結果として使わない読み取りの記録を捨てる。</summary>
    internal void Discard(){
        if(this.closed){return;}
        this.closed=true;
        this.activity.Dispose();
    }

    public void Dispose(){
        if(this.closed){return;}
        this.closed=true;
        using var recording=this.activity;
        if(this.emitted==0){return;}
        recording.Start();
        recording.SetTag("records.emitted",this.emitted);
        recording.SetTag("records.emission.timestamps",this.emissionTicks.ToArray());
    }
}
