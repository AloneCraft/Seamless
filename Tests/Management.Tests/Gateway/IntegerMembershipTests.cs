using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Execution;
using Route=Seamless.Database.Query.IntegerMembershipStrategy.Route;

namespace Seamless.Database.Gateway.Tests;

public sealed class IntegerMembershipTests{
    private const string Prefix="SELECT ObjectId, Name, Version FROM dbo.TypedOrders WHERE ";
    private static readonly Route[] Routes=[Route.SqlPredicate,Route.Linear,Route.Hash];
    private static RuntimeSqlGeneratedRoot OpenDatabase(int memoryBytes=1<<16)=>new(DatabaseContainerOptions.InMemory with{
        IndexSize=128,PageSize=4096,SegmentSize=1<<16,MemorySize=memoryBytes
    });
    private static DatabaseRegistry Register(RuntimeSqlGeneratedRoot db){
        var registry=new DatabaseRegistry();
        registry.Register("fixture",new InProcessDatabaseAdapter(db));
        return registry;
    }
    private static SqlQueryPlan Prepare(DatabaseRegistry registry,string condition,Route route,Action<IntegerMembershipStrategy.Observation> observe,IntegerMembershipProfile? profile=null){
        var engine=new SqlQueryEngine(registry){MembershipComparison=new(Prefix.Length,route,observe){Profile=profile}};
        return engine.Prepare(Prefix+condition,"fixture");
    }

    [Fact]public void FixedRoutesRespectNullsBudgetAndEarlyDisposal(){
        using var db=OpenDatabase();
        using(var write=db.RuntimeSql.BeginTransaction()){
            db.dbo.TypedOrders.Insert(new(1,"one",1));
            db.dbo.TypedOrders.Insert(new(2,"two",2));
            write.Commit();
        }
        var registry=Register(db);
        using var snapshot=registry.AcquireRead(["fixture"]);
        var observations=new List<IntegerMembershipStrategy.Observation>();
        foreach(var route in Routes){
            var match=Prepare(registry,"Version IN (1,1,NULL)",route,observations.Add);
            Assert.Equal(new object?[]{1,"one",1},Assert.Single(match.Execute().Rows));
            Assert.Equal(route,Assert.Single(observations).Executed);observations.Clear();
            var exclude=Prepare(registry,"Version NOT IN (1,NULL)",route,observations.Add);
            Assert.Empty(exclude.Execute().Rows);
            Assert.Equal(route,Assert.Single(observations).Executed);observations.Clear();
        }
        var mixed=Prepare(registry,"Version IN (1, '2')",Route.Hash,observations.Add);
        Assert.Equal(2,mixed.Execute().Rows.Count());
        var fallback=Assert.Single(observations);observations.Clear();
        Assert.Equal(Route.SqlPredicate,fallback.Executed);
        Assert.Equal("RequiresInt32Literals",fallback.Reason);
        var list=string.Join(",",Enumerable.Range(1,256));
        var longList=Prepare(registry,"Version IN ("+list+")",Route.Hash,observations.Add);
        foreach(var limit in new[]{1024,32768}){
            var budget=new ResourceBudget(limit,0);
            using(var rows=longList.Execute(options:new(){ParentBudget=budget}).Rows.GetEnumerator()){
                Assert.True(rows.MoveNext());
                var actual=Assert.Single(observations);observations.Clear();
                Assert.Equal(limit==1024?Route.Linear:Route.Hash,actual.Executed);
                Assert.Equal(limit==1024?"ReservationDenied":"Fixed",actual.Reason);
                Assert.Equal(limit==1024?0L:actual.RequestedBytes,actual.ReservedBytes);
            }
            Assert.Equal(0,budget.MemoryBytes);
        }
    }

