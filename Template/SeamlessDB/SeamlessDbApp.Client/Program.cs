#if (sample != "none")
using Seamless.Database.Client;
using SeamlessDbApp.Client;
using SeamlessDbApp.Schema;

var port=args.Length==0?51234:int.Parse(args.Single());
await using var connection=new NativeQueryClient("127.0.0.1",port);
var client=new QueriesClient(connection,typeof(Queries).Module.ModuleVersionId.ToString("N"));
var read=0;
await foreach(var row in client.AllRowsAsync()){
    read++;
}
Console.WriteLine($"AllRows: {read} 行");
Console.WriteLine($"CountRows(3): {await client.CountRowsAsync(3)}");
#else
Console.WriteLine("スキーマに公開操作を定義してください。");
#endif
