using System.Diagnostics;

namespace Benchmark.Dynamic.Core;

// 整数配列の存在判定を比較する独立ベンチマーク。SQL照合や製品の実行計画には使わない。
public static class MembershipCalibrationBenchmark{
    public enum Route{Linear,Hash}
    public sealed record FailureInput(int Seed,int[] Outer,int[] Inner);
    public sealed record Sample(string Phase,string Mode,Route Executed,int Iteration,int Repetitions,double Milliseconds,double AllocatedBytes){
        public double? ProcessCpuMillisecondsPerOperation{get;init;}
        public long? ProcessLifetimePeakWorkingSetBytes{get;init;}
    }
    public sealed record Result(int OuterRows,int InnerRows,int OutputRows,Route Selected,IReadOnlyList<Sample> Samples){
        public MembershipCalibrationVerdict? Performance{get;init;}
        public IReadOnlyList<FailureInput>? FailureInputs{get;init;}
    }

    public static IReadOnlyList<Result> Run(){
        return new[]{校正する(4,1),校正する(64,2),校正する(64,4),校正する(64,8),校正する(64,16),校正する(8192,1024)};
    }

    public static Result Replay(Result saved){
        if(saved.FailureInputs is not{Count:3} 入力一覧||saved.Performance?.Failed!=true
            ||saved.OuterRows is <3 or >8192||saved.InnerRows is <1 or >1024){
            throw new InvalidDataException("不合格時の3組の入力が必要です。");
        }
        foreach(var シード in new[]{123,456,789}){
            if(入力一覧.Count(保存済み入力=>保存済み入力.Seed==シード&&保存済み入力.Outer?.Length==saved.OuterRows&&保存済み入力.Inner?.Length==saved.InnerRows)!=1){
                throw new InvalidDataException("保存したシードまたは入力件数が一致しません。");
            }
        }
        return 校正する(saved.OuterRows,saved.InnerRows,saved);
    }

    private static Result 校正する(int 外側入力の行数,int 内側入力の行数,Result? 保存済みの値=null){
        (int[] Outer,int[] Inner,int[] Expected) 比較用の入力を作成する(int シード){
            if(保存済みの値 is null)
                return 試験入力を作る(シード,外側入力の行数,内側入力の行数);
            var 保存済み入力=保存済みの値.FailureInputs!.Single(記録=>記録.Seed==シード);
            return (保存済み入力.Outer,保存済み入力.Inner,保存済み入力.Outer.Where(キー=>Array.IndexOf(保存済み入力.Inner,キー)>=0).ToArray());
        }
        var 校正用入力=比較用の入力を作成する(123);
        var 試行一覧=new List<Sample>();
        using var プロセス=Process.GetCurrentProcess();
        double 線形方式の時間=0,ハッシュの時間=0;
        if(保存済みの値 is null){
            foreach(var 存在判定方式 in 線形から始める順序){試行する(校正用入力,存在判定方式,"初回",存在判定方式.ToString(),0);}
            for(var 試行番号=0;試行番号<6;試行番号++){
                foreach(var 存在判定方式 in 試行番号%2==0?線形から始める順序:ハッシュから始める順序){
                    試行する(校正用入力,存在判定方式,"校正",存在判定方式.ToString(),試行番号);
                }
            }
        }else{
            foreach(var 存在判定方式 in 線形から始める順序){
                var 計測済み試行=保存済みの値.Samples.Where(試行の項目=>試行の項目.Phase=="校正"&&試行の項目.Mode==存在判定方式.ToString()).OrderBy(試行の項目=>試行の項目.Iteration).ToArray();
                if(!計測済み試行.Select(試行の項目=>試行の項目.Iteration).SequenceEqual(Enumerable.Range(0,6))||
                    計測済み試行.Any(試行の項目=>試行の項目.Executed!=存在判定方式||!double.IsFinite(試行の項目.Milliseconds)||試行の項目.Milliseconds<=0)){
                    throw new InvalidDataException("固定方式の校正6試行を復元できません。");
                }
                試行一覧.AddRange(計測済み試行);
            }
        }
        線形方式の時間=中央値を取得する("Linear");
        ハッシュの時間=中央値を取得する("Hash");
        var 選択方式=Select(線形方式の時間,ハッシュの時間);
        if(保存済みの値 is not null&&選択方式!=保存済みの値.Selected){throw new InvalidDataException("保存した実測値と選択方式が一致しません。");}
        var 検証用入力=比較用の入力を作成する(456);
        var 再検証用入力=比較用の入力を作成する(789);
        検証する(検証用入力,"検証");
        検証する(再検証用入力,"再検証");
        var 採否判定=MembershipCalibrationVerdict.試行から採否を判定する(選択方式,試行一覧,456,789);
        return new(外側入力の行数,内側入力の行数,検証用入力.Expected.Length,選択方式,試行一覧.AsReadOnly()){
            Performance=採否判定,FailureInputs=採否判定.Failed?
                [new(123,校正用入力.Outer,校正用入力.Inner),new(456,検証用入力.Outer,検証用入力.Inner),new(789,再検証用入力.Outer,再検証用入力.Inner)]:null
        };

        void 検証する((int[] Outer,int[] Inner,int[] Expected) データ,string 段階){
            for(var 試行番号=0;試行番号<6;試行番号++){
                // 3方式の順列をすべて使い、各方式が各位置で2回ずつ走る。
                for(var 順番=0;順番<3;順番++){
                    var 校正位置=(試行番号/2+(試行番号%2==0?順番:3-順番))%3;
                    var 方式=校正位置==0?"Linear":校正位置==1?"Hash":"Auto";
                    試行する(データ,選択方式,段階,方式,試行番号);
                }
            }
        }

        double 中央値を取得する(string 観測した方式){
            var 時間一覧=試行一覧.Where(試行の項目=>試行の項目.Phase=="校正"&&試行の項目.Mode==観測した方式).Select(試行の項目=>試行の項目.Milliseconds).Order().ToArray();
            return (時間一覧[2]+時間一覧[3])/2;
        }
        void 試行する((int[] Outer,int[] Inner,int[] Expected) データ,Route 校正で選んだ方式,string 段階,string 試行方式,int 反復番号){
            var 反復回数=段階=="初回"?1:外側入力の行数<=64?512:1;
            (int[] Rows,Route Executed) 結果=default;
            Route? 固定方式=試行方式 switch{"Linear"=>Route.Linear,"Hash"=>Route.Hash,"Auto"=>null,_=>throw new ArgumentOutOfRangeException("mode")};
            プロセス.Refresh();
            var CPU時間=プロセス.TotalProcessorTime;
            var 先頭位置=Stopwatch.GetTimestamp();
            var 割り当て量=GC.GetAllocatedBytesForCurrentThread();
            for(var 反復=0;反復<反復回数;反復++){
                var 存在判定方式=固定方式??Select(線形方式の時間,ハッシュの時間);
                結果=存在判定を実行する(データ.Outer,データ.Inner,存在判定方式);
            }
            var バイト数=GC.GetAllocatedBytesForCurrentThread()-割り当て量;
            var 経過時間=Stopwatch.GetElapsedTime(先頭位置).TotalMilliseconds;
            プロセス.Refresh();
            var CPU経過時間=プロセス.TotalProcessorTime-CPU時間;
            var 最大値=プロセス.PeakWorkingSet64;
            if(結果.Executed!=(固定方式??校正で選んだ方式)){throw new InvalidDataException("指定した存在判定方式と実行経路が一致しません。");}
            if(!結果.Rows.AsSpan().SequenceEqual(データ.Expected)){throw new InvalidDataException("存在判定の値・出現回数・順序が一致しません。");}
            試行一覧.Add(new(段階,試行方式,結果.Executed,反復番号,反復回数,経過時間/反復回数,(double)バイト数/反復回数){
                ProcessCpuMillisecondsPerOperation=CPU経過時間.TotalMilliseconds/反復回数,ProcessLifetimePeakWorkingSetBytes=最大値
            });
        }
    }

