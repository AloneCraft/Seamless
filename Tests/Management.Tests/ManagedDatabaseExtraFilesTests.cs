using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;
using HostService=Seamless.Management.Server.ManagementService;

namespace Management.Tests;

/// <summary>
/// VS Code で DB のフォルダに足した追加ファイルを、主ファイル(DB名.cs)と一緒にビルド・公開する。
/// Manager の編集は主ファイルだけを書き換え、追加ファイルは残す。
/// </summary>
public sealed class ManagedDatabaseExtraFilesTests{
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
    private const string Pricing="namespace ShopDb.Lib{public static class Pricing{public static int WithTax(int value)=>value*110/100;}}\n";

    private static ChangePreview Preview(HostService service,UserAccount owner,Draft draft){
        var preview=service.Preview(owner,new(draft.Definition.Id,draft.Revision));
        Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
        return preview;
    }

    private static void Apply(HostService service,UserAccount owner,Draft draft){
        var preview=Preview(service,owner,draft);
        var result=service.Apply(owner,new(preview.Id,preview.DraftRevision,preview.Token,Guid.NewGuid()));
        Assert.True(result.State==OperationState.Succeeded,result.Error);
    }

    // 追加ファイルのクラスを呼ぶ登録クエリ(Manager のコード編集で書く C# の代わり)。
    private static Definition PriceQuery()=>new("price","ShopDb",DefinitionKind.Query,"ShopQueries.Query","Run",new("1",[new("query.cs",
        "namespace ShopQueries;public static class Query{public static int Run(Seamless.Management.Server.ManagementExecutionContext context)=>ShopDb.Lib.Pricing.WithTax(100);}")],[]));

    private static int Price(HostService service,UserAccount owner)=>
        Assert.Single(service.Execute(owner,new("price",null,JsonSerializer.SerializeToElement(new{})),CancellationToken.None)).Value.GetInt32();

