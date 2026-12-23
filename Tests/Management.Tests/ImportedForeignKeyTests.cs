using System.Reflection;
using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>SQL Server から取り込んだ外部キー(規則の一覧 ForeignKeyRules)が、行の変更で守られることを確かめる。</summary>
public sealed class ImportedForeignKeyTests:IDisposable{
    private const string Source="""
        using Seamless.Database;
        namespace Imported{
        internal static partial class DatabaseGenerator;
        public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables{
            public partial struct Parents{[Key] public partial int Id{get;} public partial int Code{get;}}
            public partial struct Children{[Key] public partial int Id{get;} CHILD public partial int? ParentId{get;}
                internal static readonly TableForeignKey[] ForeignKeyRules=[new TableForeignKey<Parents>(){Name="FK_Import",Columns=[new(nameof(ParentId),nameof(Parents.TARGET))]OPTIONS}];
            }
        }
        }
        """;
    private readonly List<AssemblyLoadContext> contexts=[];
    public void Dispose(){foreach(var context in this.contexts){context.Unload();}}
    private DatabaseContainer Open(string options="",string attribute="",string target="Id"){
        var source=Source.Replace("OPTIONS",options,StringComparison.Ordinal).Replace("CHILD",attribute,StringComparison.Ordinal).Replace("TARGET",target,StringComparison.Ordinal);
        var compiled=new RuntimeCompiler().Compile(new("1",[new("imported.cs",source)],[]));
        Assert.DoesNotContain(compiled.Result.Diagnostics,static item=>item.Severity=="Error");
        var context=new AssemblyLoadContext("ImportedForeignKey_"+Guid.NewGuid(),true);
        this.contexts.Add(context);
        var type=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes)).GetType("Imported.Db")!;
        return (DatabaseContainer)Activator.CreateInstance(type,DatabaseContainerOptions.InMemory with{
            IndexSize=1024,PageSize=1<<20,MemorySize=1<<24,SegmentSize=1<<24,
            TemporaryDirectory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"))
        })!;
    }
    private static dynamic Row(DatabaseContainer database,string table,int id,int? other)=>
        Activator.CreateInstance(database.GetType().Assembly.GetType("Imported.Tables."+table)!,Key(database,table,id),other)!;
    private static dynamic Key(DatabaseContainer database,string table,int id)=>
        Activator.CreateInstance(database.GetType().Assembly.GetType("Imported.Keys."+table)!,id)!;

    [Theory]
    [InlineData("")]
    [InlineData(",IsSystemNamed=true")]
    [InlineData(",IsNotTrusted=true")]
    [InlineData(",Delete=ForeignKeyAction.Cascade")]
    [InlineData(",Delete=ForeignKeyAction.SetNull,Update=ForeignKeyAction.Cascade")]
    public void EnabledRuleRejectsMissingParentAndReferencedDelete(string options){
        using var database=this.Open(options);
        dynamic db=database;
        db.Parents.Insert(Row(database,"Parents",1,10));
        db.Children.Insert(Row(database,"Children",1,1));
        db.Children.Insert(Row(database,"Children",2,null));
        var error=DatabaseAssertions.Throws<ForeignKeyViolationException>(()=>{db.Children.Insert(Row(database,"Children",3,99));});
        Assert.Contains("FK_Import",error.Message,StringComparison.Ordinal);
        DatabaseAssertions.Throws<ForeignKeyViolationException>(()=>db.Parents.Delete(Key(database,"Parents",1)));
        Assert.Equal(1,(int)db.Parents.Count);
        Assert.Equal(2,(int)db.Children.Count);
        db.Children.Delete(Key(database,"Children",1));
        db.Parents.Delete(Key(database,"Parents",1));
        Assert.Equal(0,(int)db.Parents.Count);
    }

    // 無効な外部キーは SQL Server と同じく検査しない。主キー以外を指すものは未対応で、取り込みの下見が知らせる。
    [Theory]
    [InlineData(",IsDisabled=true,IsNotTrusted=true","","Id")]
    [InlineData(",IsDisabled=true,IsNotTrusted=true","[ForeignKey<Parents>]","Id")]
    [InlineData("","","Code")]
    public void RuleOutsideTheCheckDoesNotBlockRows(string options,string attribute,string target){
        using var database=this.Open(options,attribute,target);
        dynamic db=database;
        db.Children.Insert(Row(database,"Children",1,99));
        database.ValidateRelations();
        Assert.Equal(1,(int)db.Children.Count);
    }

    [Fact]
    public void AttributeAndRuleForTheSameReferenceAreExportedOnce(){
        using var database=this.Open(",IsSystemNamed=true","[ForeignKey<Parents>]");
        var export=SeamlessCatalogReader.Read(database.GetType());
        var key=Assert.Single(export.Catalog.Schemas.SelectMany(static schema=>schema.Tables).Single(static table=>table.Name=="Children").ForeignKeys);
        Assert.Equal("FK_Import",key.Name);
        Assert.True(key.IsSystemNamed);
        dynamic db=database;
        DatabaseAssertions.Throws<ForeignKeyViolationException>(()=>{db.Children.Insert(Row(database,"Children",1,99));});
    }
}
