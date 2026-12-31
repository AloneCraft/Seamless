using System.Collections;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Test.SourceGenerator;

/// <summary>
/// LINQ を含むメソッドを生成器に通し、生成コードがコンパイルでき、結果が生成器を通さない System.Linq と同じになることを確かめる。
/// 生成器は「LINQ を含むメソッドの呼び出し」を置き換えるので、静的でないクラスのメソッドと、それを呼ぶクラスを組にする。
/// </summary>
// 確かめる側の LINQ は置き換えない。置き換えると、調べる生成器の結果で生成器を調べることになる。
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class LinqExpansionResultTests{
    private const string Declarations="""
        using System;
        using System.Collections.Generic;
        using System.Linq;
        public sealed class Row{public string Name="";public string? Other;public int N;}
        public sealed class Node{
            public int V;public Node[] Children=[];
            public static readonly Node Root=new(){V=1,Children=[new(){V=2,Children=[new(){V=3}]},new(){V=4}]};
        }

        """;
    // 生成器の置き換えは、名前空間を許可した組み立てでだけ有効になる。
    private static readonly CSharpParseOptions Options=GeneratorTestHelpers.ParseOptions.WithFeatures([new("InterceptorsNamespaces","Intercept")]);
    private const string Parameters="string text,string[] names,IEnumerable<string> seq,Row[] rows";

    // CharEnumerator はクラスなので、struct に限った列挙子の型引数へ渡せない。
    [Theory]
    [InlineData("text.Where(c=>c=='l').ToArray()")]
    [InlineData("text.Where(c=>c>'l').Select(c=>c+1).Sum()")]
    [InlineData("text.All(char.IsAscii)")]
    [InlineData("(names[0]+text).Where(c=>c!='l').Count()")]
    [InlineData("names.Where(v=>v.Any(c=>c=='a')).ToArray()")]
    [InlineData("names.SelectMany(v=>v).Where(c=>c!='b').ToArray()")]
    public void StringSourcesKeepTheirResult(string query)=>AssertSameResult(query);

    // グループの最小と最大は、null を飛ばし、NaN をどの数よりも小さいとみなす。大小の演算子がない型も比べる。
    [Theory]
    [InlineData("new(int K,double V)[]{(1,double.NaN),(1,2),(2,3),(2,double.NaN),(2,1),(3,double.NaN),(4,0.0),(4,-0.0)}")]
    [InlineData("new(int K,float V)[]{(1,float.NaN),(1,2),(2,3),(2,float.NaN),(2,1),(3,float.NaN)}")]
    [InlineData("new(int K,int? V)[]{(1,null),(1,5),(1,3),(2,4),(2,null),(3,null)}")]
    [InlineData("new(int K,double? V)[]{(1,null),(1,double.NaN),(1,3),(2,4),(2,null),(3,null)}")]
    [InlineData("new(int K,string? V)[]{(1,null),(1,\"b\"),(1,\"a\"),(2,\"c\"),(2,null),(3,null)}")]
    [InlineData("new(int K,DateTime V)[]{(1,new(5)),(1,new(3)),(1,new(9))}")]
    [InlineData("new(int K,bool V)[]{(1,true),(1,false),(2,true)}")]
    [InlineData("new(int K,long V)[]{(1,-5),(1,long.MaxValue),(2,0)}")]
    public void GroupMinimumsAndMaximumsMatchLinq(string values)=>
        AssertSameResult(values+".GroupBy(v=>v.K).Select(g=>(g.Key,g.Min(v=>v.V),g.Max(v=>v.V))).ToArray()");

    // メソッドの名前だけを渡す所は、条件式の枝でも、型引数を書いても、非公開でも、同じデリゲートになる。名前が別の名前の先頭と同じでも混ざらない。
    private const string Groups="""
        private static int Sum(Row row)=>row.N%2;
        private static readonly Func<Row,int> SumOf=row=>row.N;
        private static T Generic<T>(T value)=>value;
        public static T PublicGeneric<T>(T value)=>value;
        private static int Taken;
        public sealed class Counter(int step){public int Add(Row row)=>row.N+step;}
        private static Counter Next(){Taken++;return new(Taken);}
        """;
    [Theory]
    [InlineData("rows.DistinctBy(rows.Length>2?Sum:SumOf).Count()")]
    [InlineData("rows.DistinctBy(rows.Length>9?Sum:SumOf).Count()")]
    [InlineData("rows.DistinctBy(row=>row.N>0?Sum(row):SumOf(row)).Count()")]
    [InlineData("rows.Select(row=>row.N>1?Sum:SumOf).Count()")]
    [InlineData("rows.DistinctBy(Generic<Row>).Count()")]
    [InlineData("rows.DistinctBy(PublicGeneric<Row>).Count()")]
    [InlineData("rows.DistinctBy(Generic).Select(Generic<object>).Count()")]
    [InlineData("rows.Join(rows,Generic<Row>,Target.Generic<Row>,(a,b)=>a.N+b.N).ToArray()")]
    [InlineData("rows.DistinctBy((Func<Row,int>)Sum).Count()")]
    [InlineData("rows.Select(Next().Add).ToArray().Concat([Taken]).ToArray()")]
    [InlineData("rows.Select(row=>Generic(row.N)+Generic<int>(row.N)).ToArray()")]
    public void MethodNamesBecomeTheSameDelegate(string query)=>AssertSameResult(query,Groups);

    // 複数の文を持つラムダが匿名型を返しても、後の段から要素を読める。
    [Theory]
    [InlineData("rows.Select(row=>{var n=row.N+1;return new{row.Name,n};}).Where(v=>v.n>1).Select(v=>v.Name+v.n).ToArray()")]
    [InlineData("rows.Select(row=>{var n=row.N+1;return new{n};}).Select(v=>{var m=v.n*2;return new{m,v};}).Select(v=>v.m+v.v.n).ToArray()")]
    [InlineData("rows.Select(row=>{var made=new{row.Name,n=row.N};return made;}).Where(v=>v.n>0).Select(v=>v.Name).ToArray()")]
    [InlineData("rows.Select(row=>{if(row.N>1){return new{row.Name,n=0};}return new{Name=\"x\",n=row.N};}).Select(v=>v.Name+v.n).ToArray()")]
    [InlineData("rows.Select(row=>{try{if(row.N>1){throw new Exception(\"e\");}return new{n=row.N};}catch(Exception e){return new{n=-e.Message.Length};}}).Select(v=>v.n).ToArray()")]
    [InlineData("rows.DistinctBy(row=>{var n=row.N%2;return new{n,Big=row.N>9};}).Select(row=>row.N).ToArray()")]
    [InlineData("rows.Join(rows,row=>{var n=row.N;return new{n,row.Name};},row=>{var n=row.N;return new{n,row.Name};},(a,b)=>a.N+b.Name).ToArray()")]
    [InlineData("rows.GroupBy(row=>row.N%2,(key,group)=>{var count=group.Count();return new{key,count};}).Select(v=>v.key+v.count).ToArray()")]
    [InlineData("rows.Zip(names,(row,name)=>{var n=row.N;return new{n,name};}).Select(v=>v.name+v.n).ToArray()")]
    public void AnonymousResultsOfStatementLambdasKeepTheirMembers(string query)=>AssertSameResult(query);

    // 外側の変数を書き換えるラムダは、変数の写しではなく元の変数を使う。
    [Theory]
    [InlineData("var n=0;var made=rows.Select(row=>{n+=row.N;return new{row.Name,n};}).Select(v=>v.Name+v.n).ToArray();return string.Join(\",\",made)+n;")]
    [InlineData("var n=1;var made=rows.Select(row=>{var m=row.N*n;return new{m};}).Select(v=>v.m);n=10;return string.Join(\",\",made.ToArray());")]
    [InlineData("var n=0;var made=rows.Select(row=>new{row.N}).Select(v=>{n+=v.N;return n;}).ToArray();return string.Join(\",\",made)+n;")]
    [InlineData("var n=1;var made=rows.Select(row=>new{row.N}).Select(v=>{var m=v.N*n;return m;});n=10;return string.Join(\",\",made.ToArray());")]
    [InlineData("var n=0;var made=rows.Select(row=>new{row.N}).DistinctBy(v=>{n++;return v.N%2;}).Count();return made+\"/\"+n;")]
    [InlineData("var n=0;var made=rows.Select(row=>new{row.N}).Any(v=>{n++;return v.N>0;});return made+\"/\"+n;")]
    [InlineData("var n=0;var made=rows.Select(row=>new{row.N}).ToDictionary(v=>{n++;return v.N;},v=>v.N+n);return string.Join(\",\",made)+n;")]
    [InlineData("var n=0;var made=rows.Where(row=>row.N>0).ToDictionary(row=>{n++;return row.N;},row=>row.N+n);return string.Join(\",\",made)+n;")]
    [InlineData("var n=0;var made=rows.Select(row=>row.N).All(v=>{n++;return v<1;});return made+\"/\"+n;")]
    [InlineData("var n=0;var made=rows.GroupBy(row=>row.N%2).Select(group=>group.Sum(row=>{n++;return row.N;})).ToArray();return string.Join(\",\",made)+n;")]
    [InlineData("int n;if(rows.Length>2){n=1;}else{n=2;}var made=rows.Select(row=>new{row.N}).GroupBy(v=>v.N%2+n).Select(group=>group.Key+group.Sum(v=>v.N+n)).ToArray();return string.Join(\",\",made);")]
    public void LambdasShareOuterVariables(string body)=>AssertSameResult("F(rows)","private static string F(Row[] rows){"+body+"}");

    // 2つの段を1つにまとめたり、条件を先に評価したりしても、書き換える変数を読む順序と、関数を呼ぶ回数は変わらない。
    [Theory]
    [InlineData("var n=1;int F(){n++;return 0;}var made=rows.Select(row=>new{row.N,k=F()}).Select(v=>v.N*n+v.k).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=1;Func<int> f=()=>{n++;return 0;};var made=rows.Select(row=>new{row.N,k=f()}).Select(v=>v.N*n+v.k).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=1;var made=rows.Select(row=>new{row.N,k=++n}).Select(v=>n+v.N*v.k).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=1;int F(int v){n++;return v;}var made=rows.Select(row=>new{row.N,k=F(row.N)}).Select(v=>v.k*10+v.k).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=1;int F(int v){n++;return v;}var made=rows.Select(row=>new{row.N,k=F(row.N)}).Select(v=>v.N).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=1;int F(int v){n++;return v;}var made=rows.Select(row=>new{row.N,k=F(row.N)}).Select(v=>v.N>1?v.k:0).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=1;int F(int v){n++;return v;}var made=rows.Select(row=>new{row.N,k=F(row.N)}).Select(v=>rows.Count(other=>other.N==v.k)).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=1;int F(int v){n++;return v;}var made=rows.Select(row=>(row.N,k:F(row.N))).Select(v=>v.N*n+v.k).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=1;int F(int v){n++;return v;}var made=rows.Select(row=>new Pair(row.N,F(row.N))).Select(v=>v.A*n+v.B).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var made=rows.Select(row=>new{row,k=row.N}).Select(v=>rows.Where(other=>other.N>0).Select(other=>other.N+v.k)).ToArray();rows[0].N=100;return string.Join(\",\",made.Select(v=>v.Sum()));")]
    [InlineData("var n=0;var made=rows.Select(row=>new{row.N,k=n}).Where(v=>n++<9&&v.k<2).Select(v=>v.k).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=0;int F(int v){n++;return v;}var made=rows.Join(rows,row=>row.N,row=>row.N,(a,b)=>new{a,b}).Where(v=>F(v.a.N+v.b.N)>=0&&v.a.N>1).Select(v=>v.b.N).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("Taken=0;var made=rows.Join(rows,row=>0,row=>0,(a,b)=>new{a,b}).Where(v=>v.b.N>=Taken).Select(v=>{Taken++;return v.a.N*10+v.b.N;}).ToArray();return string.Join(\",\",made)+\"/\"+Taken;")]
    [InlineData("var n=0;var made=rows.Select(row=>new{row.N,k=n++}).OrderByDescending(v=>v.N).Where(v=>v.k>n-3).Select(v=>v.N*10+v.k).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=0;int F(int v){n++;return v;}var made=rows.OrderBy(row=>F(-row.N)).Where(row=>row.N<n).Select(row=>row.N).Max();return made+\"/\"+n;")]
    [InlineData("Taken=0;var made=rows.Select(row=>Tick(row.N)).Reverse().ToArray();return string.Join(\",\",made)+\"/\"+Taken;")]
    [InlineData("var n=0;var made=rows.Where(row=>row.N<9).Select(row=>row.N*10+n++).Skip(1).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("return rows.Select(row=>new Same(1,row.N)).ToArray().Distinct().Where(v=>v.V>0).Count();")]
    [InlineData("var n=0;var made=rows.Distinct().Select(row=>n++).Any();return made+\"/\"+n;")]
    [InlineData("var n=0;var made=rows.Where(row=>row.N>=0).Take(2).Reverse().Select(row=>n++).Any();return made+\"/\"+n;")]
    [InlineData("var n=0;var made=rows.Take(2).Select(row=>n++).Any();return made+\"/\"+n;")]
    [InlineData("var n=0;var made=rows.OrderBy(row=>n++).Where(row=>row.N>0).Count();return made+\"/\"+n;")]
    [InlineData("return string.Join(\",\",new[]{(1,1.0m),(1,1.00m),(2,3m)}.Distinct().Where(v=>v.Item2.ToString()!=\"1.0\").Select(v=>v.Item2));")]
    [InlineData("return string.Join(\",\",new[]{(1,1.0m),(1,1.00m),(2,3m)}.Distinct().Where(v=>v.Item2>0.5m&&v.Item1<2).Select(v=>v.Item2));")]
    [InlineData("var n=0;var made=rows.Reverse().MaxBy(row=>row.N*n++)!.N;return made+\"/\"+n;")]
    [InlineData("Taken=0;var made=rows.Reverse().Select(row=>row.N*2+Tick(row.N)).Max();return made+\"/\"+Taken;")]
    public void EvaluationOrderAndCountAreKept(string body)=>AssertSameResult("F(rows)","private static object F(Row[] rows){"+body+"}"+"""
        private static int Taken;
        private static int Tick(int value){Taken++;return value*10+Taken;}
        public sealed record Pair(int A,int B);
        public sealed class Same(int key,int value):IEquatable<Same>{public int K=key,V=value;public bool Equals(Same? other)=>other!.K==this.K;public override int GetHashCode()=>this.K;}
        """);

    // 位置で要素を選ぶ演算は、System.Linq が選ばない要素のラムダを呼ばないことがある。手前のラムダに副作用があるときは元の呼び出しのまま残す。
    [Theory]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).Last();return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).LastOrDefault();return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).Reverse().First();return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).ElementAt(1);return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).ElementAtOrDefault(1);return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).ElementAt(^1);return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).TakeLast(2).Sum();return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).SkipLast(1).Sum();return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).Take(1..3).Sum();return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).Skip(1).Last();return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).Append(5).Last();return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).Reverse().Skip(1).Single(v=>v<10);return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).Select(v=>v+1).Last();return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.OrderBy(row=>-row.N).Select(row=>row.N*10+n++).Last();return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Where(row=>n++<9).Last().N;return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.GroupBy(row=>row.N%2+n++).First().Key;return made+\"/\"+n;",false)]
    [InlineData("var n=0;var items=rows.Select(row=>row.N*10+n++);return items.Last()+\"/\"+n;",false)]
    [InlineData("var n=0;var items=from row in rows select row.N*10+n++;return items.Last()+\"/\"+n;",false)]
    [InlineData("var made=Enumerable.Range(0,3).Select(v=>10/v).Last();return made;",false)]
    [InlineData("var made=rows.Select(row=>10/(row.N+1)).TakeLast(2).Sum();return made;",false)]
    [InlineData("Taken=0;var made=rows.OrderBy(row=>row.Name).Select(row=>Tick(row.N)).ElementAt(1);return made+\"/\"+Taken;",false)]
    [InlineData("var n=0;var made=rows.OrderBy(row=>row.N+n++).Contains(rows[0]);return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.OrderBy(row=>row.N+n++).Last(row=>row.N<2).N;return made+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N+n++).Append(7).Contains(7);return made+\"/\"+n;",false)]
    [InlineData("var n=0;var items=rows.Select(row=>row.N*10+n++).Reverse();return items.First()+\"/\"+n;",false)]
    [InlineData("var n=0;var made=rows.Select(row=>row.N*10+n++).Last();return made+\"/\"+n+rows.Sum(row=>row.N);",true)]
    [InlineData("var n=0;var made=rows.Select(row=>rows.Select(other=>other.N*10+n++).Last()+row.N).ToArray();return string.Join(\",\",made)+\"/\"+n;",true)]
    [InlineData("var n=0;var made=rows.GroupBy(row=>row.N%2).Select(group=>group.Select(row=>row.N*10+n++).ElementAt(0)).ToArray();return string.Join(\",\",made)+\"/\"+n;",true)]
    [InlineData("int Pick()=>rows.Select(row=>Tick(row.N)).ElementAt(^1);Taken=0;return Pick()+\"/\"+Taken+rows.Count(row=>row.N>0);",true)]
    [InlineData("return rows.Select(row=>row.N*10).Last();",true)]
    [InlineData("return rows.Where(row=>row.N>0).Select(row=>row.N*10).LastOrDefault();",true)]
    [InlineData("return rows.Select(row=>row.N*10).Reverse().First();",true)]
    [InlineData("return rows.Select(row=>row.N*10).ElementAt(1);",true)]
    [InlineData("return rows.Select(row=>row.N*10).TakeLast(2).Sum();",true)]
    [InlineData("return rows.Select(row=>10/(row.N+1)).Last();",true)]
    [InlineData("return rows.OrderBy(row=>row.Name).Last().N;",true)]
    public void ElementsNotPickedAreNotEvaluated(string body,bool expanded)=>AssertSameResult("F(rows)","private static object F(Row[] rows){"+body+"}"+"""
        private static int Taken;
        private static int Tick(int value){Taken++;return value*10+Taken;}
        """,expanded);

    // 取り込んだメンバーの問い合わせが元の呼び出しのまま残るときも、本体は生成できる。
    [Fact]
    public void KeptQueriesOfInlinedMembersAreCopied()=>AssertSameResult("F(rows)+Taken","""
        private static int F(Row[] source)=>source.Select(row=>row.N*10+Taken++).ElementAt(^1);
        private static int Taken;
        """);

    // Where の後ろの Reverse に続く First・Skip・Take は、絞り込んだ後の末尾から数える。
    [Theory]
    [InlineData("rows.Where(row=>row.N>0).Reverse().Take(5).First().N")]
    [InlineData("rows.Where(row=>row.N>0).Reverse().Take(2).FirstOrDefault()!.N")]
    [InlineData("rows.Where(row=>row.N>0).Reverse().Skip(1).Max(row=>row.N)")]
    [InlineData("rows.Where(row=>row.N>=0).Take(2).Reverse().Skip(1).Sum(row=>row.N)")]
    [InlineData("rows.Where(row=>row.N>=0).Reverse().Take(1).Any(row=>row.N==0)")]
    public void ReverseAfterFilterCountsFromTheEnd(string query)=>AssertSameResult(query);

    // 段を省いても、元の List をその場で並べ替える List.Reverse に結び付かない。
    [Theory]
    [InlineData("rows.ToList().AsEnumerable().Reverse().Select(row=>row.N).ToArray()")]
    [InlineData("rows.ToList().Skip(0).Reverse().Select(row=>row.N).First()")]
    public void RemovedStagesDoNotBindToListReverse(string query)=>AssertSameResult(query);

    // 前の Select が読む変数を後ろの Select が書き換えるときは、1つにまとめない。
    [Theory]
    [InlineData("var n=1;var made=rows.Select(row=>row.N*n).Select(v=>n++*v).Sum();return made+\"/\"+n;")]
    [InlineData("var n=1;var made=rows.Select(row=>row.N+n).Select(v=>n+++v).ToArray();return string.Join(\",\",made)+\"/\"+n;")]
    [InlineData("var n=0;var made=rows.OrderBy(row=>row.Name).Select(row=>row.N*3+n++).Where(v=>v%3!=1).First();return made+\"/\"+n;")]
    public void ProjectionReadingAWrittenVariableIsNotMerged(string body)=>AssertSameResult("F(rows)","private static object F(Row[] rows){"+body+"}");

    // 1つのラムダで2回読む値の一時変数は、同じ式を入れ子の2か所へ書き出しても名前が重ならない。
    [Theory]
    [InlineData("rows.OrderByDescending(row=>row.Twice+(row.Twice+row.N)).First().N")]
    [InlineData("rows.OrderBy(row=>row.Twice*row.Twice).ThenBy(row=>row.Twice+row.Twice).First().N")]
    [InlineData("rows.Where(row=>row.Twice*row.Twice>0).OrderBy(row=>row.Twice*row.Twice).Select(row=>row.Twice+row.Twice).ToArray()")]
    [InlineData("rows.MinBy(row=>row.Twice*row.Twice).N")]
    public void ReusedValuesHaveDistinctNames(string query)=>AssertSameResult(query.Replace("rows.","items.Value(rows).",StringComparison.Ordinal),"""
        internal static class items{public static Item[] Value(Row[] rows)=>Array.ConvertAll(rows,row=>new Item{N=row.N});}
        public sealed class Item{public int N;public int Twice{get{return this.N*2+1;}}}
        """);

    // メンバーの型へ変換した値と、メンバーを書き直した record の値は、元の引数の式と違う。
    [Theory]
    [InlineData("rows.Select(row=>new ValueTuple<long,int>(row.N*1000000,row.N)).Select(v=>v.Item1*1000000).ToArray()","")]
    [InlineData("rows.Select(row=>new Wide(row.N*1000000)).Select(v=>v.A*1000000).ToArray()","public sealed record Wide(long A);")]
    [InlineData("rows.Select(row=>new Twice(row.N)).Select(v=>v.A).ToArray()","public sealed record Twice(int A){public int A{get;}=A*2;}")]
    public void ConvertedMembersKeepTheirValue(string query,string members)=>AssertSameResult(query,members);

    // 後ろや前に足す匿名型の値も、列の要素と同じ形に写す。値の式は、読むかどうかによらず1回だけ評価する。
    [Theory]
    [InlineData("rows.Select(row=>new{row.N}).Append(new{N=9}).All(v=>v.N>=n++)")]
    [InlineData("rows.Select(row=>new{row.N}).Prepend(new{N=9}).All(v=>v.N>=n++)")]
    [InlineData("rows.Select(row=>new{row.N}).Append(new{N=9}).Any(v=>v.N<n++)")]
    [InlineData("rows.Select(row=>new{row.N}).Prepend(new{N=9}).Append(new{N=8}).Count(v=>v.N>n++)")]
    [InlineData("rows.Select(row=>new{row.N}).Prepend(new{N=9}).Append(new{N=8}).Sum(v=>v.N*n++)")]
    [InlineData("rows.ToList().Select(row=>new{row.N}).Append(new{N=9}).All(v=>v.N>=n++)")]
    [InlineData("rows.Select(row=>new{row.N}).Append(made).All(v=>v.N>=n++)")]
    [InlineData("rows.Select(row=>new{row.N,K=new{row.Name}}).Append(new{N=9,K=new{Name=\"q\"}}).All(v=>v.N+v.K.Name.Length>=n++)")]
    [InlineData("rows.Select(row=>row.N).Append(F()).All(v=>v>5)")]
    [InlineData("rows.Select(row=>new{row.N}).Append(new{N=F()}).All(v=>v.N>=0)")]
    public void AddedElementsAreReadLikeTheOthers(string query)=>AssertSameResult("G(rows)",
        "private static object G(Row[] rows){var n=0;var calls=0;int F(){calls++;return 9;}var made=new{N=7};var result="+query+";return result+\"/\"+n+\"/\"+calls+made.N+F();}");

    // 生成コードから見えない型を使うときは、生成コードのコンパイルエラーではなく、理由の分かるエラーにする。
    [Theory]
    [InlineData("rows.Select(Next().Add).ToArray()")]
    [InlineData("rows.Select(row=>Next().Add(row)).ToArray()")]
    [InlineData("rows.Select(new Hidden(2).Add).ToArray()")]
    [InlineData("rows.Select(Hidden.One).ToArray()")]
    public void HiddenTypesAreReported(string query){
        var source=Declarations+$$"""
            [global::Seamless.FLinq.LinqIntercept(true)]
            public sealed class Target{
                private sealed class Hidden(int step){public int Add(Row row)=>row.N+step;public static int One(Row row)=>1;}
                private static Hidden Next()=>new(3);
                public static object? Query({{Parameters}})=>{{query}};
            }
            public static class Caller{public static object? Run({{Parameters}})=>Target.Query(text,names,seq,rows);}
            """;
        GeneratorTestHelpers.CreateDriver().WithUpdatedParseOptions(Options).RunGeneratorsAndUpdateCompilation(Compile(source),out var output,out var diagnostics);
        var diagnostic=Assert.Single(diagnostics);
        Assert.Equal("FLINQ009",diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error,diagnostic.Severity);
        Assert.Contains("Target.Hidden",diagnostic.GetMessage(),StringComparison.Ordinal);
        Assert.DoesNotContain(output.GetDiagnostics(),static error=>error.Severity==DiagnosticSeverity.Error);
    }

    // 型引数を持つ型の名前は、入れ子の型の中でも文の中でも、型引数ごと完全な名前になる。
    [Theory]
    [InlineData("Inner.F(rows)","public sealed class Inner{public static int F(Row[] rows)=>new List<Row>(rows.Where(row=>row.N>0)).Count;}")]
    [InlineData("Inner.F(rows)","public sealed class Inner{public static int F(Row[] rows){var made=new Dictionary<int,List<Row>>();made[1]=new List<Row>(rows.Where(row=>row.N>0).ToArray());return made[1].Count;}}")]
    [InlineData("rows.Select(row=>{List<Row> made=new List<Row>{row};return made.Count+made[0].N;}).ToArray()","")]
    public void GenericTypeNamesAreQualified(string query,string members)=>AssertSameResult(query,members);

    // 並べた引数を ReadOnlySpan や IEnumerable で受け取る params へ、展開した値を渡せる。
    [Theory]
    [InlineData("string.Join(\"|\",rows.Where(row=>row.N>0).Count())")]
    [InlineData("string.Join(\"|\",rows.Count(row=>row.N>0),names.Length,1.5m)")]
    [InlineData("string.Join('|',names.Where(v=>v!=\"\").Count(),\"x\")")]
    [InlineData("rows.Select(row=>Span()+Span(row.N)+Span(1,row.N)+Many()+Many(1,row.N)+Listed(\"a\",1,2)).ToArray()")]
    public void ParamsCollectionsReceiveTheSameValues(string query)=>AssertSameResult(query,"""
        private static string Span(params ReadOnlySpan<int> values)=>"s"+values.Length;
        public static string Many(params IEnumerable<int> values)=>"m"+string.Concat(values);
        private static string Listed(string head,params List<int> values)=>head+values.Count;
        """);

    // 型引数を持つメソッドの中の LINQ は、型引数とその制約を補助の型へ引き継ぐ。
    [Theory]
    [InlineData("F(rows).Count+F(names).Count","static List<T> F<T>(T[] values)=>new List<T>(values.Where(v=>v is not null));")]
    [InlineData("F(names)","static int F<T>(T[] values)=>values.Count(v=>EqualityComparer<T>.Default.Equals(v,values[0]));")]
    [InlineData("F(names)","static string F<T>(T[] values)=>string.Join(\"|\",values.Select(v=>typeof(T).Name+typeof(List<T>).Name+default(T)).ToArray());")]
    [InlineData("F(names)","static int F<T>(T[] values)=>values.Where(v=>Known(v)).Where(Known).Where(Known<T>).Count();private static bool Known<T>(T value)=>value is not null;")]
    [InlineData("F<Row>(2)+F<int>(3)","static int F<T>(int count) where T:new() =>Enumerable.Range(0,count).Select(v=>new T()).ToArray().Length;")]
    [InlineData("F(names)","static T F<T>(T[] values) where T:IComparable<T> =>values.Where(v=>v.CompareTo(values[0])>=0).OrderBy(v=>v).First();")]
    [InlineData("F(new[]{2,5,2})","static int F<T>(T[] values) where T:struct,IEquatable<T> =>values.Select(v=>(T?)v).Where(v=>v.HasValue&&v.Value.Equals(values[0])).Count();")]
    [InlineData("F(new[]{2,5,2})","static T F<T>(T[] values) where T:System.Numerics.INumber<T> =>values.Select(v=>v+T.One).Aggregate(T.Zero,(a,b)=>a+b);")]
    public void GenericMethodsKeepTheirTypeParameters(string query,string members)=>AssertSameResult(query,members);

    // 補間文字列の穴では、: から後ろが書式になる。完全な名前の global:: を書式と読ませない。
    [Theory]
    [InlineData("rows.Select(row=>$\"{Math.Max(row.N,1)}\").ToArray()")]
    [InlineData("rows.Select(row=>$\"{Math.Max(row.N,1),4:D3}{{{DateTimeKind.Utc}}}\").ToArray()")]
    [InlineData("rows.Select(row=>$\"{(row.N>0?$\"{Math.Max(row.N,5)}\":\"z\")}{Limit}{Target.Limit}\").ToArray()")]
    [InlineData("rows.Select(row=>{var n=row.N;return $@\"\\{Math.Max(n,1)}\"\"\";}).ToArray()")]
    [InlineData("$\"{Math.Max(rows.Count(row=>row.N>0),1)}:{Node.Root.V}\"")]
    public void TypeNamesInsideInterpolationsAreNotFormats(string query)=>AssertSameResult(query,"private static int Limit=7;");

    // ラムダの引数と同じ名前が文字列・文字・メンバー名に出てきても、そこは置き換えない。
    [Theory]
    [InlineData("names.Where(a=>a!=\"a\").ToArray()")]
    [InlineData("names.Select(a=>a+\"a a\").ToArray()")]
    [InlineData("text.Where(l=>l=='l').ToArray()")]
    [InlineData("names.Select(a=>$\"a {a} a\"+text).ToArray()")]
    [InlineData("names.Aggregate(\"a\",(a,b)=>a+\"a b\"+b,a=>\"a\"+a)")]
    [InlineData("names.Join(names,a=>a+\"a\",b=>b+\"a\",(a,b)=>\"a b\"+a+b).ToArray()")]
    [InlineData("names.GroupBy(g=>g.Length).Select(g=>\"g.Key\"+g.Key+\"g.Count()\"+g.Count()).ToArray()")]
    [InlineData("names.Any(a=>names.Any(b=>b==a&&b==\"a\"))")]
    [InlineData("names.Select(a=>a+\"this.a Struct1\").Where(a=>a!=\"Struct2\").ToArray()")]
    [InlineData("names.Select(Name=>new Row{Name=Name+\"Name\",N=names.Count(c=>c==Name)}).Select(Name=>Name.Name+Name.N).ToArray()")]
    [InlineData("names.Select(a=>a+a[0..Math.Min(a.Length,1)]).ToArray()")]
    public void ParameterNamesInsideLiteralsAreNotReplaced(string query)=>AssertSameResult(query);

    // ラムダの引数に依らない値は1回だけ計算して変数に入れる。その変数を宣言しない終端があった。
    [Theory]
    [InlineData("names.Where(v=>v.Length<9).OrderBy(v=>v.Length+text.Substring(1).Length).First()")]
    [InlineData("names.Where(v=>v.Length<9).MinBy(v=>v+text.Substring(1))")]
    [InlineData("names.Where(v=>v.Length<9).ToDictionary(v=>v+text.Substring(1),v=>v+text.Substring(2)).Count")]
    [InlineData("names.Where(v=>v.Length<9).Aggregate(\"\",(a,v)=>a+v+text.Substring(1),a=>a+text.Substring(2))")]
    [InlineData("names.Aggregate((a,v)=>a+v+text.Substring(1))")]
    [InlineData("names.SelectMany(v=>new[]{v+\"1\",v+\"k\"}).Aggregate(\"\",(a,v)=>a+v+text.Substring(1))")]
    [InlineData("names.SelectMany(v=>new[]{v+\"1\",v+\"k\"}).All(v=>v+text.Substring(1)!=\"a\")")]
    public void ValuesComputedOnceAreDeclaredForEveryTerminal(string query)=>AssertSameResult(query);

    [Theory]
    [InlineData("names.ToDictionary(v=>v,v=>names.Where(c=>c!=v).Count()).Count")]
    [InlineData("names.ToLookup(v=>v,v=>names.Any(c=>c==v)).Count")]
    [InlineData("seq.ToDictionary(v=>v,v=>names.Where(c=>c!=v).First()).Count")]
    [InlineData("seq.MinBy(v=>names.Where(c=>c!=v).First())")]
    [InlineData("names.CountBy(v=>v+text).ToArray().Length")]
    public void NestedQueriesInSelectorsKeepTheirResult(string query)=>AssertSameResult(query);

    // 本体の式の中で宣言した変数は、入れ子の LINQ に渡し、別のラムダの同じ名前とも重ならない。
    [Theory]
    [InlineData("rows.Where(v=>(object)v.Name is not string s||s.All(char.IsAscii)).Count()")]
    [InlineData("rows.Where(v=>v.Name is string x&&x.Any(c=>c=='a')).Select(v=>v.Name).ToArray()")]
    [InlineData("names.Where(v=>v.Length is var n&&names.Count(w=>w.Length==n)>1).ToArray()")]
    [InlineData("rows.Where(v=>v.Name is string x&&x.Length>1).Where(v=>v.Name is string x&&x.Length>0).Count()")]
    [InlineData("rows.Select(v=>v.Name is string x?x+\"a\":\"\").Select(v=>v is string x?x.Length:0).ToArray()")]
    [InlineData("names.GroupBy(v=>int.TryParse(v,out var n)?n:v.Length,v=>int.TryParse(v,out var n)?n:v.Length).Select(g=>g.Count()).ToArray()")]
    [InlineData("names.SelectMany(v=>v==\"a\"?names.Where(c=>c!=v):names).ToArray()")]
    public void VariablesDeclaredInTheBodyReachNestedQueries(string query)=>AssertSameResult(query);

    // ?. の続きの LINQ は、text?.Any() と同じく元の呼び出しのまま残す。
    [Theory]
    [InlineData("text?.Where(c=>c=='l').ToArray()",false)]
    [InlineData("names?.Concat(names.Where(c=>c!=\"a\")).ToArray()",false)]
    [InlineData("(names?.Where(c=>c!=\"a\").Count()??0)+names.Where(c=>c!=\"b\").Count()",true)]
    [InlineData("rows.Select(r=>r.Other?.Where(c=>c!='o').ToArray().Length).ToArray()",true)]
    [InlineData("(rows.FirstOrDefault(r=>r.N==1)?.Name.Where(c=>c!='z').Count()??-1)",true)]
    public void QueriesAfterConditionalAccessKeepTheirResult(string query,bool expanded)=>AssertSameResult(query,"",expanded);

    // 自分自身や互いを呼ぶ関数は、呼び出しの中へ取り込まない(取り込み続けると、コンパイラーがスタックを使い切るか、終わらない)。
    [Theory]
    [InlineData("Nodes(Node.Root).Select(n=>n.V).ToArray()","static IEnumerable<Node> Nodes(Node n)=>n.Children.SelectMany(Nodes).Prepend(n);")]
    [InlineData("Nodes(Node.Root).Select(n=>n.V).ToArray()","static IEnumerable<Node> Nodes(Node n)=>n.Children.SelectMany(c=>Nodes(c)).Prepend(n);")]
    [InlineData("Deep(Node.Root)&&names.Any()","static bool Deep(Node n)=>n.V==3||n.Children.Any(Deep);")]
    [InlineData("A(Node.Root).Select(n=>n.V).ToArray()","static IEnumerable<Node> A(Node n)=>n.Children.SelectMany(B).Prepend(n);static IEnumerable<Node> B(Node n)=>n.Children.SelectMany(A).Append(n);")]
    [InlineData("A(Node.Root).Select(n=>n.V).ToArray()","static IEnumerable<Node> A(Node n)=>n.Children.SelectMany(c=>B(c)).Prepend(n);static IEnumerable<Node> B(Node n)=>n.Children.SelectMany(c=>A(c)).Append(n);")]
    [InlineData("All(Node.Root).Select(n=>n.V).ToArray()","static readonly Func<Node,IEnumerable<Node>> All=n=>n.Children.SelectMany(All!).Prepend(n);")]
    public void RecursiveFunctionsAreNotExpandedForever(string query,string members)=>AssertSameResult(query,members);

    // メソッドの中で宣言した関数の LINQ は、関数の中で、呼ばれたときの値を使って計算する。
    [Theory]
    [InlineData("static int F(string[] names){return Count(1);int Count(int length){return names.Where(v=>v.Length>=length).Count();}}")]
    [InlineData("static int F(string[] names){var list=new List<string>(names);int Count(){return list.Where(v=>v!=\"a\").Count();}list.Add(\"x\");return Count();}")]
    [InlineData("static string F(string[] names){var none=new string[0];string First()=>none.Where(v=>v!=\"a\").First();return none.Length>0?First():\"none\";}")]
    [InlineData("static string F(string[] names){return Join(2);string Join(int level){if(level>0){return string.Join(\"&\",Enumerable.Range(0,2).Select(_=>Join(level-1)));}return names[0];}}")]
    [InlineData("static int F(string[] names){static bool Try(string[] from,out int n,params int[] more){n=from.Where(v=>v!=\"a\").Count()+more.Where(m=>m>1).Sum();return n>0;}return Try(names,out var k,1,2,3)?k:0;}")]
    [InlineData("static int F(string[] names){static int Count<T>(T[] from){return from.Where(v=>v!=null).Count();}return Count(names)+names.Where(v=>v!=\"a\").Count();}")]
    public void LocalFunctionsRunTheirQueriesWhenCalled(string members)=>AssertSameResult("F(names)",members);

    // 引数を省略した呼び出しも、既定値を書いた呼び出しと同じように展開する。
    [Theory]
    [InlineData("static int F(string[] names)=>Lines(\"a,b\").Length;static string[] Lines(string columns,string order=\"x\")=>columns.Split(',').Select(name=>name+order).ToArray();")]
    [InlineData("static string F(string[] names)=>string.Join(\"|\",Lines(\"a,b\"));static string[] Lines(string columns,string? order=null,int length=1,bool upper=false)=>columns.Split(',').Select(name=>name+order+length+upper).ToArray();")]
    public void OmittedArgumentsUseTheirDefaultValues(string members)=>AssertSameResult("F(names)",members);

    // 呼び出し側から見えない定数は、値をコードへ書き写す。NaN と無限大は数字のリテラルでは書けない。
    [Theory]
    [InlineData("double","double.NaN")]
    [InlineData("double","double.PositiveInfinity")]
    [InlineData("double","double.NegativeInfinity")]
    [InlineData("double","-0.0")]
    [InlineData("float","float.NaN")]
    [InlineData("float","float.PositiveInfinity")]
    [InlineData("float","float.NegativeInfinity")]
    [InlineData("float","-0f")]
    public void ConstantsKeepTheirValue(string type,string value){
        var bits=type=="double"?"BitConverter.DoubleToInt64Bits":"BitConverter.SingleToInt32Bits";
        AssertSameResult($"names.Select(v=>{bits}(Limit)).Concat(names.Select(v=>{bits}(v.Length+Limit))).ToArray()",$"private const {type} Limit={value};");
    }
    // 省いた引数の既定値も書き写す。
    [Theory]
    [InlineData("double","double.NaN")]
    [InlineData("double","double.PositiveInfinity")]
    [InlineData("double","double.NegativeInfinity")]
    [InlineData("float","float.NaN")]
    [InlineData("float","float.NegativeInfinity")]
    public void DefaultValuesThatAreNotNumbersAreWritten(string type,string value){
        var bits=type=="double"?"BitConverter.DoubleToInt64Bits":"BitConverter.SingleToInt32Bits";
        AssertSameResult("F(names)",$"static string F(string[] names)=>string.Join(\"|\",Lines(names));static string[] Lines(string[] names,{type} limit={value})=>names.Select(name=>name+{bits}(limit)).ToArray();");
    }
    // 結果として返す定数は、桁も -0.0 もそのまま。
    [Theory]
    [InlineData("names.Select(v=>1.00m).ToArray()")]
    [InlineData("names.Select(v=>Price).ToArray()")]
    [InlineData("names.Select(v=>BitConverter.DoubleToInt64Bits(-0.0)).ToArray()")]
    [InlineData("names.GroupBy(v=>1.00m).Select(g=>g.Key).ToArray()")]
    [InlineData("names.Select(v=>1.0m).Append(1.00m).Distinct().ToArray()")]
    public void ReturnedConstantsKeepTheirForm(string query)=>AssertSameResult(query,"private const decimal Price=2.50m;");

    private const string PersistedSet="global::Seamless.Collections.Persisted.Set";
    private const string PartitionedSet="global::Seamless.Collections.Partitioned.HashSet";
    // 保存先の集合を引く定数は、保存した値と同じ形で書く。もうそろっている定数、定数でない値、利用者の変換を通る値は変えない。
    [Theory]
    [InlineData(PersistedSet,"decimal","1.00m","1m")]
    [InlineData(PartitionedSet,"decimal","1.00m","1m")]
    [InlineData(PartitionedSet,"decimal","-1.50m","-1.5m")]
    [InlineData(PartitionedSet,"decimal","0.00m","0m")]
    [InlineData(PartitionedSet,"decimal","-0.0m","0m")]
    [InlineData(PartitionedSet,"decimal","100m","100m")]
    [InlineData(PartitionedSet,"decimal","1.5m","1.5m")]
    [InlineData(PartitionedSet,"decimal","79228162514264337593543950335m","79228162514264337593543950335m")]
    [InlineData(PartitionedSet,"decimal","0.0000000000000000000000000010m","0.000000000000000000000000001m")]
    [InlineData(PartitionedSet,"decimal","1","1")]
    [InlineData(PartitionedSet,"decimal","Price","2.5m")]
    [InlineData(PartitionedSet,"decimal?","1.00m","1m")]
    [InlineData(PartitionedSet,"double","-0.0","0d")]
    [InlineData(PartitionedSet,"double","-0f","0f")]
    [InlineData(PartitionedSet,"double","1.50","1.50")]
    [InlineData(PartitionedSet,"double","double.PositiveInfinity","double.PositiveInfinity")]
    [InlineData(PersistedSet,"double","double.NaN","global::System.BitConverter.Int64BitsToDouble(0x7ff8000000000000L)")]
    [InlineData(PartitionedSet,"double","float.NaN","global::System.BitConverter.Int32BitsToSingle(0x7fc00000)")]
    [InlineData(PartitionedSet,"float","-0f","0f")]
    [InlineData(PartitionedSet,"float","float.NaN","global::System.BitConverter.Int32BitsToSingle(0x7fc00000)")]
    [InlineData(PartitionedSet,"int","5","5")]
    [InlineData(PartitionedSet,"Money","1.00m","1.00m")]
    public void ConstantKeysOfStoredSetsAreNormalized(string set,string type,string key,string written){
        const string members="""
            private const decimal Price=2.50m;
            public readonly record struct Money(decimal Amount){public static implicit operator Money(decimal amount)=>new(amount);}
            """;
        foreach(var added in new[]{key,"default"}){
            foreach(var call in new[]{$"set.AsEnumerable().Contains({key})",$"Enumerable.Contains(set,{key})"}){
                var create=set==PersistedSet
                    ?$"using var set=global::Seamless.Collections.Persisted.Store.CreateTempSet<{type}>();set.Append({added});"
                    :$"using var store=global::Seamless.Execution.Store.CreateTemporary();using var data=global::Seamless.Collections.Partitioned.StoreExtensions.CreatePartitionedHashSet<{type}>(store);using var set=data.Create();set.Add({added});";
                var generated=AssertSameResult("F()",members+$$"""
                    static bool F(){{{create}}return Has(set);}
                    static bool Has({{set}}<{{type}}> set)=>{{call}};
                    """);
                Assert.Contains($"(set).Contains({written})",generated,StringComparison.Ordinal);
            }
        }
    }
    // 中身の分からない列は、桁まで比べる集合かもしれない。配列は C# の等しさで比べる。どれも定数を書き換えない。
    [Theory]
    [InlineData("IEnumerable<decimal>","new HashSet<decimal>(new ByScale()){1m}")]
    [InlineData("IEnumerable<decimal>","new HashSet<decimal>(new ByScale()){1.00m}")]
    [InlineData("IEnumerable<decimal>","new List<decimal>{1m}")]
    [InlineData("decimal[]","new[]{1m}")]
    public void ConstantsSearchedInOtherSourcesKeepTheirForm(string type,string values){
        var generated=AssertSameResult("F()",$$"""
            private sealed class ByScale:IEqualityComparer<decimal>{
                public bool Equals(decimal left,decimal right)=>left==right&&left.Scale==right.Scale;
                public int GetHashCode(decimal value)=>value.GetHashCode();
            }
            static bool F()=>Has({{values}});
            static bool Has({{type}} source)=>source.Contains(1.00m);
            """);
        Assert.Contains("1.00m",generated,StringComparison.Ordinal);
    }

    internal static string AssertSameResult(string query,string members="",bool expanded=true){
        var source=Declarations+$$"""
            [global::Seamless.FLinq.LinqIntercept(true)]
            public sealed class Target{
                public static object? Query({{Parameters}})=>{{query}};
                {{members}}
            }
            public static class Caller{public static object? Run({{Parameters}})=>Target.Query(text,names,seq,rows);}
            """;
        const string attribute="namespace Seamless.FLinq{[System.AttributeUsage(System.AttributeTargets.All)]internal sealed class LinqInterceptAttribute:System.Attribute{public LinqInterceptAttribute(bool enabled){}}}";
        var expected=Run(Compile(source,attribute));
        var driver=GeneratorTestHelpers.CreateDriver().WithUpdatedParseOptions(Options).RunGeneratorsAndUpdateCompilation(Compile(source),out var output,out var diagnostics);
        var result=driver.GetRunResult();
        Assert.All(result.Results,static generator=>Assert.Null(generator.Exception));
        Assert.DoesNotContain(diagnostics,static diagnostic=>diagnostic.Severity>=DiagnosticSeverity.Warning);
        // 置き換えが無ければ、元の LINQ どうしを比べただけになる。
        Assert.Equal(expanded,result.GeneratedTrees.Any(static tree=>tree.ToString().Contains("InterceptsLocationAttribute(1,",StringComparison.Ordinal)));
        Assert.Equal(expected,Run(output));
        return string.Concat(result.GeneratedTrees.Select(static tree=>tree.ToString()));
    }

    private static Compilation Compile(params string[] sources)=>
        GeneratorTestHelpers.CreateCompilation([]).AddSyntaxTrees(sources.Select(static (source,index)=>CSharpSyntaxTree.ParseText(source,Options,"Query"+index+".cs")));

    private static string? Run(Compilation compilation){
        using var image=new MemoryStream();
        var emitted=compilation.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics.Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error)));
        var assembly=Assembly.Load(image.ToArray());
        var rowType=assembly.GetType("Row")!;
        string[] names=["b","abc","a",""];
        var rows=Array.CreateInstance(rowType,3);
        for(var index=0;index<rows.Length;index++){
            var row=Activator.CreateInstance(rowType)!;
            rowType.GetField("Name")!.SetValue(row,names[index]);
            rowType.GetField("N")!.SetValue(row,index);
            if(index!=1){
                rowType.GetField("Other")!.SetValue(row,"o"+index);
            }
            rows.SetValue(row,index);
        }
        var value=assembly.GetType("Caller")!.GetMethod("Run")!.Invoke(null,["Hello World",names,names.Select(static name=>name),rows]);
        if(value is string or not IEnumerable){
            return value?.ToString();
        }
        return string.Join("|",((IEnumerable)value).Cast<object?>());
    }
}
