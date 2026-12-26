using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Test.SourceGenerator;
/// <summary>コンテナーの錠と表の錠の、組み合わせの検査。合うものはコンパイルでき、合わないものはコード生成のエラーになる。</summary>
public sealed class PartitionedContainerGenerator{
    private const string TwoTables="Set<int,Item> Items{get;} [TableLock(TableLockKind.Table)]Dictionary<string,int> Names{get;}";
    private const string PlainTables="Set<int,Item> Items{get;} HashSet<string> Names{get;}";
    private const string RangeTables="[TableLock(TableLockKind.Range)]Set<int,Item> Items{get;} [TableLock(TableLockKind.Range)]Dictionary<string,int> Names{get;}";
    [Theory]
    [InlineData("",RangeTables,"SeparateLocks","RangeLock")]
    [InlineData("",TwoTables,"SeparateLocks","TableLock")]
    [InlineData("(ContainerLockKind.PerTable)",PlainTables,"SeparateLocks","TableLock")]
    [InlineData("(ContainerLockKind.Database)",PlainTables,"DatabaseLock","GuardedByDatabase")]
    [InlineData("(ContainerLockKind.SingleUser)",PlainTables,"SingleUser","SingleUser")]
    public void MatchingLocksCompile(string kind,string tables,string container,string table){
        var (compilation,errors)=Generate(kind,"sealed partial",tables);
        Assert.Empty(errors);
        Assert.Empty(compilation.GetDiagnostics().Where(static each=>each.Severity==DiagnosticSeverity.Error));
        var shop=compilation.GetTypeByMetadataName("Sample.Shop")!;
        Assert.Equal(container,shop.BaseType!.TypeArguments[0].Name);
        Assert.All(["Items","Names"],name=>Assert.Equal(table,((INamedTypeSymbol)((IPropertySymbol)shop.GetMembers(name)[0]).Type).TypeArguments[^1].Name));
    }
    [Theory]
    [InlineData("(ContainerLockKind.Database)","sealed partial",TwoTables,"SDB020")]
    [InlineData("(ContainerLockKind.SingleUser)","sealed partial",TwoTables,"SDB020")]
    [InlineData("(ContainerLockKind.Database)","sealed partial","[TableLock(TableLockKind.Range)]HashSet<int> Names{get;}","SDB020")]
    [InlineData("(ContainerLockKind.SingleUser)","sealed partial","[TableLock(TableLockKind.Range)]HashSet<int> Names{get;}","SDB020")]
    [InlineData("","sealed partial","[TableLock((TableLockKind)99)]HashSet<int> Names{get;}","SDB020")]
    [InlineData("((ContainerLockKind)99)","sealed partial",PlainTables,"SDB019")]
    [InlineData("","sealed",PlainTables,"SDB019")]
    [InlineData("","sealed partial","","SDB019")]
    [InlineData("","sealed partial","System.Collections.Generic.HashSet<int> Names{get;}","SDB019")]
    [InlineData("","sealed partial","HashSet<int> Names{get;set;}","SDB019")]
    [InlineData("","sealed partial","void Names();","SDB019")]
    public void OthersAreRefused(string kind,string modifiers,string tables,string expected){
        var (_,errors)=Generate(kind,modifiers,tables);
        Assert.Equal(expected,Assert.Single(errors).Id);
    }
    /// <summary>生成したコードを手で書き換えても、合わない錠は型の制約で断る。</summary>
    [Fact]public void ConstraintsRefuseMismatch(){
        var compilation=GeneratorTestHelpers.CreateCompilation([("Sample.cs","""
            using Seamless.Collections.Partitioned;
            using Seamless.Execution;
            sealed class Shop(Store store):PartitionedContainer<DatabaseLock>(store,0){
                public object Create()=>this.CreateHashSet<int,TableLock>("names");
            }
            """)]);
        Assert.Contains(compilation.GetDiagnostics(),static each=>each.Id=="CS0315");
    }
    private static (Compilation,Diagnostic[]) Generate(string kind,string modifiers,string tables){
        var source=$$"""
            using Seamless.Collections.Partitioned;
            namespace Sample;
            public readonly record struct Item(int Id,long Value):Seamless.Collections.IRecord<int>{
                public int Key{get=>this.Id;init=>this.Id=value;}
            }
            [PartitionedContainer{{kind}}]public {{modifiers}} class Shop{
                public interface ITables{ {{tables}} }
            }
            """;
        CSharpGeneratorDriver.Create([new global::Seamless.Database.Generator.PartitionedContainerGenerator().AsSourceGenerator()],parseOptions:GeneratorTestHelpers.ParseOptions)
            .RunGeneratorsAndUpdateCompilation(GeneratorTestHelpers.CreateCompilation([("Sample.cs",source)]),out var compilation,out var diagnostics);
        return (compilation,[..diagnostics]);
    }
}
