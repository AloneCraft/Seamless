using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Shared.Database.Generation;
using Binder=Shared.Database.Generation.RelationalBinder;
using Parser=Shared.Database.Generation.RelationalParser;

namespace Test.Seamless.Database.Relational;

public sealed class RelationalBinder{
    private static readonly RelationalType I=RelationalType.Int;
    private static readonly RelationalType L=RelationalType.Long;
    private static readonly RelationalType S=RelationalType.String;
    private static readonly RelationalType D=RelationalType.Decimal;
    private static readonly RelationalType F=RelationalType.Double;
    private static readonly RelationalType B=RelationalType.Bool;
    private static readonly RelationalType Time=RelationalType.Ordered("System.DateTime");
    private static readonly RelationalType Guid=RelationalType.Other("System.Guid");

    // 見本のデータ(言語仕様の見本.md の0章)に、型を調べるための Relation と、Relation でない物を足した目録。
    private static readonly RelationalCatalog catalog=new([
        new(null,"商品",RelationalCatalogKind.Relation,Heading(("商品ID",I),("名前",S),("単価",I),("在庫数",I))),
        new(null,"顧客",RelationalCatalogKind.Relation,Heading(("顧客ID",I),("名前",S),("地域",S))),
        new(null,"注文",RelationalCatalogKind.Relation,Heading(("注文ID",I),("顧客ID",I))),
        new(null,"注文明細",RelationalCatalogKind.Relation,Heading(("注文ID",I),("行番号",I),("商品ID",I),("数量",I),("小計",L))),
        new(null,"部品構成",RelationalCatalogKind.Relation,Heading(("親部品",S),("子部品",S))),
        new(null,"値",RelationalCatalogKind.Relation,Heading(("i",I),("l",L),("d",D),("f",F),("s",S),("b",B),("t",Time),("g",Guid))),
        new("Sales","売上",RelationalCatalogKind.Relation,Heading(("注文ID",I),("金額",L))),
        new(null,"在庫履歴",RelationalCatalogKind.Table,Heading(("数量",I))),
        new(null,"手書きのビュー",RelationalCatalogKind.View,Heading(("x",I))),
    ],name=>{
        if(name=="System.Guid"){
            return Guid;
        }
        return null;
    });

