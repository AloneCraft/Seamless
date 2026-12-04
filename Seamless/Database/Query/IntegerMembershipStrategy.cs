using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Execution;

namespace Seamless.Database.Query;

internal sealed record 整数存在判定戦略(int 述語の位置,整数存在判定戦略.方式 要求した方式,Action<整数存在判定戦略.方式の観測結果>? 観測を受け取る){
    internal 整数存在判定校正? 校正値{get;init;}
    internal enum 方式{SqlPredicate,Linear,Hash,Automatic}
    internal sealed record 方式の観測結果(方式 要求した方式,方式 実行した方式,string 理由,long 要求バイト数,long 予約バイト数){
        public string? 校正ID{get;init;}
        public long? 既知の外側行数{get;init;}
        public 方式 選択した方式{get;init;}
    }

    internal void 方式の判断を記録する(方式 実行した方式,string 理由,long 要求バイト数=0,long 予約バイト数=0,方式? 選択した方式=null,long? 既知の外側行数=null,
        DB校正設定? 校正設定=null,double? 線形方式の相対遅延率=null){
        var 選択方式=選択した方式??実行した方式;
        this.観測を受け取る?.Invoke(new(this.要求した方式,実行した方式,理由,要求バイト数,予約バイト数){
            校正ID=this.校正値?.ComparisonId,既知の外側行数=既知の外側行数,選択した方式=選択方式
        });
        if(QueryProfiler.Current is not{} 実行プロファイラー)
            return;
        var 比較値=new List<OptimizationDecisionValue>{
            new("RequestedMemory",要求バイト数,"bytes","Observed"),
            new("ReservedMemory",予約バイト数,"bytes","Observed"),
        };
        if(既知の外側行数 is{} 外側入力){比較値.Add(new("LeftInputRows",外側入力,"rows","Observed"));}
        if(校正設定 is not null){
            比較値.Add(new("MaximumLowMemoryDelayPercent",校正設定.許容遅延率,"%","Configured"));
        }
        if(this.校正値 is{} 校正&&(理由 is "MeasuredFixedMedian" or "WithinLowMemoryDelayTolerance" or "ReservationDenied")&&this.要求した方式==方式.Automatic){
            比較値.Add(new("RightInputValues",校正.InnerRows,"values","Observed"));
            比較値.Add(new("LinearElapsed",校正.LinearMilliseconds,"ms","PriorMeasurement"));
            比較値.Add(new("HashElapsed",校正.HashMilliseconds,"ms","PriorMeasurement"));
        }
        if(線形方式の相対遅延率 is{} 遅延率){比較値.Add(new("LinearRelativeToHashPercent",遅延率,"%","DerivedFromPriorMeasurement"));}
        var 選択方式名=選択方式.ToString();
        OptimizationDecisionCandidate[] 候補一覧=[new(選択方式名,"Selected",理由)];
        if(this.要求した方式==方式.Automatic){
            if(選択方式==方式.SqlPredicate){
                候補一覧=[new(選択方式名,"Selected",理由),new("Linear","Excluded",理由),new("Hash","Excluded",理由)];
            }else{
                var 対照方式=選択方式==方式.Linear?"Hash":"Linear";
                候補一覧=[new(選択方式名,"Selected",理由),new(対照方式,"Available",理由)];
            }
        }
        実行プロファイラー.RecordDecision(new("IntegerMembership",this.述語の位置.ToString(CultureInfo.InvariantCulture),実行した方式.ToString(),理由,
            候補一覧){
            SelectedRoute=選択方式名,CalibrationId=this.校正値?.ComparisonId,Calibration=比較値.ToArray(),
            CalibrationPolicyRevision=校正設定?.設定版
        });
    }
}

