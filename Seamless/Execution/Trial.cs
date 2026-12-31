using System;
using System.Diagnostics;
using System.Threading;
[assembly:System.Runtime.CompilerServices.InternalsVisibleTo("WritePath")]
namespace Seamless.Execution;
/// <summary>検証だけで使う印と切り替え。環境変数 SEAMLESS_TRIAL に、使う物の名前を並べる。製品には入れない。</summary>
internal static class Trial{
    private static readonly string Names=Environment.GetEnvironmentVariable("SEAMLESS_TRIAL")??"";
    /// <summary>記録へ書く前に、作ったばかりの記録を読み直さない。</summary>
    internal static readonly bool NoVerify=Names.Contains("noverify");
    /// <summary>記録のファイルを、書くたびにディスクまで待つ指定では開かない。まとめて確定する所は残る。</summary>
    internal static readonly bool NoWriteThrough=Names.Contains("nowt")||Names.Contains("nosync");
    /// <summary>ディスクへの確定を待たない。内訳を知るための比較にだけ使う。</summary>
    internal static readonly bool NoFlush=Names.Contains("nosync");
    /// <summary>行を書き出すコードを、台帳ごとではなく型ごとに1回だけ作る。</summary>
    internal static readonly bool SharesCodecs=Names.Contains("codecs");
    /// <summary>版付きの削除で、前の行を写さず、削除した確定番号だけを別の表に持つ。表を開くときに読む。</summary>
    internal static bool NumbersDeletions=Names.Contains("deletes");
    /// <summary>排他方式の全件読みで、1行ごとの使用可否の確認を省く。何も変えていない取引だけで使う。</summary>
    internal static bool SkipsChecks=Names.Contains("nochecks");
    /// <summary>排他方式の書き込みできる取引で、1行ごとの引き直しを省く。何も変えていない取引だけで使う。</summary>
    internal static bool SkipsReread=Names.Contains("noreread");
    /// <summary>メモリの使い道を知らせる物。調べる回だけ使う。</summary>
    internal static readonly bool Watches=Names.Contains("watch");
    internal static readonly System.Collections.Generic.List<Func<string>> Usage=[];
    private static readonly bool Timed=!Names.Contains("untimed");
    internal const int Validate=0,Encode=1,Frame=2,Verify=3,Write=4,Flush=5,Wait=6,Apply=7,Phases=8;
    // 隣の数と同じキャッシュの行に載せない
    private static readonly long[] ticks=new long[Phases*8],counts=new long[Phases*8];
    internal static long Start(){
        if(Timed){
            return Stopwatch.GetTimestamp();
        }else{
            return 0;
        }
    }
    internal static void Stop(int phase,long began){
        if(Timed){
            Interlocked.Add(ref ticks[phase*8],Stopwatch.GetTimestamp()-began);
        }else{
        }
    }
    internal static void Count(int phase,long amount)=>Interlocked.Add(ref counts[phase*8],amount);
    internal static double Milliseconds(int phase)=>Stopwatch.GetElapsedTime(0,Volatile.Read(ref ticks[phase*8])).TotalMilliseconds;
    internal static long Counted(int phase)=>Volatile.Read(ref counts[phase*8]);
    /// <summary>保存した表のファイルを読んだ回数と量。</summary>
    internal static long FileReads,FileBytes;
    internal static readonly System.Collections.Generic.List<WeakReference<global::Seamless.Collections.Partitioned.RowsFile>> Files=[];
    /// <summary>読むために開いているファイルを、一度閉じて開き直す。閉じている間に OS の控えを捨てる。</summary>
    internal static void Reopen(Action between){
        lock(Files){
            foreach(var one in Files){
                if(one.TryGetTarget(out var file)){file.CloseForTrial();}
            }
            between();
            foreach(var one in Files){
                if(one.TryGetTarget(out var file)){file.OpenForTrial();}
            }
        }
    }
    /// <summary>強制終了の試験で、決めた場所を通ったことを知らせる。</summary>
    internal static Action<string>? Crash;
}
