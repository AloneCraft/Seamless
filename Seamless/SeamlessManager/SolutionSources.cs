using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Seamless.Management;

/// <summary>定義プロジェクトの評価済みの Compile 対象とソースを読む。</summary>
internal static class SolutionSources{
    private static StringComparer PathComparer{get{if(OperatingSystem.IsWindows()){return StringComparer.OrdinalIgnoreCase;}return StringComparer.Ordinal;}}
    internal sealed record SolutionInput(SourceProjectOpenRequest Request,SourceProjectFile[] Files,SourceSnapshot Source,string[] Hashes,string ProjectHash);
    internal static async Task<SolutionInput> ReadSolutionInputAsync(SourceProjectOpenRequest request,CancellationToken cancellationToken){
        var path=FullPath(request.Path);
        if(!path.EndsWith(".csproj",StringComparison.OrdinalIgnoreCase)||request.TargetFramework!="net10.0"){
            throw new ManagementException("InvalidRequest","DB定義のプロジェクトと net10.0 を選択してください。");
        }
        var projectHash=HashSourceFile(path)??throw new ManagementException("NotFound","定義プロジェクトがありません。");
        var evaluation=await EvaluateAsync(path,request.TargetFramework,cancellationToken,request.Configuration).ConfigureAwait(false);
        var files=ReadFiles(path,evaluation);
        var hashes=new string[files.Length];
        var source=ReadProjectSource(files,evaluation,cancellationToken,hashes);
        if(HashSourceFile(path)!=projectHash){throw new ManagementException("Conflict","評価中にプロジェクトが更新されました。");}
        return new(request with{Path=path},files,source,hashes,projectHash);
    }
    private static SourceSnapshot ReadProjectSource(SourceProjectFile[] files,JsonElement evaluation,CancellationToken cancellation,string[]? hashes=null){
        var sources=new SourceFile[files.Length];
        var remaining=SourceEditor.MaxCharacters;
        for(var i=0;i<files.Length;i++){
            cancellation.ThrowIfCancellationRequested();
            var file=files[i];
            ManagedFiles.CheckLinks(file.FullPath);
            using var hash=hashes is null?null:SHA256.Create();
            sources[i]=new(file.Path,SourceArchive.ReadText(file.FullPath,ref remaining,"Limit",hash));
            if(hashes is not null){hashes[i]=Convert.ToHexString(hash!.Hash!);}
        }
        var source=new SourceSnapshot("project",sources,[],Defines:Defines(evaluation));
        SourceEditor.Validate(source);
        return source;
    }
    internal static string? HashSourceFile(string path){
        ManagedFiles.CheckLinks(path);
        if(!File.Exists(path)){return null;}
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    private static SourceProjectFile[] ReadFiles(string project,JsonElement evaluation){
        var root=Path.GetDirectoryName(project)!;
        var result=new List<SourceProjectFile>();var physical=new HashSet<string>(PathComparer);
        var items=evaluation.GetProperty("Items");
        var compile=items.GetProperty("Compile").EnumerateArray();
        var relational=items.GetProperty("AdditionalFiles").EnumerateArray().Where(item=>SourceEditor.IsRelationalPath(item.GetProperty("FullPath").GetString()!));
        foreach(var item in compile.Concat(relational)){
            var path=FullPath(item.GetProperty("FullPath").GetString()!);
            if(!physical.Add(path)){continue;}
            if(!File.Exists(path)||!(SourceEditor.IsCSharpPath(path)||SourceEditor.IsRelationalPath(path))){throw new ManagementException("InvalidRequest","プロジェクトのソースを読み取れません: "+path);}
            if(result.Count>=SourceEditor.MaxFiles){throw new ManagementException("Limit","ソースの件数上限を超えています。");}
            var relative=Path.GetRelativePath(root,path).Replace('\\','/');
            if(relative.StartsWith("../",StringComparison.Ordinal)||Path.IsPathRooted(relative)){
                relative="Linked/"+ProjectId(path)+"_"+Path.GetFileName(path);
            }
            result.Add(new(relative,path));
        }
        return result.OrderBy(file=>file.Path,StringComparer.Ordinal).ToArray();
    }
    private static string[] Defines(JsonElement evaluation){
        var properties=evaluation.GetProperty("Properties");
        var result=(properties.GetProperty("DefineConstants").GetString()??"").Split([';',','],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        // SDKのBeforeCommon.targetsと同じ規則を、評価済みの版一覧へ適用する。Buildターゲットは実行しない。
        if(!string.Equals(properties.GetProperty("DisableImplicitFrameworkDefines").GetString(),"true",StringComparison.OrdinalIgnoreCase)&&properties.GetProperty("TargetFrameworkIdentifier").GetString()==".NETCoreApp"){
            var target=Version.Parse(properties.GetProperty("TargetFrameworkVersion").GetString()!.TrimStart('v','V'));
            result.Add("NET");result.Add("NETCOREAPP");result.Add("NET"+target.ToString().Replace('.','_'));
            foreach(var item in evaluation.GetProperty("Items").GetProperty("_NETCoreAppVersionsForDefines").EnumerateArray()){
                var identity=item.GetProperty("Identity").GetString()!;
                var version=Version.Parse(identity[(identity.LastIndexOf("=v",StringComparison.Ordinal)+2)..]);
                if(version>target){continue;}
                var prefix="NETCOREAPP";if(version.Major>=5){prefix="NET";}
                result.Add(prefix+version.ToString().Replace('.','_')+"_OR_GREATER");
            }
        }
        return result.Order(StringComparer.Ordinal).ToArray();
    }
    private static async Task<JsonElement> EvaluateAsync(string path,string target,CancellationToken cancellationToken,string configuration="Debug",bool resolveReferences=false){
        ValidateConfiguration(configuration);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var process=new Process{StartInfo=new(DotnetHost()){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.GetDirectoryName(path)!,RedirectStandardOutput=true,RedirectStandardError=true}};
        foreach(var argument in new[]{"msbuild",path,"-nologo","-v:quiet","-getItem:Compile,AdditionalFiles,_NETCoreAppVersionsForDefines,ReferencePath,Reference,ProjectReference","-getProperty:DefineConstants,TargetFramework,TargetFrameworks,TargetFrameworkIdentifier,TargetFrameworkVersion,DisableImplicitFrameworkDefines,Configuration,Configurations,TargetPath,ProjectAssetsFile","-m:1","-nodeReuse:false","-p:Configuration="+configuration}){process.StartInfo.ArgumentList.Add(argument);}
        if(resolveReferences){process.StartInfo.ArgumentList.Add("-target:ResolveReferences");process.StartInfo.ArgumentList.Add("-p:BuildProjectReferences=false");}
        if(target.Length>0){if(target.Length>128||target.Any(character=>!char.IsAsciiLetterOrDigit(character)&&character is not '.' and not '-')){throw new ManagementException("InvalidRequest","ターゲット名が不正です。");}process.StartInfo.ArgumentList.Add("-p:TargetFramework="+target);}
        if(!process.Start()){throw new ManagementException("Unavailable","SDKを起動できません。");}
        try{
            var output=ReadOutputAsync(process.StandardOutput,deadline);var error=ReadOutputAsync(process.StandardError,deadline);
            await Task.WhenAll(output,error,process.WaitForExitAsync(deadline.Token));
            if(process.ExitCode!=0){throw new ManagementException("ProjectEvaluation",await error+await output);}
            using var json=JsonDocument.Parse(await output);
            return json.RootElement.Clone();
        }finally{
            if(!process.HasExited){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();}
        }
    }
    private static async Task<string> ReadOutputAsync(StreamReader reader,CancellationTokenSource cancellation){
        var text=new StringBuilder();var buffer=new char[4096];
        while(true){
            var count=await reader.ReadAsync(buffer.AsMemory(),cancellation.Token);if(count==0){return text.ToString();}
            if(text.Length+count>4*1024*1024){cancellation.Cancel();throw new ManagementException("Limit","SDKの出力上限を超えました。");}text.Append(buffer,0,count);
        }
    }
    private static string FullPath(string path){
        ArgumentException.ThrowIfNullOrWhiteSpace(path);path=Path.GetFullPath(path);
        FileSystemInfo? item=new FileInfo(path);if(Directory.Exists(path)){item=new DirectoryInfo(path);}
        while(item is not null){
            if(item.LinkTarget is not null||item.Exists&&(item.Attributes&FileAttributes.ReparsePoint)!=0){throw new ManagementException("InvalidRequest","同期対象にシンボリックリンクは使えません。");}
            if(item is FileInfo file){item=file.Directory;}else{item=((DirectoryInfo)item).Parent;}
        }
        return path;
    }
    private static string ProjectId(string path){if(OperatingSystem.IsWindows()){path=path.ToUpperInvariant();}return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))).ToLowerInvariant();}
    internal static string DotnetHost(){
        var bundled=Path.Combine(AppContext.BaseDirectory,"toolchain","dotnet");
        if(Directory.Exists(bundled)){
            var host=Path.Combine(bundled,OperatingSystem.IsWindows()?"dotnet.exe":"dotnet");
            if(!File.Exists(host)||!Directory.Exists(Path.Combine(bundled,"sdk"))){throw new ManagementException("Unavailable","同梱SDKの構成が不完全です。");}
            return host;
        }
        var configured=Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if(!string.IsNullOrWhiteSpace(configured)){
            if(Path.IsPathRooted(configured)&&File.Exists(configured)){return configured;}
            throw new ManagementException("Unavailable","DOTNET_HOST_PATHに既存のdotnetホストを指定してください。");
        }
        var name="dotnet";if(OperatingSystem.IsWindows()){name="dotnet.exe";}
        var runtime=new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()).Parent?.Parent?.Parent;
        if(runtime is not null&&File.Exists(Path.Combine(runtime.FullName,name))){return Path.Combine(runtime.FullName,name);}
        if(OperatingSystem.IsWindows()){
            var installed=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet",name);if(File.Exists(installed)){return installed;}
        }
        foreach(var directory in (Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator,StringSplitOptions.RemoveEmptyEntries)){
            var candidate=Path.Combine(directory,name);if(Path.IsPathRooted(candidate)&&File.Exists(candidate)){return candidate;}
        }
        throw new ManagementException("Unavailable","開発用SDKが必要です。DOTNET_HOST_PATHにdotnetホストを指定してください。");
    }
    private static void ValidateConfiguration(string configuration){
        if(string.IsNullOrWhiteSpace(configuration)||configuration.Length>128||configuration.Any(character=>!char.IsLetterOrDigit(character)&&character is not '_' and not '-' and not '.' and not ' ')){
            throw new ManagementException("InvalidRequest","ビルド構成名は128文字以内の文字・数字・空白・_・-・.で指定してください。");
        }
    }
}
