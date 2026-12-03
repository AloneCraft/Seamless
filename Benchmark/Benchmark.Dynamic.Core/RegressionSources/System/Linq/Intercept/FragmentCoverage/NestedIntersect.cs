namespace Test.System.Linq.Intercept.FragmentCoverage;

public sealed class NestedIntersect{
    [Fact,Trait("Category","Unit")]
    public void NullArrayValidationMatchesSystemLinq(){
        int[] values=[1,3,3,5];
        AssertException(values,null);
        AssertException(null,values);
        AssertException(null,null);

        static void AssertException(int[]? left,int[]? right){
            var expected=Assert.Throws<ArgumentNullException>(()=>{_=RunSystem(left!,right!);});
            var actual=Assert.Throws<ArgumentNullException>(()=>{_=RunFLinq(left!,right!);});
            Assert.Equal(expected.ParamName,actual.ParamName);
        }
    }

    [global::Seamless.FLinq.LinqIntercept(true)]
    private static global::System.Collections.Generic.HashSet<int> RunFLinq(int[] left,int[] right)=>left.Intersect(right.Intersect(left)).ToHashSet();

    [global::Seamless.FLinq.LinqIntercept(false)]
    private static global::System.Collections.Generic.HashSet<int> RunSystem(int[] left,int[] right)=>left.Intersect(right.Intersect(left)).ToHashSet();
}

