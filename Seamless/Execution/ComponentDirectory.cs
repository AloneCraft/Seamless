using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.Execution;

/// <summary>
/// 子資源の名前から、データを置くフォルダーの名前を決める。
/// 表とスキーマの名前には、フォルダーの名前に使えない文字や、大文字と小文字だけの違いがありうる。どの OS でも同じ形にする。
/// </summary>
internal static class ComponentDirectory{
    // 後ろに付ける印を入れても、名前の上限(255)に届かない長さ。
    private const int longest=200;
    private static readonly string[] devices=["CON","PRN","AUX","NUL",..Enumerable.Range(0,10).SelectMany(static number=>new[]{"COM"+number,"LPT"+number})];
    /// <summary>parent の中の、その子資源のフォルダーの名前を返す。前に作ったフォルダーがあれば、同じ名前になる。</summary>
    internal static string Resolve(string parent,string name){
        var plain=Encode(name);
        var mark="~"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)),0,8);
        if(Encoding.UTF8.GetByteCount(plain)>longest){return Shorten(plain)+mark;}
        if(Directory.Exists(Path.Combine(parent,plain+mark))){return plain+mark;}
        if(!Directory.Exists(Path.Combine(parent,plain))){return plain;}
        // Windows は、大文字と小文字だけが違う名前を同じフォルダーとする。別の子資源のフォルダーなら、印を付けて分ける。
        var existing=Directory.EnumerateDirectories(parent,plain,new EnumerationOptions{MatchType=MatchType.Simple,MatchCasing=MatchCasing.CaseInsensitive,AttributesToSkip=0});
        return existing.Any(path=>Path.GetFileName(path)==plain)?plain:plain+mark;
    }
    private static string Encode(string name){
        var result=new StringBuilder(name.Length);
        var device=devices.Contains(name.Split('.')[0].TrimEnd(' '),StringComparer.OrdinalIgnoreCase);
        for(var index=0;index<name.Length;index++){
            var letter=name[index];
            // Windows は、名前の最後の . と空白を捨てる。
            if(letter<' '||"%\"<>|:*?/\\~".Contains(letter)||index==0&&device||index==name.Length-1&&(letter is '.' or ' ')){
                result.Append('%').Append(((int)letter).ToString("X2",global::System.Globalization.CultureInfo.InvariantCulture));
            }else{result.Append(letter);}
        }
        return result.ToString();
    }
    private static string Shorten(string text){
        var bytes=0;
        var length=0;
        foreach(var rune in text.EnumerateRunes()){
            if((bytes+=rune.Utf8SequenceLength)>longest){break;}
            length+=rune.Utf16SequenceLength;
        }
        return text[..length];
    }
}
