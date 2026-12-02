using Seamless.Management;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

/// <summary>
/// 設計器が扱うビュー・関数の形: 生成される入口(IReader・I&lt;スキーマ&gt;Reader)への拡張メンバー。
/// ビューは ISet&lt;行&gt; を返すプロパティ、テーブル関数は ISet&lt;行&gt; を返すメソッド、スカラー関数は値を返すメソッド。
/// </summary>
public sealed class DatabaseDesignerQueryMembers{
    [Theory][InlineData("")][InlineData("Sales")]
    public void RecreatingAViewReportsAnOccupiedQueryFileWithoutReplacingIt(string schema){
        var definition=WithItems(schema);
        var starter=Seamless.Management.Components.管理ワークスペース.新規ビュー本体;
        var folder=schema.Length==0?"":schema+"/";
        var path=schema.Length==0?"v":schema+".v";
        var originalPath="Queries/"+folder+"v.cs";
        definition=Designer.CreateStarterView(definition,"v",schema,starter);
        var source=definition.Source with{Files=definition.Source.Files.Select(file=>file.Path==originalPath?file with{
            Text=file.Text+"namespace UserCode{internal static class RetainedHelpers{internal const int Value=1;}}\n"
        }:file).ToArray()};
        definition=Designer.RemoveQuery(definition with{Source=source},path);
        var retained=definition.Source.Files.Single(file=>file.Path==originalPath);
        Assert.DoesNotContain(Designer.Objects(definition),item=>item.Id==path);
        var conflict=Assert.Throws<ManagementException>(()=>Designer.CreateStarterView(definition,"v",schema,starter));
        Assert.Equal("Conflict",conflict.Code);
        Assert.Contains(originalPath,conflict.Message);
        Assert.Contains("RetainedHelpers",retained.Text);
    }

