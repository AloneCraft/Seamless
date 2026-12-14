using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Management;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class CSharpCodeCompletionTests{
    [Theory]
    [InlineData("return F(x$$", ");", 0)]
    [InlineData("return F(G(x$$);", "));", 2)]
    [InlineData("return F(x$$);", ");", 2)]
    [InlineData("return F(x +$$);", null, 0)]
    [InlineData("return F(x$$, y);", null, 0)]
    [InlineData("return F(\"x$$\");", null, 0)]
    public void ClosingPreviewOnlyCompletesAStatementAtTheCaret(string input,string? expected,int existing){
        var position=input.IndexOf("$$",StringComparison.Ordinal);
        var source="class C{int M(){"+input.Remove(position,2)+"\n}}";
        var result=CSharpCodeCompletion.ClosingStatement(source,position+"class C{int M(){".Length,null);
        Assert.Equal(expected,result?.Text);
        Assert.Equal(existing,result?.Existing??0);
    }

    [Fact]
    public void CompletionPrefersCandidatesThatMatchTheTypedCase(){
        var (source,position)=Input("class C{int t1; int M(C q)=>q.t$$;}");
        var result=new CSharpCodeCompletion().Complete(source,"Code.cs",position);
        Assert.Equal("t1",result.Items[0].InsertText);
        Assert.Contains(result.Items,item=>item.InsertText=="ToString");
    }

    [Fact]
    public void MethodSignatureHighlightsTheArgumentAfterAComma(){
        var (source,position)=Input("class C{void Call(string name,int count){} void Run()=>Call(\"value\",$$);}");
        var hints=new CSharpCodeCompletion().Constructors(source,"Code.cs",position,null,default,includeMethods:true);
        var hint=Assert.Single(hints);
        Assert.Equal("Call",hint.Type);
        Assert.Equal(1,hint.ActiveParameter);
        Assert.Equal("int count",hint.Parameters[1]);
    }

    [Fact]
    public void CompletionListsDeclaredRecordPropertiesBeforeOtherMembers(){
        var (source,position)=Input("""
            using Seamless.Linq;
            namespace D;
            public readonly record struct Row(int Zebra,int Id){
                public int Alpha=>Id;
                public int AMethod()=>0;
            }
            public static class Extensions{
                extension(Row row){public int LocalProperty=>0;}
            }
            class Test{int Read(Row row)=>row.$$;}
            """);
        var result=new CSharpCodeCompletion().Complete(source,"Code.cs",position);
        Assert.Equal(new[]{"Zebra","Id","Alpha"},result.Items.Take(3).Select(item=>item.InsertText));
        Assert.All(result.Items.Take(3),item=>Assert.True(item.DeclaredProperty));
        Assert.All(result.Items.Skip(3),item=>Assert.False(item.DeclaredProperty));
        Assert.Contains(result.Items.Skip(3),item=>item.InsertText=="LocalProperty");
        Assert.Contains(result.Items.Skip(3),item=>item.InsertText=="NoHoist");
        Assert.Contains(result.Items.Skip(3),item=>item.InsertText=="NoReuse");
        Assert.Contains(result.Items.Skip(3),item=>item.InsertText=="AMethod");
    }

    [Theory]
    [InlineData("q.t1",true,false)]
    [InlineData("q.t1",true,true)]
    [InlineData("Tables.t1",false,true)]
    public void QueryRangeCompletionDistinguishesATableFromItsRowType(string collection,bool valid,bool singleColumn){
        ColumnDesign[] columns=singleColumn?[new("Id","int",true)]:
            [new("Id","int",true),new("Zebra","int",false),new("Alpha","int",false)];
        var definition=Designer.Apply(Designer.EmptyManagedDatabase("db0","db0"),new("t1","",columns,[]));
        definition=Designer.CreateStarterView(definition,"v1","",type=>"return from row in "+collection+" select new "+type+"(row.__marker__);");
        var file=Assert.Single(definition.Source.Files);
        var position=file.Text.IndexOf("__marker__",StringComparison.Ordinal);
        Assert.True(position>=0);
        var source=definition.Source with{Files=[file with{Text=file.Text.Remove(position,"__marker__".Length)}]};
        var result=new CSharpCodeCompletion().Complete(source,file.Path,position,new RuntimeCompiler().CompileSchemaForEditing,CancellationToken.None);
        if(!valid){
            Assert.Empty(result.Items);
            Assert.Contains("q.テーブル名",result.UnavailableReason);
            return;
        }
        Assert.Equal(columns.Select(column=>column.Name),result.Items.Take(columns.Length).Select(item=>item.InsertText));
        Assert.Contains(result.Items.Skip(columns.Length),item=>item.InsertText=="ToString");
    }

    [Theory]
    [InlineData("new global::D.Row(",0)]
    [InlineData("new(",0)]
    [InlineData("new global::D.Row(1,",1)]
    [InlineData("new(1,",1)]
    public void ConstructorHintUsesTheActualTypeAndCurrentArgument(string expression,int active){
        var (source,position)=Input("namespace D; record Row(int Id,string Name); class C{Row Get()=>"+expression+"$$;}");
        var hints=new CSharpCodeCompletion().Constructors(source,"Code.cs",position,null,CancellationToken.None);
        var signature=Assert.Single(hints,item=>item.Parameters.Length==2);
        Assert.Equal(new[]{"int Id","string Name"},signature.Parameters);
        Assert.Equal(active,signature.ActiveParameter);
        Assert.False(signature.FromReturnType);
    }

    [Theory]
    [InlineData("new global::D.Row(1)$$")]
    [InlineData("new(1)$$")]
    public void ConstructorHintClosesAfterTheArgumentList(string expression){
        var (source,position)=Input("namespace D; record Row(int Id); class C{Row Get()=>"+expression+";}");
        Assert.Empty(new CSharpCodeCompletion().Constructors(source,"Code.cs",position,null,CancellationToken.None));
    }

    [Theory]
    [InlineData(";",false)]
    [InlineData("{public Row():this(0,0){}}",true)]
    public void PositionalRecordShowsOnlyDeclaredConstructorChoices(string declaration,bool explicitDefault){
        var (source,position)=Input("namespace D; readonly record struct Row(int Id,int Column)"+declaration+" class C{Row Get()=>new Row(42,$$);}");
        var hints=new CSharpCodeCompletion().Constructors(source,"Code.cs",position,null,CancellationToken.None);
        Assert.Equal(explicitDefault,hints.Any(item=>item.Parameters.Length==0));
        var positional=Assert.Single(hints,item=>item.Parameters.Length==2);
        Assert.Equal(1,positional.ActiveParameter);
    }

    [Fact]
    public void ViewProjectionCanSuggestItsDeclaredRowTypeWhenTargetTypedNewIsUnbound(){
        var (definition,path,position)=Query("q.aa.Select(p=>new(",view:true);
        var hints=new CSharpCodeCompletion().Constructors(definition.Source,path,position,new RuntimeCompiler().CompileSchemaForEditing,CancellationToken.None);
        var signature=Assert.Single(hints,item=>item.Parameters.Contains("int Id"));
        Assert.True(signature.FromReturnType);
        Assert.Equal(0,signature.ActiveParameter);
    }

    [Fact]
    public void ViewProjectionPreviewsAnExplicitConstructorWithoutConsumingExistingParentheses(){
        var definition=Designer.Apply(Designer.EmptyManagedDatabase("db0","db0"),new("t1","",[new("Id","int",true)],[]));
        definition=Designer.CreateStarterView(definition,"v1","",type=>"return q.t1.Select(p=>new "+type+"(p.Id));");
        var file=Assert.Single(definition.Source.Files);
        var position=file.Text.LastIndexOf("new ",StringComparison.Ordinal)+4;
        var arguments=file.Text.IndexOf("(p.Id)",position,StringComparison.Ordinal);
        var compiler=new RuntimeCompiler();
        foreach(var hasOpening in new[]{false,true}){
            var text=file.Text.Remove(position,arguments-position+(hasOpening?0:"(p.Id)".Length));
            var source=definition.Source with{Files=[file with{Text=text}]};
            var preview=CSharpCodeCompletion.ConstructorPreview(source,file.Path,position,compiler.CompileSchemaForEditing);
            Assert.NotNull(preview);
            Assert.Equal(hasOpening?"Views.v1":"Views.v1(",preview.Value.Text);
            var accepted=text.Insert(position,preview.Value.Insert);
            var argumentStart=position+preview.Value.Advance;
            Assert.Equal('(',accepted[argumentStart-1]);
            if(!hasOpening){accepted=accepted.Insert(argumentStart,"p.Id");}
            Assert.Contains("new Views.v1(p.Id));",accepted);
            var final=source with{Files=[file with{Text=accepted}]};
            Assert.DoesNotContain(compiler.CompileSchemaForEditing(final).GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        }
    }

    [Fact]
    public void ViewProjectionCompletesRowPropertiesBeforeTheClosingParenthesis(){
        var definition=Designer.Apply(Designer.EmptyManagedDatabase("db0","db0"),new("t1","",[new("Id","int",true)],[]));
        definition=Designer.CreateStarterView(definition,"v1","",type=>"return q.t1.Select(p=>new "+type+"(p.Id));");
        var file=Assert.Single(definition.Source.Files);
        var position=file.Text.LastIndexOf("p.Id));",StringComparison.Ordinal)+2;
        var incomplete=definition.Source with{Files=[file with{Text=file.Text.Remove(position,2)}]};
        var result=new CSharpCodeCompletion().Complete(incomplete,file.Path,position,new RuntimeCompiler().CompileSchemaForEditing,CancellationToken.None);
        var candidate=Assert.IsType<CodeCompletionItem>(result.Items.FirstOrDefault());
        Assert.Equal("Id",candidate.InsertText);
        Assert.True(candidate.DeclaredProperty);
    }

    [Fact]
    public void ManagedProjectionWithAnExplicitResultTypeResolvesTheRowId(){
        var definition=Designer.Apply(Designer.EmptyManagedDatabase("db0","db0"),new("t1","",[new("Id","int",true)],[]));
        definition=Designer.CreateStarterView(definition,"v1","",_=>"return q.t1.Select(p=>new(p.Id+1));");
        var compiler=new RuntimeCompiler();
        var original=compiler.CompileSchemaForEditing(definition.Source);
        var file=Assert.Single(definition.Source.Files);
        var position=file.Text.LastIndexOf("p.Id+1",StringComparison.Ordinal)+2;
        Assert.Contains(original.GetDiagnostics(),item=>item.Id=="CS1061"&&item.Location.SourceSpan.Contains(position));
        var hints=new CSharpCodeCompletion();
        var hint=Assert.IsType<IdentifierHint>(hints.Hover(definition.Source,file.Path,position,compiler.CompileSchemaForEditing));
        Assert.Equal("Id",file.Text.Substring(hint.Start,hint.Length));
        Assert.Contains("Select の結果型",hint.Explanation);
        Assert.Contains("Ctrl+.",hint.Explanation);
        bool Validate(SourceSnapshot snapshot){
            using var compiled=compiler.Compile(snapshot);
            return compiled.AssemblyBytes.Length>0;
        }
        var signatures=hints.Constructors(definition.Source,file.Path,position,compiler.CompileSchemaForEditing,CancellationToken.None);
        Assert.Contains(signatures,signature=>signature.FromReturnType&&signature.Parameters.Contains("int Id"));
        var repair=Assert.Single(hints.QuickFixes(definition.Source,file.Path,position,compiler.CompileSchemaForEditing,Validate));
        Assert.Equal("q.t1.Select(p=>new(p.Id+1))",repair.Before);
        Assert.Equal("q.t1.Select(p=>new global::db0.Views.v1(p.Id+1))",repair.After);
        Assert.Empty(hints.QuickFixes(definition.Source,file.Path,position,compiler.CompileSchemaForEditing,_=>false));
        Assert.Equal(" global::db0.Views.v1",repair.Insert);
        Assert.Equal(file.Text.LastIndexOf("new(",StringComparison.Ordinal)+3,repair.Start);
        Assert.Equal(0,repair.Length);
        var explicitDefinition=definition with{Source=definition.Source with{
            Files=[file with{Text=file.Text.Insert(repair.Start,repair.Insert)}]
        }};
        using var built=compiler.Compile(explicitDefinition.Source);
        Assert.DoesNotContain(built.Result.Diagnostics,item=>item.Severity=="Error");
        file=Assert.Single(explicitDefinition.Source.Files);
        position=file.Text.LastIndexOf("p.Id+1",StringComparison.Ordinal)+2;
        var member=Assert.IsType<IdentifierHint>(hints.Hover(explicitDefinition.Source,file.Path,position,compiler.CompileSchemaForEditing));
        Assert.Equal("int t1.Id",member.Declaration);
        Assert.Null(member.Explanation);
        var parameter=Assert.IsType<IdentifierHint>(hints.Hover(explicitDefinition.Source,file.Path,position-2,compiler.CompileSchemaForEditing));
        Assert.Equal("global::db0.Tables.t1 p",parameter.Declaration);
        Assert.Equal("Parameter",parameter.Kind);
        Assert.Null(hints.Hover(explicitDefinition.Source,file.Path,file.Text.IndexOf("Select(row",StringComparison.Ordinal),compiler.CompileSchemaForEditing));
    }

    [Theory]
    [InlineData("new(p.Missing)")]
    [InlineData("new(p.Id,p.Id)")]
    public void ProjectionDoesNotOfferATypeNameWhenItCannotRepairTheCode(string expression){
        var definition=Designer.Apply(Designer.EmptyManagedDatabase("db0","db0"),new("t1","",[new("Id","int",true)],[]));
        definition=Designer.CreateStarterView(definition,"v1","",_=>"return q.t1.Select(p=>"+expression+");");
        var file=Assert.Single(definition.Source.Files);
        var position=file.Text.LastIndexOf(expression,StringComparison.Ordinal)+expression.IndexOf('(')+1;
        var compiler=new RuntimeCompiler();
        Assert.Empty(new CSharpCodeCompletion().QuickFixes(definition.Source,file.Path,position,compiler.CompileSchemaForEditing,
            _=>throw new InvalidOperationException("The invalid edit must be rejected before full compilation.")));
    }

    [Theory]
    [InlineData("record Row(int Id);","p.K$$ey.Id",true)]
    [InlineData("record Row(int Id){public int Key=>0;}","p.Key.I$$d",true)]
    [InlineData("record Row(int Id){public Row Key=>this;}","p.K$$ey.Id",false)]
    [InlineData("record Row(int Value);","p.K$$ey.Id",false)]
    [InlineData("record Row(int Id);","p./* separator */K$$ey.Id",false)]
    public void QuickFixOffersDirectRowAccessOnlyWhenItCompiles(string row,string member,bool valid){
        var (source,position)=Input(row+" class C{int M(Row p)=>"+member+";}");
        var compiler=new RuntimeCompiler();
        var fixes=new CSharpCodeCompletion().QuickFixes(source,"Code.cs",position,compiler.CompileSchemaForEditing,snapshot=>{
            using var compiled=compiler.Compile(snapshot);
            return compiled.AssemblyBytes.Length>0;
        });
        if(!valid){Assert.Empty(fixes);return;}
        var repair=Assert.Single(fixes);
        Assert.Equal("p.Key.Id",repair.Before);
        Assert.Equal("p.Id",repair.After);
        Assert.Equal(".Key",Assert.Single(source.Files).Text.Substring(repair.Start,repair.Length));
        Assert.Empty(repair.Insert);
    }

    [Theory]
    [InlineData("Id","int",false,true)]
    [InlineData("Id","int",true,true)]
    [InlineData("OtherId","int",true,false)]
    [InlineData("Id","string",false,false)]
    public void UnionRepairProjectsBothOperandsOnlyWhenTheViewCompiles(string column,string type,bool trailingDot,bool valid){
        var definition=Designer.Apply(Designer.EmptyManagedDatabase("db1","db1"),new("t1","",[new("Id","int",true)],[]));
        definition=Designer.Apply(definition,new("t2","",[new(column,type,true)],[]));
        const string call="q.t1.Union(q.t2)";
        var expression=call+(trailingDot?".":"");
        definition=Designer.CreateStarterView(definition,"Union","",_=>"return "+call+";");
        var source=definition.Source;
        var file=Assert.Single(source.Files);
        if(trailingDot){file=file with{Text=file.Text.Replace(call+";",expression+";")};source=source with{Files=[file]};}
        var start=file.Text.LastIndexOf(expression,StringComparison.Ordinal);
        Assert.True(start>=0);
        var position=trailingDot?start+expression.Length:start;
        var compiler=new RuntimeCompiler();
        var hints=new CSharpCodeCompletion();
        if(trailingDot){
            var completion=hints.Complete(source,file.Path,position,compiler.CompileSchemaForEditing,CancellationToken.None);
            Assert.Empty(completion.Items);
            Assert.Contains("Union の戻り型",completion.UnavailableReason);
        }else{
            Assert.Contains(compiler.CompileSchemaForEditing(definition.Source).GetDiagnostics(),diagnostic=>diagnostic.Id is "CS1929" or "CS0411");
        }
        var fixes=hints.QuickFixes(source,file.Path,position,compiler.CompileSchemaForEditing,snapshot=>{
            using var built=compiler.Compile(snapshot);
            return built.AssemblyBytes.Length>0;
        });
        if(!valid){Assert.Empty(fixes);return;}
        var fix=Assert.Single(fixes);
        Assert.Equal(expression,fix.Before);
        Assert.Equal(start,fix.Start);
        Assert.Equal(expression.Length,fix.Length);
        Assert.Contains("q.t1.Select(row => new global::db1.Views.Union(row.Id)).Union(q.t2.Select(row => new global::db1.Views.Union(row.Id)))",fix.After);

        var text=file.Text.Remove(fix.Start,fix.Length).Insert(fix.Start,fix.Insert+".");
        var revised=definition.Source with{Files=[file with{Text=text}]};
        var continued=hints.Complete(revised,file.Path,fix.Start+fix.Insert.Length+1,compiler.CompileSchemaForEditing,CancellationToken.None);
        Assert.Contains(continued.Items,item=>item.InsertText=="Select");
    }

    [Fact]
    public void UnionWithTheSameInputTypeStillOffersMemberCompletion(){
        var definition=Designer.Apply(Designer.EmptyManagedDatabase("db1","db1"),new("t1","",[new("Id","int",true)],[]));
        const string call="q.t1.Union(q.t1)";
        const string expression=call+".";
        definition=Designer.CreateStarterView(definition,"Union","",_=>"return "+call+";");
        var file=Assert.Single(definition.Source.Files);
        file=file with{Text=file.Text.Replace(call+";",expression+";")};
        var source=definition.Source with{Files=[file]};
        var position=file.Text.LastIndexOf(expression,StringComparison.Ordinal)+expression.Length;
        var compiler=new RuntimeCompiler();
        var hints=new CSharpCodeCompletion();
        Assert.Contains(hints.Complete(source,file.Path,position,compiler.CompileSchemaForEditing,CancellationToken.None).Items,item=>item.InsertText=="Select");
        Assert.Empty(hints.QuickFixes(source,file.Path,position,compiler.CompileSchemaForEditing,_=>true));
    }

    [Fact]
    public void NewManagedViewQualifiesItsOwnResultTypeWithoutImportingTheNamespace(){
        var definition=Designer.CreateStarterView(Designer.EmptyManagedDatabase("db0","db0"),"v1","",Seamless.Management.Components.管理ワークスペース.新規ビュー本体);
        var text=Assert.Single(definition.Source.Files).Text;
        Assert.DoesNotContain("using global::db0.Views;",text);
        Assert.Contains("Set.Empty<global::db0.Views.@v1>()",text);
        Assert.Contains("new global::db0.Views.@v1(row.Id)",text);
        using var built=new RuntimeCompiler().Compile(definition.Source);
        Assert.DoesNotContain(built.Result.Diagnostics,item=>item.Severity=="Error");
        var member=Designer.ReadObjectDefinition(definition,Designer.Objects(definition).Single(item=>item.Id=="v1")).Parts.Single(part=>part.Role=="Member");
        var line=Designer.ObjectPartFirstLine(definition.Source,member,includeExtension:true);
        Assert.Contains("extension(",text.Replace("\r\n","\n",StringComparison.Ordinal).Split('\n')[line-1]);
    }

    [Fact]
    public void ManagedViewsShareOneNamespaceAndCompileWithLinq(){
        var definition=Designer.EmptyManagedDatabase("db0","db0");
        definition=Designer.Apply(definition,new("t0","",[new("Id","int",true)],[]));
        definition=Designer.CreateStarterView(definition,"v1","",type=>"return q.t0.Where(row=>row.Id>0).Select(row=>new "+type+"(row.Id));");
        definition=Designer.CreateStarterView(definition,"v2","",type=>"return from row in q.t0 select new "+type+"(row.Id);");
        var text=Assert.Single(definition.Source.Files).Text;
        var root=Assert.IsType<NamespaceDeclarationSyntax>(Assert.Single(SyntaxFactory.ParseCompilationUnit(text).Members));
        Assert.Equal("db0",root.Name.ToString());
        Assert.Equal(new[]{"global::System.Linq","global::Seamless.Linq"},root.Usings.Select(item=>item.Name!.ToString()));
        var views=Assert.Single(root.Members.OfType<NamespaceDeclarationSyntax>(),item=>item.Name is IdentifierNameSyntax name&&name.Identifier.ValueText=="Views");
        Assert.Equal(new[]{"v1","v2"},views.Members.OfType<RecordDeclarationSyntax>().Select(item=>item.Identifier.ValueText));
        using var built=new RuntimeCompiler().Compile(definition.Source);
        Assert.DoesNotContain(built.Result.Diagnostics,item=>item.Severity=="Error");
    }

    [Theory]
    [InlineData(true,false)]
    [InlineData(false,false)]
    [InlineData(true,true)]
    public void ManagedViewsConsolidateLegacyNamespacesWhenBindingsArePreserved(bool qualified,bool targetTyped){
        var definition=Designer.EmptyManagedDatabase("db0","db0");
        definition=Designer.Apply(definition,new("t0","",[new("Id","int",true)],[]));
        var file=Assert.Single(definition.Source.Files);
        var original=file.Text.Replace("    using global::System.Linq;\n","",StringComparison.Ordinal)
            .Replace("    using global::Seamless.Linq;\n","",StringComparison.Ordinal);
        var legacy="""
            namespace @db0{
                namespace @Views{
                    using System.Linq;
                    // This declaration must keep its comment and imports.
                    public readonly record struct @v1(int @Id);
                }
            }
            namespace @db0{
                using global::System.Linq;
                using global::Seamless.Linq;
                using global::db0.Views;
                public static partial class DatabaseQueries{
                    extension(global::db0.DatabaseContainer.IReader q){
                        public global::Seamless.Collections.ISet<global::db0.Views.@v1> Legacy{
                            get{return q.t0.Where(row=>row.Id>0).Select(row=>new global::db0.Views.@v1(row.Id));}
                        }
                    }
                }
            }
            """;
        const string projection="q.t0.Select(p=>new(p.Key.Id+1))";
        if(targetTyped){legacy=legacy.Replace("q.t0.Where(row=>row.Id>0).Select(row=>new global::db0.Views.@v1(row.Id))",projection,StringComparison.Ordinal);}
        if(!qualified){legacy=legacy.Replace("global::db0.Views.@v1","@v1",StringComparison.Ordinal);}
        definition=definition with{Source=definition.Source with{Files=[file with{Text=original+"\n"+legacy}]}};
        using var baseline=new RuntimeCompiler().Compile(definition.Source);
        var view=Designer.ReadObjectDefinition(definition,Designer.Objects(definition).Single(item=>item.Id=="Legacy"));
        var member=view.Parts.Single(item=>item.Role=="Member");
        var edit=Designer.ApplyObjectSource(definition,view,member.Id,member.Text.Replace("row.Id>0","row.Id>1",StringComparison.Ordinal),new RuntimeCompiler().CompileSchemaForEditing);
        definition=Assert.IsType<Definition>(edit.Definition);
        var text=Assert.Single(definition.Source.Files).Text;
        var roots=SyntaxFactory.ParseCompilationUnit(text).Members.OfType<NamespaceDeclarationSyntax>().ToArray();
        var database=Assert.Single(roots,block=>block.Members.OfType<ClassDeclarationSyntax>().Any(type=>type.Identifier.ValueText=="DatabaseContainer"));
        Assert.Contains(database.Members.OfType<NamespaceDeclarationSyntax>(),block=>block.Members.OfType<RecordDeclarationSyntax>().Any(record=>record.Identifier.ValueText=="v1"));
        Assert.Contains("// This declaration must keep its comment and imports.",database.ToFullString());
        Assert.Contains(targetTyped?projection:"row.Id>1",text);
        Assert.Equal(qualified?1:2,roots.Length);
        Assert.Equal(!qualified,text.Contains("using global::db0.Views;",StringComparison.Ordinal));
        using var built=new RuntimeCompiler().Compile(definition.Source);
        var errors=built.Result.Diagnostics.Where(item=>item.Severity=="Error").Select(item=>(item.Code,item.Message)).ToArray();
        if(targetTyped){Assert.Equal(baseline.Result.Diagnostics.Where(item=>item.Severity=="Error").Select(item=>(item.Code,item.Message)),errors);}
        else{Assert.Empty(errors);}
    }
    [Theory]
    [InlineData("q.","aa,ab,Sales")]
    [InlineData("q.Sales.","aa")]
    public void ManagedQueryCompletesTheGeneratedReader(string expression,string expected){
        var (definition,path,position)=Query(expression);
        var result=new CSharpCodeCompletion().Complete(definition.Source,path,position,new RuntimeCompiler().CompileSchemaForEditing,CancellationToken.None);
        Assert.Null(result.UnavailableReason);
        Assert.All(expected.Split(','),name=>Assert.Contains(result.Items,item=>item.InsertText==name));
        if(expression=="q.Sales."){Assert.DoesNotContain(result.Items,item=>item.InsertText=="ab");}
    }

    [Theory]
    [InlineData("q.","aa","ab")]
    [InlineData("global::","System","Seamless")]
    public void ViewGetterCompletesBeforeTheReturnStatementIsFinished(string expression,string first,string second){
        var (definition,path,position)=Query(expression,view:true);
        var completion=new CSharpCodeCompletion();
        var result=completion.Complete(definition.Source,path,position,new RuntimeCompiler().CompileSchemaForEditing,CancellationToken.None);
        Assert.Null(result.UnavailableReason);
        Assert.Contains(result.Items,item=>item.InsertText==second);
        var index=Array.FindIndex(result.Items,item=>item.InsertText==first);
        Assert.True(index>=0);
        Assert.Contains("return "+expression+first,completion.Apply(definition.Source,result,index).Files.Single(file=>file.Path==path).Text);
    }

    private static (Definition Definition,string Path,int Position) Query(string expression,bool view=false){
        const string path="Queries/PickTable.cs";
        var definition=Designer.AddSchema(Designer.Empty("completion","Completion"),"Sales");
        foreach(var (name,schema) in new[]{("aa",""),("ab",""),("aa","Sales")}){
            definition=Designer.Apply(definition,new(name,schema,[new("Id","int",true)],[]));
        }
        var kind=view?DatabaseQueryKind.View:DatabaseQueryKind.TableFunction;
        definition=Designer.ApplyQuery(definition,new("PickTable","",kind,[new("Id","int",false)],[],view?"":"ISet<PickTableResult>","return default;"));
        var statement="return "+expression+(view?"":";");
        var files=definition.Source.Files.Select(file=>file.Path==path?file with{Text=file.Text.Replace("return default;",statement,StringComparison.Ordinal)}:file).ToArray();
        var text=files.Single(file=>file.Path==path).Text;
        var body=text.IndexOf(statement,StringComparison.Ordinal);
        Assert.True(body>=0);
        return(definition with{Source=definition.Source with{Files=files}},path,body+"return ".Length+expression.Length);
    }

    [Theory]
    [InlineData("class C { void M(){global::System.Collections.Generic.Li$$ value;} }","List")]
    [InlineData("class C { void M(){global::Sys$$ value;} }","System")]
    [InlineData("class C { void M(){string text=\"x\";text.Sub$$;} }","Substring")]
    [InlineData("class C { void M(){string? text=null;text?.Sub$$;} }","Substring")]
    [InlineData("class C { void M(){System.Math.Sq$$;} }","Sqrt")]
    [InlineData("class C { void M(int amount){int total=1; var x=amo$$;} }","amount")]
    [InlineData("class C { void M(){int total=1; var x=tot$$;} }","total")]
    [InlineData("using System.Linq; class C { void M(){int[] values=[];values.Whe$$;} }","Where")]
    public void SemanticSymbolsAreOfferedInIncompleteSource(string marked,string expected){
        var (source,position)=Input(marked);
        var result=new CSharpCodeCompletion().Complete(source,"Code.cs",position);
        Assert.Null(result.UnavailableReason);
        Assert.Contains(result.Items,item=>item.InsertText==expected);
        Assert.All(result.Items,item=>Assert.NotEmpty(item.DisplayText));
    }

    [Fact]
    public void ReceiverAccessibilityAndStaticRulesComeFromSemanticBinding(){
        var (source,position)=Input("class Other {private int Secret;public int Visible;public static int Shared;} class C {void M(){Other value=new();value.$$;}}");
        var result=new CSharpCodeCompletion().Complete(source,"Code.cs",position);
        Assert.Contains(result.Items,item=>item.InsertText=="Visible");
        Assert.DoesNotContain(result.Items,item=>item.InsertText is "Secret" or "Shared");
    }

    [Theory]
    [InlineData("class C {void M(){var x=\"System.$$\";}}")]
    [InlineData("class C {void M(){// System.$$\n}}")]
    [InlineData("class C {void M(){unknown.$$;}}")]
    public void UnavailableContextsDoNotOfferUnrelatedGlobalCandidates(string marked){
        var (source,position)=Input(marked);
        var result=new CSharpCodeCompletion().Complete(source,"Code.cs",position);
        Assert.Empty(result.Items);
        Assert.NotNull(result.UnavailableReason);
    }

    [Fact]
    public void ApplyReplacesTheWholeIdentifierAndRejectsChangesInAnySourceFile(){
        var (source,position)=Input("class C {void M(){string text=\"\";text.Sub$$wrong;}}");
        source=source with{Files=[..source.Files,new("Other.cs","class Other {}") ]};
        var completion=new CSharpCodeCompletion();
        var result=completion.Complete(source,"Code.cs",position);
        var index=Array.FindIndex(result.Items,item=>item.InsertText=="Substring");
        Assert.True(index>=0);
        var applied=completion.Apply(source,result,index);
        Assert.Contains("text.Substring;",applied.Files[0].Text);
        Assert.DoesNotContain("wrong",applied.Files[0].Text);
        var changed=source with{Files=[source.Files[0],new("Other.cs","class Changed {}") ]};
        var error=Assert.Throws<ManagementException>(()=>completion.Apply(changed,result,index));
        Assert.Equal("Conflict",error.Code);
    }

    [Fact]
    public void DeclaredTypesAndDefinesAreResolvedAcrossFilesWithoutRunningInitializers(){
        var (source,position)=Input("class C {void M(){Dangerous.$$;}}");
        source=source with{Defines=["FEATURE"],Files=[..source.Files,new("Types.cs","#if FEATURE\nclass Dangerous {static Dangerous()=>throw new System.Exception();public static int Count=>throw new System.Exception();}\n#endif")]};
        var result=new CSharpCodeCompletion().Complete(source,"Code.cs",position);
        Assert.Contains(result.Items,item=>item.InsertText=="Count");
    }

    [Fact]
    public void CandidateCountIsBoundedAndCancellationIsHonored(){
        var members=string.Join(" ",Enumerable.Range(0,125).Select(index=>$"public int Value{index};"));
        var (source,position)=Input("class Many {"+members+"} class C {void M(){Many value=new();value.Val$$;}}");
        var completion=new CSharpCodeCompletion();
        var result=completion.Complete(source,"Code.cs",position);
        Assert.Equal(CSharpCodeCompletion.MaximumItems,result.Items.Length);
        Assert.True(result.Limited);
        using var cancelled=new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(()=>completion.Complete(source,"Code.cs",position,cancelled.Token));
    }

    private static (SourceSnapshot Source,int Position) Input(string marked){
        var position=marked.IndexOf("$$",StringComparison.Ordinal);
        Assert.True(position>=0);
        return(new("completion",[new("Code.cs",marked.Replace("$$","",StringComparison.Ordinal))],[]),position);
    }
}
