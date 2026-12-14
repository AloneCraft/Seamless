using System.Reflection;
using System.Xml.Linq;
using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;
public sealed partial class SourceProjectBuildInspection{
    [Fact]
    public async Task PublishedClientBuildsFromRelationalMetadataAndStreamsAcrossOwnerPipe(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"typed-"+Guid.NewGuid().ToString("N"));
        var definition=RelationalProjectDefinition();
        var project=SourceWorkspace.CreatePackageProject(Path.Combine(root,"db"),new(definition,1,0),definition.Source,definition.Database,"Inventory");
        var references=DirectReferenceProject(new("","",[],"",[],definition.Source));
        foreach(var copy in references.Descendants("Private")){copy.Value="false";}
        var db=XElement.Load(project.ProjectPath);
        db.Element("PropertyGroup")!.Add(new XElement("SeamlessDatabaseBuild",true));
        db.Descendants("PackageReference").Single().ReplaceWith(references.Element("ItemGroup")!.Elements());
        db.Element("ItemGroup")!.Add(new XElement("CompilerVisibleProperty",new XAttribute("Include","SeamlessDatabaseBuild")));
        db.Save(project.ProjectPath);
        var artifacts=Path.Combine(root,"out");
        await Build(project.ProjectPath,artifacts);
        var clientPath=Path.Combine(Directory.CreateDirectory(Path.Combine(root,"client")).FullName,"InventoryClient.csproj");
        references.Element("PropertyGroup")!.Add(new XElement("SeamlessClientBuild",true));
        references.Element("ItemGroup")!.Add(new XElement("CompilerVisibleProperty",new XAttribute("Include","SeamlessClientBuild")));
        references.Element("ItemGroup")!.Add(new XElement("Reference",new XAttribute("Include","Inventory"),
            new XElement("HintPath",Path.Combine(artifacts,"bin","Inventory","debug","Inventory.dll")),
            new XElement("Private",false)));
        references.Save(clientPath);
        await File.WriteAllTextAsync(Path.Combine(root,"client","Caller.cs"),"""
            using System.Threading;
            using System.Threading.Tasks;
            using Seamless.Generated;
            using Seamless.Management;
            public static class Caller{
                public static async Task Run(ManagementClient connection,string databaseId){
                    var client=new DatabaseClient(connection,databaseId);
                    if(await client.税込価格Async(80m)!=88m){throw new System.Exception("単一値が異なります。");}
                    var page=await client.顧客の注文Async(1,1);
                    if(!page.HasMore||page.Rows.Count!=1||page.Rows[0].顧客ID!=1){throw new System.Exception("指定件数が異なります。");}
                    if((await client.顧客の注文Async(2,1)).HasMore){throw new System.Exception("続きはありません。");}
                    if((await client.顧客の注文Async(0,1)).Rows.Count!=0){throw new System.Exception("空ではありません。");}
                    var count=0;
                    await foreach(var row in client.在庫切れ商品StreamAsync()){
                        if(row.在庫数!=0){throw new System.Exception("在庫数が異なります。");}
                        count++;
                    }
                    if(count!=1001){throw new System.Exception("全行を受け取れません: "+count);}
                    await foreach(var row in client.在庫切れ商品StreamAsync()){break;}
                    using var cancel=new CancellationTokenSource();
                    try{
                        await foreach(var row in client.在庫切れ商品StreamAsync(cancel.Token)){cancel.Cancel();}
                        throw new System.Exception("キャンセルされません。");
                    }catch(System.OperationCanceledException)when(cancel.IsCancellationRequested){}
                    if(await client.税込価格Async(10m)!=11m){throw new System.Exception("中断後に再実行できません。");}
                }
            }
            """);
        await Build(clientPath,artifacts);
        var client=Assembly.Load(await File.ReadAllBytesAsync(Path.Combine(artifacts,"bin","InventoryClient","debug","InventoryClient.dll")));
        Assert.DoesNotContain(client.GetReferencedAssemblies(),name=>name.Name=="Inventory");
        using var store=ManagementStore.Initialize(Path.Combine(root,"store"),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var user=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        NativeWorkflow.Publish(service,user,definition);
        await service.CommitRowsAsync(user,new(definition.Database,1,Guid.NewGuid(),[..Enumerable.Range(4,1000).Select(id=>
            new TableRowChange("商品",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{商品ID=id,名前=id.ToString(),単価=2,在庫数=0})))]));
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var connection=ManagementClient.ForLocalPipe(server.PipeName!);
        var run=client.GetType("Caller",true)!.GetMethod("Run")!.CreateDelegate<Func<ManagementClient,string,Task>>();
        await run(connection,definition.Id);
        var wrong=new PublishedQuery<double>("税込価格","ScalarFunction",[("単価",typeof(decimal))],[]);
        var error=await Assert.ThrowsAsync<ManagementException>(()=>wrong.ScalarAsync(connection,definition.Id,[10m],CancellationToken.None));
        Assert.Equal("SchemaMismatch",error.Code);
    }
}
