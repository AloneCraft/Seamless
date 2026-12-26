using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
namespace Seamless.Database.SqlServer.Functions;
/// <summary>
/// 照合順序。文字列の比較・検索・大文字小文字の変換と、varchar の文字コードを決める。
/// 名前の末尾(_CI/_CS、_AI/_AS、_KS、_WS、_BIN/_BIN2、_UTF8)から比較の仕方を作る。
/// 扱える言語は Latin1_General と SQL_Latin1_General_CP1(コードページ1252)、Japanese(932)だけで、ほかは 448 のエラーにする。
/// ほかに、SQL Server には無い <see cref="Ordinal"/> と、末尾の _NOPAD(後ろの空白の違いを区別する。varchar の文字コードは UTF-8)がある。
/// </summary>
/// <remarks>
/// SQL_ で始まる照合順序の varchar は、本物では SQL 独自の並び順を使う。ここでは Windows の照合順序と同じ比較で代用している。
/// 記号(ハイフンなど)を含む文字列の大小が本物と違うことがある(等しいかどうかは変わらない)。
/// 末尾の _NOPAD は MySQL の utf8mb4_0900_ で始まる照合順序に合わせた物。
/// 形の違う引用符(" と “ など)は、MySQL でも SQL Server でも別の文字である。.NET はアクセントの違いとするので、アクセントを無視する _AI と、並び順も合わせる _NOPAD では、別の文字として比べる。
/// </remarks>
public sealed class SqlCollation{
    private sealed class CollatedComparer(SqlCollation collation):StringComparer{
        public override int Compare(string? left,string? right){
            if(left is null){return right is null?0:-1;}
            if(right is null){return 1;}
            return collation.Compare(collation.Significant(left),collation.Significant(right));
        }
        public override bool Equals(string? left,string? right)=>this.Compare(left,right)==0;
        public override int GetHashCode(string value)=>StringComparer.Ordinal.GetHashCode(collation.GroupKey(value)!);
    }
    private static readonly ConcurrentDictionary<string,SqlCollation> cache=new(StringComparer.OrdinalIgnoreCase);
    private readonly CompareInfo compareInfo;
    private readonly CultureInfo culture;
    // 形の違う引用符。.NET は ' や " のアクセント違いとして比べる。並びは MySQL と同じ。
    internal const string SingleQuotes="‘’‚‛׳";
    internal const string DoubleQuotes="“”„‟⹂〝〞〟״";
    private static readonly SearchValues<char> otherQuotes=SearchValues.Create(SingleQuotes+DoubleQuotes);
    /// <summary>形の違う引用符を別の文字とするか。.NET の比べ方と違うので、CultureInfo と CompareOptions だけでは同じ答えにならない。</summary>
    internal bool SeparatesQuotes{get;}
    private SqlCollation(string name){
        this.Comparer=new CollatedComparer(this);
        if(name.Equals("Ordinal",StringComparison.OrdinalIgnoreCase)){
            (this.Name,this.culture,this.CodePage,this.IsBinary,this.KeepsSurrogatePairs)=("Ordinal",CultureInfo.InvariantCulture,65001,true,true);
            this.compareInfo=this.culture.CompareInfo;
            return;
        }
        var upper=name.ToUpperInvariant();
        // 同じものを使い回すので、名前は呼び方によらず SQL Server のつづりにする。
        this.Name=string.Join('_',upper.Split('_').Select(static part=>part is "LATIN1" or "GENERAL" or "JAPANESE" or "BUSHU" or "KAKUSU" or "UNICODE"?part[0]+part[1..].ToLowerInvariant():part));
        string cultureName;
        if(upper.StartsWith("JAPANESE",StringComparison.Ordinal)){
            cultureName="ja-JP";
            this.CodePage=932;
        }else if(upper.StartsWith("LATIN1_GENERAL",StringComparison.Ordinal)||upper.StartsWith("SQL_LATIN1_GENERAL_CP1_",StringComparison.Ordinal)){
            cultureName="en-US";
            this.CodePage=1252;
        }else{
            throw new SqlFunctionException($"Invalid collation '{name}'.",448);
        }
        var keepsTrailingSpaces=upper.EndsWith("_NOPAD",StringComparison.Ordinal);
        if(upper.Contains("_UTF8",StringComparison.Ordinal)||keepsTrailingSpaces){
            this.CodePage=65001;
        }
        this.culture=CultureInfo.GetCultureInfo(cultureName);
        this.compareInfo=this.culture.CompareInfo;
        this.IsBinary=upper.Contains("_BIN",StringComparison.Ordinal);
        this.KeepsSurrogatePairs=keepsTrailingSpaces||upper.Contains("_SC",StringComparison.Ordinal)||upper.Contains("_140_",StringComparison.Ordinal);
        this.SplitsLastCharacter=!this.IsBinary&&(upper.Contains("_100_",StringComparison.Ordinal)||upper.Contains("_140_",StringComparison.Ordinal));
        var options=CompareOptions.None;
        if(upper.Contains("_CI",StringComparison.Ordinal)){
            options|=CompareOptions.IgnoreCase;
        }
        if(upper.Contains("_AI",StringComparison.Ordinal)){
            options|=CompareOptions.IgnoreNonSpace;
        }
        if(!upper.Contains("_KS",StringComparison.Ordinal)){
            options|=CompareOptions.IgnoreKanaType;
        }
        if(!upper.Contains("_WS",StringComparison.Ordinal)){
            options|=CompareOptions.IgnoreWidth;
        }
        this.Options=options;
        this.IgnoresTrailingSpaces=!keepsTrailingSpaces;
        this.SeparatesQuotes=keepsTrailingSpaces||options.HasFlag(CompareOptions.IgnoreNonSpace);
    }
    internal string CultureName=>this.culture.Name;
    /// <summary>照合順序の名前。大文字と小文字は SQL Server の一覧と同じ。</summary>
    public string Name{get;}
    /// <summary>C# クエリの比較・結合・グループ化・並べ替えに使う比較器。</summary>
    public StringComparer Comparer{get;}
    /// <summary>varchar・char・text の文字コード。</summary>
    public int CodePage{get;}
    /// <summary>_BIN・_BIN2 のとき true。比較は UTF-16 の符号単位の順になる。</summary>
    public bool IsBinary{get;}
    /// <summary>LIKE で、絵文字など符号の単位を2つ使う文字を1文字と数えるか。</summary>
    internal bool KeepsSurrogatePairs{get;}
    /// <summary>LIKE の「文字と最後の %」だけの型が、値の文字と、それに付く濁点などの間で切れても合うか。</summary>
    internal bool SplitsLastCharacter{get;}
    /// <summary>大文字と小文字を区別して、同じ文字か。</summary>
    internal bool SameLetter(string left,string right)=>this.compareInfo.Compare(left,right,this.Options&~CompareOptions.IgnoreCase)==0;
    /// <summary>等しいか、どちらが大きいかを決めるときに、後ろの空白の違いを無視するか。SQL Server の照合順序はすべて無視する。</summary>
    public bool IgnoresTrailingSpaces{get;}
    /// <summary>文字の比較の仕方。<see cref="IsBinary"/> のときは使わない。</summary>
    public CompareOptions Options{get;}
    /// <summary>名前から照合順序を得る。同じ名前には同じものを返す。</summary>
    public static SqlCollation Get(string name)=>cache.GetOrAdd(name,static key=>new SqlCollation(key));
    /// <summary>SQL Server を既定の設定で入れたときの照合順序。</summary>
    public static SqlCollation Default{get;}=Get("SQL_Latin1_General_CP1_CI_AS");
    /// <summary>文字の符号単位の順に比べ、後ろの空白の違いも区別する。SQL Server には無く、PostgreSQL などから取り込んだ列に使う。</summary>
    public static SqlCollation Ordinal{get;}=Get("Ordinal");
    /// <summary>varchar の文字コード。</summary>
    public Encoding Encoding{
        get{
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(this.CodePage);
        }
    }
    /// <summary>varchar の文字コードで、表せない文字や1文字にならないバイト列を例外にするもの。</summary>
    public Encoding StrictEncoding{
        get{
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(this.CodePage,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
        }
    }
    /// <summary>2つの文字列を比べる。末尾の空白は無視しない(比較演算子での扱いは呼び出し側が決める)。</summary>
    public int Compare(string left,string right){
        if(this.IsBinary){
            return string.CompareOrdinal(left,right);
        }
        return this.compareInfo.Compare(this.WithQuotes(left),this.WithQuotes(right),this.Options);
    }
    // 形の違う引用符を、元の引用符のすぐ後ろに並ぶ別の文字として比べるための形。U+FFFF は、どの文字よりも後ろに並ぶ。
    private string WithQuotes(string text){
        if(!this.SeparatesQuotes||!text.AsSpan().ContainsAny(otherQuotes)){return text;}
        var result=new StringBuilder(text.Length+8);
        foreach(var letter in text){
            if(SingleQuotes.IndexOf(letter) is>=0 and var single){result.Append('\'').Append('\uFFFF').Append((char)('1'+single));}
            else if(DoubleQuotes.IndexOf(letter) is>=0 and var other){result.Append('"').Append('\uFFFF').Append((char)('1'+other));}
            else{result.Append(letter);}
        }
        return result.ToString();
    }
    // 大小と等しさを決める部分。後ろの空白を無視する照合順序では、それを除く。
    internal string Significant(string text)=>this.IgnoresTrailingSpaces?text.TrimEnd(' '):text;
    /// <summary>text の startIndex 以降で value が最初に現れる位置と、一致した長さ。無ければ -1。</summary>
    public int IndexOf(string text,string value,int startIndex,out int matchLength){
        if(this.IsBinary){
            var index=text.IndexOf(value,startIndex,StringComparison.Ordinal);
            matchLength=value.Length;
            return index;
        }
        var checksQuotes=this.SeparatesQuotes&&(text.AsSpan().ContainsAny(otherQuotes)||value.AsSpan().ContainsAny(otherQuotes));
        while(true){
            var position=this.compareInfo.IndexOf(text.AsSpan(startIndex),value.AsSpan(),this.Options,out matchLength);
            if(position<0){
                return -1;
            }
            position+=startIndex;
            // 形の違う引用符で一致した所は飛ばす。
            if(!checksQuotes||this.Compare(text.Substring(position,matchLength),value)==0){
                return position;
            }
            startIndex=position+1;
        }
    }
    /// <summary>
    /// GROUP BY・DISTINCT・結合のキーに使う形。この照合順序で等しい文字列(大文字小文字の違い、末尾の空白など)は同じ値になる。
    /// </summary>
    public string? GroupKey(string? text){
        if(text is null){
            return null;
        }
        if(this.IsBinary){
            return this.Significant(text);
        }
        return Convert.ToHexString(this.GetEqualitySortKey(text));
    }
    // この照合順序の等価比較と同じ末尾空白の規則で、保存できるキーを作る。NULL は呼び出し側で扱う。
    internal byte[] GetEqualitySortKey(string text){
        var trimmed=this.Significant(text);
        if(!this.IsBinary){
            return this.compareInfo.GetSortKey(this.WithQuotes(trimmed),this.Options).KeyData;
        }
        // Ordinal は UTF-16 コード単位を比べる。Encoding の代替文字変換を通すと、異なる入力が同じキーになる。
        var bytes=new byte[checked(trimmed.Length*sizeof(char))];
        for(var index=0;index<trimmed.Length;index++){
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index*sizeof(char)),trimmed[index]);
        }
        return bytes;
    }
    internal string EqualitySortKeyVersion=>this.IsBinary?"utf16le-v1":
        FormattableString.Invariant($"{(this.SeparatesQuotes?"v2":"v1")}/{this.compareInfo.Version.FullVersion}/{this.compareInfo.Version.SortId:D}");
    /// <summary>大文字へ変換する。言語はこの照合順序の言語。</summary>
    public string ToUpper(string text)=>this.culture.TextInfo.ToUpper(text);
    /// <summary>小文字へ変換する。言語はこの照合順序の言語。</summary>
    public string ToLower(string text)=>this.culture.TextInfo.ToLower(text);
    /// <inheritdoc/>
    public override string ToString()=>this.Name;
}
