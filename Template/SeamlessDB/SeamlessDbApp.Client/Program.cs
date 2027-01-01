#if (sample != "none")
using Seamless.Database.Client;
using SeamlessDbApp.Client;
using SeamlessDbApp.Schema;

var port=args.Length==0?51234:int.Parse(args.Single());
await using var connection=new NativeQueryClient("127.0.0.1",port);
var client=new QueriesClient(connection,typeof(Queries).Module.ModuleVersionId.ToString("N"));
#if (sample == "item")
Console.WriteLine($"商品数: {await client.CountAsync()}");
await foreach(var item in client.FindByPriceAsync(1000m,5000m)){
    Console.WriteLine($"{item.Id}: {item.Price}");
}
#else
var read=0;
await foreach(var row in client.AllRowsAsync()){
    read++;
}
Console.WriteLine($"AllRows: {read} 行");
Console.WriteLine($"CountRows(3): {await client.CountRowsAsync(3)}");
#endif
#else
Console.WriteLine("スキーマに公開操作を定義してください。");
#endif
