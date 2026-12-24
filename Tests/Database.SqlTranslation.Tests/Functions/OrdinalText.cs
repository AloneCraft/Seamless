using Seamless.Database.SqlServer.Functions;
using Aggregates=Seamless.Database.SqlServer.Functions.AggregateFunctions;

namespace Database.SqlServer.Functions.Tests;

/// <summary>SQL Server に無い比べ方 Ordinal は、後ろの空白と大文字小文字を区別する。SQL Server の照合順序は今までどおり後ろの空白を無視する。</summary>
public sealed class OrdinalText{
    [Theory]
    [InlineData("Ordinal",false)]
    [InlineData("Latin1_General_BIN2",true)]
    [InlineData("Japanese_CI_AS",true)]
    public void TrailingSpaces(string name,bool ignored){
        var collation=SqlCollation.Get(name);
        Assert.Equal(ignored,collation.IgnoresTrailingSpaces);
        Assert.Equal(ignored,SqlCompare.Compare("a","a ",collation)==0);
        Assert.Equal(ignored,collation.Comparer.Equals("a","a "));
        Assert.Equal(ignored,collation.GroupKey("a")==collation.GroupKey("a "));
    }
    [Fact]public void OrdinalUsesCodeUnits(){
        Assert.Same(SqlCollation.Ordinal,SqlCollation.Get("ordinal"));
        Assert.True(SqlCollation.Ordinal.Compare("Z","a")<0);
        Assert.NotEqual(0,SqlCompare.Compare("ｱ","ア",SqlCollation.Ordinal));
        Assert.Equal("a ",Aggregates.Max(["a","a "],SqlCollation.Ordinal));
        Assert.Null(SqlCompare.Compare(null,"a",SqlCollation.Ordinal));
    }
}
