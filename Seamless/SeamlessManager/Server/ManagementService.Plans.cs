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
        var dependency=definition.Kind==DefinitionKind.Query?this.store.DatabaseDefinition(this.store.CurrentDatabase(definition)):null;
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
            build.SourceHash,request.DraftRevision is not null,this.SelectQueryPlan(definition,request,build,dependency,version),request.DraftRevision){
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
        var selection=this.SelectQueryPlan(definition,request,validated.Result,null,null);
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

    private QueryPlanSelection SelectQueryPlan(Definition definition,QueryPlanRequest request,BuildResult build,DefinitionVersion? dependency,DefinitionVersion? published){
        var compiler=new RuntimeCompiler();
        if(dependency is not null&&published is not null){
            var verified=request.DraftRevision is null
                ?this.runtime.QueryDatabaseArtifact(published)==dependency.ArtifactHash
                :request.BundleHash is null&&this.store.DatabaseDefinition(this.store.CurrentDatabase(definition)).ArtifactHash==dependency.ArtifactHash;
            if(!verified){
                return new(request.ObjectId,[],[],"登録クエリの参照DBと同じ公開成果物を確認できないため、呼び出し先を展開できません。");
            }
            using var database=this.runtime.ReadArtifact(dependency);
            var (query,assembly)=compiler.CompileRegisteredForDisplay(definition.Source,database.AssemblyBytes);
            var plan=DatabaseDesigner.SelectQueryPlans(definition,request.ObjectId,build.Plans,query,null);
            if(plan.Plans.Length==0&&DatabaseDesigner.ReadUnexpandedQueryPlan(definition,request.ObjectId,query) is{} source){
                plan=plan with{UnavailableReason=null,UnexpandedSourcePlan=source};
            }
            var schema=compiler.CompileSchemaForEditing(dependency.Definition.Source,relationalOptimization:false);
            plan=DatabaseDesigner.ExpandQueryDisplay(dependency.Definition,definition,request.ObjectId,query,schema,assembly,database.Result.Plans,plan,
                includeFinalCode:request.IncludeGeneratedCode);
            return Limit(plan);
        }
        var rel=DatabaseDesigner.ReadRelationalSourcePlan(definition,request.ObjectId);
        var generated=definition.Kind==DefinitionKind.Database?compiler.CompileSchemaForEditing(definition.Source):null;
        var localPlans=request.IncludeGeneratedCode&&definition.Kind==DefinitionKind.Database
            ?compiler.GeneratePlanDocuments(definition.Source):[];
        var effectiveBuildPlans=MergeLocalPlans(build.Plans,localPlans);
        var selection=DatabaseDesigner.SelectQueryPlans(definition,request.ObjectId,effectiveBuildPlans,generated,rel);
        if(rel is not null){
            selection=selection with{UnexpandedSourcePlan=rel,UnavailableReason=null};
        }else if(selection.Plans.Length==0){
            try{
                var compilation=generated??compiler.CompileSchemaForEditing(definition.Source);
                if(DatabaseDesigner.ReadUnexpandedQueryPlan(definition,request.ObjectId,compilation) is{} sourcePlan){
                    selection=selection with{UnavailableReason=null,UnexpandedSourcePlan=sourcePlan};
                }
            }catch(ManagementException){/* 公開成果物の参照を編集解析で解決できない場合は取得済みの案内を維持する。 */}
        }
        if(rel is null&&generated is not null){
            var original=definition.Source.Files.Any(file=>SourceEditor.IsRelationalPath(file.Path))
                ?compiler.CompileSchemaForEditing(definition.Source,relationalOptimization:false):generated;
            selection=DatabaseDesigner.ExpandQueryDisplay(definition,definition,request.ObjectId,original,original,original.AssemblyName!,effectiveBuildPlans,selection,
                includeFinalCode:request.IncludeGeneratedCode);
        }else if(request.IncludeGeneratedCode&&generated is not null){
            selection=DatabaseDesigner.ExpandFinalQueryDisplay(selection,selection.Plans,effectiveBuildPlans);
        }
        return Limit(selection);
        static ExecutionPlanDocument[] MergeLocalPlans(ExecutionPlanDocument[] recorded,ExecutionPlanDocument[] local){
            if(local.Length==0){return recorded;}
            if(recorded.Length==0){return local;}
            var byKey=local.GroupBy(item=>item.MethodKey,StringComparer.Ordinal).ToDictionary(group=>group.Key,group=>group.First(),StringComparer.Ordinal);
            return recorded.Select(plan=>byKey.TryGetValue(plan.MethodKey,out var fresh)
                ?plan with{
                    StageCodeJson=fresh.StageCodeJson??plan.StageCodeJson,
                    GeneratedCode=fresh.GeneratedCode??plan.GeneratedCode,
                    ProfiledGeneratedCode=fresh.ProfiledGeneratedCode??plan.ProfiledGeneratedCode
                }:plan).ToArray();
        }
        QueryPlanSelection Limit(QueryPlanSelection value){
            if(request.IncludeGeneratedCode){return value;}
            value.UnexpandedSourcePlan?.Nodes.FirstOrDefault()?.Properties.Remove(DatabaseDesigner.DisplayGenerated);
            return value with{Plans=value.Plans.Select(plan=>plan with{GeneratedCode=null,ProfiledGeneratedCode=null,StageCodeJson=null}).ToArray()};
        }
    }
}
