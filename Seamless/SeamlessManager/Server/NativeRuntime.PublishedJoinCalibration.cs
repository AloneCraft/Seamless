using System.Text;
using Seamless.Database;
using Seamless.Execution;

namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    internal Task<PublishedJoinCalibrationAttempt?> RunPublishedJoinCalibrationAsync(string definitionId,string objectId,TimeSpan limit,
        CancellationToken cancellation=default,Action<DatabaseJoinCalibrationCheckpoint,CancellationToken>? observeSteadyProgress=null)=>
        this.runtime.RunPublishedJoinCalibrationAsync(definitionId,objectId,limit,cancellation,observeSteadyProgress:observeSteadyProgress);
    internal void StartPublishedJoinCalibrationWorker()=>this.runtime.StartPublishedJoinCalibrationWorker();
}

internal sealed partial class NativeRuntime{
    private PublishedJoinCalibrationWorker? publishedJoinCalibrationWorker;
    private readonly Dictionary<string,(PublishedCalibrationReservation Reservation,PublishedCalibrationTarget[] Targets)> publishedJoinCalibrationTargets=new(StringComparer.Ordinal);

    internal void StartPublishedJoinCalibrationWorker(){
        this.publishedJoinCalibrationWorker??=new(this.store,this.DiscoverPublishedJoinCalibrationTargets,
            (target,limit,cancellation)=>this.RunPublishedJoinCalibrationAsync(target.DefinitionId,target.ObjectId,limit,cancellation,target));
    }

    private PublishedCalibrationTarget[] DiscoverPublishedJoinCalibrationTargets(string definitionId,CancellationToken cancellation)=>
        this.WithDatabaseIdentity(definitionId,cancellation,()=>{
            if(this.store.ReadPublishedCalibrationReservation(definitionId) is not{} reservation||
                this.store.Read<DefinitionVersion>("active",definitionId) is not{} version||reservation.Version!=version.Version||
                reservation.ArtifactHash!=version.ArtifactHash){return [];}
            if(this.publishedJoinCalibrationTargets.TryGetValue(definitionId,out var cached)&&cached.Reservation==reservation){return cached.Targets;}
            // 成果物の計画で候補を絞る。実データを開くのは個々の試行の中で行う。
            using var artifact=this.ReadArtifact(version);
            var plans=artifact.Result.Plans;
            var targets=FindTargets();
            this.publishedJoinCalibrationTargets[definitionId]=(reservation,targets);
            return targets;

            PublishedCalibrationTarget[] FindTargets(){
                if(!plans.Any(plan=>plan.Nodes.Any(node=>node.Properties.GetValueOrDefault("OptimizationDecision.TypedCompositeCalibration")=="ReadSnapshot"))){return [];}
                var context=new ManagedLoadContext(imported:artifact.ImportedBuild);
                try{
                    using var image=new MemoryStream(artifact.AssemblyBytes,false);
                    var entry=context.LoadFromStream(image).GetType(version.Definition.EntryType,true)!;
                    if(DatabaseTableDeclaration.ReadDirectSets(entry).Any()){return [];}
                    return NativeCatalog.Read(entry,version).Where(item=>item.Details.Object.Kind=="View").Select(item=>item.Details.Object.Id)
                        .Order(StringComparer.Ordinal).SelectMany(objectId=>PublishedCalibrationTarget.DiscoverTypedCompositeJoins(version,objectId,plans)).ToArray();
                }finally{context.Unload();}
            }
        });

