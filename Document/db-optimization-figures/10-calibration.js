// 測った値で選ぶ仕組みの図。
(() => {
  "use strict";
  const { add } = window.OptimizationFigures;
  const num = (n) => Math.round(n).toLocaleString("ja-JP");
  const range = (n, f = (i) => i) => Array.from({ length: n }, (_, i) => f(i));
  const count = (label, value, unit = "回", kind = "計算") => ({ label, value, text: `${num(value)} ${unit}`, kind });
  const time = (value, label = "時間の目安") => ({ label, value, text: value.toFixed(1), kind: "計算" });
  const middle = (list) => { const s = [...list].sort((a, b) => a - b); return (s[(s.length - 1) >> 1] + s[s.length >> 1]) / 2; };
  // いつも同じ並びになる、ばらつきの元（-1〜1）。
  const shake = (i) => { const x = Math.sin(i * 127.1 + 11.7) * 43758.5453; return (x - Math.floor(x)) * 2 - 1; };

  const join = { hash: (left, right) => right * 0.012 + left * 0.004 + 0.2, key: (left) => left * 0.03, reserved: (left, right) => right * 0.009 + left * 0.0035 + 0.4 };
  add("結合の方式選び(D22・D30)", {
    knobs: [{ id: "left", label: "左の行", min: 10, max: 100000, value: 1000, log: true }, { id: "right", label: "右の行", min: 10, max: 100000, value: 10000, log: true }, { id: "state", label: "測った条件", options: ["今と同じ", "データが変わった", "同じだがメモリ不足"] }],
    sides: ["ハッシュ", "主キー探索", "予約付きハッシュ", "測った値で選ぶ"],
    why: "左が少ないと、右を全部読んで表を作る手間が詰まりです。主キーで直接引く方が勝ちます。左が多いと、1件ずつ引く手間が詰まりになり、ハッシュが勝ちます。どこで入れ替わるかは機械とデータで変わるので、同じ条件で測った値で選びます。自動で選んだときの効果は、まだ確かめていません。",
    draw: (v, after, side) => {
      const costs = { hash: join.hash(v.left, v.right), key: join.key(v.left), reserved: join.reserved(v.left, v.right) }, names = { hash: "ハッシュ", key: "主キー探索", reserved: "予約付きハッシュ" };
      const best = Object.keys(costs).sort((a, b) => costs[a] - costs[b])[0], auto = v.state === 1 ? "hash" : v.state === 2 && best === "reserved" ? "key" : best, way = ["hash", "key", "reserved", auto][side];
      return { boxes: side === 3 ? Object.keys(costs).map((k) => ({ title: names[k], chips: [v.state === 1 ? ["使えない値", "off"] : [costs[k].toFixed(1), k === best ? "use" : "off"]], on: k === auto })) : [{ title: names[way], chips: way === "key" ? ["左の行ごとに、右を1件引く"] : ["右を表に入れる", "左の行で表を引く"], on: true }],
        bars: [time(costs[way] + (side === 3 ? 0.1 : 0)), count("右から先に読む行", way === "key" ? 0 : v.right, "行", "ディスク"), count("引く", v.left)],
        say: side < 3 ? ["右の行を、全部メモリの表に入れます。", "表は作らず、右の主キーで引きます。", "表のメモリを、作る前にまとめて予約します。"][side] : v.state === 1 ? "データの版が違うので、いつものハッシュに戻します。" : v.state === 2 && best === "reserved" ? "予約が通らないので、主キー探索で動かします。" : `${names[auto]}を選びました。` };
    },
    verdict: () => "どれが勝つかは、左右の行の数で入れ替わります。",
    curve: { knob: "left", x: "左の行", y: "時間の目安", from: 10, to: 100000, log: true, series: [{ name: "ハッシュ", f: (x, v) => join.hash(x, v.right) }, { name: "主キー探索", f: (x) => join.key(x) }, { name: "予約付きハッシュ", f: (x, v) => join.reserved(x, v.right) }] },
    note: "予約付きは、複数列のキーを型付きで比べられる結合などが候補。向かない結合では比べない。"
  });

  // 本物の決まり：2ブロックの、それぞれ両方の順番で、差の真ん中の値が短くなった時だけ使う。
  const trials = (v) => range(16, (i) => { const block = i >> 3, n = i % 8 + 1, first = (block + n) % 2 !== 0, late = 100 + shake(i * 2 + 1) * v.noise, early = 100 * (1 - v.gain / 100) + shake(i * 2 + 2) * v.noise; return { block, first, gap: early - late, late, early }; });
  add("条件を置く位置の選択(D20)", {
    knobs: [{ id: "gain", label: "先に選ぶと縮む割合", min: -60, max: 60, value: 28, unit: "%" }, { id: "noise", label: "測った時間のばらつき", min: 0, max: 40, value: 8, unit: "%" }, { id: "state", label: "使うとき", options: ["測った時と同じ", "データが変わった"] }],
    sides: ["固定：ビューの後で選ぶ", "固定：結合の前で選ぶ", "測った値で選ぶ"],
    why: "先に選ぶと速いか遅いかは、形を見ただけでは決まりません。同じ問い合わせを両方の形で動かし、4つの組の全部で縮んだときだけ、先に選びます。遅くなる形を固定で使う危険が消えます。測る時間と、条件が合うかを見る手間は残ります。",
    draw: (v, after, side) => {
      const list = trials(v), groups = [0, 1].flatMap((b) => [true, false].map((f) => ({ b, f, gap: middle(list.filter((t) => t.block === b && t.first === f).map((t) => t.gap)) })));
      const win = middle(list.map((t) => t.early)) < middle(list.map((t) => t.late)) && groups.every((g) => g.gap < 0), use = win && v.state === 0, late = 100, early = 100 - v.gain;
      if (side < 2) return { cells: { columns: 8, items: list.map((t) => [num(side ? t.early : t.late), side ? t.early < t.late ? "use" : "waste" : ""]) }, bars: [time(side ? early : late)], say: side ? "青は、相手の形より短かった回です。" : "8回を2まとまり。最初の慣らしは数えません。" };
      return { boxes: groups.map((g) => ({ title: `${g.b + 1}つ目・${g.f ? "前を先に測る" : "後を先に測る"}`, chips: [[`${g.gap > 0 ? "+" : ""}${g.gap.toFixed(1)}`, g.gap < 0 ? "use" : "waste"]] })), bars: [time((use ? early : late) + 0.4)], say: v.state ? "データの版が違うので、測った値を使いません。ビューの後で選びます。" : win ? "4つの組が全部縮んだので、先に選びます。" : "1つでも縮まない組があれば、ビューの後で選びます。" };
    },
    verdict: (v, a, b, c) => c.bars[0].value < a.bars[0].value ? "自動も速い形を選びました。" : "自動は、今までの形のままです。",
    note: "測る順番を入れ替えるのは、先に測った方が不利になる癖を消すため。"
  });

  add("退避先のディスク選び(D17・32o)", {
    knobs: [{ id: "parts", label: "溢れた区切り", min: 1, max: 10, value: 6, unit: "個" }, { id: "speed", label: "別のディスクの書く時間", min: 0.5, max: 4, value: 1, step: 0.1, unit: "倍" }, { id: "room", label: "別のディスクの空き", options: ["足りる", "足りない"] }],
    sides: ["標準の場所", "別のディスクに固定", "測った値で選ぶ"],
    why: "元の表と一時ファイルが同じディスクにあると、読みと書きが取り合います。別の物理ディスクへ書けば、書いている間に次を読めます。詰まりは、2台のうち遅い方へ移ります。別のディスクが遅いと負けるので、演算ごとに測った値で選びます。空きが足りなければ標準へ戻します。",
    draw: (v, after, side) => {
      const same = v.parts * 14 + 4, other = Math.max(v.parts * 5 + v.speed * 5, 5 + v.parts * v.speed * 5) + 4, away = v.room === 0 && (side === 1 || side === 2 && other < same);
      const read = range(v.parts, (i) => ({ id: `r${i}`, name: `読む${i + 1}`, kind: "ディスク", ms: 5 })), put = range(v.parts, (i) => ({ id: `w${i}`, name: `書く${i + 1}`, kind: "ディスク", ms: 5 * (away ? v.speed : 1), after: [`r${i}`] }));
      const back = { name: "読み戻す", kind: "ディスク", ms: 4, after: [`w${v.parts - 1}`] };
      return { lanes: away ? [{ name: "元の表のディスク", tasks: read }, { name: "別のディスク", tasks: [...put, back] }] : [{ name: "元の表のディスク", tasks: [...read.flatMap((r, i) => [r, { name: "頭を動かす", kind: "ディスク", ms: 2 }, put[i], ...(i < v.parts - 1 ? [{ name: "頭を戻す", kind: "ディスク", ms: 2 }] : [])]), back] }],
        say: side && v.room ? "空きが足りないので、標準の場所に書きます。" : side === 2 && !away ? "別のディスクの方が遅いので、標準の場所に書きます。" : away ? "書いている間に、次を読めます。" : "読む、書く、を1台で交互に行います。" };
    },
    note: "HDD の例。同じ演算・表の大きさ・メモリで測った値がある時だけ選ぶ。"
  });

  add("件数集計の NUMA 配置(D23・38d)", {
    knobs: [{ id: "nodes", label: "CPU の組", min: 1, max: 4, value: 2, unit: "組" }, { id: "far", label: "遠いメモリの読む時間", min: 1, max: 3, value: 1.6, step: 0.1, unit: "倍" }, { id: "parts", label: "表の区切り", min: 2, max: 16, value: 8, unit: "個" }],
    sides: ["場所を気にしない", "近いメモリを読む"],
    why: "CPU の組ごとに近いメモリがあります。遠いメモリを読むと、組の間の通り道が詰まりになります。区切りを、それが載っている組で数えれば、その待ちが減る見込みです。組が1つの機械では何も変わりません。測った機械は組が1つだったので、効果は未確認です。",
    draw: (v, after) => {
      const workers = v.nodes * 2, lists = range(workers, () => []);
      for (let p = 0; p < v.parts; p++) { const home = p % v.nodes; const w = after ? home + v.nodes * (Math.floor(p / v.nodes) % 2) : (p + Math.floor(p / 2)) % workers, near = w % v.nodes === home; lists[w].push({ name: `区切り${p + 1}${near ? "（近い）" : "（遠い）"}`, kind: near ? "メモリ待ち" : "通信", ms: near ? 5 : 5 * v.far }); }
      return { lanes: lists.map((tasks, w) => ({ name: `組${w % v.nodes + 1}の CPU`, tasks })), say: v.nodes === 1 ? "組が1つなので、全部が近いメモリです。この配置は使いません。" : after ? "それぞれの組が、自分の近くだけを数えます。" : "隣の組のメモリも読みに行きます。" };
    },
    verdict: (v) => v.nodes === 1 ? "組が1つなら、使いません。" : "図は見込みです。本物の機械での効果は、まだ測っていません。",
    note: "製品の入口は、空いている時に32回に1回試す。1割以上の短縮が3回続いた時だけ切り替える。"
  });

  add("公開クエリの自動の校正(D31)", {
    knobs: [{ id: "trials", label: "必要な試行", min: 2, max: 12, value: 8, unit: "回" }, { id: "stop", label: "中断までに終えた試行", min: 0, max: 12, value: 5, unit: "回" }, { id: "query", label: "割り込んだ要求", min: 1, max: 20, value: 6, unit: "ミリ秒" }],
    sides: ["中断したら最初から", "終えた試行を残して続ける"],
    why: "公開した問い合わせの結合を裏で測ります。普段の要求が来たら中断し、空いたら続きから測ります。終えた試行を使い回すので、測り直しが消えます。詰まりは、測る回数から、裏で使える空き時間へ移ります。最初の試行で止まると、残せる物がなく差はありません。",
    draw: (v, after) => {
      const done = Math.min(v.stop, v.trials), start = after ? done : 0, all = done === v.trials;
      return { lanes: [{ name: "裏の校正", tasks: [{ name: "測る結合を探す", ms: 2 }, ...range(done, (i) => ({ name: `試行${i + 1}`, ms: 5 })), ...(all ? [] : [{ id: "stop", name: "途中の試行を捨てる", kind: "その他", ms: 1 }, ...range(v.trials - start, (i) => ({ name: `試行${start + i + 1}`, ms: 5, after: i ? [] : ["query"] }))]), { name: "結果を照合", ms: 2 }, { name: "保存", kind: "ディスク", ms: 1 }] }, ...(all ? [] : [{ name: "利用者の要求", tasks: [{ id: "query", name: "普段の問い合わせ", kind: "メモリ待ち", ms: v.query, after: ["stop"] }] }])],
        say: all ? "中断の前に、必要な試行が全部終わりました。" : after ? `試行${done + 1}から続けます。` : "終えた試行も、もう一度測ります。" };
    },
    note: "データ・公開版・環境・設定が同じ時だけ続きに使う。途中の試行は数に入れない。"
  });

  const readCost = (drive, far, depth) => (drive ? 0.4 + (far ? 9 : 0) : 0.08 + (far ? 0.02 : 0)) * (drive ? 1 + (depth - 1) * (far ? 0.7 : 0.9) : 1 + (depth - 1) * 0.3);
  add("ディスクの読む単価を測る(D32・32c)", {
    knobs: [{ id: "drive", label: "ドライブ", options: ["SSD", "HDD"] }, { id: "depth", label: "同時に出す読み", min: 1, max: 16, value: 4, unit: "個" }],
    sides: ["順番に読む", "飛び飛びに読む"],
    steps: 4,
    why: "同じ大きさの読みでも、読む順番で時間が変わります。HDD では、頭を動かす時間が詰まりになります。実際の保存先で両方の単価を測っておけば、後で読む時間を見積もれます。この測定だけで問い合わせが速くなるわけではありません。",
    draw: (v, far) => {
      const place = range(64), order = place.map((i) => far ? (i * 37 + 11) % 64 : i), done = (v.step + 1) * 16, seen = new Map(order.slice(0, done).map((p, i) => [p, i + 1]));
      let move = 0;
      for (let i = 1; i < done; i++) move += Math.abs(order[i] - order[i - 1]);
      const cost = readCost(v.drive, far, v.depth);
      return { cells: { columns: 16, items: place.map((p) => [seen.has(p) ? String(seen.get(p)) : "", seen.has(p) ? seen.get(p) > done - v.depth ? "now" : "use" : "off"]) }, bars: [count("動いた距離", move, "マス", "ディスク"), { ...time(cost, "1回の読みの目安"), text: cost.toFixed(2), kind: "ディスク" }], say: far ? "数は読む順番。行き先が毎回離れています。" : "数は読む順番。隣を続けて読みます。" };
    },
    verdict: (v) => v.drive ? "HDD では、順番の違いが大きく出ます。" : "SSD では、順番の違いが小さくなります。",
    note: "本物は、OS が覚えた中身を使わずに読む。何個も同時に出すと、1回ごとの待ちは延びる。"
  });

  add("費用の見積もり(D33)", {
    knobs: [{ id: "requests", label: "読んだ回数", min: 1, max: 5000, value: 400, log: true, unit: "回" }, { id: "drive", label: "ドライブ", options: ["SSD", "HDD"] }, { id: "state", label: "観測した条件", options: ["測った時と同じ", "別のディスク", "同時に出す数が違う", "終わっていない読みがある", "ほかの読みと重なった"] }],
    sides: ["順番に読んだと仮定", "飛び飛びに読んだと仮定"],
    why: "通常の実行で数えた読みの回数に、測った単価を掛けます。本当の順番は分からないので、両方の場合を出します。詰まりがディスクかどうかを見当づける部品です。条件が1つでも違えば、数字を出しません。見積もるだけで、方式を変えたり速くしたりはしません。",
    draw: (v, far) => {
      const cost = readCost(v.drive, far, 4), ok = v.state === 0, checks = ["同じディスク", "同じ同時の数", "全部の読みが終わった", "ほかと重ならない"];
      return { boxes: [{ title: "条件の確かめ", chips: checks.map((c, i) => [c, v.state === i + 1 ? "waste" : "use"]) }, { title: "計算", chips: ok ? [`${cost.toFixed(2)} × ${num(v.requests)}`] : [["出さない", "off"]], on: ok }], bars: [{ ...time(ok ? cost * v.requests : 0, "読みの時間の合計の見積もり"), text: ok ? (cost * v.requests < 10 ? (cost * v.requests).toFixed(2) : num(cost * v.requests)) : "見積もらない", kind: "ディスク" }], say: ok ? "本当の時間は、この2つの間とは限りません。" : "合わない単価で計算すると、もっともらしい間違いになります。" };
    },
    verdict: (v, a, b) => v.state ? "条件が合わないので、どちらの見積もりも出しません。" : "2つの差が大きいほど、読む順番を知る事が大切です。",
    note: "出すのは、1回ごとの待ちを足した合計。同時に読んだ時は、終わるまでの時間とは違う。"
  });

  add("測定がなければ標準の方式(32m)", {
    knobs: [{ id: "state", label: "測った値", options: ["合っている", "ない", "データが変わって古い", "壊れている"], value: 2 }, { id: "grow", label: "測った後に増えた行", min: 1, max: 20, value: 8, unit: "倍" }],
    sides: ["確かめずに使う作り（仮）", "確かめて、だめなら標準（今）"],
    why: "測った値は、同じ条件でしか当たりません。古い値で選ぶと、増えた行で遅い方式を使い続けることがあります。使う前に確かめ、合わなければ今までの方式に戻します。速くするためではなく、大きく遅くなるのを防ぐ決まりです。少ししか変わっていない時は、標準の方が遅いこともあります。",
    draw: (v, after) => {
      const rows = v.state === 2 ? v.grow : 1, chosen = rows * 3, standard = 5 + rows, broken = v.state === 3, none = v.state === 1, use = after ? v.state === 0 : !none && !broken;
      return { boxes: [{ title: "測った値", chips: [[["行の少ない表では方式 A が速い", "値がない", "前のデータで測った値", "読めない値"][v.state], v.state ? "waste" : "use"]] }, ...(after ? [{ title: "確かめ", chips: [v.state ? ["使わない", "off"] : ["使う", "use"]] }] : []), { title: "動かす方式", chips: [[broken && !after ? "止まる" : use ? "測って選んだ方式 A" : "標準の方式", broken && !after ? "waste" : "now"]], on: true }],
        bars: [{ ...time(broken && !after ? 0 : (use ? chosen : standard) + (after ? 0.1 : 0)), ...(broken && !after ? { text: "答えが出ない" } : {}) }], say: after ? v.state ? "理由を残して、標準の方式で動かします。" : "条件が合ったので、測った値で選びます。" : v.state === 2 ? "行が増えたのに、前の選び方のままです。" : "確かめずに進みます。" };
    },
    verdict: (v, a, b) => v.state === 3 ? "壊れた値があっても、答えは返ります。" : v.state === 2 && b.bars[0].value > a.bars[0].value ? "この程度の増え方なら、標準の方が少し遅くなります。" : v.state === 2 ? "古い値で選び続けるより速く終わります。" : "確かめる手間だけの差です。"
  });

  add("通常の問い合わせを優先", {
    knobs: [{ id: "left", label: "校正の残り", min: 0, max: 8, value: 5, unit: "回分" }, { id: "query", label: "問い合わせの仕事", min: 1, max: 8, value: 4, unit: "回分" }],
    sides: ["校正と交代で動く", "校正を中断する"],
    why: "校正も同じ CPU とディスクを使うので、続けると利用者が待たされます。問い合わせが始まったら校正に中断を伝え、終わるまで次の校正を始めません。詰まりは、校正との取り合いから、問い合わせ自身の仕事へ戻ります。校正の仕事は消えず、後の空き時間へ回ります。",
    draw: (v, after) => {
      const tasks = [];
      for (let i = 0; i < Math.max(v.query, after ? 0 : 1); i++) {
        if (after ? i === 0 && v.left > 0 : i < v.left) tasks.push(after ? { name: "校正が止まる", kind: "その他", ms: 1.5 } : { name: `校正${i + 1}`, ms: 6 });
        tasks.push({ name: `問い合わせ${i + 1}`, kind: "メモリ待ち", ms: 5 });
      }
      return { lanes: [{ name: "同じ CPU とディスク", tasks }], say: v.left === 0 ? "校正が動いていないので、同じです。" : after ? `残りの校正 ${v.left} 回分は、空いた時に行います。` : "問い合わせの間に、校正が割り込みます。" };
    },
    note: "図は、利用者の答えが出るまで。後に回した校正は入れていない。"
  });

  add("変わった影響だけ測り直す(32j・32k・34m・37c)", {
    knobs: [{ id: "changed", label: "変わった物", options: ["ビュー A の公開版", "注文の表のディスク", "新しいビュー D が増えた", "CPU や OS", "何も変わらない"] }, { id: "minutes", label: "1つを測る時間", min: 1, max: 10, value: 3, unit: "分" }],
    sides: ["全部測り直す", "関係する値だけ"],
    why: "測った値ごとに、何に頼っているかを残します。変わった物に頼る値だけを無効にするので、測る仕事が減ります。詰まりは、測る時間から、頼っている物を正しく記録する所へ移ります。CPU や OS が変わると全部が関係するので、差は消えます。製品に入口はありますが、確かめたのは公開した結合の範囲です。",
    draw: (v, after) => {
      const deps = [["結合1", ["ビュー A", "注文", "機械"]], ["結合2", ["ビュー A", "顧客", "機械"]], ["結合3", ["ビュー B", "注文", "機械"]], ["結合4", ["ビュー C", "商品", "機械"]], ["結合5", ["ビュー C", "顧客", "機械"]]].concat(v.changed === 2 ? [["結合6", ["ビュー D", "商品", "機械"]]] : []);
      const changed = ["ビュー A", "注文", "ビュー D", "機械", ""][v.changed], again = deps.filter(([, need]) => !after || need.includes(changed));
      return { boxes: deps.map(([title, need]) => ({ title, chips: need.map((n) => [n, n === changed ? "now" : ""]), on: again.some((a) => a[0] === title) })), bars: [count("測り直す結合", again.length, "個"), count("測る時間の目安", again.length * v.minutes, "分")], say: after ? again.length ? "色の付いた枠だけを測ります。" : "前の値を全部使えます。" : "関係のない結合も測ります。" };
    },
    note: "ほかの演算まで含めた測り直しは、まだ確かめていない。"
  });

  add("測る対象の解析・実際の型・固定表への保存(32e・32f・32l)", {
    knobs: [{ id: "queries", label: "公開した問い合わせ", min: 1, max: 20, value: 4, unit: "個" }, { id: "again", label: "測る時期", options: ["初めて", "再起動の後"] }],
    sides: ["ありそうな組を全部測る", "使う組だけ測り、結果を残す"],
    why: "問い合わせの計画から、本当に使う行の型・キー・演算の組を取り出して測ります。使わない組を測る時間が消えます。結果を管理用の表に残すので、再起動の後は読むだけです。使う組が増えて全部になれば、差は消えます。製品に入口はありますが、使うかどうかの判断はまだです。",
    draw: (v, after) => {
      const types = ["注文", "顧客", "結合の途中の行", "選んだ列だけの行"], ops = ["主キー結合", "複数列の結合", "ハッシュ結合", "予約付き", "空の相手"], used = new Set(range(v.queries, (q) => (q * 7) % 20));
      let measured = 0;
      const items = types.flatMap((t, r) => ops.map((o, c) => { const need = used.has(r * 5 + c), go = after ? need && v.again === 0 : true; if (go) measured++; return [need ? "使う" : "", go ? need ? "use" : "waste" : need ? "now" : "off"]; }));
      return { cells: { columns: 5, items }, bars: [count("測る組", measured, "個"), count("保存した表から読む", after && v.again ? used.size : 0, "個", "ディスク")], say: after ? v.again ? "前に測った値を読むだけです。" : "実際の行の型で、使う組だけを測ります。" : "だいだい色の組は、どの問い合わせも使いません。" };
    },
    note: "縦は行の型4つ、横は演算5つの例。組の数は説明用。"
  });

  add("判断の理由を残す(33d・33e・33h・33i)", {
    knobs: [{ id: "scene", label: "起きた事", options: ["測った値で選んだ", "測った値がない", "メモリの予約が通らない", "データが変わっていた"] }, { id: "decisions", label: "1回の実行の判断", min: 1, max: 24, value: 4, unit: "個" }],
    sides: ["残さない", "計画に結び付けて残す"],
    why: "選んだ方式と、本当に動いた方式は違うことがあります。両方と理由を実行計画の場所に結び付けて残すと、遅い原因が選び方か、条件の違いか、メモリ不足かを追えます。速くする仕組みではなく、詰まりを探す材料です。記録する手間が少し増えるので、残す数に上限があります。",
    draw: (v, after) => {
      const [selected, actual, reason, calibration] = [["ハッシュ", "ハッシュ", "MeasuredFixedMedian", "測定の番号あり"], ["条件式", "条件式", "CalibrationMismatch", "合う測定なし"], ["ハッシュ", "順に比べる", "ReservationDenied", "測定の番号あり"], ["ビューの後で選ぶ", "ビューの後で選ぶ", "PredicateCalibrationInputChanged", "前の測定は使わない"]][v.scene], keep = after ? Math.min(v.decisions, 16) : 0;
      return { boxes: after ? [{ title: "計画の場所", chips: ["演算 3"] }, { title: "選んだ方式", chips: [[selected, "use"]] }, { title: "動いた方式", chips: [[actual, actual === selected ? "use" : "waste"]], on: true }, { title: "理由", chips: [reason] }, { title: "根拠", chips: [calibration] }] : [{ title: "見える物", chips: ["答え", "かかった時間"] }],
        bars: [count("残した判断", keep, "個", "割り当て"), count("理由の分からない判断", v.decisions - keep, "個", "その他")], say: after ? keep < v.decisions ? "上限を超えた分は、落とした数だけを残します。" : actual !== selected ? "選んだ物と動いた物が違うと分かります。" : "後から、選んだ理由を読めます。" : "遅くても、どの方式が動いたか分かりません。" };
    },
    verdict: () => "速さではなく、調べやすさの違いです。",
    note: "上限は、図では16個とした。本物はメモリの予算にも合わせる。"
  });

  const works = [
    { name: "整数の集計", a: "順に比べる", b: "ハッシュ", cost: (n) => [n * 0.03, 1 + n * 0.012] },
    { name: "重複除去", a: "順に比べる", b: "ハッシュ", cost: (n) => [n * 0.02, 0.8 + n * 0.011] },
    { name: "区切りの大きさ", a: "小さい区切り", b: "大きい区切り", cost: (n) => [1 + n * 0.03, 3 + n * 0.02] },
    { name: "合流の数", a: "2つずつ", b: "8つずつ", cost: (n) => [n * 0.004 * Math.ceil(Math.log2(n)), 1.5 + n * 0.005 * Math.ceil(Math.log(n) / Math.log(8))] },
    { name: "先頭 n 件", a: "全部並べる", b: "n 件だけ持つ", cost: (n) => [n * 0.004 * Math.log2(n), 0.5 + n * 0.012] },
    { name: "集合演算", a: "全部並べる", b: "ハッシュ", cost: (n) => [n * 0.005 * Math.log2(n), 1.2 + n * 0.014] }];
  add("整数の集計・重複除去・区切りの大きさ・合流の数・先頭 n 件・集合演算の自動選択(29a〜e・29g)", {
    knobs: [{ id: "work", label: "演算", options: works.map((w) => w.name) }, { id: "rows", label: "行", min: 16, max: 5000, value: 400, log: true }, { id: "choose", label: "選ぶ手間", min: 0.1, max: 5, value: 1.5, step: 0.1, unit: "ミリ秒" }],
    sides: ["固定：方式1", "固定：方式2", "自動（却下）"],
    why: "採りませんでした。自動は速い方を選べても、測った値と今の条件を照らす手間が必ず付きます。だから、同じ方式を初めから固定した場合には勝てません。小さい入力では、その手間が詰まりになります。間違った固定には勝てますが、固定の方式を上手に決める方が得でした。",
    draw: (v, after, side) => {
      const w = works[v.work], cost = w.cost(v.rows), best = cost[0] <= cost[1] ? 0 : 1, pick = side === 2 ? best : side;
      return { lanes: [{ name: w.name, tasks: [...(side === 2 ? [{ name: "表と環境を確かめる", kind: "その他", ms: v.choose * 0.6 }, { name: "測った値と比べる", kind: "その他", ms: v.choose * 0.4 }] : []), { name: pick ? w.b : w.a, ms: cost[pick] }] }], say: side === 2 ? `「${pick ? w.b : w.a}」を選びました。同じ固定より、選ぶ手間の分だけ遅いです。` : `いつも「${pick ? w.b : w.a}」で動かします。` };
    },
    verdict: (v) => { const w = works[v.work], [a, b] = w.cost(v.rows); return `この条件で一番速いのは、固定の「${a <= b ? w.a : w.b}」です。自動は同じ方式に手間が付きます。`; },
    curve: { knob: "rows", x: "行", y: "時間の目安", from: 16, to: 5000, log: true, series: [{ name: "方式1", f: (x, v) => works[v.work].cost(x)[0] }, { name: "方式2", f: (x, v) => works[v.work].cost(x)[1] }, { name: "自動", f: (x, v) => v.choose + Math.min(...works[v.work].cost(x)) }] },
    note: "整数の集計（29a）だけは、試験用の入口に残っている。固定の方式そのものは製品で使う物もある。"
  });
})();
