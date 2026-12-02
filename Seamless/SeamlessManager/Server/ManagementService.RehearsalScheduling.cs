using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Seamless.Management.Server;

internal sealed record StoredRehearsalSchedule(string DefinitionId,string Database,long Revision,
    DatabaseBackupSchedule? Schedule,DateTimeOffset CheckedThrough);
internal sealed record StoredRehearsal(string DefinitionId,DatabaseBackupRehearsalStatus Status);
internal sealed record RehearsalVmReport(string Stage,string? Machine,string Status,int? Exit,int? ActiveNonLoopback,
    int? RemainingScratchDirectories,DatabaseBackupRehearsalResult? Result,string? Message);

public sealed partial class ManagementService{
    private const string RehearsalScheduleKey="databaseRehearsalSchedule";
    private const string RehearsalHistoryKey="databaseRehearsal";
    private readonly string? rehearsalRunner=Environment.GetEnvironmentVariable("SEAMLESS_REHEARSAL_RUNNER");
    private bool rehearsalRunning;

    private readonly string? rehearsalVmConfig=Environment.GetEnvironmentVariable("SEAMLESS_REHEARSAL_VM_CONFIG");

    private bool RehearsalAvailable=>OperatingSystem.IsWindows()&&Path.IsPathFullyQualified(this.rehearsalRunner??"")
        &&File.Exists(this.rehearsalRunner)&&Path.IsPathFullyQualified(this.rehearsalVmConfig??"")&&File.Exists(this.rehearsalVmConfig);
    internal Func<string,Guid,CancellationToken,Task<RehearsalVmReport>>? RunRehearsalForTest{get;set;}

    private DatabaseBackupScheduling SaveRehearsalSchedule(UserAccount actor,DatabaseBackupSchedulingEdit edit){
        lock(this.store.Gate){
            actor=this.CurrentActor(actor);
            var database=this.store.Read<DefinitionVersion>("active",edit.DefinitionId);
            if(database is not{Definition.Kind:DefinitionKind.Database}){
                throw new ManagementException("NotFound","公開 DB がありません。");
            }
            Require(actor,database.Database,ManagementPermission.Manage);
            if(edit.Schedule is not null&&!this.RehearsalAvailable&&this.RunRehearsalForTest is null){
                throw new ManagementException("Unavailable","サーバーに専用の復元試験 VM が設定されていません。");
            }
            var revision=this.store.Read<StoredRehearsalSchedule>(RehearsalScheduleKey,edit.DefinitionId)?.Revision??0;
            if(revision!=edit.ExpectedRevision){throw new ManagementException("Conflict","復元試験の予定が更新されています。");}
            var now=DateTimeOffset.UtcNow;
            var state=new StoredRehearsalSchedule(edit.DefinitionId,database.Database,checked(revision+1),edit.Schedule,now);
            this.store.Write(()=>this.store.Put(RehearsalScheduleKey,edit.DefinitionId,state));
            return DescribeRehearsalSchedule(state,now);
        }
    }

    private static DatabaseBackupScheduling DescribeRehearsalSchedule(StoredRehearsalSchedule? schedule,DateTimeOffset now)=>
        DescribeBackupScheduling(schedule is null?null:new(schedule.DefinitionId,schedule.Database,schedule.Revision,
            schedule.Schedule,schedule.CheckedThrough),now);

    private static string RehearsalRecordKey(StoredRehearsal item)=>item.Status.Id.ToString("N");

    private async Task RunRehearsalTickAsync(DateTimeOffset now,CancellationToken cancellation){
        try{await this.ProcessScheduledRehearsalsAsync(now,false,cancellation).ConfigureAwait(false);}
        catch(OperationCanceledException) when(cancellation.IsCancellationRequested){}
        catch(Exception error){Trace.TraceWarning("定期復元試験の結果を保存できませんでした。"+error.Message);}
    }