    internal async Task<PublishedJoinCalibrationAttempt?> RunPublishedJoinCalibrationAsync(string definitionId,string objectId,TimeSpan limit,
        CancellationToken cancellation,PublishedCalibrationTarget? scheduled=null,Action<DatabaseJoinCalibrationCheckpoint,CancellationToken>? observeSteadyProgress=null){
        if(limit<=TimeSpan.Zero){throw new ArgumentOutOfRangeException(nameof(limit));}
        cancellation.ThrowIfCancellationRequested();
        if(this.store.ReadPublishedCalibrationReservation(definitionId) is not{} reservation){return null;}
        await using var activity=this.store.QueryActivity.TryStartCalibration();
        if(activity is null){return null;}
        using var trial=CancellationTokenSource.CreateLinkedTokenSource(activity.Token,cancellation);
        trial.CancelAfter(limit);
        var gate=this.Gate("db:"+definitionId);
        var acquired=false;
        PublishedCalibrationTarget? target=null;
        var round=1;
        PublishedJoinCalibrationBasis[] earlier=[];
        PublishedJoinCalibrationBasis[] pins=[];
        DatabaseJoinCalibrationCheckpoint? checkpoint=null;
        PublishedJoinCalibrationAttempt? interrupted=null;
        PublishedJoinCalibrationAttempt? resumedFrom=null;
        var runId=Guid.NewGuid();
        var started=DateTimeOffset.UtcNow;
        var environment=PublishedJoinCalibrationEnvironment.Capture();
        try{
            await gate.WaitAsync(trial.Token).ConfigureAwait(false);
            acquired=true;
            if(this.store.ReadPublishedCalibrationReservation(definitionId)!=reservation||
                this.store.Read<DefinitionVersion>("active",definitionId) is not{} version||version.Version!=reservation.Version||
                version.ArtifactHash!=reservation.ArtifactHash){return null;}
            this.RequireNoStoreMove(definitionId);
            var instance=this.Open(version);
            var database=instance.Database;
            if(DatabaseTableDeclaration.ReadDirectSets(database.GetType()).Any()){return null;}
            var query=database.Queries.SingleOrDefault(item=>item.Name==objectId);
            if(query is not{Kind:global::Seamless.Database.System.DatabaseObjectKind.View,OpenStageSession:not null}){return null;}
            var targets=PublishedCalibrationTarget.DiscoverTypedCompositeJoins(version,objectId,instance.Compiled.Result.Plans);
            var index=scheduled is null?0:Array.IndexOf(targets,scheduled);
            if(index<0||index>=targets.Length){return null;}
            target=targets[index];
            round=index+1;
            earlier=targets.Take(index).Select(item=>ReadBasis(database,item.Site)).ToArray();
            var prior=this.store.ReadPublishedJoinCalibrationAttempt(target);
            if(prior?.State==PublishedJoinCalibrationState.ResultMismatch){return prior;}
            using(var read=database.BeginReadSession(trial.Token)){
                if(prior is not null&&prior.Round==round&&prior.EarlierComparisons.SequenceEqual(earlier)&&
                    TryPublishVerified(database,prior,database.ReadCalibrationPosition(),environment)){return prior;}
            }
            foreach(var item in targets.Skip(index)){database.ExecutionResources.Budget.InvalidateJoinCalibration(item.Site);}
            if(database.ExecutionResources.Budget.JoinPins is{} activePins&&ReferenceEquals(activePins.PublishedAssembly,database.GetType().Assembly)){
                pins=activePins.Modes.OrderBy(pair=>pair.Key,StringComparer.Ordinal)
                    .Select(pair=>new PublishedJoinCalibrationBasis(pair.Key,null,pair.Value)).ToArray();
            }
            DatabaseJoinCalibrationCheckpoint? resume=null;
            if(this.store.ReadPublishedJoinCalibrationResume(target) is{State:PublishedJoinCalibrationState.Interrupted} previous&&
                previous.Round==round&&previous.Environment==environment&&previous.EarlierComparisons.SequenceEqual(earlier)&&
                previous.CheckpointPins.SequenceEqual(pins)){
                resumedFrom=previous;
                resume=previous.Checkpoint;
            }
            var measured=DatabaseJoinBenchmark.MeasurePublishedTypedComposite(query,database,target.Site,EncodeRow,trial.Token,resume,progress=>{
                checkpoint=progress;
                if(progress is not null){observeSteadyProgress?.Invoke(progress,trial.Token);}
            });
            trial.Token.ThrowIfCancellationRequested();
            using var verifiedRead=database.BeginReadSession(trial.Token);
            var position=database.ReadCalibrationPosition();
            var measurement=measured.DedicatedCalibration;
            var matched=measured.Verification is not null&&measurement?.Profile is not null&&position is not null&&position==measured.Position&&
                measured.Trials.All(item=>item.OperatorId==target.OperatorId)&&
                (database.CalibrationPreference?.Revision??0)==(measured.Verification.PreferenceRevision??0);
            Guid? sourceRunId=null;
            if(measured.ReusedSteadyTrials>0){sourceRunId=resumedFrom?.RunId;}
            var result=new PublishedJoinCalibrationAttempt(runId,target,matched?PublishedJoinCalibrationState.Verified:PublishedJoinCalibrationState.Deferred,
                started,measured.Position,environment,measurement,measured.Verification,matched?null:measurement?.UnavailableReason??"ReadConditionsChanged"){
                Round=round,EarlierComparisons=earlier,ReusedSteadyTrials=measured.ReusedSteadyTrials,ResumedFromRunId=sourceRunId
            };
            trial.Token.ThrowIfCancellationRequested();
            if(!this.store.SavePublishedJoinCalibrationAttempt(reservation,result)){return null;}
            if(matched){TryPublishVerified(database,result,position,environment);}
            return result;
        }catch(DatabaseJoinResultMismatchException) when(target is not null){
            var result=new PublishedJoinCalibrationAttempt(runId,target,PublishedJoinCalibrationState.ResultMismatch,started,null,
                environment,null,null,"ResultMismatch"){Round=round,EarlierComparisons=earlier};
            this.store.SavePublishedJoinCalibrationAttempt(reservation,result);
            if(this.databases.TryGetValue(definitionId,out var current)){
                current.Database.ExecutionResources.Budget.InvalidateJoinCalibration(target.Site);
            }
            return result;
        }catch(OperationCanceledException) when(trial.IsCancellationRequested){
            if(target is not null){
                var reason="TimeLimit";
                if(cancellation.IsCancellationRequested){reason="Cancelled";}
                else if(activity.Token.IsCancellationRequested){reason="ForegroundQuery";}
                var reused=0;
                Guid? sourceRunId=null;
                if(resumedFrom?.Checkpoint?.Trials is{Length:>0} older&&checkpoint?.Trials is{Length:>0} newer&&
                    older[0].ExecutionId==newer[0].ExecutionId){
                    reused=older.Length;
                    sourceRunId=resumedFrom.RunId;
                }
                interrupted=new(runId,target,PublishedJoinCalibrationState.Interrupted,started,checkpoint?.Position,environment,null,null,reason){
                    Round=round,EarlierComparisons=earlier,CheckpointPins=pins,Checkpoint=checkpoint,
                    ReusedSteadyTrials=reused,ResumedFromRunId=sourceRunId
                };
            }
            cancellation.ThrowIfCancellationRequested();
            return interrupted;
        }finally{
            if(acquired){gate.Release();}
            if(interrupted is not null){this.store.SavePublishedJoinCalibrationAttempt(reservation,interrupted);}
        }

        static ReadOnlyMemory<byte> EncodeRow(object? row)=>Encoding.UTF8.GetBytes(RuntimeValueJson.Serialize(row).GetRawText());
    }

