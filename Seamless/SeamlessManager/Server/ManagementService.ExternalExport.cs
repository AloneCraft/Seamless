using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;

namespace Seamless.Management.Server;

internal sealed record DatabaseExportRequest(string Database,string DefinitionId,long Version,string ArtifactHash,bool IncludeRows,
    ExternalConnectionRequest? Connection,string? Destination){
    internal Guid OperationId{get;init;}
}
internal sealed record DatabaseExportNotice(string Object,string Reason,bool CanOmit);
internal sealed record DatabaseExportPreview(string Token,string[] Tables,DatabaseExportNotice[] Notices,bool CanExport){
    /// <summary>書き出せるが、SQL Server では動きが変わる所。確認や除外は求めない。</summary>
    public ExternalCompatibilityIssue[] Issues{get;init;}=[];
}
internal sealed record DatabaseExportResult(IReadOnlyDictionary<string,long> Rows,Stream? Script){
    internal OperationProgress? Timeline{get;init;}
}

internal sealed record DatabaseExportOutput(IReadOnlyDictionary<string,long> Rows,string? ScriptPath);
/// <summary>IDE からの書き出しの実行。SQL ファイルへ書くときは、同じ PC の OutputPath へ保存する。</summary>
internal sealed record DatabaseExportCommand(DatabaseExportRequest Request,string PreviewToken,bool ConfirmOmissions=false,string? OutputPath=null){
    internal async Task<DatabaseExportOutput> SaveAsync(DatabaseExportResult result,CancellationToken cancellation){
        if(result.Script is not{} script){return new(result.Rows,null);}
        await using var source=script;
        if(!Path.IsPathFullyQualified(this.OutputPath??"")){throw new ManagementException("InvalidRequest","保存先のファイルを指定してください。");}
        var path=Path.GetFullPath(this.OutputPath!);
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            await using(var output=File.Create(temporary)){await source.CopyToAsync(output,cancellation).ConfigureAwait(false);}
            File.Move(temporary,path,true);
        }finally{File.Delete(temporary);}
        return new(result.Rows,path);
    }
}

internal interface IManagementExportOperations{
    Task<DatabaseExportPreview> PreviewExportAsync(DatabaseExportRequest request,CancellationToken cancellationToken);
    Task<DatabaseExportResult> ExportAsync(DatabaseExportRequest request,string previewToken,bool confirmOmissions,CancellationToken cancellationToken);
}

public sealed partial class ManagementService{
    internal async Task<DatabaseExportResult> TrackExportAsync(UserAccount owner,DatabaseExportRequest request,Func<Task<DatabaseExportResult>> export){
        if(request.OperationId==Guid.Empty){return await export().ConfigureAwait(false);}
        using var scope=this.progress.Begin(request.OperationId,owner.Name);
        var result=await export().ConfigureAwait(false);
        return result with{Timeline=this.progress.Read(request.OperationId,owner.Name)};
    }
    internal Task<T> WithExportDatabaseAsync<T>(UserAccount owner,DatabaseExportRequest request,Func<DatabaseInstance,Task<T>> operation,CancellationToken cancellationToken){
        string Authorize()=>this.AuthorizeRowDatabase(owner,request.Database,ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Manage,false);
        var id=Authorize();
        if(id!=request.DefinitionId){throw new ManagementException("CatalogChanged","エクスポート元のDBが変わりました。");}
        return this.runtime.WithExportDatabaseAsync(id,request,Authorize,operation,cancellationToken);
    }
}

internal sealed partial class NativeRuntime{
    internal async Task<T> WithExportDatabaseAsync<T>(string id,DatabaseExportRequest request,Func<string> authorize,Func<DatabaseInstance,Task<T>> operation,CancellationToken cancellationToken){
        var gate=this.Gate("db:"+id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try{
            this.RequireNoStoreMove(id);
            if(authorize()!=id){throw new ManagementException("CatalogChanged","エクスポート元のDBが変わりました。");}
            var version=this.RowEditingVersion(request.Database,request.Version,id);
            if(version.ArtifactHash!=request.ArtifactHash){throw new ManagementException("SchemaMismatch","公開版が変わりました。再度下見してください。");}
            return await operation(this.Open(version)).ConfigureAwait(false);
        }finally{
            gate.Release();
        }
    }
}

internal sealed partial class ExternalTransferService{
    private sealed record ExportPreparation(SeamlessCatalog Catalog,SqlServerExportOptions Options,DatabaseExportPreview Preview);

    internal Task<DatabaseExportPreview> PreviewExportAsync(ManagementService management,UserAccount owner,DatabaseExportRequest request,CancellationToken cancellationToken)=>
        management.WithExportDatabaseAsync(owner,request,async instance=>
            (await this.PrepareExportAsync(instance,request,cancellationToken).ConfigureAwait(false)).Preview,cancellationToken);

