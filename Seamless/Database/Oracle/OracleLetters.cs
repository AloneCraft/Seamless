using System.Globalization;
using System.Text;

namespace Seamless.Database.Oracle;

/// <summary>
/// C# が「見た目の1文字」と数える、2つ以上の文字の並び(か と、別の文字として書いた濁点など)の決まり。
/// Oracle の LIKE は、こういう並びを1文字ずつに分けて比べる。答えを C# の <see cref="SqlServer.Functions.SqlLike"/> にそろえるために使う。
/// 決まりの表は、動いている .NET に1文字ずつ聞いて作る。C# と Oracle で、いつも同じ表になる。
/// </summary>
internal static class OracleLetters{
    // 前か後ろの文字と1つになる文字が、1つも無い範囲。正規表現は範囲の数だけ遅くなるので、英字・かな・漢字だけで先に見分け、残りを細かく見分ける。
    // 絵文字と、U+20000 からの漢字は、別に足す。
    private const string common=@"\0001-\02FF\3000-\3029\3030-\3098\309B-\A66E\FF00-\FF9D";
    private const string plain=common+@"\0370-\0482\048A-\0588\2010-\2027\2030-\205E\2070-\20CF\2100-\2BFF\AC00-\D7A3\FFA0-\FFEF";
    private const string pairs=@"\D83C\DC00-\D83C\DFFA\D83D\DC00-\D83E\DEFF\D840\DC00-\D87F\DFFF";
    // 前の文字に付く文字、字母、後ろの文字に付く文字。
    private const string joining="ESZVTP";
    private static readonly Lazy<(int First,int Last,char Kind)[]> kinds=new(Read);

    /// <summary>1文字ずつに分けると C# と答えが変わりうる文字が、値にあるという条件。NULL には不明を返す。</summary>
    /// <param name="text">値の式。</param>
    /// <param name="keepsPairs">絵文字を1文字と数える照合順序か。そのときは、絵文字のある値も選ぶ。</param>
    internal static string Special(string text,bool keepsPairs)=>"("+Outside(text,common)+" AND "+Outside(text,plain+(keepsPairs?"":pairs))+")";
    private static string Outside(string text,string ranges)=>"REGEXP_LIKE("+text+" COLLATE BINARY,UNISTR('[^"+ranges+"]'))";
    /// <summary>ほかの文字と1つになる文字が、あるか。</summary>
    internal static bool Joins(string text){
        foreach(var rune in text.EnumerateRunes()){
            if(joining.Contains(Kind(rune.Value),StringComparison.Ordinal)){return true;}
        }
        return false;
    }
    private static char Kind(int point){
        foreach(var (first,last,kind) in kinds.Value){
            if(point<=last){return point>=first?kind:'-';}
        }
        return '-';
    }
    /// <summary>補助の関数が使う表。始まり6桁、終わり6桁、種類1文字の並びを、番号の順につないだ PL/SQL の定数。</summary>
    internal static string Table()=>string.Join("\n        ||",kinds.Value.Chunk(80).Select(static part=>"'"+string.Concat(part.Select(static item=>FormattableString.Invariant($"{item.First:X6}{item.Last:X6}{item.Kind}")))+"'"));
    /// <summary>ほかの文字と1つになる文字の全部。試験で使う。</summary>
    internal static IEnumerable<string> Joining()=>kinds.Value.Where(static item=>joining.Contains(item.Kind,StringComparison.Ordinal))
        .SelectMany(static item=>Enumerable.Range(item.First,item.Last-item.First+1)).Select(char.ConvertFromUtf32);

    private static (int First,int Last,char Kind)[] Read(){
        var result=new List<(int First,int Last,char Kind)>();
        // 1つになる決まりのある文字は、この2つの範囲だけにある。
        foreach(var point in Enumerable.Range(0,0x20000).Concat(Enumerable.Range(0xE0000,0x1000))){
            // ハングルの1万字あまりは、番号から計算で決まる。
            if(point is>=0xAC00 and<=0xD7A3 or>=0xD800 and<=0xDFFF){continue;}
            var kind=Ask(char.ConvertFromUtf32(point));
            if(kind=='-'){continue;}
            if(result.Count>0&&result[^1].Last==point-1&&result[^1].Kind==kind){result[^1]=result[^1] with{Last=point};}
            else{result.Add((point,point,kind));}
        }
        return [..result];
    }
    // E と S は前の文字に付く(E だけは、絵文字とつなぐ印の間にも入れる)、Z はつなぐ印、P は後ろの文字に付く、X は絵文字、L・V・T はハングルの字母、R は国旗の文字、C は制御文字。
    private static char Ask(string letter){
        if(Joined("a"+letter)){return letter=="\u200D"?'Z':Joined("\u00A9"+letter+"\u200D\u00A9")?'E':'S';}
        if(Joined(letter+"a")){return 'P';}
        if(Joined("\u00A9\u200D"+letter)){return 'X';}
        if(Joined("\u1161"+letter)){return Joined("\u11A8"+letter)?'T':'V';}
        if(Joined("\u1100"+letter)){return 'L';}
        if(Joined("\U0001F1E6"+letter)){return 'R';}
        return Joined(letter+"\u0301")?'-':'C';

        static bool Joined(string text)=>StringInfo.GetNextTextElementLength(text)==text.Length;
    }
}
