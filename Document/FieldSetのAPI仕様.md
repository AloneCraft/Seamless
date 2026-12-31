# FieldSet の API 仕様

状態：2026-12-26。設計は[レコードのフィールドに入れる集合](refactoring-designs/20261226-レコードのフィールドに入れる集合.md)で、利用者が承認した。使える型、値のそろえ方、null の扱い、列挙の順番、保存形式のバイトの例、コンパイルエラーは、小さなプログラムや試験で本体と解析器の動きに合わせて確かめた。8章のうち、クライアントへの通信と SQL で使えないことは、実際に動かしては確かめていない。速さは、別の表に分けた場合との比較を2026-12-27に測った（[測定](../Benchmark/Experiments/FieldSetCounts/README.md)）。

`FieldSet` は、少ない行の集まりを、レコードの1つのフィールドに入れて一緒に保存するための型。名前空間は `Seamless.Collections`、ソースは [FieldSet.cs](../Seamless/Collections/FieldSet.cs) にある。型は次の3つ。

| 型 | 役割 |
| --- | --- |
| `FieldSet<TKey,T>` | キーを持つ行の集まり。キーが同じ行は1つしか入らない |
| `FieldSet<T>` | 値そのものの集まり。整数、小数、日時、文字列のように、値がそのままキーになるもの |
| `FieldSet` | 上の2つを作る入口。ふだんはコレクション式から自動で呼ばれる |

## 1. いつ使うか

注文と明細のように、親の行と必ず一緒に読み書きする、少ない行に使う。明細を別の表に置くと、注文を1件読むたびに明細の表も探すことになる。`FieldSet` なら、注文の行を1回読むだけで明細もそろう。

値の性質は2つある。

- 変更できない。追加や削除のメソッドは、元の集合を変えずに、新しい集合を返す。
- 同じ中身なら、足した順番に関係なく、必ず同じバイトになる。だから、集合を持つレコードどうしも `==` で比べられる。

次のような場合は、`FieldSet` ではなく別の表に分ける。

- 親を通さずに、中の行だけを探したい。たとえば「この商品を含む注文を全部出す」。集合の中身から行を探す索引はないので、親の行を全部読むことになる。
- 件数が増え続ける。1件を変えるだけでも集合全体を写し、親の行も書き直すので、件数が多いほど遅くなる。
- 中の行を、クライアントへ送ったり、SQL から読み書きしたりする。どちらもまだできない。

何件を超えたら分けるかの目安（子を件数1〜4,096で測った。[測定](../Benchmark/Experiments/FieldSetCounts/README.md)）:

| 使い方 | 文字列のない小さい行 | 文字列のある行 |
| --- | --- | --- |
| 親と子を丸ごと読むのが主 | 分けない（4,096件まで） | 分けない（4,096件まで） |
| 子を1件ずつ検索・変更するのが主 | 64件を超えたら分ける | 16件を超えたら分ける |
| 子の要らない親の一覧を何度も走査する | 16件を超えたら分ける | 4〜16件を超えたら分ける |

丸ごと読むのは、どの件数でも `FieldSet` が速い。1件の検索や変更は、親の行を全部読み書きするので、件数が増えると別の表に大きく負ける。保存の大きさは、いつも `FieldSet` が小さい。

## 2. 最初の例

注文に、明細と付箋を入れる例。明細は商品番号で見分けるので `FieldSet<int,Line>`、付箋はただの文字列なので `FieldSet<string>` を使う。

```csharp
using System;
using System.Linq;
using MemoryPack;
using Seamless.Collections;

public readonly record struct Line(int Item,int Amount):IRecord<int>{
    public int Key{get=>this.Item;init=>this.Item=value;}
}
[MemoryPackable]
public readonly partial record struct Order(int Key,string Customer,FieldSet<int,Line> Lines,FieldSet<string> Tags):IRecord<int>;
```

`Line` のキーは商品番号。`IRecord<int>` が求める `Key` は、`Item` をそのまま返し、そのまま受け取るように書く。`Order` の `[MemoryPackable]` と `partial` は、注文を保存するために付ける。中に入れる `Line` には要らない。

作るときは、角かっこのコレクション式で書く。変更のメソッドは新しい集合を返すので、`with` で注文に入れ直す。

```csharp
// 作る
var order=new Order(1,"山田",[new(20,3),new(10,1)],["急ぎ","贈り物"]);
// 明細を1件足す
order=order with{Lines=order.Lines.Add(new(30,2))};
// 商品20の数量を5にする
order=order with{Lines=order.Lines.Replace(new(20,5))};
// 商品10を除く
order=order with{Lines=order.Lines.Remove(10)};
// 商品20を探す
if(order.Lines.TryGetValue(20,out var line)){
    Console.WriteLine(line.Amount);   // 5
}else{
    Console.WriteLine("商品20はない");
}
// 全部を見る。出てくる順番は、商品番号の小さい順とは限らない
foreach(var x in order.Lines){
    Console.WriteLine($"{x.Item}: {x.Amount}");
}
```

戻り値を受け取らずに `order.Lines.Add(new(30,2));` とだけ書くと、足した結果は捨てられ、`order` は変わらない。

保存は、ほかのフィールドと同じ。集合のための特別な手順はない。

```csharp
using Seamless.Collections.Partitioned;
using Seamless.Execution;

using var store=Store.CreateTemporary();
using var data=store.CreatePartitionedSet<int,Order>();
using var orders=data.Create();
orders.Add(order);
orders.TryGetValue(1,out var saved);
Console.WriteLine(saved==order);   // True
```

