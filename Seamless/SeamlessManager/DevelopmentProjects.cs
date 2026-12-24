namespace Seamless.Management;
/// <summary>Schema・Server・Client・Migration の 4 プロジェクトで作ったソリューションの場所。</summary>
internal sealed record DevelopmentProjects(string Root,string Name,string Solution){
    internal string SchemaDirectory=>Path.Combine(this.Root,this.Name+".Schema");
    internal string SchemaProject=>this.Project("Schema");
    internal string ServerProject=>this.Project("Server");
    internal string MigrationProject=>this.Project("Migration");
    internal string DevelopmentStore=>Path.Combine(this.Root,".seamless","test");
    private string Project(string role)=>Path.Combine(this.Root,this.Name+"."+role,this.Name+"."+role+".csproj");
    /// <summary>Schema をビルドした構成の名前。同じ構成のソースと出力を照合するために使う。</summary>
    internal string ReadConfiguration(System.Reflection.Assembly schema)=>
        System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyConfigurationAttribute>(schema)?.Configuration
            ??throw new ManagementException("BuildMismatch",this.Name+".Schema のビルド構成を確認できません。再ビルドしてください。");
    internal static DevelopmentProjects? Read(string root){
        if(!Directory.Exists(root)){return null;}
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var solutions=Directory.EnumerateFiles(root,"*.slnx").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if(solutions.Length==0){return null;}
        // DB の名前は4つのプロジェクトの名前で決まる。ソリューション名とは違ってよい。
        var found=Directory.EnumerateDirectories(root,"*.Schema").Select(folder=>Path.GetFileName(folder)[..^".Schema".Length])
            .Select(name=>new DevelopmentProjects(root,name,""))
            .Where(item=>item.Name.Length>0&&new[]{"Schema","Server","Client","Migration"}.All(role=>File.Exists(item.Project(role))))
            .Select(item=>item with{Solution=SolutionOf(item.Name,solutions)}).Where(item=>item.Solution.Length>0).ToArray();
        if(found.Length>1){throw new ManagementException("Conflict","SeamlessDB のソリューションが同じフォルダーに複数あります: "+root);}
        return found.SingleOrDefault();
    }
    // 同じ名前の .slnx を優先する。無ければ、Schema プロジェクトを含む .slnx を使う。
    private static string SolutionOf(string name,string[] solutions){
        var named=solutions.FirstOrDefault(path=>Path.GetFileNameWithoutExtension(path).Equals(name,StringComparison.OrdinalIgnoreCase));
        if(named is not null){return named;}
        var containing=solutions.Where(path=>File.ReadAllText(path).Contains(name+".Schema.csproj",StringComparison.OrdinalIgnoreCase)).ToArray();
        if(containing.Length>1){throw new ManagementException("Conflict",name+" を含むソリューションが複数あります: "+Path.GetDirectoryName(containing[0]));}
        return containing.SingleOrDefault()??"";
    }
    /// <summary>ビルド出力のフォルダーから親へたどり、所属するソリューションを探す。</summary>
    internal static DevelopmentProjects? Find(string directory){
        for(var current=new DirectoryInfo(directory);current is not null;current=current.Parent){
            if(Read(current.FullName) is{} found){return found;}
        }
        return null;
    }
}
