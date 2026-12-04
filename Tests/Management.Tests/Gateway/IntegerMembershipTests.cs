using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Execution;
using Route=Seamless.Database.Query.整数存在判定戦略.方式;

namespace Seamless.Database.Gateway.Tests;

public sealed class IntegerMembershipTests{
    private const string Prefix="SELECT ObjectId, Name, Version FROM dbo.TypedOrders WHERE ";
    private static readonly Route[] Routes=[Route.SqlPredicate,Route.Linear,Route.Hash];
    private static RuntimeSqlGeneratedRoot OpenDatabase(int memoryBytes=1<<16)=>new(DatabaseContainerOptions.InMemory with{
        IndexSize=128,PageSize=4096,SegmentSize=1<<16,MemorySize=memoryBytes
    });
    private static DatabaseRegistry Register(RuntimeSqlGeneratedRoot db){
        var 登録簿=new DatabaseRegistry();
        登録簿.Register("fixture",new InProcessDatabaseAdapter(db));
        return 登録簿;
    }
    private static SqlQueryPlan Prepare(DatabaseRegistry registry,string condition,Route route,Action<整数存在判定戦略.方式の観測結果> observe,整数存在判定校正? 校正=null){
        var エンジン=new SqlQueryEngine(registry){存在判定の方式比較=new(Prefix.Length,route,observe){校正値=校正}};
        return エンジン.Prepare(Prefix+condition,"fixture");
    }

    [Fact]public void FixedRoutesRespectNullsBudgetAndEarlyDisposal(){
        using var データベース=OpenDatabase();
        using(var 書込処理=データベース.RuntimeSql.BeginTransaction()){
            データベース.dbo.TypedOrders.Insert(new(1,"one",1));
            データベース.dbo.TypedOrders.Insert(new(2,"two",2));
            書込処理.Commit();
        }
        var 登録簿=Register(データベース);
        using var スナップショット=登録簿.AcquireRead(["fixture"]);
        var 観測記録=new List<整数存在判定戦略.方式の観測結果>();
        foreach(var 経路 in Routes){
            var 一致候補=Prepare(登録簿,"Version IN (1,1,NULL)",経路,観測記録.Add);
            Assert.Equal(new object?[]{1,"one",1},Assert.Single(一致候補.Execute().Rows));
            Assert.Equal(経路,Assert.Single(観測記録).実行した方式);観測記録.Clear();
            var 除外対象=Prepare(登録簿,"Version NOT IN (1,NULL)",経路,観測記録.Add);
            Assert.Empty(除外対象.Execute().Rows);
            Assert.Equal(経路,Assert.Single(観測記録).実行した方式);観測記録.Clear();
        }
        var 混在する入力=Prepare(登録簿,"Version IN (1, '2')",Route.Hash,観測記録.Add);
        Assert.Equal(2,混在する入力.Execute().Rows.Count());
        var 切替先=Assert.Single(観測記録);観測記録.Clear();
        Assert.Equal(Route.SqlPredicate,切替先.実行した方式);
        Assert.Equal("RequiresInt32Literals",切替先.理由);
        var 値一覧=string.Join(",",Enumerable.Range(1,256));
        var 長い値一覧=Prepare(登録簿,"Version IN ("+値一覧+")",Route.Hash,観測記録.Add);
        foreach(var 制限 in new[]{1024,32768}){
            var 予算=new ResourceBudget(制限,0);
            using(var 行一覧=長い値一覧.Execute(options:new(){ParentBudget=予算}).Rows.GetEnumerator()){
                Assert.True(行一覧.MoveNext());
                var 実際の行一覧=Assert.Single(観測記録);観測記録.Clear();
                Assert.Equal(制限==1024?Route.Linear:Route.Hash,実際の行一覧.実行した方式);
                Assert.Equal(制限==1024?"ReservationDenied":"Fixed",実際の行一覧.理由);
                Assert.Equal(制限==1024?0L:実際の行一覧.要求バイト数,実際の行一覧.予約バイト数);
            }
            Assert.Equal(0,予算.MemoryBytes);
        }
    }

