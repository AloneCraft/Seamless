using Seamless.Management;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class QueryPlanAvailability{
    [Theory]
    [InlineData("")]
    [InlineData("Sales")]
    public void StandaloneViewExecutesThePublishedOptimizedIterator(string schema){
        var definition=Designer.EmptyManagedDatabase("optimized-view","SourcePlans");
        if(schema.Length>0){definition=Designer.AddSchema(definition,schema);}
        definition=Designer.Apply(definition,new("Items",schema,[new("Id","int",true)],[]));
        definition=Designer.CreateStarterView(definition,"Value",schema,type=>"return q.Items.Select(row=>new "+type+"(row.Id%1));");
        definition=Designer.CreateStarterView(definition,"Empty","",type=>"return global::Seamless.Linq.Set.Empty<"+type+">();");
        var table=schema.Length==0?"db.Items":"db."+schema+".Items";
        definition=definition with{Source=definition.Source with{Files=[..definition.Source.Files,new("Seed.cs",
            "namespace SourcePlans; public static class Seed{public static void Add(Database db){"+table+".Insert(new(new(1)));"+table+".Insert(new(new(2)));}}")]}};
        var compiler=new Seamless.Management.Server.RuntimeCompiler();
        using var compiled=compiler.Compile(definition.Source);
        Assert.Empty(compiled.Result.Diagnostics.Where(item=>item.Severity=="Error").Select(item=>item.Message));
        var path=schema.Length==0?"Value":schema+".Value";
        var plan=Assert.Single(Designer.SelectQueryPlans(definition,path,compiled.Result.Plans).Plans);
        Assert.True(plan.StandaloneView);
        Assert.Contains(plan.Nodes,node=>node.Layer=="Original"&&node.Label=="Select");
        Assert.Contains(plan.Nodes,node=>node.Layer=="Selected");
        Assert.Equal("Available",plan.GeneratedCode?.Status);
        Assert.Empty(Designer.SelectQueryPlans(definition,"Empty",compiled.Result.Plans).Plans);
        var context=new Seamless.Management.Server.ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            using var database=(Seamless.Database.DatabaseContainer)Activator.CreateInstance(assembly.GetType(definition.EntryType)!,
                [Seamless.Database.DatabaseContainerOptions.InMemory with{IndexSize=1024,PageSize=65536,SegmentSize=1048576,MemorySize=1048576}])!;
            using(var write=database.BeginTransaction()){
                assembly.GetType("SourcePlans.Seed")!.GetMethod("Add")!.Invoke(null,[database]);
                write.Commit();
            }
            using var result=database.Queries.Single(query=>query.Name==path).Execute(database);
            Assert.DoesNotContain("DistinctSequenceSet",result.Value!.GetType().Name);
            var iterable=Assert.IsAssignableFrom<System.Collections.IEnumerable>(result.Value);
            var row=Assert.Single(iterable.Cast<object>());
            Assert.Equal(0,row.GetType().GetProperty("Id")!.GetValue(row));
            Assert.Single(iterable.Cast<object>());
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
