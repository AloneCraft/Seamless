# Seamless REL を IDE で編集する

## 署名付きバックアップからの復元

バックアップの作成元で、Visual Studio は「復旧確認用に保存」、VS Code は DB のメニューから「復旧用の確認ファイルを保存」を選びます。署名を検証するための公開鍵を、バックアップとは別の信頼できる場所に新しいファイルとして保存してください。元の管理領域を失う前に行ってください。既存ファイルは上書きしません。

Visual Studio のエクスプローラーでは「復元」、VS Code では対象ソリューションの「署名付きバックアップを復元」を選びます。バックアップのフォルダーと、別途保管した信頼できる復旧用確認ファイルを指定します。署名検証と読み込み確認が完了してから、対象 DB と保存日時を確認します。

- 確認用に保存すると、復元コピーが `.seamless/restore/review/<操作ID>/store` に移ります。稼働中の DB は変更しません。
- 後で決めるときは確認画面を閉じます。`.seamless/restore/ready` の候補は次回の復元画面で選べます。
- 切り替えるときは対象の管理 Server を停止し、同じ DB 名・定義 ID の復元版であることを確認します。切替後は Server を再起動します。保存時点以降に書き込んだ行は新しい世代に引き継がれません。登録クエリがある場合や未確定の操作がある場合は切り替えられません。

切替先は管理領域の `generations/<DB名>/v…` です。旧世代は履歴が参照する元の世代別フォルダーに保管します。`.seamless/restore/switched/<操作ID>/README.txt` に新旧の場所を記録します。各世代の `README-restore-<操作ID>.txt` は切替時点の記録です。現在の稼働版は管理画面で確認してください。

確認コピーの削除は使用終了後に操作 ID のフォルダー単位で行います。切替待ち、稼働世代、旧世代は手動で消さないでください。中断時は、復元処理の停止と元のバックアップの保全を確認してから `preparing` 内の該当する操作 ID の説明を確認してください。

`switching` は中断からの復旧にも使うので削除禁止です。切替が完了して `switched` に移った記録は、復元結果を確認し、調査に必要な記録を保存した後に、その操作 ID のフォルダー全体を削除できます。README に記載された新旧の世代は削除しないでください。

## 配布フォルダーからの導入

.NET 10 の ASP.NET Core ランタイムが必要です。配布物の `editor-kit.json` があるフォルダーを、利用中に移動や削除をしない場所に展開します。PowerShell で使用する IDE のスクリプトを選んで実行し、IDE を開き直します。

```powershell
./Install-VSCode.ps1
./Install-VisualStudio.ps1
```

両方の拡張がこのフォルダーの `LanguageServer/Server.dll` を専用プロセスとして起動します。配布フォルダーを移動したときは、新しい場所から導入し直します。削除は、それぞれのスクリプトに `-Uninstall` を付けます。Visual Studio は言語クライアントの VSIX と TextMate 文法を登録します。VS Code は PATH 上の `code` コマンドでローカル VSIX を登録します。検証時は `-ExtensionsRoot` と `-UserDataDir` に専用の場所を指定し、更新・削除でも同じ指定を使います。削除後に旧フォルダーが残ることがあるため、登録状態は `code --list-extensions --show-versions` で確認します。

## 開発ソリューションの編集

VS Code では Server と Client の親フォルダー、Visual Studio では同じ場所のソリューションを開きます。VS Code のワークスペースの信頼はソースを確認して判断してください。

