using System.Reflection;
using Seamless.Database;
using Seamless.Database.Client;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Native;
using SeamlessDbApp.Schema;
using SeamlessDbApp.Server;

var port=args.Length==0?51234:int.Parse(args.Single());
#if (empty)
var project=new DirectoryInfo(AppContext.BaseDirectory);
while(project is not null&&!File.Exists(Path.Combine(project.FullName,"SeamlessDbApp.slnx"))){project=project.Parent;}
var root=Path.Combine(project?.FullName??throw new InvalidOperationException("ソリューションを確認してください。"),".seamless","test");
if(File.Exists(Path.Combine(project.FullName,"SeamlessDbApp.Schema","Imported.assembly"))!=Directory.Exists(root)){
    throw new InvalidOperationException("取込時の Imported.assembly と管理領域 .seamless/test を確認してください。");
}
using var store=Directory.Exists(root)?new Seamless.Management.Server.ManagementStore(root):null;
using var management=store is null?null:new Seamless.Management.Server.ManagementService(store);
using var emptyDatabase=management is null?DatabaseFactory.Create():null;
var database=emptyDatabase??DatabaseFactory.Create(management,File.ReadAllText(Path.Combine(project.FullName,"SeamlessDbApp.Schema","Imported.cs")));
await using var pipe=management is null?null:Seamless.Management.Server.ManagementServer.ForLocalOwner(management);
pipe?.Start();
var endpoint=pipe is null?null:Seamless.Management.Server.LocalManagerConnection.Publish(root,store!.InstanceId,pipe.PipeName!);
try{
#else
using var database=new ApplicationDatabase(DatabaseContainerOptions.InMemory);
#endif
var fingerprint=typeof(Queries).Module.ModuleVersionId.ToString("N");
var registry=new DatabaseRegistry();
registry.Register(DatabaseGenerator.ClientDatabase,new InProcessDatabaseAdapter(database),schemaFingerprint:fingerprint);
var module=new QueriesModule();
var version=typeof(INativeQueryModule).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
var manifest=new NativeModuleManifest(module.ModuleId,"","","",version,module.Describe(fingerprint));
using var server=new NativeQueryServer(registry,port);
server.Register(manifest,module,version);
server.Start();
Console.WriteLine($"SeamlessDB listening on {server.ListenAddress}:{server.Port}");
var stopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stopped.TrySetResult();};
await stopped.Task;
await server.StopAsync();
#if (empty)
}finally{endpoint?.Remove(root);}
#endif
return;
