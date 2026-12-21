using Seamless.Database;

#if (!empty)
namespace SeamlessDbApp.Schema.Tables{
    public partial struct Item{
        [Key] public partial int Id{get;}
        public partial decimal Price{get;}
    }
}

#endif
namespace SeamlessDbApp.Schema{
    internal static partial class DatabaseGenerator{
        public const string NativePublicApi="SeamlessDbApp.Schema.Queries";
    }

#if (!empty)
    public sealed partial class ApplicationDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public partial Table<Keys.Item,Tables.Item> Items{get;}
    }
#else
    public static class DatabaseFactory{
        public static ApplicationDatabase Create(Seamless.Management.Server.ManagementService? service=null,string? source=null)=>
            service is null?new(DatabaseContainerOptions.InMemory):service.OpenDevelopmentDatabase<ApplicationDatabase>("SeamlessDbApp",source!);
    }
#endif

    // 直接宣言した public メソッドがクライアントに公開される。
    [Seamless.FLinq.LinqIntercept(true)]
    public sealed class Queries(ApplicationDatabase database){
        internal readonly ApplicationDatabase db=database;
#if (!empty)
        public int Count()=>db.Items.Count();

        public Tables.Item[] FindByPrice(decimal min,decimal max)=>
            db.Items.Where(item=>item.Price>=min&&item.Price<=max).ToArray();

        public void AddItem(int id,decimal price)=>db.Items.Insert(new Tables.Item(new(id),price));

        public void SetPrice(int id,decimal price)=>db.Items.Update(new(id),row=>new Tables.Item(new(row.Id),price));

        public void DeleteItem(int id)=>db.Items.Delete(new(id));
#endif
    }
}
