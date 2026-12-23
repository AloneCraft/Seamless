using System.Reflection;
using Seamless.Database;
using Seamless.Database.Client;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Native;
using SeamlessDbApp.Schema;
using SeamlessDbApp.Server;

await using var application=await DatabaseFactory.OpenAsync();
// 運用用と開発用を同時に動かせるように、待ち受ける番号を分ける。
var port=51234;
if(application.IsDevelopment){port=51235;}
if(args.Length>0){port=int.Parse(args.Single());}
var database=application.Database;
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
await application.WaitForShutdownAsync();
await server.StopAsync();
