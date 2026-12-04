using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace Benchmark.Dynamic.Core;

public sealed record DatabaseOptimizationCandidate(string Id,string Title,string? Description,string Decision,string Evidence){
    public IReadOnlyList<string> ReviewMechanisms{get;init;}=[];
    public IReadOnlyDictionary<string,DatabaseCalibrationProgress> Progress{get;init;}=
        ReadOnlyDictionary<string,DatabaseCalibrationProgress>.Empty;
    public string DisplayName=>this.Id+"  "+this.Title;
}

public sealed record DatabaseOptimizationTerm(string Name,string Description);

public sealed record DatabaseCalibrationStrategy(string Id,string Name,string Implementation,string Measurements,string Decision){
    public IReadOnlyList<string> ReviewMechanisms{get;init;}=[];
    public string? EnglishStem{get;init;}
    public IReadOnlyList<string>? CandidateIds{get;init;}
    public string DisplayName=>this.Id+"  "+this.Name;
}

public static partial class DatabaseOptimizationCatalog{
    private const string 校正台帳のリソース名="DatabaseOptimizationLedger.md";
    private static readonly Regex 候補IDの形式=new(@"^[0-9]{2}[a-z]*$",RegexOptions.CultureInvariant);
    private static readonly Lazy<ReadOnlyCollection<DatabaseOptimizationCandidate>> 候補一覧=new(候補を台帳から読む);
    private static readonly Lazy<ReadOnlyCollection<DatabaseCalibrationStrategy>> 校正戦略一覧=new(校正戦略を読む);
    public static IReadOnlyList<DatabaseCalibrationStrategy> CalibrationStrategies=>校正戦略一覧.Value;

    private static readonly IReadOnlyDictionary<string,(string Title,string Description)> 候補の表示名=
        new Dictionary<string,(string,string)>(StringComparer.Ordinal){
            ["01"]=("ログ順走査","書き込まれた順に行を読むことで、離れたページを行き来する回数を減らします。"),
            ["02"]=("ハッシュ索引走査のチェーン内プリフェッチ","現在の行を処理している間に次の候補が入ったページを読み始めます。必要になるまでに読めれば待ち時間が減ります。"),
            ["04"]=("型付きデシリアライズ","保存されたバイト列を行に戻すとき、列の型を調べ直さず、分かっている型で直接読みます。"),
            ["05a"]=("ページ単位のMVCC可視性判定","ページ内の行がすべて同じ読み取り時点で見えると証明できれば、各行で見える版を探し直す手間を省けます。"),
            ["07"]=("列プルーニング","結果や条件で使う列だけを読み、ほかの列をバイト列から組み立てる費用を減らします。"),
            ["16"]=("主キー検索による等価結合","左の行が持つキーで右の表を直接引きます。左の行が少ないと、右の表を全部読んで照合表を作るより費用を抑えられることがあります。"),
            ["17"]=("結合枝の先行実行","外側の行に依存しない結合を先に一度済ませます。その結果を繰り返し使う場合に、同じ照合を何度も行う手間を省けます。"),
            ["26"]=("ビュー展開後の述語押し下げ","ビュー内部まで展開し、必要な列がそろったところで早めに絞り込みます。後続の結合や処理に渡す行を減らせます。"),
            ["27"]=("非相関サブクエリの遅延一回評価","外側の行を変えても値が変わらない副問い合わせは、同じ読み取りの中で最初に必要になったときに評価し、その値を使い回せます。"),
            ["29"]=("GROUP BY・DISTINCTの入力削減","集約や重複の除去を始める前に、結果の意味を保ちながら渡す行や保持する列を減らします。"),
            ["29i"]=("索引端点によるMIN・MAX","順序の付いた索引があれば、条件に合う最初または最後の値で最小値・最大値が決まることがあります。"),
            ["29k"]=("増分ソート","先頭の並べ替えキーで既に順序がそろっていれば、同じ値の行の中で残りのキーを並べます。"),
            ["35d"]=("SQL Serverとの全行取得比較","同じデータを最後の行まで読み、値、同じ行が出る回数、処理時間、使った資源を比べます。"),
        };

    public static IReadOnlyList<DatabaseOptimizationCandidate> All=>候補一覧.Value;

