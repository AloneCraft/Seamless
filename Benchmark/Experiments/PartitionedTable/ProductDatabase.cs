using Seamless.Database;
using Seamless.FLinq;
[assembly:LinqIntercept(false)]
namespace PartitionedTable;

internal static partial class DatabaseGenerator;
/// <summary>比較相手。今の製品の表をそのまま使う。</summary>
public sealed partial class ProductDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<long,Account> Accounts=>this.Table<long,Account>(static row=>row.Id);
}
