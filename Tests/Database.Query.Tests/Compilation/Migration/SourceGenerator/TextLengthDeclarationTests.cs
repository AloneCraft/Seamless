using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;

namespace Test.SourceGenerator;

/// <summary>文字列の列の上限を .NET 標準の [MaxLength] で宣言し、書き込みと SQL の定義に使うことを確かめる。</summary>
public sealed class TextLengthDeclarationTests{
    private const string source="""
        #nullable enable
        using MaxLengthAttribute=System.ComponentModel.DataAnnotations.MaxLengthAttribute;
        using Seamless.Database;
        namespace Sample{
            internal static partial class DatabaseGenerator;
            public sealed partial class Catalog:DatabaseContainer{
                private Catalog(DatabaseContainerOptions options):base(options){}
                public static Catalog Open()=>new(DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1});
                public static bool Run(){
                    using var db=Open();
                    // 上限ちょうどは書ける。上限の無い列と NULL は止めない。
                    db.dbo.Item.Insert(new(new("ABCDE"),"12345678",null,new string('x',500)));
                    // 長すぎる鍵で探しても、見つからないだけで例外にしない。
                    if(db.dbo.Item.ContainsKey(new("ABCDEF"))){return false;}
                    if(!Fails("Code",()=>db.dbo.Item.Insert(new(new("ABCDEF"),"1",null,"")))){return false;}
                    if(!Fails("Item Name",()=>db.dbo.Item.Insert(new(new("B"),"123456789",null,"")))){return false;}
                    if(!Fails("Note",()=>db.dbo.Item.Insert(new(new("B"),"1","1234",null!)))){return false;}
                    if(!Fails("Item Name",()=>db.dbo.Item.Update(new("ABCDE"),row=>row with{Name="123456789"}))){return false;}
                    if(!Fails("Code",()=>db.dbo.Item.Update(new("ABCDE"),row=>row with{Code="ABCDEF"}))){return false;}
                    if(!Fails("Item Name",()=>db.dbo.Item.InsertRange([new(new("C"),"1",null,""),new(new("D"),"123456789",null,"")]))){return false;}
                    using(var tx=db.BeginTransaction()){
                        if(!Fails("Item Name",()=>tx.dbo.Item.Insert(new(new("E"),"123456789",null,"")))){return false;}
                    }
                    // 止めた書き込みは1行も残らない。
                    return db.dbo.Item.Count==1&&db.dbo.Item.ContainsKey(new("ABCDE"));
                }
                private static bool Fails(string column,System.Action write){
                    try{write();return false;}
                    catch(Seamless.Database.Query.SqlQueryException error){return error.Number==8152&&error.Message.Contains("."+column+":",System.StringComparison.Ordinal);}
                }
            }
        }
        namespace Sample.Tables.dbo{
            public partial struct Item{
                [Key,MaxLength(5)]
                public partial string Code{get;init;}
                [SqlName("Item Name"),MaxLength(8),Collation("Latin1_General_100_CI_AS")]
                public partial string Name{get;init;}
                [MaxLength(3)]
                public partial string? Note{get;init;}
                public partial string Body{get;init;}
            }
        }
        """;

    [Fact,Trait("Category","Unit")]
    public void WritesFromCSharpStopAtTheDeclaredLength()=>Use(static type=>{
        Assert.True((bool)type.GetMethod("Run")!.Invoke(null,null)!);
    });

    [Fact,Trait("Category","Unit")]
    public void SqlDefinitionUsesTheDeclaredLength()=>Use(static type=>{
        var table=Assert.Single(SeamlessCatalogReader.Read(type).Catalog.Schemas.Single(static schema=>schema.Name=="dbo").Tables);
        Assert.Equal(["nvarchar(5)","nvarchar(8)","nvarchar(3)","nvarchar(max)"],table.Columns.Select(static column=>SqlServerSchemaScript.TypeText(column.Type)));
        Assert.Equal([false,false,true,false],table.Columns.Select(static column=>column.Type.IsNullable));
        Assert.Equal("Latin1_General_100_CI_AS",table.Columns[1].Type.Collation);
        Assert.Equal(["Code"],table.PrimaryKey!.Columns.Select(static column=>column.Name));
    });

    [Theory,Trait("Category","Unit")]
    [InlineData("[MaxLength(5)] public partial int Value{get;init;}","only for string columns")]
    [InlineData("[MaxLength(5)] public partial byte[] Value{get;init;}","only for string columns")]
    [InlineData("[MaxLength] public partial string Value{get;init;}","between 1 and 4000")]
    [InlineData("[MaxLength(0)] public partial string Value{get;init;}","between 1 and 4000")]
    [InlineData("[MaxLength(4001)] public partial string Value{get;init;}","between 1 and 4000")]
    [InlineData("[MaxLength(5)] public partial string Value{get;init;} internal static readonly TableColumnRule[] ColumnRules=[new(nameof(Value)){Length=5}];","both MaxLength and ColumnRules")]
    public void InvalidLengthIsReportedAtTheDeclaration(string declaration,string message){
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",$$"""
            using MaxLengthAttribute=System.ComponentModel.DataAnnotations.MaxLengthAttribute;
            using Seamless.Database;
            namespace Sample{internal static partial class DatabaseGenerator;}
            namespace Sample.Tables.dbo{
                public partial struct Item{
                    [Key]
                    public partial int Id{get;init;}
                    {{declaration}}
                }
            }
            """)]);
        var result=GeneratorTestHelpers.CreateDatabaseDriver().RunGenerators(compilation).GetRunResult();
        var diagnostic=Assert.Single(result.Diagnostics,static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        Assert.Equal("SDB003",diagnostic.Id);
        Assert.Contains(message,diagnostic.GetMessage(),StringComparison.Ordinal);
    }

    private static void Use(Action<Type> check){
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",source)]);
        GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(compilation,out var output,out var diagnostics);
        Assert.DoesNotContain(diagnostics,static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        using var image=new MemoryStream();
        var emitted=output.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics.Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error)));
        image.Position=0;
        var context=new AssemblyLoadContext(nameof(TextLengthDeclarationTests),isCollectible:true);
        try{check(context.LoadFromStream(image).GetType("Sample.Catalog",throwOnError:true)!);}
        finally{context.Unload();}
    }
}
