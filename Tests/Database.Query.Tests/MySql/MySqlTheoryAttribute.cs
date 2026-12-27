namespace Database.Verification.Tests.MySql;

public sealed class MySqlTheoryAttribute:Xunit.TheoryAttribute{
    public MySqlTheoryAttribute(){this.Skip=new MySqlFactAttribute().Skip;}
}