    internal Task<DatabaseExportResult> ExportAsync(ManagementService management,UserAccount owner,DatabaseExportRequest request,string previewToken,bool confirmOmissions,CancellationToken cancellationToken,string? serverDataDirectory=null)=>
        management.TrackExportAsync(owner,request,()=>management.WithExportDatabaseAsync(owner,request,async instance=>{
            ExportPreparation plan;
            using(OperationProgressBoard.Step("書き出しの準備")){
                plan=await this.PrepareExportAsync(instance,request,cancellationToken).ConfigureAwait(false);
                if(!plan.Preview.CanExport||previewToken!=plan.Preview.Token||plan.Preview.Notices.Length>0&&!confirmOmissions){
                    throw new ManagementException("Conflict","エクスポートの下見をやり直し、対象外の項目を確認してください。");
                }
            }
            using var stages=new ExportStages();
            if(request.Connection is{} connection){
                stages.Begin("外部 DB への出力",true);
                if(connection.SavePassword){await this.ConnectAsync(connection,cancellationToken).ConfigureAwait(false);}
                var options=plan.Options with{DataDirectory=serverDataDirectory};
                var external=await SqlServerDatabaseExporter.ExportAsync(instance.Database,plan.Catalog,options,stages,cancellationToken,stages.FinalizeOutput).ConfigureAwait(false);
                return new DatabaseExportResult(external.Rows,null);
            }
            var directory=Path.Combine(management.ManagementRoot,"temporary");
            Directory.CreateDirectory(directory);
            var path=Path.Combine(directory,Guid.NewGuid().ToString("N")+".sql");
            try{
                stages.Begin("SQL ファイルへの出力",true);
                await SqlServerDatabaseExporter.WriteRestoreScriptAsync(instance.Database,plan.Catalog,path,plan.Options,cancellationToken,stages,stages.FinalizeOutput).ConfigureAwait(false);
                return new DatabaseExportResult(new Dictionary<string,long>(),new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,
                    65536,FileOptions.Asynchronous|FileOptions.SequentialScan|FileOptions.DeleteOnClose));
            }catch{
                File.Delete(path);
                throw;
            }
        },cancellationToken));

    private sealed class ExportStages:IProgress<GeneratedTableLoadProgress>,IDisposable{
        private readonly Dictionary<string,long> rows=[];
        private IDisposable? stage;
        internal void Begin(string name,bool heavy){
            this.stage?.Dispose();
            this.stage=OperationProgressBoard.Step(name,heavy,unit:"rows");
        }
        internal void FinalizeOutput()=>this.Begin("書き出し結果の確定",false);
        public void Report(GeneratedTableLoadProgress value){
            var prior=this.rows.GetValueOrDefault(value.Table);
            this.rows[value.Table]=Math.Max(prior,value.Rows);
            OperationProgressBoard.Add(value.Rows-prior);
        }
        public void Dispose()=>this.stage?.Dispose();
    }

