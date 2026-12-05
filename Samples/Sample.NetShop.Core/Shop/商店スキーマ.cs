namespace Sample.NetShop.Core.Shop.Tables{
    // 表の行。[Key] を付けた列がキーになり、キーの型(Keys.<表>)とコンストラクター・MemoryPack の読み書きは
    // Seamless.Database.Generator が補完する(Shop 名前空間の DatabaseGenerator が目印)。
    // 表どうしの関係(外部キー)は、子の列に [ForeignKey<親の行型>] を付ける。親の主キーを指す。
    // 取引の Commit 時に最終状態で検査し、親の行が無ければ ForeignKeyViolationException で全部取り消す。
    // そのため、同じ取引の中なら明細を先に書いて注文を後に書いてもよい。
    // 制約名は省くと自動で付く(FK_子_親_列)。ここでは画面と試験で使う名前を Name で付ける。
    public partial struct 商品{
        [Seamless.Database.Key] public partial int 商品ID{get;}
        public partial string 名前{get;}
        public partial int 単価{get;}
        public partial int 在庫数{get;}
    }
    public partial struct 顧客{
        [Seamless.Database.Key] public partial int 顧客ID{get;}
        public partial string 名前{get;}
        public partial string 地域{get;}
    }
    public partial struct 注文{
        [Seamless.Database.Key] public partial long 注文ID{get;}
        [Seamless.Database.ForeignKey<顧客>(Name="注文の顧客")] public partial int 顧客ID{get;}
        public partial DateTime 注文日時{get;}
        public partial long 合計金額{get;}
    }
    public partial struct 注文明細{
        [Seamless.Database.Key,Seamless.Database.ForeignKey<注文>(Name="明細の注文")] public partial long 注文ID{get;}
        [Seamless.Database.Key] public partial int 行番号{get;}
        [Seamless.Database.ForeignKey<商品>(Name="明細の商品")] public partial int 商品ID{get;}
        public partial int 数量{get;}
        public partial long 小計{get;}
    }
}
