using Seamless.Transactions;
namespace PartitionedTable;

internal static partial class Program{
    /// <summary>同じ変更を試作と今の製品の表へ流し、保存・開き直しを挟んで中身が一致することを確かめる。</summary>
    private static async Task CompareWithProduct(string root){
        foreach(var mode in new[]{TransactionConcurrencyMode.Exclusive,TransactionConcurrencyMode.Optimistic}){
            var ours=NewDirectory(root,mode+"-partitioned");var theirs=NewDirectory(root,mode+"-product");var random=new Random(17);long next=1;var checks=0;
            var first=await PartitionedBackend.OpenAsync(ours);var second=ProductBackend.Open(theirs,mode,4);
            for(var round=0;round<240;round++){
                var rows=new Dictionary<long,Account>();var removed=new List<long>();var count=random.Next(1,60);if(round%30==0){count=1500;}
                for(var index=0;index<count;index++){long id=random.Next(4000);if(random.Next(4)==0){if(!rows.ContainsKey(id)){removed.Add(id);}}else if(!removed.Contains(id)){rows[id]=NewAccount(id,next++);}}
                await first.Write([..rows.Values],removed);await second.Write([..rows.Values],removed);
                if(round%25==24){await first.Save();await second.Save();}
                if(round%80==79){await first.DisposeAsync();await second.DisposeAsync();first=await PartitionedBackend.OpenAsync(ours);second=ProductBackend.Open(theirs,mode,4);}
                if(round%20==19){
                    var left=await first.Snapshot();var right=await second.Snapshot();Require(left.Count==right.Count&&left.All(pair=>right.TryGetValue(pair.Key,out var row)&&row==pair.Value),mode+": "+round+"回目の中身が違う");
                    var sum=await second.Scan(4);var own=await first.Scan(4);Require(own.Rows==sum.Rows&&own.Balance==sum.Balance&&own.Characters==sum.Characters&&await first.SumBalance(1)==sum.Balance,"集計が違う");checks++;
                }
            }
            await first.DisposeAsync();await second.DisposeAsync();Console.WriteLine($"合格: 今の製品の表({mode})と {checks} 回の照合が一致");
        }
    }
}