    public static IReadOnlyList<DatabaseOptimizationTerm> Terms{get;}=Array.AsReadOnly(new DatabaseOptimizationTerm[]{
        new("非相関クエリ","副問い合わせの中で外側の行を参照しない形です。例えば、全商品の平均価格を出す式は、いま見ている商品が変わっても同じ値になります。"),
        new("相関クエリ","副問い合わせの中から外側の行を参照する形です。例えば、いま見ている顧客の注文数は、顧客が変われば値も変わり得ます。"),
        new("葉への述語押し下げ","条件を、必要な列がそろう最初の場所まで移します。基表の列だけで判定できる条件なら、結合する前にその表で行を絞れます。"),
        new("デカルト積","左右の表の行をすべての組み合わせで結合します。左に3行、右に4行あれば12組です。"),
        new("主キー検索","行を一意に指定するキーで、表の索引から該当する行を直接探します。例えば、顧客番号からその顧客を取り出します。"),
        new("等価結合","値が等しい組を返す結合です。例えば、注文の顧客番号と顧客表の顧客番号が同じ行を組み合わせます。"),
        new("ハッシュ結合","片側の行をキー別の照合表にまとめ、もう片側を読みながら該当するキーを引く結合です。"),
        new("遅延一回評価","最初に必要になったときに式を評価し、同じ範囲で次に使うときはその値を返します。一度も必要にならなければ実行しません。"),
        new("プリフェッチ","読み込みが必要になりそうなページを先に要求し、現在の処理と待ち時間を重ねます。"),
        new("スナップショット","ある時点で確定していたデータの見え方です。別の取引で更新されても、同じ読み取りの中では同じ時点の行を見ます。"),
        new("多重度","同じ値の行が結果に何回出るかです。たとえば同じ値が3行あれば、多重度は3です。"),
    });

    private static StreamReader 校正台帳を開く(){
        return new StreamReader(typeof(DatabaseOptimizationCatalog).Assembly.GetManifestResourceStream(校正台帳のリソース名)
            ??throw new InvalidOperationException("採否台帳のリソースがありません。"));
    }

    private static ReadOnlyCollection<DatabaseCalibrationStrategy> 校正戦略を読む(){
        using var 台帳読取器=校正台帳を開く();
        var 戦略一覧=new List<DatabaseCalibrationStrategy>();
        var 戦略ID一覧=new HashSet<string>(StringComparer.Ordinal);
        var 英語名の語幹一覧=new HashSet<string>(StringComparer.Ordinal);
        var 候補一覧=All.ToDictionary(候補=>候補.Id,StringComparer.Ordinal);
        var 戦略表の中か=false;
        var 対応表があるか=false;
        while(台帳読取器.ReadLine() is{} 台帳の行){
            if(台帳の行.StartsWith("| 戦略ID |",StringComparison.Ordinal)){
                戦略表の中か=true;
                対応表があるか=台帳の行.EndsWith("| 英語語幹 | 対応候補ID |",StringComparison.Ordinal);
                continue;
            }
            if(!戦略表の中か){continue;}
            if(!台帳の行.StartsWith('|')){break;}
            if(台帳の行.StartsWith("|---",StringComparison.Ordinal)){continue;}
            var 列の値=台帳の行.Split('|',StringSplitOptions.TrimEntries);
            if(列の値.Length!=(対応表があるか?9:7)||列の値[0].Length!=0||列の値[^1].Length!=0||!Regex.IsMatch(列の値[1],@"^D[0-9]{2}$")||
                列の値.Skip(2).Take(4).Any(string.IsNullOrWhiteSpace)||!戦略ID一覧.Add(列の値[1])){
                throw new InvalidDataException("方式選択台帳の戦略行を識別できません。"+台帳の行);
            }
            var 戦略=new DatabaseCalibrationStrategy(列の値[1],列の値[2],列の値[3],列の値[4],列の値[5]);
            if(対応表があるか){
                var 語幹=列の値[6]=="—"?null:列の値[6];
                string[] 候補との対応=列の値[7]=="—"?[]:列の値[7].Split(',',StringSplitOptions.TrimEntries);
                if(語幹 is not null&&(!Regex.IsMatch(語幹,@"^[A-Z][a-zA-Z0-9]*$")||!英語名の語幹一覧.Add(語幹))||
                    語幹 is null&&(列の値[2]!="未割当"||候補との対応.Length!=0)||
                    候補との対応.Distinct(StringComparer.Ordinal).Count()!=候補との対応.Length||候補との対応.Any(識別子=>!候補一覧.ContainsKey(識別子))){
                    throw new InvalidDataException("戦略の英語語幹または候補IDが不正です。"+列の値[1]);
                }
                var 判断一覧=候補との対応.Select(識別子=>識別子+" "+候補一覧[識別子].Decision);
                戦略=戦略 with{EnglishStem=語幹,CandidateIds=Array.AsReadOnly(候補との対応),
                    Decision=候補との対応.Length==0?戦略.Decision:戦略.Decision+" / "+string.Join("、",判断一覧)};
            }
            戦略一覧.Add(戦略);
        }
        if(戦略一覧.Count==0){throw new InvalidDataException("方式選択台帳に戦略がありません。");}
        ValidateReuseReviews(候補一覧.Keys,戦略一覧);
        return 戦略一覧.Select(比較する戦略=>比較する戦略 with{ReviewMechanisms=ReviewIds(比較する戦略.Id,forStrategy:true)}).ToList().AsReadOnly();
    }

