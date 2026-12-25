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
