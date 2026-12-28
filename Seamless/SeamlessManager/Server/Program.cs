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
            if(args.Length>0&&args[0]=="ide-management-bridge"){return await RunIdeBridgeAsync(args);}
            if(args.Length>0&&args[0]=="ide-server"){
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
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("初回設定: setup-local --root <新しい保存先> --admin <管理者> --config <起動設定ファイル> / 既存登録: configure-local --root <保存先> --certificate <pfx> --config <起動設定ファイル> / 起動: serve --config <起動設定ファイル> またはIDE用 serve --workspace-config。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("既存DBへ更新監査を導入: enable-update-audit --root <停止中の管理領域> --database <DB名> --backup <空の退避先> [--operation-id <GUID>] / 結果照会: get-operation --root <停止中の管理領域> --operation-id <GUID>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("空DBの公開版を復旧: rebuild-empty-database --root <停止中の管理領域> --database-id <定義ID> --version <公開版> --artifact <成果物SHA-256> --backup <空の退避先> --verification-copy <空の検証先> --verifier <旧依存DLLで動かす検証用実行ファイル>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("DBの移行を検査だけ: inspect-database-migration --root <停止中の管理領域> --database-id <定義ID> --version <公開版> --artifact <成果物SHA-256> --work <写しを置く、まだないフォルダー> [--verifier <旧依存DLLで動かす検証用実行ファイル>]。移行の理由、行数、必要な空き、扱えない型、計算列の違いを出します。管理領域は変えません。移せない理由があれば終了コードは 2 です。");}
            if(args.Length==0||args[0]=="--help"){
                Console.WriteLine(MigrationHelp);
            }else{
            }
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("全部の行と登録クエリを保持してDBを現ホスト向けに復旧: rebuild-database-host。引数は rebuild-empty-database と同じです。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("削除したDBをバックアップから復元: restore-deleted-database --root <停止中の管理領域> --operation-id <削除の操作ID>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("署名付きバックアップから同名 DB を復元: restore-database-backup --root <停止中の復元先の管理領域> --backup <バックアップのフォルダー> --trusted-key <作成元の確認ファイル>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("隔離 Windows VM で復元試験: rehearse-database-backup --machine <VM名> --scratch-root <VM内の作業領域> --backup <バックアップのフォルダー> --trusted-key <作成元の確認ファイル>。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("通常読み取りの集計: 形式5では既定で1分単位・5秒ごとに保存。--read-audit-window-seconds <秒数>と--read-audit-save-seconds <秒数>で変更、--no-read-auditで停止。旧形式の自動更新は行いません。");}
            if(args.Length==0||args[0]=="--help"){Console.WriteLine("環境名: serve --environment <運用・開発など>。起動設定ファイルの EnvironmentName でも指定できます。IDE の画面に出します。管理領域には保存しません。");}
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
            if(args[0] is "rebuild-empty-database" or "verify-empty-database" or "rebuild-database-host" or HostRebuildRows.ExportCommand or "inspect-database-migration"){
                var recoveryRoot=Required("--root");var id=Required("--database-id");var artifact=Required("--artifact");
                var version=OptionalPositiveNumber("--version")??throw new ArgumentException("--version が必要です。");
                Console.OutputEncoding=new System.Text.UTF8Encoding(false);
                if(args[0]==HostRebuildRows.ExportCommand&&Optional("--output") is null){
                    // 標準出力は行を渡すのに使うので、ほかの部品が書く文字は標準エラーへ回す
                    using var output=Console.OpenStandardOutput();
                    using var requests=Console.OpenStandardInput();
                    Console.SetOut(Console.Error);
                    EmptyDatabaseRebuild.Serve(recoveryRoot,id,version,artifact,requests,output);
                    return 0;
                }else if(args[0]==HostRebuildRows.ExportCommand){
                    Console.WriteLine(EmptyDatabaseRebuild.Verify(recoveryRoot,id,version,artifact,Required("--output")));
                    return 0;
                }else if(args[0]=="verify-empty-database"){
                    Console.WriteLine(EmptyDatabaseRebuild.Verify(recoveryRoot,id,version,artifact));
                    return 0;
                }else{
                }
                using var cancellation=new CancellationTokenSource();ConsoleCancelEventHandler commandCancel=(_,eventArgs)=>{eventArgs.Cancel=true;cancellation.Cancel();};Console.CancelKeyPress+=commandCancel;
                try{
                    if(args[0]=="inspect-database-migration"){
                        var report=MigrationInspection.Inspect(recoveryRoot,id,version,artifact,Required("--work"),Optional("--verifier"),cancellation.Token);
                        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(ManagementJson.Options){
                            WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                            Converters={new System.Text.Json.Serialization.JsonStringEnumConverter()}
                        }));
                        if(report.Blocks.Length==0){
                            return 0;
                        }else{
                            return 2;
                        }
                    }else{
                    }
                    var rebuilt=EmptyDatabaseRebuild.Run(recoveryRoot,id,version,artifact,Required("--backup"),Required("--verification-copy"),Required("--verifier"),cancellation.Token,preserveRows:args[0]=="rebuild-database-host");
                    Console.WriteLine(JsonSerializer.Serialize(rebuilt,ManagementJson.Options));return 0;
                }finally{Console.CancelKeyPress-=commandCancel;}
            }
            if(RunMigration(args[0],Required,Optional,args.Contains("--discard-new-changes")) is {} migrated){
                return migrated;
            }else{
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
            using var stop=new CancellationTokenSource();ConsoleCancelEventHandler cancel=(_,eventArgs)=>{eventArgs.Cancel=true;stop.Cancel();};Console.CancelKeyPress+=cancel;
            try{
                if(Optional("--ready-file") is{} ready){
                    using var process=System.Diagnostics.Process.GetCurrentProcess();
                    var info=new{store.InstanceId,Port=application.TcpPort,Pid=Environment.ProcessId,CreationUtc=process.StartTime.ToUniversalTime(),PipeName=application.PipeName};
                    StartupFile.Publish(ready,JsonSerializer.Serialize(info,ManagementJson.Options),overwrite:true);
                }
                Console.WriteLine("Seamless Management TLS port="+application.TcpPort+" instance="+store.InstanceId);
                Console.WriteLine("管理サーバーを起動しました。");
                if(args.Contains("--open-manager",StringComparer.Ordinal)){throw new ManagementException("Unsupported","ブラウザー版 Seamless Manager は廃止されました。Visual Studio または VS Code 拡張機能を使用してください。");}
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
        // 切り替えていない管理領域の写しは、印がないと普通の管理領域に見えてしまう
        if(MigrationRecord.CheckOpen(source) is not null){
            throw new ManagementException("ReadOnly","移行の後の確認中の管理領域は写せません。先に switch-database-migration で切り替えてください。");
        }else{
        }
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
                if(Directory.Exists(entry)){NativeRuntime.MoveDirectory(entry,target,cancellation);}
                else{cancellation.ThrowIfCancellationRequested();File.Move(entry,target);}
            }
            NativeRuntime.MoveDirectory(system,Path.Combine(destination,"system"),cancellation);
        });

        void Copy(string staging)=>CopyTree(source,destination,staging,cancellation);
    }

    private static void CopyTree(string source,string destination,string staging,CancellationToken cancellation){
        Directory.CreateDirectory(staging);
        var directories=new Queue<(string Path,string Relative,GenerationArea Area)>();
        directories.Enqueue((source,"",GenerationArea.Other));
        var tableGenerations=new List<(string From,string To)>();
        while(directories.TryDequeue(out var directory)){
            cancellation.ThrowIfCancellationRequested();
            var folder=directory.Relative;
            var targetFolder=Path.Combine(staging,folder);
            foreach(var entry in Directory.EnumerateFileSystemEntries(directory.Path)){
                cancellation.ThrowIfCancellationRequested();
                var name=Path.GetFileName(entry.AsSpan());
                if(folder.Length==0&&(name is "management.lock" or MigrationRecord.FileName||ManagementStore.IsBuildWorkEntry(name.ToString()))){continue;}
                if(ManagementPlacement.IsPreparedPlacement(directory.Area,name)){continue;}
                var shortcut=OperatingSystem.IsWindows()&&name.EndsWith(".lnk",StringComparison.OrdinalIgnoreCase)&&
                    (folder=="generations"||folder.Length==0&&name.Equals("backups.lnk",StringComparison.OrdinalIgnoreCase));
                if(shortcut){name=Path.GetFileNameWithoutExtension(name);}
                var topPlacement=folder=="generations"||folder.Length==0&&name is "backups";
                var area=ManagementPlacement.ChildArea(directory.Area,name);
                var actual=topPlacement||area!=GenerationArea.Other?ManagementPlacement.DirectoryPath(shortcut?Path.Join(directory.Path,name):entry,topPlacement):entry;
                var attributes=File.GetAttributes(actual);
                if((attributes&FileAttributes.ReparsePoint)!=0){throw new IOException("バックアップ対象に未対応のリンクがあります。"+entry);}
                var target=Path.Join(targetFolder,name);
                if((attributes&FileAttributes.Directory)!=0){
                    if(ManagementPlacement.Overlaps(actual,destination)||ManagementPlacement.Overlaps(actual,staging)){throw new IOException("コピー元と先は独立した領域にしてください。"+actual);}
                    Directory.CreateDirectory(target);
                    var relative=Path.Combine(folder,name.ToString());
                    if(ManagementPlacement.IsFlatGeneration(relative)||ManagementPlacement.IsNamedGeneration(relative,out _,out _)){
                        area=GenerationArea.Root;
                    }
                    directories.Enqueue((actual,relative,area));
                }else{
                    File.Copy(actual,target,overwrite:false);
                    if(directory.Area==GenerationArea.Root&&name is "manifest.json"){tableGenerations.Add((directory.Path,targetFolder));}
                }
            }
        }
        foreach(var (from,to) in tableGenerations){TableStorage.Bundle(from,to,cancellation);}
        cancellation.ThrowIfCancellationRequested();
    }
}