    internal async Task ProcessScheduledRehearsalsAsync(DateTimeOffset now,bool restarting,CancellationToken cancellation){
        StoredRehearsal? claimed=null;
        DatabaseBackupOperation? backup=null;
        lock(this.store.Gate){
            var schedules=this.store.PlacementRecords<StoredRehearsalSchedule>(RehearsalScheduleKey)
                .Where(static state=>state.Schedule is not null)
                .Select(state=>(State:state,Due:BackupOccurrences(state.Schedule!,state.CheckedThrough,now).ToArray()))
                .Where(static item=>item.Due.Length>0).ToArray();
            if(!restarting&&schedules.Length==0){return;}
            this.store.Write(()=>{
                if(restarting){
                    foreach(var entry in this.store.PlacementRecords<StoredRehearsal>(RehearsalHistoryKey).ToArray()){
                        if(entry.Status.State==OperationState.Running){
                            this.WriteRehearsalEntry(entry with{Status=entry.Status with{State=OperationState.Cancelled,CompletedAt=now,
                                Reason="管理サーバーの停止で試験結果を受け取れませんでした。"}});
                        }
                    }
                }
                foreach(var (state,due) in schedules){
                    var database=this.store.Read<DefinitionVersion>("active",state.DefinitionId);
                    foreach(var occurrence in due){
                        var reason=this.GetRehearsalSkipReason(database,occurrence,restarting,claimed is not null);
                        DatabaseBackupOperation? target=null;
                        if(reason is null){
                            target=this.store.PlacementRecords<DatabaseBackupOperation>("databaseBackupOperation")
                                .Where(item=>item.DefinitionId==state.DefinitionId&&item.State==OperationState.Succeeded&&item.Manifest is not null)
                                .OrderByDescending(item=>item.Manifest!.SavedAt).ThenByDescending(item=>item.Manifest!.CompletedAt).FirstOrDefault();
                            if(target is null){reason="確定済みの完全バックアップがありません。";}
                        }
                        var result=new DatabaseBackupRehearsalStatus(Guid.NewGuid(),reason is null?OperationState.Running:OperationState.Cancelled,
                            reason is not null,occurrence.At,reason is null?now:null,reason is null?null:now,target?.Id,
                            target?.Manifest?.SavedAt,null,false,false,[],reason,null);
                        var entry=new StoredRehearsal(state.DefinitionId,result);
                        this.WriteRehearsalEntry(entry);
                        if(reason is null){claimed=entry;backup=target;}
                    }
                    this.store.Put(RehearsalScheduleKey,state.DefinitionId,state with{CheckedThrough=now});
                }
            });
            if(claimed is not null){this.rehearsalRunning=true;}
        }
        if(claimed is not null){
            try{
                var finished=await this.RunScheduledRehearsalAsync(claimed,backup!,cancellation).ConfigureAwait(false);
                this.store.Write(()=>this.WriteRehearsalEntry(finished));
            }finally{
                lock(this.store.Gate){this.rehearsalRunning=false;}
            }
        }
    }

    private string? GetRehearsalSkipReason(DefinitionVersion? database,DatabaseBackupOccurrence occurrence,bool restarting,bool claimed){
        if(occurrence.MissingLocalTime){return "タイムゾーンの時刻変更で予定時刻がありません。";}
        if(restarting){return "サーバー停止中に過ぎた予定です。";}
        if(database is not{Definition.Kind:DefinitionKind.Database}){return "対象 DB は停止中か公開されていません。";}
        if(this.rehearsalRunning||claimed){return "専用 VM で別の復元試験が実行中です。";}
        if(!this.RehearsalAvailable&&this.RunRehearsalForTest is null){return "復元試験用 VM が設定されていません。";}
        return null;
    }

    private void WriteRehearsalEntry(StoredRehearsal entry)=>this.store.Put(RehearsalHistoryKey,RehearsalRecordKey(entry),entry);

