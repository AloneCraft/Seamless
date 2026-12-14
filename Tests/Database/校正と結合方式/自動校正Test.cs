using System.Diagnostics;
using System.Threading;
using Seamless.Database.Tests.校正と結合方式.自動校正;
using Seamless.Execution;
using Seamless.Linq;
namespace Seamless.Database.Tests.校正と結合方式{
    // 手書きの C# の DB で、公開ビューの校正(手動・アイドル時の自動)の流れを通常の入口から確かめる。
    // 固定の校正値で方式の切り替えを見る試験は「結合の方式選択Test.cs」。ここは実測して校正値を作る側。
    namespace 自動校正{
        internal static partial class DatabaseGenerator;
        public sealed partial class Container(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables.dbo{
            public partial struct Probe{
                [Key] public partial int Id{get;init;}
                public partial int MatchId{get;init;}
            }
            public partial struct Build{
                [Key] public partial int Id{get;init;}
                public partial int Payload{get;init;}
            }
        }
        namespace Views.dbo{
            public readonly record struct Output(int Id,int Payload);
        }
        public static class 公開ビュー{
            extension(Container.Readers.dbo.IReader query){
                public global::Seamless.Collections.ISet<Views.dbo.Output> View1=>query.Probe.Join(
                    query.Build,
                    left=>left.MatchId,
                    right=>right.Id,
                    (left,right)=>new Views.dbo.Output(left.Id,right.Payload)
                );
                public global::Seamless.Collections.ISet<Tables.dbo.Probe> NoJoin=>query.Probe;
            }
        }
    }
    public sealed class 自動校正Test{
        [Fact]
        public void 手動校正と自動校正は通常の入口から結合方式の校正値を作る(){
            var 設定=DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                TemporaryDirectory=TestPath.Directory<自動校正Test>("temp")
            };
            using var c=new Container(設定);
            using var 別のDB=new Container(設定);
            データを入れる(c);
            データを入れる(別のDB);
            c.Statistics.CalibrationMode=CalibrationMode.Manual;
            var 候補なし=c.Statistics.Views.dbo.NoJoin.Calibrate();
            var 校正結果=c.Statistics.Views.dbo.View1.Calibrate().Operators.Single();
            var 測定後=読む(c);
            var 別のDBの読み取り=読む(別のDB);
            using var 自動=new Container(設定);
            データを入れる(自動);
            using var 追跡=new 校正の追跡();
            using var 一回目の区切り=new ManualResetEventSlim();
            進捗を待つ(2,一回目の区切り);
            Trace.Listeners.Add(追跡);
            string? 自動の校正ID;
            try{
                using(var 前景=自動.BeginRead()){
                    自動.Statistics.CalibrationMode=CalibrationMode.AutomaticWhenIdle;
                    自動.Statistics.CalibrationMode=CalibrationMode.AutomaticWhenIdle;
                }
                待つ(一回目の区切り,"自動校正が区切りまで進まなかった");
                using(var 前景=自動.BeginRead()){
                    待つ(追跡.Interrupted,"前景の読み取りが自動の計測を中断しなかった");
                }
                待つ(追跡.Completed,"自動校正が再開して完了しなかった");
                自動.Statistics.CalibrationMode=CalibrationMode.Manual;
                自動の校正ID=読む(自動).Decisions.Single(decision=>decision.Kind=="JoinLookup").CalibrationId;
                using(var tx=自動.BeginTransaction()){
                    tx.dbo.Probe.Insert(new(){Id=64,MatchId=1});
                    tx.Commit();
                }
                using var モード変更=new ManualResetEventSlim();
                進捗を待つ(1,モード変更);
                追跡.Interrupted.Reset();
                自動.Statistics.CalibrationMode=CalibrationMode.AutomaticWhenIdle;
                待つ(モード変更,"行を更新しても自動校正が再び対象にならなかった");
                自動.Statistics.CalibrationMode=CalibrationMode.Manual;
                待つ(追跡.Interrupted,"手動モードが実行中の自動校正を止めなかった");
                using var 破棄=new ManualResetEventSlim();
                進捗を待つ(1,破棄);
                追跡.Interrupted.Reset();
                自動.Statistics.CalibrationMode=CalibrationMode.AutomaticWhenIdle;
                待つ(破棄,"自動校正が再開しなかった");
                自動.Dispose();
                待つ(追跡.Interrupted,"DB の破棄が自動の計測を止めなかった");
            }finally{
                Trace.Listeners.Remove(追跡);
            }
            Assert.Empty(候補なし.Operators);
            Assert.Equal(CalibrationMode.Manual,別のDB.Statistics.CalibrationMode);
            Assert.Equal(64,測定後.Rows.Length);
            Assert.Equal(別のDBの読み取り.Rows,測定後.Rows);
            Assert.NotNull(校正結果.CalibrationId);
            var 判断=測定後.Decisions.Single(decision=>decision.Kind=="JoinLookup");
            Assert.Equal(校正結果.CalibrationId,判断.CalibrationId);
            Assert.Equal(校正結果.OperatorId,判断.OperatorId);
            Assert.Null(別のDBの読み取り.Decisions.Single(decision=>decision.Kind=="JoinLookup").CalibrationId);
            Assert.NotNull(自動の校正ID);
            Assert.Equal(4,追跡.Starts);
            Assert.Equal(3,追跡.Events.Count(entry=>entry.StartsWith("Database calibration interrupted",StringComparison.Ordinal)));
            Assert.Contains(追跡.Events,entry=>entry.EndsWith("reused=2",StringComparison.Ordinal));
            void 進捗を待つ(int 完了した試行数,ManualResetEventSlim 合図){
                var 観測済み=0;
                自動.校正の進捗を通知する=(試行数,取消)=>{
                    if(試行数<完了した試行数||Interlocked.Exchange(ref 観測済み,1)!=0){return;}
                    合図.Set();
                    if(!取消.WaitHandle.WaitOne(TimeSpan.FromSeconds(30))){throw new InvalidOperationException("実行中の校正が取り消されなかった");}
                };
            }
        }
        private static void 待つ(ManualResetEventSlim 合図,string 失敗の説明){
            if(!合図.Wait(TimeSpan.FromSeconds(30))){throw new InvalidOperationException(失敗の説明);}
        }
        private static void データを入れる(Container c){
            using var tx=c.BeginTransaction();
            // FLinq は LINQ のラムダを別の名前空間へ書き写すので、その中は完全な名前で書く。
            tx.dbo.Build.InsertRange(global::System.Linq.Enumerable.Range(0,12000).Select(i=>new global::Seamless.Database.Tests.校正と結合方式.自動校正.Tables.dbo.Build{Id=i,Payload=i*2+1}));
            for(var i=0;i<64;i++){tx.dbo.Probe.Insert(new(){Id=i,MatchId=i%8});}
            tx.Commit();
        }
        // 通常の入口(c.dbo.View1)で読み、独立した QueryProfiler で判断を取り出す。
        private static (自動校正.Views.dbo.Output[] Rows,OptimizationDecision[] Decisions) 読む(Container c){
            using var 計測=QueryProfiler.Begin();
            var 行一覧=c.dbo.View1.ToArray();
            return (行一覧,計測.Complete().OptimizationDecisions!.Decisions);
        }
        private sealed class 校正の追跡:TraceListener{
            internal readonly ManualResetEventSlim Interrupted=new();
            internal readonly ManualResetEventSlim Completed=new();
            internal int Starts;
            internal readonly global::System.Collections.Concurrent.ConcurrentQueue<string> Events=new();
            public override void Write(string? message){}
            public override void WriteLine(string? message){}
            public override void TraceEvent(TraceEventCache? cache,string source,TraceEventType type,int id,string? format,params object?[]? args){
                if(format?.StartsWith("Database calibration ",StringComparison.Ordinal)!=true){return;}
                this.Events.Enqueue(string.Format(format,args??[]));
                if(format.StartsWith("Database calibration started",StringComparison.Ordinal)){Interlocked.Increment(ref this.Starts);}
                if(format.StartsWith("Database calibration interrupted",StringComparison.Ordinal)){this.Interrupted.Set();}
                if(format.StartsWith("Database calibration completed",StringComparison.Ordinal)){this.Completed.Set();}
            }
        }
    }
}
