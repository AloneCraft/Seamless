using System.Text.Json;
using System.Text.Json.Serialization;

namespace Benchmark.Dynamic.Core;

public sealed record DatabaseBenchmarkStatistics(double Median,double Minimum,double Maximum,int Count);

public sealed record DatabaseBenchmarkResult(string Database,string Kind,string Query,string? Route,string Outcome,bool Exact,long? Rows,
    bool SameBudget,bool Complete,DatabaseBenchmarkStatistics? SqlElapsed,DatabaseBenchmarkStatistics? SeamlessElapsed,
    double? SqlCpuMilliseconds,double? SeamlessCpuMilliseconds,double? SeamlessAllocatedBytes,long? SqlPeakBytes,long? SeamlessPeakBytes,
    string? RunId,string? Log){
    public double? SqlFirstMilliseconds{get;init;}
    public double? SeamlessFirstMilliseconds{get;init;}
    public string? SqlPlan{get;init;}
    public string? GeneratedSource{get;init;}
    public string DisplayName=>this.Database+"  /  "+this.Query;
    public double? SeamlessToSql=>this.SameBudget&&this.Complete&&this.Exact
        &&this.SqlElapsed is{Count:>=6,Median:>0} sql&&this.SeamlessElapsed is{Count:>=6} native?native.Median/sql.Median:null;
}

public static class DatabaseBenchmarkReport{
    private const int MaximumBytes=8*1024*1024;

    public static async Task<IReadOnlyList<DatabaseBenchmarkResult>> ReadAsync(Stream input,CancellationToken cancellation=default){
        using var document=await ReadDocumentAsync(input,cancellation).ConfigureAwait(false);
        return ReadMatrix(document.RootElement);
    }

    public static async Task<(IReadOnlyList<DatabaseBenchmarkResult> Queries,IReadOnlyList<CalibrationBenchmarkResult> Calibrations)>
        ReadComparisonsAsync(Stream input,CancellationToken cancellation=default){
        using var document=await ReadDocumentAsync(input,cancellation).ConfigureAwait(false);
        var root=document.RootElement;
        if(root.ValueKind==JsonValueKind.Object&&root.TryGetProperty("profiles",out _)){
            return ([],CalibrationBenchmarkResult.校正の比較結果を読む(root));
        }
        return (ReadMatrix(root),[]);
    }

    private static async Task<JsonDocument> ReadDocumentAsync(Stream input,CancellationToken cancellation){
        using var content=new MemoryStream();
        var buffer=new byte[32*1024];
        while(await input.ReadAsync(buffer.AsMemory(),cancellation).ConfigureAwait(false) is >0 and var length){
            if(length>MaximumBytes-content.Length){throw new InvalidDataException("計測結果は8 MiB以下にしてください。");}
            content.Write(buffer,0,length);
        }
        content.Position=0;
        return await JsonDocument.ParseAsync(content,cancellationToken:cancellation).ConfigureAwait(false);
    }

