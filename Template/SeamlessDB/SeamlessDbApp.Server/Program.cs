using System.Reflection;
using Seamless.Database;
using Seamless.Database.Client;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Native;
using SeamlessDbApp.Schema;
using SeamlessDbApp.Server;

var port=args.Length==0?51234:int.Parse(args.Single());
#if (empty)
using var database=DatabaseFactory.Create();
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
