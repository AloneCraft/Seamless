using System.Globalization;
namespace Seamless.Management;
/// <summary>ソリューションの generations フォルダー。数字のフォルダーが運用用の版で、最も大きい番号が現行。</summary>
internal sealed record SolutionGenerations(string Root){
    internal const string StoreFolder="Store";
    internal const string SourceFolder="Source";
    internal const string ReferenceFolder="Reference";
    internal string DirectoryPath=>Path.Combine(this.Root,"generations");
    internal string PathOf(int number)=>Path.Combine(this.DirectoryPath,number.ToString(CultureInfo.InvariantCulture));
    /// <summary>作成中の版。名前を数字だけに変えた時点で公開が確定する。</summary>
    internal string StagingOf(int number)=>this.PathOf(number)+".tmp";
    internal string StoreOf(int number)=>Path.Combine(this.PathOf(number),StoreFolder);
    internal int[] Numbers{get{
        if(!Directory.Exists(this.DirectoryPath)){return [];}
        return [..Directory.EnumerateDirectories(this.DirectoryPath).Select(path=>Number(Path.GetFileName(path))).OfType<int>()];
    }}
    internal int? Current{get{
        var numbers=this.Numbers;
        if(numbers.Length==0){return null;}
        return numbers.Max();
    }}
    internal int Candidate=>(this.Current??0)+1;
    internal static int? Number(string name)=>int.TryParse(name,NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value>0&&
        value.ToString(CultureInfo.InvariantCulture)==name?value:null;
    /// <summary>ビルドが DLL 名に使う候補番号を書く。番号の正本はフォルダー名で、このファイルは作り直せる。</summary>
    internal void WriteCandidate(){
        Directory.CreateDirectory(this.DirectoryPath);
        SourceWorkspace.Atomic(Path.Combine(this.DirectoryPath,"Candidate.props"),
            "<Project>\n  <PropertyGroup>\n    <SeamlessGeneration>"+this.Candidate.ToString(CultureInfo.InvariantCulture)+"</SeamlessGeneration>\n  </PropertyGroup>\n</Project>\n");
    }
}
