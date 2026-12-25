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
        var 数値=new SqlTypeDescriptor("int");
        var 識別子=new CatalogColumn("Id","Id",数値,false);
        var キー=new CatalogColumn("KeyId","KeyId",数値,true);
        var 分類=new CatalogColumn("Category","Category",数値,false);
        var カタログ=new TranslationCatalog("Calibration","global::Calibration.Database","Latin1_General_100_BIN2",[
            new("dbo","Probe","Database.dbo.Probe","global::Calibration.Probe",[識別子,キー]),
            new("dbo","Dimension","Database.dbo.Dimension","global::Calibration.Dimension",[識別子,分類]),
        ]);
        var 翻訳器=new SqlViewTranslator(カタログ);
        var SQL文=$"CREATE VIEW dbo.CaseView AS SELECT p.Id,d.Category FROM dbo.Probe p {join} dbo.Dimension d ON {condition}";
        AppContext.TryGetSwitch(SwitchName,out var 元の入力);
        try{
            AppContext.SetSwitch(SwitchName,false);
            var 基準方式=翻訳器.Translate("dbo","CaseView",SQL文);
            AppContext.SetSwitch(SwitchName,true);
            var 候補=翻訳器.Translate("dbo","CaseView",SQL文);
            Assert.True(基準方式.Succeeded);
            Assert.True(候補.Succeeded);
            if(eligible){
                Assert.Contains("JoinPairs(q.Database.dbo.Dimension,",基準方式.MemberSource);
                Assert.Contains("JoinPairs(q.Database.dbo.Dimension.Where(",候補.MemberSource);
            }else{
                Assert.Equal(基準方式.MemberSource,候補.MemberSource);
            }
        }finally{
            AppContext.SetSwitch(SwitchName,元の入力);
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
        var 数値=new SqlTypeDescriptor("int");
        var 識別子=new CatalogColumn("Id","Id",数値,false);
        var キー=new CatalogColumn("KeyId","KeyId",数値,true);
        var 区分列=new CatalogColumn("Category","Category",数値,false);
        CatalogColumn[] 射影結果=hasAge?[識別子,区分列,new("Age","Age",数値 with{Length=4},false)]:[識別子,区分列];
        var カタログ=new TranslationCatalog("Calibration","global::Calibration.Database","Latin1_General_100_BIN2",[
            new("dbo","Probe","Database.dbo.Probe","global::Calibration.Probe",[識別子,キー]),
            new("dbo","Dimension","Database.dbo.Dimension","global::Calibration.Dimension",[識別子,区分列,new("BirthDate","BirthDate",new SqlTypeDescriptor("date"),true)]),
            new("dbo","Joined","Database.dbo.Joined","global::Calibration.Views.dbo.Joined",射影結果,true)
        ]);
        var 翻訳器=new SqlViewTranslator(カタログ){ViewDefinition=(スキーマ,名前)=>スキーマ=="dbo"&&名前=="Joined"
            ?$"CREATE VIEW dbo.Joined AS SELECT p.Id,{(hasAge?category:category+" AS Category")} FROM dbo.Probe p {join} dbo.Dimension d ON p.KeyId=d.Id"
            :null};
        var 外側入力=$"CREATE VIEW dbo.Consumer AS SELECT v.Id FROM dbo.Joined v WHERE {predicate}";
        AppContext.TryGetSwitch(ExpandedSwitch,out var 元の入力);
        try{
            AppContext.SetSwitch(ExpandedSwitch,false);
            var 基準方式=翻訳器.Translate("dbo","Consumer",外側入力,preserveDuplicateRows:true);
            AppContext.SetSwitch(ExpandedSwitch,true);
            var 候補=翻訳器.Translate("dbo","Consumer",外側入力,preserveDuplicateRows:true);
            Assert.True(基準方式.Succeeded);
            Assert.True(候補.Succeeded);
            if(eligible){
                Assert.Contains("System.Linq.Enumerable.Where(q.Database.dbo.Joined,",基準方式.MemberSource);
                Assert.Contains("JoinPairs(q.Database.dbo.Dimension.Where(",候補.MemberSource);
                if(guarded){
                    Assert.Contains("SqlTemporal.CanUseDefaultDateTimeForPredicatePushdown(",候補.MemberSource);
                    Assert.Contains("System.Linq.Enumerable.Where(q.Database.dbo.Joined,",候補.MemberSource);
                }else{
                    Assert.DoesNotContain("System.Linq.Enumerable.Where(q.Database.dbo.Joined,",候補.MemberSource);
                }
            }else{
                Assert.Equal(基準方式.MemberSource,候補.MemberSource);
            }
        }finally{AppContext.SetSwitch(ExpandedSwitch,元の入力);}
    }

    [Fact]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public void ImportedLeftPrimaryKeyKeepsUnmatchedNullAndRepeatedOuterKeys(){
        const string 比較要求="Seamless.SqlTranslation.CompareImportedLeftPrimaryKey";
        const string 件数の切替="Seamless.SqlTranslation.CompareCorrelatedIntegerCount";
        var 識別子=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var 一致候補=new ColumnCatalog(2,"MatchId",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false);
        var ペイロード=識別子 with{Ordinal=2,Name="Payload"};
        var カタログ=new DatabaseCatalog("LeftJoinCalibrationFixture",[new SchemaCatalog("dbo",[
            new TableCatalog("OuterRows",[識別子,一致候補],new("PK_OuterRows",[new("Id",false)])),
            new TableCatalog("RightRows",[識別子,ペイロード with{Type=一致候補.Type}],new("PK_RightRows",[new("Id",false)]))
        ],[new ViewCatalog("Matches",[識別子,ペイロード with{Type=一致候補.Type}],null,"""
            CREATE VIEW dbo.Matches AS SELECT l.Id,r.Payload FROM dbo.OuterRows l
            LEFT JOIN dbo.RightRows r ON l.MatchId=r.Id
            """),
            new ViewCatalog("RightMatches",[識別子,ペイロード with{Type=一致候補.Type}],null,"""
                CREATE VIEW dbo.RightMatches AS SELECT l.Id,r.Payload FROM dbo.RightRows r
                RIGHT JOIN dbo.OuterRows l ON r.Id=l.MatchId
                """),
            new ViewCatalog("DuplicatePayloads",[ペイロード with{Ordinal=1,Type=一致候補.Type}],null,"""
                CREATE VIEW dbo.DuplicatePayloads AS SELECT r.Payload FROM dbo.OuterRows l
                LEFT JOIN dbo.RightRows r ON l.MatchId=r.Id
                """),
            new ViewCatalog("Counts",[識別子,ペイロード],null,"""
                CREATE VIEW dbo.Counts AS SELECT l.Id,
                (SELECT COUNT(*) FROM dbo.RightRows r WHERE r.Payload=l.MatchId) AS Payload
                FROM dbo.OuterRows l
                """)])],DefaultCollation:"Latin1_General_100_BIN2");
        AppContext.TryGetSwitch(比較要求,out var 元の入力);
        AppContext.TryGetSwitch(件数の切替,out var 従来の件数);
        var 読み込みコンテキスト=new AssemblyLoadContext(nameof(ImportedLeftPrimaryKeyKeepsUnmatchedNullAndRepeatedOuterKeys),true);
        try{
            AppContext.SetSwitch(件数の切替,true);
            var 構成=new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true};
            AppContext.SetSwitch(比較要求,false);
            var 生成結果=CSharpDatabaseGenerator.Generate(カタログ,構成);
            Assert.Contains(生成結果.Files,ファイル=>ファイル.Content.Contains(".LeftJoinPairsWithPrimaryKey(",StringComparison.Ordinal));
            Assert.Contains(生成結果.Files,ファイル=>ファイル.Content.Contains(".ProjectCorrelatedIntegerCount(",StringComparison.Ordinal));
            var 入力元=生成結果.Files.Select(ファイル=>new NativeSourceFile(ファイル.RelativePath,ファイル.Content));
            var スナップショット=NativeCompilationSnapshot.Create("left-join-calibration",入力元);
            var コンパイラー=new NativeDatabaseCompiler();
            var 解析=コンパイラー.Analyze(スナップショット,生成結果.TypeFullName);
            foreach(var 名前 in new[]{"Matches","RightMatches","DuplicatePayloads"}){
                var ビュー=Assert.Single(解析.Database.Queries,項目=>項目.Name==名前);
                var 書き出し=new VendorSqlGenerator().Generate(解析.Database with{Queries=[ビュー]},SqlVendor.SqlServer);
                Assert.Contains("LEFT JOIN",Assert.Single(書き出し.Queries).Sql);
            }
            var 公開成果物=コンパイラー.Emit(スナップショット);
            Assert.True(!公開成果物.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,公開成果物.Diagnostics));
            using var アセンブリイメージ=new MemoryStream(公開成果物.AssemblyBytes.ToArray());
            var アセンブリ=読み込みコンテキスト.LoadFromStream(アセンブリイメージ);
            var 型=アセンブリ.GetType(生成結果.TypeFullName,true)!;
            using var データベース=(DatabaseContainer)Activator.CreateInstance(型,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(データベース,生成結果.Tables,new LeftJoinSeed());
            (int Id,int? Payload)[] 期待結果=[(1,0),(2,0),(3,null),(4,null)];
            foreach(var 名前 in new[]{"dbo.Matches","dbo.RightMatches"}){
                var クエリ=Assert.Single(データベース.Queries,項目=>項目.Name==名前);
                string 演算箇所;
                using(var 校正値=QueryProfiler.Begin()){
                    Assert.Equal(期待結果,Read(クエリ));
                    var 判断=Assert.Single(校正値.Complete().OptimizationDecisions!.Decisions);
                    Assert.Equal("Hash",判断.ActualRoute);
                    演算箇所=判断.Site!;
                }
                using(var ハッシュ=ImportedJoinComparison.Begin(演算箇所,ImportedJoinComparisonMode.Hash)){
                    Assert.Equal(期待結果,Read(クエリ));
                    Assert.Equal(ImportedJoinLookupRoute.HashComparison,ハッシュ.ActualRoute);
                }
                using(var 主キー探索=ImportedJoinComparison.Begin(演算箇所,ImportedJoinComparisonMode.PrimaryKey)){
                    Assert.Equal(期待結果,Read(クエリ));
                    Assert.Equal(ImportedJoinLookupRoute.PrimaryKey,主キー探索.ActualRoute);
                }
            }

            var 重複一覧=Assert.Single(データベース.Queries,項目=>項目.Name=="dbo.DuplicatePayloads");
            string 重複箇所;
            using(var 校正値=QueryProfiler.Begin()){
                using var 結果=重複一覧.Execute(データベース);
                var 行一覧=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(結果.Value)).Cast<object>();
                Assert.Equal(new int?[]{null,null,0,0},
                    行一覧.Select(行=>(int?)行.GetType().GetProperty("Payload")!.GetValue(行)).Order().ToArray());
                重複箇所=Assert.Single(校正値.Complete().OptimizationDecisions!.Decisions).Site!;
            }
            var 比較計測=DatabaseJoinBenchmark.Run(重複一覧,データベース,重複箇所,行=>
                global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(行,行!.GetType()));
            Assert.Equal(4,比較計測.Rows);
            var 件数一覧=Assert.Single(データベース.Queries,項目=>項目.Name=="dbo.Counts");
            using(var 校正値=QueryProfiler.Begin()){
                using var 結果=件数一覧.Execute(データベース);
                var 行一覧=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(結果.Value)).Cast<object>();
                var 実際の結果=行一覧.Select(行=>((int)行.GetType().GetProperty("Id")!.GetValue(行)!,
                    (int)行.GetType().GetProperty("Payload")!.GetValue(行)!)).OrderBy(行=>行.Item1).ToArray();
                Assert.Equal(new[]{(1,2),(2,2),(3,1),(4,0)},実際の結果);
                var 判断=Assert.Single(校正値.Complete().OptimizationDecisions!.Decisions);
                Assert.Equal("SortedKeys",判断.ActualRoute);
            }

            (int Id,int? Payload)[] Read(DatabaseQuery 観測したクエリ){
                using var 結果=観測したクエリ.Execute(データベース);
                return SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(結果.Value)).Cast<object>()
                    .Select(行=>((int)行.GetType().GetProperty("Id")!.GetValue(行)!,
                        (int?)行.GetType().GetProperty("Payload")!.GetValue(行))).OrderBy(行=>行.Item1).ToArray();
            }
        }finally{
            AppContext.SetSwitch(比較要求,元の入力);
            AppContext.SetSwitch(件数の切替,従来の件数);
            読み込みコンテキスト.Unload();
        }
    }

    internal sealed class LeftJoinSeed:IDatabaseImportSource{
        public IEnumerable<T> ReadTable<T>(global::Seamless.Database.System.Keys.DatabaseObject table){
            var 入力形状=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(T)));
            (int Id,int? Value)[] 値一覧=typeof(T).Name=="OuterRows"?[(1,0),(2,0),(3,99),(4,null)]:[(0,0),(7,0),(8,99),(9,null)];
            foreach(var 値 in 値一覧){
                yield return (T)入力形状.Create(列=>列=="Id"?(object)値.Id:値.Value);
            }
        }
    }
}
