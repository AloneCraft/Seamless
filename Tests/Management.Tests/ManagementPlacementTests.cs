using Seamless.Management.Server;

namespace Management.Tests;

public sealed class ManagementPlacementTests{
    [Theory]
    [InlineData("v000001",1L)]
    [InlineData("v1000000",1000000L)]
    [InlineData("v9223372036854775807",long.MaxValue)]
    [InlineData("v000001-0123456789abcdef0123456789abcdef",1L)]
    public void PublishedGenerationUsesCanonicalVersion(string folder,long expected){
        Assert.True(ManagementPlacement.TryVersionDirectory(folder,out var version));
        Assert.Equal(expected,version);
        var root=Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!;
        Assert.Equal(Path.Combine(root,"generations","販売",folder),ManagementPlacement.GenerationPath(root,"generations/販売/"+folder));
    }

    [Theory]
    [InlineData("v000000")]
    [InlineData("v0000001")]
    [InlineData("v00001")]
    [InlineData("v9223372036854775808")]
    [InlineData("v000001\0")]
    [InlineData("v000001-0123456789abcdef0123456789abcdeg")]
    [InlineData("v000001-0123456789abcdef0123456789abcdef0")]
    [InlineData(".pending-0123456789abcdef0123456789abcdeg")]
    public void InvalidGenerationNeverResolvesToAnUncheckedFolder(string folder){
        Assert.False(ManagementPlacement.TryVersionDirectory(folder,out _));
        var root=Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!;
        Assert.Throws<InvalidDataException>(()=>ManagementPlacement.GenerationPath(root,"generations/販売/"+folder));
    }

