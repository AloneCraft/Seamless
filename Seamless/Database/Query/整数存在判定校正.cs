using System.Diagnostics;
using System.Text.Json;
using Seamless.Execution;
namespace Seamless.Database.Query;
/*
候補11。SQL整数リストの通常述語、線形探索、ハッシュ探索を同じスナップショットで比較し、
件数、環境、実表のストア条件、予算、コード版が適合するときだけ固定方式の中央値を使う。

代表結果は実行 037ce1fa-554e-4401-81c9-08411e661670。64×2の自動−固定線形の組内差中央値は
シード456で +0.05045 ms、789で +0.12985 ms。全56試行で全行・経路は一致し、性能判定は不合格。
64×2に対する現行校正値の配布は見送り。ほかの条件の判断は採否台帳の候補11に記録する。
*/
internal sealed record 整数存在判定校正(string ComparisonId,Guid DatabaseModuleVersionId,string Runtime,string OperatingSystemVersion,
    string? ProcessorIdentifier,long? ProcessorAffinity,long OuterRows,int InnerRows,long MemoryLimitBytes,int MaximumQueryWorkers,double LinearMilliseconds,double HashMilliseconds){
    internal long? PageBytes{get;init;}
    internal long? SegmentBytes{get;init;}
    internal long? StoreMemoryBytes{get;init;}
    internal void 校正値を書き出す(Stream 出力){
        JsonSerializer.Serialize(出力,new{
            schemaVersion=1,candidateId="11",strategy="IntegerMembership",
            codeVersion=new{databaseModuleVersionId=this.DatabaseModuleVersionId},
            environment=new{runtime=this.Runtime,osVersion=this.OperatingSystemVersion,processorIdentifier=this.ProcessorIdentifier,
                affinity=this.ProcessorAffinity is{} 親和性マスク?$"0x{親和性マスク:X}":null},
            profiles=new[]{new{comparisonId=this.ComparisonId,evidence="DirectMeasurement",method="MedianFixedElapsed",unit="ms/operation",
                conditions=new{outerRows=this.OuterRows,innerRows=this.InnerRows,keyType="Int32",comparer="SQL integer equality",
                    inputKind="SqlWhereLiteralList",memoryLimitBytes=this.MemoryLimitBytes,maximumQueryWorkers=this.MaximumQueryWorkers,
                    pageBytes=this.PageBytes,segmentBytes=this.SegmentBytes,storeMemoryBytes=this.StoreMemoryBytes},
                fixedMedians=new{Linear=this.LinearMilliseconds,Hash=this.HashMilliseconds}}}
        });
    }
    internal static 整数存在判定校正 保存済みの校正を読む(Stream 入力,string 比較ID){
        using var 文書=JsonDocument.Parse(入力);
        var ルート=文書.RootElement;
        if(ルート.GetProperty("schemaVersion").GetInt32()!=1||ルート.GetProperty("candidateId").GetString()!="11"||
            ルート.GetProperty("strategy").GetString()!="IntegerMembership")
            throw new InvalidDataException("整数の存在判定の校正データを指定してください。");
        var 実行環境=ルート.GetProperty("environment");
        var 親和性マスク=実行環境.GetProperty("affinity").GetString();
        var 校正=ルート.GetProperty("profiles").EnumerateArray().Single(項目=>項目.GetProperty("comparisonId").GetString()==比較ID);
        var 入力条件=校正.GetProperty("conditions");
        if(校正.GetProperty("evidence").GetString()!="DirectMeasurement"||校正.GetProperty("unit").GetString()!="ms/operation"||
            校正.GetProperty("method").GetString()!="MedianFixedElapsed"||入力条件.GetProperty("keyType").GetString()!="Int32"||
            入力条件.GetProperty("inputKind").GetString()!="SqlWhereLiteralList"||入力条件.GetProperty("comparer").GetString()!="SQL integer equality")
            throw new InvalidDataException("SQL整数リストの固定方式を同じ単位で直接測定した校正値が必要です。");
        var 固定方式の中央値=校正.GetProperty("fixedMedians");
        long? 省略可能なサイズを読む(string 項目名)=>入力条件.TryGetProperty(項目名,out var サイズ)&&サイズ.ValueKind==JsonValueKind.Number?サイズ.GetInt64():null;
        return new(比較ID,ルート.GetProperty("codeVersion").GetProperty("databaseModuleVersionId").GetGuid(),
            実行環境.GetProperty("runtime").GetString()??"",実行環境.GetProperty("osVersion").GetString()??"",
            実行環境.GetProperty("processorIdentifier").GetString(),親和性マスク is null?null:Convert.ToInt64(親和性マスク,16),
            入力条件.GetProperty("outerRows").GetInt64(),入力条件.GetProperty("innerRows").GetInt32(),入力条件.GetProperty("memoryLimitBytes").GetInt64(),
            入力条件.GetProperty("maximumQueryWorkers").GetInt32(),固定方式の中央値.GetProperty("Linear").GetDouble(),固定方式の中央値.GetProperty("Hash").GetDouble()){
            PageBytes=省略可能なサイズを読む("pageBytes"),SegmentBytes=省略可能なサイズを読む("segmentBytes"),StoreMemoryBytes=省略可能なサイズを読む("storeMemoryBytes")
        };
    }
    internal static long? プロセッサ親和性を読む(){
        if(!OperatingSystem.IsWindows()&&!OperatingSystem.IsLinux())
            return null;
        using var 現在のプロセス=Process.GetCurrentProcess();
        return 現在のプロセス.ProcessorAffinity.ToInt64();
    }
    internal 整数存在判定戦略.方式 方式を選択する(long? 左入力行数,int 右入力件数,ExecutionScope 実行スコープ,DB校正設定? 選択方針,
        out string 理由,out double? 線形探索の相対遅延率){
        線形探索の相対遅延率=null;
        long メモリ上限=実行スコープ.Budget.MemoryLimitBytes;
        for(var 親予算=実行スコープ.Budget.Parent;親予算 is not null;親予算=親予算.Parent)
            メモリ上限=Math.Min(メモリ上限,親予算.MemoryLimitBytes);
        理由="CalibrationMismatch";
        if(this.DatabaseModuleVersionId!=typeof(SqlQueryEngine).Module.ModuleVersionId||this.Runtime!=Environment.Version.ToString()
            ||this.OperatingSystemVersion!=Environment.OSVersion.VersionString||string.IsNullOrWhiteSpace(this.ProcessorIdentifier)
            ||this.ProcessorIdentifier!=Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")
            ||this.ProcessorAffinity is null||this.ProcessorAffinity!=プロセッサ親和性を読む()){
            理由="CalibrationExpired";
        }else if(左入力行数 is null){
            理由="UnknownOuterRows";
        }else if(this.OuterRows==左入力行数&&this.InnerRows==右入力件数&&this.MaximumQueryWorkers==実行スコープ.MaximumQueryWorkers
            &&this.MemoryLimitBytes==メモリ上限&&double.IsFinite(this.LinearMilliseconds)&&this.LinearMilliseconds>0
            &&double.IsFinite(this.HashMilliseconds)&&this.HashMilliseconds>0&&!string.IsNullOrWhiteSpace(this.ComparisonId)){
            理由="MeasuredFixedMedian";
            var 遅延率=(this.LinearMilliseconds/this.HashMilliseconds-1)*100;
            if(double.IsFinite(遅延率))
                線形探索の相対遅延率=遅延率;
            if(this.LinearMilliseconds<=this.HashMilliseconds)
                return 整数存在判定戦略.方式.Linear;
            if(選択方針 is not null&&線形探索の相対遅延率<=選択方針.許容遅延率){
                理由="WithinLowMemoryDelayTolerance";
                return 整数存在判定戦略.方式.Linear;
            }
            return 整数存在判定戦略.方式.Hash;
        }
        return 整数存在判定戦略.方式.SqlPredicate;
    }
}
