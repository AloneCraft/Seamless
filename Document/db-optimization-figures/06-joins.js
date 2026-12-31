// 結合と検索の図。
(() => {
  "use strict";
  const { add, film, pile } = window.OptimizationFigures;
  const range = (n, f) => Array.from({ length: Math.max(0, n) }, (_, i) => f(i));
  /** 同じ種からは、いつも同じ並びが出る乱数。 */
  const random = (seed) => () => { seed = (seed + 0x6D2B79F5) | 0; let t = Math.imul(seed ^ seed >>> 15, 1 | seed); t = t + Math.imul(t ^ t >>> 7, 61 | t) ^ t; return ((t ^ t >>> 14) >>> 0) / 4294967296; };
  const shuffled = (list, seed) => { const next = random(seed), a = [...list]; for (let i = a.length - 1; i > 0; i--) { const j = Math.floor(next() * (i + 1)); [a[i], a[j]] = [a[j], a[i]]; } return a; };
  const mix = (key) => Math.imul(key, 0x9E3779B1) >>> 0;
  const sum = (list) => list.reduce((a, b) => a + b, 0);

  add("ハッシュ結合", {
    knobs: [{ id: "inner", label: "相手の行", min: 1, max: 16, value: 12, unit: "行" }, { id: "outer", label: "引く行", min: 1, max: 12, value: 8, unit: "行" }, { id: "how", label: "結ぶ条件", options: ["キーが等しい", "キーが以上"] }],
    sides: ["全部と比べる", "検索表で引く"],
    steps: (v) => v.outer,
    why: "キーを混ぜた数で桶に分けておくと、1つの桶だけを見れば済みます。比べる回数は「行×行」から、ほぼ「行+行」に減ります。詰まりは比べる計算から、検索表を作る手間と、桶へ飛ぶメモリ待ちへ移ります。",
    draw: (v, after) => {
      const inner = shuffled(range(v.inner, (i) => i + 1), 7), outers = shuffled(range(16, (i) => i + 1), 3).slice(0, v.outer), now = outers[v.step], table = after && v.how === 0;
      const match = (k, o) => (v.how === 0 ? k === o : k >= o);
      const buckets = range(8, (b) => inner.filter((k) => mix(k) >>> 29 === b)), at = mix(now) >>> 29;
      const compared = sum(outers.slice(0, v.step + 1).map((o) => (table ? buckets[mix(o) >>> 29].length : inner.length)));
      const show = (k, seen) => [k, seen ? (match(k, now) ? "use" : "waste") : ""];
      return {
        boxes: table ? buckets.map((b, i) => ({ title: `桶${i}`, chips: b.map((k) => show(k, i === at)), on: i === at, empty: "空" })) : [{ title: "相手の行を全部", chips: inner.map((k) => show(k, true)), on: true }],
        bars: [{ label: "表に入れる", value: table ? inner.length : 0, text: `${table ? inner.length : 0} 回` }, { label: "ここまでに比べた", value: compared, text: `${compared} 回` }],
        say: `引くキーは ${now}。${table ? `桶${at}だけを見ます。` : after ? "大小の条件は桶で絞れないので、全部と比べます。" : "相手の全部と比べます。"}`
      };
    },
    verdict: (v, a, b) => (v.how ? "等しい条件でないと、検索表は使えません。差はありません。" : sum(b.bars.map((x) => x.value)) < sum(a.bars.map((x) => x.value)) ? "作る手間を入れても、検索表のほうが少ない手間です。" : "まだ作る手間を取り戻していません。引く行が増えるほど得になります。")
  });

  add("値を続けて並べる検索表", {
    knobs: [{ id: "rows", label: "行", min: 1, max: 48, value: 32, unit: "行" }, { id: "per", label: "1キーの行", min: 1, max: 16, value: 2, unit: "行" }, { id: "value", label: "値", options: ["数値", "文字列"] }],
    sides: ["キーごとの部品", "続きの配列"],
    why: "前は、キーごとに部品と配列を作り、1行ごとにメモリの予約もしました。後は、全部の行を続きの配列に置き、次の行は番号でたどります。割り当てが消え、CPU のキャッシュにも載りやすくなります。残る詰まりは、桶と文字列の中身へ飛ぶメモリ待ちです。",
    draw: (v, after) => {
      const keys = Math.ceil(v.rows / v.per);
      let made = 0;
      if (after) for (let size = 4; ; size *= 2) { made += 1; if (size >= v.rows) break; }
      else for (let k = 0; k < keys; k++) { const n = Math.min(v.per, v.rows - k * v.per); made += 1; for (let size = 1; ; size *= 2) { made += 1; if (size >= n) break; } }
      const items = range(64, () => ["", ""]), places = shuffled(range(64, (i) => i), 11);
      range(v.rows, (i) => { items[after ? i : places[i]] = [Math.floor(i / v.per) % 100, "use"]; });
      const strings = v.value * v.rows * 0.12;
      return {
        lanes: [{ name: "1人で作って読む", tasks: [{ name: "予約", kind: "割り当て", ms: after ? 0.1 : v.rows * 0.05 }, { name: "配列と部品を作る", kind: "割り当て", ms: made * 0.08 }, { name: "行を読む", kind: "メモリ待ち", ms: v.rows * (after ? 0.02 : 0.1) }, { name: "文字列の中身へ飛ぶ", kind: "メモリ待ち", ms: strings }, { name: "混ぜて比べる", ms: v.rows * (v.value ? 0.12 : 0.03) }] }],
        cells: { columns: 16, items },
        say: `作った配列と部品は ${made} 個。${after ? "行は続いて並びます。" : "行はあちこちに散ります。"}マスの数字はキーです。${v.value ? "文字列の中身は、どちらも別の場所にあります。" : ""}`
      };
    },
    verdict: (v, a, b) => (v.value ? "文字列では、中身へ飛ぶ時間が両方に残るので、差が縮みます。" : v.rows >= 8 ? "数値は値が配列の中にあるので、大きく効きます。" : "行が少ないと、差はほとんどありません。")
  });

  add("溢れた検索表を2本の対応づけファイルに", {
    knobs: [{ id: "keys", label: "入れたキー", min: 1, max: 16, value: 14, unit: "個" }, { id: "place", label: "ファイルの中身", options: ["OS が覚えている", "ディスクにしかない"] }],
    sides: ["中身を読んで確かめる", "索引で見分ける"],
    why: "索引に、キーを混ぜた数を全部書いておきます。違うキーは索引だけで外れるので、中身を読むのは当たりの1回だけです。ファイルはメモリに対応づけるので、読むたびに OS へ頼む手間も消えます。中身がディスクにしかないときは、当たりの1回のディスク待ちが残ります。",
    draw: (v, after) => {
      const slots = range(32, () => 0), keys = range(v.keys, (i) => i * 7 + 3);
      for (const k of keys) { let at = mix(k) >>> 27; while (slots[at]) at = (at + 1) % 32; slots[at] = k; }
      let index = 0, body = 0;
      const seen = new Set();
      for (const k of keys) for (let at = mix(k) >>> 27; ; at = (at + 1) % 32) { index++; if (!after || slots[at] === k) body++; if (slots[at] === k) break; seen.add(at); }
      const read = v.place ? 1 : 0.1;
      return {
        lanes: [{ name: `${v.keys} 個のキーを引く`, tasks: [{ name: "索引を見る", kind: "メモリ待ち", ms: index * 0.05 }, { name: "OS に頼む", kind: "その他", ms: after ? 0 : (index + body) * 0.06 }, { name: `中身を ${body} 回読む`, kind: v.place ? "ディスク" : "メモリ待ち", ms: body * read }, { name: "キーを比べる", ms: body * 0.02 }] }],
        cells: { columns: 16, items: slots.map((k, i) => [k || "", k ? (seen.has(i) && !after ? "waste" : "use") : "off"]) },
        say: `索引を ${index} 回、中身を ${body} 回読みました。${after ? "違うキーの中身は読みません。" : `違うキーの中身を ${body - v.keys} 回読みました。`}`
      };
    },
    verdict: (v, a, b) => (v.place ? "ディスクにしかないと、当たりの1回ずつの待ちが残ります。大きく溢れたら、64組に分ける方法へ切り替えます。" : `中身を読む回数と、OS に頼む手間が減ります。時間は ${(b.time.total / a.time.total * 100).toFixed(0)}% です。`)
  });

  // 1 GB あたりの目安。OS は空きの半分まで一時ファイルを覚えるとする。
  const oneByOne = (file, free) => { const miss = Math.max(0, 1 - free / 2 / file); return { memory: file * 4, disk: file * miss * 300 }; };
  const parted = (file) => ({ write: file * 3, read: file * 3, join: file * 2 });
  add("溢れた結合を64組に分ける", {
    knobs: [{ id: "file", label: "一時ファイル", min: 0.5, max: 64, value: 16, log: true, unit: "GB" }, { id: "free", label: "空きメモリ", min: 1, max: 64, value: 16, log: true, unit: "GB" }, { id: "outer", label: "引く側の行", options: ["値だけ", "参照を持つ"] }],
    sides: ["1行ずつ引く", "製品の選び方"],
    why: "1行ずつ引くと、毎回違う場所を読むので、メモリに載らない分はディスクを待ちます。両側を同じ決まりで64組に分けると、同じキーは同じ組に集まります。1組ずつならメモリに載るので、ディスクは頭から順に読むだけです。詰まりは、ばらばらの読み取りから、順の読み書きへ移ります。",
    draw: (v, after) => {
      const split = after && !v.outer && v.file > v.free / 4, one = oneByOne(v.file, v.free), p = parted(v.file);
      const lanes = split ? [{ name: "順に書き、順に読む", tasks: [{ id: "w", name: "両側を64組に書く", kind: "ディスク", ms: p.write }, ...range(4, (i) => ({ id: `r${i}`, name: `組を読む ${i + 1}/4`, kind: "ディスク", ms: p.read / 4, after: i ? [`j${i - 1}`] : [] }))] }, { name: "メモリでつなぐ", tasks: range(4, (i) => ({ id: `j${i}`, name: "つなぐ", ms: p.join / 4, after: [`r${i}`] })) }]
        : [{ name: "引く", tasks: range(4, () => [{ name: "検索表を見る", kind: "メモリ待ち", ms: one.memory / 4 }, { name: "ディスクを待つ", kind: "ディスク", ms: one.disk / 4 }]).flat() }];
      return { lanes, say: split ? "境目の「空きの4分の1」を超えたので、64組に分けました。図は16組ずつまとめています。" : after ? v.outer && v.file > v.free / 4 ? "参照を持つ行は書き出せないので、1行ずつ引きます。" : "境目を超えていないので、1行ずつ引きます。" : one.disk > 0 ? "載りきらない分だけ、引くたびにディスクを待ちます。" : "OS が全部覚えているので、ディスクは待ちません。" };
    },
    verdict: (v, a, b) => (v.outer ? "この行は分けられません。前と同じです。" : v.file <= v.free / 4 ? "小さいうちは分けません。前と同じです。" : b.time.total < a.time.total ? "ディスクの詰まりが、順の読み書きに変わりました。" : "境目のすぐ上では、分ける手間の分だけ少し遅くなります。載らなくなったときの大きな遅れを防ぐための余裕です。"),
    curve: { knob: "file", x: "一時ファイル（GB）", y: "時間の目安", from: 0.5, to: 64, log: true, series: [{ name: "1行ずつ引く", f: (x, v) => { const o = oneByOne(x, v.free); return o.memory + o.disk; } }, { name: "64組に分ける", f: (x) => sum(Object.values(parted(x))) }] }
  });

  add("番号で元の順に戻す", {
    knobs: [{ id: "rows", label: "引く行", min: 2, max: 16, value: 10, unit: "行" }, { id: "parts", label: "組", min: 1, max: 6, value: 4, unit: "組" }],
    sides: ["組の順に返す", "番号の小さい順に返す"],
    steps: (v) => v.rows + 1,
    why: "組に分けてつなぐと、結果は組ごとに出ます。引く行に番号を付けておけば、各組の結果は番号の順に並んでいます。全部の組の先頭だけを比べれば、並べ直さずに元の順へ戻せます。速くする手法ではなく、分ける方法を結果の順を変えずに使うための物です。残る手間は、行ごとに先頭を比べる計算です。",
    draw: (v, after) => {
      const parts = range(v.parts, () => []);
      range(v.rows, (i) => parts[mix(i * 5 + 1) % v.parts].push(i + 1));
      const out = [];
      let compared = 0;
      while (out.length < v.step) {
        const live = parts.filter((p) => p.length);
        const from = after ? live.reduce((a, b) => { compared++; return a[0] < b[0] ? a : b; }) : live[0];
        out.push(from.shift());
      }
      const wrong = out.filter((n, i) => n !== i + 1).length, heads = parts.filter((p) => p.length).map((p) => p[0]), next = after ? Math.min(...heads) : heads[0];
      return {
        boxes: [...parts.map((p, i) => ({ title: `組${i}`, chips: p.map((n, j) => [n, j ? "" : n === next ? "now" : "head"]), on: p[0] === next && p.length > 0, empty: "読み終わり" })), { title: "返した行", chips: out.map((n, i) => [n, n === i + 1 ? "use" : "waste"]), empty: "まだない" }],
        bars: [{ label: "順番の違う行", value: wrong, text: `${wrong} 行`, kind: "その他" }, { label: "先頭を比べた", value: compared, text: `${compared} 回` }],
        say: after ? "各組の先頭のうち、いちばん小さい番号を返します。" : "組0を全部返してから、次の組へ進みます。"
      };
    },
    verdict: (v) => (v.parts === 1 ? "1組なら、もともと順が変わりません。" : "少しの比べる手間で、分けないときと同じ順になります。比べる回数は、図では単純に数えています。製品は優先度つきの待ち行列を使うので、もっと少なく済みます。")
  });

  const sortedTime = (x) => 3 * x + (x > 1 ? 4 * x * Math.log2(1 + x) : 0), splitTime = (x) => 0.5 + 4 * x;
  add("まとめて並べ替えて引く", {
    knobs: [{ id: "rows", label: "引く行", min: 4, max: 128, value: 48, unit: "行" }, { id: "size", label: "引く行の量（メモリの何倍）", min: 0.25, max: 16, value: 4, log: true, unit: "倍" }],
    sides: ["来た順に引く", "場所の順に引く"],
    why: "引く場所の順に並べ替えると、同じ塊は1回で済み、ディスクは片側へ進むだけになります。ただし、引く行と結果を元の順へ戻すために、並べ替えが2回要ります。メモリに載らない量では、その並べ替えも溢れて書き直しになります。SSD の大きな結合では64組に分ける方が速かったので、採らずに保留しました。",
    draw: (v, after) => {
      const next = random(5), places = range(v.rows, () => Math.floor(next() * 64));
      if (after) places.sort((a, b) => a - b);
      let reads = 0, moved = 0, at = -1;
      const count = range(64, () => 0);
      for (const p of places) if (p !== at) { moved += at < 0 ? 0 : Math.abs(p - at); reads++; count[p]++; at = p; }
      const extra = after && v.size > 1 ? v.rows * 2 : 0;
      return {
        cells: { columns: 16, items: count.map((n) => [n || "", n > 1 ? "waste" : n ? "use" : "off"]) },
        bars: [{ label: "塊を読む", value: reads, text: `${reads} 回`, kind: "ディスク" }, { label: "動いた距離", value: moved, text: `${moved} 塊分`, kind: "ディスク" }, { label: "並べ替えで書き直す", value: extra, text: `${extra} 行分`, kind: "ディスク" }],
        say: after ? extra ? "読む場所は順になりますが、並べ替えがメモリに載らず、行を書き直します。" : "ファイルを頭から1回たどるだけです。" : "あちこちへ飛びます。マスの数字は、その塊を読んだ回数です。"
      };
    },
    verdict: (v) => (v.size > 1 ? "下の線は、並べ替えが溢れる大きさでの考え方です。64組に分ける方が、増え方がゆるやかです。" : "並べ替えがメモリに載るなら、64組に分ける方法と近い速さです。") + "HDD の小さい方の条件では、並べ替える方が速い測定もあります。",
    curve: { knob: "size", x: "引く行の量（メモリの何倍）", y: "SSD での時間の目安", from: 0.25, to: 16, log: true, series: [{ name: "並べ替えて引く", f: sortedTime }, { name: "64組に分ける", f: splitTime }] }
  });

  add("索引・キー・値を1回で書く", {
    knobs: [{ id: "rows", label: "行", min: 1, max: 12, value: 8, unit: "行" }, { id: "fresh", label: "初めて出るキー", min: 0, max: 100, value: 100, step: 10, unit: "%" }, { id: "key", label: "キーの長さ", min: 8, max: 512, value: 32, log: true, unit: "バイト" }],
    sides: ["4回に分けて頼む", "1つにまとめて頼む"],
    why: "初めて出るキーは、ファイルを伸ばす、長さ、キー、値と、4回 OS に頼んでいました。小さな場所で1つに組み立てれば、頼むのは1回です。書く量は同じで、頼む回数だけが減ります。残る詰まりは、行の中身を書く手間です。今の製品は、ファイルをメモリに対応づける形へさらに作り直しています。",
    draw: (v, after) => {
      const fresh = Math.round(v.rows * v.fresh / 100), one = after && v.key <= 256;
      const tasks = range(v.rows, (i) => [...(i < fresh ? one ? [{ name: "組み立てる", ms: 0.15 }, { name: "まとめて書く", kind: "ディスク", ms: 1.1 }] : ["伸ばす", "長さ", "キー", "値"].map((name) => ({ name, kind: "ディスク", ms: 1 })) : []), { name: "行", kind: "ディスク", ms: 1.5 }]).flat(), calls = tasks.filter((t) => t.kind === "ディスク").length;
      return { lanes: [{ name: "書く人", tasks }], say: `OS に ${calls} 回頼みました。${after && !one ? "256バイトを超えるキーは、まとめずに分けて書きます。" : ""}` };
    },
    verdict: (v, a, b) => (v.key > 256 ? "長いキーでは、前と同じです。" : b.time.total < a.time.total ? "初めて出るキーが多いほど効きます。" : "同じキーばかりなら、新しい登録がないので差は出ません。")
  });

  add("検索表を分担して作る", {
    knobs: [{ id: "batches", label: "行の束", min: 1, max: 24, value: 12, unit: "束" }, { id: "workers", label: "作る人", min: 1, max: 6, value: 3, unit: "人" }, { id: "skew", label: "同じ担当に当たる行", min: 0, max: 100, value: 0, step: 10, unit: "%" }, { id: "safe", label: "キーの比べ方", options: ["同時に使ってよい", "分からない"] }],
    sides: ["1人で作る", "担当に分ける"],
    why: "キーを混ぜた数で担当を決めると、同じキーは必ず同じ人へ行きます。担当ごとに別の表を作るので、錠が要りません。行は1行ずつではなく束で渡し、受け渡しの手間を減らします。人を増やすと、詰まりは作る計算から、行を読んで配る1人へ移ります。",
    draw: (v, after) => {
      const split = after && !v.safe, busy = Math.round(v.batches * v.skew / 100);
      if (!split) return { lanes: [{ name: "1人", tasks: range(v.batches, () => [{ name: "読む", ms: 0.8 }, { name: "表に入れる", kind: "メモリ待ち", ms: 3 }]).flat() }], say: after ? "独自の比べ方を同時に使えるか分からないので、1人で作ります。" : "読むのも、表に入れるのも、1人で順にします。" };
      const work = range(v.workers, () => []);
      range(v.batches, (i) => work[i < busy ? 0 : i % v.workers].push({ name: `束${i + 1}`, kind: "メモリ待ち", ms: 3, after: [`p${i}`] }));
      return { lanes: [{ name: "読んで配る人", tasks: range(v.batches, (i) => ({ id: `p${i}`, name: "配る", ms: 1 })) }, ...work.map((tasks, i) => ({ name: `担当${i + 1}`, tasks }))], say: "配り終えた束から、担当が自分の表に入れます。" };
    },
    verdict: (v, a, b) => (v.safe ? "分担できないので、前と同じです。" : v.skew >= 80 ? "1人の担当に集まると、ほかの人は待つだけです。" : b.time.total >= a.time.total ? "束が少ないと、配る手間の分だけ損です。" : `いまの詰まりは「${b.time.bottleneck}」です。`)
  });

  add("1本の配列に並べる", {
    knobs: [{ id: "rows", label: "行", min: 1, max: 48, value: 32, unit: "行" }, { id: "keys", label: "キー", min: 1, max: 32, value: 12, unit: "個" }],
    sides: ["キーごとに配列を伸ばす", "番号を振って1本に並べる"],
    why: "キーごとの配列は、1、2、4と作り直して写します。小さなグループが多いと、配列を作る手間がほとんどになります。先にグループの番号だけを振り、数が決まってから1本の配列へ並べれば、結果の配列は1つです。残る手間は、最後に1回だけ写すことです。",
    intro: ["同じキーの行を集める仕事です。行は、キーがばらばらの順で届きます。キーごとに配列を作って伸ばすか、最後に1本の配列へ並べるかを比べます。数字はキーです。"],
    marks: [["free", "取ったが空いている所"], ["used", "行"], ["new", "いま入れた行"], ["moving", "伸ばしたときに捨てた配列"]],
    draw: (v, after) => {
      const next = random(9), rows = range(v.rows, () => Math.floor(next() * v.keys)), groups = new Map(), run = film();
      rows.forEach((k) => groups.set(k, (groups.get(k) ?? 0) + 1));
      let made = 0, copied = 0, taken = 0, places;
      if (after) {
        made = 1; copied = v.rows; taken = v.rows;
        const starts = new Map(), out = pile(v.rows), words = Array(v.rows).fill("");
        let at = 0;
        for (const [k, count] of groups) { starts.set(k, at); at += count; }
        rows.forEach((k, i) => run.step(1, () => { const work = pile(v.rows, [1, i + 1]); work[i] = 2; return { groups: [work, pile(v.rows)], texts: [rows.slice(0, i + 1)], say: `${i + 1}行目（キー${k}）を、届いた順に置きました。キーごとの数も数えます。` }; }));
        rows.forEach((k, i) => {
          const to = starts.get(k);
          starts.set(k, to + 1); out[to] = 1; words[to] = k;
          const cells = out.slice(), told = words.slice();
          cells[to] = 2;
          run.step(1, () => ({ groups: [pile(v.rows, [1, v.rows]), cells], texts: [rows, told], say: `数が分かったので、キー${k}の場所へ直接置きます（${i + 1} / ${v.rows}）。` }));
        });
        run.step(2, () => ({ groups: [pile(v.rows), out], texts: [[], words], say: "同じキーが続いて並びました。作業用の配列は返します。" }));
        places = run.places(["作業用の配列（借りて返す）", "結果の配列（1本）"], [v.rows, v.rows], 16, "伸ばして写した所");
      } else {
        for (const count of groups.values()) for (let size = 1; ; size *= 2) { made++; taken += size; if (size >= count) break; copied += size; }
        const cells = pile(taken), words = Array(taken).fill(""), lists = new Map();
        let free = 0;
        const shot = (busy, say, cost, stop) => { const a = cells.slice(), b = words.slice(); run.step(cost, () => ({ groups: [a], texts: [b], busy, say }), stop); };
        rows.forEach((k, i) => {
          let own = lists.get(k);
          if (!own) { own = { at: free, size: 1, count: 0 }; free++; lists.set(k, own); }
          else if (own.count === own.size) {
            const to = free;
            free += own.size * 2;
            for (let j = 0; j < own.count; j++) { cells[to + j] = 1; words[to + j] = k; cells[own.at + j] = 3; }
            own.at = to; own.size *= 2;
            shot(0, `キー${k}の配列が一杯です。${own.size}行分の配列を作り、${own.count}行を写しました。`, own.count, own.count);
          }
          const at = own.at + own.count++;
          cells[at] = 2; words[at] = k;
          shot(-1, `${i + 1}行目（キー${k}）を入れました。`, 1);
          cells[at] = 1;
        });
        shot(-1, `終わりです。${lists.size}本の配列が残り、${made - lists.size}本を捨てました。`, 2);
        places = run.places(["メモリ（作った順に並ぶ配列）"], [taken], 16, "伸ばして写した所");
      }
      return {
        places: { ...places, big: true },
        bars: [{ label: "作った配列", value: made, text: `${made} 個`, kind: "割り当て" }, { label: "写した行", value: copied, text: `${copied} 回`, kind: "メモリ待ち" }, { label: "取ったマス", value: taken, text: `${taken} マス`, kind: "割り当て" }]
      };
    },
    verdict: (v, a, b) => (a.bars[0].value > 8 ? "小さなグループが多いほど、作る配列の差が開きます。" : `配列の差は ${a.bars[0].value - b.bars[0].value} 個だけです。グループが少ないと、効き目も小さくなります。`)
  });

  add("キーの比べ方を部品にする", {
    knobs: [{ id: "rows", label: "行", min: 1, max: 20, value: 10, unit: "行" }, { id: "how", label: "比べ方", options: ["数値の標準", "渡された比べ方", "書き出したバイト"] }],
    sides: ["1行ごとに選ぶ", "最初に1回選ぶ"],
    why: "比べ方は、クエリの間は変わりません。型引数として渡すと、表を作るときに1回選ぶだけで、行ごとの分かれ道が消えます。数値なら、比べる処理もその場に埋め込めます。渡された比べ方は中身が分からないので、呼び出しが残ります。詰まりは、本当に比べる計算とメモリ待ちへ移ります。",
    draw: (v, after) => {
      const [work, call] = [[0.3, 0.6], [0.8, 0.6], [1.6, 0.2]][v.how], stay = v.how === 1;
      return {
        lanes: [{ name: `${v.rows} 行を調べる`, tasks: [...(after ? [{ name: "選ぶ", ms: 0.5 }] : []), ...range(v.rows, () => [...(after ? [] : [{ name: "選ぶ", ms: 0.4 }]), ...(after && !stay ? [] : [{ name: "呼ぶ", ms: call }]), { name: "比べる", ms: work }]).flat()] }],
        code: after ? ["new ScopedLookup<…, DefaultKeys<TKey>>(…)", "new ScopedLookup<…, ComparedKeys<TKey>>(…)", "new ScopedLookup<…, EncodedKeys<TKey>>(…)"][v.how] : "if (comparer is null) … else if (…) … else …   // 1行ごと",
        say: after ? stay ? "選ぶ手間は消えますが、呼び出しは残ります。" : "行ごとの仕事は、比べることだけです。" : "行ごとに、どの比べ方かを調べます。"
      };
    },
    verdict: (v) => (v.rows === 1 ? "1行だけなら、ほとんど変わりません。" : v.how === 0 ? "比べる処理が軽いほど、選ぶ手間の割合が大きいので効きます。" : "比べる処理が重いと、差の割合は小さくなります。")
  });

  add("予約付きの検索表", {
    knobs: [{ id: "rows", label: "本当の行", min: 1, max: 64, value: 48, unit: "行" }, { id: "slack", label: "上限は本当の行の", min: 1, max: 8, value: 1, unit: "倍" }, { id: "kind", label: "行の型", options: ["値だけ", "参照を持つ"] }],
    sides: ["足りなくなるたびに伸ばす", "上限の分を先に取る"],
    why: "主キーなら、キーは重なりません。行数の上限も分かっていれば、必要な大きさを先に計算できます。一度だけ取るので、伸ばして入れ直す手間が消えます。先に予約するので、途中でメモリが足りなくなることもありません。上限が大きすぎると、使わない場所を取ります。",
    intro: ["検索表は、キーから場所を計算して行を入れる表です。1マスは、行を入れる場所（桶）です。小さく始めて伸ばすか、行の上限から大きさを決めて先に取るかを比べます。"],
    marks: [["free", "空いている桶"], ["used", "行が入った桶"], ["new", "いま入れた行"], ["moving", "入れ直している行"]],
    draw: (v, after) => {
      const planned = after && !v.kind, up = (n) => 2 ** Math.ceil(Math.log2(n)), run = film();
      let moved = 0, times = 0, size = planned ? up(Math.max(2, 2 * v.rows * v.slack)) : 4, cells = pile(size);
      const room = Math.max(size, up(Math.max(4, v.rows))), put = (to, key, kind) => { let i = (mix(key) >>> 9) % to.length; while (to[i]) i = (i + 1) % to.length; to[i] = kind; return i; };
      const begin = cells.slice();
      run.step(1, () => ({ groups: [begin], say: planned ? `${begin.length}個の桶を、先に取りました。` : "4個の桶から始めます。" }));
      for (let key = 1; key <= v.rows; key++) {
        if (key - 1 === size) {
          const held = size;
          moved += held; times++; size *= 2; cells = pile(size);
          const wide = size;
          run.step(held, (share) => { const now = pile(wide), done = Math.ceil(held * share); for (let k = 1; k <= done; k++) put(now, k, 3); return { groups: [now], busy: 0, say: `一杯なので、${wide}個の桶に作り直しています（${done} / ${held}行）。` }; }, held);
          for (let k = 1; k < key; k++) put(cells, k, 1);
        }
        const at = put(cells, key, 1), now = cells.slice();
        now[at] = 2;
        run.step(1, () => ({ groups: [now], say: `${key}行目を入れました。桶は ${now.length} 個です。` }));
      }
      return {
        places: { ...run.places(["検索表の桶"], [room], 32, "作り直して止まった所（高さと幅は、入れ直した行の数）") },
        bars: [{ label: "入れ直した行", value: moved, text: `${moved} 行`, kind: "メモリ待ち" }, { label: "作り直した回数", value: times, text: `${times} 回`, kind: "割り当て" }, { label: "取った桶", value: size, text: `${size} 個`, kind: "割り当て" }],
        say: planned ? "桶は、上限の2倍以上になる2の累乗で取ります。" : after ? "参照を持つ行は、必要な量を先に決められないので、対象外です。" : `4個から始めて、${times} 回伸ばしました。`
      };
    },
    verdict: (v) => (v.kind ? "対象外なので、前と同じです。" : v.slack > 3 ? "入れ直しは消えますが、上限がゆるすぎて場所を多く取ります。" : "入れ直しが消えます。取る場所は、上限が確かなほど無駄になりません。")
  });

  const build = 0.1, probe = 0.08, seek = 0.4;
  add("主キーで直接引く結合(16)", {
    knobs: [{ id: "outer", label: "引く行", min: 1, max: 100000, value: 1000, log: true, unit: "行" }, { id: "inner", label: "相手の行", min: 100, max: 100000, value: 20000, log: true, unit: "行" }],
    sides: ["検索表を作ってつなぐ", "主キーの索引を引く"],
    why: "相手の表には、主キーの索引がもうあります。それを引けば、検索表を作る時間とメモリが丸ごと消えます。その代わり、1回引く手間は、作った検索表より重くなります。引く行が多いと、詰まりは「作る」から「引く」へ移り、逆に遅くなります。",
    draw: (v, after) => ({
      lanes: [{ name: "つなぐ", tasks: after ? [{ name: `索引を ${Math.round(v.outer)} 回引く`, kind: "メモリ待ち", ms: v.outer * seek }] : [{ name: "場所を取る", kind: "割り当て", ms: v.inner * build * 0.4 }, { name: "相手の全行を入れる", ms: v.inner * build * 0.6 }, { name: "引く", kind: "メモリ待ち", ms: v.outer * probe }] }],
      say: after ? "使わない相手の行には、触りません。" : "使わない行も、全部検索表に入れます。"
    }),
    verdict: (v, a, b) => `${b.time.total < a.time.total ? "引く行が少ないので、作らない方が得です。" : "引く行が多いので、検索表を作った方が得です。"}製品は、主キーで引ける形なら主キーを使い、測った値が登録されている結合だけ、検索表と比べて選びます。`,
    curve: { knob: "outer", x: "引く行", y: "時間の目安", from: 1, to: 100000, log: true, series: [{ name: "検索表", f: (x, v) => v.inner * build + x * probe }, { name: "主キーの索引", f: (x) => x * seek }] }
  });

  const limit = 64, table = (x, v) => v.inner * build + x * probe, point = (x) => x, swap = (x, v) => (x <= limit ? point(x) : limit + table(x - limit, v));
  add("途中で検索表へ切り替える", {
    knobs: [{ id: "outer", label: "引く行", min: 1, max: 2000, value: 30, log: true, unit: "行" }, { id: "inner", label: "相手の行", min: 100, max: 20000, value: 5000, log: true, unit: "行" }],
    sides: ["いつも検索表", "64回で切り替え", "いつも1件ずつ"],
    why: "引く行の数は、読み終えるまで分からないことがあります。まず主キーの索引を1件ずつ引き、64回を超えたら検索表を作って続けます。少なければ、作る時間が消えます。多くても、損は最初の64回分で止まります。",
    draw: (v, _, side) => {
      const make = { name: "検索表を作る", kind: "割り当て", ms: v.inner * build }, look = (n) => ({ name: `表を ${n} 回引く`, kind: "メモリ待ち", ms: n * probe }), one = (n) => ({ name: `索引を ${n} 回引く`, ms: point(n) }), outer = Math.round(v.outer), late = outer - limit;
      return { lanes: [{ name: "つなぐ", tasks: side === 0 ? [make, look(outer)] : side === 2 ? [one(outer)] : late > 0 ? [one(limit), make, look(late)] : [one(outer)] }], say: side === 1 ? late > 0 ? "64回引いた所で、残りが多いと見て検索表を作りました。" : "64回までに終わったので、検索表は作りません。" : side ? "引く行が増えると、そのまま遅くなります。" : "引く行が1行でも、相手の全行を入れます。" };
    },
    verdict: (v, a, b) => (b.time.total < a.time.total ? "引く行が少ないので、作る時間が丸ごと消えます。" : v.outer <= limit ? "相手が小さいので、最初から検索表を作る方が安く済みます。損は64回分までです。" : "切り替えた分だけ少し損ですが、1件ずつ引き続ける大きな遅れは避けています。"),
    curve: { knob: "outer", x: "引く行", y: "時間の目安", from: 1, to: 2000, log: true, series: [{ name: "いつも検索表", f: table }, { name: "64回で切り替え", f: swap }, { name: "いつも1件ずつ", f: (x) => point(x) }] }
  });

  add("小さい側に検索表を作る", {
    knobs: [{ id: "left", label: "左の行", min: 1, max: 20000, value: 1000, log: true, unit: "行" }, { id: "right", label: "右の行", min: 1000, max: 100000, value: 50000, log: true, unit: "行" }, { id: "free", label: "結果の順", options: ["変わってよい", "変えられない"] }],
    sides: ["いつも右に作る", "小さい側に作る"],
    why: "検索表は、作る側の行数だけ場所を取ります。小さい側に作れば、割り当てが減り、表も CPU のキャッシュに載りやすくなります。読む行の合計は同じです。詰まりは、大きな表を飛び回るメモリ待ちから、大きい側を順に読む計算へ移ります。",
    draw: (v, after) => {
      const swapped = after && !v.free && v.left <= 4096 && v.left <= v.right / 4, small = swapped ? v.left : v.right, big = swapped ? v.right : v.left, far = small > 8192 ? 0.12 : 0.02;
      return {
        lanes: [{ name: "つなぐ", tasks: [{ name: `${swapped ? "左" : "右"}の表の場所を取る`, kind: "割り当て", ms: small * 0.05 }, { name: "表に入れる", ms: small * 0.05 }, { name: "引く計算", ms: big * 0.03 }, { name: "表へ飛ぶ", kind: "メモリ待ち", ms: (small + big) * far }] }],
        bars: [{ label: "表に入れる行", value: small, text: `${Math.round(small)} 行`, kind: "割り当て" }],
        say: swapped ? "左に表を作り、右を順に読みます。結果は右の順に出ます。" : after ? v.free ? "作る側を替えると結果の順が変わるので、右のままです。" : "左が4,096行以下で、右の4分の1以下のときだけ替えます。" : "行数を見ずに、右に作ります。"
      };
    },
    verdict: (v, a, b) => (b.time.total < a.time.total ? "表が小さくなり、メモリ待ちも減りました。" : "この条件では替えないので、前と同じです。") + "いまの対象は、数値のキーを配列に取り出す形だけです。"
  });

  add("最初の外側の行まで作らない(27)", {
    knobs: [{ id: "outer", label: "引く行", min: 0, max: 8, value: 0, unit: "行" }, { id: "inner", label: "相手の行", min: 1, max: 40, value: 20, unit: "千行" }],
    sides: ["先に検索表を作る", "最初の1行を待って作る"],
    why: "引く行が1行もなければ、検索表は使いません。最初の1行が来るまで作るのを待てば、空のときの手間が丸ごと消えます。1行でも来れば作るので、そのときの時間は前と同じです。詰まりは、引く行を探す時間だけになります。",
    draw: (v, after) => {
      const make = { name: "検索表を作る", ms: v.inner * 0.5 }, find = { name: "引く行を探す", kind: "その他", ms: 2 }, look = range(v.outer, () => ({ name: "引く", kind: "メモリ待ち", ms: 0.3 }));
      return { lanes: [{ name: "つなぐ", tasks: after ? v.outer ? [find, make, ...look] : [find] : [make, find, ...look] }], say: after ? v.outer ? "1行目が来たので、ここで1回だけ作ります。" : "1行も来ないので、作らずに終わります。" : "引く行があるかを見る前に、作ってしまいます。" };
    },
    verdict: (v) => (v.outer ? "1行でもあれば、作る順番が変わるだけで、合計は同じです。" : "使わない検索表を作らずに済みました。")
  });

  add("内側が連続整数なら表なし", {
    knobs: [{ id: "inner", label: "相手の整数", min: 1, max: 128, value: 64, unit: "個" }, { id: "outer", label: "引く行", min: 1, max: 24, value: 12, unit: "行" }, { id: "key", label: "相手のキー", options: ["そのまま", "2倍した値"] }],
    sides: ["検索表を作る", "範囲で確かめる"],
    why: "相手が「1からNまで」の整数なら、キーが範囲に入るかだけで一致が決まります。相手を1つも数え上げず、検索表も作りません。相手が何個でも、引く側の比べる計算だけになります。キーを計算し直すと、間の抜けた数になるので使えません。",
    draw: (v, after) => {
      const direct = after && !v.key, next = random(4), keys = range(v.outer, () => 1 + Math.floor(next() * 160)), hit = new Set(keys);
      return {
        lanes: [{ name: "つなぐ", tasks: [...(direct ? [] : [{ name: "場所を取る", kind: "割り当て", ms: 0.5 + v.inner * 0.05 }, { name: "相手を入れる", ms: v.inner * 0.08 }]), { name: direct ? "範囲と比べる" : "表を引く", kind: direct ? "計算" : "メモリ待ち", ms: v.outer * (direct ? 0.02 : 0.1) }] }],
        cells: { columns: 32, items: range(v.inner, (i) => { const k = (i + 1) * (v.key ? 2 : 1); return [direct ? "" : k, hit.has(k) ? "use" : direct ? "off" : "waste"]; }) },
        code: direct ? `(uint)(key - 1) < ${v.inner}` : "lookup.TryGetRange(key, …)",
        say: direct ? "相手のマスは、どこにも作りません。" : after ? "範囲だけでは決まらないので、検索表を作ります。" : "相手を全部入れます。だいだい色のマスは、一度も当たりません。"
      };
    },
    verdict: (v, a, b) => (v.key ? "使えない形なので、前と同じです。" : `相手の ${v.inner} 個に触らずに済みます。`)
  });

  add("相手が0・1・少数なら直接比べる(10)", {
    knobs: [{ id: "inner", label: "相手の行", min: 0, max: 8, value: 1, unit: "行" }, { id: "outer", label: "引く行", min: 1, max: 24, value: 12, unit: "行" }, { id: "known", label: "相手の行数", options: ["作るときに分かる", "動かすまで不明"] }],
    sides: ["検索表を作る", "直接比べる"],
    why: "相手が空なら、結果も空なので何もしません。相手が1行なら、その1行と比べるだけで足ります。検索表の割り当てと、混ぜる計算が消えます。詰まりは、引く側を順に読む計算だけになります。",
    draw: (v, after) => {
      const direct = after && !v.known && v.inner <= 1;
      return {
        lanes: [{ name: "つなぐ", tasks: direct ? v.inner ? [{ name: "1行を読む", ms: 0.2 }, ...range(v.outer, () => ({ name: "比べる", ms: 0.1 }))] : [{ name: "空と答える", ms: 0.1 }] : [{ name: "表の場所を取る", kind: "割り当て", ms: 2 }, { name: "入れる", ms: v.inner * 0.3 }, ...range(v.outer, () => ({ name: "混ぜて引く", kind: "メモリ待ち", ms: 0.3 }))] }],
        say: direct ? v.inner ? "相手は1行だけなので、その値と比べます。" : "相手が空なので、引く行も調べません。" : after ? v.known ? "行数を動かすときに調べて分ける形は、保留のままです。" : "2行以上は、検索表を作ります。" : "行数に関係なく、検索表を作ります。"
      };
    },
    verdict: (v, a, b) => (b.time.total < a.time.total ? "決まった手間の割り当てが消えます。" : "製品で使うのは、0行か1行と確かに分かるときだけです。") + "空の Intersect は遅くなったので、入れていません。"
  });

  add("結合の内側を溢れさせる予算", {
    knobs: [{ id: "rows", label: "相手の行", min: 4, max: 256, value: 96, unit: "マス" }, { id: "limit", label: "空いている予算", min: 24, max: 384, value: 144, step: 12, unit: "マス" }, { id: "key", label: "キー", options: ["数値", "文字列（全部違う）"] }],
    sides: ["上限を数えない", "予算で止めて移す"],
    why: "速くするためではなく、1つのクエリがメモリを使い切るのを防ぐ手法です。検索表は、空いている予算の3分の1まで使います。残りは、ほかの演算の分です。超えたら全部を一時ファイルへ移して続けます。詰まりは、メモリ不足から、ファイルを読む時間へ移ります。",
    intro: ["表をつなぐために、片方の表の行をメモリの検索表へ入れていきます。使ってよいメモリの量を決めておき、超えたら全部を一時ファイルへ移します。"],
    marks: [["free", "空き"], ["used", "相手の行"], ["other", "ほかの仕事のために空けておく分"], ["moving", "ほかの仕事の分まで使った所"]],
    draw: (v, after) => {
      const share = Math.floor(v.limit / 3), over = v.rows > share, spill = after && over && !v.key, stopped = after && over && v.key, held = spill ? 0 : stopped ? share : v.rows, run = film(), room = Math.max(v.limit, v.rows);
      const memory = (rows) => { const cells = pile(room); cells.fill(4, share, v.limit); cells.fill(1, 0, Math.min(rows, share)); if (rows > share) cells.fill(3, share, rows); return cells; };
      let written = 0;
      for (let i = 1; i <= v.rows; i++) {
        if (after && i > share) {
          if (stopped) break;
          if (!written) { run.step(Math.max(1, share), (part) => { const out = Math.ceil(share * part); return { groups: [memory(share - out), pile(256, [1, out])], busy: 1, say: `決めた量に届きました。${out} / ${share} マスをファイルへ移しています。` }; }, Math.max(1, share)); }
          written = i;
          run.step(1, () => ({ groups: [memory(0), pile(256, [1, i])], say: `${i}マス目は、ファイルへ書きました。` }));
        } else run.step(1, () => ({ groups: [memory(i), pile(256)], say: `${i}マス分の行を、メモリに入れました。${i > share ? "ほかの仕事の分に入り込んでいます。" : ""}` }));
      }
      run.step(3, () => ({ groups: [memory(held), pile(256, [1, spill ? v.rows : 0])], busy: stopped ? 0 : -1, say: stopped ? "文字列のキーはファイルへ移せません。上限を超えると、例外で止まります。" : "行を入れ終えました。" }));
      return {
        places: run.places(["メモリ", "一時ファイル"], [room, 256], 32, "ファイルへ移して止まった所"),
        bars: [{ label: "メモリ", value: held, text: `${held} マス`, kind: "割り当て" }, { label: "一時ファイル", value: spill ? v.rows : 0, text: `${spill ? v.rows : 0} マス`, kind: "ディスク" }],
        say: !after ? over ? "だいだい色のマスは、ほかの演算の分まで使っています。" : "予算の中に収まっています。" : stopped ? "" : spill ? "上限を超えたので、全部をファイルへ移しました。" : "上限の中なので、メモリのままです。"
      };
    },
    verdict: (v) => (v.rows <= Math.floor(v.limit / 3) ? "収まる間は、前と同じ速さです。" : v.key ? "この条件では、いまも答えを出せません。" : "遅くはなりますが、答えは出ます。数えない形では、いつか足りなくなって落ちます。")
  });

  add("相手のいないキーを小さな表で外す", {
    knobs: [{ id: "rows", label: "引く行", min: 4, max: 64, value: 32, unit: "行" }, { id: "miss", label: "相手のいない行", min: 0, max: 100, value: 50, step: 5, unit: "%" }],
    sides: ["そのまま引く", "先に小さな表で外す"],
    why: "狙いは、相手のいない行を小さな表で早く捨てることでした。しかし、新しい検索表は、相手がいないことを桶と混ぜた数だけで見分けます。もともと安い仕事なので、捨てても得が小さく、小さな表を作る手間と、全行で1回増える確認が勝ちました。半分に相手がいない測定でも速くならず、採りませんでした。",
    draw: (v, after) => {
      const next = random(21), miss = Math.round(v.rows * v.miss / 100), bits = new Set(), inner = range(v.rows - miss, (i) => i * 3 + 1);
      inner.forEach((k) => bits.add(mix(k) >>> 24));
      const rows = shuffled([...inner, ...range(miss, () => 1000 + Math.floor(next() * 1e6))], 2), passed = after ? rows.filter((k) => bits.has(mix(k) >>> 24)) : rows, found = passed.filter((k) => k < 1000).length, wasted = passed.length - found;
      return {
        lanes: [{ name: "引く", tasks: [...(after ? [{ name: "小さな表を作る", kind: "その他", ms: v.rows * 0.08 }, { name: "小さな表を見る", kind: "その他", ms: v.rows * 0.35 }] : []), { name: "当たりを引く", kind: "メモリ待ち", ms: found * 1.2 }, { name: "はずれを見分ける", ms: wasted * 0.7 }] }],
        rows: [["引く行", v.rows], ...(after ? [["小さな表", "見る", v.rows, passed.length, { drop: true }]] : []), ["検索表", "引く", passed.length, found, { drop: true }], ["結果", found]],
        cells: { columns: 16, items: rows.map((k) => [k < 1000 ? "○" : "×", k < 1000 ? "use" : passed.includes(k) ? "waste" : "off"]) },
        say: after ? `はずれ ${miss} 行のうち ${miss - wasted} 行を先に捨てました。当たりの行は、2つの表を見ます。` : `はずれ ${miss} 行も検索表を見ますが、中身は読みません。`
      };
    },
    verdict: (v, a, b) => (b.time.total >= a.time.total ? "先に外す手間の方が大きく、遅くなります。" : "はずれがほとんどなら、目安の計算では得になります。ただし、その条件は測っていません。")
  });

  const plans = ["32枠の一時置き", "探した場所の使い回し", "ファイルを1本減らす", "続けて書く行をためる", "本体を1回で書く"];
  add("32枠の一時置き・索引探索の使い回し・ファイル統合・ブロック追記・本体の一括書き", {
    knobs: [{ id: "plan", label: "案", options: plans }, { id: "keys", label: "キー", options: ["16個をくり返す", "全部違う", "同じキーが8行続く"] }],
    sides: ["当時の形", "案を入れた形"],
    why: "どの案も、減らす操作はありました。しかし、行をバイトに直す、索引を読む、中身を書くという大きな仕事はそのまま残ります。条件を変えると、遅くなる場合もありました。採ったのは、別の案の「索引・キー・値を1回で書く」だけです。",
    draw: (v, after) => {
      const rows = range(64, (i) => (v.keys === 0 ? i % 16 : v.keys === 1 ? i : i >> 3)), all = new Set(rows).size;
      let search = 0, extra = 0, writes = 0;
      const seen = new Set(), held = new Map();
      rows.forEach((k, i) => {
        if (!after || v.plan !== 0 || held.get(k % 32) !== k) { search += seen.has(k) || after && v.plan === 1 ? 1 : 2; if (after && v.plan === 0) { if (held.has(k % 32)) extra++; held.set(k % 32, k); } }
        seen.add(k);
        writes += after && v.plan === 4 ? 1 : after && v.plan === 3 ? +(rows[i - 1] !== k) : v.plan === 4 ? 2 : 1;
      });
      if (after && v.plan === 0) extra += held.size;
      if (after && v.plan === 2) extra += all;
      return {
        bars: [{ label: "索引を探す", value: search, text: `${search} 回`, kind: "メモリ待ち" }, { label: "本体を書く", value: writes, text: `${writes} 回`, kind: "ディスク" }, { label: "ファイル", value: after && v.plan === 2 ? 3 : 4, text: `${after && v.plan === 2 ? 3 : 4} 本`, kind: "その他" }, { label: "増えた手間", value: extra, text: `${extra} 回`, kind: "その他" }, { label: "変わらない仕事", value: 192, text: "行ごとに3つ", kind: "その他" }],
        say: after ? [`${extra} 回の書き戻しが増えます。キーが多いと、枠はほとんど当たりません。`, "初めて出るキーだけ、探す回数が半分になります。", "ファイルは減りますが、グループどうしをつなぐ記録が増えます。", "同じキーが続くときだけ、まとめて書けます。", "書く回数は半分です。時間の差は、測定のばらつきに埋もれました。"][v.plan] : "この5案を試したときの形です。"
      };
    },
    verdict: () => "減った操作の横に、変わらない仕事が大きく残ります。書き込みの回数や手間の比は、仕組みを見せる目安です。"
  });

  add("キーが1回だけの結合で、つなぐ場所を省く", {
    knobs: [{ id: "rows", label: "行", min: 1, max: 24, value: 12, unit: "行" }, { id: "size", label: "行の大きさ", options: ["4バイト", "8バイト", "32バイト"], value: 1 }, { id: "per", label: "1キーの行", options: ["1行だけ", "何行もある"] }],
    sides: ["次の行の番号を持つ", "番号を持たない案"],
    why: "いまの検索表は、同じキーの次の行を指す番号を、全部の行に持ちます。主キーの結合ではいつも「次はない」なので、使わない場所です。省けば、同じ量のメモリに多くの行が載り、メモリ待ちが減る見込みです。まだ作っていないので、どれだけ速くなるかは分かりません。",
    draw: (v, after) => {
      const words = [1, 2, 8][v.size], pad = words > 1 ? 1 : 0, drop = after && !v.per, each = words + (drop ? 0 : 1 + pad), items = range(v.rows, () => [...(drop ? [] : [["次", v.per ? "use" : "waste"], ...range(pad, () => ["", "off"])]), ...range(words, () => ["値", "use"])]).flat();
      return {
        cells: { columns: 16, items },
        bars: [{ label: "使うメモリ", value: items.length * 4, text: `${items.length * 4} バイト`, kind: "割り当て" }, { label: "64バイトに載る行", value: 64 / each / 4, text: `${(64 / each / 4).toFixed(1)} 行`, kind: "メモリ待ち" }],
        say: `1マスは4バイト。${drop ? "値だけが並びます。" : v.per ? "同じキーの行をたどるので、番号が要ります。" : `番号${pad ? "と、そろえるためのすき間" : ""}が、使われないまま並びます。`}`
      };
    },
    verdict: (v) => (v.per ? "同じキーが何行もあると省けません。差はありません。" : v.size === 2 ? "行が大きいと、省ける割合は小さくなります。" : "行が小さいほど、省ける割合が大きくなります。速さは未確認です。")
  });

  add("表変数のキー集合の専用化", {
    knobs: [{ id: "rows", label: "入れる行", min: 1, max: 24, value: 16, unit: "行" }, { id: "same", label: "重なる行", min: 0, max: 100, value: 25, step: 25, unit: "%" }, { id: "text", label: "キー", options: ["数値", "文字列（大小を区別しない）"], value: 1 }],
    sides: ["いまの集合", "専用の形の案"],
    why: "表変数や一時表は、主キーが重ならないかを1行ごとに調べます。いまは、あるかを調べてから足すので、新しいキーでは同じ場所を2回探します。専用の形なら、1回で両方を済ませられる見込みです。文字列は照合順序でそろえてから比べるので、その手間は残ります。まだ作っていないので、速さは未確認です。",
    draw: (v, after) => {
      const names = ["a", "B", "c", "D"], keys = [], seen = new Set();
      let search = 0, shape = 0;
      range(v.rows, (i) => keys.push(i === 0 ? 0 : keys[i - 1] + (i % 4 < v.same / 25 ? 0 : 1)));
      const chips = keys.map((k, i) => { const fresh = !seen.has(k), t = v.text ? `${i % 2 ? names[k % 4].toUpperCase() : names[k % 4].toLowerCase()}${k >> 2}` : k; if (v.text) shape++; search += fresh && !after ? 2 : 1; seen.add(k); return [t, fresh ? "use" : "waste"]; });
      return {
        boxes: [{ title: "入れようとした行（だいだい色は重なり）", chips }],
        bars: [{ label: "集合を探す", value: search, text: `${search} 回`, kind: "メモリ待ち" }, { label: "比べる形にそろえる", value: shape, text: `${shape} 回` }, { label: "覚えたキー", value: seen.size, text: `${seen.size} 個`, kind: "割り当て" }],
        say: after ? "探した場所へ、そのまま足す形を考えています。" : "新しいキーは、調べるときと足すときの2回探します。"
      };
    },
    verdict: (v) => (v.same === 100 ? "重なる行ばかりなら、足さないので差はほとんどありません。" : v.text ? "探す回数は減る見込みです。照合順序でそろえる手間は変わりません。" : "探す回数は減る見込みです。時間は測っていません。")
  });
})();
