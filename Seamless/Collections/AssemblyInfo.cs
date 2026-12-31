using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

// mmap リスト基盤(RandomAccessList/SerializedList/MemoryMappedListTuning)の internal メンバーは
// この基盤アセンブリ上に積まれる 2 つのコレクション実装からのみ利用する。公開面は変えない。
[assembly: InternalsVisibleTo("Runtime")]
[assembly: InternalsVisibleTo("Runtime")]

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Seamless.Core.Tests")]


[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Benchmark.Dynamic.Tests")]

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Dynamic.RegressionCases")]
// 範囲の数を変えて測るため、錠の種類を測定の中で作る
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("LockModes")]
// 書き出した形のキーを、測定の中で作る
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("StoredRows")]
// 溢れた結合の比較の実験。組に分ける境目を変えて測る
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SpilledJoin")]
// 取引を通さない表と取引の表が、表を直接使う
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Database")]
