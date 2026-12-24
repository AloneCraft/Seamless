using Seamless.Database.SqlServer.Functions;
using Aggregates=Seamless.Database.SqlServer.Functions.AggregateFunctions;

namespace Database.SqlServer.Functions.Tests;

/// <summary>SQL Server に無い比べ方 Ordinal と _NOPAD は、後ろの空白を区別する。SQL Server の照合順序は後ろの空白を無視する。</summary>
public sealed class OrdinalText{
    [Theory]
    [InlineData("Ordinal",false)]
    [InlineData("Latin1_General_100_CI_AI_NOPAD",false)]
    [InlineData("Latin1_General_100_CI_AS_NOPAD",false)]
    [InlineData("Latin1_General_BIN2",true)]
    [InlineData("Japanese_CI_AS",true)]
    public void TrailingSpaces(string name,bool ignored){
        var collation=SqlCollation.Get(name);
        Assert.Equal(ignored,collation.IgnoresTrailingSpaces);
        Assert.Equal(ignored,SqlCompare.Compare("a","a ",collation)==0);
        Assert.Equal(ignored,collation.Comparer.Equals("a","a "));
        Assert.Equal(ignored,collation.GroupKey("a")==collation.GroupKey("a "));
    }
    /// <summary>後ろの空白のほかは、_NOPAD の無い照合順序と同じに比べる。</summary>
    [Theory]
    [InlineData("Latin1_General_100_CI_AI")]
    [InlineData("Latin1_General_100_CI_AS")]
    public void NoPadChangesOnlyTrailingSpaces(string name){
        var (rule,noPad)=(SqlCollation.Get(name),SqlCollation.Get(name+"_NOPAD"));
        string[] texts=["","a","A","á","b","か","カ","が","ｶ","ａ","ss","ß","日本"];
        foreach(var left in texts){
            foreach(var right in texts){
                Assert.Equal(SqlCompare.Compare(left,right,rule),SqlCompare.Compare(left,right,noPad));
                Assert.Equal(rule.GroupKey(left)==rule.GroupKey(right),noPad.GroupKey(left)==noPad.GroupKey(right));
            }
        }
        Assert.Equal(name.EndsWith("_AI",StringComparison.Ordinal),noPad.Compare("a","á")==0);
        Assert.True(SqlCompare.Compare("a","a ",noPad)<0);
    }
    [Fact]public void OrdinalUsesCodeUnits(){
        Assert.Same(SqlCollation.Ordinal,SqlCollation.Get("ordinal"));
        Assert.True(SqlCollation.Ordinal.Compare("Z","a")<0);
        Assert.NotEqual(0,SqlCompare.Compare("ｱ","ア",SqlCollation.Ordinal));
        Assert.Equal("a ",Aggregates.Max(["a","a "],SqlCollation.Ordinal));
        Assert.Null(SqlCompare.Compare(null,"a",SqlCollation.Ordinal));
    }
}
