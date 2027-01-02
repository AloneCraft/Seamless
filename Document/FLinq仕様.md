# FLinq Source Generator

[`Seamless.FLinq.Generator`](../Seamless/FLinq/Generator/Compiler.csproj) は `System.Linq.Enumerable` 呼び出しを解析し、入力ファイル単位の interceptor ソースを出力する Roslyn incremental generator です。生成コードは [`Seamless.Linq`](../Seamless/Linq/) の実行時補助を使います。

## 評価の契約

- 結果・順序・例外を `System.Linq` に合わせ、`System.Linq` が評価しない要素に利用者のラムダを適用しません。
- `.NoHoist` はマークした式の巻き上げを抑え、評価の順序・回数を維持します。`Select(x => Mark(x).NoHoist).Count()` では、入力5件に対して戻り値と `Mark` の実行回数がともに5です。
- `.NoReuse` を付けた出現は、それぞれ元の位置で評価します。以前の結果を使わず、後続や別の反復にも結果を渡しません。マークの内部を含めて適用します。
- 単一のラムダで、同じ経路にある安全な組み込み整数演算を再利用します。例えば `x*x+x*x` は、最初の乗算の位置で一時変数に保存し、同じラムダ実行中の後続でその値を読みます。`.NoHoist` の内部でも、この条件を満たす局所再利用は行います。
- 両マークとも通常のC#実行では受け取った値をそのまま返します。生成器はマークを公開拡張プロパティのシンボルから判定します。
- 呼び出し時の中身が確定している関数は、本体をその場へ展開します:直接渡したラムダとdelegate構文(キャストで包んだものを含む)、代入が宣言時の1回だけの変数、メソッドグループ(本体が式1つで同じ型にあり、仮想・総称でないもの)、初期化式だけで決まる`readonly`のフィールド。再代入のある変数、`readonly`でないフィールド、匿名型を返すもの、外側の可変ローカルへ書くもの、外側のlocal functionを呼ぶものは、呼び出し時に選ばれたデリゲートを保持します。デリゲートのまま保持する場合でも、そのラムダ・delegate構文の本体の中にあるLINQは展開します。LINQの引数ではないラムダ(変数へ入れるラムダ、ほかのメソッドへ渡すラムダ)の本体のLINQも展開します。
- 展開を止めたいラムダ・メソッド・フィールドには`[LinqIntercept(false)]`を付けます。フィールドの属性は、フィールド・型・アセンブリの順に探します。展開するかどうかを書き方(キャストなど)では決めません。
- 名前を付けて書いたメンバー(拡張ブロックのプロパティ・メソッド、従来の拡張メソッド、同じ型のメンバー)で、本体が式1つで中にLINQがあるものは、本体を呼び出し側の式へ取り込み、呼び出し側のLINQと1つのループにします。受け手と引数が、定数・`this`・書き換えられない変数や引数・`readonly`のフィールドのときだけ取り込みます(評価の回数と順序が変わらない)。取り込んだ結果がコンパイルできない、または呼び出し先が変わる(usingの違いなど)ときは取り込みません。DBのビュー・関数(生成される`IReader`への拡張メンバー)を取り込めないときは、実行時へ回さずFLINQ007のコンパイルエラーにします。本体は呼び出し側に置くので、本体が使う補助は呼び出し側から見える(`internal`以上の)ものにします(`private`ならFLINQ007で知らせます)。static クラスのメンバーは書き換えの対象外なので、LINQを使う補助を static クラスに置くと、その補助は展開されません。
- `Seamless.Linq.Set`の呼び出し(`ISet`を受けて`ISet`を返す`Where`・`Select`など)は、`IEnumerable<T>`への変換を挟んで`System.Linq`の同じ演算へ下げてから展開します。`Select`・`SelectMany`・`Join`は結果の重複を除くので、下げた後に`Distinct`を足します(`Set.SelectMany`の集合を返すラムダの中では、外側が除くので足しません)。結果を`ISet`のまま使う箇所(`Count`プロパティ、`ISet`の変数への代入など)は下げません。
- `?.` の続きにある LINQ(`text?.Where(…)` など)は、元の `System.Linq` の呼び出しのまま残します。同じメソッドのほかの LINQ は展開します。
- 自分自身や互いを呼ぶ関数は、呼び出しの中へ取り込みません。デリゲートまたは元の呼び出しのまま残します。
- メソッドの中で宣言した関数の LINQ は、関数の中で展開し、呼ばれたときに計算します。型引数のある関数、`async` の関数、参照を返す関数の本体は元のまま残します。
- デリゲートを保持する理由は、採用した実行計画から生成コードのコメントへ出力します。外側の可変ローカルを変更する直接ラムダは、元のクロージャセルを共有する既存経路を使います。
- 複数の文を持つラムダが匿名型を返すときは、`ValueTuple`へ写して文のまま展開します。匿名型の変数を返すなど写せない本体は、元のデリゲートを呼び、結果だけを写します。
- 匿名型を受け渡すラムダが外側の可変ローカルを書き換える、または列挙が終わる前に書き換わりうるローカルを読むときは、値を写さず、元の変数を共有するデリゲートで呼びます。
- 2つの`Select`を1つにまとめる、`Where`を`Select`・結合・並べ替えの前へ移す、といった変形は、式を評価する順序と回数を変えます。書き換わりうる値を読む式、例外を出しうる式、何かを書き換える式(中身の分からない呼び出しを含む)があるときは、変えても結果が同じになると分かる場合だけ変形し、それ以外は書いた段のまま展開します。
- 生成コードは元の型の外に置くので、`private`・`protected`の入れ子の型を使うLINQは展開できません。FLINQ009のコンパイルエラーで型の名前を示します。型を`internal`にするか、メソッドに`[LinqIntercept(false)]`を付けます。
- `Last`・`ElementAt`・`TakeLast`・`SkipLast`・範囲の`Take`・`Reverse().First()`のように位置で要素を選ぶ演算と、その手前の`Skip`・`GroupBy`では、`System.Linq`は選ばない要素のラムダを呼ばないことがあり、呼ぶ要素は元の列の実行時の型で変わります。手前のラムダが何かを書き換える(中身の分からない呼び出しを含む)か例外を出しうるときは、呼ぶ要素が同じと確かめた形を除き、その問い合わせを元の`System.Linq`の呼び出しのまま残します。変数に入れてから読むときも同じです。副作用がないと分かるものは今までどおり展開します。取引の表の`GroupBy`・`Join`は、専用の展開がラムダを呼ぶ順序を元のLINQと同じに保つ形では、副作用があっても展開します。展開した列をほかのメソッドへ渡し、渡した先で`Last`などを呼ぶ場合は対象外です。
- 件数だけを求める`Select(f).Count()`では、`f`を呼びません。手前の並べ替えのキーも呼ばないことがあります。呼ぶ必要があるときは`.NoHoist`を付けます。
- 1つのラムダで同じプロパティや呼び出しを2回以上読むとき(`x.P!=x.P`など)は、副作用があっても1回だけ評価して値を使い回すことがあります。毎回評価するときは`.NoReuse`を付けます。
- 並べ替え、`Reverse`、`Distinct` を省略できるかは、下流が必要とする順序・重複と、途中停止までに評価するラムダを確認して判断します。

