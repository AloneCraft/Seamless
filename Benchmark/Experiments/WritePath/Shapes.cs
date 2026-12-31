using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Seamless.Collections.Iteration;
using Seamless.Collections.Partitioned;
using Seamless.Database;
using Seamless.Execution;
using Seamless.FLinq;
using Seamless.Linq;
namespace WritePath.Shape;
public readonly record struct Fixed(int Id,int Amount,long A,long B,long C,long D,long E,long F,long G);
public readonly record struct Text(int Id,int Amount,string Name,string Address,string Memo);
public readonly record struct Nulls(int Id,int Amount,int? A,int? B,int? C,long? D,long? E,double? F,DateTime? G,string? H,string? I,string? J);
public readonly record struct Wide(int Id,int Amount,int A,int B,int C,int D,int E,int F,int G,int H,int I,int J,long K,long L,long M,long N,long O,long P,double Q,double R,DateTime S,DateTime T,string U,string V);
public readonly record struct Big(int Id,int Amount,string Body);
internal static partial class DatabaseGenerator;
public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<int,Fixed> Fixeds=>this.Table<int,Fixed>(static row=>row.Id);
    public Table<int,Text> Texts=>this.Table<int,Text>(static row=>row.Id);
    public Table<int,Nulls> NullRows=>this.Table<int,Nulls>(static row=>row.Id);
    public Table<int,Wide> Wides=>this.Table<int,Wide>(static row=>row.Id);
    public Table<int,Big> Bigs=>this.Table<int,Big>(static row=>row.Id);
}
/// <summary>どの表でも、使う列は Amount の1つだけ。</summary>
[LinqIntercept(true)]public sealed class Queries{
    public static long Fixed(Database.TypedTransaction read)=>read.Fixeds.Select(static row=>(long)row.Amount).Sum();
    public static long Text(Database.TypedTransaction read)=>read.Texts.Select(static row=>(long)row.Amount).Sum();
    public static long Nulls(Database.TypedTransaction read)=>read.NullRows.Select(static row=>(long)row.Amount).Sum();
    public static long Wide(Database.TypedTransaction read)=>read.Wides.Select(static row=>(long)row.Amount).Sum();
    public static long Big(Database.TypedTransaction read)=>read.Bigs.Select(static row=>(long)row.Amount).Sum();
}
/// <summary>手書きの行の置き方。先頭の4バイトが Amount、残りは宣言の順。文字列は [長さ][UTF-8]、NULL は長さ -1。</summary>
internal interface IForm<TRow>{
    static abstract int Id(in TRow row);
    static abstract int Amount(in TRow row);
    static abstract TRow With(in TRow row,int amount);
    static abstract void Write(ref Writer to,in TRow row);
    static abstract TRow Read(int id,int amount,ref Reader from);
}
internal ref struct Writer(byte[] to){
    private int at;
    internal readonly int Length=>this.at;
    internal void Put<T>(T value) where T:unmanaged{
        MemoryMarshal.Write(to.AsSpan(this.at),in value);
        this.at+=System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
    }
    internal void Maybe<T>(T? value) where T:unmanaged{
        if(value is {} some){
            this.Put((byte)1);
            this.Put(some);
        }else{
            this.Put((byte)0);
        }
    }
    internal void Put(string? value){
        if(value is null){
            this.Put(-1);
        }else{
            var length=Encoding.UTF8.GetBytes(value,to.AsSpan(this.at+4));
            this.Put(length);
            this.at+=length;
        }
    }
}
internal ref struct Reader(ReadOnlySpan<byte> from){
    private ReadOnlySpan<byte> rest=from;
    internal T Take<T>() where T:unmanaged{
        var value=MemoryMarshal.Read<T>(this.rest);
        this.rest=this.rest[System.Runtime.CompilerServices.Unsafe.SizeOf<T>()..];
        return value;
    }
    internal T? Maybe<T>() where T:unmanaged{
        if(this.Take<byte>()==1){
            return this.Take<T>();
        }else{
            return null;
        }
    }
    internal string? Text(){
        var length=this.Take<int>();
        if(length<0){
            return null;
        }else{
            var value=Encoding.UTF8.GetString(this.rest[..length]);
            this.rest=this.rest[length..];
            return value;
        }
    }
}
internal readonly struct FixedForm:IForm<Fixed>{
    public static int Id(in Fixed row)=>row.Id;
    public static int Amount(in Fixed row)=>row.Amount;
    public static Fixed With(in Fixed row,int amount)=>row with{Amount=amount};
    public static void Write(ref Writer to,in Fixed row){to.Put(row.A);to.Put(row.B);to.Put(row.C);to.Put(row.D);to.Put(row.E);to.Put(row.F);to.Put(row.G);}
    public static Fixed Read(int id,int amount,ref Reader from)=>new(id,amount,from.Take<long>(),from.Take<long>(),from.Take<long>(),from.Take<long>(),from.Take<long>(),from.Take<long>(),from.Take<long>());
}
internal readonly struct TextForm:IForm<Text>{
    public static int Id(in Text row)=>row.Id;
    public static int Amount(in Text row)=>row.Amount;
    public static Text With(in Text row,int amount)=>row with{Amount=amount};
    public static void Write(ref Writer to,in Text row){to.Put(row.Name);to.Put(row.Address);to.Put(row.Memo);}
    public static Text Read(int id,int amount,ref Reader from)=>new(id,amount,from.Text()!,from.Text()!,from.Text()!);
}
internal readonly struct NullsForm:IForm<Nulls>{
    public static int Id(in Nulls row)=>row.Id;
    public static int Amount(in Nulls row)=>row.Amount;
    public static Nulls With(in Nulls row,int amount)=>row with{Amount=amount};
    public static void Write(ref Writer to,in Nulls row){to.Maybe(row.A);to.Maybe(row.B);to.Maybe(row.C);to.Maybe(row.D);to.Maybe(row.E);to.Maybe(row.F);to.Maybe(row.G);to.Put(row.H);to.Put(row.I);to.Put(row.J);}
    public static Nulls Read(int id,int amount,ref Reader from)=>new(id,amount,from.Maybe<int>(),from.Maybe<int>(),from.Maybe<int>(),from.Maybe<long>(),from.Maybe<long>(),from.Maybe<double>(),from.Maybe<DateTime>(),from.Text(),from.Text(),from.Text());
}
internal readonly struct WideForm:IForm<Wide>{
    public static int Id(in Wide row)=>row.Id;
    public static int Amount(in Wide row)=>row.Amount;
    public static Wide With(in Wide row,int amount)=>row with{Amount=amount};
    public static void Write(ref Writer to,in Wide row){
        to.Put(row.A);to.Put(row.B);to.Put(row.C);to.Put(row.D);to.Put(row.E);to.Put(row.F);to.Put(row.G);to.Put(row.H);to.Put(row.I);to.Put(row.J);
        to.Put(row.K);to.Put(row.L);to.Put(row.M);to.Put(row.N);to.Put(row.O);to.Put(row.P);to.Put(row.Q);to.Put(row.R);to.Put(row.S);to.Put(row.T);to.Put(row.U);to.Put(row.V);
    }
    public static Wide Read(int id,int amount,ref Reader from)=>new(id,amount,from.Take<int>(),from.Take<int>(),from.Take<int>(),from.Take<int>(),from.Take<int>(),from.Take<int>(),from.Take<int>(),from.Take<int>(),from.Take<int>(),from.Take<int>(),
        from.Take<long>(),from.Take<long>(),from.Take<long>(),from.Take<long>(),from.Take<long>(),from.Take<long>(),from.Take<double>(),from.Take<double>(),from.Take<DateTime>(),from.Take<DateTime>(),from.Text()!,from.Text()!);
}
internal readonly struct BigForm:IForm<Big>{
    public static int Id(in Big row)=>row.Id;
    public static int Amount(in Big row)=>row.Amount;
    public static Big With(in Big row,int amount)=>row with{Amount=amount};
    public static void Write(ref Writer to,in Big row)=>to.Put(row.Body);
    public static Big Read(int id,int amount,ref Reader from)=>new(id,amount,from.Text()!);
}
/// <summary>行を渡すときに、何を作るか。</summary>
internal interface IPick<TRow,TItem>{
    static abstract TItem Pick(int id,ReadOnlySpan<byte> row);
}
internal readonly struct WholeRow<TRow,TForm>:IPick<TRow,TRow> where TForm:struct,IForm<TRow>{
    public static TRow Pick(int id,ReadOnlySpan<byte> row){
        var from=new Reader(row[4..]);
        return TForm.Read(id,MemoryMarshal.Read<int>(row),ref from);
    }
}
internal readonly struct AmountOnly<TRow>:IPick<TRow,int>{
    public static int Pick(int id,ReadOnlySpan<byte> row)=>MemoryMarshal.Read<int>(row);
}
internal static class Scratch{
    [ThreadStatic]private static byte[]? key,row;
    internal static byte[] Key=>key??=new byte[4];
    internal static byte[] Row=>row??=new byte[1<<16];
}
internal readonly struct FormRow<TRow,TItem,TForm,TPick>:IRowStrategy<int,TRow,TItem> where TForm:struct,IForm<TRow> where TPick:struct,IPick<TRow,TItem>{
    public static int Size=>0;
    public static string Kind=>"ManualForm";
    public static global::Seamless.Collections.RowShape Describe()=>PairRow<int,TRow>.Describe();
    public static bool IsCopied=>false;
    public static bool HasRow=>true;
    public static int RowAt=>0;
    public static RowLayout<TRow>? Layout=>null;
    public static bool Matches(ref byte row,ref int key)=>throw new NotSupportedException();
    public static ulong Hash(ref byte row)=>throw new NotSupportedException();
    public static ulong HashKey(ref int key)=>throw new NotSupportedException();
    public static void Write(ref byte to,ref int key,ref TRow row)=>throw new NotSupportedException();
    public static TRow Read(ref byte row)=>throw new NotSupportedException();
    public static void Read(ref byte row,ref TRow to)=>throw new NotSupportedException();
    public static void ReadItem(ref byte row,ref TItem to)=>throw new NotSupportedException();
    public static int ReadKey(ref byte row)=>throw new NotSupportedException();
    public static ReadOnlySpan<byte> EncodeKey(ref int key){
        BinaryPrimitives.WriteInt32LittleEndian(Scratch.Key,key);
        return Scratch.Key;
    }
    public static ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref TRow row){
        var buffer=Scratch.Row;
        var to=new Writer(buffer);
        to.Put(TForm.Amount(in row));
        TForm.Write(ref to,in row);
        return buffer.AsSpan(0,to.Length);
    }
    public static TRow Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>WholeRow<TRow,TForm>.Pick(BinaryPrimitives.ReadInt32LittleEndian(key),rest);
    public static TItem DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>TPick.Pick(BinaryPrimitives.ReadInt32LittleEndian(key),rest);
}
internal interface IStore<TRow>:IDisposable{
    void Add(TRow[] rows);
    void Update(int[] keys,int amount);
    long Get(int[] keys);
    long Sum();
    TRow[] All();
}
/// <summary>手書き。表だけを使う(記録なし)。A は読むたびに行を全部作り、B は合計のとき Amount だけを読む。</summary>
internal sealed class Manual<TRow,TItem,TForm,TPick>(Func<TItem,int> amount):IStore<TRow> where TForm:struct,IForm<TRow> where TPick:struct,IPick<TRow,TItem>{
    private readonly Store store=Store.CreateMemory(new StoreLimits{MemoryBytes=1L<<30});
    private RowTable<int,TRow,TItem,FormRow<TRow,TItem,TForm,TPick>,RangeLock>? opened;
    private RowTable<int,TRow,TItem,FormRow<TRow,TItem,TForm,TPick>,RangeLock> Table=>this.opened??=StoreExtensions.CreateTable<int,TRow,TItem,FormRow<TRow,TItem,TForm,TPick>,RangeLock>(this.store,"rows",0,PrefetchMode.Auto);
    public void Add(TRow[] rows){
        var use=this.Table.Begin(true,true);
        try{
            foreach(var row in rows){this.Table.Put(use,TForm.Id(in row),row);}
        }finally{
            this.Table.End(use);
        }
        this.Table.EnsureScanReserve();
    }
    public void Update(int[] keys,int amount){
        var use=this.Table.Begin(true,true);
        try{
            foreach(var key in keys){
                if(!this.Table.TryGet(use,key,out var row)){throw new KeyNotFoundException(key.ToString());}
                this.Table.Put(use,key,TForm.With(in row,amount));
            }
        }finally{
            this.Table.End(use);
        }
        this.Table.EnsureScanReserve();
    }
    public long Get(int[] keys){
        var sum=0L;
        var use=this.Table.Begin(false);
        try{
            foreach(var key in keys){
                if(!this.Table.TryGet(use,key,out var row)){throw new KeyNotFoundException(key.ToString());}
                sum+=TForm.Amount(in row);
            }
        }finally{
            this.Table.End(use);
        }
        return sum;
    }
    private struct SumStep(Func<TItem,int> amount):IStrategy<SumStep,TItem>{
        internal long Value;
        private readonly Func<TItem,int> amount=amount;
        public static bool Invoke(ref SumStep self,TItem item){
            self.Value+=self.amount(item);
            return true;
        }
    }
    public long Sum(){
        var step=new SumStep(amount);
        this.Table.IterateSnapshot(ref step);
        return step.Value;
    }
    public TRow[] All(){
        var count=(int)this.Table.Count;
        var rows=new TRow[count];
        var use=this.Table.Begin(false);
        try{
            for(var i=0;i<count;i++){
                if(!this.Table.TryGet(use,i,out var row)){throw new KeyNotFoundException(i.ToString());}
                rows[i]=row;
            }
        }finally{
            this.Table.End(use);
        }
        return rows;
    }
    public void Dispose(){
        this.opened?.Dispose();
        this.store.Dispose();
    }
}
