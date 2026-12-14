using System.Globalization;
using System.Text;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Execution;
namespace Seamless.Management.Server;
internal sealed partial class NativeRuntime{
    private ObjectExecutionResult SQLを実行する(ObjectExecutionRequest 要求,string 本文,DefinitionVersion 公開版,DatabaseContainer 対象DB,Action<bool> 認可,CancellationToken 取消){
        if(要求.JoinBenchmark is not null||要求.OptimizationStages is not null||要求.Arguments.Length!=0||
            要求.ExpectedVersion is not >0||string.IsNullOrWhiteSpace(本文)||Encoding.UTF8.GetByteCount(本文)>65536){
            throw new ManagementException("InvalidRequest","公開版と、64 KiB 以内の SQL を指定してください。");
        }
        var 集計校正=診断用の集計校正を読む();
        var 登録簿=new DatabaseRegistry{グループ集計のストア条件を取得するか=集計校正 is not null};
        登録簿.Register(公開版.Database,new InProcessDatabaseAdapter(対象DB));
        var エンジン=new SqlExecutionEngine(登録簿){LocalGroupCalibration=集計校正,DiagnoseLocalGroupBy=true,LocalQueryOptions=new(){
            ParentBudget=this.store.ResourceBudget,TemporaryDirectory=Path.Combine(this.store.Root,"Temp","Sql")
        }};
        using var セッション=new SessionContext(0,公開版.Database){CancellationToken=取消};
        var 明細=new List<SqlStatementResult>();
        var 残り=MaximumRowResponseBytes/2;
        var 文種="SQL";
        using var 実行=エンジン.Exec(本文,セッション,null,null,SqlDialect.SqlServer,書込=>{
            if(残り<1024){throw new ManagementException("Limit","SQLの応答サイズ上限に達しました。");}
            残り-=1024;
            文種=書込?"DML":"SELECT";
            認可(書込);
        }).GetEnumerator();
        while(true){
            using var 計測=QueryProfiler.Begin(this.store.ResourceBudget,maximumRegions:8);
            try{
                if(!実行.MoveNext()){break;}
                var 結果=実行.Current;
                if(結果.StatementError is{} 文エラー){throw 文エラー;}
                if(結果.StatementKind is{} 種類){文種=種類.ToString().ToUpperInvariant();}
                if(結果.Columns.Count==0){
                    var 更新件数=結果.StatementKind is SqlCommandKind.Insert or SqlCommandKind.Update or SqlCommandKind.Delete
                        ?(int?)結果.RowsAffected:null;
                    明細.Add(new(明細.Count+1,文種,null,更新件数));
                    continue;
                }
                var 列=結果.Columns.Select((column,i)=>new CatalogField(i.ToString(CultureInfo.InvariantCulture),column.SqlTypeName){DisplayName=column.Name}).ToArray();
                var 列の長さ=Encoding.UTF8.GetByteCount(ManagementJson.Element(列).GetRawText());
                if(列の長さ>残り){throw new ManagementException("Limit","SQLの応答サイズ上限に達しました。");}
                残り-=列の長さ;
                var 行=new List<JsonElement>();
                var 続き=false;
                foreach(var 値 in 結果.Rows){
                    取消.ThrowIfCancellationRequested();
                    if(行.Count==要求.Limit){続き=true;break;}
                    var 次=RuntimeValueJson.Serialize(値.Select((value,i)=>(列[i].Name,value)).ToDictionary(item=>item.Name,item=>item.value));
                    var 長さ=Encoding.UTF8.GetByteCount(次.GetRawText())+1;
                    if(長さ>残り){続き=true;break;}
                    残り-=長さ;
                    行.Add(次);
                }
                var データ=new ObjectExecutionResult(公開版.Version,true,null,行.ToArray(),列,続き){
                    SqlDecisions=計測.Complete().OptimizationDecisions,
                    SqlGroupPlan=結果.GroupByNodes?.Select(node=>new SqlGroupPlanNode(node.Offset.ToString(CultureInfo.InvariantCulture),node.Offset,node.Length)).Distinct().ToArray()
                };
                明細.Add(new(明細.Count+1,文種,データ,null));
            }catch(SqlQueryException 例外){
                明細.Add(new(明細.Count+1,文種,null,null,例外.Message,例外.Line));
                break;
            }catch(ManagementException 例外)when(例外.Code is "Permission" or "Limit"){
                明細.Add(new(明細.Count+1,文種,null,null,例外.Message));
                break;
            }
        }
        if(セッション.IsInTransaction){
            明細.Add(new(明細.Count+1,"ROLLBACK",null,null,"SQLの実行終了時に未確定の取引を取り消しました。"));
        }
        return new(公開版.Version,false,null,[],[],false){SqlStatements=明細.ToArray()};
    }
    private static 整数グループ集計校正? 診断用の集計校正を読む(){
        var パス=Environment.GetEnvironmentVariable("SEAMLESS_DIAGNOSTIC_SQL_GROUP_BY_PROFILE");
        if(string.IsNullOrEmpty(パス))
            return null;
        using var ストリーム=File.OpenRead(パス);
        return 整数グループ集計校正.保存済みの校正を読む(ストリーム);
    }
}
