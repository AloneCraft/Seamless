using Seamless.FLinq;
using Seamless.Linq;
using Enumerable=System.Linq.Enumerable;
using IntSet=Seamless.Collections.Tsavorite.HashSet<int>;

internal sealed class BranchCases{
    public static void Run(IntSet values,int[] input,int iterations){
        var calls=new BranchCases();
        var expected=Reference(input);
        Validate(expected,calls.Independent(values));
        Validate(expected,calls.Buffered(values));
        Validate(expected,calls.Direct(values));
        (int[] Left,int[] Right) result=default;
        Sample.Measure("Where_Select_Independent",()=>result=calls.Independent(values),iterations,7,3);
        Sample.Measure("Where_Select_Buffered",()=>result=calls.Buffered(values),iterations,7,3);
        Sample.Measure("Where_Select_Direct",()=>result=calls.Direct(values),iterations,7,3);
        GC.KeepAlive(result);
    }

    [LinqIntercept(false)]
    private static (int[] Left,int[] Right) Reference(int[] input){
        var eligible=Enumerable.Where(input,static x=>x>512);
        return (Enumerable.Select(eligible,static x=>x+1).Order().ToArray(),
            Enumerable.Select(eligible,static x=>x*2).Order().ToArray());
    }

    [LinqIntercept(false)]
    private static void Validate((int[] Left,int[] Right) expected,(int[] Left,int[] Right) actual){
        if(!actual.Left.Order().SequenceEqual(expected.Left)||!actual.Right.Order().SequenceEqual(expected.Right)){
            throw new InvalidOperationException("The two projections differ from the reference.");
        }
    }

    [LinqIntercept(true)]
    private (int[],int[]) Independent(IntSet values){
        var left=values.Where(x=>x>512).Select(x=>x+1).ToArray();
        var firstResult=left;
        var right=values.Where(x=>x>512).Select(x=>x*2).ToArray();
        return (firstResult,right);
    }

    [LinqIntercept(true)]
    private (int[],int[]) Buffered(IntSet values){
        var left=values.Where(x=>x>512).Select(x=>checked(x+1)).ToArray();
        var right=values.Where(x=>x>512).Select(x=>x*2).ToArray();
        return (left,right);
    }

    internal (int[],int[]) RunBuffered(IntSet values)=>this.Buffered(values);

    [LinqIntercept(true)]
    private (int[],int[]) Direct(IntSet values){
        var left=values.Where(x=>x>512).Select(x=>x+1).ToArray();
        var right=values.Where(x=>x>512).Select(x=>x*2).ToArray();
        return (left,right);
    }
}
