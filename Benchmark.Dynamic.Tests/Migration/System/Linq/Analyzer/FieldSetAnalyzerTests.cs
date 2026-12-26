using InlineDataAttribute=Benchmark.Dynamic.Worker.RegressionDataAttribute;
using FactAttribute=Benchmark.Dynamic.Worker.RegressionContractAttribute;
using TheoryAttribute=Benchmark.Dynamic.Worker.RegressionContractAttribute;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Seamless.Linq.Analyzers;
namespace Test.System.Linq.Analyzer;
/// <summary>FieldSet のキーと要素に使えない型をコンパイルエラーにする解析器(SEAMFIELD001)の仕様。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class FieldSetAnalyzerTests{
    // FieldSet の形だけの宣言。本体のアセンブリは参照に入れないので、重ならない。
    private const string Declarations="""
        global using System;
        global using System.Collections.Generic;
        global using Seamless.Collections;
        namespace Seamless.Collections{
            public interface IRecord<TKey>{TKey Key{get;init;}}
            [System.Runtime.CompilerServices.CollectionBuilder(typeof(FieldSet),nameof(FieldSet.Create))]
            public readonly struct FieldSet<TKey,T>:IEnumerable<T> where T:IRecord<TKey>{
                private readonly byte[]? bytes;
                public FieldSet<TKey,T> Add(T item)=>this;
                public IEnumerator<T> GetEnumerator()=>throw null!;
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>throw null!;
            }
            [System.Runtime.CompilerServices.CollectionBuilder(typeof(FieldSet),nameof(FieldSet.Create))]
            public readonly struct FieldSet<T>:IEnumerable<T>{
                private readonly byte[]? bytes;
                public IEnumerator<T> GetEnumerator()=>throw null!;
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>throw null!;
            }
            public static class FieldSet{
                public static FieldSet<TKey,T> Create<TKey,T>(ReadOnlySpan<T> items) where T:IRecord<TKey> =>default;
                public static FieldSet<T> Create<T>(ReadOnlySpan<T> items)=>default;
            }
        }
        """;
    [Theory]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("short")]
    [InlineData("ushort")]
    [InlineData("int")]
    [InlineData("uint")]
    [InlineData("long")]
    [InlineData("ulong")]
    [InlineData("nint")]
    [InlineData("nuint")]
    [InlineData("Int128")]
    [InlineData("UInt128")]
    [InlineData("bool")]
    [InlineData("char")]
    [InlineData("float")]
    [InlineData("double")]
    [InlineData("Half")]
    [InlineData("decimal")]
    [InlineData("Guid")]
    [InlineData("DateTime")]
    [InlineData("DateTimeOffset")]
    [InlineData("DateOnly")]
    [InlineData("TimeOnly")]
    [InlineData("TimeSpan")]
    [InlineData("DayOfWeek")]
    [InlineData("Kind")]
    [InlineData("int?")]
    [InlineData("decimal?")]
    [InlineData("Pair<int,string>?")]
    [InlineData("(int,string)")]
    [InlineData("KeyValuePair<int,double>")]
    [InlineData("System.Numerics.Vector3")]
    [InlineData("System.Numerics.Vector<int>")]
    [InlineData("System.Runtime.Intrinsics.Vector128<byte>")]
    [InlineData("System.Collections.Immutable.ImmutableArray<int>")]
    [InlineData("string")]
    [InlineData("byte[]")]
    [InlineData("string[]")]
    [InlineData("int[][]")]
    [InlineData("Pair<Class,double[]>[]")]
    [InlineData("Class")]
    [InlineData("Derived")]
    [InlineData("Plain")]
    [InlineData("Inline")]
    [InlineData("Buffer")]
    [InlineData("Apart")]
    [InlineData("SameBits")]
    [InlineData("FieldSet<int>")]
    [InlineData("Pair<Pair<bool,Kind>,Pair<long,Pair<byte,string>>>")]
    public async Task UsableTypeIsAcceptedAsKeyAndColumn(string type){
        Assert.Empty(await Analyze("""
            using System.Runtime.InteropServices;
            enum Kind:byte{A,B}
            readonly record struct Pair<TFirst,TSecond>(TFirst First,TSecond Second);
            sealed record Class(int Value,string? Name);
            abstract record Base(double Weight){private byte[]? bytes;}
            sealed record Derived(double Weight,Class Inner):Base(Weight);
            sealed class Plain{private int number;public static object? Shared;public const double Rate=1.5;public object Computed=>1;}
            [System.Runtime.CompilerServices.InlineArray(4)]struct Inline{private double item;}
            unsafe struct Buffer{public fixed double Items[4];}
            //重なっていない列と、そろえる必要のない列の重なり
            [StructLayout(LayoutKind.Explicit)]struct Apart{[FieldOffset(0)]public double Number;[FieldOffset(8)]public decimal Price;[FieldOffset(24)]public int Last;}
            [StructLayout(LayoutKind.Explicit)]struct SameBits{[FieldOffset(0)]public long Whole;[FieldOffset(4)]public int High;[FieldOffset(0)]public Guid All;}
            readonly record struct ByKey(TYPE Key,int Amount):IRecord<TYPE>;
            readonly record struct ByColumn(int Key,TYPE Other):IRecord<int>;
            sealed record ByClass(int Key,TYPE Other):IRecord<int>;
            class C{
                FieldSet<TYPE> values;
                FieldSet<TYPE,ByKey> keys;
                FieldSet<int,ByColumn> columns;
                FieldSet<int,ByClass> classes;
            }
            """.Replace("TYPE",type)));
    }
    [Theory]
    [InlineData("object","object","中身の型が決まらない")]
    [InlineData("dynamic","dynamic","中身の型が決まらない")]
    [InlineData("IDisposable","System.IDisposable","インターフェースは中身の型が決まらない")]
    [InlineData("IReadOnlyList<int>","System.Collections.Generic.IReadOnlyList<int>","インターフェースは中身の型が決まらない")]
    [InlineData("Action","System.Action","デリゲートは保存できない")]
    [InlineData("Handler","Handler","デリゲートは保存できない")]
    [InlineData("Open","Open","sealed でない")]
    [InlineData("OpenRecord","OpenRecord","sealed でない")]
    [InlineData("List<int>","System.Collections.Generic.List<int>","System のクラスは string だけ使える")]
    [InlineData("Version","System.Version","System のクラスは string だけ使える")]
    [InlineData("Array","System.Array","System のクラスは string だけ使える")]
    [InlineData("System.Numerics.Vector<float>","System.Numerics.Vector<float>","中の小数の値をそろえられない")]
    [InlineData("System.Runtime.Intrinsics.Vector64<float>","System.Runtime.Intrinsics.Vector64<float>","中の小数の値をそろえられない")]
    [InlineData("System.Runtime.Intrinsics.Vector128<double>","System.Runtime.Intrinsics.Vector128<double>","中の小数の値をそろえられない")]
    [InlineData("System.Runtime.Intrinsics.Vector256<double>","System.Runtime.Intrinsics.Vector256<double>","中の小数の値をそろえられない")]
    [InlineData("System.Runtime.Intrinsics.Vector512<double>","System.Runtime.Intrinsics.Vector512<double>","中の小数の値をそろえられない")]
    public async Task UnusableTypeIsRejectedAsKeyAndColumn(string type,string shown,string reason){
        var diagnostics=await Analyze("""
            class Open{}
            record OpenRecord(int Value);
            delegate void Handler();
            readonly record struct Wrap<TValue>(TValue Value);
            readonly record struct ByKey(BOUND Key):IRecord<BOUND>;
            readonly record struct ByColumn(int Key,TYPE Direct,Wrap<TYPE>[] Nested):IRecord<int>;
            class C{
                FieldSet<TYPE> values;
                FieldSet<TYPE[]> arrays;
                FieldSet<BOUND,ByKey> keys;
                FieldSet<int,ByColumn> columns;
            }
            """.Replace("TYPE",type).Replace("BOUND",type=="dynamic"?"object":type));
        var keyType=shown=="dynamic"?"object":shown;
        Assert.Equal(4,diagnostics.Length);
        AssertDiagnostic(diagnostics[0],$"FieldSet<{type}>",$"（要素の型 {shown}：{reason}）");
        AssertDiagnostic(diagnostics[1],$"FieldSet<{type}[]>",$"（要素[] の型 {shown}：{reason}）");
        AssertDiagnostic(diagnostics[2],$"FieldSet<{(type=="dynamic"?"object":type)},ByKey>",$"（キーの型 {keyType}：{reason}）");
        AssertDiagnostic(diagnostics[3],"FieldSet<int,ByColumn>",$"（要素の列 Direct の型 {shown}：{reason}、要素の列 Nested[].Value の型 {shown}：{reason}）");
    }
    [Fact]
    public async Task MultidimensionalArrayIsRejected(){
        var diagnostics=await Analyze("""
            class C{FieldSet<int[,]> values;FieldSet<int[][,]> arrays;}
            """);
        Assert.Equal(2,diagnostics.Length);
        AssertDiagnostic(diagnostics[0],"FieldSet<int[,]>","（要素の型 int[,]：多次元の配列）");
        AssertDiagnostic(diagnostics[1],"FieldSet<int[][,]>","（要素[] の型 int[,]：多次元の配列）");
    }
    [Fact]
    public async Task PointerColumnIsRejected(){
        var diagnostics=await Analyze("""
            unsafe struct Row:IRecord<int>{public int Key{get;init;}public int* Address;public delegate*<int> Function;}
            class C{FieldSet<int,Row> rows;}
            """);
        AssertDiagnostic(Assert.Single(diagnostics),"FieldSet<int,Row>","（要素の列 Address の型 int*：ポインターは保存できない、要素の列 Function の型 delegate*<int>：ポインターは保存できない）");
    }
    [Fact]
    public async Task ElementClassMustBeSealedAndInheritedColumnsAreChecked(){
        var diagnostics=await Analyze("""
            record Open(int Key):IRecord<int>;
            abstract record Base(int Key,object? Tag):IRecord<int>;
            sealed record Row(int Key,object? Tag,string Name):Base(Key,Tag);
            sealed class Good:IRecord<int>{public int Key{get;init;}private string? name;}
            class C{
                FieldSet<int,Open> open;
                FieldSet<int,IRecord<int>> interfaces;
                FieldSet<int,Row> rows;
                FieldSet<int,Good> good;
            }
            """);
        Assert.Equal(3,diagnostics.Length);
        AssertDiagnostic(diagnostics[0],"FieldSet<int,Open>","（要素の型 Open：sealed でない）");
        AssertDiagnostic(diagnostics[1],"FieldSet<int,IRecord<int>>","（要素の型 Seamless.Collections.IRecord<int>：インターフェースは中身の型が決まらない）");
        AssertDiagnostic(diagnostics[2],"FieldSet<int,Row>","（要素の列 Tag の型 object：中身の型が決まらない）");
    }
    [Fact]
    public async Task ClassInheritingSystemClassIsRejected(){
        var diagnostics=await Analyze("""
            sealed class Numbers:List<int>{}
            abstract class Middle:Exception{}
            sealed class Far:Middle{}
            sealed class Row:List<int>,IRecord<int>{public int Key{get;init;}}
            readonly record struct Column(int Key,Numbers? Items,Far[] Errors):IRecord<int>;
            //利用者のクラスを継ぐ。System のインターフェースを実装するだけなら使える
            abstract class Root{private int number;}
            abstract class Inner:Root{protected string? name;}
            sealed class Good:Inner,IRecord<int>,IComparable<Good>{public int Key{get;init;}public int CompareTo(Good? other)=>0;}
            readonly record struct GoodColumn(int Key,Good Value):IRecord<int>;
            class C{
                FieldSet<Numbers> numbers;
                FieldSet<Far> far;
                FieldSet<int,Row> rows;
                FieldSet<int,Column> columns;
                FieldSet<Good> values;
                FieldSet<int,Good> good;
                FieldSet<int,GoodColumn> goodColumns;
            }
            """);
        Assert.Equal(4,diagnostics.Length);
        AssertDiagnostic(diagnostics[0],"FieldSet<Numbers>","（要素の型 Numbers：System のクラスを継いでいる）");
        AssertDiagnostic(diagnostics[1],"FieldSet<Far>","（要素の型 Far：System のクラスを継いでいる）");
        AssertDiagnostic(diagnostics[2],"FieldSet<int,Row>","（要素の型 Row：System のクラスを継いでいる）");
        AssertDiagnostic(diagnostics[3],"FieldSet<int,Column>","（要素の列 Items の型 Numbers：System のクラスを継いでいる、要素の列 Errors[] の型 Far：System のクラスを継いでいる）");
    }
    [Fact]
    public async Task TypeContainingItselfIsRejected(){
        var diagnostics=await Analyze("""
            sealed record Node(int Key,Node? Next):IRecord<int>;
            readonly record struct Tree(int Key,Tree[] Children):IRecord<int>;
            sealed record First(int Key,Second Other):IRecord<int>;
            sealed record Second(First[] Back);
            sealed record Growing<TValue>(int Key,Growing<TValue[]>? Left,Growing<TValue?[]>? Right,object Tag):IRecord<int>;
            //同じ型が2回出るだけなら、自分を含むことにはならない
            sealed record Leaf(int Value);
            readonly record struct Twice(int Key,Leaf Left,Leaf Right):IRecord<int>;
            //集合を通した自分は、中身がバイトの列なので使える
            sealed record Folder(int Key,FieldSet<int,Folder> Children):IRecord<int>;
            class C{
                FieldSet<int,Node> nodes;
                FieldSet<int,Tree> trees;
                FieldSet<int,First> firsts;
                FieldSet<int,Growing<int>> growing;
                FieldSet<int,Twice> twice;
            }
            """);
        Assert.Equal(4,diagnostics.Length);
        AssertDiagnostic(diagnostics[0],"FieldSet<int,Node>","（要素の列 Next の型 Node：自分を含む）");
        AssertDiagnostic(diagnostics[1],"FieldSet<int,Tree>","（要素の列 Children[] の型 Tree：自分を含む）");
        AssertDiagnostic(diagnostics[2],"FieldSet<int,First>","（要素の列 Other.Back[] の型 First：自分を含む）");
        AssertDiagnostic(diagnostics[3],"FieldSet<int,Growing<int>>","（要素の型 Growing<int>：入れ子の型が多すぎるか、終わらない）");
    }
    [Fact]
    public async Task OverlappingColumnThatNeedsNormalizationIsRejected(){
        var diagnostics=await Analyze("""
            using System.Runtime.InteropServices;
            readonly record struct Money(long Id,double Amount);
            [StructLayout(LayoutKind.Explicit)]struct Same{[FieldOffset(0)]public double Number;[FieldOffset(0)]public long Bits;}
            [StructLayout(LayoutKind.Explicit)]struct Partial{[FieldOffset(0)]public int Low;[FieldOffset(0)]public Money Whole;[FieldOffset(12)]public short Part;}
            [StructLayout(LayoutKind.Explicit)]unsafe struct Fixed{[FieldOffset(0)]public fixed float Items[4];[FieldOffset(12)]public int Last;}
            [StructLayout(LayoutKind.Explicit)]struct Property{[field:FieldOffset(0)]public DateTime Time{get;set;}[field:FieldOffset(4)]public int Half{get;set;}}
            [StructLayout(LayoutKind.Explicit)]struct Null{[FieldOffset(0)]public int? Value;[FieldOffset(0)]public byte First;}
            class C{
                FieldSet<Same> same;
                FieldSet<Partial> partial;
                FieldSet<Fixed> buffer;
                FieldSet<Property> property;
                FieldSet<Null> empty;
            }
            """);
        Assert.Equal(5,diagnostics.Length);
        AssertDiagnostic(diagnostics[0],"FieldSet<Same>","（要素の列 Number の型 double：列 Bits と重なっていて、値をそろえられない）");
        AssertDiagnostic(diagnostics[1],"FieldSet<Partial>","（要素の列 Whole の型 Money：列 Low と重なっていて、値をそろえられない）");
        AssertDiagnostic(diagnostics[2],"FieldSet<Fixed>","（要素の列 Items の型 float*：列 Last と重なっていて、値をそろえられない）");
        AssertDiagnostic(diagnostics[3],"FieldSet<Property>","（要素の列 Time の型 System.DateTime：列 Half と重なっていて、値をそろえられない）");
        AssertDiagnostic(diagnostics[4],"FieldSet<Null>","（要素の列 Value の型 int?：列 First と重なっていて、値をそろえられない）");
    }
    [Fact]
    public async Task OverlappingReferenceColumnIsRejected(){
        var diagnostics=await Analyze("""
            using System.Runtime.InteropServices;
            readonly record struct Name(string Text);
            [StructLayout(LayoutKind.Explicit)]struct Different{[FieldOffset(0)]public string Text;[FieldOffset(0)]public byte[] Raw;}
            [StructLayout(LayoutKind.Explicit)]struct Same{[FieldOffset(0)]public string First;[FieldOffset(0)]public string Second;}
            [StructLayout(LayoutKind.Explicit)]struct Holder{[FieldOffset(0)]public Name Value;[FieldOffset(0)]public byte[] Raw;}
            [StructLayout(LayoutKind.Explicit)]sealed class Class{[FieldOffset(0)]public string? Text;[FieldOffset(0)]public byte[]? Raw;}
            [StructLayout(LayoutKind.Explicit)]abstract class Base{[FieldOffset(0)]public string? Text;[FieldOffset(0)]public byte[]? Raw;}
            sealed class Derived:Base{}
            //場所を指定しても、重ならなければ使える
            [StructLayout(LayoutKind.Explicit)]struct Apart{[FieldOffset(0)]public string First;[FieldOffset(8)]public string Second;[FieldOffset(16)]public long Number;}
            class C{
                FieldSet<Different> different;
                FieldSet<Same> same;
                FieldSet<Holder> holder;
                FieldSet<Class> classes;
                FieldSet<Derived> derived;
                FieldSet<Apart> apart;
            }
            """);
        Assert.Equal(5,diagnostics.Length);
        AssertDiagnostic(diagnostics[0],"FieldSet<Different>",Both("Text","string","Raw","byte[]"));
        AssertDiagnostic(diagnostics[1],"FieldSet<Same>",Both("First","string","Second","string"));
        AssertDiagnostic(diagnostics[2],"FieldSet<Holder>",Both("Value","Name","Raw","byte[]"));
        AssertDiagnostic(diagnostics[3],"FieldSet<Class>",Both("Text","string","Raw","byte[]"));
        AssertDiagnostic(diagnostics[4],"FieldSet<Derived>",Both("Text","string","Raw","byte[]"));
        static string Both(string first,string firstType,string second,string secondType)=>
            $"（要素の列 {first} の型 {firstType}：列 {second} と重なっていて、同じ場所を違う中身として読むことがある、要素の列 {second} の型 {secondType}：列 {first} と重なっていて、同じ場所を違う中身として読むことがある）";
    }
    //調べる型は255個まで。C0 から C(count-1) まで順に中に持つ
    [Theory]
    [InlineData("FieldSet<int,C0>","int",255,false)]
    [InlineData("FieldSet<int,C0>","int",256,true)]
    //キーを1つだけ持つ集合は、実行時に行の型で包むので1つ多く数える
    [InlineData("FieldSet<C0>","int",254,false)]
    [InlineData("FieldSet<C0>","int",255,true)]
    //decimal と日時は数え、整数、列挙型、string、配列は数えない
    [InlineData("FieldSet<int,C0>","decimal",254,false)]
    [InlineData("FieldSet<int,C0>","decimal",255,true)]
    [InlineData("FieldSet<int,C0>","DateTime",254,false)]
    [InlineData("FieldSet<int,C0>","DateTime",255,true)]
    [InlineData("FieldSet<int,C0>","string",255,false)]
    [InlineData("FieldSet<int,C0>","DayOfWeek",255,false)]
    [InlineData("FieldSet<int,C0>","int[]",255,false)]
    //キーと要素は別々に数える
    [InlineData("FieldSet<C0,Keyed>","int",255,true)]
    [InlineData("FieldSet<C1,Keyed1>","int",255,false)]
    public async Task NumberOfCheckedTypesIsLimited(string written,string last,int count,bool rejected){
        var chain=string.Join("\n",Enumerable.Range(0,count).Select(i=>{
            var next=$"C{i+1}";
            if(i==count-1){
                next=last;
            }else{
            }
            if(i==0){
                return $"readonly record struct C0(int Key,{next} Next):IRecord<int>;";
            }else{
                return $"readonly record struct C{i}({next} Next);";
            }
        }));
        var diagnostics=await Analyze($$"""
            {{chain}}
            readonly record struct Keyed(C0 Key):IRecord<C0>;
            readonly record struct Keyed1(C1 Key):IRecord<C1>;
            class C{ {{written}} values; }
            """);
        if(rejected){
            Assert.Contains("入れ子の型が多すぎるか、終わらない",Assert.Single(diagnostics).GetMessage());
        }else{
            Assert.Empty(diagnostics);
        }
    }
    [Fact]
    public async Task PartialStructThatIsNotRecordIsAccepted(){
        var diagnostics=await Analyze("""
            partial struct Row:IRecord<int>{public int Key{get;init;}}
            partial struct Row{private string? name;public string? Name{get=>this.name;set=>this.name=value;}}
            partial struct Bad:IRecord<int>{public int Key{get;init;}}
            partial struct Bad{private object tag;}
            class C{
                FieldSet<int,Row> rows;
                FieldSet<int,Bad> bad;
            }
            """);
        AssertDiagnostic(Assert.Single(diagnostics),"FieldSet<int,Bad>","（要素の列 tag の型 object：中身の型が決まらない）");
    }
    [Fact]
    public async Task KeyColumnIsNotReportedAgainAsElementColumn(){
        var diagnostics=await Analyze("""
            readonly record struct Both(object Key,object Tag,Action Run):IRecord<object>;
            readonly record struct Computed(object Item,Action Run):IRecord<object>{public object Key{get=>this.Item;init=>this.Item=value;}}
            readonly record struct Explicit(int Amount):IRecord<Action>{Action IRecord<Action>.Key{get;init;}}
            abstract record Base(object Key):IRecord<object>;
            sealed record Inherited(object Key,object Tag):Base(Key);
            readonly record struct KeyOfTwo(object X,int[,] Y);
            readonly record struct Two(KeyOfTwo Key):IRecord<KeyOfTwo>;
            class C{
                //行が Key をそのまま持つとき、ほかの列の同じ型は知らせる
                FieldSet<object,Both> both;
                //キーをほかの列から作るとき、キーと同じ型の列は知らせない
                FieldSet<object,Computed> computed;
                //Key を明示的に実装したとき
                FieldSet<Action,Explicit> hidden;
                //Key を継承元が持つとき
                FieldSet<object,Inherited> inherited;
                //キーの中の列
                FieldSet<KeyOfTwo,Two> two;
            }
            """);
        Assert.Equal(5,diagnostics.Length);
        AssertDiagnostic(diagnostics[0],"FieldSet<object,Both>","（キーの型 object：中身の型が決まらない、要素の列 Tag の型 object：中身の型が決まらない、要素の列 Run の型 System.Action：デリゲートは保存できない）");
        AssertDiagnostic(diagnostics[1],"FieldSet<object,Computed>","（キーの型 object：中身の型が決まらない、要素の列 Run の型 System.Action：デリゲートは保存できない）");
        AssertDiagnostic(diagnostics[2],"FieldSet<Action,Explicit>","（キーの型 System.Action：デリゲートは保存できない）");
        AssertDiagnostic(diagnostics[3],"FieldSet<object,Inherited>","（キーの型 object：中身の型が決まらない、要素の列 Tag の型 object：中身の型が決まらない）");
        AssertDiagnostic(diagnostics[4],"FieldSet<KeyOfTwo,Two>","（キーの列 X の型 object：中身の型が決まらない、キーの列 Y の型 int[,]：多次元の配列）");
    }
    [Fact]
    public async Task EveryWrittenTypeNameIsReportedOnce(){
        var diagnostics=await Analyze("""
            using Alias=Seamless.Collections.FieldSet<object>;
            readonly record struct Row(int Key,object Price):IRecord<int>;
            readonly partial record struct Order(int Key,FieldSet<int,Row> Lines):IRecord<int>;
            readonly partial record struct Order{}
            record Class(FieldSet<int,Row> Lines);
            class Primary(FieldSet<int,Row> lines){public int Count=>lines.GetHashCode();}
            interface IBase<TValue>{}
            class C:IBase<FieldSet<int,Row>>{
                FieldSet<int,Row> field,second;
                Seamless.Collections.FieldSet<int,Row> qualified;
                List<FieldSet<int,Row>> list=new();
                FieldSet<int,Row> Property{get;set;}
                FieldSet<int,Row> Method(FieldSet<int,Row> argument){
                    FieldSet<int,Row> local=default;
                    var created=new FieldSet<int,Row>();
                    FieldSet<int,Row> Local(FieldSet<int,Row> inner)=>inner;
                    Func<int> lambda=()=>default(FieldSet<int,Row>).GetHashCode();
                    var type=typeof(FieldSet<int,Row>);
                    Alias alias=default;
                    var kept=local;
                    kept=kept.Add(new(1,2));
                    return Local(kept);
                }
            }
            """);
        Assert.Equal("FieldSet<object>",TextOf(diagnostics[0]));
        //列・引数3つ、基底1つ、フィールド3つ、プロパティ1つ、メソッド2つ、本体の中6つ
        Assert.Equal(16,diagnostics.Length-1);
        Assert.Equal(diagnostics.Length,diagnostics.Select(static diagnostic=>diagnostic.Location).Distinct().Count());
        var text=diagnostics[0].Location.SourceTree!.ToString();
        var written=text.Split("FieldSet<int,Row>").Length-1;
        Assert.Equal(written,diagnostics.Count(static diagnostic=>TextOf(diagnostic)=="FieldSet<int,Row>"));
    }
    [Fact]
    public async Task CreateIsReportedForInferredAndWrittenTypeArguments(){
        var diagnostics=await Analyze("""
            using static Seamless.Collections.FieldSet;
            readonly record struct Row(int Key,object Tag):IRecord<int>;
            readonly record struct Good(int Key,string Name):IRecord<int>;
            class C{
                void M(object[] values,Row[] rows,Good[] good,Action run){
                    var inferred=FieldSet.Create(values);
                    var elements=FieldSet.Create([run,run]);
                    var whole=FieldSet.Create<Row>(rows);
                    var written=FieldSet.Create<int,Row>(rows);
                    var imported=Create(values);
                    var names=FieldSet.Create(["a","b"]);
                    var usable=FieldSet.Create<int,Good>(good);
                }
                //同じ名前の別の型
                static class Other{public static class FieldSet{public static void Create<T>(T item){}}}
                void N(object item)=>Other.FieldSet.Create(item);
            }
            """);
        Assert.Equal(5,diagnostics.Length);
        AssertDiagnostic(diagnostics[0],"FieldSet.Create(values)","（要素の型 object：");
        AssertDiagnostic(diagnostics[1],"FieldSet.Create([run,run])","（要素の型 System.Action：");
        AssertDiagnostic(diagnostics[2],"FieldSet.Create<Row>(rows)","（要素の列 Tag の型 object：");
        AssertDiagnostic(diagnostics[3],"FieldSet.Create<int,Row>(rows)","（要素の列 Tag の型 object：");
        AssertDiagnostic(diagnostics[4],"Create(values)","（要素の型 object：");
    }
    [Fact]
    public async Task CollectionExpressionIsReportedOnlyAtTypeName(){
        var diagnostic=Assert.Single(await Analyze("""
            class C{FieldSet<object> values=[1,"a"];FieldSet<double> good=[1.5,2.5];}
            """));
        AssertDiagnostic(diagnostic,"FieldSet<object>","（要素の型 object：");
    }
    [Fact]
    public async Task TypeParameterIsAccepted(){
        var diagnostics=await Analyze("""
            readonly record struct Row<TValue>(int Key,TValue Value,TValue[] Values,System.Numerics.Vector<TValue> Vector):IRecord<int>;
            readonly record struct Mixed<TValue>(int Key,TValue Value,object Tag):IRecord<int>;
            class C<TKey,TItem> where TItem:IRecord<TKey>{
                FieldSet<TKey,TItem> set;
                FieldSet<TKey> keys;
                FieldSet<int,Row<TKey>> rows;
                FieldSet<TItem> Make<TOther>(ReadOnlySpan<TItem> items,ReadOnlySpan<TOther> others){FieldSet.Create(others);FieldSet.Create<TKey,TItem>(items);return FieldSet.Create(items);}
                Type open=typeof(FieldSet<,>);
                //型引数のほかの列は調べる
                FieldSet<int,Mixed<TKey>> mixed;
            }
            """);
        AssertDiagnostic(Assert.Single(diagnostics),"FieldSet<int,Mixed<TKey>>","（要素の列 Tag の型 object：");
    }
    [Fact]
    public async Task DocumentationReferenceIsAccepted(){
        Assert.Empty(await Analyze("""
            /// <summary><see cref="FieldSet{TKey,T}"/> <see cref="M(FieldSet{object})"/></summary>
            class C{
                /// <summary><see cref="FieldSet.Create{T}(ReadOnlySpan{T})"/></summary>
                /// <param name="values"><see cref="M(Seamless.Collections.FieldSet{Action})"/></param>
                void M(FieldSet<int> values){}
            }
            """));
    }
    [Fact]
    public async Task InvalidStructContainingItselfDoesNotLoop(){
        //コンパイラーもエラーにする。書いている途中の間違ったソースでも、解析器は終わる
        var diagnostics=await Analyze("""
            using System.Runtime.InteropServices;
            struct Direct:IRecord<int>{public int Key{get;init;}public Direct Self;}
            struct Growing<TValue>:IRecord<int>{public int Key{get;init;}public Growing<Growing<TValue>> First;public Growing<TValue[]> Second;}
            [StructLayout(LayoutKind.Explicit)]struct Overlap{[FieldOffset(0)]public Overlap A;[FieldOffset(0)]public Overlap B;[FieldOffset(0)]public Growing<int> C;}
            class C{
                FieldSet<int,Direct> direct;
                FieldSet<int,Growing<int>> growing;
                FieldSet<Overlap> overlap;
            }
            """,expectedErrors:["CS0523"]);
        Assert.Equal(3,diagnostics.Length);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypeInReferencedAssemblyIsCheckedWhereVisible(bool metadataOnly){
        var library=Compile("""
            public struct Hidden:IRecord<int>{public int Key{get;init;}private object tag;public string Name{get;set;}}
            public readonly record struct Computed(object X):IRecord<object>{public object Key{get=>this.X;init=>this.X=value;}}
            public readonly record struct Direct(object Key,object Tag):IRecord<object>;
            public readonly record struct Good(int Key,string Name):IRecord<int>;
            //参照用のアセンブリーが、本当のフィールドの代わりに置く形
            public struct Opaque:IRecord<int>{public int Key{get;init;}private readonly object _dummy;private readonly int _dummyPrimitive;}
            //クラスの private のフィールドは見えないので、実行時の検査に任せる
            public sealed class Private:IRecord<int>{public int Key{get;init;}private object? tag;}
            public sealed class Public:IRecord<int>{public int Key{get;init;}public object? Tag;}
            public class Open:IRecord<int>{public int Key{get;init;}}
            """,[]);
        using var stream=new MemoryStream();
        var emitted=library.Emit(stream,options:new(metadataOnly:metadataOnly,includePrivateMembers:!metadataOnly));
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        var compilation=CSharpCompilation.Create("Consumer",[Parse("""
            using Seamless.Collections;
            class C{
                FieldSet<int,Hidden> hidden;
                FieldSet<object,Computed> computed;
                FieldSet<object,Direct> direct;
                FieldSet<int,Good> good;
                FieldSet<int,Opaque> opaque;
                FieldSet<int,Private> notVisible;
                FieldSet<int,Public> visible;
                FieldSet<int,Open> open;
            }
            """)],[..References(),MetadataReference.CreateFromImage(stream.ToArray())],Options());
        var diagnostics=await Run(compilation,null,null,[]);
        Assert.Equal(5,diagnostics.Length);
        AssertDiagnostic(diagnostics[0],"FieldSet<int,Hidden>","（要素の列 tag の型 object：中身の型が決まらない）");
        AssertDiagnostic(diagnostics[1],"FieldSet<object,Computed>","（キーの型 object：中身の型が決まらない）");
        AssertDiagnostic(diagnostics[2],"FieldSet<object,Direct>","（キーの型 object：中身の型が決まらない、要素の列 Tag の型 object：中身の型が決まらない）");
        AssertDiagnostic(diagnostics[3],"FieldSet<int,Public>","（要素の列 Tag の型 object：中身の型が決まらない）");
        AssertDiagnostic(diagnostics[4],"FieldSet<int,Open>","（要素の型 Open：sealed でない）");
    }
    [Fact]
    public async Task ErrorCannotBeSuppressedAndFollowsAnalysisOption(){
        const string body="""
            #pragma warning disable SEAMFIELD001
            class C{FieldSet<object> values;void M(object[] items)=>FieldSet.Create(items);}
            """;
        var diagnostics=await Analyze(body);
        Assert.Equal(2,diagnostics.Length);
        Assert.All(diagnostics,static diagnostic=>Assert.True(diagnostic.Severity==DiagnosticSeverity.Error&&!diagnostic.IsSuppressed));
        Assert.Empty(await Analyze(body,"false"));
        Assert.Equal(2,(await Analyze(body,"false","true")).Length);
        Assert.Empty(await Analyze(body,"true","false"));
    }
    private static string TextOf(Diagnostic diagnostic)=>diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);
    private static void AssertDiagnostic(Diagnostic diagnostic,string text,string columns){
        Assert.Equal("SEAMFIELD001",diagnostic.Id);
        Assert.Equal(text,TextOf(diagnostic));
        Assert.Contains(columns,diagnostic.GetMessage());
    }
    private static Task<ImmutableArray<Diagnostic>> Analyze(string body,string? project=null,string? sourceOption=null,string[]? expectedErrors=null)=>
        Run(Compile(body,expectedErrors??[]),project,sourceOption,expectedErrors??[]);
    private static SyntaxTree Parse(string source)=>CSharpSyntaxTree.ParseText(source,new CSharpParseOptions(LanguageVersion.Preview,DocumentationMode.Diagnose));
    private static CSharpCompilationOptions Options()=>new(OutputKind.DynamicallyLinkedLibrary,allowUnsafe:true,nullableContextOptions:NullableContextOptions.Enable);
    // 標準ライブラリーだけを渡す。製品の Runtime は、同じ名前の FieldSet を持つので渡さない。
    private static MetadataReference[] References(){
        var framework=Path.GetDirectoryName(typeof(object).Assembly.Location);
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path=>Path.GetDirectoryName(path)==framework)
            .Select(static path=>(MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();
    }
    private static CSharpCompilation Compile(string body,string[] expectedErrors){
        var compilation=CSharpCompilation.Create("FieldSetAnalyzerTests",[Parse(Declarations),Parse(body)],References(),Options());
        AssertErrors(compilation,expectedErrors);
        return compilation;
    }
    private static void AssertErrors(CSharpCompilation compilation,string[] expectedErrors){
        var errors=compilation.GetDiagnostics().Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Select(static error=>error.Id).Distinct().SequenceEqual(expectedErrors),string.Join(Environment.NewLine,errors.Select(static error=>error.ToString())));
    }
    private static async Task<ImmutableArray<Diagnostic>> Run(CSharpCompilation compilation,string? project,string? sourceOption,string[] expectedErrors){
        AssertErrors(compilation,expectedErrors);
        var diagnostics=await compilation.WithAnalyzers([new FieldSetAnalyzer()],new AnalyzerOptions([],new UnorderedEnumerableAnalyzerTests.OptionProvider(project,sourceOption))).GetAnalyzerDiagnosticsAsync();
        return [..diagnostics.OrderBy(static diagnostic=>diagnostic.Location.SourceSpan.Start)];
    }
}
