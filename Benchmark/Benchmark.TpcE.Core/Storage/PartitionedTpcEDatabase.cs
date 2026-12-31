using Seamless.Collections;
using Seamless.Collections.Partitioned;
using Store=Seamless.Execution.Store;
namespace Benchmark.TpcE.Core;
// 骨組みは gen_db.py で生成し、以後は手で直す。
/// <summary>Partitioned に置いた TPC-E の DB。表は <c>Set&lt;TKey,TRow&gt;</c>(FLinq の直接走査の起点)、索引は辞書。</summary>
public sealed class PartitionedTpcEDatabase:TpcEDatabaseBase{
    public PartitionedTpcEDatabase(Store store,TpcEScale scale):base(store,scale){
        var s=scale;
        this.AccountPermission=this.Table<AccountPermissionKey,AccountPermissionRow>("account_permission",s.Accounts*142/100);
        this.Customer=this.Table<CustomerKey,CustomerRow>("customer",s.Customers);
        this.CustomerAccount=this.Table<CustomerAccountKey,CustomerAccountRow>("customer_account",s.Accounts);
        this.CustomerTaxrate=this.Table<CustomerTaxrateKey,CustomerTaxrateRow>("customer_taxrate",s.Customers*2);
        this.Holding=this.Table<HoldingKey,HoldingRow>("holding",s.Accounts*10);
        this.HoldingHistory=this.Table<HoldingHistoryKey,HoldingHistoryRow>("holding_history",s.TotalTrades*134/100);
        this.HoldingSummary=this.Table<HoldingSummaryKey,HoldingSummaryRow>("holding_summary",s.Accounts*10);
        this.WatchItem=this.Table<WatchItemKey,WatchItemRow>("watch_item",s.Customers*100);
        this.WatchList=this.Table<WatchListKey,WatchListRow>("watch_list",s.Customers);
        this.Broker=this.Table<BrokerKey,BrokerRow>("broker",s.Brokers);
        this.CashTransaction=this.Table<CashTransactionKey,CashTransactionRow>("cash_transaction",s.TotalTrades*92/100);
        this.Charge=this.Table<ChargeKey,ChargeRow>("charge",15);
        this.CommissionRate=this.Table<CommissionRateKey,CommissionRateRow>("commission_rate",240);
        this.Settlement=this.Table<SettlementKey,SettlementRow>("settlement",s.TotalTrades);
        this.Trade=this.Table<TradeKey,TradeRow>("trade",s.TotalTrades);
        this.TradeHistory=this.Table<TradeHistoryKey,TradeHistoryRow>("trade_history",s.TotalTrades*24/10);
        this.TradeRequest=this.Table<TradeRequestKey,TradeRequestRow>("trade_request",4096);
        this.TradeType=this.Table<TradeTypeKey,TradeTypeRow>("trade_type",5);
        this.Company=this.Table<CompanyKey,CompanyRow>("company",s.Companies);
        this.CompanyCompetitor=this.Table<CompanyCompetitorKey,CompanyCompetitorRow>("company_competitor",s.Companies*3);
        this.DailyMarket=this.Table<DailyMarketKey,DailyMarketRow>("daily_market",s.Securities*s.MarketDays);
        this.Exchange=this.Table<ExchangeKey,ExchangeRow>("exchange",4);
        this.Financial=this.Table<FinancialKey,FinancialRow>("financial",s.Companies*20);
        this.Industry=this.Table<IndustryKey,IndustryRow>("industry",102);
        this.LastTrade=this.Table<LastTradeKey,LastTradeRow>("last_trade",s.Securities);
        this.NewsItem=this.Table<NewsItemKey,NewsItemRow>("news_item",s.Companies*2);
        this.NewsXref=this.Table<NewsXrefKey,NewsXrefRow>("news_xref",s.Companies*2);
        this.Sector=this.Table<SectorKey,SectorRow>("sector",12);
        this.Security=this.Table<SecurityKey,SecurityRow>("security",s.Securities);
        this.Address=this.Table<AddressKey,AddressRow>("address",s.Customers+s.Companies+4);
        this.StatusType=this.Table<StatusTypeKey,StatusTypeRow>("status_type",5);
        this.Taxrate=this.Table<TaxrateKey,TaxrateRow>("taxrate",320);
        this.ZipCode=this.Table<ZipCodeKey,ZipCodeRow>("zip_code",14741);
        this.Initialize(
            this.AccountPermission,
            this.Customer,
            this.CustomerAccount,
            this.CustomerTaxrate,
            this.Holding,
            this.HoldingHistory,
            this.HoldingSummary,
            this.WatchItem,
            this.WatchList,
            this.Broker,
            this.CashTransaction,
            this.Charge,
            this.CommissionRate,
            this.Settlement,
            this.Trade,
            this.TradeHistory,
            this.TradeRequest,
            this.TradeType,
            this.Company,
            this.CompanyCompetitor,
            this.DailyMarket,
            this.Exchange,
            this.Financial,
            this.Industry,
            this.LastTrade,
            this.NewsItem,
            this.NewsXref,
            this.Sector,
            this.Security,
            this.Address,
            this.StatusType,
            this.Taxrate,
            this.ZipCode);
    }
    public new PartitionedTable<AccountPermissionKey,AccountPermissionRow> AccountPermission{get;}
    public new PartitionedTable<CustomerKey,CustomerRow> Customer{get;}
    public new PartitionedTable<CustomerAccountKey,CustomerAccountRow> CustomerAccount{get;}
    public new PartitionedTable<CustomerTaxrateKey,CustomerTaxrateRow> CustomerTaxrate{get;}
    public new PartitionedTable<HoldingKey,HoldingRow> Holding{get;}
    public new PartitionedTable<HoldingHistoryKey,HoldingHistoryRow> HoldingHistory{get;}
    public new PartitionedTable<HoldingSummaryKey,HoldingSummaryRow> HoldingSummary{get;}
    public new PartitionedTable<WatchItemKey,WatchItemRow> WatchItem{get;}
    public new PartitionedTable<WatchListKey,WatchListRow> WatchList{get;}
    public new PartitionedTable<BrokerKey,BrokerRow> Broker{get;}
    public new PartitionedTable<CashTransactionKey,CashTransactionRow> CashTransaction{get;}
    public new PartitionedTable<ChargeKey,ChargeRow> Charge{get;}
    public new PartitionedTable<CommissionRateKey,CommissionRateRow> CommissionRate{get;}
    public new PartitionedTable<SettlementKey,SettlementRow> Settlement{get;}
    public new PartitionedTable<TradeKey,TradeRow> Trade{get;}
    public new PartitionedTable<TradeHistoryKey,TradeHistoryRow> TradeHistory{get;}
    public new PartitionedTable<TradeRequestKey,TradeRequestRow> TradeRequest{get;}
    public new PartitionedTable<TradeTypeKey,TradeTypeRow> TradeType{get;}
    public new PartitionedTable<CompanyKey,CompanyRow> Company{get;}
    public new PartitionedTable<CompanyCompetitorKey,CompanyCompetitorRow> CompanyCompetitor{get;}
    public new PartitionedTable<DailyMarketKey,DailyMarketRow> DailyMarket{get;}
    public new PartitionedTable<ExchangeKey,ExchangeRow> Exchange{get;}
    public new PartitionedTable<FinancialKey,FinancialRow> Financial{get;}
    public new PartitionedTable<IndustryKey,IndustryRow> Industry{get;}
    public new PartitionedTable<LastTradeKey,LastTradeRow> LastTrade{get;}
    public new PartitionedTable<NewsItemKey,NewsItemRow> NewsItem{get;}
    public new PartitionedTable<NewsXrefKey,NewsXrefRow> NewsXref{get;}
    public new PartitionedTable<SectorKey,SectorRow> Sector{get;}
    public new PartitionedTable<SecurityKey,SecurityRow> Security{get;}
    public new PartitionedTable<AddressKey,AddressRow> Address{get;}
    public new PartitionedTable<StatusTypeKey,StatusTypeRow> StatusType{get;}
    public new PartitionedTable<TaxrateKey,TaxrateRow> Taxrate{get;}
    public new PartitionedTable<ZipCodeKey,ZipCodeRow> ZipCode{get;}
    private PartitionedTable<TKey,TRow> Table<TKey,TRow>(string name,long expected)
        where TKey:unmanaged
        where TRow:struct,IRecord<TKey>{
        try{
            var data=this.Store.CreatePartitionedSet<TKey,TRow>(name,expected);
            return this.AddTable(new PartitionedTable<TKey,TRow>(data,this.Log,this.NextTableId,name));
        }catch(Exception error){
            throw new InvalidOperationException("Partitioned table "+name+" could not be opened: "+error.Message,error);
        }
    }
    protected override IKeyValueStore<TKey,TValue> CreateKeyValueStore<TKey,TValue>(string name){
        try{
            var data=this.Store.CreatePartitioned<TKey,TValue>(name);
            return new PartitionedKeyValueStore<TKey,TValue>(data,name);
        }catch(Exception error){
            throw new InvalidOperationException("Partitioned store "+name+" could not be opened: "+error.Message,error);
        }
    }
}
