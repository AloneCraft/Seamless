using Seamless.Collections.Tsavorite;
using Seamless.FLinq;
using IntSet=Seamless.Collections.Tsavorite.HashSet<int>;
using Row=(int Key,int Sum,double Average);

internal sealed class SupplementCases{
    public static void Run(IntSet values,int[] input,int iterations){
        var calls=new SupplementCases();
        Verify(input,calls.Sum(values),calls.Local(values),calls.FixedKeys(values),calls.BiasedKeys(values),calls.ResultSelector(values));
        int scalar=0;
        Row[] rows=[];
        Sample.Measure("Sum",()=>scalar=calls.Sum(values),iterations,7,3);
        Sample.Measure("Local_Reuse",()=>scalar=calls.Local(values),iterations,7,3);
        Sample.Measure("GroupBy_Select_Equal",()=>rows=calls.FixedKeys(values),iterations,7,3);
        Sample.Measure("GroupBy_Select_Biased",()=>rows=calls.BiasedKeys(values),iterations,7,3);
        Sample.Measure("GroupBy_Result_Selector",()=>rows=calls.ResultSelector(values),iterations,7,3);
        GC.KeepAlive(scalar);
        GC.KeepAlive(rows);
    }

    [LinqIntercept(false)]
    private static void Verify(int[] input,int sum,int local,Row[] equal,Row[] biased,Row[] resultSelector){
        if(sum!=input.Sum()||local!=input.Sum(static x=>(x&15)*(x&15)+(x&15)*(x&15))){
            throw new InvalidOperationException("The scalar aggregates differ from System.Linq.");
        }
        VerifyGroups(input,static x=>x&15,equal);
        VerifyGroups(input,static x=>x<768?0:x,biased);
        VerifyGroups(input,static x=>x&15,resultSelector);
    }

    [LinqIntercept(false)]
    private static void VerifyGroups(int[] input,Func<int,int> key,Row[] actual){
        var expected=input.GroupBy(key).Select(g=>(Key:g.Key,Sum:g.Sum(),Average:g.Average())).OrderBy(x=>x.Key);
        if(!actual.OrderBy(x=>x.Key).SequenceEqual(expected)){
            throw new InvalidOperationException("The group aggregates differ from System.Linq.");
        }
    }

    [LinqIntercept(true)]
    private int Sum(IntSet values)=>values.AsEnumerable().Sum();

    [LinqIntercept(true)]
    private int Local(IntSet values)=>values.Sum(x=>(x&15)*(x&15)+(x&15)*(x&15));

    [LinqIntercept(true)]
    private Row[] FixedKeys(IntSet values)=>values.AsEnumerable().GroupBy(x=>x&15)
        .Select(g=>new{g.Key,Sum=g.Sum(),Average=g.Average()})
        .Select(x=>(x.Key,x.Sum,x.Average)).ToArray();

    [LinqIntercept(true)]
    private Row[] BiasedKeys(IntSet values)=>values.AsEnumerable().GroupBy(x=>x<768?0:x)
        .Select(g=>new{g.Key,Sum=g.Sum(),Average=g.Average()})
        .Select(x=>(x.Key,x.Sum,x.Average)).ToArray();

    [LinqIntercept(true)]
    private Row[] ResultSelector(IntSet values)=>values.AsEnumerable()
        .GroupBy(x=>x&15,(key,g)=>new{Key=key,Sum=g.Sum(),Average=g.Average()})
        .Select(x=>(x.Key,x.Sum,x.Average)).ToArray();
}
