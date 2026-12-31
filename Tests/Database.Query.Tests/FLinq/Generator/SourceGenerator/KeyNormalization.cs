using System.Text;
using System.Text.RegularExpressions;
namespace Test.SourceGenerator;
/// <summary>
/// 結果に出ないキー(結合の相手を探すキーと <c>DistinctBy</c> などのキー)を、比べる前にそろえるコードを調べる。
/// どの式も、結果が生成器を通さない System.Linq と同じことを合わせて確かめる。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed partial class KeyNormalization{
    private const string Members="""
        public readonly record struct Money(decimal Amount);
        public readonly record struct Place(decimal Lat,int Zone);
        public readonly struct Exact:IEquatable<Exact>{
            public readonly decimal Amount;
            public Exact(decimal amount)=>this.Amount=amount;
            public bool Equals(Exact other)=>this.Amount==other.Amount&&this.Amount.Scale==other.Amount.Scale;
            public override bool Equals(object? other)=>other is Exact exact&&this.Equals(exact);
            public override int GetHashCode()=>this.Amount.GetHashCode();
        }
        public readonly record struct Order(int Id,decimal Net,decimal Tax,double Rate,float Ratio,DateTime At,DateTimeOffset Stamp,decimal? Discount,DateTime? Paid,Place Place,Exact Exact){
            public decimal Total=>this.Net+this.Tax;
        }
        public sealed class ByScale:IEqualityComparer<decimal>{
            public bool Equals(decimal left,decimal right)=>left==right&&left.Scale==right.Scale;
            public int GetHashCode(decimal value)=>value.GetHashCode();
        }
        private static decimal Sum(Order order)=>order.Net+order.Tax;
        private static decimal Net(Order order)=>order.Net;
        private static Func<Order,decimal> Chosen(){Console.Out.Flush();return SumOf;}
        private static List<Order> OrderList()=>new(Orders());
        private static decimal Steps(Order order){var total=order.Net+order.Tax;if(total>2){return total;}return order.Tax;}
        private static decimal Same(Order order)=>Steps(order);
        public sealed class Prices{
            public static Func<Order,decimal> Field=order=>order.Net+order.Tax;
            public static Func<Order,decimal> Property{get;}=order=>order.Net+order.Tax;
            public decimal Of(Order order)=>order.Net+order.Tax;
        }
        private static readonly Func<Order,decimal> SumOf=order=>order.Net+order.Tax;
        private static Order Make(int id,decimal net,decimal tax,double rate,DateTimeKind kind,int hours,decimal? discount)=>new(id,net,tax,rate,(float)rate,
            new DateTime(2026,12,26,9,0,0,kind),new DateTimeOffset(2026,12,26,12,0,0,TimeSpan.Zero).ToOffset(TimeSpan.FromHours(hours)),discount,discount is null?null:new DateTime(2026,12,26,9,0,0,kind),new(net,id%2),new(net));
        private static Order[] Orders()=>[Make(1,1.5m,1.5m,0.0,DateTimeKind.Unspecified,0,null),Make(2,3m,0.00m,-0.0,DateTimeKind.Utc,9,1.0m),Make(3,1.00m,2.0m,double.NaN,DateTimeKind.Local,-5,1.00m),Make(4,3.00m,0m,-double.NaN,DateTimeKind.Utc,9,0m),Make(5,-0.0m,0.00m,1.5,DateTimeKind.Utc,0,-0.0m)];
        private static IEnumerable<Order> Rows(){foreach(var order in Orders()){yield return order;}}
        """;
    private const string Stored="global::Seamless.Collections.Partitioned.HashSet<Order>";
    [GeneratedRegex(@"[@\w.]+\.(Net|Tax|Id|Rate|Ratio|At|Stamp|Discount|Paid|Place|Exact|Total|Amount|Lat|Zone)\b")]private static partial Regex ColumnOf();
    /// <summary>元の行を <paramref name="type"/> で受け取る問い合わせを展開し、付いたそろえる呼び出しを、重複を除いて返す。</summary>
    private static string Calls(string type,string query,string members=""){
        var create=type==Stored
            ?"using var store=global::Seamless.Execution.Store.CreateTemporary();using var data=global::Seamless.Collections.Partitioned.StoreExtensions.CreatePartitionedHashSet<Order>(store);using var rows=data.Create();foreach(var order in Orders()){rows.Add(order);}"
            :type=="Order[]"?"var rows=Orders();":type=="List<Order>"?"var rows=OrderList();":"var rows=Rows();";
        var generated=LinqExpansionResultTests.AssertSameResult("F()",Members+members+$$"""
            static string F(){{{create}}return Q(rows);}
            static string Q({{type}} rows)=>string.Join("|",{{query}});
            """);
        return string.Join(" ",Found(generated).Distinct());
    }
    private static IEnumerable<string> Found(string generated){
        const string name="global::Seamless.Collections.ScalarNormalization.";
        for(var start=generated.IndexOf(name,StringComparison.Ordinal);start>=0;start=generated.IndexOf(name,start+1,StringComparison.Ordinal)){
            var end=generated.IndexOf('(',start);
            for(var depth=0;;end++){
                depth+=generated[end]switch{'('=>1,')'=>-1,_=>0};
                if(depth==0){
                    break;
                }else{
                }
            }
            yield return ColumnOf().Replace(generated[(start+name.Length)..(end+1)],"$1").Replace(" ","",StringComparison.Ordinal);
        }
    }
    // 計算したキーは、キーの変数へ入れるときにそろえる。どの演算でも同じ。
    [Theory,Trait("Category","Integration")]
    [InlineData("rows.Join(rows,o=>o.Net+o.Tax,o=>o.Net,(l,r)=>l.Id*10+r.Id)","Normalize(Net+Tax)")]
    [InlineData("new[]{rows.Join(rows,o=>o.Net,o=>o.Net+o.Tax,(l,r)=>l.Id*10+r.Id).Count()}","Normalize(Net+Tax)")]
    [InlineData("rows.GroupJoin(rows,o=>o.Net+o.Tax,o=>o.Net,(l,r)=>l.Id*10+r.Count())","Normalize(Net+Tax)")]
    [InlineData("rows.LeftJoin(rows,o=>o.Net+o.Tax,o=>o.Net,(l,r)=>l.Id*10+r.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.RightJoin(rows,o=>o.Net+o.Tax,o=>o.Net,(l,r)=>l.Id*10+r.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.DistinctBy(o=>o.Net+o.Tax).Select(o=>o.Id)","Normalize(Net+Tax)")]
    [InlineData("new[]{rows.DistinctBy(o=>o.Net+o.Tax).Count()}","Normalize(Net+Tax)")]
    [InlineData("rows.UnionBy(rows,o=>o.Net+o.Tax).Select(o=>o.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.ExceptBy(new[]{3.000m},o=>o.Net+o.Tax).Select(o=>o.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.IntersectBy(new[]{3.000m},o=>o.Net+o.Tax).Select(o=>o.Id)","Normalize(Net+Tax)")]
    [InlineData("from l in rows join r in rows on l.Net+l.Tax equals r.Net select l.Id*10+r.Id","Normalize(Net+Tax)")]
    [InlineData("rows.DistinctBy(o=>o.Total).Select(o=>o.Id)","Normalize(Total)")]
    [InlineData("rows.DistinctBy(o=>-o.Rate).Select(o=>o.Id)","Normalize(-Rate)")]
    [InlineData("rows.DistinctBy(o=>o.Ratio*2).Select(o=>o.Id)","Normalize(Ratio*2)")]
    [InlineData("rows.DistinctBy(o=>o.At.Date).Select(o=>o.Id)","Normalize(At.Date)")]
    [InlineData("rows.DistinctBy(o=>o.Stamp.ToOffset(TimeSpan.FromHours(3))).Select(o=>o.Id)","Normalize(Stamp.ToOffset(this.fromHours.Value))")]
    [InlineData("rows.DistinctBy(o=>o.Discount+1).Select(o=>o.Id)","Normalize(Discount+1)")]
    [InlineData("rows.DistinctBy(o=>o.Paid.GetValueOrDefault()).Select(o=>o.Id)","Normalize(Paid.GetValueOrDefault())")]
    [InlineData("rows.DistinctBy(o=>new Money(o.Net+o.Tax)).Select(o=>o.Id)","NormalizeValue(newglobal::Money(Net+Tax))")]
    [InlineData("rows.DistinctBy<Order,Money?>(o=>o.Id==1?null:new Money(o.Net)).Select(o=>o.Id)","NormalizeValue(global::System.ValueTuple.Create((global::Money?)(Id==1?null:newglobal::Money(Net)))).Item1")]
    public void ComputedKeysAreNormalized(string query,string expected){
        var calls=Calls(Stored,query);
        Assert.Equal(expected.Replace("global::Money","global::Target.Money",StringComparison.Ordinal).Replace(".Item1","",StringComparison.Ordinal),calls);
    }
    // 式1つのメソッド・中身の決まった変数・複数の文・中に LINQ を含むラムダも、戻り値だけをそろえる。
    [Theory,Trait("Category","Integration")]
    [InlineData("rows.DistinctBy(Sum).Select(o=>o.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.DistinctBy(SumOf).Select(o=>o.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.DistinctBy(delegate(Order o){return o.Net+o.Tax;}).Select(o=>o.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.DistinctBy(o=>{var total=o.Net+o.Tax;return total;}).Select(o=>o.Id)","Normalize(total)")]
    [InlineData("rows.DistinctBy(o=>{if(o.Id>2){return o.Net;}return o.Net+o.Tax;}).Select(o=>o.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.Join(rows,Sum,Net,(l,r)=>l.Id*10+r.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.DistinctBy(o=>new[]{o.Net,o.Tax}.Where(v=>v!=0).Sum()).Select(o=>o.Id)",null)]
    [InlineData("rows.DistinctBy(Steps).Select(o=>o.Id)",null)]
    [InlineData("rows.DistinctBy(o=>Steps(o)).Select(o=>o.Id)",null)]
    [InlineData("rows.DistinctBy(Same).Select(o=>o.Id)",null)]
    [InlineData("rows.DistinctBy((Func<Order,decimal>)(o=>o.Net+o.Tax)).Select(o=>o.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.DistinctBy(static o=>checked(o.Net+o.Tax)).Select(o=>o.Id)",null)]
    [InlineData("rows.DistinctBy(new Prices().Of).Select(o=>o.Id)",null)]
    [InlineData("rows.DistinctBy(Prices.Field).Select(o=>o.Id)",null)]
    [InlineData("rows.DistinctBy(Prices.Property).Select(o=>o.Id)",null)]
    [InlineData("rows.Join(rows,Steps,Prices.Field,(l,r)=>l.Id*10+r.Id)",null)]
    [InlineData("rows.DistinctBy(o=>{if(o.Id>2){return (o.Id,o.Net);}else{return (o.Id,o.Net*o.Tax);}}).Select(o=>o.Id)","Normalize(Net*Tax)")]
    [InlineData("rows.DistinctBy(Chosen()).Select(o=>o.Id)","Normalize((decimal)(key))")]
    public void FunctionsAreNormalizedInTheirOwnForm(string query,string? expected){
        var calls=Calls(Stored,query);
        if(expected is null){
            Assert.StartsWith("Normalize(",calls,StringComparison.Ordinal);
        }else{
            Assert.Equal(expected,calls);
        }
    }
    // 保存した列をそのまま読むキー、整数などのキー、入力の値をそのまま返すだけの式には、何も付けない。
    [Theory,Trait("Category","Integration")]
    [InlineData("rows.Join(rows,o=>o.Net,o=>o.Net,(l,r)=>l.Id*10+r.Id)")]
    [InlineData("rows.Join(rows,o=>o.Id,o=>o.Id,(l,r)=>l.Id*10+r.Id)")]
    [InlineData("rows.Join(rows,o=>o.Id+1,o=>o.Id*2,(l,r)=>l.Id*10+r.Id)")]
    [InlineData("rows.Where(o=>o.Id>1).OrderBy(o=>o.Id).Skip(1).DistinctBy(o=>o.Rate).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o.At).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o.Stamp).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o.Discount).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o.Discount.GetValueOrDefault()).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o.Discount??0m).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o.Id>2?o.Net:o.Tax).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o.Id>2?o.Net:1.5m).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>Math.Max(o.Net,o.Tax)).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>(decimal)o.Id).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy<Order,double>(o=>o.Id).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o.Place).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o.Place.Lat).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(Net).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>new Exact(o.Net+o.Tax)).Select(o=>o.Id)")]
    [InlineData("rows.DistinctBy(o=>o.Net+o.Tax>2).Select(o=>o.Id)")]
    [InlineData("rows.IntersectBy(new[]{3.000m},o=>o.Net).Select(o=>o.Id)")]
    [InlineData("from a in rows join b in rows on a.Id equals b.Id join c in rows on b.Net equals c.Net select a.Id*100+b.Id*10+c.Id")]
    [InlineData("from a in rows let price=a.Net join b in rows on price equals b.Net select a.Id*10+b.Id")]
    [InlineData("from a in rows from b in rows where a.Id<b.Id join c in rows on b.Net equals c.Net select a.Id*100+b.Id*10+c.Id")]
    [InlineData("rows.Join(rows,a=>a.Id,b=>b.Id,(a,b)=>new{a,b.Net}).DistinctBy(p=>p.Net).Select(p=>p.a.Id)")]
    [InlineData("from a in rows join b in rows on a.Id equals b.Id into g from b in g join c in rows on b.Net equals c.Net select a.Id*100+b.Id*10+c.Id")]
    public void KeysReadAsStoredAreNotChanged(string query)=>Assert.Equal("",Calls(Stored,query));
    // 列を読んだだけに見えても、そろっているとは言えない値。
    [Theory,Trait("Category","Integration")]
    [InlineData("rows.Select(o=>o.Net+o.Tax).DistinctBy(v=>v)","Normalize(")]
    [InlineData("new[]{rows.Select(o=>new{Total=o.Net}).DistinctBy(v=>v.Total).Count()}","Normalize(")]
    [InlineData("rows.DistinctBy(o=>o.Exact.Amount).Select(o=>o.Id)","Normalize(Amount)")]
    [InlineData("rows.LeftJoin(rows,a=>a.Id+1,b=>b.Id,(a,b)=>new{a,b}).DistinctBy(p=>p.b.At).Select(p=>p.a.Id)","Normalize(")]
    [InlineData("from a in rows let total=a.Net+a.Tax join b in rows on total equals b.Net select a.Id*10+b.Id","Normalize(")]
    [InlineData("rows.DistinctBy(o=>Math.Max(o.Net,0.00m)).Select(o=>o.Id)","Normalize(global::System.Math.Max(Net,0.00m))")]
    [InlineData("rows.DistinctBy(o=>Math.Min(o.Rate,double.NaN)).Select(o=>o.Id)","Normalize(global::System.Math.Min(Rate,")]
    [InlineData("rows.DistinctBy(o=>o.Id>2?o.Net:1.50m).Select(o=>o.Id)","Normalize(")]
    [InlineData("rows.DistinctBy(o=>o.Discount??0.0m).Select(o=>o.Id)","Normalize(")]
    [InlineData("rows.DistinctBy<Order,double>(o=>o.Ratio).Select(o=>o.Id)","Normalize((double)(Ratio))")]
    [InlineData("rows.DistinctBy(o=>(double)o.Net).Select(o=>o.Id)","Normalize((double)Net)")]
    public void UncertainKeysAreNormalized(string query,string expected)=>Assert.StartsWith(expected,Calls(Stored,query),StringComparison.Ordinal);
    // 匿名型と組のキーは、中の値ごとに決める。
    [Theory,Trait("Category","Integration")]
    [InlineData("rows.Join(rows,o=>new{o.Id,Total=o.Net+o.Tax},o=>new{o.Id,Total=o.Net},(l,r)=>l.Id*10+r.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.Join(rows,o=>(o.Id,o.Net+o.Tax),o=>(o.Id,o.Net),(l,r)=>l.Id*10+r.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.DistinctBy(o=>new{o.Net,o.Total}).Select(o=>o.Id)","Normalize(Total)")]
    [InlineData("rows.DistinctBy(o=>new{Total=o.Net+o.Tax}).Select(o=>o.Id)","Normalize(Net+Tax)")]
    [InlineData("rows.DistinctBy(o=>new{o.Id,Inner=new{o.Net,Twice=o.Net*2}}).Select(o=>o.Id)","Normalize(Net*2)")]
    [InlineData("rows.DistinctBy(o=>(o.Net,(o.Id,-o.Rate))).Select(o=>o.Id)","Normalize(-Rate)")]
    [InlineData("rows.DistinctBy(o=>new{o.Id,o.Net,o.At}).Select(o=>o.Id)","")]
    [InlineData("rows.DistinctBy(o=>(o.Id,o.Net)).Select(o=>o.Id)","")]
    [InlineData("rows.UnionBy(rows,o=>new{o.Id,Total=o.Net+o.Tax}).Select(o=>o.Id)","Normalize(Net+Tax)")]
    public void CompositeKeysAreNormalizedByMember(string query,string expected)=>Assert.Equal(expected,Calls(Stored,query));
    // 配列と List には何も足さない。IEnumerable は保存先かもしれないので、列を読んだだけのキーもそろえる。
    [Theory,Trait("Category","Integration")]
    [InlineData("Order[]","")]
    [InlineData("List<Order>","")]
    [InlineData("IEnumerable<Order>","Normalize(Net) Normalize(Net+Tax)")]
    public void InputTypesDecideWhetherToNormalize(string type,string expected){
        Assert.Equal(expected,Calls(type,"rows.Join(rows,o=>o.Net+o.Tax,o=>o.Net,(l,r)=>l.Id*10+r.Id)"));
        Assert.Equal(expected.Split(' ')[^1],Calls(type,"rows.Where(o=>o.Id>1).DistinctBy(o=>o.Net+o.Tax).Select(o=>o.Id)"));
        Assert.Equal(expected.Split(' ')[^1],Calls(type,"rows.Select(o=>o).DistinctBy(o=>o.Net+o.Tax).Select(o=>o.Id)"));
        Assert.Equal("",Calls(type,"rows.Join(rows,o=>o.Id,o=>o.Id,(l,r)=>l.Id*10+r.Id)"));
    }
    // ExceptBy と IntersectBy の第2引数は、キーの列。
    [Theory,Trait("Category","Integration")]
    [InlineData("ExceptBy")]
    [InlineData("IntersectBy")]
    public void KeySequencesAreNormalized(string method){
        const string keys="private static IEnumerable<decimal> Keys(){yield return 3.000m;yield return -0.0m;}private static IEnumerable<int> Ids(){yield return 3;}";
        foreach(var end in new[]{".Select(o=>o.Id)",".Skip(1).Select(o=>o.Id)",".Take(1).Select(o=>o.Id).ToArray()"}){
            Assert.StartsWith("Normalize(",Calls(Stored,$"rows.{method}(Keys(),o=>o.Net){end}",keys),StringComparison.Ordinal);
            Assert.StartsWith("Normalize(",Calls("IEnumerable<Order>",$"rows.{method}(Keys(),o=>o.Net+o.Tax){end}",keys),StringComparison.Ordinal);
            Assert.Equal("",Calls("Order[]",$"rows.{method}(Keys().ToArray(),o=>o.Net+o.Tax){end}",keys));
            Assert.Equal("",Calls(Stored,$"rows.{method}(Ids(),o=>o.Id){end}",keys));
            Assert.Equal("",Calls(Stored,$"rows.{method}(Keys(),o=>o.Net+o.Tax,new ByScale()){end}",keys));
        }
    }
    // 結果に出るキー、並べ替え、条件、利用者の比較器を渡した演算、クラス型のキーは変えない。
    [Theory,Trait("Category","Integration")]
    [InlineData("rows.GroupBy(o=>o.Net+o.Tax).Select(g=>g.Key)")]
    [InlineData("rows.GroupBy(o=>o.Net+o.Tax,o=>o.Id).Select(g=>g.Key+g.Count())")]
    [InlineData("rows.ToLookup(o=>o.Net+o.Tax).Select(g=>g.Key)")]
    [InlineData("rows.DistinctBy(o=>o.Id).ToDictionary(o=>o.Net+o.Tax+o.Id*100).Keys")]
    [InlineData("rows.CountBy(o=>o.Net+o.Tax)")]
    [InlineData("rows.Select(o=>o.Net+o.Tax).Distinct()")]
    [InlineData("rows.Select(o=>o.Net+o.Tax).Union(new[]{3.000m})")]
    [InlineData("rows.OrderBy(o=>o.Net+o.Tax).ThenBy(o=>o.Id).Select(o=>o.Id)")]
    [InlineData("rows.Where(o=>o.Net+o.Tax==3.00m).Select(o=>o.Id)")]
    [InlineData("rows.OrderBy(o=>o.Id).DistinctBy(o=>o.Net+o.Tax,new ByScale()).Select(o=>o.Id)")]
    [InlineData("rows.OrderBy(o=>o.Id).Join(rows.OrderBy(o=>o.Id),o=>o.Net+o.Tax,o=>o.Net,(l,r)=>l.Id*10+r.Id,new ByScale())")]
    [InlineData("rows.DistinctBy(o=>new Tuple<decimal>(o.Net+o.Tax)).Select(o=>o.Id)")]
    public void OtherKeysAreNotChanged(string query)=>Assert.Equal("",Calls(Stored,query));
    // 比較器に null を渡すのは、省いたのと同じ。
    [Fact,Trait("Category","Integration")]public void NullComparerIsTheDefault()=>Assert.Equal("Normalize(Net+Tax)",Calls(Stored,"rows.DistinctBy(o=>o.Net+o.Tax,null).Select(o=>o.Id)"));
    // 型引数のキーは、実体の型が決まるまで分からないので、そろえる側に倒す。クラスに限った型引数には付けない。
    [Theory,Trait("Category","Integration")]
    [InlineData("","new[]{1m,1.0m}","NormalizeValue(global::System.ValueTuple.Create(")]
    [InlineData("","new[]{\"a\",\"a\"}","NormalizeValue(global::System.ValueTuple.Create(")]
    [InlineData("where T:struct","new[]{0.0,-0.0}","NormalizeValue(global::System.ValueTuple.Create(")]
    [InlineData("where T:class","new[]{\"a\",\"a\"}","")]
    public void TypeParametersAreNormalizedUnlessTheyAreClasses(string constraint,string values,string expected){
        var generated=LinqExpansionResultTests.AssertSameResult($"Unique({values})",$"static string Unique<T>(IEnumerable<T> values) {constraint}{{return string.Join(\"|\",values.DistinctBy(v=>v).ToArray());}}");
        var calls=string.Join(" ",Found(generated).Distinct());
        Assert.StartsWith(expected,calls,StringComparison.Ordinal);
        Assert.Equal(expected.Length==0,calls.Length==0);
    }
    private const string RandomMembers="""
        public readonly record struct Pair(double Rate,decimal Price);
        public readonly record struct Item(int Id,float F,double D,Half H,decimal M,DateTime T,DateTimeOffset O,float? NF,double? ND,Half? NH,decimal? NM,DateTime? NT,DateTimeOffset? NO,Pair P);
        private static readonly double[] Numbers=[0.0,-0.0,double.NaN,-double.NaN,1.5,-1.5];
        private static readonly decimal[] Prices=[0m,0.00m,-0.0m,1.50m,1.5m,3.00m];
        private static readonly int[] Hours=[0,9,-5];
        private static Item[] Items(){
            var items=new Item[12];
            for(var i=0;i<items.Length;i++){
                var number=Numbers[i%6];
                var price=Prices[i*5%6];
                var time=new DateTime(2026,12,26+i%2,9,0,0,(DateTimeKind)(i%3));
                var offset=new DateTimeOffset(2026,12,26+i%2,12,0,0,TimeSpan.Zero).ToOffset(TimeSpan.FromHours(Hours[i%3]));
                var missing=i%4==3;
                items[i]=new(i+1,(float)number,number,(Half)number,price,time,offset,missing?null:(float)number,missing?null:number,missing?null:(Half)number,missing?null:price,missing?null:time,missing?null:offset,new(number,price));
            }
            return items;
        }
        private static IEnumerable<Item> Rows(){foreach(var item in Items()){yield return item;}}
        """;
    private static readonly string[] KeyTypes=["float","double","Half","decimal","DateTime","DateTimeOffset","float?","double?","Half?","decimal?","DateTime?","DateTimeOffset?","Pair","int"];
    private static readonly Dictionary<string,string> Columns=new(){["float"]="F",["double"]="D",["Half"]="H",["decimal"]="M",["DateTime"]="T",["DateTimeOffset"]="O",["Pair"]="P",["int"]="Id"};
    private static T Any<T>(Random random,params T[] values)=>values[random.Next(values.Length)];
    /// <summary><paramref name="row"/> を読む <paramref name="type"/> 型の式を、無作為に作る。</summary>
    private static string Expression(Random random,string type,string row,int depth){
        if(type.EndsWith('?')){
            var inner=type[..^1];
            return depth==0||random.Next(3)==0?$"{row}.N{Columns[inner]}":random.Next(3)switch{
                0=>$"({row}.Id>{random.Next(12)}?null:({type})({Expression(random,inner,row,depth-1)}))",
                1=>$"({row}.N{Columns[inner]}??{Expression(random,inner,row,depth-1)})",
                _=>$"(({type})({Expression(random,inner,row,depth-1)}))",
            };
        }else if(depth==0||random.Next(4)==0){
            return random.Next(4)!=0?$"{row}.{Columns[type]}":type switch{
                "float"=>Any(random,"-0f","float.NaN","1.50f"),
                "double"=>Any(random,"-0.0","double.NaN","1.50"),
                "Half"=>Any(random,"Half.NaN","Half.NegativeZero"),
                "decimal"=>Any(random,"0.00m","-0.0m","1.50m","3m"),
                "DateTime"=>Any(random,"new DateTime(2026,12,26,9,0,0)","default(DateTime)"),
                "DateTimeOffset"=>"new DateTimeOffset(2026,12,26,21,0,0,TimeSpan.FromHours(9))",
                "Pair"=>"new Pair(-0.0,0.00m)",
                _=>random.Next(5).ToString(global::System.Globalization.CultureInfo.InvariantCulture),
            };
        }
        string Next(string next)=>Expression(random,next,row,depth-1);
        return random.Next(4)==0?$"({row}.Id>{random.Next(12)}?{Next(type)}:{Next(type)})":type switch{
            "float"=>Any(random,$"(-{Next(type)})",$"Math.Max({Next(type)},{Next(type)})",$"(float)({Next("double")})"),
            "double"=>Any(random,$"({Next(type)}+{Next(type)})",$"({Next(type)}*0)",$"Math.Min({Next(type)},{Next(type)})",$"(double)({Next("decimal")})",$"(double)({Next("int")})",$"{row}.P.Rate",$"{row}.ND.GetValueOrDefault()"),
            "Half"=>Any(random,$"(-{Next(type)})",$"(Half)({Next("double")})"),
            "decimal"=>Any(random,$"({Next(type)}+{Next(type)})",$"({Next(type)}*{Next(type)})",$"Math.Max({Next(type)},{Next(type)})",$"(decimal)({Next("int")})",$"{row}.P.Price",$"{row}.NM.GetValueOrDefault()"),
            "DateTime"=>Any(random,$"{Next(type)}.Date",$"{Next(type)}.AddDays({random.Next(2)})",$"DateTime.SpecifyKind({Next(type)},DateTimeKind.Local)",$"{Next("DateTimeOffset")}.UtcDateTime",$"{row}.NT.GetValueOrDefault()"),
            "DateTimeOffset"=>Any(random,$"{Next(type)}.ToOffset(TimeSpan.FromHours({random.Next(4)}))",$"{Next(type)}.AddDays({random.Next(2)})"),
            "Pair"=>$"new Pair({Next("double")},{Next("decimal")})",
            _=>$"({Next(type)}%{random.Next(2,5)})",
        };
    }
    private static string RandomQuery(Random random){
        var source=Any(random,"stored","array","rows","stored.Where(i=>i.Id>2)","rows.Take(9)","array.Concat(rows)");
        var second=Any(random,"stored","array","rows");
        var types=Enumerable.Range(0,random.Next(1,4)).Select(_=>Any(random,KeyTypes)).ToArray();
        var form=random.Next(3);
        string Key(string row){
            var values=types.Select(type=>$"({type})({Expression(random,type,row,2)})").ToArray();
            if(form==0){
                return "new{"+string.Join(",",values.Select(static (value,index)=>$"K{index}={value}"))+"}";
            }else if(form==1&&values.Length>1){
                return "("+string.Join(",",values)+")";
            }else{
                types=types[..1];
                return values[0];
            }
        }
        var first=Key("l");
        return random.Next(6)switch{
            0=>$"{source}.Join({second},l=>{first},r=>{Key("r")},(l,r)=>l.Id*100+r.Id)",
            1=>$"{source}.GroupJoin({second},l=>{first},r=>{Key("r")},(l,r)=>l.Id*100+r.Count())",
            2=>$"{source}.LeftJoin({second},l=>{first},r=>{Key("r")},(l,r)=>l.Id*100+r.Id)",
            3=>$"{source}.DistinctBy(l=>{first}).Select(l=>l.Id)",
            4=>$"{source}.UnionBy({second},l=>{first}).Select(l=>l.Id)",
            _=>$"from l in {source} join r in {second} on {first} equals {Key("r")} join o in stored on r.M equals o.M+0.0m select l.Id*10000+r.Id*100+o.Id",
        };
    }
    // 無作為に作ったキーの結合と重複除去が、そろえた後も System.Linq と同じ結果になる。
    [Theory,Trait("Category","Integration")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void RandomKeysKeepTheirResult(int seed){
        var random=new Random(seed);
        var queries=Enumerable.Range(0,12).Select(_=>RandomQuery(random)).ToArray();
        const string stored="global::Seamless.Collections.Partitioned.HashSet<Item>";
        const string create="using var store=global::Seamless.Execution.Store.CreateTemporary();using var data=global::Seamless.Collections.Partitioned.StoreExtensions.CreatePartitionedHashSet<Item>(store);using var stored=data.Create();foreach(var item in Items()){stored.Add(item);}";
        var generated=LinqExpansionResultTests.AssertSameResult("F()",RandomMembers
            +$"static string F(){{{create}return string.Join(\"/\",new string[]{{{string.Join(",",queries.Select(static (_,index)=>$"Q{index}(stored,Items(),Rows())"))}}});}}"
            +string.Concat(queries.Select((query,index)=>$"\nstatic string Q{index}({stored} stored,Item[] array,IEnumerable<Item> rows)=>string.Join(\"|\",{query});")));
        Assert.NotEmpty(Found(generated));
    }
    // 見えない負の定数を引く式は、x--1 にならない。省いた引数の -0.0 は、符号が残る。
    [Theory,Trait("Category","Integration")]
    [InlineData("double","-0.0")]
    [InlineData("double","-1.5")]
    [InlineData("double","double.NegativeInfinity")]
    [InlineData("float","-0f")]
    [InlineData("float","-1.5f")]
    [InlineData("decimal","-1.50m")]
    [InlineData("decimal","-0.0m")]
    [InlineData("int","-1")]
    [InlineData("int","int.MinValue")]
    [InlineData("long","-1")]
    [InlineData("long","long.MinValue")]
    [InlineData("short","-1")]
    [InlineData("sbyte","-1")]
    [InlineData("Level","Level.Low")]
    public void NegativeConstantsAreWritten(string type,string value){
        var number=type=="Level"?"(int)Limit":"Limit";
        const string members="public enum Level{Low=-1,High=1}";
        LinqExpansionResultTests.AssertSameResult($"names.Select(v=>v.Length-{number}).ToArray()",members+$"private const {type} Limit={value};");
        if(!value.EndsWith("MinValue",StringComparison.Ordinal)){
            // 最小の整数は、符号を反転できない。
            LinqExpansionResultTests.AssertSameResult($"names.Select(v=>-{number}).ToArray()",members+$"private const {type} Limit={value};");
        }else{
        }
        var shown=type=="decimal"?"string.Join(\",\",decimal.GetBits(limit))":type=="double"?"BitConverter.DoubleToInt64Bits(limit)":type=="float"?"BitConverter.SingleToInt32Bits(limit)":"limit";
        LinqExpansionResultTests.AssertSameResult("F(names)",members+$"static string F(string[] names)=>string.Join(\"|\",Lines(names))+string.Join(\"|\",names.Select(v=>One(v)));static string One(string text,{type} limit={value})=>text+{shown};static string[] Lines(string[] names,{type} limit={value})=>names.Select(name=>name+{shown}).ToArray();");
    }
}
