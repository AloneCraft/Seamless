# Seamlessアプリケーションのテンプレート

## Windows ゲスト内での配布試験

新規 Windows 11 のスナップショットを作成してから、ゲスト内で `Verification/Verify-WindowsGuest.ps1` を実行します。同じフォルダーに `SeamlessDBClient.cs.txt`、`ShopSchema.cs.txt`、`offline.zip` を置きます。ZIP の直下には、テンプレートと本体および復元に必要な依存パッケージを含む `feed/` と、`Publish-Editors.ps1` の出力一式を含む `Editors/` が必要です。

既定では既存の .NET SDK 10.0.405 と VS Code を使います。新規ゲストで `-InstallPrerequisites` を指定すると、足りない場合に同梱の Microsoft 署名付き `sdk.exe` と `VSCodeSetup.exe` を実行します。ゲストの管理者確認が表示されることがあります。

試験はユーザーフォルダー直下の新しい `Acceptance-<GUID>` に展開し、独立した NuGet キャッシュと VS Code プロファイルを使います。Debug と Release のビルド、スキーマ変更後の別プロセス間での検索・追加・更新・削除、拡張の導入・同版上書き・削除・再導入と検出を確認します。結果は `acceptance.log` と終了コードで確認します。異なる版からの更新、F5 起動、Visual Studio の画面操作は別途検証します。

## 開発環境への導入

4プロジェクトの新規作成・導入手順は [SeamlessDB](SeamlessDB.md) を参照してください。Visual Studio 2026 向けには、導入スクリプトが Visual Studio SDK で `Work/SeamlessDB/feed/SeamlessDB.vsix` を作成し、現在のユーザーのテンプレート一覧に登録します。作成済みの VSIX は単独でインストールできます。生成したアプリの復元には、同じフィードの Seamless SDK パッケージを使用します。

`Seamless.Application/Seamless.Application.slnx`は、編集・ビルドできるテンプレートの正本です。リポジトリの`Seamless.slnx`の`Template`フォルダーからも、同じ5プロジェクトを開けます。

| プロジェクト | 役割 |
|---|---|
| Server | EXE。利用者の具体的なスキーマ型をコードから参照せず、collectible AssemblyLoadContextでServerSchemaの入口を読み込む。 |
| Schema | 利用者が書く公開スキーマ・契約。partialプロパティの実体・コンストラクター・MemoryPack処理を生成する。 |
| DatabaseDefinitions | DBコンテナーとDB定義。Schemaの行型・公開契約を参照する。 |
| ServerSchema | サーバー側の起動、Nativeクエリと業務処理。DatabaseDefinitionsとSchemaを参照する。 |
| ClientSchema | 公開メソッドの通信クライアントを生成する。ServerSchemaを参照しない。 |

ServerのProjectReferenceはモジュールのビルド・配置にも使いますが、ProgramはSchema/ServerSchemaの具体型を使用しません。Schemaのpartial型を別DLLから完成させる構成ではありません。

## 開発と生成

VS Codeでテンプレートまたは生成したアプリのフォルダーを開くと、`.vscode/tasks.json`の「ビルド (Debug)」「ビルド (Release)」でソリューションをビルドできます。既定のビルドタスクはDebugです。

VS Code で F5 (デバッグ実行) を使うには、C# の拡張機能 (テンプレートが勧める `ms-dotnettools.csdevkit` など) を別に入れてください。配布物には含まれません。Visual Studio では追加は要りません。

.NET 10 SDKを使用します。リポジトリ内では既存のSeamlessプロジェクトを参照します。リポジトリ外へ生成した場合は、`SeamlessRepositoryRoot`で開発リポジトリを指定するか、対応版のSeamlessパッケージを取得できるNuGetフィードと`SeamlessPackageVersion`を設定してください。未公開版が公開NuGetフィードに存在すると仮定しません。

```powershell
dotnet new install ./Template/Seamless.Application
dotnet new seamless -n MyApplication
dotnet build ./MyApplication/MyApplication.slnx -c Debug -p:SeamlessRepositoryRoot=G:/GitHub/Seamless
```

