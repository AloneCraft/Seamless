using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management.Server;

internal sealed record SolutionProjectLink(string Id,SourceProjectOpenRequest Project,string ProjectHash,SourceProjectFile[] Files,string[] Hashes,string SourceHash);
internal sealed record SolutionSourceWrite(string Path,string? Before,string? Text);
internal sealed record SolutionPublication(Guid OperationId,SolutionProjectLink Link,SolutionSourceWrite[] Writes,SourceProjectFile[] Files,string SourceHash,bool Deleted);

public sealed partial class ManagementService{
    private const string SolutionLinkKind="solutionProject";
    private const string SolutionPublicationKind="solutionPublication";

    internal Draft ImportSolutionDraft(UserAccount user,SourceProjectService.SolutionInput input){
        var declarations=SolutionEntries(input.Source);
        if(declarations.Length!=1){
            throw new ManagementException("Validation","DB定義を1つ含むプロジェクトを選択してください。");
        }
        var (entry,_,_)=declarations[0];
        var path=input.Request.Path;
        var key=Path.GetRelativePath(this.store.Root,path);
        if(OperatingSystem.IsWindows()){key=key.ToUpperInvariant();}
        var id="project-"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        lock(this.store.Gate){
            var previous=this.store.Read<SolutionProjectLink>(SolutionLinkKind,id);
            var journal=this.store.Read<SolutionPublication>(SolutionPublicationKind,id);
            if(journal is not null){
                this.FinishSolutionPublication(journal);
                if(this.store.Read<SolutionPublication>(SolutionPublicationKind,id) is not null){
                    throw new ManagementException("Conflict","書き戻し待ちのソースがあります。操作履歴で対象のファイルを確認してください。");
                }
                previous=this.store.Read<SolutionProjectLink>(SolutionLinkKind,id);
            }
            var active=this.store.Read<DefinitionVersion>("active",id);
            var draft=this.FindDraft(user,id);
            var basis=active?.Definition;
            var imported=new Definition(id,basis?.Database??entry.Split('.').Last(),DefinitionKind.Database,entry,"",input.Source);
            if(draft?.DatabaseChange is{Delete:true}||draft?.DatabaseChange?.NewName is not null||draft?.Definition.Migration is not null||
                draft is not null&&draft.Definition.Source.Hash()!=imported.Source.Hash()&&
                (active is null||draft.Definition.Source.Hash()!=active.Definition.Source.Hash())&&
                (previous is null||previous.SourceHash!=SolutionSourceHash(draft.Definition.Source))){
                throw new ManagementException("Conflict","Managerの下書きに編集があります。下書きを保管したまま取り込みを止めました。");
            }
            Require(this.CurrentActor(user),this.store.CurrentDatabase(imported),ManagementPermission.Edit);
            var link=new SolutionProjectLink(id,input.Request,input.ProjectHash,input.Files,input.Hashes,SolutionSourceHash(input.Source));
            CheckSolutionInputs(link);
            var saved=this.SaveDraft(user,new(imported,draft?.Revision??0,active?.Version??0,active?.Version??0){
                DatabaseChange=active is null?new(null):null
            });
            this.store.Write(()=>this.store.Put(SolutionLinkKind,id,link));
            return saved;
        }
    }