下流が必要とする範囲の解析と `GroupBy` 融合の設計、検証結果は [Argon統合仕様書](20261114Argon.md) を参照してください。

## ジェネリック含有型における `[UnsafeAccessor]` の制限

- `.NET 10` ランタイムでは、ジェネリック含有型（例: `Base<T>` や `Methods1<T>`）の非 public メンバーに対する `[UnsafeAccessor]` 解決がランタイム制限により失敗します。
- そのため `Seamless.FLinq.Generator`（`FLinqIncrementalGenerator.UnsafeAccessor.cs`）では、アクセサ署名に型パラメータが含まれる非 public メンバーへの `UnsafeAccessor` 生成を拒否します。
- 含有型がジェネリックでなければ、型引数を持つ非 public のメソッドは、同じ型引数と制約を持つアクセサで呼びます。
- ジェネリック型内のメンバーや補助メソッドを FLinq のインターセプト・インライン展開対象にする場合は、対象メンバーの可視性を `internal` 以上にして `UnsafeAccessor` を介さず直接参照させてください。

## Registry中心設計

演算子の選択・適用・能力判定は `OperatorRegistry` に集約しています。登録内容、生成サービス、Render 契約の詳細は [FLinq レジストリ内部設計](architecture/FLinqレジストリ内部設計.md) を参照してください。

## Coverageと診断

- 行全体をキーとする `Seamless.Database.Table<T>` は、スキーマのプロパティから返した後も順序なしの表として扱います。表・保存表・取引中の表で、`UpdateRange` と `DeleteRange` は順序なしのキー列を受け取れます。`Rows.First()` のように順序に依存する演算には `SEAMLINQ001`、注釈のない `IEnumerable<T>` としてそのまま返す場合には `SEAMLINQ002` を報告します。静的な LINQ 呼び出しでは第1仮引数に対応する列を追跡し、名前付き引数で `source:` を後に書いても同じ診断になります。呼び出し側が `AsEnumerable()` で明示的に列挙へ切り替えても、表の行順は保証されません。
- DB のビューと表を返す関数(`IReader` への拡張メンバーで、ちょうど `IEnumerable<行>` を返すもの)は、重なりうる行の集まりです。並び順は約束しません。
  - 本体は、順序なしの列を注釈なしでそのまま返せます。返す並びを作る `Concat` も使えます(`SEAMLINQ001`・`SEAMLINQ002` を報告しません)。間に `Select` や `Where` を挟んでも同じです。
  - それ以外は今までどおり止めます。`Take`・`First`・`OrderBy`、述語・射影の中や変数へ入れる `Concat`、行ではない `IEnumerable<int>` などです。
  - 使う側では、結果を `ISet` のビューと同じく順序なしの列として扱います。`q.View.First()` は `SEAMLINQ001` です。
