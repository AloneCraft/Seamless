using System;
using Seamless.Database;
namespace SeamlessDbApp.Schema;
internal static class SampleData{
    public static Func<int> Prepare(ApplicationDatabase db,bool relational,int count,int seed){
        if(count<0||count>int.MaxValue/9){throw new ArgumentOutOfRangeException(nameof(count));}
        var random=new Random(seed);
        string[] names=["東京","München","서울","台北","ملف","São Paulo"];
        if(relational){
            var rowsParent0=new Relations.Relational.Parent0[count];
            var rowsParent1=new Relations.Relational.Parent1[count];
            var rowsChild0=new Relations.Relational.Child0[count];
            var rowsAllKey=new Relations.Relational.AllKey[count];
            var rowsAllForeignKey=new Relations.Relational.AllForeignKey[count];
            var rowsReverse=new Relations.Relational.Reverse[count];
            var rowsShared=new Relations.Relational.Shared[count];
            var rowsLink=new Relations.Relational.Link[count];
            var rows境界値=new Relations.Relational.境界値[count];
            for(var index=0;index<count;index++){
                var i=index+1;
                var other=i==count?1:i+1;
                var number=random.Next(1,1000);
                var label=names[index%names.Length]+i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                rowsParent0[index]=new(new(i,i+1),number);
                rowsParent1[index]=new(new(i,i+1,i+2),number);
                rowsChild0[index]=new(new(i),i+1,i+2);
                rowsAllKey[index]=new(new(i,i+1,i+2));
                rowsAllForeignKey[index]=new(new(i,i+1,i+2));
                rowsReverse[index]=new(new(i+1,i));
                rowsShared[index]=new(new(i,i+1,i+2),label);
                rowsLink[index]=new(new(i,i+1,other,other+1));
                rows境界値[index]=new(new(i),i%2==0?long.MinValue:long.MaxValue,number/100m,label,i%2==0);
            }
            return ()=>{
                db.Relational.Parent0=new(rowsParent0);
                db.Relational.Parent1=new(rowsParent1);
                db.Relational.Child0=new(rowsChild0);
                db.Relational.AllKey=new(rowsAllKey);
                db.Relational.AllForeignKey=new(rowsAllForeignKey);
                db.Relational.Reverse=new(rowsReverse);
                db.Relational.Shared=new(rowsShared);
                db.Relational.Link=new(rowsLink);
                db.Relational.境界値=new(rows境界値);
                return 9*count;
            };
        }else{
            var rowsParent0=new Tables.Row.Parent0[count];
            var rowsParent1=new Tables.Row.Parent1[count];
            var rowsChild0=new Tables.Row.Child0[count];
            var rowsAllKey=new Tables.Row.AllKey[count];
            var rowsAllForeignKey=new Tables.Row.AllForeignKey[count];
            var rowsReverse=new Tables.Row.Reverse[count];
            var rowsShared=new Tables.Row.Shared[count];
            var rowsLink=new Tables.Row.Link[count];
            var rows境界値=new Tables.Row.境界値[count];
            for(var index=0;index<count;index++){
                var i=index+1;
                var other=i==count?1:i+1;
                var number=random.Next(1,1000);
                var label=names[index%names.Length]+i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                rowsParent0[index]=new(new(i,i+1),number);
                rowsParent1[index]=new(new(i,i+1,i+2),number);
                rowsChild0[index]=new(new(i),i+1,i+2);
                rowsAllKey[index]=new(new(i,i+1,i+2));
                rowsAllForeignKey[index]=new(new(i,i+1,i+2));
                rowsReverse[index]=new(new(i+1,i));
                rowsShared[index]=new(new(i,i+1,i+2),label);
                rowsLink[index]=new(new(i,i+1,other,other+1));
                rows境界値[index]=new(new(i),i%2==0?long.MinValue:long.MaxValue,number/100m,label,i%2==0);
            }
            return ()=>{
                // 表ごとに確定する。途中で止まっても、次は空の表だけに入れて続けられる。
                if(db.Row.Parent0.LongCount==0){db.Row.Parent0.InsertRange(rowsParent0);}
                if(db.Row.Parent1.LongCount==0){db.Row.Parent1.InsertRange(rowsParent1);}
                if(db.Row.Child0.LongCount==0){db.Row.Child0.InsertRange(rowsChild0);}
                if(db.Row.AllKey.LongCount==0){db.Row.AllKey.InsertRange(rowsAllKey);}
                if(db.Row.AllForeignKey.LongCount==0){db.Row.AllForeignKey.InsertRange(rowsAllForeignKey);}
                if(db.Row.Reverse.LongCount==0){db.Row.Reverse.InsertRange(rowsReverse);}
                if(db.Row.Shared.LongCount==0){db.Row.Shared.InsertRange(rowsShared);}
                if(db.Row.Link.LongCount==0){db.Row.Link.InsertRange(rowsLink);}
                if(db.Row.境界値.LongCount==0){db.Row.境界値.InsertRange(rows境界値);}
                return 9*count;
            };
        }
    }
}
