using System.Collections;
using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Seamless.Execution;
using Seamless.Database.SqlTranslation;

namespace Database.Verification.Tests;

[CollectionDefinition(nameof(EarlyIntegerJoinPredicate), DisableParallelization=true)]
public sealed class EarlyIntegerJoinPredicateCollection;

[Collection(nameof(EarlyIntegerJoinPredicate))]
public sealed class EarlyIntegerJoinPredicate{
    private const string SwitchName="Seamless.SqlTranslation.CompareEarlyIntegerJoinPredicate";

    [Theory]
    [InlineData("JOIN", "p.KeyId=d.Id AND d.Category<64", true)]
    [InlineData("LEFT JOIN", "p.KeyId=d.Id AND d.Category<64", false)]
    [InlineData("JOIN", "p.KeyId=d.Id AND CONVERT(tinyint,d.Category)<64", false)]
    [InlineData("JOIN", "p.KeyId=d.Id AND (d.Category<64 OR p.Id=1)", false)]
    public void OnlyEligiblePredicatesMove(string join, string condition, bool eligible){
        var number=new SqlTypeDescriptor("int");
        var id=new CatalogColumn("Id","Id",number,false);
        var key=new CatalogColumn("KeyId","KeyId",number,true);
        var category=new CatalogColumn("Category","Category",number,false);
        var catalog=new TranslationCatalog("Calibration","global::Calibration.Database","Latin1_General_100_BIN2",[
            new("dbo","Probe","Database.dbo.Probe","global::Calibration.Probe",[id,key]),
            new("dbo","Dimension","Database.dbo.Dimension","global::Calibration.Dimension",[id,category]),
        ]);
        var translator=new SqlViewTranslator(catalog);
        var sql=$"CREATE VIEW dbo.CaseView AS SELECT p.Id,d.Category FROM dbo.Probe p {join} dbo.Dimension d ON {condition}";
        AppContext.TryGetSwitch(SwitchName,out var original);
        try{
            AppContext.SetSwitch(SwitchName,false);
            var baseline=translator.Translate("dbo","CaseView",sql);
            AppContext.SetSwitch(SwitchName,true);
            var candidate=translator.Translate("dbo","CaseView",sql);
            Assert.True(baseline.Succeeded);
            Assert.True(candidate.Succeeded);
            if(eligible){
                Assert.Contains("JoinPairs(q.Database.dbo.Dimension,",baseline.MemberSource);
                Assert.Contains("JoinPairs(q.Database.dbo.Dimension.Where(",candidate.MemberSource);
            }else{
                Assert.Equal(baseline.MemberSource,candidate.MemberSource);
            }
        }finally{
            AppContext.SetSwitch(SwitchName,original);
        }
    }

    private const string ExpandedSwitch="Seamless.SqlTranslation.CompareExpandedViewPredicate";