## 3. `FieldSet<TKey,T>`

```csharp
public readonly partial struct FieldSet<TKey,T>:ISet<TKey,T>,IEquatable<FieldSet<TKey,T>> where T:IRecord<TKey>
```

`TKey` はキーの型、`T` は行の型。行は `IRecord<TKey>` を実装した構造体か、`sealed` を付けたクラスにする。何も入れていない初期値（`default`）は0件の集合で、そのまま使える。

ここからの例は、最初の例で作った注文の明細 `Line` と、次の集合を使う。

```csharp
FieldSet<int,Line> lines=[new(20,3),new(10,1)];
```

### `Count`

```csharp
public int Count{get;}
```

件数を返す。初期値なら0。

### `Contains`

```csharp
public bool Contains(T item)
```

`item` と同じキーの行があり、ほかの列も全部同じなら true、そうでなければ false を返す。キーがあるかだけを知りたいときは `ContainsKey` を使う。

```csharp
lines.Contains(new(20,3));   // true
lines.Contains(new(20,4));   // false。商品20はあるが、数量が違う
```

### `ContainsKey`

```csharp
public bool ContainsKey(TKey key)
```

キーが `key` の行があれば true を返す。

```csharp
lines.ContainsKey(20);   // true
lines.ContainsKey(99);   // false
```

### `TryGetValue`

```csharp
public bool TryGetValue(TKey key,[MaybeNullWhen(false)]out T value)
```

キーが `key` の行を探す。あれば `value` に行を入れて true を返す。返る行は、渡した行そのものではなく、保存したバイトから作り直したもの。小数や日時は、後で説明する決まった形にそろった値になる。なければ `value` は初期値になり、false を返す。見つからなくても例外にはならない。

```csharp
if(lines.TryGetValue(20,out var line)){
    Console.WriteLine(line.Amount);   // 3
}else{
}
```

### `Add`

```csharp
public FieldSet<TKey,T> Add(T item)
```

`item` を足した集合を返す。元の集合は変わらない。

- 全部の列が同じ行がもうあれば、何もせず、元の集合をそのまま返す。
- 同じキーで、ほかの列が違う行があれば、`Seamless.Database.PrimaryKeyViolationException` を投げる。例外の `Key` に、ぶつかったキーが入る。黙って上書きはしない。上書きしたいときは `Replace` を使う。

```csharp
var added=lines.Add(new(30,2));   // 3件
var same=lines.Add(new(20,3));    // 同じ行があるので、lines と同じ2件
lines.Add(new(20,9));             // PrimaryKeyViolationException
```

### `Replace`

```csharp
public FieldSet<TKey,T> Replace(T item)
```

`item` と同じキーの行を、`item` に置き換えた集合を返す。元の集合は変わらない。同じキーの行がなければ `KeyNotFoundException` を投げる。ないときに足す動きはしない。もう全部の列が同じ行が入っていれば、元の集合をそのまま返す。

```csharp
var changed=lines.Replace(new(20,5));   // 商品20の数量が5になる
lines.Replace(new(99,1));               // KeyNotFoundException
```

### `Remove`

```csharp
public FieldSet<TKey,T> Remove(TKey key)
```

キーが `key` の行を除いた集合を返す。元の集合は変わらない。キーがなければ、元の集合をそのまま返す。最後の1件を除くと、初期値と同じ0件の集合になる。

```csharp
var removed=lines.Remove(10);   // 商品20だけが残る
var same=lines.Remove(99);      // 商品99はないので、lines と同じ2件
```

### `Equals`、`==`、`!=`、`GetHashCode`

```csharp
public bool Equals(FieldSet<TKey,T> other)
public override bool Equals([NotNullWhen(true)]object? obj)
public static bool operator==(FieldSet<TKey,T> left,FieldSet<TKey,T> right)
public static bool operator!=(FieldSet<TKey,T> left,FieldSet<TKey,T> right)
public override int GetHashCode()
```

キーだけでなく、行の全部の列を比べる。足した順番は関係ない。中身が全部同じ集合は等しく、ハッシュ値も同じになる。

```csharp
FieldSet<int,Line> reversed=[new(10,1),new(20,3)];
Console.WriteLine(lines==reversed);                     // True
Console.WriteLine(lines==lines.Replace(new(20,4)));     // False
```

### `GetEnumerator`

```csharp
public Enumerator GetEnumerator()
```

`foreach` が使う。行を保存した順に1件ずつ返す。`Enumerator` は構造体なので、`FieldSet` の変数をそのまま `foreach` に書けば、列挙のためのオブジェクトを作らない。ただし、文字列、配列、クラスを持つ行では、行を読むたびにそれらを新しく作る。`Enumerator` のメンバーは、次の行へ進む `MoveNext()` と、今の行を返す `Current` の2つ。

集合をインターフェースの変数に入れてから列挙した場合や、LINQ に渡した場合は、この構造体ではなく、オブジェクトを作る普通の列挙になる。

### 部分集合などの比較

片方がもう片方に全部含まれるか、重なりがあるか、といった比較は、`FieldSet` の変数から直接は呼べない。`ISet<T>` が持っている処理をそのまま使うので、いったんインターフェースの変数に入れる。