    [Fact,Trait("Category","Unit")]public void Bind(){
        {
            //言語仕様2章の例。見出しと、extend・remove・matching・not matching の置き換え(言語仕様6.4)
            var result=BindText("""
                在庫切れ商品 =
                    商品
                    where 在庫数 == 0
                    project 商品ID, 名前, 在庫数
                顧客の注文(int 顧客ID) = 注文 |> where 注文.顧客ID == 顧客ID
                商品別売上 =
                    注文明細
                    join 商品
                    group 商品ID, 名前
                        数量計 = sum(数量)
                        売上   = sum(小計)
                注文のある顧客 = 顧客 |> matching 注文
                注文の無い顧客 = 顧客 |> not matching 注文
                明細と商品名 =
                    注文明細
                    join on 商品ID == 品番
                        商品
                        rename 商品ID -> 品番, 名前 -> 商品名
                    project 注文ID, 行番号, 商品名, 金額 = 単価 * 数量
                在庫金額一覧 =
                    商品
                    extend 在庫金額 = 単価 * 在庫数
                    remove 単価
                全商品を買った顧客 =
                    注文明細
                    join 注文
                    project 顧客ID, 商品ID
                    divide
                        商品
                        project 商品ID
                rec 含まれる部品 =
                    部品構成
                    union
                        含まれる部品
                        join
                            部品構成
                            rename 親部品 -> 子部品, 子部品 -> 孫部品
                        project 親部品, 子部品 = 孫部品
                """);
            Assert.Empty(result.Diagnostics);
            Assert.Equal([
                "在庫切れ商品 → 商品ID: int, 名前: string, 在庫数: int",
                "顧客の注文(int 顧客ID) → 注文ID: int, 顧客ID: int",
                "商品別売上 → 商品ID: int, 名前: string, 数量計: int, 売上: long",
                "注文のある顧客 → 顧客ID: int, 名前: string, 地域: string",
                "注文の無い顧客 → 顧客ID: int, 名前: string, 地域: string",
                "明細と商品名 → 注文ID: int, 行番号: int, 商品名: string, 金額: int",
                "在庫金額一覧 → 商品ID: int, 名前: string, 在庫数: int, 在庫金額: int",
                "全商品を買った顧客 → 顧客ID: int",
                "含まれる部品 → 親部品: string, 子部品: string",
                ],result.Declarations.Select(Describe));
            Assert.Equal([
                "Project(Filter(Scan 商品))",
                "Filter(Scan 注文)",
                "Group[2,5](Join[(2,0)](Scan 注文明細, Scan 商品))",
                "Project(Join[(0,1)](Scan 顧客, Scan 注文))",
                "Except(Scan 顧客, Project(Join[(0,1)](Scan 顧客, Scan 注文)))",
                "Project(Join on(Scan 注文明細, Rename(Scan 商品)))",
                "Project(Project(Scan 商品))",
                "Divide(Project(Join[(0,0)](Scan 注文明細, Scan 注文)), Project(Scan 商品))",
                "Recursive(Scan 部品構成, Project(Join[(1,0)](Self, Rename(Scan 部品構成))))",
                ],result.Declarations.Select(declaration=>Shape(declaration.Plan)));
        }
        {
            //式の型(言語仕様6.6)。数値は C# と同じに広げ、比較と論理は bool になる
            var result=BindText("""
                a =
                    値
                    project p = i + l, q = i * d, r = i + f, s2 = s + "x", n = -i, c = i == l && !b, o = t < t || g != g
                """);
            Assert.Empty(result.Diagnostics);
            Assert.Equal("a → p: long, q: decimal, r: double, s2: string, n: int, c: bool, o: bool",Describe(result.Declarations[0]));
        }
        {
            //集約の型(言語仕様6.3の表)とキーなしの group
            var result=BindText("""
                a =
                    値
                    group
                        件数 = count()
                        合計 = sum(i)
                        平均 = avg(i)
                        平均2 = avg(d)
                        最小 = min(t)
                        最大 = max(l)
                """);
            Assert.Empty(result.Diagnostics);
            Assert.Equal("a → 件数: long, 合計: int, 平均: double, 平均2: decimal, 最小: System.DateTime, 最大: long",Describe(result.Declarations[0]));
        }
        {
            //型の誤り
            Assert.Equal(["REL0201"],Ids(BindText("a = 値 |> project x = d + f")));
            Assert.Equal(["REL0201"],Ids(BindText("a = 値 |> project x = s + i")));
            Assert.Equal(["REL0201"],Ids(BindText("a = 値 |> where s < s")));
            Assert.Equal(["REL0201"],Ids(BindText("a = 値 |> where g < g")));
            Assert.Equal(["REL0201"],Ids(BindText("a = 値 |> where i == s")));
            Assert.Equal(["REL0201"],Ids(BindText("a = 値 |> where !i")));
            Assert.Equal(["REL0201"],Ids(BindText("a = 値 |> project x = -s")));
            Assert.Equal(["REL0201"],Ids(BindText("a = 値 |> where b && i")));
            Assert.Equal(["REL0202"],Ids(BindText("a = 値 |> where i")));
            Assert.Equal(["REL0202"],Ids(BindText("a = 注文 |> join (商品 |> project 商品ID) on 商品ID")));
            Assert.Equal(["REL0203"],Ids(BindText("a =\n    値\n    group\n        x = sum(s)\n")));
            Assert.Equal(["REL0203"],Ids(BindText("a =\n    値\n    group\n        x = avg(t)\n")));
            Assert.Equal(["REL0203"],Ids(BindText("a =\n    値\n    group\n        x = min(s)\n")));
        }
        {
            //列の名前の誤り
            var notFound=BindText("a = 商品 |> where 個数 > 0");
            Assert.Equal(["REL0102"],Ids(notFound));
            Assert.Contains("商品ID, 名前, 単価, 在庫数",notFound.Diagnostics[0].Message);
            Assert.Equal(["REL0104"],Ids(BindText("a = 商品 |> project 名前, 名前")));
            Assert.Equal(["REL0104"],Ids(BindText("a = 商品 |> extend 名前 = 単価")));
            Assert.Equal(["REL0102"],Ids(BindText("a = 商品 |> extend x = 単価, y = x")));
            Assert.Equal(["REL0104"],Ids(BindText("a = 商品 |> rename 名前 -> 単価")));
            Assert.Equal(["REL0104"],Ids(BindText("a = 商品 |> rename 名前 -> x, 名前 -> y")));
            Assert.Equal(["REL0102"],Ids(BindText("a = 商品 |> remove 個数")));
            Assert.Equal(["REL0306"],Ids(BindText("a = 注文 |> remove 注文ID, 顧客ID")));
            Assert.Equal(["REL0102"],Ids(BindText("a =\n    商品\n    group 個数\n        n = count()\n")));
            Assert.Equal(["REL0104"],Ids(BindText("a =\n    商品\n    group 名前\n        名前 = count()\n")));
            // 定義の名前と同じ名前の列(C# の行型に同じ名前のメンバーを置けない)。表の列をそのまま通すときも同じ。
            Assert.Equal(["REL0104"],Ids(BindText("在庫金額 = 商品 |> extend 在庫金額 = 単価 * 在庫数")));
            Assert.Equal(["REL0104"],Ids(BindText("名前 = 商品 |> where 在庫数 > 0")));
            Assert.Empty(BindText("在庫金額一覧 = 商品 |> extend 在庫金額 = 単価 * 在庫数").Diagnostics);
        }
        {
            //改名は同時に行う(名前の入れ替えができる)
            var result=BindText("a = 注文 |> rename 注文ID -> 顧客ID, 顧客ID -> 注文ID");
            Assert.Empty(result.Diagnostics);
            Assert.Equal("a → 顧客ID: int, 注文ID: int",Describe(result.Declarations[0]));
        }
        {
            //結合・集合演算・商の見出しの誤り
            var missingJoinKey=Assert.Single(BindText("a = 注文 |> join 商品").Diagnostics);
            Assert.Equal("REL0301",missingJoinKey.Id);
            Assert.Equal("自然結合できません。左右に同名の列がありません。",missingJoinKey.Message);
            Assert.Equal("join".Length,missingJoinKey.Span.Length);
            Assert.Equal(["REL0301"],Ids(BindText("a = 商品 |> join (顧客 |> project 商品ID = 名前)")));
            Assert.Equal("matching".Length,Assert.Single(BindText("a = 注文 |> matching 商品").Diagnostics).Span.Length);
            Assert.Equal("not matching".Length,Assert.Single(BindText("a = 注文 |> not matching 商品").Diagnostics).Span.Length);
            Assert.Equal(["REL0302"],Ids(BindText("a = 注文明細 |> join 商品 on 商品ID == 商品ID")));
            Assert.Equal(["REL0303"],Ids(BindText("a = 顧客 |> union 商品")));
            Assert.Equal(["REL0305"],Ids(BindText("a = 注文 |> divide 商品")));
            Assert.Equal(["REL0305"],Ids(BindText("a = 注文 |> divide 注文")));
            Assert.Equal(["REL0305"],Ids(BindText("a = 注文 |> divide (商品 |> project 注文ID = 名前)")));
        }
        {
            //集合演算は左右の列の並びが違ってもよい。見出しは左の並び
            var result=BindText("a = 注文 |> union (注文 |> project 顧客ID, 注文ID)");
            Assert.Empty(result.Diagnostics);
            var set=Assert.IsType<RelationalSetPlan>(result.Declarations[0].Plan);
            Assert.Equal([1,0],set.RightOrder.ToArray());
            Assert.Equal("a → 注文ID: int, 顧客ID: int",Describe(result.Declarations[0]));
        }
        {
            //総当たりは `join R on true`
            var result=BindText("a = 注文 |> join (商品 |> project 商品ID) on true");
            Assert.Empty(result.Diagnostics);
            Assert.Equal("a → 注文ID: int, 顧客ID: int, 商品ID: int",Describe(result.Declarations[0]));
        }
        {
            //読めない物・見つからない物(言語仕様1章)
            Assert.Equal(["REL0106"],Ids(BindText("a = 在庫履歴 |> where 数量 > 0")));
            Assert.Equal(["REL0106"],Ids(BindText("a = 手書きのビュー")));
            Assert.Equal(["REL0101"],Ids(BindText("a = 在庫")));
            Assert.Equal(["REL0204"],Ids(BindText("a = 商品(1)")));
        }
        {
            //関数と引数
            var result=BindText("""
                fn(long x, System.Guid y) = 値 |> where l > @x && g == @y
                gn(int z, System.Guid y) = fn(@z, @y)
                """);
            Assert.Empty(result.Diagnostics);
            var call=Assert.IsType<RelationalCallPlan>(result.Declarations[1].Plan);
            Assert.Equal("fn",call.Name);
            Assert.Equal([I,Guid],call.Arguments.Select(argument=>argument.Type));
            Assert.Equal(["REL0204"],Ids(BindText("fn(int x) = 値 |> where i == @x\ngn = fn(1L)")));
            Assert.Equal(["REL0204"],Ids(BindText("fn(int x) = 値 |> where i == @x\ngn = fn")));
            Assert.Equal(["REL0204"],Ids(BindText("fn(int x) = 値 |> where i == @x\ngn = fn(1, 2)")));
            Assert.Equal(["REL0204"],Ids(BindText("v = 値\ngn = v(1)")));
            Assert.Equal(["REL0102"],Ids(BindText("fn(int x) = 値 |> where i == @x\ngn = 値 |> join fn(i)")));
            Assert.Equal(["REL0103"],Ids(BindText("fn(int x) = 値 |> where i == @y")));
            Assert.Equal(["REL0103"],Ids(BindText("v = 値 |> where i == @x")));
            Assert.Equal(["REL0104"],Ids(BindText("fn(int x, int x) = 値")));
            Assert.Equal(["REL0105"],Ids(BindText("fn(Money x) = 値")));
            Assert.Equal(["REL0001"],Ids(BindText("fn() = 値")));
        }
        {
            //名前の重なり(言語仕様6.8)。ファイルをまたいで調べる。多重定義も許さない
            var result=BindFiles(("a.rel",null,"v = 商品\nf(int x) = 商品"),("b.rel",null,"v = 顧客\nf(int x, int y) = 商品\n商品 = 顧客"));
            Assert.Equal([("REL0104","b.rel",1),("REL0104","b.rel",2),("REL0104","b.rel",3)],result.Diagnostics.Select(diagnostic=>(diagnostic.Id,diagnostic.Path!,diagnostic.Span.Line)));
            Assert.Equal(["v","f"],result.Declarations.Select(declaration=>declaration.Name));
        }
        {
            //フォルダで決まるスキーマ。書かない名前は今のスキーマ、続いてスキーマの無い場所で探す。別のスキーマの物はスキーマを付けて書く
            var result=BindFiles(
                ("商店DB/明細.rel",null,"v = 注文 |> join Sales.v\nw = Sales.合計"),
                ("商店DB/Sales/売上.rel","Sales","v = 売上 |> project 注文ID\n合計 = 売上 |> join 注文 |> matching v\nSales.x = v"));
            Assert.Empty(result.Diagnostics);
            Assert.Equal(["v","w","Sales.v","Sales.合計","Sales.x"],result.Declarations.Select(declaration=>declaration.QualifiedName));
            var total=Assert.IsType<RelationalCallPlan>(result.Declarations[1].Plan);
            Assert.Equal(("Sales","合計"),(total.Schema,total.Name));
            Assert.Equal(["REL0001"],Ids(BindFiles(("x.rel","Sales","Other.x = 売上"))));
        }
        {
            //自分自身を使う定義と、互いに使い合う定義(言語仕様6.8)。誤りのある定義を使う定義には、重ねて診断を出さない
            Assert.Equal(["REL0304"],Ids(BindText("a = a |> where 在庫数 > 0")));
            var mutual=BindText("a = b\nb = a\nc = a");
            Assert.Equal(["REL0304"],Ids(mutual));
            Assert.Empty(mutual.Declarations);
            var failed=BindText("a = 商品 |> where 個数 > 0\nb = a\nc = 商品");
            Assert.Equal(["REL0102"],Ids(failed));
            Assert.Equal(["c"],failed.Declarations.Select(declaration=>declaration.Name));
        }
        {
            //再帰の形の決まり(言語仕様10.2)
            Assert.Equal(["REL0401"],Ids(BindText("rec f(int x) = 部品構成 |> union f(1)")));
            Assert.Equal(["REL0401"],Ids(BindText("rec a = 部品構成 |> except a")));
            Assert.Equal(["REL0401"],Ids(BindText("rec a = 部品構成 |> union 部品構成")));
            Assert.Equal(["REL0401"],Ids(BindText("rec a = 部品構成 |> union (a |> join (a |> rename 親部品 -> x, 子部品 -> y) on true |> project 親部品, 子部品)")));
            Assert.Equal(["REL0401"],Ids(BindText("rec a = 部品構成 |> join a |> union 部品構成")));
            Assert.Equal(["REL0401"],Ids(BindText("rec a = 部品構成 |> union (部品構成 |> except a)")));
            Assert.Equal(["REL0401"],Ids(BindText("rec a = 部品構成 |> union (部品構成 |> not matching a)")));
            Assert.Equal(["REL0401"],Ids(BindText("rec a =\n    部品構成\n    union\n        a\n        group 親部品, 子部品\n            n = count()\n        project 親部品, 子部品\n")));
            Assert.Equal(["REL0401"],Ids(BindText("rec a = 部品構成 |> union (a |> project 親部品, 子部品 = 子部品 + \"x\")")));
            Assert.Equal(["REL0303"],Ids(BindText("rec a = 部品構成 |> union (a |> rename 子部品 -> x)")));
        }
        {
            //回数の上限を書けば、再帰項で新しい値を作れる。再帰項の列の並びは基底にそろえる
            var result=BindText("rec(10) a = 部品構成 |> union (a |> project 子部品 = 子部品 + \"x\", 親部品)");
            Assert.Empty(result.Diagnostics);
            var recursive=Assert.IsType<RelationalRecursivePlan>(result.Declarations[0].Plan);
            Assert.Equal(10,recursive.Limit);
            Assert.Equal("Project(Project(Self))",Shape(recursive.Step));
            Assert.Equal("a → 親部品: string, 子部品: string",Describe(result.Declarations[0]));
        }
    }

