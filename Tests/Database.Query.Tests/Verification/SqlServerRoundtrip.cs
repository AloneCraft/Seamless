using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Tests;
using TransferAdapter=Seamless.Database.Transfer.DatabaseTransferAdapter;

namespace Database.Verification.Tests;

[Collection(global::Seamless.Tests.SqlServerTestStorage.CollectionName)]
public sealed class SqlServerRoundtrip{
    [SqlServerFact,Trait("Category","LiveSqlServer")]public async Task VerifyDataAsync(){
        var run=Guid.NewGuid().ToString("N");
        var sourceName="Seamless_Roundtrip_Source_"+run;
        var targetName="Seamless_Roundtrip_Target_"+run;
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??Path.GetTempPath(),"SqlServerRoundtrip",run);
        Directory.CreateDirectory(root);
        var connection=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Source")??"Server=localhost;Database=master;Integrated Security=True;Encrypt=False;TrustServerCertificate=True;Connect Timeout=15"){InitialCatalog="master"};
        await using var master=new SqlConnection(connection.ConnectionString);await master.OpenAsync();
        var dataDirectory=await SqlServerTestStorage.ResolveAsync(master);
        await File.WriteAllTextAsync(Path.Combine(root,"owner.json"),JsonSerializer.Serialize(new{
            Owner=run,SourceDatabase=sourceName,TargetDatabase=targetName,DataDirectory=dataDirectory,CreatedUtc=DateTime.UtcNow
        },new JsonSerializerOptions{WriteIndented=true}));
        async Task Execute(SqlConnection target,string sql){await using var command=target.CreateCommand();command.CommandText=sql;await command.ExecuteNonQueryAsync();}
        static string Literal(string text)=>"N'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
        try{
            foreach(var name in new[]{sourceName,targetName}){
                var data=Path.Combine(dataDirectory,name+".mdf");var log=Path.Combine(dataDirectory,name+"_log.ldf");
                await Execute(master,"CREATE DATABASE ["+name+"] ON PRIMARY (NAME="+Literal(name+"_data")+",FILENAME="+Literal(data)+",SIZE=8MB,FILEGROWTH=8MB) LOG ON (NAME="+Literal(name+"_log")+",FILENAME="+Literal(log)+",SIZE=8MB,FILEGROWTH=8MB)");
                await SqlServerTestStorage.VerifyFilesAsync(master,name,dataDirectory);
            }
            await VerifyTransferAsync();
        }finally{
            try{await SqlServerTestStorage.DropAsync(master,targetName,dataDirectory);}
            finally{await SqlServerTestStorage.DropAsync(master,sourceName,dataDirectory);}
        }
        async Task VerifyTransferAsync(){
            var sourceConnection=new SqlConnectionStringBuilder(connection.ConnectionString){InitialCatalog=sourceName,Pooling=false}.ConnectionString;
            var targetConnection=new SqlConnectionStringBuilder(connection.ConnectionString){InitialCatalog=targetName,Pooling=false}.ConnectionString;
            await using var source=new SqlConnection(sourceConnection);await source.OpenAsync();
            await Execute(source,"CREATE TABLE dbo.Items(Id int NOT NULL PRIMARY KEY,Name nvarchar(20) NULL,Amount bigint NOT NULL); CREATE TABLE dbo.Bag(Value int NOT NULL,Name nvarchar(20) NULL); INSERT dbo.Items VALUES(1,N'ABC',10),(2,N'abc',20),(3,NULL,30),(4,N'日本😀',40); INSERT dbo.Bag VALUES(7,N'duplicate'),(7,N'duplicate'),(8,NULL)");
            var catalog=await new SqlServerCatalogReader(sourceConnection,analyzeRoutines:false).ReadAsync();
            var generated=CSharpDatabaseGenerator.GenerateNative(catalog);
            var sources=generated.Files.Select(f=>new NativeSourceFile(f.RelativePath,f.Content)).ToList();
            sources.Add(new("Queries.cs",$$"""
                using System.Collections.Generic;
                using System.Linq;
                namespace {{generated.TypeNamespace}};
                public sealed partial class {{generated.DatabaseName}}{
                    public IEnumerable<global::{{generated.TypeNamespace}}.Tables.dbo.Items>Find(long minimum)=>this.dbo.Items.Where(row=>row.Amount>=minimum).OrderBy(row=>row.Id).Take(5);
                    public long Total()=>this.dbo.Items.Sum(row=>row.Amount);
                }
                """));
            var snapshot=NativeCompilationSnapshot.Create(run,sources,[typeof(DatabaseCatalog).Assembly.Location]);
            var compiler=new NativeDatabaseCompiler();var analysis=compiler.Analyze(snapshot,generated.TypeNamespace+"."+generated.DatabaseName);
            Assert.Empty(analysis.Diagnostics);
            var artifact=compiler.Emit(snapshot);Assert.Empty(artifact.Diagnostics);Assert.NotEmpty(artifact.AssemblyBytes);
            await File.WriteAllBytesAsync(Path.Combine(root,"native.dll"),artifact.AssemblyBytes.ToArray());
            var context=new AssemblyLoadContext("Roundtrip_"+run,isCollectible:true);
            try{
                using var bytes=new MemoryStream(artifact.AssemblyBytes.ToArray());var assembly=context.LoadFromStream(bytes);
                var type=assembly.GetType(generated.TypeNamespace+"."+generated.DatabaseName,true)!;
                var directory=Path.Combine(root,"native");
                var importBudget=global::Seamless.Database.Transfer.GeneratedDatabaseLoader.Options(directory,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>());
                var options=DatabaseContainerOptions.OnStorage(directory) with{IndexSize=64<<10,PageSize=64<<10,SegmentSize=1<<20,MemorySize=1<<20,ManagedMemoryLimitBytes=importBudget.ManagedMemoryLimitBytes,TransactionMemoryLimit=4<<20,MaximumQueryWorkers=8};
                using var native=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
                CompiledFixtureCall.Invoke(type.GetMethod("EnsureTablesCreated")!,native,[]);
                using(var import=new SqlServerImportSource(sourceConnection,generated.Tables,consistentRead:true)){
                    CompiledFixtureCall.Invoke(type.GetMethod("ImportTables")!,native,[import]);import.Complete();
                }
                var exported=new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer);Assert.Empty(exported.Diagnostics);
                await File.WriteAllLinesAsync(Path.Combine(root,"generated.sql"),exported.Statements);
                await using var target=new SqlConnection(targetConnection);await target.OpenAsync();
                var adapter=new TransferAdapter();await adapter.ApplyToEmptyDatabaseAsync(target,exported);
                using(var read=native.BeginTransaction()){
                    var snapshots=new Dictionary<NativeTable,List<object?[]>>();
                    foreach(var table in analysis.Database.Tables){
                        var rows=new List<object?[]>();
                        await foreach(var row in TransferAdapter.ReadRowsAsync(native,table)){rows.Add(row);}
                        snapshots.Add(table,rows);
                        await adapter.WriteRowsAsync(target,SqlVendor.SqlServer,table,ReadSnapshot(table));
                    }
                    async IAsyncEnumerable<object?[]> ReadSnapshot(NativeTable table){
                        await Task.CompletedTask;
                        foreach(var row in snapshots[table]){yield return row;}
                    }
                    var verifier=new global::Database.Verification.DatabaseConsistencyVerifier();
                    var report=await verifier.VerifyDataAsync(source,SqlVendor.SqlServer,target,SqlVendor.SqlServer,analysis.Database,ReadSnapshot,root);
                    Assert.True(report.Equal,JsonSerializer.Serialize(report));Assert.Equal(2,report.Tables.Length);
                    var query=Assert.Single(exported.Queries.Where(q=>q.Name=="Find"));
                    var result=await verifier.VerifyQueryAsync(source,"SELECT TOP(5) Id,Name,Amount FROM dbo.Items WHERE Amount>=@minimum ORDER BY Id",target,query.Sql,new Dictionary<string,object?>{{"minimum",20L}},root,ordered:true);
                    Assert.True(result.Equal);
                    var nativeResult=(System.Collections.IEnumerable)CompiledFixtureCall.Invoke(type.GetMethod("Find")!,native,[20L])!;
                    var ids=new List<int>();foreach(var row in nativeResult){Assert.NotNull(row);ids.Add((int)row.GetType().GetProperty("Id")!.GetValue(row)!);}Assert.Equal([2,3,4],ids);
                    Assert.Equal(100L,CompiledFixtureCall.Invoke(type.GetMethod("Total")!,native,[]));
                    await File.WriteAllTextAsync(Path.Combine(root,"verification.json"),JsonSerializer.Serialize(new{Owner=run,SourceDatabase=sourceName,TargetDatabase=targetName,Snapshot=snapshot.Fingerprint,Data=report,Query=result},new JsonSerializerOptions{WriteIndented=true}));
                }
            }finally{context.Unload();}
        }
    }
}
