using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal sealed class PipelineStage(
    PipelineStageKind kind,
    FuncFragment? func,
    string? value,
    string inputType,
    string outputType,
    FuncFragment? secondFunc = null,
    FuncFragment? thirdFunc = null,
    Enumerable? secondSource = null,
    string? innerElementType = null,
    string? keyType = null,
    bool usesIndex = false,
    bool descending = false,
    bool innerIsArray = false,
    bool innerIsList = false,
    bool containsNoHoist = false,
    GroupByAggregatePlan? aggregatePlan = null,
    GroupByAggregatePlan? aggregateCandidate = null) {
    public PipelineStageKind Kind { get; } = kind;
    public FuncFragment? Func { get; } = kind is PipelineStageKind.DistinctBy or PipelineStageKind.UnionBy or PipelineStageKind.ExceptBy or PipelineStageKind.IntersectBy&&func is not null?KeySelector.Of(func).Function:func;
    public FuncFragment? SecondFunc { get; } = secondFunc;
    public FuncFragment? ThirdFunc { get; } = thirdFunc;
    public string? Value { get; } = value;
    public string InputType { get; } = inputType;
    public string OutputType { get; } = outputType;
    public Enumerable? SecondSource { get; } = secondSource;
    public string? InnerElementType { get; } = innerElementType;
    // SelectMany の collection selector が配列 (T[]) を返す場合、IEnumerator<T> を介さず
    // インデックスベースで直接走査する specialize パスを使う。
    public bool InnerIsArray { get; } = innerIsArray;
    public bool InnerIsList { get; } = innerIsList;
    // Append / Prepend の要素の式を、問い合わせの前に1回だけ評価する必要があるか(呼び出しや書き換える変数を含む)。
    internal bool ElementNeedsEvaluation { get; init; }
    // Reverse の手前に、何かを書き換えるか例外を出しうるラムダがあり、元の順に評価してからでないと逆順に読めないか。
    internal bool NeedsForwardEvaluation { get; init; }
    // 並べ替えか Reverse を含む問い合わせのどこかに、何かを書き換えるラムダがあるか。あれば、鍵を評価しないことも、評価の順序を変えることもできない。
    internal bool WritesInQuery { get; init; }
    internal EnumeratedSourcePlan? InnerWhere { get; init; }
    public string? KeyType { get; } = keyType;
    public bool UsesIndex { get; } = usesIndex;
    public bool Descending { get; } = descending;
    public GroupByAggregatePlan? AggregatePlan { get; } = aggregatePlan;
    // 融合できる集約の候補(段を作るときに解析だけしておく)。融合するかは、段の並びが揃った後で GroupByFusionPass が下流の要求を見て決める。
    // GroupBy の後の Select の段(Select の形)か、結果選択子つきの GroupBy の段(結果選択子の形)に付く。
    public GroupByAggregatePlan? AggregateCandidate { get; } = aggregateCandidate;
    internal IEnumerable<FuncFragment> Functions() {
        if(this.Func is{} first){yield return first;}
        if(this.SecondFunc is{} second){yield return second;}
        if(this.ThirdFunc is{} third){yield return third;}
        if(this.AggregatePlan is{} plan){
            foreach(var item in plan.Items){
                if(item.InnerFunc is{} inner){yield return inner;}
            }
        }
    }

    internal bool HasParallelHint{get;set;}
    public bool ContainsNoHoist { get; } = containsNoHoist
        ||func?.ContainsNoHoist==true
        ||secondFunc?.ContainsNoHoist==true
        ||thirdFunc?.ContainsNoHoist==true
        ||(value is not null&&EvaluationMarkAnalysis.LooksLikeNoHoistText(value));
}
