using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Seamless.Execution;
using Seamless.Management;
using Seamless.Management.Components;
using Seamless.Management.Server;
using Xunit.Abstractions;

namespace Test.Management;

public sealed class OptimizationDecisionContracts(ITestOutputHelper output){
    [Fact]
    public void ReplayBindsOnlyTheMatchingDecisionSiteAndKeepsLegacyRecordsReadable(){
        var 選んだ方式=new ExecutionPlanNode("fragment1","Fragment","Join",[],null,null,0,0,
            new(){{"OptimizationDecision.Site","selected-site"},{"OptimizationDecision.Version","1"}});
        var 別の対象=選んだ方式 with{Id="fragment2",Properties=new(){{"OptimizationDecision.Site","other-site"}}};
        var 元のハッシュ=new string('a',64);
        var 計画=new ExecutionPlanDocument(2,"Fixture.Query", "fixture",元のハッシュ,new string('b',64),[選んだ方式,別の対象],default){
            CallSite=new("Query.cs",1,10,"Fixture.Query")
        };
        var クエリ実行ID=Guid.NewGuid();
        var 判断=new OptimizationDecision("JoinLookup","selected-site","PrimaryKey","PrimaryKey",
            [new("Hash","Available","EligibleButPointLookupSelected"),new("PrimaryKey","Selected","PrimaryKey")]);
        var ストア=new OptimizationDecision("NumaCountPlacement",null,"Unpinned","Learning",
            [new("Unpinned","Selected","ReturnBaselineDuringComparison"),new("NumaPinned","Compared","Learning")]){
            Partition=1,TableId=7,ReadVersion=12,ComparedRoutes=["Unpinned","NumaPinned"],
            Calibration=[new("BaselineElapsed",10,"ms","DirectMeasurement")]
        };
        var 他の判断=new OptimizationDecision("JoinLookup","other-site","Hash","HashSwitchDisabled",
            [new("Hash","Selected","HashSwitchDisabled"),new("PrimaryKey","Excluded","HashSwitchDisabled")]);
        var 退避の判断=new OptimizationDecision("OrderBySpillPlacement",null,"DefaultWorkDirectory","CalibratedVolumeUnavailable",[
            new("DefaultWorkDirectory","Selected","CalibratedVolumeUnavailable"),
            new("SeparateVolume","Excluded","CalibratedVolumeUnavailable")
        ]){
            SourceVolume="local",ActualVolume="local",CandidateVolume="remote",
            CalibrationMeasuredAt=new(2026,12,1,0,0,0,TimeSpan.Zero),
            Calibration=[new("AlternatePlacementElapsed",150,"ms","PriorMeasurement")]
        };
        var 校正値=new QueryProfileSnapshot(クエリ実行ID,Stopwatch.Frequency,DateTimeOffset.UtcNow,0,[],0,true,[]){
            OptimizationDecisions=new(1,クエリ実行ID,[判断,ストア,他の判断,退避の判断],0)
        };
        var 旧形式=new QueryOptimizationReplay(0,[],true,[],0);
        var 旧形式JSON=ManagementJson.Element(旧形式);
        Assert.False(旧形式JSON.TryGetProperty("optimizationDecisions",out _));
        Assert.Null(JsonSerializer.Deserialize<QueryOptimizationReplay>(旧形式JSON,ManagementJson.Options)!.OptimizationDecisions);

        var 結合結果=ObjectExecutionProfiling.AddStageProfile(旧形式,校正値,[計画],0,0);
        var 現行JSON=ManagementJson.Element(結合結果);
        var 現在値=JsonSerializer.Deserialize<QueryOptimizationReplay>(現行JSON,ManagementJson.Options)!;
        var レコード一覧=Assert.IsType<OptimizationDecisionSnapshot>(現在値.OptimizationDecisions);
        Assert.Equal(クエリ実行ID,レコード一覧.ExecutionId);
        Assert.Equal(1,レコード一覧.SchemaVersion);
        Assert.Equal(選んだ方式.Id,レコード一覧.Decisions[0].NodeId);
        Assert.Equal(QueryVisualizationData.PlanKey(計画),レコード一覧.Decisions[0].PlanKey);
        Assert.Null(レコード一覧.Decisions[1].NodeId);
        Assert.Equal("ms",Assert.Single(レコード一覧.Decisions[1].Calibration!).Unit);
        var 退避の判断記録=レコード一覧.Decisions[3];
        Assert.Null(退避の判断記録.NodeId);
        Assert.Equal(退避の判断.SourceVolume,退避の判断記録.SourceVolume);
        Assert.Equal(退避の判断.ActualVolume,退避の判断記録.ActualVolume);
        Assert.Equal(退避の判断.CandidateVolume,退避の判断記録.CandidateVolume);
        Assert.Equal(退避の判断.CalibrationMeasuredAt,退避の判断記録.CalibrationMeasuredAt);
        Assert.Equal("PriorMeasurement",Assert.Single(退避の判断記録.Calibration!).Evidence);

        var 先頭ノード=Assert.IsType<OptimizationDecisionSnapshot>(
            QueryVisualizationData.OptimizationDecisionsForNode(校正値.OptimizationDecisions,クエリ実行ID,[計画],計画,選んだ方式));
        var 二番目のノード=Assert.IsType<OptimizationDecisionSnapshot>(
            QueryVisualizationData.OptimizationDecisionsForNode(校正値.OptimizationDecisions,クエリ実行ID,[計画],計画,別の対象));
        Assert.Equal("PrimaryKey",Assert.Single(先頭ノード.Decisions).ActualRoute);
        Assert.Equal("Hash",Assert.Single(二番目のノード.Decisions).ActualRoute);
        Assert.Null(QueryVisualizationData.OptimizationDecisionsForNode(校正値.OptimizationDecisions,Guid.NewGuid(),[計画],計画,選んだ方式));
        var 無関係な計画=計画 with{GeneratedBodyHash=new string('c',64)};
        Assert.Null(QueryVisualizationData.OptimizationDecisionsForNode(校正値.OptimizationDecisions,クエリ実行ID,[計画],無関係な計画,選んだ方式));
        Assert.Null(レコード一覧.Decisions[0].OperatorId);

        var 重複項目=計画 with{Nodes=[選んだ方式,別の対象 with{Properties=選んだ方式.Properties}]};
        var 判定不能=ObjectExecutionProfiling.AddStageProfile(旧形式,校正値,[重複項目],0,0).OptimizationDecisions!;
        Assert.Null(判定不能.Decisions[0].NodeId);
        Assert.Null(判定不能.Decisions[0].PlanKey);
        Assert.Null(QueryVisualizationData.OptimizationDecisionsForNode(レコード一覧,クエリ実行ID,[重複項目],重複項目,選んだ方式));
        output.WriteLine(旧形式JSON.GetRawText());
        output.WriteLine(現行JSON.GetRawText());
    }

