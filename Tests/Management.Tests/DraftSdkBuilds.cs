using Seamless.Management;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

// 段階7(3)：製品の入口と同じく UseSdkBuilds を有効にすると、DB 定義の下書きは内蔵のコンパイルではなく dotnet SDK でビルドされ、
// ソースプロジェクトの成果物と同じ検査・保管を通して検証・プレビュー・適用に使われる。
// 設計：Document/refactoring-designs/20261115-Managerの設計と実装の照合.md の段階7。
[Collection(SourceBuildBudgetCollection.Name)]
public sealed class DraftSdkBuilds{
    [Theory]
    [InlineData("a🍊b",2,"…b")]
    [InlineData("a🍊b",3,"…🍊b")]
    [InlineData("a🍊b",4,"a🍊b")]
    [InlineData("abcd",2,"…cd")]
    [InlineData("",2,"")]
    public void BuildLogTailKeepsWholeCharacters(string text,int limit,string expected){
        Assert.Equal(expected,TextPreview.LogTail(text,limit));
    }

    [Fact]
    public void SourceAnalysisReleasesTheSdkBuildBudget(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sdk-analysis-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true};
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var budget=(Seamless.Execution.ResourceBudget)typeof(SourceBuildArtifactInspector)
            .GetField("SharedBudget",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var before=budget.MemoryBytes;
        var result=service.Analyze(user,NativeWorkflow.Database());
        Assert.True(result.Current,string.Join("\n",result.Diagnostics.Select(item=>item.Message)));
        Assert.Equal(before,budget.MemoryBytes);
        NativeWorkflow.Publish(service,user,NativeWorkflow.Database());
        var query=new Definition("probe","Native",DefinitionKind.Query,"Model.Query","Run",
            new("1",[new("query.cs","using Seamless.Management.Server;namespace Model;public static class Query{public static int Run(ManagementExecutionContext context)=>1;}")],[]));
        before=budget.MemoryBytes;
        var analysis=service.Analyze(user,query);
        Assert.True(analysis.Current,string.Join("\n",analysis.Diagnostics.Select(item=>item.Message)));
        Assert.Equal(before,budget.MemoryBytes);
    }

