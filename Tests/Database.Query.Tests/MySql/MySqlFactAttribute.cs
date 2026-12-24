namespace Database.Verification.Tests.MySql;

public sealed class MySqlFactAttribute:Xunit.FactAttribute{
    internal const string Variable="SEAMLESS_MYSQL_TEST_CONNECTION";
    public MySqlFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))){
            this.Skip=Variable+"が未設定のため、実MySQL連携は未検証です。";
        }
    }
}
