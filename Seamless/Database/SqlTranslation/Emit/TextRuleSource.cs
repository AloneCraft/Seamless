using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Seamless.Database.SqlServer.Functions;
namespace Seamless.Database.SqlTranslation;
/// <summary>
/// 文字の比べ方を1か所に書いた型(生成する DB ごとに1つ)。
/// DB の既定の比べ方はそのまま、既定と違う列の比べ方は、照合順序の名前の付いた中の型に置く。
/// </summary>
internal sealed partial record TextRuleSource(string TypeName,string DatabaseCollation){
    public const string Name="TextRules";
    public static TextRuleSource Default{get;}=new(Name,"SQL_Latin1_General_CP1_CI_AS");
    public static TextRuleSource For(string rootNamespace,string? databaseCollation)=>
        new(rootNamespace.Length==0?Name:$"global::{rootNamespace}.{Name}",databaseCollation??Default.DatabaseCollation);
    /// <summary>その照合順序の比べ方を持つ型。</summary>
    public string Of(string collation)=>string.Equals(collation,this.DatabaseCollation,StringComparison.OrdinalIgnoreCase)
        ?this.TypeName:this.TypeName+"."+SqlCollation.Get(collation).Name;
    /// <summary>2つの文字の大小。結果は 0 と比べる。</summary>
    public string Compare(string left,string right,SqlCollation collation)=>collation switch{
        {IsBinary:true}=>$"string.CompareOrdinal({left},{right})",
        {SeparatesQuotes:true}=>$"{this.Of(collation.Name)}.Compare({left},{right})",
        _=>$"string.Compare({left},{right},{this.Of(collation.Name)}.Culture,{this.Of(collation.Name)}.Options)"
    };

    [GeneratedRegex(@"\bTextRules\.(?<name>[A-Za-z0-9]+_\w+)\.(Culture|Compare)\b",RegexOptions.CultureInvariant)]
    private static partial Regex Used{get;}
    /// <summary>生成したコードが使う比べ方の型を作る。使っていなければ null。</summary>
    public static string? Create(string rootNamespace,string? databaseCollation,IEnumerable<string> sources){
        var texts=sources.ToList();
        if(!texts.Any(static text=>text.Contains(Name+".",StringComparison.Ordinal))){return null;}
        var others=texts.SelectMany(static text=>Used.Matches(text)).Select(static match=>match.Groups["name"].Value)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var code=new StringBuilder();
        code.Append($"namespace {rootNamespace}{{\n    /// <summary>この DB の文字の比べ方。文字の比較は、すべてここの決まりを使う。</summary>\n    public static class {Name}{{\n");
        Members(databaseCollation??Default.DatabaseCollation,"        ");
        foreach(var other in others){
            code.Append($"        /// <summary>照合順序が {other} の列の比べ方。</summary>\n        public static class {other}{{\n");
            Members(other,"            ");
            code.Append("        }\n");
        }
        return code.Append("    }\n}\n").ToString();

        void Members(string collation,string indent){
            var rules=SqlCollation.Get(collation);
            if(rules.IsBinary){return;}
            code.Append($"{indent}public static readonly global::System.Globalization.CultureInfo Culture=global::System.Globalization.CultureInfo.GetCultureInfo(\"{rules.CultureName}\");\n");
            // 形の違う引用符を区別する比べ方は、CompareOptions では書けない。
            if(rules.SeparatesQuotes){
                code.Append($"{indent}public static int Compare(string? left,string? right)=>global::Seamless.Database.SqlServer.Functions.SqlCollation.Get(\"{rules.Name}\").Comparer.Compare(left,right);\n");
                return;
            }
            var options=rules.Options==CompareOptions.None?"global::System.Globalization.CompareOptions.None"
                :string.Join("|",Enum.GetValues<CompareOptions>().Where(value=>value!=CompareOptions.None&&rules.Options.HasFlag(value))
                    .Select(static value=>"global::System.Globalization.CompareOptions."+value));
            code.Append($"{indent}public const global::System.Globalization.CompareOptions Options={options};\n");
        }
    }
}