    [Fact]public void SavingANewDatabaseReturnsTheRevisionUsedByTheFirstRead(){
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),"ShopDb");
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new HostService(store);
        definition=ManagedDatabaseFiles.WithExtras(definition,[new("Z.cs","// Z"),new("A.cs","// A")]);
        var saved=service.SaveDraft(owner,new(definition,0,0));
        Assert.Equal("Z.cs",definition.Source.Files[1].Path);
        Assert.Equal(["ShopDb.cs","A.cs","Z.cs"],saved.Definition.Source.Files.Select(file=>file.Path));
        var read=service.GetDraft(owner,definition.Id);
        Assert.Equal(saved.Revision,read.Revision);
        Assert.Equal(new DatabaseDraftChange(null),saved.DatabaseChange);
        Assert.Equal(saved.DatabaseChange,read.DatabaseChange);
        var path=service.ManagedSourcePath(owner,definition.Id);
        File.AppendAllText(path,"\n// 外部編集");
        var edited=service.GetDraft(owner,definition.Id);
        Assert.Equal(saved.Revision+1,edited.Revision);
        Assert.EndsWith("// 外部編集",edited.Definition.Source.Files[0].Text);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.GetDraft(owner,definition.Id,saved.Revision)).Code);
    }

    [Fact]public void ExtraFilesBuildWithTheDatabaseAndSurviveManagerEditsPublicationAndRestart(){
        var root=Root();
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),"ShopDb");
        string folder;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            Apply(service,owner,service.SaveDraft(owner,new(definition,0,0){DatabaseChange=new(null)}));

            // VS Code でフォルダを開き、下のフォルダに追加ファイルを置く。
            var primary=service.ManagedSourcePath(owner,definition.Id);
            folder=Path.GetDirectoryName(primary)!;
            Directory.CreateDirectory(Path.Combine(folder,"Lib"));
            File.WriteAllText(Path.Combine(folder,"Lib","Pricing.cs"),Pricing);
            // 読まないフォルダの .cs は下書きに入らない。
            Directory.CreateDirectory(Path.Combine(folder,"obj"));
            File.WriteAllText(Path.Combine(folder,"obj","Ignored.cs"),"this is not C#");
            var draft=service.GetDraft(owner,definition.Id);
            Assert.Equal(["ShopDb.cs","Lib/Pricing.cs"],draft.Definition.Source.Files.Select(file=>file.Path));

            // Manager のエディタの編集は主ファイルだけを書き換える。
            var edited=service.SaveDraft(owner,new(Designer.AddSchema(draft.Definition,"Sales"),draft.Revision,draft.BaseVersion));
            Assert.Equal(["ShopDb.cs","Lib/Pricing.cs"],edited.Definition.Source.Files.Select(file=>file.Path));
            Assert.Contains("Sales",File.ReadAllText(primary),StringComparison.Ordinal);
            Assert.Equal(Pricing,File.ReadAllText(Path.Combine(folder,"Lib","Pricing.cs")));

            // 古い下書きのまま保存すると、VS Code の追加ファイルの変更を上書きしないよう拒否する。
            File.WriteAllText(Path.Combine(folder,"Lib","Pricing.cs"),Pricing.Replace("110","108",StringComparison.Ordinal));
            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.SaveDraft(owner,new(Designer.AddSchema(edited.Definition,"Stock"),edited.Revision,edited.BaseVersion))).Code);
            File.WriteAllText(Path.Combine(folder,"Lib","Pricing.cs"),Pricing);

            Apply(service,owner,service.GetDraft(owner,definition.Id));
            var published=service.GetDefinition(owner,definition.Id);
            Assert.Equal(["ShopDb.cs","Lib/Pricing.cs"],published.Definition.Source.Files.Select(file=>file.Path));
            NativeWorkflow.Publish(service,owner,PriceQuery());
            Assert.Equal(110,Price(service,owner));

            // 変更が無いまま編集を終えると、追加ファイルも消え、フォルダが空になる(読まない obj は残る)。
            Assert.False(service.EndManagedSourceEditing(owner,definition.Id));
            Assert.False(File.Exists(Path.Combine(folder,"Lib","Pricing.cs")));
            Assert.False(Directory.Exists(Path.Combine(folder,"Lib")));
            Directory.Delete(Path.Combine(folder,"obj"),true);
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            // 再起動後も、公開版は追加ファイルを持ち、登録クエリから呼べる。
            Assert.Equal(["ShopDb.cs","Lib/Pricing.cs"],service.GetDefinition(owner,definition.Id).Definition.Source.Files.Select(file=>file.Path));
            Assert.Equal(110,Price(service,owner));
            // もう一度ソースを開くと、公開版の追加ファイルがフォルダに戻る。
            var primary=service.ManagedSourcePath(owner,definition.Id);
            Assert.Equal(Pricing,File.ReadAllText(Path.Combine(Path.GetDirectoryName(primary)!,"Lib","Pricing.cs")));
            Assert.False(service.EndManagedSourceEditing(owner,definition.Id));
        }
    }

    [Fact]public void PublishedEventCanLiveInAnExtraFileOfThePartialDatabaseClass(){
        var root=Root();
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),"ShopDb");
        // README のサンプルと同じ形。呼ばれたことを、公開の失敗の文言で確かめる。
        var events=new SourceFile("Events/Published.cs","""
            namespace ShopDb{
                public sealed partial class DatabaseContainer:global::Seamless.Database.IDatabasePublishEvent{
                    public void Published(global::Seamless.Database.DatabasePublishContext context){
                        if(context.IsFirstPublication){throw new System.InvalidOperationException("追加ファイルの公開時の処理");}
                    }
                }
            }
            """);
        var withEvents=definition with{Source=definition.Source with{Files=[..definition.Source.Files,events]}};
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store);
        var draft=service.SaveDraft(owner,new(withEvents,0,0){DatabaseChange=new(null)});
        var preview=Preview(service,owner,draft);
        var result=service.Apply(owner,new(preview.Id,preview.DraftRevision,preview.Token,Guid.NewGuid()));
        Assert.Equal(OperationState.Failed,result.State);
        Assert.Contains("追加ファイルの公開時の処理",result.Error,StringComparison.Ordinal);
    }

    [Fact]public void DatabaseRenameKeepsExtraFilePathsAndRewritesTheirNamespace(){
        var definition=Designer.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),"ShopDb");
        var withExtra=definition with{Source=definition.Source with{Files=[..definition.Source.Files,new("Lib/Pricing.cs",Pricing)]}};
        var renamed=Designer.PrepareManagedDatabase(withExtra,"StoreDb");
        Assert.Equal(["StoreDb.cs","Lib/Pricing.cs"],renamed.Source.Files.Select(file=>file.Path));
        Assert.StartsWith("namespace StoreDb.Lib",renamed.Source.Files[1].Text,StringComparison.Ordinal);
    }
}
