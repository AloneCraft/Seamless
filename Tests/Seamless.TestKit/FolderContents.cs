using System;
using System.IO;
using System.Text;
namespace Seamless.TestKit;
/// <summary>フォルダーの中の全部のファイルの、名前と更新時刻と中身。何も変わっていないことを確かめるために使う。</summary>
public static class FolderContents{
    public static string Read(string directory){
        var paths=Directory.GetFileSystemEntries(directory,"*",SearchOption.AllDirectories);
        Array.Sort(paths,StringComparer.Ordinal);
        var text=new StringBuilder();
        foreach(var path in paths){
            text.Append(path);
            if(File.Exists(path)){
                text.Append(' ').Append(File.GetLastWriteTimeUtc(path).Ticks).Append(' ').Append(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
            }else{
            }
            text.AppendLine();
        }
        return text.ToString();
    }
}
