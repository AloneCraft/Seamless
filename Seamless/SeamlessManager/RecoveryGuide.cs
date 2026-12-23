using System.Text;

namespace Seamless.Management;

/// <summary>復元の手順を示す場面(2026-11-16 に利用者が決めた4つ)。</summary>
public enum RecoveryScenario{PasswordLost,ServerWontStart,InterruptedMigration,RestoreFromBackup}

/// <summary>中断した明示の移行。管理領域の中の印のファイルで見分け、対応する取り消しのコマンドで戻す。</summary>
public sealed record InterruptedUpgrade(string Marker,string Name,string RollbackCommand,string RetryCommand);

/// <summary>管理RPCの recoveryGuide の要求。</summary>
public sealed record RecoveryGuideRequest(RecoveryScenario Scenario);

/// <summary>手順の1つ。Command は CLI で打つコマンド、Folder は開くとよいフォルダー。</summary>
public sealed record RecoveryStep(string Text,string? Command=null,string? Folder=null);

/// <summary>手順と、チャットAI に貼る問い合わせ文・エージェントに渡す自動復元の指示文。</summary>
public sealed record RecoveryGuideDocument(RecoveryScenario Scenario,string Title,RecoveryStep[] Steps,string ChatPrompt,string AgentPrompt){
    public RecoveryBackupLocation[] Backups{get;init;}=[];
}
public sealed record RecoveryBackupLocation(string Database,DateTimeOffset StartedAt,string Path);

/// <summary>
/// 手順とプロンプトを作るときの材料。資格情報(パスワード・トークン)は持たない(2026-11-16 の利用者の決定：場所と版とエラー文まで)。
/// Tool は CLI の実行ファイルの名前、Root は管理領域、Backup はバックアップの場所、Error は起動の失敗などのエラー文。
/// </summary>
public sealed record RecoveryContext(string Tool,string? Root,string? Backup,string Version,string? Error,InterruptedUpgrade[] Interrupted){
    public string Product{get;init;}="Seamless Management Server";
    /// <summary>復旧に使ってよい操作。エージェントへの指示に入れる。</summary>
    public string AllowedOperation{get;init;}="製品の CLI のコマンドだけを使う。";
}

/// <summary>
/// 復元の手順の表示(Manager の画面と CLI の両方で同じものを示す、2026-11-12 の利用者の指示)。
/// 設計：Document/refactoring-designs/20261115-Managerの設計と実装の照合.md の段階8。
/// </summary>
public static class RecoveryGuide{
    public static RecoveryScenario Parse(string value)=>value.Trim().ToLowerInvariant() switch{
        "password"=>RecoveryScenario.PasswordLost,
        "startup"=>RecoveryScenario.ServerWontStart,
        "migration"=>RecoveryScenario.InterruptedMigration,
        "restore"=>RecoveryScenario.RestoreFromBackup,
        _=>throw new ArgumentException("場面は password・startup・migration・restore のどれかにしてください。")};

