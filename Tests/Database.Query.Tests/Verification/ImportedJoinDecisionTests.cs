using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
        const string 主キー探索の切替="Seamless.FLinq.CompareImportedJoinPrimaryKey";
        var 識別子=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var 一致候補=識別子 with{Ordinal=2,Name="MatchId"};
        var ペイロード=識別子 with{Ordinal=2,Name="Payload"};
        var カタログ=new DatabaseCatalog("JoinDecisionFixture",[
            new SchemaCatalog("dbo",[
                new TableCatalog("LeftRows",[識別子,一致候補],new("PK_LeftRows",[new("Id",false)])),
                new TableCatalog("RightRows",[識別子,ペイロード],new("PK_RightRows",[new("Id",false)]))
            ],[new ViewCatalog("Matches",[識別子,ペイロード],null,
                "CREATE VIEW dbo.Matches AS SELECT l.Id,r.Payload FROM dbo.LeftRows l INNER JOIN dbo.RightRows r ON l.MatchId=r.Id")])
        ],DefaultCollation:"Latin1_General_100_BIN2");
        var 生成結果=CSharpDatabaseGenerator.Generate(カタログ,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var 入力元一覧=生成結果.Files.Select(ファイル=>{
            var ルート=CSharpSyntaxTree.ParseText(ファイル.Content,new CSharpParseOptions(LanguageVersion.CSharp14)).GetRoot();
            var 一致した行=ルート.DescendantNodes().OfType<PropertyDeclarationSyntax>().SingleOrDefault(プロパティ=>
                プロパティ.Identifier.ValueText=="Matches"&&プロパティ.Parent is ExtensionBlockDeclarationSyntax);
            if(一致した行?.Parent is not ExtensionBlockDeclarationSyntax 拡張メソッド)
                return new NativeSourceFile(ファイル.RelativePath,ファイル.Content);
            var 関数の宣言=SyntaxFactory.ParseMemberDeclaration($"public {一致した行.Type} MatchFunction(int unused)=>{一致した行.ExpressionBody!.Expression};",
                options:new CSharpParseOptions(LanguageVersion.CSharp14))!;
            return new NativeSourceFile(ファイル.RelativePath,ルート.ReplaceNode(拡張メソッド,拡張メソッド.AddMembers(関数の宣言)).ToFullString());
        });
        var 公開成果物=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("join-decision-fixture",入力元一覧));
        Assert.True(!公開成果物.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,公開成果物.Diagnostics));
        var 読み込みコンテキスト=new AssemblyLoadContext(nameof(ImportedJoinDecisionTests),true);
        var 直前の値=AppContext.TryGetSwitch(主キー探索の切替,out var 以前の有効値)&&以前の有効値;
        try{
            using var バイト数=new MemoryStream(公開成果物.AssemblyBytes.ToArray());
            var アセンブリ=読み込みコンテキスト.LoadFromStream(バイト数);
            var 型=アセンブリ.GetType(生成結果.TypeNamespace+"."+生成結果.DatabaseName,true)!;
            var 判定型名=生成結果.TypeNamespace+".Statistics.Views.dbo.Matches";
            var 関数の判定型名=生成結果.TypeNamespace+".Statistics.Functions.dbo.MatchFunction";
            var 判定型=アセンブリ.GetType(判定型名,throwOnError:true)!;
            Assert.NotNull(アセンブリ.GetType(関数の判定型名,throwOnError:true));
            var 選択メソッド=Assert.Single(判定型.GetMethods(BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.DeclaredOnly));
            Assert.Equal("SelectStrategy",選択メソッド.Name);
            Assert.Equal(typeof(PlanCalibrationSnapshot),選択メソッド.GetParameters()[0].ParameterType);
            Assert.Equal(typeof(int),選択メソッド.GetParameters()[1].ParameterType);
            Assert.Equal(typeof(StrategySelectionInput).MakeByRefType(),選択メソッド.GetParameters()[2].ParameterType);
            Assert.True(選択メソッド.GetParameters()[2].IsIn);
            using var データベース=Open(観測した空の入力:false);
            using var 空の入力=Open(観測した空の入力:true);
            var ハッシュ=Verify(データベース,有効か:false,"Hash","HashSwitchDisabled",[(1,11),(2,11)]);
            var 主キー探索=Verify(データベース,有効か:true,"PrimaryKey","PrimaryKey",[(1,11),(2,11)]);
            Assert.Equal(ハッシュ,主キー探索);
            Assert.Equal(主キー探索,Verify(空の入力,有効か:true,"EmptyRight","EmptyRight",[]));
            var 関数の結合箇所=Verify(データベース,有効か:true,"PrimaryKey","PrimaryKey",[(1,11),(2,11)],"dbo.MatchFunction",[0]);
            var 計画属性一覧=アセンブリ.GetTypes().SelectMany(対象型=>対象型.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|
                    BindingFlags.Static|BindingFlags.Instance|BindingFlags.DeclaredOnly))
                .SelectMany(メソッド=>メソッド.GetCustomAttributesData())
                .Where(属性=>属性.AttributeType.FullName=="Seamless.FLinq.ExecutionPlanAttribute");
            var ビューの計画ノード=new List<JsonElement>();
            var 関数の計画ノード=new List<JsonElement>();
            foreach(var 属性 in 計画属性一覧){
                using var 計画=JsonDocument.Parse(Assert.IsType<string>(属性.ConstructorArguments[1].Value));
                foreach(var ノード in 計画.RootElement.GetProperty("Nodes").EnumerateArray()){
                    var プロパティ一覧=ノード.GetProperty("Properties");
                    if(プロパティ一覧.TryGetProperty("OptimizationDecision.Site",out var 演算箇所)&&演算箇所.GetString()==主キー探索){
                        Assert.Equal(2,計画.RootElement.GetProperty("SchemaVersion").GetInt32());
                        ビューの計画ノード.Add(ノード.Clone());
                    }else if(プロパティ一覧.TryGetProperty("OptimizationDecision.Site",out 演算箇所)&&演算箇所.GetString()==関数の結合箇所){
                        関数の計画ノード.Add(ノード.Clone());
                    }
                }
            }
            var 対応する計画ノード=Assert.Single(ビューの計画ノード);
            var 計画メタデータ=対応する計画ノード.GetProperty("Properties");
            Assert.Equal("ImportedIntegralPrimaryKey",計画メタデータ.GetProperty("OptimizationDecision.Proof").GetString());
            Assert.Equal("Hash,PrimaryKey",計画メタデータ.GetProperty("OptimizationDecision.Candidates").GetString());
            Assert.Equal("ReadSnapshot",計画メタデータ.GetProperty("OptimizationDecision.Calibration").GetString());
            Assert.Equal("global::"+判定型名,計画メタデータ.GetProperty("OptimizationDecision.Selector").GetString());
            Assert.Equal("global::"+関数の判定型名,Assert.Single(関数の計画ノード).GetProperty("Properties")
                .GetProperty("OptimizationDecision.Selector").GetString());
            output.WriteLine(対応する計画ノード.GetRawText());
            using var 旧形式=QueryProfiler.Begin();
            Assert.Null(旧形式.Complete().OptimizationDecisions);

            DatabaseContainer Open(bool 観測した空の入力){
                var 構成=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
                var 値=(DatabaseContainer)Activator.CreateInstance(型,[構成])!;
                try{GeneratedDatabaseLoader.Load(値,生成結果.Tables,new Seed(観測した空の入力));return 値;}
                catch{値.Dispose();throw;}
            }
            string Verify(DatabaseContainer 観測した値,bool 有効か,string 経路,string 理由,(int Id,int Payload)[] 期待結果,
                string クエリ名="dbo.Matches",object?[]? 実引数=null){
                AppContext.SetSwitch(主キー探索の切替,有効か);
                var クエリ実行ID=Guid.NewGuid();
                using var 実行プロファイラー=QueryProfiler.Begin(executionId:クエリ実行ID);
                var クエリ=Assert.Single(観測した値.Queries,比較するクエリ=>比較するクエリ.Name==クエリ名);
                using(var 結果=クエリ.Execute(観測した値,実引数??[])){
                    var 行一覧=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(結果.Value));
                    var 実際の結果=行一覧.Cast<object>().Select(行=>((int)行.GetType().GetProperty("Id")!.GetValue(行)!,
                        (int)行.GetType().GetProperty("Payload")!.GetValue(行)!)).OrderBy(行=>行.Item1).ToArray();
                    Assert.Equal(期待結果,実際の結果);
                }
                var スナップショット=Assert.IsType<OptimizationDecisionSnapshot>(実行プロファイラー.Complete().OptimizationDecisions);
                Assert.Equal(1,スナップショット.SchemaVersion);
                Assert.Equal(クエリ実行ID,スナップショット.ExecutionId);
                Assert.Equal(0,スナップショット.DroppedDecisions);
                var 判断=Assert.Single(スナップショット.Decisions);
                Assert.Equal("JoinLookup",判断.Kind);
                Assert.Equal((route:経路,reason:理由),(判断.ActualRoute,判断.Reason));
                Assert.Equal(new[]{"Hash","PrimaryKey"},判断.Candidates.Select(候補=>候補.Route));
                Assert.Equal(経路=="Hash"?"Hash":"PrimaryKey",Assert.Single(判断.Candidates,候補の項目=>候補の項目.Status=="Selected").Route);
                Assert.Null(判断.Calibration);
                var 演算箇所=Assert.IsType<string>(判断.Site);
                output.WriteLine(JsonSerializer.Serialize(スナップショット,new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                return 演算箇所;
            }
        }finally{AppContext.SetSwitch(主キー探索の切替,直前の値);読み込みコンテキスト.Unload();}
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