    private static readonly Route[] 線形から始める順序=[Route.Linear,Route.Hash];
    private static readonly Route[] ハッシュから始める順序=[Route.Hash,Route.Linear];
    public static Route Select(double linearMilliseconds,double hashMilliseconds){
        if(!double.IsFinite(linearMilliseconds)||linearMilliseconds<=0){throw new ArgumentOutOfRangeException(nameof(linearMilliseconds));}
        if(!double.IsFinite(hashMilliseconds)||hashMilliseconds<=0){throw new ArgumentOutOfRangeException(nameof(hashMilliseconds));}
        return hashMilliseconds<linearMilliseconds?Route.Hash:Route.Linear;
    }

    private static (int[] Outer,int[] Inner,int[] Expected) 試験入力を作る(int シード,int 外側入力の行数,int 内側入力の行数){
        var 乱数生成器=new Random(シード);
        var 外側入力=Enumerable.Range(0,外側入力の行数).Select(_=>乱数生成器.Next(内側入力の行数*2)).ToArray();
        var 内側入力=Enumerable.Range(0,内側入力の行数).Select(_=>乱数生成器.Next(内側入力の行数*2)).ToArray();
        // 小さい対照にも一致、同じ左行の再出現、不一致を必ず含める。
        外側入力[0]=内側入力[0];
        外側入力[1]=内側入力[0];
        外側入力[2]=-1;
        var 期待結果=外側入力.Where(左の値=>内側入力.Any(右の値=>左の値==右の値)).ToArray();
        return (外側入力,内側入力,期待結果);
    }

    private static (int[] Rows,Route Executed) 存在判定を実行する(int[] 外側入力,int[] 内側入力,Route 経路){
        switch(経路){
            case Route.Linear:
                return (外側入力.Where(左の値=>Array.IndexOf(内側入力,左の値)>=0).ToArray(),Route.Linear);
            case Route.Hash:
                var キー一覧=内側入力.ToHashSet();
                return (外側入力.Where(キー一覧.Contains).ToArray(),Route.Hash);
            default:
                throw new ArgumentOutOfRangeException("route");
        }
    }
}
