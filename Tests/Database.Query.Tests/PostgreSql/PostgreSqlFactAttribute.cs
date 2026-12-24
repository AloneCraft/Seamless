namespace Database.Verification.Tests;

public sealed class PostgreSqlFactAttribute:Xunit.FactAttribute{
    internal const string Variable="SEAMLESS_POSTGRESQL_TEST_CONNECTION";
    public PostgreSqlFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))){
            this.Skip=Variable+"が未設定のため、実PostgreSQL連携は未検証です。";
        }
    }
}