    private static ReadOnlyCollection<DatabaseOptimizationCandidate> 候補を台帳から読む(){
        using var 台帳読取器=校正台帳を開く();
        return 候補を台帳から読む(台帳読取器);
    }

    private static ReadOnlyCollection<DatabaseOptimizationCandidate> 候補を台帳から読む(TextReader 台帳読取器){
        var list=new List<DatabaseOptimizationCandidate>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        var progress=new Dictionary<string,Dictionary<string,DatabaseCalibrationProgress>>(StringComparer.Ordinal);
        var strategyMappings=new HashSet<(string CandidateId,string StrategyId)>();
        var progressHeadingSeen=false;
        var inProgress=false;
        var inStrategyMappings=false;
        var inLedger=false;
        while(台帳読取器.ReadLine() is{} line){
            if(line.StartsWith("| 戦略ID |",StringComparison.Ordinal)){
                inStrategyMappings=line.EndsWith("| 英語語幹 | 対応候補ID |",StringComparison.Ordinal);
            }else if(inStrategyMappings){
                inStrategyMappings=line.StartsWith('|');
                if(line.StartsWith("| D",StringComparison.Ordinal)){
                    CollectProgressStrategyMappings(line,strategyMappings);
                }
            }
            if(line.StartsWith('#')){
                inProgress=line==ProgressHeading;
                if(inProgress){
                    if(progressHeadingSeen){throw new InvalidDataException("到達工程表の見出しが重複しています。");}
                    progressHeadingSeen=true;
                }
            }
            if(inProgress&&line.StartsWith('|')){
                ReadProgressRow(line,progress);
            }
            if(line.StartsWith("## ",StringComparison.Ordinal)){
                inLedger=line=="## 採否台帳";
                continue;
            }
            if(!inLedger){continue;}
            var cells=line.Split('\t',4);
            if(!候補IDの形式.IsMatch(cells[0])){continue;}
            if(cells.Length!=4||cells.Skip(1).Any(string.IsNullOrWhiteSpace)||!ids.Add(cells[0])){
                throw new InvalidDataException("採否台帳の行を識別できません。ID "+cells[0]);
            }
            var id=cells[0];
            DatabaseOptimizationCandidate candidate=候補の表示名.TryGetValue(id,out var label)
                ?new(id,label.Title,label.Description,cells[2].Trim(),cells[3].Trim())
                :new(id,cells[1].Trim(),null,cells[2].Trim(),cells[3].Trim());
            list.Add(candidate with{ReviewMechanisms=ReviewIds(id,forStrategy:false)});
        }
        if(list.Count==0){throw new InvalidDataException("採否台帳に候補がありません。");}
        if(progressHeadingSeen&&progress.Count==0){throw new InvalidDataException("到達工程表に登録がありません。");}
        foreach(var (candidateId,strategies) in progress){
            if(!ids.Contains(candidateId)){throw new InvalidDataException("到達工程の候補IDが不明です。"+candidateId);}
            foreach(var strategyId in strategies.Keys){
                if(!strategyMappings.Contains((candidateId,strategyId))){
                    throw new InvalidDataException($"到達工程の候補と戦略の対応が不明です。{candidateId} {strategyId}");
                }
            }
        }
        for(var index=0;index<list.Count;index++){
            var candidate=list[index];
            if(progress.TryGetValue(candidate.Id,out var strategies)){
                list[index]=candidate with{Progress=new ReadOnlyDictionary<string,DatabaseCalibrationProgress>(strategies)};
            }
        }
        return list.AsReadOnly();
    }
}