    [Theory]
    [InlineData("JOIN","d.Category","v.Category=64",true,false,false)]
    [InlineData("LEFT JOIN","d.Category","v.Category=64",false,false,false)]
    [InlineData("JOIN","CONVERT(tinyint,d.Category)","v.Category=64",false,false,false)]
    [InlineData("JOIN","d.Category","CONVERT(tinyint,v.Category)=64",false,false,false)]
    [InlineData("JOIN","d.Category","v.Category=64 OR v.Id=1",false,false,false)]
    [InlineData("JOIN","d.Category,CASE WHEN d.Category>0 THEN 1 ELSE 0 END AS Age","v.Category=64",true,true,false)]
    [InlineData("JOIN","d.Category,CASE WHEN CONVERT(money,d.Category)<40000 THEN 1 ELSE 0 END AS Age","v.Category=64",true,true,false)]
    [InlineData("JOIN","d.Category,CASE WHEN CONVERT(smallmoney,d.Category)<40000 THEN 1 ELSE 0 END AS Age","v.Category=64",false,true,false)]
    [InlineData("JOIN","d.Category,CASE WHEN CONVERT(decimal(19,4),d.Category)<40000 THEN 1 ELSE 0 END AS Age","v.Category=64",true,true,false)]
    [InlineData("JOIN","d.Category,CASE WHEN CONVERT(decimal(12,4),d.Category)<40000 THEN 1 ELSE 0 END AS Age","v.Category=64",false,true,false)]
    [InlineData("JOIN","d.Category,CASE WHEN d.Category>0 THEN 1/0 ELSE 0 END AS Age","v.Category=64",false,true,false)]
    [InlineData("JOIN","d.Category,CASE WHEN MONTH(d.BirthDate)<MONTH(GETDATE()) THEN DATEDIFF(year,d.BirthDate,GETDATE())-1 ELSE DATEDIFF(year,d.BirthDate,GETDATE()) END AS Age","v.Category=64",true,true,true)]
    [InlineData("JOIN","d.Category,DATEDIFF(second,d.BirthDate,GETDATE()) AS Age","v.Category=64",false,true,false)]
    public void ExpandedViewMovesOnlyAnEquivalentPredicate(string join,string category,string predicate,bool eligible,bool hasAge,bool guarded){
        var number=new SqlTypeDescriptor("int");
        var id=new CatalogColumn("Id","Id",number,false);
        var key=new CatalogColumn("KeyId","KeyId",number,true);
        var categoryColumn=new CatalogColumn("Category","Category",number,false);
        CatalogColumn[] projected=hasAge?[id,categoryColumn,new("Age","Age",number with{Length=4},false)]:[id,categoryColumn];
        var catalog=new TranslationCatalog("Calibration","global::Calibration.Database","Latin1_General_100_BIN2",[
            new("dbo","Probe","Database.dbo.Probe","global::Calibration.Probe",[id,key]),
            new("dbo","Dimension","Database.dbo.Dimension","global::Calibration.Dimension",[id,categoryColumn,new("BirthDate","BirthDate",new SqlTypeDescriptor("date"),true)]),
            new("dbo","Joined","Database.dbo.Joined","global::Calibration.Views.dbo.Joined",projected,true)
        ]);
        var translator=new SqlViewTranslator(catalog){ViewDefinition=(schema,name)=>schema=="dbo"&&name=="Joined"
            ?$"CREATE VIEW dbo.Joined AS SELECT p.Id,{(hasAge?category:category+" AS Category")} FROM dbo.Probe p {join} dbo.Dimension d ON p.KeyId=d.Id"
            :null};
        var outer=$"CREATE VIEW dbo.Consumer AS SELECT v.Id FROM dbo.Joined v WHERE {predicate}";
        AppContext.TryGetSwitch(ExpandedSwitch,out var original);
        try{
            AppContext.SetSwitch(ExpandedSwitch,false);
            var baseline=translator.Translate("dbo","Consumer",outer,preserveDuplicateRows:true);
            AppContext.SetSwitch(ExpandedSwitch,true);
            var candidate=translator.Translate("dbo","Consumer",outer,preserveDuplicateRows:true);
            Assert.True(baseline.Succeeded);
            Assert.True(candidate.Succeeded);
            if(eligible){
                Assert.Contains("q.Database.dbo.Joined.Where(",baseline.MemberSource);
                Assert.Contains("JoinPairs(q.Database.dbo.Dimension.Where(",candidate.MemberSource);
                if(guarded){
                    Assert.Contains("SqlTemporal.CanUseDefaultDateTimeForPredicatePushdown(",candidate.MemberSource);
                    Assert.Contains("q.Database.dbo.Joined.Where(",candidate.MemberSource);
                }else{
                    Assert.DoesNotContain("q.Database.dbo.Joined.Where(",candidate.MemberSource);
                }
            }else{
                Assert.Equal(baseline.MemberSource,candidate.MemberSource);
            }
        }finally{AppContext.SetSwitch(ExpandedSwitch,original);}
    }

