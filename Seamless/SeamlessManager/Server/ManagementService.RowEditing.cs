namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    private const ManagementPermission LegacyAdministrator=ManagementPermission.View|ManagementPermission.Execute|ManagementPermission.Edit|
        ManagementPermission.Validate|ManagementPermission.Apply|ManagementPermission.Manage;

    public Task<TableRows> ReadRowsAsync(UserAccount user,TableRowsRequest request,CancellationToken cancellation=default){
        if(request.Database==SystemDatabaseId||DatabaseSystemObjects.Contains(request.Table)){
            return Task.FromResult(this.ReadSystemRows(user,request,cancellation));
        }
        var id=this.AuthorizeRowDatabase(user,request.Database,ManagementPermission.View|ManagementPermission.ReadRows,true);
        this.AfterRowAuthorization?.Invoke();return this.runtime.ReadRowsAsync(request,id,cancellation,()=>{if(this.AuthorizeRowDatabase(user,request.Database,ManagementPermission.View|ManagementPermission.ReadRows,true)!=id){throw new ManagementException("CatalogChanged","行取得のDB識別が変わりました。");}});
    }

    public Task<ObjectExecutionResult> ExecuteObjectAsync(UserAccount user,ObjectExecutionRequest request,CancellationToken cancellation=default){
        if(request.JoinBenchmark is{DevelopmentComparison:true}
            &&(!this.DevelopmentCalibrationComparison||request.JoinBenchmark.ChangePin is not null)){
            throw new ManagementException("Unsupported","DBの開発用校正比較は開発起動で利用できます。方式の固定は比較画面から変更できません。");
        }
        var requiresSource=request.SqlText is not null||request.MeasurementMode==ObjectExecutionMeasurementMode.Profiled||request.IncludeOptimizationCode||request.JoinBenchmark is not null||request.Calibrate;
        var permissions=ManagementPermission.View;
        if(requiresSource||request.TraceOptions is not null||request.ResourceHeatOptions is not null){
            permissions|=ManagementPermission.ReadRows|ManagementPermission.Execute;
        }
        var id=this.AuthorizeRowDatabase(user,request.Database,permissions,false);
        if(request.JoinBenchmark?.ChangePin is not null||request.Calibrate){_=this.AuthorizeRowDatabase(user,request.Database,ManagementPermission.Manage,false);}
        if(request.ResourceHeatOptions is not null){this.AuthorizeResourceHeat(user);}
        if(requiresSource){this.AuthorizeProfile(user,id);}
        Action authorize=()=>{
            if(this.AuthorizeRowDatabase(user,request.Database,permissions,false)!=id){
                throw new ManagementException("CatalogChanged","問い合わせのDB識別が変わりました。");
            }
            if(requiresSource){this.AuthorizeProfile(user,id);}
            if((request.JoinBenchmark?.ChangePin is not null||request.Calibrate)&&this.AuthorizeRowDatabase(user,request.Database,ManagementPermission.Manage,false)!=id){
                throw new ManagementException("CatalogChanged","最適化の対象DBの識別が変わりました。");
            }
        };
        void AuthorizeSql(bool writes){
            authorize();
            if(writes&&this.AuthorizeRowDatabase(user,request.Database,permissions|ManagementPermission.WriteRows,false)!=id){
                throw new ManagementException("CatalogChanged","SQL更新の対象DBの識別が変わりました。");
            }
        }
        this.AfterRowAuthorization?.Invoke();
        var result=this.runtime.ExecuteObjectAsync(request,id,cancellation,authorize,request.SqlText is null?null:AuthorizeSql);
        if(request.ResourceHeatOptions is not null){result=this.ResourceHeatResultAsync(user,result);}
        if(requiresSource){result=this.ProfileResultAsync(user,id,result);}return result;
    }
    private void AuthorizeResourceHeat(UserAccount user){lock(this.store.Gate){Require(this.CurrentActor(user),"*",ManagementPermission.Manage);}}
    private async Task<ObjectExecutionResult> ResourceHeatResultAsync(UserAccount user,Task<ObjectExecutionResult> pending){var result=await pending.ConfigureAwait(false);this.AuthorizeResourceHeat(user);return result;}

    public Task<TableRowCommit> CommitRowsAsync(UserAccount user,TableRowBatch request,CancellationToken cancellation=default){
        var id=this.AuthorizeRowDatabase(user,request.Database,ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.WriteRows,true);
        this.AfterRowAuthorization?.Invoke();return this.runtime.CommitRowsAsync(request,id,user,cancellation);
    }

    internal Action? AfterRowAuthorization{get;set;}
    private string AuthorizeRowDatabase(UserAccount user,string database,ManagementPermission permissions,bool legacy){
        lock(this.store.Gate){
            var actor=this.CurrentActor(user);
            if(legacy){RequireRowDatabase(actor,database,permissions);}else{Require(actor,database,permissions);}
            return this.store.DatabaseDefinition(database).Definition.Id;
        }
    }

    private static void RequireRowDatabase(UserAccount user,string database,ManagementPermission permissions){
        if(string.IsNullOrWhiteSpace(database)){throw new ManagementException("InvalidRequest","DB名が必要です。");}
        if(database.Equals("system",StringComparison.OrdinalIgnoreCase)){throw new ManagementException("Permission","システムDBの行は管理用テーブル操作の対象外です。");}
        if(!Can(user,"*",LegacyAdministrator)){Require(user,database,permissions);}
    }
}
