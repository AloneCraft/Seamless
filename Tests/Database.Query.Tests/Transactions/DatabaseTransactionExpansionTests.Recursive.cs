using Microsoft.CodeAnalysis;
namespace Seamless.Database.Transactions.Tests;

// ビュー(IReader への拡張メンバー)の本体で Set.Recursive を使う形。設計: Document/関係代数言語/言語仕様.md の「再帰」。
// 自分の名前を書く再帰は取り込みが止まらず FLINQ007 になるので、再帰は Set.Recursive で書く。
public sealed partial class DatabaseTransactionExpansionTests{
    // 表 Items の行 (Key,Value) を辺 Key→Value とみなした到達。基底は Items、変わらない入力として Items を1回だけ読む。
    [Theory]
    [InlineData("LinqStep","static (d,e)=>System.Linq.Enumerable.Join(d,e,static a=>a.Value,static x=>x.Key,static (a,x)=>new Item(a.Key,x.Value))")]
    // 1回分の式の戻り値は IEnumerable なので、中の Set.Join は FLinq が System.Linq へ下げてから書き写す。
    [InlineData("SetStep","static (d,e)=>d.Join(e,static a=>a.Value,static x=>x.Key,static (a,x)=>new Item(a.Key,x.Value))")]
    public void RecursiveViewExpandsWithoutRuntimeFallback(string shape,string step){
        var body="Seamless.Linq.Set.Recursive(q.Items,q.Items,"+step+").Select(static i=>new Row(i.Key,i.Value))";
        var name="RecursiveView"+shape;
        var(diagnostics,generated)=this.GenerateAllowingErrors(InlineFailureSource(false,body),name);
        var report=string.Join(Environment.NewLine,diagnostics.Select(static item=>item.ToString()));
        Assert.False(diagnostics.Any(static item=>item.Id is "FLINQ007" or "FLINQ002"),report);
        Assert.DoesNotContain(generated,static text=>text.Contains("UnsupportedLinqExpansion(",StringComparison.Ordinal));
        // ビューの本体を呼び出し側へ取り込み、部品の呼び出しをそのまま残す。
        Assert.Contains(generated,static text=>text.Contains("InterceptsLocationAttribute(",StringComparison.Ordinal)
            &&text.Contains("global::Seamless.Linq.Set.Recursive",StringComparison.Ordinal));
    }

    // 基底や入力(ISet を受け取る引数)に書いた Set の演算は、System.Linq へ下げられないので、Set の公開メソッドの呼び出しとして残す
    // (2026-12-06 利用者の決定 A')。基底と入力は列挙ごとに1回しか読まないので、最適化を受けなくても速さはほとんど変わらない。
    [Theory]
    [InlineData("Select","q.Items.Select(static i=>new Item(i.Key,i.Value))","global::Seamless.Linq.Set.Select(")]
    [InlineData("WhereSelect","q.Items.Where(static i=>i.Key>0).Select(static i=>new Item(i.Key,i.Value))","global::Seamless.Linq.Set.Select(")]
    public void SetOperationInRecursiveSeedIsKeptAsSetCall(string shape,string seed,string kept){
        var body="Seamless.Linq.Set.Recursive("+seed+",q.Items,static (d,e)=>System.Linq.Enumerable.Join(d,e,static a=>a.Value,static x=>x.Key,static (a,x)=>new Item(a.Key,x.Value))).Select(static i=>new Row(i.Key,i.Value))";
        var name="RecursiveSeed"+shape;
        var(diagnostics,generated)=this.GenerateAllowingErrors(InlineFailureSource(false,body),name);
        var report=string.Join(Environment.NewLine,diagnostics.Select(static item=>item.ToString()));
        Assert.False(diagnostics.Any(static item=>item.Id is "FLINQ007" or "FLINQ002"),report);
        Assert.DoesNotContain(generated,static text=>text.Contains("UnsupportedLinqExpansion(",StringComparison.Ordinal));
        Assert.Contains(generated,text=>text.Contains("InterceptsLocationAttribute(",StringComparison.Ordinal)
            &&text.Contains(kept,StringComparison.Ordinal));
    }

    // 守り: ラムダの中では、ISet を受け取る引数でも Set の呼び出しとして残さない(行ごとに実行時の集合の計算になるため)。FLINQ007 のまま。
    [Fact]
    public void SetOperationInIsetArgumentInsideLambdaStaysCompileError(){
        var body="q.Items.Where(i=>Seamless.Linq.Set.Recursive(q.Others.Where(static o=>o.Key<0),static d=>d).Count==0).Select(static i=>new Row(i.Key,i.Value))";
        var(diagnostics,generated)=this.GenerateAllowingErrors(InlineFailureSource(false,body),"RecursiveSeedInLambda");
        var report=string.Join(Environment.NewLine,diagnostics.Select(static item=>item.ToString()));
        Assert.True(diagnostics.Any(static item=>item.Id=="FLINQ007"),report);
        Assert.DoesNotContain(generated,static text=>text.Contains("UnsupportedLinqExpansion(",StringComparison.Ordinal));
    }
}
