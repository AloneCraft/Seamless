using System.Globalization;
using System.Text;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    private ObjectExecutionResult ExecuteReadOnlySql(ObjectExecutionRequest request,string text,DefinitionVersion version,DatabaseContainer database,Action? authorize,CancellationToken cancellation){
        if(request.JoinBenchmark is not null||request.OptimizationStages is not null||request.Arguments.Length!=0||
            string.IsNullOrWhiteSpace(text)||Encoding.UTF8.GetByteCount(text)>65536){
            throw new ManagementException("InvalidRequest","64 KiB 以内の読み取り専用 SELECT を1文指定してください。");
        }
        var profile=ReadGroupByDiagnosticProfile();
        var registry=new DatabaseRegistry{IncludeGroupByStore=profile is not null};
        registry.Register(version.Database,new InProcessDatabaseAdapter(database),readOnly:true);
        var engine=new SqlQueryEngine(registry){DiagnoseGroupBy=true,GroupByProfile=profile};
        var plan=engine.Prepare(text,version.Database);
        using var profiler=QueryProfiler.Begin(this.store.ResourceBudget,maximumRegions:8);
        var query=plan.Execute(options:new ExecutionOptions{
            ParentBudget=this.store.ResourceBudget,
            TemporaryDirectory=Path.Combine(this.store.Root,"Temp","Sql"),
            CancellationToken=cancellation
        });
        var columns=query.Columns.Select((column,i)=>new CatalogField(i.ToString(CultureInfo.InvariantCulture),column.Type.Name){DisplayName=column.Name}).ToArray();
        var rows=new List<JsonElement>();
        var bytes=0;
        var more=false;
        foreach(var row in query.Rows){
            cancellation.ThrowIfCancellationRequested();
            if(rows.Count==request.Limit){more=true;break;}
            var next=RuntimeValueJson.Serialize(row.Select((value,i)=>(columns[i].Name,value)).ToDictionary(item=>item.Name,item=>item.value));
            var size=Encoding.UTF8.GetByteCount(next.GetRawText());
            if(size>MaximumRowResponseBytes/2-bytes){more=true;break;}
            bytes+=size;
            rows.Add(next);
        }
        authorize?.Invoke();
        return new(version.Version,true,null,rows.ToArray(),columns,more){
            SqlDecisions=profiler.Complete().OptimizationDecisions,
            SqlGroupPlan=plan.GroupByNodes.Select(node=>new SqlGroupPlanNode(node.Offset.ToString(CultureInfo.InvariantCulture),node.Offset,node.Length)).Distinct().ToArray()
        };
    }

    private static SqlGroupByProfile? ReadGroupByDiagnosticProfile(){
        var path=Environment.GetEnvironmentVariable("SEAMLESS_DIAGNOSTIC_SQL_GROUP_BY_PROFILE");
        if(string.IsNullOrEmpty(path)){return null;}
        using var stream=File.OpenRead(path);
        return SqlGroupByProfile.Read(stream);
    }
}