`Seamless.Collections.ISet<T>` は、.NET の `System.Collections.Generic.IReadOnlySet<T>` を引き継いでいる。両方の名前空間を `using` していると `ISet` だけでは区別がつかないので、`IReadOnlySet<T>` に入れるのが簡単。

```csharp
FieldSet<int> small=[1,2];
FieldSet<int> large=[1,2,3];
IReadOnlySet<int> view=small;
Console.WriteLine(view.IsSubsetOf([1,2,3]));               // True
Console.WriteLine(view.IsSubsetOf(large.AsEnumerable()));  // True
Console.WriteLine(view.SetEquals(large.AsEnumerable()));   // False
```

相手も `FieldSet` のときは、例のように `AsEnumerable()` を付ける。付けないとコンパイルエラーになる。「順番に意味がない集まり」が、順番のある普通の並びとして黙って扱われるのを、解析器が防いでいるため。

| メソッド | true になるとき |
| --- | --- |
| `IsSubsetOf(other)` | この集合の全部が `other` にある |
| `IsProperSubsetOf(other)` | この集合の全部が `other` にあり、`other` のほうが多い |
| `IsSupersetOf(other)` | `other` の全部がこの集合にある |
| `IsProperSupersetOf(other)` | `other` の全部がこの集合にあり、この集合のほうが多い |
| `Overlaps(other)` | 両方にあるものが1つ以上ある |
| `SetEquals(other)` | 中身が全部同じ |

どれも、`other` が null なら `ArgumentNullException` になる。行の集まりでは、キーだけでなく行の全部の列で比べる。2つの `FieldSet` が等しいかだけなら、`==` のほうが簡単で、インターフェースに入れる必要もない。

配列やクラスを持つ行、独自の `Equals` を書いた行で比べるときは、相手も `FieldSet` にしてから渡す。相手がただの配列や `List<T>` だと、比較の一部で行の型の `Equals` が使われる。配列の `Equals` は、中身が同じでも別の配列なら false なので、期待した結果にならないことがある。

## 4. `FieldSet<T>` と、作る入口の `FieldSet`

### `FieldSet<T>`

```csharp
public readonly partial struct FieldSet<T>:ISet<T>,IEquatable<FieldSet<T>>
```

値そのものがキーになる集合。キーとほかの列の区別がないので、`ContainsKey`、`TryGetValue`、`Replace` はない。同じ値を足すことは中身の食い違いにならないので、`Add` が `PrimaryKeyViolationException` を投げることもない。

| メンバー | 動き |
| --- | --- |
| `public int Count{get;}` | 件数を返す。初期値なら0 |
| `public bool Contains(T item)` | `item` があれば true |
| `public FieldSet<T> Add(T item)` | `item` を足した集合を返す。もうあれば、元の集合をそのまま返す |
| `public FieldSet<T> Remove(T item)` | `item` を除いた集合を返す。なければ、元の集合をそのまま返す。最後の1つを除くと、初期値と同じになる |
| `Equals`、`==`、`!=`、`GetHashCode` | 中身が全部同じかを比べる。足した順番は関係ない |
| `public Enumerator GetEnumerator()` | 値を保存した順に返す構造体。`FieldSet<TKey,T>` のものと同じ使い方 |

部分集合などの比較も、`FieldSet<TKey,T>` と同じ書き方で使える。

```csharp
FieldSet<string> tags=["急ぎ","贈り物"];
Console.WriteLine(tags.Contains("急ぎ"));   // True
tags=tags.Add("割れ物");                    // 3件
tags=tags.Add("急ぎ");                      // もうあるので3件のまま
tags=tags.Remove("贈り物");                 // 2件
```

### `FieldSet.Create`

```csharp
public static class FieldSet{
    public static FieldSet<TKey,T> Create<TKey,T>(ReadOnlySpan<T> items) where T:IRecord<TKey>
    public static FieldSet<T> Create<T>(ReadOnlySpan<T> items)
}
```

`items` の全部を入れた集合を返す。並べる順番は自由で、並べ替えは `Create` がする。`items` が空なら、初期値と同じ0件の集合を返す。

同じ値や、全部の列が同じ行が重なっていれば、1つにまとめる。行の集まりで、キーが同じなのにほかの列が違う行があれば、`Add` と同じ `PrimaryKeyViolationException` を投げる。

コレクション式 `[a,b,c]` は、コンパイラーがこのメソッドの呼び出しに直す。ふだんはコレクション式で書けばよい。もう `Span` や配列に値がそろっているときは、直接呼んでもよい。

```csharp
FieldSet<int,Line> a=[new(20,3),new(10,1),new(20,3)];   // 同じ行は1つになり、2件
FieldSet<int,Line> b=[];                                // 0件。default と同じ
Line[] rows=[new(20,3),new(10,1)];
var c=FieldSet.Create<int,Line>(rows);                  // 2件
```

行の集まりを直接作るときは、例のように型引数を2つとも書く。`FieldSet.Create(rows)` と書くと、値そのものをキーにするほうが選ばれて、`FieldSet<Line>` になる。コンパイルエラーにはならず、行の全部の列がキーになるので、同じ商品番号で数量が違う2行も、両方入る。

## 5. 列挙の順番

### 数の順ではない

集合は、キーをバイトに書き出し、そのバイトを先頭から比べた順に並んでいる。`foreach` でもその順に出る。整数は小さい桁のバイトから先に書くので、**数の大小とは順番が違う。**

1、2、256 を入れた場合で説明する。4バイトの整数で書くと、次のようになる。

