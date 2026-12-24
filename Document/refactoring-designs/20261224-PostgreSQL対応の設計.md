# PostgreSQL を足す実装の設計（下書き）

2026-12-24。まだ実装していない。「案」は未決で、試して合わなければ変える。決まりの設計書は
`G:\GitHub\Seamless\Document\refactoring-designs\20261224-素直なCSharpへの変換.md`。
この文書はその「進め方」5 と 6 を、担当者に分けられる大きさまで割ったもの。

- **事実**: 2026-12-24 の作業ツリーのソースを読んで確かめたこと。行番号はその時点のもの。別の担当が編集中なのでずれる。
- **下調べ**: 5つの下調べの報告にあり、私は実行して確かめていないこと。
- **案**: 私の設計判断。試していない。
- この設計のための組み立て、試験、SQL の実行、DB への接続は行っていない。

`…\` は `G:\GitHub\Seamless\Seamless\` を表す。

---

## 1. 結論

1. 作業は3段に分ける。**段A** は今の動きを変えずに差し込み口を作る。**段B** は PostgreSQL の新しいファイルだけを書く。**段C** で登録し、画面に出す。
2. 段A が終わるまで段B の組み立ては通らない。ただし段B は、4章の型の署名が決まれば書き始められる。
3. **段A は今すぐ始められない。** 触るファイルの多くが、いま別の担当の未コミットの変更を持つ。先にその変更を1つのコミットにまとめる必要がある。
4. PostgreSQL は、取り込みと書き出しの両方が合格するまで登録の配列に入れない。途中の状態は画面に出ない。
5. 始める前に要る許可が2つある。部品 pgsqlparser の取得と、試験用 PostgreSQL の用意（8章）。

---

## 2. 下調べの食い違いと解決

| # | 食い違い | コードで確かめた事実 | 解決（案） |
|---|---|---|---|
| 1 | 製品1つを表す型の名前が3通り（ExternalDatabaseProduct、ExternalVendor、小さな一覧） | 画面の契約 `…\SeamlessManager\ExternalTransferContracts.cs` は Client に入り、Database からは見えない。`…\Database\Server\Server.csproj:28` は `…\SeamlessManager\Server\**` を Server に入れ、Database の内部の型は Server に公開済み（`…\Database\Database.csproj:15`） | 登録は Server 側の **`ExternalVendor`** 1つだけ。目録の読み取り、行の読み取り、方言、書き出しは Database 側に置き、`ExternalVendor` が束ねる |
| 2 | 製品の列挙が2つ | `SqlVendor{SqlServer,MySql}`（`…\Database\Rdbms\NativeDatabaseDefinition.cs:225`）と `SqlDialect{SqlServer,MySql,PostgreSql}`（`…\Database\Query\SqlSyntax.cs:3`） | `SqlVendor` に PostgreSql を足す。書く側は SqlVendor、読む側は SqlDialect。`SqlVendor` は多くの試験が使い、その一部は編集中なので、1つにまとめるのは後の片付けにする |
| 3 | 照合順序の扱い（名前を足す／列に付けない） | 下の 2-1 | 列には必ず名前を付ける。後ろの空白も区別する **`Ordinal`** を SqlCollation に1つ足す |
| 4 | timestamptz は取り込めるが、書き出しは datetimeoffset を断る | 書き出しは DB の C# の型から目録を作り直す（`…\Database\Transfer\SeamlessCatalogReader.cs:517-572`）。元の製品 `SqlOrigin` を入れるのは SqlServerCatalogReader.cs:137 だけで、SeamlessCatalogReader は入れない。つまり今は元の型が分からない | 戻せない型にだけ列の属性 `[SourceType("timestamptz")]` を付ける。属性がある列は元の型へ戻す。無い datetimeoffset は断る |
| 5 | 同じ意味の並びを各製品へ書けばよい、という前提 | `…\Database\Compilation\NativeDatabaseCompiler.PlainExpressions.cs` は、SQL Server が自分で切り捨てる桁と同じなら C# の `Math.Round` を消して `Divide` だけにする | 意味の並びは **SQL Server の型規則で定義されたもの**と明記する。PostgreSQL の書き手は式の型を求め直し、切り捨てを足す。だから `NativeExpressionTypes` は必須 |
| 6 | 小数の割り算の書き方が2通り | 下調べ pg-semantics の計算 | `a の全桁 + b の小数桁 + 結果の桁 ≦ 16` なら `trunc(a/b,桁)`。それ以外は `div(a*10^桁,b)*10^-桁` |
| 7 | TRY/CATCH の扱い（2形だけ／文ごとに分ける） | PostgreSQL の EXCEPTION は、その区間の書き込みを全部取り消す（下調べ） | 最初は2形だけ。(a) 書き込みが最大1文で、それが TRY の最後。(b) TRY の中で始めた取引を、CATCH の最初で全部取り消す。文ごとに分ける形は後で足す |
| 8 | 手続きの訳の差し込み口 | `…\Database\Rdbms\CSharpDatabaseGenerator.cs:108-131` と `.Views.cs:50,67,107-111` が `Translator is SqlServerViewTranslator` で分かれ、`.Views.cs:502` 付近が `ProcedureTranslator.Translate` を直に呼ぶ | 内部の口 `IImportTranslator` を1つ作り、型の名前での分岐をなくす |
| 9 | 途中まで取り込む一時表を、読み取り専用の取引の中に作る | 今の SqlServerImportSource は1つの取引の中で `SELECT … INTO #表` をする | PostgreSQL の読み取り専用の取引では表を作れない（一時表への追加と削除はできる）。**一時表は取引を始める前に作る**。私の知識なので、実物で最初に確かめる |
| 10 | SqlParserCS で SQL を読む／pgsqlparser で読む | 下調べの実測で SqlParserCS は22例中19例。PL/pgSQL は読めない | SQL は pgsqlparser、PL/pgSQL は字句だけ pgsqlparser に任せて自作の読み取り器で読む。取得の許可が出なければ、ビューも手続きも止まる |

