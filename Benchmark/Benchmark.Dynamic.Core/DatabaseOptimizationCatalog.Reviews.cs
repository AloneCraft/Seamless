using System.Text.RegularExpressions;

namespace Benchmark.Dynamic.Core;

public static partial class DatabaseOptimizationCatalog{
    private sealed record ReuseReview(string Mechanism,string[] CandidateIds,string[] StrategyIds);

    private static readonly Lazy<ReuseReview[]> ReuseReviews=new(ReadReuseReviews);

    private static string[] ReviewIds(string id,bool forStrategy)=>ReuseReviews.Value
        .Where(review=>(forStrategy?review.StrategyIds:review.CandidateIds).Contains(id,StringComparer.Ordinal))
        .Select(review=>review.Mechanism).ToArray();

    private static void ValidateReuseReviews(IEnumerable<string> candidateIds,IEnumerable<DatabaseCalibrationStrategy> strategies){
        var knownCandidates=candidateIds.ToHashSet(StringComparer.Ordinal);
        var knownStrategies=strategies.Where(strategy=>strategy.EnglishStem is not null)
            .ToDictionary(strategy=>strategy.Id,StringComparer.Ordinal);
        foreach(var review in ReuseReviews.Value){
            if(review.CandidateIds.Any(id=>!knownCandidates.Contains(id))||
                review.StrategyIds.Any(id=>!knownStrategies.TryGetValue(id,out var strategy)||
                    strategy.CandidateIds?.Intersect(review.CandidateIds,StringComparer.Ordinal).Any()!=true)){
                throw new InvalidDataException("横断レビューの候補・戦略の対応が不正です。"+review.Mechanism);
            }
        }
    }

    private static ReuseReview[] ReadReuseReviews(){
        using var reader=OpenLedger();
        while(reader.ReadLine() is{} line&&line!="### 校正候補の横断レビュー登録"){}
        while(reader.ReadLine() is{} line&&line!="```tsv"){
            if(line.StartsWith('#')){throw new InvalidDataException("横断レビューの登録表がありません。");}
        }
        var result=new List<ReuseReview>();
        var mechanisms=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owners=new HashSet<string>(StringComparer.Ordinal);
        while(reader.ReadLine() is{} line){
            if(line=="```"&&result.Count>0){return result.ToArray();}
            var cells=line.Split('\t',StringSplitOptions.TrimEntries);
            if(cells.Length!=11||cells.Any(string.IsNullOrWhiteSpace)||!mechanisms.Add(cells[0])||!owners.Add(cells[1])||
                !Regex.IsMatch(cells[10],@"\[[^\]]+\]\([^)]+\)")){
                throw new InvalidDataException("横断レビューの登録が不正です。"+line);
            }
            var candidates=ReviewLinks(cells[2],CandidateId);
            var strategies=cells[3].StartsWith("— ",StringComparison.Ordinal)&&cells[3].Length>2
                ?[]:ReviewLinks(cells[3],new(@"^D[0-9]{2}$",RegexOptions.CultureInvariant));
            result.Add(new(cells[0],candidates,strategies));
        }
        throw new InvalidDataException("横断レビューの登録表が空か、終端がありません。");
    }

    private static string[] ReviewLinks(string value,Regex idPattern){
        var links=value.Split(',',StringSplitOptions.TrimEntries);
        if(links.Any(id=>!idPattern.IsMatch(id))||links.Distinct(StringComparer.Ordinal).Count()!=links.Length){
            throw new InvalidDataException("横断レビューの対応IDが不正です。"+value);
        }
        return links;
    }
}