| 数 | 書き出したバイト |
| --- | --- |
| 1 | `01 00 00 00` |
| 2 | `02 00 00 00` |
| 256 | `00 01 00 00` |

先頭のバイトが一番小さいのは 256 なので、256、1、2 の順に出る。

```csharp
FieldSet<int> numbers=[1,2,256];
foreach(var x in numbers){
    Console.WriteLine(x);   // 256、1、2 の順
}
```

255 までの正の整数だけで試すと、たまたま数の順に見える。それを当てにしない。

小数も数の順ではない。`double` の 0.5、1、2 を入れると、2、0.5、1 の順に出る。`decimal` や日時も、大小や時刻の順になるとは限らない。

文字列は、UTF-8 に直したバイトを先頭から比べた順に並ぶ。片方がもう片方の始まりと同じなら、短いほうが先になる。「a」「ab」「b」なら、この順に出る。英語の大文字は小文字より先になり、日本語も、五十音の順や辞書の順になるとは限らない。

配列やクラスのキーは、中身を書き出したバイトを先頭から比べた順に並ぶ。

キーが複数の列でできているときは、キーの型に書いた順に1列ずつ比べる。最初の列が同じ行どうしだけ、次の列で比べる。

同じ中身なら、出てくる順番はいつも同じになる。足した順番では変わらない。

### 順番どおりに出したいとき

`AsEnumerable()` を付けてから、`OrderBy` で並べる。

```csharp
foreach(var x in order.Lines.AsEnumerable().OrderBy(static x=>x.Item)){
    Console.WriteLine($"{x.Item}: {x.Amount}");   // 商品番号の小さい順
}
```

### 解析器のエラーと直し方

`FieldSet` は、`Seamless.Collections.ISet<T>` を実装している。この印の付いた型は「順番に意味がない集まり」として扱われる。順番に頼る書き方をすると、Seamless の解析器がコンパイルエラーにする。エラーは2種類ある。

**順番に頼る LINQ を直接呼んだとき（SEAMLINQ001）。** `First`、`Last`、`Take`、`Skip`、`ElementAt`、`Reverse`、`Zip`、`SequenceEqual`、`Concat` などと、番号を受け取る `Select` や `Where` が当たる。並べ替えの `OrderBy` も、名前が `Order` で始まるのでエラーになる。間に `Where` や `Select` をはさんでも、元が `FieldSet` ならエラーのまま。

`Any`、`Sum`、`MinBy`、`Single`、`ToArray` と、番号を受け取らない `Where` や `Select` は、そのまま使える。

```csharp
var total=order.Lines.Sum(static x=>x.Amount);                                    // そのまま使える
var smallest=order.Lines.MinBy(static x=>x.Item);                                 // 商品番号が一番小さい行。そのまま使える
//var wrong=order.Lines.OrderBy(static x=>x.Item).ToArray();                      // エラー SEAMLINQ001
var sorted=order.Lines.AsEnumerable().OrderBy(static x=>x.Item).ToArray();        // 正しい
//var wrong2=order.Lines.Where(static x=>x.Amount>1).First();                     // エラー SEAMLINQ001
var first=order.Lines.AsEnumerable().Where(static x=>x.Amount>1).OrderBy(static x=>x.Item).First();   // 正しい
```

**ほかのメソッドへ渡して、「順番に意味がない」という印が消えるとき（SEAMLINQ002）。** 引数の型が `IEnumerable<T>` や `object` のメソッドに、`FieldSet` をそのまま渡すと起きる。`string.Join` や、部分集合の比較の相手に渡すときがこれに当たる。引数の型が `FieldSet` や `Seamless.Collections.ISet<T>` ならエラーにならない。`IEnumerable<T>` 型のプロパティへ代入したり、`IEnumerable<T>` を返すメソッドから返したりするときも、同じエラーになる。

```csharp
//var wrong=string.Join(",",order.Tags);              // エラー SEAMLINQ002
var text=string.Join(",",order.Tags.AsEnumerable());   // 正しい
```

どちらのエラーも、`AsEnumerable()` を付けるか、`(IEnumerable<Line>)order.Lines` のように明示的に型を変えると消える。これは「今の順番のままでよい」と自分で認める印で、並べ替えはしない。付けただけでは、数の順にはならない。

## 6. 等しさと、値をそろえる決まり

### 等しさはバイトで決まる

2つの集合が等しいのは、保存用のバイトが全部同じとき。`Contains` や `Add` が「同じ行がある」と判断するときも、行を書き出したバイトで比べる。

- 足した順番や、途中で足したり除いたりした経緯は関係ない。最後の中身が同じなら等しい。
- 列のうち1つでも違えば、キーが同じでも等しくない。
- 文字列は、大文字と小文字、全角と半角を区別する。見た目が同じでも、文字の並びが違えば違う文字列になる。
- 空の文字列や空の配列と、null は区別する。
- 配列やクラスは、同じオブジェクトかどうかではなく、中身で比べる。
- 初期値、空のコレクション式、最後の1件を除いた後の集合は、どれも等しい。
- 等しい集合は、`GetHashCode` も同じ値になる。

**行の型に独自の `Equals` を書いていても、使わない。** たとえば、大文字と小文字を区別しない `Equals` を書いた型でも、`FieldSet` の中では「A」と「a」は違う行になる。区別したくないなら、足す前に自分で小文字などにそろえる。