    private async Task<ExportPreparation> PrepareExportAsync(DatabaseInstance instance,DatabaseExportRequest request,CancellationToken cancellationToken){
        if(request.Version<=0||string.IsNullOrWhiteSpace(request.ArtifactHash)){
            throw new ManagementException("InvalidRequest","エクスポート元の公開版を指定してください。");
        }
        var connection="";
        var destination=request.Database;
        if(request.Connection is{} external){
            destination=request.Destination??"";
            SqlServerDatabaseExporter.ValidateDestinationName(destination);
            (connection,_)=this.Resolve(external);
        }else if(request.Destination is not null){
            throw new ManagementException("InvalidRequest","SQLファイルには出力先DB名を指定できません。");
        }

        var type=instance.Database.GetType();
        var catalog=SeamlessCatalogReader.Read(type);
        var excludedTables=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludedQueries=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notices=new List<DatabaseExportNotice>();
        var objects=NativeCatalog.Read(type,null).Select(item=>item.Details.Object).ToArray();
        var knownQueries=objects.Where(item=>item.Kind is "View" or "ScalarFunction" or "TableFunction")
            .Select(item=>(string.IsNullOrEmpty(item.Schema)?"dbo":item.Schema)+"."+item.Name)
            .Concat(catalog.Views.Concat(catalog.Routines).Select(item=>item.Schema+"."+item.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var objectInfo in objects.Where(item=>item.UsesRelation)){
            var name=(string.IsNullOrEmpty(objectInfo.Schema)?"dbo":objectInfo.Schema)+"."+objectInfo.Name;
            var exclusions=objectInfo.Kind=="Table"?excludedTables:excludedQueries;
            if(exclusions.Add(name)){notices.Add(new(name,"RelationのためSQL Serverへ出力しません。",true));}
        }
        foreach(var table in catalog.Tables.Where(table=>table.Blocked)){
            var name=table.Schema+"."+table.Name;
            if(!excludedTables.Add(name)){continue;}
            notices.AddRange(catalog.Issues.Where(issue=>issue.Schema==table.Schema&&issue.Name==table.Name)
                .Select(issue=>new DatabaseExportNotice(
                    issue.Code=="UNSUPPORTED_COMPUTED_GETTER"?name+"."+issue.Column:name,
                    issue.Code=="UNSUPPORTED_COMPUTED_GETTER"?issue.Difference+" 確認後、この表を出力対象から外します。":issue.Difference,true)));
        }
        var options=new SqlServerExportOptions(connection,destination){SchemaOnly=!request.IncludeRows,
            ExcludedTables=excludedTables,ExcludedViews=excludedQueries,RequireFullText=true};
        string[] tables=[];
        ExternalCompatibilityIssue[] issues=[];
        var needsFullText=false;
        try{
            SqlServerDatabaseExporter.ExportPlan plan;
            while(true){
                var errors=new List<string>();
                plan=SqlServerDatabaseExporter.Prepare(catalog,options,type,cancellationToken,errors);
                if(errors.Count==0){
                    _=SqlServerDatabaseExporter.OrderExportObjects(plan,cancellationToken);
                    break;
                }
                var added=false;
                foreach(var message in errors){
                    var separator=message.IndexOf(" — ",StringComparison.Ordinal);
                    var name=separator>0?message[..separator]:request.Database;
                    var canOmit=separator>0&&knownQueries.Contains(name)&&!excludedQueries.Contains(name);
                    notices.Add(new(name,separator>0?message[(separator+3)..]:message,canOmit));
                }
                foreach(var notice in notices.Where(notice=>notice.CanOmit&&knownQueries.Contains(notice.Object))){
                    added|=excludedQueries.Add(notice.Object);
                }
                if(!added||notices.Any(notice=>!notice.CanOmit)){break;}
            }
            needsFullText=plan.Script.FullTextStatements.Count>0;
            tables=plan.Tables.Select(table=>table.Schema+"."+table.Name).ToArray();
            // SQL Server で動く文そのものを読んで調べる。動きを合わせるための SET XACT_ABORT ON は足さず、知らせるだけにする。
            issues=plan.Objects.Where(item=>item.Kind==CompatibilityObjectKind.StoredProcedure&&ProcedureTranslator.Differences(item.Definition.Definition).StopsOnError)
                .OrderBy(item=>item.Definition.Schema+"."+item.Definition.Name,StringComparer.Ordinal)
                .Select(item=>new ExternalCompatibilityIssue(item.Kind.ToString(),item.Definition.Schema,item.Definition.Name,null,"PROCEDURE_CONTINUES_AFTER_ERROR",
                    "C# ではエラーの所で止まりますが、SQL Server では次の文へ進みます。",[])).ToArray();
            foreach(var issue in plan.Issues.Where(issue=>issue.Code=="EXCLUDED_FOREIGN_KEY")){
                notices.Add(new(issue.Schema+"."+issue.Name,issue.Difference,true));
            }
            if(request.Connection is null&&(plan.Target.ImportedSqlColumnEncryption is not null||plan.Target.ImportedSqlMemoryOptions is not null)){
                notices.Add(new(request.Database,"暗号化列またはメモリ最適化ファイルグループを含むDBは単一ファイルに出力できません。",false));
            }
        }catch(Exception error)when(error is InvalidDataException or NotSupportedException or InvalidOperationException){
            notices.AddRange(error.Message.Split('\n',StringSplitOptions.RemoveEmptyEntries)
                .Select(message=>new DatabaseExportNotice(request.Database,message.TrimEnd('\r'),false)));
        }
        var target="";
        if(request.Connection is not null){
            var builder=new SqlConnectionStringBuilder(connection){InitialCatalog="master"};
            target=new SqlConnectionStringBuilder(request.Connection.ConnectionString){InitialCatalog="master"}.ConnectionString;
            await using var sql=new SqlConnection(builder.ConnectionString);
            await sql.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var query=new SqlCommand("SELECT DB_ID(@name);",sql);
            query.Parameters.AddWithValue("@name",destination);
            if(await query.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null and not DBNull){
                notices.Add(new(destination,"出力先に同じ名前のDBがあります。別の名前を指定してください。",false));
            }
            if(needsFullText){
                await using var fullText=new SqlCommand("SELECT CONVERT(int,FULLTEXTSERVICEPROPERTY('IsFullTextInstalled'));",sql);
                if(await fullText.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not 1){
                    notices.Add(new(destination,"出力先のSQL Serverで全文検索を利用できません。",false));
                }
            }
        }
        var ordered=notices.Distinct().OrderBy(notice=>notice.Object,StringComparer.Ordinal).ThenBy(notice=>notice.Reason,StringComparer.Ordinal).ToArray();
        var token=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{
            request.Database,request.DefinitionId,request.Version,request.ArtifactHash,request.IncludeRows,External=request.Connection is not null,Target=target,Destination=destination,Tables=tables,Notices=ordered
        })));
        return new(catalog,options,new(token,tables,ordered,ordered.All(notice=>notice.CanOmit)){Issues=issues});
    }
}
