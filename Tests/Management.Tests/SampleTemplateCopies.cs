namespace Management.Tests;

/// <summary>テンプレートの見本の定義は Samples/SchemaBenchmarks の写し。名前空間のほかが同じことを確かめる。</summary>
public sealed class SampleTemplateCopies{
    private static string Read(string path,[System.Runtime.CompilerServices.CallerFilePath]string source="")=>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!,"..","..",path)).ReplaceLineEndings("\n");
    [Theory]
    [InlineData("EdgeCase")]
    [InlineData("Enterprise")]
    [InlineData("TpcE")]
    public void TemplateCopyMatchesTheSample(string name){
        foreach(var file in new[]{name+".cs",name+".Seed.cs"}){
            var expected=Read("Samples/SchemaBenchmarks/"+file).Replace("namespace "+name,"namespace SeamlessDbApp.Schema",StringComparison.Ordinal);
            Assert.Equal(expected,Read("Template/SeamlessDB/SeamlessDbApp.Schema/"+file));
        }
    }
}
