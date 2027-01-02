using System;
using System.Collections.Generic;
using Seamless.Database;
using Seamless.Database.SqlServer.Types;
namespace SeamlessDbApp.Schema;
using Tables.dbo;
/// <summary>小さな作り物のデータ。同じ seed なら毎回同じ行を作り、外部キーはすべて実在の行を指す。</summary>
internal static class SampleData{
    private const int Customers=6;
    private const int Companies=6;
    // 顧客1人に口座を2つ作る。
    private const int Accounts=12;
    private const int Days=5;
    private static readonly string[] exchanges=["NYSE","NASDAQ","AMEX","PCX"];
    // 取引の種類。並びは tradeTypes の行と同じ。
    private const int MarketBuy=0,MarketSell=1,LimitBuy=2,LimitSell=3,StopLoss=4;
    private static readonly TRADE_TYPE[] tradeTypes=[
        new(new("TMB"),"Market-Buy",Bit.Zero,Bit.One),
        new(new("TMS"),"Market-Sell",Bit.One,Bit.One),
        new(new("TLB"),"Limit-Buy",Bit.Zero,Bit.Zero),
        new(new("TLS"),"Limit-Sell",Bit.One,Bit.Zero),
        new(new("TSL"),"Stop-Loss",Bit.One,Bit.Zero)
    ];
    private static readonly (int From,int To)[] bands=[(0,199),(200,399),(400,799),(800,999999)];
    private static bool IsSell(int type)=>tradeTypes[type].TT_IS_SELL==Bit.One;
    private static bool IsMarket(int type)=>tradeTypes[type].TT_IS_MRKT==Bit.One;
    private static decimal ChargeOf(int type,int tier)=>12.5m-2.5m*tier+0.5m*type;
    private static decimal RateOf(int type,int tier,int exchange,int band)=>0.60m-0.10m*tier-0.05m*band+0.01m*exchange+0.01m*type;
    private static decimal Round(decimal value)=>decimal.Round(value,2,MidpointRounding.AwayFromZero);
    public static Func<int> Prepare(ApplicationDatabase db,int seed){
        var random=new Random(seed);
        decimal Money(int low,int high)=>random.Next(low,high)/100m;
        string Digits(int low,int high)=>random.Next(low,high).ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[] firstNames=["Aiko","Lena","Minjun","Wei","Omar","Ana"];
        string[] lastNames=["Sato","Müller","Kim","Chen","Haddad","Silva"];
        string[] towns=["東京","München","서울","台北","القاهرة","São Paulo"];
        // 月曜から金曜までの5営業日。取引は 9:30 から 16:00 の間に起きる。
        var firstDay=new DateOnly(2005,1,3);
        var monday=firstDay.ToDateTime(TimeOnly.MinValue);
        STATUS_TYPE[] statusTypes=[
            new(new("ACTV"),"Active"),
            new(new("CMPT"),"Completed"),
            new(new("CNCL"),"Canceled"),
            new(new("PNDG"),"Pending"),
            new(new("SBMT"),"Submitted")
        ];
        string[] sectorNames=["Basic Materials","Capital Goods","Conglomerates","Consumer Cyclical","Consumer Staples","Energy",
            "Financial","Healthcare","Services","Technology","Transportation","Utilities"];
        var sectors=new List<SECTOR>();
        var industries=new List<INDUSTRY>();
        for(var index=0;index<sectorNames.Length;index++){
            var letter=(char)('A'+index);
            sectors.Add(new(new("S"+letter),sectorNames[index]));
            industries.Add(new(new("A"+letter),sectorNames[index]+" Products","S"+letter));
        }
        decimal[] nationalRates=[0.10m,0.15m,0.25m,0.28m,0.33m];
        decimal[] divisionRates=[0.02m,0.04m,0.06m];
        var taxrates=new List<TAXRATE>();
        for(var index=0;index<nationalRates.Length;index++){
            taxrates.Add(new(new("US"+(index+1)),"US Federal Income Tax Bracket "+(index+1),new(nationalRates[index])));
        }
        for(var index=0;index<divisionRates.Length;index++){
            taxrates.Add(new(new("AA"+(index+1)),"Division AA"+(index+1)+" Sales Tax Rate",new(divisionRates[index])));
        }
        var zipCodes=new List<ZIP_CODE>();
        for(var index=0;index<towns.Length;index++){
            zipCodes.Add(new(new((10000+index).ToString(System.Globalization.CultureInfo.InvariantCulture)),towns[index],"Division "+(index+1)));
        }
        // 住所の番号は、顧客、会社、取引所の順。
        var addresses=new List<ADDRESS>();
        for(var id=1;id<=Customers+Companies+exchanges.Length;id++){
            string? line2=null;
            if(id%2==0){
                line2="Apt. "+Digits(1,100);
            }
            addresses.Add(new(new(id),Digits(1,10000)+" Main Street",line2,zipCodes[id%zipCodes.Count].ZC_CODE,"USA"));
        }
        var charges=new List<CHARGE>();
        var commissionRates=new List<COMMISSION_RATE>();
        for(var tier=1;tier<=3;tier++){
            for(var type=0;type<tradeTypes.Length;type++){
                charges.Add(new(new(tradeTypes[type].TT_ID,new(tier)),new(ChargeOf(type,tier))));
                for(var exchange=0;exchange<exchanges.Length;exchange++){
                    for(var band=0;band<bands.Length;band++){
                        commissionRates.Add(new(new(new(tier),tradeTypes[type].TT_ID,exchanges[exchange],bands[band].From),bands[band].To,new(RateOf(type,tier,exchange,band))));
                    }
                }
            }
        }
        // 会社ごとに、競合2社、決算4期、ニュース1件、普通株1銘柄。
        string[] companyNames=["Aoba Steel","Brandt Motors","Cheongsong Foods","Dadu Energy","Emerald Bank","Floresta Health"];
        string[] ratings=["AAA","AA","A","BBB","BB","B"];
        var companies=new List<COMPANY>();
        var competitors=new List<COMPANY_COMPETITOR>();
        var financials=new List<FINANCIAL>();
        var newsItems=new List<NEWS_ITEM>();
        var newsXrefs=new List<NEWS_XREF>();
        var securities=new List<SECURITY>();
        var dailyMarkets=new List<DAILY_MARKET>();
        var lastTrades=new List<LAST_TRADE>();
        // 銘柄ごと、営業日ごとの終値。
        var closes=new decimal[Companies,Days];
        var symbolCounts=new int[exchanges.Length];
        for(var index=0;index<Companies;index++){
            var id=index+1;
            var name=companyNames[index];
            var ceo=firstNames[random.Next(firstNames.Length)]+" "+lastNames[random.Next(lastNames.Length)];
            companies.Add(new(new(id),"ACTV",name,industries[index].IN_ID,ratings[index],ceo,Customers+id,name+" は見本のための架空の会社です。",new DateOnly(1950,1,1).AddDays(random.Next(15000))));
            for(var step=1;step<=2;step++){
                var other=(index+step)%Companies;
                competitors.Add(new(new(id,other+1,industries[other].IN_ID)));
            }
            for(var quarter=1;quarter<=4;quarter++){
                var revenue=Money(100_000_000,2_000_000_000);
                var earnings=Round(revenue*random.Next(-10,31)/100m);
                long basic=random.Next(1_000_000,10_000_000);
                var diluted=basic+random.Next(100_000);
                financials.Add(new(new(id,new(2004),new(quarter)),new DateOnly(2004,quarter*3-2,1),new(revenue),new(earnings),new(Round(earnings/basic)),new(Round(earnings/diluted)),new(Round(earnings/revenue)),
                    new(Money(1_000_000,100_000_000)),new(Money(1_000_000_000,2_000_000_000)),new(Money(100_000_000,1_000_000_000)),basic,diluted));
            }
            string? author=null;
            if(index%3!=0){
                author=firstNames[index]+" "+lastNames[index];
            }
            newsItems.Add(new(new(id),name+" の四半期決算",name+" が決算を発表しました。",System.Text.Encoding.UTF8.GetBytes("見本のための架空の記事です。"),monday.AddDays(index%Days).AddHours(8),"見本ニュース",author));
            newsXrefs.Add(new(new(id,id)));
            var symbol=new string((char)('A'+index),4);
            var exchange=index%exchanges.Length;
            symbolCounts[exchange]++;
            var price=random.Next(2000,3000);
            var high=0m;
            var low=decimal.MaxValue;
            var highDate=firstDay;
            var lowDate=firstDay;
            long volume=0;
            for(var day=0;day<Days;day++){
                price+=random.Next(-50,51);
                closes[index,day]=price/100m;
                var dayHigh=(price+random.Next(100))/100m;
                var dayLow=(price-random.Next(100))/100m;
                volume=random.Next(1_000,1_000_000);
                dailyMarkets.Add(new(new(firstDay.AddDays(day),symbol),new(price/100m),new(dayHigh),new(dayLow),volume));
                if(dayHigh>high){
                    high=dayHigh;
                    highDate=firstDay.AddDays(day);
                }
                if(dayLow<low){
                    low=dayLow;
                    lowDate=firstDay.AddDays(day);
                }
            }
            var start=new DateOnly(1980,1,1).AddDays(random.Next(5000));
            var dividend=Money(0,200);
            securities.Add(new(new(symbol),"COMMON","ACTV",name+" COMMON",exchanges[exchange],id,random.Next(4_000_000,100_000_000),start,start.AddDays(random.Next(1000)),
                new(Money(500,4000)),new(high),highDate,new(low),lowDate,new(dividend),new(Round(dividend/(price/100m)*100m))));
            lastTrades.Add(new(new(symbol),monday.AddDays(Days-1).AddHours(16),new(price/100m),new(closes[index,Days-2]),volume));
        }
        string[] exchangeNames=["New York Stock Exchange","NASDAQ Stock Market","American Stock Exchange","Pacific Exchange"];
        int[] opens=[930,930,930,630];
        int[] closings=[1600,1600,1600,1300];
        var exchangeRows=new List<EXCHANGE>();
        for(var index=0;index<exchanges.Length;index++){
            exchangeRows.Add(new(new(exchanges[index]),exchangeNames[index],new(symbolCounts[index]),new(opens[index]),new(closings[index]),null,Customers+Companies+index+1));
        }
        var customers=new List<CUSTOMER>();
        var customerTaxrates=new List<CUSTOMER_TAXRATE>();
        var watchLists=new List<WATCH_LIST>();
        var watchItems=new List<WATCH_ITEM>();
        for(var index=0;index<Customers;index++){
            var id=index+1;
            string? middle=null;
            string? extension=null;
            string? country2=null;
            string? area2=null;
            string? local2=null;
            string? email2=null;
            if(index%2==0){
                middle=((char)('A'+random.Next(26))).ToString();
                email2="customer"+id+"@example.org";
            }else{
                extension=Digits(1,10000);
                country2="1";
                area2=Digits(200,1000);
                local2=Digits(1_000_000,10_000_000);
            }
            string[] genders=["F","M"];
            customers.Add(new(new(id),TaxIdOf(id),"ACTV",lastNames[index],firstNames[index],middle,genders[index%2],new(index%3+1),new DateOnly(1940,1,1).AddDays(random.Next(20000)),id,
                "1",Digits(200,1000),Digits(1_000_000,10_000_000),extension,country2,area2,local2,null,null,null,null,null,"customer"+id+"@example.com",email2));
            customerTaxrates.Add(new(new(taxrates[index%nationalRates.Length].TX_ID,id)));
            customerTaxrates.Add(new(new(taxrates[nationalRates.Length+index%divisionRates.Length].TX_ID,id)));
            watchLists.Add(new(new(id),id));
            for(var step=0;step<3;step++){
                watchItems.Add(new(new(id,securities[(index+step)%Companies].S_SYMB)));
            }
        }
        // 取引。まず全口座が買い、そのうち4口座が半分、2口座が全部を売り、残りの6口座は条件待ちの注文を出す。
        var trades=new List<TRADE>();
        var tradeHistories=new List<TRADE_HISTORY>();
        var tradeRequests=new List<TRADE_REQUEST>();
        var settlements=new List<SETTLEMENT>();
        var cashTransactions=new List<CASH_TRANSACTION>();
        var holdings=new List<HOLDING>();
        var holdingHistories=new List<HOLDING_HISTORY>();
        var holdingSummaries=new List<HOLDING_SUMMARY>();
        var balances=new decimal[Accounts];
        var brokerTrades=new long[Customers];
        var brokerCommissions=new decimal[Customers];
        var boughtQuantities=new int[Accounts];
        var boughtPrices=new decimal[Accounts];
        var boughtTimes=new DateTime[Accounts];
        int[] buys=[MarketBuy,LimitBuy];
        for(var account=0;account<Accounts;account++){
            boughtQuantities[account]=200<<random.Next(3);
            Complete(account,buys[account%2],boughtQuantities[account],account%2);
        }
        int[] sells=[MarketSell,LimitSell,StopLoss];
        for(var account=0;account<6;account++){
            var quantity=boughtQuantities[account];
            if(account<4){
                quantity/=2;
            }
            Complete(account,sells[account%3],quantity,3);
        }
        int[] waiting=[LimitBuy,LimitSell,StopLoss];
        for(var account=6;account<Accounts;account++){
            Wait(account,waiting[account%3]);
        }
        var customerAccounts=new List<CUSTOMER_ACCOUNT>();
        var permissions=new List<ACCOUNT_PERMISSION>();
        for(var account=0;account<Accounts;account++){
            var customer=account/2;
            string[] labels=["Individual","IRA"];
            customerAccounts.Add(new(new(AccountIdOf(account)),BrokerIdOf(account),customer+1,NameOf(account)+" "+labels[account%2],new(account%3),new(Money(10_000_000,100_000_000)+balances[account])));
            permissions.Add(new(new(AccountIdOf(account),TaxIdOf(customer+1)),"0000",lastNames[customer],firstNames[customer]));
        }
        var brokers=new List<BROKER>();
        for(var index=0;index<Customers;index++){
            brokers.Add(new(new(index+1),"ACTV",firstNames[index]+" "+lastNames[(index+1)%lastNames.Length],new(brokerTrades[index]),new(brokerCommissions[index])));
        }
        // 参照先の表から順に入れる。表ごとに確定するので、途中で止まっても、次は空の表だけに入れて続けられる。
        return ()=>{
            long count=0;
            if(db.dbo.STATUS_TYPE.LongCount==0){count+=db.dbo.STATUS_TYPE.InsertRange(statusTypes);}
            if(db.dbo.TRADE_TYPE.LongCount==0){count+=db.dbo.TRADE_TYPE.InsertRange(tradeTypes);}
            if(db.dbo.SECTOR.LongCount==0){count+=db.dbo.SECTOR.InsertRange(sectors);}
            if(db.dbo.INDUSTRY.LongCount==0){count+=db.dbo.INDUSTRY.InsertRange(industries);}
            if(db.dbo.TAXRATE.LongCount==0){count+=db.dbo.TAXRATE.InsertRange(taxrates);}
            if(db.dbo.ZIP_CODE.LongCount==0){count+=db.dbo.ZIP_CODE.InsertRange(zipCodes);}
            if(db.dbo.ADDRESS.LongCount==0){count+=db.dbo.ADDRESS.InsertRange(addresses);}
            if(db.dbo.EXCHANGE.LongCount==0){count+=db.dbo.EXCHANGE.InsertRange(exchangeRows);}
            if(db.dbo.CHARGE.LongCount==0){count+=db.dbo.CHARGE.InsertRange(charges);}
            if(db.dbo.COMMISSION_RATE.LongCount==0){count+=db.dbo.COMMISSION_RATE.InsertRange(commissionRates);}
            if(db.dbo.COMPANY.LongCount==0){count+=db.dbo.COMPANY.InsertRange(companies);}
            if(db.dbo.COMPANY_COMPETITOR.LongCount==0){count+=db.dbo.COMPANY_COMPETITOR.InsertRange(competitors);}
            if(db.dbo.FINANCIAL.LongCount==0){count+=db.dbo.FINANCIAL.InsertRange(financials);}
            if(db.dbo.NEWS_ITEM.LongCount==0){count+=db.dbo.NEWS_ITEM.InsertRange(newsItems);}
            if(db.dbo.NEWS_XREF.LongCount==0){count+=db.dbo.NEWS_XREF.InsertRange(newsXrefs);}
            if(db.dbo.SECURITY.LongCount==0){count+=db.dbo.SECURITY.InsertRange(securities);}
            if(db.dbo.DAILY_MARKET.LongCount==0){count+=db.dbo.DAILY_MARKET.InsertRange(dailyMarkets);}
            if(db.dbo.LAST_TRADE.LongCount==0){count+=db.dbo.LAST_TRADE.InsertRange(lastTrades);}
            if(db.dbo.CUSTOMER.LongCount==0){count+=db.dbo.CUSTOMER.InsertRange(customers);}
            if(db.dbo.CUSTOMER_TAXRATE.LongCount==0){count+=db.dbo.CUSTOMER_TAXRATE.InsertRange(customerTaxrates);}
            if(db.dbo.WATCH_LIST.LongCount==0){count+=db.dbo.WATCH_LIST.InsertRange(watchLists);}
            if(db.dbo.WATCH_ITEM.LongCount==0){count+=db.dbo.WATCH_ITEM.InsertRange(watchItems);}
            if(db.dbo.BROKER.LongCount==0){count+=db.dbo.BROKER.InsertRange(brokers);}
            if(db.dbo.CUSTOMER_ACCOUNT.LongCount==0){count+=db.dbo.CUSTOMER_ACCOUNT.InsertRange(customerAccounts);}
            if(db.dbo.ACCOUNT_PERMISSION.LongCount==0){count+=db.dbo.ACCOUNT_PERMISSION.InsertRange(permissions);}
            if(db.dbo.TRADE.LongCount==0){count+=db.dbo.TRADE.InsertRange(trades);}
            if(db.dbo.TRADE_HISTORY.LongCount==0){count+=db.dbo.TRADE_HISTORY.InsertRange(tradeHistories);}
            if(db.dbo.TRADE_REQUEST.LongCount==0){count+=db.dbo.TRADE_REQUEST.InsertRange(tradeRequests);}
            if(db.dbo.SETTLEMENT.LongCount==0){count+=db.dbo.SETTLEMENT.InsertRange(settlements);}
            if(db.dbo.CASH_TRANSACTION.LongCount==0){count+=db.dbo.CASH_TRANSACTION.InsertRange(cashTransactions);}
            if(db.dbo.HOLDING_SUMMARY.LongCount==0){count+=db.dbo.HOLDING_SUMMARY.InsertRange(holdingSummaries);}
            if(db.dbo.HOLDING.LongCount==0){count+=db.dbo.HOLDING.InsertRange(holdings);}
            if(db.dbo.HOLDING_HISTORY.LongCount==0){count+=db.dbo.HOLDING_HISTORY.InsertRange(holdingHistories);}
            return checked((int)count);
        };
        static string TaxIdOf(int customer)=>"C"+customer.ToString("D12",System.Globalization.CultureInfo.InvariantCulture);
        static long AccountIdOf(int account)=>(account/2+1)*10+account%2;
        static long BrokerIdOf(int account)=>account%Customers+1;
        string NameOf(int account)=>firstNames[account/2]+" "+lastNames[account/2];
        // 約定した取引。口座ごとに扱う銘柄は1つ。買いの取引の番号は、account に1を足した数。
        void Complete(int account,int type,int quantity,int day){
            var id=trades.Count+1;
            var security=account%Companies;
            var symbol=securities[security].S_SYMB;
            var tier=account/2%3+1;
            var submitted=monday.AddDays(day).AddHours(10).AddMinutes(account*10);
            var completed=submitted.AddSeconds(random.Next(1,6));
            var price=closes[security,day];
            var band=0;
            while(bands[band].To<quantity){
                band++;
            }
            var charge=ChargeOf(type,tier);
            var commission=Round(quantity*price*RateOf(type,tier,security%exchanges.Length,band)/100m);
            var tax=0m;
            var amount=-(quantity*price+charge+commission);
            if(IsSell(type)){
                amount=quantity*price-charge-commission;
                var gain=quantity*(price-boughtPrices[account]);
                if(account%3!=0&&gain>0){
                    tax=Round(gain*(nationalRates[account/2%nationalRates.Length]+divisionRates[account/2%divisionRates.Length]));
                }
                // 源泉徴収ありの口座だけ、受け取る額から税を引く。
                if(account%3==1){
                    amount-=tax;
                }
                var left=boughtQuantities[account]-quantity;
                holdingHistories.Add(new(new(account+1,id),boughtQuantities[account],left));
                if(left>0){
                    Hold(account,symbol,left);
                }
            }else{
                boughtPrices[account]=price;
                boughtTimes[account]=completed;
                holdingHistories.Add(new(new(id,id),0,quantity));
                // あとで売らない口座の保有は、ここで決まる。
                if(account>=6){
                    Hold(account,symbol,quantity);
                }
            }
            // 信用取引は買いだけにし、現金は動かさない。
            var isCash=IsSell(type)||account%4!=3;
            var cashFlag=Bit.Zero;
            if(IsMarket(type)){
                tradeHistories.Add(new(new(id,"SBMT"),submitted));
            }else{
                tradeHistories.Add(new(new(id,"PNDG"),submitted.AddMinutes(-5)));
                tradeHistories.Add(new(new(id,"SBMT"),submitted));
            }
            tradeHistories.Add(new(new(id,"CMPT"),completed));
            var cashType="Margin";
            if(isCash){
                cashType="Cash Account";
                cashFlag=Bit.One;
                balances[account]+=amount;
                cashTransactions.Add(new(new(id),completed,new(amount),tradeTypes[type].TT_NAME+" "+quantity+" shares of "+securities[security].S_NAME));
            }
            trades.Add(new(new(id),completed,"CMPT",tradeTypes[type].TT_ID,cashFlag,symbol,quantity,new(price),AccountIdOf(account),NameOf(account),new(price),new(charge),new(commission),new(tax),Bit.Zero));
            settlements.Add(new(new(id),cashType,DateOnly.FromDateTime(completed).AddDays(2),new(amount)));
            brokerTrades[account%Customers]++;
            brokerCommissions[account%Customers]+=commission;
        }
        void Hold(int account,string symbol,int quantity){
            holdings.Add(new(new(account+1),AccountIdOf(account),symbol,boughtTimes[account],new(boughtPrices[account]),quantity));
            holdingSummaries.Add(new(new(AccountIdOf(account),symbol),quantity));
        }
        // 最終日に出して、まだ条件がそろわない注文。
        void Wait(int account,int type){
            var id=trades.Count+1;
            var security=account%Companies;
            var symbol=securities[security].S_SYMB;
            var submitted=monday.AddDays(Days-1).AddHours(15).AddMinutes(account);
            var ratio=0.9m;
            if(type==LimitSell){
                ratio=1.1m;
            }
            var bid=Round(closes[security,Days-1]*ratio);
            trades.Add(new(new(id),submitted,"PNDG",tradeTypes[type].TT_ID,Bit.One,symbol,100,new(bid),AccountIdOf(account),NameOf(account),null,new(ChargeOf(type,account/2%3+1)),new(0m),new(0m),Bit.Zero));
            tradeHistories.Add(new(new(id,"PNDG"),submitted));
            tradeRequests.Add(new(new(id),tradeTypes[type].TT_ID,symbol,100,new(bid),BrokerIdOf(account)));
        }
    }
}
