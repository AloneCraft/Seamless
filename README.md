# Seamless

ストレージ backed のコレクションと、コンパイル時 LINQ 書き換えを提供する .NET ライブラリ群。

利用者向けドキュメント: [Seamless ドキュメント](https://alonecraft.github.io/Seamless/)

## パッケージ

### ランタイム

| パッケージ | 依存 | 用途 |
|---|---|---|
| `Seamless.Collections` | MemoryPack | コレクション契約 (`ISet` / `IRecord`)、シリアライザ、Persisted リストのファイル入出力基盤 |
| `Seamless.Collections.Persisted` | ↑ + Seamless.Execution | ファイルに保存する `Set` / `HashDictionary` / `SequentialList` と `Seamless.Collections.RandomAccessList` の生成 |
| `Seamless.Collections.Partitioned` | ↑基盤 + Seamless.Execution | メモリの上限を超えた行をファイルへ移す `HashSet` / `Dictionary` / `Set` |
| `Seamless.Linq` | Collections.Persisted / .Partitioned | value-enumerable な LINQ ランタイム |
| `Seamless.Database` | Collections.Partitioned | 宣言的データベースコンテナ (`Table` / `View` / `TableFunction`) |
| `Seamless` | 上記すべて | まとめて入れるファサード |

`Seamless.Collections.Persisted` と `Seamless.Collections.Partitioned` は互いに依存しません。

### ソースジェネレータ

| パッケージ | 依存 | 用途 |
|---|---|---|
| `Seamless.FLinq` | `Seamless.Linq` | `System.Linq` / `Seamless.Linq` の呼び出しをコンパイル時に展開する |
| `Seamless.Database.Generator` | `Seamless.Database` | `DatabaseContainer` 派生の partial クラスにスキーマメタデータと取り込み配線を生成する |

どちらもランタイムパッケージを依存として引き連れるので、ジェネレータだけを入れれば動きます。

## GitHub Release から入れる

パッケージは nuget.org には公開していません。[Releases](https://github.com/AloneCraft/Seamless/releases) のアセット(`*.nupkg`、サンプルのソース ZIP、`SHA256SUMS.txt`)を取得して使います。

```
dotnet nuget add source <nupkg を置いたフォルダ> --name seamless-local
dotnet add package Seamless --version X.Y.Z
dotnet tool install --global Seamless.Database.Tool --version X.Y.Z --add-source <nupkg を置いたフォルダ>
```

リリースは `v*` タグの push で作られます(`.github/workflows/release.yml`)。バージョンはタグから決まり、ソース内の `Version` は書き換えません。

```
git tag vX.Y.Z
git push origin vX.Y.Z
```

手動実行(Actions の Release → Run workflow)は、タグを作らない draft の Release を作ります。`vX.Y.Z-preview.1` のように `-` 付きのタグは pre-release になります。手元でも `.github/scripts/verify-release.ps1` で成果物を検証できます。

## 使い方

一通りの機能を自動で動かして見せるサンプルアプリ(MAUI)が [Samples/Sample.NetShop](Samples/Sample.NetShop/README.md) にあります。

### 共通ストアから作る（推奨）

保存場所・寿命・メモリとディスクの上限は `Seamless.Execution.Store` が持ち、コレクションは各ライブラリの拡張メソッドでストアから作ります。保存フォルダはストアが管理します。索引の大きさと、メモリに置く行の量は、件数とストアの上限から自動で決まります。

```csharp
using Seamless.Collections.Partitioned;   // CreatePartitioned / CreatePartitionedHashSet
using Seamless.Collections.Persisted;   // CreatePersistedSet / CreatePersistedRandomAccessList / CreatePersistedDictionary

// 一時: Store.CreateTemporary()   破棄でフォルダごと削除。メモリ上限を超えた分はディスクへ退避
// 永続: Store.Open(path)          Save() した時点だけが確定し、開き直すとその時点へ戻る
// メモリ: Store.CreateMemory()     ディスクを使わない。上限を超えると ResourceLimitException
using var store = Seamless.Execution.Store.Open(@"C:\data\app", new() { MemoryBytes = 1L << 30, DiskBytes = 64L << 30 });

using var orders = store.CreatePartitionedHashSet<long>("orders", expectedCount: 10_000_000); // データ本体
using (var set = orders.Create()) {        // 操作用オブジェクト（同時に1つ）
    set.Add(1);
}
var ids = store.CreatePersistedSet<long>("ids");   // Persisted は内部の作業用。件数は呼び出し側が管理する
ids.Add(2);

store.Save();                               // Partitioned と Persisted をまとめて確定
```

- `Create()` で作る操作用オブジェクトは、データ本体に同時に1つだけ作れます（2つ目は `InvalidOperationException`）。`Count` は O(1) です。
- 複数のスレッドから使うときは、型引数に錠の種類を渡します。`TableLock` は表に1つの錠、`RangeLock` はキーの範囲ごとの錠です。例: `store.CreatePartitionedHashSet<long, TableLock>("shared")`。
- 行はメモリに置き、ストアのメモリの上限に達したら、使っていない行から一時ファイルへ移します。メモリストアでは、上限で `ResourceLimitException` になります。
- 索引は件数に合わせて自動で広がります。1人で使う表は、`index` 引数で索引をメモリマップした一時ファイルに置けます。
- 永続ストアの表には名前が要ります。`store.Save()` で保存し、同じ名前と型で作り直すと、最後に保存した内容から始まります。残る保存は最新の1つです。
- 等価判定はシリアライズ後のバイト列の一致です。書く値と探す値は、シリアライズの前に1つの形にそろえます（[値をそろえて保存する](Document/guides/永続化ストレージの選び方.md#値をそろえて保存する)）。
- Persisted はメモリストアでも作れます。既定(`PersistedMemoryBacking.InMemory`)はメモリ上の仮想ファイルで、ストアのメモリ予算で確認します。`memoryBacking: PersistedMemoryBacking.TemporaryFolder` を指定すると一時フォルダのファイルに置き、ディスク予算で確認します(メモリに載らない大きさ向け)。どちらもメモリストアは保存できません。

### 詳細設定と観測

`CreatePartitioned`・`CreatePartitionedHashSet`・`CreatePartitionedSet` は、見込み件数 `expectedCount`、まとめて引くときの先読み `prefetch`、索引の置き場所 `index` を受け取ります。メモリとファイルの使用量は、ストアの `Budget` で確かめます。

```csharp
using Seamless.Collections.Partitioned;
using Seamless.Collections.Persisted;

using var store = Seamless.Execution.Store.CreateTemporary(new() { MemoryBytes = 64L << 20, DiskBytes = 1L << 30 });
using var data = store.CreatePartitionedHashSet<long>("measured", expectedCount: 1000);
using (var set = data.Create()) {
    for (long i = 0; i < 1000; i++) { set.Add(i); }
}
Console.WriteLine($"memory={store.Budget.MemoryBytes}, files={store.Budget.TemporaryStorageBytes}");

// Persisted の Unbuffered は Windows の直接 I/O。Buffered / Unbuffered 間で Save/Load の契約と保存形式は同じ。
var list = store.CreatePersistedRandomAccessList<long>("cold", tuning: new StorageTuning(
    FileAccess.ReadWrite, StorageAccessPattern.Sequential, StorageBufferingMode.Unbuffered));
list.Add(42);
```

- Persisted の `Set`・`List`・`Dictionary` は末尾の `tuning` 引数で設定できます。Buffered はメモリマップ、Unbuffered は Windows の `FILE_FLAG_NO_BUFFERING` と整列バッファによる直接 I/O を使います。データ・位置索引・ハッシュ索引・AppendOnly は両 I/O 方式で同じ保存形式を使い、方式を変えて開き直せます。非WindowsのPersisted Unbufferedは `PlatformNotSupportedException` で拒否します。

### クエリ内部の作業コレクション

`CreatePersistedSortedSet` / `CreatePersistedSortedDictionary` / `CreatePersistedSortedList` は一括追加後に `CompleteAdding()` で確定します。確定前のキー検索は例外となり、確定後は比較順の列挙と二分探索を使います。`SortedList` は JOIN 等に必要な重複行を保持します。

`CreatePersistedHashSet` は追加中にも検索でき、クエリの等価規則を指定できます。両方式とも共通 Store が寿命・予算・保存世代を所有します。既存 API のバイト等価性は維持します。ファイル上のハッシュ索引 `.hindex` は新形式を使い、旧形式の索引は読み込まず明確に拒否します。この拒否を理由とする自動移行や削除は行いません。API 対応、状態、比較器、保存互換性と利用例は [クエリ一時作業コレクション](Document/クエリ一時作業コレクション.md) を参照してください。

### ファイル backed のコレクション（旧 API）

```csharp
using Seamless.Collections.Persisted;

using var set = Store.CreateSet<string>(@"C:\data\keys.dat");
set.Add("alpha");
Console.WriteLine(set.Contains("alpha"));   // True

using var dict = Store.CreateTempDictionary<int, string>();
dict.Add(7, "seven");
```

`Dispose` が必要な点と、`Set<T>` の `Add` が `void` を返す点が BCL と異なります。

参照を含む型を格納する場合は `[MemoryPackable]` を付けてください。その際は `MemoryPack` を**自分で参照に加える**必要があります。推移依存では MemoryPack のランタイムしか来ず、`[MemoryPackable]` を処理するソースジェネレータは含まれないためです。

```xml
<PackageReference Include="MemoryPack" Version="1.22.0" />
```

## 対象フレームワーク

`net10.0`

## ライセンス

[MIT](LICENSE)

## 現在の実行・検証基盤

- [`Seamless.Execution`](Seamless/Execution/) は実行スコープ、256 MiB／16 GiBの既定共有予算、決定的Codec、一時資源所有を提供します。
- [`Seamless.Linq`](Seamless/Linq/) の `scope.Query(source)` は、外部ソート、退避可能なGroupBy／Join／集合演算を提供します。比較器を省くと、値をそろえた形（`1.0m` と `1.00m` は同じ）のバイトが一致するかで比べ、結果のキーは最初に出た元の値を返します。
- DynamicはFLinqの検証・固定参照コードとの比較、Scalableは大規模コレクションとLINQ・容量探索を受け持ち、共有SQLite履歴へ記録します。
- 操作方法と比較条件は [測定履歴・比較・プロファイル](Document/測定履歴と比較検証.md)、利用者向けAPIは [初期設定と拡張](Document/ストア初期設定と拡張.md)、実行・等値性・DB契約は [Execution、LINQ、Databaseの現在仕様](Document/実行基盤とデータベース仕様.md) を参照してください。

## 開発の準備

クローンしたら 1 回だけ次を実行してください。プロジェクトを追加・移動・削除したコミットで、VS / VS Code のソリューションと起動構成が自動で直り、コミットの件名が日本語かどうかも確かめます。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/dev-env/Install-GitHooks.ps1
```

## 連絡先

質問・不具合報告は [Issues](https://github.com/AloneCraft/Seamless/issues) へお願いします。メールの場合は alone.craft.developer@gmail.com まで。
