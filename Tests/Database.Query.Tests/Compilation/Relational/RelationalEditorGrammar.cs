using System.Text.Json;
using System.Text.RegularExpressions;
using Token=Shared.Database.Generation.RelationalToken;
using TokenKind=Shared.Database.Generation.RelationalTokenKind;
namespace Test.Seamless.Database.Relational;

// 連携設計の段階6：エディター用の色分けの定義(tools/vscode-rel)が、字句の部品(RelationalLexer・RelationalToken)とずれていないかを確かめる。
// 色分けそのものは VS Code・Visual Studio が TextMate の正規表現で行うので、ここでは同じ正規表現を .NET で動かして確かめる。
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class RelationalEditorGrammar{
    private static readonly string Root=FindRoot();

    private static string FindRoot(){
        for(var directory=new DirectoryInfo(AppContext.BaseDirectory);directory is not null;directory=directory.Parent){
            if(File.Exists(Path.Combine(directory.FullName,"tools","vscode-rel","syntaxes","rel.tmLanguage.json"))){
                return Path.Combine(directory.FullName,"tools","vscode-rel");
            }
        }
        throw new InvalidOperationException("tools/vscode-rel が見つからない");
    }

    private static JsonElement Grammar()=>JsonDocument.Parse(File.ReadAllText(Path.Combine(Root,"syntaxes","rel.tmLanguage.json"))).RootElement;

    private static Regex Pattern(string name)=>new(Grammar().GetProperty("repository").GetProperty(name).GetProperty("match").GetString()!);

    [Fact]
    public void KeywordsAreTheLexerKeywords(){
        // 予約語(色分けの keywords と constants)は、字句の部品が予約語として読む語とちょうど同じ。
        var lexer=Enum.GetValues<TokenKind>().Where(static kind=>kind>=TokenKind.Rec&&kind<=TokenKind.Null)
            .Select(static kind=>kind.ToString().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        Assert.All(lexer,static word=>Assert.True(Token.TryGetKeyword(word,out _),word));
        var listed=new global::System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach(var name in new[]{"keywords","constants"}){
            var text=Grammar().GetProperty("repository").GetProperty(name).GetProperty("match").GetString()!;
            var words=Regex.Match(text,@"\(\?:([a-z|]+)\)").Groups[1].Value.Split('|');
            listed.UnionWith(words);
        }
        Assert.Equal(lexer.Order(StringComparer.Ordinal),listed.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EveryPatternCompiles(){
        // VS Code・Visual Studio は Oniguruma の正規表現。使っている書き方(\p{…}・先読み・後読み)は .NET でも同じ意味なので、.NET で読めるかを確かめる。
        var patterns=new List<string>();
        void Collect(JsonElement element){
            if(element.ValueKind==JsonValueKind.Object){
                foreach(var property in element.EnumerateObject()){
                    if(property.Name is "match" or "begin" or "end"&&property.Value.ValueKind==JsonValueKind.String){
                        patterns.Add(property.Value.GetString()!);
                    }else{
                        Collect(property.Value);
                    }
                }
            }else if(element.ValueKind==JsonValueKind.Array){
                foreach(var item in element.EnumerateArray()){
                    Collect(item);
                }
            }
        }
        Collect(Grammar());
        Assert.True(patterns.Count>=15,patterns.Count.ToString());
        Assert.All(patterns,static pattern=>_=new Regex(pattern,RegexOptions.Multiline));
    }

    [Fact]
    public void KeywordsDoNotMatchInsideNames(){
        var keywords=Pattern("keywords");
        Assert.Equal(["where"],keywords.Matches("    where 在庫数 == 0").Select(static match=>match.Value));
        Assert.Equal(["join","on"],keywords.Matches("    join on 商品ID == 品番").Select(static match=>match.Value));
        // 日本語や英字の名前に続く・含まれる予約語の字は、予約語ではない(字句の部品と同じ境目)。
        Assert.Empty(keywords.Matches("在庫where 名前join groups union_2 _rec"));
        var definition=new Regex(Grammar().GetProperty("repository").GetProperty("definition").GetProperty("match").GetString()!,RegexOptions.Multiline);
        Assert.Equal("在庫切れ商品",definition.Match("在庫切れ商品 =").Groups[5].Value);
        Assert.Equal("顧客の注文",definition.Match("顧客の注文(顧客ID: int) =").Groups[5].Value);
        var recursive=definition.Match("rec(100) 含まれる部品 =");
        Assert.Equal(("rec","100","含まれる部品"),(recursive.Groups[1].Value,recursive.Groups[3].Value,recursive.Groups[5].Value));
        // 字下げした行(段)は定義ではない。
        Assert.DoesNotMatch(definition,"    where 在庫数 == 0");
        Assert.Equal("@顧客ID",Pattern("parameters").Match("where 顧客ID == @顧客ID").Value);
        Assert.Equal(["10","1.5m","3L"],Pattern("numbers").Matches("10 + 1.5m + 3L + 品番2").Select(static match=>match.Value));
        Assert.Equal(["sum"],Pattern("aggregates").Matches("売上 = sum(小計) + sum値").Select(static match=>match.Value));
    }

    [Fact]
    public void PackageRegistersTheGrammar(){
        var package=JsonDocument.Parse(File.ReadAllText(Path.Combine(Root,"package.json"))).RootElement;
        var language=package.GetProperty("contributes").GetProperty("languages")[0];
        var grammar=package.GetProperty("contributes").GetProperty("grammars")[0];
        Assert.Equal([".rel"],language.GetProperty("extensions").EnumerateArray().Select(static item=>item.GetString()));
        Assert.Equal(language.GetProperty("id").GetString(),grammar.GetProperty("language").GetString());
        Assert.Equal(Grammar().GetProperty("scopeName").GetString(),grammar.GetProperty("scopeName").GetString());
        Assert.True(File.Exists(Path.Combine(Root,grammar.GetProperty("path").GetString()!)));
        Assert.True(File.Exists(Path.Combine(Root,language.GetProperty("configuration").GetString()!)));
        // Visual Studio は文法の fileTypes で .rel のファイルに当てる。
        Assert.Equal(["rel"],Grammar().GetProperty("fileTypes").EnumerateArray().Select(static item=>item.GetString()));
    }
}
