namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    public QueryPlanResult QueryPlans(UserAccount user,QueryPlanRequest request){
        if(string.IsNullOrWhiteSpace(request.DefinitionId)||string.IsNullOrWhiteSpace(request.ObjectId)){
            throw new ManagementException("InvalidRequest","DB定義と問い合わせを指定してください。");
        }
        if(request.ValidatedSnapshot is{} snapshot){
            return this.SnapshotQueryPlans(user,request,snapshot);
        }
        DefinitionVersion version;
        if(request.HistoricalVersion is{} historical){
            if(historical<1||request.DraftRevision is not null||request.BundleHash is not null){throw new ManagementException("InvalidRequest","過去の公開版と下書きは同時に指定できません。");}
            version=this.Version(user,request.DefinitionId,historical);
        }else{version=this.GetDefinition(user,request.DefinitionId);}
        if(request.ExpectedVersion is{} expected&&version.Version!=expected){throw new ManagementException("SchemaMismatch","公開版が変わりました。対象を開き直してください。");}
        var definition=version.Definition;
        if(request.DraftRevision is{} revision){
            var draft=this.GetDraft(user,request.DefinitionId);
            if(draft.Revision!=revision){throw new ManagementException("Conflict","下書きが変わりました。保存状態を確認してください。");}
            definition=draft.Definition;
            var key=new DraftKey(request.DefinitionId,revision){BundleHash=request.BundleHash};
            if(!request.IncludeOptimizationTrace){return Result(this.Build(user,key));}
            using var use=this.SourceBuilds.Use();
            Require(user,this.store.CurrentDatabase(definition),ManagementPermission.Validate);
            using var artifact=this.ReadDraftBuild(user,draft,key);
            return Result(artifact.Result,artifact);
        }
        if(!request.IncludeOptimizationTrace){return Result(this.runtime.PublishedPlans(version));}
        using var published=this.runtime.ReadArtifact(version);
        return Result(published.Result,published);

        QueryPlanResult Result(BuildResult build,CompiledSource? artifact=null)=>new(definition.Id,version.Version,build.ArtifactHash,
            build.SourceHash,request.DraftRevision is not null,SelectQueryPlan(definition,request,build),request.DraftRevision){
            HistoricalSource=request.HistoricalVersion is not null?definition.Source:null,
            OptimizationTrace=artifact is null?null:NativeRuntime.ReadNamedOptimizationTrace(definition,request.ObjectId,artifact)
        };
    }

    private QueryPlanResult SnapshotQueryPlans(UserAccount user,QueryPlanRequest request,DraftKey key){
        if(key.Id!=request.DefinitionId||key.Snapshot is null||key.BundleHash is null||request.HistoricalVersion is not null||
            request.DraftRevision is null||request.ExpectedVersion is null||request.BundleHash!=key.BundleHash){
            throw new ManagementException("InvalidRequest","検証済みの下書きと対象の版を指定してください。");
        }
        var (definition,validated)=this.CapturePlanSnapshot(user,key,request.DraftRevision.Value,request.ExpectedVersion.Value);
        using var owned=validated;
        var selection=SelectQueryPlan(definition,request,validated.Result);
        return new(definition.Id,request.ExpectedVersion.Value,validated.Result.ArtifactHash,validated.Result.SourceHash,true,selection,request.DraftRevision.Value){
            SnapshotSource=definition.Source,
            OptimizationTrace=request.IncludeOptimizationTrace?NativeRuntime.ReadNamedOptimizationTrace(definition,request.ObjectId,validated):null
        };
    }

    private (Definition Definition,CompiledSource Artifact) CapturePlanSnapshot(UserAccount user,DraftKey key,long? revision,long baseVersion){
        var input=key.Snapshot!;
        using var use=this.SourceBuilds.Use();
        Draft draft;
        Definition definition;
        CapturedSourceBuild captured;
        lock(this.store.Gate){
            DefinitionVersion? active;
            (draft,active,_)=this.ReadDraftSnapshot(user,key.Id,key.Revision,input);
            var subject=new SnapshotConfirmationKey(DraftSubject(user.Name,key.Id),input.SnapshotId);
            if(!this.store.SnapshotConfirmations.TryGetValue(subject,out var confirmed)||confirmed.Token is null||
                confirmed.InputHash!=SnapshotHash(input)||confirmed.Revision!=draft.Revision||revision.HasValue&&confirmed.Revision!=revision.Value||
                confirmed.BaseVersion!=draft.BaseVersion||confirmed.BaseVersion!=(active?.Version??0)||confirmed.BaseVersion!=baseVersion||
                confirmed.BundleHash!=key.BundleHash||draft.DatabaseChange is{Delete:true}){
                throw new ManagementException("Conflict","最新の下書きの検証結果がありません。");
            }
            var imported=confirmed.Build is null?this.FindImportedSourceBuild(user,draft)?.Build:null;
            var build=confirmed.Build?.Build??imported;
            definition=imported is not null?draft.Definition:this.DatabasePublicationCandidate(draft);
            if(build is null||build.BundleHash!=key.BundleHash||build.DefinitionHash!=definition.Hash()||build.SourceHash!=definition.Source.Hash()){
                throw new ManagementException("Conflict","最新の下書きの検証結果がありません。");
            }
            captured=this.SourceBuilds.Read(build);
        }
        return(definition,NativeRuntime.FromImported(captured));
    }

    private static QueryPlanSelection SelectQueryPlan(Definition definition,QueryPlanRequest request,BuildResult build){
        var selection=DatabaseDesigner.SelectQueryPlans(definition,request.ObjectId,build.Plans);
        if(selection.Plans.Length==0){
            try{
                var compilation=new RuntimeCompiler().CompileSchemaForEditing(definition.Source);
                if(DatabaseDesigner.ReadUnexpandedQueryPlan(definition,request.ObjectId,compilation) is{} sourcePlan){
                    selection=selection with{UnavailableReason=null,UnexpandedSourcePlan=sourcePlan};
                }
            }catch(ManagementException){/* 公開成果物の参照を編集解析で解決できない場合は取得済みの案内を維持する。 */}
        }
        return request.IncludeGeneratedCode?selection:
            selection with{Plans=selection.Plans.Select(plan=>plan with{GeneratedCode=null,ProfiledGeneratedCode=null}).ToArray()};
    }
}
