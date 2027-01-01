namespace Seamless.Management;

public sealed record SourceProjectOpenRequest(string Path,string TargetFramework=""){
    public string Configuration{get;init;}="Debug";
}
public sealed record SourceProjectFile(string Path,string FullPath);
public sealed record SourceProjectBinding(string ProjectPath,SourceProjectFile[] Files){
    public string Configuration{get;init;}="Debug";
}
public sealed record SourceBuildDependency(string Name,string Version,string Path,string Sha256,bool Shared);
public sealed record SourceProjectBuild(string ProjectId,string DefinitionId,long DraftRevision,long BaseVersion,string DefinitionHash,string SourceHash,
    string AssemblyPath,string AssemblySha256,string PdbSha256,Guid ModuleVersionId,SourceBuildDependency[] Dependencies){
    public string BundleHash{get;init;}="";
    // テスト・明示適用中に検査元を特定する。運用世代に開発機のファイルを要求しない。
    internal SourceProjectBinding? DevelopmentProject{get;init;}
    /// <summary>Portable PDB の C# コンパイル設定。JIT の最適化状態とは分けて扱う。</summary>
    public bool? CompilerOptimized{get;init;}
}
public sealed record ImportedSourceBuild(SourceProjectBuild Build,DateTimeOffset ImportedAt);
