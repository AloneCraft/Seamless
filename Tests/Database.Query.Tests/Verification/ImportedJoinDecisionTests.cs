using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Seamless.Execution;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

public sealed class ImportedJoinDecisionTests(ITestOutputHelper output){
    [Fact]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public void NormalQueryReportsTheSelectedJoinRouteAndKeepsDuplicates(){
        const string pointSwitch="Seamless.FLinq.CompareImportedJoinPrimaryKey";
        var id=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var match=id with{Ordinal=2,Name="MatchId"};
        var payload=id with{Ordinal=2,Name="Payload"};
        var catalog=new DatabaseCatalog("JoinDecisionFixture",[
            new SchemaCatalog("dbo",[
                new TableCatalog("LeftRows",[id,match],new("PK_LeftRows",[new("Id",false)])),
                new TableCatalog("RightRows",[id,payload],new("PK_RightRows",[new("Id",false)]))
            ],[new ViewCatalog("Matches",[id,payload],null,
                "CREATE VIEW dbo.Matches AS SELECT l.Id,r.Payload FROM dbo.LeftRows l INNER JOIN dbo.RightRows r ON l.MatchId=r.Id")])
        ],DefaultCollation:"Latin1_General_100_BIN2");
        var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var sources=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
        var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("join-decision-fixture",sources));
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        var context=new AssemblyLoadContext(nameof(ImportedJoinDecisionTests),true);
        var previous=AppContext.TryGetSwitch(pointSwitch,out var formerEnabled)&&formerEnabled;
        try{
            using var bytes=new MemoryStream(artifact.AssemblyBytes.ToArray());
            var assembly=context.LoadFromStream(bytes);
            var type=assembly.GetType(generated.TypeNamespace+"."+generated.DatabaseName,true)!;
            using var database=Open(empty:false);
            using var empty=Open(empty:true);
            var hash=Verify(database,enabled:false,"Hash","HashSwitchDisabled",[(1,11),(2,11)]);
            var point=Verify(database,enabled:true,"PrimaryKey","PrimaryKey",[(1,11),(2,11)]);
            Assert.Equal(hash,point);
            Assert.Equal(point,Verify(empty,enabled:true,"EmptyRight","EmptyRight",[]));
            var planAttributes=assembly.GetTypes().SelectMany(t=>t.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|
                    BindingFlags.Static|BindingFlags.Instance|BindingFlags.DeclaredOnly))
                .SelectMany(method=>method.GetCustomAttributesData())
                .Where(attribute=>attribute.AttributeType.FullName=="Seamless.FLinq.ExecutionPlanAttribute");
            var matchingNodes=new List<JsonElement>();
            foreach(var attribute in planAttributes){
                using var plan=JsonDocument.Parse(Assert.IsType<string>(attribute.ConstructorArguments[1].Value));
                foreach(var node in plan.RootElement.GetProperty("Nodes").EnumerateArray()){
                    var properties=node.GetProperty("Properties");
                    if(properties.TryGetProperty("OptimizationDecision.Site",out var site)&&site.GetString()==point){
                        Assert.Equal(2,plan.RootElement.GetProperty("SchemaVersion").GetInt32());
                        matchingNodes.Add(node.Clone());
                    }
                }
            }
            var planned=Assert.Single(matchingNodes);
            var metadata=planned.GetProperty("Properties");
            Assert.Equal("ImportedIntegralPrimaryKey",metadata.GetProperty("OptimizationDecision.Proof").GetString());
            Assert.Equal("Hash,PrimaryKey",metadata.GetProperty("OptimizationDecision.Candidates").GetString());
            Assert.Equal("ReadSnapshot",metadata.GetProperty("OptimizationDecision.Calibration").GetString());
            output.WriteLine(planned.GetRawText());
            using var legacy=QueryProfiler.Begin();
            Assert.Null(legacy.Complete().OptimizationDecisions);

            DatabaseContainer Open(bool empty){
                var options=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
                var value=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
                try{GeneratedDatabaseLoader.Load(value,generated.Tables,new Seed(empty));return value;}
                catch{value.Dispose();throw;}
            }
            string Verify(DatabaseContainer value,bool enabled,string route,string reason,(int Id,int Payload)[] expected){
                AppContext.SetSwitch(pointSwitch,enabled);
                var executionId=Guid.NewGuid();
                using var profiler=QueryProfiler.Begin(executionId:executionId);
                var query=Assert.Single(value.Queries,q=>q.Name=="dbo.Matches");
                using(var result=query.Execute(value)){
                    var rows=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(result.Value));
                    var actual=rows.Cast<object>().Select(row=>((int)row.GetType().GetProperty("Id")!.GetValue(row)!,
                        (int)row.GetType().GetProperty("Payload")!.GetValue(row)!)).OrderBy(row=>row.Item1).ToArray();
                    Assert.Equal(expected,actual);
                }
                var snapshot=Assert.IsType<OptimizationDecisionSnapshot>(profiler.Complete().OptimizationDecisions);
                Assert.Equal(1,snapshot.SchemaVersion);
                Assert.Equal(executionId,snapshot.ExecutionId);
                Assert.Equal(0,snapshot.DroppedDecisions);
                var decision=Assert.Single(snapshot.Decisions);
                Assert.Equal("JoinLookup",decision.Kind);
                Assert.Equal((route,reason),(decision.ActualRoute,decision.Reason));
                Assert.Equal(new[]{"Hash","PrimaryKey"},decision.Candidates.Select(candidate=>candidate.Route));
                Assert.Equal(route=="Hash"?"Hash":"PrimaryKey",Assert.Single(decision.Candidates,c=>c.Status=="Selected").Route);
                Assert.Null(decision.Calibration);
                var site=Assert.IsType<string>(decision.Site);
                output.WriteLine(JsonSerializer.Serialize(snapshot,new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                return site;
            }
        }finally{AppContext.SetSwitch(pointSwitch,previous);context.Unload();}
    }

    private sealed class Seed(bool empty):IDatabaseImportSource{
        public IEnumerable<TRecord> ReadTable<TRecord>(global::Seamless.Database.System.Keys.DatabaseObject key){
            var shape=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(TRecord)));
            var left=typeof(TRecord).Name=="LeftRows";
            if(!left&&empty){yield break;}
            for(var id=1;id<=(left?3:1);id++){
                yield return (TRecord)shape.Create(column=>column switch{"Id"=>id,"MatchId"=>id==3?2:1,_=>11});
            }
        }
    }
}
