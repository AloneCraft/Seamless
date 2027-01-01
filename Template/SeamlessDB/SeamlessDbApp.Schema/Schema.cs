using Seamless.Database;
#if (sample == "item")
namespace SeamlessDbApp.Schema.Tables{
    public partial struct Item{
        [Key]public partial int Id{get;}
        public partial decimal Price{get;}
    }
}
#endif
namespace SeamlessDbApp.Schema{
    internal static partial class DatabaseGenerator{
        public const string NativePublicApi="SeamlessDbApp.Schema.Queries";
    }
#if (sample == "item")
    public sealed partial class ApplicationDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public partial Table<Keys.Item,Tables.Item>Item{get;}
    }
#endif
    /// <summary>Server が使う DB を開く。開発中は保存済みの行を今の定義へ移してから開く。</summary>
    public static class DatabaseFactory{
#if (sample == "edgecase" || sample == "enterprise")
        public static async Task<Seamless.Management.Server.ApplicationServer<ApplicationDatabase>> OpenAsync(){
            var application=await Seamless.Management.Server.ApplicationServer<ApplicationDatabase>.OpenAsync();
            // 開発用の DB を初めて開いたときだけ、seed 42 で各表6行を入れる。入れた印は DB の置き場に残す。
            var seeded=Path.Combine(application.StoreDirectory,"sample-seeded");
            if(application.IsDevelopment&&!File.Exists(seeded)){
                SampleData.Prepare(application.Database,false,6,42)();
                SampleData.Prepare(application.Database,true,6,42)();
                File.WriteAllText(seeded,"");
            }
            return application;
        }
#else
        public static Task<Seamless.Management.Server.ApplicationServer<ApplicationDatabase>> OpenAsync()=>
            Seamless.Management.Server.ApplicationServer<ApplicationDatabase>.OpenAsync();
#endif
    }
    // 直接宣言した public メソッドがクライアントに公開される。
    [Seamless.FLinq.LinqIntercept(true)]
    public sealed class Queries(ApplicationDatabase database){
        internal readonly ApplicationDatabase db=database;
#if (sample == "item")
        public int Count()=>db.Item.Count();
        public Tables.Item[] FindByPrice(decimal min,decimal max)=>
            db.Item.Where(item=>item.Price>=min&&item.Price<=max).ToArray();
        public void AddItem(int id,decimal price)=>db.Item.Insert(new Tables.Item(new(id),price));
        public void SetPrice(int id,decimal price)=>db.Item.Update(new(id),row=>new Tables.Item(new(row.Id),price));
        public void DeleteItem(int id)=>db.Item.Delete(new(id));
#endif
#if (sample == "edgecase")
        public Tables.Row.Parent0[] AllRows()=>db.Row.Parent0.ToArray();
        public Relations.Relational.Parent0[] AllRelations()=>db.Relational.Parent0.ToArray();
        public Tables.Row.Parent0[] FindRows(int minimum)=>db.Row.Parent0.Where(row=>row.Id0>=minimum).ToArray();
        public Relations.Relational.Parent0[] FindRelations(int minimum)=>db.Relational.Parent0.Where(row=>row.Id0>=minimum).ToArray();
        public int CountRows(int minimum)=>db.Row.Parent0.Count(row=>row.Id0>=minimum);
#endif
#if (sample == "enterprise")
        public Tables.Row.拠点[] AllRows()=>db.Row.拠点.ToArray();
        public Relations.Relational.拠点[] AllRelations()=>db.Relational.拠点.ToArray();
        public Tables.Row.拠点[] FindRows(int minimum)=>db.Row.拠点.Where(row=>row.拠点番号>=minimum).ToArray();
        public Relations.Relational.拠点[] FindRelations(int minimum)=>db.Relational.拠点.Where(row=>row.拠点番号>=minimum).ToArray();
        public int CountRows(int minimum)=>db.Row.拠点.Count(row=>row.拠点番号>=minimum);
#endif
    }
}
