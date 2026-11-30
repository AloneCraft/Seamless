using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MemoryPack;
using Seamless.Database;
using Seamless.Database.Client;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Native;
using Seamless.Application.Schema;
using Seamless.Application.ServerSchema.TableRules;

namespace Seamless.Application.ServerSchema;

public static class TemplateEntryPoint{
    public static async Task<int> RunAsync(string[] args){
        if(args.Length==2&&args[0]=="--export-native"){
            var path=NativePrebuiltPackage.Publish(args[1],new ApplicationQueriesModule(),[NativeDatabaseAssembly.From<ApplicationDatabase>("application")]);
            Console.WriteLine("Native artifact: "+path);return 0;
        }
        if(args.Any(arg=>arg is not "--self-test")){
            Console.Error.WriteLine("使用方法: Server [--self-test] または Server --export-native <出力フォルダー>。このテンプレートはローカルのメモリDBを起動します。");
            return 2;
        }
        var options=DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=65536,MemorySize=65536};
        using var database=new ApplicationDatabase(options);
        var registry=new DatabaseRegistry();
        var fingerprint=NativeDatabaseAssembly.From<ApplicationDatabase>("application").SchemaFingerprint;
        registry.Register("application",new InProcessDatabaseAdapter(database),schemaFingerprint:fingerprint);
        var exported=NativePrebuiltPackage.Read(Path.Combine(AppContext.BaseDirectory,"native","native-build.json"));
        using var published=new LoadedNativeQueryModule(exported,new Dictionary<string,Assembly>{{"application",typeof(ApplicationDatabase).Assembly}});
        var version=typeof(INativeQueryModule).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        using var server=new NativeQueryServer(registry,0);
        server.Register(exported.Manifest,published.Module,version);
        server.Start();
        try{
            if(args.Contains("--self-test")){
                if(published.Module.GetType().FullName!=typeof(ApplicationQueriesModule).FullName
                    ||exported.Manifest.Queries.Any(query=>query.SchemaFingerprint!=fingerprint)){
                    throw new InvalidOperationException("ビルド時のNativeメタデータと実行中のDBが一致しません。");
                }
                var row=new Schema.Tables.Item(new(7),2,3);
                try{
                    database.Items.Insert(new Schema.Tables.Item(new(8),2,0));
                    throw new InvalidOperationException("Items の CHECK 制約が呼ばれませんでした。");
                }catch(TableCheckException error)when(error.TableName=="ApplicationDatabase.Items"&&error.ConstraintName=="ValidState"){
                    if(database.Items.ContainsKey(new(8))){throw new InvalidOperationException("CHECK に違反した行が追加されました。");}
                }
                database.Items.Insert(row);
                database.Items.Insert(new(80),2);
                if(database.Items[new(80)].State!=3||database.Registrations[new(80)].State!=3){
                    throw new InvalidOperationException("省略列の補完結果が挿入後トリガーに渡りませんでした。");
                }
                try{
                    database.Items.Insert(new(81),2,(byte)0);
                    throw new InvalidOperationException("明示した 0 が CHECK に渡りませんでした。");
                }catch(TableCheckException error)when(error.ConstraintName=="ValidState"){
                    if(database.Items.ContainsKey(new(81))||database.Registrations.ContainsKey(new(81))){throw;}
                }
                using(var batch=database.BeginTransaction()){
                    batch.Registrations.Insert(new(new(85),2,"existing",4));
                    try{
                        batch.Items.InsertRange([new(new(82),2,3),new(new(83),2,0)]);
                        throw new InvalidOperationException("一括追加が CHECK を迂回しました。");
                    }catch(TableCheckException error)when(error.ConstraintName=="ValidState"){
                        if(batch.Items.ContainsKey(new(82))||batch.Registrations.ContainsKey(new(82))){throw;}
                    }
                    try{
                        batch.Items.InsertRange([new(new(84),2,3),new(new(85),2,4)]);
                        throw new InvalidOperationException("一括追加が挿入後トリガーを迂回しました。");
                    }catch(PrimaryKeyViolationException){
                        if(batch.Items.ContainsKey(new(84))||batch.Items.ContainsKey(new(85))||batch.Registrations.ContainsKey(new(84))
                            ||!batch.Registrations.ContainsKey(new(85))){throw;}
                    }
                    batch.Commit();
                }
                database.Items.Delete(new(80));
                using(var transaction=database.BeginTransaction()){
                    try{
                        transaction.Items.Update(new(7),static _=>new Schema.Tables.Item(new(7),2,0));
                        throw new InvalidOperationException("更新時の CHECK 制約が呼ばれませんでした。");
                    }catch(TableCheckException error)when(error.TableName=="ApplicationDatabase.Items"&&error.ConstraintName=="ValidState"){
                        if(transaction.Items[new(7)].State!=3){throw new InvalidOperationException("CHECK に違反した更新が残りました。");}
                    }
                    transaction.Commit();
                }
                var restored=MemoryPackSerializer.Deserialize<Schema.Tables.Item>(MemoryPackSerializer.Serialize(row));
                if(restored.Id!=7||restored.Kind!=2||restored.State!=3){throw new InvalidOperationException("生成プロパティの値が一致しません。");}
                // キー(long)と、キー以外の参照を含まない列の入れ物 S(byte,byte)で16バイト。
                if(Unsafe.SizeOf<Schema.Tables.Item>()!=16){throw new InvalidOperationException("byte,long,byteの配置が16バイトになっていません。");}
                if(!Fields(typeof(Schema.Tables.Item),"S").SequenceEqual(new[]{"Kind","State"})){throw new InvalidOperationException("Sのフィールド順が一致しません。");}
                // キー以外の列を、参照を含まない入れ物 S(大きい順)と、参照・参照を含む値型の入れ物 C に分ける。
                if(!Fields(typeof(Schema.Tables.MixedValue),"S").SequenceEqual(new[]{"Optional","Kind"})||!Fields(typeof(Schema.Tables.MixedValue),"C").SequenceEqual(new[]{"Text","Name"})){throw new InvalidOperationException("値・参照を含む値型・参照の分類が一致しません。");}
                var context=AssemblyLoadContext.GetLoadContext(typeof(TemplateEntryPoint).Assembly)!;
                var clientAssembly=context.LoadFromAssemblyName(new("Seamless.Application.ClientSchema"));
                var smoke=clientAssembly.GetType("Seamless.Application.ClientSchema.ClientSmoke",throwOnError:true)!.GetMethod("RunAsync")!;
                await(Task)smoke.Invoke(null,[server.Port,fingerprint])!;
                if(database.Registrations[new(8)].State!=2||database.Registrations[new(13)].State!=2
                    ||new long[]{9,10,11,12}.Any(id=>database.Registrations.ContainsKey(new(id)))){
                    throw new InvalidOperationException("RPC の確定・取り消しが挿入後トリガーの書き込みに反映されませんでした。");
                }
                Console.WriteLine("PASS: separated S/C storage, MemoryPack, exported native package RPC, generated aggregation, transactions and rollback");
                return 0;
            }
            Console.WriteLine($"Seamless template: localhost:{server.Port} / application / 空のメモリDB。Ctrl+Cで停止します。");
            var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ConsoleCancelEventHandler cancel=(_,eventArgs)=>{eventArgs.Cancel=true;completion.TrySetResult();};
            Console.CancelKeyPress+=cancel;
            try{await completion.Task;}finally{Console.CancelKeyPress-=cancel;}
            return 0;
        }finally{await server.StopAsync();}
    }

    private static string[] Fields(Type record,string group)=>
        (record.GetNestedType(group,BindingFlags.NonPublic)??throw new InvalidOperationException("生成された"+group+"がありません。"))
            .GetFields(BindingFlags.Public|BindingFlags.Instance).OrderBy(field=>field.MetadataToken).Select(field=>field.Name).ToArray();

}
