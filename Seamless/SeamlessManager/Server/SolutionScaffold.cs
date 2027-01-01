using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Seamless.Management.Server;
/// <summary>SeamlessDB を作る場所の状態。Database は、作成済みのときの DB の名前。</summary>
internal sealed record ScaffoldState(string Folder,string SolutionName,string? Database,string? Reason);
/// <summary>開いているソリューションやフォルダーの中へ、テンプレートから4プロジェクトを作る。両 IDE で使う。</summary>
internal static partial class SolutionScaffold{
    [GeneratedRegex(@"^[\p{L}_][\p{L}\p{N}_]*(\.[\p{L}_][\p{L}\p{N}_]*)*$")]
    private static partial Regex ProjectName();

    internal static ScaffoldState Inspect(string folder){
        folder=Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if(!Directory.Exists(folder)){throw new ManagementException("NotFound","フォルダーが見つかりません: "+folder);}
        var solutions=Directory.GetFiles(folder,"*.slnx");
        var solutionName=solutions.Length==1?Path.GetFileNameWithoutExtension(solutions[0]):Path.GetFileName(folder);
        if(DevelopmentProjects.Read(folder) is{} projects){return new(folder,Path.GetFileNameWithoutExtension(projects.Solution),projects.Name,null);}
        var options=new EnumerationOptions{RecurseSubdirectories=true,MaxRecursionDepth=3,IgnoreInaccessible=true};
        var reason=solutions.Length>1?"ソリューションが複数あるフォルダーには作れません。"
            :Directory.GetFiles(folder,"*.sln").Any(path=>path.EndsWith(".sln",StringComparison.OrdinalIgnoreCase))?"古い形式の .sln があるフォルダーには作れません。.slnx に変えるか、別の場所に作ってください。"
            :solutions.Length==1&&XDocument.Load(solutions[0]).Descendants("Project").Any()||Directory.EnumerateFiles(folder,"*.*proj",options).Any(path=>!path.StartsWith(Path.Combine(folder,".seamless")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                ?"ほかのプロジェクトがある場所には作れません。SeamlessDB の共通設定が、ほかのプロジェクトにも効くためです。空のソリューションかフォルダーを使ってください。"
                :null;
        return new(folder,solutionName,null,reason);
    }
    /// <summary>sample はテンプレートの見本の指定(none・item・edgecase・enterprise)。作った DB の名前を返す。同じ名前のファイルがあるときは何も変えない。途中で失敗したときは、足した分だけを戻す。</summary>
    internal static async Task<string> CreateAsync(string folder,string name,string sample,CancellationToken cancellation){
        var state=Inspect(folder);
        if(state.Database is not null){throw new ManagementException("Conflict","このソリューションには SeamlessDB があります。");}
        if(state.Reason is not null){throw new ManagementException("Conflict",state.Reason);}
        if(!ProjectName().IsMatch(name)){throw new ManagementException("InvalidRequest","DB の名前は、文字か _ で始め、文字・数字・_・. だけを使ってください。");}
        folder=state.Folder;
        var work=Path.Combine(folder,".seamless");
        var createdWork=!Directory.Exists(work);
        try{
            await using var staging=new WorkFolder(folder,"new");
            await SolutionCommands.DotnetAsync(["new","seamlessdb","-n",name,"-o",staging.DirectoryPath,"--sample",sample],folder,
                "作れませんでした。SeamlessDB のテンプレートが入っているか確認してください。",cancellation).ConfigureAwait(false);
            Place(staging.DirectoryPath,folder,state.SolutionName,name);
            return name;
        }finally{
            if(createdWork){RemoveEmptyWork(work);}
        }
    }
    /// <summary>IDE などが作業用のフォルダーをつかんでいて消せなくても、空のフォルダーが残るだけなので、作った結果は変えない。</summary>
    internal static void RemoveEmptyWork(string work){
        try{
            if(Directory.Exists(work)&&!Directory.EnumerateFileSystemEntries(work).Any()){Directory.Delete(work);}
        }catch(Exception error)when(error is IOException or UnauthorizedAccessException){
            System.Diagnostics.Trace.TraceWarning("作業用のフォルダーを片付けられませんでした: "+work+" "+error.Message);
        }
    }
    private static void Place(string staging,string folder,string solutionName,string name){
        var template=Path.Combine(staging,name+".slnx");
        var solution=Path.Combine(folder,solutionName+".slnx");
        // ソリューション名と同じ名前が要るファイルは、移す前に合わせる。
        var tasks=Path.Combine(staging,".vscode","tasks.json");
        if(File.Exists(tasks)){File.WriteAllText(tasks,File.ReadAllText(tasks).Replace("\""+name+".slnx\"","\""+solutionName+".slnx\"",StringComparison.Ordinal));}
        var launch=Path.Combine(staging,name+".slnLaunch");
        if(name!=solutionName&&File.Exists(launch)){File.Move(launch,Path.Combine(staging,solutionName+".slnLaunch"));}
        var existing=File.Exists(solution)?File.ReadAllBytes(solution):null;
        var merged=existing is null?null:Merge(XDocument.Load(solution),XDocument.Load(template));
        if(merged is not null){File.Delete(template);}
        else if(name!=solutionName){File.Move(template,Path.Combine(staging,solutionName+".slnx"));}
        var files=Directory.GetFiles(staging,"*",SearchOption.AllDirectories).Select(path=>Path.GetRelativePath(staging,path)).ToArray();
        var clashes=files.Where(file=>File.Exists(Path.Combine(folder,file))||Directory.Exists(Path.Combine(folder,file))).ToArray();
        if(clashes.Length>0){
            throw new ManagementException("Conflict","同じ名前のファイルがあるので作りませんでした: "+string.Join("、",clashes.Take(10)));
        }
        var placed=new List<string>();
        var folders=new List<string>();
        try{
            foreach(var file in files){
                var target=Path.Combine(folder,file);
                for(var parent=Path.GetDirectoryName(target)!;!Directory.Exists(parent);parent=Path.GetDirectoryName(parent)!){folders.Add(parent);}
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(Path.Combine(staging,file),target);
                placed.Add(target);
            }
            if(merged is not null){File.WriteAllText(solution,merged.ToString()+Environment.NewLine,new UTF8Encoding(false));}
        }catch{
            foreach(var file in placed){File.Delete(file);}
            foreach(var parent in folders.Distinct().OrderByDescending(path=>path.Length)){
                if(Directory.Exists(parent)&&!Directory.EnumerateFileSystemEntries(parent).Any()){Directory.Delete(parent);}
            }
            if(existing is not null){File.WriteAllBytes(solution,existing);}
            throw;
        }
    }
    // 今あるソリューションの中身は残し、構成(Production を含む)と4プロジェクトを足す。
    private static XDocument Merge(XDocument existing,XDocument template){
        var root=existing.Root!;
        var added=template.Root!.Element("Configurations")!;
        if(root.Element("Configurations") is not{} current){root.AddFirst(new XElement(added));}
        else{
            var named=current.Elements("BuildType").Select(item=>(string?)item.Attribute("Name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // 構成の指定が1つも無いときは Debug と Release が暗黙なので、足すときに書き出す。
            current.Add(added.Elements("BuildType").Where(item=>!named.Contains((string?)item.Attribute("Name"))).Select(item=>new XElement(item)));
        }
        root.Add(template.Root.Elements("Project").Select(item=>new XElement(item)));
        return existing;
    }
}
