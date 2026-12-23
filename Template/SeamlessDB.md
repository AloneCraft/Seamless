# SeamlessDB の新規作成

## 配布物から作成する

.NET 10 SDK を用意します。配布担当者は Visual Studio 18 と Visual Studio SDK が入った環境で次のコマンドを実行します。配布担当者の NuGet ソースや IDE への登録は行いません。

```powershell
./Template/Install-SeamlessDB.ps1 -BuildOnly -Feed ./bin/SeamlessDB-feed
```

生成した 2 個の `.nupkg` と `SeamlessDB.vsix` を配布します。受け取った側では、この 3 ファイルだけを保管するフォルダーで以下を実行します。以後も復元に使うのでフォルダーは残してください。依存パッケージの取得には nuget.org または必要なパッケージを収録したローカルフィードが必要です。

```powershell
dotnet nuget add source "$PWD" --name SeamlessDB-local
dotnet new install (Get-Item ./SeamlessDB.Templates.*.nupkg).FullName
dotnet new seamlessdb -n Shop -o Shop
dotnet build ./Shop/Shop.slnx
```

更新・再導入時は `dotnet new uninstall SeamlessDB.Templates` で既存のテンプレート登録を削除してから、新しいパッケージをインストールします。同じローカルパッケージを `--force` で重ねて登録すると、SDK 10.0.405 では生成に失敗することがあります。登録済みの NuGet ソースは再追加不要です。

既定では商品テーブルと操作例を生成します。外部 DB 取込用に空の構成を用意する場合は、新しいフォルダーに次のように生成します。

```powershell
dotnet new seamlessdb -n Blank -o Blank --empty
dotnet build ./Blank/Blank.slnx
```

どちらも Schema、Server、Client、Migration の 4 プロジェクトです。空の構成はテーブルと公開操作を含みません。Server は起動でき、Client は公開操作の定義を案内します。生成時に外部 DB への接続や取込は行いません。

### SQL Server の定義と行を取り込む

新しく生成した空のソリューションを開き、SeamlessDB の画面の「ホーム」か、「くわしい機能」の「データの出し入れ」から「SQL Server から取り込む」を開きます。取り込めないソリューションでは、接続を入力する前に理由が出ます。Visual Studio では登録済みの SQL Server 接続を選べます。VS Code では接続文字列とパスワードを別々に入力します。

元の DB を選択し、下見で表・ビュー・互換性の注意を確認してから、定義だけを取り込むか、行も取り込むかを選びます。Schema に Imported.cs が追加されると、空の定義 EmptyDatabase.cs がコンパイル対象から外れます。再ビルドして Server を起動してください。公開操作は Queries に記述します。既存の Imported.cs は上書きできません。

行も取り込む場合は、運用用の版がまだ無いソリューションが必要です。開発用の DB があるときは、確認してから消して取り込みます。行は運用用（版 1）に入り、同じ写しを開発用に置きます。定義だけの場合は、F5 で空の開発用 DB が作られます。データや接続情報をソース管理へ登録しないでください。

同名のソースが登録済みの場合は `dotnet nuget list source` で場所を確認します。Visual Studio の新規作成画面から使う場合は `SeamlessDB.vsix` も導入します。生成されるのは Schema、Server、Client、Migration の 4 プロジェクトです。SeamlessDB の画面と REL 編集の拡張機能は、別途 IDE 配布キットから導入します。

## リポジトリから開発環境に登録する

.NET 10 SDK を使います。リポジトリのルートから PowerShell で次を一度実行します。Windows 標準の PowerShell 5.1 でも PowerShell 7 でも動きます。

```powershell
./Template/Install-SeamlessDB.ps1
```

これ1つで、SDK とテンプレート、Visual Studio への登録、VS Code と Visual Studio の拡張がそろいます。Visual Studio は閉じてから実行してください。入れない IDE は `-SkipVisualStudio` か `-SkipVSCode` で外せます。入れるたびに新しい版を作るので、もう一度実行すれば新しい中身に替わります。拡張が使う Server は `Work/SeamlessDB/editors/<版>/` に置きます。使わなくなった古い版のフォルダーは削除できます。

このコマンドは、既定ではリポジトリ内の `Work/SeamlessDB/feed` をローカル NuGet ソースに登録します。生成したアプリは SDK を NuGet から復元します。フィードの場所を移す場合は NuGet のソース設定も更新します。

- Visual Studio の「新しいプロジェクトの作成」で **SeamlessDB** を検索して選び、名前を入力します。
- VS Code では左端の DB のアイコンから **新しく作る** を押すか、コマンドの **SeamlessDB: 新しいソリューションを作る** を実行します。「見本つき」か「空 (SQL Server から取り込む)」を選びます。
- ターミナルからは `dotnet new seamlessdb -n Shop` で同じ構成を作れます。ハイフンなどは C# の名前として使える形にそろえます。例として `Blue-Shop` のソリューション名とプロジェクト名の先頭は `Blue_Shop` になります。

`Shop.Schema/Schema.cs` に表と LINQ を書きます。`Queries` クラスに直接宣言する `public` インスタンスメソッドがクライアント API になります。非公開の補助メソッドや行のプロパティは通信の入口になりません。同期の通常メソッドに引数を必要な数だけ宣言でき、更新には `void` も使えます。ジェネリックメソッド、同名のオーバーロード、参照渡しはビルド時に診断します。

サーバーは生成したモジュールを登録し、受け取った要求をスキーマの関数へ渡します。FLinq はスキーマのビルドで関数本体を解析し、対応する LINQ を最適化します。クライアントは単一結果や更新を `await` で、行の列を `await foreach` で受け取ります。スキーマの変更後はソリューションをビルドし、サーバーとクライアントを同じビルドのスキーマで起動してください。

## 運用用に公開する

Release でビルドして内容を確認した後、SeamlessDB の「運用へ公開」で「運用へ公開する」か「変更を確認して公開」を選びます。今のソースから作るので、開発用の行は運用用へ移りません。型の変更や改名など、自動で移せない列は Migration プロジェクトに移行コードを書きます。版は `generations/<番号>/` に残り、前の版の内容へ戻せます。

## Shop を実行する

両方の IDE で `Shop.Server` を先に起動します。サーバーが待ち受けを表示したら `Shop.Client` を起動します。F5 や `dotnet run` で起動する Server は開発用で、行は `.seamless/test` に保存され、次の起動にも残ります。開発用の接続先は `127.0.0.1:51235`、公開した運用用は `127.0.0.1:51234` です。生成した Client の起動設定は開発用を指します。ターミナルでは別々のウィンドウで次を実行できます。

```powershell
dotnet run --project Shop.Server
dotnet run --project Shop.Client -- 51235
```

たとえばクライアントの `Program.cs` で、生成済みの `client` を使って次のように書けます。

```csharp
await client.AddItemAsync(7, 1500m);
await foreach (var item in client.FindByPriceAsync(1000m, 5000m))
{
    Console.WriteLine(item.Price);
}
await client.SetPriceAsync(7, 1800m);
await client.DeleteItemAsync(7);
```

テンプレートの受入試験は `Template/Verify-SeamlessDB.ps1` で実行します。配布用の2個のパッケージを置いたフォルダーを `-Feed`、未使用の検証先を `-OutputDirectory` に指定します。
