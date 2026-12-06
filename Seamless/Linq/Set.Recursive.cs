using System;
using System.Collections.Generic;
using SeamlessSet = Seamless.Collections;

namespace Seamless.Linq;

public static partial class Set {
    /// <summary>
    /// 再帰の定義 X = 基底 ∪ F(X) の一番小さい答え(最小不動点)。
    /// 自分の名前を書く代わりに「1回分の式」F をラムダで受け取り、行が増えなくなるまで繰り返す。
    /// </summary>
    /// <param name="seed">基底。1回目の行。</param>
    /// <param name="step">1回分の式。前の回で新しく増えた行(差分)だけを受け取る(準素朴評価)。そのため、1回分の式の中で差分を1回だけ使う定義(線形の再帰)に限る。
    /// 差分を2か所以上で使うと(例: <c>X ⋈ X</c>)、古い行どうしの組み合わせが出ず、黙って答えが欠ける。</param>
    /// <param name="maxRounds">繰り返しの回数の上限。0 なら上限なし。上限を超えると <see cref="InvalidOperationException"/>。</param>
    /// <remarks>
    /// 2026-12-06 利用者の承認(関係代数言語の再帰。Document/関係代数言語/言語仕様.md の「再帰」)。
    /// 同じ行は1つにまとめるので、1回分の式が新しい値を作らなければ必ず止まる。1回分の式が単調でない(差分が増えると結果が減る)ときの答えは決まらない。
    /// 結果はほかの演算と同じく、読んだ時点で基底から計算する。読むたびに計算し直す。
    /// 拡張メソッドにしないのは、FLinq が Set の拡張メソッドの呼び出しを同じ名前の System.Linq の演算へ書き換える(SetCallLowering)ため。
    /// </remarks>
    public static SeamlessSet.ISet<T> Recursive<T>(SeamlessSet.ISet<T> seed,[UnorderedEnumerable]Func<SeamlessSet.ISet<T>,IEnumerable<T>> step,int maxRounds = 0) {
        RequireSet(seed,nameof(seed));
        ArgumentNullException.ThrowIfNull(step);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRounds);
        return new RecursiveSet<T>(seed,() => step,maxRounds);
    }

    /// <summary>
    /// 再帰の定義 X = 基底 ∪ F(X, 入力) の一番小さい答え。繰り返しの間に変わらない入力(結合の相手の表など)を、列挙を始めるときに1回だけ読む。
    /// </summary>
    /// <param name="seed">基底。1回目の行。</param>
    /// <param name="input">繰り返しの間に変わらない入力。列挙を始めるときに1回だけ読み、メモリ上の集合にして毎回の1回分の式へ渡す。</param>
    /// <param name="step">1回分の式。前の回で新しく増えた行(差分)と、1回だけ読んだ入力を受け取る。差分を1回だけ使う定義に限るのは、入力の無い形と同じ。</param>
    /// <param name="maxRounds">繰り返しの回数の上限。0 なら上限なし。</param>
    /// <remarks>
    /// 2026-12-06 利用者の承認(関係代数言語の再帰)。1回分の式の中で DB の表を直接読むと、回るたびに読み直すので遅い
    /// (1本道 N=250〜2000 の測定で、1回だけ読む形より 16〜110 倍遅かった)。変わらない表は入力として渡す。
    /// </remarks>
    public static SeamlessSet.ISet<T> Recursive<T, TInput>(SeamlessSet.ISet<T> seed,SeamlessSet.ISet<TInput> input,
        [UnorderedEnumerable]Func<SeamlessSet.ISet<T>,SeamlessSet.ISet<TInput>,IEnumerable<T>> step,int maxRounds = 0) {
        RequireSet(seed,nameof(seed));
        RequireSet(input,nameof(input));
        ArgumentNullException.ThrowIfNull(step);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRounds);
        return new RecursiveSet<T>(seed,() => {
            // 列挙ごとに1回だけ読み、その列挙の間は同じ写しを使う(読むたびに計算する他の演算と同じく、列挙の時点の入力を使う)。
            var once = new MemorySet<TInput>(input);
            return delta => step(delta,once);
        },maxRounds);
    }

    /// <param name="begin">列挙を始めるときに1回だけ呼ぶ。その列挙の間に使う1回分の式を返す。</param>
    private sealed class RecursiveSet<T>(SeamlessSet.ISet<T> seed,Func<Func<SeamlessSet.ISet<T>,IEnumerable<T>>> begin,int maxRounds):ComputedSet<T> {
        public override bool Contains(T item) {
            var comparer = EqualityComparer<T>.Default;
            foreach(var row in this) {
                if(comparer.Equals(row,item)) {
                    return true;
                }
            }
            return false;
        }

        public override IEnumerator<T> GetEnumerator() {
            var step = begin();
            var all = new HashSet<T>();
            var delta = new List<T>();
            foreach(var row in seed) {
                if(all.Add(row)) {
                    delta.Add(row);
                    yield return row;
                }
            }
            for(var rounds = 1;delta.Count>0;rounds++) {
                if(maxRounds!=0&&rounds>maxRounds) {
                    throw new InvalidOperationException($"再帰の繰り返しが上限の {maxRounds} 回を超えました。");
                }
                var next = new List<T>();
                foreach(var row in step(new MemorySet<T>(delta))) {
                    if(all.Add(row)) {
                        next.Add(row);
                        yield return row;
                    }
                }
                delta=next;
            }
        }
    }

    /// <summary>メモリ上に写した行の集合。差分と、1回だけ読んだ入力に使う。</summary>
    private sealed class MemorySet<T>([UnorderedEnumerable]IEnumerable<T> rows):ComputedSet<T> {
        private readonly HashSet<T> rows = [.. rows];
        public override bool Contains(T item) => this.rows.Contains(item);
        public override IEnumerator<T> GetEnumerator() => this.rows.GetEnumerator();
    }
}
