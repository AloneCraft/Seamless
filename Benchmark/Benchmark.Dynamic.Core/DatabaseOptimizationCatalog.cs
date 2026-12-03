using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace Benchmark.Dynamic.Core;

public sealed record DatabaseOptimizationCandidate(string Id,string Title,string? Description,string Decision,string Evidence){
    public IReadOnlyList<string> ReviewMechanisms{get;init;}=[];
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
    private const string ResourceName="DatabaseOptimizationLedger.md";
    private static readonly Regex CandidateId=new(@"^[0-9]{2}[a-z]*$",RegexOptions.CultureInvariant);
    private static readonly Lazy<ReadOnlyCollection<DatabaseOptimizationCandidate>> Candidates=new(ReadLedger);
    private static readonly Lazy<ReadOnlyCollection<DatabaseCalibrationStrategy>> Strategies=new(ReadStrategies);
    public static IReadOnlyList<DatabaseCalibrationStrategy> CalibrationStrategies=>Strategies.Value;

    private static readonly IReadOnlyDictionary<string,(string Title,string Description)> Presentation=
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

    public static IReadOnlyList<DatabaseOptimizationCandidate> All=>Candidates.Value;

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

    private static StreamReader OpenLedger(){
        return new StreamReader(typeof(DatabaseOptimizationCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ??throw new InvalidOperationException("採否台帳のリソースがありません。"));
    }

    private static ReadOnlyCollection<DatabaseCalibrationStrategy> ReadStrategies(){
        using var reader=OpenLedger();
        var result=new List<DatabaseCalibrationStrategy>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        var stems=new HashSet<string>(StringComparer.Ordinal);
        var candidates=All.ToDictionary(candidate=>candidate.Id,StringComparer.Ordinal);
        var inside=false;
        var hasMapping=false;
        while(reader.ReadLine() is{} line){
            if(line.StartsWith("| 戦略ID |",StringComparison.Ordinal)){
                inside=true;
                hasMapping=line.EndsWith("| 英語語幹 | 対応候補ID |",StringComparison.Ordinal);
                continue;
            }
            if(!inside){continue;}
            if(!line.StartsWith('|')){break;}
            if(line.StartsWith("|---",StringComparison.Ordinal)){continue;}
            var cells=line.Split('|',StringSplitOptions.TrimEntries);
            if(cells.Length!=(hasMapping?9:7)||cells[0].Length!=0||cells[^1].Length!=0||!Regex.IsMatch(cells[1],@"^D[0-9]{2}$")||
                cells.Skip(2).Take(4).Any(string.IsNullOrWhiteSpace)||!ids.Add(cells[1])){
                throw new InvalidDataException("方式選択台帳の戦略行を識別できません。"+line);
            }
            var strategy=new DatabaseCalibrationStrategy(cells[1],cells[2],cells[3],cells[4],cells[5]);
            if(hasMapping){
                var stem=cells[6]=="—"?null:cells[6];
                string[] links=cells[7]=="—"?[]:cells[7].Split(',',StringSplitOptions.TrimEntries);
                if(stem is not null&&(!Regex.IsMatch(stem,@"^[A-Z][a-zA-Z0-9]*$")||!stems.Add(stem))||
                    stem is null&&(cells[2]!="未割当"||links.Length!=0)||
                    links.Distinct(StringComparer.Ordinal).Count()!=links.Length||links.Any(id=>!candidates.ContainsKey(id))){
                    throw new InvalidDataException("戦略の英語語幹または候補IDが不正です。"+cells[1]);
                }
                var decisions=links.Select(id=>id+" "+candidates[id].Decision);
                strategy=strategy with{EnglishStem=stem,CandidateIds=Array.AsReadOnly(links),
                    Decision=links.Length==0?strategy.Decision:strategy.Decision+" / "+string.Join("、",decisions)};
            }
            result.Add(strategy);
        }
        if(result.Count==0){throw new InvalidDataException("方式選択台帳に戦略がありません。");}
        ValidateReuseReviews(candidates.Keys,result);
        return result.Select(strategy=>strategy with{ReviewMechanisms=ReviewIds(strategy.Id,forStrategy:true)}).ToList().AsReadOnly();
    }

    private static ReadOnlyCollection<DatabaseOptimizationCandidate> ReadLedger(){
        using var reader=OpenLedger();
        var list=new List<DatabaseOptimizationCandidate>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        var inLedger=false;
        while(reader.ReadLine() is{} line){
            if(line=="## 採否台帳"){inLedger=true;continue;}
            if(!inLedger){continue;}
            if(line.StartsWith("## ",StringComparison.Ordinal)){break;}
            var cells=line.Split('\t',4);
            if(!CandidateId.IsMatch(cells[0])){continue;}
            if(cells.Length!=4||cells.Skip(1).Any(string.IsNullOrWhiteSpace)||!ids.Add(cells[0])){
                throw new InvalidDataException("採否台帳の行を識別できません。ID "+cells[0]);
            }
            var id=cells[0];
            DatabaseOptimizationCandidate candidate=Presentation.TryGetValue(id,out var label)
                ?new(id,label.Title,label.Description,cells[2].Trim(),cells[3].Trim())
                :new(id,cells[1].Trim(),null,cells[2].Trim(),cells[3].Trim());
            list.Add(candidate with{ReviewMechanisms=ReviewIds(id,forStrategy:false)});
        }
        if(list.Count==0){throw new InvalidDataException("採否台帳に候補がありません。");}
        return list.AsReadOnly();
    }
}
