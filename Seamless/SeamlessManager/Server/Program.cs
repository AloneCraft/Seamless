using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Seamless.Authentication;
using Seamless.Security;

namespace Seamless.Management.Server;

public static partial class Program{
    public static async Task<int> Main(string[] args){
        try{
            if(args.Length>0&&args[0]=="development-attach"){return await DescribeAttachTargetAsync(args);}
            if(args.Length==0&&File.Exists(Path.Combine(AppContext.BaseDirectory,ManagerSolutionStartup.FileName))){
                return await RunIdeAsync(["ide-standalone"]);
            }
            if(args.Length>0&&args[0]=="--solution"){return await RunIdeAsync(["ide-standalone",..args]);}
            if(args.Length>0&&args[0] is "ide-server" or "ide-standalone"){
                return await RunIdeAsync(args);
            }
            if(args.Length>0&&args[0]=="close-backup-lock-window"){
                if(!OperatingSystem.IsWindows()){throw new PlatformNotSupportedException("Windows専用です。");}
                var path=Optional("--path")??throw new ArgumentException("--path が必要です。");
                if(!int.TryParse(Optional("--pid"),out var pid)||!long.TryParse(Optional("--started-utc-ticks"),out var started)){
                    throw new ArgumentException("--pid と --started-utc-ticks が必要です。");
                }
                if(!WindowsBackupLocks.RequestClose(path,pid,started)){
                    throw new InvalidOperationException("閉じる操作を依頼できるメインウィンドウがありません。");
                }
                Console.WriteLine("閉じる操作を依頼しました。アプリ側の確認が出る場合があります。");
                return 0;
            }
            if(args.Length>0&&args[0]=="manager"){
                if(Optional("--gateway") is{} address){
                    if(!Uri.TryCreate(address,UriKind.Absolute,out var endpoint)||endpoint.Scheme!="https"||endpoint.UserInfo.Length!=0||endpoint.PathAndQuery!="/"||endpoint.Fragment.Length!=0){
                        throw new ArgumentException("--gateway に https://ホスト:管理RPCポート を指定してください。");
                    }
                    if(!Console.IsInputRedirected){throw new ArgumentException("Gateway のアクセストークンを標準入力から渡してください。");}
                    using var trust=Optional("--trusted-root") is{} path?X509CertificateLoader.LoadCertificateFromFile(path):null;
                    using var client=ManagementClient.ForAccessToken(endpoint.Host,endpoint.Port,await Console.In.ReadLineAsync()??"",trust);
                    using var stopGateway=new CancellationTokenSource();
                    using var ownerClient=await OpenGatewayOwnerClientAsync();
                    ConsoleCancelEventHandler cancelGateway=(_,e)=>{e.Cancel=true;stopGateway.Cancel();};
                    Console.CancelKeyPress+=cancelGateway;
                    try{
                        await using var web=await ManagerWebHost.StartGatewayAsync(ownerClient??client,stopGateway.Token);
                        var gatewayLaunch=web.Sessions.CreateLaunch();
                        if(Optional("--launch-file") is{} destination){
                            StartupFile.Publish(destination,gatewayLaunch.Url,cancellation:stopGateway.Token);
                        }else{ManagerBrowserLauncher.Open(gatewayLaunch);}
                        while(!stopGateway.IsCancellationRequested&&(Optional("--stop-file") is not{} signal||!File.Exists(signal))){await Task.Delay(250,stopGateway.Token);}
                    }catch(OperationCanceledException)when(stopGateway.IsCancellationRequested){}
                    finally{Console.CancelKeyPress-=cancelGateway;}
                    return 0;

                    async Task<ManagementClient?> OpenGatewayOwnerClientAsync(){
                        if(!args.Contains("--gateway-owner",StringComparer.Ordinal)){return null;}
                        if(!endpoint.Host.Equals("localhost",StringComparison.OrdinalIgnoreCase)&&
                           (!IPAddress.TryParse(endpoint.DnsSafeHost,out var localAddress)||!IPAddress.IsLoopback(localAddress))){
                            throw new ArgumentException("--gateway-owner は同じ PC の Gateway にのみ使用できます。");
                        }
                        var remote=await client.InfoAsync(stopGateway.Token);
                        if(!remote.Capabilities.Contains("OsOwnerPipeV1",StringComparer.Ordinal)){
                            throw new ManagementException("Unsupported","この Gateway はローカル所有者の管理接続に対応していません。");
                        }
                        if(remote.OwnerPipeName is not{} ownerPipe){throw new ManagementException("Unsupported","この Gateway はローカル所有者の管理接続の名前を返しません。");}
                        var local=ManagementClient.ForGatewayOwnerPipe(ownerPipe,client.Token!);
                        try{
                            var info=await local.InfoAsync(stopGateway.Token);
                            if(info.InstanceId!=remote.InstanceId){throw new ManagementException("Connection","Gateway のローカル管理接続の識別子が一致しません。");}
                            if(!info.Capabilities.Contains("OwnerExternalTransferV1",StringComparer.Ordinal)){
                                throw new ManagementException("Permission","この Gateway で外部 DB を取り込むには、DB 作成権限が必要です。");
                            }
                            return local;
                        }catch{local.Dispose();throw;}
                    }
                }
                var launch=await ManagerBrowserLauncher.CreateLaunchAsync(Required("--root"));
                if(Optional("--launch-file") is{} launchFile){
                    StartupFile.Publish(launchFile,launch.Url);
                }else{ManagerBrowserLauncher.Open(launch);}
                Console.WriteLine("所有者セッションでManagerを開きました。");return 0;
            }
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("Manager: manager --root <稼働中サーバーの保存先>。serveは同じプロセスでローカルWeb画面を配信します。--manager-port <ポート>で待受けポートを指定できます。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("Gateway の公開 DB を表示: manager --gateway https://ホスト:管理RPCポート [--trusted-root <CA証明書>]。同じPCで外部DBを取り込む場合は --gateway-owner を指定します。アクセストークンは標準入力から読みます。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("初回設定: setup-local --root <新しい保存先> --admin <管理者> --config <起動設定ファイル> / 既存登録: configure-local --root <保存先> --certificate <pfx> --config <起動設定ファイル> / 起動: serve --config <起動設定ファイル> またはIDE用 serve --workspace-config。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("既存DBへ更新監査を導入: enable-update-audit --root <停止中の管理領域> --database <DB名> --backup <空の退避先> [--operation-id <GUID>] / 結果照会: get-operation --root <停止中の管理領域> --operation-id <GUID>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("空DBの公開版を復旧: rebuild-empty-database --root <停止中の管理領域> --database-id <定義ID> --version <公開版> --artifact <成果物SHA-256> --backup <空の退避先> --verification-copy <空の検証先> --verifier <旧依存DLLで動かす検証用実行ファイル>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("主キー付き表の行を保持してDBを現ホスト向けに復旧: rebuild-database-host。引数は rebuild-empty-database と同じです。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("削除したDBをバックアップから復元: restore-deleted-database --root <停止中の管理領域> --operation-id <削除の操作ID>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("署名付きバックアップから同名 DB を復元: restore-database-backup --root <停止中の復元先の管理領域> --backup <バックアップのフォルダー> --trusted-key <作成元の確認ファイル>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("隔離 Windows VM で復元試験: rehearse-database-backup --machine <VM名> --scratch-root <VM内の作業領域> --backup <バックアップのフォルダー> --trusted-key <作成元の確認ファイル>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("通常読み取りの集計: 形式5では既定で1分単位・5秒ごとに保存。--read-audit-window-seconds <秒数>と--read-audit-save-seconds <秒数>で変更、--no-read-auditで停止。旧形式の自動更新は行いません。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("環境名: serve --environment <運用・開発など>。起動設定ファイルの EnvironmentName でも指定できます。Managerのタブ名に出します。管理領域には保存しません。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("管理RPCの共有受信予算:serve --maximum-buffered-request-bytes <バイト数>。TCP/TLSとローカルIPCに適用します。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("管理RPCの共有送信予算・期限: serve --maximum-pending-write-bytes <バイト数> --response-write-timeout-ms <ミリ秒>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("共通認可の初期登録: initialize-authorization --root <停止中の管理領域> --backup <空の退避先> --policy <ポリシーJSON> --oidc <認証元JSON>。API用アクセストークンは標準入力から受け取ります。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("復元の手順とプロンプト: recovery-guide --scenario <password|startup|migration|restore> [--root <管理領域>] [--backup <バックアップ>] [--error <エラー文>] [--open-folder] [--open-console]");}
            if(args.Length==0||args[0]=="--help"){
                Console.WriteLine("Seamless Management: init --root <directory> --admin <name> / serve --root <directory> --certificate <pfx> [--address 127.0.0.1] [--port 14336] [--ready-file <file>] [--stop-file <file>] / backup --root <stopped root> --destination <empty directory> / restore --backup <directory> --destination <empty directory> / reset-password --root <stopped root> --user <name> --backup <empty directory>. パスワード: SEAMLESS_MANAGEMENT_PASSWORD、証明書: SEAMLESS_MANAGEMENT_CERT_PASSWORD。");
                Console.WriteLine("RELサンプルの登録: install-relational-samples --root <停止中の保存先> --backup <空のバックアップ先> [--update]");
                return 0;
            }
            string? Optional(string name){var index=Array.IndexOf(args,name);if(index<0){return null;}if(index+1>=args.Length){throw new ArgumentException(name+"の値が必要です。");}return args[index+1];}
            string Required(string name)=>Optional(name)??throw new ArgumentException(name+"が必要です。");
            long? OptionalPositiveNumber(string name){
                if(Optional(name) is not{} value){return null;}
                if(!long.TryParse(value,global::System.Globalization.NumberStyles.None,global::System.Globalization.CultureInfo.InvariantCulture,out var number)||number<=0){throw new ArgumentException(name+" には正の整数を指定してください。");}
                return number;
            }
            if(args[0] is "migrate-drafts" or "migrate-database-placement"){
                throw new ManagementException("Unsupported","旧形式のDB配置と下書きの移行は終了しました。新しい管理領域を使用してください。");
            }
            if(args[0] is "rebuild-empty-database" or "verify-empty-database" or "rebuild-database-host" or "export-database-for-host-rebuild"){
                var recoveryRoot=Required("--root");var id=Required("--database-id");var artifact=Required("--artifact");
                var version=OptionalPositiveNumber("--version")??throw new ArgumentException("--version が必要です。");
                if(args[0] is "verify-empty-database" or "export-database-for-host-rebuild"){
                    Console.OutputEncoding=new System.Text.UTF8Encoding(false);
                    Console.WriteLine(EmptyDatabaseRebuild.Verify(recoveryRoot,id,version,artifact,args[0]=="export-database-for-host-rebuild"?Required("--output"):null));return 0;
                }
                using var cancellation=new CancellationTokenSource();ConsoleCancelEventHandler commandCancel=(_,eventArgs)=>{eventArgs.Cancel=true;cancellation.Cancel();};Console.CancelKeyPress+=commandCancel;
                try{
                    var rebuilt=EmptyDatabaseRebuild.Run(recoveryRoot,id,version,artifact,Required("--backup"),Required("--verification-copy"),Required("--verifier"),cancellation.Token,preserveRows:args[0]=="rebuild-database-host");
                    Console.WriteLine(JsonSerializer.Serialize(rebuilt,ManagementJson.Options));return 0;
                }finally{Console.CancelKeyPress-=commandCancel;}
            }
            if(args[0]=="initialize-authorization"){
                var policyRoot=Required("--root");var backup=Required("--backup");var policyPath=Required("--policy");var providerPath=Required("--oidc");
                if(!Console.IsInputRedirected){throw new ArgumentException("API用アクセストークンをリダイレクトした標準入力から渡してください。");}
                var version=await InitializeAuthorizationAsync(policyRoot,backup,policyPath,providerPath,await Console.In.ReadLineAsync());
                Console.WriteLine("共通認可ポリシーの版 "+version+" を確定しました。");return 0;
            }
            if(args[0]=="enable-update-audit"){
                var id=Guid.NewGuid();if(Optional("--operation-id") is{} text){id=Guid.Parse(text);}using var cancellation=new CancellationTokenSource();ConsoleCancelEventHandler commandCancel=(_,eventArgs)=>{eventArgs.Cancel=true;cancellation.Cancel();};Console.CancelKeyPress+=commandCancel;
                try{Console.WriteLine(JsonSerializer.Serialize(new{operationId=id,phase="Requested"},ManagementJson.Options));var result=UpdateAuditUpgrade.Enable(Required("--root"),Required("--database"),Required("--backup"),id,cancellation.Token);Console.WriteLine(JsonSerializer.Serialize(result,ManagementJson.Options));if(result.State==OperationState.Succeeded){return 0;}return 1;}finally{Console.CancelKeyPress-=commandCancel;}
            }
            if(args[0]=="get-operation"){var result=UpdateAuditUpgrade.GetOperation(Required("--root"),Guid.Parse(Required("--operation-id")));Console.WriteLine(JsonSerializer.Serialize(result,ManagementJson.Options));return 0;}
            if(args[0]=="restore-deleted-database"){
                using var cancellation=new CancellationTokenSource();ConsoleCancelEventHandler commandCancel=(_,eventArgs)=>{eventArgs.Cancel=true;cancellation.Cancel();};Console.CancelKeyPress+=commandCancel;
                try{
                    var restored=RestoreDeletedDatabase.Run(Required("--root"),Guid.Parse(Required("--operation-id")),cancellation.Token);
                    Console.WriteLine(JsonSerializer.Serialize(new{restored.Database,restored.Version,restored.Definition.Id},ManagementJson.Options));return 0;
                }finally{Console.CancelKeyPress-=commandCancel;}
            }
            if(args[0]=="restore-database-backup"){
                using var cancellation=new CancellationTokenSource();
                ConsoleCancelEventHandler commandCancel=(_,eventArgs)=>{eventArgs.Cancel=true;cancellation.Cancel();};
                Console.CancelKeyPress+=commandCancel;
                try{
                    var restoreRoot=Required("--root");
                    using var key=DatabaseBackupArchive.ReadRecoveryKey(Required("--trusted-key"));
                    using var owner=LockOffline(restoreRoot);
                    using var restoreStore=new ManagementStore(restoreRoot,owner,leaveOwnerOpen:true);
                    using var runtime=new NativeRuntime(restoreStore,startAuditWorker:false);
                    var restored=runtime.RestoreOnlineBackup(Required("--backup"),key,"offline-recovery",cancellation.Token);
                    Console.WriteLine(JsonSerializer.Serialize(new{restored.Database,restored.Version,restored.Definition.Id},ManagementJson.Options));
                    return 0;
                }finally{Console.CancelKeyPress-=commandCancel;}
            }
            if(args[0]=="rehearse-database-backup"){
                using var cancellation=new CancellationTokenSource();
                ConsoleCancelEventHandler commandCancel=(_,eventArgs)=>{eventArgs.Cancel=true;cancellation.Cancel();};
                Console.CancelKeyPress+=commandCancel;
                try{
                    var report=DatabaseBackupRehearsal.Run(Required("--backup"),Required("--trusted-key"),Required("--scratch-root"),
                        Required("--machine"),cancellation.Token);
                    Console.WriteLine(JsonSerializer.Serialize(report,ManagementJson.Options));
                    if(report.State=="Passed"&&report.CleanupError is null){return 0;}
                    if(report.State=="Skipped"){return 2;}
                    return 1;
                }finally{Console.CancelKeyPress-=commandCancel;}
            }
            if(args[0] is "setup-local" or "configure-local"){
                if(args[0]=="setup-local"){LocalServerSetup.Initialize(Required("--root"),Required("--admin"),ReadPassword(),Required("--config"));}
                else{LocalServerSetup.Register(Required("--root"),Required("--certificate"),Required("--config"),Optional("--local-user"));}
                Console.WriteLine("ローカル起動設定を保存しました。serve --config <設定ファイル>で起動できます。");return 0;
            }
            if(args[0]=="reset-password"){
                var resetRoot=Optional("--root")??Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_ROOT")??throw new ArgumentException("--rootが必要です。");
                ResetPassword(resetRoot,Required("--user"),Required("--backup"),ReadPassword());Console.WriteLine("バックアップを作成し、パスワードを再設定しました。権限と有効・無効状態は維持されています。");return 0;
            }
            if(args[0]=="init"){using var initialized=ManagementStore.Initialize(Required("--root"),Required("--admin"),Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_PASSWORD")??throw new ArgumentException("SEAMLESS_MANAGEMENT_PASSWORDが必要です。"));Console.WriteLine("管理領域を初期化しました: "+initialized.InstanceId);return 0;}
            if(args[0]=="recovery-guide"){
                var guideRoot=Optional("--root")??Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_ROOT");
                var guide=RecoveryGuideCommand.Create(RecoveryGuide.Parse(Required("--scenario")),guideRoot,Optional("--backup"),Optional("--error"));
                RecoveryGuideCommand.Write(Console.Out,guide);
                var folder=RecoveryGuideCommand.Folder(guide,guideRoot);
                if(args.Contains("--open-folder")){if(folder is null){Console.Error.WriteLine("開くフォルダーがありません。--root を指定してください。");}else{RecoveryGuideCommand.OpenFolder(folder);}}
                if(args.Contains("--open-console")){RecoveryGuideCommand.OpenConsole(folder??Directory.GetCurrentDirectory());}
                return 0;
            }
            if(args[0]=="install-relational-samples"){
                var sampleRoot=Required("--root");
                using var sampleLock=LockOffline(sampleRoot);
                CopyLocked(sampleRoot,Required("--backup"));
                using var sampleStore=new ManagementStore(sampleRoot,sampleLock,leaveOwnerOpen:true);
                using var sampleService=new ManagementService(sampleStore,null,startAuditWorker:false);
                var count=RelationalSampleDatabase.Install(sampleStore,sampleService,LocalOwnerIdentity.Capture().Account(),args.Contains("--update"));
                Console.WriteLine($"{RelationalSampleDatabase.Name} を確認しました。登録クエリ {count} 件。通常の削除は禁止です。");
                return 0;
            }
            if(args[0] is "backup" or "restore"){
                var source=Optional("--root");if(args[0]=="restore"){source=Required("--backup");}
                CopyOffline(source??throw new ArgumentException("--rootが必要です。"),Required("--destination"));Console.WriteLine("オフラインコピーが完了しました。");return 0;
            }
            if(args[0]!="serve"){throw new ArgumentException("未対応のコマンドです。");}
            var configPath=Optional("--config");if(configPath is null&&Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_ROOT") is null&&args.Contains("--workspace-config")){configPath=ManagementLaunchConfiguration.WorkspacePath();}
            ManagementLaunchConfiguration? config=null;if(configPath is not null){config=ManagementLaunchConfiguration.Read(configPath);}
            var root=Optional("--root")??config?.Root??Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_ROOT")??AppContext.BaseDirectory;
            var certificatePath=Optional("--certificate")??config?.Certificate??Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_CERTIFICATE")??throw new ArgumentException("サーバー証明書が未設定です。--certificate、SEAMLESS_MANAGEMENT_CERTIFICATE、または--configを指定してください。");
            var ownerText=Optional("--owner-pid");var ownerStart=Optional("--owner-start");
            bool OwnerAlive(){if(ownerText is null){return true;}try{using var owner=System.Diagnostics.Process.GetProcessById(int.Parse(ownerText,System.Globalization.CultureInfo.InvariantCulture));return !owner.HasExited&&owner.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)==ownerStart;}catch(ArgumentException){return false;}catch(InvalidOperationException){return false;}}
            if(!OwnerAlive()){return 0;}
            using var store=new ManagementStore(root);
            var bootstrap=new ManagementServerSettings{Address=config?.Address??"127.0.0.1",Port=config?.Port??14336,
                MaximumBufferedRequestBytes=config?.MaximumBufferedRequestBytes,MaximumPendingWriteBytes=config?.MaximumPendingWriteBytes,
                ResponseWriteTimeout=config?.ResponseWriteTimeout,ReadAuditEnabled=true};
            var running=ManagementService.SavedServerSettings(store)?.Settings??bootstrap;
            var overrides=new List<string>();
            if(Optional("--address") is{} addressText){running=running with{Address=addressText};overrides.Add(nameof(ManagementServerSettings.Address));}
            if(Optional("--port") is{} portText){running=running with{Port=int.Parse(portText,System.Globalization.CultureInfo.InvariantCulture)};overrides.Add(nameof(ManagementServerSettings.Port));}
            if(Optional("--manager-port") is{} managerPortText){running=running with{ManagerPort=int.Parse(managerPortText,System.Globalization.CultureInfo.InvariantCulture)};overrides.Add(nameof(ManagementServerSettings.ManagerPort));}
            if(Optional("--manager-external-origin") is{} publicOriginText){running=running with{ExternalManagerOrigin=publicOriginText};overrides.Add(nameof(ManagementServerSettings.ExternalManagerOrigin));}
            if(Optional("--manager-external-address") is{} externalAddressText){running=running with{ExternalManagerAddress=externalAddressText};overrides.Add(nameof(ManagementServerSettings.ExternalManagerAddress));}
            if(OptionalPositiveNumber("--maximum-buffered-request-bytes") is{} buffered){running=running with{MaximumBufferedRequestBytes=buffered};overrides.Add(nameof(ManagementServerSettings.MaximumBufferedRequestBytes));}
            if(OptionalPositiveNumber("--maximum-pending-write-bytes") is{} pending){running=running with{MaximumPendingWriteBytes=pending};overrides.Add(nameof(ManagementServerSettings.MaximumPendingWriteBytes));}
            if(OptionalPositiveNumber("--response-write-timeout-ms") is{} milliseconds){
                if(milliseconds>uint.MaxValue-1){throw new ArgumentException("--response-write-timeout-ms が設定範囲外です。");}
                running=running with{ResponseWriteTimeout=TimeSpan.FromMilliseconds(milliseconds)};overrides.Add(nameof(ManagementServerSettings.ResponseWriteTimeout));
            }
            var auditWindow=Optional("--read-audit-window-seconds");var auditInterval=Optional("--read-audit-save-seconds");var noAudit=args.Contains("--no-read-audit");
            if(noAudit&&(auditWindow is not null||auditInterval is not null)){throw new ArgumentException("--no-read-auditと集計期間・保存間隔は同時に指定できません。");}
            if(auditWindow is not null){running=running with{ReadAuditWindowSeconds=int.Parse(auditWindow,System.Globalization.CultureInfo.InvariantCulture)};overrides.Add(nameof(ManagementServerSettings.ReadAuditWindowSeconds));}
            if(auditInterval is not null){running=running with{ReadAuditSaveSeconds=double.Parse(auditInterval,System.Globalization.CultureInfo.InvariantCulture)};overrides.Add(nameof(ManagementServerSettings.ReadAuditSaveSeconds));}
            if(noAudit||auditWindow is not null||auditInterval is not null){running=running with{ReadAuditEnabled=!noAudit};overrides.Add(nameof(ManagementServerSettings.ReadAuditEnabled));}
            running=running.Validate();
            var environmentName=ManagementLaunchConfiguration.NormalizeEnvironmentName(Optional("--environment")??config?.EnvironmentName);
            await using var application=await ManagementApplicationHost.StartServerAsync(store,bootstrap,running,overrides.ToArray(),certificatePath,Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_CERT_PASSWORD"),configPath,environmentName);
            var manager=application.Manager;
            using var stop=new CancellationTokenSource();ConsoleCancelEventHandler cancel=(_,eventArgs)=>{eventArgs.Cancel=true;stop.Cancel();};Console.CancelKeyPress+=cancel;
            try{
                if(Optional("--ready-file") is{} ready){
                    using var process=System.Diagnostics.Process.GetCurrentProcess();
                    var info=new{store.InstanceId,Port=application.TcpPort,Pid=Environment.ProcessId,CreationUtc=process.StartTime.ToUniversalTime(),ManagerOrigin=manager.Origin.AbsoluteUri,ManagerPath=manager.Sessions.PathBase,PipeName=application.PipeName};
                    StartupFile.Publish(ready,JsonSerializer.Serialize(info,ManagementJson.Options),overwrite:true);
                }
                Console.WriteLine("Seamless Management TLS port="+application.TcpPort+" instance="+store.InstanceId);
                Console.WriteLine("ローカルManager: manager --root <管理領域> でブラウザーを開けます。");
                if(application.ExternalManager is not null){Console.WriteLine("外部Manager: "+application.ExternalManager.Origin.AbsoluteUri+"manager/");}
                if(args.Contains("--open-manager",StringComparer.Ordinal)){ManagerBrowserLauncher.Open(manager.Sessions.CreateLaunch());}
                while(!stop.IsCancellationRequested){if(!OwnerAlive()||Optional("--stop-file") is{} stopFile&&File.Exists(stopFile)){break;}try{await Task.Delay(250,stop.Token);}catch(OperationCanceledException){break;}}
            }finally{Console.CancelKeyPress-=cancel;}
            return 0;
        }catch(Exception error){Console.Error.WriteLine(error.Message);if(args.Length>0&&args[0]=="serve"){Console.Error.WriteLine(RecoveryGuideCommand.StartupHint(args,error.Message));}return 1;}
    }
    private static async Task<long> InitializeAuthorizationAsync(string root,string backup,string policyPath,string providerPath,string? accessToken){
        if(string.IsNullOrWhiteSpace(accessToken)){throw new ArgumentException("API用アクセストークンが必要です。");}
        var document=JsonSerializer.Deserialize<AuthorizationPolicyDocument>(await File.ReadAllTextAsync(policyPath),ManagementJson.Options)??throw new InvalidDataException("共通認可ポリシーがありません。");
        var policy=document.Restore();
        if(policy.Version!=1){throw new ArgumentException("初期認可ポリシーは版1で指定してください。");}
        var provider=JsonSerializer.Deserialize<OidcProviderSettings>(await File.ReadAllTextAsync(providerPath),ManagementJson.Options)??throw new InvalidDataException("OIDC認証元の設定がありません。");
        using var verifier=new OidcTokenVerifier(provider);
        var identity=await verifier.AuthenticateAsync(accessToken);
        if(!policy.Resolve(identity).Evaluate(policy.ServerId,SecurityPermission.ManageServer).Allowed){throw new AuthorizationException("PermissionDenied","初期ポリシーのサーバー管理権限が必要です。");}
        using var owner=LockOffline(root);
        CopyLocked(root,backup);
        using var store=new ManagementStore(root,owner,leaveOwnerOpen:true);
        using var authorization=StoredAuthorization.Initialize(store,policy,identity,provider);
        return authorization.Policy.Version;
    }
    public static void CopyOffline(string source,string destination){
        using var owner=LockOffline(source);CopyLocked(source,destination);
    }
    internal static FileStream LockOffline(string root){
        ManagementStore.RequireStorage(root);
        return ManagementStore.OpenExclusiveLock(root);
    }
    public static void ResetPassword(string root,string user,string backup,string password){
        ManagementStore.ValidateAccountName(user);if(password.Length<12){throw new ManagementException("Validation","パスワードは12文字以上にしてください。");}
        using var owner=LockOffline(root);CopyLocked(root,backup);
        using var store=new ManagementStore(root,owner);var key=ManagementStore.Normalize(user);
        var account=store.Read<UserAccount>("user",key)??throw new ManagementException("NotFound","利用者が存在しません。新しい利用者は作成しません。");
        var hash=new Microsoft.AspNetCore.Identity.PasswordHasher<UserAccount>().HashPassword(account,password);
        store.Write(()=>{store.Put("user",key,account with{PasswordHash=hash});store.AddHistory("offline-recovery","*","PasswordReset",account.Name,0);});
    }
    private static string ReadPassword(){
        if(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_PASSWORD") is{} password){return password;}
        if(Console.IsInputRedirected){throw new ArgumentException("非対話実行にはSEAMLESS_MANAGEMENT_PASSWORDが必要です。");}
        string Read(string prompt){Console.Write(prompt);var text=new System.Text.StringBuilder();while(true){var key=Console.ReadKey(intercept:true);if(key.Key==ConsoleKey.Enter){Console.WriteLine();return text.ToString();}if(key.Key==ConsoleKey.Backspace){if(text.Length>0){text.Length--;}continue;}if(key.Key==ConsoleKey.Escape){throw new OperationCanceledException("再設定を取り消しました。");}if(!char.IsControl(key.KeyChar)){text.Append(key.KeyChar);}}}
        var first=Read("新しいパスワード: ");if(first!=Read("確認: ")){throw new ArgumentException("パスワードが一致しません。");}return first;
    }
    internal static void CopyLocked(string source,string destination,CancellationToken cancellation=default){
        cancellation.ThrowIfCancellationRequested();
        source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        destination=Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        ManagementStore.RequireStorage(source);
        if(ManagementPlacement.Overlaps(source,destination)){throw new ArgumentException("コピー元と先は独立した領域にしてください。");}
        SourceWorkspace.CheckLinks(source);SourceWorkspace.CheckLinks(destination);
        if(!Directory.Exists(destination)){
            NativeRuntime.WriteBackupDirectory(destination,cancellation,Copy);
            return;
        }
        if(Directory.EnumerateFileSystemEntries(destination).Any()){throw new IOException("コピー先は空の専用領域にしてください。");}
        // 指定された空フォルダーとそのアクセス権を保つ。管理DBは最後に移し、途中のコピーを復元元にしない。
        NativeRuntime.StageBackup(destination,staging=>{
            Copy(staging);
            if(Directory.EnumerateFileSystemEntries(destination).Any(entry=>entry!=staging)){throw new IOException("コピー中にコピー先が変更されました。");}
            var system=Path.Combine(staging,"system");
            foreach(var entry in Directory.GetFileSystemEntries(staging)){
                if(Path.GetRelativePath(system,entry)=="."){continue;}
                var target=Path.Combine(destination,Path.GetFileName(entry));
                if(Directory.Exists(entry)){NativeRuntime.PublishBackupDirectory(entry,target,cancellation);}
                else{cancellation.ThrowIfCancellationRequested();File.Move(entry,target);}
            }
            NativeRuntime.PublishBackupDirectory(system,Path.Combine(destination,"system"),cancellation);
        });

        void Copy(string staging)=>CopyTree(source,destination,staging,cancellation);
    }

    private static void CopyTree(string source,string destination,string staging,CancellationToken cancellation){
        Directory.CreateDirectory(staging);
        var directories=new Queue<(string Path,string Relative)>();
        directories.Enqueue((source,""));
        var tableGenerations=new List<(string From,string To)>();
        while(directories.TryDequeue(out var directory)){
            cancellation.ThrowIfCancellationRequested();
            var folder=directory.Relative;
            var targetFolder=Path.Combine(staging,folder);
            var generation=ManagementPlacement.IsFlatGeneration(folder)||ManagementPlacement.IsNamedGeneration(folder,out _,out _);
            var parts=folder.Split(Path.DirectorySeparatorChar);
            var data=parts is ["generations",_,"data"] or ["generations",_,_,"data"];
            var store=parts is ["generations",_,"data","store-v2"] or ["generations",_,_,"data","store-v2"];
            foreach(var entry in Directory.EnumerateFileSystemEntries(directory.Path)){
                cancellation.ThrowIfCancellationRequested();
                var name=Path.GetFileName(entry.AsSpan());
                if(folder.Length==0&&(name is "management.lock"||ManagementStore.IsBuildWorkEntry(name.ToString()))){continue;}
                if(store&&name is global::Seamless.Execution.Store.PreparedPlacementFileName){continue;}
                var shortcut=OperatingSystem.IsWindows()&&name.EndsWith(".lnk",StringComparison.OrdinalIgnoreCase)&&
                    (folder=="generations"||folder.Length==0&&name.Equals("backups.lnk",StringComparison.OrdinalIgnoreCase));
                if(shortcut){name=Path.GetFileNameWithoutExtension(name);}
                var topPlacement=folder=="generations"||folder.Length==0&&name is "backups";
                var dataPlacement=generation&&name is "data"||data&&name is "store-v2" or "wal-v2";
                var actual=topPlacement||dataPlacement?ManagementPlacement.DirectoryPath(shortcut?Path.Join(directory.Path,name):entry,topPlacement):entry;
                var attributes=File.GetAttributes(actual);
                if((attributes&FileAttributes.ReparsePoint)!=0){throw new IOException("バックアップ対象に未対応のリンクがあります。"+entry);}
                var target=Path.Join(targetFolder,name);
                if((attributes&FileAttributes.Directory)!=0){
                    if(ManagementPlacement.Overlaps(actual,destination)||ManagementPlacement.Overlaps(actual,staging)){throw new IOException("コピー元と先は独立した領域にしてください。"+actual);}
                    Directory.CreateDirectory(target);
                    directories.Enqueue((actual,Path.Combine(folder,name.ToString())));
                }else{
                    File.Copy(actual,target,overwrite:false);
                    if(generation&&name is "manifest.json"){tableGenerations.Add((directory.Path,targetFolder));}
                }
            }
        }
        foreach(var (from,to) in tableGenerations){TableStorage.Bundle(from,to,cancellation);}
        cancellation.ThrowIfCancellationRequested();
    }
}
