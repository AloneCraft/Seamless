namespace Seamless.Management.Server;

internal sealed record StoredDatabaseBackupSchedule(string DefinitionId,string Database,long Revision,
    DatabaseBackupSchedule? Schedule,DateTimeOffset CheckedThrough);
internal readonly record struct DatabaseBackupOccurrence(DateTimeOffset At,bool MissingLocalTime);

public sealed partial class ManagementService{
    internal DatabaseBackupScheduling SaveDatabaseBackupSchedule(UserAccount actor,DatabaseBackupSchedulingEdit edit){
        var schedule=edit.Schedule;
        if(schedule is not null){
            _=ScheduleTimeZone(schedule);
            if(schedule.Weekdays is not{Length:>0 and <=7}||schedule.Weekdays.Any(day=>!Enum.IsDefined(day))
                ||schedule.Weekdays.Distinct().Count()!=schedule.Weekdays.Length){
                throw new ManagementException("Validation","定期バックアップの曜日を選んでください。");
            }
            schedule=schedule with{Weekdays=[..schedule.Weekdays.Order()]};
        }
        if(edit.Rehearsal){return this.SaveRehearsalSchedule(actor,edit with{Schedule=schedule});}
        lock(this.store.Gate){
            actor=this.CurrentActor(actor);
            var database=this.store.Read<DefinitionVersion>("active",edit.DefinitionId);
            if(database is not{Definition.Kind:DefinitionKind.Database}){
                throw new ManagementException("NotFound","公開 DB がありません。");
            }
            Require(actor,database.Database,ManagementPermission.Manage);
            var revision=this.ReadBackupScheduling(edit.DefinitionId)?.Revision??0;
            if(revision!=edit.ExpectedRevision){
                throw new ManagementException("Conflict","バックアップ予定が更新されています。最新の設定を確認してください。");
            }
            var now=DateTimeOffset.UtcNow;
            var state=new StoredDatabaseBackupSchedule(edit.DefinitionId,database.Database,checked(revision+1),schedule,now);
            this.store.Write(()=>this.store.Put("databaseBackupSchedule",edit.DefinitionId,state));
            return DescribeBackupScheduling(state,now);
        }
    }

    private StoredDatabaseBackupSchedule? ReadBackupScheduling(string definitionId)=>
        this.store.Read<StoredDatabaseBackupSchedule>("databaseBackupSchedule",definitionId);

    private static DatabaseBackupScheduling DescribeBackupScheduling(StoredDatabaseBackupSchedule? state,DateTimeOffset now){
        if(state?.Schedule is not{} schedule){return new(state?.Revision??0,null,null);}
        var next=BackupOccurrences(schedule,now,now.AddDays(8)).FirstOrDefault(occurrence=>!occurrence.MissingLocalTime);
        DateTimeOffset? at=null;
        if(next!=default){at=next.At;}
        return new(state.Revision,schedule,at);
    }

