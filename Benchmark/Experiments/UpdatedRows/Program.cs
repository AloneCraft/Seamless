using System.Globalization;
using HistoryStore=Seamless.Collections.Partitioned.HistoryStore;
using KeptOnUpdate=Seamless.Collections.Partitioned.KeptOnUpdate;
using Seamless.Database;
using Seamless.FLinq;
using UpdatedRows;
[assembly:LinqIntercept(false)]

if(args is ["correct",var root,var seeds,var only]){
    var failed=0;
    foreach(var form in new[]{Enum.Parse<DatabaseRecordSerialization>(only)}){
        foreach(var storage in new[]{DatabaseStorageMode.Memory,DatabaseStorageMode.Storage}){
            foreach(var kept in Enum.GetValues<KeptOnUpdate>()){
                for(var seed=0;seed<int.Parse(seeds,CultureInfo.InvariantCulture);seed++){
                    // 3回に1回は、変更集合を一時ファイルへ溢れさせる
                    var limit=seed%3==2?600L:512L<<20;
                    try{
                        var text=await Correct.Run(root,kept,storage,form,seed*131+7,limit);
                        Console.WriteLine($"ok {form} {storage} {kept} {seed} {text}");
                    }catch(Exception error){
                        failed++;
                        Console.WriteLine($"NG {form} {storage} {kept} {seed} {error.GetType().Name}: {error.Message} {error.StackTrace?.Split('\n').FirstOrDefault(static line=>line.Contains("Seamless"))}");
                    }
                }
            }
        }
    }
    Console.WriteLine("不合格 "+failed);
}else if(args is ["crash-write",var writeRoot,var mode]){
    await Crash.Write(writeRoot,Enum.Parse<KeptOnUpdate>(mode));
}else if(args is ["crash-read",var readRoot,var acknowledged]){
    await Crash.Read(readRoot,int.Parse(acknowledged,CultureInfo.InvariantCulture));
}else if(args is ["store",var shape,var least,var rounds]){
    HistoryStore.LeastSavedBytes=int.Parse(least,CultureInfo.InvariantCulture);
    StoreMeasure.Run(shape,int.Parse(rounds,CultureInfo.InvariantCulture));
}else if(args is ["database",var databaseRoot,var databaseShape,var databaseStorage,var databaseRounds]){
    await DatabaseMeasure.Run(databaseRoot,databaseShape,Enum.Parse<DatabaseStorageMode>(databaseStorage),int.Parse(databaseRounds,CultureInfo.InvariantCulture));
}else{
    throw new ArgumentException("correct, crash-write, crash-read, store or database");
}
