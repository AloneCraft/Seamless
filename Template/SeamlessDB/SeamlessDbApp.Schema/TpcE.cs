using Seamless.Database;
namespace SeamlessDbApp.Schema{
    internal static partial class DatabaseGenerator;
    public sealed partial class ApplicationDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Schemas.TpcE TpcE=>new(this);
    }
}
namespace SeamlessDbApp.Schema.Schemas{
    public sealed partial class TpcE(DatabaseContainer database):DatabaseSchema(database);
}
// 証券会社の取引を模した TPC-E の33表。列名は仕様の接頭辞(C_ や T_ など)を外した名前。
namespace SeamlessDbApp.Schema.Tables.TpcE{
    // 顧客の9表。
    /// <summary>口座で取引できる人と権限。</summary>
    public partial struct AccountPermission{
        [Key][ForeignKey<CustomerAccount>]public partial long AccountId{get;}
        public partial string Acl{get;}
        [Key]public partial string TaxId{get;}
        public partial string LastName{get;}
        public partial string FirstName{get;}
    }
    /// <summary>顧客。Tier は1から3で、大きいほど取引が多い。</summary>
    public partial struct Customer{
        [Key]public partial long Id{get;}
        public partial string TaxId{get;}
        [ForeignKey<StatusType>]public partial string StatusId{get;}
        public partial string LastName{get;}
        public partial string FirstName{get;}
        public partial string? MiddleInitial{get;}
        public partial string? Gender{get;}
        public partial int Tier{get;}
        public partial System.DateTime DateOfBirth{get;}
        [ForeignKey<Address>]public partial long AddressId{get;}
        public partial string? Country1{get;}
        public partial string? Area1{get;}
        public partial string? Local1{get;}
        public partial string? Extension1{get;}
        public partial string? Country2{get;}
        public partial string? Area2{get;}
        public partial string? Local2{get;}
        public partial string? Extension2{get;}
        public partial string? Country3{get;}
        public partial string? Area3{get;}
        public partial string? Local3{get;}
        public partial string? Extension3{get;}
        public partial string? Email1{get;}
        public partial string? Email2{get;}
    }
    /// <summary>顧客の口座。TaxStatus は 0 が非課税、1 が課税で源泉徴収あり、2 が課税で源泉徴収なし。</summary>
    public partial struct CustomerAccount{
        [Key]public partial long Id{get;}
        [ForeignKey<Broker>]public partial long BrokerId{get;}
        [ForeignKey<Customer>]public partial long CustomerId{get;}
        public partial string? Name{get;}
        public partial int TaxStatus{get;}
        public partial decimal Balance{get;}
    }
    /// <summary>顧客にかかる税率。国と地域の2行。</summary>
    public partial struct CustomerTaxrate{
        [Key][ForeignKey<Taxrate>]public partial string TaxrateId{get;}
        [Key][ForeignKey<Customer>]public partial long CustomerId{get;}
    }
    /// <summary>保有。買った取引ごとに1行。</summary>
    public partial struct Holding{
        [Key][ForeignKey<Trade>]public partial long TradeId{get;}
        [ForeignKey<HoldingSummary>]public partial long AccountId{get;}
        [ForeignKey<HoldingSummary>]public partial string Symbol{get;}
        public partial System.DateTime Dts{get;}
        public partial decimal Price{get;}
        public partial int Quantity{get;}
    }
    /// <summary>保有の数量を変えた取引の記録。</summary>
    public partial struct HoldingHistory{
        [Key][ForeignKey<Trade>(Name="FK_HoldingHistory_Trade_HoldingTradeId",Parent="HoldingTrade",Children="HeldHistory")]public partial long HoldingTradeId{get;}
        [Key][ForeignKey<Trade>(Name="FK_HoldingHistory_Trade_TradeId",Parent="Trade",Children="HoldingHistory")]public partial long TradeId{get;}
        public partial int BeforeQuantity{get;}
        public partial int AfterQuantity{get;}
    }
    /// <summary>口座と銘柄ごとの保有数量の合計。</summary>
    public partial struct HoldingSummary{
        [Key][ForeignKey<CustomerAccount>]public partial long AccountId{get;}
        [Key][ForeignKey<Security>]public partial string Symbol{get;}
        public partial int Quantity{get;}
    }
    /// <summary>値動きを見る銘柄の一覧の中身。</summary>
    public partial struct WatchItem{
        [Key][ForeignKey<WatchList>]public partial long WatchListId{get;}
        [Key][ForeignKey<Security>]public partial string Symbol{get;}
    }
    /// <summary>値動きを見る銘柄の一覧。</summary>
    public partial struct WatchList{
        [Key]public partial long Id{get;}
        [ForeignKey<Customer>]public partial long CustomerId{get;}
    }
    // 仲介の9表。
    /// <summary>仲介人。取引数と手数料の合計を持つ。</summary>
    public partial struct Broker{
        [Key]public partial long Id{get;}
        [ForeignKey<StatusType>]public partial string StatusId{get;}
        public partial string Name{get;}
        public partial long NumTrades{get;}
        public partial decimal CommissionTotal{get;}
    }
    /// <summary>現金の動き。</summary>
    public partial struct CashTransaction{
        [Key][ForeignKey<Trade>]public partial long TradeId{get;}
        public partial System.DateTime Dts{get;}
        public partial decimal Amount{get;}
        public partial string? Name{get;}
    }
    /// <summary>取引の種類と顧客の Tier ごとの料金。</summary>
    public partial struct Charge{
        [Key][ForeignKey<TradeType>]public partial string TradeTypeId{get;}
        [Key]public partial int Tier{get;}
        // C# では型と同じ名前のプロパティを書けないので、DB の列名だけを Charge にする。
        [SqlName("Charge")]public partial decimal ChargeAmount{get;}
    }
    /// <summary>手数料率。Rate は百分率で、0.50 は 0.50%。</summary>
    public partial struct CommissionRate{
        [Key]public partial int Tier{get;}
        [Key][ForeignKey<TradeType>]public partial string TradeTypeId{get;}
        [Key][ForeignKey<Exchange>]public partial string ExchangeId{get;}
        [Key]public partial int FromQuantity{get;}
        public partial int ToQuantity{get;}
        public partial decimal Rate{get;}
    }
    /// <summary>決済。</summary>
    public partial struct Settlement{
        [Key][ForeignKey<Trade>]public partial long TradeId{get;}
        public partial string CashType{get;}
        public partial System.DateTime CashDueDate{get;}
        public partial decimal Amount{get;}
    }
    /// <summary>取引。TradePrice は約定するまで NULL。</summary>
    public partial struct Trade{
        [Key]public partial long Id{get;}
        public partial System.DateTime Dts{get;}
        [ForeignKey<StatusType>]public partial string StatusId{get;}
        [ForeignKey<TradeType>]public partial string TypeId{get;}
        public partial bool IsCash{get;}
        [ForeignKey<Security>]public partial string Symbol{get;}
        public partial int Quantity{get;}
        public partial decimal BidPrice{get;}
        [ForeignKey<CustomerAccount>]public partial long AccountId{get;}
        public partial string ExecName{get;}
        public partial decimal? TradePrice{get;}
        public partial decimal Charge{get;}
        public partial decimal Commission{get;}
        public partial decimal Tax{get;}
        public partial bool Lifo{get;}
    }
    /// <summary>取引の状態が変わった記録。</summary>
    public partial struct TradeHistory{
        [Key][ForeignKey<Trade>]public partial long TradeId{get;}
        public partial System.DateTime Dts{get;}
        [Key][ForeignKey<StatusType>]public partial string StatusId{get;}
    }
    /// <summary>値段の条件がそろうのを待つ注文。</summary>
    public partial struct TradeRequest{
        [Key][ForeignKey<Trade>]public partial long TradeId{get;}
        [ForeignKey<TradeType>]public partial string TradeTypeId{get;}
        [ForeignKey<Security>]public partial string Symbol{get;}
        public partial int Quantity{get;}
        public partial decimal BidPrice{get;}
        [ForeignKey<Broker>]public partial long BrokerId{get;}
    }
    /// <summary>取引の種類。</summary>
    public partial struct TradeType{
        [Key]public partial string Id{get;}
        public partial string Name{get;}
        public partial bool IsSell{get;}
        public partial bool IsMarket{get;}
    }
    // 市場の11表。
    /// <summary>会社。</summary>
    public partial struct Company{
        [Key]public partial long Id{get;}
        [ForeignKey<StatusType>]public partial string StatusId{get;}
        public partial string Name{get;}
        [ForeignKey<Industry>]public partial string IndustryId{get;}
        public partial string SpRate{get;}
        public partial string Ceo{get;}
        [ForeignKey<Address>]public partial long AddressId{get;}
        public partial string Description{get;}
        public partial System.DateTime OpenDate{get;}
    }
    /// <summary>競合する会社と、競合している業種。</summary>
    public partial struct CompanyCompetitor{
        [Key][ForeignKey<Company>(Name="FK_CompanyCompetitor_Company_CompanyId",Parent="Company",Children="CompanyCompetitor")]public partial long CompanyId{get;}
        [Key][ForeignKey<Company>(Name="FK_CompanyCompetitor_Company_CompetitorId",Parent="Competitor",Children="CompetitorOf")]public partial long CompetitorId{get;}
        [Key][ForeignKey<Industry>]public partial string IndustryId{get;}
    }
    /// <summary>銘柄の1日ごとの値段と出来高。</summary>
    public partial struct DailyMarket{
        [Key]public partial System.DateTime Date{get;}
        [Key][ForeignKey<Security>]public partial string Symbol{get;}
        public partial decimal Close{get;}
        public partial decimal High{get;}
        public partial decimal Low{get;}
        public partial long Volume{get;}
    }
    /// <summary>取引所。Open と Close は時刻を 930 や 1600 のように表す。</summary>
    public partial struct Exchange{
        [Key]public partial string Id{get;}
        public partial string Name{get;}
        public partial int NumSymbols{get;}
        public partial int Open{get;}
        public partial int Close{get;}
        public partial string? Description{get;}
        [ForeignKey<Address>]public partial long AddressId{get;}
    }
    /// <summary>会社の四半期ごとの決算。</summary>
    public partial struct Financial{
        [Key][ForeignKey<Company>]public partial long CompanyId{get;}
        [Key]public partial int Year{get;}
        [Key]public partial int Quarter{get;}
        public partial System.DateTime QuarterStartDate{get;}
        public partial decimal Revenue{get;}
        public partial decimal NetEarnings{get;}
        public partial decimal BasicEps{get;}
        public partial decimal DilutedEps{get;}
        public partial decimal Margin{get;}
        public partial decimal Inventory{get;}
        public partial decimal Assets{get;}
        public partial decimal Liability{get;}
        public partial long OutBasic{get;}
        public partial long OutDiluted{get;}
    }
    /// <summary>業種。</summary>
    public partial struct Industry{
        [Key]public partial string Id{get;}
        public partial string Name{get;}
        [ForeignKey<Sector>]public partial string SectorId{get;}
    }
    /// <summary>銘柄ごとの最後の約定。</summary>
    public partial struct LastTrade{
        [Key][ForeignKey<Security>]public partial string Symbol{get;}
        public partial System.DateTime Dts{get;}
        public partial decimal Price{get;}
        public partial decimal OpenPrice{get;}
        public partial long Volume{get;}
    }
    /// <summary>ニュース。Item は本文。</summary>
    public partial struct NewsItem{
        [Key]public partial long Id{get;}
        public partial string Headline{get;}
        public partial string Summary{get;}
        public partial byte[] Item{get;}
        public partial System.DateTime Dts{get;}
        public partial string Source{get;}
        public partial string? Author{get;}
    }
    /// <summary>ニュースと会社の対応。</summary>
    public partial struct NewsXref{
        [Key][ForeignKey<NewsItem>]public partial long NewsItemId{get;}
        [Key][ForeignKey<Company>]public partial long CompanyId{get;}
    }
    /// <summary>業種の大分類。</summary>
    public partial struct Sector{
        [Key]public partial string Id{get;}
        public partial string Name{get;}
    }
    /// <summary>銘柄。Yield は百分率。</summary>
    public partial struct Security{
        [Key]public partial string Symbol{get;}
        public partial string Issue{get;}
        [ForeignKey<StatusType>]public partial string StatusId{get;}
        public partial string Name{get;}
        [ForeignKey<Exchange>]public partial string ExchangeId{get;}
        [ForeignKey<Company>]public partial long CompanyId{get;}
        public partial long NumOutstanding{get;}
        public partial System.DateTime StartDate{get;}
        public partial System.DateTime ExchangeDate{get;}
        public partial decimal Pe{get;}
        public partial decimal High52Week{get;}
        public partial System.DateTime High52WeekDate{get;}
        public partial decimal Low52Week{get;}
        public partial System.DateTime Low52WeekDate{get;}
        public partial decimal Dividend{get;}
        public partial decimal Yield{get;}
    }
    // 共通の4表。
    /// <summary>顧客、会社、取引所の住所。</summary>
    public partial struct Address{
        [Key]public partial long Id{get;}
        public partial string? Line1{get;}
        public partial string? Line2{get;}
        // 列名と参照先の表の名前が同じなので、参照先の行を読む名前を分ける。
        [ForeignKey<ZipCode>(Parent="Zip")]public partial string ZipCode{get;}
        public partial string? Country{get;}
    }
    /// <summary>顧客や取引などの状態。</summary>
    public partial struct StatusType{
        [Key]public partial string Id{get;}
        public partial string Name{get;}
    }
    /// <summary>税率。Rate は0から1。</summary>
    public partial struct Taxrate{
        [Key]public partial string Id{get;}
        public partial string Name{get;}
        public partial decimal Rate{get;}
    }
    /// <summary>郵便番号と町。</summary>
    public partial struct ZipCode{
        [Key]public partial string Code{get;}
        public partial string Town{get;}
        public partial string Division{get;}
    }
}
