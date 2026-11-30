using System.Security.Cryptography;
using System.Text;
using Lucene.Net.Analysis.Ja;
using Lucene.Net.Analysis.Ja.Dict;
using Lucene.Net.Analysis.TokenAttributes;

namespace Seamless.Database;

/// <summary>Kuromoji の通常分割で、日本語の表記のままの語を取り出す。</summary>
public sealed class JapaneseFullTextAnalysis:FullTextAnalysis{
    private readonly UserDictionary? dictionary;

    /// <param name="userDictionary">任意の Kuromoji 補助辞書の CSV 本文。</param>
    public JapaneseFullTextAnalysis(string? userDictionary=null){
        if(!string.IsNullOrEmpty(userDictionary)){
            using var reader=new StringReader(userDictionary);
            this.dictionary=new UserDictionary(reader);
        }
        var identity=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userDictionary??"")));
        this.Version="ja-kuromoji-4.8.0-beta00018-normal-nfc-lower-v1:"+identity;
    }

    public override string Version{get;}

    public override IEnumerable<string> Analyze(string text){
        ArgumentNullException.ThrowIfNull(text);
        using var reader=new StringReader(text.Normalize(NormalizationForm.FormC).ToLowerInvariant());
        using var tokenizer=new JapaneseTokenizer(reader,this.dictionary,true,JapaneseTokenizerMode.NORMAL);
        var token=tokenizer.AddAttribute<ICharTermAttribute>();
        tokenizer.Reset();
        while(tokenizer.IncrementToken()){yield return token.ToString();}
        tokenizer.End();
    }
}
