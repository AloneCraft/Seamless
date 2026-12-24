using Seamless.Management;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class QueryPlanAvailability{
    [Theory]
    [InlineData("",null,new[]{0})]
    [InlineData("Sales",null,new[]{0})]
    [InlineData("","Union",new[]{1,2,3})]
    [InlineData("Sales","Union",new[]{1,2,3})]
    [InlineData("","Intersect",new[]{2})]
    [InlineData("","Except",new[]{1})]
    public void StandaloneViewExecutesThePublishedOptimizedIterator(string schema,string? setOperator,int[] expected){
        VerifyView(schema,type=>setOperator is null
            ?"return q.Items.Select(row=>new "+type+"(row.Id%1));"
            :"return q.Items.Select(row=>new "+type+"(row.Id))."+setOperator+"(q.Other.Select(row=>new "+type+"(row.Id)));",
            expected,requiredOperator:setOperator??"Select");
    }

    [Theory]
    [InlineData("q.Items.Where(x=>x.Id>1).Select(x=>new {Row}(x.Id))",new[]{2})]
    [InlineData("q.Items.SelectMany(x=>new[]{x.Id,x.Id+1}).Select(x=>new {Row}(x))",new[]{1,2,3})]
    [InlineData("q.Items.SelectMany(x=>new[]{x.Id,x.Id+1},(x,y)=>new {Row}(x.Id+y))",new[]{2,3,4,5})]
    [InlineData("q.Items.Join(q.Other,x=>x.Id,y=>y.Id,(x,y)=>new {Row}(x.Id+y.Id))",new[]{4})]
    [InlineData("q.Items.LeftJoin(q.Other,x=>x.Id,y=>y.Id,(x,y)=>new {Row}(x.Id+y.Id))",new[]{1,4})]
    [InlineData("q.Items.RightJoin(q.Other,x=>x.Id,y=>y.Id,(x,y)=>new {Row}(x.Id+y.Id))",new[]{3,4})]
    [InlineData("q.Items.GroupJoin(q.Other,x=>x.Id,y=>y.Id,(x,ys)=>new {Row}(x.Id*10+ys.Count()))",new[]{10,21})]
    [InlineData("q.Items.GroupBy(x=>x.Id%2).Select(g=>new {Row}(g.Key))",new[]{0,1})]
    [InlineData("q.Items.GroupBy(x=>x.Id%2,x=>x.Id*10).Select(g=>new {Row}(g.Sum()))",new[]{10,20})]
    [InlineData("q.Items.GroupBy(x=>x.Id%2,(k,rows)=>new {Row}(k*10+rows.Count()))",new[]{1,11})]
    [InlineData("q.Items.GroupBy(x=>x.Id%2,x=>x.Id*10,(k,vals)=>new {Row}(k+vals.Sum()))",new[]{11,20})]
    [InlineData("q.Items.CountBy(x=>x.Id%2).Select(g=>new {Row}(g.Key*10+g.Value))",new[]{1,11})]
    [InlineData("q.Items.IntersectBy(q.Other.Select(x=>x.Id),x=>x.Id).Select(x=>new {Row}(x.Id))",new[]{2})]
    [InlineData("q.Items.ExceptBy(q.Other.Select(x=>x.Id),x=>x.Id).Select(x=>new {Row}(x.Id))",new[]{1})]
    [InlineData("q.Items.Where(x=>x.Id<0).DefaultIfEmpty().Select(x=>new {Row}(x.Id))",new[]{0})]
    [InlineData("q.Items.Where(x=>x.Id<0).Select(x=>new {Row}(x.Id)).DefaultIfEmpty(new {Row}(9))",new[]{9})]
    [InlineData("q.Items.Select(x=>new {Row}(0)).Distinct()",new[]{0})]
    public void BuiltInSetExtensionsReturnTheirExpectedRows(string expression,int[] expected){
        VerifyView("",type=>"return "+expression.Replace("{Row}",type,StringComparison.Ordinal)+";",expected);
    }

    private static void VerifyView(string schema,Func<string,string> body,int[] expected,string? requiredOperator=null){
        var definition=Designer.EmptyManagedDatabase("optimized-view","SourcePlans");
        if(schema.Length>0){definition=Designer.AddSchema(definition,schema);}
        definition=Designer.Apply(definition,new("Items",schema,[new("Id","int",true)],[]));
        definition=Designer.Apply(definition,new("Other",schema,[new("Id","int",true)],[]));
        definition=Designer.CreateStarterView(definition,"Value",schema,body);
        definition=Designer.CreateStarterView(definition,"Empty","",type=>"return global::Seamless.Linq.Set.Empty<"+type+">();");
        var prefix=schema.Length==0?"db.":"db."+schema+".";
        definition=definition with{Source=definition.Source with{Files=[..definition.Source.Files,new("Seed.cs",
            "namespace SourcePlans; public static class Seed{public static void Add(global::"+definition.EntryType+" db){"+prefix+"Items.Insert(new(new(1)));"+
            prefix+"Items.Insert(new(new(2)));"+prefix+"Other.Insert(new(new(2)));"+prefix+"Other.Insert(new(new(3)));}}")]}};
        var compiler=new Seamless.Management.Server.RuntimeCompiler();
        using var compiled=compiler.Compile(definition.Source);
        var errors=compiled.Result.Diagnostics.Where(item=>item.Severity=="Error").ToArray();
        Assert.True(errors.Length==0,string.Join("\n",errors.Select(error=>{
            var source=definition.Source.Files.FirstOrDefault(file=>file.Path==error.Path)?.Text;
            var fragment=source is not null&&error.Start>=0&&error.Length>0&&error.Start<=source.Length-error.Length
                ?" `"+source.Substring(error.Start,error.Length).ReplaceLineEndings(" ")+"`":"";
            return $"{error.Code} {error.Path}@{error.Start}+{error.Length}{fragment} {error.Message}";
        })));
        var path=schema.Length==0?"Value":schema+".Value";
        var plans=Designer.SelectQueryPlans(definition,path,compiled.Result.Plans).Plans;
        if(requiredOperator is not null){
            var selected=Assert.Single(plans);
            Assert.True(selected.StandaloneView);
            Assert.Contains(selected.Nodes,node=>node.Layer=="Original"&&node.Label=="Select");
            Assert.Contains(selected.Nodes,node=>node.Layer=="Original"&&node.Label==requiredOperator);
            Assert.Contains(selected.Nodes,node=>node.Layer=="Selected");
            Assert.Equal("Available",selected.GeneratedCode?.Status);
            if(requiredOperator is "Union" or "Intersect" or "Except"){
                var set=Assert.Single(selected.Nodes,node=>node.Layer=="Selected"&&node.Label==requiredOperator);
                Assert.Equal(2,set.Inputs.Length);
                foreach(var input in set.Inputs){
                    var distinct=Assert.Single(selected.Nodes,node=>node.Id==input);
                    if(distinct.Label=="PipelineEnumerable"){
                        var finalStage=Assert.Single(distinct.Inputs);
                        distinct=Assert.Single(selected.Nodes,node=>node.Id==finalStage);
                    }
                    // 集合演算自身が重複を除く場合は、射影の直後の Distinct が消える。
                    if(distinct.Label=="Distinct"){
                        if(distinct.Properties.TryGetValue("RewriteReason",out var reason)){Assert.Equal("PreserveSetUniqueness",reason);}
                        distinct=Assert.Single(selected.Nodes,node=>node.Id==Assert.Single(distinct.Inputs));
                    }
                    Assert.Contains(distinct.Label,new[]{"Select","Select_selector"});
                }
                var roles=selected.Edges.Where(edge=>edge.Kind=="SelectedReference"&&edge.To==set.Id).Select(edge=>edge.InputRole).ToArray();
                Assert.Contains("second",roles);
                Assert.Contains(set.Kind=="LibraryOperator"?"first":"source",roles);
                if(set.Kind=="LibraryOperator"){
                    Assert.Contains("System.Linq.Enumerable."+requiredOperator,set.Properties["Implementation"]);
                    Assert.NotEmpty(set.OutputType!);
                    var generated=Assert.IsType<GeneratedExecutionCode>(selected.GeneratedCode);
                    GeneratedExecutionCodeValidator.Validate(generated);
                    Assert.Contains("."+requiredOperator+"(",generated.BodyText);
                    Assert.Contains(".Items",generated.BodyText);
                    Assert.Contains(".Other",generated.BodyText);
                    // 融合後に範囲のない演算へ親のコードを割り当てない。記録された対応だけを検証する。
                    foreach(var range in generated.PlanRanges){
                        var node=Assert.Single(selected.Nodes,item=>item.Id==range.NodeId);
                        var fragment=generated.BodyText!.Substring(range.Start,range.Length);
                        if(node.Id==set.Id){Assert.Contains("."+requiredOperator+"(",fragment);}
                        if(node.Properties.GetValueOrDefault("RewriteReason")=="PreserveSetUniqueness"){Assert.EndsWith(".Distinct()",fragment);}
                    }
                    var projections=selected.Nodes.Where(node=>node.Layer=="Original"&&node.Label=="Select")
                        .Select(node=>node.Properties["Expression"]).ToArray();
                    Assert.Contains(projections,item=>item.StartsWith("q.Items.Select",StringComparison.Ordinal));
                    Assert.Contains(projections,item=>item.StartsWith("q.Other.Select",StringComparison.Ordinal));
                }
            }
        }
        Assert.All(plans,plan=>Assert.DoesNotContain("Forwarding is disabled",plan.GeneratedCode?.BodyText??""));
        Assert.Empty(Designer.SelectQueryPlans(definition,"Empty",compiled.Result.Plans).Plans);
        var context=new Seamless.Management.Server.ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            using var database=(Seamless.Database.DatabaseContainer)Activator.CreateInstance(assembly.GetType(definition.EntryType)!,
                [Seamless.Database.DatabaseContainerOptions.InMemory with{IndexSize=1024,PageSize=65536,SegmentSize=1048576,MemorySize=1048576}])!;
            using(var write=database.BeginTransaction()){
                CompiledFixtureCall.Invoke(assembly.GetType("SourcePlans.Seed")!.GetMethod("Add")!,null,[database]);
                write.Commit();
            }
            var definitions=database.DefinitionSchema.Views;
            var view=Assert.Single(definitions,item=>item.Schema==schema&&item.Name=="Value");
            Assert.Contains("q.Items",view.OriginalCSharp);
            if(requiredOperator is not null){
                var compiledBody=Assert.Single(plans).GeneratedCode!.BodyText!;
                // 改行の種類は OS で変わるので、そろえてから比べる。
                Assert.Equal(compiledBody[1..^1].Trim().ReplaceLineEndings(),Assert.IsType<string>(view.OptimizedCSharp).Trim().ReplaceLineEndings());
            }
            var empty=Assert.Single(definitions,item=>item.Schema==""&&item.Name=="Empty");
            Assert.Contains("Set.Empty",empty.OriginalCSharp);
            Assert.Null(empty.OptimizedCSharp);
            using var result=database.Queries.Single(query=>query.Name==path).Execute(database);
            if(requiredOperator is not null){Assert.DoesNotContain("DistinctSequenceSet",result.Value!.GetType().Name);}
            var iterable=Assert.IsAssignableFrom<System.Collections.IEnumerable>(result.Value);
            Assert.Equal(expected,iterable.Cast<object>().Select(row=>(int)row.GetType().GetProperty("Id")!.GetValue(row)!).Order().ToArray());
            Assert.Equal(expected.Length,iterable.Cast<object>().Count());
        }finally{context.Unload();}
    }
    [Fact]
    public void MissingFlinqMetadataShowsBoundViewOperations(){
        var definition=Designer.Apply(Designer.Empty("source-plan","SourcePlans"),new("Items","",[new("Id","int",true)],[]));
        definition=Designer.ApplyQuery(definition,new("Value","",DatabaseQueryKind.View,[new("Id","int",false)],[],"",
            "return q.Items.Select(row=>new Value(row.Id+1));"));
        var compilation=new Seamless.Management.Server.RuntimeCompiler().CompileSchemaForEditing(definition.Source);
        var plan=Assert.IsType<global::Seamless.Management.ExecutionPlanDocument>(Designer.ReadUnexpandedQueryPlan(definition,"Value",compilation));
        var expected=new[]{"q.Items","Select"};
        Assert.Equal(expected,plan.Nodes.Where(node=>node.Layer=="Original").Select(node=>node.Label));
        Assert.DoesNotContain(plan.Nodes,node=>node.Layer=="Selected");
        Assert.Null(plan.GeneratedCode);
    }
    [Theory][InlineData(DatabaseQueryKind.View)][InlineData(DatabaseQueryKind.ScalarFunction)]
    public void ConstantDefinitionsHaveOneNodePerStage(DatabaseQueryKind kind){
        var definition=Designer.Empty("constant-plan","ConstantPlans");
        definition=kind==DatabaseQueryKind.View
            ?Designer.CreateStarterView(definition,"Constant","",type=>"return global::Seamless.Linq.Set.Empty<"+type+">();")
            :Designer.ApplyQuery(definition,new("Constant","",kind,[],[],"int","return 42;"));
        var selection=Designer.SelectQueryPlans(definition,"Constant",[]);
        Assert.NotEmpty(selection.Methods);Assert.Empty(selection.Plans);
        var compilation=new Seamless.Management.Server.RuntimeCompiler().CompileSchemaForEditing(definition.Source);
        var plan=Assert.IsType<global::Seamless.Management.ExecutionPlanDocument>(Designer.ReadUnexpandedQueryPlan(definition,"Constant",compilation));
        Assert.Equal("Constant",Assert.Single(plan.Nodes,node=>node.Layer=="Original").Kind);
        Assert.Equal("Constant",Assert.Single(plan.Nodes,node=>node.Layer=="Selected").Kind);
    }
}
