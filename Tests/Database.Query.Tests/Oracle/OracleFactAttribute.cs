namespace Database.Verification.Tests;

public sealed class OracleFactAttribute:Xunit.FactAttribute{
    internal const string Variable="SEAMLESS_ORACLE_TEST_CONNECTION";
    public OracleFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))){
            this.Skip=Variable+"が未設定のため、実Oracle連携は未検証です。";
        }
    }
}
/// <summary>Oracle の試験は、どれも利用者 dbo を作って使う。同時には動かさない。</summary>
[CollectionDefinition(Name,DisableParallelization=true)]
public sealed class OracleCollection{
    internal const string Name="Oracle";
}
/// <summary>
/// PL/SQL の文法で文を読む道具が要る試験。環境変数に、道具の DLL の場所を入れる。道具は「dotnet 道具.dll f 文のファイル」で動かし、文の区切りは「====」だけの行。
/// 文ごとに、読めれば ok、読めなければ NG で始まる1行を返す。文法はまだリポジトリに入れていないので、無ければ飛ばす。
/// </summary>
public sealed class OracleGrammarFactAttribute:Xunit.FactAttribute{
    internal const string Variable="SEAMLESS_ORACLE_GRAMMAR_READER";
    public OracleGrammarFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))){this.Skip="PL/SQL の文法で読む道具が "+Variable+" にありません。";}
    }
}
