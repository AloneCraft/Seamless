using Seamless.Database;
namespace RELサンプル{
    internal static partial class DatabaseGenerator;
    public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options),IDatabasePublishEvent{
        public void Published(DatabasePublishContext context){
            if(!context.IsFirstPublication){return;}
            this.商品=[new(new(1),"りんご",100,5),new(new(2),"みかん",80,0),new(new(3),"ぶどう",300,2)];
            this.顧客=[new(new(1),"佐藤","東京"),new(new(2),"鈴木","大阪"),new(new(3),"田中","東京")];
            this.注文=[new(new(10),1),new(new(11),1),new(new(12),2)];
            this.注文明細=[new(new(10,1),1,2,200),new(new(10,2),2,1,80),new(new(10,3),3,1,300),new(new(11,1),1,1,100),new(new(12,1),1,3,300)];
            this.部品構成=[new(new("車","車体")),new(new("車","エンジン")),new(new("エンジン","ピストン")),new(new("ピストン","リング"))];
        }
    }
    namespace Relations{
        public partial struct 商品{
            [Key] public partial int 商品ID{get;}
            public partial string 名前{get;}
            public partial int 単価{get;}
            public partial int 在庫数{get;}
        }
        public partial struct 顧客{
            [Key] public partial int 顧客ID{get;}
            public partial string 名前{get;}
            public partial string 地域{get;}
        }
        public partial struct 注文{
            [Key] public partial int 注文ID{get;}
            public partial int 顧客ID{get;}
        }
        public partial struct 注文明細{
            [Key] public partial int 注文ID{get;}
            [Key] public partial int 行番号{get;}
            public partial int 商品ID{get;}
            public partial int 数量{get;}
            public partial long 小計{get;}
        }
        public partial struct 部品構成{
            public partial string 親部品{get;}
            public partial string 子部品{get;}
        }
    }
}
