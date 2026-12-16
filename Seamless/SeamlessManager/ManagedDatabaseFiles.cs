namespace Seamless.Management;

/// <summary>
/// Manager が管理する DB のソースの並び。先頭が Manager のエディタが作る主ファイル(<c>DB名.cs</c>)で、
/// 残りは VS Code で足した追加ファイル。Manager が書き換えるのは主ファイルだけ。
/// 設計：Document/refactoring-designs/20261126-DB定義の複数ファイル化とデータベースイベント.md。
/// </summary>
internal static class ManagedDatabaseFiles{
    internal const int MaximumExtraFiles=255;
    internal const int MaximumExtraFileBytes=1<<20;

    /// <summary>入口の型が <c>DB名.DatabaseContainer</c> のとき、その DB 名。</summary>
    internal static string? Name(Definition definition)=>
        definition.Kind==DefinitionKind.Database&&definition.EntryType.Split('.') is [var name,DatabaseDesigner.ContainerClassName]&&DatabaseDesigner.IsManagedDatabaseName(name)?name:null;

    /// <summary>主ファイルが先頭にあり、残りがすべて追加ファイルとして正しい並び。</summary>
    internal static bool HasLayout(Definition definition)=>Name(definition) is{} name&&HasLayout(definition.Source.Files,name);

    internal static bool HasLayout(IReadOnlyList<SourceFile> files,string name){
        if(files.Count==0||files[0].Path!=name+".cs"){return false;}
        for(var i=1;i<files.Count;i++){if(!IsExtraPath(name,files[i].Path)){return false;}}
        return true;
    }

    internal static SourceFile Primary(Definition definition)=>HasLayout(definition)?definition.Source.Files[0]
        :throw new InvalidOperationException("DBの主ファイルがありません。"+definition.Id);

    internal static SourceFile[] Extras(Definition definition)=>HasLayout(definition)?definition.Source.Files[1..]:[];

    internal static Definition WithPrimaryText(Definition definition,string text){
        var primary=Primary(definition);
        return definition with{Source=definition.Source with{Files=[primary with{Text=text},..definition.Source.Files[1..]]}};
    }

    /// <summary>パスが一致するファイルの本文だけを差し替え、ほかのファイルと並びはそのまま残す。</summary>
    internal static Definition ReplaceFile(Definition definition,SourceFile file,string text)=>
        definition with{Source=definition.Source with{Files=definition.Source.Files.Select(item=>item.Path==file.Path?item with{Text=text}:item).ToArray()}};

    internal static Definition WithExtras(Definition definition,IReadOnlyList<SourceFile> extras){
        var primary=Primary(definition);
        return definition with{Source=definition.Source with{Files=[primary,..extras]}};
    }

    /// <summary>追加ファイルのパスとして使えるか。<c>/</c> 区切りの相対パスで、拡張子は <c>.cs</c> または <c>.rel</c>。</summary>
    internal static bool IsExtraPath(string name,string path){
        if(path.Length is 0 or >260||path==name+".cs"||!(SourceEditor.IsCSharpPath(path)||SourceEditor.IsRelationalPath(path))||path.Contains('\\')){return false;}
        var parts=path.Split('/');
        for(var i=0;i<parts.Length;i++){
            var part=parts[i];
            if(part.Length==0||part is "." or ".."||part.EndsWith(' ')||part.EndsWith('.')||part.Any(c=>char.IsControl(c)||"<>:\"|?*".Contains(c))){return false;}
            if(i<parts.Length-1&&IsSkippedDirectory(part)){return false;}
        }
        return true;
    }

    internal static bool SameExtras(IReadOnlyList<SourceFile> first,IReadOnlyList<SourceFile> second)=>
        first.SequenceEqual(second);

    internal static void SortExtras(Span<SourceFile> files)=>files.Sort(static (left,right)=>string.CompareOrdinal(left.Path,right.Path));

    /// <summary>下書きのフォルダから追加ファイルを読む。並びはパスの序数順。</summary>
    internal static SourceFile[] Read(string directory,string name){
        if(!Directory.Exists(directory)){return [];}
        var root=Path.GetFullPath(directory);
        var files=new List<SourceFile>();
        Visit(root);
        var result=files.ToArray();
        SortExtras(result);
        return result;

        void Visit(string current){
            SourceWorkspace.CheckLinks(current);
            foreach(var file in Directory.EnumerateFiles(current)){
                var relative=Path.GetRelativePath(root,file).Replace('\\','/');
                if(relative==name+".cs"||!IsExtraPath(name,relative)){continue;}
                SourceWorkspace.CheckLinks(file);
                var info=new FileInfo(file);
                if(info.Length>MaximumExtraFileBytes){throw new ManagementException("Limit","追加ファイルが大きすぎます(1 MiBまで)。"+file);}
                if(files.Count>=MaximumExtraFiles){throw new ManagementException("Limit","追加ファイルが多すぎます("+MaximumExtraFiles+"個まで)。"+directory);}
                files.Add(new(relative,File.ReadAllText(file,new System.Text.UTF8Encoding(false,true))));
            }
            foreach(var child in Directory.EnumerateDirectories(current)){
                if(IsSkippedDirectory(Path.GetFileName(child))){continue;}
                Visit(child);
            }
        }
    }

    /// <summary>フォルダに無い追加ファイルだけを書き出す。既にあるファイルは上書きしない。</summary>
    internal static void WriteMissing(string directory,IReadOnlyList<SourceFile> extras){
        foreach(var extra in extras){
            var path=Target(directory,extra.Path);
            if(File.Exists(path)){continue;}
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            SourceWorkspace.Atomic(path,extra.Text);
        }
    }

    /// <summary>中身が <paramref name="expected"/> と同じ追加ファイルを消し、空になったフォルダも消す。</summary>
    internal static void RemoveUnchanged(string directory,IReadOnlyList<SourceFile> expected){
        foreach(var extra in expected){
            var path=Target(directory,extra.Path);
            if(!File.Exists(path)||File.ReadAllText(path)!=extra.Text){continue;}
            File.Delete(path);
            for(var parent=Path.GetDirectoryName(path)!;!SamePath(parent,directory)&&Directory.Exists(parent)&&!Directory.EnumerateFileSystemEntries(parent).Any();parent=Path.GetDirectoryName(parent)!){
                try{Directory.Delete(parent);}catch(IOException){break;}
            }
        }
    }

    private static string Target(string directory,string relative){
        var path=Path.GetFullPath(Path.Combine(directory,relative.Replace('/',Path.DirectorySeparatorChar)));
        var root=Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        if(!path.StartsWith(root,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)){
            throw new ManagementException("Validation","追加ファイルのパスが下書きのフォルダの外を指しています。"+relative);
        }
        SourceWorkspace.CheckLinks(path);
        return path;
    }

    private static bool SamePath(string first,string second)=>string.Equals(Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar),Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar),
        OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);

    private static bool IsSkippedDirectory(string name)=>name.StartsWith('.')||name.Equals("users",StringComparison.OrdinalIgnoreCase)||
        name.Equals("bin",StringComparison.OrdinalIgnoreCase)||name.Equals("obj",StringComparison.OrdinalIgnoreCase);
}
