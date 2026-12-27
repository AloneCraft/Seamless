// SDB010 は、DB を握った処理を外部の API へ渡すのを止める規則。行の受け渡しの部品は DB を受け取る。
#pragma warning disable SDB010
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;
using HostService=Seamless.Management.Server.ManagementService;

namespace Management.Tests;

public sealed class DatabaseHostRebuild{
    [Theory]
    [InlineData("なし")]
    [InlineData("途中で切れる")]
    [InlineData("行の中身")]
    [InlineData("終わりの件数")]
    [InlineData("終わりの和")]
    [InlineData("目録がない")]
    public async Task ReopenChecksAllRowsBeforePublishing(string damage){
        var damageTransfer=damage!="なし";
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var definition=NativeWorkflow.Database();
        DefinitionVersion original;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            NativeWorkflow.Publish(service,user,definition);
            await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Value=9})),
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=73}))]));
            original=service.GetDefinition(user,"db");
        }
        var transfer=Path.Combine(root,"verification-rows");
        var receipt=EmptyDatabaseRebuild.Verify(root,definition.Id,original.Version,original.ArtifactHash,transfer);
        Damage(transfer,damage);
        using(var store=new ManagementStore(root))
        using(var runtime=new NativeRuntime(store,startAuditWorker:false)){
            var checkedAfterReopen=false;
            void Publish(){
                using var rows=new RowTransfer(transfer,receipt);
                runtime.Publish(definition,CancellationToken.None,publication=>{
                    Assert.True(checkedAfterReopen);
                    var candidate=publication.Primary;
                    var version=original with{Version=2,ArtifactHash=candidate.ArtifactHash,StoragePath=candidate.StoragePath};
                    store.WritePublication(candidate,()=>{
                        if(candidate.AuditOrigin is{} origin){store.Put("auditOrigin",origin.WalId.ToString("N"),origin);}
                        store.Put("version",definition.Id+":2",version);
                        store.Put("active",definition.Id,version);
                    });
                },fill:(candidate,token)=>rows.Import(candidate.Database,token),verifyReopened:(candidate,token)=>{
                    rows.Verify(candidate.Database,token);
                    checkedAfterReopen=true;
                });
            }
            if(damageTransfer){
                Assert.Throws<InvalidDataException>(Publish);
                Assert.False(checkedAfterReopen);
            }else{
                Publish();
                Assert.True(checkedAfterReopen);
            }
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            var reopened=await service.ReadRowsAsync(user,new("Native","Rows"));
            var expected=2;
            if(damageTransfer){
                expected=1;
            }else{
            }
            Assert.Equal(expected,reopened.Version);
            Assert.Equal(new[]{(1,73),(2,9)},reopened.Rows
                .Select(row=>(Id:row.Key.GetProperty("id").GetInt32(),Value:row.Values.GetProperty("value").GetInt32())).OrderBy(row=>row.Id));
        }
    }
    private static string NewRoot()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
    /// <summary>行と登録クエリのある、止めた管理領域。</summary>
    /// <param name="deliver">監査記録を監査ログへ転記してから止めるか。</param>
    private static async Task<DefinitionVersion> CreateAsync(string root,Definition definition,bool deliver){
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store,null,startAuditWorker:false);
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        NativeWorkflow.Publish(service,user,definition);
        NativeWorkflow.Publish(service,user,NativeWorkflow.Query("total","return context.GetDatabase<Db>().Rows.Sum(row=>row.Value);"));
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Value=9})),
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=73}))]));
        if(deliver){
            await service.DrainAuditOnceAsync();
        }else{
        }
        return service.GetDefinition(user,definition.Id);
    }
    /// <summary>試験と同じ版の実行ファイル。旧ホストの代わりに、別のプロセスで動かす。</summary>
    private static string Manager(){
        var name="SeamlessManager";
        if(OperatingSystem.IsWindows()){
            name+=".exe";
        }else{
        }
        // Tests/Management.Tests/bin/<構成>/<対象> と同じ構成の出力を使う
        var output=new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var repository=output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(repository,"Seamless","SeamlessManager","bin",output.Parent.Name,output.Name,name);
    }
    [Fact]
    public async Task RebuildReadsFromAnotherProcess(){
        var root=NewRoot();
        var original=await CreateAsync(root,NativeWorkflow.Database(),deliver:true);
        var operation=EmptyDatabaseRebuild.Run(root,original.Definition.Id,original.Version,original.ArtifactHash,root+"-backup",root+"-copy",Manager(),default,preserveRows:true);
        Assert.Equal((OperationState.Succeeded,2L),(operation.State,operation.PublishedVersion));
        // 途中のファイルは作らない
        Assert.False(Directory.Exists(Path.Combine(root+"-copy","host-rebuild-rows")));
        using var store=new ManagementStore(root);
        using var service=new HostService(store,null,startAuditWorker:false);
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        Assert.Equal((2L,2L),(service.GetDefinition(user,"db").Version,service.GetDefinition(user,"total").Version));
        Assert.Equal(82,Assert.Single(service.Execute(user,new("total",null,System.Text.Json.JsonSerializer.SerializeToElement(new{})),default)).Value.GetInt32());
    }
    [Fact]
    public async Task InspectionChangesNothing(){
        var root=NewRoot();
        var work=root+"-work";
        var original=await CreateAsync(root,NativeWorkflow.Database(),deliver:true);
        var before=Files(root);
        var report=MigrationInspection.Inspect(root,original.Definition.Id,original.Version,original.ArtifactHash,work,Manager(),default);
        Assert.Empty(report.Blocks);
        Assert.Empty(report.Reasons);
        Assert.Equal(("Rows",2L),report.Tables!.Select(static table=>(table.Name,table.Rows)).Single());
        Assert.Equal(["total"],report.Queries);
        Assert.InRange(report.RequiredBytes,1,report.AvailableBytes);
        Assert.Equal(before,Files(root));
        Assert.False(Directory.Exists(work));
        {
            // 別の .NET の大きい版で書いた DB は、旧ホストを動かさないと読めない
            var saved=Path.Combine(root,original.StoragePath,"data","store-v2","store.json");
            var json=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(saved))!;
            json["Saved"]!["Dotnet"]=9;
            File.WriteAllText(saved,json.ToJsonString());
            report=MigrationInspection.Inspect(root,original.Definition.Id,original.Version,original.ArtifactHash,work,null,default);
            Assert.Contains(".NET の大きい版が違います",Assert.Single(report.Reasons));
            Assert.Null(report.Tables);
            Assert.Contains("--verifier",Assert.Single(report.Notes));
        }
    }
    [Fact]
    public async Task InspectionComparesComputedColumns(){
        var definition=NativeWorkflow.Database();
        var source=Assert.Single(definition.Source.Files);
        const string value="public partial int Value{get;}";
        definition=definition with{Source=definition.Source with{Files=[source with{Text=source.Text.Replace(value,value+"""
            [ComputedColumn(2)]public partial int Twice{get;}
            internal static readonly object?[] __SqlTableRules=new object?[]{new {@Kind="Computed",@Name="Twice",@ComputedDefinition="([Value]*(2))",@IsComputedPersisted=true}};
            """,StringComparison.Ordinal)}]}};
        var root=NewRoot();
        DefinitionVersion original;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store,null,startAuditWorker:false)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            NativeWorkflow.Publish(service,user,definition);
            // 2行目だけ、別の版で計算したかのように違う
            await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=9,Twice=18})),
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Value=73,Twice=147}))]));
            await service.DrainAuditOnceAsync();
            original=service.GetDefinition(user,"db");
        }
        Check(MigrationInspection.Inspect(root,"db",original.Version,original.ArtifactHash,root+"-work",null,default),reasons:0);
        if(OperatingSystem.IsWindows()){
            // 偽の旧ホストをシェルスクリプトで作る
            return;
        }else{
        }
        // この版では開けない DB を、旧ホストから読む。偽の旧ホストは、自分の写しの版を元に戻してから、試験と同じ版で開く
        var saved=Path.Combine(original.StoragePath,"data","store-v2","store.json");
        var json=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(root,saved)))!;
        json["Saved"]!["Dotnet"]=9;
        File.WriteAllText(Path.Combine(root,saved),json.ToJsonString());
        var verifier=Script(root+"-old",$"sed -i 's/\"Dotnet\":9/\"Dotnet\":{Environment.Version.Major}/' \"$3/{saved}\"; exec \"{Manager()}\" \"$@\"");
        Check(MigrationInspection.Inspect(root,"db",original.Version,original.ArtifactHash,root+"-work",verifier,default),reasons:1);
        static void Check(MigrationReport report,int reasons){
            Assert.Empty(report.Blocks);
            Assert.Empty(report.Notes);
            Assert.Equal(reasons,report.Reasons.Length);
            var result=Assert.Single(report.Computed);
            Assert.Equal(("Rows","Twice",2L,1L,null),(result.Table,result.Column,result.Rows,result.Different,result.Unchecked));
            Assert.Equal("保存した値 147、計算し直した値 146",result.Example);
        }
    }
    private static string Script(string path,string body){
        File.WriteAllText(path,"#!/bin/sh\n"+body+"\n");
        File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        return path;
    }
    [Fact]
    public async Task UnsentAuditStopsMigration(){
        var root=NewRoot();
        var original=await CreateAsync(root,NativeWorkflow.Database(),deliver:false);
        var report=MigrationInspection.Inspect(root,original.Definition.Id,original.Version,original.ArtifactHash,root+"-work",null,default);
        Assert.Contains("未送信の監査記録が 1 件",Assert.Single(report.Blocks));
        Assert.Null(report.Tables);
        var error=Assert.Throws<ManagementException>(()=>EmptyDatabaseRebuild.Run(root,original.Definition.Id,original.Version,original.ArtifactHash,root+"-backup",root+"-copy",Manager(),default,preserveRows:true));
        Assert.Contains("未送信の監査記録",error.Message);
    }
    [ShellFact]
    public void SourceHostStopsOnlyWithoutProgress(){
        var directory=NewRoot();
        Directory.CreateDirectory(directory);
        var limit=TimeSpan.FromSeconds(2);
        {
            // 進まない
            var started=System.Diagnostics.Stopwatch.GetTimestamp();
            Assert.Contains("進まなかった",Assert.Throws<TimeoutException>(()=>SourceHost.RequireOutput(Script(Path.Combine(directory,"stuck"),"exec sleep 60"),[],"x",limit,default)).Message);
            Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds,1.5,30);
        }
        // 全部では時間切れより長くても、少しずつ届けば止めない
        SourceHost.RequireOutput(Script(Path.Combine(directory,"slow"),"for i in 1 2 3 4 5; do printf $i; sleep 1; done"),[],"12345",limit,default);
        // 理由を出して終わる
        Assert.Contains("開けません",Assert.Throws<IOException>(()=>SourceHost.RequireOutput(Script(Path.Combine(directory,"failed"),"echo 開けません >&2; exit 1"),[],"x",limit,default)).Message);
        {
            // 取り消し
            using var cancellation=new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            Assert.ThrowsAny<OperationCanceledException>(()=>SourceHost.RequireOutput(Script(Path.Combine(directory,"long"),"exec sleep 60"),[],"x",TimeSpan.FromMinutes(1),cancellation.Token));
        }
    }
    private static string[] Files(string directory)=>[..Directory.EnumerateFiles(directory,"*",SearchOption.AllDirectories).Where(static path=>Path.GetFileName(path)!="management.lock").Order(StringComparer.Ordinal)
        .Select(static path=>path+" "+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))))];
    private static void Damage(string transfer,string damage){
        var path=Path.Combine(transfer,"table-0001.rows");
        var bytes=File.ReadAllBytes(path);
        // 先頭16バイト、行の長さ4バイト、値の順。終わりは、印4、件数8、和16バイト
        switch(damage){
            case "なし":
                break;
            case "途中で切れる":
                bytes=bytes[..^1];
                break;
            case "行の中身":
                bytes[22]^=0x40;
                break;
            case "終わりの件数":
                bytes[^24]^=1;
                break;
            case "終わりの和":
                bytes[^1]^=1;
                break;
            case "目録がない":
                File.Delete(Path.Combine(transfer,"manifest.json"));
                break;
            default:
                throw new ArgumentException(damage);
        }
        File.WriteAllBytes(path,bytes);
    }
}
internal sealed class ShellFactAttribute:FactAttribute{
    public ShellFactAttribute(){
        if(OperatingSystem.IsWindows()){
            this.Skip="偽の旧ホストをシェルスクリプトで作るので、Windows では動かしません。";
        }else{
        }
    }
}
