using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Seamless.Database;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Execution;

namespace Database.Verification.Tests;

public sealed class GeneratedViewScopeTests{
    [Fact]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public async Task GeneratedReadersUseTheDatabaseBudgetAndOriginalTransactionLifetime(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var column=new ColumnCatalog(1,"Id",integer,false);
        var table=new TableCatalog("Inputs",[column],new("PK_Inputs",[new("Id",false)]));
        var view=new ViewCatalog("Projected",[column],null,"CREATE VIEW dbo.Projected AS SELECT Id FROM dbo.Inputs");
        var catalog=new DatabaseCatalog("ViewScope",[new SchemaCatalog("dbo",[table],[view])],DefaultCollation:"Latin1_General_100_BIN2");
        var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()));
        var context=new AssemblyLoadContext(nameof(GeneratedReadersUseTheDatabaseBudgetAndOriginalTransactionLifetime),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated,OptimizationLevel.Release);
            var type=assembly.GetType(generated.TypeFullName,throwOnError:true)!;
            var schemaType=type.GetNestedType("Readers")!.GetNestedType("dbo")!.GetNestedType("IReader")!;
            var openView=CompiledFixtureCall.Bind(type.GetMethod("__OpenViewReader",BindingFlags.Instance|BindingFlags.NonPublic)!,wrapTargetExceptions:false);
            var create=CompiledFixtureCall.Bind(type.GetMethod("__CreateQueryScope",BindingFlags.Static|BindingFlags.NonPublic)!,wrapTargetExceptions:false);
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            ExecutionScope CreateScope(object reader)=>Assert.IsType<ExecutionScope>(create.Invoke(null,[reader]));

            var beginRead=CompiledFixtureCall.Bind(type.GetMethod("BeginRead")!,wrapTargetExceptions:false);
            using var read=Assert.IsAssignableFrom<IDisposable>(beginRead.Invoke(database,[CancellationToken.None]));
            var schema=CompiledFixtureCall.GetValue(read.GetType().GetProperty("dbo")!,read)!;
            var root=CompiledFixtureCall.GetValue(schemaType.GetProperty("Database")!,schema)!;
            using var native=CreateScope(root);
            VerifyBudget(database,native);
            read.Dispose();
            Assert.Throws<ObjectDisposedException>(native.ThrowIfUnavailable);

            var beginTyped=CompiledFixtureCall.Bind(type.GetMethod("BeginTransaction",BindingFlags.Public|BindingFlags.Instance|BindingFlags.DeclaredOnly)!,wrapTargetExceptions:false);
            using(var typed=Assert.IsAssignableFrom<IDisposable>(beginTyped.Invoke(database,[CancellationToken.None]))){
                using var typedScope=CreateScope(typed);
                VerifyBudget(database,typedScope);
            }

            await using(var transaction=await database.BeginTransactionScopeAsync()){
                var sqlReader=openView.Invoke(database,[schemaType,transaction])!;
                using var sql=CreateScope(CompiledFixtureCall.GetValue(schemaType.GetProperty("Database")!,sqlReader)!);
                VerifyBudget(database,sql);
                await using(var nested=transaction.BeginNested()){
                    Assert.Throws<InvalidOperationException>(sql.ThrowIfUnavailable);
                    await nested.CommitAsync();
                }
                sql.ThrowIfUnavailable();
                await transaction.RollbackAsync();
                Assert.Throws<ObjectDisposedException>(sql.ThrowIfUnavailable);
            }

            var legacyReader=openView.Invoke(database,[schemaType,null])!;
            using var legacy=CreateScope(CompiledFixtureCall.GetValue(schemaType.GetProperty("Database")!,legacyReader)!);
            VerifyBudget(database,legacy);
        }finally{context.Unload();}
    }

    private static void VerifyBudget(DatabaseContainer database,ExecutionScope scope){
        var before=database.ResourceUsage;
        using(var scratch=scope.Rent(4096)){
            Assert.True(database.ResourceUsage.MemoryBytes>=before.MemoryBytes+4096);
        }
        Assert.Equal(before.MemoryBytes,database.ResourceUsage.MemoryBytes);
        using(var disk=scope.CreateTemporaryFile()){
            disk.SetLength(4096);
            Assert.Equal(before.TemporaryStorageBytes+4096,database.ResourceUsage.TemporaryStorageBytes);
        }
        Assert.Equal(before.TemporaryStorageBytes,database.ResourceUsage.TemporaryStorageBytes);
    }
}
