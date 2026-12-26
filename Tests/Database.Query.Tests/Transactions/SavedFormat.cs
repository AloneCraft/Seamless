using System.Text.Json.Nodes;
using Seamless.Database;
using Seamless.TestKit;
using Seamless.Transactions;
namespace Seamless.Database.Transactions.Tests;
/// <summary>違う版で保存した DB は、取引の記録を含むどのファイルも変えずに止まる。</summary>
public sealed class SavedFormat{
    public enum Storage{Shared,Prepared,Versioned}
    [Theory,InlineData(Storage.Shared),InlineData(Storage.Prepared),InlineData(Storage.Versioned),Trait("Category","Integration")]public void CheckSavedStores(Storage storage){
        var path=Path.Combine(TestPath.Root,"saved-format-"+Guid.NewGuid().ToString("N"));
        var options=Options(path,storage);
        try{
            using(var database=new DirectSetDatabase(options)){
                database.Tags.Add("kept");
                database.Logs.Add(new(7,"seven"));
                using var update=database.BeginTransaction();
                update.Accounts.Insert(new(1,100));
                update.Commit();
            }
            //同じ版なら開く
            using(var database=new DirectSetDatabase(options)){
                Check(database);
            }
            //片付けの対象になるファイルが残っていても、止まるときは触らない
            Directory.CreateDirectory(Path.Combine(path,".temporary","left"));
            File.WriteAllText(Path.Combine(path,".temporary","left","rows.tmp"),"left");
            var stores=Directory.GetFiles(path,"store.json",SearchOption.AllDirectories);
            Assert.Equal(2,stores.Length);
            foreach(var store in stores){
                var original=File.ReadAllText(store);
                //違う大きい版
                Edit(store,static saved=>saved["Dotnet"]=Environment.Version.Major-1);
                Assert.Contains($".NET {Environment.Version.Major-1} で保存",RefuseUnchanged(path,options));
                File.WriteAllText(store,original);
                //ライブラリの版が違い、見本のバイトも違う
                Edit(store,static saved=>{
                    saved["Libraries"]!["MemoryPack"]=new JsonArray("1.21.0");
                    foreach(var row in saved["Rows"]!.AsObject()){
                        var sample=row.Value!["Key"]!["Samples"]![1]!;
                        sample["Bytes"]="00"+(string)sample["Bytes"]!;
                    }
                });
                var message=RefuseUnchanged(path,options);
                Assert.Contains("見本の値 1",message);
                Assert.Contains("MemoryPack 1.21.0",message);
                File.WriteAllText(store,original);
                //ライブラリの版だけが違い、見本は同じ
                Edit(store,static saved=>saved["Libraries"]!["MemoryPack"]=new JsonArray("1.21.0"));
            }
            using(var database=new DirectSetDatabase(options)){
                Check(database);
            }
        }finally{
            Directory.Delete(path,true);
        }
    }
    private static DatabaseContainerOptions Options(string path,Storage storage){
        var options=DatabaseContainerOptions.OnStorage(path) with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,PreparedTransactionWal=storage==Storage.Prepared};
        if(storage==Storage.Versioned){
            options=options with{TransactionHistory=new(){
                MaxRetainedMemoryBytes=16<<20,MaxRetainedStorageBytes=64<<20,MaxMetadataBytes=16<<20,
                MaintenanceReserveMemoryBytes=1<<20,MaintenanceReserveStorageBytes=1<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(10)
            }};
        }else{
        }
        return options;
    }
    private static void Check(DirectSetDatabase database){
        Assert.True(database.Tags.Contains("kept"));
        Assert.True(database.Logs.TryGetValue(7,out var row));
        Assert.Equal("seven",row.Text);
        using var reader=database.BeginRead();
        Assert.Equal(100,reader.Accounts[1].Balance);
    }
    private static void Edit(string store,Action<JsonNode> change){
        var root=JsonNode.Parse(File.ReadAllText(store))!;
        change(root["Saved"]!);
        File.WriteAllText(store,root.ToJsonString());
    }
    private static string RefuseUnchanged(string path,DatabaseContainerOptions options){
        var before=FolderContents.Read(path);
        var error=Assert.Throws<InvalidDataException>(()=>new DirectSetDatabase(options));
        Assert.Equal(before,FolderContents.Read(path));
        return error.Message;
    }
}