集合を持つレコードを `record struct` か `sealed record` にしておけば、レコードどうしの `==` は、集合の中身も含めて正しく働く。保存先の `Set` に同じ注文をもう一度足したときも、明細を作った順番に関係なく「同じ行」と判定される。

### 保存する前に、値を決まった形にそろえる

小数や日時には、等しいのにバイトが違う値がある。そのまま保存すると、同じ中身なら同じバイトになるという約束を守れない。そこで `FieldSet` は、値を決まった1つの形にそろえてから書く。探すときに渡したキーや行も、同じ形にそろえてから比べる。

**読み戻した値は、足したときの値そのものではなく、そろえた後の値になる。**

| 型 | そろえ方 | 例 |
| --- | --- | --- |
| `decimal` | 小数点より後ろの、末尾の0を除く | 1.00 を足すと、1 で返る |
| `float`、`double`、`Half` | -0.0 を 0.0 にする。数でない値の `NaN` は、1つの形にまとめる | -0.0 を足すと、0.0 で返る |
| `DateTime` | 年月日と時刻は変えずに、種類を UTC にする | ローカル時刻の9時を足すと、UTC の9時で返る |
| `DateTimeOffset` | 同じ瞬間のまま、時差を0に直す | 時差が9時間の9時を足すと、時差0の0時で返る |
| `int?` のような null になる値の型 | null でなければ、中の値を上の決まりでそろえる | `1.00m` を入れた `decimal?` は、1 で返る |

配列、クラス、構造体の中にある値も、同じようにそろえる。渡した配列やオブジェクトそのものは書き換えない。

```csharp
FieldSet<decimal> prices=[1.00m,1.0m,1m];
Console.WriteLine(prices.Count);               // 1。3つとも同じ値
foreach(var x in prices){
    Console.WriteLine(x);                      // 1。1.00 には戻らない
}
Console.WriteLine(prices.Contains(1.000m));    // True
FieldSet<double> numbers=[0.0,-0.0,double.NaN];
Console.WriteLine(numbers.Count);              // 2。0.0 と -0.0 は同じ値
Console.WriteLine(numbers.Contains(double.NaN));   // True。NaN も探せる
```

気を付ける点は次のとおり。

- **`decimal` の桁数は残らない。** 「1.00」と画面に出したいなら、出すときに `ToString("F2")` のように桁数を決めるか、桁数を別の列に持つ。
- **`DateTime` の種類は残らない。** ローカル時刻として足した値も、種類が UTC の値で返る。時刻は換算しない。返った値に `ToLocalTime()` を使うと、もともとローカル時刻だった値がさらに時差の分だけずれる。瞬間を正しく残したいなら、足す前に `ToUniversalTime()` で UTC に直しておくか、`DateTimeOffset` を使う。
- **`DateTimeOffset` の時差は残らない。** 瞬間は正しく残る。元の時差も要るなら、別の列に持つ。

```csharp
FieldSet<DateTime> times=[new(2026,12,26,9,0,0,DateTimeKind.Local)];
foreach(var x in times){
    Console.WriteLine($"{x.Hour} {x.Kind}");   // 9 Utc
}
FieldSet<DateTimeOffset> moments=[new(2026,12,26,9,0,0,TimeSpan.FromHours(9))];
foreach(var x in moments){
    Console.WriteLine($"{x.Hour} {x.Offset}"); // 0 00:00:00
}
```

## 7. 使える型と使えない型

キーにも、ほかの列にも、同じ型を使える。小数もキーにできる。

### 使える型

| 種類 | 使える型 |
| --- | --- |
| 数と文字 | `Int128` や `nint` を含む整数、`float`、`double`、`Half`、`decimal`、`bool`、`char`、列挙型 |
| 日時など | `DateTime`、`DateTimeOffset`、`DateOnly`、`TimeOnly`、`TimeSpan`、`Guid` |
| null になる値の型 | `int?`、`decimal?` など |
| 文字列 | `string` |
| 配列 | 要素が使える型の、1次元の配列。`byte[]`、`string[]` など |
| クラス | `sealed` を付けた、自分で書いたクラスと `sealed record`。継承元も含めて、全部のフィールドが使える型のもの。.NET が用意しているクラスを継いでいないもの |
| 構造体 | フィールドが全部使える型の構造体。固定長バッファーと、`[InlineArray]` を付けた型も使える。フィールドの場所を指定して重ねるときは、次の「使えない型」の決まりがある |

`FieldSet` そのものも、行の列にできる。注文の明細の中に、さらに付箋の集合を持たせるような入れ子ができる。

```csharp
// 小数、日時、配列を持つ行
public readonly record struct Reading(DateTime At,double Value,string?[]? Notes):IRecord<DateTime>{
    public DateTime Key{get=>this.At;init=>this.At=value;}
}
// クラスの行。sealed が要る
public sealed record Product(int Key,string Name,decimal Price):IRecord<int>;
// 集合を持つ行
public readonly record struct Part(int Key,FieldSet<string> Labels):IRecord<int>;
```

```csharp
FieldSet<DateTime,Reading> readings=[new(new(2026,12,26),1.5,["朝",null])];
FieldSet<int,Product> products=[new(1,"鉛筆",120.00m)];
FieldSet<int,Part> parts=[new(1,["赤","小"])];
```

