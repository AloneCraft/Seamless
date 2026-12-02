using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;

namespace Database.Verification.Tests;

public sealed class ImportedSnapshotAverageTests{
    [Fact]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public void ImportedAveragePreservesNullsAndDuplicatesAcrossReadOnlyEnumerators(){
        var amount=new ColumnCatalog(2,"Amount",new(DatabaseTypeKind.Decimal,true,Precision:12,Scale:4,SqlTypeName:"decimal"),false);
        var id=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var table=new TableCatalog("Inputs",[id,amount],new("PK_Inputs",[new("Id",false)]));
        var average=new ViewCatalog("AboveAverage",[amount with{Ordinal=1}],null,
            "CREATE VIEW dbo.AboveAverage AS SELECT i.Amount FROM dbo.Inputs AS i WHERE i.Amount > (SELECT AVG(a.Amount) FROM dbo.Inputs AS a)");
        var scalar=new ViewCatalog("ScalarValue",[amount with{Ordinal=1}],null,
            "CREATE VIEW dbo.ScalarValue AS SELECT (SELECT a.Amount FROM dbo.Inputs AS a WHERE a.Id > 0) AS Amount FROM dbo.Inputs AS i");
        var emptyScalar=new ViewCatalog("EmptyScalar",[amount with{Ordinal=1}],null,
            "CREATE VIEW dbo.EmptyScalar AS SELECT (SELECT a.Amount FROM dbo.Inputs AS a WHERE a.Id < 0) AS Amount FROM dbo.Inputs AS i");
        var correlated=new ViewCatalog("CorrelatedScalar",[amount with{Ordinal=1}],null,
            "CREATE VIEW dbo.CorrelatedScalar AS SELECT (SELECT a.Amount FROM dbo.Inputs AS a WHERE a.Id = i.Id) AS Amount FROM dbo.Inputs AS i");
        var guarded=new ViewCatalog("GuardedScalar",[amount with{Ordinal=1}],null,
            "CREATE VIEW dbo.GuardedScalar AS SELECT CASE WHEN i.Id < 0 THEN (SELECT a.Amount FROM dbo.Inputs AS a) ELSE i.Amount END AS Amount FROM dbo.Inputs AS i");
        var catalog=new DatabaseCatalog("AverageFixture",[new SchemaCatalog("dbo",[table],[average,scalar,emptyScalar,correlated,guarded])],
            DefaultCollation:"Latin1_General_100_BIN2");
        var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var snapshot=NativeCompilationSnapshot.Create("imported-average-fixture",generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content)));
        var artifact=new NativeDatabaseCompiler().Emit(snapshot);
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        var context=new AssemblyLoadContext(nameof(ImportedAveragePreservesNullsAndDuplicatesAcrossReadOnlyEnumerators),isCollectible:true);
        try{
            using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType($"{generated.TypeNamespace}.{generated.DatabaseName}",throwOnError:true)!;
            Assert.Contains(assembly.GetTypes().SelectMany(static owner=>owner.GetMethods(BindingFlags.Instance|BindingFlags.NonPublic)),
                static method=>method.Name=="__ReadSnapshotAverage");
            Verify([],[]);
            Verify([null,null],[]);
            Verify([8m],[]);
            Verify([null,1m,8m,8m,10m],[8m,8m,10m]);

            void Verify(decimal?[] values,decimal?[] expected){
                var options=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
                using var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
                if(values.Length!=0){GeneratedDatabaseLoader.Load(database,generated.Tables,new Seed(values));}
                var query=Assert.Single(database.Queries,query=>query.Name=="dbo.AboveAverage");
                using(var result=query.Execute(database)){
                    var rows=Amounts(result.Value);
                    var original=rows.ToArray();
                    Assert.Equal(expected,original.Order().ToArray());
                    using var first=rows.GetEnumerator();
                    using var second=rows.GetEnumerator();
                    foreach(var value in original){
                        Assert.True(first.MoveNext());
                        Assert.True(second.MoveNext());
                        Assert.Equal(value,first.Current);
                        Assert.Equal(value,second.Current);
                    }
                    Assert.False(first.MoveNext());
                    Assert.False(second.MoveNext());
                    Assert.Equal(original,rows.ToArray());
                }
                Assert.Equal(values.Order(),Read("CorrelatedScalar").Order());
                Assert.Equal(values.Order(),Read("GuardedScalar").Order());
                Assert.Equal(new decimal?[values.Length],Read("EmptyScalar"));
                if(values.Length<=1){
                    Assert.Equal(values,Read("ScalarValue"));
                }else{
                    int? errorNumber=null;
                    try{Read("ScalarValue");}
                    catch(SqlFunctionException error){errorNumber=error.Number;}
                    Assert.Equal(512,errorNumber);
                }

                decimal?[] Read(string name){
                    var current=Assert.Single(database.Queries,query=>query.Name=="dbo."+name);
                    using var execution=current.Execute(database);
                    return Amounts(execution.Value).ToArray();
                }
            }
        }finally{context.Unload();}
    }

    private static IEnumerable<decimal?> Amounts(object? result){
        PropertyInfo? column=null;
        foreach(var row in SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(result))){
            column??=row.GetType().GetProperty("Amount")!;
            yield return (decimal?)column.GetValue(row);
        }
    }

    private sealed class Seed(decimal?[] values):IDatabaseImportSource{
        public IEnumerable<TRecord> ReadTable<TRecord>(global::Seamless.Database.System.Keys.DatabaseObject key){
            var shape=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(TRecord)));
            for(var index=0;index<values.Length;index++){
                var id=index+1;
                var amount=values[index];
                yield return (TRecord)shape.Create(column=>column=="Id"?(object)id:amount);
            }
        }
    }
}
