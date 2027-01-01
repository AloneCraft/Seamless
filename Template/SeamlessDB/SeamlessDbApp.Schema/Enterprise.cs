using Seamless.Database;
namespace SeamlessDbApp.Schema{
    internal static partial class DatabaseGenerator;
    public sealed partial class ApplicationDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Schemas.Row Row=>new(this);
        public Schemas.Relational Relational=>new(this);
    }
}
namespace SeamlessDbApp.Schema.Schemas{
    public sealed partial class Row(DatabaseContainer database):DatabaseSchema(database);
    public sealed partial class Relational(DatabaseContainer database):DatabaseSchema(database);
}
namespace SeamlessDbApp.Schema.Tables.Row{
    public partial struct 拠点{
        [Key]public partial int 拠点番号{get;}
        public partial string 名称{get;}
        public partial string 国コード{get;}
    }
    public partial struct 取引先{
        [Key]public partial int 取引先番号{get;}
        public partial string 名称{get;}
        public partial string 所在地{get;}
    }
    public partial struct 商品{
        [Key]public partial int 商品番号{get;}
        public partial string 名称{get;}
        public partial decimal 単価{get;}
    }
    public partial struct 部品構成{
        [Key][ForeignKey<商品>(Name="製品")]public partial int 製品番号{get;}
        [Key][ForeignKey<商品>(Name="部品")]public partial int 部品番号{get;}
        public partial int 所要量{get;}
    }
    public partial struct 在庫{
        [Key][ForeignKey<拠点>]public partial int 拠点番号{get;}
        [Key][ForeignKey<商品>]public partial int 商品番号{get;}
        public partial int 数量{get;}
    }
    public partial struct 製造指図{
        [Key]public partial int 指図番号{get;}
        [ForeignKey<在庫>]public partial int 拠点番号{get;}
        [ForeignKey<在庫>]public partial int 商品番号{get;}
        public partial int 数量{get;}
    }
    public partial struct 受注{
        [Key]public partial int 受注番号{get;}
        [ForeignKey<取引先>]public partial int 取引先番号{get;}
        [ForeignKey<拠点>]public partial int 拠点番号{get;}
        public partial System.DateTime 受注日{get;}
    }
    public partial struct 受注明細{
        [Key][ForeignKey<受注>]public partial int 受注番号{get;}
        [Key]public partial int 行番号{get;}
        [ForeignKey<商品>]public partial int 商品番号{get;}
        public partial int 数量{get;}
        public partial decimal 売価{get;}
    }
    public partial struct 出荷明細{
        [Key]public partial int 出荷番号{get;}
        [Key]public partial int 行番号{get;}
        [ForeignKey<受注明細>]public partial int 受注番号{get;}
        [ForeignKey<受注明細>]public partial int 受注行番号{get;}
        public partial int 数量{get;}
    }
    public partial struct 勘定科目{
        [Key]public partial int 科目番号{get;}
        public partial string 科目名{get;}
    }
    public partial struct 仕訳{
        [Key]public partial int 伝票番号{get;}
        [Key]public partial int 行番号{get;}
        [ForeignKey<勘定科目>]public partial int 科目番号{get;}
        [ForeignKey<取引先>]public partial int 取引先番号{get;}
        public partial decimal 借方{get;}
        public partial decimal 貸方{get;}
    }
    public partial struct 口座{
        [Key]public partial int 口座番号{get;}
        [ForeignKey<取引先>]public partial int 取引先番号{get;}
        public partial string 通貨{get;}
    }
    public partial struct 銘柄{
        [Key]public partial int 銘柄番号{get;}
        public partial string 市場{get;}
        public partial string 銘柄名{get;}
    }
    public partial struct 約定{
        [Key]public partial int 約定番号{get;}
        [ForeignKey<口座>]public partial int 口座番号{get;}
        [ForeignKey<銘柄>]public partial int 銘柄番号{get;}
        public partial int 数量{get;}
        public partial decimal 単価{get;}
        public partial System.DateTime 約定日時{get;}
    }
}
namespace SeamlessDbApp.Schema.Relations.Relational{
    public partial struct 拠点{
        [Key]public partial int 拠点番号{get;}
        public partial string 名称{get;}
        public partial string 国コード{get;}
    }
    public partial struct 取引先{
        [Key]public partial int 取引先番号{get;}
        public partial string 名称{get;}
        public partial string 所在地{get;}
    }
    public partial struct 商品{
        [Key]public partial int 商品番号{get;}
        public partial string 名称{get;}
        public partial decimal 単価{get;}
    }
    public partial struct 部品構成{
        [Key][ForeignKey<商品>(Name="Rel_製品")]public partial int 製品番号{get;}
        [Key][ForeignKey<商品>(Name="Rel_部品")]public partial int 部品番号{get;}
        public partial int 所要量{get;}
    }
    public partial struct 在庫{
        [Key][ForeignKey<拠点>(Name="Rel_在庫_拠点")]public partial int 拠点番号{get;}
        [Key][ForeignKey<商品>(Name="Rel_在庫_商品")]public partial int 商品番号{get;}
        public partial int 数量{get;}
    }
    public partial struct 製造指図{
        [Key]public partial int 指図番号{get;}
        [ForeignKey<在庫>(Name="Rel_製造指図_在庫")]public partial int 拠点番号{get;}
        [ForeignKey<在庫>(Name="Rel_製造指図_在庫")]public partial int 商品番号{get;}
        public partial int 数量{get;}
    }
    public partial struct 受注{
        [Key]public partial int 受注番号{get;}
        [ForeignKey<取引先>(Name="Rel_受注_取引先")]public partial int 取引先番号{get;}
        [ForeignKey<拠点>(Name="Rel_受注_拠点")]public partial int 拠点番号{get;}
        public partial System.DateTime 受注日{get;}
    }
    public partial struct 受注明細{
        [Key][ForeignKey<受注>(Name="Rel_受注明細_受注")]public partial int 受注番号{get;}
        [Key]public partial int 行番号{get;}
        [ForeignKey<商品>(Name="Rel_受注明細_商品")]public partial int 商品番号{get;}
        public partial int 数量{get;}
        public partial decimal 売価{get;}
    }
    public partial struct 出荷明細{
        [Key]public partial int 出荷番号{get;}
        [Key]public partial int 行番号{get;}
        [ForeignKey<受注明細>(Name="Rel_出荷明細_受注明細")]public partial int 受注番号{get;}
        [ForeignKey<受注明細>(Name="Rel_出荷明細_受注明細")]public partial int 受注行番号{get;}
        public partial int 数量{get;}
    }
    public partial struct 勘定科目{
        [Key]public partial int 科目番号{get;}
        public partial string 科目名{get;}
    }
    public partial struct 仕訳{
        [Key]public partial int 伝票番号{get;}
        [Key]public partial int 行番号{get;}
        [ForeignKey<勘定科目>(Name="Rel_仕訳_勘定科目")]public partial int 科目番号{get;}
        [ForeignKey<取引先>(Name="Rel_仕訳_取引先")]public partial int 取引先番号{get;}
        public partial decimal 借方{get;}
        public partial decimal 貸方{get;}
    }
    public partial struct 口座{
        [Key]public partial int 口座番号{get;}
        [ForeignKey<取引先>(Name="Rel_口座_取引先")]public partial int 取引先番号{get;}
        public partial string 通貨{get;}
    }
    public partial struct 銘柄{
        [Key]public partial int 銘柄番号{get;}
        public partial string 市場{get;}
        public partial string 銘柄名{get;}
    }
    public partial struct 約定{
        [Key]public partial int 約定番号{get;}
        [ForeignKey<口座>(Name="Rel_約定_口座")]public partial int 口座番号{get;}
        [ForeignKey<銘柄>(Name="Rel_約定_銘柄")]public partial int 銘柄番号{get;}
        public partial int 数量{get;}
        public partial decimal 単価{get;}
        public partial System.DateTime 約定日時{get;}
    }
}
