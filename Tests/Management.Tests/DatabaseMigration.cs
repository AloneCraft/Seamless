using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;
using HostService=Seamless.Management.Server.ManagementService;
using Migration=Seamless.Management.Server.DatabaseMigration;

namespace Management.Tests;

/// <summary>
/// 管理領域ごとの移行の一連の操作。旧ホストには、試験と同じ版の実行ファイルを別のプロセスで使うので、
/// 版の違いを越える読み取りはここでは確かめない。
/// </summary>
public sealed class DatabaseMigration{
    private static readonly DateTimeOffset At=new(2026,12,28,9,30,15,123,TimeSpan.FromMinutes(-570));
    private const string Text="日本語と絵文字😀👨‍👩‍👧";
    [Fact]
    public async Task RunCheckSwitchDeleteSource(){
        var root=NewRoot();
        await CreateAsync(root);
        var destination=root+"-new";
        var config=root+"-launch.json";
        File.WriteAllText(root+"-certificate.pfx","");
        File.WriteAllText(config,JsonSerializer.Serialize(new ManagementLaunchConfiguration(root,root+"-certificate.pfx"),ManagementJson.Options));
        var before=Migration.Fingerprint(root);
        var migrated=Migration.Run(root,destination,Executable(),static _=>{},default);
        Assert.Equal(MigrationState.Checking,migrated.State);
        Assert.Equal(before,Migration.Fingerprint(root));
        Assert.False(Directory.Exists(destination+".work"));
        {
            // 切り替える前は、読み取りだけができる
            using var store=new ManagementStore(destination);
            using var service=new HostService(store);
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            await AssertRowsAsync(service,user);
            var error=await Assert.ThrowsAnyAsync<Exception>(()=>InsertAsync(service,user,service.GetDefinition(user,"db").Version,3));
            Assert.Contains("読み取りだけ",error.ToString());
            Assert.Contains("読み取りだけ",Assert.ThrowsAny<Exception>(()=>service.SaveDraft(user,new(NativeWorkflow.Query("late","return 1;"),0,0))).ToString());
        }
        Assert.Equal(MigrationState.Switched,Migration.Switch(destination,config).State);
        Assert.Equal(destination,ManagementLaunchConfiguration.Read(config).Root);
        {
            using var store=new ManagementStore(destination);
            using var service=new HostService(store);
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            await InsertAsync(service,user,service.GetDefinition(user,"db").Version,3);
            await service.DrainAuditOnceAsync();
        }
        // 書き込んだ後の取り消しは、捨ててよいと言われるまで断る
        Assert.Contains("--discard-new-changes",Assert.Throws<ManagementException>(()=>Migration.Revert(destination,discardsChanges:false)).Message);
        Assert.Equal(MigrationState.SourceDeleted,Migration.DeleteSource(destination,default).State);
        Assert.False(File.Exists(Path.Combine(root,"management.lock")));
        Assert.False(Directory.Exists(Path.Combine(root,"system")));
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>Migration.Revert(destination,discardsChanges:true)).Code);
        using(var store=new ManagementStore(destination))
        using(var service=new HostService(store)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            Assert.Equal(3,(await service.ReadRowsAsync(user,new("Native","Rows"))).Rows.Length);
        }
    }
    [Fact]
    public async Task RevertReturnsToSource(){
        var root=NewRoot();
        await CreateAsync(root);
        var destination=root+"-new";
        var config=root+"-launch.json";
        File.WriteAllText(root+"-certificate.pfx","");
        File.WriteAllText(config,JsonSerializer.Serialize(new ManagementLaunchConfiguration(root,root+"-certificate.pfx"),ManagementJson.Options));
        Migration.Run(root,destination,Executable(),static _=>{},default);
        Migration.Switch(destination,config);
        Assert.Equal(MigrationState.Reverted,Migration.Revert(destination,discardsChanges:false).State);
        Assert.Equal(root,ManagementLaunchConfiguration.Read(config).Root);
        Assert.Equal("MigrationReverted",Assert.Throws<ManagementException>(()=>new ManagementStore(destination).Dispose()).Code);
        using var store=new ManagementStore(root);
        using var service=new HostService(store);
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        await AssertRowsAsync(service,user);
    }
    [Fact]
    public async Task SwitchRefusesChangedSourceAndRunStartsOverAfterFailure(){
        var root=NewRoot();
        await CreateAsync(root);
        var destination=root+"-new";
        // 旧ホストでない物を指定すると失敗し、作りかけは残らない
        Assert.ThrowsAny<Exception>(()=>Migration.Run(root,destination,typeof(DatabaseMigration).Assembly.Location+".missing",static _=>{},default));
        Assert.False(Directory.Exists(destination));
        {
            // 途中で強制終了したのと同じ形。移行の印だけがある行き先は、消して最初からやり直す
            Directory.CreateDirectory(destination);
            Directory.CreateDirectory(destination+".work");
            File.WriteAllText(Path.Combine(destination,"half-written"),"x");
            new MigrationRecord(MigrationState.Building,root,destination+".work","",DateTimeOffset.UtcNow,[]).Write(destination);
            Assert.Equal("MigrationUnfinished",Assert.Throws<ManagementException>(()=>new ManagementStore(destination).Dispose()).Code);
        }
        Migration.Run(root,destination,Executable(),static _=>{},default);
        Assert.False(File.Exists(Path.Combine(destination,"half-written")));
        {
            // 移した後に古い側を使うと、切り替えない
            using var store=new ManagementStore(root);
            using var service=new HostService(store,null,startAuditWorker:false);
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            await InsertAsync(service,user,1,3);
        }
        Assert.Contains("古い管理領域が変わりました",Assert.Throws<ManagementException>(()=>Migration.Switch(destination,null)).Message);
    }
    /// <summary>
    /// 古い .NET で書いた管理領域を、今の .NET で移す。手で指定したときだけ動く。
    /// 試験は新しい版の .NET で流し、<see cref="OldDotnet"/> に古い版の .NET の置き場所を書く。
    /// </summary>
    [OlderDotnetFact]
    public async Task MigrateFromOlderDotnet(){
        var root=NewRoot();
        RunOld("create",root);
        var before=Migration.Fingerprint(root);
        Assert.Contains(".NET",Assert.ThrowsAny<Exception>(()=>{
            using var store=new ManagementStore(root);
            using var service=new HostService(store,null,startAuditWorker:false);
        }).Message);
        Assert.Equal(before,Migration.Fingerprint(root));
        {
            // 移している途中で強制終了する。同じ命令で最初からやり直せる
            var killed=root+"-killed";
            var start=new ProcessStartInfo(Executable()){RedirectStandardError=true,RedirectStandardOutput=true,UseShellExecute=false};
            foreach(var argument in new[]{"migrate-database","--root",root,"--destination",killed,"--verifier",OldHost()}){
                start.ArgumentList.Add(argument);
            }
            using(var process=Process.Start(start)!){
                var output=new StringBuilder();
                while(process.StandardError.ReadLine() is {} line){
                    output.AppendLine(line);
                    if(line.Contains("を移して照合する",StringComparison.Ordinal)&&line.StartsWith("DB ",StringComparison.Ordinal)){
                        process.Kill(entireProcessTree:true);
                        break;
                    }else{
                    }
                }
                process.WaitForExit();
                Assert.True(process.ExitCode!=0,output.ToString());
            }
            Assert.Equal("MigrationUnfinished",Assert.Throws<ManagementException>(()=>new ManagementStore(killed).Dispose()).Code);
            Assert.Equal(before,Migration.Fingerprint(root));
            Migration.Run(root,killed,OldHost(),static _=>{},default);
            using var store=new ManagementStore(killed);
            using var service=new HostService(store);
            await AssertRowsAsync(service,service.Authenticate(service.Login(new("admin","TestPassword-123")).Token),ManyRows);
        }
        var destination=root+"-new";
        var config=root+"-launch.json";
        File.WriteAllText(root+"-certificate.pfx","");
        File.WriteAllText(config,JsonSerializer.Serialize(new ManagementLaunchConfiguration(root,root+"-certificate.pfx"),ManagementJson.Options));
        Migration.Run(root,destination,OldHost(),static _=>{},default);
        {
            using var store=new ManagementStore(destination);
            using var service=new HostService(store);
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            await AssertRowsAsync(service,user,ManyRows);
            Assert.Contains("読み取りだけ",(await Assert.ThrowsAnyAsync<Exception>(()=>InsertAsync(service,user,service.GetDefinition(user,"db").Version,ManyRows+1))).ToString());
        }
        Migration.Switch(destination,config);
        {
            using var store=new ManagementStore(destination);
            using var service=new HostService(store);
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            await InsertAsync(service,user,service.GetDefinition(user,"db").Version,ManyRows+1);
            await service.DrainAuditOnceAsync();
        }
        Migration.Revert(destination,discardsChanges:true);
        Assert.Equal(root,ManagementLaunchConfiguration.Read(config).Root);
        // 取り消した後は、古い版がそのまま読める
        RunOld("check",root);
        var second=root+"-second";
        Migration.Run(root,second,OldHost(),static _=>{},default);
        Migration.Switch(second,config);
        Assert.Equal(MigrationState.SourceDeleted,Migration.DeleteSource(second,default).State);
        using(var store=new ManagementStore(second))
        using(var service=new HostService(store)){
            await AssertRowsAsync(service,service.Authenticate(service.Login(new("admin","TestPassword-123")).Token),ManyRows);
        }
    }
    /// <summary>移している途中でディスクがいっぱいになっても、古い管理領域は変わらず、空けてからやり直せる。</summary>
    [SmallVolumeFact]
    public async Task DiskFullLeavesSource(){
        var root=NewRoot();
        // 版をまたぐ指定があるときは、古い版で作る
        var count=2;
        if(Environment.GetEnvironmentVariable(OldDotnet) is {Length:>0}){
            RunOld("create",root);
            count=ManyRows;
        }else{
            await CreateAsync(root);
        }
        var before=Migration.Fingerprint(root);
        var volume=Environment.GetEnvironmentVariable(SmallVolumeFactAttribute.Variable)!;
        var destination=Path.Combine(volume,Guid.NewGuid().ToString("N"));
        var filler=Path.Combine(volume,"filler");
        {
            // 写しは入るがビルドの作業場所が入らない空きでは、始める前に断る
            using(var stream=new FileStream(filler,FileMode.CreateNew)){
                stream.SetLength(0);
                var block=new byte[1<<20];
                for(var rest=new DriveInfo(volume).AvailableFreeSpace-(96L<<20);rest>0;rest-=block.Length){
                    stream.Write(block,0,(int)Math.Min(rest,block.Length));
                }
            }
            Assert.Contains("空きが足りません",Assert.Throws<IOException>(()=>Migration.Run(root,destination,OldHost(),static _=>{},default)).Message);
            Assert.False(Directory.Exists(destination));
            Assert.False(Directory.Exists(destination+".work"));
            File.Delete(filler);
        }
        foreach(var stage in new[]{"作業用の写しを作る","管理情報を移して照合する","を移して照合する","開き直して確かめる"}){
            var filled=false;
            var error=Record.Exception(()=>Migration.Run(root,destination,OldHost(),text=>{
                if(!filled&&text.Contains(stage,StringComparison.Ordinal)){
                    filled=true;
                    Fill(filler);
                }else{
                }
            },default));
            File.Delete(filler);
            Assert.True(filled,stage);
            Assert.True(error is not null,stage+" でディスクがいっぱいでも成功しました。");
            Assert.Equal(before,Migration.Fingerprint(root));
            // 作りかけが残っても、同じ命令でやり直せる
            Migration.Run(root,destination,OldHost(),static _=>{},default);
            using(var store=new ManagementStore(destination))
            using(var service=new HostService(store)){
                await AssertRowsAsync(service,service.Authenticate(service.Login(new("admin","TestPassword-123")).Token),count);
            }
            Directory.Delete(destination,recursive:true);
        }
    }
    private static void Fill(string path){
        using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,1);
        for(var size=1<<20;size>0;size/=2){
            var block=new byte[size];
            try{
                while(true){
                    stream.Write(block);
                }
            }catch(IOException){
            }
        }
    }
    private const int ManyRows=3000;
    internal const string OldDotnet="SEAMLESS_TEST_OLD_DOTNET_ROOT";
    /// <summary>古い版の .NET で動かす別のプロセス。<see cref="RunOld"/> が呼ぶ。</summary>
    internal static async Task<int> RunOldStepAsync(string step,string root){
        if(step=="create"){
            await CreateAsync(root,ManyRows);
        }else{
            using var store=new ManagementStore(root);
            using var service=new HostService(store,null,startAuditWorker:false);
            await AssertRowsAsync(service,service.Authenticate(service.Login(new("admin","TestPassword-123")).Token),ManyRows);
        }
        return 0;
    }
    private static void RunOld(string step,string root){
        var old=Environment.GetEnvironmentVariable(OldDotnet)!;
        var start=new ProcessStartInfo(Path.Combine(old,"dotnet")){RedirectStandardError=true,RedirectStandardOutput=true,UseShellExecute=false};
        foreach(var argument in new[]{typeof(DatabaseMigration).Assembly.Location,"--migration-old",step,root}){
            start.ArgumentList.Add(argument);
        }
        start.Environment.Remove("DOTNET_ROLL_FORWARD");
        start.Environment["DOTNET_ROOT"]=old;
        start.Environment["DOTNET_HOST_PATH"]=Path.Combine(old,"dotnet");
        using var process=Process.Start(start)!;
        var error=process.StandardError.ReadToEndAsync();
        var output=process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode==0,output+error.Result);
    }
    private static string NewRoot()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
    /// <summary>負の時差で書いた時刻と絵文字の行、登録クエリのある、止めた管理領域。</summary>
    private static async Task CreateAsync(string root,int count=2){
        var definition=NativeWorkflow.Database();
        var source=Assert.Single(definition.Source.Files);
        const string value="public partial int Value{get;}";
        definition=definition with{Source=definition.Source with{Files=[source with{Text=source.Text.Replace(value,value+"public partial string Name{get;}public partial System.DateTimeOffset At{get;}",StringComparison.Ordinal)}]}};
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store,null,startAuditWorker:false);
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        NativeWorkflow.Publish(service,user,definition);
        NativeWorkflow.Publish(service,user,NativeWorkflow.Query("total","return context.GetDatabase<Db>().Rows.Sum(row=>row.Value);"));
        for(var first=1;first<=count;first+=1000){
            await InsertAsync(service,user,1,first,Math.Min(1000,count-first+1));
        }
        // 移す前から、書いた値がそのまま読める
        await AssertRowsAsync(service,user,count);
        await service.DrainAuditOnceAsync();
    }
    private static Task InsertAsync(HostService service,UserAccount user,long version,int id,int count=1)=>service.CommitRowsAsync(user,new("Native",version,Guid.NewGuid(),[..
        Enumerable.Range(id,count).Select(static key=>new TableRowChange("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=key,Value=key*10,Name=Text,At})))]));
    private static async Task AssertRowsAsync(HostService service,UserAccount user,int count=2){
        var rows=new List<TableRowSnapshot>();
        TableRowCursor? cursor=null;
        long? version=null;
        do{
            var page=await service.ReadRowsAsync(user,new("Native","Rows",1000,version){Cursor=cursor});
            version=page.Version;
            rows.AddRange(page.Rows);
            cursor=page.NextCursor;
        }while(cursor is not null);
        Assert.Equal(Enumerable.Range(1,count),rows.Select(static row=>row.Key.GetProperty("id").GetInt32()).Order());
        foreach(var row in rows){
            Assert.Equal(Text,row.Values.GetProperty("name").GetString());
            // 時刻と時差の値は、保存するときに世界標準時にそろえる(今の製品の動き)
            var at=row.Values.GetProperty("at").GetDateTimeOffset();
            Assert.Equal((At,TimeSpan.Zero),(at,at.Offset));
        }
        Assert.Equal(5*count*(count+1),Assert.Single(service.Execute(user,new("total",null,JsonSerializer.SerializeToElement(new{})),default)).Value.GetInt32());
    }
    /// <summary>版をまたぐ指定があれば古い版の .NET で、なければ試験と同じ版で動く旧ホスト。</summary>
    private static string OldHost(){
        var executable=Executable();
        if(Environment.GetEnvironmentVariable(OldDotnet) is not {Length:>0} old||OperatingSystem.IsWindows()){
            return executable;
        }else{
        }
        // 版をまたぐ試験の旧ホストは、古い版の .NET で動かす
        var script=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"old-host-"+Environment.ProcessId+".sh");
        if(!File.Exists(script)){
            File.WriteAllText(script,$"#!/bin/sh\nunset DOTNET_ROLL_FORWARD\nexport DOTNET_ROOT='{old}'\nunset DOTNET_ROOT_X64\nexec '{executable}' \"$@\"\n");
            File.SetUnixFileMode(script,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        }else{
        }
        return script;
    }
    /// <summary>試験と同じ版の実行ファイル。</summary>
    private static string Executable(){
        var name="SeamlessManager";
        if(OperatingSystem.IsWindows()){
            name+=".exe";
        }else{
        }
        var output=new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var repository=output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(repository,"Seamless","SeamlessManager","bin",output.Parent.Name,output.Name,name);
    }
}
internal sealed class OlderDotnetFactAttribute:FactAttribute{
    public OlderDotnetFactAttribute(){
        if(OperatingSystem.IsWindows()||Environment.GetEnvironmentVariable(Management.Tests.DatabaseMigration.OldDotnet) is not {Length:>0}){
            this.Skip="古い版の .NET の置き場所を指定したときだけ動かします。";
        }else{
        }
    }
}
internal sealed class SmallVolumeFactAttribute:FactAttribute{
    internal const string Variable="SEAMLESS_TEST_SMALL_VOLUME";
    public SmallVolumeFactAttribute(){
        if(Environment.GetEnvironmentVariable(Variable) is not {Length:>0}){
            this.Skip="小さい空のボリュームを指定したときだけ動かします。試験がいっぱいにします。";
        }else{
        }
    }
}
