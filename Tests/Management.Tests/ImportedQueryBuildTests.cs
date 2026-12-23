using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed partial class SourceProjectBuildInspection{
    [Fact]
    public Task SnapshotReusesImportedDatabaseAndRegisteredQueryBuild()=>ImportedQueryConfirmation(false);

    [Fact]
    public Task CancelledImportedQueryConfirmationCannotBeApplied()=>ImportedQueryConfirmation(true);

    private static async Task ImportedQueryConfirmation(bool cancel){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"imported-query-"+Guid.NewGuid().ToString("N"));
        var solution=Path.Combine(root,"solution");
        var definition=NativeWorkflow.Database();
        using var sources=new SourceProjectService();
        var project=await sources.CreateSourceProjectAsync(new(solution,definition.Database,new(definition,1,0)));
        // 管理する DB の印は生成したプロジェクトのまま残し、参照だけを試験中の版にそろえる。
        var settings=System.Xml.Linq.XElement.Load(project.ProjectPath);
        settings.Descendants("PackageReference").Single().ReplaceWith(DirectReferenceProject(project).Element("ItemGroup")!.Elements());
        settings.Save(project.ProjectPath);
        const string configuration="Release";
        await Build(project.ProjectPath,Path.Combine(root,"build"),configuration);
        var assembly=Directory.EnumerateFiles(Path.Combine(root,"build","bin"),Path.GetFileNameWithoutExtension(project.ProjectPath)+".dll",SearchOption.AllDirectories).Single();
        var input=await SourceProjectService.ReadSolutionInputAsync(new(project.ProjectPath,"net10.0"){Configuration=configuration},CancellationToken.None);
        using var store=ManagementStore.Initialize(Path.Combine(root,"published"),"owner","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var user=service.AuthenticateLocal("owner");
        NativeWorkflow.Publish(service,user,definition);
        const string source="""
            using System.Linq;
            using Seamless.Management.Server;
            namespace Model;
            public static class Query{
                public static int Run(ManagementExecutionContext context)=>context.GetDatabase<Db>().Rows.Sum(row=>row.Value);
            }
            """;
        var query=new Definition("sum",definition.Database,DefinitionKind.Query,"Model.Query","Run",new("1",[new("query.cs",source)],[]));
        NativeWorkflow.Publish(service,user,query);
        await service.CommitRowsAsync(user,new(definition.Database,1,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=17}))]));

        service.UseSdkBuilds=true;
        definition=definition with{Source=input.Source};
        var saved=service.SaveDraft(user,new(definition,0,1));
        var context=new SourceBuildInspectionContext(project.Id,new(definition,1,saved.Revision),new(project.ProjectPath,input.Files){Configuration=configuration});
        var inspected=SourceBuildArtifactInspector.Inspect(context,assembly,CancellationToken.None);
        using(var use=service.SourceBuilds.Use()){
            var build=service.SourceBuilds.Capture(context,assembly,inspected.BundleHash,CancellationToken.None);
            service.BindImportedSourceBuild(user,build);
        }
        var snapshot=new SaveDraftRequest(definition,saved.Revision,1){SnapshotId=Guid.NewGuid()};
        var count=0;
        var previous=DraftSdkBuilder.ProgressObserver.Value;
        // 各 SDK プロセスが CoreCompile の開始時に出す印を数える。MSBuild の評価は含めない。
        DraftSdkBuilder.ProgressObserver.Value=step=>{if(step.Unit=="inputs"){Interlocked.Increment(ref count);}};
        try{
            if(cancel){
                var key=new DraftKey(definition.Id,saved.Revision){BundleHash=inspected.BundleHash};
                var previousPreview=service.Preview(user,key);
                Assert.True(previousPreview.CanApply);
                Assert.Equal(1,count);
                Assert.True(service.CancelConfirmation(user,key));
                var stale=new ApplyRequest(definition.Id,saved.Revision,previousPreview.Token,Guid.NewGuid()){BundleHash=inspected.BundleHash};
                Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.Apply(user,stale)).Code);
                Assert.Equal(1,count);
                Assert.Equal(1,service.GetDefinition(user,definition.Id).Version);
                Assert.Equal(1,service.GetDefinition(user,query.Id).Version);
                using var stopping=new CancellationTokenSource();
                service.PreviewStopping=stopping.Token;
                DraftSdkBuilder.ProgressObserver.Value=step=>{if(step.Unit=="inputs"){stopping.Cancel();}};
                Assert.ThrowsAny<OperationCanceledException>(()=>service.Preview(user,key));
                Assert.Empty(store.ConfirmedSourceBuilds);
                return;
            }
            var preview=service.Preview(user,new(definition.Id,saved.Revision){Snapshot=snapshot,BundleHash=inspected.BundleHash});
            Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
            Assert.Equal(inspected.BundleHash,preview.BundleHash);
            Assert.Equal(1,count);
            var confirmation=Assert.Single(store.SnapshotConfirmations.Values).Build;
            var operation=service.Apply(user,new(definition.Id,preview.DraftRevision,preview.Token,Guid.NewGuid()){
                Snapshot=snapshot,BundleHash=preview.BundleHash
            });
            Assert.True(operation.State==OperationState.Succeeded,operation.Error);
            Assert.Equal(1,count);
            var pair=Assert.IsType<ConfirmedPublicationBuild>(confirmation);
            var builtQuery=Assert.Single(pair.Queries);
            Assert.Equal(query.Id,builtQuery.Id);
            Assert.Equal(inspected.ModuleVersionId,pair.Build.ModuleVersionId);
            Assert.Equal(inspected.BundleHash,service.GetDefinition(user,definition.Id).ArtifactHash);
            var publishedQuery=service.GetDefinition(user,query.Id);
            Assert.Equal(2,publishedQuery.Version);
            Assert.Equal(builtQuery.Build.BundleHash,publishedQuery.ArtifactHash);
            var request=new ExecuteRequest(query.Id,null,ManagementJson.Element(new{}));
            Assert.Equal(17,Assert.Single(service.Execute(user,request,CancellationToken.None)).Value.GetInt32());
        }finally{DraftSdkBuilder.ProgressObserver.Value=previous;}
    }
}