    [Fact]
    public void RegisteredQueryAppliesThePreviewedSdkBuildWithAnInterceptedMethod(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sdk-query-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true};
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        NativeWorkflow.Publish(service,user,NativeWorkflow.Database());
        const string code="""
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Management.Server;
            namespace Model;
            public static class Query{
                public static int Run(ManagementExecutionContext context)=>Compute(new[]{1,2,3,4});
                [LinqIntercept(true)] private static int Compute(int[] values){
                    var source=values.Where(value=>value>0);
                    var left=source.Where(value=>value%2==1);
                    var right=source.Where(value=>value>=3);
                    return left.Union(right).Sum()+values.Where(value=>value*2==6).Sum();
                }
            }
            """;
        var query=new Definition("sum","Native",DefinitionKind.Query,"Model.Query","Run",new("1",[new("query.cs",code)],[]));
        var draft=service.SaveDraft(user,new(query,0,0));
        var preview=service.Preview(user,new(query.Id,draft.Revision));
        Assert.True(preview.CanApply,string.Join(" | ",preview.Diagnostics.Select(d=>d.Message)));
        var steps=0;
        DraftSdkBuilder.ProgressObserver.Value=_=>steps++;
        try{
            var result=service.Apply(user,new(query.Id,draft.Revision,preview.Token,Guid.NewGuid()));
            Assert.True(result.State==OperationState.Succeeded,result.Error);
            Assert.Equal(0,steps);
        }finally{DraftSdkBuilder.ProgressObserver.Value=null;}
        var request=new ExecuteRequest(query.Id,null,System.Text.Json.JsonSerializer.SerializeToElement(new{}));
        Assert.Equal(11,Assert.Single(service.Execute(user,request,CancellationToken.None)).Value.GetInt32());
    }

    [Fact]
    public async Task GeneratedSourceCancellationStopsTheSdkAndAllowsReopening(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sdk-generated-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true};
        SourceFile[] files=[ReadSample("RELサンプル.cs"),ReadSample("見本.rel")];
        var source=new SourceSnapshot("generated-sample",files,[]);
        var builder=service.SdkBuilder!;
        using var cancellation=new CancellationTokenSource();
        string? canceledProcessWait=null;
        void ObserveException(object? sender,System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args){
            if(args.Exception is TaskCanceledException&&args.Exception.StackTrace is{} stack&&stack.Contains("WaitForExitAsync",StringComparison.Ordinal)){
                canceledProcessWait=stack;
            }
        }
        AppDomain.CurrentDomain.FirstChanceException+=ObserveException;
        DraftSdkBuilder.ProgressObserver.Value=step=>{if(step.Unit=="inputs"){cancellation.Cancel();}};
        OperationCanceledException canceled;
        try{
            canceled=await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Task.Run(()=>builder.GenerateSources(source,cancellation.Token),cancellation.Token));
        }finally{
            DraftSdkBuilder.ProgressObserver.Value=null;
            AppDomain.CurrentDomain.FirstChanceException-=ObserveException;
        }
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Null(canceledProcessWait);
        Assert.Equal(cancellation.Token,canceled.CancellationToken);
        Assert.False(Directory.Exists(store.SdkBuildWorkRoot));
        var generated=await Task.Run(()=>builder.GenerateSources(source,CancellationToken.None),CancellationToken.None);
        Assert.Contains(generated,file=>file.Kind=="Database"&&file.Path.EndsWith(".Relational.g.cs",StringComparison.Ordinal)&&file.Text.Contains("顧客別注文件数",StringComparison.Ordinal));
        Assert.False(Directory.Exists(store.SdkBuildWorkRoot));

        static SourceFile ReadSample(string path){
            using var stream=typeof(RelationalSampleDatabase).Assembly.GetManifestResourceStream("Seamless.Management.RelationalSample."+path)!;
            using var reader=new StreamReader(stream);
            return new(path,reader.ReadToEnd());
        }
    }

    [Fact]
    public void RelationalSourceIsBuiltAndPublishedWithItsOriginalText(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sdk-rel-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true};
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var definition=Designer.EmptyManagedDatabase("rel-draft","RelDraft");
        const string path="queries/RelDraft.rel";
        const string text="database RelDraft.DatabaseContainer\n    int 増分(int value) = value + 1\n";
        definition=definition with{Source=definition.Source with{Files=[..definition.Source.Files,new(path,text)]}};
        var renamed=Designer.PrepareManagedDatabase(definition,"RelRenamed");
        Assert.Equal(text.Replace("RelDraft.DatabaseContainer","RelRenamed.DatabaseContainer",StringComparison.Ordinal),Assert.Single(renamed.Source.Files,file=>file.Path==path).Text);
        using var runtime=new RuntimeCompiler().Compile(definition.Source);
        Assert.True(runtime.AssemblyBytes.Length>0,string.Join("\n",runtime.Result.Diagnostics.Select(item=>item.Message)));
        var saved=service.SaveDraft(user,new(definition,0,0){DatabaseChange=new(null)});
        var progress=new List<DraftSdkBuilder.BuildObservation>();
        DraftSdkBuilder.ProgressObserver.Value=progress.Add;
        ChangePreview review;
        try{review=service.Preview(user,new(definition.Id,saved.Revision));}
        finally{DraftSdkBuilder.ProgressObserver.Value=null;}
        Assert.True(review.CanApply,string.Join("\n",review.Diagnostics.Select(item=>item.Message)));
        Assert.Contains(progress,step=>step.Unit=="files"&&step.Completed==definition.Source.Files.Length&&step.Total==step.Completed);
        Assert.Contains(progress,step=>step.Unit=="inputs"&&step.Completed is null&&step.Total>0);
        Assert.Contains(review.GeneratedSources,file=>file.Kind=="Database"&&file.Text.Contains("public int 増分",StringComparison.Ordinal));
        var applied=service.Apply(user,new(definition.Id,saved.Revision,review.Token,Guid.NewGuid()){BundleHash=review.BundleHash});
        Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        var published=service.GetDefinition(user,definition.Id);
        Assert.Equal(text,Assert.Single(published.Definition.Source.Files,file=>file.Path==path).Text);
        var directory=Path.Combine(root,published.StoragePath);
        var manifest=System.Text.Json.JsonSerializer.Deserialize<ArtifactManifest>(File.ReadAllText(Path.Combine(directory,"manifest.json")),ManagementJson.Options)!;
        Assert.Equal(text,Assert.Single(manifest.ReadDefinition(directory).Source.Files,file=>file.Path==path).Text);

        var broken=definition with{Source=definition.Source with{Files=[definition.Source.Files[0],new(path,"増分 =\n")]}};
        var draft=service.SaveDraft(user,new(broken,saved.Revision,published.Version));
        var preview=service.Preview(user,new(definition.Id,draft.Revision));
        Assert.False(preview.CanApply);
        Assert.Contains(preview.Diagnostics,item=>item.Code=="REL0001"&&item.Path==path);
    }

    [Fact]
    public void LinkedTempKeepsBuildFilesOutsidePersistentData(){
        var basePath=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"work-location-"+Guid.NewGuid().ToString("N"));
        var work=Directory.CreateDirectory(Path.Combine(basePath,"build")).FullName;
        var data=Directory.CreateDirectory(Path.Combine(basePath,"data")).FullName;
        var entry=Path.Combine(data,"Temp");
        Directory.CreateDirectory(entry);
        var diskFile=Path.Combine(entry,"keep.txt");
        File.WriteAllText(diskFile,"disk");
        ManagementPlacement.CreateDirectoryLink(entry+".link",work);
        var shortcutWork=Directory.CreateDirectory(Path.Combine(basePath,"shortcut-build")).FullName;
        if(OperatingSystem.IsWindows()){ManagementPlacement.CreateShortcut(entry+".lnk",shortcutWork);}
        using(var store=ManagementStore.Initialize(data,"admin","TestPassword-123")){
            Assert.Equal(work,store.BuildWorkRoot);
            Assert.Equal(Path.Combine(work,"sdk-drafts"),store.SdkBuildWorkRoot);
            Assert.Equal(data,store.Root);
            Assert.False(store.UsesDefaultBuildWorkRoot);
        }
        var stale=Directory.CreateDirectory(Path.Combine(work,"source-builds","interrupted")).FullName;
        var legacy=Directory.CreateDirectory(Path.Combine(data,"source-builds","old")).FullName;
        var backup=Path.Combine(basePath,"backup");
        Program.CopyLocked(data,backup);
        Assert.False(Path.Exists(Path.Combine(backup,"Temp")));
        Assert.False(Path.Exists(Path.Combine(backup,"Temp.lnk")));
        Assert.False(Path.Exists(Path.Combine(backup,"Temp.link")));
        using(var reopened=new ManagementStore(data)){
            Assert.Equal(work,reopened.BuildWorkRoot);
            Assert.False(Directory.Exists(stale));
            Assert.False(Directory.Exists(legacy));
        }
        Assert.Equal("disk",File.ReadAllText(diskFile));
        Directory.Move(work,work+"-offline");
        Assert.Equal("Unavailable",Assert.Throws<ManagementException>(()=>new ManagementStore(data)).Code);
        // Restore the target before removing the link on platforms that require a live junction.
        Directory.Move(work+"-offline",work);
        Directory.Delete(entry+".link");
        if(OperatingSystem.IsWindows()){
            using(var reopened=new ManagementStore(data)){Assert.Equal(shortcutWork,reopened.BuildWorkRoot);}
            Directory.Move(shortcutWork,shortcutWork+"-offline");
            Assert.Equal("Unavailable",Assert.Throws<ManagementException>(()=>new ManagementStore(data)).Code);
            File.Delete(entry+".lnk");
        }
        using var local=new ManagementStore(data);
        Assert.Equal(entry,local.BuildWorkRoot);
        Assert.True(local.UsesDefaultBuildWorkRoot);
        Assert.Equal("disk",File.ReadAllText(diskFile));
    }

    [Fact]
    public void SnapshotValidationDoesNotSaveAndApplyRequiresTheSameInputAndBase(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"snapshot-"+Guid.NewGuid().ToString("N"));
        var user=LocalOwnerIdentity.Capture().Account();
        var id="db-"+Guid.NewGuid().ToString("N");
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase(id,"SnapshotDb");
        definition=Designer.Apply(definition,new("Rows","",[new("Id","int",true)],[]));
        definition=Designer.CreateStarterView(definition,"RowsView","",type=>"return q.Rows.Select(row=>new "+type+"(row.Id+1));");
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true};
        Assert.Contains("DatabaseSnapshotPlansV1",service.Info.Capabilities);
        var request=new SaveDraftRequest(definition,0,0){DatabaseChange=new(null),SnapshotId=Guid.NewGuid()};
        var file=Assert.Single(definition.Source.Files);
        var invalid=definition with{Source=definition.Source with{Files=[file with{Text=file.Text.TrimEnd()[..^1]}]}};
        var errors=service.Preview(user,new(id,0){Snapshot=request with{Definition=invalid}});
        Assert.False(errors.CanApply);
        Assert.Contains(errors.Diagnostics,item=>item.Code=="CS1513"&&item.Path==file.Path);
        Assert.False(Directory.Exists(Path.Combine(root,"Temp","source-builds")));
        Assert.Null(service.FindDraft(user,id));

        var checkedDraft=service.Preview(user,new(id,0){Snapshot=request});
        Assert.True(checkedDraft.CanApply,string.Join("\n",checkedDraft.Diagnostics.Select(item=>item.Message)));
        Assert.NotNull(checkedDraft.BundleHash);
        Assert.Null(service.FindDraft(user,id));
        Assert.False(Directory.Exists(Path.Combine(root,"generations","SnapshotDb")));
        var secondRequest=request with{SnapshotId=Guid.NewGuid()};
        var secondPreview=service.Preview(user,new(id,0){Snapshot=secondRequest});
        Assert.True(secondPreview.CanApply,string.Join("\n",secondPreview.Diagnostics.Select(item=>item.Message)));
        Assert.True(service.CancelConfirmation(user,new(id,0){Snapshot=secondRequest,BundleHash=secondPreview.BundleHash}));
        var planRequest=new QueryPlanRequest(id,"RowsView",0,checkedDraft.DraftRevision,checkedDraft.BundleHash){
            ValidatedSnapshot=new(id,request.ExpectedRevision){Snapshot=request,BundleHash=checkedDraft.BundleHash},
            IncludeGeneratedCode=true
        };
        var plan=service.QueryPlans(user,planRequest);
        Assert.True(plan.FromDraft);
        Assert.Equal(plan.SourceHash,Assert.IsType<SourceSnapshot>(plan.SnapshotSource).Hash());
        Assert.Contains(plan.Selection.Plans,item=>item.GeneratedCode?.Status=="Available"&&item.Nodes.Any(node=>node.Label=="Select"));
        Assert.Null(service.FindDraft(user,id));
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.QueryPlans(user,planRequest with{
            ValidatedSnapshot=planRequest.ValidatedSnapshot! with{Snapshot=request with{Definition=invalid}}
        })).Code);
        var apply=new ApplyRequest(id,checkedDraft.DraftRevision,checkedDraft.Token,Guid.NewGuid()){
            BundleHash=checkedDraft.BundleHash,Snapshot=request
        };
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.Apply(user,apply with{Snapshot=request with{Definition=invalid}})).Code);
        Assert.Null(service.FindDraft(user,id));
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.Apply(user,apply with{BundleHash=null})).Code);
        var first=service.Apply(user,apply);
        Assert.True(first.State==OperationState.Succeeded,first.Error);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.QueryPlans(user,planRequest)).Code);
        Assert.Equal(first,service.Apply(user,apply));
        Assert.False(Directory.Exists(Path.Combine(root,"Temp","source-builds")));

        var published=service.GetDefinition(user,id);
        var next=Seamless.Management.DatabaseDesigner.AddSchema(published.Definition,"Next");
        var nextRequest=new SaveDraftRequest(next,checkedDraft.DraftRevision,1){ClearDatabaseChange=true,SnapshotId=Guid.NewGuid()};
        var review=service.Preview(user,new(id,nextRequest.ExpectedRevision){Snapshot=nextRequest});
        Assert.True(review.CanApply,string.Join("\n",review.Diagnostics.Select(item=>item.Message)));
        var competing=service.SaveDraft(user,nextRequest with{Definition=Seamless.Management.DatabaseDesigner.AddSchema(published.Definition,"Competing")});
        var stale=new ApplyRequest(id,review.DraftRevision,review.Token,Guid.NewGuid()){BundleHash=review.BundleHash,Snapshot=nextRequest};
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.Apply(user,stale)).Code);
        Assert.Equal(1,service.GetDefinition(user,id).Version);
        Assert.Equal(competing.Definition.Source.Hash(),service.GetDraft(user,id).Definition.Source.Hash());
    }

    [Fact]
    public async Task ConfirmationArtifactsAreReclaimedAndTheDraftCanBeConfirmedAfterRestart(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"confirmation-"+Guid.NewGuid().ToString("N"));
        var artifacts=Path.Combine(root,"Temp","source-builds");
        var user=LocalOwnerIdentity.Capture().Account();
        var id="db-"+Guid.NewGuid().ToString("N");
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase(id,"ReviewDb");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Rows","",[new("Id","int",true)],[]));
        ApplyRequest oldRequest;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true}){
            var saved=service.SaveDraft(user,new(definition,0,0){DatabaseChange=new(null)});
            var confirmation=service.Preview(user,new(id,saved.Revision));
            Assert.True(confirmation.CanApply,string.Join("\n",confirmation.Diagnostics.Select(item=>item.Message)));
            var other=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),"OtherDb");
            var otherDraft=service.SaveDraft(user,new(other,0,0){DatabaseChange=new(null)});
            var otherConfirmation=service.Preview(user,new(other.Id,otherDraft.Revision));
            Assert.True(otherConfirmation.CanApply,string.Join("\n",otherConfirmation.Diagnostics.Select(item=>item.Message)));
            Assert.True(service.CancelConfirmation(user,new(other.Id,otherDraft.Revision){BundleHash=otherConfirmation.BundleHash}));
            Assert.True(Directory.Exists(artifacts));
            var published=service.Apply(user,new(id,saved.Revision,confirmation.Token,Guid.NewGuid()){BundleHash=confirmation.BundleHash});
            Assert.True(published.State==OperationState.Succeeded,published.Error);
            Assert.False(Directory.Exists(artifacts));
            await service.CommitRowsAsync(user,new(definition.Database,1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=42}))]));
            var next=Seamless.Management.DatabaseDesigner.AddSchema(definition,"Extra");
            var draft=service.SaveDraft(user,new(next,saved.Revision,1));
            var nextConfirmation=service.Preview(user,new(id,draft.Revision));
            Assert.True(nextConfirmation.CanApply,string.Join("\n",nextConfirmation.Diagnostics.Select(item=>item.Message)));
            oldRequest=new(id,draft.Revision,nextConfirmation.Token,Guid.NewGuid()){BundleHash=nextConfirmation.BundleHash};
            Assert.True(Directory.Exists(artifacts));
        }
        Assert.False(Directory.Exists(artifacts));
        var incomplete=Path.Combine(artifacts,".incoming-interrupted");
        Directory.CreateDirectory(incomplete);
        File.WriteAllText(Path.Combine(incomplete,"manifest.json"),"interrupted");
        using var reopened=new ManagementStore(root);
        using var restarted=new Seamless.Management.Server.ManagementService(reopened){UseSdkBuilds=true};
        Assert.False(Directory.Exists(artifacts));
        Assert.Equal(oldRequest.DraftRevision,restarted.GetDraft(user,id).Revision);
        Assert.Equal(42,Assert.Single((await restarted.ReadRowsAsync(user,new(definition.Database,"Rows"))).Rows).Values.GetProperty("id").GetInt32());
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>restarted.Apply(user,oldRequest)).Code);
        var fresh=restarted.Preview(user,new(id,oldRequest.DraftRevision));
        Assert.True(fresh.CanApply,string.Join("\n",fresh.Diagnostics.Select(item=>item.Message)));
        Assert.True(restarted.CancelConfirmation(user,new(id,oldRequest.DraftRevision){BundleHash=fresh.BundleHash}));
        Assert.False(Directory.Exists(artifacts));
        fresh=restarted.Preview(user,new(id,oldRequest.DraftRevision));
        var applied=restarted.Apply(user,new(id,oldRequest.DraftRevision,fresh.Token,Guid.NewGuid()){BundleHash=fresh.BundleHash});
        Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        Assert.Equal(2,applied.PublishedVersion);
        Assert.Equal(42,Assert.Single((await restarted.ReadRowsAsync(user,new(definition.Database,"Rows"))).Rows).Values.GetProperty("id").GetInt32());
        Assert.False(Directory.Exists(artifacts));
    }

    [Fact]
    public async Task DatabaseDraftsAreBuiltWithTheSdkAndRejectInvalidCode(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sdk-drafts-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true};
        Assert.True(service.UseSdkBuilds);
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("sdkdraft","SdkDraft");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Rows","",[new("Id","int",true),new("Value","int",false)],[]));
        // 旧版はソースだけで決めた場所にある DLL を、ホストが更新されても再利用する。
        var sourceHash=definition.Source.Hash();
        var previousBin=Path.Combine(root,"Temp","sdk-drafts",sourceHash[..32],"bin");
        Directory.CreateDirectory(previousBin);
        var previousModule=Path.Combine(previousBin,"Seamless.Managed_"+sourceHash[..24]+".dll");
        File.WriteAllBytes(previousModule,[1,2,3]);
        var saved=service.SaveDraft(user,new(definition,0,0){DatabaseChange=new(null)});
        Assert.DoesNotContain(Directory.EnumerateDirectories(Path.Combine(root,"Temp","sdk-drafts")),path=>Path.GetFileName(path).StartsWith("build-",StringComparison.Ordinal));
        var confirmation=service.Preview(user,new(definition.Id,saved.Revision));
        Assert.True(confirmation.CanApply,string.Join("\n",confirmation.Diagnostics.Select(item=>item.Message)));
        Assert.NotNull(confirmation.BundleHash);
        Assert.True(Directory.Exists(Path.Combine(root,"Temp","source-builds",confirmation.BundleHash)));
        Assert.Contains(confirmation.GeneratedSources,file=>file.Kind=="Database"&&file.Text.Contains("Rows",StringComparison.Ordinal));
        Assert.DoesNotContain(Directory.EnumerateDirectories(Path.Combine(root,"Temp","sdk-drafts")),path=>Path.GetFileName(path).StartsWith("build-",StringComparison.Ordinal));
        var applied=service.Apply(user,new(definition.Id,saved.Revision,confirmation.Token,Guid.NewGuid()){BundleHash=confirmation.BundleHash});
        Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        Assert.Equal(new byte[]{1,2,3},File.ReadAllBytes(previousModule));
        // 確認済みの成果物を公開世代へ保管し、確認用のコピーを回収する。
        var published=service.GetDefinition(user,definition.Id);
        Assert.Equal(Path.Combine("generations","SdkDraft","v000001"),published.StoragePath);
        var generation=Path.Combine(root,published.StoragePath);
        Assert.Equal(new[]{".seamless-generation","SdkDraft.cs","SdkDraft.dll","manifest.json"},
            Directory.GetFiles(generation).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(definition.Source.Files[0].Text,File.ReadAllText(Path.Combine(generation,"SdkDraft.cs")));
        using(var assembly=File.OpenRead(Path.Combine(generation,"SdkDraft.dll")))
        using(var pe=new System.Reflection.PortableExecutable.PEReader(assembly)){
            Assert.Contains(pe.ReadDebugDirectory(),entry=>entry.Type==System.Reflection.PortableExecutable.DebugDirectoryEntryType.EmbeddedPortablePdb);
        }
        Assert.Equal(64,published.ArtifactHash.Length);
        Assert.False(Directory.Exists(Path.Combine(root,"Temp","source-builds")));
        Assert.True(Directory.Exists(Path.Combine(root,"Temp","sdk-drafts")));
        Assert.Equal(new[]{sourceHash[..32]},Directory.EnumerateDirectories(Path.Combine(root,"Temp","sdk-drafts")).Select(Path.GetFileName).ToArray());
        // 生成コードの表示は、同じソースの SDK のビルドが書き出した生成ファイルを読む(ビルドを使い回す)。
        var generated=service.SdkBuilder!.GenerateSources(definition.Source);
        Assert.Contains(generated,file=>file.Kind=="User");
        Assert.Contains(generated,file=>file.Kind=="Database"&&file.Text.Contains("Rows",StringComparison.Ordinal));
        await service.CommitRowsAsync(user,new(definition.Database,published.Version,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=7}))]));
        Assert.Equal(7,Assert.Single((await service.ReadRowsAsync(user,new(definition.Database,"Rows"))).Rows).Values.GetProperty("value").GetInt32());

        // 構文の誤りは、ファイルと位置の付いた診断になり、適用できない。
        var broken=definition with{Source=definition.Source with{Revision="broken",Files=[..definition.Source.Files,new("Broken.cs","namespace UserCode;public static class Broken{public static int Value=>\"text\";}")]}};
        var draft=service.SaveDraft(user,new(broken,1,published.Version));
        var preview=service.Preview(user,new(broken.Id,draft.Revision));
        Assert.False(preview.CanApply);
        Assert.Contains(preview.Diagnostics,item=>item.Code=="CS0029"&&item.Path=="Broken.cs"&&item.Severity=="Error");

        // 使用制限は SDK のビルドの中で DB 生成器の解析器が誤りにする(プロジェクトの印 SeamlessManagedDatabase)。
        var forbidden=definition with{Source=definition.Source with{Revision="forbidden",Files=[..definition.Source.Files,new("Forbidden.cs","namespace UserCode;public static class Forbidden{public static string Read()=>System.IO.File.ReadAllText(\"x\");}"),new("Child.cs","public static class Child{public static void Run(global::SdkDraft.DatabaseContainer db){using var tx=db.BeginTransaction();}}") ]}};
        draft=service.SaveDraft(user,new(forbidden,draft.Revision,published.Version));
        preview=service.Preview(user,new(forbidden.Id,draft.Revision));
        Assert.False(preview.CanApply);
        Assert.Contains(preview.Diagnostics,item=>item.Code==Seamless.Database.Generator.ManagedDatabaseCodePolicyAnalyzer.DiagnosticId&&item.Path=="Forbidden.cs");
        Assert.Contains(preview.Diagnostics,item=>item.Code==Seamless.Database.Generator.ManagedDatabaseCodePolicyAnalyzer.DiagnosticId&&item.Path=="Child.cs");
    }

    [Fact]
    public async Task ManagedSourceSaveStaysDraftAndCannotReferenceAnotherDatabase(){
        var root=Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"managed-source-"+Guid.NewGuid().ToString("N")));
        var user=LocalOwnerIdentity.Capture().Account();
        var firstId="db-"+Guid.NewGuid().ToString("N");
        var secondId="db-"+Guid.NewGuid().ToString("N");
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true}){
            Publish(firstId,"db1");Publish(secondId,"db2");
            var first=service.GetDefinition(user,firstId);
            Assert.False(Directory.Exists(Path.Combine(root,"drafts","db1")));
            var path=service.ManagedSourcePath(user,firstId);
            Assert.Equal(Path.Combine(root,"drafts","db1","db1.cs"),path);
            Assert.True(service.IsManagedSourceEditing(user,firstId));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!,"*.cs"));
            Assert.Equal("db2.cs",Path.GetFileName(service.ManagedSourcePath(user,secondId)));
            var previous=service.GetDraft(user,firstId);
            File.AppendAllText(path,"\nnamespace db1{internal static class Other{internal static global::db2.DatabaseContainer? Value=>null;}}\n");
            Assert.Equal(first.Definition.Hash(),service.GetDefinition(user,firstId).Definition.Hash());
            var saved=service.GetDraft(user,firstId);
            Assert.Equal(previous.Revision+1,saved.Revision);
            Assert.Single(Directory.GetFiles(Path.Combine(root,"drafts","db1")));
            Assert.Equal(first.Version,saved.BaseVersion);
            Assert.Contains("global::db2.DatabaseContainer",Assert.Single(saved.Definition.Source.Files).Text);
            var rejected=service.Preview(user,new(firstId,saved.Revision));
            Assert.False(rejected.CanApply);
            Assert.Contains(rejected.Diagnostics,item=>item.Code=="CS0400"&&item.Path=="db1.cs");
            Assert.Equal(1,service.GetDefinition(user,firstId).Version);
            Assert.True(service.EndManagedSourceEditing(user,firstId));
            Assert.False(service.IsManagedSourceEditing(user,firstId));

            void Publish(string id,string name){
                var definition=Seamless.Management.DatabaseDesigner.Apply(Seamless.Management.DatabaseDesigner.EmptyManagedDatabase(id,name),new("Rows","",[new("Id","int",true)],[]));
                var draft=service.SaveDraft(user,new(definition,0,0){DatabaseChange=new(null)});
                var preview=service.Preview(user,new(id,draft.Revision));
                Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
                var result=service.Apply(user,new(id,draft.Revision,preview.Token,Guid.NewGuid()){BundleHash=preview.BundleHash});
                Assert.True(result.State==OperationState.Succeeded,result.Error);
            }
        }
        Directory.Move(Path.Combine(root,"generations","db1"),Path.Combine(root,"generations","RenamedDb"));
        using var reopenedStore=new ManagementStore(root);
        using var reopened=new Seamless.Management.Server.ManagementService(reopenedStore);
        Assert.Empty((await reopened.ReadRowsAsync(user,new("RenamedDb","Rows"))).Rows);
        Assert.Equal(Path.Combine(root,"drafts","RenamedDb","RenamedDb.cs"),reopened.ManagedSourcePath(user,firstId));
        Assert.Single(Directory.GetFiles(Path.Combine(root,"drafts","RenamedDb")));
        Assert.False(Directory.Exists(Path.Combine(root,"drafts","db1")));
        Assert.Empty((await reopened.ReadRowsAsync(user,new("db2","Rows"))).Rows);
        Assert.Contains("global::db2.DatabaseContainer",reopened.GetDraft(user,firstId).Definition.Source.Files[0].Text);
    }

    // 段階7(3)：登録クエリも、公開済みの DB の成果物を参照して SDK でビルドする。入口 QueryEntry は DB 生成器がプロジェクトの設定から作り、
    // 監査の情報(入口の識別)はビルドしたソースの解析から作る。DB を公開し直すと登録クエリも SDK で作り直す。下書きの実行も SDK のビルドを使う。
    [Fact]
    public void RegisteredQueriesAreBuiltWithTheSdkAgainstThePublishedDatabase(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sdk-queries-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true};
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        NativeWorkflow.Publish(service,user,NativeWorkflow.Database());
        Definition Query(string id,string body,bool writes=false)=>new(id,"Native",DefinitionKind.Query,"Model.Query","Run",new("1",[new("query.cs","using System.Linq;using Seamless.Management.Server;namespace Model;public static class Query{public static int Run(ManagementExecutionContext context){"+body+"}}")],[]),writes);
        ExecuteRequest Request(string id,string? validation=null,long? revision=null)=>new(id,validation,System.Text.Json.JsonSerializer.SerializeToElement(new{}),DraftRevision:revision);
        NativeWorkflow.Publish(service,user,Query("insert","context.GetDatabase<Db>().Rows.Insert(new Tables.Row(new(1),9));return 9;",true));
        Assert.Equal(9,Assert.Single(service.Execute(user,Request("insert"),CancellationToken.None)).Value.GetInt32());
        var sum=Query("sum","return context.GetDatabase<Db>().Rows.Sum(row=>row.Value);");
        NativeWorkflow.Publish(service,user,sum);
        var published=service.GetDefinition(user,"sum");
        Assert.False(Directory.Exists(Path.Combine(root,"Temp","source-builds")));
        Assert.False(Directory.Exists(Path.Combine(root,"Temp","sdk-drafts")));
        var publishedQuery=Path.Combine(root,published.StoragePath);
        // 共有依存は版とハッシュを記録し、利用者の成果物へ重複保存しない。
        var bundled=Directory.EnumerateFiles(publishedQuery,"*",SearchOption.AllDirectories).ToArray();
        Assert.DoesNotContain(bundled,file=>Path.GetFileName(file) is "Server.dll"||Path.GetFileName(file).StartsWith("Microsoft.CodeAnalysis",StringComparison.Ordinal));
        Assert.True(bundled.Sum(file=>new FileInfo(file).Length)<20L<<20,"登録クエリの成果物が大きすぎます。");
        using var packageManifest=System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(publishedQuery,"source-build.json")));
        Assert.Equal(2,packageManifest.RootElement.GetProperty("format").GetInt32());
        var sharedFiles=packageManifest.RootElement.GetProperty("files").EnumerateArray().Where(file=>file.GetProperty("shared").GetBoolean()).ToArray();
        Assert.Contains(sharedFiles,file=>file.GetProperty("name").GetString()=="Database");
        Assert.All(sharedFiles,file=>Assert.False(File.Exists(Path.Combine(publishedQuery,file.GetProperty("file").GetString()!))));
        Assert.Equal(9,Assert.Single(service.Execute(user,Request("sum"),CancellationToken.None)).Value.GetInt32());
        var method=service.DefinitionInfo(user,"sum").Method;
        Assert.NotNull(method);
        Assert.Equal("Run",method.MethodName);
        const string extensionSource="""
            using System.Linq;
            namespace Model;
            public static partial class ReaderQueries{
                extension(global::Model.Db.IReader q){
                    public int 合計=>q.Rows.Sum(row=>row.Value);
                    public int 加算(int amount)=>q.Rows.Sum(row=>row.Value)+amount;
                }
            }
            """;
        var extension=new SourceSnapshot("1",[new("Query.cs",extensionSource)],[]);
        var view=new Definition("reader-total","Native",DefinitionKind.Query,"Model.ReaderQueries","合計",extension);
        var function=new Definition("reader-add","Native",DefinitionKind.Query,"Model.ReaderQueries","加算",extension);
        NativeWorkflow.Publish(service,user,view);
        NativeWorkflow.Publish(service,user,function);
        Assert.Equal(9,Assert.Single(service.Execute(user,Request(view.Id),CancellationToken.None)).Value.GetInt32());
        var functionRequest=Request(function.Id) with{Arguments=System.Text.Json.JsonSerializer.SerializeToElement(new{amount=3})};
        Assert.Equal(12,Assert.Single(service.Execute(user,functionRequest,CancellationToken.None)).Value.GetInt32());
        var functionTarget=new FunctionTarget(FunctionOrigin.RegisteredEntry,"db:db",function.Id,function.Id);
        Assert.Equal("amount",Assert.Single(service.GetFunctionDetails(user,functionTarget).Parameters).Name);
        // まだ公開していない登録クエリは、下書きが同じでも参照 DB が進めば再確認が必要。
        var pending=service.SaveDraft(user,new(sum with{Id="pending"},0,0));
        var before=service.Preview(user,new("pending",pending.Revision));
        Assert.True(before.CanApply);
        // DB を公開し直すと、登録クエリも新しい DB の成果物を参照して作り直す。
        var extraTable=NativeWorkflow.Database() with{Source=NativeWorkflow.Database().Source with{Revision="2",Files=NativeWorkflow.Database().Source.Files.Select(file=>file with{Text=file.Text.Replace("public Table<Keys.Row,Tables.Row> Rows=>","public Table<Keys.Row,Tables.Row> Other=>this.Table<Keys.Row,Tables.Row>(row=>new(row.Id));public Table<Keys.Row,Tables.Row> Rows=>",StringComparison.Ordinal)}).ToArray()}};
        NativeWorkflow.Publish(service,user,extraTable,1,1);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>
            service.Apply(user,new("pending",pending.Revision,before.Token,Guid.NewGuid()))).Code);
        Assert.Equal(2,service.GetDefinition(user,"sum").Version);
        Assert.Equal(9,Assert.Single(service.Execute(user,Request("sum"),CancellationToken.None)).Value.GetInt32());
        Assert.Equal(2,service.GetDefinition(user,view.Id).Version);
        Assert.Equal(2,service.GetDefinition(user,function.Id).Version);

        // 下書きの登録クエリを検証DBで実行する。
        var current=service.GetDraft(user,"sum");
        var draft=service.SaveDraft(user,new(sum with{Source=sum.Source with{Revision="2",Files=[new("query.cs",sum.Source.Files[0].Text.Replace("row.Value","row.Value+1",StringComparison.Ordinal))]}},current.Revision,current.BaseVersion));
        var validation=service.CreateValidation(user,"db");
        try{Assert.Equal(0,Assert.Single(service.Execute(user,Request("sum",validation.Id,draft.Revision),CancellationToken.None)).Value.GetInt32());}
        finally{service.DropValidation(user,validation.Id);}

        // 入口が無ければ、DB 生成器の診断で止まる。
        var missing=Query("missing","return 0;") with{EntryMember="Missing"};
        var missingDraft=service.SaveDraft(user,new(missing,0,0));
        var preview=service.Preview(user,new("missing",missingDraft.Revision));
        Assert.False(preview.CanApply);
        Assert.Contains(preview.Diagnostics,item=>item.Code==Seamless.Database.Generator.ManagedQueryEntryGenerator.DiagnosticId);
    }
}
