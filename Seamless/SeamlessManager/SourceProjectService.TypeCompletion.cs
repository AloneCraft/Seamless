using System.Reflection;
using System.Text.Json;
using System.Security.Cryptography;

namespace Seamless.Management;

public sealed partial class SourceProjectService{
    // 自動同期では SDK の参照解決を繰り返さない。参照先だけの再ビルドは利用側の更新日時に現れない。
    private sealed record ReferenceSnapshot(string Target,string Assets,string References,string Projects,ReferenceFile[] Files,string[] Types);
    private sealed record ReferenceFile(string Path,byte[]? Hash){
        internal static ReferenceFile Read(string path){
            if(!File.Exists(path)){return new(path,null);}
            using var input=File.OpenRead(path);
            return new(path,SHA256.HashData(input));
        }
        internal bool Matches(){
            if(!File.Exists(this.Path)){return this.Hash is null;}
            if(this.Hash is null){return false;}
            using var input=File.OpenRead(this.Path);
            Span<byte> hash=stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(input,hash);
            return hash.SequenceEqual(this.Hash);
        }
    }

    private static async Task RefreshReferenceTypesAsync(OpenProject project,JsonElement evaluation,CancellationToken cancellationToken){
        var properties=evaluation.GetProperty("Properties");
        var directory=Path.GetDirectoryName(project.Path)!;
        string FullPath(string? path)=>string.IsNullOrEmpty(path)?"":Path.GetFullPath(path,directory);
        var target=FullPath(properties.GetProperty("TargetPath").GetString());
        var assets=FullPath(properties.GetProperty("ProjectAssetsFile").GetString());
        var items=evaluation.GetProperty("Items");
        var direct=items.GetProperty("Reference");
        var referencesText=direct.GetRawText();
        var projectsText=items.GetProperty("ProjectReference").GetRawText();
        var previous=project.References;
        project.References=null;
        try{
            if(previous is not null&&previous.Target==target&&previous.Assets==assets&&previous.References==referencesText&&previous.Projects==projectsText&&
                previous.Files.All(file=>{cancellationToken.ThrowIfCancellationRequested();return file.Matches();})){
                project.References=previous;
                return;
            }
            project.TypeCompletionDiagnostic=null;
            if(!File.Exists(assets)){
                project.TypeCompletionDiagnostic="参照DLLの型補完は、SDKで復元・ビルド後に同期すると利用できます。";
                return;
            }
            var resolved=await EvaluateAsync(project.Path,project.TargetFramework,cancellationToken,project.Configuration,project.CompilerOptimization,resolveReferences:true).ConfigureAwait(false);
            var paths=resolved.GetProperty("Items").GetProperty("ReferencePath").EnumerateArray();
            var references=new HashSet<string>(PathComparer);
            var inputs=new HashSet<string>(PathComparer){project.Path,assets};
            if(target.Length>0){inputs.Add(target);}
            foreach(var item in paths){
                var path=item.GetProperty("FullPath").GetString()!;
                references.Add(path);
                if(!item.TryGetProperty("FrameworkReferenceName",out var framework)||string.IsNullOrEmpty(framework.GetString())){inputs.Add(path);}
            }
            if(references.Count>2048){throw new ManagementException("Limit","型補完の参照DLLは2048件以内で指定してください。");}
            // SDK の一覧から消えた参照も、ファイルが復旧したら解決し直す。
            var missing=references.Any(path=>!File.Exists(path));
            foreach(var item in direct.EnumerateArray()){
                if(item.TryGetProperty("HintPath",out var hint)&&FullPath(hint.GetString()) is{Length:>0} path&&!File.Exists(path)){inputs.Add(path);missing=true;}
            }
            var files=inputs.Select(path=>{cancellationToken.ThrowIfCancellationRequested();return ReferenceFile.Read(path);}).ToArray();
            AssemblyName? identity=null;if(File.Exists(target)){identity=AssemblyName.GetAssemblyName(target);}
            var types=CSharpTypeCompletion.ReadMetadataTypes(references,identity,cancellationToken);
            project.References=new(target,assets,referencesText,projectsText,files,types);
            if(missing){project.TypeCompletionDiagnostic="参照DLLが見つかりません。参照先を確認し、ビルド後に同期してください。";}
        }catch(OperationCanceledException)when(!cancellationToken.IsCancellationRequested){
            project.TypeCompletionDiagnostic="参照型のSDK評価が期限を超えました。プロジェクトを再評価してください。";
        }catch(Exception error)when(error is ManagementException or IOException or BadImageFormatException or UnauthorizedAccessException or JsonException){
            var detail=TextPreview.Prefix(error.Message,256);
            var newline=detail.IndexOfAny('\r','\n');
            if(newline>=0){detail=detail[..newline];}
            project.TypeCompletionDiagnostic=string.Concat("参照型を取得できません。SDKで復元・ビルド後に同期してください。 ",detail);
        }
    }
}
