using System.Text.Json;

namespace Seamless.Database.Transactions.Tests;

public sealed partial class DatabaseTransactionExpansionTests{
    [Fact]
    public async Task AuthoredSchemaUsesGeneratedViewCalibrationWithoutManager(){
        const string source="""
            using System;
            using System.Collections.Generic;
            using System.Diagnostics;
            using System.Linq;
            using System.Text.Json;
            using System.Threading;
            using Seamless.Collections;
            using Seamless.Database;
            using Seamless.Database.SqlServer.Functions;
            using Seamless.Execution;
            using Seamless.Linq;

            namespace AuthoredViewCalibration;

            internal static partial class DatabaseGenerator;

            public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
                public Schema dbo=>new(this);
            }

            public sealed class Schema(Database database):DatabaseSchema(database,"dbo"){
                public Table<int,Probe> Probes=>this.Table<int,Probe>(row=>row.Id);
                public Table<BuildKey,Build> Builds=>this.Table<BuildKey,Build>(row=>row.Key);
            }

            public readonly record struct Probe(int Id,int MatchId);
            public readonly record struct Output(int Id,int Payload);

            public readonly struct BuildKey:IEquatable<BuildKey>{
                private readonly int value;
                [GeneratedRecordConstructor(nameof(Id))]
                public BuildKey(int value){this.value=value;}
                public int Id{get=>this.value;}
                public bool Equals(BuildKey other)=>this.value==other.value;
                public override bool Equals(object? other)=>other is BuildKey key&&this.Equals(key);
                public override int GetHashCode()=>this.value;
            }

            public readonly struct Build:IRecord<BuildKey>{
                private readonly BuildKey key;
                public Build(BuildKey key,int payload){this.key=key;this.Payload=payload;}
                public BuildKey Key{get=>this.key;init=>this.key=value;}
                [Key]
                [ImportedDatabaseColumn(nameof(Id),-1,"int")]
                public int Id{get=>this.key.Id;}
                public int Payload{get;}
            }

            public static class Views{
                extension(Database.IdboReader query){
                    public Seamless.Collections.ISet<Output> View1=>SqlProjection.ProjectRows(
                        ((IEnumerable<Probe>)query.Database.dbo.Probes).Join(query.Database.dbo.Builds,
                            left=>left.MatchId,right=>right.Id,(left,right)=>(Left:left,Right:right)),
                        pair=>new Output(pair.Left.Id,pair.Right.Payload));
                    public Seamless.Collections.ISet<Probe> NoJoin=>query.Database.dbo.Probes;
                }
            }

            public static class Entry{
                public static string Run(Action<DatabaseContainer,Action<int,CancellationToken>> observe){
                    var options=DatabaseContainerOptions.InMemory with{
                        RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                        TemporaryDirectory=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!
                    };
                    using var db=new Database(options);
                    using var other=new Database(options);
                    Seed(db);
                    Seed(other);
                    db.Statistics.CalibrationMode=CalibrationMode.Manual;
                    var noCandidate=db.Statistics.Views.dbo.NoJoin.Calibrate();
                    var calibrated=db.Statistics.Views.dbo.View1.Calibrate().Operators.Single();
                    var measured=Read(db);
                    var isolated=Read(other);
                    using var automatic=new Database(options);
                    Seed(automatic);
                    using var listener=new CalibrationTrace();
                    using var checkpoint=new ManualResetEventSlim();
                    Observe(2,checkpoint);
                    Trace.Listeners.Add(listener);
                    string? automaticId;
                    try{
                        using(var foreground=automatic.BeginRead()){
                            automatic.Statistics.CalibrationMode=CalibrationMode.AutomaticWhenIdle;
                            automatic.Statistics.CalibrationMode=CalibrationMode.AutomaticWhenIdle;
                        }
                        Require(checkpoint,"the automatic attempt did not complete a checkpoint");
                        using(var foreground=automatic.BeginRead()){
                            Require(listener.Interrupted,"foreground did not cancel automatic sampling");
                        }
                        Require(listener.Completed,"automatic attempt did not resume and complete");
                        automatic.Statistics.CalibrationMode=CalibrationMode.Manual;
                        automaticId=Read(automatic).Decisions.Single(decision=>decision.Kind=="JoinLookup").CalibrationId;
                        using(var tx=automatic.BeginTransaction()){
                            tx.dbo.Probes.Insert(new Probe(64,1));
                            tx.Commit();
                        }
                        using var modeChange=new ManualResetEventSlim();
                        Observe(1,modeChange);
                        listener.Interrupted.Reset();
                        automatic.Statistics.CalibrationMode=CalibrationMode.AutomaticWhenIdle;
                        Require(modeChange,"updating rows did not make automatic calibration eligible again");
                        automatic.Statistics.CalibrationMode=CalibrationMode.Manual;
                        Require(listener.Interrupted,"manual mode did not stop the running automatic attempt");

                        using var shutdown=new ManualResetEventSlim();
                        Observe(1,shutdown);
                        listener.Interrupted.Reset();
                        automatic.Statistics.CalibrationMode=CalibrationMode.AutomaticWhenIdle;
                        Require(shutdown,"the automatic attempt did not restart");
                        automatic.Dispose();
                        Require(listener.Interrupted,"database disposal did not stop automatic sampling");
                    }finally{
                        Trace.Listeners.Remove(listener);
                    }
                    return JsonSerializer.Serialize(new{
                        noCandidate=noCandidate.Operators.Count,calibrated.CalibrationId,calibrated.OperatorId,calibrated.UnavailableReason,
                        Decision=measured.Decisions.Single(decision=>decision.Kind=="JoinLookup"),
                        OtherId=isolated.Decisions.Single(decision=>decision.Kind=="JoinLookup").CalibrationId,
                        Matches=measured.Rows.SequenceEqual(isolated.Rows),Rows=measured.Rows.Length,
                        OtherMode=other.Statistics.CalibrationMode.ToString(),AutomaticId=automaticId,listener.Starts,listener.Events
                    });

                    void Observe(int completed,ManualResetEventSlim signal){
                        var observed=0;
                        observe(automatic,(trials,cancellation)=>{
                            if(trials<completed||Interlocked.Exchange(ref observed,1)!=0){return;}
                            signal.Set();
                            if(!cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(30))){throw new InvalidOperationException("the running calibration was not cancelled");}
                        });
                    }
                }

                private static void Require(ManualResetEventSlim signal,string message){
                    if(!signal.Wait(TimeSpan.FromSeconds(30))){throw new InvalidOperationException(message);}
                }

                private sealed class CalibrationTrace:TraceListener{
                    internal readonly ManualResetEventSlim Interrupted=new(),Completed=new();
                    internal int Starts;
                    internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Events=new();
                    public override void Write(string? message){}
                    public override void WriteLine(string? message){}
                    public override void TraceEvent(TraceEventCache? cache,string source,TraceEventType type,int id,string? format,params object?[]? args){
                        if(format?.StartsWith("Database calibration ",StringComparison.Ordinal)!=true){return;}
                        this.Events.Enqueue(string.Format(format,args??[]));
                        if(format.StartsWith("Database calibration started",StringComparison.Ordinal)){Interlocked.Increment(ref this.Starts);}
                        if(format.StartsWith("Database calibration interrupted",StringComparison.Ordinal)){this.Interrupted.Set();}
                        if(format.StartsWith("Database calibration completed",StringComparison.Ordinal)){this.Completed.Set();}
                    }
                }

                private static void Seed(Database db){
                    using var tx=db.BeginTransaction();
                    tx.dbo.Builds.InsertRange(System.Linq.Enumerable.Range(0,12000).Select(i=>new Build(new BuildKey(i),i*2+1)));
                    for(var i=0;i<64;i++){tx.dbo.Probes.Insert(new Probe(i,i%8));}
                    tx.Commit();
                }

                private static (Output[] Rows,OptimizationDecision[] Decisions) Read(Database db){
                    using var profile=QueryProfiler.Begin();
                    using var result=db.Queries.Single(query=>query.Name=="dbo.View1").Execute(db);
                    var rows=System.Linq.Enumerable.Cast<Output>((System.Collections.IEnumerable)result.Value!).ToArray();
                    return(rows,profile.Complete().OptimizationDecisions!.Decisions);
                }
            }
            """;
        Action<DatabaseContainer,Action<int,CancellationToken>> observe=(database,progress)=>database.校正の進捗を通知する=progress;
        var(result,generated)=await RunBoundarySourceAsync(source,"AuthoredViewCalibration",entryArguments:[observe]);
        using var json=JsonDocument.Parse(result);
        var evidence=json.RootElement;
        Assert.Contains(generated,code=>code.Contains("namespace AuthoredViewCalibration.Statistics.Views.dbo;",StringComparison.Ordinal));
        Assert.Equal(0,evidence.GetProperty("noCandidate").GetInt32());
        Assert.Equal("Manual",evidence.GetProperty("OtherMode").GetString());
        Assert.Equal(64,evidence.GetProperty("Rows").GetInt32());
        Assert.True(evidence.GetProperty("Matches").GetBoolean());
        Assert.True(evidence.GetProperty("CalibrationId").ValueKind==JsonValueKind.String,result);
        Assert.Equal(evidence.GetProperty("CalibrationId").GetString(),evidence.GetProperty("Decision").GetProperty("CalibrationId").GetString());
        Assert.Equal(evidence.GetProperty("OperatorId").GetInt32(),evidence.GetProperty("Decision").GetProperty("OperatorId").GetInt32());
        Assert.Equal(JsonValueKind.Null,evidence.GetProperty("OtherId").ValueKind);
        Assert.True(evidence.GetProperty("AutomaticId").ValueKind==JsonValueKind.String,result);
        Assert.Equal(4,evidence.GetProperty("Starts").GetInt32());
        Assert.Equal(3,evidence.GetProperty("Events").EnumerateArray().Count(entry=>entry.GetString()!.StartsWith("Database calibration interrupted",StringComparison.Ordinal)));
        Assert.Contains(evidence.GetProperty("Events").EnumerateArray(),entry=>entry.GetString()!.EndsWith("reused=2",StringComparison.Ordinal));
    }
}