### 2-1. 文字の比べ方（一番危ない所）

**事実**

- 主キーは保存したバイト列で比べる（`…\Database\CanonicalKeyComparer.cs`）。`'a'` と `'a '` は別のキーになる。PostgreSQL の text、varchar と同じ。
- 一意索引は `SqlCollation` を通る（`…\Database\Gateway\Hosting\InProcessDatabaseAdapter.EqualityIndexes.cs:53`）。列に名前が無ければ `Latin1_General_BIN2` を使う。`SqlCollation` は `_BIN2` でも**後ろの空白を落とす**（`…\Database\SqlServer\Functions\SqlCollation.cs` の GroupKey と GetEqualitySortKey）。
- C# の書き出しも、文字の比較の前に必ず `TrimEnd(' ')` を付ける（`…\Database\SqlTranslation\Emit\CSharpEmitter.Plain.cs` の CompareText）。
- 比べ方の型は、名前が無いと `SQL_Latin1_General_CP1_CI_AS` を既定にする（`…\Database\SqlTranslation\Emit\TextRuleSource.cs`）。大文字と小文字を区別しない比較になる。

したがって「名前を付けずに取り込む」と、PostgreSQL では別の値である `'a'` と `'a '` が一意索引でぶつかる。文字の比較も黙って大小を区別しなくなる。

**案**

- `SqlCollation` に `Ordinal` を足す。`IsBinary=true`、`IgnoresTrailingSpaces=false`、文字コードは UTF-8。空白を落とす3か所（Comparer、GroupKey、GetEqualitySortKey）と CompareText は、この性質を見る。今ある照合順序はすべて `IgnoresTrailingSpaces=true` のままで、動きは変わらない。
- PostgreSQL の text、varchar の列には必ず `Collation="Ordinal"` を付ける。DB の既定も `Ordinal` にする。
- char(n) の列は、比較で後ろの空白を無視する。`Latin1_General_BIN2` を付ければ今の仕組みのまま合う。
- SSMS などへ照合順序を伝える所（`…\Database\Gateway\Tds\TdsValueWriter.cs:37-43`）は、`Ordinal` を `Latin1_General_BIN2` として伝える。伝える名前だけの話で、比較には使わない。
- 大小の比較と MIN、MAX は、照合順序が C、POSIX、C.UTF-8、ucs_basic の列だけ訳す。ほかは「言語ごとの並び順に依存する」と理由を出して断る。等しいかどうかは、決定的な照合順序ならすべて訳せる。
- 非決定的な照合順序の列は、比較も一意の制約も断る。
- C# の `string.CompareOrdinal` は UTF-16 の順、PostgreSQL の C は UTF-8 のバイトの順。補助文字（絵文字など）と U+E000〜U+FFFF を比べるときだけ逆になる。大小の比較を訳した DB には、この違いを1件だけ知らせる。

---

## 3. 全体の形

```
画面(VS Code / Visual Studio)
   │ externalProducts / externalConnect / previewSchema / importSchema / previewExport / export
ExternalTransferService(Server)
   │ ExternalVendor.Get(provider)          ← 製品の分岐はここだけ
   ├─ SqlServerVendor
   └─ PostgreSqlVendor                     ← 段C で配列に入れる
        ├─ 取り込み: PostgreSqlCatalogReader → DatabaseCatalog → CSharpDatabaseGenerator
        │            PostgreSqlTranslator(IImportTranslator) → Bound の木 → CSharpEmitter
        │            PostgreSqlImportSource(IExternalImportSource)
        └─ 書き出し: PostgreSqlDatabaseExporter(DatabaseExporter)
                     PublishedSqlObjects → NativeDatabaseCompiler → SqlWriter(PostgreSqlWriter)
```

- 読む側で共有するのは `Bound` の木から後ろ。書く側で共有するのは `NativeExpression` から前。
- `Bound` の計算と変換は SQL Server の型規則で書かれる。PostgreSQL から来た式で使ってよい型の組は、`PgTypeRules` の表に載せたものだけにする。桁なし numeric と、numeric どうしの割り算は断る。

---

## 4. 先に決める共通の型

段A の担当がこの署名で作る。段B は変えない。変える必要が出たら、署名の持ち主に戻す。

### 4-1. 書く側（持ち主 A1）

```csharp
namespace Seamless.Database.Compilation;

/// 意味の並びを1つの製品の SQL に書く。1つのオブジェクトごとに新しく作る(途中の状態を持つため)。
internal abstract class SqlWriter{
    internal static SqlWriter For(SqlVendor vendor,NativeExpressionTypes types);
    internal abstract SqlVendor Vendor{get;}
    internal abstract string Quote(string name);
    internal abstract string Relation(string schema,string name);
    internal abstract string ColumnType(NativeColumn column);
    internal abstract string Select(NativeQuery query);                       // 今の SelectSql
    internal abstract string Scalar(NativeScalarFunction definition);         // 今の ScalarSql
    internal abstract IReadOnlyList<string> Object(NativeQueryDefinition definition,
        IReadOnlyList<NativeQueryDefinition> queries);                        // 今の ObjectSql。1つの定義が複数の文になってよい
    // 書けないものは NotSupportedException(平易な日本語の理由)。今と同じ。
}

/// 式の結果の型を、SQL Server の型規則(SqlTypeRules)で求める。
internal sealed class NativeExpressionTypes(DatabaseCatalog catalog,
    IReadOnlyCollection<NativeQueryDefinition> queries,IReadOnlyCollection<NativeScalarFunction> functions){
    internal SqlTypeDescriptor Of(NativeExpression expression,NativeTypeScope scope); // 決められなければ NotSupportedException
    internal NativeTypeScope ScopeOf(NativeQuery query,NativeTypeScope? outer=null);
}
internal sealed record NativeTypeScope(IReadOnlyDictionary<string,SqlTypeDescriptor> Columns,
    IReadOnlyDictionary<string,SqlTypeDescriptor> Variables,NativeTypeScope? Outer);
```

