using System;
using System.Buffers;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Seamless.Linq;
using Seamless.Execution;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
using SeamlessSet = Seamless.Collections;

namespace Seamless.Linq;

/// <summary>
/// 読取専用の集合<see cref="SeamlessSet.ISet{T}"/>を受け取り、結果も集合として返す演算。
/// 結果はコピーを作らず、中身を読んだ時点で元の集合から計算する式として表す。
/// <c>Select</c>・<c>SelectMany</c>・結合・結果を作る関数を渡す<c>GroupBy</c>・<c>Union</c>の結果は重複を除いて列挙する。
/// </summary>
/// <remarks>
/// 重複除去と<c>Join</c>の内側の索引はメモリ上の<see cref="System.Collections.Generic.HashSet{T}"/>で行い、
/// 等しさは<see cref="EqualityComparer{T}.Default"/>で判定する。大きな結果をディスクへ逃がす処理と、
/// DBの符号化に基づく等しさとはまだ接続していない（暫定）。FLinqが呼出元で展開する場合はこの実装を通らない。
/// 演算は、集合を受けて集合を返す意味が決まるもの(関係代数)だけを置く。並び順に依存する演算(First・Take・OrderBy など)と、
/// どの要素を残すかが並び順で変わる演算(DistinctBy・UnionBy)、畳み込みの順で結果が変わる演算(AggregateBy)は置かない。
/// 並び順のある列として扱うときは AsEnumerable() で明示的に外へ出る(解析器 SEAMLINQ001 の規則)。
/// 集合から1つの値を求める演算(Count・Contains・Any・Sum など)も置かない。ISet は Count プロパティと Contains を持ち、
/// それ以外は System.Linq と同じ答えになる。Set に置くと、FLinq が展開の対象を選ぶ判定(本体に System.Linq の呼び出しがあるか)から外れる。
/// Append・Prepend・Concat(解析器が並び順の演算として扱う)と、型引数を2つ取る Cast・OfType も置かない。
/// 演算の名前と引数の形は System.Linq.Enumerable と同じにする。FLinq は Set の呼び出しを同じ名前の System.Linq の演算へ書き換えて展開する(SetCallLowering)。
/// </remarks>
public static partial class Set {
    /// <summary>条件を満たす要素だけの部分集合。重複は元から存在しないため除去しない。</summary>
    public static SeamlessSet.ISet<TSource> Where<TSource>(this SeamlessSet.ISet<TSource> source,Func<TSource,bool> predicate) {
        RequireSet(source,nameof(source));
        ArgumentNullException.ThrowIfNull(predicate);
        return new WhereSet<TSource>(source,predicate);
    }

    /// <summary>各要素を写した集合。写した結果の重複は除く。</summary>
    public static SeamlessSet.ISet<TResult> Select<TSource, TResult>(this SeamlessSet.ISet<TSource> source,Func<TSource,TResult> selector) {
        RequireSet(source,nameof(source));
        ArgumentNullException.ThrowIfNull(selector);
        return new DistinctSequenceSet<TResult>(() => Project(source,selector));
    }

    /// <summary>各要素から得た列を平らにした集合。重複は除く。</summary>
    public static SeamlessSet.ISet<TResult> SelectMany<TSource, TResult>(this SeamlessSet.ISet<TSource> source,[UnorderedEnumerable]Func<TSource,IEnumerable<TResult>> selector) {
        RequireSet(source,nameof(source));
        ArgumentNullException.ThrowIfNull(selector);
        return new DistinctSequenceSet<TResult>(() => Flatten(source,selector));
    }