    [Fact]public async Task AutomaticChecksSnapshotVersionAndReservationAtExecution(){
        using var データベース=OpenDatabase();
        using(var 書込処理=データベース.RuntimeSql.BeginTransaction()){
            データベース.dbo.TypedOrders.Insert(new(1,"one",1));データベース.dbo.TypedOrders.Insert(new(2,"two",2));
            書込処理.Commit();
        }
        var 登録簿=Register(データベース);
        var 観測記録=new List<整数存在判定戦略.方式の観測結果>();
        var キー一覧=string.Join(",",Enumerable.Range(1,256));
        var CPU時間=Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        var 親和性マスク=整数存在判定校正.プロセッサ親和性を読む();
        var 校正=new 整数存在判定校正("test-costs",typeof(SqlQueryEngine).Module.ModuleVersionId,Environment.Version.ToString(),
            Environment.OSVersion.VersionString,CPU時間,親和性マスク,2,256,32768,1,2,1){PageBytes=4096,SegmentBytes=65536,StoreMemoryBytes=65536};
        SqlQueryPlan Create(整数存在判定校正? 校正データ){
            var 条件="Version IN ("+キー一覧+")";
            if(校正データ is null)
                return Prepare(登録簿,条件,Route.Automatic,観測記録.Add);
            using var ファイル=new MemoryStream();
            校正データ.校正値を書き出す(ファイル);ファイル.Position=0;
            return new SqlQueryEngine(登録簿,ファイル,校正データ.ComparisonId){存在判定の判断を記録する=観測記録.Add}.Prepare(Prefix+条件,"fixture");
        }
        var 予算=new ResourceBudget(32768,0);
        var 構成=new ExecutionOptions{ParentBudget=予算,MaximumQueryWorkers=1};
        void Check(SqlQueryPlan 計画,string 理由,Route 選んだ方式,Route 実行方式,int 件数){
            var クエリ実行ID=Guid.NewGuid();
            using var 実行プロファイラー=QueryProfiler.Begin(executionId:クエリ実行ID);
            var 行一覧=計画.Execute(options:構成).Rows.ToArray();
            Assert.Equal(Enumerable.Range(1,件数),行一覧.Select(行=>Assert.IsType<int>(行[0])).Order());
            var 観測結果=Assert.Single(観測記録);観測記録.Clear();
            Assert.Equal(理由,観測結果.理由);Assert.Equal(選んだ方式,観測結果.選択した方式);Assert.Equal(実行方式,観測結果.実行した方式);
            Assert.Equal((long?)件数,観測結果.既知の外側行数);
            Assert.Equal(実行方式==Route.Hash?2112:0,観測結果.予約バイト数);
            var スナップショット=Assert.IsType<OptimizationDecisionSnapshot>(実行プロファイラー.Complete().OptimizationDecisions);
            Assert.Equal(クエリ実行ID,スナップショット.ExecutionId);
            var 判断=Assert.Single(スナップショット.Decisions,項目=>項目.Kind=="IntegerMembership");
            Assert.Equal(選んだ方式.ToString(),判断.SelectedRoute);
            Assert.Equal(実行方式.ToString(),判断.ActualRoute);
            Assert.Equal(理由,判断.Reason);
            Assert.Equal(観測結果.校正ID,判断.CalibrationId);
            Assert.Equal(選んだ方式.ToString(),Assert.Single(判断.Candidates,項目=>項目.Status=="Selected").Route);
            if(選んだ方式==Route.SqlPredicate){
                Assert.Contains(new OptimizationDecisionCandidate("Linear","Excluded",理由),判断.Candidates);
                Assert.Contains(new OptimizationDecisionCandidate("Hash","Excluded",理由),判断.Candidates);
            }
            Assert.Contains(new OptimizationDecisionValue("ReservedMemory",観測結果.予約バイト数,"bytes","Observed"),判断.Calibration!);
        }
        Check(Create(null),"MissingCalibration",Route.SqlPredicate,Route.SqlPredicate,2);
        Check(Create(校正 with{StoreMemoryBytes=1<<22}),"StoreShapeMismatch",Route.SqlPredicate,Route.SqlPredicate,2);
        Check(Create(校正 with{DatabaseModuleVersionId=Guid.Empty}),"CalibrationExpired",Route.SqlPredicate,Route.SqlPredicate,2);
        var 自動方式=Create(校正);
        if(CPU時間 is null||親和性マスク is null){
            Check(自動方式,"CalibrationExpired",Route.SqlPredicate,Route.SqlPredicate,2);
            return;
        }
        Check(自動方式,"MeasuredFixedMedian",Route.Hash,Route.Hash,2);
        Check(Create(校正 with{LinearMilliseconds=0.5}),"MeasuredFixedMedian",Route.Linear,Route.Linear,2);
        using(予算.ReserveMemory(32768-1024)){Check(自動方式,"ReservationDenied",Route.Hash,Route.Linear,2);}
        Assert.Equal(0,予算.MemoryBytes);
        using(var 書込処理=データベース.RuntimeSql.BeginTransaction()){
            データベース.dbo.TypedOrders.Insert(new(3,"three",3));書込処理.Commit();
        }
        Check(自動方式,"CalibrationMismatch",Route.SqlPredicate,Route.SqlPredicate,3);
        using(var 書込処理=データベース.RuntimeSql.BeginTransaction()){
            Assert.True(データベース.dbo.TypedOrders.Delete(new(3)));
            Assert.True(データベース.dbo.TypedOrders.Update(new(1),static _=>new(1,"updated",4)));
            Assert.True(データベース.dbo.TypedOrders.Delete(new(2)));
            データベース.dbo.TypedOrders.Insert(new(2,"replacement",5));書込処理.Commit();
        }
        var 変更後=自動方式.Execute(options:構成).Rows.OrderBy(行=>(int)行[0]!).ToArray();
        Assert.Equal(new object?[]{1,"updated",4},変更後[0]);
        Assert.Equal(new object?[]{2,"replacement",5},変更後[1]);
        Assert.Equal(2,変更後.Length);
        Assert.Equal(Route.Hash,Assert.Single(観測記録).実行した方式);
        Assert.Equal(0,予算.MemoryBytes);
        観測記録.Clear();
        using var 書込開始の通知=new ManualResetEventSlim();
        Task 書込器;
        using(var 読取器=自動方式.Execute(options:構成).Rows.GetEnumerator()){
            Assert.True(読取器.MoveNext());
            using(global::System.Threading.ExecutionContext.SuppressFlow()){
                書込器=Task.Run(()=>{
                    書込開始の通知.Set();
                    using var 書込処理=データベース.RuntimeSql.BeginTransaction();
                    Assert.True(データベース.dbo.TypedOrders.Delete(new(1)));
                    データベース.dbo.TypedOrders.Insert(new(3,"new",3));
                    書込処理.Commit();
                });
            }
            Assert.True(書込開始の通知.Wait(TimeSpan.FromSeconds(15)));
            var 可視行=new List<int>{(int)読取器.Current[0]!};
            while(読取器.MoveNext()){可視行.Add((int)読取器.Current[0]!);}
            Assert.Equal(new[]{1,2},可視行.Order());
        }
        await 書込器.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[]{2,3},自動方式.Execute(options:構成).Rows.Select(行=>(int)行[0]!).Order());
        Assert.Equal(2,観測記録.Count);
        Assert.All(観測記録,項目=>{Assert.Equal(2L,項目.既知の外側行数);Assert.Equal(Route.Hash,項目.実行した方式);});
        Assert.Equal(0,予算.MemoryBytes);
    }

    private sealed record ReplayInput(string ComparisonId,int Seed,int[] OuterValues,int[] InnerValues,int ExpectedRows);
    private sealed record ReplayCase(int SchemaVersion,string CandidateId,string Strategy,string Kind,Guid SourceRunId,
        string TrainingComparisonId,string ProfileSha256,byte[] ProfileBytes,ReplayInput[] Inputs);

    [Fact]public void PreparedSqlReadsTheOwningDatabasePreferenceOnEachExecution(){
        using var 先頭=OpenDatabase();
        using var 二番目=OpenDatabase();
        foreach(var データベース in new[]{先頭,二番目}){
            using var 書込処理=データベース.RuntimeSql.BeginTransaction();
            データベース.dbo.TypedOrders.Insert(new(1,"included",1));
            データベース.dbo.TypedOrders.Insert(new(2,"excluded",4));
            書込処理.Commit();
        }
        var 登録簿=Register(先頭);
        登録簿.Register("other",new InProcessDatabaseAdapter(二番目));
        using var 計測校正=new MemoryStream();
        var 校正=new 整数存在判定校正("policy-boundary",typeof(SqlQueryEngine).Module.ModuleVersionId,
            Environment.Version.ToString(),Environment.OSVersion.VersionString,Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
            整数存在判定校正.プロセッサ親和性を読む(),2,2,1<<20,1,1.25,1){PageBytes=4096,SegmentBytes=65536,StoreMemoryBytes=65536};
        校正.校正値を書き出す(計測校正);
        計測校正.Position=0;
        var エンジン=new SqlQueryEngine(登録簿,計測校正,校正.ComparisonId);
        var 修飾名での結果=エンジン.Prepare("SELECT ObjectId, Name, Version FROM [other].dbo.TypedOrders WHERE Version IN (1,2)","fixture");
        var ローカルの値=エンジン.Prepare(Prefix+"Version IN (1,2)","fixture");
        var 予算=new ResourceBudget(1<<20,0);
        var 構成=new ExecutionOptions{ParentBudget=予算,MaximumQueryWorkers=1};
        OptimizationDecision Execute(SqlQueryPlan 計画){
            using var 実行プロファイラー=QueryProfiler.Begin();
            var 行=Assert.Single(計画.Execute(options:構成).Rows);
            Assert.Equal(new object?[]{1,"included",1},行);
            Assert.Equal(0,予算.MemoryBytes);
            var スナップショット=Assert.IsType<OptimizationDecisionSnapshot>(実行プロファイラー.Complete().OptimizationDecisions);
            return Assert.Single(スナップショット.Decisions,項目=>項目.Kind=="IntegerMembership");
        }

        先頭.実行時の校正設定=new(1,25);
        二番目.実行時の校正設定=new(2,0);
        var 別の対象=Execute(修飾名での結果);
        Assert.Equal((long?)2,別の対象.CalibrationPolicyRevision);
        Assert.Contains(new OptimizationDecisionValue("MaximumLowMemoryDelayPercent",0,"%","Configured"),別の対象.Calibration!);
        if(string.IsNullOrWhiteSpace(校正.ProcessorIdentifier)||校正.ProcessorAffinity is null){
            Assert.Equal("CalibrationExpired",別の対象.Reason);
            Assert.DoesNotContain(別の対象.Calibration!,値=>値.Name=="LinearRelativeToHashPercent");
            return;
        }
        Assert.Equal("Hash",別の対象.ActualRoute);
        var 境界での結果=Execute(ローカルの値);
        Assert.Equal("WithinLowMemoryDelayTolerance",境界での結果.Reason);
        Assert.Equal("Linear",境界での結果.ActualRoute);
        Assert.Contains(new OptimizationDecisionCandidate("Hash","Available","WithinLowMemoryDelayTolerance"),境界での結果.Candidates);
        Assert.Contains(new OptimizationDecisionValue("LinearRelativeToHashPercent",25,"%","DerivedFromPriorMeasurement"),境界での結果.Calibration!);
        Assert.Contains(new OptimizationDecisionValue("ReservedMemory",0,"bytes","Observed"),境界での結果.Calibration!);

        二番目.実行時の校正設定=new(3,24.99);
        Assert.Equal("Hash",Execute(修飾名での結果).ActualRoute);
        二番目.実行時の校正設定=new(4,25);
        var 更新した値=Execute(修飾名での結果);
        Assert.Equal((long?)4,更新した値.CalibrationPolicyRevision);
        Assert.Equal("Linear",更新した値.ActualRoute);
        二番目.実行時の校正設定=null;
        var 設定なし=Execute(修飾名での結果);
        Assert.Null(設定なし.CalibrationPolicyRevision);
        Assert.Equal("Hash",設定なし.ActualRoute);
        Assert.DoesNotContain(設定なし.Calibration!,値=>値.Name=="MaximumLowMemoryDelayPercent");
    }

    [Fact]public void CompareFixedRoutesOnTheSameSnapshot(){
        var ログ=Environment.GetEnvironmentVariable("SEAMLESS_INTEGER_MEMBERSHIP_SQL_TRIALS");
        using var 出力=ログ is null?null:new StreamWriter(new FileStream(ログ,FileMode.CreateNew,FileAccess.Write,FileShare.Read)){AutoFlush=true};
        var JSON本文=new JsonSerializerOptions();
        JSON本文.Converters.Add(new JsonStringEnumConverter());
        var 観測した実行ID=Guid.NewGuid();
        var コード版=typeof(SqlQueryEngine).Module.ModuleVersionId;
        var 校正ファイル一覧=new Dictionary<(int,int),string>();
        using var プロセス=Process.GetCurrentProcess();
        var 外側の本文=Environment.GetEnvironmentVariable("SEAMLESS_INTEGER_MEMBERSHIP_OUTER_ROWS");
        var 内側の本文=Environment.GetEnvironmentVariable("SEAMLESS_INTEGER_MEMBERSHIP_INNER_ROWS");
        var 入力形状一覧=new[]{(Outer:64,Inner:2),(Outer:64,Inner:16)};
        var シード一覧=ログ is null?new[]{123}:new[]{123,456,789};
        ReplayCase? 再現入力=null;
        if(Environment.GetEnvironmentVariable("SEAMLESS_INTEGER_MEMBERSHIP_SQL_REPLAY") is{} 再現入力のパス){
            if(ログ is null||外側の本文 is not null||内側の本文 is not null){throw new ArgumentException("再実行には専用ログと保存済み入力を指定してください。");}
            using var ファイル=File.OpenRead(再現入力のパス);
            if(ファイル.Length>2*1024*1024){throw new InvalidDataException("再生入力が上限を超えました。");}
            再現入力=JsonSerializer.Deserialize<ReplayCase>(ファイル,new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ??throw new InvalidDataException("再生入力がありません。");
            if(再現入力 is not{SchemaVersion:1,CandidateId:"11",Strategy:"IntegerMembership",Inputs.Length:>=2 and <=18}
                ||再現入力.Kind is not ("SqlMembershipReplay" or "SqlMembershipDistributionProbe")
                ||再現入力.Kind=="SqlMembershipReplay"&&再現入力.Inputs.Length!=2
                ||再現入力.ProfileBytes is null||!Convert.ToHexString(SHA256.HashData(再現入力.ProfileBytes)).Equals(再現入力.ProfileSha256,StringComparison.OrdinalIgnoreCase)){
                throw new InvalidDataException("SQL再生データまたは校正ファイルの指紋が不正です。");
            }
            using var 保存済み校正=new MemoryStream(再現入力.ProfileBytes);
            var 元の校正=整数存在判定校正.保存済みの校正を読む(保存済み校正,再現入力.TrainingComparisonId);
            if(元の校正.DatabaseModuleVersionId!=コード版||元の校正.OuterRows is <3 or >8192||元の校正.InnerRows is <1 or >1024||
                再現入力.Inputs.Any(比較する試行番号=>比較する試行番号.OuterValues.Length!=元の校正.OuterRows||比較する試行番号.InnerValues.Length!=元の校正.InnerRows)){
                throw new InvalidDataException("再生入力と製品版または校正形状が一致しません。");
            }
            シード一覧=再現入力.Inputs.Select(比較する試行番号=>比較する試行番号.Seed).ToArray();
            Assert.Equal(シード一覧.Length,シード一覧.Distinct().Count());
            入力形状一覧=[((int)元の校正.OuterRows,元の校正.InnerRows)];
            var 移動先=Path.GetDirectoryName(ログ)!;
            var 複製=Path.Combine(移動先,$"IntegerMembership-{観測した実行ID:N}-replay.json");
            using(var 対象=new FileStream(複製,FileMode.CreateNew,FileAccess.Write)){対象.Write(再現入力.ProfileBytes);}
            校正ファイル一覧.Add(入力形状一覧[0],複製);
            ファイル.Position=0;
            using var 要求=new FileStream(Path.Combine(移動先,"sql-replay-input.json"),FileMode.CreateNew,FileAccess.Write);
            ファイル.CopyTo(要求);
        }
        if(外側の本文 is not null||内側の本文 is not null){
            if(!int.TryParse(外側の本文,out var 外側行数)||外側行数 is <3 or >8192||
                !int.TryParse(内側の本文,out var 内側行数)||内側行数 is <1 or >1024){throw new ArgumentException("比較する左件数は3～8192、右件数は1～1024で指定してください。");}
            入力形状一覧=[(外側行数,内側行数)];
        }
        foreach(var シード in シード一覧){
            foreach(var (外側行数,右入力の件数) in ログ is null?入力形状一覧.Take(1):入力形状一覧){
                var ストアのメモリ量=外側行数<=64?1<<16:1<<22;
                using var データベース=OpenDatabase(ストアのメモリ量);
                var 保存済み入力=再現入力?.Inputs.Single(比較する試行番号=>比較する試行番号.Seed==シード);
                int[] キー一覧,値一覧;
                if(保存済み入力 is null){
                    var 乱数=new Random(シード);
                    キー一覧=Enumerable.Range(0,右入力の件数).Select(_=>乱数.Next(右入力の件数*2)).ToArray();
                    値一覧=Enumerable.Range(0,外側行数).Select(_=>乱数.Next(右入力の件数*2)).ToArray();
                    値一覧[0]=値一覧[1]=キー一覧[0];値一覧[2]=-1;
                }else{キー一覧=保存済み入力.InnerValues;値一覧=保存済み入力.OuterValues;}
                using(var 書込処理=データベース.RuntimeSql.BeginTransaction()){
                    for(var 試行番号=0;試行番号<値一覧.Length;試行番号++){データベース.dbo.TypedOrders.Insert(new(試行番号,"item"+試行番号,値一覧[試行番号]));}
                    書込処理.Commit();
                }
                var 期待結果=値一覧.Select((キー,識別子)=>(id:識別子,name:"item"+識別子,key:キー)).Where(行=>キー一覧.Contains(行.key)).ToArray();
                if(保存済み入力 is not null){Assert.Equal(保存済み入力.ExpectedRows,期待結果.Length);}
                var 登録簿=Register(データベース);
                using var スナップショット=登録簿.AcquireRead(["fixture"]);
                var 観測結果=new List<整数存在判定戦略.方式の観測結果>();
                var 条件="Version IN ("+string.Join(",",キー一覧)+")";
                var 比較ID=$"{観測した実行ID:N}/{シード}/{外側行数}x{右入力の件数}";
                整数存在判定校正? 校正=null;
                if(校正ファイル一覧.TryGetValue((外側行数,右入力の件数),out var 保存先のパス)){
                    using var 保存済みの校正値=File.OpenRead(保存先のパス);
                    校正=整数存在判定校正.保存済みの校正を読む(保存済みの校正値,再現入力?.TrainingComparisonId??$"{観測した実行ID:N}/123/{外側行数}x{右入力の件数}");
                }
                var 経路一覧=校正 is null?Routes:[..Routes,Route.Automatic];
                SqlQueryPlan PrepareRoute(Route 観測した経路){
                    if(観測した経路!=Route.Automatic)
                        return Prepare(登録簿,条件,観測した経路,観測結果.Add);
                    using var データ=File.OpenRead(保存先のパス!);
                    var エンジン=new SqlQueryEngine(登録簿,データ,校正!.ComparisonId){存在判定の判断を記録する=観測結果.Add};
                    return エンジン.Prepare(Prefix+条件,"fixture");
                }
                var 計画一覧=経路一覧.ToDictionary(比較する経路=>比較する経路,PrepareRoute);
                var 計測済み=new Dictionary<Route,List<double>>{{Route.Linear,[]},{Route.Hash,[]}};
                var 元の入力=new SqlQueryEngine(登録簿).Prepare(Prefix+条件,"fixture").Execute().Rows.ToArray();
                VerifyRows(元の入力);
                出力?.WriteLine(JsonSerializer.Serialize(new{recordType="comparison",schemaVersion=1,candidateId="11",strategy="IntegerMembership",
                    runId=観測した実行ID,comparisonId=比較ID,codeVersion=コード版,seed=シード,sql=Prefix+条件,outerValues=値一覧,innerValues=キー一覧,
                    replayOf=再現入力?.Kind=="SqlMembershipReplay"?再現入力.SourceRunId:(Guid?)null,sourceComparisonId=保存済み入力?.ComparisonId,
                    distributionProbeOf=再現入力?.Kind=="SqlMembershipDistributionProbe"?再現入力.SourceRunId:(Guid?)null,
                    benchmarkModuleVersionId=typeof(IntegerMembershipTests).Module.ModuleVersionId,
                    runtime=Environment.Version.ToString(),osVersion=Environment.OSVersion.VersionString,
                    processorIdentifier=Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
                    pageBytes=4096,segmentBytes=1<<16,storeMemoryBytes=ストアのメモリ量,trainingComparisonId=校正?.ComparisonId,profileFile=Path.GetFileName(保存先のパス),
                    automaticEntry=校正 is null?null:"SqlQueryEngine.Prepare",timingBoundary="PreparedExecuteToAllRows",
                    expectedRows=期待結果.Length,memoryLimitBytes=1<<20,maximumQueryWorkers=1},JSON本文));
                foreach(var 経路 in 経路一覧){Trial(経路,-1);}
                if(出力 is null){continue;}
                for(var 試行番号=0;試行番号<6;試行番号++){
                    // 3方式が各位置を2回ずつ占める。検証時は通常述語を交互に組の先頭・末尾で測る。
                    var 比較結果=校正 is null?Routes:new[]{Route.Automatic,Route.Linear,Route.Hash};
                    if(校正 is not null&&試行番号%2==0){Trial(Route.SqlPredicate,試行番号);}
                    for(var 順番=0;順番<3;順番++){Trial(比較結果[(試行番号/2+(試行番号%2==0?順番:3-順番))%3],試行番号);}
                    if(校正 is not null&&試行番号%2!=0){Trial(Route.SqlPredicate,試行番号);}
                }
                if(再現入力 is null&&シード==123){
                    double Median(Route 観測した経路){var 時間一覧=計測済み[観測した経路];時間一覧.Sort();return (時間一覧[2]+時間一覧[3])/2;}
                    var 校正済みの結果=new 整数存在判定校正(比較ID,コード版,Environment.Version.ToString(),Environment.OSVersion.VersionString,
                        Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),整数存在判定校正.プロセッサ親和性を読む(),外側行数,右入力の件数,
                        1<<20,1,Median(Route.Linear),Median(Route.Hash)){PageBytes=4096,SegmentBytes=1<<16,StoreMemoryBytes=ストアのメモリ量};
                    var パス=Path.Combine(Path.GetDirectoryName(ログ!)!,$"IntegerMembership-{観測した実行ID:N}-{外側行数}x{右入力の件数}.json");
                    using(var 保存済みの校正値=new FileStream(パス,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                        校正済みの結果.校正値を書き出す(保存済みの校正値);
                    }
                    校正ファイル一覧.Add((外側行数,右入力の件数),パス);
                }
                foreach(var 経路 in 経路一覧){Diagnose(経路,出力);}

                void Diagnose(Route 観測した経路,TextWriter 書込器){
                    var 実行ID=Guid.NewGuid();
                    var 予算=new ResourceBudget(1<<20,0);
                    var 構成=new ExecutionOptions{ParentBudget=予算,MaximumQueryWorkers=1};
                    using var プロファイラー=QueryProfiler.Begin(executionId:実行ID,maximumRegions:1);
                    var 行一覧=計画一覧[観測した経路].Execute(options:構成).Rows.ToArray();
                    VerifyRows(行一覧);
                    Assert.Equal(0,予算.MemoryBytes);
                    var 観測=Assert.Single(観測結果);観測結果.Clear();
                    var 実行記録=Assert.IsType<OptimizationDecisionSnapshot>(プロファイラー.Complete().OptimizationDecisions);
                    Assert.Equal(実行ID,実行記録.ExecutionId);
                    Assert.Equal(0,実行記録.DroppedDecisions);
                    var 判断=Assert.Single(実行記録.Decisions);
                    Assert.Equal("IntegerMembership",判断.Kind);
                    var 条件位置=Assert.IsType<string>(判断.Site);
                    var 述語位置=int.Parse(条件位置,global::System.Globalization.CultureInfo.InvariantCulture);
                    Assert.Equal(Prefix.Length,述語位置);
                    Assert.Equal(観測.選択した方式.ToString(),判断.SelectedRoute);
                    Assert.Equal(観測.実行した方式.ToString(),判断.ActualRoute);
                    Assert.Equal(観測.校正ID,判断.CalibrationId);
                    Assert.Equal(観測.理由,判断.Reason);
                    書込器.WriteLine(JsonSerializer.Serialize(new{recordType="diagnostic",schemaVersion=1,
                        candidateId="11",strategy="IntegerMembership",runId=観測した実行ID,codeVersion=コード版,comparisonId=比較ID,seed=シード,route=観測した経路,executionId=実行ID,
                        predicateOffset=述語位置,decisionSchemaVersion=実行記録.SchemaVersion,droppedDecisions=実行記録.DroppedDecisions,
                        decision=判断,outputRows=行一覧.Length},JSON本文));
                }

                void Trial(Route 観測した経路,int 反復番号){
                    var 試行ID=Guid.NewGuid();
                    var 予算=new ResourceBudget(1<<20,0);
                    var 構成=new ExecutionOptions{ParentBudget=予算,MaximumQueryWorkers=1};
                    プロセス.Refresh();
                    var CPU時間=プロセス.TotalProcessorTime;
                    var 開始時のバイト数=GC.GetAllocatedBytesForCurrentThread();
                    var 開始位置=Stopwatch.GetTimestamp();
                    var 行一覧=計画一覧[観測した経路].Execute(options:構成).Rows.ToArray();
                    var 経過時間=Stopwatch.GetElapsedTime(開始位置).TotalMilliseconds;
                    var 割り当て量=GC.GetAllocatedBytesForCurrentThread()-開始時のバイト数;
                    プロセス.Refresh();
                    var CPUミリ秒=(プロセス.TotalProcessorTime-CPU時間).TotalMilliseconds;
                    var 実際の行一覧=Assert.Single(観測結果);観測結果.Clear();
                    if(観測した経路==Route.Automatic){
                        Assert.Equal("MeasuredFixedMedian",実際の行一覧.理由);
                        Assert.Equal((long?)外側行数,実際の行一覧.既知の外側行数);
                        Assert.Equal(校正!.ComparisonId,実際の行一覧.校正ID);
                        Assert.Equal(校正.HashMilliseconds<校正.LinearMilliseconds?Route.Hash:Route.Linear,実際の行一覧.選択した方式);
                        Assert.Equal(実際の行一覧.選択した方式,実際の行一覧.実行した方式);
                    }else{Assert.Equal(観測した経路,実際の行一覧.実行した方式);}
                    if(反復番号>=0&&計測済み.TryGetValue(観測した経路,out var 時間一覧)){時間一覧.Add(経過時間);}
                    VerifyRows(行一覧);
                    Assert.Equal(0,予算.MemoryBytes);
                    出力?.WriteLine(JsonSerializer.Serialize(new{recordType="trial",schemaVersion=1,candidateId="11",strategy="IntegerMembership",runId=観測した実行ID,codeVersion=コード版,
                        comparisonId=比較ID,trialId=試行ID,seed=シード,outerRows=値一覧.Length,innerRows=キー一覧.Length,
                        iteration=反復番号,route=観測した経路,actual=実際の行一覧,elapsedMilliseconds=経過時間,allocatedBytes=割り当て量,processCpuMilliseconds=CPUミリ秒,
                        peakBudgetBytes=予算.PeakMemoryBytes,processLifetimePeakWorkingSetBytes=プロセス.PeakWorkingSet64,outputRows=行一覧.Length},JSON本文));
                }
                void VerifyRows(object?[][] rows)=>Assert.Equal(期待結果,rows.Select(行=>(Assert.IsType<int>(行[0]),
                    Assert.IsType<string>(行[1]),Assert.IsType<int>(行[2]))).OrderBy(行=>行.Item1).ToArray());
            }
        }
    }
}