    [Fact]
    public async Task ImportedTwoJoinViewBindsItsActualDecisionsToSeparateManagerNodes(){
        const string 主キー探索の切替="Seamless.FLinq.CompareImportedJoinPrimaryKey";
        var 生成結果=GenerateTwoJoinView();
        var 入力元=生成結果.Files.Select(ファイル=>new NativeSourceFile(ファイル.RelativePath,ファイル.Content));
        var 公開成果物=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("two-join-decision",入力元));
        Assert.True(!公開成果物.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,公開成果物.Diagnostics));

        using var アセンブリイメージ=new MemoryStream(公開成果物.AssemblyBytes.ToArray());
        var 計画一覧=ExecutionPlanDocument.Read(アセンブリイメージ);
        アセンブリイメージ.Position=0;
        var 読み込みコンテキスト=new AssemblyLoadContext(nameof(ImportedTwoJoinViewBindsItsActualDecisionsToSeparateManagerNodes),true);
        var 以前は有効か=AppContext.TryGetSwitch(主キー探索の切替,out var 有効か)&&有効か;
        try{
            var アセンブリ=読み込みコンテキスト.LoadFromStream(アセンブリイメージ);
            var 型=アセンブリ.GetType(生成結果.TypeNamespace+"."+生成結果.DatabaseName,true)!;
            using var データベース=(DatabaseContainer)Activator.CreateInstance(型,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(データベース,生成結果.Tables,new TwoJoinSeed());
            var クエリ=Assert.Single(データベース.Queries,クエリ=>クエリ.Name=="dbo.Matches");
            var ハッシュ=Capture(主キー探索:false,"Hash");
            var 主キー探索の時間=Capture(主キー探索:true,"PrimaryKey");
            Assert.NotEqual(ハッシュ.ExecutionId,主キー探索の時間.ExecutionId);
            Assert.Equal(ハッシュ.Decisions.Select(比較する判断=>比較する判断.Site).Order(),主キー探索の時間.Decisions.Select(比較する判断=>比較する判断.Site).Order());
            foreach(var 選んだ方式 in ハッシュ.Decisions){
                var 計画=Assert.Single(計画一覧,項目=>QueryVisualizationData.PlanKey(項目)==選んだ方式.PlanKey);
                var ノード=Assert.Single(計画.Nodes,項目=>項目.Id==選んだ方式.NodeId);
                Assert.Equal("ScopedImportedJoin",ノード.Properties["OptimizationDecision.Comparison"]);
                using(var 観測した方式比較=ImportedJoinComparison.Begin(選んだ方式.Site!,ImportedJoinComparisonMode.PrimaryKey)){
                    var 混在する入力=Capture(主キー探索:false,"Hash",選んだ方式.Site,"PrimaryKey");
                    Assert.Equal(ImportedJoinLookupRoute.PrimaryKey,観測した方式比較.ActualRoute);
                    Assert.Equal(2,混在する入力.Decisions.Length);
                }
                using(var 観測した方式比較=ImportedJoinComparison.Begin(選んだ方式.Site!,ImportedJoinComparisonMode.Hash)){
                    var 混在する入力=Capture(主キー探索:true,"PrimaryKey",選んだ方式.Site,"Hash");
                    Assert.Equal(ImportedJoinLookupRoute.HashComparison,観測した方式比較.ActualRoute);
                    Assert.Equal("HashComparison",Assert.Single(混在する入力.Decisions,比較する判断=>比較する判断.Site==選んだ方式.Site).Reason);
                }
            }
            Capture(主キー探索:false,"Hash");
            var 比較計測=DatabaseJoinBenchmark.Run(クエリ,データベース,ハッシュ.Decisions[0].Site!,
                行=>JsonSerializer.SerializeToUtf8Bytes(行,行!.GetType()));
            Assert.Equal(2,比較計測.Rows);
            Assert.Equal(21,比較計測.Trials.Length);
            Assert.Equal(21,比較計測.Trials.Select(試行=>試行.ExecutionId).Distinct().Count());
            Assert.All(比較計測.Trials.GroupBy(試行=>試行.Mode),方式=>{
                Assert.Equal(Enumerable.Range(0,7),方式.Select(試行=>試行.Iteration));
                var 経路=方式.Key switch{
                    ImportedJoinComparisonMode.Hash=>ImportedJoinLookupRoute.HashComparison,
                    ImportedJoinComparisonMode.PrimaryKey=>ImportedJoinLookupRoute.PrimaryKey,
                    _=>ImportedJoinLookupRoute.HashSwitchDisabled
                };
                Assert.All(方式,試行=>{
                    Assert.Equal(経路,試行.Route);
                    Assert.True(試行.Milliseconds>=0);
                    Assert.True(試行.ThreadAllocatedBytes>=0);
                });
            });
            output.WriteLine(JsonSerializer.Serialize(比較計測));
            Capture(主キー探索:false,"Hash");
            var 段階別読取=クエリ.OpenStageSession!;
            using(var 既存の読取=Assert.IsType<DatabaseQueryStageSession>(CompiledFixtureCall.Invoke(段階別読取.Method,段階別読取.Target,[データベース,CancellationToken.None]))){
                var 選択した演算箇所=ハッシュ.Decisions[0].Site!;
                var 設定=ImmutableDictionary<string,ImportedJoinComparisonMode>.Empty.Add(選択した演算箇所,ImportedJoinComparisonMode.PrimaryKey);
                データベース.ExecutionResources.Budget.結合方式の固定指定を公開する(アセンブリ,設定);
                using var 実行プロファイラー=QueryProfiler.Begin();
                Assert.Equal(2,Assert.IsAssignableFrom<IEnumerable>(既存の読取.ExecuteFinal([])).Cast<object>().Count());
                Assert.Equal("Hash",Assert.Single(実行プロファイラー.Complete().OptimizationDecisions!.Decisions,比較する判断=>比較する判断.Site==選択した演算箇所).ActualRoute);
            }
            var 新しい読取=Capture(主キー探索:false,"Hash",ハッシュ.Decisions[0].Site,"PrimaryKey");
            Assert.Equal("PrimaryKeyPinned",Assert.Single(新しい読取.Decisions,比較する判断=>比較する判断.Site==ハッシュ.Decisions[0].Site).Reason);
            データベース.ExecutionResources.Budget.結合方式の固定指定を公開する(typeof(OptimizationDecisionContracts).Assembly,
                ImmutableDictionary<string,ImportedJoinComparisonMode>.Empty.Add(ハッシュ.Decisions[0].Site!,ImportedJoinComparisonMode.PrimaryKey));
            Capture(主キー探索:false,"Hash");
            データベース.ExecutionResources.Budget.結合方式の固定指定を公開する(アセンブリ,ImmutableDictionary<string,ImportedJoinComparisonMode>.Empty);
            var 校正入力一覧=new List<(string Site,取り込み結合校正入力 Input)>();
            foreach(var 判断 in ハッシュ.Decisions){
                using var 方式比較=ImportedJoinComparison.比較計測を開始する(判断.Site!,ImportedJoinComparisonMode.Hash,true);
                Capture(主キー探索:false,"Hash");
                if(方式比較.校正入力 is{} 入力){校正入力一覧.Add((判断.Site!,入力));}
            }
            var (校正箇所,校正入力)=Assert.Single(校正入力一覧);
            var 計測時刻=new DateTimeOffset(2026,12,3,0,0,0,TimeSpan.Zero);
            データベース.ExecutionResources.Budget.結合校正を公開する(アセンブリ,校正箇所,
                new(校正入力 with{OuterRows=校正入力.OuterRows+1},10,1,"join-calibration-mismatch",計測時刻));
            var 不一致=Capture(主キー探索:false,"Hash");
            Assert.Equal("HashCalibrationMismatch",Assert.Single(不一致.Decisions,比較する判断=>比較する判断.Site==校正箇所).Reason);
            データベース.ExecutionResources.Budget.結合校正を公開する(アセンブリ,校正箇所,
                new(校正入力,10,1,"join-calibration-test",計測時刻));
            var 校正済みの結果=Capture(主キー探索:false,"Hash",校正箇所,"PrimaryKey");
            var 実際の結果=Assert.Single(校正済みの結果.Decisions,比較する判断=>比較する判断.Site==校正箇所);
            Assert.Equal("PrimaryKeyCalibrated",実際の結果.Reason);
            Assert.Equal("join-calibration-test",実際の結果.CalibrationId);
            Assert.Equal(計測時刻,実際の結果.CalibrationMeasuredAt);
            Assert.Equal(校正入力.LogicalProcessors,Assert.Single(実際の結果.Calibration!,値=>値.Name=="LogicalProcessors").Value);
            Assert.Equal(校正入力.MemoryLimitBytes,Assert.Single(実際の結果.Calibration!,値=>値.Name=="MemoryLimit").Value);
            Assert.Equal(1,Assert.Single(実際の結果.Calibration!,値=>値.Name=="PrimaryKey").Value);
            var スキーマ=CompiledFixtureCall.GetValue(型.GetProperty("dbo")!,データベース)!;
            var 表=CompiledFixtureCall.GetValue(スキーマ.GetType().GetProperty("LeftRows")!,スキーマ)!;
            if(表 is IRelationStorage リレーション){表=リレーション.BackingTable;}
            var 実引数=表.GetType().GetGenericArguments();
            var キー=Activator.CreateInstance(実引数[0],[3])!;
            var 行の型情報=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(実引数[1]));
            var 不一致の行=行の型情報.Create(列=>列=="Id"?3:100);
            var セットの行=表.GetType().GetProperty("Item",[実引数[0]])!;
            using(var 書込処理=データベース.BeginTransaction()){
                セットの行.SetValue(表,不一致の行,[キー]);
                書込処理.Rollback();
            }
            Capture(主キー探索:false,"Hash",校正箇所,"PrimaryKey");
            using(var 観測した書込処理=データベース.BeginTransaction()){
                セットの行.SetValue(表,不一致の行,[キー]);
                観測した書込処理.Commit();
            }
            Capture(主キー探索:false,"Hash");

            using var サービスプロバイダー=new ServiceCollection().AddLogging().BuildServiceProvider();
            await using var レンダラー=new HtmlRenderer(サービスプロバイダー,サービスプロバイダー.GetRequiredService<ILoggerFactory>());
            foreach(var 観測した判断 in 主キー探索の時間.Decisions){
                var 計画=Assert.Single(計画一覧,計画=>QueryVisualizationData.PlanKey(計画)==観測した判断.PlanKey);
                var ノード=Assert.Single(計画.Nodes,ノード=>ノード.Id==観測した判断.NodeId);
                var 選んだ方式=Assert.IsType<OptimizationDecisionSnapshot>(
                    QueryVisualizationData.OptimizationDecisionsForNode(主キー探索の時間,主キー探索の時間.ExecutionId,計画一覧,計画,ノード));
                Assert.Equal(観測した判断.Site,Assert.Single(選んだ方式.Decisions).Site);
                var 別の対象=Assert.Single(主キー探索の時間.Decisions,比較する値=>比較する値.Site!=観測した判断.Site);
                Assert.Null(QueryVisualizationData.OptimizationDecisionsForNode(ハッシュ,主キー探索の時間.ExecutionId,計画一覧,計画,ノード));
                var マークアップ=await レンダラー.Dispatcher.InvokeAsync(async ()=>{
                    var 引数一覧=ParameterView.FromDictionary(new Dictionary<string,object?>{{"記録",選んだ方式}});
                    var コンポーネント=await レンダラー.RenderComponentAsync<実行時の最適化判断>(引数一覧);
                    return WebUtility.HtmlDecode(コンポーネント.ToHtmlString());
                });
                Assert.Contains("主キー探索",マークアップ);
                Assert.Contains("<code>"+観測した判断.NodeId+"</code>",マークアップ);
                if(別の対象.NodeId!=観測した判断.NodeId){Assert.DoesNotContain("<code>"+別の対象.NodeId+"</code>",マークアップ);}
            }

            OptimizationDecisionSnapshot Capture(bool 主キー探索,string 観測した経路,string? 観測した選んだ方式=null,string? 上書きする経路=null){
                AppContext.SetSwitch(主キー探索の切替,主キー探索);
                using var 実行プロファイラー=QueryProfiler.Begin();
                using(var 実行=クエリ.Execute(データベース)){
                    var 行一覧=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(実行.Value));
                    var 観測した実際の結果=行一覧.Cast<object>().Select(行=>((int)行.GetType().GetProperty("Id")!.GetValue(行)!,
                        (int)行.GetType().GetProperty("Payload")!.GetValue(行)!)).OrderBy(行=>行.Item1).ToArray();
                    Assert.Equal(new[]{(1,37),(2,37)},観測した実際の結果);
                }
                var スナップショット=実行プロファイラー.Complete();
                var 再現入力=ObjectExecutionProfiling.AddStageProfile(new(0,[],true,[],0),スナップショット,計画一覧,スナップショット.StartedTimestamp,Stopwatch.GetTimestamp());
                var JSON本文=ManagementJson.Element(再現入力);
                var 通信後の結果=JsonSerializer.Deserialize<QueryOptimizationReplay>(JSON本文,ManagementJson.Options)!;
                var 判断一覧=Assert.IsType<OptimizationDecisionSnapshot>(通信後の結果.OptimizationDecisions);
                Assert.Equal(スナップショット.ExecutionId,判断一覧.ExecutionId);
                Assert.Equal(0,判断一覧.DroppedDecisions);
                Assert.Equal(2,判断一覧.Decisions.Length);
                Assert.Equal(2,判断一覧.Decisions.Select(比較する判断=>比較する判断.Site).Distinct().Count());
                Assert.Equal(2,判断一覧.Decisions.Select(比較する判断=>(比較する判断.PlanKey,比較する判断.NodeId)).Distinct().Count());
                Assert.All(判断一覧.Decisions,比較する判断=>{
                    Assert.Equal(比較する判断.Site==観測した選んだ方式?上書きする経路:観測した経路,比較する判断.ActualRoute);
                    Assert.NotNull(比較する判断.PlanKey);
                    Assert.NotNull(比較する判断.NodeId);
                });
                output.WriteLine(JSON本文.GetRawText());
                return 判断一覧;
            }
        }finally{AppContext.SetSwitch(主キー探索の切替,以前は有効か);読み込みコンテキスト.Unload();}
    }

    [Fact]
    public void ReplayRequiresTheRecordedOperatorIdToMatchTheSelectedPlan(){
        var 選んだ方式=new ExecutionPlanNode("fragment1","Fragment","Join",[],null,null,0,0,
            new(){{"OptimizationDecision.Site","selected-site"},{"OptimizationDecision.OperatorId","7"}});
        var 別の対象=選んだ方式 with{Id="fragment2",Properties=new(){{"OptimizationDecision.Site","other-site"},{"OptimizationDecision.OperatorId","8"}}};
        var 計画=new ExecutionPlanDocument(2,"Fixture.Query","fixture",new('a',64),new('b',64),[選んだ方式,別の対象],default);
        var クエリ実行ID=Guid.NewGuid();
        var 判断=new OptimizationDecision("JoinLookup","selected-site","PrimaryKey","PrimaryKey",[]){OperatorId=7};
        var スナップショット=new OptimizationDecisionSnapshot(1,クエリ実行ID,[判断],0);

        var 上限=Assert.Single(QueryVisualizationData.BindOptimizationDecisions(スナップショット,[計画]).Decisions);
        Assert.Equal(選んだ方式.Id,上限.NodeId);
        Assert.Equal(QueryVisualizationData.PlanKey(計画),上限.PlanKey);
        Assert.Equal(7,上限.OperatorId);
        var 不一致=スナップショット with{Decisions=[判断 with{OperatorId=8,NodeId=選んだ方式.Id,PlanKey=上限.PlanKey}]};
        var 却下した結果=Assert.Single(QueryVisualizationData.BindOptimizationDecisions(不一致,[計画]).Decisions);
        Assert.Null(却下した結果.NodeId);
        Assert.Null(却下した結果.PlanKey);
        var 重複項目=計画 with{Nodes=[選んだ方式,別の対象 with{
            Properties=new(){{"OptimizationDecision.Site","other-site"},{"OptimizationDecision.OperatorId","7"}}
        }]};
        Assert.Null(Assert.Single(QueryVisualizationData.BindOptimizationDecisions(スナップショット,[重複項目]).Decisions).NodeId);
    }

    [Theory]
    [InlineData(ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved,ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied,false)]
    [InlineData(ImportedJoinComparisonMode.ReservedHashInt32,ImportedJoinLookupRoute.HashReservedInt32,ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied,false)]
    [InlineData(ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved,ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied,true)]
    public void PublishedJoinReservesBoundedHashAndReleasesItOrUsesPrimaryKey(ImportedJoinComparisonMode mode,
        ImportedJoinLookupRoute reservedRoute,ImportedJoinLookupRoute deniedRoute,bool wideKeys){
        var NULLを含むか=wideKeys||mode==ImportedJoinComparisonMode.ReservedHashInt32;
        var 生成結果=GenerateTwoJoinView(nullableLeftMatch:NULLを含むか,wideKeys:wideKeys);
        var 入力元=生成結果.Files.Select(ファイル=>new NativeSourceFile(ファイル.RelativePath,ファイル.Content));
        var 公開成果物=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("reserved-join",入力元));
        Assert.True(!公開成果物.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,公開成果物.Diagnostics));
        using var アセンブリイメージ=new MemoryStream(公開成果物.AssemblyBytes.ToArray());
        var 計画一覧=ExecutionPlanDocument.Read(アセンブリイメージ);
        var ノード=Assert.Single(計画一覧.SelectMany(計画=>計画.Nodes),
            項目=>項目.Properties.GetValueOrDefault("OptimizationDecision.ReservedHash")=="ReadSnapshot");
        if(wideKeys){Assert.False(ノード.Properties.ContainsKey("OptimizationDecision.ReservedHashInt32"));}
        var 演算箇所=ノード.Properties["OptimizationDecision.Site"];
        アセンブリイメージ.Position=0;
        var 読み込みコンテキスト=new AssemblyLoadContext(nameof(PublishedJoinReservesBoundedHashAndReleasesItOrUsesPrimaryKey),true);
        try{
            var アセンブリ=読み込みコンテキスト.LoadFromStream(アセンブリイメージ);
            var 型=アセンブリ.GetType(生成結果.TypeNamespace+"."+生成結果.DatabaseName,true)!;
            using var データベース=(DatabaseContainer)Activator.CreateInstance(型,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(データベース,生成結果.Tables,new TwoJoinSeed(1024,NULLを含むか,wideKeys));
            var クエリ=Assert.Single(データベース.Queries,項目=>項目.Name=="dbo.Matches");
            var 予算=データベース.ExecutionResources.Budget;
            var 期待結果=ReadAll(ImportedJoinComparisonMode.Hash,ImportedJoinLookupRoute.HashComparison);
            var 基準方式=予算.MemoryBytes;
            Assert.Equal(NULLを含むか?15:16,期待結果.Length);
            var 実際の結果=ReadAll(mode,reservedRoute);
            Assert.Equal(期待結果,実際の結果);
            Assert.Equal(基準方式,予算.MemoryBytes);

            long 確保済みの領域;
            using(var 方式比較=ImportedJoinComparison.Begin(演算箇所,mode))
            using(var 実行=クエリ.Execute(データベース)){
                var 行一覧=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(実行.Value));
                using var 列挙器=行一覧.Cast<object>().GetEnumerator();
                Assert.True(列挙器.MoveNext());
                Assert.Equal(reservedRoute,方式比較.ActualRoute);
                Assert.Equal(ノード.OptimizationOperatorId,方式比較.実行した演算ID);
                確保済みの領域=Assert.IsType<long>(方式比較.予約付きハッシュの予約バイト数);
                Assert.True(確保済みの領域>0);
                Assert.True(予算.MemoryBytes>=基準方式+確保済みの領域);
            }
            Assert.Equal(基準方式,予算.MemoryBytes);

            using(var 競合する予約=予算.ReserveMemory(予算.AvailableMemoryBytes-確保済みの領域/2)){
                var 競合する予約を含むメモリ量=予算.MemoryBytes;
                var 切替先=ReadAll(mode,deniedRoute);
                Assert.Equal(期待結果,切替先);
                Assert.Equal(競合する予約を含むメモリ量,予算.MemoryBytes);
            }
            Assert.Equal(基準方式,予算.MemoryBytes);

            using var 停止の条件=new CancellationTokenSource();
            var 呼び出し側の取消=false;
            try{
                using var 方式比較=ImportedJoinComparison.Begin(演算箇所,mode);
                using var 実行=クエリ.Execute(データベース);
                var 行一覧=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(実行.Value));
                using var 列挙器=行一覧.Cast<object>().GetEnumerator();
                Assert.True(列挙器.MoveNext());
                Assert.Equal(reservedRoute,方式比較.ActualRoute);
                停止の条件.Cancel();
                停止の条件.Token.ThrowIfCancellationRequested();
            }catch(OperationCanceledException 例外)when(例外.CancellationToken==停止の条件.Token){
                呼び出し側の取消=true;
            }
            Assert.True(呼び出し側の取消);
            Assert.Equal(基準方式,予算.MemoryBytes);
            output.WriteLine(JsonSerializer.Serialize(new{
                OperatorId=ノード.OptimizationOperatorId,Rows=期待結果.Length,ReservedBytes=確保済みの領域,RoomUnderPressure=確保済みの領域/2,
                NullOuterKey=NULLを含むか,KeyBits=wideKeys?64:32,ComparedRoutes=new[]{"HashComparison",reservedRoute.ToString(),deniedRoute.ToString()}
            }));

            string[] ReadAll(ImportedJoinComparisonMode 試行方式,ImportedJoinLookupRoute 経路){
                using var 方式比較=ImportedJoinComparison.比較計測を開始する(演算箇所,試行方式,校正入力を計測するか:false,探索表構築を計測するか:true);
                using var 実行プロファイラー=QueryProfiler.Begin();
                using var 実行=クエリ.Execute(データベース);
                var 行一覧=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(実行.Value));
                var 結果=行一覧.Cast<object>().Select(行=>JsonSerializer.Serialize(行,行.GetType())).ToArray();
                Assert.Equal(経路,方式比較.ActualRoute);
                Assert.Equal(ノード.OptimizationOperatorId,方式比較.実行した演算ID);
                if(経路==deniedRoute){
                    Assert.Null(方式比較.探索表配列の実体バイト数);
                }else{
                    Assert.True(Assert.IsType<long>(方式比較.探索表配列の実体バイト数)>0);
                }
                var 判断=Assert.Single(実行プロファイラー.Complete().OptimizationDecisions!.Decisions,項目=>項目.Site==演算箇所);
                Assert.Equal(経路.ToString(),判断.Reason);
                if(経路==deniedRoute){
                    Assert.Equal("PrimaryKey",判断.ActualRoute);
                    Assert.Equal(試行方式.ToString(),判断.SelectedRoute);
                    Assert.Equal("Excluded",Assert.Single(判断.Candidates,項目=>項目.Route==試行方式.ToString()).Status);
                }
                return 結果;
            }
        }finally{
            読み込みコンテキスト.Unload();
        }
    }

    [Theory]
    [InlineData(17,7)]
    [InlineData(29,2)]
    public async Task TypedCompositeCalibrationSelectsAtTheNormalViewAndHonorsBudgetAndDelay(int seed,int hitsPerEight){
        var 生成結果=GenerateCompositeJoinView();
        var 入力元一覧=生成結果.Files.Select(ファイル=>new NativeSourceFile(ファイル.RelativePath,ファイル.Content));
        var 公開成果物=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("typed-composite-normal-calibration",入力元一覧));
        Assert.True(!公開成果物.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,公開成果物.Diagnostics));
        using var アセンブリイメージ=new MemoryStream(公開成果物.AssemblyBytes.ToArray());
        var ノード=Assert.Single(ExecutionPlanDocument.Read(アセンブリイメージ).SelectMany(計画=>計画.Nodes),
            項目=>項目.Properties.GetValueOrDefault("OptimizationDecision.ReservedHash")=="ReadSnapshot");
        var 演算箇所=ノード.Properties["OptimizationDecision.Site"];
        アセンブリイメージ.Position=0;
        var 読み込みコンテキスト=new AssemblyLoadContext(nameof(TypedCompositeCalibrationSelectsAtTheNormalViewAndHonorsBudgetAndDelay),true);
        try{
            var アセンブリ=読み込みコンテキスト.LoadFromStream(アセンブリイメージ);
            var 型=アセンブリ.GetType(生成結果.TypeNamespace+"."+生成結果.DatabaseName,true)!;
            using var データベース=(DatabaseContainer)Activator.CreateInstance(型,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(データベース,生成結果.Tables,new CompositeJoinSeed(seed,hitsPerEight));
            var クエリ=Assert.Single(データベース.Queries,項目=>項目.Name=="dbo.Matches");
            var 予算=データベース.ExecutionResources.Budget;
            string[] 期待結果;
            取り込み結合校正入力 入力;
            long 予約バイト数;
            long ハッシュの領域バイト数;
            using(var 固定ハッシュ=ImportedJoinComparison.比較計測を開始する(演算箇所,ImportedJoinComparisonMode.Hash,校正入力を計測するか:true,探索表構築を計測するか:true)){
                期待結果=Rows();
                入力=Assert.IsType<取り込み結合校正入力>(固定ハッシュ.校正入力);
                ハッシュの領域バイト数=Assert.IsType<long>(固定ハッシュ.探索表配列の実体バイト数);
            }
            Assert.Equal(512*hitsPerEight,期待結果.Length);
            using(var メモリ予約=ImportedJoinComparison.比較計測を開始する(演算箇所,ImportedJoinComparisonMode.ReservedHash,校正入力を計測するか:false,型付き複合キー探索を使うか:true)){
                Assert.Equal(期待結果,Rows());
                予約バイト数=Assert.IsType<long>(メモリ予約.予約付きハッシュの予約バイト数);
            }
            var 校正=new 取り込み結合費用校正(入力,7,9,"typed-composite-contract",DateTimeOffset.UtcNow){
                TypedComposite=new(6,予約バイト数,ハッシュの領域バイト数)
            };
            予算.結合校正を公開する(アセンブリ,演算箇所,校正);
            var 選んだ方式=Check("ReservedHashTyped","ReservedHashTyped","HashReservedTypedCalibrated");
            Assert.Equal(校正.ComparisonId,選んだ方式.CalibrationId);
            using(var 分離した対象=(DatabaseContainer)Activator.CreateInstance(型,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!){
                GeneratedDatabaseLoader.Load(分離した対象,生成結果.Tables,new CompositeJoinSeed(seed,hitsPerEight));
                var 隔離したクエリ=Assert.Single(分離した対象.Queries,項目=>項目.Name=="dbo.Matches");
                using var 実行プロファイラー=QueryProfiler.Begin();
                Assert.Equal(期待結果,ReadRows(隔離したクエリ,分離した対象));
                var 隔離した実行の判断=Assert.Single(実行プロファイラー.Complete().OptimizationDecisions!.Decisions,項目=>項目.Site==演算箇所);
                Assert.Equal(ノード.OptimizationOperatorId,隔離した実行の判断.OperatorId);
                Assert.Null(隔離した実行の判断.CalibrationId);
                Assert.Equal("Hash",隔離した実行の判断.ActualRoute);
                Assert.Equal("HashSwitchDisabled",隔離した実行の判断.Reason);
            }
            Assert.Equal(校正.ComparisonId,Check("ReservedHashTyped","ReservedHashTyped","HashReservedTypedCalibrated").CalibrationId);
            var 変更前=予算.MemoryBytes;
            OptimizationDecision 予約拒否;
            using(var 競合する処理=予算.ReserveMemory(予算.AvailableMemoryBytes-(予約バイト数-1))){
                var 使用中の容量=予算.MemoryBytes;
                予約拒否=Check("ReservedHashTyped","PrimaryKeyTyped","PrimaryKeyTypedHashReservationDenied");
                Assert.Equal(使用中の容量,予算.MemoryBytes);
            }
            Assert.Equal(変更前,予算.MemoryBytes);
            データベース.実行時の校正設定=new(1,49);
            Check("ReservedHashTyped","ReservedHashTyped","HashReservedTypedCalibrated");
            データベース.実行時の校正設定=new(2,50);
            var 省メモリ方式=Check("PrimaryKeyTyped","PrimaryKeyTyped","PrimaryKeyTypedCalibrated");
            Assert.Equal(2,省メモリ方式.CalibrationPolicyRevision);
            using(var 固定ハッシュ=ImportedJoinComparison.Begin(演算箇所,ImportedJoinComparisonMode.Hash)){
                Assert.Equal(期待結果,Rows());
                Assert.Equal(ImportedJoinLookupRoute.HashComparison,固定ハッシュ.ActualRoute);
            }
            var 遅い予約付きハッシュの校正=校正 with{HashMilliseconds=6,TypedComposite=new(7,予約バイト数,ハッシュの領域バイト数)};
            予算.結合校正を公開する(アセンブリ,演算箇所,遅い予約付きハッシュの校正);
            データベース.実行時の校正設定=new(3,10);
            var 許容遅延率を超えた結果=Check("Hash","Hash","HashCalibrated");
            Assert.Equal("ExceedsDelayTolerance",Assert.Single(許容遅延率を超えた結果.Candidates,
                候補=>候補.Route=="ReservedHashTyped").Reason);
            データベース.実行時の校正設定=new(4,20);
            Check("ReservedHashTyped","ReservedHashTyped","HashReservedTypedCalibrated");
            // 照合できた領域が予約量以下なら、省メモリ効果を仮定して遅い方式を選ばない。
            予算.結合校正を公開する(アセンブリ,演算箇所,遅い予約付きハッシュの校正 with{TypedComposite=new(7,予約バイト数,予約バイト数)});
            var 作業領域の削減がない場合=Check("Hash","Hash","HashCalibrated");
            Assert.Equal("WorkspaceSavingNotProven",Assert.Single(作業領域の削減がない場合.Candidates,
                候補=>候補.Route=="ReservedHashTyped").Reason);
            予算.結合校正を公開する(アセンブリ,演算箇所,校正 with{Input=入力 with{StoreRevision=入力.StoreRevision+1}});
            Check("Hash","Hash","HashCalibrationMismatch");
            予算.結合校正を公開する(typeof(OptimizationDecisionContracts).Assembly,演算箇所,校正);
            Check("Hash","Hash","HashSwitchDisabled");
            var 学習結果=DatabaseJoinBenchmark.Calibrate(クエリ,データベース,演算箇所,
                static 行=>JsonSerializer.SerializeToUtf8Bytes(行,行!.GetType()));
            Assert.Equal(期待結果.Length,学習結果.Rows);
            var 学習した校正=Assert.IsType<取り込み結合費用校正>(学習結果.専用校正の計測結果?.Profile);
            Assert.Equal(予約バイト数,学習した校正.TypedComposite?.ReservedBytes);
            Assert.Equal(ハッシュの領域バイト数,学習した校正.TypedComposite?.HashLookupPayloadBytes);
            Assert.Equal(6,学習結果.Trials.Count(試行=>試行.Iteration>0&&試行.Mode==ImportedJoinComparisonMode.ReservedHash&&試行.TypedCompositeProbe==true));
            Assert.Same(学習した校正,予算.公開済み結合校正?.箇所別の校正値[演算箇所]);
            データベース.実行時の校正設定=new(5,0);
            var 学習した型付き方式=Assert.IsType<型付き複合キー結合費用校正>(学習した校正.TypedComposite);
            var 最速時間=Math.Min(学習した校正.HashMilliseconds,Math.Min(学習した校正.PrimaryKeyMilliseconds,学習した型付き方式.ReservedMilliseconds));
            OptimizationDecision 学習した判断;
            if(学習した校正.PrimaryKeyMilliseconds==最速時間){
                学習した判断=Check("PrimaryKeyTyped","PrimaryKeyTyped","PrimaryKeyTypedCalibrated");
            }else if(学習した型付き方式.ReservedMilliseconds==最速時間){
                学習した判断=Check("ReservedHashTyped","ReservedHashTyped","HashReservedTypedCalibrated");
            }else{
                学習した判断=Check("Hash","Hash","HashCalibrated");
            }
            Assert.Equal(学習した校正.ComparisonId,学習した判断.CalibrationId);
            output.WriteLine(JsonSerializer.Serialize(new{Seed=seed,HitsPerEight=hitsPerEight,Rows=期待結果.Length,ReservedBytes=予約バイト数,HashLookupPayloadBytes=ハッシュの領域バイト数,
                Selected=選んだ方式.Reason,LowMemory=省メモリ方式.Reason,LowMemoryPolicyRevision=省メモリ方式.CalibrationPolicyRevision,
                LearnedRoute=学習した判断.ActualRoute,学習した校正.ComparisonId,学習した校正.Input,学習した校正.HashMilliseconds,
                PrimaryKeyTypedMilliseconds=学習した校正.PrimaryKeyMilliseconds,ReservedHashTypedMilliseconds=学習した型付き方式.ReservedMilliseconds,
                Trials=学習結果.Trials.Where(試行=>試行.Iteration>0).Select(試行=>new{
                    試行.ExecutionId,Mode=試行.Mode.ToString(),Route=試行.Route.ToString(),試行.Iteration,試行.Milliseconds,試行.TypedCompositeProbe
                }).ToArray()}));

            using var サービスプロバイダー=new ServiceCollection().AddLogging().BuildServiceProvider();
            await using var レンダラー=new HtmlRenderer(サービスプロバイダー,サービスプロバイダー.GetRequiredService<ILoggerFactory>());
            var マークアップ=await レンダラー.Dispatcher.InvokeAsync(async()=>{
                var 元の入力=System.Globalization.CultureInfo.CurrentUICulture;
                try{
                    System.Globalization.CultureInfo.CurrentUICulture=System.Globalization.CultureInfo.GetCultureInfo("ja-JP");
                    var 引数一覧=ParameterView.FromDictionary(new Dictionary<string,object?>{
                        ["記録"]=new OptimizationDecisionSnapshot(1,Guid.NewGuid(),[予約拒否,許容遅延率を超えた結果,作業領域の削減がない場合],0)
                    });
                    return WebUtility.HtmlDecode((await レンダラー.RenderComponentAsync<実行時の最適化判断>(引数一覧)).ToHtmlString());
                }finally{System.Globalization.CultureInfo.CurrentUICulture=元の入力;}
            });
            Assert.Contains("<dt>選んだ方式</dt><dd>型付き予約付きハッシュ結合</dd>",マークアップ);
            Assert.Contains("<dt>実際に使った方式</dt><dd>型付き主キー探索</dd>",マークアップ);
            Assert.Contains("ハッシュ結合の作業メモリを予約できなかったため、型付き主キー探索を実行しました。",マークアップ);
            Assert.Contains("最速の固定方式に対し、DB 設定の許容遅延率を超えています。",マークアップ);
            Assert.Contains("計測した作業領域から、省メモリ効果を確認できませんでした。",マークアップ);

            string[] Rows()=>ReadRows(クエリ,データベース);
            static string[] ReadRows(DatabaseQuery 入力元,DatabaseContainer DBインスタンス){
                using var 実行=入力元.Execute(DBインスタンス);
                return SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(実行.Value)).Cast<object>()
                    .Select(行=>JsonSerializer.Serialize(行,行.GetType())).ToArray();
            }
            OptimizationDecision Check(string 選択結果,string 実際の結果,string 理由){
                using var 実行プロファイラー=QueryProfiler.Begin();
                Assert.Equal(期待結果,Rows());
                var 判断=Assert.Single(実行プロファイラー.Complete().OptimizationDecisions!.Decisions,項目=>項目.Site==演算箇所);
                Assert.Equal(ノード.OptimizationOperatorId,判断.OperatorId);
                Assert.Equal(選択結果,判断.SelectedRoute);
                Assert.Equal(実際の結果,判断.ActualRoute);
                Assert.Equal(理由,判断.Reason);
                return 判断;
            }
        }finally{
            読み込みコンテキスト.Unload();
        }
    }

    [Fact]
    public async Task ManagerManualCalibrationPublishesTheRecordedJoinSelection(){
        var ルート=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"manual-api-"+Guid.NewGuid().ToString("N"));
        var 生成結果=GenerateCompositeJoinView();
        var 定義=new Definition("manual-api",生成結果.DatabaseName,DefinitionKind.Database,
            $"{生成結果.TypeNamespace}.{生成結果.DatabaseName}","",new("manual-api",生成結果.Files.Select(ファイル=>new SourceFile(ファイル.RelativePath,ファイル.Content)).ToArray(),[]));
        var 所有者=LocalOwnerIdentity.Capture().Account();
        using var ストア=ManagementStore.Initialize(ルート,"admin","TestPassword-123");
        using var サービス=new ManagementService(ストア,null,startAuditWorker:false);
        global::Management.Tests.NativeWorkflow.Publish(サービス,所有者,定義);
        var 公開済みの値=サービス.GetDefinition(所有者,定義.Id);
        const long 幅の広いキー=1L<<34;
        await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),Enumerable.Range(1,4)
            .Select(識別子=>new TableRowChange("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=識別子,MatchA=識別子%2+1,MatchB=幅の広いキー})))
            .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=1,B=幅の広いキー,Payload=11})))
            .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=2,B=幅の広いキー,Payload=22}))).ToArray()));
        Assert.False(サービス.校正設定を保存する(所有者,new("db:"+定義.Id,0,0){AutomaticCalibration=false}).AutomaticCalibration);
        var 要求=new ObjectExecutionRequest(定義.Database,"dbo.Matches",[],ExpectedVersion:公開済みの値.Version){ExpectedArtifactHash=公開済みの値.ArtifactHash};
        var 応答=await サービス.ExecuteObjectAsync(所有者,要求 with{Calibrate=true});
        var 計測校正=Assert.Single(応答.Value!.Value.GetProperty("operators").EnumerateArray());
        var 読取処理=await サービス.ExecuteObjectAsync(所有者,要求 with{MeasurementMode=ObjectExecutionMeasurementMode.Profiled});
        var 判断=Assert.Single(読取処理.Profile!.OptimizationDecisions!.Decisions,項目=>項目.Kind=="JoinLookup");
        Assert.NotNull(判断.CalibrationId);
        Assert.Equal(判断.CalibrationId,計測校正.GetProperty("calibrationId").GetString());
        Assert.Equal(判断.OperatorId,計測校正.GetProperty("operatorId").GetInt32());
        Assert.Equal(4,読取処理.Rows.Length);
        Assert.All(計測校正.GetProperty("comparison").GetProperty("trials").EnumerateArray(),試行=>
            Assert.True(試行.GetProperty("peakBudgetMemoryBytes").GetInt64()>=0));
        output.WriteLine(応答.Value.Value.GetRawText());

        global::Management.Tests.NativeWorkflow.Publish(サービス,所有者,定義 with{Source=定義.Source with{Revision="manual-api-v2"}},revision:1,version:1);
        var 再公開した版=サービス.GetDefinition(所有者,定義.Id);
        Assert.Equal(2,再公開した版.Version);
        Assert.NotEqual(公開済みの値.ArtifactHash,再公開した版.ArtifactHash);
        var 変更後=await サービス.ExecuteObjectAsync(所有者,要求 with{
            ExpectedVersion=再公開した版.Version,ExpectedArtifactHash=再公開した版.ArtifactHash,MeasurementMode=ObjectExecutionMeasurementMode.Profiled
        });
        Assert.Null(Assert.Single(変更後.Profile!.OptimizationDecisions!.Decisions,項目=>項目.Kind=="JoinLookup").CalibrationId);
        Assert.Equal(読取処理.Rows.Select(行=>行.GetRawText()).Order(),変更後.Rows.Select(行=>行.GetRawText()).Order());
        output.WriteLine(ManagementJson.Element(new{再公開した版.Version,Rows=変更後.Rows.Length,PreviousCalibrationId=判断.CalibrationId}).GetRawText());
    }

    [Fact]
    public async Task PublishedTypedJoinCalibrationKeepsOnlyVerifiedCurrentDataAcrossRestart(){
        var ルート=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"typed-join-job-"+Guid.NewGuid().ToString("N"));
        var 生成結果=GenerateCompositeJoinView();
        var 定義=new Definition("typed-join-job",生成結果.DatabaseName,DefinitionKind.Database,
            $"{生成結果.TypeNamespace}.{生成結果.DatabaseName}","",new("typed-join-job",生成結果.Files.Select(ファイル=>new SourceFile(ファイル.RelativePath,ファイル.Content)).ToArray(),[]));
        var 所有者=LocalOwnerIdentity.Capture().Account();
        var 要求=new ObjectExecutionRequest(定義.Database,"dbo.Matches",[],ExpectedVersion:1){MeasurementMode=ObjectExecutionMeasurementMode.Profiled};
        const long 幅の広いキーを使うか=1L<<34;
        公開結合校正試行 受理結果;
        using(var ストア=ManagementStore.Initialize(ルート,"admin","TestPassword-123"))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            global::Management.Tests.NativeWorkflow.Publish(サービス,所有者,定義);
            var 書込一覧=Enumerable.Range(1,96).Select(識別子=>new TableRowChange("dbo.LeftRows",TableRowChangeKind.Insert,
                Values:ManagementJson.Element(new{Id=識別子,MatchA=識別子%2+1,MatchB=幅の広いキーを使うか})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=1,B=幅の広いキーを使うか,Payload=11})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=2,B=幅の広いキーを使うか,Payload=22}))).ToArray();
            await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),書込一覧));
            Assert.Null((await Read(サービス)).Decision.CalibrationId);
            using(ストア.前景クエリの活動状態.前景クエリを始める()){
                Assert.Null(await サービス.公開結合校正を実行する(定義.Id,要求.ObjectId,TimeSpan.FromSeconds(20)));
            }
            受理結果=Assert.IsType<公開結合校正試行>(await サービス.公開結合校正を実行する(定義.Id,要求.ObjectId,TimeSpan.FromSeconds(20)));
            Assert.True(受理結果.State==公開結合校正の状態.検証済み,ManagementJson.Element(受理結果).GetRawText());
            var 照合結果=Assert.IsType<結合校正の検証結果>(受理結果.Verification);
            var 計測記録=Assert.IsType<結合校正の計測結果>(受理結果.Timing);
            Assert.Equal(96,照合結果.Rows);
            Assert.DoesNotContain(計測記録.Trials,試行=>試行.ExecutionId==照合結果.BaselineExecutionId||試行.ExecutionId==照合結果.SelectedExecutionId);
            Assert.Equal(18,計測記録.Trials.Count(試行=>試行.Iteration>0));
            Assert.Equal(計測記録.Profile!.ComparisonId,(await Read(サービス)).Decision.CalibrationId);
            Assert.Equal(受理結果.RunId,(await サービス.公開結合校正を実行する(定義.Id,要求.ObjectId,TimeSpan.FromSeconds(20)))?.RunId);
            output.WriteLine(ManagementJson.Element(受理結果).GetRawText());
        }
        using(var ストア=new ManagementStore(ルート))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            var 版=Assert.IsType<DefinitionVersion>(ストア.Read<DefinitionVersion>("active",定義.Id));
            var 保存済み設定=Assert.Single(ストア.公開結合校正の試行一覧を読む(版));
            Assert.Equal(受理結果.RunId,保存済み設定.RunId);
            Assert.Equal(受理結果.Target.OperatorId,保存済み設定.Target.OperatorId);
            Assert.Equal(受理結果.Timing!.Profile,保存済み設定.Timing?.Profile);
            Assert.Equal(受理結果.Verification,保存済み設定.Verification);
            var 復元結果=await Read(サービス);
            Assert.Equal(受理結果.Timing.Profile!.ComparisonId,復元結果.Decision.CalibrationId);
            Assert.Equal(受理結果.Verification!.ActualRoute.ToString(),復元結果.Decision.Reason);
            var 行=(await サービス.ReadRowsAsync(所有者,new(定義.Database,"dbo.RightRows"))).Rows[0];
            var 最初の値=行.Key.EnumerateObject().Single(プロパティ=>プロパティ.Name.Equals("A",StringComparison.OrdinalIgnoreCase)).Value.GetInt32();
            Assert.Equal(1,(await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),[
                new("dbo.RightRows",TableRowChangeKind.Replace,行.Key,行.Stamp,ManagementJson.Element(new{A=最初の値,B=幅の広いキーを使うか,Payload=110}))
            ]))).ChangedRows);
            var 変更後=await Read(サービス);
            Assert.Null(変更後.Decision.CalibrationId);
            Assert.Equal(復元結果.Rows.Length,変更後.Rows.Length);
            Assert.NotEqual(復元結果.Rows,変更後.Rows);
        }
        using(var ストア=new ManagementStore(ルート))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            Assert.Null((await Read(サービス)).Decision.CalibrationId);
            var 更新後の状態=Assert.IsType<公開結合校正試行>(await サービス.公開結合校正を実行する(定義.Id,要求.ObjectId,TimeSpan.FromSeconds(20)));
            Assert.True(更新後の状態.State==公開結合校正の状態.検証済み,ManagementJson.Element(更新後の状態).GetRawText());
            Assert.NotEqual(受理結果.RunId,更新後の状態.RunId);
            Assert.Equal(受理結果.Position!.WalId,更新後の状態.Position!.WalId);
            Assert.True(更新後の状態.Position.AppliedLsn>受理結果.Position.AppliedLsn);
            Assert.Equal(更新後の状態.Timing!.Profile!.ComparisonId,(await Read(サービス)).Decision.CalibrationId);
            var 履歴=Assert.IsType<公開結合校正試行>(ストア.Read<公開結合校正試行>(
                "published-join-calibration",受理結果.RunId.ToString("N")));
            Assert.Equal(受理結果.Verification,履歴.Verification);
            サービス.校正設定を保存する(所有者,new("db:"+定義.Id,0,5));
            var 設定変更後=await Read(サービス);
            Assert.Equal("HashCalibrationMismatch",設定変更後.Decision.Reason);
            Assert.Equal(96,設定変更後.Rows.Length);
            output.WriteLine(ManagementJson.Element(更新後の状態).GetRawText());
            var 新しい設定での結果=Assert.IsType<公開結合校正試行>(await サービス.公開結合校正を実行する(
                定義.Id,要求.ObjectId,TimeSpan.FromSeconds(20)));
            Assert.Equal(公開結合校正の状態.検証済み,新しい設定での結果.State);
            // 再起動時に前段の比較IDが欠ける管理記録を投入し、通常入口に反映しないことを確かめる。
            var メモリ予約=Assert.IsType<公開校正予約>(ストア.公開校正の予約を読む(定義.Id));
            Assert.True(ストア.公開結合校正の試行を保存する(メモリ予約,新しい設定での結果 with{
                RunId=Guid.NewGuid(),Round=2,EarlierComparisons=[new("missing-prior-site","missing-prior-comparison",null)]
            }));
        }
        using(var ストア=new ManagementStore(ルート))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            Assert.Null((await Read(サービス)).Decision.CalibrationId);
        }

        async Task<(OptimizationDecision Decision,string[] Rows)> Read(ManagementService 観測したサービス){
            var 応答=await 観測したサービス.ExecuteObjectAsync(所有者,要求);
            return (Assert.Single(応答.Profile!.OptimizationDecisions!.Decisions,項目=>項目.Kind=="JoinLookup"),
                応答.Rows.Select(比較する行=>比較する行.GetRawText()).ToArray());
        }
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("rows")]
    [InlineData("policy")]
    [InlineData("workspace-enough")]
    [InlineData("workspace-short")]
    public async Task PublishedTypedJoinCalibrationResumesOnlyTheMatchingCompletedTrials(string change){
        var ルート=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"typed-resume-"+Guid.NewGuid().ToString("N"));
        var 生成結果=GenerateCompositeJoinView();
        var 定義=new Definition("typed-resume",生成結果.DatabaseName,DefinitionKind.Database,
            $"{生成結果.TypeNamespace}.{生成結果.DatabaseName}","",new("typed-resume",生成結果.Files.Select(ファイル=>new SourceFile(ファイル.RelativePath,ファイル.Content)).ToArray(),[]));
        var 所有者=LocalOwnerIdentity.Capture().Account();
        var 要求=new ObjectExecutionRequest(定義.Database,"dbo.Matches",[],ExpectedVersion:1){MeasurementMode=ObjectExecutionMeasurementMode.Profiled};
        const long 幅の広いキーを使うか=1L<<34;
        公開結合校正試行 停止した結果;
        結合校正チェックポイント 保存済み設定;
        using(var ストア=ManagementStore.Initialize(ルート,"admin","TestPassword-123"))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            global::Management.Tests.NativeWorkflow.Publish(サービス,所有者,定義);
            await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),Enumerable.Range(1,4)
                .Select(識別子=>new TableRowChange("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=識別子,MatchA=識別子%2+1,MatchB=幅の広いキーを使うか})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=1,B=幅の広いキーを使うか,Payload=11})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=2,B=幅の広いキーを使うか,Payload=22}))).ToArray()));
            停止した結果=Assert.IsType<公開結合校正試行>(await サービス.公開結合校正を実行する(
                定義.Id,要求.ObjectId,TimeSpan.FromSeconds(20),定常試行の進捗を受け取る:(途中経過,トークン)=>{
                    if(途中経過.Trials.Length==5){
                        using var 前景処理=ストア.前景クエリの活動状態.前景クエリを始める();
                        Assert.True(トークン.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
                    }
                }));
            Assert.Equal(公開結合校正の状態.中断,停止した結果.State);
            Assert.Equal("ForegroundQuery",停止した結果.Reason);
            Assert.Null(停止した結果.Timing);
            Assert.Null(停止した結果.Verification);
            保存済み設定=Assert.IsType<結合校正チェックポイント>(停止した結果.Checkpoint);
            Assert.Equal(5,保存済み設定.Trials.Length);
            if(change is "workspace-enough" or "workspace-short"){
                var 空き容量=Math.Max(保存済み設定.ReservedBytes,保存済み設定.HashLookupPayloadBytes);
                if(change=="workspace-short"){空き容量--;}
                保存済み設定=保存済み設定 with{AvailableMemoryBytes=空き容量};
                var メモリ予約=Assert.IsType<公開校正予約>(ストア.公開校正の予約を読む(定義.Id));
                Assert.True(ストア.公開結合校正の試行を保存する(メモリ予約,停止した結果 with{Checkpoint=保存済み設定}));
            }
            Assert.Null(ストア.公開結合校正の試行を読む(停止した結果.Target));
            Assert.Equal(停止した結果.RunId,ストア.再開できる公開結合校正を読む(停止した結果.Target)?.RunId);
            Assert.Null((await Read(サービス)).Decision.CalibrationId);
        }
        using(var ストア=new ManagementStore(ルート))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            Assert.Equal(停止した結果.RunId,ストア.再開できる公開結合校正を読む(停止した結果.Target)?.RunId);
            Assert.Null((await Read(サービス)).Decision.CalibrationId);
            var 期待結果=new[]{11,11,22,22};
            if(change=="rows"){
                var 行=(await サービス.ReadRowsAsync(所有者,new(定義.Database,"dbo.RightRows"))).Rows[0];
                var 最初の値=行.Key.EnumerateObject().Single(プロパティ=>プロパティ.Name.Equals("A",StringComparison.OrdinalIgnoreCase)).Value.GetInt32();
                var 別の対象=33-最初の値*11;
                期待結果=[別の対象,別の対象,110,110];
                await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),[
                    new("dbo.RightRows",TableRowChangeKind.Replace,行.Key,行.Stamp,ManagementJson.Element(new{A=最初の値,B=幅の広いキーを使うか,Payload=110}))
                ]));
            }else if(change=="policy"){
                サービス.校正設定を保存する(所有者,new("db:"+定義.Id,0,10));
            }
            結合校正チェックポイント? 最初の新規校正=null;
            var 受理結果=Assert.IsType<公開結合校正試行>(await サービス.公開結合校正を実行する(
                定義.Id,要求.ObjectId,TimeSpan.FromSeconds(20),定常試行の進捗を受け取る:(途中経過,_)=>最初の新規校正??=途中経過));
            output.WriteLine(ManagementJson.Element(new{Change=change,Saved=保存済み設定,FirstFresh=最初の新規校正}).GetRawText());
            Assert.True(受理結果.State==公開結合校正の状態.検証済み,ManagementJson.Element(受理結果).GetRawText());
            Assert.NotEqual(停止した結果.RunId,受理結果.RunId);
            var 定常試行=受理結果.Timing!.Trials.Where(試行=>試行.Iteration>0).ToArray();
            Assert.Equal(18,定常試行.Length);
            Assert.Equal(18,定常試行.Select(試行=>試行.ExecutionId).Distinct().Count());
            if(change is "workspace-enough" or "workspace-short"){
                Assert.NotEqual(保存済み設定.AvailableMemoryBytes,Assert.IsType<結合校正チェックポイント>(最初の新規校正).AvailableMemoryBytes);
            }
            if(change is "unchanged" or "workspace-enough"){
                Assert.Equal(5,受理結果.ReusedSteadyTrials);
                Assert.Equal(停止した結果.RunId,受理結果.ResumedFromRunId);
                Assert.Equal(保存済み設定.Trials,定常試行.Take(5));
                Assert.Equal(保存済み設定.Position,受理結果.Position);
            }else{
                Assert.Equal(0,受理結果.ReusedSteadyTrials);
                Assert.Null(受理結果.ResumedFromRunId);
                Assert.Empty(定常試行.Select(試行=>試行.ExecutionId).Intersect(保存済み設定.Trials.Select(試行=>試行.ExecutionId)));
            }
            Assert.Null(ストア.再開できる公開結合校正を読む(停止した結果.Target));
            Assert.DoesNotContain(定常試行,項目=>項目.ExecutionId==受理結果.Verification!.BaselineExecutionId||
                項目.ExecutionId==受理結果.Verification.SelectedExecutionId);
            var 通常方式=await Read(サービス);
            Assert.Equal(期待結果,通常方式.Values);
            Assert.Equal(受理結果.Timing.Profile!.ComparisonId,通常方式.Decision.CalibrationId);
            output.WriteLine(ManagementJson.Element(new{Change=change,Interrupted=停止した結果,Accepted=受理結果,通常方式.Values,通常方式.Decision}).GetRawText());
        }

        async Task<(OptimizationDecision Decision,int[] Values)> Read(ManagementService 観測したサービス){
            var 結果=await 観測したサービス.ExecuteObjectAsync(所有者,要求);
            return (Assert.Single(結果.Profile!.OptimizationDecisions!.Decisions,項目=>項目.Kind=="JoinLookup"),
                結果.Rows.Select(比較する行=>比較する行.EnumerateObject().Single().Value.GetInt32()).Order().ToArray());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedTypedJoinCalibrationWorkerRunsAfterPublicationAndAfterRowChange(bool tableFunction){
        var ルート=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"typed-join-worker-"+Guid.NewGuid().ToString("N"));
        var 生成結果=GenerateCompositeJoinView();
        var ファイル一覧=生成結果.Files.Select(ファイル=>new SourceFile(ファイル.RelativePath,tableFunction?AsTableFunction(ファイル.Content):ファイル.Content)).ToArray();
        var 定義=new Definition("typed-join-worker",生成結果.DatabaseName,DefinitionKind.Database,
            $"{生成結果.TypeNamespace}.{生成結果.DatabaseName}","",new("typed-join-worker",ファイル一覧,[]));
        var 所有者=LocalOwnerIdentity.Capture().Account();
        using var ストア=ManagementStore.Initialize(ルート,"admin","TestPassword-123");
        using var サービス=new ManagementService(ストア,null,startAuditWorker:false);
        using var 期限=new CancellationTokenSource(TimeSpan.FromSeconds(75));
        サービス.公開結合校正ワーカーを開始する();
        DefinitionVersion 版;
        const long 幅の広いキーを使うか=1L<<34;
        using(ストア.前景クエリの活動状態.前景クエリを始める()){
            global::Management.Tests.NativeWorkflow.Publish(サービス,所有者,定義);
            await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),Enumerable.Range(1,32)
                .Select(識別子=>new TableRowChange("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=識別子,MatchA=1,MatchB=幅の広いキーを使うか})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=1,B=幅の広いキーを使うか,Payload=11}))).ToArray()),期限.Token);
            版=Assert.IsType<DefinitionVersion>(ストア.Read<DefinitionVersion>("active",定義.Id));
            Assert.Empty(ストア.公開結合校正の試行一覧を読む(版));
        }
        var 先頭=await VerifiedAfter(null);
        await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),[
            new("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=33,MatchA=1,MatchB=幅の広いキーを使うか}))
        ]),期限.Token);
        var 二番目=await VerifiedAfter(先頭.RunId);
        var 応答=await サービス.ExecuteObjectAsync(所有者,new(定義.Database,"dbo.Matches",[],ExpectedVersion:1){
            MeasurementMode=ObjectExecutionMeasurementMode.Profiled
        },期限.Token);
        var 判断=Assert.Single(応答.Profile!.OptimizationDecisions!.Decisions,項目=>項目.Kind=="JoinLookup");
        Assert.Equal("dbo.Matches",二番目.Target.ObjectId);
        Assert.Equal(二番目.Target.OperatorId,判断.OperatorId);
        Assert.Equal(二番目.Timing!.Profile!.ComparisonId,判断.CalibrationId);
        Assert.Equal(32,先頭.Verification!.Rows);
        Assert.Equal(33,二番目.Verification!.Rows);
        Assert.Equal(33,応答.Rows.Length);
        Assert.Single(応答.Rows.Select(行=>行.GetRawText()).Distinct(StringComparer.Ordinal));
        if(tableFunction){
            var 引数付きの計画一覧=サービス.QueryPlans(所有者,new(定義.Id,"dbo.MatchesWithArgument",ExpectedVersion:1)).Selection.Plans;
            Assert.Contains(引数付きの計画一覧.SelectMany(計画=>計画.Nodes),ノード=>
                ノード.Properties.GetValueOrDefault("OptimizationDecision.TypedCompositeCalibration")=="ReadSnapshot");
            Assert.Null(await サービス.公開結合校正を実行する(定義.Id,"dbo.MatchesWithArgument",TimeSpan.FromSeconds(2),期限.Token));
        }
        output.WriteLine(ManagementJson.Element(new{Initial=先頭,Updated=二番目,判断.CalibrationId,判断.ActualRoute}).GetRawText());

        static string AsTableFunction(string 本文){
            var 構成=new CSharpParseOptions(LanguageVersion.CSharp14);
            var ルート=CSharpSyntaxTree.ParseText(本文,構成).GetRoot();
            var ビュー=ルート.DescendantNodes().OfType<PropertyDeclarationSyntax>().SingleOrDefault(項目=>
                項目.Identifier.ValueText=="Matches"&&項目.Parent is ExtensionBlockDeclarationSyntax);
            if(ビュー?.Parent is not ExtensionBlockDeclarationSyntax 拡張メソッド||ビュー.ExpressionBody is null){return 本文;}
            var 式=ビュー.ExpressionBody.Expression;
            var 関数=SyntaxFactory.ParseMemberDeclaration($"public {ビュー.Type} Matches()=>{式};",options:構成)!;
            var 引数付きの定義=SyntaxFactory.ParseMemberDeclaration($"public {ビュー.Type} MatchesWithArgument(int unused)=>{式};",options:構成)!;
            return ルート.ReplaceNode(拡張メソッド,拡張メソッド.WithMembers(拡張メソッド.Members.Replace(ビュー,関数).Add(引数付きの定義))).ToFullString();
        }

        async Task<公開結合校正試行> VerifiedAfter(Guid? 直前の値){
            while(true){
                if(ストア.公開結合校正の試行一覧を読む(版).SingleOrDefault() is {State:公開結合校正の状態.検証済み} 試行記録&&試行記録.RunId!=直前の値){
                    return 試行記録;
                }
                await Task.Delay(100,期限.Token);
            }
        }
    }

    [Theory]
    [InlineData("runtime")]
    [InlineData("processor")]
    [InlineData("operating-system")]
    [InlineData("processor-affinity")]
    [InlineData("physical-storage")]
    public async Task PublishedTypedJoinCalibratesBothIndependentInputsInOrder(string changedDependency){
        if(changedDependency=="physical-storage"&&Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_RELOCATE_ROOT") is{} 移動先のルート){
            await this.VerifyRelocatedCalibrationStore(移動先のルート);
            return;
        }
        const string 結合枝="SELECT r.Payload FROM dbo.LeftRows l INNER JOIN dbo.RightRows r ON l.MatchB=r.B AND r.A=l.MatchA";
        var 生成結果=GenerateCompositeJoinView($"SELECT a.Payload FROM ({結合枝}) a INNER JOIN ({結合枝}) b ON a.Payload=b.Payload");
        var ルート=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"typed-independent-"+Guid.NewGuid().ToString("N"));
        var 定義=new Definition("typed-independent",生成結果.DatabaseName,DefinitionKind.Database,
            $"{生成結果.TypeNamespace}.{生成結果.DatabaseName}","",new("typed-independent",生成結果.Files.Select(ファイル=>new SourceFile(ファイル.RelativePath,ファイル.Content)).ToArray(),[]));
        var 判定型=Assert.Single(new RuntimeCompiler().GenerateSources(定義.Source),ファイル=>
            ファイル.Path.EndsWith("Statistics/Views/dbo/Matches.g.cs",StringComparison.Ordinal));
        Assert.Contains("SelectStrategy",判定型.Text);
        var 所有者=LocalOwnerIdentity.Capture().Account();
        using var 期限=new CancellationTokenSource(TimeSpan.FromSeconds(75));
        const long 幅の広いキーを使うか=1L<<34;
        Guid[] 実行一覧;
        var 不適格な実行ID=Guid.NewGuid();
        string[] 校正済み箇所;
        using(var ストア=ManagementStore.Initialize(ルート,"admin","TestPassword-123"))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            global::Management.Tests.NativeWorkflow.Publish(サービス,所有者,定義);
            var 計画一覧=サービス.QueryPlans(所有者,new(定義.Id,"dbo.Matches",ExpectedVersion:1)).Selection.Plans;
            var 校正対象ノード=計画一覧.SelectMany(計画=>計画.Nodes).Where(ノード=>ノード.Properties.ContainsKey("OptimizationDecision.TypedCompositeCalibration")).ToArray();
            Assert.Equal(2,校正対象ノード.Length);
            Assert.All(校正対象ノード,ノード=>Assert.Equal("global::"+生成結果.TypeNamespace+".Statistics.Views.dbo.Matches",
                ノード.Properties["OptimizationDecision.Selector"]));
            await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),Enumerable.Range(1,4)
                .Select(識別子=>new TableRowChange("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=識別子,MatchA=識別子%2+1,MatchB=幅の広いキーを使うか})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=1,B=幅の広いキーを使うか,Payload=11})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=2,B=幅の広いキーを使うか,Payload=22}))).ToArray()),期限.Token);
            var 版=Assert.IsType<DefinitionVersion>(ストア.Read<DefinitionVersion>("active",定義.Id));
            サービス.公開結合校正ワーカーを開始する();
            公開結合校正試行[] 試行履歴;
            while(true){
                試行履歴=ストア.公開結合校正の試行一覧を読む(版).OrderBy(項目=>項目.Round).ToArray();
                if(試行履歴.Length>=2){break;}
                await Task.Delay(100,期限.Token);
            }
            Assert.Equal([1,2],試行履歴.Select(項目=>項目.Round));
            Assert.All(試行履歴,項目=>Assert.True(項目.State==公開結合校正の状態.検証済み,ManagementJson.Element(項目).GetRawText()));
            Assert.Empty(試行履歴[0].EarlierComparisons);
            var 先頭=Assert.Single(試行履歴[1].EarlierComparisons);
            Assert.Equal(試行履歴[0].Target.Site,先頭.Site);
            Assert.Equal(試行履歴[0].Timing!.Profile!.ComparisonId,先頭.ComparisonId);
            実行一覧=試行履歴.Select(項目=>項目.RunId).ToArray();
            校正済み箇所=試行履歴.Select(項目=>項目.Target.Site).Order(StringComparer.Ordinal).ToArray();
            await Check(サービス,試行履歴);
        }
        using(var ストア=new ManagementStore(ルート))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            var 版=Assert.IsType<DefinitionVersion>(ストア.Read<DefinitionVersion>("active",定義.Id));
            var 試行履歴=ストア.公開結合校正の試行一覧を読む(版).OrderBy(項目=>項目.Round).ToArray();
            Assert.Equal(実行一覧,試行履歴.Select(項目=>項目.RunId));
            await Check(サービス,試行履歴);
            var メモリ予約=Assert.IsType<公開校正予約>(ストア.公開校正の予約を読む(定義.Id));
            var 直前の値=試行履歴[1] with{RunId=不適格な実行ID};
            if(changedDependency=="physical-storage"){
                var 校正位置=Assert.IsType<DB校正位置>(直前の値.Position);
                直前の値=直前の値 with{Position=校正位置 with{PhysicalStorageFingerprint=new string('0',64)}};
            }else{
                var 実行環境=直前の値.Environment;
                直前の値=直前の値 with{Environment=changedDependency switch{
                    "runtime"=>実行環境 with{Runtime="previous-runtime-fixture"},
                    "processor"=>実行環境 with{Processor="previous-processor-fixture"},
                    "operating-system"=>実行環境 with{OperatingSystem="previous-os-fixture"},
                    "processor-affinity"=>実行環境 with{Affinity=実行環境.Affinity is 1L?2L:1L},
                    _=>throw new ArgumentOutOfRangeException(nameof(changedDependency))
                }};
            }
            Assert.True(ストア.公開結合校正の試行を保存する(メモリ予約,直前の値));
        }
        using(var ストア=new ManagementStore(ルート))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            var 版=Assert.IsType<DefinitionVersion>(ストア.Read<DefinitionVersion>("active",定義.Id));
            var 試行履歴=ストア.公開結合校正の試行一覧を読む(版).OrderBy(項目=>項目.Round).ToArray();
            Assert.Equal([実行一覧[0],不適格な実行ID],試行履歴.Select(項目=>項目.RunId));
            var 変更前=await Check(サービス,[試行履歴[0]]);
            var 切替先=Assert.Single(変更前.Decisions,項目=>項目.Site==試行履歴[1].Target.Site);
            Assert.Null(切替先.CalibrationId);
            Assert.Equal("Hash",切替先.ActualRoute);
            サービス.公開結合校正ワーカーを開始する();
            while(true){
                試行履歴=ストア.公開結合校正の試行一覧を読む(版).OrderBy(項目=>項目.Round).ToArray();
                if(試行履歴 is [_,{State:公開結合校正の状態.検証済み} 二番目]&&二番目.RunId!=不適格な実行ID){break;}
                await Task.Delay(100,期限.Token);
            }
            Assert.Equal(実行一覧[0],試行履歴[0].RunId);
            Assert.NotEqual(実行一覧[1],試行履歴[1].RunId);
            Assert.Equal(試行履歴[0].Environment,試行履歴[1].Environment);
            Assert.Equal(試行履歴[0].Position,試行履歴[1].Position);
            Assert.Equal(試行履歴[0].Timing!.Profile!.ComparisonId,Assert.Single(試行履歴[1].EarlierComparisons).ComparisonId);
            await Check(サービス,試行履歴);
            output.WriteLine(ManagementJson.Element(new{ChangedDependency=changedDependency,IncompatibleRun=不適格な実行ID,
                Fallback=切替先,ReusedRun=試行履歴[0].RunId,RenewedRun=試行履歴[1].RunId}).GetRawText());
        }
        using var 再公開の期限=new CancellationTokenSource(TimeSpan.FromSeconds(75));
        using(var ストア=new ManagementStore(ルート))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            var 版=Assert.IsType<DefinitionVersion>(ストア.Read<DefinitionVersion>("active",定義.Id));
            var 更新した値=定義 with{Source=定義.Source with{Revision="2"}};
            global::Management.Tests.NativeWorkflow.Publish(サービス,所有者,更新した値,revision:1,version:1);
            var 再公開した版=サービス.GetDefinition(所有者,定義.Id);
            Assert.Equal(2,再公開した版.Version);
            Assert.NotEqual(版.ArtifactHash,再公開した版.ArtifactHash);
            await CheckRepublished(サービス);
        }
        using(var ストア=new ManagementStore(ルート))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            await CheckRepublished(サービス);
        }

        async Task CheckRepublished(ManagementService 観測したサービス){
            var 応答=await 観測したサービス.ExecuteObjectAsync(所有者,new(定義.Database,"dbo.Matches",[],ExpectedVersion:2){
                MeasurementMode=ObjectExecutionMeasurementMode.Profiled
            },再公開の期限.Token);
            Assert.Equal([11,11,11,11,22,22,22,22],応答.Rows.Select(行=>行.EnumerateObject().Single().Value.GetInt32()).Order());
            var 判断一覧=応答.Profile!.OptimizationDecisions!.Decisions.Where(項目=>校正済み箇所.Contains(項目.Site,StringComparer.Ordinal)).ToArray();
            Assert.Equal(校正済み箇所,判断一覧.Select(項目=>項目.Site).Order(StringComparer.Ordinal));
            Assert.All(判断一覧,項目=>Assert.Null(項目.CalibrationId));
            output.WriteLine(ManagementJson.Element(new{Version=2,Rows=応答.Rows.Length,Decisions=判断一覧}).GetRawText());
        }

        async Task<OptimizationDecisionSnapshot> Check(ManagementService 観測したサービス,公開結合校正試行[] 観測した試行履歴){
            var 応答=await 観測したサービス.ExecuteObjectAsync(所有者,new(定義.Database,"dbo.Matches",[],ExpectedVersion:1){
                MeasurementMode=ObjectExecutionMeasurementMode.Profiled
            },期限.Token);
            Assert.Equal([11,11,11,11,22,22,22,22],応答.Rows.Select(行=>行.EnumerateObject().Single().Value.GetInt32()).Order());
            var スナップショット=応答.Profile!.OptimizationDecisions!;
            foreach(var 試行記録 in 観測した試行履歴){
                var 実際の結果=Assert.Single(スナップショット.Decisions,項目=>項目.Kind=="JoinLookup"&&項目.Site==試行記録.Target.Site);
                Assert.Equal(試行記録.Target.OperatorId,実際の結果.OperatorId);
                Assert.Equal(試行記録.Timing!.Profile!.ComparisonId,実際の結果.CalibrationId);
                Assert.Equal(試行記録.Verification!.ActualRoute.ToString(),実際の結果.Reason);
                Assert.Equal(応答.Rows.Length,試行記録.Verification.Rows);
            }
            output.WriteLine(ManagementJson.Element(new{Attempts=観測した試行履歴,Execution=スナップショット}).GetRawText());
            return スナップショット;
        }
    }

    private async Task VerifyRelocatedCalibrationStore(string root){
        const string 定義ID="typed-relocated";
        const string オブジェクトID="dbo.Matches";
        var 所有者=LocalOwnerIdentity.Capture().Account();
        using var 期限=new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var 段階=Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_RELOCATE_PHASE");
        if(段階 is "publish" or "online"){
            var 生成結果=GenerateCompositeJoinView(includeUnrelatedStorage:true);
            var 定義=new Definition(定義ID,生成結果.DatabaseName,DefinitionKind.Database,
                $"{生成結果.TypeNamespace}.{生成結果.DatabaseName}","",new("typed-relocated",
                    生成結果.Files.Select(ファイル=>new SourceFile(ファイル.RelativePath,ファイル.Content)).ToArray(),[]));
            using var ストア=ManagementStore.Initialize(root,"admin","TestPassword-123");
            if(段階=="online"){
                var 表一覧=new Dictionary<string,string>(StringComparer.Ordinal){
                    ["dbo.RightRows"]=root+"-right",
                    ["dbo.UnrelatedRows"]=root+"-unrelated"
                };
                File.WriteAllText(Path.Combine(root,"table-storage.json"),
                    ManagementJson.Element(new Dictionary<string,Dictionary<string,string>>{{定義.Database,表一覧}}).GetRawText());
            }
            using var サービス=new ManagementService(ストア,null,startAuditWorker:false);
            global::Management.Tests.NativeWorkflow.Publish(サービス,所有者,定義);
            const long 幅の広いキーを使うか=1L<<34;
            await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),Enumerable.Range(1,4)
                .Select(比較する識別子=>new TableRowChange("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=比較する識別子,MatchA=比較する識別子%2+1,MatchB=幅の広いキーを使うか})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=1,B=幅の広いキーを使うか,Payload=11})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=2,B=幅の広いキーを使うか,Payload=22})))
                .Append(new("dbo.UnrelatedRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1}))).ToArray()),期限.Token);
            var 受理結果=Assert.IsType<公開結合校正試行>(await サービス.公開結合校正を実行する(定義ID,オブジェクトID,
                TimeSpan.FromSeconds(45),期限.Token));
            Assert.Equal(公開結合校正の状態.検証済み,受理結果.State);
            Assert.NotNull(受理結果.Position?.PhysicalStorageFingerprint);
            Assert.NotNull(受理結果.Position?.StorageScopeFingerprint);
            var 元の入力=await Read(サービス,定義.Database);
            Assert.Equal(受理結果.Timing!.Profile!.ComparisonId,元の入力.CalibrationId);
            output.WriteLine(ManagementJson.Element(new{Phase=段階,Attempt=受理結果,Decision=元の入力}).GetRawText());
            if(段階=="online"){
                await VerifyOnlineMoves(ストア,サービス,定義.Database,受理結果,元の入力);
            }
            return;
        }
        Assert.Contains(段階,new[]{"verify","verify-unrelated"});
        using(var ストア=new ManagementStore(root))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            var 版=Assert.IsType<DefinitionVersion>(ストア.Read<DefinitionVersion>("active",定義ID));
            var 元の入力=Assert.Single(ストア.公開結合校正の試行一覧を読む(版));
            var 元の校正位置=Assert.IsType<DB校正位置>(元の入力.Position);
            Assert.NotNull(元の校正位置.PhysicalStorageFingerprint);
            var 移動後=await Read(サービス,版.Definition.Database);
            if(段階=="verify-unrelated"){
                Assert.Equal(元の入力.Timing!.Profile!.ComparisonId,移動後.CalibrationId);
                output.WriteLine(ManagementJson.Element(new{Phase=段階,Attempt=元の入力,Decision=移動後}).GetRawText());
                return;
            }
            Assert.Null(移動後.CalibrationId);
            Assert.Equal("Hash",移動後.ActualRoute);
            サービス.公開結合校正ワーカーを開始する();
            公開結合校正試行 更新後の状態;
            while(true){
                if(ストア.公開結合校正の試行一覧を読む(版).SingleOrDefault() is{State:公開結合校正の状態.検証済み} 試行記録&&
                    試行記録.RunId!=元の入力.RunId){更新後の状態=試行記録;break;}
                await Task.Delay(100,期限.Token);
            }
            var 新しい校正位置=Assert.IsType<DB校正位置>(更新後の状態.Position);
            Assert.NotNull(新しい校正位置.PhysicalStorageFingerprint);
            Assert.NotEqual(元の校正位置.PhysicalStorageFingerprint,新しい校正位置.PhysicalStorageFingerprint);
            Assert.Equal(元の校正位置,新しい校正位置 with{PhysicalStorageFingerprint=元の校正位置.PhysicalStorageFingerprint});
            var 再校正後=await Read(サービス,版.Definition.Database);
            Assert.NotEqual(元の入力.Timing!.Profile!.ComparisonId,再校正後.CalibrationId);
            Assert.Equal(更新後の状態.Timing!.Profile!.ComparisonId,再校正後.CalibrationId);
            output.WriteLine(ManagementJson.Element(new{Phase=段階,Original=元の入力,Renewed=更新後の状態,AfterRelocation=移動後,AfterRecalibration=再校正後}).GetRawText());
        }

        async Task<OptimizationDecision> Read(ManagementService 観測したサービス,string データベース){
            var 結果=await 観測したサービス.ExecuteObjectAsync(所有者,new(データベース,オブジェクトID,[],ExpectedVersion:1){MeasurementMode=ObjectExecutionMeasurementMode.Profiled},期限.Token);
            Assert.Equal([11,11,22,22],結果.Rows.Select(行=>行.EnumerateObject().Single().Value.GetInt32()).Order());
            return Assert.Single(結果.Profile!.OptimizationDecisions!.Decisions,判断=>判断.Kind=="JoinLookup");
        }

        async Task VerifyOnlineMoves(ManagementStore 観測したストア,ManagementService 観測したサービス,string データベース,
            公開結合校正試行 観測した受理結果,OptimizationDecision 観測した元の入力){
            var 対象=Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_MOVE_VOLUME");
            Assert.False(string.IsNullOrEmpty(対象));
            var 移動元ボリューム=Path.GetPathRoot(root);
            Assert.NotNull(移動元ボリューム);
            var 移動元の物理ディスク=PhysicalDiskIdentity.Resolve(移動元ボリューム,stable:true);
            var 移動先の物理ディスク=PhysicalDiskIdentity.Resolve(対象!,stable:true);
            Assert.NotEmpty(Assert.IsAssignableFrom<IReadOnlySet<string>>(移動元の物理ディスク));
            Assert.NotEmpty(Assert.IsAssignableFrom<IReadOnlySet<string>>(移動先の物理ディスク));
            Assert.Empty(移動元の物理ディスク!.Intersect(移動先の物理ディスク!,StringComparer.Ordinal));
            var 版=観測したサービス.GetDefinition(所有者,定義ID);
            var 世代=Path.Combine(root,版.StoragePath);
            var 配置=Assert.IsType<TableStorageLayout>(TableStorage.Read(世代));
            PhysicalStoreMoveStatus 無関係な入力;
            PhysicalStoreMoveStatus 関連項目;
            OptimizationDecision 非依存表の変更後;
            OptimizationDecision 依存表の変更後;
            using(観測したストア.前景クエリの活動状態.前景クエリを始める()){
                観測したサービス.公開結合校正ワーカーを開始する();
                無関係な入力=await Move("dbo.UnrelatedRows");
                非依存表の変更後=await Read(観測したサービス,データベース);
                Assert.Equal(観測した元の入力.CalibrationId,非依存表の変更後.CalibrationId);
                Assert.Equal(観測した元の入力.ActualRoute,非依存表の変更後.ActualRoute);
                関連項目=await Move("dbo.RightRows");
                依存表の変更後=await Read(観測したサービス,データベース);
                Assert.Null(依存表の変更後.CalibrationId);
                Assert.Equal("Hash",依存表の変更後.ActualRoute);
            }
            公開結合校正試行 更新後の状態;
            while(true){
                if(観測したストア.公開結合校正の試行一覧を読む(版).SingleOrDefault() is{State:公開結合校正の状態.検証済み} 試行記録&&
                    試行記録.RunId!=観測した受理結果.RunId){更新後の状態=試行記録;break;}
                await Task.Delay(100,期限.Token);
            }
            var 変更前=Assert.IsType<DB校正位置>(観測した受理結果.Position);
            var 変更後=Assert.IsType<DB校正位置>(更新後の状態.Position);
            Assert.Equal(変更前.StorageScopeFingerprint,変更後.StorageScopeFingerprint);
            Assert.Equal(変更前.WalId,変更後.WalId);
            Assert.Equal(変更前.AppliedLsn,変更後.AppliedLsn);
            Assert.NotEqual(変更前.PlacementHash,変更後.PlacementHash);
            Assert.NotNull(変更後.PhysicalStorageFingerprint);
            Assert.NotEqual(変更前.PhysicalStorageFingerprint,変更後.PhysicalStorageFingerprint);
            var 呼び出した結果=await Read(観測したサービス,データベース);
            Assert.Equal(更新後の状態.Timing!.Profile!.ComparisonId,呼び出した結果.CalibrationId);
            Assert.NotEqual(観測した元の入力.CalibrationId,呼び出した結果.CalibrationId);
            Assert.Equal(更新後の状態.Target.OperatorId,呼び出した結果.OperatorId);
            Assert.Equal(更新後の状態.Verification!.ActualRoute.ToString(),呼び出した結果.Reason);
            output.WriteLine(ManagementJson.Element(new{Unrelated=無関係な入力,Related=関連項目,AfterUnrelated=非依存表の変更後,
                AfterRelated=依存表の変更後,Renewed=更新後の状態,Dispatched=呼び出した結果}).GetRawText());

            async Task<PhysicalStoreMoveStatus> Move(string 表){
                var 入力元=TableStorage.OpenDirectories(世代,配置.Id)![表];
                var 識別子=Guid.NewGuid();
                var 通知済みか=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                観測したストア.公開校正を予約したとき+=OnCalibrationQueued;
                try{
                    Assert.Equal("Pending",観測したサービス.StartStoreMove(所有者,new(識別子,定義ID,表,入力元,対象!,
                        ProfileEnvironment.Storage(対象!)),期限.Token).State);
                    while(true){
                        var 状態=Assert.Single(観測したサービス.ReadStoreMoves(所有者,期限.Token),項目=>項目.Id==識別子);
                        if(状態.State is "Succeeded" or "Failed"){
                            Assert.True(状態.State=="Succeeded",状態.Error);
                            Assert.Equal(状態.DestinationPath,TableStorage.OpenDirectories(世代,配置.Id)![表]);
                            await 通知済みか.Task.WaitAsync(期限.Token);
                            return 状態;
                        }
                        await Task.Delay(100,期限.Token);
                    }
                }finally{観測したストア.公開校正を予約したとき-=OnCalibrationQueued;}

                void OnCalibrationQueued(string 校正する識別子){
                    if(校正する識別子==定義ID){通知済みか.TrySetResult();}
                }
            }
        }
    }

    [Fact]
    public void PublishedCompositeJoinReservesOnlyAnExactPrimaryKey(){
        var 生成結果=GenerateCompositeJoinView();
        var 入力元一覧=生成結果.Files.Select(ファイル=>new NativeSourceFile(ファイル.RelativePath,ファイル.Content));
        var 公開成果物=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("reserved-composite-join",入力元一覧));
        Assert.True(!公開成果物.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,公開成果物.Diagnostics));
        using var アセンブリイメージ=new MemoryStream(公開成果物.AssemblyBytes.ToArray());
        var 計画一覧=ExecutionPlanDocument.Read(アセンブリイメージ);
        var ノード=Assert.Single(計画一覧.SelectMany(計画=>計画.Nodes),
            項目=>項目.Properties.GetValueOrDefault("OptimizationDecision.ReservedHash")=="ReadSnapshot");
        Assert.False(ノード.Properties.ContainsKey("OptimizationDecision.ReservedHashInt32"));
        var 演算箇所=ノード.Properties["OptimizationDecision.Site"];
        アセンブリイメージ.Position=0;
        var 読み込みコンテキスト=new AssemblyLoadContext(nameof(PublishedCompositeJoinReservesOnlyAnExactPrimaryKey),true);
        try{
            var アセンブリ=読み込みコンテキスト.LoadFromStream(アセンブリイメージ);
            var 型=アセンブリ.GetType(生成結果.TypeNamespace+"."+生成結果.DatabaseName,true)!;
            using var データベース=(DatabaseContainer)Activator.CreateInstance(型,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(データベース,生成結果.Tables,new CompositeJoinSeed());
            var クエリ=Assert.Single(データベース.Queries,項目=>項目.Name=="dbo.Matches");
            var 予算=データベース.ExecutionResources.Budget;
            var 基準方式=予算.MemoryBytes;
            var ハッシュ=Read(クエリ,ImportedJoinComparisonMode.Hash,ImportedJoinLookupRoute.HashComparison);
            Assert.Equal(new[]{11,11,17,22},ハッシュ.Rows.Order());
            Assert.Equal(ハッシュ.Rows,Read(クエリ,ImportedJoinComparisonMode.PrimaryKey,ImportedJoinLookupRoute.PrimaryKey).Rows);
            var 予約方式=Read(クエリ,ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved);
            Assert.Equal(ハッシュ.Rows,予約方式.Rows);
            Assert.Equal(ハッシュ.Rows,Read(クエリ,ImportedJoinComparisonMode.PrimaryKey,ImportedJoinLookupRoute.PrimaryKey,観測した型付きの結果:true).Rows);
            var 型付きの結果=Read(クエリ,ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved,観測した型付きの結果:true);
            Assert.Equal(ハッシュ.Rows,型付きの結果.Rows);
            Assert.Equal(予約方式.Held,型付きの結果.Held);
            var 必要量=Assert.IsType<long>(予約方式.Held);
            Assert.True(必要量>0);
            Assert.Equal(基準方式,予算.MemoryBytes);
            using(var 競合する予約=予算.ReserveMemory(予算.AvailableMemoryBytes-必要量)){
                var 使用中の容量=予算.MemoryBytes;
                var 完全一致=Read(クエリ,ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved,観測した型付きの結果:true);
                Assert.Equal(ハッシュ.Rows,完全一致.Rows);
                Assert.Equal(必要量,完全一致.Held);
                Assert.Equal(使用中の容量,予算.MemoryBytes);
            }
            Assert.Equal(基準方式,予算.MemoryBytes);
            using(var 競合する予約=予算.ReserveMemory(予算.AvailableMemoryBytes-(必要量-1))){
                var 使用中の容量=予算.MemoryBytes;
                var 拒否されたか=Read(クエリ,ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied,観測した型付きの結果:true);
                Assert.Equal(ハッシュ.Rows,拒否されたか.Rows);
                Assert.Null(拒否されたか.Held);
                Assert.Equal(使用中の容量,予算.MemoryBytes);
            }
            Assert.Equal(基準方式,予算.MemoryBytes);
            using(var 方式比較=ImportedJoinComparison.比較計測を開始する(演算箇所,ImportedJoinComparisonMode.ReservedHash,校正入力を計測するか:false,型付き複合キー探索を使うか:true)){
                using var 実行=クエリ.Execute(データベース);
                using var 行一覧=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(実行.Value)).Cast<object>().GetEnumerator();
                Assert.True(行一覧.MoveNext());
                Assert.Equal(ImportedJoinLookupRoute.HashReserved,方式比較.ActualRoute);
                Assert.True(方式比較.型付き複合キー探索を使ったか);
                Assert.Equal(基準方式+必要量,予算.MemoryBytes);
            }
            Assert.Equal(基準方式,予算.MemoryBytes);
            foreach(var 名前 in new[]{"dbo.PartialMatch","dbo.WidenedMatch"}){
                var 別の対象=Assert.Single(データベース.Queries,項目=>項目.Name==名前);
                using var 実行=別の対象.Execute(データベース);
                Assert.NotEmpty(SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(実行.Value)).Cast<object>());
            }
            output.WriteLine(JsonSerializer.Serialize(new{
                OperatorId=ノード.OptimizationOperatorId,Rows=ハッシュ.Rows,予約方式.Held,ExactBudget=必要量,DeniedBudget=必要量-1,InputRows=8,BuildRows=4,
                PairOrder=new[]{"B","A"},PrimaryKeyOrder=new[]{"A","B"},
                ComparedRoutes=new[]{"HashComparison","PrimaryKey","HashReserved","PrimaryKeyHashReservationDenied"}
            }));
            var 比較要求=typeof(DatabaseJoinBenchmark).GetMethod("予約付きハッシュを比較する",
                global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic)!;
            Func<object?,ReadOnlyMemory<byte>> 符号化=行=>JsonSerializer.SerializeToUtf8Bytes(行,行!.GetType());
            var JSON本文=new JsonSerializerOptions();
            JSON本文.Converters.Add(new global::System.Text.Json.Serialization.JsonStringEnumConverter());
            foreach(var (シード,命中数) in new[]{(17,7),(29,2)}){
                using var 結合負荷=(DatabaseContainer)Activator.CreateInstance(型,[DatabaseContainerOptions.InMemory with{
                    RecordSerialization=DatabaseRecordSerialization.CanonicalV1
                }])!;
                GeneratedDatabaseLoader.Load(結合負荷,生成結果.Tables,new CompositeJoinSeed(シード,命中数));
                var 対象=Assert.Single(結合負荷.Queries,項目=>項目.Name=="dbo.Matches");
                var 比較計測=Assert.IsType<DatabaseJoinBenchmarkResult>(CompiledFixtureCall.Invoke(比較要求,null,
                    [対象,結合負荷,演算箇所,符号化,CancellationToken.None]));
                Assert.Equal(512*命中数,比較計測.Rows);
                foreach(var (方式,経路) in new[]{
                    (ImportedJoinComparisonMode.Hash,ImportedJoinLookupRoute.HashComparison),
                    (ImportedJoinComparisonMode.PrimaryKey,ImportedJoinLookupRoute.PrimaryKey),
                    (ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved)
                }){
                    var 試行一覧=比較計測.Trials.Where(試行=>試行.Mode==方式).ToArray();
                    Assert.Single(試行一覧,試行=>試行.Iteration==0);
                    Assert.True(試行一覧.Count(試行=>試行.Iteration>0)>=6);
                    Assert.All(試行一覧,試行=>{
                        Assert.Equal(経路,試行.Route);
                        Assert.Equal(ノード.OptimizationOperatorId,試行.OperatorId);
                    });
                }
                var 段階一覧=Assert.IsType<JoinLookupStageObservation[]>(比較計測.探索段階の観測記録);
                Assert.Equal(21,段階一覧.Length);
                Assert.All(段階一覧,項目=>{
                    Assert.Equal(ノード.OptimizationOperatorId,項目.OperatorId);
                    Assert.Equal(比較計測.Rows,項目.Rows);
                    Assert.DoesNotContain(比較計測.Trials,試行=>試行.ExecutionId==項目.ExecutionId);
                    if(項目.Mode=="PrimaryKey"){
                        Assert.Null(項目.LookupArrayPayloadBytes);
                    }else{
                        Assert.True(Assert.IsType<long>(項目.LookupArrayPayloadBytes)>0);
                    }
                });
                output.WriteLine(JsonSerializer.Serialize(new{
                    Seed=シード,HitsPerEight=命中数,InputRows=4096,BuildRows=64,比較計測.Rows,比較計測.Trials,
                    Stages=段階一覧,Basis=比較計測.専用校正の計測結果
                },JSON本文));
            }

            (int[] Rows,long? Held) Read(DatabaseQuery 観測した対象,ImportedJoinComparisonMode 観測した方式,ImportedJoinLookupRoute 観測した経路,bool 観測した型付きの結果=false){
                using var 方式比較=ImportedJoinComparison.比較計測を開始する(演算箇所,観測した方式,校正入力を計測するか:false,探索表構築を計測するか:true,
                    型付き複合キー探索を使うか:観測した型付きの結果);
                using var 実行=観測した対象.Execute(データベース);
                var 観測した行一覧=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(実行.Value)).Cast<object>()
                    .Select(行=>JsonSerializer.SerializeToElement(行,行.GetType()).GetProperty("Payload").GetInt32()).ToArray();
                Assert.Equal(観測した経路,方式比較.ActualRoute);
                Assert.Equal(ノード.OptimizationOperatorId,方式比較.実行した演算ID);
                Assert.Equal(観測した型付きの結果,方式比較.型付き複合キー探索を使ったか);
                return (観測した行一覧,方式比較.予約付きハッシュの予約バイト数);
            }
        }finally{
            読み込みコンテキスト.Unload();
        }
    }

    [Fact]
    public void PublishedJoinDoesNotOfferInt32LookupForA64BitKey(){
        var 生成結果=GenerateTwoJoinView(wideKeys:true);
        var 入力元一覧=生成結果.Files.Select(ファイル=>new NativeSourceFile(ファイル.RelativePath,ファイル.Content));
        var 公開成果物=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("reserved-join-int64",入力元一覧));
        Assert.True(!公開成果物.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,公開成果物.Diagnostics));
        using var アセンブリイメージ=new MemoryStream(公開成果物.AssemblyBytes.ToArray());
        var ノード一覧=ExecutionPlanDocument.Read(アセンブリイメージ).SelectMany(計画=>計画.Nodes).ToArray();
        Assert.Contains(ノード一覧,項目=>項目.Properties.GetValueOrDefault("OptimizationDecision.ReservedHash")=="ReadSnapshot");
        Assert.DoesNotContain(ノード一覧,項目=>項目.Properties.ContainsKey("OptimizationDecision.ReservedHashInt32"));
    }

    [Fact]
    public void ResidentJoinModelSelectsReservedHashAndRecordsReservationDenial(){
        var 生成結果=GenerateTwoJoinView();
        var 入力元=生成結果.Files.Select(ファイル=>new NativeSourceFile(ファイル.RelativePath,ファイル.Content));
        var 公開成果物=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("resident-hash-join",入力元));
        Assert.True(!公開成果物.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,公開成果物.Diagnostics));
        using var アセンブリイメージ=new MemoryStream(公開成果物.AssemblyBytes.ToArray());
        var ノード=Assert.Single(ExecutionPlanDocument.Read(アセンブリイメージ).SelectMany(計画=>計画.Nodes),
            項目=>項目.Properties.GetValueOrDefault("OptimizationDecision.ResidentModel")=="ResidentInt32");
        Assert.Equal("ReadSnapshot",ノード.Properties.GetValueOrDefault("OptimizationDecision.ResidentReservedHashInt32"));
        var 演算箇所=ノード.Properties["OptimizationDecision.Site"];
        アセンブリイメージ.Position=0;
        var 読み込みコンテキスト=new AssemblyLoadContext(nameof(ResidentJoinModelSelectsReservedHashAndRecordsReservationDenial),true);
        try{
            var アセンブリ=読み込みコンテキスト.LoadFromStream(アセンブリイメージ);
            var 型=アセンブリ.GetType(生成結果.TypeNamespace+"."+生成結果.DatabaseName,true)!;
            // 採否を測る試行とは別に、任意のマシンで予約と失敗経路を検証できる単価を使う。
            var 予約の試験条件=new ResidentJoinKernelProfile(Guid.NewGuid(),ProfileEvidence.Current.LibraryVersion,Environment.ProcessorCount,0,[],
                [new(64,100,10,10,700,500){NullLiftedOrdinaryHash=new(10000,100,100),ReservedInt32Hash=new(20000,200,200)}]);
            var 通常ハッシュ用の校正=予約の試験条件 with{ComparisonId=Guid.NewGuid(),Anchors=[予約の試験条件.Anchors[0] with{
                NullLiftedOrdinaryHash=new(50,1,1)
            }]};
            var 整数用の校正=予約の試験条件 with{ComparisonId=Guid.NewGuid(),Anchors=[予約の試験条件.Anchors[0] with{
                ReservedInt32Hash=new(20,1,1)
            }]};
            var 比較要求=typeof(DatabaseJoinBenchmark).GetMethod("整数の予約付きハッシュを比較する",
                global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic)!;
            Func<object?,ReadOnlyMemory<byte>> 符号化=行=>JsonSerializer.SerializeToUtf8Bytes(行,行!.GetType());
            var 計測のJSON設定=new JsonSerializerOptions();
            計測のJSON設定.Converters.Add(new global::System.Text.Json.Serialization.JsonStringEnumConverter());
            var 新規校正一覧=new Dictionary<int,(ResidentJoinKernelProfile Profile,ResidentJoinDecision Decision,ImportedJoinLookupRoute Route)>();
            foreach(var (シード,八件あたりの命中数,外側行数) in new[]{(17,7,4096),(29,2,4096),(43,4,64),(47,4,128),(53,4,256)}){
                using var データベース=(DatabaseContainer)Activator.CreateInstance(型,[DatabaseContainerOptions.InMemory with{
                    RecordSerialization=DatabaseRecordSerialization.CanonicalV1
                }])!;
                GeneratedDatabaseLoader.Load(データベース,生成結果.Tables,new ResidentModelSeed(シード,八件あたりの命中数,外側行数));
                var クエリ=Assert.Single(データベース.Queries,項目=>項目.Name=="dbo.Matches");
                var 予算=データベース.ExecutionResources.Budget;
                var 基準方式=予算.MemoryBytes;
                string[] 期待結果;
                using(var 固定方式=ImportedJoinComparison.Begin(演算箇所,ImportedJoinComparisonMode.Hash)){
                    期待結果=ReadRows();
                    Assert.Equal(ImportedJoinLookupRoute.HashComparison,固定方式.ActualRoute);
                }
                Assert.Equal(外側行数/8*八件あたりの命中数,期待結果.Length);
                var 確保済みの領域=Check(予約の試験条件,"ReservedHash",ImportedJoinLookupRoute.HashReserved);
                Assert.True(確保済みの領域>0);
                Assert.Equal(確保済みの領域,Check(整数用の校正,"ReservedHashInt32",ImportedJoinLookupRoute.HashReservedInt32));
                Assert.Equal(基準方式,予算.MemoryBytes);
                using(var 競合する予約=予算.ReserveMemory(予算.AvailableMemoryBytes-確保済みの領域!.Value/2)){
                    var 使用中の容量=予算.MemoryBytes;
                    Assert.Null(Check(予約の試験条件,"ReservedHash",ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied));
                    Assert.Null(Check(整数用の校正,"ReservedHashInt32",ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied));
                    Assert.Equal(使用中の容量,予算.MemoryBytes);
                }
                Assert.Equal(基準方式,予算.MemoryBytes);
                using(var 方式選択=ImportedJoinComparison.比較計測を開始する(演算箇所,ImportedJoinComparisonMode.ResidentModel,
                    校正入力を計測するか:false,常駐結合の校正:通常ハッシュ用の校正)){
                    Assert.Equal(期待結果,ReadRows());
                    Assert.Equal("Hash",方式選択.常駐結合の判断?.SelectedRoute);
                    Assert.Equal(ノード.OptimizationOperatorId,方式選択.実行した演算ID);
                    Assert.Equal(ImportedJoinLookupRoute.HashResidentModel,方式選択.ActualRoute);
                    Assert.Null(方式選択.予約付きハッシュの予約バイト数);
                }
                Assert.Equal(基準方式,予算.MemoryBytes);

                var 計時結果=Assert.IsType<DatabaseJoinBenchmarkResult>(CompiledFixtureCall.Invoke(比較要求,null,
                    [クエリ,データベース,演算箇所,符号化,true,CancellationToken.None,null]));
                Assert.Equal(期待結果.Length,計時結果.Rows);
                Assert.Equal(105,計時結果.Trials.Length);
                var 整数用の試行一覧=計時結果.Trials.Where(試行=>試行.Mode==ImportedJoinComparisonMode.ReservedHashInt32).ToArray();
                Assert.Equal(15,整数用の試行一覧.Length);
                Assert.All(整数用の試行一覧,試行=>{
                    Assert.Equal(ノード.OptimizationOperatorId,試行.OperatorId);
                    Assert.Equal(ImportedJoinLookupRoute.HashReservedInt32,試行.Route);
                    Assert.Equal(確保済みの領域,試行.ReservedMemoryBytes);
                });
                Assert.All(計時結果.Trials.Where(試行=>試行.Mode==ImportedJoinComparisonMode.ResidentModel),試行=>{
                    Assert.Equal(ノード.OptimizationOperatorId,試行.OperatorId);
                    var 判断=Assert.IsType<ResidentJoinDecision>(試行.ResidentDecision);
                    Assert.Equal(ExpectedModelRoute(判断),試行.Route);
                    Assert.Equal(true,判断.NullLiftedKey);
                    long? 期待する予約量=null;
                    if(判断.SelectedRoute is "ReservedHash" or "ReservedHashInt32"){期待する予約量=確保済みの領域;}
                    Assert.Equal(期待する予約量,試行.ReservedMemoryBytes);
                    Assert.NotNull(判断.OrdinaryHashHitMilliseconds);
                    Assert.NotNull(判断.OrdinaryHashMissMilliseconds);
                    Assert.Equal(true,判断.SupportsInt32Hash);
                    Assert.NotNull(判断.ReservedInt32HashHitMilliseconds);
                    Assert.NotNull(判断.ReservedInt32HashMissMilliseconds);
                });
                Assert.Equal(基準方式,予算.MemoryBytes);
                var 計測校正=Assert.IsType<結合校正の計測結果>(計時結果.専用校正の計測結果);
                var 探索段階一覧=Assert.IsType<JoinLookupStageObservation[]>(計時結果.探索段階の観測記録);
                CheckLookupStageObservations(探索段階一覧,ノード.OptimizationOperatorId,計時結果.Rows,計時結果.Trials.Select(試行=>試行.ExecutionId));
                if(外側行数==4096){
                    var モデル=計時結果.Trials.First(試行=>試行.Mode==ImportedJoinComparisonMode.ResidentModel);
                    新規校正一覧.Add(シード,(計時結果.常駐結合の基礎計測結果!,モデル.ResidentDecision!,モデル.Route));
                }
                output.WriteLine(JsonSerializer.Serialize(new{
                    Seed=シード,HitShare=八件あたりの命中数/8.0,OuterRows=外側行数,計時結果.Rows,OperatorId=ノード.OptimizationOperatorId,
                    Basis=計時結果.常駐結合の基礎計測結果,TimingTrials=計時結果.Trials,
                    DedicatedTrainingTrials=計測校正.Trials,DedicatedTrainingMilliseconds=計測校正.ElapsedMilliseconds,
                    LookupStageObservations=探索段階一覧
                },計測のJSON設定));

                long? Check(ResidentJoinKernelProfile 校正値,string 期待する選択,ImportedJoinLookupRoute 期待する経路){
                    using var 方式選択=ImportedJoinComparison.比較計測を開始する(演算箇所,ImportedJoinComparisonMode.ResidentModel,
                        校正入力を計測するか:false,常駐結合の校正:校正値);
                    using var 実行プロファイラー=QueryProfiler.Begin();
                    Assert.Equal(期待結果,ReadRows());
                    var 判断=Assert.IsType<ResidentJoinDecision>(方式選択.常駐結合の判断);
                    Assert.Equal(校正値.ComparisonId,判断.ComparisonId);
                    Assert.Equal(期待する選択,判断.SelectedRoute);
                    Assert.Equal(外側行数,判断.OuterRows);
                    Assert.Equal(64L,判断.InnerRows);
                    Assert.Equal(ノード.OptimizationOperatorId,方式選択.実行した演算ID);
                    Assert.Equal(期待する経路,方式選択.ActualRoute);
                    var 記録済みの判断=Assert.Single(実行プロファイラー.Complete().OptimizationDecisions!.Decisions,値=>値.OperatorId==ノード.OptimizationOperatorId);
                    Assert.Equal(期待する選択,記録済みの判断.SelectedRoute);
                    Assert.Equal(校正値.ComparisonId.ToString("D"),記録済みの判断.CalibrationId);
                    Assert.Equal(期待する経路.ToString(),記録済みの判断.Reason);
                    if(期待する経路 is ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied){
                        Assert.Equal("PrimaryKey",記録済みの判断.ActualRoute);
                        Assert.Equal("Excluded",Assert.Single(記録済みの判断.Candidates,値=>値.Route==期待する選択).Status);
                    }
                    Assert.Equal(8,記録済みの判断.Calibration!.Count(比較する値=>比較する値.Evidence=="Estimated"));
                    output.WriteLine(JsonSerializer.Serialize(new{
                        Seed=シード,ResultRows=期待結果.Length,Node=ノード.Id,OperatorId=ノード.OptimizationOperatorId,
                        Basis="SyntheticReservationContract",Decision=判断,ActualRoute=期待する経路.ToString(),ReservedBytes=方式選択.予約付きハッシュの予約バイト数
                    }));
                    return 方式選択.予約付きハッシュの予約バイト数;
                }

                string[] ReadRows(){
                    using var 実行=クエリ.Execute(データベース);
                    return SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(実行.Value)).Cast<object>()
                        .Select(行=>JsonSerializer.Serialize(行,行.GetType())).ToArray();
                }
            }
            foreach(var (元のシード,対象のシード,八件あたりの命中数) in new[]{(17,29,2),(29,17,7)}){
                using var データベース=(DatabaseContainer)Activator.CreateInstance(型,[DatabaseContainerOptions.InMemory with{
                    RecordSerialization=DatabaseRecordSerialization.CanonicalV1
                }])!;
                GeneratedDatabaseLoader.Load(データベース,生成結果.Tables,new ResidentModelSeed(対象のシード,八件あたりの命中数));
                var クエリ=Assert.Single(データベース.Queries,項目=>項目.Name=="dbo.Matches");
                var 元の校正値=新規校正一覧[元のシード];
                var 計時結果=Assert.IsType<DatabaseJoinBenchmarkResult>(CompiledFixtureCall.Invoke(比較要求,null,
                    [クエリ,データベース,演算箇所,符号化,true,CancellationToken.None,元の校正値.Profile]));
                Assert.Same(元の校正値.Profile,計時結果.常駐結合の基礎計測結果);
                Assert.Equal(512*八件あたりの命中数,計時結果.Rows);
                Assert.Equal(105,計時結果.Trials.Length);
                Assert.All(計時結果.Trials.Where(試行=>試行.Mode==ImportedJoinComparisonMode.ResidentModel),試行=>{
                    Assert.Equal(元の校正値.Decision,試行.ResidentDecision);
                    Assert.Equal(元の校正値.Route,試行.Route);
                    Assert.Equal(ノード.OptimizationOperatorId,試行.OperatorId);
                });
                output.WriteLine(JsonSerializer.Serialize(new{
                    SharedBasisSourceSeed=元のシード,TargetSeed=対象のシード,計時結果.Rows,OperatorId=ノード.OptimizationOperatorId,
                    Basis=元の校正値.Profile.ComparisonId,Decision=元の校正値.Decision,Route=元の校正値.Route,
                    SharedBasisTimingTrials=計時結果.Trials
                },計測のJSON設定));
            }
            var 中央位置=アセンブリ.GetType(生成結果.TypeNamespace+".Tables.dbo.MiddleRows",true)!;
            var キー=中央位置.GetProperty("Key")!.PropertyType;
            var 主キー探索を計測するか=typeof(OptimizationDecisionContracts).GetMethod(nameof(MeasureReservedProbeKey),
                global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic)!.MakeGenericMethod(キー);
            var 主キー探索の試行一覧=Assert.IsType<ReservedLookupKeyProbe[]>(主キー探索を計測するか.Invoke(null,[]));
            output.WriteLine(JsonSerializer.Serialize(new{GeneratedKey=キー.FullName,GeneratedKeyProbeTrials=主キー探索の試行一覧}));
        }finally{
            読み込みコンテキスト.Unload();
        }
    }

    private static ImportedJoinLookupRoute ExpectedModelRoute(ResidentJoinDecision decision)=>decision.SelectedRoute switch{
        "Hash"=>ImportedJoinLookupRoute.HashResidentModel,
        "ReservedHash"=>ImportedJoinLookupRoute.HashReserved,
        "ReservedHashInt32"=>ImportedJoinLookupRoute.HashReservedInt32,
        "PrimaryKey"=>ImportedJoinLookupRoute.PrimaryKeyResidentModel,
        null=>ImportedJoinLookupRoute.HashResidentModelUnavailable,
        _=>throw new InvalidOperationException(decision.SelectedRoute)
    };

    private sealed record ReservedLookupKeyProbe(int Seed,int HitsPerEight,int Iteration,string KeyRepresentation,int Operations,double Milliseconds);

    private static ReservedLookupKeyProbe[] MeasureReservedProbeKey<TKey>() where TKey:struct{
        const int 右側の行=64,演算一覧=65536;
        // コンストラクターの時間は除き、同じ参照先を探索する型だけを変える。
        var 直接探索キー=Enumerable.Range(1,右側の行*2).ToArray();
        var 生成されたキー=直接探索キー.Select(比較する識別子=>(TKey)Activator.CreateInstance(typeof(TKey),比較する識別子)!).ToArray();
        var 予算=new ResourceBudget(1<<20,0);
        using var 生成結果=Assert.IsType<global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,int>>(
            global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,int>.TryCreate(比較する識別子=>生成されたキー[比較する識別子-1],右側の行,予算,out _));
        using var 直接方式=Assert.IsType<global::Seamless.Linq.ReservedPrimaryKeyLookup<int,int>>(
            global::Seamless.Linq.ReservedPrimaryKeyLookup<int,int>.TryCreate(static 比較する識別子=>比較する識別子,右側の行,予算,out _));
        for(var 識別子=1;識別子<=右側の行;識別子++){
            生成結果.Add(識別子);
            直接方式.Add(識別子);
        }
        var 結果=new List<ReservedLookupKeyProbe>();
        foreach(var (シード,八件あたりの命中数) in new[]{(17,7),(29,2)}){
            var 添字一覧=new int[演算一覧];
            for(var 位置=0;位置<添字一覧.Length;位置++){
                var 混在する入力=位置*17+シード;
                var オフセット=(混在する入力&7)<八件あたりの命中数?0:右側の行;
                添字一覧[位置]=(混在する入力&(右側の行-1))+オフセット;
            }
            for(var 反復番号=0;反復番号<=6;反復番号++){
                if(反復番号%2==0){
                    Run(生成結果,生成されたキー,"Generated");
                    Run(直接方式,直接探索キー,"DirectInt32");
                }else{
                    Run(直接方式,直接探索キー,"DirectInt32");
                    Run(生成結果,生成されたキー,"Generated");
                }

                void Run<T>(global::Seamless.Linq.ReservedPrimaryKeyLookup<T,int> 探索表,T[] キー一覧,string 表現) where T:notnull{
                    var 一致した行=0;
                    var 開始時刻=Stopwatch.GetTimestamp();
                    foreach(var 位置 in 添字一覧){
                        if(探索表.TryGetValue(キー一覧[位置],out var 識別子)&&識別子==位置+1){一致した行++;}
                    }
                    var 所要時間=Stopwatch.GetElapsedTime(開始時刻).TotalMilliseconds;
                    Assert.Equal(演算一覧/8*八件あたりの命中数,一致した行);
                    結果.Add(new(シード,八件あたりの命中数,反復番号,表現,演算一覧,所要時間));
                }
            }
        }
        return 結果.ToArray();
    }

    private static void CheckLookupStageObservations(JoinLookupStageObservation[] observations,int? operatorId,long rows,IEnumerable<Guid> timedExecutions){
        Assert.Equal(28,observations.Length);
        Assert.Equal(28,observations.Select(項目=>項目.ExecutionId).Distinct().Count());
        Assert.Empty(observations.Select(項目=>項目.ExecutionId).Intersect(timedExecutions));
        Assert.All(observations.GroupBy(項目=>項目.Iteration),反復番号=>Assert.Equal(4,反復番号.Select(項目=>項目.Mode).Distinct().Count()));
        Assert.All(observations,項目=>{
            Assert.Equal(operatorId,項目.OperatorId);
            Assert.Equal(rows,項目.Rows);
            var 先頭=Assert.IsType<double>(項目.FirstRowMilliseconds);
            Assert.InRange(先頭,0,項目.TotalMilliseconds);
            if(項目.Mode=="PrimaryKey"){
                Assert.Equal("PrimaryKey",項目.Route);
                Assert.Equal("NotApplicable",項目.LookupBuildStatus);
                Assert.Equal(0,項目.LookupBuilds);
                Assert.Null(項目.LookupBuildMilliseconds);
                Assert.Null(項目.LookupBuildThreadAllocatedBytes);
                Assert.Null(項目.LookupArrayPayloadBytes);
            }else{
                Assert.Contains(項目.Route,new[]{"HashComparison","HashReserved","HashReservedInt32"});
                Assert.Equal("Measured",項目.LookupBuildStatus);
                Assert.Equal(1,項目.LookupBuilds);
                Assert.InRange(Assert.IsType<double>(項目.LookupBuildMilliseconds),0,先頭);
                Assert.InRange(Assert.IsType<long>(項目.LookupBuildThreadAllocatedBytes),0,項目.ThreadAllocatedBytes);
                var ペイロード=Assert.IsType<long>(項目.LookupArrayPayloadBytes);
                Assert.True(ペイロード>0);
                if(項目.ReservedMemoryBytes is{} 予約方式){
                    Assert.True(ペイロード<予約方式);
                }else{
                    Assert.Equal("HashComparison",項目.Route);
                }
            }
        });
    }

    [Fact]
    public void PublishedJoinStorageObservationCapturesActualFileRequests(){
        var 生成結果=GenerateTwoJoinView();
        var 入力元=生成結果.Files.Select(ファイル=>new NativeSourceFile(ファイル.RelativePath,ファイル.Content));
        var 公開成果物=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("storage-join-decision",入力元));
        Assert.True(!公開成果物.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,公開成果物.Diagnostics));
        var ルート=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,
            "storage-join-observation-"+Guid.NewGuid().ToString("N"));
        var 二番目のデバイスのルート=Environment.GetEnvironmentVariable("SEAMLESS_JOIN_STORAGE_SECOND_DEVICE_ROOT");
        var 右側の保存先=二番目のデバイスのルート is null?null:Path.Combine(二番目のデバイスのルート,Path.GetFileName(ルート),"dbo.RightRows");
        using var アセンブリイメージ=new MemoryStream(公開成果物.AssemblyBytes.ToArray());
        var 計画一覧=ExecutionPlanDocument.Read(アセンブリイメージ);
        var ノード=Assert.Single(計画一覧.SelectMany(計画=>計画.Nodes),
            項目=>項目.Properties.GetValueOrDefault("OptimizationDecision.Calibration")=="ReadSnapshot");
        アセンブリイメージ.Position=0;
        var 読み込みコンテキスト=new AssemblyLoadContext(nameof(PublishedJoinStorageObservationCapturesActualFileRequests),true);
        try{
            var アセンブリ=読み込みコンテキスト.LoadFromStream(アセンブリイメージ);
            var 型=アセンブリ.GetType(生成結果.TypeNamespace+"."+生成結果.DatabaseName,true)!;
            var 構成=DatabaseContainerOptions.OnStorage(ルート) with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,PageSize=4096,SegmentSize=1<<20,MemorySize=4*4096
            };
            if(右側の保存先 is not null){
                Directory.CreateDirectory(右側の保存先);
                構成=構成 with{SharedStoreOptions=new(){ComponentDirectories=new Dictionary<string,string>{["dbo.RightRows"]=右側の保存先}}};
            }
            using var データベース=(DatabaseContainer)Activator.CreateInstance(型,[構成])!;
            GeneratedDatabaseLoader.Load(データベース,生成結果.Tables,new TwoJoinSeed(4096));
            var クエリ=Assert.Single(データベース.Queries,項目=>項目.Name=="dbo.Matches");
            var 比較要求=typeof(DatabaseJoinBenchmark).GetMethod("常駐結合モデルを比較する",
                global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic)!;
            Func<object?,ReadOnlyMemory<byte>> 符号化=行=>JsonSerializer.SerializeToUtf8Bytes(行,行!.GetType());
            var 結果=Assert.IsType<DatabaseJoinBenchmarkResult>(CompiledFixtureCall.Invoke(比較要求,null,
                [クエリ,データベース,ノード.Properties["OptimizationDecision.Site"],符号化,CancellationToken.None]));
            Assert.Equal(16,結果.Rows);
            var 観測記録=Assert.IsType<結合のストレージ観測記録[]>(結果.ストレージの観測記録);
            Assert.Equal(6,観測記録.Length);
            Assert.Null(結果.探索段階の観測記録);
            Assert.All(結果.Trials.Where(試行=>試行.Mode==ImportedJoinComparisonMode.ResidentModel),試行=>{
                Assert.Equal(ImportedJoinLookupRoute.HashResidentModelUnavailable,試行.Route);
                Assert.Equal("NonResidentInput",試行.ResidentDecision!.Status);
                Assert.Null(試行.ReservedMemoryBytes);
            });
            Assert.DoesNotContain(結果.Trials,試行=>観測記録.Any(比較する観測値=>比較する観測値.実行ID==試行.ExecutionId));
            foreach(var 観測値 in 観測記録){
                Assert.Equal(ノード.OptimizationOperatorId,観測値.演算ID);
                Assert.Equal("dbo.LeftRows",Assert.Single(Assert.IsType<JoinStorageTable[]>(観測値.外側のストア一覧)).Name);
                Assert.Equal("dbo.MiddleRows",Assert.Single(Assert.IsType<JoinStorageTable[]>(観測値.内側のストア一覧)).Name);
                Assert.Equal(0,観測値.読取の観測結果.Pending);
                Assert.True(観測値.読取の観測結果.PeakInFlight>0);
                Assert.Equal(ProfileEvidence.Current.LibraryVersion,観測値.読取の観測結果.RuntimeIdentity);
                Assert.Equal(Environment.ProcessorCount,観測値.読取の観測結果.LogicalProcessors);
                Assert.NotEmpty(観測値.読取の観測結果.Groups);
                Assert.All(観測値.読取の観測結果.Groups,グループ=>{
                    Assert.True(Path.IsPathFullyQualified(グループ.LogFile));
                    Assert.True(グループ.Requests>0);
                    Assert.Equal(グループ.Requests,グループ.Completed);
                    Assert.Equal(0,グループ.Failed);
                    Assert.Equal(グループ.Requests*グループ.RequestBytes,グループ.CompletedBytes);
                    Assert.True(グループ.CompletionMilliseconds>0);
                    Assert.InRange(Assert.IsType<int>(グループ.PeakInFlight),1,観測値.読取の観測結果.PeakInFlight);
                    Assert.NotNull(グループ.OtherGroupsOverlapped);
                });
            }
            Assert.Equal(ImportedJoinLookupRoute.HashComparison,Assert.Single(観測記録,項目=>項目.比較方式==ImportedJoinComparisonMode.Hash).実経路);
            Assert.Equal(ImportedJoinLookupRoute.PrimaryKey,Assert.Single(観測記録,項目=>項目.比較方式==ImportedJoinComparisonMode.PrimaryKey).実経路);
            if(右側の保存先 is not null){
                var 先頭側の物理ディスク=Assert.IsAssignableFrom<IReadOnlySet<string>>(PhysicalDiskIdentity.Resolve(ルート,stable:true));
                var 二番目の物理ディスク=Assert.IsAssignableFrom<IReadOnlySet<string>>(PhysicalDiskIdentity.Resolve(右側の保存先,stable:true));
                Assert.NotEmpty(先頭側の物理ディスク);
                Assert.NotEmpty(二番目の物理ディスク);
                Assert.False(先頭側の物理ディスク.Overlaps(二番目の物理ディスク));
                foreach(var 観測値 in 観測記録.Where(項目=>項目.比較方式 is ImportedJoinComparisonMode.Hash or ImportedJoinComparisonMode.PrimaryKey)){
                    var グループ一覧=観測値.読取の観測結果.Groups.ToLookup(グループ=>Path.GetDirectoryName(グループ.LogFile));
                    Assert.NotEmpty(グループ一覧[右側の保存先]);
                    Assert.All(グループ一覧[右側の保存先],グループ=>Assert.True(二番目の物理ディスク.SetEquals(Assert.IsType<string[]>(グループ.PhysicalDeviceIds))));
                    var 中央位置=Assert.Single(グループ一覧,グループ=>Path.GetFileName(グループ.Key)=="dbo.MiddleRows");
                    Assert.All(中央位置,グループ=>Assert.True(先頭側の物理ディスク.SetEquals(Assert.IsType<string[]>(グループ.PhysicalDeviceIds))));
                }
            }
            var JSON本文=new JsonSerializerOptions();
            JSON本文.Converters.Add(new global::System.Text.Json.Serialization.JsonStringEnumConverter());
            output.WriteLine(JsonSerializer.Serialize(観測記録,JSON本文));
        }finally{
            読み込みコンテキスト.Unload();
        }
    }

    [Fact]
    public async Task PublishedJoinBenchmarkUsesTheSelectedNodeAndReadsSavedTrialsAfterRestart(){
        var ルート=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"join-benchmark-"+Guid.NewGuid().ToString("N"));
        var 生成結果=GenerateTwoJoinView();
        var 定義=new Definition("join-comparison",生成結果.DatabaseName,DefinitionKind.Database,
            $"{生成結果.TypeNamespace}.{生成結果.DatabaseName}","",new("join-comparison",生成結果.Files.Select(ファイル=>new SourceFile(ファイル.RelativePath,ファイル.Content)).ToArray(),[]));
        var 所有者=LocalOwnerIdentity.Capture().Account();
        ObjectExecutionRequest 要求;
        ObjectExecutionRequest 専用読取;
        JoinBenchmarkRecord 保存済み設定;
        JoinBenchmarkRecord 専用の判断記録;
        JoinRoutePin 固定指定;
        using(var ストア=ManagementStore.Initialize(ルート,"admin","TestPassword-123"))
        using(var サービス=new ManagementService(ストア,null,startAuditWorker:false)){
            global::Management.Tests.NativeWorkflow.Publish(サービス,所有者,定義);
            await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),[
                new("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,MatchId=10})),
                new("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,MatchId=10})),
                new("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=3,MatchId=99})),
                new("dbo.MiddleRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=10,MatchId=20})),
                new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=20,Payload=37}))
            ]));
            await using var ホスト=ManagementServer.ForLocalOwner(サービス);ホスト.Start();
            using var クライアント=ManagementClient.ForLocalPipe(ホスト.PipeName!);
            var 計画=await クライアント.QueryPlansAsync(new(定義.Id,"dbo.Matches",ExpectedVersion:1));
            var 結合ノード一覧=計画.Selection.Plans.SelectMany(比較する項目=>比較する項目.Nodes.Where(比較するノード=>比較するノード.Properties.GetValueOrDefault("OptimizationDecision.Comparison")=="ScopedImportedJoin")
                .Select(比較するノード=>(Plan:比較する項目,Node:比較するノード))).ToArray();
            var 対象一覧=結合ノード一覧.Select(比較する項目=>new JoinBenchmarkSelection(QueryVisualizationData.PlanKey(比較する項目.Plan),比較する項目.Node.Id)).ToArray();
            Assert.Equal(2,対象一覧.Length);
            Assert.All(結合ノード一覧,比較する項目=>{
                Assert.NotNull(比較する項目.Node.OptimizationOperatorId);
                Assert.True(比較する項目.Plan.HasUniqueOptimizationOperatorId(比較する項目.Node.OptimizationOperatorId.Value));
            });
            要求=new(定義.Database,"dbo.Matches",[],ExpectedVersion:1){ExpectedArtifactHash=計画.ArtifactHash,JoinBenchmark=対象一覧[0]};
            Assert.DoesNotContain(ManagementService.DevelopmentCalibrationComparisonCapability,(await クライアント.InfoAsync()).Capabilities);
            var 適格か=Assert.Single(結合ノード一覧.Select((項目,位置)=>(項目.Node,index:位置)),
                比較する項目=>比較する項目.Node.Properties.GetValueOrDefault("OptimizationDecision.Calibration")=="ReadSnapshot");
            var 開発画面からか=要求 with{JoinBenchmark=対象一覧[適格か.index] with{DevelopmentComparison=true}};
            Assert.Equal("Unsupported",(await Assert.ThrowsAsync<ManagementException>(()=>クライアント.ExecuteObjectAsync(開発画面からか))).Code);
            サービス.DevelopmentCalibrationComparison=true;
            Assert.Contains(ManagementService.DevelopmentCalibrationComparisonCapability,(await クライアント.InfoAsync()).Capabilities);
            var カタログのDB=(await クライアント.DatabasesAsync()).Items.Single(データベース=>データベース.DefinitionId==定義.Id);
            await CompareFromDatabasePaneAsync(クライアント,カタログのDB,要求.ObjectId,適格か.index);
            専用読取=開発画面からか with{JoinBenchmark=開発画面からか.JoinBenchmark! with{ReadSaved=true}};
            var 初回校正=Assert.IsType<JoinBenchmarkRecord>((await クライアント.ExecuteObjectAsync(専用読取)).JoinBenchmark);
            Assert.Equal(2,初回校正.Result.Rows);
            var 初回の外側行数=CheckDedicated(初回校正,適格か.Node.OptimizationOperatorId);
            output.WriteLine(ManagementJson.Element(初回校正).GetRawText());
            Assert.Null((await クライアント.ExecuteObjectAsync(要求 with{JoinBenchmark=対象一覧[適格か.index] with{ReadSaved=true}})).JoinBenchmark);
            保存済み設定=Assert.IsType<JoinBenchmarkRecord>((await クライアント.ExecuteObjectAsync(要求)).JoinBenchmark);
            Assert.Equal(対象一覧[0].PlanKey,保存済み設定.PlanKey);
            Assert.Equal(対象一覧[0].NodeId,保存済み設定.NodeId);
            var 旧形式のキー=Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(
                global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new{
                    DefinitionId=定義.Id,Name="dbo.Matches",Version=1L,ArtifactHash=計画.ArtifactHash,
                    PlanKey=対象一覧[0].PlanKey,NodeId=対象一覧[0].NodeId
                })));
            Assert.Equal(保存済み設定.Id,ストア.Read<Guid?>("join-benchmark-latest",旧形式のキー));
            Assert.Equal(2,保存済み設定.Result.Rows);
            Assert.Equal(21,保存済み設定.Result.Trials.Length);
            Assert.Equal(結合ノード一覧[0].Node.OptimizationOperatorId,保存済み設定.OperatorId);
            Assert.All(保存済み設定.Result.Trials,試行=>Assert.Equal(保存済み設定.OperatorId,試行.OperatorId));
            Assert.Null((await クライアント.ExecuteObjectAsync(要求 with{JoinBenchmark=対象一覧[1] with{ReadSaved=true}})).JoinBenchmark);
            var 通常方式=await クライアント.ExecuteObjectAsync(要求 with{JoinBenchmark=null,MeasurementMode=ObjectExecutionMeasurementMode.Profiled});
            Assert.Equal(2,通常方式.Rows.Length);
            var 経路一覧=通常方式.Profile!.OptimizationDecisions!.Decisions;
            Assert.DoesNotContain(経路一覧,比較する判断=>比較する判断.Reason=="HashComparison");
            Assert.DoesNotContain(経路一覧,比較する判断=>比較する判断.CalibrationId==初回校正.Result.DedicatedCalibration!.ComparisonId);
            foreach(var (計画文書,ノード) in 結合ノード一覧){
                var 演算箇所=ノード.Properties["OptimizationDecision.Site"];
                var 経路=Assert.Single(経路一覧,比較する判断=>比較する判断.Site==演算箇所);
                Assert.Equal(ノード.OptimizationOperatorId,経路.OperatorId);
                Assert.Equal(ノード.Id,Assert.Single(QueryVisualizationData.BindOptimizationDecisions(
                    new(1,通常方式.Profile.ExecutionId,[経路],0),計画.Selection.Plans).Decisions).NodeId);
            }
            var 変更内容=要求 with{JoinBenchmark=要求.JoinBenchmark! with{ChangePin=new("PrimaryKey",保存済み設定.Id,null)}};
            サービス.ChangeUser(所有者,new("join-reader","TestPassword-123",[new(定義.Database,
                ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Execute|ManagementPermission.Edit)]));
            var 読取器=サービス.Authenticate(サービス.Login(new("join-reader","TestPassword-123")).Token);
            Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>サービス.ExecuteObjectAsync(読取器,変更内容))).Code);
            固定指定=Assert.IsType<JoinRoutePin>((await クライアント.ExecuteObjectAsync(変更内容)).JoinPin);
            Assert.Equal(保存済み設定.Site,固定指定.Site);
            Assert.Equal(保存済み設定.Id,固定指定.BenchmarkId);
            var 固定指定の結果=await クライアント.ExecuteObjectAsync(要求 with{JoinBenchmark=null,MeasurementMode=ObjectExecutionMeasurementMode.Profiled});
            Assert.Equal(通常方式.Rows.Select(行=>行.GetRawText()),固定指定の結果.Rows.Select(行=>行.GetRawText()));
            var 固定した経路一覧=固定指定の結果.Profile!.OptimizationDecisions!.Decisions;
            Assert.Equal("PrimaryKeyPinned",Assert.Single(固定した経路一覧,比較する判断=>比較する判断.Site==保存済み設定.Site).Reason);
            Assert.Equal(結合ノード一覧[0].Node.OptimizationOperatorId,Assert.Single(固定した経路一覧,比較する判断=>比較する判断.Site==保存済み設定.Site).OperatorId);
            Assert.Equal(Assert.Single(経路一覧,比較する判断=>比較する判断.Site!=保存済み設定.Site).Reason,
                Assert.Single(固定した経路一覧,比較する判断=>比較する判断.Site!=保存済み設定.Site).Reason);
            var 分離した対象=(await クライアント.ExecuteObjectAsync(要求)).JoinBenchmark!;
            Assert.All(分離した対象.Result.Trials.Where(試行=>試行.Mode=="Hash"),試行=>Assert.Equal("HashComparison",試行.Route));
            Assert.All(分離した対象.Result.Trials.Where(試行=>試行.Mode=="Automatic"),試行=>Assert.Equal("PrimaryKeyPinned",試行.Route));
            保存済み設定=分離した対象;
            await サービス.CommitRowsAsync(所有者,new(定義.Database,1,Guid.NewGuid(),[
                new("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=4,MatchId=10}))
            ]));
            専用の判断記録=Assert.IsType<JoinBenchmarkRecord>((await クライアント.ExecuteObjectAsync(開発画面からか)).JoinBenchmark);
            Assert.Equal(3,専用の判断記録.Result.Rows);
            Assert.Equal(初回の外側行数+1,CheckDedicated(専用の判断記録,適格か.Node.OptimizationOperatorId));
            Assert.NotEqual(初回校正.Result.DedicatedCalibration!.ComparisonId,専用の判断記録.Result.DedicatedCalibration!.ComparisonId);
        }
        using(var 再接続した対象=new ManagementStore(ルート))
        using(var サービス=new ManagementService(再接続した対象,null,startAuditWorker:false)){
            サービス.DevelopmentCalibrationComparison=true;
            await using var ホスト=ManagementServer.ForLocalOwner(サービス);ホスト.Start();
            using var クライアント=ManagementClient.ForLocalPipe(ホスト.PipeName!);
            var 履歴一覧=await クライアント.ExecuteObjectAsync(要求 with{JoinBenchmark=要求.JoinBenchmark! with{ReadSaved=true}});
            var 保存済みの値=Assert.IsType<JoinBenchmarkRecord>(履歴一覧.JoinBenchmark);
            Assert.Equal(保存済み設定.Id,保存済みの値.Id);
            Assert.Equal(保存済み設定.OperatorId,保存済みの値.OperatorId);
            Assert.Equal(保存済み設定.Result.Trials,保存済みの値.Result.Trials);
            Assert.Equal(固定指定,履歴一覧.JoinPin);
            var 保存済みの専用校正=Assert.IsType<JoinBenchmarkRecord>((await クライアント.ExecuteObjectAsync(専用読取)).JoinBenchmark);
            Assert.Equal(専用の判断記録.Id,保存済みの専用校正.Id);
            Assert.Equal(専用の判断記録.Result.Trials,保存済みの専用校正.Result.Trials);
            Assert.Equal(専用の判断記録.Result.DedicatedCalibration!.Trials,保存済みの専用校正.Result.DedicatedCalibration!.Trials);
            Assert.Equal(専用の判断記録.Result.ResidentKernel!.Anchors,保存済みの専用校正.Result.ResidentKernel!.Anchors);
            Assert.Equal(専用の判断記録.Result.ResidentKernel.Trials,保存済みの専用校正.Result.ResidentKernel.Trials);
            Assert.Equal(専用の判断記録.Result.LookupStageObservations,保存済みの専用校正.Result.LookupStageObservations);
            Assert.Equal(ManagementJson.Element(専用の判断記録.Result.StorageObservations).GetRawText(),
                ManagementJson.Element(保存済みの専用校正.Result.StorageObservations).GetRawText());
            var 診断付きの結果=要求 with{JoinBenchmark=null,MeasurementMode=ObjectExecutionMeasurementMode.Profiled};
            var 再起動後の試行=await クライアント.ExecuteObjectAsync(診断付きの結果);
            Assert.Equal("PrimaryKeyPinned",Assert.Single(再起動後の試行.Profile!.OptimizationDecisions!.Decisions,比較する判断=>比較する判断.Site==保存済み設定.Site).Reason);
            var 失効した試行=要求 with{JoinBenchmark=要求.JoinBenchmark! with{ChangePin=new(null,null,Guid.NewGuid())}};
            Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>クライアント.ExecuteObjectAsync(失効した試行))).Code);
            var 解放処理=要求 with{JoinBenchmark=要求.JoinBenchmark! with{ChangePin=new(null,null,固定指定.Id)}};
            Assert.Null((await クライアント.ExecuteObjectAsync(解放処理)).JoinPin);
            var 解放済み=await クライアント.ExecuteObjectAsync(診断付きの結果);
            Assert.DoesNotContain(解放済み.Profile!.OptimizationDecisions!.Decisions,比較する判断=>比較する判断.Reason=="PrimaryKeyPinned");
            output.WriteLine(ManagementJson.Element(保存済みの値).GetRawText());
            output.WriteLine(ManagementJson.Element(保存済みの専用校正).GetRawText());
        }

        static double CheckDedicated(JoinBenchmarkRecord 記録,int? 演算ID){
            var 計測校正=Assert.IsType<JoinBenchmarkCalibration>(記録.Result.DedicatedCalibration);
            Assert.Null(計測校正.UnavailableReason);
            Assert.Equal(14,計測校正.Trials.Length);
            Assert.Equal(105,記録.Result.Trials.Length);
            Assert.Equal(7,記録.Result.StorageObservations!.Length);
            CheckLookupStageObservations(Assert.IsType<JoinLookupStageObservation[]>(記録.Result.LookupStageObservations),演算ID,
                記録.Result.Rows,記録.Result.Trials.Select(試行=>試行.ExecutionId));
            var 訓練結果=計測校正.Trials.Concat(記録.Result.Trials).ToArray();
            Assert.Equal(訓練結果.Length,訓練結果.Select(試行=>試行.ExecutionId).Distinct().Count());
            Assert.All(訓練結果,試行=>Assert.Equal(演算ID,試行.OperatorId));
            Assert.Equal(計測校正.Trials[0].ExecutionId.ToString("D"),計測校正.ComparisonId);
            Assert.True(計測校正.ElapsedMilliseconds>0);
            var 専用校正=記録.Result.Trials.Where(試行=>試行.Mode=="DedicatedCalibration").ToArray();
            Assert.Equal(15,専用校正.Length);
            var ハッシュ=Assert.Single(計測校正.Values,値=>値.Name=="Hash").Value;
            var 主キー=Assert.Single(計測校正.Values,値=>値.Name=="PrimaryKey").Value;
            Assert.Equal(主キー<ハッシュ?"PrimaryKey":"Hash",計測校正.SelectedRoute);
            Assert.All(専用校正,試行=>Assert.Equal(計測校正.SelectedRoute+"Calibrated",試行.Route));
            var 予約方式=記録.Result.Trials.Where(試行=>試行.Mode=="ReservedHash").ToArray();
            Assert.Equal(15,予約方式.Length);
            Assert.All(予約方式,試行=>{
                Assert.Equal("HashReserved",試行.Route);
                Assert.True(試行.ReservedMemoryBytes>0);
            });
            var 整数用の結果=記録.Result.Trials.Where(試行=>試行.Mode=="ReservedHashInt32").ToArray();
            Assert.Equal(15,整数用の結果.Length);
            Assert.All(整数用の結果,試行=>{
                Assert.Equal("HashReservedInt32",試行.Route);
                Assert.Equal(予約方式[0].ReservedMemoryBytes,試行.ReservedMemoryBytes);
            });
            var 比較根拠=Assert.IsType<ResidentJoinKernelProfile>(記録.Result.ResidentKernel);
            Assert.Equal(392,比較根拠.Trials.Length);
            Assert.Equal(4,比較根拠.Anchors.Length);
            Assert.All(比較根拠.Anchors,代表点=>{
                Assert.True(代表点.OrdinaryHash is{BuildNanoseconds:>0,HitNanoseconds:>0,MissNanoseconds:>0});
                Assert.True(代表点.NullLiftedOrdinaryHash is{BuildNanoseconds:>0,HitNanoseconds:>0,MissNanoseconds:>0});
                Assert.True(代表点.ReservedInt32Hash is{BuildNanoseconds:>0,HitNanoseconds:>0,MissNanoseconds:>0});
            });
            Assert.DoesNotContain(比較根拠.Trials,比較する項目=>訓練結果.Any(試行=>試行.ExecutionId==比較する項目.ExecutionId));
            var 汎用方式=記録.Result.Trials.Where(試行=>試行.Mode=="ResidentModel").ToArray();
            Assert.Equal(15,汎用方式.Length);
            Assert.All(汎用方式,試行=>{
                var 判断=Assert.IsType<ResidentJoinDecision>(試行.ResidentDecision);
                Assert.Equal(比較根拠.ComparisonId,判断.ComparisonId);
                Assert.Contains(判断.Status,new[]{"EstimatedSelection","HitScenariosDisagree"});
                Assert.Equal(ExpectedModelRoute(判断).ToString(),試行.Route);
            });
            return Assert.Single(計測校正.Values,値=>値.Name=="OuterRows").Value;
        }
    }

