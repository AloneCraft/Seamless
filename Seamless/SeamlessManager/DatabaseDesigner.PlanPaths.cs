namespace Seamless.Management;

public static partial class DatabaseDesigner{
    private static string? ResolvePlanSourcePath(SourceSnapshot source,string recordedPath)=>
        ResolvePlanSourceFile(source,recordedPath)?.Path.Replace('\\','/');

    /// <summary>
    /// 記録パスを、正規化した相対パスの完全一致または絶対パスの一意な全体suffixで保存ソースへ対応付ける。
    /// ファイルIOは行わず、曖昧な対応はnullを返す。メソッドhash・caller・範囲は呼出側で別途照合する。
    /// </summary>
    public static SourceFile? ResolvePlanSourceFile(SourceSnapshot source,string recordedPath){
        var path=recordedPath.Replace('\\','/');
        foreach(var range in path.AsSpan().Split('/')){
            if(path.AsSpan()[range] is "." or ".."){return null;}
        }
        var windows=path.StartsWith("//",StringComparison.Ordinal)
            ||path.Length>=3&&char.IsAsciiLetter(path[0])&&path[1]==':'&&path[2]=='/';
        var absolute=windows||path.StartsWith("/",StringComparison.Ordinal);
        var comparison=windows?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
        SourceFile? match=null;
        foreach(var file in source.Files){
            var start=path.Length-file.Path.Length;
            if(absolute?start<=0||path[start-1]!='/':start!=0){continue;}
            if(!path.AsSpan(start).Equals(file.Path.Replace('\\','/'),comparison)){continue;}
            if(match is not null){return null;}
            match=file;
        }
        return match;
    }
}
