using Seamless.Management.Server;
namespace Management.Tests;

/// <summary>運用用の写しで開発用 DB を置き換えた後に、見本の行が入らないことを確かめる。</summary>
public sealed class DevelopmentStoreCopies:IDisposable{
    private readonly string root=Path.Combine(Path.GetTempPath(),"seamless-copy-"+Guid.NewGuid().ToString("N"));
    public void Dispose(){if(Directory.Exists(this.root)){Directory.Delete(this.root,true);}}
    private string Folder(string name){
        var path=Path.Combine(this.root,name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path,"rows"),name);
        return path;
    }
    // 見本の Server は、この名前のファイルが無い開発用 DB に見本の行を入れる。
    private static string SampleMark([System.Runtime.CompilerServices.CallerFilePath]string source=""){
        var text=File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!,"..","..","Template","SeamlessDB","SeamlessDbApp.Schema","Schema.cs"));
        return System.Text.RegularExpressions.Regex.Match(text,"application\\.StoreDirectory,\"([^\"]+)\"").Groups[1].Value;
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public void CopiedRowsAreNotMixedWithSampleRows(bool hasPrevious){
        var copy=this.Folder("copy");
        var target=Path.Combine(this.root,"test");
        // 版を出すと開発用 DB は消えるので、前の DB が無い場合もある。
        if(hasPrevious){this.Folder("test");}
        GenerationFiles.ReplaceDevelopmentStore(copy,target,Path.Combine(this.root,"previous"));
        Assert.Equal("copy",File.ReadAllText(Path.Combine(target,"rows")));
        Assert.NotEmpty(SampleMark());
        Assert.True(File.Exists(Path.Combine(target,SampleMark())));
    }

    [Fact]
    public void PreviousStoreIsKeptWhenTheCopyCannotBePlaced(){
        var target=this.Folder("test");
        Assert.Throws<DirectoryNotFoundException>(()=>GenerationFiles.ReplaceDevelopmentStore(Path.Combine(this.root,"missing"),target,Path.Combine(this.root,"previous")));
        Assert.Equal("test",File.ReadAllText(Path.Combine(target,"rows")));
    }
}