A1 は `NativeExpressionTypes` の**署名と空の中身**だけを作る。SQL Server の書き手は使わない。中身は B1 が書く。

### 4-2. 書き出し（持ち主 A3）

```csharp
namespace Seamless.Database.Transfer;

internal sealed record DatabaseExportOptions(string ConnectionString,string DatabaseName){
    internal bool SchemaOnly{get;init;}
    internal IReadOnlyCollection<string> ExcludedTables{get;init;}=[];
    internal IReadOnlyCollection<string> ExcludedViews{get;init;}=[];
    internal string? DataDirectory{get;init;}   // SQL Server だけが使う
}
internal abstract record DatabaseExportPlan(IReadOnlyList<ExportTable> Tables,IReadOnlyList<CompatibilityIssue> Issues);
internal abstract class DatabaseExporter{
    internal abstract void ValidateName(string database);
    /// failures が null でなければ、書けないオブジェクトを1件ずつ集めて続ける。
    internal abstract DatabaseExportPlan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,Type database,
        CancellationToken token,ICollection<ExportFailure>? failures=null);
    internal abstract Task<IReadOnlyDictionary<string,long>> ExportAsync(DatabaseContainer database,DatabaseExportPlan plan,
        DatabaseExportOptions options,IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token);
    internal abstract Task WriteScriptAsync(DatabaseContainer database,DatabaseExportPlan plan,string destination,
        DatabaseExportOptions options,IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token);
}
internal sealed record ExportFailure(string? Object,string Reason);  // 今の「名前 — 理由」の文字列を分けたもの
```

`SqlServerDatabaseExporter` は公開の静的クラスのまま残す。新しい `SqlServerExporter:DatabaseExporter` から呼ぶ。
行を読む `RowReader`（今は `…\Database\SqlServer\SqlServerDatabaseExporter.cs` の中の private）は `…\Database\Transfer\ExportRowReader.cs` へ出して共有する。

### 4-3. 行の取り込み（持ち主 A3）

```csharp
namespace Seamless.Database.Transfer;

internal interface IExternalImportSource:IDatabaseImportSource,IDisposable{
    long RowsRead{get;}
    long CapturedRows{get;}
    IReadOnlyDictionary<string,long> RowsReadByTable{get;}
    void StageForImport(DatabaseCatalog catalog,Func<bool> stop,Action<string,long> progress,CancellationToken token,Action<string>? completed=null);
    void InterruptCapturedReadWhen(Func<bool> interrupt);
    void KeepReadPrefix(CancellationToken token);
    long MissingReferences(string schema,string table,ForeignKeyCatalog key,CancellationToken token);
    void Complete();
}
```

中身は今の `…\Database\SqlServer\SqlServerImportSource.cs` にあるものと同じ。同クラスは公開で、メソッドは internal なので、明示的な実装にする。

### 4-4. 製品の登録（持ち主 A3）

```csharp
namespace Seamless.Management.Server;

internal abstract class ExternalVendor{
    internal static ExternalVendor[] All{get;}=[new SqlServerVendor()];       // 段C で PostgreSqlVendor を足す
    internal static ExternalVendor Get(string provider);                      // 無ければ ManagementException("Unsupported")
    internal abstract ExternalProduct Product{get;}                           // 画面へ渡す情報
    internal abstract SqlDialect Dialect{get;}

    internal abstract ExternalEndpoint Resolve(ExternalConnectionRequest request,IExternalCredentialStore credentials);
    internal abstract Task<string[]> DatabasesAsync(ExternalEndpoint endpoint,CancellationToken token);
    internal abstract string? Explain(Exception error);                       // 失敗を平易な日本語へ。分からなければ null
    internal abstract bool IsCancellation(Exception error);

    internal abstract IImportTranslator Translator{get;}
    internal abstract Task<DatabaseCatalog> ReadCatalogAsync(ExternalEndpoint endpoint,string database,Action<string>? phase,CancellationToken token);
    internal abstract Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(ExternalEndpoint endpoint,string database,CancellationToken token);
    internal abstract IExternalImportSource OpenRows(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,bool pooling,CancellationToken token);

    internal abstract DatabaseExporter Exporter{get;}
    internal abstract Task<DatabaseExportNotice[]> CheckDestinationAsync(ExternalEndpoint endpoint,string database,DatabaseExportPlan plan,CancellationToken token);
}
/// PublicText はパスワードを含まない。下見のしるしと資格情報の名前にはこれを使う。
internal sealed record ExternalEndpoint(string ConnectionString,string PublicText,string Server,string? UserName,bool IntegratedSecurity);
```

`IExternalCredentialStore` は今ある型（`…\SeamlessManager\Server\ExternalCredentialStore.cs:7`）。

### 4-5. 画面との契約（持ち主 A3。使うのは A4）

`…\SeamlessManager\ExternalTransferContracts.cs` に足す。

```csharp
public sealed record ExternalProduct(string Id,string Name,bool CanImport,bool CanExport,string[] VisualStudioProviders,ExternalField[] Fields);
public sealed record ExternalField(string Id,string Label,string Kind,string? Value=null,string? Help=null,string? HiddenWhen=null,ExternalChoice[]? Choices=null);
public sealed record ExternalChoice(string Value,string Label);
// Kind は "text" "number" "password" "select" "check"。HiddenWhen は「欄=値」。

public sealed record ExternalConnectionRequest(string Provider,string ConnectionString,string? Password=null,bool SavePassword=false){
    /// 欄ごとの値。これがあるときは ConnectionString を空にする。接続文字列の組み立ては Server が行う。
    public IReadOnlyDictionary<string,string>? Values{get;init;}
}
```