    public static RecoveryGuideDocument Create(RecoveryScenario scenario,RecoveryContext context){
        ArgumentNullException.ThrowIfNull(context);
        var root=Quote(context.Root,"<管理領域>");var backup=Quote(context.Backup,"<バックアップ>");var tool=context.Tool;
        var stop=new RecoveryStep("Seamless Management Server を止めます(管理領域は動いているサーバーが占有しているため、止めないとコマンドが失敗します)。");
        var (title,steps)=scenario switch{
            RecoveryScenario.PasswordLost=>("パスワードを忘れた",new[]{
                stop,
                new RecoveryStep("念のための写しを置く、空の新しいフォルダーを決めます(コマンドがここへ管理領域を写してから書き換えます)。"),
                new RecoveryStep("利用者名を指定してパスワードを再設定します。新しいパスワードを2回たずねられます(12文字以上)。権限と有効・無効の状態は変わりません。",
                    tool+" reset-password --root "+root+" --user <利用者名> --backup \"<空の新しいフォルダー>\"",context.Root),
                new RecoveryStep("サーバーを起動し直し、新しいパスワードでログインします。")}),
            RecoveryScenario.ServerWontStart=>("サーバーが起動できない",new[]{
                new RecoveryStep("エラー文を確かめます。「排他取得できません」なら、同じ管理領域を使う別のサーバーか、開発用サーバーの配置処理が動いています。それが終わるか止めてから起動し直します。"),
                new RecoveryStep("「管理ヘッダーがありません」「バックアップから復旧してください」など、管理領域が壊れているときは「バックアップから戻す」の手順へ進みます。",tool+" recovery-guide --scenario restore --root "+root+" --backup "+backup),
                new RecoveryStep("管理領域のフォルダーを開いて、system フォルダーがあるか確かめます。",null,context.Root)}),
            RecoveryScenario.InterruptedMigration=>("移行が途中で止まった",Migration(context,stop,tool,root)),
            RecoveryScenario.RestoreFromBackup=>("バックアップから戻す",new[]{
                stop,
                new RecoveryStep("今の管理領域を、念のため空の新しいフォルダーへ写します(壊れていて写せないときは飛ばします)。",tool+" backup --root "+root+" --destination \"<空の新しいフォルダー>\"",context.Root),
                new RecoveryStep("バックアップを、空の新しいフォルダーへ写して新しい管理領域にします(バックアップそのものは書き換えません)。",tool+" restore --backup "+backup+" --destination \"<新しい管理領域>\"",context.Backup),
                new RecoveryStep("起動の設定(--root、または起動設定ファイルの Root)を新しい管理領域へ向けて、サーバーを起動します。"),
                new RecoveryStep("Manager にログインして、DB と利用者が戻っていることを確かめます。バックアップを取った後の変更は戻りません。")}),
            _=>throw new ArgumentOutOfRangeException(nameof(scenario))};
        return new(scenario,title,steps,ChatPrompt(title,steps,context),AgentPrompt(title,steps,context));
    }

    /// <summary>開発ソリューションの Server の手順。利用者名とパスワードを使わず、公開と復元を IDE から行う。</summary>
    internal static RecoveryGuideDocument CreateApplication(RecoveryScenario scenario,RecoveryContext context,bool development){
        context=context with{Product="SeamlessDB のソリューションの Server",AllowedOperation="IDE の SeamlessDB の画面にある操作だけを使う。"};
        var target=development?"開発用":"運用用";
        var (title,steps)=scenario switch{
            RecoveryScenario.PasswordLost=>("管理画面を開けない",new[]{
                new RecoveryStep("利用者名とパスワードは使いません。管理の接続は、DB を作った Windows・Linux・macOS の利用者だけが使えます。"),
                new RecoveryStep("DB を作った利用者で IDE と Server を起動しているか確かめます。管理者として起動した Server へは、普通に起動した IDE からつながらないことがあります。")}),
            RecoveryScenario.ServerWontStart=>("Server が起動できない",new[]{
                development?new RecoveryStep("IDE で F5 を押し、出力に出た理由を確かめます。"):new RecoveryStep("Server をコンソールから起動し、出た理由を確かめます。","\""+context.Tool+"\""),
                new RecoveryStep("「排他取得できません」なら、同じ DB を使う別の Server が動いています。それを止めてから起動します。"),
                new RecoveryStep("DB を保存しているフォルダーがあるか確かめます。",null,context.Root),
                development?new RecoveryStep("直せないときは「公開と版」で、運用用から開発用を作り直します。")
                    :new RecoveryStep("壊れているときは「バックアップから復元」へ進みます。保管中の版へ戻すこともできますが、その版より後に書いた行は失われます。")}),
            RecoveryScenario.InterruptedMigration=>("公開が途中で止まった",new[]{
                new RecoveryStep("新しい版は、すべての検査に通った後で確定します。途中で止まったときは、今までの版がそのまま残っています。"),
                new RecoveryStep("「公開と版」で現行の版を確かめます。止まっていれば「起動」を押します。"),
                new RecoveryStep("もう一度「変更を確認して公開」を行います。作りかけの版は、そのときに片付けます。")}),
            RecoveryScenario.RestoreFromBackup=>("バックアップから戻す",new[]{
                new RecoveryStep(target+"の Server を止めます。"),
                new RecoveryStep("「バックアップから復元」で、バックアップのフォルダーと、別に保管した復旧用の確認ファイルを選びます。署名と全データを確かめてから、切り替えの準備をします。"),
                new RecoveryStep("対象が"+target+"であることを確かめて「切り替える」を押します。今の行は前の世代として残ります。"),
                new RecoveryStep("Server を起動し、行数と内容を確かめます。バックアップの後に書いた行は戻りません。")}),
            _=>throw new ArgumentOutOfRangeException(nameof(scenario))};
        return new(scenario,title,steps,ChatPrompt(title,steps,context),AgentPrompt(title,steps,context));
    }