    [Fact]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public void ImportedLeftPrimaryKeyKeepsUnmatchedNullAndRepeatedOuterKeys(){
        const string compare="Seamless.SqlTranslation.CompareImportedLeftPrimaryKey";
        const string countSwitch="Seamless.SqlTranslation.CompareCorrelatedIntegerCount";
        var id=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var match=new ColumnCatalog(2,"MatchId",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false);
        var payload=id with{Ordinal=2,Name="Payload"};
        var catalog=new DatabaseCatalog("LeftJoinCalibrationFixture",[new SchemaCatalog("dbo",[
            new TableCatalog("OuterRows",[id,match],new("PK_OuterRows",[new("Id",false)])),
            new TableCatalog("RightRows",[id,payload with{Type=match.Type}],new("PK_RightRows",[new("Id",false)]))
        ],[new ViewCatalog("Matches",[id,payload with{Type=match.Type}],null,"""
            CREATE VIEW dbo.Matches AS SELECT l.Id,r.Payload FROM dbo.OuterRows l
            LEFT JOIN dbo.RightRows r ON l.MatchId=r.Id
            """),
            new ViewCatalog("RightMatches",[id,payload with{Type=match.Type}],null,"""
                CREATE VIEW dbo.RightMatches AS SELECT l.Id,r.Payload FROM dbo.RightRows r
                RIGHT JOIN dbo.OuterRows l ON r.Id=l.MatchId
                """),
            new ViewCatalog("DuplicatePayloads",[payload with{Ordinal=1,Type=match.Type}],null,"""
                CREATE VIEW dbo.DuplicatePayloads AS SELECT r.Payload FROM dbo.OuterRows l
                LEFT JOIN dbo.RightRows r ON l.MatchId=r.Id
                """),
            new ViewCatalog("Counts",[id,payload],null,"""
                CREATE VIEW dbo.Counts AS SELECT l.Id,
                (SELECT COUNT(*) FROM dbo.RightRows r WHERE r.Payload=l.MatchId) AS Payload
                FROM dbo.OuterRows l
                """)])],DefaultCollation:"Latin1_General_100_BIN2");
        AppContext.TryGetSwitch(compare,out var original);
        AppContext.TryGetSwitch(countSwitch,out var originalCount);
        var context=new AssemblyLoadContext(nameof(ImportedLeftPrimaryKeyKeepsUnmatchedNullAndRepeatedOuterKeys),true);
        try{
            AppContext.SetSwitch(countSwitch,true);
            var options=new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true};
            AppContext.SetSwitch(compare,false);
            var generated=CSharpDatabaseGenerator.Generate(catalog,options);
            Assert.Contains(generated.Files,file=>file.Content.Contains(".LeftJoinPairsWithPrimaryKey(",StringComparison.Ordinal));
            Assert.Contains(generated.Files,file=>file.Content.Contains(".ProjectCorrelatedIntegerCount(",StringComparison.Ordinal));
            var source=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
            var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("left-join-calibration",source));
            Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
            using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(generated.TypeNamespace+"."+generated.DatabaseName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(database,generated.Tables,new LeftJoinSeed());
            (int Id,int? Payload)[] expected=[(1,0),(2,0),(3,null),(4,null)];
            foreach(var name in new[]{"dbo.Matches","dbo.RightMatches"}){
                var query=Assert.Single(database.Queries,item=>item.Name==name);
                string site;
                using(var profile=QueryProfiler.Begin()){
                    Assert.Equal(expected,Read(query));
                    var decision=Assert.Single(profile.Complete().OptimizationDecisions!.Decisions);
                    Assert.Equal("Hash",decision.ActualRoute);
                    site=decision.Site!;
                }
                using(var hash=ImportedJoinComparison.Begin(site,ImportedJoinComparisonMode.Hash)){
                    Assert.Equal(expected,Read(query));
                    Assert.Equal(ImportedJoinLookupRoute.HashComparison,hash.ActualRoute);
                }
                using(var point=ImportedJoinComparison.Begin(site,ImportedJoinComparisonMode.PrimaryKey)){
                    Assert.Equal(expected,Read(query));
                    Assert.Equal(ImportedJoinLookupRoute.PrimaryKey,point.ActualRoute);
                }
            }

            var duplicates=Assert.Single(database.Queries,item=>item.Name=="dbo.DuplicatePayloads");
            string duplicateSite;
            using(var profile=QueryProfiler.Begin()){
                using var result=duplicates.Execute(database);
                var rows=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(result.Value)).Cast<object>();
                Assert.Equal(new int?[]{null,null,0,0},
                    rows.Select(row=>(int?)row.GetType().GetProperty("Payload")!.GetValue(row)).Order().ToArray());
                duplicateSite=Assert.Single(profile.Complete().OptimizationDecisions!.Decisions).Site!;
            }
            var benchmark=DatabaseJoinBenchmark.Run(duplicates,database,duplicateSite,row=>
                global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row,row!.GetType()));
            Assert.Equal(4,benchmark.Rows);
            var counts=Assert.Single(database.Queries,item=>item.Name=="dbo.Counts");
            using(var profile=QueryProfiler.Begin()){
                using var result=counts.Execute(database);
                var rows=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(result.Value)).Cast<object>();
                var actual=rows.Select(row=>((int)row.GetType().GetProperty("Id")!.GetValue(row)!,
                    (int)row.GetType().GetProperty("Payload")!.GetValue(row)!)).OrderBy(row=>row.Item1).ToArray();
                Assert.Equal(new[]{(1,2),(2,2),(3,1),(4,0)},actual);
                var decision=Assert.Single(profile.Complete().OptimizationDecisions!.Decisions);
                Assert.Equal("SortedKeys",decision.ActualRoute);
            }

            (int Id,int? Payload)[] Read(DatabaseQuery query){
                using var result=query.Execute(database);
                return SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(result.Value)).Cast<object>()
                    .Select(row=>((int)row.GetType().GetProperty("Id")!.GetValue(row)!,
                        (int?)row.GetType().GetProperty("Payload")!.GetValue(row))).OrderBy(row=>row.Item1).ToArray();
            }
        }finally{
            AppContext.SetSwitch(compare,original);
            AppContext.SetSwitch(countSwitch,originalCount);
            context.Unload();
        }
    }

    [Fact]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public void ExpandedPredicateCalibrationUsesTheNormalImportedQuery(){
        var id=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var value=new ColumnCatalog(2,"Value",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false);
        var age=new ColumnCatalog(3,"Age",new(DatabaseTypeKind.Int32,true,MaximumLength:4,SqlTypeName:"int"),false);
        var catalog=new DatabaseCatalog("ExpandedPredicateCalibrationFixture",[new SchemaCatalog("dbo",[
            new TableCatalog("OuterRows",[id,value],new("PK_OuterRows",[new("Id",false)])),
            new TableCatalog("RightRows",[id,value],new("PK_RightRows",[new("Id",false)]))
        ],[
            new ViewCatalog("JoinedRows",[id,value,age],null,"""
                CREATE VIEW dbo.JoinedRows AS SELECT l.Id,r.Value,DATEDIFF(year,GETDATE(),GETDATE())-1 AS Age
                FROM dbo.OuterRows l JOIN dbo.RightRows r ON l.Value=r.Id
                """),
            new ViewCatalog("Consumer",[id],null,"""
                CREATE VIEW dbo.Consumer AS SELECT Id FROM dbo.JoinedRows WHERE Value=0
                """)
        ])],DefaultCollation:"Latin1_General_100_BIN2");
        AppContext.TryGetSwitch(ExpandedSwitch,out var original);
        var context=new AssemblyLoadContext(nameof(ExpandedPredicateCalibrationUsesTheNormalImportedQuery),true);
        try{
            AppContext.SetSwitch(ExpandedSwitch,false);
            var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
            Assert.Contains(generated.Files,file=>file.Content.Contains(".__ChooseExpandedPredicate(q.Database,",StringComparison.Ordinal));
            var source=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
            var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("predicate-calibration",source));
            Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
            using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(generated.TypeNamespace+"."+generated.DatabaseName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(database,generated.Tables,new LeftJoinSeed());
            var query=Assert.Single(database.Queries,item=>item.Name=="dbo.Consumer");
            VerifyRoute("AfterView");
            var result=ExpandedViewPredicateCalibration.Calibrate(query,database,row=>
                global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row,row!.GetType()));
            Assert.Equal(2,result.Rows);
            Assert.Equal(18,result.Trials.Count(arm=>arm.BeforeJoin));
            Assert.Equal(18,result.Trials.Count(arm=>!arm.BeforeJoin));
            VerifyRoute(result.Published?"BeforeJoin":"AfterView");

            void VerifyRoute(string expected){
                using var profile=QueryProfiler.Begin();
                using var response=query.Execute(database);
                var rows=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(response.Value)).Cast<object>()
                    .Select(row=>(int)row.GetType().GetProperty("Id")!.GetValue(row)!).Order().ToArray();
                Assert.Equal(new[]{1,2},rows);
                var decision=Assert.Single(profile.Complete().OptimizationDecisions!.Decisions,
                    item=>item.Kind=="ExpandedViewPredicate"&&item.Site=="dbo.Consumer");
                Assert.Equal(expected,decision.ActualRoute);
            }
        }finally{
            AppContext.SetSwitch(ExpandedSwitch,original);
            context.Unload();
        }
    }
    private sealed class LeftJoinSeed:IDatabaseImportSource{
        public IEnumerable<T> ReadTable<T>(global::Seamless.Database.System.Keys.DatabaseObject table){
            var shape=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(T)));
            (int Id,int? Value)[] values=typeof(T).Name=="OuterRows"?[(1,0),(2,0),(3,99),(4,null)]:[(0,0),(7,0),(8,99),(9,null)];
            foreach(var value in values){
                yield return (T)shape.Create(column=>column=="Id"?(object)value.Id:value.Value);
            }
        }
    }
}