- 新しい要求 `externalProducts` は引数なしで `ExternalProduct[]` を返す。ソリューションを開いていなくても使える（`externalConnect` と同じ場所）。
- 要求は知らない項目を断る。公開済みの古い Server に新しい項目を送ると失敗する。`ConnectionString` で足りる製品には `Values` を送らない。PostgreSQL が使えない古い Server には「DB アプリを作り直してください」と出す。

### 4-6. 取り込みの訳（持ち主 A2）

```csharp
namespace Seamless.Database.Rdbms;

internal interface IImportTranslator:IViewTranslator{
    SqlDialect Dialect{get;}
    bool UseNamespaceReaders{get;}                                            // 今は型の名前で決めている
    TranslatedRoutine Translate(RoutineCatalog routine,RoutineTranslationRequest request); // 訳せなければ Reason を入れる
    string? DefaultValue(ColumnCatalog column);                               // 既定値の式を C# に。null は「訳せない」
    string? Check(TableCatalog table,CheckConstraintCatalog constraint);      // CHECK を C# の条件に。null は「訳せない」
}
internal sealed record RoutineTranslationRequest(ViewTranslationRequest Views,IReadOnlyList<RoutineCatalog> Routines);
internal sealed record TranslatedRoutine(string? Source,string? Reason,TranslatedProcedure? Procedure=null);
```

- `TranslatedRoutine.Source` は関数の宣言全体。手続きは今ある `TranslatedProcedure` をそのまま使う。
- 関数の分は、今の TranslateStaticScalars と TranslateTableFunction（`…\Database\Rdbms\CSharpDatabaseGenerator.Views.cs:148`、`:200` 付近）の戻り値を持ち上げる。A2 が中身を見て、足りない項目をこの記録に足してから固定する。**この型だけは確定度が低い。**

### 4-7. 目録と型の印（持ち主 A2）

```csharp
// DatabaseType に足す
public string? SourceTypeName{get;init;}   // 元の製品の型名。"timestamptz"、"bpchar" など
// 新しい属性。戻せない型の列だけに付く
[AttributeUsage(AttributeTargets.Property)] public sealed class SourceTypeAttribute(string name):Attribute{public string Name{get;}=name;}
```

- `SqlTypeName` には、今までどおり SeamlessDB の中での型名（SQL Server の型名）を入れる。
- PostgreSQL の目録は `SqlOrigin=new(DB名,SqlDialect.PostgreSql)`、`DefaultCollation="Ordinal"`。

### 4-8. 文字の比べ方（持ち主 A5）

```csharp
// SqlCollation に足す
public bool IgnoresTrailingSpaces{get;}            // "Ordinal" だけ false
public static SqlCollation Ordinal{get;}=Get("Ordinal");
```

---

## 5. 作業の分け方

**段A の A1〜A6 は、触る既存ファイルが重ならない。** 段B は新しいファイルだけを作る。
「編集中」は、2026-12-24 時点で未コミットの変更があるファイル。

### 段0: 始める前（1人）

1. 別の担当の変更をコミットしてもらう。
2. 7つの DB（AdventureWorks2016、AdventureWorks2016_EXT、Northwind、pubs、TPC_C、WideWorldImporters、WideWorldImportersDW）について、今の SQL Server 向けの出力（表、ビュー、関数、手続きの SQL 全文と、断った理由の一覧）を D: のファイルに保存する。
3. 同じ7つについて、取り込みで作る C# の全文も保存する。
4. 段A の各作業は、終わるたびに 2 と 3 が**1文字も変わらない**ことを確かめる。これが段A の合格条件。

### 段A: 動きを変えずに分ける（並行できる）

#### A1 SQL の書き手を製品ごとに分ける

- **新しいファイル**
  - `…\Database\Compilation\SqlWriter.cs`、`SqlServerWriter.cs`、`MySqlWriter.cs`、`NativeExpressionTypes.cs`（署名だけ）
- **触る既存ファイル**
  - `…\Database\Compilation\VendorSqlGenerator.cs`（編集中）
  - `…\Database\Compilation\VendorSqlGenerator.StatementProcedures.cs`（未追跡）
  - `…\Database\Compilation\PublishedSqlObjects.cs`（編集中）
  - `…\Database\Rdbms\NativeDatabaseDefinition.cs`（編集中。SqlVendor に1つ足す）
  - `…\Database\Tool\NativeDefinitionCommand.cs`
- **すること**
  - `Dialect` の中の `this.Server` の分岐46か所（`VendorSqlGenerator.cs` で数えた。編集中なので増減する）を、書き手ごとの上書きにする。
  - `PublishedSqlObjects.ReadObjects` に `SqlVendor` を渡せるようにする。SQL を作る呼び出しは :160、:369、:514。引数の既定は SqlServer にし、呼ぶ側（A3 の SqlServerDatabaseExporter.cs）を触らずに済ませる。`:337` 付近は `SqlServerSchemaScript.Quote` を直に使うので、書き手の `Quote` に替える。
  - 専用手続き26種（`ObjectSql` の前半）は SQL Server の書き手だけに置く。ほかの製品は「この手続きは SQL Server 専用」と断る。
  - `RecursiveCteName="[__seamless_cte]"`、`"q.["` の検索、`\[Value\]` の正規表現は、囲み文字に頼っている。木を見る判定に直してから分ける。
- **確かめ方**
  - 実物なし: 段0 の比較。加えて `Tests\Database.Query.Tests\Compilation\NativeDatabaseCompiler.cs` の MySQL の出力も変わらないこと。
  - 実物あり: SQL Server への往復の試験（`Tests\Database.Query.Tests\Verification\SqlServerExportRoundTrip.cs`、`ProcedureReturnTrip.cs`）。

#### A2 C# を作る側の差し込み口

- **新しいファイル**
  - `…\Database\Rdbms\ImportTranslation.cs`（4-6 の型）、`…\Database\SourceTypeAttribute.cs`
