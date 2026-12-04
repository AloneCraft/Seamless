using System.Text.Json;

namespace Benchmark.Dynamic.Core;

public sealed record CalibrationBenchmarkResult(string CandidateId,string Strategy,string InputKind,int OuterRows,int InnerRows,
    string SelectedRoute,bool? Failed,string ComparisonId,string? RunId,string? SourceLog,string? SourceSha256,
    IReadOnlyList<CalibrationBenchmarkResult.Trial> Trials){
    public string? ReplayOf{get;init;}
    public IReadOnlyList<Diagnostic> Diagnostics{get;init;}=[];
    public sealed record Diagnostic(string Seed,string Route,Guid? RunId,Guid? ExecutionId,string? ComparisonId,
        int? PredicateOffset,string? SelectedRoute,string? ActualRoute,string? Reason,string? CalibrationId);

    public sealed record Trial(string Seed,string? Entry,string? TimingBoundary,string? ActualRoute,string? AlternativeRoute,
        double? AutoMilliseconds,double? SelectedMilliseconds,double? AlternativeMilliseconds,
        double? AutoMinusSelectedMilliseconds,double? AutoMinusAlternativeMilliseconds,
        double? SelectedMinusAlternativeMilliseconds,long? OutputRows){
        public double? SqlPredicateMilliseconds{get;init;}
        public double? AutoMinusSqlPredicateMilliseconds{get;init;}
    }

    public string DisplayName=>$"{this.CandidateId}  {this.InputKind}  {this.OuterRows} × {this.InnerRows}";

    internal static IReadOnlyList<CalibrationBenchmarkResult> 校正の比較結果を読む(JsonElement ルート){
        if(必須項目を読む(ルート,"schemaVersion").GetInt32()!=1||文字列を読む(ルート,"strategy")!="IntegerMembership"||文字列を読む(ルート,"candidateId")!="11"){
            throw new InvalidDataException("この校正結果の戦略または版には未対応です。");
        }
        var 結果一覧=new List<CalibrationBenchmarkResult>();
        foreach(var 校正 in 必須項目を読む(ルート,"profiles").EnumerateArray()){
            var 条件=必須項目を読む(校正,"conditions");
            var 選択経路=文字列を読む(校正,"selectedRoute");
            if(選択経路 is not ("Linear" or "Hash")||文字列を読む(校正,"unit")!="ms/operation"){
                throw new InvalidDataException("方式または計測単位を識別できません。");
            }
            var 試行一覧=new List<Trial>();
            var 診断一覧=new List<Diagnostic>();
            bool? 失敗したか=null;
            var 比較ID=文字列を読む(校正,"comparisonId");
            var 性能記録=省略可能な項目を読む(校正,"performance");
            if(校正.TryGetProperty("fixedComparisonsBySeed",out var シード別記録)){
                foreach(var シード in シード別記録.EnumerateObject()){
                    診断を読む(シード.Name,シード.Value,診断一覧);
                    var 自動方式=省略可能な項目を読む(シード.Value,"automatic");
                    if(自動方式.ValueKind==JsonValueKind.Undefined){continue;}
                    if(文字列を読む(自動方式,"trainingComparisonId")!=比較ID||文字列を読む(自動方式,"selectedRoute")!=選択経路){
                        throw new InvalidDataException("検証試行と校正データの対応が不一致です。");
                    }
                    var 行一覧=省略可能な項目を読む(シード.Value,"outputRows");
                    var ハッシュと線形の時間差=中央値を読む(シード.Value,"pairedHashMinusLinear");
                    試行一覧.Add(試行を読む(シード.Name,自動方式,必須項目を読む(シード.Value,"fixed"),選択経路,"alternativeRoute",
                        "elapsedMilliseconds",選択経路=="Hash"?ハッシュと線形の時間差:-ハッシュと線形の時間差,
                        行一覧.ValueKind==JsonValueKind.Number?行一覧.GetInt64():null));
                }
                if(性能記録.ValueKind!=JsonValueKind.Undefined){
                    失敗したか=性能記録.GetString() switch{"Fail"=>true,"Pass"=>false,_=>throw new InvalidDataException("性能判定が不明です。")};
                }
            }else if(文字列を読む(条件,"inputKind")=="Array"){
                foreach(var (段階,シードの項目名) in new[]{("validation","ValidationSeed"),("recheck","RecheckSeed")}){
                    var 試行=省略可能な項目を読む(校正,段階);
                    if(試行.ValueKind==JsonValueKind.Undefined){continue;}
                    var シード=省略可能な項目を読む(性能記録,シードの項目名);
                    試行一覧.Add(試行を読む(シード.ValueKind==JsonValueKind.Number?シード.GetInt32().ToString():"未取得",
                        試行,必須項目を読む(試行,"fixed"),選択経路,"alternative","auto",中央値を読む(試行,"pairedSelectedMinusAlternative"),null));
                }
                if(性能記録.ValueKind!=JsonValueKind.Undefined){失敗したか=必須項目を読む(性能記録,"Failed").GetBoolean();}
            }else{throw new InvalidDataException("この入力の比較記録には未対応です。");}
            if(失敗したか.HasValue&&(試行一覧.Count!=2||試行一覧.Select(対象型=>対象型.Seed).Distinct().Count()!=2||
                試行一覧.Any(対象型=>対象型.AutoMinusAlternativeMilliseconds is null)||失敗したか.Value!=試行一覧.All(対象型=>対象型.AutoMinusAlternativeMilliseconds>0))){
                throw new InvalidDataException("性能判定と検証シードの組内差が一致しません。");
            }
            結果一覧.Add(new(文字列を読む(ルート,"candidateId"),文字列を読む(ルート,"strategy"),文字列を読む(条件,"inputKind"),
                必須項目を読む(条件,"outerRows").GetInt32(),必須項目を読む(条件,"innerRows").GetInt32(),選択経路,失敗したか,
                比較ID,省略可能な文字列を読む(ルート,"runId"),省略可能な文字列を読む(ルート,"sourceLog"),省略可能な文字列を読む(ルート,"sourceSha256"),試行一覧.AsReadOnly()){
                    ReplayOf=省略可能な文字列を読む(ルート,"replayOf"),
                    Diagnostics=診断一覧.AsReadOnly()
                });
        }
        if(結果一覧.Count==0){throw new InvalidDataException("表示できる校正結果がありません。");}
        return 結果一覧.AsReadOnly();
    }

    private static void 診断を読む(string シード,JsonElement 試行,List<Diagnostic> 診断一覧){
        var 記録=省略可能な項目を読む(試行,"diagnostics");
        if(記録.ValueKind==JsonValueKind.Undefined){return;}
        if(記録.ValueKind!=JsonValueKind.Object){throw new InvalidDataException("シード別の実行診断を識別できません。");}
        foreach(var 方式 in 記録.EnumerateObject()){
            if(方式.Value.ValueKind!=JsonValueKind.Object){throw new InvalidDataException("方式別の実行診断を識別できません。");}
            var 判断=省略可能な項目を読む(方式.Value,"decision");
            var 述語位置=省略可能な項目を読む(方式.Value,"predicateOffset");
            診断一覧.Add(new(シード,方式.Name,省略可能な識別子を読む(方式.Value,"runId"),
                省略可能な識別子を読む(方式.Value,"executionId"),省略可能な文字列を読む(方式.Value,"comparisonId"),
                述語位置.ValueKind==JsonValueKind.Number&&述語位置.TryGetInt32(out var 位置)?位置:null,
                省略可能な文字列を読む(判断,"SelectedRoute"),省略可能な文字列を読む(判断,"ActualRoute"),
                省略可能な文字列を読む(判断,"Reason"),省略可能な文字列を読む(判断,"CalibrationId")));
        }
    }

    private static Guid? 省略可能な識別子を読む(JsonElement 入力元,string キー)=>
        省略可能な項目を読む(入力元,キー) is{ValueKind:JsonValueKind.String} 値&&値.TryGetGuid(out var 識別子)?識別子:null;

    private static Trial 試行を読む(string シード,JsonElement 自動校正か,JsonElement 固定方式の時間一覧,string 選択経路,
        string 対照方式の項目名,string 自動方式の項目名,double? 選択方式と対照方式の時間差,long? 行一覧){
        var 対照方式=文字列を読む(自動校正か,対照方式の項目名);
        if(対照方式==選択経路||対照方式 is not ("Linear" or "Hash")){throw new InvalidDataException("未選択方式が不正です。");}
        return new(シード,省略可能な文字列を読む(自動校正か,"entry"),省略可能な文字列を読む(自動校正か,"timingBoundary"),
            省略可能な文字列を読む(自動校正か,"actualRoute"),対照方式,
            中央値を読む(自動校正か,自動方式の項目名),中央値を読む(固定方式の時間一覧,選択経路),中央値を読む(固定方式の時間一覧,対照方式),
            中央値を読む(自動校正か,"pairedAutoMinusSelected"),中央値を読む(自動校正か,"pairedAutoMinusAlternative"),選択方式と対照方式の時間差,行一覧){
                SqlPredicateMilliseconds=中央値を読む(固定方式の時間一覧,"SqlPredicate"),
                AutoMinusSqlPredicateMilliseconds=中央値を読む(自動校正か,"pairedAutoMinusSqlPredicate")
            };
    }

    private static double? 中央値を読む(JsonElement 入力元,string キー){
        var 値=省略可能な項目を読む(省略可能な項目を読む(入力元,キー),"median");
        if(値.ValueKind==JsonValueKind.Undefined)
            return null;
        if(値.ValueKind!=JsonValueKind.Number||!値.TryGetDouble(out var 数値)||!double.IsFinite(数値)){
            throw new InvalidDataException("中央値を読み取れません。");
        }
        return 数値;
    }
    private static JsonElement 省略可能な項目を読む(JsonElement 入力元,string キー)=>
        入力元.ValueKind==JsonValueKind.Object&&入力元.TryGetProperty(キー,out var 値)&&値.ValueKind!=JsonValueKind.Null?値:default;
    private static JsonElement 必須項目を読む(JsonElement 入力元,string キー)=>省略可能な項目を読む(入力元,キー) is{ValueKind:not JsonValueKind.Undefined} 値
        ?値:throw new InvalidDataException($"校正結果の項目 {キー} がありません。");
    private static string 文字列を読む(JsonElement 入力元,string キー)=>必須項目を読む(入力元,キー).GetString()??throw new InvalidDataException(キー);
    private static string? 省略可能な文字列を読む(JsonElement 入力元,string キー)=>省略可能な項目を読む(入力元,キー) is{ValueKind:JsonValueKind.String} 値?値.GetString():null;
}
