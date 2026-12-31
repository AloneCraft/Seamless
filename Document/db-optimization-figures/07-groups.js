// 集計・並べ替え・窓の図。
(() => {
  "use strict";
  const { add } = window.OptimizationFigures;
  const range = (n, f) => Array.from({ length: Math.max(0, n) }, (_, i) => f(i));
  /** 同じ種からは、いつも同じ並びが出る乱数。 */
  const random = (seed) => () => { seed = (seed + 0x6D2B79F5) | 0; let t = Math.imul(seed ^ seed >>> 15, 1 | seed); t = t + Math.imul(t ^ t >>> 7, 61 | t) ^ t; return ((t ^ t >>> 14) >>> 0) / 4294967296; };
  const shuffled = (list, seed) => { const next = random(seed), a = [...list]; for (let i = a.length - 1; i > 0; i--) { const j = Math.floor(next() * (i + 1)); [a[i], a[j]] = [a[j], a[i]]; } return a; };
  /** 併合で並べ、比べた回数も返す。 */
  function sorted(list, order = (a, b) => a - b) {
    if (list.length < 2) return { list: [...list], compared: 0 };
    const half = list.length >> 1, a = sorted(list.slice(0, half), order), b = sorted(list.slice(half), order), out = [];
    let compared = a.compared + b.compared, i = 0, j = 0;
    while (i < a.list.length && j < b.list.length) { compared++; out.push(order(a.list[i], b.list[j]) <= 0 ? a.list[i++] : b.list[j++]); }
    return { list: [...out, ...a.list.slice(i), ...b.list.slice(j)], compared };
  }

  add("行を持たない集計", {
    knobs: [{ id: "rows", label: "行", min: 1, max: 64, value: 40, unit: "行" }, { id: "keys", label: "キー", min: 1, max: 32, value: 6, unit: "個" }, { id: "how", label: "集計", options: ["合計", "重複を除いた合計"] }],
    sides: ["並べてから足す", "途中の値だけ持つ"],
    why: "前は、全部の行を持ってキーの順に並べ、同じキーを続けて足しました。後は、キーごとに最初の行と途中の合計だけを持ち、読んだ行はすぐ捨てます。持つ量は行の数からキーの数へ減り、溢れにくくなります。最後に並べるのもキーだけです。詰まりは、並べ替えから、キーを探すメモリ待ちへ移ります。",
    draw: (v, after) => {
      const next = random(6), rows = range(v.rows, (i) => [Math.floor(next() * v.keys), i % 9 + 1]), keys = [...new Set(rows.map((r) => r[0]))], light = after && !v.how;
      const compared = light ? sorted(keys).compared : sorted(rows, (a, b) => a[0] - b[0]).compared;
      return {
        boxes: light ? sorted(keys).list.map((k) => { const own = rows.filter((r) => r[0] === k); return { title: `キー${k}`, chips: [[`合計 ${own.reduce((s, r) => s + r[1], 0)}`, "use"]] }; }) : [{ title: "持っている行（キー:値）", chips: sorted(rows, (a, b) => a[0] - b[0]).list.map((r) => [`${r[0]}:${r[1]}`, "waste"]) }],
        rows: [["行", v.rows], ...(light ? [["途中の値", "探して足す", v.rows, keys.length], ["キーを並べる", "比べる", compared, keys.length]] : [["並べ替え", "比べる", compared, v.rows], ["集計", "足す", v.rows, keys.length]]), ["結果", keys.length]], bars: [{ label: "持つ物", value: light ? keys.length : v.rows, text: light ? `${keys.length} キー` : `${v.rows} 行`, kind: "割り当て" }, { label: "並べるために比べた", value: compared, text: `${compared} 回` }, { label: "キーを探した", value: light ? v.rows : 0, text: `${light ? v.rows : 0} 回`, kind: "メモリ待ち" }],
        say: light ? "行は足したらすぐ捨てます。" : after ? "見た値を全部覚えないと重複が分からないので、対象外です。並べてから足します。" : "足し始める前に、全部の行を持ちます。"
      };
    },
    verdict: (v, a, b) => (v.how ? "対象外なので、前と同じです。文字列の最小・最大も対象外です。" : b.bars[0].value * 2 > a.bars[0].value ? "ほとんどの行でキーが違うと、持つ量はあまり減りません。" : "同じキーの行が多いほど、持つ量が減ります。")
  });

  add("入り切らないキーだけ並べ替え", {
    knobs: [{ id: "room", label: "メモリに入るキー", min: 1, max: 12, value: 5, unit: "個" }, { id: "order", label: "よく出るキー", options: ["先に来る", "後から来る"] }, { id: "skew", label: "よく出るキーの行", min: 10, max: 90, value: 70, step: 10, unit: "%" }],
    sides: ["全部の行を書く", "後から来たキーだけ書く"],
    why: "メモリが一杯になっても、もう持っているキーの行は、そのまま足せます。ファイルへ書くのは、一杯になった後に初めて出たキーの行だけです。よく出るキーが先に来れば、書く行は大きく減ります。1つのキーが両方に分かれることはないので、足す順も変わりません。残る詰まりは、書いた行を並べるディスクの読み書きです。",
    draw: (v, after) => {
      const n = 64, hot = Math.round(n * v.skew / 100), next = random(12), head = v.order ? [] : [0, 1, 2], rest = range(n - head.length, (i) => (i < hot - head.length ? i % 3 : 3 + Math.floor(next() * 9)));
      const cold = v.order ? range(9, (i) => i + 3) : [], rows = [...head, ...cold, ...shuffled(v.order ? range(n - 9, (i) => (i < hot ? i % 3 : 3 + i % 9)) : rest, 8)].slice(0, n), kept = new Set();
      let full = false, written = 0;
      const items = rows.map((k) => { if (after && !kept.has(k)) { full = full || kept.size >= v.room; if (!full) kept.add(k); } const file = !after || !kept.has(k); if (file) written++; return [k, file ? "waste" : "use"]; });
      return {
        cells: { columns: 16, items },
        boxes: after ? [{ title: "メモリで足し続けるキー", chips: [...kept].map((k) => [k, "use"]) }] : undefined,
        rows: ((all) => [["行", rows.length], ...(after ? [["メモリ", "足す", rows.length - written, kept.size, { from: [["行", rows.length - written]] }]] : []), ["ファイル", "書く", written, written, { from: [["行", written]] }], ["並べて集計", "足す", written, all - kept.size], ["結果", all, { from: [...(after ? ["メモリ"] : []), "並べて集計"] }]])(new Set(rows).size), bars: [{ label: "ファイルへ書いた行", value: written, text: `${written} 行`, kind: "ディスク" }],
        say: after ? "青はその場で足した行、だいだい色はファイルへ書いて並べる行です。数字はキーです。" : "入り切らないと分かったら、全部の行をファイルで並べます。"
      };
    },
    verdict: (v, a, b) => (b.bars[0].value === 0 ? "全部のキーがメモリに入ったので、1行も書きません。" : b.bars[0].value > a.bars[0].value * 0.6 ? "よく出るキーがメモリに入れなかったので、書く行はあまり減りません。" : "よく出るキーを先に持てたので、書く行が大きく減りました。")
  });

  add("先頭のグループだけ集約", {
    knobs: [{ id: "take", label: "取るグループ", min: 1, max: 8, value: 1, unit: "個" }, { id: "keys", label: "全部のグループ", min: 1, max: 8, value: 6, unit: "個" }],
    sides: ["全部足してから取る", "取る分だけ足す"],
    why: "グループの並びは、キーが最初に出た順です。必要な数のグループができたら、その後に出た新しいキーは答えに入りません。その行は足さずに捨てます。ただし、取るグループの続きは後からも来るので、行は最後まで読みます。詰まりは、足す計算から、行を読む時間へ移ります。",
    draw: (v, after) => {
      const next = random(13), rows = range(64, (i) => (i < v.keys ? i : Math.floor(next() * v.keys))), made = new Set();
      let added = 0;
      const items = rows.map((k) => { if (!made.has(k) && (!after || made.size < v.take)) made.add(k); if (made.has(k)) added++; return [k, made.has(k) ? k < v.take ? "use" : "waste" : "off"]; });
      return {
        cells: { columns: 16, items },
        rows: ((take) => [["行", 64], ...(after ? [["キーを見る", "見る", 64, added, { drop: true }]] : []), ["集計", "足す", added, made.size], ["Take", "取る", null, take, { drop: true }], ["結果", take]])(Math.min(v.take, made.size)), bars: [{ label: "読んだ行", value: 64, text: "64 行", kind: "メモリ待ち" }, { label: "足した行", value: added, text: `${added} 行` }, { label: "作ったグループ", value: made.size, text: `${made.size} 個`, kind: "割り当て" }],
        code: `rows.GroupBy(x => x.Key).Select(g => g.Sum()).Take(${v.take})`,
        say: after ? "灰色の行は、キーを見ただけで捨てました。" : "だいだい色の行は足しましたが、答えに出ません。"
      };
    },
    verdict: (v, a, b) => (v.take >= v.keys ? "全部のグループを使うなら、前と同じです。" : `足す行が ${a.bars[1].value} から ${b.bars[1].value} に減りました。読む行は同じです。`)
  });

  add("番号で数える件数表", {
    knobs: [{ id: "width", label: "キーの幅", min: 2, max: 512, value: 16, log: true, unit: "種類" }, { id: "rows", label: "行", min: 1, max: 200, value: 120, unit: "行" }],
    sides: ["ハッシュで数える", "番号で数える"],
    why: "キーが「100で割った余り」や1バイトの値なら、取りうる範囲は動かす前に分かります。範囲の分だけ配列を用意すれば、キーがそのまま置き場所になります。混ぜる、桶を選ぶ、比べる、が1回の足し算に変わります。詰まりは、キーを読む時間だけになります。幅が広いと、使わないマスを用意する手間が残ります。",
    draw: (v, after) => {
      const width = Math.round(v.width), next = random(17), direct = after && width <= 256, count = new Map();
      range(v.rows, () => { const k = Math.floor(next() * width); count.set(k, (count.get(k) ?? 0) + 1); });
      const items = direct ? range(width, (k) => [count.get(k) ?? "", count.has(k) ? "use" : "off"]) : [...count].slice(0, 256).map(([k, n]) => [`${k}:${n}`, ""]);
      return {
        lanes: [{ name: "数える", tasks: direct ? [{ name: "配列を用意する", kind: "割り当て", ms: 0.2 + width * 0.01 }, { name: "番号の所へ足す", ms: v.rows * 0.02 }] : [{ name: "表を作る", kind: "割り当て", ms: 0.3 + count.size * 0.04 }, { name: "混ぜる", ms: v.rows * 0.03 }, { name: "桶へ飛んで比べる", kind: "メモリ待ち", ms: v.rows * 0.06 }] }],
        cells: { columns: direct ? 32 : 16, items },
        say: direct ? `${width} マスのうち ${count.size} マスを使いました。数字は件数です。` : after ? "範囲が広いので、ハッシュのままです。" : "「キー:件数」を、出た順に持ちます。"
      };
    },
    verdict: (v, a, b) => (v.width > 256 ? "使うのは、余り・ビットの切り出し・1バイトのキーなど、範囲が狭いと確かに分かる形だけです。" : b.time.total < a.time.total * 0.8 ? "範囲が狭く、行が多いほど得です。" : "行が少ないのに幅が広いと、配列を用意する手間で損をします。")
  });

  add("複数の集計を1回の走査で(29f)", {
    knobs: [{ id: "count", label: "集計", min: 1, max: 5, value: 5, unit: "個" }, { id: "place", label: "行のある所", options: ["ディスク", "メモリ"] }, { id: "distinct", label: "重複の除去", options: ["なし", "あり"] }],
    sides: ["集計ごとに読む", "1回で全部足す"],
    why: "合計、件数、最小などは、同じ行から計算できます。1行を読んだ所で全部の途中の値を更新すれば、読むのは1回です。足す計算の量は変わりません。詰まりが読む時間のときに大きく効き、残る詰まりは1回分の読み取りと計算です。",
    draw: (v, after) => {
      const names = ["件数", "合計", "最小", "最大", "平均"].slice(0, v.count), read = { name: "表を読む", kind: v.place ? "メモリ待ち" : "ディスク", ms: v.place ? 2 : 10 }, one = after && !v.distinct;
      return { lanes: [{ name: "集計", tasks: one ? [read, ...names.map((name) => ({ name, ms: 1 }))] : names.flatMap((name) => [read, { name, ms: v.distinct ? 3 : 1 }]) }], say: one ? `読むのは1回。1行ごとに ${v.count} つの値を更新します。` : after ? "重複を除く集計は、この手法の対象外です。" : `同じ表を ${v.count} 回読みます。` };
    },
    verdict: (v) => (v.distinct ? "対象外なので、差はありません。" : v.count === 1 ? "集計が1つなら、前と同じです。" : `読む回数が ${v.count} 回から1回になりました。計算の量は同じです。`)
  });

  add("集計でグループを作らない融合", {
    knobs: [{ id: "rows", label: "行", min: 2, max: 24, value: 14, unit: "行" }, { id: "use", label: "グループの使い方", options: ["合計だけ", "中の行も返す"] }],
    sides: ["グループを作って足す", "読みながら足す"],
    steps: (v) => v.rows + 1,
    why: "グループの中の行は、合計を出すと捨てられます。それなら配列へ入れず、読んだ値を途中の合計へ足せば足ります。キーごとの配列と、その伸ばし直しが消えます。残る手間は、キーを探すことと足すことです。中の行を返すクエリでは、行が要るので使えません。",
    draw: (v, after) => {
      const next = random(3), rows = range(v.rows, (i) => [["A", "B", "C"][Math.floor(next() * 3)], i % 7 + 1]), read = rows.slice(0, v.step), light = after && !v.use, groups = new Map();
      let made = 0;
      for (const [k, n] of read) { if (!groups.has(k)) groups.set(k, []); const g = groups.get(k); if (!light && (g.length === 0 || (g.length & g.length - 1) === 0)) made++; g.push(n); }
      const total = (g) => g.reduce((a, b) => a + b, 0), last = read.at(-1)?.[0];
      return {
        boxes: [{ title: "まだ読んでいない行", chips: rows.slice(v.step).map((r) => r.join(":")), empty: "全部読んだ" }, ...["A", "B", "C"].map((k) => { const g = groups.get(k); return { title: `グループ${k}`, on: k === last, empty: "まだない", chips: !g ? [] : light ? [[`合計 ${total(g)}`, "use"]] : g.map((n, i) => [n, i === g.length - 1 && k === last ? "now" : ""]) }; })],
        bars: [{ label: "持っている値", value: light ? groups.size : read.length, text: `${light ? groups.size : read.length} 個`, kind: "メモリ待ち" }, { label: "作った配列", value: made, text: `${made} 個`, kind: "割り当て" }],
        say: light ? "行が増えても、持つ値はキーの数だけです。" : after ? "中の行を返すので、グループを作ります。" : v.step === v.rows ? "ここから、グループごとに足します。" : "読んだ値を、グループの配列へ入れます。"
      };
    },
    verdict: (v) => (v.use ? "中の行が要るので、前と同じです。" : v.step === 0 ? "「次へ」で1行ずつ読みます。" : "行が多く、キーが少ないほど、作らずに済む物が増えます。")
  });

  add("区切りを並べて一度にたどる並べ替え", {
    knobs: [{ id: "runs", label: "区切り", min: 1, max: 8, value: 6, unit: "個" }, { id: "size", label: "1つの区切りの行", min: 2, max: 6, value: 4, unit: "行" }],
    sides: ["2つずつまとめ直す", "全部を同時にたどる"],
    steps: (v) => v.runs * v.size + 1,
    why: "メモリに入らない行は、並べた区切りにして書きます。2つずつまとめると、段を重ねるたびに全部の行を書き直します。全部の区切りの先頭だけを同時に見れば、書き直さずに小さい順に返せます。区切りは1本のファイルに続けて置くので、書くのも順です。詰まりは、くり返すディスクの読み書きから、先頭を比べる計算へ移ります。",
    draw: (v, after) => {
      const n = v.runs * v.size, all = shuffled(range(n, (i) => i + 1), 19), runs = range(v.runs, (i) => sorted(all.slice(i * v.size, (i + 1) * v.size)).list), passes = Math.ceil(Math.log2(v.runs)), out = v.step, live = runs.filter((r) => r.some((x) => x > out)).length;
      const rewritten = after ? 0 : passes * n;
      return {
        boxes: [...runs.map((r, i) => ({ title: `区切り${i + 1}`, chips: r.map((x) => [x, x <= out ? "off" : after ? x === out + 1 ? "now" : r.find((y) => y > out) === x ? "head" : "" : "waste"]), on: after && r.includes(out + 1) })), { title: "返した行", chips: range(out, (i) => [i + 1, "use"]), empty: "まだない" }],
        bars: [{ label: "最初に書いた", value: n, text: `${n} 行`, kind: "ディスク" }, { label: "書き直した", value: rewritten, text: `${rewritten} 行分`, kind: "ディスク" }, { label: "同時に持つ行", value: after ? live : 2, text: `${after ? live : 2} 行`, kind: "割り当て" }],
        say: after ? "メモリに置くのは、区切りごとの先頭の1行だけです。" : passes ? `返す前に、全部の行を ${passes} 段書き直します。` : "区切りが1つなら、まとめ直しは要りません。"
      };
    },
    verdict: (v) => (v.runs === 1 ? "区切りが1つなら、差はありません。" : "書き直しが消えます。区切りが多すぎてメモリに先頭を置けないとき（多くても1,024個まで）だけ、先にいくつかをまとめます。")
  });

  add("先頭の件数だけを持つ並べ替え", {
    knobs: [{ id: "take", label: "取る件数", min: 1, max: 32, value: 6, unit: "件" }, { id: "skip", label: "飛ばす件数", min: 0, max: 64, value: 0, unit: "件" }, { id: "order", label: "入力の並び", options: ["ばらばら", "小さい順", "大きい順"] }],
    sides: ["全部持って並べる", "必要な数の2倍まで持つ"],
    why: "先頭の100件だけなら、101番目より後の行は返しません。必要な数の2倍たまるごとに並べ、後ろ半分を捨てます。そのとき「いまの最後の値」が決まるので、それ以上の行は読んだ所で捨てます。持つ量が決まるので、溢れません。詰まりは、並べ替えから、行を読む時間へ移ります。",
    draw: (v, after) => {
      const n = 96, first = v.skip + v.take, next = v.order === 0 ? shuffled(range(n, (i) => i), 23) : v.order === 1 ? range(n, (i) => i) : range(n, (i) => n - 1 - i);
      if (!after) return { cells: { columns: 16, items: next.map((x) => [x, x < first && x >= v.skip ? "use" : "waste"]) }, rows: ((out) => [["行", n], ["並べ替え", "比べる", sorted(next).compared, n], ["先頭を取る", "取る", null, out, { drop: true }], ["結果", out]])(Math.min(v.take, n - v.skip)), bars: [{ label: "いちばん多く持った", value: n, text: `${n} 行`, kind: "割り当て" }, { label: "比べた", value: sorted(next).compared, text: `${sorted(next).compared} 回` }], say: "青の行だけが答えですが、全部を持って並べます。" };
      let kept = [], last = Infinity, most = 0, compared = 0, tests = 0;
      const items = next.map((x) => {
        if (last < Infinity) { compared++; tests++; if (x >= last) return [x, "off"]; }
        kept.push(x); most = Math.max(most, kept.length);
        if (Math.floor(kept.length / 2) >= first) { const s = sorted(kept); compared += s.compared; kept = s.list.slice(0, first); last = kept.at(-1); }
        return [x, x < first && x >= v.skip ? "use" : "waste"];
      });
      compared += sorted(kept).compared;
      return { cells: { columns: 16, items }, rows: ((stay, out) => [["行", n], ["境目", "比べる", tests, stay, { drop: true }], ["並べ替え", "比べる", compared - tests, out, { drop: true }], ["結果", out]])(items.filter((c) => c[1] !== "off").length, Math.min(v.take, n - v.skip)), bars: [{ label: "いちばん多く持った", value: most, text: `${most} 行`, kind: "割り当て" }, { label: "比べた", value: compared, text: `${compared} 回` }], say: `灰色の ${items.filter((c) => c[1] === "off").length} 行は、読んだ所で捨てました。だいだい色は、一度持ってから捨てた行です。` };
    },
    verdict: (v, a, b) => (b.bars[0].value >= a.bars[0].value ? "飛ばす分も持つので、全部持つのと同じになりました。" : b.bars[1].value > a.bars[1].value ? v.order === 2 ? "持つ量は減りますが、大きい順に来ると捨てられず、何度も並べます。" : "持つ量は減りますが、必要な数が多いので、比べる回数は減りません。" : "持つ量も、比べる回数も減りました。")
  });

  add("必要な区間だけ整列", {
    knobs: [{ id: "skip", label: "飛ばす件数", min: 0, max: 63, value: 24, unit: "件" }, { id: "take", label: "取る件数", min: 1, max: 64, value: 8, unit: "件" }],
    sides: ["全体を並べる", "要る区間だけ並べる"],
    why: "真ん中の値を1つ選び、小さい物を左、大きい物を右へ分けます。返す区間を含まない側は、もう並べる必要がありません。含む側だけを、また分けます。比べる回数は、全体を並べるより少なくなります。全部の値を1回は見る手間は、最後まで残ります。",
    draw: (v, after) => {
      const n = 64, map = shuffled(range(n, (i) => i), 29), min = after ? v.skip : 0, max = after ? Math.min(n - 1, v.skip + v.take - 1) : n - 1;
      let compared = 0;
      const split = (left, right) => {
        while (left < right) {
          let i = left, j = right;
          const x = map[i + (j - i >> 1)];
          do {
            while (compared++, map[i] < x) i++;
            while (compared++, map[j] > x) j--;
            if (i <= j) { [map[i], map[j]] = [map[j], map[i]]; i++; j--; }
          } while (i <= j);
          if (left <= j && min <= j && max >= left) split(left, j);
          if (min <= right && max >= i) left = i; else break;
        }
      };
      split(0, n - 1);
      return {
        cells: { columns: 16, items: map.map((x, i) => [x, i >= v.skip && i < v.skip + v.take ? "use" : after ? "off" : "waste"]) },
        bars: [{ label: "比べた", value: compared, text: `${compared} 回` }],
        say: after ? "灰色の所は、おおまかに分けただけで、並べ終えていません。" : "だいだい色の所も並べましたが、返しません。"
      };
    },
    verdict: (v, a, b) => (b.bars[0].value >= a.bars[0].value ? "全部の区間が要るなら、差はありません。" : `比べる回数が ${Math.round(b.bars[0].value / a.bars[0].value * 100)}% になりました。`)
  });

  add("比べる処理を直接呼ぶ整列", {
    knobs: [{ id: "rows", label: "行", min: 2, max: 512, value: 128, log: true, unit: "行" }, { id: "key", label: "キー", options: ["数値", "文字列（照合順序あり）"] }],
    sides: ["間接に呼ぶ", "その場に埋め込む"],
    why: "並べ替えは、比べる処理を何百回も呼びます。比べ方を構造体の型引数にすると、呼び先が作るときに決まり、比べる処理をその場に埋め込めます。比べる回数は同じで、1回ごとの呼び出しだけが消えます。詰まりは、比べる計算そのものへ移ります。",
    draw: (v, after) => {
      const { compared } = sorted(shuffled(range(Math.round(v.rows), (i) => i), 31));
      return {
        lanes: [{ name: `${compared} 回比べる`, tasks: [...(after ? [] : [{ name: "呼び出し", kind: "その他", ms: compared * 0.02 }]), { name: "比べる", ms: compared * (v.key ? 0.2 : 0.01) }] }],
        code: after ? "static void SortIndexes<TComparer>(Span<int> indexes, TComparer comparer)\n    where TComparer : struct, IComparer<int>" : "Array.Sort(indexes, 0, count, (IComparer<int>)comparer)",
        say: after ? "呼び先は、型で決まっています。" : "1回ごとに、呼び先を表から探します。"
      };
    },
    verdict: (v, a, b) => `時間は ${Math.round(b.time.total / a.time.total * 100)}% です。${v.key ? "比べる処理が重いと、呼び出しを消しても差は小さくなります。" : "数値は比べる処理が軽いので、よく効きます。"}`
  });

  add("溢れる並べ替えの比べ方を部品化", {
    knobs: [{ id: "key", label: "キー", options: ["数値", "文字列"] }, { id: "view", label: "見る物", options: ["期待した効き方", "測った結果に合わせた形"], value: 1 }],
    sides: ["そのままの形", "部品にした形"],
    why: "番号の整列で効いたので、上限のある並べ替えでも、比べ方を型引数にして試しました。ここでは、キーと番号と値を一緒に運び、必要なら書き出す仕事が大きく、呼び出しの割合が小さくなります。メモリに収まる測定で、数値は差がなく、文字列は約1割遅くなったので採りませんでした。遅くなった原因は確かめていません。",
    draw: (v, after) => {
      const compare = v.key ? 6 : 1, call = 0.4, base = 10 + compare + call, loss = v.view ? v.key ? call + base * 0.1 : call : 0;
      return {
        lanes: [{ name: "並べ替え", tasks: [{ name: "行を運ぶ", kind: "メモリ待ち", ms: 8 }, { name: "量を見積もる", kind: "割り当て", ms: 2 }, { name: "比べる", ms: compare }, ...(after ? loss ? [{ name: "原因未確認", kind: "その他", ms: loss }] : [] : [{ name: "呼ぶ", kind: "その他", ms: call }])] }],
        say: after ? v.view ? v.key ? "消えた分より大きい遅れが、どこかで増えました。" : "消えたはずの分が、測定では見えませんでした。" : "減るのは、呼ぶ手間だけのはずでした。" : "呼ぶ手間は、全体のごく一部です。"
      };
    },
    verdict: (v) => (v.view ? "速くならなかったので、入れていません。" : "これは試す前の見込みです。測定では、この差は出ませんでした。")
  });

  add("別ファイルに書いてから並べ替え", {
    knobs: [{ id: "spill", label: "入り切らない行", min: 0, max: 100, value: 50, step: 5, unit: "%" }, { id: "drive", label: "ドライブ", options: ["SSD", "HDD"] }],
    sides: ["そのまま並べ替えへ流す（製品）", "いったん別に書く（見送り）"],
    why: "集計で入り切らない行を、先に全部ファイルへ書き、集計が終わってから並べ替える案でした。流れは分かりやすくなりますが、同じ行を2回書き、2回読みます。詰まりのディスクが2倍になるだけなので、採りませんでした。いまは、入り切らない行をそのまま並べ替えへ流します。",
    draw: (v, after) => {
      const io = v.spill * (v.drive ? 0.3 : 0.1);
      return {
        lanes: [{ name: "集計する人", tasks: [{ name: "読んで足す", ms: 5 }, ...(after ? [{ name: "別のファイルに書く", kind: "ディスク", ms: io }, { name: "読み直す", kind: "ディスク", ms: io }] : []), { name: "区切りを並べる", ms: v.spill * 0.05 }, { name: "区切りを書く", kind: "ディスク", ms: io }, { name: "たどって読む", kind: "ディスク", ms: io }] }],
        bars: [{ label: "ファイルへ書く行", value: v.spill * (after ? 2 : 1), text: `全体の ${v.spill * (after ? 2 : 1)}%`, kind: "ディスク" }],
        say: after ? "並べる前の行を、1回余分に書いて読みます。" : "行は、並べた区切りとして1回だけ書きます。"
      };
    },
    verdict: (v) => (v.spill ? "余分な書き込みの分だけ、見送った案の方が遅くなります。" : "溢れなければ、どちらも書かないので同じです。")
  });

  add("すでに並んでいれば省く", {
    knobs: [{ id: "bad", label: "順番の違う行", min: 0, max: 16, value: 0, unit: "行" }, { id: "at", label: "最初に違う場所（違う行があるとき）", min: 2, max: 48, value: 40, unit: "行目" }],
    sides: ["いつも並べる", "確かめてから並べる"],
    why: "隣どうしを頭から比べ、一度も逆になっていなければ、もう並んでいます。64行なら63回比べるだけで、並べ替えを丸ごと省けます。逆の所を見つけたら、そこでやめて普通に並べます。無駄になるのは、そこまでの確認だけです。",
    draw: (v, after) => {
      const list = range(64, (i) => i + 1);
      range(v.bad, (i) => { const p = v.at - 1 + i; if (p < 64) list[p] = i ? list[p] : 0; });
      if (v.bad > 1) { const part = shuffled(list.slice(v.at, Math.min(64, v.at + v.bad - 1)), 37); list.splice(v.at, part.length, ...part); }
      let checked = 0, bad = -1;
      for (let i = 1; i < 64 && bad < 0; i++) { checked++; if (list[i] < list[i - 1]) bad = i; }
      const need = !after || bad >= 0, compared = need ? sorted(list).compared : 0;
      return {
        cells: { columns: 16, items: list.map((x, i) => [x, !after ? "" : i === bad ? "now" : bad < 0 || i < bad ? "use" : "off"]) },
        bars: [{ label: "確かめる", value: after ? checked : 0, text: `${after ? checked : 0} 回` }, { label: "並べる", value: compared, text: `${compared} 回` }],
        say: after ? bad < 0 ? "最後まで順番どおりなので、並べません。" : `${bad + 1}行目で逆になったので、並べ替えへ進みます。` : "もう並んでいるかは見ません。"
      };
    },
    verdict: (v) => (v.bad ? "1行でも違うと省けません。確かめた分だけ少し損です。違いが早く見つかるほど、損は小さくなります。" : "確かめるだけで終わりました。")
  });

  add("累計の窓は途中の値だけ", {
    knobs: [{ id: "rows", label: "行", min: 1, max: 16, value: 12, unit: "行" }, { id: "parts", label: "区分け", min: 1, max: 16, value: 1, unit: "組" }],
    sides: ["毎回、頭から足す", "前の合計に足す"],
    steps: (v) => v.rows,
    why: "累計は、1行前の答えに今の行を足せば出ます。毎回頭から足すと、足す回数は行の数の2乗に近い形で増えます。途中の値だけを持てば、行の数と同じ回数で済み、前の行をファイルに残す必要もありません。残る手間は、行を順番に並べて読むことです。",
    draw: (v, after) => {
      const n = v.rows, size = Math.ceil(n / Math.min(v.parts, n));
      let adds = 0;
      const items = range(n * n, (at) => { const r = Math.floor(at / n), c = at % n, inside = c <= r && c >= r - r % size, used = inside && (!after || c === r); if (used && r <= v.step) adds++; return [r > v.step || !used ? "" : c + 1, r > v.step ? "off" : used ? r === v.step ? "now" : after ? "use" : "waste" : ""]; });
      const from = v.step - v.step % size, total = range(v.step - from + 1, (i) => from + i + 1).reduce((a, b) => a + b, 0);
      return {
        cells: { columns: n, items },
        bars: [{ label: "ここまでに足した", value: adds, text: `${adds} 回` }],
        say: `縦が答えの行、横が足した値。${v.step + 1}行目の累計は ${total}。${after ? v.step > from ? `前の合計 ${total - v.step - 1} に ${v.step + 1} を足しました。` : "組の最初なので、0から始めます。" : `${v.step - from + 1} 個を足し直しました。`}`
      };
    },
    verdict: (v) => (Math.ceil(v.rows / Math.min(v.parts, v.rows)) === 1 ? "1組に1行なら、どちらも同じ回数です。" : v.step === 0 ? "「次へ」で行を進めると、差が広がります。" : "1組の行が多いほど、差が大きくなります。")
  });

  add("再帰は増えた行だけ使う", {
    knobs: [{ id: "nodes", label: "場所", min: 2, max: 16, value: 8, unit: "か所" }, { id: "shape", label: "道の形", options: ["1本道", "二またに分かれる", "全部となり"] }],
    sides: ["毎回、全部の行を渡す", "増えた行だけを渡す"],
    steps: (v) => [v.nodes, Math.floor(Math.log2(v.nodes)) + 1, 2][v.shape],
    why: "1から行ける場所を、増えなくなるまで探します。前の回より古い行から行ける先は、もう見つけてあります。だから、次の回に渡すのは、いま増えた行だけで足ります。同じ組み合わせを作っては重複で捨てる手間が消えます。残る手間は、新しい行と相手の表をつなぐことです。",
    draw: (v, after) => {
      const to = (x) => (v.shape === 0 ? [x + 1] : v.shape === 1 ? [x * 2, x * 2 + 1] : x === 1 ? range(v.nodes - 1, (i) => i + 2) : []).filter((y) => y <= v.nodes), all = new Set([1]);
      let delta = [1], pass = [], made = 0, dropped = 0, fresh = [], before = [];
      for (let round = 0; round <= v.step; round++) {
        before = [...all]; pass = after ? delta : before; fresh = [];
        for (const y of pass.flatMap(to)) { made++; if (all.has(y)) dropped++; else { all.add(y); fresh.push(y); } }
        delta = fresh;
      }
      return {
        boxes: [{ title: `${v.step + 1}回目に渡す行`, on: true, chips: pass.map((x) => [x, "now"]), empty: "なし" }, { title: "新しく増えた行", chips: fresh.map((x) => [x, "use"]), empty: "増えないので終わり" }, { title: "見つけてある行", chips: before.map((x) => [x, "off"]) }],
        rows: ((now) => [["渡す行", pass.length], ["つなぐ", "作る", now, now], ["重複除去", "調べる", now, fresh.length, { drop: true }], ["増えた行", fresh.length]])(pass.flatMap(to).length), bars: [{ label: "つないで作った行", value: made, text: `${made} 行` }, { label: "重複で捨てた行", value: dropped, text: `${dropped} 行`, kind: "割り当て" }],
        say: after ? "増えた行からだけ、次の場所を探します。" : "前の回と同じ組み合わせも、また作ります。"
      };
    },
    verdict: (v) => (v.shape === 2 ? "1回で全部見つかる形では、くり返しが少ないので差は小さくなります。" : "回数が多いほど、差が大きくなります。") + "1回分の式で増えた行を2か所に使うと答えが欠けるので、1か所だけ使う形に限ります。"
  });

  add("再帰の相手を1回だけ読む", {
    knobs: [{ id: "rounds", label: "くり返し", min: 1, max: 20, value: 10, unit: "回" }, { id: "size", label: "相手の表を読む時間", min: 1, max: 20, value: 8, unit: "（目安）" }],
    sides: ["毎回読み直す", "最初に1回だけ読む"],
    why: "道の表のように、くり返しの間に変わらない相手は、何度読んでも同じです。始めるときに1回だけ読んで、メモリの集合に写します。2回目からは、表を読む時間が消えます。その代わり、写しを置くメモリが要ります。詰まりは、表を読む時間から、つなぐ計算へ移ります。",
    draw: (v, after) => {
      const read = { name: "表を読む", kind: "ディスク", ms: v.size }, join = range(v.rounds, () => ({ name: "つなぐ", ms: 1 }));
      return { lanes: [{ name: "再帰", tasks: after ? [read, { name: "写す", kind: "割り当て", ms: v.size * 0.1 }, ...join] : join.flatMap((j) => [read, j]) }], code: after ? "Set.Recursive(start, roads, (delta, once) => …)" : "Set.Recursive(start, delta => …直接、表を読む…)", say: after ? "写しを、全部の回で使います。" : `同じ表を ${v.rounds} 回読みます。` };
    },
    verdict: (v) => (v.rounds === 1 ? "1回で終わるなら、写す手間の分だけ少し損です。" : "くり返しが多いほど、読む時間の差が開きます。")
  });

  add("端の値だけ読む最小・最大(29i)", {
    knobs: [{ id: "nulls", label: "NULL の行", min: 0, max: 128, value: 32, unit: "行" }, { id: "miss", label: "端から続く、条件に合わない行", min: 0, max: 64, value: 0, unit: "行" }],
    sides: ["全部読む", "端から探す案"],
    why: "値の順に並んだ索引なら、最小は最初の値、最大は最後の値です。先頭に集まる NULL は、半分ずつ絞って飛び越せます。ほかの列の条件が付くと、合う行が見つかるまで端から順に読むので、得は減ります。切り離した試作では比べましたが、製品の取引の中で見えてよい行だけを選ぶ費用は、まだ確かめていません。",
    draw: (v, after) => {
      const n = 128, seen = new Set(), values = n - v.nulls;
      if (!after) range(n, (i) => seen.add(i));
      else {
        let low = 0, high = n;
        while (low < high) { const mid = low + high >> 1; seen.add(mid); if (mid < v.nulls) low = mid + 1; else high = mid; }
        if (values) { const miss = Math.min(v.miss, values - 1); range(miss + 1, (i) => { seen.add(v.nulls + i); seen.add(n - 1 - i); }); }
      }
      return {
        cells: { columns: 32, items: range(n, (i) => [i < v.nulls ? "" : i - v.nulls + 1, seen.has(i) ? after ? i < v.nulls ? "now" : "use" : "waste" : "off"]) },
        rows: ((ends) => [["索引", n], [after ? "端から探す" : "全部比べる", "読む", seen.size, ends, { from: [["索引", seen.size]], drop: true }], ["最小と最大", ends]])(Math.min(2, values)), bars: [{ label: "読んだ行", value: seen.size, text: `${seen.size} 行`, kind: "メモリ待ち" }],
        say: after ? values ? "空のマスは NULL です。色の付いた所だけを読みました。" : "全部 NULL なので、値はないと分かります。" : "並んでいても、全部読みます。"
      };
    },
    verdict: (v, a, b) => (b.bars[0].value > a.bars[0].value / 2 ? "合う行が端の近くにないと、読む行はあまり減りません。" : "読む行は少なくなります。製品に入れるかは未定です。")
  });

  add("グループを飛ばして読む(29j)", {
    knobs: [{ id: "per", label: "1グループの行", min: 1, max: 64, value: 32, log: true, step: 1, unit: "行" }],
    sides: ["全部読む", "次の先頭へ飛ぶ案"],
    why: "「グループ、値」の順に並んだ索引なら、各グループの最初が最小、最後が最大です。間の行を読まず、半分ずつ絞って次のグループの先頭へ飛べます。グループが小さいと、探す手間が残りの行を読む手間を上回り、逆に遅くなります。試作では両方の結果が出ました。どちらを選ぶかの決め方と、製品での費用が未確認です。",
    draw: (v, after) => {
      const n = 128, per = Math.max(1, Math.round(v.per)), group = (i) => Math.floor(i / per), visits = range(n, () => after ? 0 : 1), look = (i) => { visits[i]++; return group(i); };
      if (after) for (let at = 0; at < n;) {
        const g = look(at);
        let low = at + 1, high = n;
        while (low < high) { const mid = low + high >> 1; if (look(mid) <= g) low = mid + 1; else high = mid; }
        look(low - 1);
        at = low;
      }
      const total = visits.reduce((a, b) => a + b, 0), end = (i) => i % per === 0 || i % per === per - 1 || i === n - 1;
      return {
        cells: { columns: 32, items: visits.map((c, i) => [c || "", !c ? "off" : end(i) ? "use" : after ? "now" : "waste"]) },
        rows: ((groups) => [["索引", n], [after ? "端だけ読む" : "全部読む", "読む", total, groups, { from: [["索引", visits.filter(Boolean).length]] }], ["グループ", groups]])(Math.ceil(n / per)), bars: [{ label: "読んだ回数", value: total, text: `${total} 回`, kind: "ディスク" }, { label: "グループ", value: Math.ceil(n / per), text: `${Math.ceil(n / per)} 個`, kind: "その他" }],
        say: after ? "青はグループの端、太い枠は次を探すために見た行です。数字は見た回数です。" : "どのグループも、最初から最後まで読みます。"
      };
    },
    verdict: (v, a, b) => (b.bars[0].value < a.bars[0].value ? "1グループの行が多いので、飛ばす方が少なく済みます。" : "グループが小さいので、飛ばす方が多く読みます。この条件で使うと遅くなります。")
  });

  add("残りのキーだけ並べる(29k)", {
    knobs: [{ id: "per", label: "最初のキーが同じ行", min: 1, max: 64, value: 8, log: true, unit: "行" }],
    sides: ["全体を並べる", "組ごとに並べる案"],
    why: "入力がもう最初のキーの順なら、同じキーの行だけを、次のキーで並べれば済みます。比べる回数が減り、作業の場所は1組分だけです。最初の組が済めば、すぐ行を返せます。全部が同じキーだと、全体を並べるのと同じです。試作はメモリの中だけでした。順番を本当に保証できる入力と、溢れるときの費用は確かめていません。",
    draw: (v, after) => {
      const n = 64, per = Math.max(1, Math.round(v.per)), rows = shuffled(range(n, (i) => i), 41).map((b, i) => [Math.floor(i / per), b]), order = (x, y) => x[0] - y[0] || x[1] - y[1];
      const parts = after ? range(Math.ceil(n / per), (g) => sorted(rows.slice(g * per, (g + 1) * per), order)) : [sorted(rows, order)], cuts = after ? parts.length - 1 : 0, compared = parts.reduce((a, p) => a + p.compared, 0) + (after ? n - 1 : 0);
      return {
        cells: { columns: 16, items: rows.map(([g]) => [g, !after ? "waste" : g ? g % 2 ? "" : "off" : "use"]) },
        bars: [{ label: "比べた", value: compared, text: `${compared} 回` }, { label: "最初の行を返すまで", value: parts[0].compared + (after ? Math.min(per, n - 1) : 0), text: `${parts[0].compared + (after ? Math.min(per, n - 1) : 0)} 回` }, { label: "作業の場所", value: after ? Math.min(per, n) : n, text: `${after ? Math.min(per, n) : n} 行分`, kind: "割り当て" }],
        say: after ? `数字は最初のキーです。切れ目を ${cuts} か所見つけ、組ごとに並べます。` : "最初のキーがもう並んでいることを使わず、64行を一度に並べます。"
      };
    },
    verdict: (v) => (v.per >= 40 ? "ほとんどが同じキーなら、切れ目を探す手間の分だけ損です。" : "組が小さいほど、比べる回数と待つ時間が減ります。製品に入れるかは未定です。")
  });

  add("グループの保持列を減らす(29h・29)", {
    knobs: [{ id: "need", label: "集計で使う列", min: 1, max: 13, value: 4, unit: "列" }, { id: "rows", label: "グループの行", min: 1, max: 12, value: 8, unit: "行" }],
    sides: ["全部の列を持つ", "使う列だけ持つ案"],
    why: "重複を除くときは全部の列が要りますが、その後の集計は一部の列しか使いません。グループに入れる前に要らない列を落とせば、割り当てが減ります。割り当ては減りましたが、時間の差は、集計の試作で測る順番を替えると逆になることがありました。効き目がはっきりしないので、保留しています。",
    draw: (v, after) => {
      const keep = after ? v.need : 13, count = keep * v.rows;
      return {
        cells: { columns: 13, items: range(13 * v.rows, (i) => { const c = i % 13; return [c >= keep ? "" : c + 1, c < v.need ? "use" : after ? "off" : "waste"]; }) },
        bars: [{ label: "重複を調べる値", value: 13 * v.rows, text: `${13 * v.rows} 個` }, { label: "グループに持つ値", value: count, text: `${count} 個`, kind: "割り当て" }],
        say: after ? "横が列、縦が行です。灰色の列は、重複を除いた後に落とします。" : "だいだい色の列は、集計では一度も使いません。"
      };
    },
    verdict: (v) => (v.need === 13 ? "全部の列を使うなら、差はありません。" : "持つ値は減ります。重複を調べる仕事は、どちらも同じです。速くなるとは、まだ言えません。")
  });
})();