    [Fact,Trait("Category","Unit")]
    public void ArgumentsTakePriorityOnlyInValueExpressions(){
        var result=BindText("""
            long 変換(long 値) = 値
            対象(long 顧客ID)
                注文 as o
                where 顧客ID == o.顧客ID
                project 顧客ID, 指定 = 顧客ID, 確認 = 変換(顧客ID)
            呼出(long 顧客ID) = 対象(顧客ID)
            """);
        Assert.Empty(result.Diagnostics);
        var projection=Assert.IsType<RelationalProjectPlan>(result.Declarations.Single(d=>d.Name=="対象").Plan);
        Assert.IsType<RelationalBoundColumn>(projection.Columns[0].Expression);
        Assert.IsType<RelationalBoundParameter>(projection.Columns[1].Expression);
        var condition=Assert.IsType<RelationalBoundBinary>(Assert.IsType<RelationalFilterPlan>(projection.Input).Condition);
        Assert.Equal(L,Assert.IsType<RelationalBoundParameter>(condition.Left).Type);
        Assert.Equal(I,Assert.IsType<RelationalBoundColumn>(condition.Right).Type);
        Assert.Equal(["REL0107"],Ids(BindText("対象(int 顧客ID) = 注文 |> where 顧客ID == @顧客ID")));
        Assert.Equal(["REL0107"],Ids(BindText("対象(int 顧客ID) = 注文 |> where 顧客ID < 顧客ID")));
        Assert.Equal(["REL0201"],Ids(BindText("対象(string 顧客ID) = 注文 |> where 顧客ID == 1")));
        Assert.NotEmpty(Parser.Parse("対象(値: int) = 注文").Diagnostics);
        Assert.NotEmpty(Parser.Parse("対象(int 値) =\n    注文").Diagnostics);
    }
    [Fact,Trait("Category","Unit")]
    public void JoinNamesFollowVisibleColumns(){
        var result=BindText("""
            自己 = 注文 as a |> join (注文 as b |> rename 顧客ID -> 客, 注文ID -> 番号) on a.顧客ID == b.客
            自然(int 顧客ID) = 注文 as o |> join 顧客 as c |> where o.顧客ID == c.顧客ID && c.顧客ID == 顧客ID
            金額表 = Sales.売上 as s |> where s.金額 > 0 |> project 注文ID |> rename 注文ID -> 番号 |> where s.番号 > 0
            左 = 注文 as o |> matching 顧客 as c |> where o.顧客ID > 0
            """);
        Assert.Empty(result.Diagnostics);
        var natural=Assert.IsType<RelationalFilterPlan>(result.Declarations.Single(d=>d.Name=="自然").Plan);
        var join=Assert.IsType<RelationalJoinPlan>(natural.Input);
        Assert.Equal((1,0),Assert.Single(join.NaturalKeys));
        var equality=Assert.IsType<RelationalBoundBinary>(Assert.IsType<RelationalBoundBinary>(natural.Condition).Left);
        Assert.Equal(1,Assert.IsType<RelationalBoundColumn>(equality.Left).Index);
        Assert.Equal(1,Assert.IsType<RelationalBoundColumn>(equality.Right).Index);
        Assert.Equal(["REL0104"],Ids(BindText("v = 注文 |> join 注文")));
        Assert.Equal(["REL0104"],Ids(BindText("v = 注文 as a |> join 顧客 as a")));
        Assert.Equal(["REL0302"],Ids(BindText("v = 注文 as a |> join 顧客 as b on a.顧客ID == b.顧客ID")));
    }
    [Theory,Trait("Category","Unit")]
    [InlineData("注文 as o |> where 注文.注文ID > 0")]
    [InlineData("注文 as o |> project 注文ID |> where o.顧客ID > 0")]
    [InlineData("注文 as o |> remove 注文ID |> where o.注文ID > 0")]
    [InlineData("注文 as o |> rename 注文ID -> 番号 |> where o.注文ID > 0")]
    [InlineData("注文 as o |> extend 値 = 注文ID |> where o.値 > 0")]
    [InlineData("注文 as o |> project 顧客ID = o.顧客ID |> where o.顧客ID > 0")]
    [InlineData("注文 as o |> matching 顧客 as c |> where c.顧客ID > 0")]
    [InlineData("注文 as o |> not matching 顧客 as c |> where c.顧客ID > 0")]
    [InlineData("注文 as o\n    group 顧客ID\n        件数 = count()\n    where o.件数 > 0")]
    public void InvisibleColumnsAreRejected(string body){
        Assert.Equal(["REL0102"],Ids(BindText("v =\n    "+body)));
    }
    private static RelationalHeading Heading(params (string Name,RelationalType Type)[]columns)=>new([..columns.Select(column=>new RelationalColumn(column.Name,column.Type))]);

