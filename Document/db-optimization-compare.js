// ほかの AI が書いた最適化の案と、SeamlessDB の対応。画面の仕組みと図の書き方は db-optimization-figures/README.md。
// 状態は 2026-12-31 に、コードを読んで決めた。
(() => {
  "use strict";
  const { add } = window.OptimizationFigures, items = [];
  const P = "Seamless/Collections/Partitioned/";
  const entry = (area, name, state, x, figure) => {
    items.push({ area, name, state, causes: x.causes, how: x.how, measured: x.measured ?? "この案との比較は測っていません", when: x.when, source: x.source, figures: x.figures, rows: [["元の案", x.claim], ["SeamlessDB では", x.ours], ["違い", x.differs]] });
    add(name, figure);
  };
  const range = (n, f) => Array.from({ length: n }, (_, i) => f(i));
  const drives = [{ wait: 0.09, mb: 0.55 }, { wait: 3.1, mb: 5.7 }];
  const random = (seed) => () => { seed = Math.imul(seed ^ seed >>> 15, 0x2c1b3c6d) + 0x9e3779b9 | 0; return ((seed ^ seed >>> 13) >>> 0) / 2 ** 32; };

  const A = "溢れたデータの先読み";
  entry(A, "ダブルバッファリングと先読み", "use", {
    how: "置き場を2つ用意し、片方を使っている間に、もう片方へ次を読む。", causes: ["ディスク"],
    claim: "別スレッドで次のデータを読み、2面の置き場を交互に使って、読み取りの待ちを隠す。",
    ours: "全件読みの置き場は Current と Next の2つです。いまの分を使っている間に、別のスレッドが次の最大1 MB を読みます。",
    differs: "メモリに残っている塊を先に使います。頼んだ読み取りがまだ始まっていなければ、使う人が自分で読みます。",
    when: "使う時間と読む時間が近いとき。最大でも約2倍です。", measured: "SSD・OS の覚えなし・120万行。保存済みの表 239→65 ミリ秒、溢れた表 223→129 ミリ秒。まとめて読む工夫も合わせた値です。",
    figures: ["別スレッドで次の塊を読む", "メモリの塊を先に読む", "始まっていなければ自分で読む"], source: `${P}FileWindow.cs、${P}RowTable.Cursor.cs`
  }, {
    knobs: [{ id: "read", label: "1回の読み取り", min: 1, max: 20, value: 8 }, { id: "use", label: "1回分の処理", min: 1, max: 20, value: 7 }, { id: "count", label: "回数", min: 2, max: 10, value: 6, unit: "回" }],
    sides: ["置き場が1つ", "置き場が2つ"],
    why: "読む時間と使う時間が重なるので、短いほうが道筋から消えます。残るのは長いほうです。どちらかが極端に長いと、ほとんど縮みません。",
    draw: (v, after) => after ? { lanes: [
      { name: "読むスレッド", tasks: range(v.count, (i) => ({ id: `r${i}`, name: `読む${i + 1}`, kind: "ディスク", ms: v.read, after: i > 1 ? [`u${i - 2}`] : [] })) },
      { name: "使うスレッド", tasks: range(v.count, (i) => ({ id: `u${i}`, name: `使う${i + 1}`, ms: v.use, after: [`r${i}`] })) }], say: "置き場が空くまで、次の読み取りは始めません。メモリは2回分で済みます。" }
      : { lanes: [{ name: "1つのスレッド", tasks: range(v.count, (i) => [{ name: `読む${i + 1}`, kind: "ディスク", ms: v.read }, { name: `使う${i + 1}`, ms: v.use }]).flat() }], say: "読んでいる間は何も計算できず、計算の間はディスクが休みます。" }
  });
  entry(A, "GetEnumerator の非同期バッファリング", "use", {
    how: "foreach の書き方はそのままで、裏でまとめて読む。", causes: ["ディスク"],
    claim: "GetEnumerator の中で読み取りを非同期に頼み、一定量が溜まったら、まとめて処理する。",
    ours: "表の列挙は、見た目は普通の foreach です。中では近い塊を最大1 MB にまとめ、別のスレッドへ先に頼みます。",
    differs: "IAsyncEnumerable にはしていません。1行ごとの非同期の手間をなくすため、まとまりの境目でだけ待ちます。",
    when: "ファイルにある塊が続いているとき。小さい表やメモリ内の表では、読み取りがないので変わりません。", measured: "ファイルだけを読む測定、SSD: 64 KB ずつ 515、1 MB ずつ 1,571、1 MB と先読み1つで 2,505 MB/秒。",
    figures: ["隣の塊をまとめて読む", "ファイルの位置順に並べる", "先読みを並列で分担"], source: `${P}FileWindow.cs、${P}RowTable.Cursor.cs（Collect、Fetch）`
  }, {
    knobs: [{ id: "blocks", label: "ファイルの塊", min: 0, max: 128, value: 64, unit: "個" }, { id: "drive", label: "ドライブ", options: ["SSD", "HDD"], value: 0 }],
    sides: ["塊ごとに待つ", "まとめて頼む"],
    why: "ディスクは、頼むたびに決まった待ちがあります。16個の塊を1回で頼むと、その待ちが16分の1になります。データを運ぶ時間は減りません。",
    draw: (v, after) => {
      const calls = after ? Math.ceil(v.blocks / 16) : v.blocks, d = drives[v.drive];
      return { cells: { columns: 16, items: v.blocks ? range(v.blocks, (i) => [after ? Math.floor(i / 16) + 1 : i + 1, after ? (Math.floor(i / 16) % 2 ? "use" : "head") : i % 2 ? "use" : "head"]) : [["メモリ", "use"]] },
        bars: [{ label: "読み取りを頼む回数", value: calls, text: `${calls} 回`, kind: "ディスク" }, { label: "頼むたびの待ちの合計（目安）", value: calls * d.wait, text: `${(calls * d.wait).toFixed(2)} ミリ秒`, kind: "ディスク" }, { label: "運ぶ時間（目安）", value: v.blocks / 16 * d.mb, text: `${(v.blocks / 16 * d.mb).toFixed(1)} ミリ秒`, kind: "ディスク" }], say: "同じ番号のマスは、1回で読む範囲です。" };
    }
  });
  entry(A, "方式A: 渡しながら次を頼む", "use", {
    how: "次を求められたら、読み終えた分を渡し、その次を頼む。", causes: ["ディスク"],
    claim: "既にある分をすぐ返し、同時に次の読み取りを出す。2〜3面で、メモリの量を一定にできる。",
    ours: "この方式です。Collect が2つの置き場を入れ替え、空いたほうに次の分を割り当て、Fetch が別のスレッドへ頼みます。",
    differs: "末尾の空振りは起きません。先に読む塊の一覧（plan）を作ってあり、残りがなければ頼まないからです。",
    when: "全件読みのように、次に読む場所が分かるとき。", figures: ["別スレッドで次の塊を読む", "置き場の量を予算で決める"], source: `${P}RowTable.Cursor.cs（Collect、Fetch）`
  }, {
    knobs: [{ id: "count", label: "読む回数", min: 1, max: 6, value: 4, unit: "回" }], steps: (v) => v.count + 1,
    sides: ["求められてから読む", "渡しながら次を頼む"],
    why: "次に読む物が決まっているので、求められる前に頼めます。渡すたびに1つ頼むので、裏の読み取りが途切れません。",
    draw: (v, after) => {
      const now = v.step + 1, over = now > v.count, name = (n) => n <= v.count ? [[`${n}回目`, "use"]] : [];
      return { boxes: [{ title: "使っている置き場", chips: over ? [] : name(now), on: !over }, { title: after ? "裏で読んでいる置き場" : "もう1つの置き場", chips: after ? name(now + 1) : [], empty: after ? "頼む物がない" : "ありません", on: after && now < v.count }, { title: "使い終えた分", chips: range(Math.min(v.step, v.count), (i) => [`${i + 1}回目`, "off"]) }],
        say: over ? "全部読み終えました。頼んだままの読み取りはありません。" : after ? now === v.count ? "最後の分です。一覧に残りがないので、次は頼みません。" : `${now}回目を渡した時に、${now + 1}回目を頼みます。` : `${now}回目を読み終えるまで、呼び出し元が待ちます。` };
    }
  });
  entry(A, "方式B: 最後に残りをまとめて片づける", "new", {
    how: "ループの間は溜めるだけにし、終わってからまとめて処理する。", causes: ["ディスク"],
    claim: "ループ中は溜め、ループの終わりに、残った分をまとめて処理する。",
    ours: "溢れた結合が近い形です。外側の行を64組に分けてファイルへ続けて書き、ループの後で組ごとにまとめてつなぎます。全件読みを途中でやめたときも、頼んだ読み取りの後始末をします。",
    differs: "メモリには溜め込みません。ファイルへ書くので、案が心配していた使用量の増えすぎを避けられます。実装は済み、生成したコードの答えも試験で確かめました。main への取り込みはこれからです。",
    when: "内側の表がメモリに収まらず、OS もファイルを覚えていないとき。覚えているなら、1行ずつ引くほうが速いことがあります。", measured: "部品だけの測定、SSD・100万行どうし: 1行ずつ 162 秒、組に分けて 1.3 秒。製品でディスクから読む条件は、まだ測っていません。",
    figures: ["溢れた結合を64組に分ける", "番号で元の順に戻す"], source: "Seamless/Linq/DeferredJoin.cs、Seamless/Linq/RowPartitions.cs"
  }, {
    knobs: [{ id: "rows", label: "外側の行", min: 100, max: 1000000, value: 20000, log: true, unit: "行" }, { id: "where", label: "相手の行の場所", options: ["SSD から読む", "HDD から読む", "OS が覚えている"], value: 0 }], unit: "ミリ秒（目安）",
    sides: ["ループの中で引く", "後でまとめてつなぐ"],
    why: "1行ごとの待ちが、組ごとの続いた読み取りに変わります。詰まりは「待つ回数」から「運ぶ量」へ移ります。待ちがない条件では、書き直す分だけ損です。",
    draw: (v, after) => {
      const wait = [0.09, 3.1, 0.0004][v.where], mb = [0.55, 5.7, 0.1][v.where], size = v.rows * 64 / 2 ** 20;
      return after ? { lanes: [{ name: "結合", tasks: [{ name: "分けて書く", kind: "ディスク", ms: size * 2 * mb + v.rows * 0.0002 }, { name: "組ごとに読む", kind: "ディスク", ms: 128 * Math.min(wait, 3.1) + size * 2 * mb }, { name: "つなぐ", ms: v.rows * 0.0003 }] }], say: "両方の表を64組に分けます。組の中だけでつなぐので、メモリに収まります。" }
        : { lanes: [{ name: "結合", tasks: [{ name: "1行ごとの読み取り", kind: "ディスク", ms: v.rows * wait }, { name: "つなぐ", ms: v.rows * 0.0002 }] }], say: `${v.rows.toLocaleString("ja-JP")} 回、別々の場所を読みます。` };
    }
  });
  entry(A, "溜める量の上限", "use", {
    how: "読むほうが速くても、決めた量より先へは進まない。", causes: ["割り当て"],
    claim: "溜める量が上限に達したときの扱いを決めないと、メモリが増え続ける。",
    ours: "先読みは2回分だけです。1回分は最大1 MB で、空いているメモリの4分の1までにします。取れなければ、先読みせず1塊ずつ読みます。",
    differs: "上限に達したときの退避は要りません。置き場が空くまで、次を頼まないからです。", when: "読む速さが、使う速さを上回るとき。",
    figures: ["置き場の量を予算で決める", "階層の予算"], source: `${P}RowTable.Cursor.cs（OpenWindow）、${P}FileWindow.cs`
  }, {
    knobs: [{ id: "read", label: "読む速さ", min: 1, max: 10, value: 6, unit: "個/回" }, { id: "use", label: "使う速さ", min: 1, max: 10, value: 2, unit: "個/回" }, { id: "total", label: "全部の量", min: 10, max: 200, value: 100, unit: "個" }],
    sides: ["上限なし", "2回分まで"],
    why: "全体の時間は、遅いほうの「使う速さ」で決まります。先に読みすぎても早く終わらないので、溜める量だけを減らせます。",
    draw: (v, after) => {
      let left = v.total, held = 0, most = 0, turns = 0;
      while (left > 0 || held > 0) { const got = Math.min(v.read, left, after ? Math.max(0, 2 * v.read - held) : left); left -= got; held += got; most = Math.max(most, held); held -= Math.min(v.use, held); turns++; }
      return { bars: [{ label: "いちばん溜まった量", value: most, text: `${most} 個`, kind: "割り当て" }, { label: "終わるまでの回数", value: turns, text: `${turns} 回` }], say: after ? "置き場が空くのを待ってから読みます。" : "使い切れない分が、メモリに溜まります。" };
    }
  });

  const B = "ループの減らし方";
  entry(B, "1本のループで複数の処理をする", "use", {
    how: "同じ表を何度も読まず、1回の走査で複数の結果を作る。", causes: ["計算", "メモリ待ち"],
    claim: "集計、射影、結合などを、1回の走査の中で同時に行う。",
    ours: "2か所で使います。同じ条件の Where から2つの結果を作るときは、生成器が1本のループにします。SQL の合計・件数・最小・最大は、同じループで全部を更新します。",
    differs: "どんな組み合わせでもまとめるわけではありません。条件と入力が同じだと、コードから確かめられたときだけです。DISTINCT の付いた集計は対象外です。",
    when: "同じ入力を使う処理が2つ以上あるとき。", measured: "同じ条件の2つの枝: メモリ内 1.228→0.100 ミリ秒、溢れたとき 181.738→97.912 ミリ秒。",
    figures: ["共通の Where を1回だけ読む", "複数の集計を1回の走査で(29f)", "呼び出しを1本のループに融合"], source: "Seamless/FLinq/Generator/SourceGenerator/SharedWhereProjection.cs、Seamless/Database/Query/QueryBinder.cs"
  }, {
    knobs: [{ id: "rows", label: "行", min: 10, max: 1000, value: 200, unit: "行" }, { id: "pass", label: "条件に合う割合", min: 0, max: 100, value: 40, unit: "%" }],
    sides: ["2回読む", "1回読む"],
    why: "行を読む回数と、条件を調べる回数が半分になります。結果を作る仕事は減りません。だから、行が多く条件が重いほど効きます。",
    draw: (v, after) => {
      let read = 0, test = 0; const names = [], prices = [], ok = (x) => { test++; return x * 37 % 100 < v.pass; };
      const each = (f) => { for (let x = 0; x < v.rows; x++) { read++; f(x); } };
      if (after) each((x) => { if (ok(x)) { names.push(x); prices.push(x * 2); } }); else { each((x) => { if (ok(x)) names.push(x); }); each((x) => { if (ok(x)) prices.push(x * 2); }); }
      return { code: after ? "foreach (var x in rows)\n    if (Ok(x)) { names.Add(x.Name); prices.Add(x.Price); }" : "var names  = rows.Where(Ok).Select(x => x.Name);\nvar prices = rows.Where(Ok).Select(x => x.Price);",
        bars: [{ label: "行を読む回数", value: read, text: `${read} 回`, kind: "メモリ待ち" }, { label: "条件を調べる回数", value: test, text: `${test} 回` }, { label: "できた結果", value: names.length + prices.length, text: `${names.length} 行と ${prices.length} 行` }] };
    }
  });
  entry(B, "Where の結果を作業領域に置いて使い回す", "near", {
    how: "絞り込んだ結果を1回だけ作り、後の処理で何度も使う。", causes: ["計算", "割り当て"],
    claim: "絞り込みの結果を一時の置き場に入れ、続く複数の処理をそこから行う。",
    ours: "一般の Where の結果を、自動で置いておく仕組みは見つかりませんでした。近い物は2つあります。再帰の相手の表を1回だけ読んで使い回す処理と、式の中の同じ計算を1回にする処理です。",
    differs: "同じ条件の2つの枝では、置き場を作らず、1本のループにするほうを選んでいます。置き場は、まとめられない場面でだけ使います。",
    when: "条件が重く、残る行が少なく、使う処理が多いとき。", figures: ["再帰の相手を1回だけ読む", "式の中の同じ計算を1回に", "共通の Where を1回だけ読む"], source: "Seamless/FLinq/Generator/SourceGenerator/SharedWhereProjection.cs、Seamless/Database/WorkRowBuffer.cs"
  }, {
    knobs: [{ id: "rows", label: "行", min: 100, max: 5000, value: 1000, step: 100, unit: "行" }, { id: "pass", label: "残る割合", min: 1, max: 100, value: 20, unit: "%" }, { id: "uses", label: "使う処理", min: 1, max: 6, value: 3, unit: "個" }],
    sides: ["毎回絞り込む", "作業領域に置く", "1本のループ"],
    why: "条件を調べるのは1回で済みます。代わりに、残った行の分のメモリと、読み直しが要ります。使う処理が1つだけなら、置き場の分だけ損です。",
    draw: (v, after, side) => {
      let kept = 0; for (let x = 0; x < v.rows; x++) if (x * 37 % 100 < v.pass) kept++;
      const n = [v.rows * v.uses, v.rows, v.rows][side], read = [v.rows * v.uses, v.rows + kept * v.uses, v.rows][side], held = side === 1 ? kept : 0;
      return { bars: [{ label: "条件を調べる回数", value: n, text: `${n} 回` }, { label: "行を読む回数", value: read, text: `${read} 回`, kind: "メモリ待ち" }, { label: "置いておく行", value: held, text: `${held} 行`, kind: "割り当て" }] };
    },
    verdict: () => "読む回数もメモリも、1本のループが最小です。ただし、処理どうしをまとめられるときに限ります。"
  });
  entry(B, "ループ展開", "near", {
    how: "1回の繰り返しで複数の要素を扱い、終わりの確認を減らす。", causes: ["計算"],
    claim: "1回の繰り返しで複数の要素を処理し、番号の加算と条件分岐を減らす。",
    ours: "手で繰り返しを並べたコードは見つかりませんでした。近いのは SIMD です。Sum、Min、Max、Range などで、1つの命令が複数の値を扱います。",
    differs: "この製品の文書で「ループ展開」と書いてある所は、別の意味です。LINQ の呼び出しを1本のループに書き直すことを指します。",
    when: "数値が続けて並んでいて、1件の処理が軽いとき。", figures: ["まとめて計算する命令(SIMD)", "呼び出しを1本のループに融合"], source: "Seamless/Linq/Sum.cs、Seamless/Linq/SimdIndexVectors.cs"
  }, {
    knobs: [{ id: "n", label: "要素", min: 1, max: 200, value: 100, unit: "個" }], sides: ["1個ずつ足す", "4個ずつ並べる（元の案）", "8個を1命令で足す"],
    why: "終わりの確認が減ります。SIMD では、足し算の命令そのものも減ります。端数は1個ずつ処理するので、要素が少ないと差が出ません。",
    draw: (v, after, side) => {
      const width = [1, 4, 8][side]; let i = 0, sum = 0, checks = 0, adds = 0;
      if (side) while (checks++, i + width <= v.n) { for (let k = 0; k < width; k++) sum += i + k; adds += side === 2 ? 1 : width; i += width; }
      while (checks++, i < v.n) { sum += i++; adds++; }
      return { code: ["for (; i < n; i++) sum += a[i];", "for (; i + 4 <= n; i += 4)\n    sum += a[i] + a[i+1] + a[i+2] + a[i+3];", "for (; i + 8 <= n; i += 8)\n    sums += Vector.LoadUnsafe(ref a[i]);"][side],
        bars: [{ label: "終わりの確認", value: checks, text: `${checks} 回` }, { label: "足す命令", value: adds, text: `${adds} 回` }], say: `答えは ${sum} です。` };
    }, note: "8個は、int と256ビットの命令の場合です。実際の個数は CPU で変わります。"
  });

  const C = "錠と同時実行";
  entry(C, "行ロック", "none", {
    how: "行1つに錠を1つ付ける。", causes: ["錠待ち"],
    claim: "錠を細かくすると、違う行を同時に扱える。代わりに、錠の管理の手間が増える。",
    ours: "行ごとの錠はありません。代わりに、キーを混ぜた数で表を4,096の範囲に分け、範囲ごとに錠を持ちます。",
    differs: "範囲の錠の待ちは、4人までの測定で時間の1%以下でした。行ごとにしても、減らせる分がほとんどありません。同じ行を取り合う待ちは、行ロックでも減りません。",
    when: "必要になるとすれば、もっとコアの多い計算機です。そこではまだ測っていません。", measured: "4人・9割読む・16行ずつ（万行/秒）: 範囲が64で3,080、1,024で4,250、4,096で3,630、65,536で4,000。1,024以上の差は、測るたびの揺れの中です。",
    figures: ["行ごとの錠", "範囲の錠", "範囲の数64"], source: `${P}RangeLocks.cs、Benchmark/Experiments/LockModes/README.md`
  }, {
    knobs: [{ id: "people", label: "同時に書く人", min: 2, max: 32, value: 4, unit: "人" }, { id: "rows", label: "表の行", min: 1000, max: 1000000, value: 100000, log: true, unit: "行" }, { id: "hot", label: "同じ10行に集まる割合", min: 0, max: 100, value: 0, unit: "%" }],
    sides: ["表の錠", "4,096の範囲（製品）", "行ロック"],
    why: "人数より範囲がずっと多ければ、ぶつかることはまれです。行まで細かくしても、残っているのは同じ行の取り合いだけです。",
    draw: (v, after, side) => {
      const next = random(7); let hits = 0;
      for (let t = 0; t < 1000; t++) { const seen = new Set(); for (let p = 0; p < v.people; p++) { const row = Math.floor(next() * 100 < v.hot ? next() * 10 : next() * v.rows), key = side === 0 ? 0 : side === 1 ? (Math.imul(row, 0x9e3779b1) >>> 20) : row; if (seen.has(key)) hits++; seen.add(key); } }
      const kb = [0.1, 128, v.rows * 8 / 1024][side];
      return { bars: [{ label: "待つことになった人（1,000回試した合計）", value: hits, text: `${hits} 人`, kind: "錠待ち" }, { label: "錠の置き場", value: kb, text: `${kb < 1 ? "1 KB 未満" : `約 ${Math.round(kb)} KB`}`, kind: "割り当て" }] };
    }, note: "ぶつかる回数は、決まった乱数で数えた模型です。行ロックの置き場は、1行8バイトとした計算です。"
  });
  entry(C, "ページロック", "near", {
    how: "行と表の中間の大きさで、まとめて錠をかける。", causes: ["錠待ち"],
    claim: "一定数の行をまとめたページごとに錠を持ち、並行性と管理の手間の釣り合いを取る。",
    ours: "中間の大きさという狙いは同じです。ただし、分け方は置き場所ではなく、キーを混ぜた数です。64 KB の塊ごとの錠ではありません。",
    differs: "混ぜた数で分けると、隣り合う行が別の範囲に散ります。だから、同じ所に続けて足す人どうしがぶつかりにくくなります。代わりに、続いた行をまとめて書くときは、たくさんの錠を取ります。そのときは表全体を1回押さえる BeginExclusive を使います。",
    when: "別々の人が、近い場所の別の行を書くとき。", measured: "1人で大量に書くとき（万行/秒）: 行ごとに範囲を押さえると710、表全体を押さえると1,230。4人では表1,180、範囲3,160。",
    figures: ["範囲の錠", "まとめて独占する入口"], source: `${P}RangeLocks.cs、${P}LockStrategy.cs`
  }, {
    knobs: [{ id: "gap", label: "2人の場所の差", min: 1, max: 40, value: 6, unit: "行" }, { id: "run", label: "続けて書く行", min: 1, max: 24, value: 4, unit: "行" }],
    sides: ["ページの錠（16行ごと）", "混ぜた数の範囲（製品）"],
    why: "ページの錠では、別の行を書いていても、同じページなら待ちます。これを偽の競合と呼びます。範囲に散らすと、それがほとんどなくなります。",
    draw: (v, after) => {
      const lock = (row) => after ? Math.imul(row + 1, 0x9e3779b1) >>> 20 : Math.floor(row / 16), a = range(v.run, (i) => i), b = range(v.run, (i) => v.gap + v.run - 1 + i), locks = new Set(a.map(lock)), shared = new Set(b.map(lock).filter((x) => locks.has(x))).size;
      return { cells: { columns: 16, items: range(96, (i) => a.includes(i) ? ["A", shared && b.some((x) => lock(x) === lock(i)) ? "waste" : "use"] : b.includes(i) ? ["B", locks.has(lock(i)) ? "waste" : "head"] : ["", ""]) },
        bars: [{ label: "2人がぶつかる錠", value: shared, text: `${shared} 個`, kind: "錠待ち" }, { label: "A が取る錠", value: locks.size, text: `${locks.size} 個`, kind: "錠待ち" }], say: shared ? "書く行は別なのに、同じ錠を取り合います。" : "2人は同時に書けます。" };
    }
  });
  entry(C, "錠の範囲を読み取りの単位に合わせる", "none", {
    how: "読み取った塊と、錠をかける範囲を同じにする。", causes: ["錠待ち", "ディスク"],
    claim: "先読みしたページと錠の境目をそろえ、読み取りから計算まで1つの錠で通す。",
    ours: "逆の方針です。範囲の錠では、ファイルを読む前に錠を離します。読み終えてから、変わっていないかを確かめます。",
    differs: "読み取りの間も錠を持つと、ほかの人がディスクの時間だけ待ちます。表の錠を使ったときは、この待ちが残ります。",
    when: "溢れた行を読む人と、書く人が同時にいるとき。", measured: "4人・9割読む・上限64 MB: 錠を持ったままの読み取りは、表の錠で時間の32%、範囲の錠で0.4%。",
    figures: ["錠の間はファイルを触らない", "塊を写す間だけ錠を取る"], source: `${P}RowTable.Range.cs、Document/refactoring-designs/20261226-独自の保存先の同時利用の決まり.md`
  }, {
    knobs: [{ id: "read", label: "ディスクの読み取り", min: 0, max: 30, value: 12 }, { id: "writers", label: "書く人", min: 1, max: 6, value: 3, unit: "人" }],
    sides: ["錠を持って読む（元の案）", "錠を離して読む（製品）"],
    why: "錠を持つ時間から、ディスクの時間が消えます。確かめ直す手間が増えるので、ディスクを読まない条件では少し損です。",
    draw: (v, after) => ({ lanes: [
      { name: "読む人", tasks: after ? [{ id: "r", name: "場所", kind: "錠待ち", ms: 1 }, { name: "ファイルを読む", kind: "ディスク", ms: v.read }, { name: "確かめる", kind: "錠待ち", ms: 1 }, { name: "使う", ms: 2 }] : [{ name: "場所", kind: "錠待ち", ms: 1 }, { name: "ファイルを読む", kind: "ディスク", ms: v.read }, { id: "r", name: "使う", ms: 2 }] },
      ...range(v.writers, (i) => ({ name: `書く人${i + 1}`, tasks: [{ id: `w${i}`, name: "書く", kind: "メモリ待ち", ms: 3, after: [i ? `w${i - 1}` : "r"] }] }))], say: after ? "読む人がディスクを待つ間に、書く人が進めます。" : "読む人が終わるまで、書く人は全員待ちます。" })
  });
  entry(C, "楽観的同時制御", "use", {
    how: "錠を取らずに進め、最後に変わっていないかを確かめる。", causes: ["錠待ち"],
    claim: "先に進めて後で確かめる方法で、錠を持つ時間を短くする。",
    ours: "2か所で使います。長さの決まった行は、番号を見て読み、読み終えて番号が同じなら成功です。取引は、確定するときに競合を調べます。",
    differs: "長さが変わる行には使いません。読む途中で長さが変わると、壊れた場所を読むおそれがあるため、錠を取ります。",
    when: "読む割合が多く、同じ行に人が集まるとき。", measured: "4人・同じ行に集まる条件（万行/秒）: 9割読む 5,950→7,480、読むだけ・256行ずつ 6,820→11,700。",
    figures: ["錠なしで読み、後で確かめる", "確定時に競合を調べる"], source: `${P}RangeLocks.cs（TryPeek、IsUnchanged）、Seamless/Transactions/TransactionCoordinator.Optimistic.cs`
  }, {
    knobs: [{ id: "busy", label: "読む途中で", options: ["だれも書かない", "ほかの人が書く"], value: 0 }], steps: 4, sides: ["錠を取って読む", "番号を見て読む"],
    why: "錠を取ると、読むだけでも共有の場所を2回書き換えます。その場所をコアどうしで取り合うのが詰まりです。番号を見るだけなら、書き換えません。",
    draw: (v, after) => {
      const s = v.step, wrote = v.busy && s >= 2, names = after ? ["番号を見る", "行を読む", "もう一度番号を見る", v.busy ? "捨てて、錠を取って読み直す" : "そのまま使う"] : ["錠を取る", "行を読む", "錠を離す", "使う"];
      const writes = after ? (v.busy && s === 3 ? 2 : 0) : s >= 2 ? 2 : 1;
      return { boxes: names.map((t, i) => ({ title: `${i + 1}. ${t}`, chips: after && (i === 0 || i === 2) && i <= s ? [`番号 ${i === 2 && wrote ? 8 : 7}`] : [], empty: " ", on: i === s })), bars: [{ label: "読む人が共有の場所を書き換えた回数", value: writes, text: `${writes} 回`, kind: "錠待ち" }],
        say: after ? wrote ? "番号が 7 から 8 に変わりました。読んだ内容は使いません。" : "番号が同じなら、読んだ内容は正しいと分かります。" : v.busy ? "錠を持つ間、書く人が待ちます。" : "だれとも競っていなくても、錠の手間がかかります。" };
    }
  });
  entry(C, "錠なしの待ち行列", "near", {
    how: "錠を使わず、1つの命令で状態を切り替えて受け渡す。", causes: ["錠待ち"],
    claim: "先読みと更新の受け渡しに、錠を使わない待ち行列を使う。",
    ours: "先読みに専用の待ち行列はありません。置き場が2つだけなので、状態を示す数を1つ持ち、1つの命令で切り替えます。先に切り替えた人が読みます。",
    differs: "読み取りが既に始まっているときだけ、普通の錠で終わりを待ちます。検索表を分担して作る所などでは、.NET の Channel を使います。",
    when: "頼んだスレッドが、忙しくてまだ始められないとき。", figures: ["始まっていなければ自分で読む", "検索表を分担して作る"], source: `${P}FileWindow.cs（ReadAside、TryRead、Release）`
  }, {
    knobs: [{ id: "first", label: "先に来るのは", options: ["頼まれたスレッド", "使う人"], value: 1 }], steps: 4, sides: ["頼んだ人に任せる", "早いほうが読む（製品）"],
    why: "ディスクの時間は減りません。減るのは、頼まれたスレッドが空くのを待つ時間です。混んでいる計算機で効きます。",
    draw: (v, after) => {
      const s = v.step, self = after && v.first === 1, late = !after && v.first === 1;
      const state = ["空き", "頼んだ", late && s === 2 ? "頼んだ" : "読んでいる", late ? "読んでいる" : "読み終えた"][s];
      return { boxes: [{ title: "置き場の状態", chips: [[state, "now"]], on: true }, { title: "頼まれたスレッド", chips: s < 1 ? [] : [self ? (s >= 2 ? ["することがない", "off"] : "順番待ち") : late ? (s < 3 ? "まだ順番待ち" : ["読む", "use"]) : s < 2 ? "順番待ち" : s === 2 ? ["読む", "use"] : ["終わり", "off"]] }, { title: "使う人", chips: s < 2 ? ["前の分を使う"] : [self ? s === 2 ? ["自分で読む", "use"] : ["次を使う", "use"] : late || s === 2 ? ["待つ", "waste"] : ["次を使う", "use"]] }],
        say: s < 2 ? "次の分を頼んで、使う人は先へ進みます。" : self ? "まだ始まっていないので、使う人が状態を切り替えて自分で読みます。" : late ? "空いているスレッドが出るまで、使う人は何もできません。" : "先に始まっていたので、終わりだけを待ちます。" };
    }
  });
  entry(C, "1人で使う構成", "use", {
    how: "同時に使わないなら、錠の処理をなくす。", causes: ["錠待ち"],
    claim: "1つのスレッドで使う構成では、錠の管理の手間を最小にできる。",
    ours: "錠の種類を型で選びます。SingleUser を選ぶと、同時利用のための確認が機械語に残りません。",
    differs: "実行中に切り替えるのではなく、作るときに決めます。2人目が使おうとすると、黙って壊れず、例外になります。",
    when: "1つのスレッドだけで使う表。", measured: "1人（万行/秒）: 錠なし 1,430、表の錠 1,250。",
    figures: ["錠の種類を型で選ぶ", "DB全体の錠1つ"], source: `${P}LockStrategy.cs`
  }, {
    knobs: [{ id: "rows", label: "1回に扱う行", min: 1, max: 256, value: 16, unit: "行" }], sides: ["範囲の錠", "表の錠", "錠なし"],
    why: "錠を取る命令は、行の大きさに関係なく同じだけかかります。1回に扱う行が多いと、表の錠の手間は薄まり、錠なしとの差が縮みます。",
    draw: (v, after, side) => { const locks = [2 * v.rows, 2, 0][side]; return { bars: [{ label: "錠を取る・離す命令", value: locks, text: `${locks} 回`, kind: "錠待ち" }, { label: "1行あたり", value: locks / v.rows, text: `${(locks / v.rows).toFixed(2)} 回`, kind: "錠待ち" }], say: ["違う範囲なら、書く人も同時に動けます。", "書く人は、表で1人だけです。", "同時に使えるのは、全体で1人だけです。"][side] }; }, note: "書くときの回数です。長さの決まった行を読むだけなら、範囲の錠でも、ふつうは錠を取りません。"
  });

  const D = "問い合わせの並行化";
  entry(D, "競合しない問い合わせを見分ける", "near", {
    how: "読むだけの問い合わせどうしは、同時に動かす。", causes: ["錠待ち"],
    claim: "必要な錠を先に調べ、ぶつからない問い合わせを見つけて同時に動かす。",
    ours: "サーバーは、DB ごとに「読む」「書く」「作り替える」の3種類の錠を取ります。読むどうしは同時に動き、ぶつかる物は来た順に待ちます。版を読む取引なら、書く人がいても読む人は待ちません。",
    differs: "問い合わせの集まりを先に調べて、順番を組み替えることはしません。来た順に、入れるかどうかを決めます。",
    when: "読む問い合わせが多いとき。", figures: ["版を読むので待たない", "確定時に競合を調べる", "範囲の錠"], source: "Seamless/Transactions/DatabaseLockManager.cs、Seamless/Database/Gateway/Hosting/GatewayTransactionManager.cs"
  }, {
    knobs: [{ id: "reads", label: "読む問い合わせ", min: 0, max: 5, value: 3, unit: "件" }, { id: "writes", label: "書く問い合わせ", min: 0, max: 4, value: 1, unit: "件" }, { id: "ms", label: "1件の時間", min: 1, max: 20, value: 8 }], sides: ["1件ずつ", "種類で見分ける"],
    why: "ぶつからない組み合わせを待たせないので、道筋から錠待ちが消えます。書く問い合わせばかりだと、差はありません。",
    draw: (v, after) => {
      const all = [...range(v.reads, (i) => ({ name: `読む${i + 1}` })), ...range(v.writes, (i) => ({ name: `書く${i + 1}`, write: true }))];
      if (!all.length) return { lanes: [{ name: "問い合わせなし", tasks: [] }] };
      return { lanes: all.map((q, i) => ({ name: q.name, tasks: [{ id: `q${i}`, name: q.name, kind: q.write ? "メモリ待ち" : "計算", ms: v.ms, after: !after ? i ? [`q${i - 1}`] : [] : q.write ? range(i, (j) => `q${j}`) : [] }] })), say: after ? "読むどうしは重なります。書く人は、前の全員が終わってから入ります。" : "ぶつからない問い合わせも、順番に待ちます。" };
    }, note: "書く問い合わせが後から来た場合です。版を読む取引の動きは、この図に入れていません。"
  });
  entry(D, "解析と実行を重ねる", "near", {
    how: "1件を実行している間に、次の1件を受け取って解析する。", causes: ["計算", "通信"],
    claim: "問い合わせを待ち行列に入れ、解析の段と実行の段を分けて、流れ作業にする。",
    ours: "ネイティブ接続のサーバーが近い形です。実行中も別の処理が次の要求を受け取り、内容を読み解いて、1件分の待ち場所に置きます。",
    differs: "重なるのは、受信と要求の読み取りです。SQL の計画を作る所や、ディスクの先読みまでは重ねません。同じ接続の中では、実行は1件ずつです。",
    when: "1つの接続へ、答えを待たずに続けて送るとき。", figures: ["受信した本文を写さず解析", "送受信と接続の上限"], source: "Seamless/Database/Gateway/Native/NativeQueryServer.cs（ConnectionAsync、ReceiveAsync）"
  }, {
    knobs: [{ id: "parse", label: "受信と解析", min: 1, max: 12, value: 4 }, { id: "run", label: "実行", min: 1, max: 20, value: 7 }, { id: "count", label: "要求", min: 1, max: 8, value: 5, unit: "件" }], sides: ["1件ずつ通す", "受信と実行を分ける"],
    why: "2つの段のうち、短いほうが道筋から消えます。要求が1件だけなら、差はありません。1件ごとの返事が早くなるわけでもありません。",
    draw: (v, after) => after ? { lanes: [{ name: "受信と解析", tasks: range(v.count, (i) => ({ id: `p${i}`, name: `解析${i + 1}`, kind: "通信", ms: v.parse, after: i > 2 ? [`x${i - 3}`] : [] })) }, { name: "実行", tasks: range(v.count, (i) => ({ id: `x${i}`, name: `実行${i + 1}`, ms: v.run, after: [`p${i}`] })) }], say: "待ち場所は1件分だけです。実行が遅れると、受信も止まります。" }
      : { lanes: [{ name: "1つの流れ", tasks: range(v.count, (i) => [{ name: `解析${i + 1}`, kind: "通信", ms: v.parse }, { name: `実行${i + 1}`, ms: v.run }]).flat() }] }
  });
  entry(D, "空きに応じて仕事を配る", "near", {
    how: "全部の問い合わせで働き手の数を分け合い、空いたら次を入れる。", causes: ["計算"],
    claim: "問い合わせを待ち行列に溜め、資源の空きに応じて順に流す。",
    ours: "CPU の枠を、サーバー全体で論理コアの数だけ用意します。枠が空くまで次の仕事は待ちます。ディスクを待つ間は、枠をほかの問い合わせへ返します。",
    differs: "問い合わせをまるごと並べる待ち行列ではありません。計算のまとまりごとに枠を借ります。GPU は対象外です。",
    when: "同時の問い合わせが多いとき。1件だけなら変わりません。", figures: ["CPU の枠を全体で共有", "読み書きの待ち中は枠を返す"], source: "Seamless/Execution/CpuScheduler.cs"
  }, {
    knobs: [{ id: "queries", label: "同時の問い合わせ", min: 1, max: 8, value: 3, unit: "件" }, { id: "cores", label: "論理コア", min: 2, max: 16, value: 8, unit: "個" }], sides: ["問い合わせごとに用意", "全体で分け合う"],
    why: "コアより多い働き手を動かしても、計算は速くなりません。切り替えの手間と、作業メモリだけが増えます。",
    draw: (v, after) => { const all = v.queries * v.cores, on = after ? v.cores : all; return { cells: { columns: v.cores, items: range(all, (i) => [`Q${i % v.queries + 1}`, i < v.cores ? "use" : after ? "off" : "waste"]) }, bars: [{ label: "同時に動く働き手", value: on, text: `${on} 人` }, { label: "コアを取り合う人", value: on - v.cores, text: `${on - v.cores} 人`, kind: "錠待ち" }], say: after ? "薄いマスは、枠が空くのを待つ仕事です。" : "色の付いたマスの全員が、同じコアを取り合います。" }; }
  });

  const E = "メモリの置き方と GPU";
  entry(E, "ページ境界にそろえる", "near", {
    how: "置き場の始まりを、区切りのよい番地にする。", causes: ["メモリ待ち"],
    claim: "置き場の大きさと始まりを、OS のページの境目にそろえる。",
    ours: "表の塊と索引の始まりは、64バイトの境目にそろえます。これは CPU がメモリを一度に運ぶ大きさです。OS のページ（4 KB）には、そろえていません。",
    differs: "OS の覚えを通さずに読み書きする別の部品では、ドライブが求める単位にそろえます。こちらは速さだけでなく、そろえないと読めないためです。",
    when: "1件が小さく、ばらばらの場所を読むとき。", figures: ["8バイトの索引枠", "64区画に分ける"], source: `${P}RowTable.cs（AlignedAlloc）、Seamless/Collections/Persisted/NativeUnbufferedStream.cs`
  }, {
    knobs: [{ id: "shift", label: "始まりのずれ", min: 0, max: 63, value: 20, unit: "バイト" }, { id: "size", label: "1件の大きさ", options: ["8バイト", "32バイト", "64バイト", "100バイト"], value: 2 }], sides: ["そろえない", "64バイトにそろえる"],
    why: "1件が2つの区切りにまたがると、メモリを2回運びます。始まりをそろえると、64バイト以下の件はまたがりません。",
    draw: (v, after) => { const size = [8, 32, 64, 100][v.size], from = after ? 0 : v.shift; let lines = 0, split = 0; for (let i = 0; i < 100; i++) { const a = Math.floor((from + i * size) / 64), b = Math.floor((from + i * size + size - 1) / 64); lines += b - a + 1; split += b > a; } return { cells: { columns: 16, items: range(48, (i) => { const at = i * 8; return [i % 8 ? "" : `${at}`, at + 7 >= from && at < from + size ? "use" : at % 128 < 64 ? "" : "off"]; }) }, bars: [{ label: "100件を別々に読むとき、運ぶ回数", value: lines, text: `${lines} 回`, kind: "メモリ待ち" }, { label: "またがる件", value: split, text: `${split} 件`, kind: "メモリ待ち" }], say: "1マスは8バイト、濃さの変わり目が64バイトの区切りです。色の所が最初の1件です。" }; }
  });
  entry(E, "TLB に合わせて大きさを決める", "none", {
    how: "番地の変換を覚える表に、よく使う範囲が収まるようにする。", causes: ["メモリ待ち"],
    claim: "同時に使う範囲と、TLB（番地の変換を覚える CPU の表）の大きさから、ページの大きさを決める。",
    ours: "TLB を調べたり、それに合わせて大きさを決めたりする処理は、見つかりませんでした。塊の64 KB も、TLB から決めた値だという記録はありません。",
    differs: "TLB ではなく、CPU の別の覚え（キャッシュ）に向けた工夫はあります。索引の1件を8バイトに詰めることと、次に使う場所を先に知らせる命令です。",
    when: "使う範囲が数 MB を超え、ばらばらの場所を引くとき。", figures: ["8バイトの索引枠", "メモリの先読み(CPUへの合図)"], source: "Seamless と Benchmark のコードを TLB で検索して、該当なし"
  }, {
    knobs: [{ id: "mb", label: "使う範囲", min: 1, max: 16384, value: 512, log: true, unit: "MB" }, { id: "slots", label: "TLB の件数", min: 64, max: 4096, value: 1536, log: true, unit: "件" }], sides: ["4 KB ごと", "2 MB ごと"],
    why: "見込みの理由: TLB に入らない場所を引くと、番地の変換からやり直します。1件が覚える範囲を広げると、入る割合が増えます。SeamlessDB で詰まりになっているかは、まだ確かめていません。",
    draw: (v, after) => { const page = after ? 2048 : 4, need = Math.ceil(v.mb * 1024 / page), hit = Math.min(1, v.slots / need); return { bars: [{ label: "必要な変換", value: need, text: `${need.toLocaleString("ja-JP")} 件`, kind: "メモリ待ち" }, { label: "TLB に入らない割合", value: 100 - hit * 100, text: `${Math.round(100 - hit * 100)}%`, kind: "メモリ待ち" }] }; }, note: "場所を均等に引くとした計算です。TLB の件数は例で、CPU ごと、ページの大きさごとに違います。"
  });
  entry(E, "大きなページ", "none", {
    how: "OS のメモリの単位を、4 KB から2 MB などに広げる。", causes: ["メモリ待ち"],
    claim: "2 MB や1 GB のページを使い、TLB に入らない回数を大きく減らす。",
    ours: "使っていません。大きなページを頼む処理は、表の保存先にも作業メモリにもありませんでした。",
    differs: "塊は64 KB ごとに確保し、溢れたら1つずつ手放します。2 MB にまとめると、中の1塊でも使っている間は返せません。これは構造から考えた推測で、試した記録はありません。",
    when: "溢れない大きな表で、ばらばらに引くとき。Windows では、使う人に特別な権限も要ります。", figures: ["最近使わない塊から移す", "いちばん使う表から空ける"], source: "Seamless のコードを LargePage、MEM_LARGE、HugePage で検索して、該当なし"
  }, {
    knobs: [{ id: "free", label: "手放す塊", min: 0, max: 128, value: 64, unit: "個" }, { id: "order", label: "手放す場所", options: ["ばらばら", "端から続けて"], value: 0 }], sides: ["塊ごとに確保（製品）", "2 MB ごとに確保（元の案）"],
    why: "確かめるべき損の例です。TLB の面では得をする見込みがありますが、使わない塊を手放してもメモリが返らないことがあります。どちらが勝つかは測っていません。",
    draw: (v, after) => { const gone = new Set(range(v.free, (i) => v.order ? i : i * 37 % 128)), stuck = (i) => after && range(32, (k) => (i >> 5) * 32 + k).some((k) => !gone.has(k)), held = range(128, (i) => !gone.has(i) || stuck(i)).filter(Boolean).length; return { cells: { columns: 32, items: range(128, (i) => ["", !gone.has(i) ? "use" : stuck(i) ? "waste" : "off"]) }, bars: [{ label: "OS に返せないメモリ", value: held * 64 / 1024, text: `${(held * 64 / 1024).toFixed(1)} MB`, kind: "割り当て" }], say: "1行が2 MB です。だいだい色のマスは、使わないのに返せない塊です。" }; }
  });
  entry(E, "GPU で計算し、転送を重ねる", "none", {
    how: "データを GPU へ送りながら、前の分を計算する。", causes: ["通信", "計算"],
    claim: "ILGPU を使い、転送と計算を重ねて、大量の計算を GPU に任せる。",
    ours: "GPU で計算する処理はありません。ILGPU も使っていません。並列の計算は CPU のコアと SIMD で行います。",
    differs: "同じ「重ねる」考え方は、ディスクの先読みで使っています。", when: "1件の計算が重く、送る量が少ないとき。表を絞り込むだけの処理は、送る時間で損をしやすくなります。",
    figures: ["まとめて計算する命令(SIMD)", "区画ごとの並列全件読み"], source: "Seamless と Benchmark のコードを ILGPU で検索して、該当なし"
  }, {
    knobs: [{ id: "send", label: "1回分の転送", min: 1, max: 20, value: 6 }, { id: "cpu", label: "CPU での計算", min: 1, max: 60, value: 10 }, { id: "times", label: "GPU の計算の速さ", min: 1, max: 50, value: 10, unit: "倍" }], sides: ["CPU で計算（製品）", "GPU へ送って計算（元の案）"],
    why: "見込みの理由: 計算が転送より長いときだけ得をします。短いと、詰まりが計算から転送へ移るだけです。SeamlessDB では試していません。",
    draw: (v, after) => after ? { lanes: [{ name: "転送", tasks: range(4, (i) => ({ id: `t${i}`, name: `送る${i + 1}`, kind: "通信", ms: v.send })) }, { name: "GPU", tasks: range(4, (i) => ({ name: `計算${i + 1}`, ms: v.cpu / v.times, after: [`t${i}`] })) }] } : { lanes: [{ name: "CPU", tasks: range(4, (i) => ({ name: `計算${i + 1}`, ms: v.cpu })) }] }
  });

  window.OptimizationCatalog = { areas: [A, B, C, D, E], states: { use: "採用している", new: "実装済み・取り込み待ち", near: "近い物がある", none: "ない" }, items };
})();
