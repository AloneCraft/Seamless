using System.Globalization;
using System.Text;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    private ObjectExecutionResult 読み取り専用SQLを実行する(ObjectExecutionRequest 要求,string 本文,DefinitionVersion 公開版,DatabaseContainer 対象DB,Action? 認可する処理,CancellationToken 取消トークン){
        if(要求.JoinBenchmark is not null||要求.OptimizationStages is not null||要求.Arguments.Length!=0||
            string.IsNullOrWhiteSpace(本文)||Encoding.UTF8.GetByteCount(本文)>65536){
            throw new ManagementException("InvalidRequest","64 KiB 以内の読み取り専用 SELECT を1文指定してください。");
        }
        var 集計校正=診断用の集計校正を読む();
        var 登録簿=new DatabaseRegistry{グループ集計のストア条件を取得するか=集計校正 is not null};
        登録簿.Register(公開版.Database,new InProcessDatabaseAdapter(対象DB),readOnly:true);
        var エンジン=new SqlQueryEngine(登録簿){DiagnoseGroupBy=true,整数グループ集計の校正=集計校正};
        var 計画=エンジン.Prepare(本文,公開版.Database);
        using var 実行プロファイラー=QueryProfiler.Begin(this.store.ResourceBudget,maximumRegions:8);
        var query=計画.Execute(options:new ExecutionOptions{
            ParentBudget=this.store.ResourceBudget,
            TemporaryDirectory=Path.Combine(this.store.Root,"Temp","Sql"),
            CancellationToken=取消トークン
        });
        var columns=query.Columns.Select((column,i)=>new CatalogField(i.ToString(CultureInfo.InvariantCulture),column.Type.Name){DisplayName=column.Name}).ToArray();
        var rows=new List<JsonElement>();
        var bytes=0;
        var more=false;
        foreach(var row in query.Rows){
            取消トークン.ThrowIfCancellationRequested();
            if(rows.Count==要求.Limit){more=true;break;}
            var next=RuntimeValueJson.Serialize(row.Select((value,i)=>(columns[i].Name,value)).ToDictionary(item=>item.Name,item=>item.value));
            var size=Encoding.UTF8.GetByteCount(next.GetRawText());
            if(size>MaximumRowResponseBytes/2-bytes){more=true;break;}
            bytes+=size;
            rows.Add(next);
        }
        認可する処理?.Invoke();
        return new(公開版.Version,true,null,rows.ToArray(),columns,more){
            SqlDecisions=実行プロファイラー.Complete().OptimizationDecisions,
            SqlGroupPlan=計画.GroupByNodes.Select(node=>new SqlGroupPlanNode(node.Offset.ToString(CultureInfo.InvariantCulture),node.Offset,node.Length)).Distinct().ToArray()
        };
    }

    private static 整数グループ集計校正? 診断用の集計校正を読む(){
        var パス=Environment.GetEnvironmentVariable("SEAMLESS_DIAGNOSTIC_SQL_GROUP_BY_PROFILE");
        if(string.IsNullOrEmpty(パス))
            return null;
        using var ストリーム=File.OpenRead(パス);
        return 整数グループ集計校正.保存済みの校正を読む(ストリーム);
    }
}