    [Fact]
    public void WindowsBackupRenameReportsTheExternalReaderOfAPublishedDatabase(){
        if(!OperatingSystem.IsWindows()){return;}
        var work=Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"backup-reader-"+Guid.NewGuid().ToString("N")));
        var root=Path.Combine(work,"management");
        var destination=Path.Combine(work,"published");
        string generation;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=LocalOwnerIdentity.Capture().Account();
            var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("lock-probe","LockProbe");
            definition=Seamless.Management.DatabaseDesigner.AddSchema(definition,"Sales");
            definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Parent","",[new("Id","int",true)],[]));
            definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Child","Sales",[new("Id","int",true),new("ParentId","int",false)],[new("FK_Child_Parent","Parent",["ParentId"],["Id"])]));
            var draft=service.SaveDraft(user,new(definition,0,0){DatabaseChange=new(null)});
            var preview=service.Preview(user,new(definition.Id,draft.Revision));
            Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
            var operation=service.Apply(user,new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()));
            Assert.Equal(Seamless.Management.OperationState.Succeeded,operation.State);
            generation=Path.Combine(root,service.GetDefinition(user,definition.Id).StoragePath);
        }
        const string script="""
            $ErrorActionPreference = 'Stop'
            $stream = [IO.File]::Open($env:SEAMLESS_PROBE_FILE, 'Open', 'Read', 'ReadWrite')
            try {
                [IO.File]::WriteAllText($env:SEAMLESS_PROBE_READY, '')
                $timeout = [DateTime]::UtcNow.AddSeconds(15)
                while (![IO.File]::Exists($env:SEAMLESS_PROBE_RELEASE) -and [DateTime]::UtcNow -lt $timeout) { Start-Sleep -Milliseconds 20 }
            } finally {
                $stream.Dispose()
            }
            """;
        var ready=Path.Combine(work,"ready");
        var release=Path.Combine(work,"release");
        NativeRuntime.WriteBackupDirectory(destination,CancellationToken.None,staging=>{
            NativeRuntime.CopyGenerationDirectory(generation,staging,CancellationToken.None);
            var file=Path.Combine(staging,"manifest.json");
            var start=new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe")){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true
            };
            start.Environment["SEAMLESS_PROBE_FILE"]=file;
            start.Environment["SEAMLESS_PROBE_READY"]=ready;
            start.Environment["SEAMLESS_PROBE_RELEASE"]=release;
            foreach(var argument in new[]{"-NoProfile","-NonInteractive","-EncodedCommand",Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script))}){start.ArgumentList.Add(argument);}
            using var reader=System.Diagnostics.Process.Start(start)!;
            try{
                Assert.True(SpinWait.SpinUntil(()=>File.Exists(ready)||reader.HasExited,TimeSpan.FromSeconds(8)));
                Assert.False(reader.HasExited,reader.HasExited?reader.StandardError.ReadToEnd():"");
                var error=Assert.ThrowsAny<IOException>(()=>Directory.Move(staging,destination));
                var evidence=WindowsBackupLocks.Capture(DateTimeOffset.UtcNow,staging,destination,error.HResult&0xffff);
                var blocked=evidence.Paths.SingleOrDefault(path=>path.Path==file);
                if(blocked is null){throw new global::Xunit.Sdk.XunitException($"Capture incomplete: {evidence.Incomplete}, rename error: {evidence.RenameError}, reader exited: {reader.HasExited}, paths: {System.Text.Json.JsonSerializer.Serialize(evidence.Paths)}, direct probe: {System.Text.Json.JsonSerializer.Serialize(WindowsBackupLocks.ReadPath(file))}");}
                Assert.Equal(32,blocked.DeleteError);
                var owner=Assert.Single(blocked.Owners,item=>item.Pid==reader.Id);
                Assert.Equal(reader.StartTime.ToUniversalTime().Ticks,owner.StartedUtcTicks);
                Assert.Equal("powershell",owner.Name,StringComparer.OrdinalIgnoreCase);
                Assert.Throws<InvalidOperationException>(()=>WindowsBackupLocks.RequestClose(file,reader.Id,owner.StartedUtcTicks!.Value+1));
                Assert.False(WindowsBackupLocks.RequestClose(file,reader.Id,owner.StartedUtcTicks!.Value));
                if(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_LOG") is{} log){
                    Directory.CreateDirectory(log);
                    File.WriteAllText(Path.Combine(log,"backup-reader.json"),System.Text.Json.JsonSerializer.Serialize(evidence,Seamless.Management.ManagementJson.Options));
                    File.WriteAllText(Path.Combine(log,"backup-reader-root.txt"),root);
                }
            }finally{
                File.WriteAllText(release,"");
                Assert.True(reader.WaitForExit(10000));
            }
        });
        Assert.Equal(File.ReadAllText(Path.Combine(generation,"manifest.json")),File.ReadAllText(Path.Combine(destination,"manifest.json")));
    }

    [Fact]
    public async Task WindowsBackupPublicationWaitsForAReaderWithoutRecopying(){
        if(!OperatingSystem.IsWindows()){return;}
        var work=Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"backup-lock-"+Guid.NewGuid().ToString("N")));
        var destination=Path.Combine(work,"published");
        Directory.CreateDirectory(work);
        Task? release=null;
        var writes=0;
        try{
            NativeRuntime.WriteBackupDirectory(destination,CancellationToken.None,staging=>{
                writes++;
                var payload=Path.Combine(staging,"database","checkpoint");
                Directory.CreateDirectory(Path.GetDirectoryName(payload)!);
                File.WriteAllText(payload,"complete");
                var reader=File.Open(payload,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
                try{
                    Assert.ThrowsAny<IOException>(()=>Directory.Move(staging,Path.Combine(work,"lock-check")));
                }catch{
                    reader.Dispose();
                    throw;
                }
                // 共用の実行枠が埋まっていても遅れないよう、専用のスレッドで閉じる。
                release=Task.Factory.StartNew(()=>{
                    Thread.Sleep(350);
                    reader.Dispose();
                },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
            });
        }finally{
            if(release is not null){await release;}
        }
        Assert.Equal(1,writes);
        Assert.Equal("complete",File.ReadAllText(Path.Combine(destination,"database","checkpoint")));
        Assert.Equal([destination],Directory.GetDirectories(work));
    }

    [Fact]
    public void InterruptedBackupCanBeRetriedAtTheSameDestination(){
        var work=Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"backup-"+Guid.NewGuid().ToString("N")));
        var destination=Path.Combine(work,"published");
        Directory.CreateDirectory(work);
        using var cancellation=new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(()=>NativeRuntime.WriteBackupDirectory(destination,cancellation.Token,staging=>{
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging,"database"),"partial");
            cancellation.Cancel();
        }));
        Assert.False(Directory.Exists(destination));
        Assert.Empty(Directory.EnumerateFileSystemEntries(work));

        NativeRuntime.WriteBackupDirectory(destination,CancellationToken.None,staging=>{
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging,"database"),"complete");
            Assert.False(Directory.Exists(destination));
        });
        Assert.Equal("complete",File.ReadAllText(Path.Combine(destination,"database")));
        Assert.Throws<IOException>(()=>NativeRuntime.WriteBackupDirectory(destination,CancellationToken.None,_=>throw new InvalidOperationException()));
    }

    [Fact]
    public void WindowsFolderShortcutIsLimitedToThePlacementEntrances(){
        if(!OperatingSystem.IsWindows()){return;}
        var work=Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"shortcut-"+Guid.NewGuid().ToString("N")));
        var root=Path.Combine(work,"management");
        var destination=Path.Combine(work,"backup-target");
        var entry=Path.Combine(root,"backups");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(destination);

        var type=Type.GetTypeFromProgID("WScript.Shell",throwOnError:true)!;
        dynamic shell=Activator.CreateInstance(type)!;
        try{
            dynamic shortcut=shell.CreateShortcut(entry+".lnk");
            try{shortcut.TargetPath=destination;shortcut.Save();}
            finally{System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);}
        }finally{System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);}

        Assert.Equal(destination,ManagementPlacement.DirectoryPath(entry,allowShortcut:true));
        Assert.Throws<IOException>(()=>ManagementPlacement.DirectoryPath(entry));
        Directory.CreateDirectory(entry);
        Assert.Throws<IOException>(()=>ManagementPlacement.DirectoryPath(entry,allowShortcut:true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineCopyFailureLeavesNoRestorableDataAndAllowsRetry(bool existing){
        var work=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"offline-"+Guid.NewGuid().ToString("N"));
        var root=Path.Combine(work,"source");
        var backup=Path.Combine(work,"backup");
        if(existing){Directory.CreateDirectory(backup);}
        Guid instance;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){instance=store.InstanceId;}
        // 全ファイルの転記後、外部テーブルをまとめる段階で失敗させる。
        var generation=Directory.CreateDirectory(Path.Combine(root,"generations","db1","v000001"));
        var manifest=Path.Combine(generation.FullName,"manifest.json");
        File.WriteAllText(manifest,"{");
        Assert.ThrowsAny<System.Text.Json.JsonException>(()=>Seamless.Management.Server.Program.CopyOffline(root,backup));
        var error=Assert.Throws<Seamless.Management.ManagementException>(()=>ManagementStore.RequireStorage(backup));
        Assert.Equal("RecoveryRequired",error.Code);
        Assert.Equal(existing,Directory.Exists(backup));
        if(existing){Assert.Empty(Directory.EnumerateFileSystemEntries(backup));}
        File.WriteAllText(manifest,"{}");
        File.WriteAllText(Path.Combine(root,"notes.txt"),"original");
        Seamless.Management.Server.Program.CopyOffline(root,backup+Path.DirectorySeparatorChar);
        File.WriteAllText(Path.Combine(root,"notes.txt"),"changed");
        Assert.Throws<IOException>(()=>Seamless.Management.Server.Program.CopyOffline(root,backup));
        Assert.Equal("original",File.ReadAllText(Path.Combine(backup,"notes.txt")));
        using var restored=new ManagementStore(backup);
        Assert.Equal(instance,restored.InstanceId);
        Assert.Equal("{}",File.ReadAllText(Path.Combine(backup,"generations","db1","v000001","manifest.json")));
    }

    [Fact]
    public void OfflineCopyRejectsNestedPathsWithTrailingSeparatorsBeforeWriting(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"offline-"+Guid.NewGuid().ToString("N"));
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){}
        var nested=Path.Combine(root,"backup");
        Assert.Throws<ArgumentException>(()=>Seamless.Management.Server.Program.CopyOffline(root+Path.DirectorySeparatorChar,nested));
        Assert.False(Directory.Exists(nested));
    }

    [Fact]
    public void RuntimeGenerationCopyPreservesLocksOutsideTheStoreAndWal(){
        var work=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"generation-copy-"+Guid.NewGuid().ToString("N"));
        var source=Path.Combine(work,"source");
        var backup=Path.Combine(work,"backup");
        var files=new[]{("store-v2","store.lock"),("wal-v2","wal.lock")};
        foreach(var (folder,name) in files){
            var storage=Directory.CreateDirectory(Path.Combine(source,"data",folder)).FullName;
            var attachment=Directory.CreateDirectory(Path.Combine(source,"attachments",folder)).FullName;
            File.WriteAllText(Path.Combine(storage,name),"lock");
            File.WriteAllText(Path.Combine(attachment,name),"data");
        }
        NativeRuntime.CopyGenerationDirectory(source,backup,CancellationToken.None,excludeRuntimeDataEntry:static _=>false);
        foreach(var (folder,name) in files){
            Assert.False(File.Exists(Path.Combine(backup,"data",folder,name)));
            Assert.Equal("data",File.ReadAllText(Path.Combine(backup,"attachments",folder,name)));
        }
    }

    [Fact]
    public void ExternalTableFilesDoNotHaveGenerationMetadata(){
        var work=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"table-copy-"+Guid.NewGuid().ToString("N"));
        var source=Path.Combine(work,"table");
        var relative=Path.Combine("data","store-v2",global::Seamless.Execution.Store.PreparedPlacementFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source,relative))!);
        File.WriteAllText(Path.Combine(source,relative),"table data");
        var backup=Path.Combine(work,"backup");
        NativeRuntime.CopyGenerationDirectory(source,backup,CancellationToken.None,bundleTables:false);
        Assert.Equal("table data",File.ReadAllText(Path.Combine(backup,relative)));
    }

    [Fact]
    public void OfflineCopyExcludesOnlyTheStoresOwnPreparedPlacement(){
        var work=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"offline-"+Guid.NewGuid().ToString("N"));
        var root=Path.Combine(work,"source");
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){}
        var flat=Path.Combine("generations",Guid.NewGuid().ToString("N"),"data");
        var named=Path.Combine("generations","Orders","v000001","data");
        var nested=Path.Combine(flat,"data");
        const string temporary=global::Seamless.Execution.Store.PreparedPlacementFileName;
        foreach(var folder in new[]{flat,named,nested}){
            var path=Directory.CreateDirectory(Path.Combine(root,folder,"store-v2")).FullName;
            File.WriteAllText(Path.Combine(path,temporary),folder);
        }
        var backup=Path.Combine(work,"backup");
        Seamless.Management.Server.Program.CopyOffline(root,backup);
        Assert.False(File.Exists(Path.Combine(backup,flat,"store-v2",temporary)));
        Assert.False(File.Exists(Path.Combine(backup,named,"store-v2",temporary)));
        Assert.Equal(nested,File.ReadAllText(Path.Combine(backup,nested,"store-v2",temporary)));
    }

    [Fact]
    public void OfflineCopyPreservesNestedManifestsAsData(){
        var work=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"offline-"+Guid.NewGuid().ToString("N"));
        var root=Path.Combine(work,"source");
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){}
        var generation=Path.Combine("generations","Orders","v000001");
        var relative=Path.Combine(generation,"data","attachments");
        var data=Directory.CreateDirectory(Path.Combine(root,relative)).FullName;
        File.WriteAllText(Path.Combine(root,generation,"manifest.json"),"{}");
        if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_OFFLINE_COPY")=="1"){
            for(var i=0;i<320;i++){File.WriteAllText(Path.Combine(data,$"file-{i:D4}.txt"),"data");}
            var round=0;
            ThreadMeasurement.Run("Copy",()=>Seamless.Management.Server.Program.CopyOffline(root,Path.Combine(work,"run-"+round++)));
        }
        const string contents="[\"a\",\"b\"]";
        File.WriteAllText(Path.Combine(data,"manifest.json"),contents);
        var backup=Path.Combine(work,"backup");
        Seamless.Management.Server.Program.CopyOffline(root,backup);
        Assert.Equal(contents,File.ReadAllText(Path.Combine(backup,relative,"manifest.json")));
    }

    [Fact]
    public void OfflineBackupCopiesTheContentsOfLinkedDirectories(){
        var work=Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"placement-"+Guid.NewGuid().ToString("N")));
        var external=Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TABLE_STORAGE_TEST_ROOT")??work,"placement-"+Guid.NewGuid().ToString("N")));
        var root=Path.Combine(work,"management");
        var generation=Path.Combine(external,"db1","v000004");
        var data=Path.Combine(external,"data");
        var wal=Path.Combine(external,"wal");
        var backup=Path.Combine(work,"backup");
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){}
        Directory.CreateDirectory(Path.Combine(root,"generations"));
        Directory.CreateDirectory(generation);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(wal);
        File.WriteAllText(Path.Combine(wal,"segment-0.wal"),"example");
        ManagementPlacement.CreateDirectoryLink(Path.Combine(root,"generations","db1"),Path.GetDirectoryName(generation)!);
        ManagementPlacement.CreateDirectoryLink(Path.Combine(generation,"data"),data);
        ManagementPlacement.CreateDirectoryLink(Path.Combine(data,"wal-v2"),wal);
        ManagementPlacement.SealData(generation);
        ManagementPlacement.CheckData(generation);

        var actual=ManagementPlacement.GenerationPath(root,Path.Combine("generations","db1","v000004"));
        Assert.Equal(generation,actual);
        var nested=Path.Combine(wal,"backup");
        Assert.Throws<IOException>(()=>Seamless.Management.Server.Program.CopyLocked(root,nested));
        Assert.False(Directory.Exists(nested));
        Seamless.Management.Server.Program.CopyLocked(root,backup);
        var backedUpWal=Path.Combine(backup,"generations","db1","v000004","data","wal-v2");
        Assert.Null(new DirectoryInfo(backedUpWal).LinkTarget);
        Assert.Equal("example",File.ReadAllText(Path.Combine(backedUpWal,"segment-0.wal")));
        ManagementPlacement.CheckData(Path.Combine(backup,"generations","db1","v000004"));

        var next=Path.Combine(Path.GetDirectoryName(generation)!,"v000005");
        Directory.CreateDirectory(next);
        ManagementPlacement.InheritData(generation,next);
        ManagementPlacement.SealData(next);
        var nextData=ManagementPlacement.DirectoryPath(Path.Combine(next,"data"));
        var nextWal=ManagementPlacement.DirectoryPath(Path.Combine(nextData,"wal-v2"));
        Assert.NotEqual(data,nextData);
        Assert.Equal(Path.GetDirectoryName(wal),Path.GetDirectoryName(nextWal));
        Assert.NotEqual(wal,nextWal);
        Assert.False(File.Exists(Path.Combine(nextWal,"segment-0.wal")));

        Directory.Move(wal,wal+"-offline");
        Assert.Throws<DirectoryNotFoundException>(()=>ManagementPlacement.CheckData(actual));
        Assert.False(Directory.Exists(wal));
    }
}
