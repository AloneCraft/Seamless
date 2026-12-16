using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Seamless.Management.Server;

internal sealed record ConfirmedQueryBuild(string Id,long Version,SourceProjectBuild Build,QueryAuditMetadata? Audit);
internal sealed record ConfirmedPublicationBuild(SourceProjectBuild Build,ConfirmedQueryBuild[] Queries,bool FromImport=false){
    internal QueryAuditMetadata? Audit{get;init;}
    internal CompiledSource Open(SourceBuildArtifactStore artifacts)=>NativeRuntime.FromImported(artifacts.Read(this.Build)) with{AuditMetadata=this.Audit};
}
internal sealed record SnapshotConfirmation(string InputHash,string? Token,long Revision,long BaseVersion,ConfirmedPublicationBuild? Build,string? BundleHash);
internal readonly record struct SnapshotConfirmationKey(string Subject,Guid? SnapshotId){
    internal string RetentionKey=>this.SnapshotId is{} id?id.ToString("N")+":"+this.Subject:this.Subject;
}

public sealed partial class ManagementStore{
    internal Dictionary<SnapshotConfirmationKey,SnapshotConfirmation> SnapshotConfirmations{get;}=new();
    internal Dictionary<string,ConfirmedPublicationBuild> ConfirmedSourceBuilds{get;}=new(StringComparer.Ordinal);
    internal Dictionary<string,ImportedSourceBuild> ImportedSourceBuilds{get;}=new(StringComparer.Ordinal);
    internal object SourceBuildFileGate{get;}=new();
    internal string BuildWorkRoot{get;}
    internal bool UsesDefaultBuildWorkRoot=>this.BuildWorkRoot==Path.Combine(this.Root,"Temp");
    internal string SdkBuildWorkRoot=>Path.Combine(this.BuildWorkRoot,"sdk-drafts");
    private SourceBuildArtifactStore? sourceBuilds;
    internal SourceBuildArtifactStore SourceBuilds{get{lock(this.SourceBuildFileGate){return this.sourceBuilds??=new(this.BuildWorkRoot,this.SourceBuildFileGate);}}}

    internal static bool HasBuildWorkLink(string path)=>Path.Exists(path)||new DirectoryInfo(path).LinkTarget is not null;

    private static string ResolveBuildWorkRoot(string managementRoot){
        var path=Path.Combine(managementRoot,"Temp");
        var alias=path+".link";
        try{
            string workspace;
            if(HasBuildWorkLink(alias)){
                if(new DirectoryInfo(alias).LinkTarget is null){throw new IOException("フォルダーを指すリンクを指定してください。"+alias);}
                workspace=ManagementPlacement.DirectoryPath(alias);
            }else{
                workspace=ManagementPlacement.DirectoryPath(path,allowShortcut:true,preferShortcut:true);
            }
            if(workspace!=path&&ManagementPlacement.Overlaps(managementRoot,workspace)){
                throw new IOException("ビルド作業先には管理領域の外にある専用フォルダーを指定してください。"+workspace);
            }
            return workspace;
        }catch(IOException error){
            throw new ManagementException("Unavailable",error.Message);
        }
    }

    private void RecoverSourceBuilds(){
        this.SourceBuilds.CleanSession();
        new SourceBuildArtifactStore(this.Root,this.SourceBuildFileGate).CleanSession();
    }
}

