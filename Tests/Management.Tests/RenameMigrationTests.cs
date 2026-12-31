using System.Collections;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Seamless.Database;
using Seamless.Execution;
using Seamless.Management;
using Seamless.Management.Server;

// SDB010 は、DB を握った処理を外部の API へ渡すのを止める規則。移行の組み立ては DB を受け取る。
#pragma warning disable SDB010
namespace Management.Tests;

/// <summary>名前の変更の記録を使って、保存済みの行が新しい名前の表と列へ移ることを確かめる。</summary>
[Collection("AuditStorage")]
public sealed class RenameMigrationTests{
    private const string Columns="[assembly:Seamless.Database.Renamed(1L,\"Rows\",\"Value\",\"Amount\")]\n[assembly:Seamless.Database.Renamed(2L,\"Rows\",null,\"Orders\")]\n";
    [Theory][InlineData(false)][InlineData(true)]
    public void RecordedRenamesKeepRows(bool development){
        using var before=Create("","Rows","Value");
        using var after=Create(Columns+"[assembly:Seamless.Database.Renamed(3L,\"Orders\",\"Amount\",\"Total\")]\n","Orders","Total");
        Open(before,after);
        var row=Activator.CreateInstance(before.Assembly.GetType("Model.Row")!,[1,42])!;
        var table=Property(before.Database,"Rows");
        using(var write=before.Database.BeginTransaction()){
            table.GetType().GetMethod("Insert",[row.GetType()])!.Invoke(table,[row]);
            write.Commit();
        }
        var derived=TypedMigration.Derive(before.Database,after.Database.GetType(),null,development);
        Assert.Empty(derived.Discarded);
        TypedMigration.Copy(before,after,CancellationToken.None,derived.Definition);
        using var read=after.Database.BeginReadSession();
        var copied=Assert.Single(((IEnumerable)Property(after.Database,"Orders")).Cast<object>());
        Assert.Equal(42,Property(copied,"Total"));
    }
    [Fact]
    public void RecordsAlreadyInThePreviousVersionAreNotAppliedAgain(){
        // 適用済みの記録の後で、同じ名前の列を足し直しても、古い記録は当てない。
        using var before=Create(Columns,"Orders","Value");
        using var after=Create(Columns,"Orders","Value");
        Open(before,after);
        Assert.Null(TypedMigration.Derive(before.Database,after.Database.GetType(),null,true).Definition);
    }
    private static object Property(object value,string name)=>value.GetType().GetProperty(name)!.GetValue(value)!;
    private static void Open(DatabaseInstance before,DatabaseInstance after){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"rename-"+Guid.NewGuid().ToString("N"));
        foreach(var (instance,name) in new[]{(before,"before"),(after,"after")}){
            instance.Open(DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,TemporaryDirectory=Path.Combine(root,name)});
        }
    }
    private static DatabaseInstance Create(string records,string table,string column){
        var source="using Seamless.Database;\n"+records+"namespace Model{public sealed class Db(DatabaseContainerOptions options):DatabaseContainer(options){public Table<Key,Row> "+table+"=>this.Table<Key,Row>(row=>new(row.Id));protected override void EnsureTransactionSchema(){_=this."+table+";}}"+
            "public readonly record struct Key(int Id);public readonly record struct Row(int Id,int "+column+");}";
        var compilation=CSharpCompilation.Create("RenameModel",[CSharpSyntaxTree.ParseText(source,new CSharpParseOptions(LanguageVersion.CSharp14))],Seamless.Management.SourceEditor.PlatformReferences(),new(OutputKind.DynamicallyLinkedLibrary));
        using var pe=new MemoryStream();
        var emitted=compilation.Emit(pe);
        Assert.True(emitted.Success,string.Join("\n",emitted.Diagnostics));
        var bytes=pe.ToArray();
        var definition=new Definition("rename","Rename",DefinitionKind.Database,"Model.Db","",new("1",[new("Db.cs",source)],[]));
        return new(definition,"unused",new(bytes,new(definition.Source.Hash(),Convert.ToHexString(SHA256.HashData(bytes)),[],[])));
    }
}
