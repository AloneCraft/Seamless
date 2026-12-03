using System.Runtime.Loader;

namespace Seamless.Database.Transactions.Tests;

public sealed partial class DatabaseTransactionExpansionTests{
    [Fact]
    public void FlinqJoinNullKeysGeneratedRouteKeepsOrderAndMultiplicity(){
        const string methods="""
            public (int,int)[] ScalarJoin(){
                (int Value,int? Key)[] left=[(90,null),(10,7),(10,7),(91,8)];
                (int Value,int? Key)[] right=[(92,null),(20,7),(21,7)];
                return left.Join(right,static l=>l.Key,static r=>r.Key,static (l,r)=>(l.Value,r.Value)).ToArray();
            }
            public (int,int)[] TupleJoin(){
                (int Value,(int,int?) Key)[] left=[(10,(7,null)),(10,(7,null)),(11,(7,42)),(91,(8,null))];
                (int Value,(int,int?) Key)[] right=[(20,(7,null)),(21,(7,null)),(22,(7,42))];
                return left.Join(right,static l=>l.Key,static r=>r.Key,static (l,r)=>(l.Value,r.Value)).ToArray();
            }
            public (int,int)[] NullableTupleJoin(){
                (int Value,(int,int?)? Key)[] left=[(90,null),(10,(7,null)),(10,(7,null)),(11,(7,42)),(91,(8,null))];
                (int Value,(int,int?)? Key)[] right=[(92,null),(20,(7,null)),(21,(7,null)),(22,(7,42))];
                return left.Join(right,static l=>l.Key,static r=>r.Key,static (l,r)=>(l.Value,r.Value)).ToArray();
            }
            """;
        var source="using System.Linq;using Seamless.FLinq;namespace NullableJoinCase;"+
            "[LinqIntercept(true)]public sealed class Reader{"+methods+"}"+
            "[LinqIntercept(false)]public sealed class Reference{"+methods+"}"+"""
            public sealed class Router{
                public (int,int)[] ScalarJoin()=>new Reader().ScalarJoin();
                public (int,int)[] TupleJoin()=>new Reader().TupleJoin();
                public (int,int)[] NullableTupleJoin()=>new Reader().NullableTupleJoin();
            }
            """;
        var (output,generated)=Generate(source,"NullableJoinCase",debug:false);
        using var image=new MemoryStream();
        var emitted=output.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        image.Position=0;
        var load=new AssemblyLoadContext("nullable-join-"+Guid.NewGuid(),isCollectible:true);
        load.Resolving+=static(_,name)=>AssemblyLoadContext.Default.LoadFromAssemblyName(name);
        try{
            var assembly=load.LoadFromStream(image);
            var router=assembly.GetType("NullableJoinCase.Router",true)!;
            var reference=assembly.GetType("NullableJoinCase.Reference",true)!;
            var actual=Activator.CreateInstance(router);
            var control=Activator.CreateInstance(reference);
            (int,int)[] scalar=[(10,20),(10,21),(10,20),(10,21)];
            (int,int)[] tuple=[..scalar,(11,22)];
            foreach(var name in new[]{"ScalarJoin","TupleJoin","NullableTupleJoin"}){
                Assert.Contains(generated,text=>text.Contains("OptimizedLinq_"+name+"_",StringComparison.Ordinal));
                var expected=name=="ScalarJoin"?scalar:tuple;
                Assert.Equal(expected,Assert.IsType<(int,int)[]>(CompiledFixtureCall.Invoke(reference.GetMethod(name)!,control,[])));
                Assert.Equal(expected,Assert.IsType<(int,int)[]>(CompiledFixtureCall.Invoke(router.GetMethod(name)!,actual,[])));
            }
        }finally{load.Unload();}
    }
}
