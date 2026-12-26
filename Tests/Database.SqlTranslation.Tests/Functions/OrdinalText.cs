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
    /// <summary>後ろの空白と引用符のほかは、_NOPAD の無い照合順序と同じに比べる。</summary>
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
    /// <summary>_NOPAD は、形の違う引用符を別の文字とする。等しさ、並び、検索、キーが同じ決まりになる。</summary>
    [Theory]
    [InlineData("Latin1_General_100_CI_AI_NOPAD")]
    [InlineData("Latin1_General_100_CI_AS_NOPAD")]
    [InlineData("Latin1_General_100_CS_AS_KS_WS_NOPAD")]
    [InlineData("Japanese_CS_AS_WS_NOPAD")]
    public void QuotesAreDifferentLetters(string name){
        var rule=SqlCollation.Get(name);
        // MySQL 8.4 の utf8mb4_0900_ で始まる照合順序の順。
        string[] ordered=[".","'","'a","'z","'亜","‘","‘‘","‘a","’","‚","‛","‹","\"","\"a","\"亜","“","“a","”","„","‟","⹂","〝","〞","〟","«","(","a","a'","a‘","a’","b"];
        for(var left=0;left<ordered.Length;left++){
            for(var right=0;right<ordered.Length;right++){
                Assert.Equal(Math.Sign(left.CompareTo(right)),Math.Sign(rule.Compare(ordered[left],ordered[right])));
                Assert.Equal(left==right,rule.GroupKey(ordered[left])==rule.GroupKey(ordered[right]));
            }
        }
        // 検索は、同じ形の引用符だけを見つける。
        Assert.Equal((3,1),(rule.IndexOf("a‘b'c’","'",0,out var length),length));
        Assert.Equal((3,2),(rule.IndexOf("'b’‘b‘c","‘b",0,out length),length));
        Assert.Equal(-1,rule.IndexOf("“a”","\"a",0,out _));
        Assert.Equal(-1,rule.IndexOf("\"a\"","”",0,out _));
    }
    /// <summary>SQL Server の実物も、アクセントを無視する照合順序で、形の違う引用符を別の文字とする。</summary>
    [Fact]public void QuotesOfSqlServerAreDifferentLetters(){
        var (noAccent,accent)=(SqlCollation.Get("Latin1_General_100_CI_AI"),SqlCollation.Get("Latin1_General_100_CI_AS"));
        Assert.True(noAccent.Compare("'","‘")<0);
        Assert.Equal(-1,noAccent.IndexOf("‘","'",0,out _));
        Assert.True(accent.Compare("'","‘")<0&&accent.Compare("‘","'b")<0);
        // 全角とアクセントの違いは、_NOPAD でも元のまま無視する。
        var noPad=SqlCollation.Get("Latin1_General_100_CI_AI_NOPAD");
        Assert.Equal((0,1,2),(noPad.Compare("＇É“","'e“"),noPad.IndexOf("“‘É","‘e",0,out var length),length));
    }
    [Fact]public void OrdinalUsesCodeUnits(){
        Assert.Same(SqlCollation.Ordinal,SqlCollation.Get("ordinal"));
        Assert.True(SqlCollation.Ordinal.Compare("Z","a")<0);
        Assert.NotEqual(0,SqlCompare.Compare("ｱ","ア",SqlCollation.Ordinal));
        Assert.Equal("a ",Aggregates.Max(["a","a "],SqlCollation.Ordinal));
        Assert.Null(SqlCompare.Compare(null,"a",SqlCollation.Ordinal));
    }
}