internal sealed partial class QueryBinder{
    private BoundSource 整数存在判定を結び付ける(BoundSource 結び付ける入力元,InPredicate 存在条件,Func<EvalFrame,bool?> 行の述語,整数存在判定戦略 方式比較,bool 測定済みストアが必要か=false){
        if(方式比較.要求した方式==整数存在判定戦略.方式.SqlPredicate)
            return 従来方式("Fixed");
        if(存在条件.Expression is not ColumnReferenceExpression 列||存在条件.Subquery is not null)
            return 従来方式("RequiresLocalColumnAndList");
        var 列番号=-1;
        for(var 添字=0;添字<結び付ける入力元.Columns.Count;添字++){
            if(MatchesColumn(結び付ける入力元.Columns[添字],列.MultiPartIdentifier.Identifiers)){列番号=添字;break;}
        }
        if(列番号<0||結び付ける入力元.Columns[列番号].Column.Type is not{Name:"int",ClrType:var 型}||型!=typeof(int))
            return 従来方式("RequiresInt32Column");
        var キー一覧=new List<int>(存在条件.Values.Count);
        var NULLを含むか=false;
        foreach(var SQLリテラル in 存在条件.Values){
            if(SQLリテラル is NullLiteral){NULLを含むか=true;continue;}
            if(SQLリテラル is not IntegerLiteral リテラル||!int.TryParse(リテラル.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var 整数キー))
                return 従来方式("RequiresInt32Literals");
            キー一覧.Add(整数キー);
        }
        var 比較値=キー一覧.ToArray();
        var 否定条件か=存在条件.NotDefined;
        var 内側行数=存在条件.Values.Count;
        if(方式比較.要求した方式==整数存在判定戦略.方式.Automatic&&(NULLを含むか||否定条件か)){
            return 従来方式("UnmeasuredLiteralShape");
        }
        return new(結び付ける入力元.Columns,行を絞り込む);

        BoundSource 従来方式(string 理由)=>new(結び付ける入力元.Columns,(実行,外側入力)=>従来方式の行(実行,外側入力,理由));
        IEnumerable<object?[]> 従来方式の行(QueryExecution クエリ実行,object?[]? 外側の行,string 理由,long? 既知の外側行数=null,
            DB校正設定? 校正設定=null){
            方式比較.方式の判断を記録する(整数存在判定戦略.方式.SqlPredicate,理由,既知の外側行数:既知の外側行数,校正設定:校正設定);
            foreach(var 入力行 in 結び付ける入力元.Rows(クエリ実行,外側の行)){
                if(行の述語(new(入力行,外側の行,クエリ実行))==true){yield return 入力行;}
            }
        }

        IEnumerable<object?[]> 行を絞り込む(QueryExecution クエリ実行,object?[]? 外側の行){
            ResourceReservation? 予約=null;
            long 必要バイト数=0;
            var 選択方式=方式比較.要求した方式;
            long? 既知の外側行数=null;
            DB校正設定? 校正設定=null;
            double? 線形方式の相対遅延率=null;
            var 診断理由="Fixed";
            if(選択方式==整数存在判定戦略.方式.Automatic){
                校正設定=結び付ける入力元.DB校正設定を読む?.Invoke();
                既知の外側行数=結び付ける入力元.ReadKnownRowCount?.Invoke();
                if(測定済みストアが必要か&&結び付ける入力元.存在判定のストア条件と一致するか!(方式比較.校正値!)!=true){
                    foreach(var 入力行 in 従来方式の行(クエリ実行,外側の行,"StoreShapeMismatch",既知の外側行数,校正設定)){yield return 入力行;}
                    yield break;
                }
                診断理由="MissingCalibration";
                選択方式=方式比較.校正値?.方式を選択する(既知の外側行数,内側行数,クエリ実行.Scope,校正設定,out 診断理由,out 線形方式の相対遅延率)
                    ??整数存在判定戦略.方式.SqlPredicate;
                if(選択方式==整数存在判定戦略.方式.SqlPredicate){
                    foreach(var 入力行 in 従来方式の行(クエリ実行,外側の行,診断理由,既知の外側行数,校正設定)){yield return 入力行;}
                    yield break;
                }
            }
            if(選択方式==整数存在判定戦略.方式.Hash){
                // キーは既に計画が持つ。実行ごとに確保するのは同じ長さのint配列2本（ヘッダー・整列を含む）。
                必要バイト数=64L+2L*sizeof(int)*比較値.Length;
                try{予約=クエリ実行.Scope.Budget.ReserveMemory(必要バイト数);}
                catch(ResourceLimitException 例外) when(例外.Kind==ResourceLimitKind.Memory){
                    // 競合も含む親予算の拒否。直下の線形分岐で予約量と拒否理由を記録する。
                }
            }
            using(予約){
                if(予約 is null){
                    方式比較.方式の判断を記録する(整数存在判定戦略.方式.Linear,必要バイト数==0?診断理由:"ReservationDenied",必要バイト数,選択した方式:選択方式,
                        既知の外側行数:既知の外側行数,校正設定:校正設定,線形方式の相対遅延率:線形方式の相対遅延率);
                    foreach(var 入力行 in 結び付ける入力元.Rows(クエリ実行,外側の行)){
                        if(入力行[列番号] is int 整数キー
                            ?条件に一致するか(Array.IndexOf(比較値,整数キー)>=0)
                            :行の述語(new(入力行,外側の行,クエリ実行))==true){yield return 入力行;}
                    }
                    yield break;
                }
                var バケット先頭=new int[比較値.Length];
                var 次の要素=new int[比較値.Length];
                for(var 添字=0;添字<比較値.Length;添字++){
                    var バケット=(uint)比較値[添字]%(uint)バケット先頭.Length;
                    次の要素[添字]=バケット先頭[バケット];
                    バケット先頭[バケット]=添字+1;
                }
                方式比較.方式の判断を記録する(整数存在判定戦略.方式.Hash,診断理由,必要バイト数,必要バイト数,選択方式,既知の外側行数,校正設定,線形方式の相対遅延率);
                foreach(var 入力行 in 結び付ける入力元.Rows(クエリ実行,外側の行)){
                    if(入力行[列番号] is int 整数キー?条件に一致するか(キーを含むか(整数キー)):行の述語(new(入力行,外側の行,クエリ実行))==true){yield return 入力行;}
                }
                bool キーを含むか(int 観測した整数キー){
                    if(バケット先頭.Length==0)
                        return false;
                    for(var 要素番号=バケット先頭[(uint)観測した整数キー%(uint)バケット先頭.Length];要素番号!=0;要素番号=次の要素[要素番号-1]){
                        if(比較値[要素番号-1]==観測した整数キー)
                            return true;
                    }
                    return false;
                }
            }
        }
        bool 条件に一致するか(bool 見つかったか)=>否定条件か?!見つかったか&&!NULLを含むか:見つかったか;
    }
}
