using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Seamless.Database;

namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    internal async Task<ObjectExecutionResult> ExecuteObjectAsync(ObjectExecutionRequest request,string admittedId,CancellationToken cancellation,Action? authorize=null){
        if(string.IsNullOrWhiteSpace(request.Database)||string.IsNullOrWhiteSpace(request.ObjectId)||request.Arguments is null||request.Limit is <1 or >MaximumRowBatch){
            throw new ManagementException("InvalidRequest","DB、問い合わせ、引数、1〜1000行の表示上限を指定してください。");
        }
        if(request.MeasurementMode is not (ObjectExecutionMeasurementMode.None or ObjectExecutionMeasurementMode.Summary or ObjectExecutionMeasurementMode.Profiled)){
            throw new ManagementException("InvalidRequest","対応する計測モードを指定してください。");
        }
        if((request.CaptureStageReplay||request.IncludeOptimizationCode)&&request.OptimizationStages is null){
            throw new ManagementException("InvalidRequest","段階別の詳細記録またはコード取得には実行する段階を指定してください。");
        }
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
            var catalogItem=NativeCatalog.Read(database.GetType(),version).SingleOrDefault(item=>item.Details.Object.Id==request.ObjectId);
            var descriptor=catalogItem?.Details;
            if(descriptor is null||descriptor.Object.Kind is not ("View" or "ScalarFunction" or "TableFunction" or "Property")){
                throw new ManagementException("NotFound","公開された問い合わせがありません: "+request.ObjectId);
            }
            // ビュー・関数は IReader への拡張メンバー。DB生成器が作る入口(Queries)を名前で選び、読み込み専用の入口を開いて呼ぶ。
            var query=database.Queries.SingleOrDefault(item=>item.Name==request.ObjectId)??throw new ManagementException("NotFound","公開された問い合わせがありません: "+request.ObjectId);
            if(catalogItem?.QueryMethod is{} queryMethod){measurement?.BindInvocation(queryMethod,request.Arguments,extensionReceiver:true);}
            if(query.Parameters.Count!=request.Arguments.Length){throw new ManagementException("InvalidRequest","引数の数が一致しません。");}
            if(request.OptimizationStages is {} requested){
                using var session=query.OpenStageSession?.Invoke(database,cancellation);
                var comparison=this.CompareNamedOptimizationStages(query,session,request,version.Version,version.ArtifactHash,
                    instance.Compiled.Result.Plans,requested,authorize??(()=>{}),cancellation);
                return new(version.Version,false,null,[],[],false){OptimizationComparison=comparison};
            }
            var arguments=query.Parameters.Select((parameter,index)=>RuntimeValueJson.Deserialize(request.Arguments[index],parameter.Type)).ToArray();
            cancellation.ThrowIfCancellationRequested();
            measurement?.Invoking();
            trace?.Invoking();
            using var invocation=query.Execute(database,arguments);
            var result=invocation.Value;
            if(descriptor.Object.Kind is "ScalarFunction" or "Property"){
                var output=result;measurement?.ObservedOutput();trace?.Output();
                var value=RuntimeValueJson.Serialize(output);
                if(Encoding.UTF8.GetByteCount(value.GetRawText())>responseBytes){throw new ManagementException("Limit","戻り値が応答上限を超えています。");}
                var columns=descriptor.Object.Kind=="Property"&&output is not null?RuntimeValueJson.Columns(output.GetType()):[];
                response=columns.Length==0?new(version.Version,false,value,[],[],false):new(version.Version,true,null,[value],columns,false);
            }else{
                if(result is not IEnumerable sequence){throw new ManagementException("Validation","問い合わせの戻り値を列挙できません。");}
                var rows=new List<JsonElement>();var bytes=0;var more=false;
                var enumerator=sequence.GetEnumerator();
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
        return ExecuteOptimizationStages(stages,authorize,cancellation,request.CaptureStageReplay,Resolve,
            (value,bytes,observed)=>ReadAdHocValue(version,value,cancellation,scalar,bytes,request.Limit,query.ResultType,observed),
            stage=>stage==QueryOptimizationStage.Final?this.StageProfile(request.CaptureStageReplay&&request.IncludeOptimizationCode,plans):null)
            with{ArtifactHash=artifactHash,Trace=trace};

        Func<object?>? Resolve(QueryOptimizationStage stage){
            if(session is null){return null;}
            var measured=request.CaptureStageReplay?stage switch{
                QueryOptimizationStage.Original=>session.MeasureOriginal,
                QueryOptimizationStage.AfterLogicalOptimization=>session.MeasureLogical,
                QueryOptimizationStage.AfterPipelineOptimization=>session.MeasurePipeline,
                _=>null
            }:null;
            if(measured is not null){return ()=>measured(Arguments());}
            return stage switch{
            QueryOptimizationStage.Original=>()=>session.ExecuteOriginal(Arguments()),
            QueryOptimizationStage.AfterLogicalOptimization=>session.ExecuteLogicalWithArguments is {} logical?()=>logical(Arguments()):session.ExecuteLogical,
            QueryOptimizationStage.AfterPipelineOptimization=>session.ExecutePipelineWithArguments is {} pipeline?()=>pipeline(Arguments()):session.ExecutePipeline,
            QueryOptimizationStage.Final=>()=>session.ExecuteFinal(Arguments()),
            _=>null
            };
        }
        object?[] Arguments()=>query.Parameters.Select((parameter,index)=>RuntimeValueJson.Deserialize(request.Arguments[index],parameter.Type)).ToArray();
    }
}