- **触る既存ファイル**
  - `…\Database\Rdbms\ViewTranslation.cs`、`DatabaseType.cs`、`DatabaseCatalog.cs`
  - `…\Database\Rdbms\CSharpDatabaseGenerator.cs`、`CSharpDatabaseGenerator.Views.cs`（編集中）、`CSharpDatabaseGenerator.Native.cs`
  - `…\Database\SqlServer\SqlServerViewTranslator.cs`
  - `…\Database\Transfer\SeamlessCatalogReader.cs`（属性を読む。:178-181 の既定の照合順序）
- **すること**
  - `Translator is SqlServerViewTranslator` の分岐を `IImportTranslator` の性質と呼び出しに替える。
  - :37-39 の「訳の部品が無ければ SQL Server を使う」は、`SqlOrigin` が無いか SqlServer のときだけにする。ほかは例外。
  - 既定値と CHECK を T-SQL として読む所（:357、:369、:706、:858、:1035、Native の :249、:256、:263。下調べの行番号）を、訳の部品へ移す。
  - 指紋に `SourceTypeName` を混ぜる。**null のときは何も足さない**。足すと、今ある SQL Server の取り込みの指紋がすべて変わる。
- **確かめ方**
  - 実物なし: 段0 の C# の全文の比較。指紋が同じこと。
  - 実物あり: SQL Server からの取り込みの試験（`Tests\Management.Tests\ExternalImport.cs`）。

#### A3 製品の登録と、取り込み・書き出しのサービス

- **新しいファイル**
  - `…\SeamlessManager\Server\ExternalVendor.cs`、`SqlServerVendor.cs`
  - `…\Database\Transfer\IExternalImportSource.cs`、`DatabaseExporter.cs`、`ExportRowReader.cs`
  - `…\Database\SqlServer\SqlServerExporter.cs`
- **触る既存ファイル**
  - `…\SeamlessManager\ExternalTransferContracts.cs`
  - `…\SeamlessManager\Server\ExternalTransferService.cs`（編集中）、`ManagementService.ExternalExport.cs`、`Program.IdeBridge.cs`（編集中）
  - `…\Database\SqlServer\SqlServerImportSource.cs`、`SqlServerDatabaseExporter.cs`、`SqlServerDatabaseExporter.Script.cs`
- **すること**
  - 製品を直に使う所を `ExternalVendor` へ移す。ExternalTransferService.cs の :112-122、:200-251、:335、:468、:539、:640-752 と、ManagementService.ExternalExport.cs の PrepareExportAsync、ExportAsync。
  - `GenerateImportedSource` に製品の訳の部品を渡す。
  - `GatewayCatalog` の bit の置き換えは SQL Server だけのもの。PostgreSQL の boolean は最初から `DatabaseTypeKind.Boolean` にするので通っても変わらない。
  - `RunExternalAsync`（Program.IdeBridge.cs:324-332 付近）は失敗の理由を捨てている。`ExternalVendor.Explain` の文を返す。今の文は `SQL Server への…` で固定。
  - 書き出しの要求の製品は `Connection.Provider` を使う。ファイルへの書き出しには接続が無いので、`DatabaseExportRequest` に `Provider` を足す（無ければ SqlServer）。
  - 下見のしるしの材料に製品を足すのは、SQL Server 以外のときだけにする。
- **確かめ方**
  - 実物なし: 偽の `ExternalVendor` を1つ作り、接続、下見、取り込み、途中で止める、書き出しの流れが製品の名前を見ずに動くこと。パスワードが `PublicText`、しるし、失敗の文に出ないこと。
  - 実物あり: SQL Server の取り込みと書き出しの試験が今と同じ結果になること。

#### A4 画面

