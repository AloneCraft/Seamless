using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Seamless.Database;

using DatabaseObjectKind=Seamless.Database.System.DatabaseObjectKind;
namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    internal static JsonElement? ReadNamedOptimizationTrace(Definition definition,string objectId,CompiledSource artifact){
        if(definition.Kind!=DefinitionKind.Database||artifact.AssemblyBytes.Length==0){return null;}
        var context=new ManagedLoadContext(imported:artifact.ImportedBuild);
        try{
            using var image=new MemoryStream(artifact.AssemblyBytes,false);
            var entry=context.LoadFromStream(image).GetType(definition.EntryType,true)!;
            var catalog=entry.GetMethod("__ProjectedQueryCatalog",BindingFlags.Static|BindingFlags.NonPublic);
            if(catalog?.Invoke(null,null) is not IReadOnlyList<DatabaseQuery> queries||
                queries.SingleOrDefault(query=>query.Name==objectId)?.BindProjectedStages?.Method is not {} bind||
                !bind.Name.StartsWith("ProjectedStages",StringComparison.Ordinal)){return null;}
            // この生成フックは文字列を設定するだけで、読取スコープやクエリ引数を必要としない。
            var capture=bind.DeclaringType?.GetMethod("Capture"+bind.Name["Projected".Length..],
                BindingFlags.Static|BindingFlags.NonPublic,null,[typeof(string).MakeByRefType()],null);
            if(capture is null){return null;}
            object?[] arguments=[null];
            capture.Invoke(null,arguments);
            if(arguments[0] is not string json||Encoding.UTF8.GetByteCount(json)>MaximumRowResponseBytes/4){return null;}
            using var document=JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }finally{context.Unload();}
    }

    internal async Task<ObjectExecutionResult> ExecuteObjectAsync(ObjectExecutionRequest request,string admittedId,CancellationToken cancellation,Action? authorize=null,Action<bool>? authorizeSql=null){
        using var queryActivity=this.store.前景クエリの活動状態.前景クエリを始める();
        if(string.IsNullOrWhiteSpace(request.Database)||string.IsNullOrWhiteSpace(request.ObjectId)||request.Arguments is null||request.Limit is <1 or >MaximumRowBatch){
            throw new ManagementException("InvalidRequest","DB、問い合わせ、引数、1〜1000行の表示上限を指定してください。");
        }
        if(request.MeasurementMode is not (ObjectExecutionMeasurementMode.None or ObjectExecutionMeasurementMode.Summary or ObjectExecutionMeasurementMode.Profiled)){
            throw new ManagementException("InvalidRequest","対応する計測モードを指定してください。");
        }
        if(request.Calibrate&&(request.ExpectedVersion is not >0||request.ExpectedArtifactHash is not {Length:64}||request.Arguments.Length!=0||
            request.JoinBenchmark is not null||request.SqlText is not null||request.MeasurementMode!=ObjectExecutionMeasurementMode.None||
            request.OptimizationStages is not null||request.TraceOptions is not null||request.ResourceHeatOptions is not null)){
            throw new ManagementException("InvalidRequest","校正する公開クエリと公開版・成果物を指定してください。");
        }
        if((request.CaptureStageReplay||request.MeasureStages||request.IncludeOptimizationCode)&&request.OptimizationStages is null){
            throw new ManagementException("InvalidRequest","段階別の詳細記録またはコード取得には実行する段階を指定してください。");
        }
        if(request.JoinBenchmark is {} benchmark&&(request.ExpectedVersion is not >0||request.ExpectedArtifactHash is not {Length:64}
            ||benchmark.PlanKey is not {Length:64}||!benchmark.PlanKey.All(Uri.IsHexDigit)||string.IsNullOrWhiteSpace(benchmark.NodeId)
            ||benchmark.NodeId.Length>32||request.Arguments.Length!=0||request.OptimizationStages is not null
            ||request.MeasurementMode!=ObjectExecutionMeasurementMode.None||request.TraceOptions is not null||request.ResourceHeatOptions is not null
            ||benchmark.ReadSaved&&benchmark.ChangePin is not null)){
            throw new ManagementException("InvalidRequest","結合方式の比較には公開版、成果物、演算ノードを指定してください。計測と再生の設定は不要です。");
        }
        var detailed=request.CaptureStageReplay&&request.IncludeOptimizationCode;
        ValidateWhereSample(request.WhereSample,request.OptimizationStages,detailed);
        ValidateJoinSample(request.JoinSample,request.WhereSample,request.OptimizationStages,detailed);
        ValidateOperatorSample(request.OperatorSample,request.WhereSample is not null||request.JoinSample is not null,request.OptimizationStages,detailed);
        if(request.OptimizationStages is {} stages&&(stages.Length is <1 or >4||stages.Distinct().Count()!=stages.Length
            ||stages.Any(stage=>!Enum.IsDefined(stage))||request.MeasurementMode!=ObjectExecutionMeasurementMode.None
            ||request.TraceOptions is not null||request.ResourceHeatOptions is not null)){
            throw new ManagementException("InvalidRequest","段階別比較には重複のない実行段階と通常の実行設定を指定してください。");
        }
        request.TraceOptions?.Validate();
        request.ResourceHeatOptions?.Validate();
        var responseBytes=MaximumRowResponseBytes;
        if(request.ResourceHeatOptions is not null){responseBytes-=QueryResourceCapture.MaximumResponseBytes;}
        if(request.MeasurementMode==ObjectExecutionMeasurementMode.Profiled){responseBytes-=ObjectExecutionProfiling.MaximumResponseBytes;}
        if(request.Arguments.Sum(value=>(long)Encoding.UTF8.GetByteCount(value.GetRawText()))>MaximumRowResponseBytes){
            throw new ManagementException("Limit","引数が要求上限を超えています。");
        }
        ObjectExecutionMeasurement? measurement=null;
        QueryTraceRecording? recording=null;
        QueryTraceCapture? trace=null;
        IDisposable? sampling=null;
        QueryResourceCapture? resources=null;
        ResourceHeatTrace? resourceHeat=null;
        Seamless.Execution.QueryProfiler? profiler=null;
        ObjectExecutionProfile? profile=null;
        var gate=this.Gate("db:"+admittedId);
        var acquired=false;
        DefinitionVersion? observedVersion=null;
        QueryExecutionObservation? observation=null;
        ObjectExecutionResult? response=null;
        Exception? failure=null;
        try{
            if(request.TraceOptions is{} traceOptions){
                var recorder=this.TraceRecorder??throw new ManagementException("Unsupported","トレース記録を利用できません。");
                recording=recorder.Prepare(traceOptions,cancellation);
            }
            if(request.MeasurementMode!=ObjectExecutionMeasurementMode.None||recording is not null||request.ResourceHeatOptions is not null){measurement=new(request.MeasurementMode==ObjectExecutionMeasurementMode.Profiled);}
            if(request.MeasurementMode==ObjectExecutionMeasurementMode.Profiled){profiler=Seamless.Execution.QueryProfiler.Begin(this.store.ResourceBudget,measurement!.ExecutionId,ObjectExecutionProfiling.MaximumRegions);}
            if(request.ResourceHeatOptions is{} resourceOptions){resources=new(resourceOptions,this.store.ResourceBudget,cancellation);}
            if(recording is not null){
                var recorder=this.TraceRecorder!;
                trace=new(measurement!.ExecutionId,admittedId,request.ObjectId,request.TraceOptions!,measurement.StartedAtUtc,measurement.StartedTimestamp,
                    recording.Record,recorder.ReportLateSamples,recorder.RecordObservationFailure,cancellation);
            }
            trace?.Started();
            if(trace is not null&&request.TraceOptions!.RecordMode==QueryTraceRecordMode.TimeSampled){sampling=this.TraceSampler?.Register(trace);}
            measurement?.WaitingForGate();await gate.WaitAsync(cancellation).ConfigureAwait(false);acquired=true;measurement?.EnteredGate();
            authorize?.Invoke();
            trace?.EnteredGate();
            var version=this.RowEditingVersion(request.Database,request.ExpectedVersion,admittedId);observedVersion=version;
            if(request.ExpectedArtifactHash is {} expectedHash&&!string.Equals(version.ArtifactHash,expectedHash,StringComparison.Ordinal)){
                throw new ManagementException("SchemaMismatch","問い合わせの成果物が変更されました。開き直してください。");
            }
            trace?.Bound(version.Version,version.ArtifactHash);
            var instance=this.Open(version);
            var database=instance.Database;
            if(request.SqlText is{} sql){
                return this.SQLを実行する(request,sql,version,database,authorizeSql??throw new InvalidOperationException("SQL authorization is required."),cancellation);
            }
            // 公開成果物の実行目録で対象IDを解決し、登録済みデリゲートで実行する。
            var query=database.Queries.SingleOrDefault(item=>item.Name==request.ObjectId)
                ??throw new ManagementException("NotFound","公開された問い合わせがありません: "+request.ObjectId);
            if(request.Calibrate){
                if(!DatabaseJoinBenchmark.引数なしの結果を比較できるか(query)){
                    throw new ManagementException("Unsupported","この公開クエリでは全行を使った校正を利用できません。");
                }
                var candidates=query.GetCalibrationSites is not null?null:
                    公開校正対象.校正できる結合を探す(version,query.Name,instance.Compiled.Result.Plans)
                        .Select(site=>(site.OperatorId!.Value,site.Site)).ToArray();
                var calibrationStarted=DateTimeOffset.UtcNow;
                var calibrated=database.公開ビューを校正する(query,cancellation,candidates);
                this.手動の公開校正を保存する(version,query,database,instance.Compiled.Result.Plans,calibrated,calibrationStarted);
                return new(version.Version,false,ManagementJson.Element(calibrated),[],[],false);
            }
            if(request.JoinBenchmark is {} selected){
                var compared=this.ExecuteJoinBenchmark(query,database,version,instance.Compiled.Result.Plans,selected,authorize,cancellation);
                return new(version.Version,false,null,[],[],false){JoinBenchmark=compared.Benchmark,JoinPin=compared.Pin};
            }
            if(measurement is not null&&NativeCatalog.Read(database.GetType(),null)
                .SingleOrDefault(item=>item.Details.Object.Id==query.Name)?.QueryMethod is{} queryMethod){
                measurement.BindInvocation(queryMethod,request.Arguments,extensionReceiver:true);
            }
            if(query.Parameters.Count!=request.Arguments.Length){throw new ManagementException("InvalidRequest","引数の数が一致しません。");}
            if(request.OptimizationStages is {} requested){
                using var session=query.OpenStageSession?.Invoke(database,cancellation);
                var comparison=this.CompareNamedOptimizationStages(query,session,request,version.Version,version.ArtifactHash,
                    instance.Compiled.Result.Plans,requested,authorize??(()=>{}),cancellation);
                return new(version.Version,false,null,[],[],false){OptimizationComparison=comparison};
            }
            var arguments=query.Parameters.Select((parameter,index)=>RuntimeValueJson.ReadArgument(parameter.Name,request.Arguments[index],parameter.Type)).ToArray();
            cancellation.ThrowIfCancellationRequested();
            measurement?.Invoking();
            trace?.Invoking();
            using var invocation=query.Execute(database,arguments);
            var result=invocation.Value;
            if(query.Kind is DatabaseObjectKind.ScalarFunction or DatabaseObjectKind.Property){
                var output=result;measurement?.ObservedOutput();trace?.Output();
                var value=RuntimeValueJson.Serialize(output);
                if(Encoding.UTF8.GetByteCount(value.GetRawText())>responseBytes){throw new ManagementException("Limit","戻り値が応答上限を超えています。");}
                var columns=query.Kind==DatabaseObjectKind.Property&&output is not null?RuntimeValueJson.Columns(output.GetType()):[];
                response=columns.Length==0?new(version.Version,false,value,[],[],false):new(version.Version,true,null,[value],columns,false);
            }else{
                if(result is not IEnumerable sequence){throw new ManagementException("Validation","問い合わせの戻り値を列挙できません。");}
                var rows=new List<JsonElement>();var bytes=0;var more=false;
                var enumerator=global::Seamless.Database.SqlServer.Functions.SqlProjection.ReadSqlRows(sequence).GetEnumerator();
                try{
                    while(enumerator.MoveNext()){
                        cancellation.ThrowIfCancellationRequested();measurement?.ObservedOutput();trace?.Output();
                        if(rows.Count==request.Limit){more=true;break;}
                        var row=RuntimeValueJson.Serialize(enumerator.Current);
                        var size=Encoding.UTF8.GetByteCount(row.GetRawText())+256;
                        if(size>responseBytes-bytes){
                            if(rows.Count==0){throw new ManagementException("Limit","1行の表示データが応答上限を超えています。");}
                            more=true;break;
                        }
                        rows.Add(row);bytes+=size;
                    }
                }finally{(enumerator as IDisposable)?.Dispose();}
                var rowType=query.ResultType;
                response=new(version.Version,true,null,rows.ToArray(),RuntimeValueJson.Columns(rowType),more);
            }
            authorize?.Invoke();
        }catch(TargetInvocationException exception) when(exception.InnerException is not null){
            failure=exception.InnerException;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();throw;
        }catch(Exception exception){failure=exception;throw;}
        finally{
            try{
                try{
                    if(profiler is not null&&observedVersion is not null){
                        if(failure is null){profile=ObjectExecutionProfiling.Complete(profiler,measurement!,admittedId,request.ObjectId,observedVersion);}
                        else{ObjectExecutionProfiling.CaptureReplay(profiler,measurement!);}
                    }
                }catch(Exception error){
                    if(failure is null){failure=error;throw;}
                    Interlocked.Increment(ref this.executionObservationFailures);
                }
                finally{profiler?.Dispose();}
            }finally{
                trace?.StopSampling();
                if(acquired){gate.Release();}
                try{if(resources is not null&&measurement is not null){resourceHeat=this.PublishResourceHeat(resources.Complete(measurement,admittedId,request.ObjectId,observedVersion));}}
                finally{resources?.Dispose();}
                if(measurement is not null){
                    observation=measurement.Complete(request,admittedId,observedVersion,response,failure);
                    trace?.End(observation,this.TraceRecorder!.StoppingToken);
                    try{this.ExecutionObserved?.Invoke(observation);}catch(Exception){Interlocked.Increment(ref this.executionObservationFailures);}
                }
                sampling?.Dispose();recording?.Dispose();
            }
        }
        if(observation is not null&&request.MeasurementMode!=ObjectExecutionMeasurementMode.None){response=response! with{Statistics=ObjectExecutionMeasurement.Statistics(observation)};}
        if(trace is not null){response=response! with{TraceExecutionId=measurement!.ExecutionId};}
        if(resourceHeat is not null){response=response! with{ResourceHeat=resourceHeat};}
        if(profile is not null){response=response! with{Profile=profile};}
        return response!;
    }

    private (JoinBenchmarkRecord? Benchmark,JoinRoutePin? Pin) ExecuteJoinBenchmark(DatabaseQuery query,DatabaseContainer database,DefinitionVersion version,
        ExecutionPlanDocument[] plans,JoinBenchmarkSelection selection,Action? authorize,CancellationToken cancellation){
        var selected=DatabaseDesigner.SelectQueryPlans(version.Definition,query.Name,plans);
        var target=公開校正対象.結合を見つける(version,query.Name,plans,selected.Plans)
            .SingleOrDefault(item=>item.PlanKey==selection.PlanKey&&item.NodeId==selection.NodeId);
        if(query.Kind!=global::Seamless.Database.System.DatabaseObjectKind.View||target is null){
            throw new ManagementException("Unsupported","この公開ビューで比較できる結合ノードを特定できません。");
        }
        var site=target.Site;
        var dedicated=selection.DevelopmentComparison&&target.費用校正を使用できるか;
        var key=target.比較の保存キーを取得する();
        if(dedicated){key+=":dedicated";}
        var pins=this.ReadJoinPins(version);
        var pin=pins.SingleOrDefault(item=>item.Site==site);
        if(selection.ReadSaved||selection.ChangePin is not null){
            var id=this.store.Read<Guid?>("join-benchmark-latest",key);
            var saved=id is {} run?this.store.Read<JoinBenchmarkRecord>("join-benchmark",run.ToString("N")):null;
            if(id is not null&&saved is null){throw new InvalidDataException("保存した結合方式の比較が見つかりません。");}
            if(saved?.OperatorId is{} savedOperatorId&&savedOperatorId!=target.OperatorId){
                throw new InvalidDataException("保存した結合方式の比較が現在の演算IDと一致しません。");
            }
            authorize?.Invoke();
            if(selection.ChangePin is {} change){
                if(!target.SupportsSnapshotPinning){
                    throw new ManagementException("Unsupported","この成果物は通常実行の方式固定に対応していません。");
                }
                pin=this.ChangeJoinPin(version,query.Name,selection,site,pins,pin,saved,database,change,authorize,cancellation);
            }
            return (saved,pin);
        }
        var started=DateTimeOffset.UtcNow;
        DatabaseJoinBenchmarkResult result;
        try{
            if(dedicated&&target.整数の予約付きハッシュを使えるか){
                result=DatabaseJoinBenchmark.整数の予約付きハッシュを比較する(query,database,site,Encode,target.常駐モデルを使えるか,cancellation);
            }else if(dedicated&&target.常駐モデルを使えるか){
                result=DatabaseJoinBenchmark.常駐結合モデルを比較する(query,database,site,Encode,cancellation);
            }else if(dedicated&&target.予約付きハッシュを使えるか){
                result=DatabaseJoinBenchmark.予約付きハッシュを比較する(query,database,site,Encode,cancellation);
            }else{
                result=dedicated?DatabaseJoinBenchmark.専用校正を比較する(query,database,site,Encode,cancellation)
                    :DatabaseJoinBenchmark.Run(query,database,site,Encode,cancellation);
            }
        }catch(InvalidDataException){
            throw new ManagementException("ResultMismatch","方式によって結果の値、出現回数、または順序が変わりました。");
        }catch(InvalidOperationException error){
            throw new ManagementException("Unavailable",error.Message);
        }catch(NotSupportedException error){
            throw new ManagementException("Unsupported",error.Message);
        }
        cancellation.ThrowIfCancellationRequested();
        if(result.Trials.Any(trial=>trial.OperatorId!=target.OperatorId)
            ||result.専用校正の計測結果?.Trials.Any(trial=>trial.OperatorId!=target.OperatorId)==true
            ||result.ストレージの観測記録?.Any(trial=>trial.演算ID!=target.OperatorId)==true
            ||result.探索段階の観測記録?.Any(trial=>trial.OperatorId!=target.OperatorId)==true){
            throw new ManagementException("Unavailable","比較試行で使われた結合の演算IDが公開計画と一致しません。");
        }
        JoinBenchmarkCalibration? calibration=null;
        if(result.専用校正の計測結果 is{} training){
            var profile=training.Profile;
            global::Seamless.Execution.OptimizationDecisionValue[] values=[];
            string? selectedRoute=null;
            if(profile is not null){
                selectedRoute=profile.PrimaryKeyMilliseconds<profile.HashMilliseconds?"PrimaryKey":"Hash";
                values=[
                    new("Hash",profile.HashMilliseconds,"ms","FixedMeasuredMedian"),
                    new("PrimaryKey",profile.PrimaryKeyMilliseconds,"ms","FixedMeasuredMedian"),
                    new("OuterRows",profile.Input.OuterRows,"rows","SameReadSnapshot"),
                    new("InnerRows",profile.Input.InnerRows,"rows","SameReadSnapshot"),
                    new("LogicalProcessors",profile.Input.LogicalProcessors,"workers","ExecutionEnvironment"),
                    new("MemoryLimit",profile.Input.MemoryLimitBytes,"bytes","ExecutionBudget")
                ];
            }
            calibration=new(training.ElapsedMilliseconds,training.Trials.Select(Trial).ToArray(),profile?.ComparisonId,selectedRoute,training.UnavailableReason,values);
        }
        var record=new JoinBenchmarkRecord(Guid.NewGuid(),version.Definition.Id,query.Name,version.Version,version.ArtifactHash,
            selection.PlanKey,selection.NodeId,site,started,new(result.Rows,result.Trials.Select(Trial).ToArray()){
                DedicatedCalibration=calibration,
                ResidentKernel=result.常駐結合の基礎計測結果,
                LookupStageObservations=result.探索段階の観測記録,
                StorageObservations=result.ストレージの観測記録?.Select(item=>new JoinBenchmarkStorageObservation(item.実行ID,
                    item.比較方式.ToString(),item.実経路.ToString(),item.演算ID,item.読取の観測結果)).ToArray()
            }){
            OperatorId=target.OperatorId
        };
        this.store.Write(()=>{
            authorize?.Invoke();
            this.store.Put("join-benchmark",record.Id.ToString("N"),record);
            this.store.Put("join-benchmark-latest",key,record.Id);
        });
        return (record,pin);

        static ReadOnlyMemory<byte> Encode(object? row)=>Encoding.UTF8.GetBytes(RuntimeValueJson.Serialize(row).GetRawText());
        static JoinBenchmarkTrial Trial(DatabaseJoinBenchmarkTrial trial)=>new(trial.ExecutionId,trial.Mode.ToString(),
            trial.Route.ToString(),trial.Iteration,trial.Milliseconds,trial.ThreadAllocatedBytes){
                OperatorId=trial.OperatorId,ReservedMemoryBytes=trial.ReservedMemoryBytes,ResidentDecision=trial.ResidentDecision
            };
    }

    private QueryOptimizationComparison CompareNamedOptimizationStages(DatabaseQuery query,DatabaseQueryStageSession? session,
        ObjectExecutionRequest request,long version,string artifactHash,ExecutionPlanDocument[] plans,
        QueryOptimizationStage[] stages,Action authorize,CancellationToken cancellation){
        JsonElement? trace=null;
        if(request.IncludeOptimizationCode&&session?.OptimizationTraceJson is {} json&&Encoding.UTF8.GetByteCount(json)<=MaximumRowResponseBytes/4){
            using var document=JsonDocument.Parse(json);
            trace=document.RootElement.Clone();
        }
        var scalar=query.Kind==global::Seamless.Database.System.DatabaseObjectKind.ScalarFunction
            ||query.Kind==global::Seamless.Database.System.DatabaseObjectKind.Property;
        var comparison=ExecuteOptimizationStages(stages,authorize,cancellation,(request.CaptureStageReplay,request.MeasureStages),Resolve,
            (value,bytes,observed)=>ReadAdHocValue(version,value,cancellation,scalar,bytes,request.Limit,query.ResultType,observed),
            ProfileForStage,
            request.WhereSample,request.IncludeOptimizationCode?StageReplayCapture.JoinSourceKey(artifactHash,request.ObjectId):null,
            request.JoinSample,request.IncludeOptimizationCode?plans:null,request.OperatorSample);
        var replay=comparison.Executions.FirstOrDefault(item=>item.Stage==QueryOptimizationStage.Final)?.Replay;
        var planKey=replay is not null&&trace is {} stageTrace?OptimizationTraceReader.FinalPlanKey(stageTrace,plans):null;
        var measuredPlan=planKey is not null&&(replay?.WhereRegions?.Any(region=>region.PlanKey==planKey)==true
            ||replay?.OperatorRegions?.Any(region=>region.Flows.Any(flow=>flow.PlanKey==planKey))==true
            ||replay?.Scans.Any(scan=>scan.Receiver?.PlanKey==planKey)==true);
        return comparison with{ArtifactHash=artifactHash,Trace=trace,FinalPlanKey=measuredPlan?planKey:null};

        (global::Seamless.Execution.ResourceBudget Budget,ExecutionPlanDocument[] Plans)? ProfileForStage(QueryOptimizationStage stage){
            if(!(request.MeasureStages||request.CaptureStageReplay)||!request.IncludeOptimizationCode){return null;}
            if(stage==QueryOptimizationStage.Final){return this.StageProfile(true,plans);}
            return trace is {} history&&OptimizationTraceReader.StageProfile(history,stage) is {} plan
                ?(this.store.ResourceBudget,[plan]):null;
        }

        Func<object?>? Resolve(QueryOptimizationStage stage,StageEntry entry){
            if(session is null){return null;}
            if(entry==StageEntry.Measured){
                var measured=stage switch{
                    QueryOptimizationStage.Original=>session.MeasureOriginal,
                    QueryOptimizationStage.AfterLogicalOptimization=>session.MeasureLogical,
                    QueryOptimizationStage.AfterPipelineOptimization=>session.MeasurePipeline,
                    QueryOptimizationStage.Final when request.IncludeOptimizationCode=>session.MeasureFinal,
                    _=>null
                };
                return measured is null?null:()=>measured(Arguments());
            }
            return stage switch{
            QueryOptimizationStage.Original=>()=>session.ExecuteOriginal(Arguments()),
            QueryOptimizationStage.AfterLogicalOptimization=>session.ExecuteLogicalWithArguments is {} logical?()=>logical(Arguments()):session.ExecuteLogical,
            QueryOptimizationStage.AfterPipelineOptimization=>session.ExecutePipelineWithArguments is {} pipeline?()=>pipeline(Arguments()):session.ExecutePipeline,
            QueryOptimizationStage.Final=>()=>session.ExecuteFinal(Arguments()),
            _=>null
            };
        }
        object?[] Arguments()=>query.Parameters.Select((parameter,index)=>RuntimeValueJson.ReadArgument(parameter.Name,request.Arguments[index],parameter.Type)).ToArray();
    }
}