インストールされる表示名は「Seamlessプロジェクト」です。VS CodeではCLIで生成したslnxを開けます。Visual Studioの新規プロジェクト画面での表示・生成は、対応するテンプレートエンジン・登録環境で別に検証します。

`DatabaseDefinitions/ItemRules.cs` では、`Items.State` の既定値、CHECK、`Registrations` に記録する挿入後トリガーを定義します。ルールは DB 定義を所有する `DatabaseDefinitions` に書きます。

```csharp
using Seamless.Application.ServerSchema.TableRules;

database.Items.Insert(new(10),2);
database.Items.Insert(new Tables.Item(new(11),2,4));
```

最初の呼び出しは `State` を省略するので、ルールの `Default.State` が評価されます。完成済みの行を渡す場合はその値を使います。CHECK 違反では `TableCheckException` からテーブル名と制約名を取得できます。`InsertRange` で複数行を追加すると、各挿入後トリガーに実際に追加した行がまとめて渡ります。

### Managerで開く

Windowsの開発ビルドでは、Seamlessの開発リポジトリを参照しているとServerの出力先の `manager` に `SeamlessManager.exe` と `Manager.solution.json` が出力されます。ビルド済みの同版Managerを使う場合は、`SeamlessManagerDirectory` にその出力フォルダーを設定します。Visual StudioではServerの「Manager」起動プロファイル、VS Codeでは「Manager」起動構成を選びます。

Managerは元のソリューションから `DatabaseDefinitions` のC#を開きます。「ソリューションを開く」から既存の `.sln` と `.slnx` も参照できます。構成とフレームワークを選び、IDEで保存した変更を「再読み込み」で表示してから「DB下書きに取り込む」を押します。取り込みは `DatabaseContainer` を継承するDB宣言が1つのプロジェクトを対象にします。

DB画面で、選んだ定義プロジェクトとその参照先を検証します。「この変更を適用」で稼働DBを更新し、Managerで編集したソースをプロジェクトに書き戻します。検証後にIDEで保存すると、適用前に競合を表示します。DB更新後にファイルの書き戻しが保留された場合は、次回起動時に再試行します。

Serverを発行すると、`manager/solution` にソリューションを初回だけコピーします。発行先を移動した後も、`manager/SeamlessManager.exe` はこのコピーを開きます。再発行では既存の `manager/solution` と管理データを保持します。

## ビルド済みNativeパッケージ

ここでのNativeは、Seamless専用の型付きRPCを指すコード上の名称です。生成クライアントがメソッドID・引数・契約識別を送り、サーバーの生成アダプターが利用者のC#メソッドへ接続します。DLLはCLR上で動作する.NETのマネージDLLです。クエリパッケージは、このDLLと公開メソッド・依存DB・ハッシュ等の登録情報をまとめたフォルダーです。

Serverの通常ビルドは、`Directory.Build.targets`から生成モジュールのメタデータ出力を実行します。既定の出力先はServerの出力フォルダー内の`native`です。`native-build.json`を固定の入口とし、`generations/<ID>`へモジュール・DB定義DLLと`native-source.json`を保存します。ファイル参照は相対パスで記録するため、出力したフォルダーをまとめて移設できます。再出力では新しい世代を作り、書き出し完了後に固定の入口を置き換えます。

メタデータの出力だけを実行する場合は、ビルド済みServerへ出力先を渡します。

```powershell
dotnet ./Server/bin/Debug/net10.0/Seamless.Application.Server.dll --export-native F:/Seamless/ApplicationPackage
```

このモードは生成した型付き契約から定義を取り出します。通常モードではDBを起動し、受信した要求に応じて問い合わせ本体を実行します。起動時に既定の`native/native-build.json`を検査・ロードし、そのモジュールをNativeサーバーへ登録します。依存するSchemaやSeamlessランタイム等のDLLは、共通ソリューションのビルド出力と一緒に配置します。

