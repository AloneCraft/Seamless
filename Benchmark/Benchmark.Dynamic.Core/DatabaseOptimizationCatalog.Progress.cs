using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace Benchmark.Dynamic.Core;

public static partial class DatabaseOptimizationCatalog{
    private const string ProgressHeading="### 戦略別の到達工程と再開地点";
    private static readonly string[] ProgressStages=["definition","comparator","measurement","profile","product","runtime","regression"];

    private static void CollectProgressStrategyMappings(string line,HashSet<(string CandidateId,string StrategyId)> mappings){
        var cells=line.Split('|',StringSplitOptions.TrimEntries);
        if(cells.Length==9&&cells[6]!="—"&&cells[7]!="—"){
            foreach(var candidateId in cells[7].Split(',',StringSplitOptions.TrimEntries)){
                mappings.Add((candidateId,cells[1]));
            }
        }
    }

    private static void ReadProgressRow(string line,Dictionary<string,Dictionary<string,DatabaseCalibrationProgress>> progress){
        var cells=line.Split('|',StringSplitOptions.TrimEntries);
        var candidateId=cells[1];
        if(candidateId is "候補ID" or "---"){
            return;
        }
        if(!候補IDの形式.IsMatch(candidateId)){
            throw new InvalidDataException($"到達工程の候補IDが不正です。{candidateId}");
        }
        if(cells.Length!=14||cells[0].Length!=0||cells[^1].Length!=0||cells.Skip(1).Take(12).Any(string.IsNullOrWhiteSpace)||
            !Regex.IsMatch(cells[2],@"^D[0-9]{2}$",RegexOptions.CultureInvariant)){
            throw new InvalidDataException("到達工程の列または戦略IDが不正です。"+line);
        }
        var strategyId=cells[2];
        var stages=new Dictionary<string,DatabaseCalibrationStage>(StringComparer.Ordinal);
        for(var index=0;index<ProgressStages.Length;index++){
            var stage=ProgressStages[index];
            var parts=cells[index+3].Split(' ',2);
            if(parts.Length!=2||string.IsNullOrWhiteSpace(parts[1])){
                throw new InvalidDataException($"到達工程の状態または根拠がありません。{candidateId} {strategyId} {stage}");
            }
            var status=parts[0] switch{
                "確認"=>DatabaseCalibrationStageStatus.Verified,
                "一部"=>DatabaseCalibrationStageStatus.Partial,
                "未完了"=>DatabaseCalibrationStageStatus.Incomplete,
                "適用外"=>DatabaseCalibrationStageStatus.NotApplicable,
                _=>throw new InvalidDataException($"到達工程の状態が不明です。{candidateId} {strategyId} {stage}"),
            };
            var basis=parts[1];
            if((status is DatabaseCalibrationStageStatus.Verified or DatabaseCalibrationStageStatus.Partial)&&
                !Regex.IsMatch(basis,@"\[[^\]\n]+\]\([^)\n]+\)",RegexOptions.CultureInvariant)){
                throw new InvalidDataException($"到達工程の証跡がありません。{candidateId} {strategyId} {stage}");
            }
            stages.Add(stage,new(status,basis));
        }
        if(!progress.TryGetValue(candidateId,out var strategies)){
            strategies=new(StringComparer.Ordinal);
            progress.Add(candidateId,strategies);
        }
        if(!strategies.TryAdd(strategyId,new(new ReadOnlyDictionary<string,DatabaseCalibrationStage>(stages),cells[10],cells[11],cells[12]))){
            throw new InvalidDataException($"到達工程が重複しています。{candidateId} {strategyId}");
        }
    }
}
