using System;
using Seamless.Database;
namespace SeamlessDbApp.Schema;
internal static class SampleData{
    public static Func<int> Prepare(ApplicationDatabase db,bool relational,int count,int seed){
        if(count<0||count>int.MaxValue/14){throw new ArgumentOutOfRangeException(nameof(count));}
        var random=new Random(seed);
        string[] names=["東京","München","서울","台北","ملف","São Paulo"];
        if(relational){
            var rows拠点=new Relations.Relational.拠点[count];
            var rows取引先=new Relations.Relational.取引先[count];
            var rows商品=new Relations.Relational.商品[count];
            var rows部品構成=new Relations.Relational.部品構成[count];
            var rows在庫=new Relations.Relational.在庫[count];
            var rows製造指図=new Relations.Relational.製造指図[count];
            var rows受注=new Relations.Relational.受注[count];
            var rows受注明細=new Relations.Relational.受注明細[count];
            var rows出荷明細=new Relations.Relational.出荷明細[count];
            var rows勘定科目=new Relations.Relational.勘定科目[count];
            var rows仕訳=new Relations.Relational.仕訳[count];
            var rows口座=new Relations.Relational.口座[count];
            var rows銘柄=new Relations.Relational.銘柄[count];
            var rows約定=new Relations.Relational.約定[count];
            for(var index=0;index<count;index++){
                var i=index+1;
                var other=i==count?1:i+1;
                var number=random.Next(1,1000);
                var label=names[index%names.Length]+i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var price=random.Next(1,1000000)/100m;
                var day=new DateTime(2020,1,1).AddDays(index%1826);
                rows拠点[index]=new(new(i),label,i%2==0?"JP":"US");
                rows取引先[index]=new(new(i),label,i%2==0?"東京":"New York");
                rows商品[index]=new(new(i),label,price);
                rows部品構成[index]=new(new(i,other),1);
                rows在庫[index]=new(new(i,i),number);
                rows製造指図[index]=new(new(i),i,i,number);
                rows受注[index]=new(new(i),other,i,day);
                rows受注明細[index]=new(new(i,1),i,number,price);
                rows出荷明細[index]=new(new(i,1),i,1,number);
                rows勘定科目[index]=new(new(i),label);
                rows仕訳[index]=new(new(i,1),i,other,price,0m);
                rows口座[index]=new(new(i),other,i%2==0?"JPY":"USD");
                rows銘柄[index]=new(new(i),i%2==0?"東京":"New York",label);
                rows約定[index]=new(new(i),other,i,number,price,day);
            }
            return ()=>{
                db.Relational.拠点=new(rows拠点);
                db.Relational.取引先=new(rows取引先);
                db.Relational.商品=new(rows商品);
                db.Relational.部品構成=new(rows部品構成);
                db.Relational.在庫=new(rows在庫);
                db.Relational.製造指図=new(rows製造指図);
                db.Relational.受注=new(rows受注);
                db.Relational.受注明細=new(rows受注明細);
                db.Relational.出荷明細=new(rows出荷明細);
                db.Relational.勘定科目=new(rows勘定科目);
                db.Relational.仕訳=new(rows仕訳);
                db.Relational.口座=new(rows口座);
                db.Relational.銘柄=new(rows銘柄);
                db.Relational.約定=new(rows約定);
                return 14*count;
            };
        }else{
            var rows拠点=new Tables.Row.拠点[count];
            var rows取引先=new Tables.Row.取引先[count];
            var rows商品=new Tables.Row.商品[count];
            var rows部品構成=new Tables.Row.部品構成[count];
            var rows在庫=new Tables.Row.在庫[count];
            var rows製造指図=new Tables.Row.製造指図[count];
            var rows受注=new Tables.Row.受注[count];
            var rows受注明細=new Tables.Row.受注明細[count];
            var rows出荷明細=new Tables.Row.出荷明細[count];
            var rows勘定科目=new Tables.Row.勘定科目[count];
            var rows仕訳=new Tables.Row.仕訳[count];
            var rows口座=new Tables.Row.口座[count];
            var rows銘柄=new Tables.Row.銘柄[count];
            var rows約定=new Tables.Row.約定[count];
            for(var index=0;index<count;index++){
                var i=index+1;
                var other=i==count?1:i+1;
                var number=random.Next(1,1000);
                var label=names[index%names.Length]+i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var price=random.Next(1,1000000)/100m;
                var day=new DateTime(2020,1,1).AddDays(index%1826);
                rows拠点[index]=new(new(i),label,i%2==0?"JP":"US");
                rows取引先[index]=new(new(i),label,i%2==0?"東京":"New York");
                rows商品[index]=new(new(i),label,price);
                rows部品構成[index]=new(new(i,other),1);
                rows在庫[index]=new(new(i,i),number);
                rows製造指図[index]=new(new(i),i,i,number);
                rows受注[index]=new(new(i),other,i,day);
                rows受注明細[index]=new(new(i,1),i,number,price);
                rows出荷明細[index]=new(new(i,1),i,1,number);
                rows勘定科目[index]=new(new(i),label);
                rows仕訳[index]=new(new(i,1),i,other,price,0m);
                rows口座[index]=new(new(i),other,i%2==0?"JPY":"USD");
                rows銘柄[index]=new(new(i),i%2==0?"東京":"New York",label);
                rows約定[index]=new(new(i),other,i,number,price,day);
            }
            return ()=>{
                // 表ごとに確定する。途中で止まっても、次は空の表だけに入れて続けられる。
                if(db.Row.拠点.LongCount==0){db.Row.拠点.InsertRange(rows拠点);}
                if(db.Row.取引先.LongCount==0){db.Row.取引先.InsertRange(rows取引先);}
                if(db.Row.商品.LongCount==0){db.Row.商品.InsertRange(rows商品);}
                if(db.Row.部品構成.LongCount==0){db.Row.部品構成.InsertRange(rows部品構成);}
                if(db.Row.在庫.LongCount==0){db.Row.在庫.InsertRange(rows在庫);}
                if(db.Row.製造指図.LongCount==0){db.Row.製造指図.InsertRange(rows製造指図);}
                if(db.Row.受注.LongCount==0){db.Row.受注.InsertRange(rows受注);}
                if(db.Row.受注明細.LongCount==0){db.Row.受注明細.InsertRange(rows受注明細);}
                if(db.Row.出荷明細.LongCount==0){db.Row.出荷明細.InsertRange(rows出荷明細);}
                if(db.Row.勘定科目.LongCount==0){db.Row.勘定科目.InsertRange(rows勘定科目);}
                if(db.Row.仕訳.LongCount==0){db.Row.仕訳.InsertRange(rows仕訳);}
                if(db.Row.口座.LongCount==0){db.Row.口座.InsertRange(rows口座);}
                if(db.Row.銘柄.LongCount==0){db.Row.銘柄.InsertRange(rows銘柄);}
                if(db.Row.約定.LongCount==0){db.Row.約定.InsertRange(rows約定);}
                return 14*count;
            };
        }
    }
}