    private static RelationalBindResult BindText(string text)=>BindFiles(("a.rel",null,text));

    private static RelationalBindResult BindFiles(params (string Path,string? Schema,string Text)[]files){
        var sources=new List<RelationalSourceFile>();
        foreach(var file in files){
            var parsed=Parser.Parse(file.Text);
            Assert.Empty(parsed.Diagnostics);
            sources.Add(new RelationalSourceFile(file.Path,file.Schema,parsed.File));
        }
        return Binder.Bind(catalog,sources);
    }

    private static string[]Ids(RelationalBindResult result)=>[..result.Diagnostics.Select(diagnostic=>diagnostic.Id)];

    private static string Describe(RelationalBoundDeclaration declaration){
        var name=declaration.QualifiedName;
        if(declaration.IsFunction){
            name+="("+string.Join(", ",declaration.Parameters.Select(parameter=>parameter.Type+" "+parameter.Name))+")";
        }
        return name+" → "+declaration.Heading;
    }

    private static string Shape(RelationalPlan plan){
        switch(plan){
            case RelationalScanPlan scan:
                return "Scan "+scan.Relation.QualifiedName;
            case RelationalCallPlan call:
                return "Call "+RelationalCatalog.Qualify(call.Schema,call.Name);
            case RelationalRecursiveReferencePlan:
                return "Self";
            case RelationalFilterPlan filter:
                return "Filter("+Shape(filter.Input)+")";
            case RelationalProjectPlan project:
                return "Project("+Shape(project.Input)+")";
            case RelationalRenamePlan rename:
                return "Rename("+Shape(rename.Input)+")";
            case RelationalJoinPlan join:
                if(join.Condition is not null){
                    return "Join on("+Shape(join.Left)+", "+Shape(join.Right)+")";
                }
                return "Join["+string.Join(",",join.NaturalKeys.Select(key=>"("+key.Left+","+key.Right+")"))+"]("+Shape(join.Left)+", "+Shape(join.Right)+")";
            case RelationalSetPlan set:
                return set.Operator+"("+Shape(set.Left)+", "+Shape(set.Right)+")";
            case RelationalDividePlan divide:
                return "Divide("+Shape(divide.Left)+", "+Shape(divide.Right)+")";
            case RelationalGroupPlan group:
                return "Group["+string.Join(",",group.Keys)+"]("+Shape(group.Input)+")";
            case RelationalRecursivePlan recursive:
                return "Recursive("+Shape(recursive.Base)+", "+Shape(recursive.Step)+")";
            default:
                throw new InvalidOperationException();
        }
    }
}
