namespace Seamless.Management.Server;

/// <summary>
/// 適用などの長い操作が、いまどの工程にいるかを外へ見せるための記録係。
/// 管理DBの錠(store.Gate)や実行枠とは無関係に読めるよう、メモリ上だけに持つ。
/// 工程の予定(分母)は途中で増えてよい。操作が終わったら記録ごと消える。
/// </summary>
internal sealed class OperationProgressBoard{
    private static readonly AsyncLocal<Tracker?> Ambient=new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid,Tracker> items=new();

    /// <summary>操作の記録を始める。戻り値を破棄すると記録が消える。呼び出した流れの中では、静的な Step などがこの記録へ書く。</summary>
    internal IDisposable Begin(Guid operationId,string owner,IReadOnlyList<string>? plan=null){
        var tracker=new Tracker(owner);
        if(plan is not null){
            foreach(var name in plan){tracker.Plan(name,heavy:false);}
            if(!this.items.TryAdd(operationId,tracker)){throw new ManagementException("Conflict","操作IDは別の要求に使用されています。");}
        }else{this.items[operationId]=tracker;}
        var previous=Ambient.Value;
        Ambient.Value=tracker;
        return new Scope(this,operationId,tracker,previous);
    }

    /// <summary>操作した本人にだけ見せる。実行中でない操作や他人の操作は null。</summary>
    internal OperationProgress? Read(Guid operationId,string owner)=>
        this.items.TryGetValue(operationId,out var tracker)&&tracker.Owner==owner?tracker.Snapshot(operationId):null;

    /// <summary>これから行う工程を予定に入れる。同じ名前が既にあれば何もしない。</summary>
    internal static void Plan(string name,bool heavy=false)=>Ambient.Value?.Plan(name,heavy);

    /// <summary>予定に入れた工程のうち、今回は行わないものを取り下げる。</summary>
    internal static void Skip(string name)=>Ambient.Value?.Skip(name);

    /// <summary>工程を始める。予定に同じ名前があればそれを使い、無ければ工程を足す。戻り値を破棄すると工程が終わる。</summary>
    internal static IDisposable Step(string name,bool heavy=false,long total=0,string? unit=null){
        var tracker=Ambient.Value;
        return tracker is null?NoStep.Instance:tracker.Start(name,heavy,total,unit);
    }

    /// <summary>いま実行中の工程の済み量を増やす。</summary>
    internal static void Add(long units)=>Ambient.Value?.Add(units);

    /// <summary>いま実行中の工程の総量を決める(わかった時点で呼ぶ)。</summary>
    internal static void SetTotal(long total,string? unit=null)=>Ambient.Value?.SetTotal(total,unit);

    /// <summary>実行前に分かった工程の総量を記録する。</summary>
    internal static void SetPlannedTotal(string name,long total,string unit)=>Ambient.Value?.SetPlannedTotal(name,total,unit);

    /// <summary>ディレクトリー以下のファイルの大きさと数を数える。リンクは辿らない。数えられない所は無視する。</summary>
    internal static (long Bytes,long Files) Measure(string directory){
        long bytes=0,files=0;
        try{
            if(!Directory.Exists(directory)){return (0,0);}
            var options=new EnumerationOptions{RecurseSubdirectories=true,IgnoreInaccessible=true,AttributesToSkip=FileAttributes.ReparsePoint};
            foreach(var path in Directory.EnumerateFiles(directory,"*",options)){
                files++;
                try{bytes+=new FileInfo(path).Length;}catch(IOException){}
            }
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException){}
        return (bytes,files);
    }

    private sealed class Scope(OperationProgressBoard board,Guid id,Tracker tracker,Tracker? previous):IDisposable{
        private int disposed;
        public void Dispose(){
            if(Interlocked.Exchange(ref this.disposed,1)!=0){return;}
            board.items.TryRemove(new KeyValuePair<Guid,Tracker>(id,tracker));
            Ambient.Value=previous;
        }
    }

    private sealed class NoStep:IDisposable{
        internal static readonly NoStep Instance=new();
        public void Dispose(){}
    }

    private sealed class MutableStep(string name,bool heavy){
        internal readonly string Name=name;
        internal bool Heavy=heavy;
        internal long Done,Total;
        internal bool TotalIsKnown;
        internal string? Unit;
        internal DateTimeOffset? Started,Finished;
    }

    private sealed class Tracker(string owner){
        internal readonly string Owner=owner;
        private readonly object gate=new();
        private readonly List<MutableStep> steps=[];
        private readonly List<MutableStep> running=[];
        private readonly DateTimeOffset started=DateTimeOffset.UtcNow;
        private readonly long timestamp=System.Diagnostics.Stopwatch.GetTimestamp();
        private DateTimeOffset Now()=>this.started+System.Diagnostics.Stopwatch.GetElapsedTime(this.timestamp);

        internal void Plan(string name,bool heavy){
            lock(this.gate){if(this.steps.All(step=>step.Name!=name)){this.steps.Add(new(name,heavy));}}
        }

        internal void Skip(string name){
            lock(this.gate){this.steps.RemoveAll(step=>step.Name==name&&step.Started is null);}
        }

        internal IDisposable Start(string name,bool heavy,long total,string? unit){
            MutableStep step;
            lock(this.gate){
                step=this.steps.FirstOrDefault(item=>item.Name==name&&item.Started is null)??new(name,heavy);
                if(!this.steps.Contains(step)){this.steps.Add(step);}
                step.Heavy|=heavy;
                step.Total=Math.Max(0,total);
                step.TotalIsKnown=total>0;
                step.Unit=unit;
                step.Started=this.Now();
                this.running.Add(step);
            }
            return new StepScope(this,step);
        }

        internal void Finish(MutableStep step){
            lock(this.gate){
                if(step.Finished is not null){return;}
                step.Finished=this.Now();
                this.running.Remove(step);
            }
        }

        internal void Add(long units){
            lock(this.gate){
                if(this.running.Count==0||units<=0){return;}
                var step=this.running[^1];
                step.Done+=units;
                if(step.Done>step.Total){step.Total=step.Done;}
            }
        }

        internal void SetTotal(long total,string? unit){
            lock(this.gate){
                if(this.running.Count==0){return;}
                var step=this.running[^1];
                step.Total=Math.Max(total,step.Done);
                step.TotalIsKnown=total>0;
                if(unit is not null){step.Unit=unit;}
            }
        }

        internal void SetPlannedTotal(string name,long total,string unit){
            lock(this.gate){
                if(this.steps.FirstOrDefault(step=>step.Name==name&&step.Started is null) is not{} planned){return;}
                planned.Total=Math.Max(total,0);
                planned.TotalIsKnown=true;
                planned.Unit=unit;
            }
        }

        internal OperationProgress Snapshot(Guid operationId){
            lock(this.gate){
                return new(operationId,this.started,this.Now(),
                    this.steps.Select(step=>new OperationProgressStep(step.Name,step.Heavy,step.Done,step.Total,step.Unit,step.Started,step.Finished){
                        TotalIsKnown=step.TotalIsKnown
                    }).ToArray());
            }
        }
    }

    private sealed class StepScope(Tracker tracker,MutableStep step):IDisposable{
        public void Dispose()=>tracker.Finish(step);
    }
}