    private static IReadOnlyList<DatabaseBenchmarkResult> ReadMatrix(JsonElement root){
        var report=root.Deserialize<Matrix>();
        if(report?.Databases is not{Count:>0}){throw new InvalidDataException("DBの計測結果が見つかりません。");}
        var results=new List<DatabaseBenchmarkResult>();
        foreach(var (database,run) in report.Databases){
            if(run is null){throw new InvalidDataException("DBごとの比較情報がありません。");}
            foreach(var (kind,workloads) in new[]{("ビュー",run.Views),("基表",run.Tables)}){
                if(workloads is null){continue;}
                foreach(var (name,workload) in workloads){
                    if(workload is null){throw new InvalidDataException("クエリごとの比較情報がありません。");}
                    var comparison=workload.Comparison;
                    var exact=comparison is{Equal:true,SqlRows:>=0}&&comparison.SqlRows==comparison.NativeRows;
                    var sql=workload.Steady?.Sql;
                    var native=workload.Steady?.Native;
                    results.Add(new(database,kind,name,workload.Route,run.Outcome??"未取得",exact,comparison?.NativeRows,
                        run.SameBudget,run.Outcome=="Passed"&&run.AllCyclesExact&&workload.Complete,
                        Statistics(sql?.Elapsed),Statistics(native?.Elapsed),Statistics(sql?.Cpu)?.Median,Statistics(native?.Cpu)?.Median,
                        Statistics(native?.Allocated)?.Median,run.Peaks?.Sql,run.Peaks?.Native,run.RunId,run.Log){
                            SqlFirstMilliseconds=workload.First?.Sql?.Milliseconds,
                            SeamlessFirstMilliseconds=workload.First?.Native?.Milliseconds,
                            SqlPlan=workload.SqlPlan,
                            GeneratedSource=workload.GeneratedSource,
                        });
                }
            }
        }
        if(results.Count==0){throw new InvalidDataException("表示できるクエリ別の計測結果がありません。");}
        return results.AsReadOnly();
    }

    private static DatabaseBenchmarkStatistics? Statistics(Samples? samples)=>
        samples is{Count:>0,Minimum:>=0}&&double.IsFinite(samples.Maximum)&&samples.Minimum<=samples.Median&&samples.Median<=samples.Maximum
        ?new(samples.Median,samples.Minimum,samples.Maximum,samples.Count):null;

    private sealed record Matrix([property:JsonPropertyName("databases")] Dictionary<string,Run> Databases);
    private sealed record Run([property:JsonPropertyName("views")] Dictionary<string,Workload>? Views,
        [property:JsonPropertyName("tables")] Dictionary<string,Workload>? Tables,[property:JsonPropertyName("outcome")] string? Outcome,
        [property:JsonPropertyName("same_budget")] bool SameBudget,[property:JsonPropertyName("all_cycles_exact")] bool AllCyclesExact,
        [property:JsonPropertyName("cgroup_peak_bytes")] MemoryPeaks? Peaks,[property:JsonPropertyName("run_id")] string? RunId,
        [property:JsonPropertyName("log")] string? Log);
    private sealed record Workload([property:JsonPropertyName("route")] string? Route,
        [property:JsonPropertyName("strict_comparison")] Comparison? Comparison,
        [property:JsonPropertyName("steady")] Steady? Steady,[property:JsonPropertyName("complete")] bool Complete,
        [property:JsonPropertyName("first")] FirstTrial? First,
        [property:JsonPropertyName("plan")] string? SqlPlan,[property:JsonPropertyName("generated")] string? GeneratedSource);
    private sealed record FirstTrial([property:JsonPropertyName("sql")] FirstElapsed? Sql,[property:JsonPropertyName("native")] FirstElapsed? Native);
    private sealed record FirstElapsed([property:JsonPropertyName("ms")] double? Milliseconds);
    private sealed record Comparison([property:JsonPropertyName("equal")] bool Equal,
        [property:JsonPropertyName("sql_rows")] long? SqlRows,[property:JsonPropertyName("native_rows")] long? NativeRows);
    private sealed record Steady([property:JsonPropertyName("sql")] Engine? Sql,[property:JsonPropertyName("native")] Engine? Native);
    private sealed record Engine([property:JsonPropertyName("ms")] Samples? Elapsed,[property:JsonPropertyName("cpuMs")] Samples? Cpu,
        [property:JsonPropertyName("allocated")] Samples? Allocated);
    private sealed record Samples([property:JsonPropertyName("median")] double Median,[property:JsonPropertyName("min")] double Minimum,
        [property:JsonPropertyName("max")] double Maximum,[property:JsonPropertyName("n")] int Count);
    private sealed record MemoryPeaks([property:JsonPropertyName("sql")] long? Sql,[property:JsonPropertyName("native")] long? Native);
}