読み戻すたびに、配列とクラスは新しく作られる。返ってきた配列を書き換えても、集合の中身は変わらない。また、配列を持つ `record struct` どうしを `==` で比べると、C# の決まりで配列は同じオブジェクトかどうかだけを見る。読み戻した行と元の行を比べたいときは、`==` ではなく集合の `Contains` を使う。

### 使えない型

中身だけではバイトが1通りに決まらない型と、読み戻すときに元の形が分からなくなる型は使えない。

| 使えない型 | 理由 |
| --- | --- |
| `sealed` でないクラスや `record` | 派生した型の値が入ると、増えた分の列が消えてしまう |
| `object`、インターフェース、デリゲート | 実際に何が入っているか、型だけでは分からない |
| `List<T>`、`Dictionary<TKey,TValue>`、`Uri` など、.NET が用意している `string` 以外のクラス | 同じ中身でも、内部の状態が違うことがある。`List<T>` の代わりには配列を使う |
| `List<int>` のような、.NET が用意しているクラスを継いだクラス | 継いだ部分に、同じ中身でも違う内部の状態がある |
| ポインター | 保存しても意味のない、メモリの中の場所を指している |
| `int[,]` のような多次元の配列 | 1次元の配列だけに対応している |
| 自分と同じ型を中に含む、循環した型 | どこまでたどれば終わるかが、型から決まらない |
| 要素が小数の `Vector64<T>`、`Vector128<T>`、`Vector256<T>`、`Vector512<T>`、`Vector<T>` | 中の小数が見えないので、-0.0 や `NaN` をそろえられない |
| フィールドを同じ場所に重ねて置き、その中に文字列、配列、クラスや、それらを持つ構造体がある型 | 書き出して読み戻すときに、同じ場所を違う中身として読むことになり、メモリが壊れるかもしれない。`string` と `string` のように同じ型どうしでも使えない |
| フィールドを同じ場所に重ねて置き、どれか1つでも値をそろえる必要がある型 | 片方をそろえると、重なったもう片方の値が変わってしまう |
| 中に持つ型が多すぎる型 | 次の段落の上限を超える。型引数が膨らみ続けて終わらない型も、これに当たる |

`[FieldOffset]` で場所を指定していても、重なっていなければ使える。`long` と `int` のように、値をそろえる必要のない型どうしは、重なっていても使える。

型の中をたどって調べる構造体とクラスは、255種類までにできる。同じ型は1回だけ数える。整数などの基本の型、列挙型、`string`、配列そのものは数えない。`decimal` や日時は構造体なので数える。行の型も1つに数え、キーの型と行の型は別々に数える。`FieldSet<T>` では、中で値を包む型が1つ増えるので、254種類までになる。

`record` は、書かなければ `sealed` にならない。行や列に使う `record` には必ず `sealed` を付ける。`record struct` は派生できないので、付けなくてよい。

### キーの決まり

キーは、行の列をそのまま使う。`Key` は、列の値を返し、受け取った値を列に入れるだけにする。列から計算して作るキーや、行の1つの列を2か所で使うキーは使えない。

```csharp
// 使える。Key は Item をそのまま使う
public readonly record struct Line(int Item,int Amount):IRecord<int>{
    public int Key{get=>this.Item;init=>this.Item=value;}
}
// 使える。キーが2つの列でできている
public readonly record struct StockKey(string Warehouse,int Item);
public readonly record struct Stock(StockKey Key,int Amount):IRecord<StockKey>;
// 使えない。Key を計算で作っている
public readonly record struct Halved(int Item,int Amount):IRecord<int>{
    public int Key{get=>this.Item/2;init=>this.Item=value*2;}
}
```

### null の扱い

キーでない列と、配列の要素は、null でもよい。読み戻すと null は null のまま戻り、空の文字列や空の配列とは区別される。

次の場所の null は `ArgumentException` になる。

- キーそのものが、文字列、配列、クラスで、null のとき。`FieldSet<string>` に入れる null の文字列も、これに当たる。
- キーの中の列が、文字列、配列、クラスで、null のとき。
- 行の型がクラスで、行そのものが null のとき。

足すときだけでなく、`Contains`、`ContainsKey`、`TryGetValue`、`Remove` に渡したときも同じ例外になる。

`int?` のような null になる値の型は、キーでも null を使える。null も1つの値として扱うので、キーが null の行は1つだけ入る。

```csharp
FieldSet<int?> ids=[1,null,null];
Console.WriteLine(ids.Count);            // 2
Console.WriteLine(ids.Contains(null));   // True
FieldSet<string> tags=["a"];
tags.Add(null!);                         // ArgumentException
```

### 直せない文字列

文字列は UTF-8 に直して保存する。絵文字などは、.NET の中では2つの `char` の組で表される。その片方だけが残った文字列は UTF-8 に直せないので、`EncoderFallbackException` になる。これは `ArgumentException` の一種。文字列を `Substring` などで組の途中から切ると起きる。

別の文字に置き換えて保存することはしない。違う文字列が同じバイトになってしまうから。

```csharp
FieldSet<string> words=["a"];
words.Add("😀"[..1]);   // EncoderFallbackException
```

### コンパイルエラーと、実行時の例外

使えない型は、できるだけコンパイルのときに止める。エラーの番号は SEAMFIELD001 の1つだけ。エラーの文には、どの列のどの型が使えないかと、`sealed` でないなどの理由が出る。使えない列が複数あれば、1つのエラーにまとめて並べる。たとえば `object` の列 `Tag` を持つ行では、次の文になる。このエラーは、警告を抑える指定では消せない。

