using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class ソース選択範囲{
    [Fact]
    public void 改行の途中と空範囲でも両端を個別に変換した位置に一致する(){
        const string 本文="🧭\r\nA\rB\n\r\n";
        for(var i=0;i<=本文.Length;i++){
            for(var j=i;j<=本文.Length;j++){
                var 左=本文[..i].Replace("\r\n","\n",StringComparison.Ordinal).Length;
                var 右=本文[..j].Replace("\r\n","\n",StringComparison.Ordinal).Length;
                Assert.Equal((左,右-左),コードエディター.入力範囲(本文,i,j-i));
            }
        }
    }
    [Theory][InlineData("\n")][InlineData("\r\n")][InlineData("\r")]
    public void 改行とサロゲート文字を含む宣言を入力欄の範囲へ変換する(string 改行){
        var コード=string.Join(改行,new[]{"// 🧭","namespace Sample{class DatabaseGenerator{}","namespace Tables{public struct Row{","public int Id{get;init;}","}}}"});
        var スナップショット=new SourceSnapshot("1",[new("Database.cs",コード)],[]);
        var 宣言=Assert.Single(SourceStructure.Read(スナップショット).Objects);
        if(改行=="\r\n"&&Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_SOURCE_RANGE")=="1"){
            var prefix=string.Concat(Enumerable.Repeat("// abcdefghijklmnop\r\n",5000));
            var text=prefix+コード;
            var sum=0;
            ThreadMeasurement.Run("Range",()=>{
                for(var i=0;i<30;i++){sum+=コードエディター.入力範囲(text,prefix.Length+宣言.Start,宣言.Length).開始;}
            });
            Assert.True(sum>0);
        }
        var 範囲=コードエディター.入力範囲(コード,宣言.Start,宣言.Length);
        var 入力=コード.Replace("\r\n","\n",StringComparison.Ordinal).Replace('\r','\n');
        Assert.Equal(入力.IndexOf("public struct Row",StringComparison.Ordinal),範囲.開始);
        Assert.Equal("public struct Row{\npublic int Id{get;init;}\n}",入力.Substring(範囲.開始,範囲.長さ));
    }
}