- **新しいファイル**: `G:\GitHub\Seamless\tools\vscode-rel\ui\products.js`（製品の一覧を取り、欄を組み立てる）
- **触る既存ファイル**（`G:\GitHub\Seamless\tools\vscode-rel\` の下）
  - `ui\connection.js`（未追跡）、`ui\views\transfer.js`、`ui\views\create.js`、`ui\views\home.js`、`ui\menu.js`、`package.json`、`explorer.js`
  - `VisualStudio\SeamlessDbAppBridge.cs`、`VisualStudio\SeamlessDbToolWindow.cs`
  - `G:\GitHub\Seamless\Template\SeamlessDB.md`
- **すること**
  - 「SQL Server」の直書きを、選んだ製品の `Name` に替える。欄は `Fields` から作る。
  - 製品が1つのときは選ぶ欄を出さない。段C までは見た目が変わらない。
  - Visual Studio の登録済み接続は `VisualStudioProviders` に合うものだけ出す。
  - 前からの不具合（下調べ）も直す。登録済み接続にパスワードが入っていると必ず断られる。接続文字列から抜き、`Password` へ移す。
- **確かめ方**
  - 実物なし: `explorer.test.js` と `SeamlessDbApp.test.cs` に、製品が1つと2つの場合を足す。
  - 実物あり: 両方の IDE で接続から取り込みまで通す。画面操作の許可が要る。

#### A5 文字の比べ方と、公開後の実行

- **新しいファイル**: なし
- **触る既存ファイル**
  - `…\Database\SqlServer\Functions\SqlCollation.cs`（編集中）
  - `…\Database\Gateway\Tds\TdsValueWriter.cs`
  - `…\Database\Gateway\Hosting\GatewayTransactionManager.Generations.cs`（編集中。:181）
- **すること**
  - 4-8 を足す。空白を落とす3か所を直す。
  - Generations.cs は `SqlOrigin` があるだけで、ビューの定義を T-SQL として調べる。`Dialect` が SqlServer のときだけにする。
  - :157 の `ResolveImportedSqlNames` は、もう SqlServer のときだけ動く（`SqlExecutionEngine.Exec.cs:328`）。直す所は :181 の1か所。
  - `…\Database\Gateway\Sql\SqlExecutionEngine.Exec.cs:26` は**変えない**。元の製品の構文で読むのは、呼ぶ側が製品を渡さないときだけ。Manager は SqlServer を渡しており（`…\SeamlessManager\Server\NativeRuntime.Sql.cs:26`）、Gateway の中にほかの呼び出しは無い。製品ごとの構文は試験で決めた動きでもある（`Tests\Management.Tests\Gateway\RuntimeSqlCatalogTests.cs:264-287`）。下調べ pg-import の心配はここでは起きない。
- **確かめ方**
  - 実物なし: `'a'` と `'a '` が `Ordinal` では別、今ある照合順序では同じ。一意索引に両方入る。値の無い列でも動く。TDS で返る照合順序が正しい形になる。
  - 実物あり: 不要（SQL Server との比較の試験が変わらないことだけ）。

#### A6 SQL を読む側の共通部分の切り出し

- **新しいファイル**
  - `…\Database\SqlTranslation\Binding\BoundTree.cs`、`…\Database\SqlTranslation\Emit\ViewWriter.cs`
- **触る既存ファイル**
  - `…\Database\SqlTranslation\Binding\SqlBinder.cs`、`Bound.cs`、`…\SqlTranslation\SqlViewTranslator.cs`、`…\SqlTranslation\Catalog\TranslationCatalog.cs`、`…\SqlTranslation\Emit\CSharpEmitter.cs`、`CSharpEmitter.Plain.cs`、`TextRuleSource.cs`（すべて編集中か未追跡）
- **すること**
  - ScriptDom に頼らない所を BoundTree へ出す。CheckGrouped、IsGroupedExpression、ContainsAggregate、PushDownJoinConditions、Conjuncts、RowsOf、RowsUnder、Place、Visit、AssignPaths、IsSetLike。
  - SqlViewTranslator の後半（行の型、列の宣言、拡張プロパティ）を ViewWriter へ出す。
  - CompareText は `IgnoresTrailingSpaces` を見て `TrimEnd` を付けるか決める。A5 の性質が先に要る。
  - TranslationCatalog の名前の検索に、大小を区別する指定を足す。今は区別しない。
  - `TextRuleSource.For` は、SqlOrigin が PostgreSQL なら名前が無いことを許さない。
- **確かめ方**: 段0 の C# の比較と `Tests\Database.SqlTranslation.Tests`。

#### A7 部品の追加（小さいが、許可が要る）

- **触る既存ファイル**: `…\Database\Database.csproj`、`…\Seamless.nuspec`、`…\Database\Query\ThirdPartyNotices.txt`
- **すること**
  - Npgsql 10.0.4 を足す。手元の置き場 `%USERPROFILE%\.nuget\packages\npgsql\10.0.4` にある（事実）。取得は要らない。
  - pgsqlparser 2.1.0 を足す。手元に無い（事実）。Google.Protobuf は 3.28.0 だけがあり、下調べの必要な版 3.36.2 は無い。**両方とも取得の許可が要る。**
  - Compile の追加は要らない。Database.csproj の最初の `**/*.cs` は `PostgreSql\` を除いていないので、新しいフォルダーは自動で入る（事実）。足すと二重になる。

### 段B: PostgreSQL の中身（新しいファイルだけ。並行できる）

置き場は `…\Database\PostgreSql\`。段B は既存ファイルに触らない。

| 作業 | 担当する新しいファイル | 先に要るもの |
|---|---|---|
| B1 式と問い合わせを書く | `PostgreSqlWriter.cs`、`PostgreSqlWriter.Expressions.cs`、`NativeExpressionTypes.cs` の中身（A1 から引き継ぐ） | A1 |
| B2 手続きを書く | `PostgreSqlWriter.Procedures.cs`（B1 と partial で分ける） | A1、B1 の Expression |
| B3 表と行を書き出す | `PostgreSqlSchemaScript.cs`、`PostgreSqlExporter.cs`、`PostgreSqlObjectOrder.cs` | A1、A3 |
| B4 目録と行を読む | `PostgreSqlCatalogReader.cs`、`PostgreSqlTypes.cs`、`PostgreSqlImportSource.cs` | A2、A3、A5 |
| B5 SQL を読む | `PgSyntax.cs`、`PgTypeRules.cs`、`PgBinder.cs`、`PgBinder.Expressions.cs`、`PgBinder.Functions.cs`、`PostgreSqlTranslator.cs` | A2、A6、A7 |
| B6 PL/pgSQL を読む | `PlpgsqlSyntax.cs`、`PlpgsqlTranslator.cs` | B5 の PgBinder |
| B7 接続と登録の中身 | `…\SeamlessManager\Server\PostgreSqlVendor.cs`（配列にはまだ入れない） | A3、B3、B4、B5 |

`PostgreSqlTranslator.cs` は B5 が持つ。手続きの呼び出しは、B6 の `PlpgsqlTranslator.Translate(RoutineCatalog,RoutineTranslationRequest)` を1回呼ぶだけにする。

#### B1 の要点

- 名前は常に二重引用符。スキーマは dbo も含めて必ず書く。63バイトを超える表と列の名前は断る。制約と索引の名前は短くして知らせる。
- 割り算は 2章の6。`real` と整数の掛け算は整数側を `real` にする。整数の平均は `sum(x)::bigint/count(x)` を元の型へ戻す。`SUM` は結果の型へ戻す。
- 並べ替えは昇順に `NULLS FIRST`、降順に `NULLS LAST`。NULL を等しいとみなす比較は `IS NOT DISTINCT FROM`。
- 文字の比較は `TextRules` の決まりごとに ICU の照合順序を1つ作って使う。`_BIN2` は後ろの空白を落として `COLLATE "C"`。`IgnoresTrailingSpaces=false` は落とさない。
- 今の時刻は `clock_timestamp() AT TIME ZONE '…'` を1文に1回。
- 断る: `[a-c]` の形の LIKE、XML、階層、空間型、datetimeoffset（`SourceTypeName` が timestamptz のものを除く）、sql_variant、rowversion。

#### B2 の要点

- 行を返さない手続きは PROCEDURE。結果が1種類で取引を操作しないものは `FUNCTION … RETURNS TABLE`。
- 変数への代入は `FOR 行 IN 問い合わせ LOOP`。`SELECT INTO` は、行が無いときに変数が NULL になるので使わない。
- TRY は 2章の7の2形。ほかは断る。
- 断る: 結果が2つ以上、結果と出力引数の両方、形の違う結果、`ERROR_LINE` と `ERROR_PROCEDURE` を結果に使うもの、savepoint。
- 取引の無い手続きは、SQL Server では途中まで残り、PostgreSQL では全部消える。書き込みが2文以上あるときは知らせる。断るかどうかは利用者の判断（7章）。
- 最初の対象は131本のうち37本（下調べの数）。TPC_C の主要5本は断る。

#### B3 の要点

- 出力先は新しい DB だけ。`CREATE DATABASE … TEMPLATE template0 ENCODING 'UTF8'`。これは取引の中では実行できない。
- 失敗したら、**この処理が作った DB だけ**を消す。前からある DB は消さない。上書きの機能は作らない。
- 表、行、制約、関数、ビュー、手続きの順。DB を作った後は1つの取引にする。行は二進の COPY。入れた後に件数を照合する。
- 作る順番は、T-SQL の構文解析ではなく意味の並びから求める。今の並べ方（`SqlServerDatabaseExporter.Script.cs` の OrderSchemaObjects）は T-SQL の構文解析なので使えない。
- 一意の制約は `UNIQUE NULLS NOT DISTINCT`。PostgreSQL 15 以上が要る。
- datetime2(7) は6桁までしか入らない。7桁目が0でない行があれば止め、表、列、件数を出す。
- 単一ファイルは psql で流せる形にする。行は `COPY … FROM stdin`。

#### B4 の要点

- 1つの `REPEATABLE READ READ ONLY` の取引で目録を読む。`SET LOCAL search_path=pg_catalog`、`row_security=off`、TimeZone は UTC。
- `row_security=off` で権限が足りなければ PostgreSQL が失敗を返す。行が黙って減ることはない。この失敗は `Explain` で日本語にする。
- 型の対応は下調べ pg-import の表のとおり。対応の無い型の列を持つ表は、表ごと外して理由を出す。
- 途中まで取り込む機能は、一時表を先に作ってから読み取りの取引を始める。一時表を作る権限が無い接続では、この機能だけ使えないと知らせる。
- 無限大の日付は、Npgsql の既定では最小値や最大値に置き換わる（私の知識。未確認）。読む SQL の側で `isfinite` を調べて止める。NaN、紀元前、24:00:00 も同じ場所で止める。
- 一意の制約に NULL を許す列があり、`NULLS NOT DISTINCT` でないもの。PostgreSQL は NULL を何個でも許す。SeamlessDB の一意索引は NULL も1つの値として数え、2個目を断る（`InProcessDatabaseAdapter.EqualityIndexes.cs:173`、`:252`）。行が入らなくなるので、この制約は取り込まずに知らせる。
- 大文字と小文字だけが違う名前が同じスキーマにあれば断る。

#### B5・B6 の要点

- 訳した列の型を、PostgreSQL が記録する列の型（pg_attribute）と最後に比べる。違えばそのビューを断る。型の読み違いを黙って通さないための止め。
- `ORDER BY` を言語ごとの照合順序で行うビューは、LIMIT や row_number があれば断る。無ければ並び順が変わることを知らせる。
- PL/pgSQL で最初に訳すもの: 宣言、代入、IF、WHILE、FOR の整数と問い合わせ、RETURN、RETURN QUERY、PERFORM、INSERT、UPDATE、DELETE、CALL、RAISE、COMMIT、ROLLBACK。
- 断るもの: EXECUTE（文字列の SQL）、カーソル、配列、トリガー関数、多重定義、SQL と PL/pgSQL 以外の言語。
- EXCEPTION は「区間の書き込みを取り消してから処理する」。SeamlessDB 側は `SaveTransaction` と `RollbackTransaction(名前)`（`…\Database\StoredProcedure.cs:158` からの IProcedureExecution）で書ける。

#### 段B の確かめ方

| 作業 | 実物が無い間 | 実物があるとき |
|---|---|---|
| B1 | 共通の例を書き出し、期待する文と比べる。pgsqlparser で構文を読む。式の型は手計算の表で確かめる | 意味の違いを確かめる SQL を捨ててよい UTF-8 の DB で流す。式130件、文15件、文字41語の全組。スキーマ `seamless_check` を作り、COMMIT もする |
| B2 | 37本を書き出し、構文が読めること。断った94本の理由の一覧 | SQL Server と PostgreSQL で同じ入力を流し、結果、書き込み後の表、エラーを比べる |
| B3 | 7つの DB の表の SQL の構文。名前の長さ、順番、数の境目 | 7つの DB を書き出し、件数と全行を比べる |
| B4 | 目録の SQL の構文。読んだ行を固定の値にして目録を作る試験。型の対応の全組 | 型、NULL、最大値、空の表、複合キー、自己参照を持つ DB を取り込む |
| B5、B6 | PostgreSQL の例から C# を作り、組み立てて、小さな行で手計算の答えと比べる | 同じ問い合わせを両方で流し、結果を比べる |
| B7 | 欄から接続文字列を作る試験。パスワードが外に出ないこと | つながる、パスワード違い、DB なし、証明書の理由、相手なしの5通りの文 |

### 段C: つなげて出す（1人）

- `ExternalVendor.All` に `PostgreSqlVendor` を足す。
- 共通の試験 `G:\GitHub\Seamless\Tests\Database.Query.Tests\Verification\ExternalProductRoundTrip.cs` を作る。例は製品に依らない1組にし、製品を引数で切り替える。
  1. SQL Server → SeamlessDB → PostgreSQL
  2. PostgreSQL → SeamlessDB → PostgreSQL
  3. PostgreSQL → SeamlessDB → SQL Server
- 3 は `Ordinal` の列を SQL Server へ出す道になる。SQL Server は後ろの空白を区別できないので、`Ordinal` の一意の制約と文字の比較は理由を出して断る。
- 実物へのつなぎ方は環境変数 `SEAMLESS_POSTGRESQL_TEST_CONNECTION`。今の SQL Server の試験と同じ作法。無ければ「飛ばした」と記録し、合格に数えない。
- 画面を両方の IDE で通し、配布の説明を直す。

### 順番

```
段0 → A5 → A6 ─┐
     → A1 ─────┼→ B1 → B2
     → A2 ─────┤   B3 ─┐
     → A3 ─────┤   B4 ─┼→ B7 → 段C
     → A4      │   B5 → B6
     → A7(許可)┘
```

- A6 は A5 の `IgnoresTrailingSpaces` を使う。ほかの段A は互いに待たない。
- A4 は 4-5 の契約だけあれば進む。
- A2 と A3 は、`ViewImportOptions` に渡す型でつながる。先に A2 が `ImportTranslation.cs` の署名を入れる。

---

## 6. 危ない点

1. **編集中のファイルとの衝突。** 段A が触る既存ファイルのうち、26個に未コミットの変更がある。今の作業ツリーで始めると、互いの変更を壊す。
2. **「SQL Server の出力が変わらない」だけでは足りない。** 段A の比較は7つの DB に出てくる形しか見ない。分岐46か所のうち、7つの DB が通らない所は比較で見つからない。通らなかった分岐を数え、足りない所に小さな例を足す。
3. **数値が黙って違う。** 書く側は型を求め直して補う。型が1つでも違えば、値だけが違う SQL になる。型を決められない式は必ず断る。推測で書かない。
4. **文字の比べ方が黙って違う。** 2-1 の `Ordinal` を付け忘れた列が1つでもあると、大小を区別しない比較になる。PostgreSQL 由来で照合順序の無い文字の列は、C# を作る前に例外にする。
5. **.NET と PostgreSQL の ICU の版の差。** `_CI_AS` などの比較は、同じ決まりでも版で結果が変わりうる（推測）。41語の全組で確かめるまで「同じ」と言わない。
6. **読み取り器の部品が C の部品を含む。** pgsqlparser は約9MB で、Windows、Linux、x64、ARM の部品が要る（下調べ）。配布先の OS ごとに読み込めるか確かめる。
7. **PostgreSQL 側の途中の失敗。** DB を作った後は1つの取引にするので、大きな DB では長い取引になる。途中で止めたときの後始末を試験に入れる。
8. **権限の見え方。** PostgreSQL は、読めない表も目録には見える。下見の時点で全表の SELECT の権限を調べ、足りない表の名前を出す。

## 7. 利用者の判断が要る点

どれも、決まらなければ「私の案」で進められる。上の3つは結果に大きく効く。

| 点 | 私の案 | ほかの選び方と影響 |
|---|---|---|
| 桁の決まっていない numeric の列 | 表ごと断る | decimal(28,10) などへ丸める。便利だが値が変わりうる |
| 取引の無い手続きで書き込みが2文以上 | 書き出し、違いを知らせる | 断る。安全だが、書き出せる本数が減る |
| datetime2 の7桁目 | 0でない行があれば止める | 切り捨てて件数を知らせる |
| 対応する PostgreSQL の版 | 15 以上 | 14 以下も扱うと、NULL の一意の制約を別の形で作る必要がある |
| 文字の並び順 | 並び順だけの違いは知らせる。LIMIT などで行が変わるものは断る | すべて断る |
| json、配列、enum などの型 | 今回は断る | enum だけ文字として取り込む |
| 複数の結果を返す手続き、TPC_C の5本 | 今回は断る | refcursor で返す。呼ぶ側のプログラムを変える必要がある |
| パスワードの保存 | 保存しない | 2026-11-17 の設計は「毎回選ぶ」で、今の仕組みもある。IDE の画面は保存を断っている |
| 暗号化の初期値 | 証明書まで確かめる（VerifyFull） | localhost の PostgreSQL は証明書が無いことが多く、初期値のままでは失敗する。失敗の文で選び直し方を示す |
| THROW の番号 | 5文字の SQLSTATE に入らないので、番号は補足の欄に入れる | メッセージの先頭に付ける。文が変わる |

## 8. 許可が要る点

1. **pgsqlparser 2.1.0 と、それが要る版の Google.Protobuf の取得。** 無ければ A7、B5、B6 が止まる。B1〜B4 は進む。
2. **試験用の PostgreSQL。** どちらかが要る。
   - 利用者が環境変数 `SEAMLESS_POSTGRESQL_TEST_CONNECTION` に、捨ててよい DB への接続を入れる。
   - D: に使い捨ての PostgreSQL を作る。`C:\Program Files\PostgreSQL\19\bin\initdb.exe` は手元にある（事実）。別のポート、localhost だけ、パスワードなし。終わったら自分が起動した分だけ止めて消す。今の指示は「接続しない」なので、許可が出るまで行わない。

実物が無い間に「合格」と言えるのは、段A と、段B の構文と型の試験まで。**「結果が同じ」は言えない。**

## 9. まだ確かめていないこと

- 4-6 の関数の訳の型。今の生成部の戻り値に合わせて A2 が固める。
- 一意の**制約**の検査。今の生成部は、行の変更で重複を断る検査は未対応と知らせている（`CSharpDatabaseGenerator.cs:345`）。一意の**索引**とは扱いが違う。PostgreSQL の UNIQUE 制約をどちらへ入れるかは B4 が決める。
- Npgsql の無限大の扱いと、読み取り専用の取引での一時表。実物があれば最初に確かめる。
- 主キーの大小の比較や範囲検索が、文字のキーで何を使うか。等しいかどうかだけを読んだ。
- 下調べの件数（手続き131本中37本、式130件）は数え直していない。
