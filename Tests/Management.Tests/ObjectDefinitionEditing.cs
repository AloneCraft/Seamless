using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class ObjectDefinitionEditing{
    [Fact]public void ColumnDesignUsesTheGatewayTypeMappingAndKeepsTheSourceName(){
        var definition=Declared();
        var file=definition.Source.Files[0];
        var source=file.Text.Replace("string Title","[property:Seamless.Database.SqlName(\"source title\")]string Title,ColumnTag Tag,byte[] Data,int? Number",StringComparison.Ordinal)
            .Replace("public record struct Other","public enum ColumnTag{One} public record struct Other",StringComparison.Ordinal);
        var design=Designer.ReadObjectDefinition(definition with{Source=definition.Source with{Files=[file with{Text=source}]}},Target());
        Assert.Equal("source title",Assert.Single(design.Columns,column=>column.Name=="Title").SqlName);
        Assert.Equal("Tag",Assert.Single(design.Columns,column=>column.HasNoSqlMapping).Name);
    }
    [Fact]public void NullableColumnChangesStayInTheDraftAndRespectTheKey(){
        var definition=Declared();var target=Target();
        var baseline=Designer.ReadObjectDefinition(definition,target);
        var columns=baseline.Columns.Select(column=>column.Name=="Title"
            ?column with{Type=Designer.SetColumnNullability(column.Type,true),PrimaryKey=false}:column).ToArray();
        var edit=Designer.ApplyObjectStructure(definition,baseline,columns,[],baseline.ReturnType);
        Assert.True(edit.Succeeded);
        Assert.True(Assert.Single(Designer.ReadObjectDefinition(edit.Definition!,target).Columns,column=>column.Name=="Title").AllowsNull);
        Assert.Contains("string Title",definition.Source.Files[0].Text);
        Assert.Equal("int",Designer.SetColumnNullability("global::System.Nullable<int>",false));
        var nullableKey=columns.Select(column=>column.Name=="Id"?column with{Type="int?",PrimaryKey=true}:column).ToArray();
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Designer.ApplyObjectStructure(definition,baseline,nullableKey,[],baseline.ReturnType)).Code);
    }
    [Fact]public void DatabaseAndSchemaUseTheClassOfTheSelectedOwner(){
        // スキーマは1段だけ。入れ子のスキーマは受け付けない。
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Designer.Apply(Designer.Empty("db","DB"),new("Items","Sales.Archive",[new("Id","int",true)],[]))).Code);
        var definition=Designer.Apply(Designer.Empty("db","DB"),new("Items","Sales",[new("Id","int",true)],[]));
        var database=Assert.Single(Designer.ReadStructureClassParts(definition,null));
        Assert.Equal("Database.cs",database.Path);
        Assert.Contains("class DatabaseContainer",database.Text);
        var selection=Designer.ReadStructureClassParts(definition,"Sales");
        var entry=Assert.Single(selection,part=>part.Path==database.Path);
        Assert.Contains("global::DB.Schemas.Sales Sales",entry.Text);
        var schema=Assert.Single(selection,part=>part.Path=="Schemas/Sales.cs");
        Assert.Contains("class Sales(",schema.Text);
        Assert.Contains("namespace DB.Schemas",schema.Text);
        Assert.Contains("Items",schema.Text);
        Assert.DoesNotContain("class DatabaseContainer",schema.Text);
    }
    [Fact]public void RecordStructureEditsPreserveUsingNamespacesCommentsMethodsAndOtherObjects(){
        var definition=Declared();var target=Target();
        var baseline=Designer.ReadObjectDefinition(definition,target);
        Assert.Equal(new[]{"Id","Title"},baseline.Columns.Select(column=>column.Name));
        var columns=baseline.Columns.Select(column=>{if(column.Type=="int"){return column with{Type="long"};}return column;}).ToArray();
        var result=Designer.ApplyObjectStructure(definition,baseline,columns,[],baseline.ReturnType);
        Assert.True(result.Succeeded);var text=result.Definition!.Source.Files[0].Text;
        Assert.Contains("using System; // import",text);Assert.Contains("// row documentation",text);Assert.Contains("namespace Tables",text);
        Assert.Contains("public string Describe()=>Title;",text);Assert.Contains("public record struct Other(int Value);",text);Assert.Contains("long Id",text);
        Assert.Equal("Id",Assert.Single(result.Definition.Migration!.Tables).Columns[0].Source);
    }

    [Fact]public void PartialDeclarationsAreSelectableAndStructureChangesStayInTheirOriginalFiles(){
        var definition=Declared() with{Source=new("1",[
            new("Root.cs","namespace Sample{internal static partial class DatabaseGenerator;} namespace Sample.Tables{public partial struct Item{[Seamless.Database.Key] public int Id{get;init;} public string Describe()=>Id.ToString();}}"),
            new("More.cs","// file comment\nnamespace Sample.Tables{public partial struct Item{public string Title{get;init;}}}")
        ],[])};
        var design=Designer.ReadObjectDefinition(definition,Target());Assert.Equal(2,design.Parts.Length);
        var columns=design.Columns.Select(column=>{if(column.Name=="Title"){return column with{Type="string?"};}return column;}).ToArray();
        var result=Designer.ApplyObjectStructure(definition,design,columns,[],design.ReturnType);
        Assert.True(result.Succeeded);Assert.Equal(definition.Source.Files[0].Text,result.Definition!.Source.Files[0].Text);
        Assert.Contains("string? Title",result.Definition.Source.Files[1].Text);Assert.StartsWith("// file comment",result.Definition.Source.Files[1].Text);
    }

    [Fact]public void SourceEditsRebaseOtherTargetsAndRejectConcurrentChangesToTheSameTarget(){
        var definition=Declared();var baseline=Designer.ReadObjectDefinition(definition,Target());var part=Assert.Single(baseline.Parts);
        var replacement=part.Text.Replace("Describe()=>Title","Describe()=>Title.ToUpperInvariant()",StringComparison.Ordinal);
        var other=definition with{Source=definition.Source with{Files=[definition.Source.Files[0] with{Text=definition.Source.Files[0].Text.Replace("Other(int Value)","Other(long Value)",StringComparison.Ordinal)}]}};
        var applied=Designer.ApplyObjectSource(other,baseline,part.Id,replacement);Assert.True(applied.Succeeded);
        Assert.Contains("Other(long Value)",applied.Definition!.Source.Files[0].Text);Assert.Contains("Title.ToUpperInvariant()",applied.Definition.Source.Files[0].Text);
        var conflict=definition with{Source=definition.Source with{Files=[definition.Source.Files[0] with{Text=definition.Source.Files[0].Text.Replace("Describe()=>Title","Describe()=>Title.Trim()",StringComparison.Ordinal)}]}};
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>Designer.ApplyObjectSource(conflict,baseline,part.Id,replacement)).Code);
    }

    [Fact]public void InvalidCSharpReturnsDiagnosticsAndLeavesTheDefinitionUntouched(){
        var definition=Declared();var baseline=Designer.ReadObjectDefinition(definition,Target());var part=Assert.Single(baseline.Parts);
        var result=Designer.ApplyObjectSource(definition,baseline,part.Id,"public record struct Item(");
        Assert.False(result.Succeeded);Assert.Null(result.Definition);Assert.NotEmpty(result.Diagnostics);
        Assert.Equal(Declared().Source.Files[0].Text,definition.Source.Files[0].Text);
    }

    [Fact]public void RegisteredQueryUsesItsEntryRatherThanTheSyntheticTreeIdentity(){
        var definition=new Definition("registered-id","DB",DefinitionKind.Query,"Queries.Api","Run",new("1",[new("Query.cs","namespace Queries{public record struct Result(int Id);public static class Api{public static Result Run(int id){return new(id);}}}")],[]));
        var target=new CatalogObject("registered:registered-id","registered-id","","RegisteredFunction","Queries.Result");
        var design=Designer.ReadObjectDefinition(definition,target);Assert.Contains(design.Parts,part=>part.Role=="Record");Assert.Contains(design.Parts,part=>part.Role=="Member");
        var result=Designer.ApplyObjectStructure(definition,design,design.Columns,[new("id","long")],design.ReturnType);
        Assert.True(result.Succeeded);Assert.Contains("Run(long id)",result.Definition!.Source.Files[0].Text);
    }

    [Fact]public async Task TableSourceTabIsReadOnlyAndDiscardsInputEvents(){
        var updates=new List<Definition>();var dirty=new List<bool>();var definition=Declared();
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestEditor? editor=null;
            var rendered=await renderer.RenderComponentAsync<TestEditor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"定義",definition},{"対象",Target()},{"表示モード","Source"},{"Capture",(Action<TestEditor>)(value=>editor=value)},
                {"定義変更時",EventCallback.Factory.Create<Definition>(updates,(Definition value)=>updates.Add(value))},{"未保存変更時",EventCallback.Factory.Create<bool>(dirty,(bool value)=>dirty.Add(value))}
            }));
            Assert.Contains("比較エディター",System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString()));
            var original=editor!.Code;
            await editor.Change("public record struct Item(");Assert.True(await editor.同期Async());
            Assert.Equal(original,editor.Code);Assert.Empty(updates);Assert.Empty(dirty);
        });
    }
    [Fact]public async Task ScalarColumnCommandKeepsTheDefinitionAndExplainsItsEditableShape(){
        var definition=Designer.Empty("db","DB");definition=Designer.ApplyQuery(definition,new("Amount","",DatabaseQueryKind.ScalarFunction,[],[],"int","return 1;"));
        var updates=new List<Definition>();var dirty=new List<bool>();
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestEditor? editor=null;
            var rendered=await renderer.RenderComponentAsync<TestEditor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"定義",definition},{"対象",Designer.Objects(definition).Single(item=>item.Name=="Amount")},{"Capture",(Action<TestEditor>)(value=>editor=value)},
                {"定義変更時",EventCallback.Factory.Create<Definition>(updates,(Definition value)=>updates.Add(value))},{"未保存変更時",EventCallback.Factory.Create<bool>(dirty,(bool value)=>dirty.Add(value))}
            }));
            await editor!.列を追加Async();Assert.Empty(updates);Assert.Empty(dirty);
            Assert.Contains("スカラー関数には結果列がありません。引数と戻り型を編集してください。",System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString()));
        });
    }
    // ビュー・関数の行の型は、表の列と同じく画面で足し・名前と型を変えられる(I11)。推論の時代の読み取り専用は無い。
    [Fact]public async Task ViewRowTypeColumnsAreEditableLikeTableColumns(){
        var definition=Designer.Empty("db","DB");definition=Designer.ApplyQuery(definition,new("Recent","",DatabaseQueryKind.View,[new("Id","int",false)],[],"","throw new System.NotImplementedException();"));
        var target=Designer.Objects(definition).Single(item=>item.Name=="Recent");
        var design=Designer.ReadObjectDefinition(definition,target);Assert.True(design.StructureAvailable,design.StructureUnavailableReason);
        var edit=Designer.ApplyObjectStructure(definition,design,[new("Id","long",false,"Id"),new("Title","string",false)],[],design.ReturnType);
        Assert.True(edit.Succeeded,string.Join(Environment.NewLine,edit.Diagnostics.Select(item=>item.Message)));
        Assert.Equal(new[]{("Id","long"),("Title","string")},Designer.ReadObjectDefinition(edit.Definition!,target).Columns.Select(column=>(column.Name,column.Type)));
        var updates=new List<Definition>();var dirty=new List<bool>();
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestEditor? editor=null;
            var rendered=await renderer.RenderComponentAsync<TestEditor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"定義",definition},{"対象",target},{"Capture",(Action<TestEditor>)(value=>editor=value)},
                {"定義変更時",EventCallback.Factory.Create<Definition>(updates,(Definition value)=>updates.Add(value))},{"未保存変更時",EventCallback.Factory.Create<bool>(dirty,(bool value)=>dirty.Add(value))}
            }));
            var html=System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.DoesNotContain("readonly",html);Assert.Contains("aria-label=\"結果列の型\"",html);Assert.Contains("列を追加",html);
            await editor!.列を追加Async();Assert.True(dirty[^1]);Assert.True(await editor.同期Async());
            Assert.Contains(Designer.ReadObjectDefinition(updates[^1],target).Columns,column=>column.Name=="Column");
        });
    }
    // 関数の戻り型も画面で変えられる(処理本体からの推論は無い)。
    [Fact]public async Task DeletedRowCannotInsertAnotherColumnOrArgument(){
        var table=Declared();
        var function=Designer.ApplyQuery(Designer.Empty("db","DB"),new("Amount","",DatabaseQueryKind.ScalarFunction,[],
            [new("first","int"),new("second","int")],"int","return 1;"));
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await Check<TestEditor>(Existing(table,Target()),"Title","Id");
        await Check<TestEditor>(Existing(function,Designer.Objects(function).Single(item=>item.Name=="Amount")),"second","first");
        await Check<問い合わせ設計>(NewQuery(new("Lookup","",DatabaseQueryKind.ScalarFunction,[],[new("first","int"),new("second","int")],"int","return 1;")),"second","first");
        await Check<問い合わせ設計>(NewQuery(new("V","",DatabaseQueryKind.View,[new("Id","int",false),new("Title","string",false)],[],"","")),"Title","Id");

        static Func<List<bool>,Dictionary<string,object?>> Existing(Definition definition,CatalogObject target)=>changes=>new(){
            {"定義",definition},{"対象",target},{"Capture",(Action<TestEditor>)(_=>{})},
            {"未保存変更時",EventCallback.Factory.Create<bool>(changes,(bool value)=>changes.Add(value))}
        };
        static Func<List<bool>,Dictionary<string,object?>> NewQuery(QueryDesign design)=>changes=>new(){
            {"定義",design},{"入力変更時",EventCallback.Factory.Create<QueryDesign>(changes,(QueryDesign _)=>changes.Add(true))}
        };

        async Task Check<TEditor>(Func<List<bool>,Dictionary<string,object?>> parameters,string removed,string kept) where TEditor:IComponent{
            await using var renderer=new PendingRender<TEditor>(provider,provider.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async()=>{
                var changes=new List<bool>();
                renderer.Pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
                try{
                    await renderer.Render(parameters(changes));
                    var row=Assert.Single(renderer.Components<行操作>(),item=>item.名前.StartsWith(removed,StringComparison.Ordinal));
                    var before=row.前へ追加時;
                    var after=row.後へ追加時;
                    await row.削除時.InvokeAsync();
                    Assert.Equal(new[]{true},changes);
                    changes.Clear();
                    await before.InvokeAsync();
                    await after.InvokeAsync();
                    Assert.Empty(changes);
                    var remaining=Assert.Single(renderer.Components<行操作>());
                    Assert.StartsWith(kept,remaining.名前,StringComparison.Ordinal);
                    await remaining.後へ追加時.InvokeAsync();
                    Assert.Equal(2,renderer.Components<行操作>().Count());
                    Assert.Equal(new[]{true},changes);
                }finally{renderer.Pending.TrySetCanceled();}
            });
        }
    }

    [Fact]public void FunctionReturnTypeIsEditedThroughTheStructure(){
        var definition=Designer.Empty("db","DB");definition=Designer.ApplyQuery(definition,new("Amount","",DatabaseQueryKind.ScalarFunction,[],[],"int","return 1;"));
        var target=Designer.Objects(definition).Single(item=>item.Name=="Amount");var design=Designer.ReadObjectDefinition(definition,target);
        var edit=Designer.ApplyObjectStructure(definition,design,design.Columns,design.Parameters,"long");
        Assert.True(edit.Succeeded,string.Join(Environment.NewLine,edit.Diagnostics.Select(item=>item.Message)));
        Assert.Equal("long",Designer.ReadObjectDefinition(edit.Definition!,target).ReturnType);
    }
    [Fact]public async Task SourceTabAlignsLegacyFunctionWithItsFullFileAndKeepsItsEditRange(){
        var definition=Designer.Empty("db","DB");
        definition=Designer.ApplyQuery(definition,new("F","",DatabaseQueryKind.ScalarFunction,[],[new("n","int")],"int","return n;"));
        const string path="Queries/F.cs";
        var original=definition.Source.Files.Single(file=>file.Path==path).Text;
        var legacy=original.Replace("            public", "public",StringComparison.Ordinal)
            .Replace("                return", "return",StringComparison.Ordinal).Replace("            }", "}",StringComparison.Ordinal);
        Assert.NotEqual(original,legacy);
        definition=definition with{Source=definition.Source with{Files=definition.Source.Files.Select(file=>file.Path==path?file with{Text=legacy}:file).ToArray()}};
        var target=Designer.Objects(definition).Single(item=>item.Name=="F");
        var updates=new List<Definition>();
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestEditor? editor=null;
            var rendered=await renderer.RenderComponentAsync<TestEditor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"定義",definition},{"対象",target},{"表示モード","Source"},{"Capture",(Action<TestEditor>)(value=>editor=value)},
                {"定義変更時",EventCallback.Factory.Create<Definition>(updates,(Definition value)=>updates.Add(value))}
            }));
            var originalPart=Designer.ReadObjectDefinition(definition,target).Parts.Single(part=>part.Role=="Member");
            var html=System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.Contains("比較エディター",html);
            Assert.DoesNotContain("extension(",editor!.Code);
            var expected=original.ReplaceLineEndings("\n").Split('\n').Single(line=>line.Trim()=="return n;");
            Assert.Equal(expected,editor.Code);
            Assert.Empty(updates);
            Assert.Equal(legacy,definition.Source.Files.Single(file=>file.Path==path).Text);
            var frame=Designer.ReadQueryEditingFrame(definition.Source,originalPart,Designer.FormatObjectPart(definition.Source,originalPart))!;
            await editor.Change("return n;} public int Extra(){return n;");
            Assert.False(await editor.同期Async());
            Assert.Empty(updates);
            var replacement=expected.Replace("return n;","return n+1;",StringComparison.Ordinal);
            await editor.Change(replacement);
            Assert.True(await editor.同期Async());
            var edited=Assert.Single(updates).Source.Files.Single(file=>file.Path==path).Text;
            Assert.Equal(legacy.Remove(originalPart.Start,originalPart.Length).Insert(originalPart.Start,frame.Prefix+replacement+frame.Suffix),edited);
        });
    }
    [Fact]public async Task ViewSourceShowsRecordAndEditableMemberTogetherEvenWhenTheRecordHasADiagnostic(){
        var definition=Designer.CreateStarterView(Designer.EmptyManagedDatabase("db","DB"),"Recent","",_=>"throw new System.NotImplementedException();");
        var target=Designer.Objects(definition).Single(item=>item.Name=="Recent");
        var record=Designer.ReadObjectDefinition(definition,target).Parts.Single(part=>part.Role=="Record");
        var diagnostic=new DiagnosticInfo("CS0246","結果型の診断",record.Path,record.Start+record.Text.IndexOf("int",StringComparison.Ordinal),3);
        var updates=new List<Definition>();
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestEditor? editor=null;
            var rendered=await renderer.RenderComponentAsync<TestEditor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"定義",definition},{"対象",target},{"表示モード","Source"},{"Capture",(Action<TestEditor>)(value=>editor=value)},
                {"検証診断",new[]{diagnostic}},
                {"定義変更時",EventCallback.Factory.Create<Definition>(updates,(Definition value)=>updates.Add(value))}
            }));
            var html=System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.DoesNotContain("<select",html);
            Assert.DoesNotContain("タブ切替時に定義を同期します",html);
            Assert.DoesNotContain("構造は左のツリーで編集できます",html);
            Assert.Contains("比較エディター",html);
            Assert.Contains("結果型の診断",html);
            Assert.Contains("throw new System.NotImplementedException();",editor!.Code);
            await editor.Change("                throw new System.NotSupportedException();");
            Assert.True(await editor.同期Async());
            var updated=Designer.ReadObjectDefinition(Assert.Single(updates),target);
            Assert.Equal(record.Text,updated.Parts.Single(part=>part.Role=="Record").Text);
            Assert.Contains("NotSupportedException",updated.Parts.Single(part=>part.Role=="Member").Text);
        });
    }
    [Fact]public async Task IncompleteViewBodyCanMoveToTheDatabaseDraft(){
        var definition=Designer.ApplyQuery(Designer.Empty("db","DB"),
            new("Recent","",DatabaseQueryKind.View,[new("Id","int",false)],[],"","throw new System.NotImplementedException();"));
        var target=Designer.Objects(definition).Single(item=>item.Name=="Recent");
        var updates=new List<Definition>();
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestEditor? editor=null;
            await renderer.RenderComponentAsync<TestEditor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"定義",definition},{"対象",target},{"表示モード","Source"},{"Capture",(Action<TestEditor>)(value=>editor=value)},
                {"定義変更時",EventCallback.Factory.Create<Definition>(updates,(Definition value)=>updates.Add(value))}
            }));
            await editor!.Change("                return default");
            Assert.False(await editor.同期Async());
            Assert.Empty(updates);
            Assert.True(await editor.同期Async(DBへ移動か:true));
            Assert.Contains("return default",Designer.ReadObjectDefinition(Assert.Single(updates),target).Parts.Single(part=>part.Role=="Member").Text);
            await editor.Change("return default;} public int Extra(){return 1");
            Assert.False(await editor.同期Async(DBへ移動か:true));
            Assert.Single(updates);
        });
    }
    [Fact]public void ReviewFormattingKeepsTheDiagnosticOnTheSameToken(){
        const string source="namespace DB{\r\n    public partial struct Row{\r\n        [global::Seamless.Database.Key]        public partial int Id{get;}\r\n\r\npublic int Find()=>Id.vKey;\r\n}\r\n}\r\n";
        var display=Designer.FormatCompactSource(source);
        Assert.Contains("[global::Seamless.Database.Key]\n        public partial int Id",display);
        Assert.Contains("\n        public int Find()=>Id.vKey;",display);
        Assert.DoesNotContain("\n\n",display);
        var position=source.IndexOf("vKey",StringComparison.Ordinal);
        var mapped=Designer.FormattedPositions(source,display,[position,position+3]);
        Assert.Equal("vKey",display[mapped[0]..(mapped[1]+1)]);
    }
    public sealed class TestEditor:対象定義エディター{
        [Parameter]public Action<TestEditor> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
        public string Code=>(string)typeof(対象定義エディター).GetField("入力コード",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(this)!;
        public Task Change(string value)=>(Task)typeof(対象定義エディター).GetMethod("コード変更時Async",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(this,[value])!;
    }
    private static void AssertSdkCompilation(SourceSnapshot source){
        var options=new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp14);
        var trees=source.Files.Select(file=>Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(file.Text,options,file.Path));
        var compilation=Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("QueryPreservation_"+Guid.NewGuid().ToString("N"),trees,global::Seamless.Management.SourceEditor.PlatformReferences(),new(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary,nullableContextOptions:Microsoft.CodeAnalysis.NullableContextOptions.Enable));
        Microsoft.CodeAnalysis.GeneratorDriver driver=Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create([Microsoft.CodeAnalysis.GeneratorExtensions.AsSourceGenerator(new Seamless.Database.Generator.DatabaseSchemaGenerator()),Microsoft.CodeAnalysis.GeneratorExtensions.AsSourceGenerator(new Seamless.Database.Generator.DatabaseContainerGenerator())],parseOptions:options);
        driver.RunGeneratorsAndUpdateCompilation(compilation,out var output,out var diagnostics);Assert.DoesNotContain(diagnostics,item=>item.Severity==Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        using var image=new MemoryStream();var emitted=output.Emit(image);Assert.True(emitted.Success,string.Join("\n",emitted.Diagnostics));
    }
    private static CatalogObject Target()=>new("Item","Item","","Table","global::Sample.Tables.Item");
    private static Definition Declared()=>new("db","DB",DefinitionKind.Database,"Sample.Container","",new("1",[new("Definition.cs","using System; // import\nnamespace Sample{internal static partial class DatabaseGenerator;namespace Tables{\n// row documentation\npublic partial record struct Item(int Id,string Title){public string Describe()=>Title;}\npublic record struct Other(int Value);}}")],[]));
}
