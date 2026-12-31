using Seamless.Database;
using Seamless.FLinq;
using Seamless.Linq;
namespace QueryExecution;
/// <summary>読む側の表。1行は64バイト。</summary>
public readonly record struct Order(int Id,int Customer,int Kind,int Amount,long A,long B,long C,long D,long E,long F);
/// <summary>引かれる側の表。1行は64バイト。</summary>
public readonly record struct Customer(int Id,int Region,long Credit,long A,long B,long C,long D,long E,long F);
public readonly record struct Named(int Id,int Region,int Amount);
/// <summary>集合の結合は同じ値を1つにまとめるので、行の番号を残す。</summary>
public readonly record struct Value(int Id,long Result);
public readonly record struct Group(int Key,long Total,int Count);
internal static partial class DatabaseGenerator;
public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<int,Order> Orders=>this.Table<int,Order>(static row=>row.Id);
    public Table<int,Customer> Customers=>this.Table<int,Customer>(static row=>row.Id);
}
public static class Views{
    extension(Database.IReader read){
        public global::Seamless.Collections.ISet<Order> LargeOrders=>read.Orders.Where(static row=>row.Amount>=500);
    }
}
/// <summary>調べる8つのクエリ。</summary>
[LinqIntercept(true)]public sealed class Queries{
    public static long Sum(Database.IReader read)=>read.Orders.Where(static row=>row.Amount>=500).Sum(static row=>row.Amount*3L);
    public static Named[] Array(Database.IReader read)=>read.Orders.Where(static row=>row.Amount>=500).Select(static row=>new Named(row.Id,row.Customer,row.Amount)).ToArray();
    public static long Join(Database.IReader read)=>read.Orders.Join(read.Customers,static row=>row.Customer,static row=>row.Id,static(left,right)=>new Value(left.Id,left.Amount*(long)right.Region)).Sum(static row=>row.Result);
    public static long Lookup(Database.IReader read)=>read.Customers.Join(read.Orders,static row=>row.Id,static row=>row.Customer,static(left,right)=>new Value(right.Id,left.Region*(long)right.Amount)).Sum(static row=>row.Result);
    public static Group[] Groups(Database.IReader read)=>read.Orders.GroupBy(static row=>row.Customer).Select(static group=>new Group(group.Key,group.Sum(static row=>(long)row.Amount),group.Count())).ToArray();
    public static Order[] First(Database.IReader read)=>read.Orders.OrderBy(static row=>row.Amount).ThenBy(static row=>row.Id).Take(100).ToArray();
    public static int Distinct(Database.IReader read)=>read.Orders.Select(static row=>row.Customer).Distinct().Count();
    public static long View(Database.IReader read)=>read.LargeOrders.Join(read.Customers,static row=>row.Customer,static row=>row.Id,static(left,right)=>new Value(left.Id,left.Amount*(long)right.Region)).Sum(static row=>row.Result);
}
/// <summary>同じクエリを、取引の型で書いた物。</summary>
[LinqIntercept(true)]public sealed class TransactionQueries{
    public static long Sum(Database.TypedTransaction read)=>read.Orders.Where(static row=>row.Amount>=500).Select(static row=>row.Amount*3L).Sum();
    public static Named[] Array(Database.TypedTransaction read)=>read.Orders.Where(static row=>row.Amount>=500).Select(static row=>new Named(row.Id,row.Customer,row.Amount)).ToArray();
    public static long Join(Database.TypedTransaction read)=>read.Orders.Join(read.Customers,static row=>row.Customer,static row=>row.Id,static(left,right)=>left.Amount*(long)right.Region).Sum();
    public static long Lookup(Database.TypedTransaction read)=>read.Customers.Join(read.Orders,static row=>row.Id,static row=>row.Customer,static(left,right)=>left.Region*(long)right.Amount).Sum();
    public static Group[] Groups(Database.TypedTransaction read)=>read.Orders.GroupBy(static row=>row.Customer).Select(static group=>new Group(group.Key,group.Sum(static row=>(long)row.Amount),group.Count())).ToArray();
    public static Order[] First(Database.TypedTransaction read)=>read.Orders.OrderBy(static row=>row.Amount).ThenBy(static row=>row.Id).Take(100).ToArray();
    public static int Distinct(Database.TypedTransaction read)=>read.Orders.Select(static row=>row.Customer).Distinct().Count();
    public static long View(Database.TypedTransaction read)=>read.Orders.Where(static row=>row.Amount>=500).Join(read.Customers,static row=>row.Customer,static row=>row.Id,static(left,right)=>left.Amount*(long)right.Region).Sum();
}