```text
FieldSet に使用できない型があります（要素の列 Tag の型 object：中身の型が決まらない）。使用できるのは、中身だけでバイトが1通りに決まる型です
```

コンパイルのときに分からなかったものは、実行時に `NotSupportedException` になる。主に次の3つ。

- 自分で書いた汎用のメソッドの中で、`FieldSet<T>` のように型引数のまま使った。`T` に何が入るかは、呼ばれるまで決まらない。
- キーを計算で作っていて、行の列をそのまま使っていない。
- 参照している別のアセンブリの型で、コンパイラーから中のフィールドや場所の指定が見えない。

`NotSupportedException` は、集合を作る、足す、探す、読み戻す、のどれかを最初にしたときに出る。変数を宣言しただけの0件の集合で、件数を見たり、比べたり、列挙したりしても出ない。

値や操作が原因の例外は、次のとおり。

| 例外 | 起きるとき |
| --- | --- |
| `Seamless.Database.PrimaryKeyViolationException` | 同じキーで、ほかの列が違う行を、足したか、まとめて作ろうとした |
| `KeyNotFoundException` | `Replace` に渡した行のキーがない |
| `ArgumentException` | 足す、または探す行やキーで、キーになる文字列、配列、クラスが null。または、クラスの行そのものが null |
| `EncoderFallbackException` | 足す、または探す行やキーに、UTF-8 に直せない文字列がある |
| `InvalidDataException` | 保存したバイトが壊れていて、件数と長さが合わない。または、先頭の形の番号が違う。読み戻すときに出る |

読み戻すときの検査は、形の番号と、件数と長さが合うかだけを見る。行が正しい順に並んでいるかまでは調べない。件数と全体の長さが合ったまま中身だけが壊れた場合は、読み戻すときには見つけられない。後で探したり列挙したりしたときに、間違った結果や、表にない例外になることがある。

## 8. 保存できる場所

| 場所 | 使えるか |
| --- | --- |
| メモリとファイルを行き来するコレクション（`Seamless.Collections.Partitioned`） | 使える。フィールドとして保存し、読み戻せる |
| 独自の保存先（`Seamless.Collections.Partitioned`） | 使える。集合のフィールドだけを書き換える更新もできる |
| DB の表の列 | 使える。メモリに置く DB と、ファイルに置く DB のどちらでもよい。`DatabaseRecordSerialization` で選ぶ書き出し方は、どれでもよい |
| クライアントへの通信 | 使えない。受け取る側の検査が、型引数のある型を断り、`NotSupportedException` になる |
| SQL | 使えない。`FieldSet` に当たる SQL の型がない |

クライアントへ明細を送りたいときは、配列にしたフィールドを持つ、通信用の別の型に詰め替える。

独自の保存先で、明細のフィールドだけを書き換える例。列を選ぶ式では `(object)` を付ける。付けないと、集合が黙って `object` に変わり、「順番に意味がない」という印が消えるので、SEAMLINQ002 のエラーになる。

```csharp
using var store=Store.CreateTemporary();
using var data=store.CreatePartitionedSet<int,Order>();
using var orders=data.Create();
orders.Add(order);
var columns=Seamless.Collections.Partitioned.Set<int,Order>.Columns(static x=>(object)x.Lines);
orders.Update(order with{Lines=order.Lines.Add(new(40,1))},columns);
```

DB の表では、表の型の列として宣言する。

```csharp
public partial struct Orders{
    [Key]public partial int Id{get;init;}
    public partial string Customer{get;init;}
    public partial FieldSet<int,Line> Lines{get;init;}
    public partial FieldSet<string> Tags{get;init;}
}
```

## 9. 保存形式

ふつうに使うだけなら、この章は読まなくてよい。保存したデータを調べるときや、量を見積もるときのために書く。

集合は、1つのバイトの並びとして保存する。0件の集合は、バイトの並びを持たない（null）。整数は、件数や長さも含めて、すべて小さい桁のバイトから書く。どの値も、決まった形にそろえた後のものを書く。例のバイトは16進数で書いてある。

フィールドとして書くときは、このバイトの並びの前に、MemoryPack が5バイトを付ける。内訳は、列の数を表す1バイトと、バイトの並びの長さを表す4バイト。0件の集合も、この5バイトだけは書く。これとは別に、保存先が長さの記録を付けることがある。

### 長さが決まった要素

文字列、配列、クラスを1つも含まない型は、どの行も同じ長さになる。先頭に形の番号を1バイト、次に件数を4バイトで書き、その後ろに行をすき間なく続ける。形の番号は今は1で、書き方を変えたときに増やす。違う番号のバイトは読まない。何番目の行も、掛け算だけで場所が分かる。

`Line` の行を2つ、商品20を3個と商品10を1個入れた集合は、21バイトになる。

```text
01                          形の番号は1
02 00 00 00                 件数は2
0A 00 00 00 01 00 00 00     商品10、数量1
14 00 00 00 03 00 00 00     商品20、数量3
```

行の中は、メモリに置いたときと同じ並びにする。型によっては、列と列の間に使わないバイトができる。そこには必ず0を書くので、同じ値がいつも同じバイトになる。たとえば、`byte` の列の次に `int` の列がある行 `(1,2)` は、間に3バイトの0が入って、8バイトになる。

```text
01 00 00 00 02 00 00 00     1バイトの1、使わない3バイト、4バイトの2
```