- `Server/Database` の `.rel` を開きます。入力中の補完、診断、引数ヒント、定義移動、参照検索と名前変更を IDE の通常のコマンドから使います。
- 式を選んだらリファクタリングの候補を開きます。式の抽出、インライン化、引数の変更は、束縛や型などの条件が合う場合に提示します。
- C# の参照解析にはディスク上のファイルを使います。複数ファイルにまたがる編集の前に、編集中の C# を保存してください。変更後は各ファイルの差分を確認し、Server と Client を一緒にビルドします。
- Visual Studio で複数のファイルを変更すると、対象をエディターで開き、「REL の変更を確認」にファイルごとの変更前後の行を表示します。「すべて適用」を選ぶと対象が同時に保存される場合があります。各タブの内容を確かめてから適用してください。直後に `Ctrl+Z` を 1 回押すとまとめて元に戻せます。「キャンセル」を選んだ場合や、解析後に対象の内容が変わった場合は、変更を適用しません。
- VS Code のステータスバーで構成を選びます。コマンドパレットの `Seamless` からも選べます。構成と C# の最適化を両方選び終えると、ワークスペースの `seamless.buildConfiguration` と `seamless.compilerOptimization` が更新されます。生成されたビルドタスクと起動設定が同じ値を読みます。
- Visual Studio では「ソリューション構成」で `Debug-O0` 〜 `Release-O3`、「ソリューション プラットフォーム」で `C# Default (標準)`、`C# On (オン)`、`C# Off (オフ)` を選びます。標準では Debug がオフ、Release がオンです。どれを選んでも実行アーキテクチャは AnyCPU です。

## 起動中の Server で停止する

両 IDE の起動メニューで「実行中の Server にアタッチ」を選んで F5 を押します。既定では、同じソリューションの `.seamless/test` の Server を対象にします。別の稼働領域を指定する場合は、VS Code の `seamless.attachServerRoot`、Visual Studio の `Server/Properties/launchSettings.json` の `SeamlessAttach` プロファイルの `commandLineArgs` に管理領域のパスだけを指定します。相対パスは開発ソリューションの親フォルダーを起点にします。

Visual Studio では、起動対象がこの Server だけで「実行中の Server にアタッチ」を選んだときに、事前のコンパイルと DLL のコピーを省略します。手動ビルド、通常の F5、Client 単独や Server との同時起動にはこの設定を適用しません。VS Code のアタッチにも事前ビルドはありません。

PID、対象 DB、世代、成果物のハッシュを確認します。共有中の Server をブレークポイントで停止すると、他の利用者の処理も停止します。確認を取り消すと接続しません。確認中に別プロセスや別世代へ切り替わった場合も接続を中止します。アタッチで Server の起動や DLL の入れ替えは行いません。保存した変更をテスト用 Server に反映するには、停止後に通常の F5 で起動し直します。

## 配布物を作成する

Windows 上で .NET SDK、Visual Studio のエディターと MSBuild、Node.js と npm を使用します。発行済みの製品 Server 一式を入力し、新しい出力先を指定します。Server の発行元には実データや検証用のファイルを置かないでください。出力フォルダー全体を配布します。

Visual Studio の更新で、プロジェクトシステムが参照する `System.Collections.Immutable` と導入済み DLL の版が異なる場合があります。その場合だけ、ソースから拡張機能をビルドするときに該当版を NuGet.org から復元して照合します。配布済みキットを導入するときは復元不要です。

```powershell
./Publish-Editors.ps1 -PublishedDirectory $publishedServer -Destination $newEditorKit
```

リポジトリから直接試す場合は、導入スクリプトの `-ServerPath` に、ランタイム設定と依存 DLL のそろった `Server.dll` を指定します。省略するとリポジトリの Debug 出力を使います。VSIX の作成だけを試すには `-BuildOnly -ExtensionsRoot $testDirectory` を指定します。VS Code も `-ExtensionsRoot $testDirectory` で導入先を分けられます。

## 開発用 Server の管理

対象ソリューションを開き、VS Code ではワークスペースの信頼を確認してから DB アイコンを選択します。Visual Studio では「表示」→「その他のウィンドウ」→「SeamlessDB エクスプローラー」を開きます。DB の下にある `(default)` は名前が空の既定スキーマです。

表を開いてセルを編集し、変更を確定します。DB 単位でバックアップの作成・一覧表示と外部 DB への出力下見ができます。稼働中の開発用 Server での下見には、OS 所有者を確認したローカル接続を使います。下見は外部 DB へ接続せず、対象の表と除外事項を返します。
