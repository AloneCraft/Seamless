using System.Text.Json;

namespace Benchmark.Dynamic.Core;

public sealed record CalibrationBenchmarkResult(string CandidateId,string Strategy,string InputKind,int OuterRows,int InnerRows,
    string SelectedRoute,bool? Failed,string ComparisonId,string? RunId,string? SourceLog,string? SourceSha256,
    IReadOnlyList<CalibrationBenchmarkResult.Trial> Trials){
    public string? ReplayOf{get;init;}
    public sealed record Trial(string Seed,string? Entry,string? TimingBoundary,string? ActualRoute,string? AlternativeRoute,
        double? AutoMilliseconds,double? SelectedMilliseconds,double? AlternativeMilliseconds,
        double? AutoMinusSelectedMilliseconds,double? AutoMinusAlternativeMilliseconds,
        double? SelectedMinusAlternativeMilliseconds,long? OutputRows){
        public double? SqlPredicateMilliseconds{get;init;}
        public double? AutoMinusSqlPredicateMilliseconds{get;init;}
    }

    public string DisplayName=>$"{this.CandidateId}  {this.InputKind}  {this.OuterRows} × {this.InnerRows}";

    internal static IReadOnlyList<CalibrationBenchmarkResult> Read(JsonElement root){
        if(Field(root,"schemaVersion").GetInt32()!=1||Text(root,"strategy")!="IntegerMembership"||Text(root,"candidateId")!="11"){
            throw new InvalidDataException("この校正結果の戦略または版には未対応です。");
        }
        var results=new List<CalibrationBenchmarkResult>();
        foreach(var profile in Field(root,"profiles").EnumerateArray()){
            var conditions=Field(profile,"conditions");
            var selected=Text(profile,"selectedRoute");
            if(selected is not ("Linear" or "Hash")||Text(profile,"unit")!="ms/operation"){
                throw new InvalidDataException("方式または計測単位を識別できません。");
            }
            var trials=new List<Trial>();
            bool? failed=null;
            var comparison=Text(profile,"comparisonId");
            var performance=Optional(profile,"performance");
            if(profile.TryGetProperty("fixedComparisonsBySeed",out var seeds)){
                foreach(var seed in seeds.EnumerateObject()){
                    var automatic=Optional(seed.Value,"automatic");
                    if(automatic.ValueKind==JsonValueKind.Undefined){continue;}
                    if(Text(automatic,"trainingComparisonId")!=comparison||Text(automatic,"selectedRoute")!=selected){
                        throw new InvalidDataException("検証試行と校正データの対応が不一致です。");
                    }
                    var rows=Optional(seed.Value,"outputRows");
                    var hashMinusLinear=Median(seed.Value,"pairedHashMinusLinear");
                    trials.Add(ReadTrial(seed.Name,automatic,Field(seed.Value,"fixed"),selected,"alternativeRoute",
                        "elapsedMilliseconds",selected=="Hash"?hashMinusLinear:-hashMinusLinear,
                        rows.ValueKind==JsonValueKind.Number?rows.GetInt64():null));
                }
                if(performance.ValueKind!=JsonValueKind.Undefined){
                    failed=performance.GetString() switch{"Fail"=>true,"Pass"=>false,_=>throw new InvalidDataException("性能判定が不明です。")};
                }
            }else if(Text(conditions,"inputKind")=="Array"){
                foreach(var (phase,seedKey) in new[]{("validation","ValidationSeed"),("recheck","RecheckSeed")}){
                    var trial=Optional(profile,phase);
                    if(trial.ValueKind==JsonValueKind.Undefined){continue;}
                    var seed=Optional(performance,seedKey);
                    trials.Add(ReadTrial(seed.ValueKind==JsonValueKind.Number?seed.GetInt32().ToString():"未取得",
                        trial,Field(trial,"fixed"),selected,"alternative","auto",Median(trial,"pairedSelectedMinusAlternative"),null));
                }
                if(performance.ValueKind!=JsonValueKind.Undefined){failed=Field(performance,"Failed").GetBoolean();}
            }else{throw new InvalidDataException("この入力の比較記録には未対応です。");}
            if(failed.HasValue&&(trials.Count!=2||trials.Select(t=>t.Seed).Distinct().Count()!=2||
                trials.Any(t=>t.AutoMinusAlternativeMilliseconds is null)||failed.Value!=trials.All(t=>t.AutoMinusAlternativeMilliseconds>0))){
                throw new InvalidDataException("性能判定と検証シードの組内差が一致しません。");
            }
            results.Add(new(Text(root,"candidateId"),Text(root,"strategy"),Text(conditions,"inputKind"),
                Field(conditions,"outerRows").GetInt32(),Field(conditions,"innerRows").GetInt32(),selected,failed,
                comparison,OptionalText(root,"runId"),OptionalText(root,"sourceLog"),OptionalText(root,"sourceSha256"),trials.AsReadOnly()){
                    ReplayOf=OptionalText(root,"replayOf")
                });
        }
        if(results.Count==0){throw new InvalidDataException("表示できる校正結果がありません。");}
        return results.AsReadOnly();
    }

    private static Trial ReadTrial(string seed,JsonElement automatic,JsonElement fixedTimes,string selected,
        string alternativeField,string autoField,double? selectedMinusAlternative,long? rows){
        var alternative=Text(automatic,alternativeField);
        if(alternative==selected||alternative is not ("Linear" or "Hash")){throw new InvalidDataException("未選択方式が不正です。");}
        return new(seed,OptionalText(automatic,"entry"),OptionalText(automatic,"timingBoundary"),
            OptionalText(automatic,"actualRoute"),alternative,
            Median(automatic,autoField),Median(fixedTimes,selected),Median(fixedTimes,alternative),
            Median(automatic,"pairedAutoMinusSelected"),Median(automatic,"pairedAutoMinusAlternative"),selectedMinusAlternative,rows){
                SqlPredicateMilliseconds=Median(fixedTimes,"SqlPredicate"),
                AutoMinusSqlPredicateMilliseconds=Median(automatic,"pairedAutoMinusSqlPredicate")
            };
    }

    private static double? Median(JsonElement source,string key){
        var value=Optional(Optional(source,key),"median");
        if(value.ValueKind==JsonValueKind.Undefined){return null;}
        if(value.ValueKind!=JsonValueKind.Number||!value.TryGetDouble(out var number)||!double.IsFinite(number)){
            throw new InvalidDataException("中央値を読み取れません。");
        }
        return number;
    }
    private static JsonElement Optional(JsonElement source,string key)=>
        source.ValueKind==JsonValueKind.Object&&source.TryGetProperty(key,out var value)&&value.ValueKind!=JsonValueKind.Null?value:default;
    private static JsonElement Field(JsonElement source,string key)=>Optional(source,key) is {ValueKind:not JsonValueKind.Undefined} value
        ?value:throw new InvalidDataException($"校正結果の項目 {key} がありません。");
    private static string Text(JsonElement source,string key)=>Field(source,key).GetString()??throw new InvalidDataException(key);
    private static string? OptionalText(JsonElement source,string key)=>Optional(source,key) is{ValueKind:JsonValueKind.String} value?value.GetString():null;
}
