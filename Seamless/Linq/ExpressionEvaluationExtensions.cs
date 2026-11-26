using System.Runtime.CompilerServices;

namespace Seamless.Linq;

public static class ExpressionEvaluationExtensions {
    extension<T>(T value) {
        /// <summary>FLinq で式の評価位置、順序と回数を保存する。</summary>
        public T NoHoist {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => value;
        }

        /// <summary>FLinq でこの式の出現ごとに値を評価し、他の出現との再利用を禁止する。</summary>
        public T NoReuse {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => value;
        }
    }
}