    /// <summary>各要素と、その要素から得た列の要素との組を写した集合。重複は除く。</summary>
    public static SeamlessSet.ISet<TResult> SelectMany<TSource, TCollection, TResult>(this SeamlessSet.ISet<TSource> source,[UnorderedEnumerable]Func<TSource,IEnumerable<TCollection>> collectionSelector,Func<TSource,TCollection,TResult> resultSelector) {
        RequireSet(source,nameof(source));
        ArgumentNullException.ThrowIfNull(collectionSelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return new DistinctSequenceSet<TResult>(() => Flatten(source,collectionSelector,resultSelector));
    }

    /// <summary>キーが等しい要素の組を写した集合。重複は除く。</summary>
    public static SeamlessSet.ISet<TResult> Join<TOuter, TInner, TKey, TResult>(this SeamlessSet.ISet<TOuter> outer,IEnumerable<TInner> inner,Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,Func<TOuter,TInner,TResult> resultSelector) {
        RequireSet(outer,nameof(outer));
        RequireSet(inner,nameof(inner));
        ArgumentNullException.ThrowIfNull(outerKeySelector);
        ArgumentNullException.ThrowIfNull(innerKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return new DistinctSequenceSet<TResult>(() => JoinRows(outer,inner,outerKeySelector,innerKeySelector,resultSelector));
    }

    /// <summary>既定の行の等価性で一意な二つの集合から、一致するキーを持つ行の組を返す。</summary>
    /// <remarks>SQL ビューの物理表同士の結合では、組の二要素で入力行が識別できるため、組全体の重複確認を省ける。</remarks>
    public static SeamlessSet.ISet<(TOuter,TInner)> JoinPairs<TOuter,TInner,TKey>(
        this SeamlessSet.ISet<TOuter> outer,SeamlessSet.ISet<TInner> inner,
        Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector) {
        RequireSet(outer,nameof(outer));
        RequireSet(inner,nameof(inner));
        ArgumentNullException.ThrowIfNull(outerKeySelector);
        ArgumentNullException.ThrowIfNull(innerKeySelector);
        return new JoinedPairsSet<(TOuter,TInner)>(
            () => JoinRows(outer,inner,outerKeySelector,innerKeySelector,static (left,right)=>(left,right)));
    }

    /// <summary>
    /// 左外部結合。外側の要素ごとに、キーが等しい内側の要素との組を写す。等しい内側の要素が無い外側の要素は、内側を既定値(参照型・Nullable なら null)にして写す。
    /// null のキーはどの要素とも結び付けない(System.Linq.Enumerable.LeftJoin と同じ)。結果の重複は除く。
    /// 内側を構造体のまま渡すと「対応が無い」が既定値の構造体になり区別できないので、構造体は Nullable にして渡す。
    /// </summary>
    /// <remarks>2026-11-15 利用者の承認(T-SQL 翻訳器の左外部結合。Document/refactoring-designs/20261115-T-SQL翻訳器.md)。</remarks>
    public static SeamlessSet.ISet<TResult> LeftJoin<TOuter, TInner, TKey, TResult>(this SeamlessSet.ISet<TOuter> outer,IEnumerable<TInner> inner,Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,Func<TOuter,TInner?,TResult> resultSelector) {
        RequireSet(outer,nameof(outer));
        RequireSet(inner,nameof(inner));
        ArgumentNullException.ThrowIfNull(outerKeySelector);
        ArgumentNullException.ThrowIfNull(innerKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return new DistinctSequenceSet<TResult>(() => LeftJoinRows(outer,inner,outerKeySelector,innerKeySelector,resultSelector));
    }

    /// <summary>行が一意な集合を左外部結合し、対応する右行がなければ null と組にして返す。</summary>
    /// <remarks>左右の入力行を保持するため、既定の行の等価性で一意な入力同士では組の再比較を省ける。</remarks>
    public static SeamlessSet.ISet<(TOuter,TInner?)> LeftJoinPairs<TOuter,TInner,TKey>(
        this SeamlessSet.ISet<TOuter> outer,SeamlessSet.ISet<TInner> inner,
        Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector) where TInner:struct{
        RequireSet(outer,nameof(outer));
        RequireSet(inner,nameof(inner));
        ArgumentNullException.ThrowIfNull(outerKeySelector);
        ArgumentNullException.ThrowIfNull(innerKeySelector);
        return new JoinedPairsSet<(TOuter,TInner?)>(() =>
            LeftJoinRows(outer,inner,outerKeySelector,innerKeySelector,
                static (left,right)=>(left,(TInner?)right),static left=>(left,(TInner?)null)));
    }

    /// <summary>
    /// 要素が1つだけの集合。元の集合が空でも1行を返す計算(GROUP BY の無い集約など)の起点に使う。
    /// </summary>
    /// <remarks>2026-11-15 利用者の承認(T-SQL 翻訳器の、GROUP BY の無い集約のビュー)。</remarks>
    public static SeamlessSet.ISet<T> Of<T>(T value) => new SingleSet<T>(value);

    /// <summary>どちらかに含まれる要素の集合。両方に含まれる要素は1回だけ列挙する。</summary>
    public static SeamlessSet.ISet<TSource> Union<TSource>(this SeamlessSet.ISet<TSource> first,SeamlessSet.ISet<TSource> second) {
        RequireSet(first,nameof(first));
        RequireSet(second,nameof(second));
        return new UnionSet<TSource>(first,second);
    }

    /// <summary>両方に含まれる要素の集合。</summary>
    public static SeamlessSet.ISet<TSource> Intersect<TSource>(this SeamlessSet.ISet<TSource> first,SeamlessSet.ISet<TSource> second) {
        RequireSet(first,nameof(first));
        RequireSet(second,nameof(second));
        return new FilteredSet<TSource>(first,second,keepContained: true);
    }

    /// <summary>1つ目にだけ含まれる要素の集合。</summary>
    public static SeamlessSet.ISet<TSource> Except<TSource>(this SeamlessSet.ISet<TSource> first,SeamlessSet.ISet<TSource> second) {
        RequireSet(first,nameof(first));
        RequireSet(second,nameof(second));
        return new FilteredSet<TSource>(first,second,keepContained: false);
    }

    /// <summary>集合は重複を持たないため、元の集合をそのまま返す。</summary>
    public static SeamlessSet.ISet<TSource> Distinct<TSource>(this SeamlessSet.ISet<TSource> source) {
        RequireSet(source,nameof(source));
        return source;
    }

    /// <summary>重なりうる行の並びから重なりを除いた集合。</summary>
    /// <remarks>
    /// 拡張メソッドにはしない。IEnumerable に .Distinct() と書いたときの意味(System.Linq)を変えないため。
    /// SQL の DISTINCT・UNION・GROUP BY を、IEnumerable を返すビューの行から ISet にするときに使う
    /// (Document/refactoring-designs/20261224-素直なCSharpへの変換.md の「行の重複と戻り値の型」)。
    /// </remarks>
    public static SeamlessSet.ISet<T> Distinct<T>([UnorderedEnumerable] IEnumerable<T> rows) {
        RequireSet(rows,nameof(rows));
        return new DistinctSequenceSet<T>(() => rows);
    }

    // 順序なし列を未注釈の ThrowIfNull(object) へ渡すと SEAMLINQ002 になるため、注釈付きの補助で検査する。
    private static void RequireSet<TSequence>([UnorderedEnumerable] TSequence? value,string name) where TSequence : class {
        if(value is null) {
            throw new ArgumentNullException(name);
        }
    }

    private static IEnumerable<TResult> Project<TSource, TResult>(SeamlessSet.ISet<TSource> source,Func<TSource,TResult> selector) {
        foreach(var item in source) {
            yield return selector(item);
        }
    }

    private static IEnumerable<TResult> Flatten<TSource, TResult>(SeamlessSet.ISet<TSource> source,Func<TSource,IEnumerable<TResult>> selector) {
        foreach(var item in source) {
            foreach(var result in selector(item)) {
                yield return result;
            }
        }
    }

    private static IEnumerable<TResult> Flatten<TSource, TCollection, TResult>(SeamlessSet.ISet<TSource> source,Func<TSource,IEnumerable<TCollection>> collectionSelector,Func<TSource,TCollection,TResult> resultSelector) {
        foreach(var item in source) {
            foreach(var element in collectionSelector(item)) {
                yield return resultSelector(item,element);
            }
        }
    }

    private static IEnumerable<TResult> JoinRows<TOuter, TInner, TKey, TResult>(SeamlessSet.ISet<TOuter> outer,IEnumerable<TInner> inner,Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,Func<TOuter,TInner,TResult> resultSelector) {
        // System.Linq.Enumerable.Join と同じく、null キーはどの行とも結び付けない。
        var lookup = new Dictionary<JoinKey<TKey>,List<TInner>>();
        foreach(var row in inner) {
            var key = innerKeySelector(row);
            if(key is null) {
                continue;
            }
            if(!lookup.TryGetValue(new(key),out var rows)) {
                rows=[];
                lookup.Add(new(key),rows);
            }
            rows.Add(row);
        }
        foreach(var item in outer) {
            var key = outerKeySelector(item);
            if(key is null||!lookup.TryGetValue(new(key),out var rows)) {
                continue;
            }
            foreach(var row in rows) {
                yield return resultSelector(item,row);
            }
        }
    }

    private static IEnumerable<TResult> LeftJoinRows<TOuter, TInner, TKey, TResult>(
        SeamlessSet.ISet<TOuter> outer,IEnumerable<TInner> inner,Func<TOuter,TKey> outerKeySelector,
        Func<TInner,TKey> innerKeySelector,Func<TOuter,TInner?,TResult> resultSelector,Func<TOuter,TResult>? noMatch=null) {
        var lookup = new Dictionary<JoinKey<TKey>,List<TInner>>();
        foreach(var row in inner) {
            var key = innerKeySelector(row);
            if(key is null) {
                continue;
            }
            if(!lookup.TryGetValue(new(key),out var rows)) {
                rows=[];
                lookup.Add(new(key),rows);
            }
            rows.Add(row);
        }
        foreach(var item in outer) {
            var key = outerKeySelector(item);
            if(key is null||!lookup.TryGetValue(new(key),out var rows)) {
                if(noMatch is null){yield return resultSelector(item,default);}
                else{yield return noMatch(item);}
                continue;
            }
            foreach(var row in rows) {
                yield return resultSelector(item,row);
            }
        }
    }

    // Dictionary のキーは null を許さない制約があるため、null を除いたキーを値型で包む。
    private readonly record struct JoinKey<TKey>(TKey Value);

    private abstract class ComputedSet<T>:SeamlessSet.ISet<T> {
        public int Count {
            get {
                var count = this.GetLongCount();
                return count>int.MaxValue ? throw new OverflowException("集合の要素数が Int32 の範囲を超えています。GetLongCount を使ってください。") : (int)count;
            }
        }

        public long GetLongCount() {
            long count = 0;
            using var enumerator = this.GetEnumerator();
            while(enumerator.MoveNext()) {
                count++;
            }
            return count;
        }

        public abstract bool Contains(T item);
        public abstract IEnumerator<T> GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();
    }

    private sealed class WhereSet<T>(SeamlessSet.ISet<T> source,Func<T,bool> predicate):ComputedSet<T> {
        public override bool Contains(T item) => source.Contains(item)&&predicate(item);

        public override IEnumerator<T> GetEnumerator() {
            foreach(var item in source) {
                if(predicate(item)) {
                    yield return item;
                }
            }
        }
    }

    /// <summary>生成SQLが等値と格納キーの対応を証明した左外部結合を、固定方式または校正費用で実行する。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static SeamlessSet.ISet<(TOuter,TInner?)> LeftJoinPairsWithPrimaryKey<TOuter,TInner,TKey,TValue>(
        [UnorderedEnumerable]SeamlessSet.ISet<TOuter> outer,SeamlessSet.ISet<TInner> inner,Func<TOuter,TValue?> outerKey,
        Func<TInner,TValue?> innerKey,Func<TValue,TKey> makeKey,string site)
        where TInner:struct where TKey:notnull where TValue:struct{
        RequireSet(outer,nameof(outer));
        RequireSet(inner,nameof(inner));
        ArgumentNullException.ThrowIfNull(outerKey);
        ArgumentNullException.ThrowIfNull(innerKey);
        ArgumentNullException.ThrowIfNull(makeKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(site);
        return new ImportedLeftJoinSet<TOuter,TInner,TKey,TValue>(outer,inner,outerKey,innerKey,makeKey,site);
    }

    private sealed class ImportedLeftJoinSet<TOuter,TInner,TKey,TValue>(
        [UnorderedEnumerable]SeamlessSet.ISet<TOuter> outer,SeamlessSet.ISet<TInner> inner,Func<TOuter,TValue?> outerKey,
        Func<TInner,TValue?> innerKey,Func<TValue,TKey> makeKey,string site)
        :ComputedSet<(TOuter,TInner?)>,取り込み結合の校正入力元
        where TInner:struct where TKey:notnull where TValue:struct{
        private readonly ReadOnlyTransactionCollection<TKey,TInner>? table=inner as ReadOnlyTransactionCollection<TKey,TInner>;
        private static readonly System.Reflection.Assembly queryAssembly=typeof(TInner).Assembly;

        TransactionScope? 取り込み結合の校正入力元.読取スコープ=>(this.table as 取り込み結合の校正入力元)?.読取スコープ;

        bool 取り込み結合の校正入力元.結合のストアを集める(HashSet<JoinStorageTableId> 表一覧)=>
            this.table is 取り込み結合の校正入力元 right&&outer is 取り込み結合の校正入力元 left&&ReferenceEquals(left.読取スコープ,right.読取スコープ)
            &&left.結合のストアを集める(表一覧)&&right.結合のストアを集める(表一覧);

        (long Rows,ulong Residency)? 取り込み結合の校正入力元.結合の入力条件を取得する(){
            if(this.table is not{SupportsCanonicalPrimaryKeyLookup:true} eligible
                ||outer is not 取り込み結合の校正入力元 left||!ReferenceEquals(left.読取スコープ,((取り込み結合の校正入力元)eligible).読取スコープ)
                ||left.結合の入力条件を取得する() is not{} workload
                ||((取り込み結合の校正入力元)eligible).結合の入力条件を取得する() is not{} right
                ||workload.Residency>(ulong.MaxValue>>2)){return null;}
            // 右キーが一意なら左の件数を維持する。メモリ条件は各入力の順序を含めて照合する。
            return (workload.Rows,(workload.Residency<<2)|right.Residency);
        }

        public override bool Contains((TOuter,TInner?) item){
            var comparer=EqualityComparer<(TOuter,TInner?)>.Default;
            foreach(var current in this.Read()){
                if(comparer.Equals(current,item)){return true;}
            }
            return false;
        }

        public override IEnumerator<(TOuter,TInner?)> GetEnumerator()=>this.Read().GetEnumerator();

        private IEnumerable<(TOuter,TInner?)> Read(){
            var route=this.table?.SelectImportedJoinRoute(site,queryAssembly,outer)
                ??ImportedJoinComparison.SelectRoute(site,null,false);
            if(this.table is not{} selected){QueryProfiler.RecordImportedJoinDecision(site,route);}
            else{selected.RecordImportedJoinRoute(site,queryAssembly,route);}
            if(route is ImportedJoinLookupRoute.PrimaryKey or ImportedJoinLookupRoute.PrimaryKeyPinned
                or ImportedJoinLookupRoute.PrimaryKeyCalibrated){
                foreach(var left in outer){
                    TInner? right=null;
                    if(outerKey(left) is{} key&&this.table!.TryGetValue(makeKey(key),out var row)){right=row;}
                    yield return (left,right);
                }
                yield break;
            }
            foreach(var row in LeftJoinRows(outer,inner,outerKey,innerKey,
                static (left,right)=>(left,(TInner?)right),static left=>(left,(TInner?)null))){
                yield return row;
            }
        }
    }

    private sealed class JoinedPairsSet<T>([UnorderedEnumerable]Func<IEnumerable<T>> sequence):ComputedSet<T> {
        public override bool Contains(T item) {
            using var rows=this.GetEnumerator();
            var comparer=EqualityComparer<T>.Default;
            while(rows.MoveNext()){
                if(comparer.Equals(rows.Current,item)){return true;}
            }
            return false;
        }

        public override IEnumerator<T> GetEnumerator() => sequence().GetEnumerator();
    }

    private sealed class DistinctSequenceSet<T>([UnorderedEnumerable]Func<IEnumerable<T>> sequence):ComputedSet<T> {
        public override bool Contains(T item) {
            var comparer = EqualityComparer<T>.Default;
            foreach(var candidate in sequence()) {
                if(comparer.Equals(candidate,item)) {
                    return true;
                }
            }
            return false;
        }

        public override IEnumerator<T> GetEnumerator() {
            var seen = new System.Collections.Generic.HashSet<T>();
            foreach(var item in sequence()) {
                if(seen.Add(item)) {
                    yield return item;
                }
            }
        }
    }

    private sealed class SingleSet<T>(T value):ComputedSet<T> {
        public override bool Contains(T item) => EqualityComparer<T>.Default.Equals(value,item);

        public override IEnumerator<T> GetEnumerator() {
            yield return value;
        }
    }

    private sealed class UnionSet<T>(SeamlessSet.ISet<T> first,SeamlessSet.ISet<T> second):ComputedSet<T> {
        public override bool Contains(T item) => first.Contains(item)||second.Contains(item);

        // 1つ目は集合なのでそのまま返し、2つ目は1つ目に含まれない要素だけを返す。メモリ上の重複表は持たない。
        public override IEnumerator<T> GetEnumerator() {
            foreach(var item in first) {
                yield return item;
            }
            foreach(var item in second) {
                if(!first.Contains(item)) {
                    yield return item;
                }
            }
        }
    }

    private sealed class FilteredSet<T>(SeamlessSet.ISet<T> first,SeamlessSet.ISet<T> second,bool keepContained):ComputedSet<T> {
        public override bool Contains(T item) => first.Contains(item)&&second.Contains(item)==keepContained;

        public override IEnumerator<T> GetEnumerator() {
            foreach(var item in first) {
                if(second.Contains(item)==keepContained) {
                    yield return item;
                }
            }
        }
    }
}
