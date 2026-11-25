using Seamless.Collections.Tsavorite;
using Seamless.FLinq;
using Seamless.Linq;

internal sealed class RandomScenarioMethods{
    public static int Calls;

    [LinqIntercept(false)]
    public static bool Observe(int value,int boundary){Calls++;return value>boundary;}
    [LinqIntercept(true)]
    public static int[][] Case0(Set<int> values,Set<int> other){
        var left=values.Where(x=>x>28).Select(x=>x+1).ToArray();
        var right=values.Where(x=>x>28).Select(x=>x*2).ToArray();
        return new[]{left,right};
    }

    [LinqIntercept(true)]
    public static int[][] Case1(Set<int> values,Set<int> other){
        var left=values.Where(x=>x>19).Select(x=>checked(x+3)).ToArray();
        var right=values.Where(x=>x>19).Select(x=>x*2).ToArray();
        return new[]{left,right};
    }

    [LinqIntercept(true)]
    public static int[][] Case2(Set<int> values,Set<int> other){
        var left=values.Where(x=>Observe(x,5).NoHoist).Select(x=>x+1).ToArray();
        var right=values.Where(x=>Observe(x,5).NoHoist).Select(x=>x*2).ToArray();
        return new[]{left,right};
    }

    [LinqIntercept(true)]
    public static int[][] Case3(Set<int> values,Set<int> other){
        var left=values.Where(x=>x>31).Select(x=>x+3).ToArray();
        var right=values.Where(x=>x>32).Select(x=>x*3).ToArray();
        return new[]{left,right};
    }

    [LinqIntercept(true)]
    public static int[][] Case4(Set<int> values,Set<int> other){
        var left=values.Where(x=>x>26).Select(x=>x+3).ToArray();
        var right=other.Where(x=>x>26).Select(x=>x*2).ToArray();
        return new[]{left,right};
    }

    [LinqIntercept(true)]
    public static (int Key,int Sum,double Average)[] Case5(global::Seamless.Collections.Tsavorite.HashSet<int> values)=>
        values.AsEnumerable().GroupBy(x=>x&15)
            .Select(g=>new{g.Key,Sum=g.Sum(),Average=g.Average()})
            .Select(row=>(row.Key,row.Sum,row.Average)).ToArray();
}