- `Concat` は、どちらか一方の入力が順序なしなら、結果も順序なしの列として追跡します。

公開 `System.Linq.Enumerable` API 名は Registry の Coverage 一覧と照合します。実装対象外は `OperatorCoverageKind.Excluded` で明示します。重複 Key、Priority 競合、Factory 型、Coverage、ProviderNative プロファイルの整合性は Generator 初期化時に検証し、不整合時は `FLINQ006` を報告します。

展開できない式を、元の `System.Linq` 呼び出しへ黙って戻すことはしません。生成コードを「呼ぶと例外を投げる式」(`GeneratedCodeHelpers.UnsupportedLinqExpansion`)にするときは、必ずコンパイル時の診断を出します。

- ビュー・関数(DB の `IReader` などへの拡張メンバー)を呼び出し側へ展開できないときは `FLINQ007`(エラー)です。差し替えを出さず、実行時の回避もしません。本体を取り込めない場合に加え、取り込んだ本体のラムダの中の呼び出し(`Where` の条件・`Select` の射影・キーや結果を作る式など)を生成コードへ書き写せない場合と、ビュー・関数を読むメソッドの本体を組み立てられない場合(生成器の中の例外を含む)も含みます。主な位置は呼び出し側のメソッド、追加の位置はビューの本体の中の式、または読んだビュー・関数です。
- `ISet` を受け取る引数(例: `Set.Recursive` の基底・入力)に書いた `Set` の演算は、`System.Linq` へ下げると `ISet` でなくなるので、下げずに `Set` の公開メソッドの呼び出しとして生成コードに残します(連鎖の前の段も同じ)。結果は展開しない場合と同じで、その部分だけ FLinq の最適化を受けません。ラムダの中では残さず、書き写せなければ `FLINQ007` です。`SqlProjection.ProjectRows` は `IEnumerable` を受け取る形があるので、今までどおり下げます。
- それ以外の `[LinqIntercept(true)]` のメソッドで展開できないときは `FLINQ002`(警告)です。生成コードは例外の式になり、実行すると `InvalidOperationException` を投げます。メソッド全体を展開できない場合に加え、ラムダの中の呼び出しを書き写せない場合や、書き出した本体に例外の式が残る場合も含みます。
- `foreach` の `in` の後ろの LINQ も展開します。結果を一覧に集めず、1件ずつ取り出すループにします。読む順序、途中で抜けたときの後始末、反復ごとに新しいループ変数は、元の `foreach` と同じです。`OrderBy` など全件が要る操作と `ToArray` などの一覧を作る操作だけが、件数分のメモリを使います。
- ラムダの中の書き写しは試して捨てることがあるため、置き換えた箇所は記録だけしておき(`ExpressionInlineFailures`)、最後に書き出す本体に残ったものだけを報告します。

## 配布互換性

Generator アセンブリは `netstandard2.0`、Roslyn 依存は `Microsoft.CodeAnalysis.CSharp` と `Microsoft.CodeAnalysis.Analyzers` の 5.6.0 です。生成コードのランタイムは `Seamless.Linq` の `net10.0` を前提とします。[Server.csproj](../Seamless/Database/Server/Server.csproj) が [Seamless SDK の配布定義](../Seamless/Seamless.nuspec) を使って生成器を同梱します。

## 検証

- [LinqFragmentCoverageTests](../Benchmark.Dynamic.Tests/Migration/SourceGenerator/LinqFragmentCoverageTests.cs) で公開 API の Coverage、Key、Priority、Factory 型、Capability を確認します。
- [IncrementalCacheTests](../Benchmark.Dynamic.Tests/Migration/SourceGenerator/IncrementalCacheTests.cs) で入力ファイル単位のキャッシュ分離を確認します。
- [Benchmark.System.Linq.Enumerable.FLinq](../Benchmark/Benchmark.System.Linq.Enumerable.FLinq/) で Release の Benchmark-as-test を実行します。Dynamic の再現手順と過去の不具合修正の教訓は [テスト責務とDynamic回帰.md](テスト責務とDynamic回帰.md) および [Argon統合仕様書](20261114Argon.md) を参照してください。
- SDK パッケージの `analyzers/dotnet/cs` と `lib/net10.0` に `Seamless.FLinq.Generator.dll` が含まれることを確認します。
