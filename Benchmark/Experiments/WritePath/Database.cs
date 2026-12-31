using Seamless.Database;
using Seamless.FLinq;
using Seamless.Linq;
using Seamless.Transactions;
[assembly:LinqIntercept(false)]
namespace WritePath{
    /// <summary>比べるときにそろえる行。64バイト。</summary>
    public readonly record struct Row(int Id,int Group,int Kind,int Amount,long A,long B,long C,long D,long E,long F){
        internal static Row Of(int id,int groups)=>new(id,(int)((uint)(id*2654435761L)%(uint)groups),id%8,id%1000,id,1,2,3,4,5);
    }
    /// <summary>表を1つ持つ DB。索引の数だけが違う。</summary>
}
namespace WritePath.Plain{
    internal static partial class DatabaseGenerator;
    public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,Row> Rows=>this.Table<int,Row>(static row=>row.Id);
    }
    [LinqIntercept(true)]public sealed class Queries{
        public static long Group(Database.TypedTransaction read,int group)=>read.Rows.Where(row=>row.Group==group).Select(static row=>(long)row.Amount).Sum();
        public static long Range(Database.TypedTransaction read,int from,int to)=>read.Rows.Where(row=>row.Group>=from&&row.Group<to).Select(static row=>(long)row.Amount).Sum();
        public static long Key(Database.TypedTransaction read,int id)=>read.Rows.Where(row=>row.Id==id).Select(static row=>(long)row.Amount).Sum();
    }
}
namespace WritePath.Index1{
    public readonly record struct Indexed(int Id,[property:Index]int Group,int Kind,int Amount,long A,long B,long C,long D,long E,long F);
    internal static partial class DatabaseGenerator;
    public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,Indexed> Rows=>this.Table<int,Indexed>(static row=>row.Id);
    }
    [LinqIntercept(true)]public sealed class Queries{
        public static long Group(Database.TypedTransaction read,int group)=>read.Rows.Where(row=>row.Group==group).Select(static row=>(long)row.Amount).Sum();
        public static long Range(Database.TypedTransaction read,int from,int to)=>read.Rows.Where(row=>row.Group>=from&&row.Group<to).Select(static row=>(long)row.Amount).Sum();
    }
}
namespace WritePath.Index3{
    public readonly record struct Indexed(int Id,[property:Index]int Group,[property:Index]int Kind,[property:Index]int Amount,long A,long B,long C,long D,long E,long F);
    internal static partial class DatabaseGenerator;
    public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,Indexed> Rows=>this.Table<int,Indexed>(static row=>row.Id);
    }
}
namespace WritePath.Links{
    internal static partial class DatabaseGenerator;
    /// <summary>外部キーを確かめるだけの DB。</summary>
    public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options);
    namespace Tables{
        public partial struct Parent{
            [Key]public partial int Id{get;}
            public partial long Value{get;}
        }
        public partial struct Child{
            [Key]public partial int Id{get;}
            [ForeignKey<Parent>]public partial int ParentId{get;}
            public partial long Value{get;}
        }
    }
}
namespace WritePath.Cascades{
    internal static partial class DatabaseGenerator;
    /// <summary>親を消すと子も消える DB。</summary>
    public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options);
    namespace Tables{
        public partial struct Parent{
            [Key]public partial int Id{get;}
            public partial long Value{get;}
        }
        public partial struct Child{
            [Key]public partial int Id{get;}
            [ForeignKey<Parent>(OnDelete=ForeignKeyAction.Cascade)]public partial int ParentId{get;}
            public partial long Value{get;}
        }
    }
}
