using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Seamless.Management.Server;
/// <summary>ソースの誤り。Line と Column は1から数える。</summary>
internal sealed record SourceProblem(string File,int Line,int Column,string Message);
/// <summary>動いている DB と今のソースの違い。State は Added・Changed・Removed。</summary>
internal sealed record SourceChange(string Id,string Name,string Kind,string State,bool UsesRelation=false);
/// <summary>Files は変わったファイル。Problems があるときは、物ごとの違いを調べない。</summary>
internal sealed record SourceChangeList(string[] Files,SourceProblem[] Problems,SourceChange[] Objects);
/// <summary>動いている DB の定義と、今の Schema プロジェクトのソースを比べる。ビルドはしない。</summary>
internal static class SourceChanges{
    internal static async Task<SourceChangeList> ReadAsync(DevelopmentProjects projects,Definition running,CancellationToken cancellation)=>
        Compare(running,await ReadSourceAsync(projects,running.Source,cancellation).ConfigureAwait(false));
    internal static SourceChangeList Compare(Definition running,SourceSnapshot source){
        var before=running.Source.Files.ToDictionary(static file=>file.Path,static file=>file.Text,StringComparer.Ordinal);
        var after=source.Files.ToDictionary(static file=>file.Path,static file=>file.Text,StringComparer.Ordinal);
        var files=before.Keys.Union(after.Keys).Where(path=>before.GetValueOrDefault(path)!=after.GetValueOrDefault(path)).Order(StringComparer.Ordinal).ToArray();
        if(files.Length==0){return new([],[],[]);}
        var problems=ReadProblems(source);
        if(problems.Length>0){return new(files,problems,[]);}
        var old=DatabaseDesigner.DescribeObjects(running);
        Dictionary<string,(string Name,string Kind,string Text,bool UsesRelation)> now;
        // DB クラスの名前を変えた途中などは、今のソースから DB を読めない。
        try{now=DatabaseDesigner.DescribeObjects(running with{Source=source});}
        catch(ManagementException error){return new(files,[new(files[0],1,1,error.Message)],[]);}
        var objects=new List<SourceChange>();
        foreach(var (id,item) in now){
            if(!old.TryGetValue(id,out var previous)){objects.Add(new(id,item.Name,item.Kind,"Added",item.UsesRelation));}
            else if(previous!=item){objects.Add(new(id,item.Name,item.Kind,"Changed",item.UsesRelation));}
        }
        objects.AddRange(old.Where(pair=>!now.ContainsKey(pair.Key)).Select(static pair=>new SourceChange(pair.Key,pair.Value.Name,pair.Value.Kind,"Removed",pair.Value.UsesRelation)));
        return new(files,[],[..objects.OrderBy(static item=>item.Id,StringComparer.Ordinal)]);
    }
    internal static SourceProblem[] ReadProblems(SourceSnapshot source){
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:source.Defines??[]);
        var problems=new List<SourceProblem>();
        foreach(var file in source.Files){
            if(SourceEditor.IsRelationalPath(file.Path)){
                problems.AddRange(DatabaseDesigner.RelationalProblems(file.Text).Select(item=>new SourceProblem(file.Path,item.Line,item.Column,item.Message)));
                continue;
            }
            foreach(var item in CSharpSyntaxTree.ParseText(file.Text,options).GetDiagnostics().Where(static item=>item.Severity==DiagnosticSeverity.Error)){
                var start=item.Location.GetLineSpan().StartLinePosition;
                problems.Add(new(file.Path,start.Line+1,start.Character+1,item.GetMessage()));
            }
        }
        return [..problems];
    }
    private static async Task<SourceSnapshot> ReadSourceAsync(DevelopmentProjects projects,SourceSnapshot running,CancellationToken cancellation){
        // 対象のファイルをプロジェクトで選んでいるときだけ、MSBuild に聞く。
        if(File.ReadAllText(projects.SchemaProject).Contains("<Compile",StringComparison.OrdinalIgnoreCase)){
            return (await SourceProjectService.ReadSolutionInputAsync(new(projects.SchemaProject,"net10.0"){Configuration="Debug"},cancellation).ConfigureAwait(false)).Source;
        }
        var folder=projects.SchemaDirectory;
        var files=new List<SourceFile>();
        foreach(var path in Directory.EnumerateFiles(folder,"*",new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint|FileAttributes.Hidden|FileAttributes.System})){
            var name=Path.GetRelativePath(folder,path).Replace('\\','/');
            if(name.Split('/')[0] is "bin" or "obj"||!SourceEditor.IsCSharpPath(name)&&!SourceEditor.IsRelationalPath(name)){continue;}
            files.Add(new(name,await File.ReadAllTextAsync(path,cancellation).ConfigureAwait(false)));
        }
        return running with{Files=[..files]};
    }
}