    private static string SolutionInputHash(SolutionProjectLink link)=>
        Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(link,ManagementJson.Options)));

    private static string SolutionSourceHash(SourceSnapshot source)=>
        (source with{Revision="",Files=source.Files.OrderBy(file=>file.Path,StringComparer.Ordinal).ToArray()}).Hash();

    private static (string Entry,SourceFile File,ClassDeclarationSyntax Declaration)[] SolutionEntries(SourceSnapshot source){
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:source.Defines??[]);
        return source.Files.Where(SourceEditor.IsCSharp).SelectMany(file=>CSharpSyntaxTree.ParseText(file.Text,options,file.Path).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>().Where(item=>item.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax&&item.BaseList?.Types.Any(type=>
                type.Type.ToString().Replace("global::","",StringComparison.Ordinal).Split('.').Last()=="DatabaseContainer")==true)
            .Select(item=>(string.Join(".",item.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(ns=>ns.Name.ToString().Replace("@","",StringComparison.Ordinal)).Append(item.Identifier.ValueText)),file,item))).ToArray();
    }

    private SolutionProjectLink? LinkedSolution(string id)=>this.store.Read<SolutionProjectLink>(SolutionLinkKind,id);

    private static void CheckSolutionInputs(SolutionProjectLink link){
        if(SourceProjectService.HashSourceFile(link.Project.Path)!=link.ProjectHash){
            throw new ManagementException("Conflict","IDEで定義プロジェクトが更新されました。ソリューションから再読み込みしてください。");
        }
        for(var index=0;index<link.Files.Length;index++){
            if(SourceProjectService.HashSourceFile(link.Files[index].FullPath)!=link.Hashes[index]){
                throw new ManagementException("Conflict","IDEでソースが更新されました。下書きを保持しています: "+link.Files[index].Path);
            }
        }
    }

    private SolutionPublication? PrepareSolutionPublication(Draft draft,Definition candidate,Guid operationId){
        if(this.LinkedSolution(candidate.Id) is not{} link){return null;}
        if(this.store.Read<SolutionPublication>(SolutionPublicationKind,candidate.Id) is not null){
            throw new ManagementException("Conflict","前回適用したソースの書き戻しが残っています。");
        }
        CheckSolutionInputs(link);
        var evaluated=SourceProjectService.ReadSolutionInputAsync(link.Project,CancellationToken.None).GetAwaiter().GetResult();
        if(!evaluated.Files.SequenceEqual(link.Files)||SolutionSourceHash(evaluated.Source)!=link.SourceHash||!evaluated.Hashes.SequenceEqual(link.Hashes)){
            throw new ManagementException("Conflict","Compile対象やIDEのソースが更新されました。ソリューションから再読み込みしてください。");
        }
        var deleted=draft.DatabaseChange is{Delete:true};
        var source=candidate.Source with{Files=candidate.Source.Files.OrderBy(file=>file.Path,StringComparer.Ordinal).ToArray()};
        if(deleted){
            var declaration=SolutionEntries(source).SingleOrDefault(entry=>entry.Entry==candidate.EntryType);
            if(declaration.Declaration is null){throw new ManagementException("Conflict","削除するDB宣言を特定できません。");}
            var remove=declaration.Declaration;
            var root=remove.SyntaxTree.GetRoot();
            var declarations=root.DescendantNodes().OfType<ClassDeclarationSyntax>().Count(item=>item.Identifier.ValueText==remove.Identifier.ValueText);
            if(declarations!=1||source.Files.Any(file=>file!=declaration.File&&file.Text.Contains("partial class "+remove.Identifier.ValueText,StringComparison.Ordinal))){
                throw new ManagementException("Conflict","DBの部分宣言が複数あり、安全に削除できません。");
            }
            var remaining=root.RemoveNode(remove,SyntaxRemoveOptions.KeepExteriorTrivia)!.ToFullString();
            source=source with{Files=source.Files.Select(file=>file==declaration.File?file with{Text=remaining}:file).ToArray()};
        }
        var directory=Path.GetDirectoryName(link.Project.Path)!;
        var files=new List<SourceProjectFile>();
        var writes=new List<SolutionSourceWrite>();
        var original=link.Files.Select((file,index)=>(file,index)).ToDictionary(item=>item.file.Path,StringComparer.Ordinal);
        foreach(var file in source.Files){
            if(original.Remove(file.Path,out var previous)){
                files.Add(previous.file);
                if(File.ReadAllText(previous.file.FullPath)!=file.Text){writes.Add(new(previous.file.FullPath,link.Hashes[previous.index],file.Text));}
                continue;
            }
            var path=Path.GetFullPath(file.Path,directory);
            if(Path.GetRelativePath(directory,path).StartsWith("..",StringComparison.Ordinal)||SourceProjectService.HashSourceFile(path) is not null){
                throw new ManagementException("Conflict","ソースの追加先を使用できません: "+file.Path);
            }
            files.Add(new(file.Path,path));
            writes.Add(new(path,null,file.Text));
        }
        if(original.Count>0){throw new ManagementException("Conflict","既存のファイルを安全に削除できないため、変更を保留しました。");}
        CheckSolutionInputs(link);
        return new(operationId,link,writes.ToArray(),files.ToArray(),SolutionSourceHash(source),deleted);
    }

    private OperationInfo FinishSolutionPublication(SolutionPublication publication){
        var key=publication.OperationId.ToString("N");
        var operation=this.store.Read<OperationInfo>("operation",key)??throw new InvalidOperationException("書き戻しの適用記録がありません。");
        try{
            foreach(var write in publication.Writes){FinishSolutionWrite(write,key);}
            var changed=publication.Writes.ToDictionary(write=>write.Path,StringComparer.Ordinal);
            var original=publication.Link.Files.Select((file,index)=>(file.FullPath,Hash:publication.Link.Hashes[index])).ToDictionary(item=>item.FullPath,item=>item.Hash,StringComparer.Ordinal);
            var hashes=publication.Files.Select(file=>changed.TryGetValue(file.FullPath,out var write)
                ?Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(write.Text!)))
                :original[file.FullPath]).ToArray();
            operation=operation with{Error=null};
            this.store.Write(()=>{
                this.store.Put<SolutionProjectLink?>(SolutionLinkKind,publication.Link.Id,publication.Deleted?null:publication.Link with{Files=publication.Files,Hashes=hashes,SourceHash=publication.SourceHash});
                this.store.Put<SolutionPublication?>(SolutionPublicationKind,publication.Link.Id,null);
                this.store.Put("operation",key,operation);
            });
        }catch(Exception error)when(error is IOException or UnauthorizedAccessException or ManagementException){
            operation=operation with{Error="稼働DBは適用済みです。ソースの書き戻しを保留しています。 "+error.Message};
            this.store.Write(()=>this.store.Put("operation",key,operation));
        }
        return operation;
    }

    internal static void FinishSolutionWrite(SolutionSourceWrite write,string operation){
        var path=write.Path;
        var backup=path+".seamless-"+operation+".bak";
        var after=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(write.Text!)));
        var current=SourceProjectService.HashSourceFile(path);
        var preserved=SourceProjectService.HashSourceFile(backup);
        if(current==after){return;}
        if(preserved is not null&&preserved!=write.Before){
            if(current is null){File.Move(backup,path);}
            throw new IOException("IDEで保存した内容を保持しました: "+path);
        }
        if(current is not null){
            if(current!=write.Before||preserved is not null){throw new IOException("IDEで保存した内容を保持しました: "+path);}
            File.Move(path,backup);
            if(SourceProjectService.HashSourceFile(backup)!=write.Before){
                if(!File.Exists(path)){File.Move(backup,path);}
                throw new IOException("IDEで保存した内容を保持しました: "+path);
            }
        }else if(write.Before is not null&&preserved is null){throw new IOException("移動または削除されたファイルを保持しています: "+path);}
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary=path+".seamless-"+Guid.NewGuid().ToString("N")+".tmp";
        try{
            SourceWorkspace.Atomic(temporary,write.Text!);
            File.Move(temporary,path);
        }finally{File.Delete(temporary);}
    }

    private void RecoverSolutionPublications(){
        foreach(var publication in this.Records<SolutionPublication>(SolutionPublicationKind).ToArray()){
            this.FinishSolutionPublication(publication);
        }
    }

    internal string? PendingSolutionPublication(string projectPath){
        var pending=this.Records<SolutionPublication>(SolutionPublicationKind)
            .FirstOrDefault(item=>ManagementStore.SameDraftPath(item.Link.Project.Path,projectPath));
        if(pending is null){return null;}
        var operation=this.store.Read<OperationInfo>("operation",pending.OperationId.ToString("N"));
        return operation?.Error??"稼働DBは適用済みです。ソースの書き戻しを待っています。";
    }
}
