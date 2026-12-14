using Microsoft.CodeAnalysis.CSharp;
namespace Seamless.Management;
internal static partial class DevelopmentSolution{
    // 同じファイルでも条件付きコンパイル後の C# が異なる場合がある。無効な行やコメントは定義の差に含めない。
    internal static string[] CompareInputs(SourceSnapshot debug,SourceSnapshot release){
        var differences=new List<string>();
        var left=debug.Files.ToDictionary(file=>file.Path,StringComparer.Ordinal);
        var right=release.Files.ToDictionary(file=>file.Path,StringComparer.Ordinal);
        void Only(string side,SourceSnapshot source,SourceSnapshot other){
            var symbols=(source.Defines??[]).Except(other.Defines??[],StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if(symbols.Length!=0){differences.Add(side+" のみの条件定義　"+string.Join(", ",symbols));}
        }
        Only("Debug",debug,release);Only("Release",release,debug);
        var before=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:debug.Defines??[]);
        var after=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:release.Defines??[]);
        foreach(var path in left.Keys.Union(right.Keys).Order(StringComparer.Ordinal)){
            if(!left.TryGetValue(path,out var a)){differences.Add("Release のみのファイル　"+path);continue;}
            if(!right.TryGetValue(path,out var b)){differences.Add("Debug のみのファイル　"+path);continue;}
            if(a.Text!=b.Text){throw new ManagementException("Conflict","構成の比較中にファイルが変わりました。同期して再検査してください。"+path);}
            if(!SourceEditor.IsCSharpPath(path)||!a.Text.Contains('#')){continue;}
            var original=CSharpSyntaxTree.ParseText(a.Text,before,path).GetRoot();
            var published=CSharpSyntaxTree.ParseText(b.Text,after,path).GetRoot();
            if(original.IsEquivalentTo(published)){continue;}
            var oldLines=original.DescendantTokens().Select(token=>token.GetLocation().GetLineSpan().StartLinePosition.Line+1).Distinct().ToArray();
            var newLines=published.DescendantTokens().Select(token=>token.GetLocation().GetLineSpan().StartLinePosition.Line+1).Distinct().ToArray();
            var disabled=oldLines.Except(newLines).ToArray();
            var enabled=newLines.Except(oldLines).ToArray();
            if(disabled.Length!=0){differences.Add(path+" · Debug のみの行　"+string.Join(", ",disabled));}
            if(enabled.Length!=0){differences.Add(path+" · Release のみの行　"+string.Join(", ",enabled));}
        }
        return differences.ToArray();
    }
}