    [Theory][InlineData("")][InlineData("Sales")]
    public void RecreatingAViewCleansUpUnusedLegacyFilesAndUsesCanonicalNames(string schema){
        var definition=WithItems(schema);
        var starter=Seamless.Management.Components.管理ワークスペース.新規ビュー本体;
        var folder=schema.Length==0?"":schema+"/";
        var queryPath=schema.Length==0?"v":schema+".v";
        var memberFile="Queries/"+folder+"v.cs";
        var rowFile="Views/"+folder+"v.cs";
        definition=Designer.CreateStarterView(definition,"v",schema,starter);
        // 以前の版でビューをスカラー列の集合へ変更した状態。
        var originalType="global::UserCode.Views"+(schema.Length==0?"":"."+schema)+".@v";
        var changed=definition.Source.Files.Select(file=>file.Path==memberFile?file with{
            Text=file.Text.Replace("ISet<"+originalType+">","ISet<int>",StringComparison.Ordinal)
                .Replace("Empty<@v>()","Empty<int>()",StringComparison.Ordinal)
        }:file).ToArray();
        definition=Designer.RemoveQuery(definition with{Source=definition.Source with{Files=changed}},queryPath);
        Assert.DoesNotContain(Designer.Objects(definition),item=>item.Id==queryPath);
        Assert.DoesNotContain(definition.Source.Files,file=>file.Path==rowFile||file.Path==memberFile);
        // 古い版が残したファイルがある下書きからも、同じ名前で作り直せる。
        definition=definition with{Source=definition.Source with{Files=[..definition.Source.Files,
            changed.Single(file=>file.Path==rowFile),new(memberFile,"using System.Linq;namespace UserCode{}")
        ]}};
        var recreated=Designer.CreateStarterView(definition,"v",schema,starter);
        Assert.Contains(recreated.Source.Files,file=>file.Path==rowFile);
        Assert.DoesNotContain(recreated.Source.Files,file=>file.Path=="Views/"+folder+"v2.cs"||file.Path=="Queries/"+folder+"v.2.cs");
        Assert.Contains("Empty<@v>()",recreated.Source.Files.Single(file=>file.Path==memberFile).Text);
        Assert.Equal("View",Assert.Single(Designer.Objects(recreated),item=>item.Id==queryPath).Kind);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>Designer.CreateStarterView(recreated,"v",schema,starter)).Code);
        using var compiled=new RuntimeCompiler().Compile(recreated.Source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
    }

    [Fact]
    public void DeletingAViewBlocksPublicationOfItsDependentFunction(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var definition=WithItems("");
        var starter=Seamless.Management.Components.管理ワークスペース.新規ビュー本体;
        definition=Designer.CreateStarterView(definition,"v","",starter);
        definition=Designer.ApplyQuery(definition,new("FindItem","",DatabaseQueryKind.ScalarFunction,[],[new("id","int")],"int","return q.v.Count(row=>row.Id==id);"));
        NativeWorkflow.Publish(service,user,definition);
        var deleted=Designer.RemoveQuery(definition,"v");
        Assert.DoesNotContain(deleted.Source.Files,file=>file.Path is "Queries/v.cs" or "Views/v.cs");
        var draft=service.SaveDraft(user,new(deleted,1,1));
        var validationError=Assert.Throws<ManagementException>(()=>service.CreateValidationDraft(user,new(definition.Id,draft.Revision)));
        Assert.Contains("Queries/FindItem.cs CS1061",validationError.Message);
        var preview=service.Preview(user,new(definition.Id,draft.Revision));
        Assert.False(preview.CanApply);
        Assert.Contains(preview.Diagnostics,item=>item.Code=="CS1061"&&item.Path=="Queries/FindItem.cs");
        Assert.Equal(1,service.GetDefinition(user,definition.Id).Version);
        var recreated=Designer.CreateStarterView(deleted,"v","",starter);
        var repaired=service.SaveDraft(user,new(recreated,draft.Revision,1));
        Assert.True(service.Preview(user,new(definition.Id,repaired.Revision)).CanApply);
    }

    private static Definition WithItems(string schema){
        var definition=Designer.Empty("members","Members");
        if(schema.Length>0){definition=Designer.AddSchema(definition,schema);}
        return Designer.Apply(definition,new("Items",schema,[new("Id","int",true),new("Value","decimal",false)],[]));
    }

    [Theory][InlineData("")][InlineData("dbo0")]
    public void CreatedViewsAndFunctionsAreExtensionMembersOfTheGeneratedReader(string schema){
        var definition=WithItems(schema);
        definition=Designer.ApplyQuery(definition,new("Active",schema,DatabaseQueryKind.View,[new("Id","int",false)],[],"","return q.Items.Where(row=>row.Value>0).Select(row=>new Active(row.Id));"));
        definition=Designer.ApplyQuery(definition,new("Find",schema,DatabaseQueryKind.TableFunction,[new("Id","int",false)],[new("minimum","decimal")],"ISet<FindRow>","return q.Items.Where(row=>row.Value>=minimum).Select(row=>new FindRow(row.Id));"));
        definition=Designer.ApplyQuery(definition,new("Amount",schema,DatabaseQueryKind.ScalarFunction,[],[new("id","int")],"decimal","return q.Items.Where(row=>row.Id==id).Sum(row=>row.Value);"));
        var reader=schema.Length==0?"IReader":"I"+schema+"Reader";
        var view=definition.Source.Files.Single(file=>file.Path==(schema.Length==0?"Queries/Active.cs":"Queries/"+schema+"/Active.cs")).Text;
        Assert.Contains("extension(global::UserCode."+reader+" q)",view);
        Assert.Contains("ISet<global::UserCode.Views"+(schema.Length==0?"":"."+schema)+".@Active> @Active{\n",view);
        Assert.Contains("get{",view);
        Assert.Contains("return q.Items",view);
        Assert.DoesNotContain("\n\n",view);
        // 結果の行型は Views・Functions に、キーを持たない行として置く。
        Assert.Contains(definition.Source.Files,file=>file.Path==(schema.Length==0?"Views/Active.cs":"Views/"+schema+"/Active.cs")&&file.Text.Contains("record struct @Active(int @Id)"));
        var row=definition.Source.Files.Single(file=>file.Path==(schema.Length==0?"Functions/FindRow.cs":"Functions/"+schema+"/FindRow.cs"));
        Assert.Contains("    namespace @Functions{\n",row.Text);
        Assert.DoesNotContain("\n\n",row.Text);
        var function=definition.Source.Files.Single(file=>file.Path==(schema.Length==0?"Queries/Find.cs":"Queries/"+schema+"/Find.cs"));
        Assert.Contains(" @Find(decimal @minimum){\n",function.Text);
        Assert.Contains("\n                    return q.Items",function.Text);
        var prefix=schema.Length==0?"":schema+".";
        var objects=Designer.Objects(definition);
        Assert.Equal("View",Assert.Single(objects,item=>item.Id==prefix+"Active").Kind);
        Assert.Equal("TableFunction",Assert.Single(objects,item=>item.Id==prefix+"Find").Kind);
        Assert.Equal("ScalarFunction",Assert.Single(objects,item=>item.Id==prefix+"Amount").Kind);
        {
            //読み直すと、作ったときの本体・列・引数・戻り型が戻る
            var read=Designer.ReadQuery(definition,prefix+"Find");
            Assert.Equal(DatabaseQueryKind.TableFunction,read.Kind);
            Assert.Contains("q.Items.Where(row=>row.Value>=minimum)",read.Body);
            Assert.Equal([new("Id","int",false,"Id")],read.Columns);
            Assert.Equal([new ParameterDesign("minimum","decimal")],read.Parameters);
            Assert.StartsWith("global::Seamless.Collections.ISet<",read.ReturnType);
            Assert.Equal("decimal",Designer.ReadQuery(definition,prefix+"Amount").ReturnType);
        }
        {
            //作ったソースはコンパイルでき、名前で呼ぶ入口が目録と同じ名前で並ぶ
            using var compiled=new RuntimeCompiler().Compile(definition.Source);
            Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        }
    }

    [Fact]
    public void TheStarterViewShowsBothWaysToReadATableInASchema(){
        var definition=WithItems("dbo0");
        var starter=Seamless.Management.Components.管理ワークスペース.新規ビュー本体("Example");
        definition=Designer.ApplyQuery(definition,new("Example","",DatabaseQueryKind.View,[new("Id","int",false)],[],"",starter),formatBody:true);
        var generated=definition.Source.Files.Single(file=>file.Path=="Queries/Example.cs").Text;
        Assert.Contains("\n                        // return q.スキーマ名.テーブル名.Select",generated);
        Assert.Contains("\n                        // return from a in q.スキーマ名.テーブル名",generated);
        Assert.Contains("\n                        return global::Seamless.Linq.Set.Empty",generated);
        definition=Designer.ApplyQuery(definition,new("MethodExample","",DatabaseQueryKind.View,[new("Id","int",false)],[],"","return q.dbo0.Items.Select(row => new MethodExample(row.Id));"));
        definition=Designer.ApplyQuery(definition,new("QueryExample","",DatabaseQueryKind.View,[new("Id","int",false)],[],"","return from a in q.dbo0.Items select new QueryExample(a.Id);"));
        using var compiled=new RuntimeCompiler().Compile(definition.Source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
    }

    [Fact]
    public void RenamingQueriesUpdatesOnlyBoundReferencesAndTheirOwnResultType(){
        var definition=WithItems("dbo0");
        definition=Designer.ApplyQuery(definition,new("Recent","dbo0",DatabaseQueryKind.View,[new("Id","int",false)],[],"","return q.Items.Select(row => new Recent(row.Id));"));
        definition=Designer.ApplyQuery(definition,new("Total","dbo0",DatabaseQueryKind.ScalarFunction,[],[new("id","int")],"int","return id;"));
        definition=Designer.ApplyQuery(definition,new("Following","",DatabaseQueryKind.ScalarFunction,[],[],"int","return q.dbo0.Recent.Count + q.dbo0.Total(1);"));
        var compiler=new RuntimeCompiler();
        definition=Designer.RenameQuery(definition,"dbo0.Recent","Latest",compiler.CompileSchemaForEditing(definition.Source));
        definition=Designer.RenameQuery(definition,"dbo0.Total","Quantity",compiler.CompileSchemaForEditing(definition.Source));
        Assert.Contains("q.dbo0.@Latest",Designer.ReadQuery(definition,"Following").Body);
        Assert.Contains("q.dbo0.@Quantity(1)",Designer.ReadQuery(definition,"Following").Body);
        Assert.Contains("new @Latest(",Designer.ReadQuery(definition,"dbo0.Latest").Body);
        Assert.Contains(definition.Source.Files,file=>file.Path=="Views/dbo0/Latest.cs");
        using var compiled=compiler.Compile(definition.Source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
    }

    [Fact]
    public void RenamingManagedTableFunctionUpdatesItsResultTypeInTheSharedExtensionsNamespace(){
        var definition=Designer.AddSchema(Designer.EmptyManagedDatabase("sample","sample"),"dbo");
        definition=Designer.CreateStarterView(definition,"Listed","dbo",row=>"return global::Seamless.Linq.Set.Empty<"+row+">();");
        definition=Designer.ApplyQuery(definition,new("ll","dbo",DatabaseQueryKind.ScalarFunction,[],[new("parameter","int")],"int","return default;"));
        var baseline=Designer.ReadObjectDefinition(definition,Assert.Single(Designer.Objects(definition),item=>item.Id=="dbo.ll"));
        var result=Designer.ChangeFunctionResultShape(definition,baseline,[new("Column","int",false)]);
        Assert.True(result.Succeeded);
        definition=result.Definition!;
        var compiler=new RuntimeCompiler();
        definition=Designer.RenameQuery(definition,"dbo.ll","func",compiler.CompileSchemaForEditing(definition.Source));
        var source=Assert.Single(definition.Source.Files).Text;
        Assert.Contains("record struct @func(int @Column)",source);
        Assert.Contains("global::sample.Functions.@dbo.@func",source);
        Assert.Contains("extension(global::sample.IdboReader q)",source);
        var syntax=Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseCompilationUnit(source);
        var outer=Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>(Assert.Single(syntax.Members));
        var extensions=Assert.Single(outer.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>(),node=>node.Name.ToString()=="@Extensions");
        Assert.Single(extensions.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>());
        var query=Designer.ReadQuery(definition,"dbo.func");
        Assert.Equal("Column",Assert.Single(query.Columns).Name);
        Assert.Equal("parameter",Assert.Single(query.Parameters).Name);
        using var compiled=compiler.Compile(definition.Source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
    }

    [Fact]
    public void RenamingManagedViewCopyUpdatesTheInlineResultTypeAndItsReferences(){
        var definition=Designer.EmptyManagedDatabase("db1","db1");
        definition=Designer.CreateStarterView(definition,"v1","",row=>"return global::Seamless.Linq.Set.Empty<"+row+">();");
        var copy=Designer.ReadQuery(definition,"v1") with{
            Name="v1Copy",OriginalPath=null,Body="return global::Seamless.Linq.Set.Empty<global::db1.Views.v1Copy>();"
        };
        definition=Designer.ApplyQuery(definition,copy);
        var compiler=new RuntimeCompiler();
        var original=Assert.Single(definition.Source.Files);
        var renamed=Designer.RenameQuery(definition,"v1Copy","v2",compiler.CompileSchemaForEditing(definition.Source));
        var updated=Assert.Single(renamed.Source.Files);
        Assert.Equal(original.Path,updated.Path);
        Assert.Contains("record struct @v2(",updated.Text);
        Assert.Contains("ISet<global::db1.Views.@v2> @v2",updated.Text);
        Assert.Contains("Set.Empty<global::db1.Views.@v2>()",updated.Text);
        Assert.Contains("record struct @v1(",updated.Text);
        Assert.DoesNotContain("v1Copy",updated.Text);
        using var compiled=compiler.Compile(renamed.Source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
    }

    [Fact]
    public void BodyEditsReplaceOnlyTheBodyAndKeepTheDeclarationAroundIt(){
        var definition=WithItems("");
        definition=Designer.ApplyQuery(definition,new("Amount","",DatabaseQueryKind.ScalarFunction,[],[new("id","int")],"decimal","return q.Items.Where(row=>row.Id==id).Sum(row=>row.Value);"));
        var path=definition.Source.Files.Single(file=>file.Path=="Queries/Amount.cs").Path;
        // 利用者が書き足した属性・コメント・ほかのメンバーは残す。
        definition=definition with{Source=definition.Source with{Files=definition.Source.Files.Select(file=>file.Path!=path?file:file with{Text=file.Text.Replace("public decimal @Amount(","/* keep comment */[global::System.Diagnostics.DebuggerStepThrough] public decimal @Amount(",StringComparison.Ordinal).Replace("extension(","public static int Helper()=>1;extension(",StringComparison.Ordinal)}).ToArray()}};
        var read=Designer.ReadQuery(definition,"Amount");
        var updated=Designer.ApplyQuery(definition,read with{Body="/* new body */return id;"});
        var text=updated.Source.Files.Single(file=>file.Path==path).Text;
        Assert.Contains("/* keep comment */[global::System.Diagnostics.DebuggerStepThrough] public decimal @Amount(int @id)",text);
        Assert.Contains("public static int Helper()=>1;",text);
        Assert.Contains("/* new body */return id;",text);
        Assert.DoesNotContain("Sum(row=>row.Value)",text);
        Assert.Contains("/* new body */return id;",Designer.ReadQuery(updated,"Amount").Body);
    }

    [Fact]
    public void StructureEditsChangeTheRowColumnsParametersAndScalarReturnType(){
        var definition=WithItems("");
        definition=Designer.ApplyQuery(definition,new("Find","",DatabaseQueryKind.TableFunction,[new("Id","int",false)],[new("minimum","decimal")],"ISet<FindRow>","return q.Items.Where(row=>row.Value>=minimum).Select(row=>new FindRow(row.Id));"));
        definition=Designer.ApplyQuery(definition,new("Amount","",DatabaseQueryKind.ScalarFunction,[],[new("id","int")],"decimal","return q.Items.Where(row=>row.Id==id).Sum(row=>row.Value);"));
        {
            //テーブル関数の結果の行型に列を足し、引数の型を変える(本体はそのまま)
            var find=Designer.ReadQuery(definition,"Find");
            var updated=Designer.ApplyQuery(definition,find with{Columns=[..find.Columns,new("Value","decimal",false)],Parameters=[new("minimum","double")]});
            Assert.Contains("record struct FindRow(int Id,decimal Value)",updated.Source.Files.Single(file=>file.Path=="Functions/FindRow.cs").Text.Replace("@","",StringComparison.Ordinal));
            Assert.Contains("Find(double minimum)",updated.Source.Files.Single(file=>file.Path=="Queries/Find.cs").Text.Replace("@","",StringComparison.Ordinal));
        }
        {
            //スカラー関数の戻り型を変える
            var amount=Designer.ReadQuery(definition,"Amount");
            var updated=Designer.ApplyQuery(definition,amount with{ReturnType="double"});
            Assert.Contains("public double @Amount(",updated.Source.Files.Single(file=>file.Path=="Queries/Amount.cs").Text);
            Assert.Equal("double",Designer.ReadQuery(updated,"Amount").ReturnType);
        }
    }

    [Fact]
    public void ViewsAndFunctionsCannotChangeTheirKindOrTakeTheReceiverName(){
        var definition=WithItems("");
        definition=Designer.ApplyQuery(definition,new("Amount","",DatabaseQueryKind.ScalarFunction,[],[],"decimal","return 0m;"));
        var amount=Designer.ReadQuery(definition,"Amount");
        Assert.Equal("Unsupported",Assert.Throws<ManagementException>(()=>Designer.ApplyQuery(definition,amount with{Kind=DatabaseQueryKind.TableFunction,Columns=[new("Id","int",false)],ReturnType="ISet<AmountRow>"})).Code);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>Designer.ApplyQuery(definition,amount with{Kind=DatabaseQueryKind.View,Columns=[new("Id","int",false)],ReturnType=""})).Code);
        // 本体は受け手を q で読むので、引数に q は使えない。
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Designer.ApplyQuery(definition,new("Other","",DatabaseQueryKind.ScalarFunction,[],[new("q","int")],"int","return q;"))).Code);
    }
}
