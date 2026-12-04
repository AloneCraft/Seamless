using System.Text.Json.Serialization;

namespace Benchmark.Dynamic.Core;

[JsonConverter(typeof(JsonStringEnumConverter<OptimizationComparisonSiteKind>))]
public enum OptimizationComparisonSiteKind{FLinq,Calibration}

[JsonConverter(typeof(JsonStringEnumConverter<OptimizationComparisonCondition>))]
public enum OptimizationComparisonCondition{Baseline,AOnly,BOnly,Both,Automatic}

public sealed record OptimizationComparisonSite(string Id,OptimizationComparisonSiteKind Kind,string Baseline,string Alternative);

/// <summary>同じ入力上の二つの箇所、固定列、自動対照を再生できる具体ケース。</summary>
public sealed record OptimizationComparisonCase<TInput>(int SchemaVersion,string CaseId,string GeneratorVersion,
    Seed256 Seed,TInput Input,OptimizationComparisonSite A,OptimizationComparisonSite B,IReadOnlyList<OptimizationComparisonCondition> Order){
    public const int CurrentSchemaVersion=1;

    public static OptimizationComparisonCase<TInput> Create(string caseId,string generatorVersion,Seed256 seed,TInput input,
        OptimizationComparisonSite a,OptimizationComparisonSite b)=>new(CurrentSchemaVersion,caseId,generatorVersion,seed,input,a,b,
            Array.AsReadOnly(Enum.GetValues<OptimizationComparisonCondition>()));

    public void Validate(){
        if(this.SchemaVersion!=CurrentSchemaVersion||string.IsNullOrWhiteSpace(this.CaseId)||string.IsNullOrWhiteSpace(this.GeneratorVersion)||
            this.Input is null||!IsValid(this.A)||!IsValid(this.B)||this.A.Id==this.B.Id||this.Order is null||
            this.Order.Count!=Enum.GetValues<OptimizationComparisonCondition>().Length||
            this.Order.Distinct().Count()!=this.Order.Count||this.Order.Any(condition=>!Enum.IsDefined(condition))){
            throw new InvalidDataException("最適化比較の対象、入力、版または比較条件が不正です。");
        }
    }

    /// <summary>初回は保存順。定常では各条件の位置を均等にして往復する。</summary>
    public OptimizationComparisonCondition ConditionAt(int round,int position){
        ArgumentOutOfRangeException.ThrowIfLessThan(round,-1);
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(position,this.Order.Count);
        if(round==-1){return this.Order[position];}
        var direction=position;
        if(round%2!=0){direction=this.Order.Count-1-position;}
        return this.Order[(round/2+direction)%this.Order.Count];
    }

    private static bool IsValid(OptimizationComparisonSite? site)=>site is not null&&Enum.IsDefined(site.Kind)&&
        !string.IsNullOrWhiteSpace(site.Id)&&!string.IsNullOrWhiteSpace(site.Baseline)&&!string.IsNullOrWhiteSpace(site.Alternative)&&
        site.Baseline!=site.Alternative;
}
