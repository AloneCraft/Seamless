namespace Seamless.Management;

/// <summary>
/// Managerが自分で作る宣言の断片に使う改行。利用者の本文と既存のソースは書き換えない。
/// 既存のファイルへ差し込む断片は、そのファイルで最初に現れる改行に合わせる。改行を含まないファイルと
/// 新しく作るファイルはLFにする(OSに依存させず、同じ定義からOSごとに違うソースを作らない)。
/// </summary>
public static class SourceNewLine{
    public const string Default="\n";

    // textarea と比較欄が改行として扱うのは CRLF、CR、LF。文字列中の改ページやUnicode区切りは保つ。
    internal static string EditorLines(this string text,string newLine=Default){
        if(text.Contains('\r')){text=text.Replace("\r\n","\n",StringComparison.Ordinal).Replace('\r','\n');}
        return newLine==Default?text:text.Replace("\n",newLine,StringComparison.Ordinal);
    }

    internal static SourceSnapshot EditorLines(this SourceSnapshot source){
        SourceFile[]? files=null;
        for(var i=0;i<source.Files.Length;i++){
            var file=source.Files[i];
            var text=file.Text.EditorLines();
            if(ReferenceEquals(text,file.Text)){continue;}
            files??=source.Files.ToArray();
            files[i]=file with{Text=text};
        }
        return files is null?source:source with{Files=files};
    }

    // LFで数えた挿入位置を元のUTF-16位置へ移す。CRLF以外は長さが変わらない。
    internal static int SourceOffset(ReadOnlySpan<char> source,int position){
        if((uint)position>(uint)source.Length){return -1;}
        for(var i=0;i<position;i++){
            if(source[i]!='\r'||i+1==source.Length||source[i+1]!='\n'){continue;}
            if(++position>source.Length){return -1;}
            i++;
        }
        return position;
    }

    /// <summary>対象のファイルの本文から、差し込む断片に使う改行を決める。</summary>
    public static string Of(string? text){
        if(string.IsNullOrEmpty(text)){return Default;}
        for(var index=0;index<text.Length;index++){
            if(text[index]=='\n'){return Default;}
            if(text[index]=='\r'){return index+1<text.Length&&text[index+1]=='\n'?"\r\n":"\r";}
        }
        return Default;
    }
}
