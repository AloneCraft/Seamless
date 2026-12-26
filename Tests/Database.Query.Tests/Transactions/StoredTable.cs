// この組立の中だけで呼ぶ確認用の処理へ、表をそのまま渡す
#pragma warning disable SDB010
using System.Runtime.CompilerServices;
using MemoryPack;
using Seamless.Collections;
using Seamless.Database;
using Seamless.Execution;
using Seamless.TestKit;
using Seamless.Transactions.Collections;
namespace Seamless.Database.Transactions.Tests;
[MemoryPackable]public readonly partial record struct ValueRow(double Id,decimal Price,DateTimeOffset At,DateTime Day,float? Rate,string Name);
/// <summary>桁の違う値を区別する <c>Equals</c> を、利用者が書いた行。中はそろえない。</summary>
public readonly record struct ExactRow(double Id,decimal Price){
    public bool Equals(ExactRow other)=>this.Id.Equals(other.Id)&&decimal.GetBits(this.Price).AsSpan().SequenceEqual(decimal.GetBits(other.Price));
    public override int GetHashCode()=>this.Id.GetHashCode();
}
public readonly record struct PricedRow(decimal Amount,int Count,int Note);
public readonly record struct WholeRow(double Amount,decimal Price,DateTime At);
public readonly record struct DirectRow(double Key,decimal Price):IRecord<double>;
public sealed partial class ValueDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<double,ValueRow> Values=>this.Table<double,ValueRow>(static row=>row.Id);
    public Table<double,ExactRow> Exacts=>this.Table<double,ExactRow>(static row=>row.Id);
    public Table<decimal,PricedRow> Prices=>this.Table<decimal,PricedRow>(static row=>row.Amount/row.Count);
    public Table<WholeRow> Wholes=>this.Table<WholeRow>();
    public Set<decimal> Numbers=>this.Set<decimal>();
    public Set<double,DirectRow> Directs=>this.Set<double,DirectRow>();
}
[InlineArray(3),MemoryPackable]public partial struct ThreeNames{
    public string First;
}
[MemoryPackable]public readonly partial record struct NamesRow(int Id,ThreeNames Names);
public sealed partial class NamesDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<int,NamesRow> Rows=>this.Table<int,NamesRow>(static row=>row.Id);
    public Set<ThreeNames> Sets=>this.Set<ThreeNames>();
}
/// <summary>表は、どの保存の形でも、等しい値を1つの形にそろえて保存し、そろっていない値でも見つける。</summary>
public sealed class StoredTable{
    private static readonly DateTime Day=new(2026,12,26,9,0,0,DateTimeKind.Local);
    private static readonly DateTimeOffset Tokyo=new(2026,12,26,9,0,0,TimeSpan.FromHours(9));
    private static readonly ValueRow Raw=new(-0.0,2.50m,Tokyo,Day,-0f,"raw");
    public static TheoryData<DatabaseRecordSerialization,bool,bool> Forms(){
        var forms=new TheoryData<DatabaseRecordSerialization,bool,bool>();
        foreach(var form in Enum.GetValues<DatabaseRecordSerialization>()){
            foreach(var isVersioned in new[]{false,true}){
                foreach(var isSpilled in new[]{false,true}){
                    forms.Add(form,isVersioned,isSpilled);
                }
            }
        }
        return forms;
    }
    [Theory,MemberData(nameof(Forms)),Trait("Category","Integration")]public void Normalize(DatabaseRecordSerialization form,bool isVersioned,bool isSpilled){
        var path=Path.Combine(TestPath.Root,"stored-table-"+Guid.NewGuid().ToString("N"));
        var copied=path+"-copied";
        //行の型が自分で比べ方を書いていれば、中の値は元のまま。RecordGraph は、比べ方によらず全部そろえる
        var exactScale=2;
        if(form==DatabaseRecordSerialization.RecordGraphV1){
            exactScale=1;
        }else{
        }
        try{
            using(var database=new ValueDatabase(Options(path,form,isVersioned,isSpilled))){
                using(var write=database.BeginTransaction()){
                    //取引の途中。等しいキーの2件目は入らない
                    write.Values.Insert(Raw);
                    Assert.Throws<PrimaryKeyViolationException>(()=>write.Values.Insert(Raw with{Id=0.0}));
                    write.Exacts.Insert(new(-0.0,1.50m));
                    Assert.Throws<PrimaryKeyViolationException>(()=>write.Exacts.Insert(new(0.0,1.5m)));
                    write.Prices.Insert(new(6.00m,3,1));
                    Assert.Throws<PrimaryKeyViolationException>(()=>write.Prices.Insert(new(2m,1,2)));
                    write.Wholes.Insert(new(-0.0,1.00m,Day));
                    Assert.Throws<PrimaryKeyViolationException>(()=>write.Wholes.Insert(new(0.0,1m,DateTime.SpecifyKind(Day,DateTimeKind.Utc))));
                    Check(write.Values,write.Exacts,write.Prices,write.Wholes,"raw",1,exactScale);
                    write.Commit();
                }
                CheckCommitted("raw",1);
                using(var write=database.BeginTransaction()){
                    //更新の結果もそろえる。キーが等しいままなら、行は増えない
                    Assert.Equal(1,write.Values.UpdateRange([-0.0],static row=>Raw with{Name="updated"}));
                    Assert.Equal(1,write.Prices.UpdateRange([2.000m],static row=>new(4.000m,2,2)));
                    write.Exacts[-0.0]=new(-0.0,1.50m);
                    Assert.True(write.Wholes.Replace(new(-0.0,1.0m,Day),new(-0.0,1.0000m,Day)));
                    Check(write.Values,write.Exacts,write.Prices,write.Wholes,"updated",2,exactScale);
                    write.Commit();
                }
                CheckCommitted("updated",2);
                using(var write=database.BeginTransaction()){
                    //削除して入れ直す。取引の途中では見えない
                    Assert.True(write.Values.Delete(-0.0));
                    Assert.True(write.Exacts.Delete(-0.0));
                    Assert.Equal(1,write.Prices.DeleteRange([2.0m,2.00m]));
                    Assert.True(write.Wholes.Delete(new(-0.0,1.0m,Day)));
                    Assert.False(write.Values.ContainsKey(0.0));
                    Assert.Empty(write.Exacts);
                    Assert.Empty(write.Prices);
                    Assert.False(write.Wholes.Contains(new(0.0,1m,Day)));
                    write.Values.Insert(Raw with{Name="again"});
                    write.Exacts.Insert(new(-0.0,1.50m));
                    write.Prices.Insert(new(6.00m,3,3));
                    write.Wholes.Insert(new(-0.0,1.00m,Day));
                    write.Commit();
                }
                CheckCommitted("again",3);
                //チェックポイントの無い写しは、取引の記録だけから戻る
                foreach(var source in Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories).Where(static file=>Path.GetExtension(file)!=".lock")){
                    var target=Path.Combine(copied,Path.GetRelativePath(path,source));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using var opened=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    using var created=File.Create(target);
                    opened.CopyTo(created);
                }
                void CheckCommitted(string name,int note){
                    using var read=database.BeginRead();
                    Check(read.Values,read.Exacts,read.Prices,read.Wholes,name,note,exactScale);
                }
            }
            foreach(var saved in new[]{copied,path}){
                using var database=new ValueDatabase(Options(saved,form,isVersioned,isSpilled));
                using(var read=database.BeginRead()){
                    Check(read.Values,read.Exacts,read.Prices,read.Wholes,"again",3,exactScale);
                }
                using(var write=database.BeginTransaction()){
                    Assert.True(write.Values.Delete(-0.0));
                    Assert.True(write.Exacts.Delete(-0.0));
                    Assert.True(write.Prices.Delete(2.00m));
                    Assert.True(write.Wholes.Delete(new(-0.0,1.0m,Day)));
                    write.Commit();
                }
                using var after=database.BeginRead();
                Assert.Equal((0,0,0,0),(after.Values.Count,after.Exacts.Count,after.Prices.Count,after.Wholes.Count));
            }
        }finally{
            Directory.Delete(path,true);
            if(Directory.Exists(copied)){
                Directory.Delete(copied,true);
            }else{
            }
        }
    }
    [Fact,Trait("Category","Integration")]public void SetNormalize(){
        var path=Path.Combine(TestPath.Root,"stored-set-"+Guid.NewGuid().ToString("N"));
        try{
            using(var database=new ValueDatabase(Options(path,DatabaseRecordSerialization.Default,false,false))){
                Assert.True(database.Numbers.Add(1.00m));
                Assert.False(database.Numbers.Add(1m));
                Assert.True(database.Directs.Add(new(-0.0,2.50m)));
                Assert.False(database.Directs.Add(new(-0.0,2.50m)));
                Check(database);
            }
            using(var database=new ValueDatabase(Options(path,DatabaseRecordSerialization.Default,false,false))){
                Check(database);
                Assert.True(database.Numbers.Remove(1.000m));
                Assert.True(database.Directs.RemoveKey(-0.0));
                Assert.Empty(database.Numbers);
                Assert.Empty(database.Directs);
            }
        }finally{
            Directory.Delete(path,true);
        }
        static void Check(ValueDatabase database){
            Assert.True(database.Numbers.Contains(1.0m));
            Assert.Equal(0,Assert.Single(database.Numbers).Scale);
            foreach(var key in new[]{0.0,-0.0}){
                Assert.True(database.Directs.TryGetValue(key,out var row));
                Assert.Equal(0,BitConverter.DoubleToInt64Bits(row.Key));
                Assert.Equal(1,row.Price.Scale);
            }
            Assert.Single(database.Directs);
        }
    }
    [Theory,InlineData(DatabaseRecordSerialization.Default,false),InlineData(DatabaseRecordSerialization.Default,true),InlineData(DatabaseRecordSerialization.CanonicalV1,false),InlineData(DatabaseRecordSerialization.CanonicalV1,true),Trait("Category","Integration")]
    public void RefuseInlineArray(DatabaseRecordSerialization form,bool isVersioned){
        var path=Path.Combine(TestPath.Root,"stored-names-"+Guid.NewGuid().ToString("N"));
        try{
            using var database=new NamesDatabase(Options(path,form,isVersioned,false));
            var error=Assert.Throws<CodecUnavailableException>(()=>database.Rows);
            Assert.Equal(typeof(ThreeNames),error.ValueType);
            Assert.Contains("[InlineArray]",error.Message);
            Assert.Contains("先頭の要素しか保存されない",Assert.Throws<CodecUnavailableException>(()=>database.Sets).Message);
        }finally{
            if(Directory.Exists(path)){
                Directory.Delete(path,true);
            }else{
            }
        }
    }
    private static void Check(IEnumerable<ValueRow> values,IEnumerable<ExactRow> exacts,IEnumerable<PricedRow> prices,IEnumerable<WholeRow> wholes,string name,int note,int exactScale){
        foreach(var key in new[]{0.0,-0.0}){
            var row=Find(values,key);
            CheckRow(row);
            Assert.Equal(name,row.Name);
            //キーは必ずそろうので、行の型が自分で比べ方を決めていても見つかる
            Assert.Equal(exactScale,Find(exacts,key).Price.Scale);
        }
        CheckRow(Assert.Single(values));
        Assert.Single(exacts);
        foreach(var key in new[]{2m,2.0m,2.00m}){
            var row=Find(prices,key);
            Assert.Equal((0,note),(row.Amount.Scale,row.Note));
        }
        Assert.Single(prices);
        foreach(var row in new[]{Find(wholes,new WholeRow(-0.0,1.000m,Day)),Assert.Single(wholes)}){
            Assert.Equal((0L,0,DateTimeKind.Utc,Day.Ticks),(BitConverter.DoubleToInt64Bits(row.Amount),(int)row.Price.Scale,row.At.Kind,row.At.Ticks));
        }
    }
    private static TRow Find<TKey,TRow>(IEnumerable<TRow> rows,TKey key) where TKey:struct{
        TRow? found;
        if(rows is ReadOnlyTransactionCollection<TKey,TRow> read){
            Assert.True(read.TryGetValue(key,out found));
        }else{
            Assert.True(((Table<TKey,TRow>)rows).TryGetValue(key,out found));
        }
        return found!;
    }
    private static void CheckRow(ValueRow row){
        Assert.Equal((0L,1),(BitConverter.DoubleToInt64Bits(row.Id),(int)row.Price.Scale));
        Assert.Equal((TimeSpan.Zero,Tokyo.UtcTicks),(row.At.Offset,row.At.UtcTicks));
        Assert.Equal((DateTimeKind.Utc,Day.Ticks),(row.Day.Kind,row.Day.Ticks));
        Assert.Equal(0,BitConverter.SingleToInt32Bits(row.Rate!.Value));
    }
    private static DatabaseContainerOptions Options(string path,DatabaseRecordSerialization form,bool isVersioned,bool isSpilled){
        var options=DatabaseContainerOptions.OnStorage(path) with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,RecordSerialization=form};
        if(isSpilled){
            options=options with{TransactionMemoryLimit=1};
        }else{
        }
        if(isVersioned){
            return options with{TransactionHistory=new(){
                MaxRetainedMemoryBytes=16<<20,MaxRetainedStorageBytes=64<<20,MaxMetadataBytes=16<<20,
                MaintenanceReserveMemoryBytes=1<<20,MaintenanceReserveStorageBytes=1<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(10)
            }};
        }else{
            return options;
        }
    }
}
