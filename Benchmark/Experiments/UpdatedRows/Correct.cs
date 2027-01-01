using System.Globalization;
using HistoryStore=Seamless.Collections.Partitioned.HistoryStore;
using KeptOnUpdate=Seamless.Collections.Partitioned.KeptOnUpdate;
using Seamless.Database;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
namespace UpdatedRows;

internal static partial class DatabaseGenerator;
public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<int,TextRow> Texts=>this.Table<int,TextRow>(static row=>row.Id);
    public Table<int,ShortRow> Shorts=>this.Table<int,ShortRow>(static row=>row.Id);
    public Table<int,WideRow> Wides=>this.Table<int,WideRow>(static row=>row.Id);
    public Table<int,WideFixedRow> WideFixeds=>this.Table<int,WideFixedRow>(static row=>row.Id);
}
internal static class Setup{
    internal static DatabaseContainerOptions Options(string root,DatabaseStorageMode storage,DatabaseRecordSerialization form=DatabaseRecordSerialization.Default,long changeLimit=512L<<20)=>new(){
        TransactionConcurrency=TransactionConcurrencyMode.Optimistic,StorageMode=storage,StorageDirectory=Path.Combine(root,"database"),TemporaryDirectory=Path.Combine(root,"temporary"),RecordSerialization=form,
        ManagedMemoryLimitBytes=2L<<30,TransactionMemoryLimit=changeLimit,MaximumQueryWorkers=1,
        TransactionHistory=new(){MaxRetainedMemoryBytes=1L<<30,MaxRetainedStorageBytes=2L<<30,MaxMetadataBytes=128L<<20,MaintenanceReserveMemoryBytes=4L<<20,MaintenanceReserveStorageBytes=4L<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(30)},
    };
    internal static void Reset(string root){
        if(Directory.Exists(root)){Directory.Delete(root,true);}
        Directory.CreateDirectory(root);
    }
}
/// <summary>同じ操作をした普通の辞書と、すべての時点の中身を比べる。</summary>
internal static class Correct{
    private const int Keys=24;
    private static readonly (string[] Columns,Func<Random,Func<TextRow,TextRow>> Make)[] Kinds=[
        (["Amount"],static random=>{var value=random.NextInt64(5);return row=>row with{Amount=value};}),
        (["Count"],static random=>{int? value=random.Next(3)==0?null:random.Next(4);return row=>row with{Count=value};}),
        (["Note"],static random=>{string? value=random.Next(5) switch{0=>null,1=>"",_=>new((char)('あ'+random.Next(20)),random.Next(1,200))};return row=>row with{Note=value};}),
        (["Status","Changed"],static random=>{var value=random.Next(3);return row=>row with{Status=value,Changed=Shapes.Day.AddDays(value)};}),
        (["Amount","Note","Changed"],static random=>{var value=random.Next(9);return row=>row with{Amount=value,Note=row.Note+value,Changed=Shapes.Day.AddDays(-value)};}),
        // 同じ値への更新
        (["Amount","Count","Note","Status","Changed"],static random=>row=>row)];
    internal static async Task<string> Run(string root,KeptOnUpdate kept,DatabaseStorageMode storage,DatabaseRecordSerialization form,int seed,long changeLimit){
        Setup.Reset(root);
        HistoryStore.Saving=kept;
        HistoryStore.Verify=true;
        // 半分の回では、量が減らなくても必ず一部だけを残す
        HistoryStore.LeastSavedBytes=seed%2==0?-1000000:64;
        HistoryStore.PartialCount=HistoryStore.WholeCount=0;
        var row=form==DatabaseRecordSerialization.CanonicalV1?Shapes.Canonical<TextRow>():RowColumns.Default<TextRow>();
        var columns=Kinds.Select(kind=>new UpdatedColumns(row,kind.Columns)).ToArray();
        var random=new Random(seed);
        var model=new Dictionary<int,TextRow>();
        var checks=0;
        var options=Setup.Options(root,storage,form,changeLimit);
        using(var db=new Database(options)){
            for(var round=0;round<4;round++){
                var readers=new List<(IAsyncDisposable Transaction,Table<int,TextRow> Rows,Dictionary<int,TextRow> Model,IEnumerator<TextRow> Half,List<TextRow> Read)>();
                await Open();
                for(var step=0;step<20;step++){
                    var next=new Dictionary<int,TextRow>(model);
                    await using(var scope=await db.BeginTransactionScopeAsync()){
                        var table=(TransactionCollection<int,TextRow>)new Database.TypedTransaction(db,scope).Texts;
                        Operate(table,next,random.Next(1,7));
                        if(random.Next(3)==0){
                            var kept2=new Dictionary<int,TextRow>(next);
                            scope.CreateSavepoint("s");
                            Operate(table,next,random.Next(1,5));
                            scope.RollbackToSavepoint("s");
                            next=kept2;
                            Operate(table,next,random.Next(0,3));
                        }
                        Compare(table,next);
                        if(random.Next(6)!=0){
                            await scope.CommitAsync();
                            model=next;
                        }
                    }
                    await Open();
                    foreach(var reader in readers){
                        // 開いたままの列挙を、確定の間に少しずつ進める
                        for(var count=random.Next(3);count>0&&reader.Half.MoveNext();count--){reader.Read.Add(reader.Half.Current);}
                    }
                }
                foreach(var reader in readers){
                    while(reader.Half.MoveNext()){reader.Read.Add(reader.Half.Current);}
                    if(!reader.Read.OrderBy(static row=>row.Id).SequenceEqual(reader.Model.Values.OrderBy(static row=>row.Id))){throw new InvalidDataException("途中まで開いた列挙が違う");}
                    Compare(reader.Rows,reader.Model);
                    checks++;
                    reader.Half.Dispose();
                    await reader.Transaction.DisposeAsync();
                }
                await db.CheckpointTransactionsAsync();
                async Task Open(){
                    // 書く取引と同じ流れの中では開けないので、別の流れで開く
                    var reader=await Task.Run(async()=>await db.BeginReadOnlyTransactionAsync());
                    readers.Add((reader,reader.Texts,new(model),reader.Texts.GetEnumerator(),[]));
                }
            }
            await Conflict(db);
        }
        if(storage==DatabaseStorageMode.Storage){
            using var reopened=new Database(options);
            await using var reader=await reopened.BeginReadOnlyTransactionAsync();
            Compare(reader.Texts,model);
        }
        Directory.Delete(root,true);
        return $"一部だけ {HistoryStore.PartialCount} 回、丸ごと {HistoryStore.WholeCount} 回、時点 {checks}";
        void Operate(TransactionCollection<int,TextRow> table,Dictionary<int,TextRow> next,int count){
            for(;count>0;count--){
                var id=random.Next(Keys);
                if(!next.TryGetValue(id,out var current)){
                    var added=Shapes.MakeText(id,random.Next(3)*60) with{Note=random.Next(4)==0?null:new('x',random.Next(300))};
                    if(table.InsertRange([added])!=1){throw new InvalidDataException("足せない");}
                    next[id]=added;
                    continue;
                }
                switch(random.Next(12)){
                    case 0:
                        if(table.DeleteRange([id])!=1){throw new InvalidDataException("消せない");}
                        next.Remove(id);
                        break;
                    case 1:{
                        // 消して、すぐ足し直す
                        var again=current with{Amount=random.Next(100),Note="again"+random.Next(9)};
                        table.DeleteRange([id]);
                        table.InsertRange([again]);
                        next[id]=again;
                        break;
                    }
                    case 2:{
                        // キーの変更
                        var to=random.Next(Keys);
                        if(next.ContainsKey(to)){break;}
                        if(table.UpdateRange([id],row=>row with{Id=to},columns[0])!=1){throw new InvalidDataException("キーを変えられない");}
                        next.Remove(id);
                        next[to]=current with{Id=to};
                        break;
                    }
                    case 3:{
                        // 列の分からない更新
                        var whole=current with{Amount=random.Next(9),Status=random.Next(9)};
                        table[id]=whole;
                        next[id]=whole;
                        break;
                    }
                    default:{
                        var kind=random.Next(Kinds.Length);
                        var change=Kinds[kind].Make(random);
                        if(table.UpdateRange([id],change,columns[kind])!=1){throw new InvalidDataException("更新できない");}
                        next[id]=change(current);
                        break;
                    }
                }
            }
        }
        async Task Conflict(Database db){
            // 2つの取引が同じ行の違う列を変える。後の確定は失敗し、先の変更だけが残る
            await using(var tx=await db.BeginTransactionAsync()){
                tx.Texts.DeleteRange([0]);
                tx.Texts.InsertRange([Shapes.MakeText(0,100)]);
                await tx.CommitAsync();
            }
            model[0]=Shapes.MakeText(0,100);
            var first=await Task.Run(async()=>await db.BeginTransactionAsync());
            var second=await Task.Run(async()=>await db.BeginTransactionAsync());
            ((TransactionCollection<int,TextRow>)first.Texts).UpdateRange([0],static row=>row with{Amount=77},columns[0]);
            var failed=false;
            try{
                ((TransactionCollection<int,TextRow>)second.Texts).UpdateRange([0],static row=>row with{Status=88,Changed=Shapes.Day},columns[3]);
                await first.CommitAsync();
                await second.CommitAsync();
            }catch(TransactionAbortedException){
                failed=true;
            }
            await first.DisposeAsync();
            await second.DisposeAsync();
            if(!failed){throw new InvalidDataException("衝突した確定が通った");}
            model[0]=model[0] with{Amount=77};
            await using var last=await db.BeginReadOnlyTransactionAsync();
            Compare(last.Texts,model);
        }
    }
    private static void Compare(Table<int,TextRow> rows,Dictionary<int,TextRow> model){
        var all=rows.ToDictionary(static row=>row.Id);
        if(all.Count!=model.Count||all.Any(pair=>!model.TryGetValue(pair.Key,out var row)||row!=pair.Value)){throw new InvalidDataException("全件読みの中身が違う");}
        for(var id=0;id<Keys;id++){
            var found=rows.TryGetValue(id,out var row);
            if(found!=model.TryGetValue(id,out var expected)||found&&row!=expected){throw new InvalidDataException("1件読みの中身が違う");}
        }
    }
}
/// <summary>確定した番号を1つずつ出力する。強制終了の後に開き直し、出力した確定が残り、途中の確定が混ざらないことを確かめる。</summary>
internal static class Crash{
    private const int Keys=40;
    private static IEnumerable<(int Id,int Kind,int Value)> Changes(int step){
        var random=new Random(step*7919+13);
        foreach(var id in Enumerable.Range(0,Keys).OrderBy(_=>random.Next()).Take(12)){yield return(id,random.Next(5),random.Next(300));}
    }
    private static TextRow? Next(TextRow? before,int id,int kind,int value,int step)=>before is not {} row?Shapes.MakeText(id,value)
        :kind==0?null:kind==1?row with{Note=new('n',value)}:row with{Amount=step};
    internal static async Task Write(string root,KeptOnUpdate kept){
        HistoryStore.Saving=kept;HistoryStore.Verify=true;
        var columns=RowColumns.Default<TextRow>();
        var note=new UpdatedColumns(columns,"Note");
        var amount=new UpdatedColumns(columns,"Amount");
        using var db=new Database(Setup.Options(root,DatabaseStorageMode.Storage));
        // 古い版が残るように、最初の時点を読む取引を開いておく
        await using var reader=await Task.Run(async()=>await db.BeginReadOnlyTransactionAsync());
        for(var step=1;;step++){
            await using var tx=await db.BeginTransactionAsync();
            var table=(TransactionCollection<int,TextRow>)tx.Texts;
            foreach(var (id,kind,value) in Changes(step)){
                TextRow? before=table.TryGetValue(id,out var row)?row:null;
                var next=Next(before,id,kind,value,step);
                if(before is null){table.InsertRange([next!.Value]);}
                else if(next is null){table.DeleteRange([id]);}
                else{table.UpdateRange([id],_=>next.Value,kind==1?note:amount);}
            }
            if(table.DeleteRange([Keys])!=1&&step>1){throw new InvalidDataException();}
            table.InsertRange([new(Keys,step,null,null,0,Shapes.Day)]);
            await tx.CommitAsync();
            Console.WriteLine(step);
        }
    }
    internal static async Task Read(string root,int acknowledged){
        using var db=new Database(Setup.Options(root,DatabaseStorageMode.Storage));
        await using var tx=await db.BeginReadOnlyTransactionAsync();
        var steps=(int)tx.Texts[Keys].Amount;
        if(steps<acknowledged||steps>acknowledged+1){throw new InvalidDataException($"{acknowledged} まで確定したのに {steps} が残っている");}
        var model=new Dictionary<int,TextRow>{[Keys]=new(Keys,steps,null,null,0,Shapes.Day)};
        for(var step=1;step<=steps;step++){
            foreach(var (id,kind,value) in Changes(step)){
                TextRow? before=model.TryGetValue(id,out var row)?row:null;
                if(Next(before,id,kind,value,step) is {} next){model[id]=next;}else{model.Remove(id);}
            }
        }
        var all=tx.Texts.ToDictionary(static row=>row.Id);
        if(all.Count!=model.Count||all.Any(pair=>model[pair.Key]!=pair.Value)){throw new InvalidDataException("中身が違う");}
        Console.WriteLine($"ok acknowledged={acknowledged} recovered={steps}");
    }
}
