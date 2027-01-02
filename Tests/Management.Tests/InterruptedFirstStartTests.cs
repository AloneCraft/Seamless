using Seamless.Management;
using Seamless.Management.Server;
using HostService=Seamless.Management.Server.ManagementService;

namespace Management.Tests;

/// <summary>開発用の Server は、最初の起動をどこで止められても、次の起動で使えるようになる。</summary>
public sealed class InterruptedFirstStartTests{
    private static DevelopmentProjects Projects(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"first-start-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return new(root,"Shop",Path.Combine(root,"Shop.slnx"));
    }
    private static Definition WithSource(Definition definition)=>definition with{Source=new("project",[new("Schema.cs","namespace Shop.Schema;")],[])};
    private static Draft Save(HostService service,UserAccount owner,Definition definition)=>
        service.SaveDraft(owner,new(definition,service.FindDraft(owner,definition.Id)?.Revision??0,0,0){DatabaseChange=new(null)});

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task InterruptedInitializationLeavesNoPartialStore(bool keepsBuildWork){
        var projects=Projects();
        var root=projects.DevelopmentStore;
        // ビルド作業先だけがあるフォルダーは、初期化前として扱う。
        var work=Path.Combine(root,"Temp");
        if(keepsBuildWork){Directory.CreateDirectory(work);File.WriteAllText(Path.Combine(work,"keep.txt"),"work");}
        var abandoned=Path.Combine(projects.Root,".seamless","store-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(abandoned,"system"));
        await Assert.ThrowsAsync<OperationCanceledException>(()=>ApplicationCommand.InitializeDevelopmentStoreAsync(projects,default,()=>{
            Assert.True(ManagementStore.CanInitialize(root));
            throw new OperationCanceledException();
        }));
        Assert.True(ManagementStore.CanInitialize(root));
        await ApplicationCommand.InitializeDevelopmentStoreAsync(projects,default);
        Assert.False(ManagementStore.CanInitialize(root));
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){Assert.Equal("local-owner",service.AuthenticateLocal("local-owner").Name);}
        Assert.Equal(keepsBuildWork,File.Exists(Path.Combine(work,"keep.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(projects.Root,".seamless"),"store-*"));
    }

    [Fact]
    public async Task InitializationKeepsTheStorePlacedByAnotherServer(){
        var projects=Projects();
        var root=projects.DevelopmentStore;
        var placed=Guid.Empty;
        await ApplicationCommand.InitializeDevelopmentStoreAsync(projects,default,()=>{
            using var other=ManagementStore.Initialize(root,"local-owner","TestPassword-123");
            placed=other.InstanceId;
        });
        using var store=new ManagementStore(root);
        Assert.Equal(placed,store.InstanceId);
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public void UnfinishedGenerationsAreRemovedUnlessTheirPromotionIsRecorded(bool promoting){
        var root=Projects().DevelopmentStore;
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        var definition=NativeWorkflow.Database();
        string pending;
        using(var service=new HostService(store)){
            NativeWorkflow.Publish(service,service.AuthenticateLocal("admin"),definition);
            var current=service.GetDefinition(service.AuthenticateLocal("admin"),definition.Id);
            pending=Path.Combine(root,Path.GetDirectoryName(current.StoragePath)!,".pending-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(pending,"data"));
        }
        var active=store.Read<DefinitionVersion>("active",definition.Id)!;
        using var runtime=new NativeRuntime(store,startAuditWorker:false);
        if(promoting){store.Write(()=>store.Put("generationPromotion",definition.Id,new GenerationPromotion(definition.Id,Path.GetRelativePath(root,pending),active.StoragePath)));}
        runtime.RemoveSupersededGenerations(active,default);
        Assert.Equal(promoting,Directory.Exists(pending));
        Assert.True(Directory.Exists(Path.Combine(root,active.StoragePath)));
    }

    [Fact]
    public void RestartReusesTheUnpublishedDatabaseOfTheInterruptedStart(){
        var root=Projects().DevelopmentStore;
        string id;
        using(var store=ManagementStore.Initialize(root,"local-owner","TestPassword-123"))
        using(var service=new HostService(store)){
            id=Save(service,service.AuthenticateLocal("local-owner"),WithSource(service.ApplicationDefinition("Shop","Shop.Schema.ApplicationDatabase",null))).Definition.Id;
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            var draft=Save(service,service.AuthenticateLocal("local-owner"),WithSource(service.ApplicationDefinition("Shop","Shop.Schema.ApplicationDatabase",null)));
            Assert.Equal(id,draft.Definition.Id);
            Assert.Equal(2,draft.Revision);
        }
    }

    [Fact]
    public void DraftsOfOtherOwnersAndDatabasesAreNotTakenOver(){
        var root=Projects().DevelopmentStore;
        using var store=ManagementStore.Initialize(root,"local-owner","TestPassword-123");
        using var service=new HostService(store);
        var owner=service.AuthenticateLocal("local-owner");
        service.ChangeUser(owner,new("other","TestPassword-123",[new("*",ManagementPermission.All)],false));
        var others=Save(service,service.AuthenticateLocal("other"),WithSource(service.ApplicationDefinition("Shop","Shop.Schema.ApplicationDatabase",null)));
        var another=Save(service,owner,WithSource(service.ApplicationDefinition("Blue","Blue.Schema.ApplicationDatabase",null)));
        var started=Save(service,owner,WithSource(service.ApplicationDefinition("Shop","Shop.Schema.ApplicationDatabase",null)));
        Assert.NotEqual(others.Definition.Id,started.Definition.Id);
        Assert.NotEqual(another.Definition.Id,started.Definition.Id);
        Assert.Equal(others.Definition.Hash(),service.FindDraft(service.AuthenticateLocal("other"),others.Definition.Id)!.Definition.Hash());
        Assert.Equal(another.Definition.Hash(),service.FindDraft(owner,another.Definition.Id)!.Definition.Hash());
    }
}