    private async Task<StoredRehearsal> RunScheduledRehearsalAsync(StoredRehearsal entry,DatabaseBackupOperation backup,CancellationToken cancellation){
        var status=entry.Status;
        var work=Path.Combine(this.store.Root,"backup-rehearsals",status.Id.ToString("N"));
        var runnerFinished=false;
        var runnerStarted=false;
        try{
            SourceWorkspace.CheckLinks(work);
            Directory.CreateDirectory(work);
            using(var signingKey=this.OpenBackupSigningKey(create:false)){
                var manifest=DatabaseBackupArchive.Verify(backup.Destination,signingKey,Path.Combine(work,"backup"),cancellation,copyEnvelope:true);
                if(manifest.Id!=backup.Id||manifest.DatabaseId!=entry.DefinitionId||manifest.SavedAt!=status.SavedAt){
                    throw new InvalidDataException("選択したバックアップと署名付きの保存記録が一致しません。");
                }
                DatabaseBackupArchive.WriteDurably(Path.Combine(work,"recovery.der"),signingKey.ExportSubjectPublicKeyInfo());
            }
            cancellation.ThrowIfCancellationRequested();
            runnerStarted=true;
            var report=this.RunRehearsalForTest is{} test
                ?await test(work,status.Id,cancellation).ConfigureAwait(false)
                :await this.LaunchRehearsalRunnerAsync(work,status.Id,cancellation).ConfigureAwait(false);
            runnerFinished=true;
            status=ApplyRehearsalReport(status,report);
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){
            status=status with{State=OperationState.Cancelled,Reason="サーバーが停止したため復元試験の待機を中断しました。"};
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException or CryptographicException
            or InvalidOperationException or NotSupportedException or Win32Exception or JsonException){
            if(error is Win32Exception or JsonException){runnerFinished=true;}
            status=status with{State=OperationState.Failed,Reason=error.Message};
        }finally{
            if(!runnerStarted||runnerFinished){
                try{SourceWorkspace.CheckLinks(work);if(Directory.Exists(work)){Directory.Delete(work,recursive:true);}}
                catch(Exception error) when(error is IOException or UnauthorizedAccessException){
                    status=status with{State=OperationState.Failed,CleanupError="ホストの試験用コピーを片付けられませんでした。"+error.Message};
                }
            }
        }
        return entry with{Status=status with{CompletedAt=DateTimeOffset.UtcNow}};
    }

    internal static DatabaseBackupRehearsalStatus ApplyRehearsalReport(DatabaseBackupRehearsalStatus status,RehearsalVmReport report){
        if(report.Status is "Blocked" or "Skipped"){
            return status with{State=OperationState.Cancelled,Skipped=true,Machine=report.Machine,
                Reason=report.Result?.Reason??report.Message??"隔離した専用 VM で試験を開始できませんでした。"};
        }
        var result=report.Result;
        if(report.Stage!="restore"||result is null){
            return status with{State=OperationState.Failed,Machine=report.Machine,Reason=report.Message??"VM の復元試験結果を取得できませんでした。"};
        }
        var verified=result.BackupId==status.BackupId&&result.SavedAt==status.SavedAt&&result.FilesVerified;
        var opened=verified&&result.Opened;
        var passed=report.Status=="Passed"&&result.State=="Passed"&&verified&&opened&&report.Exit==0
            &&report.ActiveNonLoopback==0&&report.RemainingScratchDirectories==0&&result.CleanupError is null
            &&string.Equals(report.Machine,result.Machine,StringComparison.OrdinalIgnoreCase)&&result.Tables is not null;
        var cleanupError=result.CleanupError;
        if(report.RemainingScratchDirectories is >0&&cleanupError is null){cleanupError="試験領域が VM 内に残っています。";}
        return status with{State=passed?OperationState.Succeeded:OperationState.Failed,Machine=report.Machine,
            FilesVerified=verified,Opened=opened,Tables=opened&&result.Tables is{} tables
                ?tables.Select(static table=>new DatabaseBackupRehearsalTable(table.Table,table.SampledRows)).ToArray():[],
            Reason=passed?null:result.Reason??"対象、隔離、終了コードまたは後片付けの結果を照合できませんでした。",CleanupError=cleanupError};
    }

    private async Task<RehearsalVmReport> LaunchRehearsalRunnerAsync(string work,Guid id,CancellationToken cancellation){
        var start=new ProcessStartInfo("pwsh.exe"){
            WorkingDirectory=Path.GetDirectoryName(this.rehearsalRunner!)!,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(this.rehearsalRunner!);
        start.ArgumentList.Add("-InputDirectory");
        start.ArgumentList.Add(work);
        start.ArgumentList.Add("-RunId");
        start.ArgumentList.Add(id.ToString("N"));
        using var process=Process.Start(start)??throw new IOException("復元試験用 VM の起動処理を開始できませんでした。");
        var output=process.StandardOutput.ReadToEndAsync(cancellation);
        var error=process.StandardError.ReadToEndAsync(cancellation);
        await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        var json=await output.ConfigureAwait(false);
        var diagnostic=await error.ConfigureAwait(false);
        if(process.ExitCode!=0){return new("host",null,"Failed",process.ExitCode,null,null,null,diagnostic.Trim());}
        return JsonSerializer.Deserialize<RehearsalVmReport>(json,ManagementJson.Options)
            ??throw new InvalidDataException("復元試験用 VM の実行報告を読み取れません。");
    }
}
