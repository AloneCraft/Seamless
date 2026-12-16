using Seamless.Management;

namespace Management.Tests;

public sealed class CSharpTypeCompletionTests(Xunit.Abstractions.ITestOutputHelper output){
    [Fact]public void DifferentGenericAritiesRemainSelectable(){
        var names=new[]{"Sample.Container","Sample.Container<T>","Sample.Container<K,V>"};
        foreach(var order in new[]{names,names.Reverse().ToArray()}){
            var completion=new CSharpTypeCompletion(order);
            var items=completion.Complete("Sample.Cont",11);
            Assert.Equal(new[]{"Container","Container<K,V>","Container<T>"},items.Select(item=>item.InsertText));
        }
    }
    [Fact]public void ExistingArgumentsOnlyReplaceTheInnermostParameterList(){
        var completion=new CSharpTypeCompletion(["Sample.Box<T>.Nested<U>"]);
        const string source="Nest<int>";
        var item=Assert.Single(completion.Complete(source,4),item=>item.Label.StartsWith("Nested<U>",StringComparison.Ordinal));
        Assert.Equal("global::Sample.Box<T>.Nested<int>",source[..item.Start]+item.InsertText+source[(item.Start+item.Length)..]);
    }
    [Fact]public void NestedTypesRespectTheArityOfTheirContainingType(){
        var completion=new CSharpTypeCompletion(["Sample.Box.One","Sample.Box<T>.Two","Sample.Box<T,U>.Three"]);
        foreach(var (source,expected) in new[]{("Sample.Box.","One"),("Sample.Box<int>.","Two"),
            ("Sample.Box<(int,int)>.","Two"),("Sample.Box<int[,],string>.","Three"),("Sample.Box<List<int>,string>.","Three")}){
            Assert.Equal(expected,Assert.Single(completion.Complete(source,source.Length)).InsertText);
        }
    }
    [Fact]public void MultipleMatchesAreBoundedAndStable(){
        var names=Enumerable.Range(0,2000).Select(i=>$"Sample.ZzCustomer{i:D4}").Reverse().ToArray();
        var completion=new CSharpTypeCompletion(names);
        var expected=names.Reverse().Take(100).ToArray();
        var cases=new[]{"ZzCus","Sample.ZzCus","ZzNoSuchCustomer","global::System.Collections.Generic.Li"};
        foreach(var text in cases){
            var items=completion.Complete(text,text.Length);
            if(text=="ZzCus"){Assert.Equal(expected,items.Select(item=>item.InsertText[8..]));}
            if(text=="Sample.ZzCus"){Assert.Equal(expected,items.Select(item=>"Sample."+item.InsertText));}
            if(text=="ZzNoSuchCustomer"){Assert.Empty(items);}
            Assert.Equal(items,completion.Complete(text,text.Length));
        }
        if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_TYPE_COMPLETION")=="1"){
            for(var pass=0;pass<3;pass++){
                foreach(var text in cases){
                    ManagerMeasurement.Sample(output,"TYPES",text,names.Length,200,()=>completion.Complete(text,text.Length));
                }
                Array.Reverse(cases);
            }
        }
        var start=GC.GetAllocatedBytesForCurrentThread();
        var matches=completion.Complete("Sample.ZzCus",12);
        var bytes=GC.GetAllocatedBytesForCurrentThread()-start;
        Assert.Equal(100,matches.Length);
        Assert.True(bytes<32768,$"100 of 2000 candidates: {bytes} B");
    }
    [Fact]
    public void CommonTypesAppearFirstAndKeepTheirOrderWhenFiltered(){
        var completion=new CSharpTypeCompletion(["global::Sample.Row",..CSharpTypeCompletion.CommonTypes.Reverse()]);
        Assert.Equal(new[]{"int","string","bool","long","decimal","double","DateTime","Guid"},
            completion.Complete("",0,all:true).Take(8).Select(item=>item.InsertText));
        Assert.Equal(new[]{"decimal","double","DateTime","DateTimeOffset","DateOnly"},
            completion.Complete("d",1).Take(5).Select(item=>item.InsertText));
        Assert.Contains(completion.Complete("Sample.",7),item=>item.InsertText=="Row");
    }
    [Fact]public void GlobalRootShowsNamespacesAndRealGlobalTypes(){
        var completion=new CSharpTypeCompletion(["int","string","Guid","global::RootType","global::Sample.Tables.Row"]);
        var items=completion.Complete("global::",8);
        Assert.Contains(items,item=>item.Label=="System"&&item.IsNamespace&&item.InsertText=="System.");
        Assert.Contains(items,item=>item.Label=="RootType"&&!item.IsNamespace);
        Assert.DoesNotContain(items,item=>item.Label is "int" or "string" or "Guid");
    }
    [Fact]public void QualifiedGenericTypesAreShallowAndKeepTypeParameters(){
        var completion=new CSharpTypeCompletion([]);
        const string source="global::System.Collections.Generic.";
        var items=completion.Complete(source,source.Length);
        Assert.Contains(items,item=>item.Label=="List<T>"&&item.InsertText=="List<T>"&&!item.IsNamespace);
        Assert.Contains(items,item=>item.Label=="HashSet<T>");
        Assert.Single(items,item=>item.Label=="Dictionary<TKey,TValue>");
        Assert.DoesNotContain(items,item=>item.Label.Contains("System.Collections.Generic.",StringComparison.Ordinal));
    }
    [Fact]public void ATypeArgumentAndTheIdentifierRightOfTheCaretAreReplacedIndependently(){
        var completion=new CSharpTypeCompletion([]);
        const string source="global::System.Collections.Generic.List<global::System.Str>";
        var caret=source.LastIndexOf('>');
        var item=Assert.Single(completion.Complete(source,caret),item=>item.Label=="String");
        Assert.Equal("global::System.Collections.Generic.List<global::System.String>",source[..item.Start]+item.InsertText+source[(item.Start+item.Length)..]);
        const string middle="global::System.Colllections.Generic.List<int>";
        var position=middle.IndexOf("Coll",StringComparison.Ordinal)+4;
        var space=Assert.Single(completion.Complete(middle,position),item=>item.Label=="Collections");
        Assert.Equal("global::System.Collections.Generic.List<int>",middle[..space.Start]+space.InsertText+middle[(space.Start+space.Length)..]);
    }
    [Fact]public void SourceAndNestedGenericTypesParticipateInCompletion(){
        var completion=new CSharpTypeCompletion(["int","global::Sample.Box<T>","global::Sample.Box<T>.Nested<U>"]);
        const string source="global::Sample.Box<int>.";
        Assert.Contains(completion.Complete(source,source.Length),item=>item.Label=="Nested<U>"&&!item.IsNamespace);
        var bare=Assert.Single(completion.Complete("Nest",4),item=>item.Label.StartsWith("Nested<U>",StringComparison.Ordinal));
        Assert.Equal("global::Sample.Box<T>.Nested<U>",bare.InsertText);
    }
    [Fact]public void ReferenceMetadataHonorsTheFriendAssemblyWithoutExecutingIt(){
        var path=typeof(Seamless.Management.Components.コマンド登録<>).Assembly.Location;
        var publicTypes=CSharpTypeCompletion.ReadMetadataTypes([path]);
        Assert.DoesNotContain("Seamless.Management.Components.CSharpHighlighting",publicTypes);
        var accessible=CSharpTypeCompletion.ReadMetadataTypes([path],typeof(CSharpTypeCompletionTests).Assembly.GetName());
        Assert.Contains("Seamless.Management.Components.CSharpHighlighting",accessible);
    }
}