public sealed partial class ManagementService{
    internal SourceBuildArtifactStore SourceBuilds=>this.store.SourceBuilds;
    private ChangePreview PreviewSnapshot(UserAccount user,DraftKey key,SaveDraftRequest request,CancellationToken cancellationToken){
        using var use=this.SourceBuilds.Use();
        var subject=new SnapshotConfirmationKey(DraftSubject(user.Name,key.Id),request.SnapshotId);
        var hash=SnapshotHash(request);
        Draft draft;
        DefinitionVersion? active;
        SnapshotConfirmation attempt;
        lock(this.store.Gate){
            (draft,active,_)=this.ReadDraftSnapshot(user,key.Id,key.Revision,request);
            this.ReleaseSnapshotConfirmation(subject);
            this.store.SnapshotConfirmations[subject]=attempt=new(hash,null,draft.Revision,draft.BaseVersion,null,null);
        }
        try{
            if(draft.DatabaseChange is not{Delete:true}){
                var source=draft.Definition.Source;
                var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:source.Defines??[]);
                var diagnostics=source.Files.Where(SourceEditor.IsCSharp).SelectMany(file=>CSharpSyntaxTree.ParseText(file.Text,options,file.Path).GetDiagnostics())
                    .Where(item=>item.Severity==DiagnosticSeverity.Error).Select(SourceEditor.ToDiagnostic).ToArray();
                if(diagnostics.Length>0){return new("",key.Id,draft.Revision,active?.Version??0,[],[],false,diagnostics);}
            }
            var imported=key.BundleHash is not null&&this.FindImportedSourceBuild(user,draft)?.Build.BundleHash==key.BundleHash;
            var candidate=imported?draft.Definition:this.DatabasePublicationCandidate(draft);
            ConfirmedPublicationBuild? build=null;
            var preview=this.PreviewPublication(user,draft,active,candidate,null,key.BundleHash,snapshot:value=>build=value,cancellationToken:cancellationToken);
            if(preview.CanApply){
                lock(this.store.Gate){
                    var (latest,_,_)=this.ReadDraftSnapshot(user,key.Id,key.Revision,request);
                    if(!ReferenceEquals(this.store.SnapshotConfirmations.GetValueOrDefault(subject),attempt)||
                        latest.Revision!=draft.Revision||latest.Definition.Hash()!=draft.Definition.Hash()){
                        throw new ManagementException("Conflict","検証中に下書きが変更されました。");
                    }
                    this.RequireCurrentImport(user,draft,build);
                    if(build is not null){this.SourceBuilds.Retain("snapshot",subject.RetentionKey);}
                    this.store.SnapshotConfirmations[subject]=attempt with{Token=preview.Token,Build=build,BundleHash=preview.BundleHash};
                }
            }
            return preview;
        }finally{
            lock(this.store.Gate){
                if(ReferenceEquals(this.store.SnapshotConfirmations.GetValueOrDefault(subject),attempt)){this.ReleaseSnapshotConfirmation(subject);}
            }
        }
    }

    private (Draft Draft,DefinitionVersion? Active,bool Saved) ReadDraftSnapshot(UserAccount user,string id,long expected,SaveDraftRequest request){
        var definition=request.Definition.Freeze();
        ValidateDefinition(definition);
        if(definition.Id!=id||request.ExpectedRevision!=expected||definition.Kind!=DefinitionKind.Database||this.SdkBuilder is null){
            throw new ManagementException("InvalidRequest","検証するDBの下書きが不正です。");
        }
        var actor=this.CurrentActor(user);
        Require(actor,this.store.CurrentDatabase(definition),ManagementPermission.Edit|ManagementPermission.Validate|ManagementPermission.Apply);
        var previous=this.FindDraft(actor,id,refresh:false);
        var active=this.store.Read<DefinitionVersion>("active",id);
        var draft=this.PrepareDraft(actor,request with{ExpectedPublishedVersion=request.BaseVersion},definition,previous,active);
        var saved=previous is not null&&previous.BaseVersion==draft.BaseVersion&&previous.Definition.Hash()==draft.Definition.Hash()&&
            previous.DatabaseChange==draft.DatabaseChange&&(previous.QueryRenames??[]).SequenceEqual(draft.QueryRenames??[]);
        return (saved?previous!:draft,active,saved);
    }

    private void SaveConfirmedSnapshot(UserAccount user,ApplyRequest apply,SaveDraftRequest request){
        lock(this.store.Gate){
            var subject=new SnapshotConfirmationKey(DraftSubject(user.Name,apply.Id),request.SnapshotId);
            if(!this.store.SnapshotConfirmations.TryGetValue(subject,out var confirmation)||confirmation.Token is null||confirmation.Token!=apply.PreviewToken||
                confirmation.InputHash!=SnapshotHash(request)||confirmation.Revision!=apply.DraftRevision||confirmation.BundleHash!=apply.BundleHash){
                throw new ManagementException("Conflict","最新の下書きの検証結果がありません。");
            }
            var (draft,active,saved)=this.ReadDraftSnapshot(user,apply.Id,request.ExpectedRevision,request);
            if(draft.Revision!=confirmation.Revision||draft.BaseVersion!=confirmation.BaseVersion){
                throw new ManagementException("Conflict","検証後に下書きまたは公開版が変更されました。");
            }
            var imported=apply.BundleHash is not null&&this.FindImportedSourceBuild(user,draft)?.Build.BundleHash==apply.BundleHash;
            if(confirmation.Build is{FromImport:true}&&!imported){
                throw new ManagementException("Conflict","検証した取り込み済み成果物が変更されています。");
            }
            var candidate=imported?draft.Definition:this.DatabasePublicationCandidate(draft);
            var preview=this.PreviewPublication(user,draft,active,candidate,null,apply.BundleHash,snapshotBuild:confirmation.Build);
            if(!preview.CanApply||preview.Token!=apply.PreviewToken){
                if(this.LinkedSolution(draft.Definition.Id) is not null&&preview.Diagnostics.FirstOrDefault(item=>item.Code=="Conflict") is{} conflict){
                    throw new ManagementException("Conflict",conflict.Message);
                }
                throw new ManagementException("Conflict","検証後に公開条件が変更されました。");
            }
            if(preview.RequiresBackup&&!apply.ConfirmDataLoss){
                throw new ManagementException("BackupRequired","削除を含む変更にはバックアップとデータ削除の明示確認が必要です。");
            }
            // 保管で通常の確認成果物が解放されても、スナップショットの保留が同じDLLを保持する。
            if(!saved){
                var stored=this.SaveDraft(user,request with{ExpectedPublishedVersion=draft.BaseVersion});
                if(stored.Revision!=draft.Revision||stored.Definition.Hash()!=draft.Definition.Hash()||stored.DatabaseChange!=draft.DatabaseChange){
                    throw new ManagementException("Conflict","保管した下書きが検証した内容と一致しません。");
                }
            }
            if(confirmation.Build is{} build){this.BindConfirmedPublicationBuild(user,draft,build);}
            this.ReleaseSnapshotConfirmation(subject);
        }
    }

    private static string SnapshotHash(SaveDraftRequest request)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request,ManagementJson.Options)));

    private void ReleaseSnapshotConfirmation(SnapshotConfirmationKey key){
        if(this.store.SnapshotConfirmations.Remove(key,out var confirmation)&&confirmation.Build is not null){this.SourceBuilds.Release("snapshot",key.RetentionKey);}
    }
    private void ReleaseSnapshotConfirmations(string subject){
        foreach(var key in this.store.SnapshotConfirmations.Keys.Where(key=>key.Subject==subject).ToArray()){
            this.ReleaseSnapshotConfirmation(key);
        }
    }

    private static void RequireTableSourcePreview(string? bundleHash){
        if(bundleHash is not null){throw new ManagementException("Unsupported","選択済み成果物はDB全体へ適用してください。");}
    }
    private CompiledSource ReadDraftBuild(UserAccount user,Draft draft,DraftKey key){
        if(key.BundleHash is null){return this.runtime.Compile(draft.Definition);}
        SourceProjectBuild build;
        lock(this.store.Gate){
            var imported=this.GetImportedSourceBuild(user,key);
            var active=this.store.Read<DefinitionVersion>("active",draft.Definition.Id);
            if(imported.Build.BundleHash!=key.BundleHash||(active?.Version??0)!=draft.BaseVersion){
                throw new ManagementException("Conflict","選択した成果物または基準公開版が変更されています。");
            }
            build=imported.Build;
        }
        return NativeRuntime.FromImported(this.SourceBuilds.Read(build));
    }

    private void RequireCurrentImport(UserAccount user,Draft draft,ConfirmedPublicationBuild? build){
        if(build is{FromImport:true}&&this.FindImportedSourceBuild(user,draft)?.Build.BundleHash!=build.Build.BundleHash){
            throw new ManagementException("Conflict","検証中に取り込み済み成果物が変更されました。");
        }
    }

    private void BindConfirmedPublicationBuild(UserAccount user,Draft draft,ConfirmedPublicationBuild build){
        lock(this.store.Gate){
            var latest=this.GetDraft(user,draft.Definition.Id,draft.Revision);
            if(latest.Definition.Hash()!=draft.Definition.Hash()||latest.DatabaseChange!=draft.DatabaseChange||
                (this.store.Read<DefinitionVersion>("active",draft.Definition.Id)?.Version??0)!=draft.BaseVersion){
                throw new ManagementException("Conflict","ビルド中に下書きまたは公開版が変更されました。");
            }
            this.RequireCurrentImport(user,draft,build);
            var subject=DraftSubject(user.Name,draft.Definition.Id);
            this.SourceBuilds.Retain("confirmation",subject);
            this.store.ConfirmedSourceBuilds[subject]=build;
        }
    }

    private ConfirmedPublicationBuild? FindConfirmedPublicationBuild(UserAccount user,Draft draft,Definition candidate){
        lock(this.store.Gate){
            if(!this.store.ConfirmedSourceBuilds.TryGetValue(DraftSubject(user.Name,draft.Definition.Id),out var confirmed)){return null;}
            var build=confirmed.Build;
            if(confirmed.FromImport&&this.FindImportedSourceBuild(user,draft)?.Build.BundleHash!=build.BundleHash){return null;}
            return build.DraftRevision==draft.Revision&&build.BaseVersion==draft.BaseVersion&&
                build.DefinitionHash==candidate.Hash()&&build.SourceHash==candidate.Source.Hash()?confirmed:null;
        }
    }

    private void ReleaseConfirmation(string subject){
        if(this.store.ConfirmedSourceBuilds.Remove(subject)){this.SourceBuilds.Release("confirmation",subject);}
    }
    private void ReleaseImportedBuild(string subject){
        if(this.store.ImportedSourceBuilds.Remove(subject)){this.SourceBuilds.Release("import",subject);}
    }
    private void ReleaseSourceBuilds(string id,long throughVersion){
        lock(this.store.Gate){
            foreach(var subject in this.store.SnapshotConfirmations.Keys.Where(key=>key.Subject.EndsWith(":"+id,StringComparison.Ordinal)).ToArray()){
                this.ReleaseSnapshotConfirmation(subject);
            }
            foreach(var subject in this.store.ConfirmedSourceBuilds.Where(item=>item.Value.Build.DefinitionId==id&&item.Value.Build.BaseVersion<=throughVersion).Select(item=>item.Key).ToArray()){
                this.ReleaseConfirmation(subject);
            }
            foreach(var subject in this.store.ImportedSourceBuilds.Where(item=>item.Value.Build.DefinitionId==id&&item.Value.Build.BaseVersion<=throughVersion).Select(item=>item.Key).ToArray()){
                this.ReleaseImportedBuild(subject);
            }
        }
    }
    internal bool CancelConfirmation(UserAccount user,DraftKey key){
        lock(this.store.Gate){
            var subject=DraftSubject(user.Name,key.Id);
            if(key.Snapshot is{} snapshot){
                var snapshotKey=new SnapshotConfirmationKey(subject,snapshot.SnapshotId);
                if(this.store.SnapshotConfirmations.TryGetValue(snapshotKey,out var confirmation)&&confirmation.InputHash==SnapshotHash(snapshot)){
                    this.ReleaseSnapshotConfirmation(snapshotKey);
                }
                return true;
            }
            var draft=this.FindDraft(user,key.Id);
            if(draft?.Revision!=key.Revision){return false;}
            Require(this.CurrentActor(user),this.store.CurrentDatabase(draft.Definition),ManagementPermission.Apply);
            if(this.store.ConfirmedSourceBuilds.TryGetValue(subject,out var confirmed)&&confirmed.Build.BundleHash==key.BundleHash){
                this.ReleaseConfirmation(subject);
            }
            return true;
        }
    }

    internal ImportedSourceBuild BindImportedSourceBuild(UserAccount user,SourceProjectBuild build){
        if(build.BundleHash!=SourceBuildArtifactStore.BundleHash(build)){throw new ManagementException("BuildMismatch","成果物の識別情報が一致しません。");}
        lock(this.store.Gate){
            var draft=this.GetDraft(user,build.DefinitionId,build.DraftRevision);
            Require(user,this.store.CurrentDatabase(draft.Definition),ManagementPermission.Edit|ManagementPermission.Validate);
            var active=this.store.Read<DefinitionVersion>("active",build.DefinitionId);
            if(draft.Definition.Kind!=DefinitionKind.Database||draft.Definition.Hash()!=build.DefinitionHash||draft.Definition.Source.Hash()!=build.SourceHash||
                draft.BaseVersion!=build.BaseVersion||(active?.Version??0)!=build.BaseVersion){
                throw new ManagementException("Conflict","成果物の保管中に下書きまたは公開版が変更されています。");
            }
            var key=DraftSubject(user.Name,build.DefinitionId);
            this.store.ImportedSourceBuilds.TryGetValue(key,out var previous);
            if(previous is not null&&previous.Build.DraftRevision==build.DraftRevision&&previous.Build.DefinitionHash==build.DefinitionHash&&previous.Build.BundleHash==build.BundleHash){return previous;}
            var imported=new ImportedSourceBuild(build,DateTimeOffset.UtcNow);
            this.store.Write(()=>this.store.AddHistory(user.Name,this.store.CurrentDatabase(draft.Definition),"SourceBuildImported",build.DefinitionId,draft.Revision));
            this.SourceBuilds.Retain("import",key);
            this.store.ImportedSourceBuilds[key]=imported;
            return imported;
        }
    }
    internal ImportedSourceBuild GetImportedSourceBuild(UserAccount user,DraftKey key){
        lock(this.store.Gate){
            var draft=this.GetDraft(user,key.Id,key.Revision);
            return this.FindImportedSourceBuild(user,draft)??throw new ManagementException("NotFound","この下書きに対応する取り込み済み成果物がありません。");
        }
    }
    internal ImportedSourceBuild? FindImportedSourceBuild(UserAccount user,DraftKey key){
        lock(this.store.Gate){
            var draft=this.FindDraft(user,key.Id);
            if(draft is null){return null;}
            if(draft.Revision!=key.Revision){throw new ManagementException("Conflict","下書きの版が変わっています。");}
            return this.FindImportedSourceBuild(user,draft);
        }
    }
    private ImportedSourceBuild? FindImportedSourceBuild(UserAccount user,Draft draft){
        this.store.ImportedSourceBuilds.TryGetValue(DraftSubject(user.Name,draft.Definition.Id),out var imported);
        if(imported is null||imported.Build.DraftRevision!=draft.Revision||imported.Build.BaseVersion!=draft.BaseVersion||imported.Build.DefinitionHash!=draft.Definition.Hash()){return null;}
        return imported;
    }
}