#pragma warning disable BL0006
    private static async Task CompareFromDatabasePaneAsync(ManagementClient client,CatalogDatabase database,string objectId,int joinIndex){
        using var サービス=new ServiceCollection().AddLogging().AddSingleton<IManagementOperations>(client).BuildServiceProvider();
        await using var レンダラー=new DatabaseCalibrationRenderer(サービス,サービス.GetRequiredService<ILoggerFactory>());
        await レンダラー.Dispatcher.InvokeAsync(async()=>{
            var 画面の欄=await レンダラー.RenderPaneAsync(database);
            await レンダラー.DispatchEventAsync(レンダラー.Event(画面の欄,"data-calibration-target","onchange"),null,new ChangeEventArgs{Value=objectId},waitForQuiescence:true);
            await レンダラー.DispatchEventAsync(レンダラー.Event(画面の欄,"data-calibration-join","onchange"),null,new ChangeEventArgs{Value=joinIndex.ToString()},waitForQuiescence:true);
            var 方式比較=レンダラー.Child(画面の欄,typeof(結合方式の比較));
            await レンダラー.DispatchEventAsync(レンダラー.Event(方式比較,"data-calibration-benchmark","onclick"),null,new MouseEventArgs(),waitForQuiescence:true);
            var 表示結果=レンダラー.Text(方式比較);
            Assert.True(表示結果.Contains(表示文言.取得("比較結果を保存しました。"),StringComparison.Ordinal),表示結果);
            Assert.Contains(表示文言.取得("専用校正が選んだ方式"),表示結果);
            Assert.Contains(表示文言.取得("予約付きハッシュ結合"),表示結果);
            Assert.Contains(表示文言.取得("整数キーの予約付きハッシュ結合"),表示結果);
            Assert.Contains(表示文言.取得("診断試行の結合構築と結果取得"),表示結果);
            Assert.Contains(表示文言.取得("探索表の構築 (ms)"),表示結果);
            Assert.Contains(表示文言.取得("探索表の配列要素領域 (B)"),表示結果);
            Assert.Contains(表示文言.取得("適用外"),表示結果);
        });
    }

    private sealed class DatabaseCalibrationRenderer(IServiceProvider services,ILoggerFactory logger):Renderer(services,logger){
        public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();

        internal async Task<int> RenderPaneAsync(CatalogDatabase database){
            var 識別子=this.AssignRootComponentId(this.InstantiateComponent(typeof(DB校正比較)));
            await this.RenderRootComponentAsync(識別子,ParameterView.FromDictionary(new Dictionary<string,object?>{
                [nameof(DB校正比較.DB)]=database
            }));
            return 識別子;
        }

        internal int Child(int id,Type type)=>Assert.Single(this.Frames(id),
            フレーム=>フレーム.FrameType==RenderTreeFrameType.Component&&フレーム.ComponentType==type).ComponentId;

        internal ulong Event(int id,string marker,string eventName){
            var フレーム一覧=this.Frames(id).ToArray();
            for(var 位置=0;位置<フレーム一覧.Length;位置++){
                if(フレーム一覧[位置].FrameType!=RenderTreeFrameType.Element){continue;}
                var 属性一覧=フレーム一覧.Skip(位置+1).TakeWhile(フレーム=>フレーム.FrameType==RenderTreeFrameType.Attribute).ToArray();
                if(属性一覧.Any(フレーム=>フレーム.AttributeName==marker)){
                    Assert.DoesNotContain(属性一覧,フレーム=>フレーム.AttributeName=="disabled"&&フレーム.AttributeValue is true);
                    return Assert.Single(属性一覧,フレーム=>フレーム.AttributeName==eventName).AttributeEventHandlerId;
                }
            }
            throw new InvalidOperationException("DB校正比較の操作が表示されていません。");
        }

        internal string Text(int id)=>string.Join(" ",this.Frames(id).Where(フレーム=>フレーム.FrameType is RenderTreeFrameType.Text or RenderTreeFrameType.Markup)
            .Select(フレーム=>フレーム.FrameType==RenderTreeFrameType.Text?フレーム.TextContent:フレーム.MarkupContent));

        private IEnumerable<RenderTreeFrame> Frames(int id){
            var フレーム一覧=this.GetCurrentRenderTreeFrames(id);
            return フレーム一覧.Array.Take(フレーム一覧.Count);
        }

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)=>Task.CompletedTask;
        protected override void HandleException(Exception exception)=>throw new InvalidOperationException("DB校正比較の描画に失敗しました。",exception);
    }
