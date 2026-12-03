using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Seamless.Management.Components;

namespace Seamless.Management.Server;

internal sealed record SavedStageReplay(Guid ExecutionId,QueryOptimizationStage Stage,long PublishedVersion,DateTimeOffset SavedAt);

internal sealed class ManagerStageReplayStore(string? root){
    private const int MaximumSavedRuns=64;
    private readonly object gate=new();
    internal bool Available=>root is not null;

    internal SavedStageReplay[] List(string user,StageReplayTarget target){
        lock(this.gate){return ReadFiles(this.Folder(user,target)).Select(file=>file.Entry).ToArray();}
    }

    internal SavedStageReplay Save(string user,StageReplayTarget target,StageReplayArchive archive){
        if(archive.ArtifactHash is null||archive.ComparisonId is null){throw new InvalidDataException("実行した成果物を確認できません。");}
        var bytes=JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options);
        _=StageReplayArchive.Read(bytes);
        if(archive.Source is {} source){
            ValidateSource(source,target,archive);
            bytes=JsonSerializer.SerializeToUtf8Bytes(new{archive,source},ManagementJson.Options);
            if(bytes.Length>ManagementWire.MaximumBytes){throw new InvalidDataException("生成コードを含む実行記録のサイズ上限を超えています。");}
        }
        lock(this.gate){
            var folder=this.Folder(user,target);
            var files=ReadFiles(folder);
            if(files.SingleOrDefault(file=>file.Entry.ExecutionId==archive.ExecutionId) is {Path:not null} existing){
                if(existing.Entry.Stage!=archive.Stage||existing.Entry.PublishedVersion!=target.PublishedVersion||
                    !ReadBytes(existing.Path).AsSpan().SequenceEqual(bytes)){
                    throw new InvalidDataException("同じ実行 ID に別の記録が保存されています。");
                }
                return existing.Entry;
            }
            if(files.Length>=MaximumSavedRuns){throw new ManagementException("Limit","この問い合わせの保存件数が上限に達しました。");}
            Directory.CreateDirectory(folder);
            var now=DateTimeOffset.UtcNow;
            var name=FormattableString.Invariant($"{now.UtcTicks:D19}-{target.PublishedVersion}-{(int)archive.Stage}-{archive.ExecutionId:N}.json");
            var destination=Path.Combine(folder,name);
            var temporary=Path.Combine(folder,"writing-"+Guid.NewGuid().ToString("N"));
            try{
                using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    stream.Write(bytes);
                    stream.Flush(flushToDisk:true);
                }
                File.Move(temporary,destination);
            }finally{
                if(File.Exists(temporary)){File.Delete(temporary);}
            }
            return new(archive.ExecutionId,archive.Stage,target.PublishedVersion,now);
        }
    }

    internal StageReplayArchive Read(string user,StageReplayTarget target,Guid executionId){
        lock(this.gate){
            var file=ReadFiles(this.Folder(user,target)).SingleOrDefault(value=>value.Entry.ExecutionId==executionId);
            if(file.Path is null){throw new ManagementException("NotFound","保存した実行が見つかりません。");}
            var bytes=ReadBytes(file.Path);
            using var document=JsonDocument.Parse(bytes);
            if(document.RootElement.ValueKind!=JsonValueKind.Object){throw new InvalidDataException("保存された実行記録の形式が不正です。");}
            var archive=StageReplayArchive.Read(document.RootElement.TryGetProperty("archive",out var run)
                ?Encoding.UTF8.GetBytes(run.GetRawText()):bytes);
            if(archive.ExecutionId!=file.Entry.ExecutionId||archive.Stage!=file.Entry.Stage||archive.ArtifactHash is null||archive.ComparisonId is null){
                throw new InvalidDataException("保存された実行の識別情報が一致しません。");
            }
            if(run.ValueKind!=JsonValueKind.Undefined){
                if(!document.RootElement.TryGetProperty("source",out var value)||value.Deserialize<SavedStageSource>(ManagementJson.Options) is not {} source){
                    throw new InvalidDataException("保存された生成コードを読み取れません。");
                }
                ValidateSource(source,target with{PublishedVersion=file.Entry.PublishedVersion},archive);
                return archive with{Source=source};
            }
            return archive;
        }
    }

    private static void ValidateSource(SavedStageSource source,StageReplayTarget target,StageReplayArchive archive){
        if(source.Target!=target||source.ExecutionId!=archive.ExecutionId||source.Stage!=archive.Stage||
            source.ComparisonId!=archive.ComparisonId||source.ArtifactHash!=archive.ArtifactHash){
            throw new InvalidDataException("保存された生成コードと実行の識別情報が一致しません。");
        }
        var graph=OptimizationStageGraphView.Read(source.Trace,source.Stage);
        if(graph.Code is not {Length:>0}||source.MeasuredNodes is not {Length:<=96}
            ||(source.PlanKey is {} key?key.Length!=64||!key.All(Uri.IsHexDigit):source.MeasuredNodes.Length!=0)
            ||source.MeasuredNodes.Any(id=>!graph.Nodes.Any(node=>node.Id==id&&node.Start.HasValue))){
            throw new InvalidDataException("保存された生成コードと計測ノードの対応が不正です。");
        }
    }

    private string Folder(string user,StageReplayTarget target){
        if(root is null){throw new ManagementException("Unsupported","この接続では実行記録を保存できません。");}
        var key=JsonSerializer.Serialize(new{target.DefinitionId,target.ObjectId,target.SourceHash,target.DraftBundleHash});
        var folder=Path.Combine(root,Hash(ManagementStore.Normalize(user)),Hash(key));
        SourceWorkspace.CheckLinks(folder);
        return folder;
    }

    private static (string Path,SavedStageReplay Entry)[] ReadFiles(string folder){
        if(!Directory.Exists(folder)){return [];}
        var entries=new List<(string Path,SavedStageReplay Entry)>();
        foreach(var path in Directory.EnumerateFiles(folder,"*.json")){
            if(entries.Count>=MaximumSavedRuns){throw new InvalidDataException("保存された実行の件数が上限を超えています。");}
            if(Path.GetFileNameWithoutExtension(path).Split('-') is not [var time,var version,var stage,var id]||
                !long.TryParse(time,NumberStyles.None,CultureInfo.InvariantCulture,out var ticks)||ticks<=0||ticks>DateTime.MaxValue.Ticks||
                !long.TryParse(version,NumberStyles.None,CultureInfo.InvariantCulture,out var published)||
                !Enum.TryParse<QueryOptimizationStage>(stage,out var optimizationStage)||!Enum.IsDefined(optimizationStage)||
                !Guid.TryParseExact(id,"N",out var executionId)||executionId==Guid.Empty){
                throw new InvalidDataException("保存された実行の名前が不正です。");
            }
            entries.Add((path,new(executionId,optimizationStage,published,new(ticks,TimeSpan.Zero))));
        }
        if(entries.Select(file=>file.Entry.ExecutionId).Distinct().Count()!=entries.Count){
            throw new InvalidDataException("保存された実行 ID が重複しています。");
        }
        return entries.OrderByDescending(file=>file.Entry.SavedAt).ToArray();
    }

    private static byte[] ReadBytes(string path){
        SourceWorkspace.CheckLinks(path);
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length>ManagementWire.MaximumBytes){throw new InvalidDataException("保存された実行記録のサイズ上限を超えています。");}
        var bytes=new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal sealed class ManagerStageReplaySession(ManagerStageReplayStore store,IManagerBrowserSessions sessions,Func<Task<string?>> sessionId){
    internal bool Available=>store.Available;

    internal async Task<SavedStageReplay[]> ListAsync(StageReplayTarget target){
        var id=await sessionId().ConfigureAwait(false);
        var user=Authorize(id,target);
        var result=store.List(user.Name,target);
        _=Authorize(id,target);
        return result;
    }

    internal async Task<SavedStageReplay> SaveAsync(StageReplayTarget target,StageReplayArchive archive){
        var id=await sessionId().ConfigureAwait(false);
        var requireSource=archive.Source is not null||HasSourceSamples(archive);
        var user=Authorize(id,target,requireSource);
        var result=store.Save(user.Name,target,archive);
        _=Authorize(id,target,requireSource);
        return result;
    }

    internal async Task<StageReplayArchive> ReadAsync(StageReplayTarget target,Guid executionId){
        var id=await sessionId().ConfigureAwait(false);
        var user=Authorize(id,target);
        var result=store.Read(user.Name,target,executionId);
        user=Authorize(id,target,HasSourceSamples(result));
        return HasPermissions(user,target,requireSource:true)?result:result with{Source=null,CanOpenSource=false};
    }

    private UserInfo Authorize(string? id,StageReplayTarget target,bool requireSource=false){
        var user=sessions.Authenticate(id);
        if(string.IsNullOrWhiteSpace(target.Database)||string.IsNullOrWhiteSpace(target.DefinitionId)||
            target.PublishedVersion<0||target.PublishedVersion==0&&target.DraftBundleHash is null||
            (target.ObjectId is null)==(target.SourceHash is null)||target.ObjectId is not null&&string.IsNullOrWhiteSpace(target.ObjectId)||
            !ValidHash(target.SourceHash)||!ValidHash(target.DraftBundleHash)){
            throw new ManagementException("InvalidRequest","記録の問い合わせを特定できません。");
        }
        if(!HasPermissions(user,target,requireSource)){throw new ManagementException("Permission","この問い合わせの実行記録を扱う権限がありません。");}
        return user;
    }

    private static bool HasPermissions(UserInfo user,StageReplayTarget target,bool requireSource){
        var permissions=ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Execute;
        if(target.SourceHash is not null||target.DraftBundleHash is not null){permissions|=ManagementPermission.Apply;}
        if(requireSource&&target.ObjectId is not null){permissions|=ManagementPermission.Edit;}
        return !user.Disabled&&user.Grants.Any(grant=>(grant.Database=="*"||grant.Database==target.Database)&&(grant.Permissions&permissions)==permissions);
    }

    private static bool ValidHash(string? hash)=>hash is null||hash.Length==64&&hash.All(Uri.IsHexDigit);
    private static bool HasSourceSamples(StageReplayArchive archive)=>
        archive.Replay.WhereSamples is not null||archive.Replay.JoinSamples is not null||archive.Replay.OperatorSamples is not null;
}
