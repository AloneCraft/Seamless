using Xunit;
using System.Text.Json.Nodes;
using Seamless.Execution;
namespace Seamless.TestKit;
/// <summary>
/// リポジトリに置いた見本の保存（SavedSamples/format-保存形式の番号/net大きい版/）を探し、写す。
/// 見本は、置いたら変えない。保存形式の番号を上げたときと、使う .NET の大きい版を上げたときに、<see cref="Write"/> の命令で新しいフォルダーを足す。
/// </summary>
public static class SavedSampleFiles{
    /// <summary>見本を作る命令。試験の DLL の後に、この名前と、SavedSamples のフォルダーを渡す。</summary>
    public const string WriteCommand="write-saved-samples";
    private const string FolderName="SavedSamples";
    private const string DotnetPrefix="net";
    private static string FormatFolder(string root)=>Path.Combine(root,"format-"+SavedFormat.CurrentNumber);
    /// <summary>今の保存形式の見本がある、.NET の大きい版。1つもなければ例外にする。</summary>
    public static int[] Versions(){
        var folder=FormatFolder(Path.Combine(AppContext.BaseDirectory,FolderName));
        var versions=Directory.GetDirectories(folder).Select(static path=>int.Parse(Path.GetFileName(path).AsSpan(DotnetPrefix.Length))).Order().ToArray();
        if(versions.Length==0){
            throw new InvalidDataException($"保存形式 {SavedFormat.CurrentNumber} の見本がありません。場所: {folder}");
        }else{
            return versions;
        }
    }
    /// <summary>見本を一時フォルダーへ写して渡し、終わったら消す。</summary>
    public static void WithCopy(int dotnet,Action<string> check){
        CheckRuntime();
        var root=Path.Combine(TestPath.Root,"saved-samples-"+Guid.NewGuid().ToString("N"));
        try{
            Copy(Path.Combine(FormatFolder(Path.Combine(AppContext.BaseDirectory,FolderName)),DotnetPrefix+dotnet),root);
            foreach(var store in Directory.GetFiles(root,"store.json",SearchOption.AllDirectories)){
                Assert.Equal(dotnet,(int)JsonNode.Parse(File.ReadAllText(store))!["Saved"]!["Dotnet"]!);
            }
            check(root);
        }finally{
            Directory.Delete(root,true);
        }
    }
    /// <summary>違う大きい版の .NET で流しているつもりの試験が、元の版のまま通らないようにする。</summary>
    private static void CheckRuntime(){
        if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DOTNET") is {Length:>0} expected){
            Assert.Equal(expected,Environment.Version.Major.ToString());
        }else{
        }
    }
    /// <summary>今の版の見本を作る。手で命令したときだけ使う。同じ版の見本があれば、書き換えずに例外にする。</summary>
    public static int Write(string root,Action<string> write){
        var folder=Path.Combine(FormatFolder(Path.GetFullPath(root)),DotnetPrefix+Environment.Version.Major);
        if(Directory.Exists(folder)){
            throw new InvalidOperationException($"この版の見本はもうあります。置いた見本は書き換えません。場所: {folder}");
        }else{
        }
        Directory.CreateDirectory(folder);
        write(folder);
        Console.WriteLine(folder);
        return 0;
    }
    private static void Copy(string from,string to){
        Directory.CreateDirectory(to);
        foreach(var file in Directory.EnumerateFiles(from)){
            File.Copy(file,Path.Combine(to,Path.GetFileName(file)));
        }
        foreach(var child in Directory.EnumerateDirectories(from)){
            Copy(child,Path.Combine(to,Path.GetFileName(child)));
        }
    }
}
