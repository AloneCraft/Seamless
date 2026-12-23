using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Seamless.Execution;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
using Tsavorite.core;
namespace TransactionModes;
internal static class TailProbe {
    private readonly record struct Entry(int Key,int Value);
    private sealed record Workload(string Name,int Requests,int Writes,int RollbackEvery,bool RollbackExcept,bool RepeatedKey,bool Queued) {
        internal bool Commits(int request)=>this.RollbackExcept?request%this.RollbackEvery==0:request%this.RollbackEvery!=0;
        internal Entry Row(int request,int write)=>new(this.RepeatedKey?0:write,checked(request*this.Writes+write+1));
    }
    private sealed record Sample(string Case,string Mode,int Round,int Commits,int Rollbacks,int RetainedLogRows,double RequestsPerSecond,
        double ServiceP50Us,double ServiceP99Us,double QueueP99Us,double EndToEndP99Us,long TailGrowth,long RewoundBytes,long WalBytes);
    internal static void Run(string root,string report,string stage) {
        Directory.CreateDirectory(root);
        if(stage=="recover-page"){RecoverPage(NewDirectory(root),report);return;}
        var marker=Path.Combine(root,"checks.ok");
        var build=typeof(TailProbe).Module.ModuleVersionId.ToString("D");
        Workload[] workloads=stage switch {
            "checks"=>[new("6-large-rollback",80,1024,1,false,false,false),new("7-same-key",120,32,1,true,true,false)],
            "commit"=>[new("5-large-commit",80,1024,1,true,false,false)],
            "queue" when File.Exists(marker)&&File.ReadAllText(marker)==build=>[new("queue-90-commit",120,1,10,false,true,true),new("queue-90-rollback",120,1,10,true,true,true)],
            _=>throw new ArgumentException("Use checks, commit, recover-page, or queue after successful checks with the same build.")
        };
        var samples=new List<Sample>();
        foreach(var workload in workloads) {
            foreach(var direct in new[]{false,true}) {
                using var warmup=new Fixture(NewDirectory(root),direct,workload.Writes);
                var validation=workload.RollbackEvery==1&&!workload.RollbackExcept?workload with{RollbackEvery=2}:workload;
                RunSample(warmup,validation with{Requests=12,Queued=false},0);
            }
            for(var round=1;round<=4;round++) {
                foreach(var direct in round%2==1?new[]{false,true}:new[]{true,false}) {
                    using var fixture=new Fixture(NewDirectory(root),direct,workload.Writes);
                    samples.Add(RunSample(fixture,workload,round));
                }
            }
        }
        File.WriteAllText(report,JsonSerializer.Serialize(samples,new JsonSerializerOptions{WriteIndented=true}));
        if(stage=="checks"){File.WriteAllText(marker,build);}
    }
    private static void RecoverPage(string directory,string report) {
        const int pageSize=1<<14;
        var path=Path.Combine(directory,"native");
        TsavoriteLog Open(IDevice device,bool recover)=>new(new TsavoriteLogSettings{
            LogDevice=device,LogCommitDir=directory,TryRecoverLatest=recover,PageSize=pageSize,MemorySize=1<<20,MutableFraction=0.1
        });
        long committed,speculative,flushed,recovered,reused;
        using(var device=Devices.CreateLogDevice(path,preallocateFile:false,disableFileBuffering:false))
        using(var log=Open(device,false)) {
            for(var key=0;key<1024;key++){Append(log,new(key,1));}
            log.Commit(spinWait:true);
            committed=log.CommittedUntilAddress;
            for(var key=0;key<4096;key++){Append(log,new(key,2));}
            speculative=log.TailAddress;
            if(speculative/pageSize<=committed/pageSize||
                !SpinWait.SpinUntil(()=>log.FlushedUntilAddress>committed,TimeSpan.FromSeconds(5))) {
                throw new InvalidDataException("Expected an uncommitted tail crossing pages and flushing beyond the commit.");
            }
            flushed=log.FlushedUntilAddress;
            if(log.CommittedUntilAddress!=committed){throw new InvalidDataException("Speculative entries were committed.");}
        }
        using(var device=Devices.CreateLogDevice(path,preallocateFile:false,disableFileBuffering:false))
        using(var log=Open(device,true)) {
            recovered=log.TailAddress;
            if(recovered!=committed||log.CommittedUntilAddress!=committed){throw new InvalidDataException("Log did not recover at the commit boundary.");}
            VerifyRecoveryRows(log,1024);
            reused=Append(log,new(1024,1));
            if(reused!=committed){throw new InvalidDataException("Recovered address was not reused.");}
            log.Commit(spinWait:true);
        }
        using(var device=Devices.CreateLogDevice(path,preallocateFile:false,disableFileBuffering:false))
        using(var log=Open(device,true)){VerifyRecoveryRows(log,1025);}
        File.WriteAllText(report,JsonSerializer.Serialize(new{pageSize,committed,speculative,flushed,recovered,reused,verifiedRows=1025},
            new JsonSerializerOptions{WriteIndented=true}));
    }
    private static void VerifyRecoveryRows(TsavoriteLog log,int count) {
        using var scan=log.Scan(log.BeginAddress,log.CommittedUntilAddress,recover:false);
        var key=0;
        while(scan.GetNext(out var data,out var length,out _)) {
            if(Decode(data.AsSpan(0,length))!=new Entry(key++,1)){throw new InvalidDataException("Recovered rows differ from committed rows.");}
        }
        if(key!=count){throw new InvalidDataException("Recovered row count differs from expected.");}
    }
    private static Entry Decode(ReadOnlySpan<byte> data) {
        if(data.Length!=8){throw new InvalidDataException("Unexpected native record size.");}
        return new(BinaryPrimitives.ReadInt32LittleEndian(data),BinaryPrimitives.ReadInt32LittleEndian(data[4..]));
    }
    private static long Append(TsavoriteLog log,Entry row) {
        Span<int> record=stackalloc int[2]{row.Key,row.Value};
        return log.Enqueue(MemoryMarshal.AsBytes(record));
    }
    private static string NewDirectory(string root)=>Directory.CreateDirectory(Path.Combine(root,Guid.NewGuid().ToString("N"))).FullName;
    private static Sample RunSample(Fixture fixture,Workload workload,int round) {
        var service=new double[workload.Requests];
        var queue=new double[workload.Requests];
        var total=new double[workload.Requests];
        var clock=Stopwatch.StartNew();
        void Process(int id,long arrival) {
            var start=Stopwatch.GetTimestamp();
            fixture.Execute(workload,id);
            var end=Stopwatch.GetTimestamp();
            queue[id]=Stopwatch.GetElapsedTime(arrival,start).TotalMicroseconds;
            service[id]=Stopwatch.GetElapsedTime(start,end).TotalMicroseconds;
            total[id]=Stopwatch.GetElapsedTime(arrival,end).TotalMicroseconds;
        }
        if(workload.Queued) {
            var requests=Channel.CreateBounded<(int Id,long At)>(new BoundedChannelOptions(32){SingleReader=true,SingleWriter=true});
            var producer=Task.Run(async()=> {
                try {
                    for(var id=0;id<workload.Requests;id++) {
                        await requests.Writer.WriteAsync((id,Stopwatch.GetTimestamp())).ConfigureAwait(false);
                    }
                } finally {requests.Writer.TryComplete();}
            });
            while(requests.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult()) {
                while(requests.Reader.TryRead(out var next)){Process(next.Id,next.At);}
            }
            producer.GetAwaiter().GetResult();
        } else {
            for(var id=0;id<workload.Requests;id++){Process(id,Stopwatch.GetTimestamp());}
        }
        clock.Stop();
        var commits=fixture.Verify(workload);
        return new(workload.Name,fixture.Direct?"direct-rewind":"deferred",round,commits,workload.Requests-commits,
            fixture.RetainedRows,workload.Requests/clock.Elapsed.TotalSeconds,Percentile(service,.5),Percentile(service,.99),
            Percentile(queue,.99),Percentile(total,.99),fixture.TailGrowth,fixture.RewoundBytes,fixture.WalBytes);
    }
    private static double Percentile(double[] values,double fraction) {
        Array.Sort(values);
        return values[(int)Math.Ceiling(values.Length*fraction)-1];
    }
    private sealed class Fixture:IDisposable {
        private readonly TsavoriteLog log;
        private readonly FileWal device;
        private readonly WalWriter wal;
        private readonly Dictionary<int,int> pending=new();
        private readonly Dictionary<int,long> addresses=new();
        private readonly ExecutionScope resources;
        private readonly TsavoriteLogAllocatorImpl allocator;
        private readonly Action<long,long,long,long> reset;
        private readonly string walPath;
        private readonly long initialTail;
        private long? reuseAddress;
        private long ordinal;
        private bool walClosed;
        internal bool Direct{get;}
        internal int RetainedRows{get;private set;}
        internal long TailGrowth=>this.log.TailAddress-this.initialTail;
        internal long RewoundBytes{get;private set;}
        internal long WalBytes=>new FileInfo(this.walPath).Length;
        internal Fixture(string directory,bool direct,int keys) {
            this.Direct=direct;
            this.resources=new(new(){TemporaryDirectory=directory});
            // この試作は書き手だけが触る可変ページ内に限定する。
            this.log=new(new TsavoriteLogSettings{LogDevice=new NullDevice(),LogCommitDir=directory,TryRecoverLatest=false,PageSize=1<<17,MemorySize=1<<24});
            this.allocator=(TsavoriteLogAllocatorImpl)typeof(TsavoriteLog).GetField("allocator",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(this.log)!;
            this.reset=this.allocator.GetType().GetMethod("RecoveryReset",BindingFlags.Instance|BindingFlags.NonPublic)!
                .CreateDelegate<Action<long,long,long,long>>(this.allocator);
            for(var key=0;key<keys;key++){this.Append(new(key,0));}
            this.initialTail=this.log.TailAddress;
            this.walPath=Path.Combine(directory,"transactions.wal");
            this.device=new(this.walPath);
            this.wal=new(this.device,new());
        }
        private long Append(Entry row)=>TailProbe.Append(this.log,row);
        internal void Execute(Workload workload,int request) {
            using var changes=this.Direct?null:new TransactionChangeSet<int,int>(this.resources,1<<20);
            var start=this.log.TailAddress;
            var head=this.allocator.HeadAddress;
            var readOnly=this.allocator.ReadOnlyAddress;
            long first=-1;
            for(var i=0;i<workload.Writes;i++) {
                var row=workload.Row(request,i);
                if(this.Direct) {
                    var address=this.Append(row);
                    if(i==0) {
                        if(this.reuseAddress is{} expected&&expected!=address){throw new InvalidDataException("Rewound first address was not reused.");}
                        first=address;
                    }
                    this.addresses[row.Key]=address;
                } else {
                    changes!.Set(row.Key,new(false,row.Value));
                }
            }
            if(!workload.Commits(request)) {
                if(this.Direct) {
                    var tail=this.log.TailAddress;
                    if(tail<=start||head!=this.allocator.HeadAddress||readOnly!=this.allocator.ReadOnlyAddress) {
                        throw new InvalidDataException($"The experiment requires a private mutable suffix with no eviction or flush. Tail {start}->{tail}; head {head}->{this.allocator.HeadAddress}; read-only {readOnly}->{this.allocator.ReadOnlyAddress}.");
                    }
                    this.reset(start,head,this.allocator.BeginAddress,readOnly);
                    if(this.log.TailAddress!=start){throw new InvalidDataException("Native tail did not return to the transaction start.");}
                    this.RewoundBytes+=tail-start;
                    this.reuseAddress=first;
                    this.addresses.Clear();
                } else {
                    if(this.log.TailAddress!=start){throw new InvalidDataException("Deferred rollback wrote to the native log.");}
                }
                return;
            }
            if(this.Direct){this.MaterializeWalRows(start);}
            else{foreach(var pair in changes!.Enumerate()){this.pending.Add(pair.Key,pair.Value.Record);}}
            var entries=this.pending.Select(pair=>new WalEntry(0,1,WalMutation.Upsert,"tail-probe-v1",
                BitConverter.GetBytes(pair.Key),BitConverter.GetBytes(pair.Value))).ToArray();
            var id=new Guid(checked((int)++this.ordinal),0,0,0,0,0,0,0,0,0,0);
            var receipt=this.wal.AppendAsync(new(id,[0],entries,[])).AsTask().GetAwaiter().GetResult();
            receipt.Durable.GetAwaiter().GetResult();
            if(!this.Direct){foreach(var pair in this.pending){this.Append(new(pair.Key,pair.Value));}}
            this.pending.Clear();
            this.addresses.Clear();
            this.reuseAddress=null;
        }
        private unsafe void MaterializeWalRows(long start) {
            var tail=this.log.TailAddress;
            this.log.RefreshSafeTailAddress();
            using var scan=this.log.Scan(start,tail,recover:false,scanUncommitted:true);
            while(scan.UnsafeGetNext(out var data,out var length,out var address,out _)) {
                try {
                    var row=Decode(new ReadOnlySpan<byte>(data,length));
                    if(this.addresses[row.Key]==address){this.pending.Add(row.Key,row.Value);}
                } finally {scan.UnsafeRelease();}
            }
            if(this.addresses.Count!=this.pending.Count){throw new InvalidDataException("Incomplete direct WAL changes.");}
        }
        internal int Verify(Workload workload) {
            this.CloseWal();
            var expectedLog=Enumerable.Range(0,workload.Writes).Select(key=>new Entry(key,0)).ToList();
            var expectedWal=new List<Entry[]>();
            for(var request=0;request<workload.Requests;request++) {
                if(!workload.Commits(request)){continue;}
                var rows=Enumerable.Range(0,workload.Writes).Select(write=>workload.Row(request,write)).ToArray();
                var finalRows=workload.RepeatedKey?[rows[^1]]:rows;
                expectedLog.AddRange(this.Direct?rows:finalRows);
                expectedWal.Add(finalRows);
            }
            var actualLog=new List<Entry>();
            this.log.RefreshSafeTailAddress();
            using(var scan=this.log.Scan(this.log.BeginAddress,this.log.TailAddress,recover:false,scanUncommitted:true)) {
                while(scan.GetNext(out var data,out var length,out _)){actualLog.Add(Decode(data.AsSpan(0,length)));}
            }
            if(!expectedLog.SequenceEqual(actualLog)){throw new InvalidDataException("Native log contains missing, reordered or aborted records.");}
            var actualWal=FileWal.Read(this.walPath).Select(frame=>frame.Draft.Entries.Select(row=>new Entry(
                BinaryPrimitives.ReadInt32LittleEndian(row.Key),BinaryPrimitives.ReadInt32LittleEndian(row.Row!))).ToArray()).ToArray();
            if(actualWal.Length!=expectedWal.Count||!actualWal.Zip(expectedWal).All(pair=>pair.First.SequenceEqual(pair.Second))) {
                throw new InvalidDataException("Durable WAL differs from committed changes.");
            }
            this.RetainedRows=actualLog.Count-workload.Writes;
            return actualWal.Length;
        }
        private void CloseWal(){if(this.walClosed){return;}this.walClosed=true;this.wal.Dispose();this.device.Dispose();}
        public void Dispose(){this.CloseWal();this.log.Dispose();this.resources.Dispose();}
    }
}
