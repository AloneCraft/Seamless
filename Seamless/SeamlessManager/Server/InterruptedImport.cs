namespace Seamless.Management.Server;
/// <summary>行の取り込みが途中で終わった跡(作業フォルダーと置きかけの定義)の確認と片付け。</summary>
internal static class InterruptedImport{
    private static string Work(DevelopmentProjects projects)=>Path.Combine(projects.Root,".seamless");
    /// <summary>取り込みの間だけ持つ鍵。動いている取り込みを、途中で止まったものと取り違えないために使う。</summary>
    internal static FileStream Lock(DevelopmentProjects projects){
        Directory.CreateDirectory(Work(projects));
        return new(Path.Combine(Work(projects),"import.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
    }
    /// <summary>片付ける物。DB が1つも置かれておらず、作業フォルダーが残っているときだけ返す。</summary>
    internal static string[] Find(DevelopmentProjects projects){
        if(!Directory.Exists(Work(projects))){return [];}
        var stages=Directory.GetDirectories(Work(projects),"import-*");
        var generations=new SolutionGenerations(projects.Root);
        if(stages.Length==0||generations.Current is not null||Directory.Exists(projects.DevelopmentStore)){return [];}
        try{using var _=Lock(projects);}
        catch(IOException){return [];}
        var imported=Path.Combine(projects.SchemaDirectory,"Imported.cs");
        string[] found=[..File.Exists(imported)?[imported]:Array.Empty<string>(),..stages,
            ..Directory.Exists(generations.DirectoryPath)?[generations.DirectoryPath]:Array.Empty<string>()];
        return [..found.Select(path=>Path.GetRelativePath(projects.Root,path))];
    }
    internal static void Discard(DevelopmentProjects projects){
        var found=Find(projects);
        if(found.Length==0){throw new ManagementException("Conflict","片付けるものはありません。");}
        using var _=Lock(projects);
        foreach(var path in found.Select(item=>Path.Combine(projects.Root,item))){
            SourceWorkspace.CheckLinks(path);
            if(Directory.Exists(path)){Directory.Delete(path,true);}
            else{File.Delete(path);}
        }
    }
}
