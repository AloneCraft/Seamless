using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RdbmsApi=global::Seamless.Database.Rdbms;

namespace Test.Seamless.Database.Rdbms;

public sealed class GeneratedRoutineBindingTests{
    [Fact,Trait("Category","Unit")]
    public void Generate_MapsOriginalNamesToActualGeneratedMethods(){
        var integer=new RdbmsApi.DatabaseType(RdbmsApi.DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var column=new RdbmsApi.ColumnCatalog(0,"value",integer,false);
        var catalog=new RdbmsApi.DatabaseCatalog("db name",[
            new RdbmsApi.SchemaCatalog("class",[new RdbmsApi.TableCatalog("A_B",[column],null)],routines:[
                new("class","A B",RdbmsApi.RoutineKind.ScalarFunction,integer,[],[],"SELECT 1",false,0,1),
                new("class","A-B",RdbmsApi.RoutineKind.StoredProcedure,null,[new(0,"@answer",integer,true)],[],"SELECT 2",false,0,0),
                new("class","for",RdbmsApi.RoutineKind.TableFunction,null,[],[column],"SELECT 3",false,1,0),
            ])]);
        foreach(var preserve in new[]{false,true}){
            var generated=RdbmsApi.CSharpDatabaseGenerator.Generate(catalog,preserveSqlRows:preserve,executableViews:true);
            Assert.Equal(3,generated.Routines.Count);
            var scalar=Assert.Single(generated.Routines,static item=>item.SourceName=="A B");
            var procedure=Assert.Single(generated.Routines,static item=>item.SourceName=="A-B");
            var function=Assert.Single(generated.Routines,static item=>item.SourceName=="for");
            Assert.Equal(RdbmsApi.RoutineKind.ScalarFunction,scalar.Kind);
            Assert.Equal(RdbmsApi.RoutineKind.StoredProcedure,procedure.Kind);
            Assert.Equal(RdbmsApi.RoutineKind.TableFunction,function.Kind);
            Assert.NotEqual(scalar.MethodName,procedure.MethodName);
            Assert.NotEqual("A_B",scalar.MethodName);
            Assert.NotEqual("A_B",procedure.MethodName);
            Assert.Equal("for",function.MethodName);
            Assert.All(generated.Routines,item=>{
                Assert.Equal("db name",item.SourceDatabaseName);
                Assert.Equal("class",item.SourceSchemaName);
                // 関数は I<スキーマ>Reader への拡張メソッドとして Functions.<スキーマ> に、ストアドプロシージャはスキーマのクラスに置く。
                Assert.Equal(generated.DatabaseName+(item.Kind==RdbmsApi.RoutineKind.StoredProcedure?".Schemas.class":".Functions.class"),item.DeclaringTypeName);
                Assert.Equal(generated.DatabaseName+".cs",item.SourceFile);
                Assert.True(item.IsStub);
                Assert.Contains("requires relational-algebra execution",item.CSharpSource,StringComparison.Ordinal);
                AssertSourceContainsRoutine(Assert.Single(generated.Files,file=>file.RelativePath==item.SourceFile).Content,item);
            });
            Assert.Contains(" "+scalar.MethodName+"(",scalar.CSharpSource,StringComparison.Ordinal);
            Assert.Contains(" "+procedure.MethodName+"(",procedure.CSharpSource,StringComparison.Ordinal);
            Assert.Contains(" @for(",function.CSharpSource,StringComparison.Ordinal);
            Assert.Contains("answer=default!",procedure.CSharpSource,StringComparison.Ordinal);
        }
        var empty=RdbmsApi.CSharpDatabaseGenerator.Generate(new RdbmsApi.DatabaseCatalog("empty",[]));
        Assert.Empty(empty.Routines);
    }

    internal static void AssertSourceContainsRoutine(string source,RdbmsApi.GeneratedRoutineBinding binding){
        var expected=Assert.IsType<MethodDeclarationSyntax>(SyntaxFactory.ParseMemberDeclaration(binding.CSharpSource));
        var methods=SyntaxFactory.ParseCompilationUnit(source).DescendantNodes().OfType<MethodDeclarationSyntax>();
        Assert.Contains(methods,method=>method.Identifier.ValueText==binding.MethodName&&SyntaxFactory.AreEquivalent(expected,method));
    }
}
