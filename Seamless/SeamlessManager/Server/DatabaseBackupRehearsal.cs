using System.Net.NetworkInformation;

namespace Seamless.Management.Server;

internal sealed record DatabaseBackupReadCheck(string Table,int SampledRows);
internal sealed record DatabaseBackupRehearsalResult(string State,string Machine,DateTimeOffset At,Guid? BackupId,
    DateTimeOffset? SavedAt,bool FilesVerified,bool Opened,DatabaseBackupReadCheck[] Tables,string? Reason){
    public string? CleanupError{get;init;}
}

internal static class DatabaseBackupRehearsal{
    internal static DatabaseBackupRehearsalResult Run(string source,string recoveryKey,string scratchRoot,string expectedMachine,
        CancellationToken cancellation){
        var machine=Environment.MachineName;
        var at=DateTimeOffset.UtcNow;
        if(!string.Equals(machine,expectedMachine,StringComparison.OrdinalIgnoreCase)){
            return new("Skipped",machine,at,null,null,false,false,[],"指定された復元試験用 VM で起動してください。");
        }
        if(NetworkInterface.GetAllNetworkInterfaces().Any(adapter=>adapter.NetworkInterfaceType!=NetworkInterfaceType.Loopback
            &&adapter.OperationalStatus==OperationalStatus.Up)){
            return new("Skipped",machine,at,null,null,false,false,[],"試験用 VM のループバック以外のネットワークを切断してください。");
        }
        cancellation.ThrowIfCancellationRequested();
        scratchRoot=Path.GetFullPath(scratchRoot);
        SourceWorkspace.CheckLinks(scratchRoot);
        Directory.CreateDirectory(scratchRoot);
        var scratch=Path.Combine(scratchRoot,"backup-rehearsal-"+Guid.NewGuid().ToString("N"));
        DatabaseBackupManifest? manifest=null;
        var tables=new List<DatabaseBackupReadCheck>();
        var opened=false;
        DatabaseBackupRehearsalResult? result=null;
        try{
            using var key=DatabaseBackupArchive.ReadRecoveryKey(recoveryKey);
            using var store=ManagementStore.Initialize(scratch,"restore-test","Isolated-"+Guid.NewGuid().ToString("N"));
            using var runtime=new NativeRuntime(store,startAuditWorker:false);
            runtime.RestoreOnlineBackup(source,key,"restore-test",cancellation,value=>manifest=value,tables.Add,()=>opened=true);
            result=new("Passed",machine,at,manifest!.Id,manifest.SavedAt,true,true,tables.ToArray(),null);
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){
            result=new("Cancelled",machine,at,manifest?.Id,manifest?.SavedAt,manifest is not null,opened,tables.ToArray(),"復元試験が取り消されました。");
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException
                or ManagementException or InvalidOperationException or NotSupportedException or System.Security.Cryptography.CryptographicException){
            result=new("Failed",machine,at,manifest?.Id,manifest?.SavedAt,manifest is not null,opened,tables.ToArray(),error.Message);
        }finally{
            try{
                SourceWorkspace.CheckLinks(scratch);
                if(Directory.Exists(scratch)){Directory.Delete(scratch,recursive:true);}
            }catch(Exception error) when(error is IOException or UnauthorizedAccessException){
                if(result is not null){result=result with{CleanupError=error.Message};}
                else{System.Diagnostics.Trace.TraceWarning("復元試験領域を片付けられませんでした。"+error.Message);}
            }
        }
        return result!;
    }
}