    [Fact]public async Task AutomaticChecksSnapshotVersionAndReservationAtExecution(){
        using var db=OpenDatabase();
        using(var write=db.RuntimeSql.BeginTransaction()){
            db.dbo.TypedOrders.Insert(new(1,"one",1));db.dbo.TypedOrders.Insert(new(2,"two",2));
            write.Commit();
        }
        var registry=Register(db);
        var observations=new List<IntegerMembershipStrategy.Observation>();
        var keys=string.Join(",",Enumerable.Range(1,256));
        var cpu=Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        var affinity=IntegerMembershipProfile.ReadAffinity();
        var profile=new IntegerMembershipProfile("test-costs",typeof(SqlQueryEngine).Module.ModuleVersionId,Environment.Version.ToString(),
            Environment.OSVersion.VersionString,cpu,affinity,2,256,32768,1,2,1){PageBytes=4096,SegmentBytes=65536,StoreMemoryBytes=65536};
        SqlQueryPlan Create(IntegerMembershipProfile? profileData){
            var condition="Version IN ("+keys+")";
            if(profileData is null){return Prepare(registry,condition,Route.Automatic,observations.Add);}
            using var file=new MemoryStream();
            profileData.Write(file);file.Position=0;
            return new SqlQueryEngine(registry,file,profileData.ComparisonId){ObserveMembershipDecision=observations.Add}.Prepare(Prefix+condition,"fixture");
        }
        var budget=new ResourceBudget(32768,0);
        var options=new ExecutionOptions{ParentBudget=budget,MaximumQueryWorkers=1};
        void Check(SqlQueryPlan plan,string reason,Route selected,Route executed,int count){
            var executionId=Guid.NewGuid();
            using var profiler=QueryProfiler.Begin(executionId:executionId);
            var rows=plan.Execute(options:options).Rows.ToArray();
            Assert.Equal(Enumerable.Range(1,count),rows.Select(row=>Assert.IsType<int>(row[0])).Order());
            var observed=Assert.Single(observations);observations.Clear();
            Assert.Equal(reason,observed.Reason);Assert.Equal(selected,observed.Selected);Assert.Equal(executed,observed.Executed);
            Assert.Equal((long?)count,observed.KnownOuterRows);
            Assert.Equal(executed==Route.Hash?2112:0,observed.ReservedBytes);
            var snapshot=Assert.IsType<OptimizationDecisionSnapshot>(profiler.Complete().OptimizationDecisions);
            Assert.Equal(executionId,snapshot.ExecutionId);
            var decision=Assert.Single(snapshot.Decisions,item=>item.Kind=="IntegerMembership");
            Assert.Equal(selected.ToString(),decision.SelectedRoute);
            Assert.Equal(executed.ToString(),decision.ActualRoute);
            Assert.Equal(reason,decision.Reason);
            Assert.Equal(observed.CalibrationId,decision.CalibrationId);
            Assert.Equal(selected.ToString(),Assert.Single(decision.Candidates,item=>item.Status=="Selected").Route);
            if(selected==Route.SqlPredicate){
                Assert.Contains(new OptimizationDecisionCandidate("Linear","Excluded",reason),decision.Candidates);
                Assert.Contains(new OptimizationDecisionCandidate("Hash","Excluded",reason),decision.Candidates);
            }
            Assert.Contains(new OptimizationDecisionValue("ReservedMemory",observed.ReservedBytes,"bytes","Observed"),decision.Calibration!);
        }
        Check(Create(null),"MissingCalibration",Route.SqlPredicate,Route.SqlPredicate,2);
        Check(Create(profile with{StoreMemoryBytes=1<<22}),"StoreShapeMismatch",Route.SqlPredicate,Route.SqlPredicate,2);
        Check(Create(profile with{DatabaseModuleVersionId=Guid.Empty}),"CalibrationExpired",Route.SqlPredicate,Route.SqlPredicate,2);
        var automatic=Create(profile);
        if(cpu is null||affinity is null){
            Check(automatic,"CalibrationExpired",Route.SqlPredicate,Route.SqlPredicate,2);
            return;
        }
        Check(automatic,"MeasuredFixedMedian",Route.Hash,Route.Hash,2);
        using(budget.ReserveMemory(32768-1024)){Check(automatic,"ReservationDenied",Route.Hash,Route.Linear,2);}
        Assert.Equal(0,budget.MemoryBytes);
        using(var write=db.RuntimeSql.BeginTransaction()){
            db.dbo.TypedOrders.Insert(new(3,"three",3));write.Commit();
        }
        Check(automatic,"CalibrationMismatch",Route.SqlPredicate,Route.SqlPredicate,3);
        using(var write=db.RuntimeSql.BeginTransaction()){
            Assert.True(db.dbo.TypedOrders.Delete(new(3)));
            Assert.True(db.dbo.TypedOrders.Update(new(1),static _=>new(1,"updated",4)));
            Assert.True(db.dbo.TypedOrders.Delete(new(2)));
            db.dbo.TypedOrders.Insert(new(2,"replacement",5));write.Commit();
        }
        var changed=automatic.Execute(options:options).Rows.OrderBy(row=>(int)row[0]!).ToArray();
        Assert.Equal(new object?[]{1,"updated",4},changed[0]);
        Assert.Equal(new object?[]{2,"replacement",5},changed[1]);
        Assert.Equal(2,changed.Length);
        Assert.Equal(Route.Hash,Assert.Single(observations).Executed);
        Assert.Equal(0,budget.MemoryBytes);
        observations.Clear();
        using var writerStarted=new ManualResetEventSlim();
        Task writer;
        using(var reader=automatic.Execute(options:options).Rows.GetEnumerator()){
            Assert.True(reader.MoveNext());
            using(global::System.Threading.ExecutionContext.SuppressFlow()){
                writer=Task.Run(()=>{
                    writerStarted.Set();
                    using var write=db.RuntimeSql.BeginTransaction();
                    Assert.True(db.dbo.TypedOrders.Delete(new(1)));
                    db.dbo.TypedOrders.Insert(new(3,"new",3));
                    write.Commit();
                });
            }
            Assert.True(writerStarted.Wait(TimeSpan.FromSeconds(15)));
            var visible=new List<int>{(int)reader.Current[0]!};
            while(reader.MoveNext()){visible.Add((int)reader.Current[0]!);}
            Assert.Equal(new[]{1,2},visible.Order());
        }
        await writer.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[]{2,3},automatic.Execute(options:options).Rows.Select(row=>(int)row[0]!).Order());
        Assert.Equal(2,observations.Count);
        Assert.All(observations,item=>{Assert.Equal(2L,item.KnownOuterRows);Assert.Equal(Route.Hash,item.Executed);});
        Assert.Equal(0,budget.MemoryBytes);
    }

    private sealed record ReplayInput(string ComparisonId,int Seed,int[] OuterValues,int[] InnerValues,int ExpectedRows);
    private sealed record ReplayCase(int SchemaVersion,string CandidateId,string Strategy,string Kind,Guid SourceRunId,
        string TrainingComparisonId,string ProfileSha256,byte[] ProfileBytes,ReplayInput[] Inputs);

    [Fact]public void PreparedSqlReadsTheOwningDatabasePreferenceOnEachExecution(){
        using var first=OpenDatabase();
        using var second=OpenDatabase();
        foreach(var db in new[]{first,second}){
            using var write=db.RuntimeSql.BeginTransaction();
            db.dbo.TypedOrders.Insert(new(1,"included",1));
            db.dbo.TypedOrders.Insert(new(2,"excluded",4));
            write.Commit();
        }
        var registry=Register(first);
        registry.Register("other",new InProcessDatabaseAdapter(second));
        using var calibration=new MemoryStream();
        var profile=new IntegerMembershipProfile("policy-boundary",typeof(SqlQueryEngine).Module.ModuleVersionId,
            Environment.Version.ToString(),Environment.OSVersion.VersionString,Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
            IntegerMembershipProfile.ReadAffinity(),2,2,1<<20,1,1.25,1){PageBytes=4096,SegmentBytes=65536,StoreMemoryBytes=65536};
        profile.Write(calibration);
        calibration.Position=0;
        var engine=new SqlQueryEngine(registry,calibration,profile.ComparisonId);
        var qualified=engine.Prepare("SELECT ObjectId, Name, Version FROM [other].dbo.TypedOrders WHERE Version IN (1,2)","fixture");
        var local=engine.Prepare(Prefix+"Version IN (1,2)","fixture");
        var budget=new ResourceBudget(1<<20,0);
        var options=new ExecutionOptions{ParentBudget=budget,MaximumQueryWorkers=1};
        OptimizationDecision Execute(SqlQueryPlan plan){
            using var profiler=QueryProfiler.Begin();
            var row=Assert.Single(plan.Execute(options:options).Rows);
            Assert.Equal(new object?[]{1,"included",1},row);
            Assert.Equal(0,budget.MemoryBytes);
            var snapshot=Assert.IsType<OptimizationDecisionSnapshot>(profiler.Complete().OptimizationDecisions);
            return Assert.Single(snapshot.Decisions,item=>item.Kind=="IntegerMembership");
        }

        first.CalibrationPreference=new(1,25);
        second.CalibrationPreference=new(2,0);
        var other=Execute(qualified);
        Assert.Equal((long?)2,other.CalibrationPolicyRevision);
        Assert.Contains(new OptimizationDecisionValue("MaximumLowMemoryDelayPercent",0,"%","Configured"),other.Calibration!);
        if(string.IsNullOrWhiteSpace(profile.ProcessorIdentifier)||profile.ProcessorAffinity is null){
            Assert.Equal("CalibrationExpired",other.Reason);
            Assert.DoesNotContain(other.Calibration!,value=>value.Name=="LinearRelativeToHashPercent");
            return;
        }
        Assert.Equal("Hash",other.ActualRoute);
        var atBoundary=Execute(local);
        Assert.Equal("WithinLowMemoryDelayTolerance",atBoundary.Reason);
        Assert.Equal("Linear",atBoundary.ActualRoute);
        Assert.Contains(new OptimizationDecisionCandidate("Hash","Available","WithinLowMemoryDelayTolerance"),atBoundary.Candidates);
        Assert.Contains(new OptimizationDecisionValue("LinearRelativeToHashPercent",25,"%","DerivedFromPriorMeasurement"),atBoundary.Calibration!);
        Assert.Contains(new OptimizationDecisionValue("ReservedMemory",0,"bytes","Observed"),atBoundary.Calibration!);

        second.CalibrationPreference=new(3,24.99);
        Assert.Equal("Hash",Execute(qualified).ActualRoute);
        second.CalibrationPreference=new(4,25);
        var updated=Execute(qualified);
        Assert.Equal((long?)4,updated.CalibrationPolicyRevision);
        Assert.Equal("Linear",updated.ActualRoute);
        second.CalibrationPreference=null;
        var unset=Execute(qualified);
        Assert.Null(unset.CalibrationPolicyRevision);
        Assert.Equal("Hash",unset.ActualRoute);
        Assert.DoesNotContain(unset.Calibration!,value=>value.Name=="MaximumLowMemoryDelayPercent");
    }

    [Fact]public void CompareFixedRoutesOnTheSameSnapshot(){
        var log=Environment.GetEnvironmentVariable("SEAMLESS_INTEGER_MEMBERSHIP_SQL_TRIALS");
        using var output=log is null?null:new StreamWriter(new FileStream(log,FileMode.CreateNew,FileAccess.Write,FileShare.Read)){AutoFlush=true};
        var json=new JsonSerializerOptions();
        json.Converters.Add(new JsonStringEnumConverter());
        var runId=Guid.NewGuid();
        var codeVersion=typeof(SqlQueryEngine).Module.ModuleVersionId;
        var profilePaths=new Dictionary<(int,int),string>();
        using var process=Process.GetCurrentProcess();
        var outerText=Environment.GetEnvironmentVariable("SEAMLESS_INTEGER_MEMBERSHIP_OUTER_ROWS");
        var innerText=Environment.GetEnvironmentVariable("SEAMLESS_INTEGER_MEMBERSHIP_INNER_ROWS");
        var shapes=new[]{(Outer:64,Inner:2),(Outer:64,Inner:16)};
        var seeds=log is null?new[]{123}:new[]{123,456,789};
        ReplayCase? replay=null;
        if(Environment.GetEnvironmentVariable("SEAMLESS_INTEGER_MEMBERSHIP_SQL_REPLAY") is{} replayPath){
            if(log is null||outerText is not null||innerText is not null){throw new ArgumentException("再実行には専用ログと保存済み入力を指定してください。");}
            using var file=File.OpenRead(replayPath);
            if(file.Length>2*1024*1024){throw new InvalidDataException("再生入力が上限を超えました。");}
            replay=JsonSerializer.Deserialize<ReplayCase>(file,new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ??throw new InvalidDataException("再生入力がありません。");
            if(replay is not{SchemaVersion:1,CandidateId:"11",Strategy:"IntegerMembership",Inputs.Length:>=2 and <=18}
                ||replay.Kind is not ("SqlMembershipReplay" or "SqlMembershipDistributionProbe")
                ||replay.Kind=="SqlMembershipReplay"&&replay.Inputs.Length!=2
                ||replay.ProfileBytes is null||!Convert.ToHexString(SHA256.HashData(replay.ProfileBytes)).Equals(replay.ProfileSha256,StringComparison.OrdinalIgnoreCase)){
                throw new InvalidDataException("SQL再生データまたは校正ファイルの指紋が不正です。");
            }
            using var savedProfile=new MemoryStream(replay.ProfileBytes);
            var originalProfile=IntegerMembershipProfile.Read(savedProfile,replay.TrainingComparisonId);
            if(originalProfile.DatabaseModuleVersionId!=codeVersion||originalProfile.OuterRows is <3 or >8192||originalProfile.InnerRows is <1 or >1024||
                replay.Inputs.Any(i=>i.OuterValues.Length!=originalProfile.OuterRows||i.InnerValues.Length!=originalProfile.InnerRows)){
                throw new InvalidDataException("再生入力と製品版または校正形状が一致しません。");
            }
            seeds=replay.Inputs.Select(i=>i.Seed).ToArray();
            Assert.Equal(seeds.Length,seeds.Distinct().Count());
            shapes=[((int)originalProfile.OuterRows,originalProfile.InnerRows)];
            var destination=Path.GetDirectoryName(log)!;
            var copy=Path.Combine(destination,$"IntegerMembership-{runId:N}-replay.json");
            using(var target=new FileStream(copy,FileMode.CreateNew,FileAccess.Write)){target.Write(replay.ProfileBytes);}
            profilePaths.Add(shapes[0],copy);
            file.Position=0;
            using var request=new FileStream(Path.Combine(destination,"sql-replay-input.json"),FileMode.CreateNew,FileAccess.Write);
            file.CopyTo(request);
        }
        if(outerText is not null||innerText is not null){
            if(!int.TryParse(outerText,out var outerRows)||outerRows is <3 or >8192||
                !int.TryParse(innerText,out var innerRows)||innerRows is <1 or >1024){throw new ArgumentException("比較する左件数は3～8192、右件数は1～1024で指定してください。");}
            shapes=[(outerRows,innerRows)];
        }
        foreach(var seed in seeds){
            foreach(var (outerRows,rightCount) in log is null?shapes.Take(1):shapes){
                var storeMemoryBytes=outerRows<=64?1<<16:1<<22;
                using var db=OpenDatabase(storeMemoryBytes);
                var savedInput=replay?.Inputs.Single(i=>i.Seed==seed);
                int[] keys,values;
                if(savedInput is null){
                    var random=new Random(seed);
                    keys=Enumerable.Range(0,rightCount).Select(_=>random.Next(rightCount*2)).ToArray();
                    values=Enumerable.Range(0,outerRows).Select(_=>random.Next(rightCount*2)).ToArray();
                    values[0]=values[1]=keys[0];values[2]=-1;
                }else{keys=savedInput.InnerValues;values=savedInput.OuterValues;}
                using(var write=db.RuntimeSql.BeginTransaction()){
                    for(var i=0;i<values.Length;i++){db.dbo.TypedOrders.Insert(new(i,"item"+i,values[i]));}
                    write.Commit();
                }
                var expected=values.Select((key,id)=>(id,name:"item"+id,key)).Where(row=>keys.Contains(row.key)).ToArray();
                if(savedInput is not null){Assert.Equal(savedInput.ExpectedRows,expected.Length);}
                var registry=Register(db);
                using var snapshot=registry.AcquireRead(["fixture"]);
                var observed=new List<IntegerMembershipStrategy.Observation>();
                var condition="Version IN ("+string.Join(",",keys)+")";
                var comparisonId=$"{runId:N}/{seed}/{outerRows}x{rightCount}";
                IntegerMembershipProfile? profile=null;
                if(profilePaths.TryGetValue((outerRows,rightCount),out var savedPath)){
                    using var saved=File.OpenRead(savedPath);
                    profile=IntegerMembershipProfile.Read(saved,replay?.TrainingComparisonId??$"{runId:N}/123/{outerRows}x{rightCount}");
                }
                var routes=profile is null?Routes:[..Routes,Route.Automatic];
                SqlQueryPlan PrepareRoute(Route route){
                    if(route!=Route.Automatic){return Prepare(registry,condition,route,observed.Add);}
                    using var data=File.OpenRead(savedPath!);
                    var engine=new SqlQueryEngine(registry,data,profile!.ComparisonId){ObserveMembershipDecision=observed.Add};
                    return engine.Prepare(Prefix+condition,"fixture");
                }
                var plans=routes.ToDictionary(route=>route,PrepareRoute);
                var measured=new Dictionary<Route,List<double>>{{Route.Linear,[]},{Route.Hash,[]}};
                var original=new SqlQueryEngine(registry).Prepare(Prefix+condition,"fixture").Execute().Rows.ToArray();
                VerifyRows(original);
                output?.WriteLine(JsonSerializer.Serialize(new{recordType="comparison",schemaVersion=1,candidateId="11",strategy="IntegerMembership",
                    runId,comparisonId,codeVersion,seed,sql=Prefix+condition,outerValues=values,innerValues=keys,
                    replayOf=replay?.Kind=="SqlMembershipReplay"?replay.SourceRunId:(Guid?)null,sourceComparisonId=savedInput?.ComparisonId,
                    distributionProbeOf=replay?.Kind=="SqlMembershipDistributionProbe"?replay.SourceRunId:(Guid?)null,
                    benchmarkModuleVersionId=typeof(IntegerMembershipTests).Module.ModuleVersionId,
                    runtime=Environment.Version.ToString(),osVersion=Environment.OSVersion.VersionString,
                    processorIdentifier=Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
                    pageBytes=4096,segmentBytes=1<<16,storeMemoryBytes,trainingComparisonId=profile?.ComparisonId,profileFile=Path.GetFileName(savedPath),
                    automaticEntry=profile is null?null:"SqlQueryEngine.Prepare",timingBoundary="PreparedExecuteToAllRows",
                    expectedRows=expected.Length,memoryLimitBytes=1<<20,maximumQueryWorkers=1},json));
                foreach(var route in routes){Trial(route,-1);}
                if(output is null){continue;}
                for(var i=0;i<6;i++){
                    // 3方式が各位置を2回ずつ占める。検証時は通常述語を交互に組の先頭・末尾で測る。
                    var compared=profile is null?Routes:new[]{Route.Automatic,Route.Linear,Route.Hash};
                    if(profile is not null&&i%2==0){Trial(Route.SqlPredicate,i);}
                    for(var j=0;j<3;j++){Trial(compared[(i/2+(i%2==0?j:3-j))%3],i);}
                    if(profile is not null&&i%2!=0){Trial(Route.SqlPredicate,i);}
                }
                if(replay is null&&seed==123){
                    double Median(Route route){var times=measured[route];times.Sort();return (times[2]+times[3])/2;}
                    var calibrated=new IntegerMembershipProfile(comparisonId,codeVersion,Environment.Version.ToString(),Environment.OSVersion.VersionString,
                        Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),IntegerMembershipProfile.ReadAffinity(),outerRows,rightCount,
                        1<<20,1,Median(Route.Linear),Median(Route.Hash)){PageBytes=4096,SegmentBytes=1<<16,StoreMemoryBytes=storeMemoryBytes};
                    var path=Path.Combine(Path.GetDirectoryName(log!)!,$"IntegerMembership-{runId:N}-{outerRows}x{rightCount}.json");
                    using(var saved=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                        calibrated.Write(saved);
                    }
                    profilePaths.Add((outerRows,rightCount),path);
                }
                void Trial(Route route,int iteration){
                    var trialId=Guid.NewGuid();
                    var budget=new ResourceBudget(1<<20,0);
                    var options=new ExecutionOptions{ParentBudget=budget,MaximumQueryWorkers=1};
                    process.Refresh();
                    var cpu=process.TotalProcessorTime;
                    var startBytes=GC.GetAllocatedBytesForCurrentThread();
                    var start=Stopwatch.GetTimestamp();
                    var rows=plans[route].Execute(options:options).Rows.ToArray();
                    var elapsed=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var allocated=GC.GetAllocatedBytesForCurrentThread()-startBytes;
                    process.Refresh();
                    var cpuMs=(process.TotalProcessorTime-cpu).TotalMilliseconds;
                    var actual=Assert.Single(observed);observed.Clear();
                    if(route==Route.Automatic){
                        Assert.Equal("MeasuredFixedMedian",actual.Reason);
                        Assert.Equal((long?)outerRows,actual.KnownOuterRows);
                        Assert.Equal(profile!.ComparisonId,actual.CalibrationId);
                        Assert.Equal(profile.HashMilliseconds<profile.LinearMilliseconds?Route.Hash:Route.Linear,actual.Selected);
                        Assert.Equal(actual.Selected,actual.Executed);
                    }else{Assert.Equal(route,actual.Executed);}
                    if(iteration>=0&&measured.TryGetValue(route,out var times)){times.Add(elapsed);}
                    VerifyRows(rows);
                    Assert.Equal(0,budget.MemoryBytes);
                    output?.WriteLine(JsonSerializer.Serialize(new{recordType="trial",schemaVersion=1,candidateId="11",strategy="IntegerMembership",runId,codeVersion,
                        comparisonId,trialId,seed,outerRows=values.Length,innerRows=keys.Length,
                        iteration,route,actual,elapsedMilliseconds=elapsed,allocatedBytes=allocated,processCpuMilliseconds=cpuMs,
                        peakBudgetBytes=budget.PeakMemoryBytes,processLifetimePeakWorkingSetBytes=process.PeakWorkingSet64,outputRows=rows.Length},json));
                }
                void VerifyRows(object?[][] rows)=>Assert.Equal(expected,rows.Select(row=>(Assert.IsType<int>(row[0]),
                    Assert.IsType<string>(row[1]),Assert.IsType<int>(row[2]))).OrderBy(row=>row.Item1).ToArray());
            }
        }
    }
}