読取時にはファイル参照の範囲と各DLL・メタデータのハッシュを検査し、ロード時に実行中DBのDLLと公開型・通信契約を照合します。既存の生成スキーマ識別があるDBにはその値を使い、それを持たないDBには定義DLL全体のSHA-256を使います。生成問い合わせは、読み取り専用の解析結果を接続するまで更新可能として登録します。

## プロパティ宣言とフィールド配置

Schemaの`Tables`名前空間に、表の行を部分プロパティで宣言します。`[Seamless.Database.Key]`を付けた列がキーになり、キーの型`Keys.<表>`、コンストラクター、MemoryPackの読み書き、通信用の配置はDBの生成器が補完します。`Key`属性はクライアントからも届く`Seamless.Collections`にあるので、サーバーとクライアントが同じ行の型を使えます。

```csharp
namespace Seamless.Application.Schema.Tables{
    public partial struct Item{
        public partial byte Kind{get;}
        [Seamless.Database.Key] public partial long Id{get;}
        public partial byte State{get;}
    }
}
```

行のコンストラクターは、先頭にキーの型を受け取り、残りはキー以外の列を宣言の順に受け取ります（`new Tables.Item(new(7),2,3)`）。生成器はキーを`_Key`に、キー以外の列を参照を含まない入れ物`S`と、参照・参照を含む値型の入れ物`C`に分けて持ちます。`S`は推定サイズの大きい列から並べ、同じサイズの列の順は安定させます。実際のABI、パディング、GC参照の配置はCLRが決めるため、最適性は測定対象です。

直列化と通信用の配置は、宣言した列の順に1列ずつ書きます。並べ替えた物理配置は通信・保存の形に影響しません。

## 基本試験

```powershell
./Template/Verify.ps1 -WorkRoot F:/Seamless/TemplateWork -LogRoot F:/Seamless/TemplateLogs
```

作業領域とログには未使用のFドライブ配下を指定し、共通最大8CPUで実行します。元テンプレートと、独立したテンプレートhiveへ登録して別名で生成したソリューションのDebug/Releaseをビルドし、各Serverを`--self-test`で実行します。

- 5プロジェクトの生成、名前・名前空間とProjectReferenceの対応。
- partialプロパティ・コンストラクター、生成した入れ物`S`・`C`のフィールド順とサイズ（64bit環境でbyte/long/byteが16バイト）。
- 値・参照・参照を含む値型・Nullable・nullの往復と、通信用の配置の事前検査。
- メモリDB、FLinqを適用する処理、生成クライアントからLoopback上のNative v1サーバーへの実接続。
- 通常ビルドのNativeパッケージ出力、実行中DBとの照合、パッケージからロードした生成モジュールによるRPC。
- 公開メソッドの事前生成クライアントによる集約・更新。
- 通信の明示取引、処理失敗・取引取消によるロールバックと、取引確定後の集約結果。
- 生成レコードの論理順に基づく受信前検査、参照を含むnullable値の往復。

初期データは自己試験でだけ追加します。通常起動では空のメモリDBを開き、Loopbackの動的ポートで既存の実験用Native v1を待ち受けます。永続DBの自動初期化・変換は行いません。

## 対応範囲

`ClientContract`からの公開メソッド生成は、引数一つと同期の戻り値を持つ、オーバーロードのない非genericメソッドに対応します。列・集合は行ストリームへ、単一値は一つの結果へ接続します。生成クライアントの入口は`IAsyncEnumerable<T>`と`Task<T>`であり、通常接続と明示取引を扱います。Graph形式で引数全体を正規化し、参照の共有と循環を保持します。非対応の契約は`DBGEN004`で拒否します。

## 生成RPCの自己試験

公開契約の `IApplicationQueries` は `Read`・`Aggregate`・`Insert`・`Fail` を宣言し、ServerSchemaの `ApplicationQueries` が処理を実装します。ClientSchemaの `ApplicationQueriesClient` から同じメソッドを呼びます。

`--self-test` は通常ビルドで出力したパッケージをロードし、集約・更新・単文の失敗・取引全体の取消・取引の確定を実接続で確認します。処理本体はサーバー実装DLLに置き、公開契約と生成クライアントのDLLを分離します。