    private void RestorePublishedJoinCalibrations(DefinitionVersion version,DatabaseContainer database){
        var attempts=this.store.ReadPublishedJoinCalibrationAttempts(version);
        if(attempts.Length==0){return;}
        var environment=PublishedJoinCalibrationEnvironment.Capture();
        using var read=database.BeginReadSession();
        var position=database.ReadCalibrationPosition();
        foreach(var attempt in attempts.OrderBy(item=>item.Round)){TryPublishVerified(database,attempt,position,environment);}
    }

    private static bool TryPublishVerified(DatabaseContainer database,PublishedJoinCalibrationAttempt attempt,
        DatabaseCalibrationPosition? position,PublishedJoinCalibrationEnvironment environment){
        if(attempt.State!=PublishedJoinCalibrationState.Verified||position is null||position!=attempt.Position||environment!=attempt.Environment||
            attempt.Verification is not{} verification||attempt.Timing?.Profile is not{TypedComposite:not null} profile||
            (database.CalibrationPreference?.Revision??0)!=(verification.PreferenceRevision??0)||
            profile.Input.LogicalProcessors!=Environment.ProcessorCount||profile.Input.MemoryLimitBytes!=database.ExecutionResources.Budget.MemoryLimitBytes||
            attempt.EarlierComparisons.Any(item=>item!=ReadBasis(database,item.Site))){return false;}
        database.ExecutionResources.Budget.PublishJoinCalibration(database.GetType().Assembly,attempt.Target.Site,profile with{
            Input=profile.Input with{StoreRevision=database.ReadStoreRevision},VerifiedPreferenceRevision=verification.PreferenceRevision??0
        });
        return true;
    }

    private static PublishedJoinCalibrationBasis ReadBasis(DatabaseContainer database,string site){
        var budget=database.ExecutionResources.Budget;
        var assembly=database.GetType().Assembly;
        var comparison=budget.JoinCalibrations is{} calibrations&&ReferenceEquals(calibrations.Assembly,assembly)
            ?calibrations.Profiles.GetValueOrDefault(site)?.ComparisonId:null;
        ImportedJoinComparisonMode? pin=null;
        if(budget.JoinPins is{} pins&&ReferenceEquals(pins.PublishedAssembly,assembly)&&pins.Modes.TryGetValue(site,out var mode)){pin=mode;}
        return new(site,comparison,pin);
    }
}