#pragma warning restore BL0006

    internal static GeneratedDatabase GenerateTwoJoinView(bool nullableLeftMatch=false,bool wideKeys=false){
        var 識別子=new ColumnCatalog(1,"Id",new(wideKeys?DatabaseTypeKind.Int64:DatabaseTypeKind.Int32,false,SqlTypeName:wideKeys?"bigint":"int"),false);
        var 一致候補=識別子 with{Ordinal=2,Name="MatchId"};
        var 左入力の照合キー=一致候補 with{Type=一致候補.Type with{IsNullable=nullableLeftMatch}};
        var ペイロード=識別子 with{Ordinal=2,Name="Payload"};
        var カタログ=new DatabaseCatalog("TwoJoinDecisionFixture",[new SchemaCatalog("dbo",[
            new TableCatalog("LeftRows",[識別子,左入力の照合キー],new("PK_LeftRows",[new("Id",false)])),
            new TableCatalog("MiddleRows",[識別子,一致候補],new("PK_MiddleRows",[new("Id",false)])),
            new TableCatalog("RightRows",[識別子,ペイロード],new("PK_RightRows",[new("Id",false)]))
        ],[new ViewCatalog("Matches",[識別子,ペイロード],null,"""
            CREATE VIEW dbo.Matches AS
                SELECT l.Id,r.Payload FROM dbo.LeftRows l
                INNER JOIN dbo.MiddleRows m ON l.MatchId=m.Id
                INNER JOIN dbo.RightRows r ON m.MatchId=r.Id
            """)])],DefaultCollation:"Latin1_General_100_BIN2");
        return CSharpDatabaseGenerator.Generate(カタログ,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
    }

    internal static GeneratedDatabase GenerateCompositeJoinView(string? matchesSql=null,bool includeUnrelatedStorage=false){
        var 識別子=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var 長整数型=new DatabaseType(DatabaseTypeKind.Int64,false,SqlTypeName:"bigint");
        var 照合キーA=識別子 with{Ordinal=2,Name="MatchA",Type=識別子.Type with{IsNullable=true}};
        var 照合キーB=new ColumnCatalog(3,"MatchB",長整数型 with{IsNullable=true},false);
        var キーA=識別子 with{Name="A"};
        var キーB=new ColumnCatalog(2,"B",長整数型,false);
        var ペイロード=識別子 with{Ordinal=3,Name="Payload"};
        TableCatalog[] 表一覧=[
            new TableCatalog("LeftRows",[識別子,照合キーA,照合キーB],new("PK_LeftRows",[new("Id",false)])),
            new TableCatalog("RightRows",[キーA,キーB,ペイロード],new("PK_RightRows",[new("A",false),new("B",false)]))
        ];
        if(includeUnrelatedStorage){表一覧=[..表一覧,new TableCatalog("UnrelatedRows",[識別子],new("PK_UnrelatedRows",[new("Id",false)]))];}
        var カタログ=new DatabaseCatalog("CompositeJoinDecisionFixture",[new SchemaCatalog("dbo",表一覧,[
            new ViewCatalog("Matches",[ペイロード with{Ordinal=1}],null,"CREATE VIEW dbo.Matches AS "+
                (matchesSql??"SELECT r.Payload FROM dbo.LeftRows l INNER JOIN dbo.RightRows r ON l.MatchB=r.B AND r.A=l.MatchA")),
            View("PartialMatch","r.A=l.MatchA"),
            View("WidenedMatch","l.MatchB=r.B AND CAST(r.A AS bigint)=l.MatchA")
        ])],DefaultCollation:"Latin1_General_100_BIN2");
        return CSharpDatabaseGenerator.Generate(カタログ,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});

        ViewCatalog View(string 名前,string 述語)=>new(名前,[ペイロード with{Ordinal=1}],null,
            $"CREATE VIEW dbo.{名前} AS SELECT r.Payload FROM dbo.LeftRows l INNER JOIN dbo.RightRows r ON {述語}");
    }

    internal sealed class CompositeJoinSeed(int seed=0,int hitsPerEight=0):IDatabaseImportSource{
        public IEnumerable<T> ReadTable<T>(global::Seamless.Database.System.Keys.DatabaseObject table){
            const long 幅の広いキーを使うか=1L<<34;
            var 入力形状=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(T)));
            if(hitsPerEight>0){
                var 外側入力=typeof(T).Name=="LeftRows";
                for(var 位置=0;位置<(外側入力?4096:64);位置++){
                    var 行=位置;
                    var キー=外側入力?(行*17+seed)&63:行;
                    var 最初の値=(キー&7)+1;
                    var 次の値=幅の広いキーを使うか+(キー>>3);
                    if(外側入力&&((行+seed)&7)>=hitsPerEight){次の値+=8;}
                    yield return (T)入力形状.Create(列=>列 switch{
                        "Id"=>(object)(行+1),"A" or "MatchA"=>(object)最初の値,"B" or "MatchB"=>(object)次の値,_=>キー+1
                    });
                }
                yield break;
            }
            if(typeof(T).Name=="RightRows"){
                (int A,long B,int Payload)[] 右入力=[(1,幅の広いキーを使うか,11),(1,幅の広いキーを使うか+1,17),(2,幅の広いキーを使うか,22),(2,幅の広いキーを使うか+2,24)];
                foreach(var 行 in 右入力){
                    yield return (T)入力形状.Create(列=>列 switch{"A"=>(object)行.A,"B"=>(object)行.B,_=>行.Payload});
                }
                yield break;
            }
            (int? A,long? B)[] 左入力=[(1,幅の広いキーを使うか),(1,幅の広いキーを使うか),(1,幅の広いキーを使うか+1),(2,幅の広いキーを使うか),(1,幅の広いキーを使うか+2),(null,幅の広いキーを使うか),(2,null),(4,幅の広いキーを使うか)];
            for(var 位置=0;位置<左入力.Length;位置++){
                var 行=左入力[位置];
                yield return (T)入力形状.Create(列=>列 switch{"Id"=>(object)(位置+1),"MatchA"=>(object?)行.A,_=>(object?)行.B});
            }
        }
    }

    internal sealed class ResidentModelSeed(int seed,int hitsPerEight,int outerRows=4096):IDatabaseImportSource{
        public IEnumerable<T> ReadTable<T>(global::Seamless.Database.System.Keys.DatabaseObject table){
            var 入力形状=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(T)));
            var 外側入力=typeof(T).Name=="LeftRows";
            for(var 位置=0;位置<(外側入力?outerRows:64);位置++){
                var 識別子=位置+1;
                var 混在する入力=(位置*17)+seed;
                var 値=外側入力?(混在する入力&63)+((混在する入力&7)<hitsPerEight?1:65):識別子;
                yield return (T)入力形状.Create(列=>列=="Id"?識別子:値);
            }
        }
    }

    private sealed class TwoJoinSeed(int largeRows=0,bool nullLastLeftKey=false,bool wideKeys=false):IDatabaseImportSource{
        public IEnumerable<T> ReadTable<T>(global::Seamless.Database.System.Keys.DatabaseObject table){
            var 入力形状=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(T)));
            if(largeRows>0){
                var 左入力=typeof(T).Name=="LeftRows";
                var 件数=左入力?16:largeRows;
                for(var 位置=1;位置<=件数;位置++){
                    object 値=位置;
                    if(wideKeys){値=((long)位置<<32)|7L;}
                    var NULLの照合キー=nullLastLeftKey&&左入力&&位置==件数;
                    yield return (T)入力形状.Create(列=>NULLの照合キー&&列=="MatchId"?null:値);
                }
                yield break;
            }
            var 値一覧=typeof(T).Name switch{
                "LeftRows"=>new[]{(1,10),(2,10),(3,99)},
                "MiddleRows"=>new[]{(10,20)},
                "RightRows"=>new[]{(20,37)},
                _=>throw new InvalidOperationException(typeof(T).Name)
            };
            foreach(var (識別子,値) in 値一覧){yield return (T)入力形状.Create(列=>列=="Id"?識別子:値);}
        }
    }
}