    private static RecoveryStep[] Migration(RecoveryContext context,RecoveryStep stop,string tool,string root){
        var steps=new List<RecoveryStep>{stop};
        if(context.Interrupted.Length==0){
            steps.Add(new("DBへの更新監査の導入が止まったときは、出力された操作IDで状態を確かめます。",
                tool+" get-operation --root "+root+" --operation-id <操作ID>",context.Root));
        }
        foreach(var upgrade in context.Interrupted){
            steps.Add(new("「"+upgrade.Name+"」が途中で止まっています。取り消して、移行の前の状態へ戻します。",tool+" "+upgrade.RollbackCommand+" --root "+root,context.Root));
            steps.Add(new("もう一度移行します。退避先には空の新しいフォルダーを指定します。",tool+" "+upgrade.RetryCommand+" --root "+root+" --backup \"<空の新しいフォルダー>\""));
        }
        steps.Add(new("サーバーを起動し直します。取り消しも失敗するときは「バックアップから戻す」の手順へ進みます。"));
        return steps.ToArray();
    }

    private static string Quote(string? path,string placeholder)=>"\""+(string.IsNullOrWhiteSpace(path)?placeholder:path)+"\"";

    private static void Facts(StringBuilder text,RecoveryContext context){
        text.AppendLine("- 製品："+context.Product+" "+context.Version);
        text.AppendLine("- 管理領域："+(context.Root??"(未指定)"));
        text.AppendLine("- バックアップ："+(context.Backup??"(未指定)"));
        if(!string.IsNullOrWhiteSpace(context.Error)){text.AppendLine("- エラー文："+context.Error.Trim());}
        foreach(var upgrade in context.Interrupted){text.AppendLine("- 中断している移行："+upgrade.Name+"(印 "+upgrade.Marker+")");}
    }
    private static void Steps(StringBuilder text,RecoveryStep[] steps){
        for(var index=0;index<steps.Length;index++){
            text.Append(index+1).Append(". ").AppendLine(steps[index].Text);
            if(steps[index].Command is{} command){text.AppendLine("   コマンド: "+command);}
        }
    }
    private static string ChatPrompt(string title,RecoveryStep[] steps,RecoveryContext context){
        var text=new StringBuilder();
        text.AppendLine(context.Product+" の管理領域で「"+title+"」が起きました。状況は次のとおりです。");
        Facts(text,context);
        text.AppendLine("製品が示した手順は次のとおりです。");
        Steps(text,steps);
        text.AppendLine("この手順で安全に進めてよいか、注意点と、手順どおりにいかないときに確かめることを教えてください。パスワードなどの資格情報はこの文に含めていません。");
        return text.ToString();
    }
    private static string AgentPrompt(string title,RecoveryStep[] steps,RecoveryContext context){
        var text=new StringBuilder();
        text.AppendLine("あなたは "+context.Product+" の復元を手伝うエージェントです。「"+title+"」から復旧してください。状況は次のとおりです。");
        Facts(text,context);
        text.AppendLine("守ること:");
        text.AppendLine("- 始める前に、サーバーが止まっていることを確かめる。");
        text.AppendLine("- 管理領域・バックアップの中のファイルを直接書き換えたり消したりしない。"+context.AllowedOperation);
        text.AppendLine("- 退避先・写し先には、空の新しいフォルダーを使う。既存のフォルダーを上書きしない。");
        text.AppendLine("- パスワードの入力が要るときは、利用者に入力を頼む。資格情報を記録・表示しない。");
        text.AppendLine("- 各コマンドの出力を確かめ、失敗したらそこで止めて、出力をそのまま利用者に報告する。");
        text.AppendLine("手順:");
        Steps(text,steps);
        return text.ToString();
    }
}
