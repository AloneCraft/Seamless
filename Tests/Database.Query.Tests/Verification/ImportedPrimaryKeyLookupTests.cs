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

public sealed class ImportedPrimaryKeyLookupTests{
    [Fact]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public void ImportedIntegerPrimaryKeyEqualityUsesReadOnlyLookupAndPreservesResults(){
        var id=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int64,false,SqlTypeName:"bigint"),false);
        var amount=new ColumnCatalog(2,"Amount",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false);
        var table=new TableCatalog("Inputs",[id,amount],new("PK_Inputs",[new("Id",false)]));
        var part=new ColumnCatalog(2,"Part",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var pairs=new TableCatalog("Pairs",[id,part,amount with{Ordinal=3}],new("PK_Pairs",[new("Id",false),new("Part",false)]));
        var code=new ColumnCatalog(1,"Code",new(DatabaseTypeKind.String,false,16,SqlTypeName:"nvarchar",Collation:"Latin1_General_100_CI_AS"),false);
        var labels=new TableCatalog("Labels",[code,part,amount with{Ordinal=3}],new("PK_Labels",[new("Code",false),new("Part",false)]));
        var catalog=new DatabaseCatalog("PrimaryKeyFixture",[new SchemaCatalog("dbo",[table,pairs,labels],[
            View("Found","Id = 1"),View("Missing","9 = Id"),View("NullKey","Id = NULL"),
            View("NonKey","Amount = 7"),View("Range","Id >= 2"),View("TwoPredicates","Id = 1 AND Amount = 7"),
            View("Disjunction","Id = 1 OR Id = 3 OR Id = 1"),
            View("Composite","2 = Part AND Id = 1","Pairs"),
            View("CompositeAlternatives","(Part = 1 AND Id = 1) OR (Id = 2 AND Part = 1) OR (Id = 1 AND Part = 1) OR (Id = 99 AND Part = 2)","Pairs"),
            View("PartialKey","Id = 1 OR (Id = 2 AND Part = 1)","Pairs"),
            View("Collation","Code = N'so1 ' AND Part = 1","Labels")
        ])],DefaultCollation:"Latin1_General_100_BIN2");
        var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        Assert.DoesNotContain(generated.Files,static file=>file.Content.Contains("__TranslatedSqlView",StringComparison.Ordinal));
        var snapshot=NativeCompilationSnapshot.Create("imported-primary-key-fixture",generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content)));
        var artifact=new NativeDatabaseCompiler().Emit(snapshot);
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        var context=new AssemblyLoadContext(nameof(ImportedIntegerPrimaryKeyEqualityUsesReadOnlyLookupAndPreservesResults),isCollectible:true);
        try{
            using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(generated.TypeFullName,throwOnError:true)!;
            using var canonical=Open(DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1},seed:true);
            VerifyLookupCapability(canonical,expected:true);
            VerifyRowPresence(canonical,expected:true,known:true);
            using(var emptyCanonical=Open(DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1},seed:false)){
                VerifyRowPresence(emptyCanonical,expected:false,known:true);
            }
            var storage=Path.Combine(Path.GetTempPath(),"pk-presence-"+Guid.NewGuid().ToString("N"));
            using(var fileBacked=Open(DatabaseContainerOptions.OnStorage(storage) with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                IndexSize=1<<10,PageSize=1<<13,MemorySize=1<<14,SegmentSize=1<<20,
            },seed:true,inputCount:4096)){
                VerifyRowPresence(fileBacked,expected:true,known:true,checkPartialResidency:true);
                Verify(fileBacked,"Found",true,[7]);
                Verify(fileBacked,"Missing",true,[]);
            }
            using(var versioned=Open(DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Optimistic,
                TransactionHistory=new(){MaxRetainedMemoryBytes=1<<20,MaxRetainedStorageBytes=0,MaxMetadataBytes=1<<20,
                    MaintenanceReserveMemoryBytes=1<<20,MaintenanceReserveStorageBytes=0,MaintenanceWaitTimeout=TimeSpan.FromSeconds(5)}
            },seed:true)){
                VerifyRowPresence(versioned,expected:true,known:false);
            }
            Verify(canonical,"Found",true,[7]);
            Verify(canonical,"Missing",true,[]);
            Verify(canonical,"NullKey",false,[]);
            Verify(canonical,"NonKey",false,[7,7]);
            Verify(canonical,"Range",false,[null,7]);
            Verify(canonical,"TwoPredicates",false,[7]);
            Verify(canonical,"Disjunction",true,[7,7],2);
            Verify(canonical,"Composite",true,[8],1);
            Verify(canonical,"CompositeAlternatives",true,[null,7],3);
            Verify(canonical,"PartialKey",false,[null,7,8]);
            Verify(canonical,"Collation",false,[9]);
            using var automatic=Open(DatabaseContainerOptions.InMemory,seed:false);
            VerifyLookupCapability(automatic,expected:false);
            VerifyRowPresence(automatic,expected:false,known:true);
            Verify(automatic,"Found",true,[]);
            Verify(automatic,"Missing",true,[]);

            DatabaseContainer Open(DatabaseContainerOptions options,bool seed,int inputCount=3){
                var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
                try{
                    if(seed){GeneratedDatabaseLoader.Load(database,generated.Tables,new Seed(inputCount));}
                    return database;
                }catch{database.Dispose();throw;}
            }
            void VerifyLookupCapability(DatabaseContainer database,bool expected){
                var beginRead=CompiledFixtureCall.Bind(type.GetMethod("BeginRead")!,wrapTargetExceptions:false);
                using var reader=(IDisposable)beginRead.Invoke(database,[CancellationToken.None])!;
                var schema=reader.GetType().GetProperty("dbo")!.GetValue(reader)!;
                var table=schema.GetType().GetProperty("Inputs")!.GetValue(schema)!;
                Assert.Equal(expected,(bool)table.GetType().GetProperty("SupportsCanonicalPrimaryKeyLookup")!.GetValue(table)!);
            }
            void VerifyRowPresence(DatabaseContainer database,bool expected,bool known,bool checkPartialResidency=false){
                var beginRead=CompiledFixtureCall.Bind(type.GetMethod("BeginRead")!,wrapTargetExceptions:false);
                using var reader=(IDisposable)beginRead.Invoke(database,[CancellationToken.None])!;
                var schema=reader.GetType().GetProperty("dbo")!.GetValue(reader)!;
                var table=schema.GetType().GetProperty("Inputs")!.GetValue(schema)!;
                var collection=table.GetType().GetProperty("Collection",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(table)!;
                var presence=collection.GetType().GetMethod("TryGetKnownRowPresence",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(collection,null);
                if(checkPartialResidency){
                    var physicalSchema=CompiledFixtureCall.GetValue(type.GetProperty("dbo")!,database)!;
                    var physical=physicalSchema.GetType().GetProperty("Inputs")!.GetValue(physicalSchema)!;
                    if(physical is IRelationStorage relation){physical=relation.BackingTable;}
                    var storageRows=physical.GetType().GetProperty("rows",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(physical)!;
                    var workload=storageRows.GetType().GetInterface("Seamless.Execution.IQueryStorageSource")!.GetMethod("TryGetStorageWorkload")!;
                    object?[] outputs=[0L,false];
                    Assert.False(Assert.IsType<bool>(workload.Invoke(storageRows,outputs)));
                    Assert.False(Assert.IsType<bool>(outputs[1]));
                    var joinWorkload=collection.GetType().GetMethod("結合の入力条件を取得する",BindingFlags.Instance|BindingFlags.NonPublic)!;
                    var actual=Assert.IsType<(long Rows,ulong Residency)>(joinWorkload.Invoke(collection,null));
                    Assert.Equal(4096,actual.Rows);
                    Assert.Equal((ulong)global::Seamless.Execution.QueryStorageResidency.PartiallyResident,actual.Residency);
                }
                var count=collection.GetType().GetMethod("TryGetKnownRowCount",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(collection,null);
                if(known){
                    Assert.Equal(expected,Assert.IsType<bool>(presence));
                    long expectedCount=0;
                    if(checkPartialResidency){expectedCount=4096;}
                    else if(expected){expectedCount=3;}
                    Assert.Equal(expectedCount,Assert.IsType<long>(count));
                }else{
                    Assert.Null(presence);
                    Assert.Null(count);
                }
                Assert.Equal(expected,Assert.IsType<bool>(table.GetType().GetMethod("HasRowsForPrimaryKeyLookup")!.Invoke(table,null)));
            }
            static void Verify(DatabaseContainer database,string name,bool containsPointLookup,int?[] expected,int? pointCalls=null){
                var query=Assert.Single(database.Queries,query=>query.Name=="dbo."+name);
                Assert.True(containsPointLookup==(query.OptimizedCSharp?.Contains("SupportsCanonicalPrimaryKeyLookup",StringComparison.Ordinal)==true),
                    $"{name} should contain point lookup: {containsPointLookup}\nOriginal:\n{query.OriginalCSharp}\nOptimized:\n{query.OptimizedCSharp}");
                if(pointCalls is{} count){
                    Assert.Equal(count,query.OptimizedCSharp!.Split("source.TryGetValue(",StringSplitOptions.None).Length-1);
                }
                using var result=query.Execute(database);
                var rows=Amounts(result.Value);
                Assert.Equal(expected,rows.Order().ToArray());
                Assert.Equal(expected,rows.Order().ToArray());
            }
        }finally{context.Unload();}

        ViewCatalog View(string name,string predicate,string source="Inputs")=>new(name,[amount with{Ordinal=1}],null,
            $"CREATE VIEW dbo.{name} AS SELECT i.Amount FROM dbo.{source} AS i WHERE {predicate}");
    }

    private static IEnumerable<int?> Amounts(object? result){
        PropertyInfo? column=null;
        foreach(var row in SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(result))){
            column??=row.GetType().GetProperty("Amount")!;
            yield return (int?)column.GetValue(row);
        }
    }

    private sealed class Seed(int inputCount):IDatabaseImportSource{
        public IEnumerable<TRecord> ReadTable<TRecord>(global::Seamless.Database.System.Keys.DatabaseObject key){
            var shape=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(TRecord)));
            if(shape.KeyColumns.Contains("Code")){
                var code=Activator.CreateInstance(typeof(TRecord).GetProperty("Code")!.PropertyType,["SO1"]);
                yield return (TRecord)shape.Create(column=>column switch{"Code"=>code,"Part"=>1,_=>9});
                yield break;
            }
            if(shape.KeyColumns.Contains("Part")){
                foreach(var (id,part,amount) in new (long,int,int?)[]{(1,1,7),(1,2,8),(2,1,null)}){
                    yield return (TRecord)shape.Create(column=>column switch{"Id"=>(object)id,"Part"=>part,_=>amount});
                }
                yield break;
            }
            for(long id=1;id<=inputCount;id++){
                yield return (TRecord)shape.Create(column=>column=="Id"?(object)(id<=3?id:id+1000):id==2?null:7);
            }
        }
    }
}
