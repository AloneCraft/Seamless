using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Seamless.Database.Compilation;
using Seamless.Execution;

namespace Seamless.Database.Transactions.Tests;

public sealed partial class DatabaseTransactionExpansionTests{
    [Fact]
    public void AuthoredViewDispatchesToTheJoinSelectedByItsDatabaseCalibration(){
        const string source="""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Seamless.Collections;
            using Seamless.Database;
            using Seamless.Database.SqlServer.Functions;
            using Seamless.Linq;

            namespace AuthoredViewJoinDispatch;

            internal static partial class DatabaseGenerator;

            public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
                public Schema dbo=>new(this);
            }

            public sealed class Schema(Database database):DatabaseSchema(database,"dbo"){
                public Table<int,Probe> Probes=>this.Table<int,Probe>(row=>row.Id);
                public Table<BuildKey,Build> Builds=>this.Table<BuildKey,Build>(row=>row.Key);
            }

            public readonly record struct Probe(int Id,int MatchId);
            public readonly record struct Output(int Id,int Payload);

            // 現在の生成器が格納済み主キーを証明できるアクセサー形で宣言する。
            public readonly struct BuildKey:IEquatable<BuildKey>{
                private readonly int value;
                [GeneratedRecordConstructor(nameof(Id))]
                public BuildKey(int value){this.value=value;}
                public int Id{get=>this.value;}
                public bool Equals(BuildKey other)=>this.value==other.value;
                public override bool Equals(object? other)=>other is BuildKey key&&this.Equals(key);
                public override int GetHashCode()=>this.value;
            }

            public readonly struct Build:IRecord<BuildKey>{
                private readonly BuildKey key;
                public Build(BuildKey key,int payload){this.key=key;this.Payload=payload;}
                public BuildKey Key{get=>this.key;init=>this.key=value;}
                [Key]
                [ImportedDatabaseColumn(nameof(Id),-1,"int")]
                public int Id{get=>this.key.Id;}
                public int Payload{get;}
            }

            public static class Views{
                extension(Database.IdboReader query){
                    public Seamless.Collections.ISet<Output> View1=>SqlProjection.ProjectRows(
                        ((IEnumerable<Probe>)query.Probes).Join(query.Builds,
                            left=>left.MatchId,right=>right.Id,(left,right)=>(Left:left,Right:right)),
                        pair=>new Output(pair.Left.Id,pair.Right.Payload));
                }
            }

            public static class Entry{
                public static Database Open(){
                    var database=new Database(DatabaseContainerOptions.InMemory with{
                        RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                        TemporaryDirectory=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!
                    });
                    try{
                        using var transaction=database.BeginTransaction();
                        transaction.dbo.Probes.Insert(new Probe(1,7));
                        transaction.dbo.Probes.Insert(new Probe(2,7));
                        transaction.dbo.Probes.Insert(new Probe(3,9));
                        transaction.dbo.Builds.Insert(new Build(new BuildKey(7),42));
                        transaction.Commit();
                        return database;
                    }catch{
                        database.Dispose();
                        throw;
                    }
                }
            }
            """;
        var databaseSource=NativeCompilationSnapshot.Create("authored-view-join-dispatch",[new("Definition.cs",source)]);
        var compilation=NativeDatabaseCompiler.BuildCompilation(databaseSource,CancellationToken.None,out var diagnostics);
        Assert.DoesNotContain(diagnostics,diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        var selector=Assert.Single(compilation.SyntaxTrees,tree=>Path.GetFileName(tree.FilePath)=="View1.g.cs").GetText().ToString();
        Assert.Contains("namespace AuthoredViewJoinDispatch.Statistics.Views.dbo;",selector,StringComparison.Ordinal);
        Assert.Contains("SelectStrategy",selector,StringComparison.Ordinal);
        using var image=new MemoryStream();
        var emitted=compilation.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        image.Position=0;
        var context=new AssemblyLoadContext(nameof(AuthoredViewDispatchesToTheJoinSelectedByItsDatabaseCalibration),isCollectible:true);
        context.Resolving+=static(_,requested)=>AssemblyLoadContext.Default.LoadFromAssemblyName(requested);
        try{
            var assembly=context.LoadFromStream(image);
            var entry=assembly.GetType("AuthoredViewJoinDispatch.Entry",throwOnError:true)!;
            var open=entry.GetMethod("Open",BindingFlags.Public|BindingFlags.Static)!;
            using var database=(DatabaseContainer)CompiledFixtureCall.Invoke(open,null,[])!;
            var result=Verify(database);
            if(Environment.GetEnvironmentVariable("VIEW_BOUNDARY_PROOF_ROOT") is{} proofRoot){
                var selectorFolder=Directory.CreateDirectory(Path.Combine(proofRoot,"Statistics","Views","dbo"));
                File.WriteAllText(Path.Combine(selectorFolder.FullName,"View1.g.cs"),selector);
                var 演算側=Assert.Single(compilation.SyntaxTrees,tree=>
                    tree.GetText().ToString().Contains(".SelectStrategy(",StringComparison.Ordinal));
                File.WriteAllText(Path.Combine(proofRoot,"View1.Operation.g.cs"),演算側.GetText().ToString());
                File.WriteAllText(Path.Combine(proofRoot,"dispatch.json"),result);
            }
        }finally{
            context.Unload();
        }

        static string Verify(DatabaseContainer database){
            var query=Assert.Single(database.Queries,query=>query.Name=="dbo.View1");
            var (operatorId,site)=Assert.Single(query.GetCalibrationSites!.Invoke());
            (int Id,int Payload)[] expected=[(1,42),(2,42)];
            取り込み結合校正入力 input;
            using(var observation=ImportedJoinComparison.比較計測を開始する(site,ImportedJoinComparisonMode.Automatic,校正入力を計測するか:true)){
                var uncalibrated=Read();
                Assert.Equal(expected,uncalibrated.Rows);
                Assert.Null(uncalibrated.Decision.CalibrationId);
                input=Assert.IsType<取り込み結合校正入力>(observation.校正入力);
            }

            // 試験用の校正値を入れ替えて、同じ行と計画で通常の実行方式を照合する。
            var budget=database.ExecutionResources.Budget;
            budget.結合校正を公開する(database.GetType().Assembly,site,new(input,1,100,"hash-calibration",DateTimeOffset.UnixEpoch));
            var hash=Read();
            budget.結合校正を公開する(database.GetType().Assembly,site,new(input,100,1,"primary-key-calibration",DateTimeOffset.UnixEpoch));
            var primaryKey=Read();

            Check(hash,"Hash","HashCalibrated","hash-calibration");
            Check(primaryKey,"PrimaryKey","PrimaryKeyCalibrated","primary-key-calibration");
            return JsonSerializer.Serialize(new{Query=query.Name,Rows=hash.Rows,Hash=hash.Decision,PrimaryKey=primaryKey.Decision},
                new JsonSerializerOptions{IncludeFields=true,WriteIndented=true});

            void Check(((int Id,int Payload)[] Rows,OptimizationDecision Decision) result,string route,string reason,string calibrationId){
                Assert.Equal(expected,result.Rows);
                Assert.Equal((operatorId,site),(result.Decision.OperatorId,result.Decision.Site));
                Assert.Equal(calibrationId,result.Decision.CalibrationId);
                Assert.Equal(route,result.Decision.SelectedRoute);
                Assert.Equal(route,result.Decision.ActualRoute);
                Assert.Equal(reason,result.Decision.Reason);
            }

            ((int Id,int Payload)[] Rows,OptimizationDecision Decision) Read(){
                using var profiler=QueryProfiler.Begin();
                using var result=query.Execute(database);
                var rows=Assert.IsAssignableFrom<IEnumerable>(result.Value).Cast<object>().Select(row=>{
                    var value=JsonSerializer.SerializeToElement(row);
                    return (Id:value.GetProperty("Id").GetInt32(),Payload:value.GetProperty("Payload").GetInt32());
                }).OrderBy(row=>row.Id).ToArray();
                var decision=Assert.Single(profiler.Complete().OptimizationDecisions!.Decisions,item=>item.Kind=="JoinLookup");
                return (rows,decision);
            }
        }
    }
}