    internal static IEnumerable<DatabaseBackupOccurrence> BackupOccurrences(DatabaseBackupSchedule schedule,
        DateTimeOffset after,DateTimeOffset through){
        if(after>=through){yield break;}
        var zone=ScheduleTimeZone(schedule);
        var first=DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(after,zone).Date);
        var last=DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(through,zone).Date);
        for(var date=first;date<=last;date=date.AddDays(1)){
            if(!schedule.Weekdays.Contains(date.DayOfWeek)){continue;}
            var local=date.ToDateTime(schedule.LocalTime);
            var missing=zone.IsInvalidTime(local);
            while(zone.IsInvalidTime(local)){local=local.AddMinutes(1);}
            TimeSpan offset;
            if(zone.IsAmbiguousTime(local)){offset=zone.GetAmbiguousTimeOffsets(local).Max();}
            else{offset=zone.GetUtcOffset(local);}
            var at=new DateTimeOffset(local,offset).ToUniversalTime();
            if(at>after&&at<=through){yield return new(at,missing);}
        }
    }

    private static TimeZoneInfo ScheduleTimeZone(DatabaseBackupSchedule schedule){
        if(string.IsNullOrWhiteSpace(schedule.TimeZoneId)){
            throw new ManagementException("Validation","定期バックアップのタイムゾーンを選んでください。");
        }
        try{return TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);}
        catch(Exception error) when(error is TimeZoneNotFoundException or InvalidTimeZoneException){
            throw new ManagementException("Validation","サーバーが扱えるタイムゾーンを指定してください。");
        }
    }

    private async Task RunBackupSchedulesAsync(DateTimeOffset startedAt,CancellationToken cancellation){
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(30));
        var jobs=new List<Task>();
        try{
            this.ClaimScheduledBackups(startedAt,true);
            await this.ProcessScheduledRehearsalsAsync(startedAt,true,cancellation).ConfigureAwait(false);
            while(await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false)){
                jobs.RemoveAll(static task=>task.IsCompleted);
                var now=DateTimeOffset.UtcNow;
                jobs.Add(Task.Run(()=>this.RunRehearsalTickAsync(now,cancellation)));
                foreach(var (operation,destination) in this.ClaimScheduledBackups(now,false)){
                    jobs.Add(Task.Run(()=>{
                        try{this.RunDatabaseBackup("backup-schedule",operation,destination,cancellation);}
                        catch(Exception error){System.Diagnostics.Trace.TraceWarning("定期バックアップの結果を保存できませんでした。"+error.Message);}
                    }));
                }
            }
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){}
        finally{await Task.WhenAll(jobs).ConfigureAwait(false);}
    }

    private (DatabaseBackupOperation Operation,string Root)[] ClaimScheduledBackups(DateTimeOffset now,bool restarting){
        var ready=new List<(DatabaseBackupOperation Operation,string Root)>();
        var decisionsByDatabase=new List<(StoredDatabaseBackupSchedule State,DatabaseBackupOperation[] Decisions)>();
        lock(this.store.Gate){
            foreach(var saved in this.store.PlacementRecords<StoredDatabaseBackupSchedule>("databaseBackupSchedule").ToArray()){
                if(saved.Schedule is not{} schedule||saved.CheckedThrough>=now){continue;}
                var due=BackupOccurrences(schedule,saved.CheckedThrough,now).ToArray();
                if(due.Length==0){continue;}
                var decisions=new List<DatabaseBackupOperation>(due.Length);
                var version=this.store.Read<DefinitionVersion>("active",saved.DefinitionId);
                var live=this.liveBackups.ContainsKey(saved.DefinitionId);
                foreach(var occurrence in due){
                    var scheduled=new DatabaseBackupOperation(Guid.NewGuid(),saved.DefinitionId,
                        version?.Database??saved.Database,"",OperationState.Running,now){ScheduledAt=occurrence.At};
                    string? skipped=null;
                    if(occurrence.MissingLocalTime){skipped="タイムゾーンの時刻変更で予定時刻がありません。";}
                    else if(restarting){skipped="サーバー停止中に過ぎた予定です。";}
                    else if(version is not{Definition.Kind:DefinitionKind.Database}){skipped="対象 DB は停止中か公開されていません。";}
                    else if(live){skipped="同じ DB のバックアップが実行中です。";}
                    if(skipped is not null){
                        decisions.Add(scheduled with{State=OperationState.Cancelled,Skipped=true,Error=skipped});
                        continue;
                    }
                    try{
                        var root=ManagementPlacement.DirectoryPath(Path.Combine(this.store.Root,"backups"),allowShortcut:true);
                        var operation=scheduled with{Destination=Path.Combine(root,saved.DefinitionId,scheduled.Id.ToString("N"))};
                        decisions.Add(operation);
                        ready.Add((operation,root));
                        live=true;
                    }catch(Exception error) when(error is IOException or UnauthorizedAccessException){
                        decisions.Add(scheduled with{State=OperationState.Failed,Error=error.Message});
                    }
                }
                decisionsByDatabase.Add((saved with{CheckedThrough=now},decisions.ToArray()));
            }
            if(decisionsByDatabase.Count>0){
                this.store.Write(()=>{
                    foreach(var (state,decisions) in decisionsByDatabase){
                        this.store.Put("databaseBackupSchedule",state.DefinitionId,state);
                        foreach(var item in decisions){
                            this.store.Put("databaseBackupOperation",item.Id.ToString("N"),item);
                            if(item.State!=OperationState.Running){this.store.AddHistory("backup-schedule",item.Database,"DatabaseBackupNotStarted",item.DefinitionId,0);}
                        }
                    }
                });
                foreach(var (operation,_) in ready){this.liveBackups.Add(operation.DefinitionId,operation);}
            }
        }
        return ready.ToArray();
    }
}
