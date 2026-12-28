using System.Reflection;
using System.Runtime.Loader;
using Seamless.Transactions;
namespace Seamless.Database.Transactions.Tests;

public sealed partial class DatabaseTransactionExpansionTests{
    // 位置で要素を選ぶ問い合わせは、取引の終端を使えない形では元の LINQ のまま残す。どちらでも値とラムダを呼ぶ順序は変わらない。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PositionalTerminalsKeepLinqValuesAndCallbacks(bool versioned){
        const string methods="""
            private static int Note(global::System.Collections.Generic.List<int> trace,int value,int phase){trace.Add(phase*10000+value);return value;}
            public decimal JoinLastWhere(Tx tx,List<int> trace,int take)=>tx.Accounts.Join(tx.Accounts,static row=>row.Id%3,static row=>row.Id%3,static(left,right)=>left.Id*10+right.Id).Last(static value=>value%3==0);
            public decimal JoinTracedLastWhere(Tx tx,List<int> trace,int take)=>tx.Accounts.Join(tx.Accounts,static row=>row.Id%3,static row=>row.Id%3,(left,right)=>Note(trace,left.Id*10+right.Id,1)).LastOrDefault(value=>Note(trace,value,2)%3==0);
            public decimal JoinProjectedSkipFirst(Tx tx,List<int> trace,int take)=>tx.Accounts.Join(tx.Accounts,static row=>row.Id%3,static row=>row.Id%3,(left,right)=>Note(trace,left.Id*10+right.Id,1)).Select(value=>Note(trace,value+1,2)).Skip(1).First();
            public decimal JoinRange(Tx tx,List<int> trace,int take)=>tx.Accounts.Join(tx.Accounts,static row=>row.Id%3,static row=>row.Id%3,(left,right)=>Note(trace,left.Id*10+right.Id,1)).Take(1..3).Sum();
            public decimal GroupKeyFirst(Tx tx,List<int> trace,int take)=>tx.Accounts.GroupBy(row=>Note(trace,row.Id%3,1)).Select(static group=>group.Key).First();
            public decimal SelectElement(Tx tx,List<int> trace,int take)=>tx.Accounts.Select(row=>Note(trace,row.Id,1)).ElementAt(1);
            public decimal SelectAppendLast(Tx tx,List<int> trace,int take)=>tx.Accounts.Select(row=>Note(trace,row.Id,1)).Append(7).Last();
            public decimal OrderSelectLast(Tx tx,List<int> trace,int take)=>tx.Accounts.OrderBy(static row=>row.Balance%5).Select(row=>Note(trace,row.Id,1)).Last();
            public decimal OrderFirstWhere(Tx tx,List<int> trace,int take)=>tx.Accounts.Select(row=>Note(trace,row.Id,1)).OrderBy(value=>Note(trace,value%4,2)).First(static value=>value%3==0);
            public decimal SkipSum(Tx tx,List<int> trace,int take)=>tx.Accounts.Select(row=>Note(trace,row.Id,1)).Skip(2).Sum();
            """;
        // FLinqは利用者メソッドへのC#呼出しをinterceptする。reflectionで呼ぶのはRouterだけとする。
        var wrappers=string.Join("",global::System.Text.RegularExpressions.Regex.Matches(methods,@"public decimal (\w+)\(").Select(static match=>"public decimal "+match.Groups[1].Value+"(Tx tx,List<int> trace,int take)=>new Reader()."+match.Groups[1].Value+"(tx,trace,take);"));
        var source="using System;using System.Linq;using System.Collections.Generic;using Seamless.FLinq;using static Seamless.Linq.ExpressionEvaluationExtensions;using Tx=Seamless.Database.Transactions.Tests.BankDatabase.TypedTransaction;namespace PositionalCase;[LinqIntercept(true)]public sealed class Reader{"+methods+"}[LinqIntercept(false)]public sealed class Reference{"+methods+"}public sealed class Router{"+wrappers+"}";
        var debug=false;
#if DEBUG
        debug=true;
#endif
        var(output,_)=Generate(source,"PositionalCase",debug,generatedEvidencePath:Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"transaction-positional-"+versioned+".g.cs"));
        Assert.DoesNotContain(output.GetDiagnostics(),static diagnostic=>diagnostic.Id=="CS0162");
        using var image=new MemoryStream();var emitted=output.Emit(image);Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));image.Position=0;
        var load=new AssemblyLoadContext("positional-case-"+Guid.NewGuid(),isCollectible:true);load.Resolving+=static(_,name)=>AssemblyLoadContext.Default.LoadFromAssemblyName(name);
        try{
            var assembly=load.LoadFromStream(image);var reader=assembly.GetType("PositionalCase.Router")!;var reference=assembly.GetType("PositionalCase.Reference")!;var actual=Activator.CreateInstance(reader);var expected=Activator.CreateInstance(reference);
            var options=DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=65536,MemorySize=65536,MaximumQueryWorkers=2};
            if(versioned){options=options with{TransactionConcurrency=TransactionConcurrencyMode.Optimistic,TransactionHistory=new(){MaxRetainedMemoryBytes=65536,MaxRetainedStorageBytes=0,MaxMetadataBytes=524288,MaintenanceReserveMemoryBytes=65536,MaintenanceReserveStorageBytes=0,MaintenanceWaitTimeout=TimeSpan.FromSeconds(5)}};}
            using var db=new BankDatabase(options);await using(var seed=await db.BeginTransactionAsync()){for(var id=0;id<9;id++){seed.Accounts.Insert(new(id,100+id));}await seed.CommitAsync();}
            foreach(var empty in new[]{false,true}){
                await using var tx=await db.BeginTransactionAsync();tx.Accounts[1]=new(1,77);tx.Accounts.Delete(2);if(empty){foreach(var row in tx.Accounts.ToArray()){tx.Accounts.Delete(row.Id);}}
                foreach(var method in reader.GetMethods(BindingFlags.Public|BindingFlags.Instance|BindingFlags.DeclaredOnly)){
                    foreach(var take in new[]{1}){
                        var a=new List<int>();var e=new List<int>();object? av=null;object? ev=null;Type? ae=null;Type? ee=null;
                        try{ev=CompiledFixtureCall.Invoke(reference.GetMethod(method.Name)!,expected,[tx,e,take]);}catch(TargetInvocationException error){ee=error.InnerException!.GetType();}
                        try{av=CompiledFixtureCall.Invoke(method,actual,[tx,a,take]);}catch(TargetInvocationException error){ae=error.InnerException!.GetType();}
                        Assert.True(Equals(ev,av)&&ee==ae,$"{method.Name}, empty={empty}, take={take}: expected={ev}/{ee}, actual={av}/{ae}");Assert.True(e.SequenceEqual(a),$"{method.Name}, empty={empty}, take={take}: callback order differs. Expected [{string.Join(',',e)}], actual [{string.Join(',',a)}]");
                    }
                }
                await tx.RollbackAsync();
            }
        }finally{load.Unload();}
    }
}