### 文字列だけの集合

`FieldSet<string>` は、文字列ごとに長さが違うので、件数の後ろに、それぞれの文字列がどこで終わるかを4バイトずつ書く。終わりの場所は、文字列の部分の先頭から数えたバイト数。その後ろに、UTF-8 の文字列を続ける。

「ab」と「a」を入れた集合は、16バイトになる。短い「a」が先に並ぶ。

```text
01              形の番号は1
02 00 00 00     件数は2
01 00 00 00     1つ目は、1バイト目まで
03 00 00 00     2つ目は、3バイト目まで
61              「a」
61 62           「ab」
```

### 文字列、配列、クラスを持つ行

形の番号、件数、行ごとの終わりの場所を書くところまでは、文字列だけの集合と同じ。それぞれの行の中は、次の順に書く。

1. 長さが決まった列。列と列の間に、すき間は作らない。並べる順番は宣言した順で、継承元の列が先になる。メモリの中では .NET が列を並べ替えることがあるが、保存の順番には影響しない。たとえば `byte`、`int`、`string` の順に書いた型では、`byte` が先、`int` が後になる。
2. 文字列、配列、クラスの列ごとに、中身の長さを4バイトずつ。null なら -1、空の文字列なら 0 を書く。
3. それぞれの中身を、続けて書く。

次の行を1つだけ入れた集合で説明する。番号が1、本文が「a」、メモが null で、全部で22バイトになる。

```csharp
public readonly record struct Note(int Id,string Text,string? Memo):IRecord<int>{
    public int Key{get=>this.Id;init=>this.Id=value;}
}
FieldSet<int,Note> notes=[new(1,"a",null)];
```

```text
01              形の番号は1
01 00 00 00     件数は1
0D 00 00 00     1つ目の行は、13バイト目まで
01 00 00 00     番号は1
01 00 00 00     本文は1バイト
FF FF FF FF     メモは null
61              本文の「a」
```

中身の書き方は、型で決まる。

- **文字列**は、UTF-8 の文字。
- **クラス**は、上で説明した行の中と同じ並び。長さが決まった列、残りの列ごとの長さ、中身の順に書く。
- **長さが決まった要素の配列**は、要素をすき間なく続ける。`byte[]` なら、そのままのバイトになる。
- **長さが変わる要素の配列**は、要素の数、要素ごとの終わりの場所、要素の順に書く。集合と違い、形の番号は付けず、並べ替えも、重複を除くこともしない。要素が文字列や配列やクラスそのものなら、要素ごとに長さと中身を書き、null の要素は長さを -1 にする。

たとえば、`byte[]` の列に `[5,6]` が入っていれば、長さに2、中身に `05 06` を書く。`string[]` の列に「ab」と null が入っていれば、中身は次の22バイトになり、長さには22を書く。

```text
02 00 00 00           要素は2つ
06 00 00 00           1つ目は、6バイト目まで
0A 00 00 00           2つ目は、10バイト目まで
02 00 00 00 61 62     長さ2と「ab」
FF FF FF FF           null
```

## 10. 性能について言えること

作り方から言えることと、測った結果を書く。

- **探す**ときは、並んだ行を半分ずつに絞る二分探索をする。集合の全体を行の配列には戻さず、キーのバイトだけを比べ、見つけた1行だけを値にする。
- **足す、置き換える、除く**ときは、1回ごとに集合の全体を新しいバイトの並びへ写す。ほかの行を値に戻したり、書き直したりはしない。中身が変わらないときは写さず、元の集合をそのまま返す。
- **まとめて足す**ときは、コレクション式で1回で作る。1行ずつ `Add` を繰り返すと、そのたびに全体を写す。

```csharp
Line[] news=[new(40,1),new(50,2),new(60,1)];
// よい書き方。集合を1回だけ作る
order=order with{Lines=[..order.Lines,..news]};
// 避ける書き方。1行ごとに全体を写す
foreach(var x in news){
    order=order with{Lines=order.Lines.Add(x)};
}
```

- **値をそろえる**処理は、小数や日時のように、そろえる物がある型だけで動く。整数や文字列だけの行では呼ばない。
- 集合を1件だけ変えても、保存先では集合のフィールドの全体を書き直す。

明細を別の表に分けた場合と比べた値（2026-12-27、1スレッド、メモリに収まる、負荷のある機械。比は「`FieldSet`÷別の表」で、小さいほど `FieldSet` が速い。値は独自の保存先と、当時あった Tsavorite 版の幅。丸読みの別の表は、速い方の引き方）:

| 行と件数 | 親1件の丸読み | 子1件の検索 | 子1件の変更 |
| --- | ---: | ---: | ---: |
| 固定長 4件 | 0.33〜0.44 | 1.2 | 1.7〜1.9 |
| 固定長 64件 | 0.06〜0.19 | 1.1〜1.3 | 2.3〜2.4 |
| 固定長 256件 | 0.04〜0.13 | 1.8〜2.2 | 5.0〜5.8 |
| 文字列あり 4件 | 0.38〜0.52 | 1.5〜1.6 | 1.9〜2.2 |
| 文字列あり 16件 | 0.35〜0.65 | 1.4〜1.8 | 2.5〜2.9 |
| 文字列あり 64件 | 0.29〜0.57 | 2.0〜2.2 | 5.0〜5.9 |

全部の件数と条件は、[測定](../Benchmark/Experiments/FieldSetCounts/README.md)にある。
