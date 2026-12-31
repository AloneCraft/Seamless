// 問い合わせの書き換え（FLinq）の図。棒の数は、小さな例をここで本当に動かして数える。
(() => {
  "use strict";
  const { add, film, pile, growth } = window.OptimizationFigures;

  /** いつも同じ並びになる、ばらばらの整数。 */
  const nums = (n, max = 100, seed = 5) => Array.from({ length: n }, () => (seed = (seed * 1103515245 + 12345) % 2147483648) % 9973 % max);
  const seq = (n, from = 0) => Array.from({ length: n }, (_, i) => from + i);
  const sum = (xs) => xs.reduce((a, x) => a + x, 0);
  const bar = (label, value, unit = "回", kind = "計算") => ({ label, value, text: `${value.toLocaleString("ja")} ${unit}`, kind });
  const cells = (items, columns = 16) => ({ columns, items: items.length ? items : [["空", "off"]] });
  const list = (xs, most = 6) => (xs.length ? xs.slice(0, most).join(", ") + (xs.length > most ? ` … ${xs.length}件` : "") : "0件");
  const answer = (x) => `答え ${Array.isArray(x) ? list(x) : x}`;
  /** 並べ替えて、比べた回数も返す。同じ値の順番は変えない。 */
  const sorted = (xs, key = (x) => x) => {
    let compares = 0;
    const rows = [...xs].sort((a, b) => (compares++, key(a) < key(b) ? -1 : key(a) > key(b) ? 1 : 0));
    return { rows, compares };
  };
  /** 答えが同じかと、選んだ棒の変わり方を言う。 */
  const judge = (label, more) => (v, a, b) => {
    const x = a.bars.find((r) => r.label === label), y = b.bars.find((r) => r.label === label);
    return `${a.total === b.total ? "答えは同じです。" : "答えが違います。"}${label}は ${x.text} → ${y.text}。${x.value === y.value ? "この条件では差がありません。" : y.value > x.value ? "この条件では増えます。" : ""}${more?.(v, a, b) ?? ""}`;
  };
  const SORT = "比べた回数は、このページの並べ替えで数えました。本物の並べ替えとは少し違います。";
  const TRIED = ["いまの形", "試した形（採らない）"];
  const lines = (code) => code.split("\n").length;

  // ---- 全体の組み立て ----

  add("呼び出しを1本のループに融合", {
    knobs: [{ id: "n", label: "行", min: 2, max: 24, value: 10, unit: "行" }, { id: "form", label: "式の形", options: ["生成器が読める", "読めない（対象外）"] }],
    steps: (v) => v.n,
    sides: ["段ごとの部品", "1本のループ"],
    why: "段ごとの部品では、1行のために「次をください」の呼び出しが段の数だけ重なります。1本のループなら、その呼び出しと部品の割り当てが消えます。詰まりは、行を読むことと、条件や計算そのものへ移ります。",
    draw: (v, after) => {
      const xs = nums(v.n, 20), fused = after && v.form === 0, x = xs[v.step], even = x % 2 === 0;
      let calls = 0, total = 0;
      if (fused) { for (const y of xs) if (y % 2 === 0) total += y * 3; }
      else {
        let at = 0;
        const source = () => (calls++, at < xs.length ? { x: xs[at++] } : null);
        const where = () => { calls++; for (let r; (r = source());) if (calls++, r.x % 2 === 0) return r; return null; };
        const select = () => { calls++; const r = where(); return r && (calls++, { x: r.x * 3 }); };
        for (let r; (r = select());) total += r.x;
      }
      return {
        total: answer(total),
        code: fused ? "var sum = 0;\nforeach (var x in rows)\n    if (x % 2 == 0) sum += x * 3;" : "rows.Where(x => x % 2 == 0)\n    .Select(x => x * 3)\n    .Sum()",
        boxes: fused ? [{ title: `${v.step + 1}行目`, chips: [[x, "now"], even ? `${x}×3 を足す` : ["捨てる", "off"]], on: true }]
          : [{ title: "源", chips: [[x, "now"]], on: true }, { title: "Where", chips: [even ? [x, "use"] : ["捨てる", "off"]], on: true }, { title: "Select", chips: even ? [[x * 3, "use"]] : [], on: even, empty: "来ない" }, { title: "Sum", chips: even ? [["足す", "use"]] : [], on: even, empty: "来ない" }],
        bars: [bar("段と関数の呼び出し", calls), bar("作る段の部品", fused ? 0 : 2, "個", "割り当て")]
      };
    },
    verdict: judge("段と関数の呼び出し", (v) => (v.form ? "式を読めないと、元の呼び出しのまま動きます。" : ""))
  });

  add("配列を直接読む", {
    knobs: [{ id: "n", label: "行", min: 1, max: 40, value: 20, unit: "行" }, { id: "kind", label: "源", options: ["配列・List", "つながっていない源"] }],
    sides: ["1件ずつ頼む", "領域を直接読む"],
    why: "配列は、同じ大きさの値がメモリに並んでいます。次の場所は足し算だけで分かるので、1件ごとの呼び出しが要りません。詰まりは、メモリから値を運ぶ速さへ移ります。",
    draw: (v, after) => {
      const xs = nums(v.n, 50), memory = Array(48).fill(["", "off"]);
      xs.forEach((x, i) => { memory[v.kind ? (i * 7 + 3) % 48 : i] = [x, "use"]; });
      let calls = 0, total = 0, at = -1;
      if (after) calls++;
      if (after && !v.kind) for (let i = 0; i < xs.length; i++) total += xs[i];
      else { const next = () => (calls++, ++at < xs.length), current = () => (calls++, xs[at]); while (next()) total += current(); }
      return {
        total: answer(total),
        code: after ? "if (rows.TryGetSpan(out var span))\n    for (var i = 0; i < span.Length; i++) sum += span[i];\nelse\n    … // 1件ずつ" : "while (e.MoveNext())\n    sum += e.Current;",
        cells: cells(memory),
        bars: [bar("呼び出し", calls), bar("読んだ値", xs.length, "個", "メモリ待ち")],
        say: v.kind ? "値が離れた場所にあり、1本の領域として渡せません。" : "値が隣どうしに並んでいます。"
      };
    },
    verdict: judge("呼び出し", (v) => (v.kind ? "直接読めるかを1回聞くぶん、むだになります。" : ""))
  });

  add("表の列挙に直接部品を渡す", {
    knobs: [{ id: "n", label: "表の行", min: 4, max: 64, value: 32, unit: "行" }, { id: "end", label: "最後の処理", options: ["Sum(金額)", "条件のない Count()"] }],
    sides: ["行を1つずつ受け取る", "処理を表へ渡す"],
    why: "行を受け取る形では、表の列挙子を行ごとに2回呼びます。どの表か実行するまで分からないので、呼び先を溶かし込めません。処理を構造体で表へ渡すと、表の中のループに処理が入ります。詰まりは、ページから行を読むことへ移ります。",
    draw: (v, after) => {
      const xs = nums(v.n, 100), count = v.end === 1, shortcut = after && count;
      let calls = 0, reads = 0, total = 0, at = -1;
      const accept = (x) => { reads++; total += count ? 1 : x; };
      if (shortcut) { calls++; total = xs.length; }
      else if (after) { calls++; for (const x of xs) accept(x); }
      else { const next = () => (calls++, ++at < xs.length), current = () => (calls++, xs[at]); while (next()) accept(current()); }
      return {
        total: answer(total),
        code: after ? (count ? "rows.Count // 表が持つ件数" : "var add = new AddAmount();\nrows.Iterate(ref add); // 表の中のループが add を直接使う") : "foreach (var r in (IEnumerable<Row>)rows)\n    total += " + (count ? "1;" : "r.Amount;"),
        boxes: Array.from({ length: Math.ceil(v.n / 8) }, (_, p) => ({ title: `ページ${p}`, chips: xs.slice(p * 8, p * 8 + 8).map((x) => [x, shortcut ? "off" : "use"]), on: !shortcut })),
        bars: [bar("表への呼び出し", calls), bar("読んだ行", reads, "行", "メモリ待ち")]
      };
    },
    verdict: judge("表への呼び出し", (v) => (v.end ? "条件がなければ、行を1つも読みません。" : ""))
  });

  add("条件の押し下げ", {
    knobs: [{ id: "rows", label: "注文の行", min: 50, max: 2000, step: 50, value: 1000, unit: "行" }, { id: "keep", label: "条件を通る割合", min: 0, max: 100, value: 20, unit: "%" }, { id: "op", label: "途中の演算と条件", options: ["結合、注文の条件", "結合、客の条件", "並べ替え", "重複除去"] }],
    sides: ["後で条件を調べる", "先に条件を調べる"],
    why: "結合・並べ替え・重複除去は、入る行が多いほど重くなります。先に条件で減らすと、そこへ入る矢印が細くなります。詰まりは、残した行の処理と、全部の行の条件を調べることへ移ります。全部の行が通る条件なら、差はほとんどありません。",
    draw: (v, after) => {
      const money = nums(v.rows, 100), orders = money.map((price, i) => ({ id: i, price, who: (i * 7 + 3) % 200 })), people = seq(200).map((id) => ({ id, area: id * 37 % 100 }));
      const test = v.op === 1 ? (r) => r.area < v.keep : (r) => r.price < v.keep, code = v.op === 1 ? `x.Area < ${v.keep}` : v.op === 3 ? `x < ${v.keep}` : `x.Price < ${v.keep}`;
      const nodes = [], links = [], from = (id, name, rows) => (nodes.push({ id, name, does: `${rows.length.toLocaleString("ja")}行` }), { id, rows });
      const flow = (input, to) => links.push({ from: input.id, to, rows: input.rows.length });
      const filter = (input) => { const rows = input.rows.filter(test); nodes.push({ id: "where", name: "条件", does: "調べる", work: input.rows.length, drop: input.rows.length - rows.length }); flow(input, "where"); return { id: "where", rows }; };
      const join = (left, right) => {
        const table = new Map(); let work = 0;
        for (const p of right.rows) { table.set(p.id, p); work++; }
        const rows = left.rows.flatMap((o) => (work++, table.has(o.who) ? [{ ...o, area: table.get(o.who).area }] : []));
        nodes.push({ id: "join", name: "結合", does: "入れる・引く", work, drop: left.rows.length - rows.length });
        flow(left, "join"); flow(right, "join");
        return { id: "join", rows };
      };
      const order = (input) => { const s = sorted(input.rows, (o) => o.price); nodes.push({ id: "sort", name: "並べ替え", does: "比べる", work: s.compares }); flow(input, "sort"); return { id: "sort", rows: s.rows }; };
      const distinct = (input) => { const seen = new Set(), rows = input.rows.filter((o) => !seen.has(o.price) && seen.add(o.price)); nodes.push({ id: "once", name: "重複除去", does: "入れる", work: input.rows.length, drop: input.rows.length - rows.length }); flow(input, "once"); return { id: "once", rows }; };
      let end = from("orders", v.op === 3 ? "金額" : "注文", orders);
      if (v.op < 2) {
        let right = from("people", "客", people);
        if (after && v.op === 0) end = filter(end);
        if (after && v.op === 1) right = filter(right);
        end = join(end, right);
        if (!after) end = filter(end);
      } else {
        const heavy = v.op === 2 ? order : distinct;
        end = after ? heavy(filter(end)) : filter(heavy(end));
      }
      nodes.push({ id: "end", name: "結果", does: `${end.rows.length.toLocaleString("ja")}行` });
      flow(end, "end");
      const where = `.Where(x => ${code})`, op = ["Join(客, o => o.Who, c => c.Id, …)", "Join(客, o => o.Who, c => c.Id, …)", "OrderBy(x => x.Price)", "Distinct()"][v.op];
      return {
        total: answer(end.rows.map((o) => (v.op === 3 ? o.price : o.id))), rows: { nodes, links }, work: sum(nodes.map((n) => n.work ?? 0)),
        code: !after ? `${v.op === 3 ? "金額" : "注文"}.${op}\n    ${where}` : v.op === 1 ? `注文.Join(客${where}, o => o.Who, c => c.Id, …)` : `${v.op === 3 ? "金額" : "注文"}${where}\n    .${op}`,
        say: after ? v.op === 1 ? "注文は、まだ全部が結合へ入ります。減るのは検索表に入れる客と、結合から出る行です。" : "捨てる行は、重い処理の前で消えます。" : "捨てる行にも、重い処理をしています。"
      };
    },
    note: `矢印の太さは行の数、箱の下の棒は仕事の回数、太い枠はいちばん仕事が多い所です。行は小さな例をここで本当に動かして数えました。1回の重さは仕事ごとに違うので、回数の比は時間の比ではありません。${SORT}`,
    verdict: (v, a, b) => `${a.total === b.total ? "答えは同じです。" : "答えが違います。"}仕事の回数は、全部で ${a.work.toLocaleString("ja")} → ${b.work.toLocaleString("ja")} 回です。${b.work > a.work ? "この条件では増えます。" : b.work === a.work ? "この条件では差がありません。" : ""}${v.op === 3 && b.work >= a.work ? "重複除去で大きく減る表では、先に除いたほうが条件を調べる回数が少ないからです。" : ""}`
  });

  add("射影の合成", {
    knobs: [{ id: "k", label: "つながる Select", min: 1, max: 5, value: 3, unit: "段" }, { id: "n", label: "行", min: 1, max: 40, value: 12, unit: "行" }],
    sides: ["Select を重ねる", "1つの Select"],
    why: "計算の中身は減りません。段の間で値を渡す呼び出しと、途中だけで使う組が消えます。詰まりは、式の計算そのものへ移ります。",
    draw: (v, after) => {
      const f = [[(x) => x + 1, "x + 1"], [(x) => x * 2, "x * 2"], [(x) => x - 3, "x - 3"], [(x) => x * x, "x * x"], [(x) => x % 100, "x % 100"]].slice(0, v.k), xs = nums(v.n, 20);
      let calls = 0, work = 0, carried = 0;
      const all = (x) => f.reduce((y, [g]) => (work++, g(y)), x);
      const result = after ? xs.map((x) => (calls++, all(x))) : f.reduce((ys, [g], i) => ys.map((y) => (calls++, work++, i < f.length - 1 && carried++, g(y))), xs);
      const way = f.reduce((a, [g]) => [...a, g(a.at(-1))], [xs[0]]);
      return {
        total: answer(result),
        code: after ? `rows.Select(x => {\n${f.map(([, t]) => `    x = ${t};`).join("\n")}\n    return x;\n})` : `rows\n${f.map(([, t]) => `    .Select(x => ${t})`).join("\n")}`,
        boxes: after ? [{ title: "1行目が通る所", chips: way.map((x, i) => [x, i === f.length ? "use" : "now"]), on: true }] : f.map(([, t], i) => ({ title: t, chips: [[way[i], "now"], [way[i + 1], i === f.length - 1 ? "use" : "waste"]], on: true })),
        bars: [bar("段の呼び出し", calls), bar("段の間で渡した値", carried, "個", "メモリ待ち"), bar("計算の数", work)]
      };
    },
    verdict: judge("段の呼び出し", () => "計算の数は変わりません。")
  });

  add("ビュー・関数の本体を取り込む", {
    knobs: [{ id: "limit", label: "金額の下限", min: 0, max: 100, value: 60, unit: "" }, { id: "body", label: "本体", options: ["式が1つ", "文がある（対象外）"] }],
    sides: ["ビューを呼ぶ", "本体を広げる"],
    why: "ビューを呼ぶ形では、ビューが自分の行を作り、呼び出し側がそれを受け取って捨てます。本体を広げると、2つの条件が1つのループに並びます。途中の行は作りません。詰まりは、元の表を読むことへ移ります。",
    draw: (v, after) => {
      const orders = nums(24, 100).map((x, i) => ({ x, open: i % 3 !== 0 })), inline = after && v.body === 0;
      let made = 0, calls = 0, total = 0;
      if (inline) { for (const o of orders) if (o.open && o.x >= v.limit) total += o.x; }
      else {
        const view = function* () { for (const o of orders) if (o.open) { made++; yield { Amount: o.x }; } }(), next = () => (calls++, view.next());
        for (let r; !(r = next()).done;) if (r.value.Amount >= v.limit) total += r.value.Amount;
      }
      return {
        total: answer(total),
        code: inline ? "foreach (var o in r.Orders)\n    if (o.Open && o.Amount >= limit)\n        sum += o.Amount;" : `// OpenOrders ${v.body ? "{ get { var t = …; return …; } }" : "=> Orders.Where(o => o.Open).Select(…)"}\nr.OpenOrders.Where(o => o.Amount >= limit)\n    .Sum(o => o.Amount)`,
        cells: cells(orders.map((o) => [o.x, !o.open ? "off" : o.x >= v.limit ? "use" : inline ? "off" : "waste"]), 12),
        rows: ((open, hit) => (inline ? [["注文", 24], ["2つの条件", "調べる", 24, hit, { drop: true }], ["合計", "足す", hit]] : [["注文", 24], ["ビュー", "行を作る", made, open, { drop: true }], ["条件", "調べる", open, hit, { drop: true }], ["合計", "足す", hit]]))(orders.filter((o) => o.open).length, orders.filter((o) => o.open && o.x >= v.limit).length), bars: [bar("ビューが作る途中の行", made, "行", "割り当て"), bar("ビューへの呼び出し", calls)],
        say: after && v.body ? "広げられない普通のメンバーは、そのまま呼びます。DB のビューなら、黙って遅くせず、コンパイルの誤りにします。" : inline ? "" : "だいだい色の行は、ビューが作り、呼び出し側が捨てました。"
      };
    },
    verdict: judge("ビューが作る途中の行")
  });

  add("集合の演算を LINQ へ下げる", {
    knobs: [{ id: "keep", label: "条件を通る割合", min: 0, max: 100, value: 60, unit: "%" }, { id: "use", label: "結果の受け取り方", options: ["LINQ の Sum", "ISet のまま返す（残す）"] }],
    sides: ["段ごとに集合を作る", "最後に1回だけ重複を除く"],
    why: "元が集合なら、条件で減らしても重複は生まれません。だから Where の後の集合は要りません。重複が生まれる Select の後だけ、Distinct を1つ足します。詰まりは、残った1回の重複除去へ移ります。",
    draw: (v, after) => {
      const rows = seq(24).map((id) => ({ id, city: id * 5 % 7 })), pass = (r) => r.id * 7 % 24 / 24 * 100 < v.keep, low = after && v.use === 0;
      let puts = 0, sets = 0;
      const make = (xs) => { sets++; const s = new Set(); for (const x of xs) { puts++; s.add(x); } return [...s]; };
      const some = low ? rows.filter(pass) : make(rows.filter(pass)), cities = make(some.map((r) => r.city));
      return {
        total: answer(v.use ? cities : sum(cities)),
        code: low ? "customers.AsEnumerable()\n    .Where(c => c.Id …).Select(c => c.City)\n    .Distinct().Sum()" : `Set.Where(customers, …)   // 集合1\n   .Select(c => c.City)   // 集合2${v.use ? "" : "\n   .Sum()"}`,
        boxes: [...(low ? [] : [{ title: "Where の集合", chips: some.map((r) => [r.id, "waste"]), on: true }]), { title: low ? "Distinct の集合" : "Select の集合", chips: cities.map((c) => [c, "use"]), on: true }],
        rows: [["客", 24], ["条件", "調べる", 24, some.length, { drop: true }], ...(low ? [] : [["集合1", "入れる", some.length, some.length]]), [low ? "重複除去" : "集合2", "入れる", some.length, cities.length, { drop: true }], v.use ? ["結果", cities.length] : ["合計", "足す", cities.length]], bars: [bar("集合に入れた回数", puts, "回", "メモリ待ち"), bar("作った集合", sets, "個", "割り当て")]
      };
    },
    verdict: judge("集合に入れた回数", (v) => (v.use ? "結果が ISet として要る所は、変えません。" : ""))
  });

  add("共通の Where を1回だけ読む", {
    knobs: [{ id: "n", label: "行", min: 4, max: 48, value: 24, unit: "行" }, { id: "same", label: "2つの条件", options: ["同じ", "違う（対象外）"] }],
    sides: ["2回読む", "1回で両方へ", "通った行をためる"],
    why: "2つの結果が同じ行から作れるなら、1回読んだついでに両方へ書けます。表がメモリから溢れていると、減るのはディスクの読み取りです。通った行をためる形は、式が例外を出す順番を守るために使います。ためる手間は増えます。",
    draw: (v, after, side) => {
      const xs = nums(v.n, 50), p = (x) => x % 3 === 0, q = v.same ? (x) => x % 3 === 1 : p, ids = [], double = [], times = Array(v.n).fill(0);
      let checks = 0, kept = 0;
      const scan = (test, act) => xs.forEach((x, i) => { times[i]++; checks++; if (test(x)) act(x); });
      if (v.same || side === 0) { scan(p, (x) => ids.push(x)); scan(q, (x) => double.push(x * 2)); }
      else if (after) scan(p, (x) => { ids.push(x); double.push(x * 2); });
      else { const saved = []; scan(p, (x) => { ids.push(x); saved.push(x); kept++; }); saved.forEach((x) => double.push(x * 2)); }
      const second = v.same ? "x % 3 == 1" : "x % 3 == 0";
      return {
        total: `${ids.length}件と${double.length}件`,
        code: v.same || side === 0 ? `a = rows.Where(x => x % 3 == 0).Select(x => x);\nb = rows.Where(x => ${second}).Select(x => x * 2);` : after ? "foreach (var x in rows)\n    if (x % 3 == 0) { a.Add(x); b.Add(x * 2); }" : "foreach (var x in rows)\n    if (x % 3 == 0) { a.Add(x); saved.Add(x); }\nforeach (var x in saved) b.Add(x * 2);",
        cells: cells(times.map((t) => [`${t}回`, t > 1 ? "waste" : "use"]), 12),
        rows: v.same || side === 0 ? [["表", v.n], ["条件1", "調べる", v.n, ids.length, { drop: true }], ["結果 a", ids.length], ["もう1回の表", v.n, { source: true }], ["条件2", "調べる", v.n, double.length, { drop: true }], ["結果 b", double.length]] : [["表", v.n], ["条件", "調べる", checks, ids.length, { drop: true }], ["結果 a", ids.length], ...(after ? [] : [["ためる", "しまう", kept, kept, { from: ["条件"] }]]), ["結果 b", double.length, { from: [after ? "条件" : "ためる"] }]], bars: [bar("表から読んだ行", sum(times), "行", "ディスク"), bar("条件を調べた回数", checks), bar("ためた行", kept, "行", "割り当て")]
      };
    },
    verdict: (v, a, b) => (v.same ? "条件が違うと、まとめません。3つとも同じ動きです。" : `答えは3つとも同じです。表から読んだ行は ${a.bars[0].text} → ${b.bars[0].text}。メモリの中だけなら、ためる形はかえって遅いことがあります。`)
  });

  add("式の中の同じ計算を1回に", {
    knobs: [{ id: "uses", label: "同じ式が出る回数", min: 1, max: 5, value: 2, unit: "回" }, { id: "heavy", label: "式の重さ", options: ["軽い（計算1つ）", "重い（計算20個）"] }],
    sides: ["出るたびに計算", "1回計算して使い回す"],
    why: "2回目からの計算が消えます。その代わり、値を一時の変数へ置く手間が行ごとに増えます。軽い式では、置く手間のほうが重くなることがあります。測った例でも、軽い式では遅くなりました。",
    draw: (v, after) => {
      const xs = nums(100), w = v.heavy ? 20 : 1, reuse = after && v.uses > 1;
      let work = 0, puts = 0, total = 0;
      const f = (x) => { for (let i = 0; i < w; i++) { work++; x = (x * 31 + 7) % 1009; } return x; };
      for (const x of xs) {
        if (reuse) { const t = f(x); puts++; for (let i = 0; i < v.uses; i++) total += t; } else for (let i = 0; i < v.uses; i++) total += f(x);
      }
      const f1 = v.heavy ? "Heavy(x)" : "(x * 31 + 7) % 1009";
      return {
        total: answer(total),
        code: reuse ? `rows.Sum(x => {\n    var t = ${f1};\n    return ${Array(v.uses).fill("t").join(" + ")};\n})` : `rows.Sum(x =>\n    ${Array(v.uses).fill(f1).join("\n    + ")})`,
        boxes: [{ title: "1行の中", chips: seq(v.uses).map((i) => (reuse && i ? ["使い回す", "off"] : ["計算", i ? "waste" : "use"])), on: true }],
        bars: [bar("くり返す式の計算", work), bar("一時の変数へ置く", puts, "回", "メモリ待ち")]
      };
    },
    verdict: judge("くり返す式の計算", (v) => (v.uses > 1 && !v.heavy ? "軽い式なので、計算が減っても速くなるとは言えません。" : ""))
  });

  add("変わらない値を外へ出す", {
    knobs: [{ id: "n", label: "外の行", min: 1, max: 24, value: 12, unit: "行" }, { id: "m", label: "上限の表", min: 1, max: 20, value: 8, unit: "行" }, { id: "mark", label: "印", options: ["なし", "NoHoist"] }],
    sides: ["ループの中で毎回", "ループの前に1回"],
    why: "行によって変わらない式は、何度計算しても同じ値です。前に1回だけ計算すると、行の数だけの掛け算が足し算になります。詰まりは、外の行を読むことへ移ります。",
    draw: (v, after) => {
      const xs = nums(v.n, 30), limits = nums(v.m, 30, 9), out = after && !v.mark;
      let reads = 0;
      const max = () => limits.reduce((a, x) => (reads++, Math.max(a, x)), 0);
      const once = out ? max() : 0, hits = xs.filter((x) => x < (out ? once : max())).length, name = v.mark ? "limits.Max().NoHoist" : "limits.Max()";
      return {
        total: answer(hits),
        code: out ? "var max = limits.Max();\nrows.Count(x => x < max)" : `rows.Count(x => x < ${name})`,
        boxes: xs.slice(0, 8).map((x, i) => ({ title: `行${i + 1}`, chips: [[x, "use"], out ? [`max ${once}`, "off"] : [`上限の表を${v.m}行読む`, i ? "waste" : "now"]], on: true })),
        bars: [bar("上限の表を読んだ行", reads, "行"), bar("外の行", v.n, "行")]
      };
    },
    verdict: judge("上限の表を読んだ行", (v) => (v.mark ? "NoHoist は、行ごとに計算する約束を守る印です。" : ""))
  });

  add("匿名型を構造体にする", {
    knobs: [{ id: "n", label: "行", min: 1, max: 48, value: 24, unit: "行" }, { id: "cols", label: "組の列", min: 1, max: 12, value: 3, unit: "列" }, { id: "out", label: "組の行き先", options: ["途中だけで使う", "結果として返す（残す）"] }],
    sides: ["クラスの組", "構造体の組"],
    why: "匿名型は、1行ごとに別の置き場所をもらうクラスです。途中だけの組なら、構造体にして変数の中で済ませます。割り当てと、その後片付けが消えます。列が多いと、詰まりは組の写しへ移ります。",
    draw: (v, after) => {
      const flat = after && !v.out, xs = nums(v.n);
      let bytes = 0, copied = 0, total = 0;
      for (const x of xs) { const row = Array(v.cols).fill(x); if (flat) copied += row.length * 8; else { bytes += 16 + row.length * 8; copied += 8; } total += row[0]; }
      return {
        total: answer(total),
        code: `rows.Select(x => new ${flat ? "Pair" : ""}{ ${seq(Math.min(v.cols, 3)).map((i) => `x.C${i + 1}`).join(", ")}${v.cols > 3 ? ", …" : ""} })\n${flat ? "// record struct Pair" : "// class"}`,
        cells: cells(xs.map((_, i) => (flat ? ["", "off"] : [i + 1, v.out ? "use" : "waste"]))),
        bars: [bar("新しい置き場所", bytes, "バイト", "割り当て"), bar("段の間で写す大きさ", copied, "バイト", "メモリ待ち")],
        say: flat ? "行ごとの置き場所は作りません。" : "マス1つが、行ごとに作る組です。"
      };
    },
    note: "大きさは、64ビットの .NET で8バイトの列だけを持つときの計算です。",
    verdict: judge("新しい置き場所", (v) => (v.out ? "外へ出る組は、型を変えられません。" : v.cols > 4 ? "列が多いぶん、写す大きさは増えます。" : ""))
  });

  add("キーをそろえる処理を省く", {
    knobs: [{ id: "kind", label: "結合のキー", options: ["整数の列", "保存した decimal の列", "計算した decimal", "定数の 1.00m"], value: 0 }, { id: "n", label: "行", min: 1, max: 40, value: 16, unit: "行" }],
    sides: ["いつもそろえる", "要る所だけそろえる"],
    why: "3 と 3.0 は等しいのに、中の形が違います。計算した decimal は、比べる前に形をそろえます。整数には別の形がなく、保存した列は書くときにそろえてあります。定数はコンパイル時にそろえて書けます。要らない分は、行のループから消えます。",
    draw: (v, after) => {
      const raw = seq(v.n).map((i) => (v.kind < 2 ? String(i % 4 + 1) : v.kind === 2 ? (i % 4 + 0.5 + 0.5).toFixed(1) : "1.00"));
      let fixed = 0;
      const trim = (t) => (fixed++, t.includes(".") ? t.replace(/\.?0+$/, "") : t), prices = new Set(["1", "3"]), ready = v.kind === 3 ? raw.map((t) => t.replace(/\.?0+$/, "")) : raw;
      const keys = after && v.kind !== 2 ? ready : raw.map(trim), hits = keys.filter((k) => prices.has(k)).length;
      const own = ["o.Id", "o.Amount", "o.Net + o.Tax", "1.00m"][v.kind], short = after && v.kind !== 2 ? (v.kind === 3 ? "1m // コンパイル時にそろえた" : own) : `Normalize(${own})`;
      return {
        total: `一致 ${hits}件`,
        code: `key = ${short};`,
        boxes: [{ title: "元のキー", chips: raw.slice(0, 6), on: true }, { title: "比べるキー", chips: keys.slice(0, 6).map((k) => [k, "use"]), on: true }],
        bars: [bar("そろえた回数", fixed), bar("相手を探した回数", raw.length, "回", "メモリ待ち")]
      };
    },
    verdict: judge("そろえた回数", (v) => (v.kind === 2 ? "省くと 3.0 と 3 が合わず、答えが変わるので残します。" : ""))
  });

  // ---- 割り当て ----

  /** 満杯のたびに伸ばす配列。伸ばした大きさと、写した数を返す。 */
  const grow = (n, next) => { const sizes = []; let size = 0, copied = 0; for (let i = 0; i < n; i++) if (i === size) { copied += i; size = next(size); sizes.push(size); } return { sizes, copied, size }; };
  const twice = (s) => Math.max(4, s * 2);

  add("件数の伝播(09)", {
    knobs: [{ id: "n", label: "行", min: 1, max: 64, value: 22, unit: "行" }, { id: "stage", label: "途中の段", options: ["Select（件数を保つ）", "Where（件数が変わる）"] }],
    sides: ["件数を知らずに集める", "先に件数を聞く"],
    why: "Select は、行の数を変えません。元の件数がそのまま結果の件数なので、ちょうどの配列を1回で作れます。伸ばすときの写しと、余った配列が消えます。詰まりは、値を1回書くことへ移ります。",
    intro: ["問い合わせの結果を配列に集めます。結果が何件になるかを知らないと、配列が一杯になるたびに、大きい配列へ写し直します。"],
    marks: [["free", "空いている所"], ["used", "入れた値"], ["new", "写した値"], ["moving", "写し終えたら捨てる、前の配列"]],
    draw: (v, after) => {
      const xs = nums(v.n), ys = v.stage ? xs.filter((x) => x % 2 === 0) : xs.map((x) => x * 2), known = after && !v.stage;
      const g = known ? { sizes: [ys.length], copied: 0, size: ys.length } : grow(ys.length, twice), trim = g.size > ys.length && ys.length > 0;
      const sizes = trim ? [...g.sizes, ys.length] : g.sizes, most = Math.max(1, grow(ys.length, twice).size);
      return {
        total: answer(ys),
        code: known ? "var result = new int[rows.Length];\nfor (…) result[i] = rows[i] * 2;" : `rows.${v.stage ? "Where(x => x % 2 == 0)" : "Select(x => x * 2)"}.ToArray()\n// 満杯なら2倍、最後にちょうどへ写す`,
        places: growth(sizes.length ? sizes : [0], ys.length, most, trim),
        bars: [bar("作った配列の合計", sum(sizes), "個ぶん", "割り当て"), bar("写し直した値", g.copied + (trim ? ys.length : 0), "個", "メモリ待ち")]
      };
    },
    verdict: judge("作った配列の合計", (v) => (v.stage ? "Where の後は、読み終わるまで件数が分かりません。" : ""))
  });

  add("まとめて計算する命令(SIMD)", {
    knobs: [{ id: "n", label: "連番の長さ", min: 1, max: 64, value: 27, unit: "個" }, { id: "wide", label: "一度に扱う数", options: ["4個（128ビット）", "8個（256ビット）", "16個（512ビット）"], value: 1 }],
    steps: (v) => v.n,
    sides: ["1個ずつ書く", "まとめて書く"],
    why: "int を並べた1本の広い値を作り、1つの命令で全部に同じ数を足して書きます。命令の数が、一度に扱う個数ぶんの1に近づきます。端数は1個ずつです。長い配列では、詰まりがメモリへ書く速さへ移ります。",
    draw: (v, after) => {
      const w = [4, 8, 16][v.wide], out = [], groups = [];
      if (after && v.n >= w) for (; out.length + w <= v.n;) { groups.push(w); out.push(...seq(w, out.length + 5)); }
      while (out.length < v.n) { groups.push(1); out.push(out.length + 5); }
      const done = sum(groups.slice(0, v.step + 1)), last = done - (groups[v.step] ?? 0);
      return {
        total: answer(out),
        code: after ? `data = <5, 6, 7, …>;          // ${w}個を1本に\ndo { data.Store(to); data += ${w}; } while (…);\nwhile (…) *to++ = start++;    // 端数` : "for (var i = 0; i < n; i++)\n    to[i] = 5 + i;",
        cells: cells(out.map((x, i) => [x, i < last ? "use" : i < done ? "now" : "off"])),
        bars: [bar("書く命令", groups.length)],
        say: `${v.step + 1}回目の命令までに ${done}個。`
      };
    },
    verdict: judge("書く命令", (v) => (v.n < [4, 8, 16][v.wide] ? "一度に扱う数より短いと、1個ずつになります。" : ""))
  });

  add("件数が不明なときの倍々の配列(12)", {
    knobs: [{ id: "n", label: "集まる行", min: 1, max: 10000, value: 60, unit: "行", log: true }],
    sides: ["4個ずつ伸ばす", "2倍ずつ伸ばす"],
    why: "伸ばすたびに、いままでの値を新しい配列へ写します。4個ずつでは写す回数が行に比例して増え、写す量はその2乗で増えます。2倍ずつなら、写す量の合計は行の2倍までです。詰まりは写しから、余る空きの大きさへ移ります。",
    intro: ["何件集まるか分からないときは、配列が一杯になるたびに大きい配列を作り、いままでの値を写します。1回にどれだけ大きくするかを比べます。"],
    marks: [["free", "空いている所"], ["used", "入れた値"], ["new", "写した値"], ["moving", "写し終えたら捨てる、前の配列"]],
    draw: (v, after) => {
      const by = [(s) => s + 4, twice], g = grow(v.n, by[after ? 1 : 0]), most = Math.max(...by.map((f) => grow(v.n, f).size));
      return {
        total: `${v.n}行を保持`,
        code: after ? "newLength = Math.Max(4, length * 2);" : "newLength = length + 4;",
        places: growth(g.sizes, v.n, most),
        bars: [bar("写し直した値", g.copied, "個", "メモリ待ち"), bar("配列を作った回数", g.sizes.length, "回", "割り当て"), bar("余った空き", g.size - v.n, "個", "その他")]
      };
    },
    curve: { knob: "n", x: "行", y: "写し直した値", from: 1, to: 10000, log: true, series: [{ name: "4個ずつ", f: (x) => grow(Math.round(x), (s) => s + 4).copied }, { name: "2倍ずつ", f: (x) => grow(Math.round(x), twice).copied }] },
    verdict: (v, a, b) => `写し直した値は ${a.bars[0].text} → ${b.bars[0].text}。${v.n <= 8 ? "8行までは同じ動きです。" : ""}余った空きは ${a.bars[2].text} → ${b.bars[2].text}。`
  });

  add("配列の使い回し(14)", {
    knobs: [{ id: "q", label: "作業配列を使う処理", min: 1, max: 12, value: 8, unit: "回" }, { id: "same", label: "同時に動く数", min: 1, max: 12, value: 2, unit: "個" }],
    sides: ["毎回作る", "返して次が借りる"],
    why: "使い終えた配列を返しておけば、次の処理が同じ大きさの配列を借りられます。新しい割り当てと、後片付けの仕事が減ります。同時に使う数だけは、必ず別の配列が要ります。詰まりは、借りる手間と中身の消し直しへ移ります。",
    intro: ["問い合わせの途中では、作業用の配列を何本も使います。使い終えた配列を捨てるか、返して次の処理に貸すかを比べます。1マスが1本の配列、数字は使っている処理です。"],
    marks: [["used", "使っている配列"], ["new", "新しく作った配列"], ["other", "返されて、次を待つ配列"], ["moving", "使い終えて捨てた配列"]],
    draw: (v, after) => {
      const free = [], used = [], run = film(), cells = pile(12), words = Array(12).fill("");
      let rents = 0;
      const shot = (say, cost, stop) => { const a = cells.slice(), b = words.slice(); run.step(cost, () => ({ groups: [a], texts: [b], say }), stop); };
      for (let at = 0; at < v.q; at += v.same) {
        const before = used.length, work = seq(Math.min(v.same, v.q - at), at);
        const now = work.map((q) => { let id = after ? free.pop() : undefined; if (after) rents++; const fresh = id === undefined; if (fresh) id = used.push([]) - 1; used[id].push(q + 1); cells[id] = fresh ? 2 : 1; words[id] = q + 1; return id; });
        shot(`処理${work.map((q) => q + 1).join("、")}が始まりました。新しく作った配列は ${used.length - before} 本です。`, 2, used.length - before);
        for (const id of now) { cells[id] = after ? 4 : 3; words[id] = ""; }
        if (after) free.push(...now.reverse());
        shot(after ? "使い終えて、配列を返しました。" : "使い終えて、配列を捨てました。", 1);
      }
      return {
        total: `${v.q}回の処理`,
        code: after ? "var work = ArrayPool<int>.Shared.Rent(1024);\n…\nArrayPool<int>.Shared.Return(work);" : "var work = new int[1024];\n…",
        places: { ...run.places(["配列"], [12], 12, "新しく作った所（高さは本数）"), big: true },
        bars: [bar("新しく作った配列", used.length, "本", "割り当て"), bar("借りた回数", rents, "回", "その他")]
      };
    },
    verdict: (v, a, b) => `新しく作った配列は ${a.bars[0].text} → ${b.bars[0].text}。${v.same >= v.q ? "全部が同時に動くと、使い回す相手がなく、差がありません。" : ""}`
  });

  // ---- 重複除去と集合 ----

  add("連続する重複除去・並べ替えをまとめる", {
    knobs: [{ id: "k", label: "重ねる数", min: 1, max: 4, value: 2, unit: "段" }, { id: "form", label: "重ねる段", options: ["同じ Distinct", "比べ方が違う Distinct（残す）", "OrderBy(x => x)"] }],
    why: "同じ比べ方で2回重複を除いても、2回目に消える物はありません。だから1段にします。そのままの値で並べるときは、値のほかにキーの配列を作りません。詰まりは、残る1回の重複除去や並べ替えへ移ります。",
    draw: (v, after) => {
      const xs = nums(24, 16).map((x, i) => (i % 2 ? "abcdefgh" : "ABCDEFGH")[x % 8]), n = v.form === 2 ? 1 : v.k;
      let puts = 0, keys = 0, sets = [];
      const distinct = (ys, by) => { const seen = new Set(), out = []; for (const y of ys) { puts++; if (!seen.has(by(y))) { seen.add(by(y)); out.push(y); } } sets.push(out); return out; };
      let result = xs, compares = 0;
      if (v.form === 2) { const pairs = after ? xs : xs.map((x) => (keys++, x)); const s = sorted(pairs); result = s.rows; compares = s.compares; }
      else for (let i = 0; i < (after && v.form === 0 ? 1 : n); i++) result = distinct(result, v.form === 1 && i % 2 ? (x) => x.toLowerCase() : (x) => x);
      const stage = (i) => (v.form === 1 && i % 2 ? ".Distinct(大文字と小文字を区別しない)" : ".Distinct()");
      return {
        total: answer(result),
        code: v.form === 2 ? (after ? "rows.Order()" : "rows.OrderBy(x => x)") : `rows\n${seq(after && !v.form ? 1 : n).map((i) => `    ${stage(i)}`).join("\n")}`,
        boxes: v.form === 2 ? [{ title: "値", chips: xs.slice(0, 12), on: true }, ...(after ? [] : [{ title: "キーの配列", chips: xs.slice(0, 12).map((x) => [x, "waste"]), on: true }])] : sets.map((s, i) => ({ title: `${i + 1}段目の集合`, chips: s.map((x) => [x, i === 0 || v.form === 1 ? "use" : "waste"]), on: true })),
        rows: [["行", 24], ...(v.form === 2 ? [...(after ? [] : [["キーの配列", "作る", keys, 24]]), ["並べ替え", "比べる", compares, 24]] : sets.map((s, i) => [`重複除去${i + 1}`, "入れる", i ? sets[i - 1].length : 24, s.length, { drop: true }])), ["結果", result.length]], bars: v.form === 2 ? [bar("作ったキー", keys, "個", "割り当て"), bar("比べた回数", compares)] : [bar("集合に入れようとした回数", puts, "回", "メモリ待ち"), bar("作った集合", sets.length, "個", "割り当て")]
      };
    },
    verdict: (v, a, b) => `${a.total === b.total ? "答えは同じです。" : "答えが違います。"}${a.bars[0].label}は ${a.bars[0].text} → ${b.bars[0].text}。${a.bars[0].value === b.bars[0].value ? "この条件では差がありません。" : ""}`
  });

  add("集合演算の片側を先に読む・並列の Union", {
    knobs: [{ id: "op", label: "演算", options: ["Except", "Intersect", "並列の Union（順番を問わない）"] }, { id: "m", label: "右側の行", min: 1, max: 24, value: 12, unit: "行" }],
    sides: ["片方ずつ全部と比べる・1人で入れる", "表を作って流す・4人で分ける"],
    why: "右側を先に読んで表にすると、左の1行は1回引くだけで相手の有無が分かります。掛け算の手間が足し算になります。並列の Union は、値で4つに分けます。同じ値は必ず同じ組へ行くので、組ごとに重複を除けます。詰まりは、いちばん行の多い組へ移ります。",
    draw: (v, after) => {
      const left = nums(16, 30), right = nums(v.m, 30, 11);
      if (v.op === 2) {
        const parts = Array.from({ length: after ? 4 : 1 }, () => ({ rows: 0, seen: new Set() }));
        for (const x of [...left, ...right]) { const p = parts[after ? x * 7 % 4 : 0]; p.rows++; p.seen.add(x); }
        const all = parts.flatMap((p) => [...p.seen]);
        return {
          total: `答え ${all.length}件・合計 ${sum(all)}`,
          code: after ? "left.Union(right)\n    .WithOrder(QueryOrder.Any).Parallel(4)\n    .ToArray()" : "left.Union(right).ToArray()",
          boxes: parts.map((p, i) => ({ title: `${i + 1}人目の集合`, chips: [...p.seen].map((x) => [x, "use"]), on: true })),
          rows: [["左と右", 16 + v.m], ...parts.map((p, i) => [`${i + 1}人目`, "入れる", p.rows, p.seen.size, { from: [["左と右", p.rows]], drop: true }]), ["結果", all.length, { from: parts.map((p, i) => `${i + 1}人目`) }]], bars: [bar("いちばん多い人の行", Math.max(...parts.map((p) => p.rows)), "行", "メモリ待ち"), bar("全員の行", sum(parts.map((p) => p.rows)), "行")]
        };
      }
      let work = 0, puts = 0;
      const table = new Set(), out = [], want = v.op === 1;
      if (after) for (const x of right) { puts++; table.add(x); }
      for (const x of left) {
        const found = after ? (work++, table.has(x)) : right.some((y) => (work++, x === y));
        if (found === want && !out.includes(x)) out.push(x);
      }
      return {
        total: answer(out),
        code: after ? `var set = new HashSetSlim<int>();\nforeach (var y in right) set.Add(y);\nforeach (var x in left)\n    if (set.${want ? "Remove" : "Add"}(x)) …` : `foreach (var x in left)\n    if (${want ? "" : "!"}right.Any(y => y == x)) …`,
        boxes: [{ title: after ? "右側の表" : "右側（毎回はじめから）", chips: (after ? [...table] : right).map((x) => [x, after ? "use" : "waste"]), on: true }, { title: "左から流す", chips: left.map((x) => [x, out.includes(x) ? "now" : "off"]) }],
        rows: after ? [["左", 16], ["右", v.m, { source: true }], ["右の表", "入れる", puts, table.size, { drop: true }], ["左を流す", "引く", work, out.length, { from: ["左", "右の表"], drop: 16 - out.length }], ["結果", out.length]] : [["左", 16], ["右", v.m, { source: true }], ["総当たり", "比べる", work, out.length, { from: ["左", "右"], drop: 16 - out.length }], ["結果", out.length]], bars: [bar("相手を調べた回数", work, "回", "メモリ待ち"), bar("表へ入れた回数", puts, "回", "割り当て")]
      };
    },
    note: "並列にするのは、順番を問わないと書き、Parallel を付け、int か long を ToArray で受け取るときだけです。",
    verdict: (v, a, b) => `${a.total === b.total ? "答えは同じです。" : "答えが違います。"}${a.bars[0].label}は ${a.bars[0].text} → ${b.bars[0].text}。${v.op < 2 && v.m < 3 ? "右側がとても短いと、表を作る手間が勝ちます。" : ""}${v.op === 2 ? "全員の行は減りません。" : ""}`
  });

  // ---- 式の書き換え ----

  add("Where を終端へ入れる", {
    knobs: [{ id: "end", label: "終端", options: ["Count()", "First()", "Last()（残す）"] }, { id: "n", label: "行", min: 4, max: 48, value: 24, unit: "行" }],
    why: "Where は、条件に合った行を終端へ手渡すだけの段です。条件を終端の中へ入れると、手渡しが消えます。条件を調べる回数は変わりません。詰まりは、条件の計算へ移ります。",
    draw: (v, after) => {
      const xs = nums(v.n, 60), p = (x) => x % 3 === 0, hits = [], name = ["Count", "First", "Last"][v.end], inside = after && v.end < 2;
      if (!xs.some(p)) xs[2] = 3;
      let checks = 0, hands = 0, last = v.n;
      for (let i = 0; i < xs.length; i++) { checks++; if (p(xs[i])) { hits.push(xs[i]); if (!inside) hands++; if (v.end === 1) { last = i + 1; break; } } }
      if (!inside && v.end !== 1) hands++;
      return {
        total: answer(v.end === 0 ? hits.length : hits.at(-1)),
        code: inside ? `rows.${name}(x => x % 3 == 0)` : `rows.Where(x => x % 3 == 0)\n    .${name}()`,
        cells: cells(xs.map((x, i) => [x, i >= last ? "off" : p(x) ? (inside ? "use" : "now") : ""])),
        rows: [["行", v.n], inside ? [`${name}(条件)`, "調べる", checks, 0, { from: [["行", checks]] }] : ["Where", "調べる", checks, hits.length, { from: [["行", checks]], drop: true }], ...(inside ? [] : [[name, "受け取る", hits.length]])], bars: [bar("Where から終端への手渡し", hands), bar("条件を調べた回数", checks)]
      };
    },
    verdict: judge("Where から終端への手渡し", (v) => (v.end === 2 ? "Last は、見つからないときの例外と読む向きが変わるので、入れません。" : ""))
  });

  add("並べて先頭 → 最小・最大", {
    knobs: [{ id: "n", label: "行", min: 2, max: 32, value: 16, unit: "行" }, { id: "end", label: "終端", options: ["First()", "Last()（残す）"] }],
    steps: (v) => v.n,
    sides: ["並べて端を取る", "1回なめて最小を覚える"],
    why: "欲しいのは1行だけです。全部を順に並べなくても、いちばん小さい行を覚えながら1回読めば済みます。手間は行×段数から、行の数だけになります。並べるための作業場所も消えます。詰まりは、全行を1回読むことへ移ります。",
    draw: (v, after) => {
      const rows = nums(v.n, 40).map((x, i) => ({ x, i })), scan = after && !v.end;
      if (scan) {
        let best = 0, compares = 0, seen = 0;
        rows.forEach((r, i) => { if (i) { compares++; if (r.x < rows[best].x) best = i; } if (i === v.step) seen = best; });
        return { total: `答え ${rows[best].x}（${best + 1}行目）`, code: "rows.MinBy(r => r.Price)", cells: cells(rows.map((r, i) => [r.x, i === seen ? "use" : i === v.step ? "now" : i < v.step ? "" : "off"])), rows: [["行", v.n], ["最小を覚える", "比べる", compares, 1, { drop: true }], ["答え", 1]], bars: [bar("比べた回数", compares), bar("覚えておく行", 1, "行", "割り当て")], say: `${v.step + 1}行目まで見て、最小は ${rows[seen].x}。` };
      }
      const s = sorted(rows, (r) => r.x), hit = v.end ? s.rows.at(-1) : s.rows[0];
      return { total: `答え ${hit.x}（${hit.i + 1}行目）`, code: `rows.OrderBy(r => r.Price)\n    .${v.end ? "Last" : "First"}()`, cells: cells(s.rows.map((r) => [r.x, r === hit ? "use" : "waste"])), rows: [["行", v.n], ["並べ替え", "比べる", s.compares, v.n], [v.end ? "Last" : "First", "取る", 1, 1, { drop: true }], ["答え", 1]], bars: [bar("比べた回数", s.compares), bar("覚えておく行", v.n, "行", "割り当て")], say: "並べた後、1行だけ使います。" };
    },
    note: SORT,
    verdict: judge("比べた回数", (v) => (v.end ? "Last は、同じ値のうち最後の行を返します。最大を探す形とは選ぶ行が違うので、変えません。" : ""))
  });

  add("Count()>0 → Any()", {
    knobs: [{ id: "at", label: "初めて合う行", min: 1, max: 33, value: 5, unit: "行目（33はなし）" }, { id: "form", label: "条件", options: ["x == 7", "100 / x == 7（残す）"] }],
    why: "1件でもあるかを知るには、最初の1件で十分です。残りの行は読まなくて済みます。合う行が後ろにあるほど差は縮み、合う行がなければ同じです。",
    draw: (v, after) => {
      const hit = v.form ? 14 : 7, xs = seq(32).map((i) => (i + 1 < v.at ? 30 + i : i + 1 === v.at ? hit : i % 4 ? 40 + i : hit)), stop = after && !v.form, p = (x) => (v.form ? Math.floor(100 / x) === 7 : x === 7);
      let checks = 0, count = 0;
      for (const x of xs) { checks++; if (p(x)) { count++; if (stop) break; } }
      const text = v.form ? "100 / x == 7" : "x == 7";
      return { total: answer(count > 0 ? "ある" : "ない"), code: stop ? `rows.Any(x => ${text})` : `rows.Count(x => ${text}) > 0`, cells: cells(xs.map((x, i) => [x, i >= checks ? "off" : p(x) ? "use" : count && i >= v.at ? "waste" : ""])), rows: [["行", 32], ["条件", "調べる", checks, count, { from: [["行", checks]], drop: true }], stop ? ["Any", "見つける", count] : ["Count", "数える", count]], bars: [bar("条件を調べた行", checks, "行")] };
    },
    verdict: judge("条件を調べた行", (v) => (v.form ? "割り算は0で例外になります。途中で止めると例外が消えるかもしれないので、変えません。" : v.at === 33 ? "合う行がないときは、最後まで読みます。" : ""))
  });

  add("何もしない段を消す", {
    knobs: [{ id: "k", label: "Select(x => x) の数", min: 1, max: 5, value: 2, unit: "段" }, { id: "last", label: "後ろの段", options: ["Sum() がある", "ない（最後の段は残す）"] }],
    why: "そのままの値を返す段は、値を次へ渡すだけです。消しても値も順番も変わりません。残るのは、行を読むことと、本当に要る計算だけです。",
    draw: (v, after) => {
      const xs = nums(12, 30), left = after ? (v.last ? 1 : 0) : v.k;
      let calls = 0, ys = xs;
      for (let i = 0; i < left; i++) ys = ys.map((x) => (calls++, x));
      return {
        total: answer(v.last ? ys : sum(ys)),
        code: `rows${after ? "" : ".AsEnumerable()"}${"\n    .Select(x => x)".repeat(left)}${v.last ? "" : "\n    .Sum()"}`,
        boxes: [{ title: "源", chips: [[xs[0], "now"]], on: true }, ...seq(left).map((i) => ({ title: `Select ${i + 1}`, chips: [[xs[0], "waste"]], on: true })), { title: v.last ? "受け取る側" : "Sum", chips: [[xs[0], "use"]], on: true }],
        bars: [bar("値を渡すだけの呼び出し", calls)]
      };
    },
    verdict: judge("値を渡すだけの呼び出し", (v) => (v.last ? "最後の段まで消すと、差し替える LINQ の呼び出しがなくなるので、1つ残します。" : ""))
  });

  add("連続する Where の順番を替える", {
    knobs: [{ id: "eq", label: "City == 3 を通る割合", min: 0, max: 100, value: 10, unit: "%" }],
    sides: ["書いた順", "== の条件を先に"],
    why: "先の条件が多く落とすほど、後の条件を調べる行が減ります。生成器は実際の割合を知りません。式の形だけを見て、== の条件、大小の条件、そのほかの順に並べ、同じなら短い式を先にします。見込みが外れると、かえって増えます。",
    draw: (v, after) => {
      const rows = nums(40, 100).map((x, i) => ({ x, city: i * 17 % 40 / 40 * 100 < v.eq ? 3 : 5 }));
      const price = { p: (r) => r.x * 3 - 20 > 130, cost: 11, text: "x.Price * 3 - x.Fee > 130" }, city = { p: (r) => r.city === 3, cost: 5, text: "x.City == 3" }, order = after ? [city, price] : [price, city];
      let work = 0, checks = 0;
      const depth = rows.map((r) => { let d = 0; for (const c of order) { d++; checks++; work += c.cost; if (!c.p(r)) return [d, "off"]; } return [d, "use"]; });
      return {
        total: `答え ${depth.filter((d) => d[1] === "use").length}件`,
        code: `rows\n${order.map((c) => `    .Where(x => ${c.text})`).join("\n")}`,
        cells: cells(depth.map(([d, c]) => [d, c === "use" ? c : d > 1 ? "waste" : c]), 20),
        rows: ((first, last) => [["行", 40], [after ? "== の条件" : "金額の条件", "調べる", 40, first, { drop: true }], [after ? "金額の条件" : "== の条件", "調べる", first, last, { drop: true }], ["結果", last]])(depth.filter((d) => d[0] === 2).length, depth.filter((d) => d[1] === "use").length), bars: [bar("条件を調べた回数", checks), bar("式の重さの合計", work, "部品")],
        say: "マスの数字は、その行で調べた条件の数です。"
      };
    },
    note: "式の重さは、コードと同じく、式を作る部品の数で数えました。",
    verdict: judge("式の重さの合計", (v, a, b) => (b.bars[1].value >= a.bars[1].value ? "ほとんどの行が == を通ると、先に置いても落とせません。" : ""))
  });

  add("要らない並べ替えと Reverse を消す", {
    knobs: [{ id: "end", label: "終端", options: ["Count()", "Max()", "int の Sum()（残す）"], value: 1 }, { id: "n", label: "行", min: 2, max: 48, value: 24, unit: "行" }],
    why: "件数や最大は、どの順で読んでも同じです。だから前の並べ替えは要りません。int の合計は、途中で桁があふれると例外になります。並べ方で途中の合計が変わるので、消しません。詰まりは並べ替えから、1回の読み取りへ移ります。",
    draw: (v, after) => {
      const xs = nums(v.n, 60), name = ["Count", "Max", "Sum"][v.end], drop = after && v.end < 2, s = drop ? { rows: xs, compares: 0 } : sorted(xs);
      return {
        total: answer(v.end === 0 ? s.rows.length : v.end === 1 ? Math.max(...s.rows) : sum(s.rows)),
        code: drop ? `rows.${name}()` : `rows.OrderBy(x => x)\n    .${name}()`,
        cells: cells(s.rows.map((x) => [x, drop ? "" : v.end === 2 ? "use" : "waste"])),
        rows: [["行", v.n], ...(drop ? [] : [["並べ替え", "比べる", s.compares, v.n]]), [name, "読む", v.n]], bars: [bar("並べるために比べた回数", s.compares), bar("終端が受け取る行", s.rows.length, "行")],
        say: drop ? "元の並びのまま読みます。" : "小さい順に並べてから読みます。"
      };
    },
    note: SORT,
    verdict: judge("並べるために比べた回数")
  });

  add("OrderBy.Take(n).Count", {
    knobs: [{ id: "take", label: "Take の数", min: 0, max: 32, value: 8, unit: "行" }, { id: "up", label: "前の段", options: ["なし", "Select(f)（残す）"] }],
    why: "Take が選ぶのが上位でも先頭でも、件数は同じです。だから並べずに数えます。並べないと、Take の数で読むのを止められます。前に関数を呼ぶ段があると、止めた分だけ関数の回数が変わるので、残します。",
    draw: (v, after) => {
      const drop = after && !v.up, xs = nums(24, 60);
      let calls = 0;
      const ys = v.up ? xs.map((x) => (calls++, x * 7 % 50)) : xs, s = drop ? { rows: ys, compares: 0 } : sorted(ys), got = s.rows.slice(0, v.take);
      return {
        total: answer(got.length),
        code: `rows${v.up ? ".Select(f)" : ""}${drop ? "" : ".OrderBy(x => x)"}\n    .Take(${v.take}).Count()`,
        cells: cells(s.rows.map((x, i) => [x, i < v.take ? "use" : drop ? "off" : "waste"]), 12),
        rows: [["行", 24], ...(drop ? [] : [...(v.up ? [["Select(f)", "計算する", calls, 24]] : []), ["並べ替え", "比べる", s.compares, 24]]), ["Take", "取る", got.length, got.length, drop ? { from: [["行", got.length]] } : { drop: true }], ["Count", "数える", got.length]], bars: [bar("並べるために比べた回数", s.compares), bar("読んだ行", drop ? got.length : ys.length, "行"), bar("f を呼んだ回数", calls)],
        say: drop ? "選ばれる行は違っても、件数は同じです。" : "並べるには、全行が要ります。"
      };
    },
    note: SORT,
    verdict: judge("並べるために比べた回数")
  });

  add("Take・Skip・TakeLast・SkipLast の合成と入れ替え", {
    knobs: [{ id: "op", label: "2つの段", options: ["Take → Take", "Skip → Skip", "Take → Skip", "TakeLast → SkipLast"] }, { id: "a", label: "1つ目", min: 0, max: 16, value: 10, unit: "行" }, { id: "b", label: "2つ目", min: 0, max: 16, value: 4, unit: "行" }],
    why: "同じ段が続けば、数を足すか小さいほうを取って1段にできます。向きの違う段は、先に飛ばす形へ替えます。段の間の手渡しか、末尾を待つためにためる行が減ります。詰まりは、残す行を読むことへ移ります。",
    draw: (v, after) => {
      const { a, b } = v, two = [[["Take", a], ["Take", b]], [["Skip", a], ["Skip", b]], [["Take", a], ["Skip", b]], [["TakeLast", a], ["SkipLast", b]]][v.op];
      const one = [[["Take", Math.min(a, b)]], [["Skip", a + b]], a <= b ? [["Take", 0]] : [["Skip", b], ["Take", a - b]], a <= b ? [["TakeLast", 0]] : [["SkipLast", b], ["TakeLast", a - b]]][v.op], plan = after ? one : two;
      const stages = [];
      let taken = 0, held = 0;
      // 後ろから「次をください」と頼まれた分だけ動かす。
      let pull = function* () { yield* seq(16); };
      for (const [name, k] of plan) {
        const before = pull, stage = { name: `${name}(${k})`, rows: 0 };
        stages.push(stage);
        pull = function* () {
          if (name === "Take") { let i = 0; if (k > 0) for (const x of before()) { taken++; stage.rows++; yield x; if (++i === k) return; } }
          else if (name === "Skip") { let i = 0; for (const x of before()) { taken++; stage.rows++; if (i++ >= k) yield x; } }
          else {
            const keep = []; let top = 0;
            if (name === "TakeLast" && k === 0) return;
            for (const x of before()) { taken++; stage.rows++; keep.push(x); if (keep.length > k) { const y = keep.shift(); if (name === "SkipLast") yield y; } top = Math.max(top, keep.length); }
            held += top;
            if (name === "TakeLast") yield* keep;
          }
        };
      }
      const got = [...pull()];
      return {
        total: answer(got),
        code: `rows${plan.map(([n, k]) => `.${n}(${k})`).join("")}`,
        cells: cells(seq(16).map((x) => [x, got.includes(x) ? "use" : "off"])),
        rows: [["行", 16], ...stages.map((s, i) => [s.name, "受け取る", s.rows, stages[i + 1]?.rows ?? got.length, { from: [[i ? stages[i - 1].name : "行", s.rows]], drop: true }]), ["結果", got.length]], bars: [bar("段が受け取った行の合計", taken, "行"), bar("末尾を待ってためた行", held, "行", "割り当て")]
      };
    },
    verdict: (v, a, b) => `${a.total === b.total ? "答えは同じです。" : "答えが違います。"}受け取った行は ${a.bars[0].text} → ${b.bars[0].text}、ためた行は ${a.bars[1].text} → ${b.bars[1].text}。${v.op === 3 && b.bars[0].value > a.bars[0].value ? "末尾の入れ替えは、ためる行を減らす代わりに、手渡しが増えます。" : ""}`
  });

  add("Reverse の整理", {
    knobs: [{ id: "form", label: "形", options: ["Reverse を2回", "Reverse().First()", "Reverse() だけ（残す）"] }, { id: "n", label: "行", min: 1, max: 32, value: 16, unit: "行" }],
    why: "逆順にするには、最後の行が来るまで全部をためます。2回返せば元どおりなので、両方消せます。逆順の先頭は、元の末尾です。ためる場所も写しも要りません。",
    draw: (v, after) => {
      const xs = nums(v.n, 60), drop = after && v.form < 2;
      let copied = 0, bufs = [];
      const back = (ys) => { const b = ys.map((y) => (copied++, y)).reverse(); bufs.push(b); return b; };
      const result = drop ? (v.form ? xs.at(-1) : xs) : v.form === 0 ? back(back(xs)) : v.form === 1 ? back(xs)[0] : back(xs);
      return {
        total: answer(result),
        code: drop ? (v.form ? "rows.Last()" : "rows") : `rows.Reverse()${["\n    .Reverse()", "\n    .First()", ""][v.form]}`,
        boxes: [{ title: "元の並び", chips: xs.slice(-10).map((x, i, all) => [x, drop && v.form && i === all.length - 1 ? "use" : ""]), on: true }, ...bufs.map((b, i) => ({ title: `${i + 1}つ目の作業配列`, chips: b.slice(0, 10).map((x, j) => [x, v.form === 2 || v.form === 1 && j === 0 ? "use" : "waste"]), on: true }))],
        bars: [bar("作業配列へ写した行", copied, "行", "割り当て")]
      };
    },
    note: "箱の中は、10行までを見せています。配列なら末尾をすぐ読めます。流れてくる源の Last は最後まで読みますが、ためません。",
    verdict: judge("作業配列へ写した行")
  });

  add("Prepend・Append の端を直接返す", {
    knobs: [{ id: "form", label: "形", options: ["Append(9).First()", "Prepend(9).Last()"] }, { id: "known", label: "源が空でないと", options: ["分かる", "分からない（残す）"] }, { id: "n", label: "行", min: 0, max: 12, value: 5, unit: "行" }],
    why: "源に1行でもあれば、後ろに足した値は先頭になりません。前に足した値も末尾になりません。だから足す段を消せます。源が空だと足した値が答えになるので、空でないと分かるときだけです。減るのは段1つなので、効き目は小さめです。",
    draw: (v, after) => {
      const rows = nums(v.n, 8, 3), base = v.known ? rows : rows.length ? rows : [0], drop = after && !v.known, src = v.known ? "rows" : "rows.DefaultIfEmpty()";
      let passes = 0;
      const all = drop ? base : v.form ? [9, ...base] : [...base, 9], read = v.form ? all : all.slice(0, 1);
      for (const _ of read) if (!drop) passes++;
      return {
        total: answer(v.form ? all.at(-1) : all[0]),
        code: `${src}${drop ? "" : v.form ? ".Prepend(9)" : ".Append(9)"}\n    .${v.form ? "Last" : "First"}()`,
        cells: cells(all.map((x, i) => [x, i === (v.form ? all.length - 1 : 0) ? "use" : !drop && i === (v.form ? 0 : all.length - 1) ? "waste" : ""]), 13),
        bars: [bar("足す段を通る値", passes, "個"), bar("足す段の部品", drop ? 0 : 1, "個", "割り当て")],
        say: v.known && !v.n ? "源が空なので、足した 9 が答えです。消すと間違います。" : ""
      };
    },
    verdict: judge("足す段を通る値")
  });

  add("Select.Any、SelectMany.Select.Any", {
    knobs: [{ id: "form", label: "形", options: ["Select", "GroupBy の後の Select", "SelectMany の中の Select", "NoHoist の Select（残す）"], value: 1 }, { id: "n", label: "行", min: 1, max: 32, value: 16, unit: "行" }],
    why: "Any が知りたいのは、行があるかどうかだけです。Select の値は使いません。組ごとの集計や内側の計算が前にあると、使わない値のために全部を計算していました。その計算が丸ごと消えます。詰まりは、最初の1行を見つけることへ移ります。",
    draw: (v, after) => {
      const xs = nums(v.n, 20), drop = after && v.form < 3;
      let work = 0, any = false;
      const f = (x) => (work++, x * x);
      if (drop) any = xs.length > 0;
      else if (v.form === 1) { const sums = new Map(); for (const x of xs) sums.set(x % 4, (sums.get(x % 4) ?? 0) + f(x)); any = sums.size > 0; }
      else if (v.form === 2) any = xs.map(f).length > 0;
      else { f(xs[0]); any = true; }
      const inner = [["rows", ".Select(f)", ""], ["rows.GroupBy(x => x % 4)", "\n    .Select(g => g.Sum(f))", ""], ["rows.SelectMany(x => x.Lines", ".Select(f)", ")"], ["rows", ".Select(x => f(x).NoHoist)", ""]][v.form];
      return {
        total: answer(any ? "ある" : "ない"),
        code: `${inner[0]}${drop ? "" : inner[1]}${inner[2]}\n    .Any()`,
        cells: cells(xs.map((x, i) => [x, i < work ? (v.form === 3 ? "use" : "waste") : i === 0 ? "use" : "off"])),
        rows: [["行", v.n], ...(drop ? [] : [v.form === 1 ? ["組ごとの合計", "計算する", work, new Set(xs.map((x) => x % 4)).size] : ["Select(f)", "計算する", work, work, { from: [["行", work]] }]]), ["Any", "見る", 1, 0, { from: [[drop ? "行" : v.form === 1 ? "組ごとの合計" : "Select(f)", 1]] }]], bars: [bar("f を計算した回数", work)]
      };
    },
    verdict: judge("f を計算した回数", (v) => (v.form === 0 ? "ふつうの Select なら、減るのは最初の1回だけです。" : ""))
  });

  add("Concat.Any を分ける", {
    knobs: [{ id: "a", label: "前半の行", min: 0, max: 12, value: 4, unit: "行" }, { id: "b", label: "後半の行", min: 0, max: 12, value: 8, unit: "行" }],
    sides: ["つないでから調べる", "前半、だめなら後半"],
    why: "前半に1行でもあれば、答えは決まります。別々に調べると、2つをつなぐ段も、前半の Select も要りません。前半が空のときだけ後半を見ます。もともと1行で止まるので、減るのは段の手間です。",
    draw: (v, after) => {
      const first = nums(v.a, 30), second = nums(v.b, 30, 8), used = Math.min(1, v.a + v.b);
      let f = 0, joins = 0;
      if (!after) { const all = function* () { for (const x of first) { f++; joins++; yield x; } for (const y of second) { joins++; yield y; } }(); all.next(); }
      const paint = (xs, on) => xs.map((x, i) => [x, on && i === 0 ? "use" : "off"]);
      return {
        total: answer(used ? "ある" : "ない"),
        code: after ? "rows.Any()\n    || others.Any()" : "rows.Select(f)\n    .Concat(others)\n    .Any()",
        boxes: [{ title: "前半 rows", chips: paint(first, true), on: v.a > 0, empty: "空" }, { title: "後半 others", chips: paint(second, !v.a), on: !v.a, empty: "空" }],
        rows: ((a, b) => (after ? [["前半", v.a], ["後半", v.b, { source: true }], ["Any", "見る", used, 0, { from: [["前半", a], ["後半", b]] }]] : [["前半", v.a], ["Select(f)", "計算する", f, f, { from: [["前半", a]] }], ["後半", v.b, { source: true }], ["つなぐ", "通す", joins, joins, { from: ["Select(f)", ["後半", b]] }], ["Any", "見る", used]]))(Math.min(1, v.a), v.a ? 0 : Math.min(1, v.b)), bars: [bar("つなぐ段を通った行", joins, "行"), bar("f を計算した回数", f), bar("見た行", used, "行")],
        say: v.a ? "前半で決まりました。後半は見ません。" : "前半が空なので、後半を見ます。"
      };
    },
    verdict: judge("つなぐ段を通った行")
  });

  add("独立な入れ子の集計", {
    knobs: [{ id: "n", label: "外の行", min: 1, max: 16, value: 12, unit: "行" }, { id: "m", label: "内の行", min: 1, max: 16, value: 10, unit: "行" }, { id: "dep", label: "内側が外側を", options: ["使わない", "使う（残す）"] }],
    sides: ["外の行ごとに内を回す", "内を1回集計して掛ける"],
    why: "内側が外の行に関係なければ、内側の合計は毎回同じです。1回だけ求めて、外の件数を掛けます。手間は掛け算から足し算になります。詰まりは、外と内のそれぞれを1回読むことへ移ります。",
    draw: (v, after) => {
      const xs = seq(v.n, 1), ys = nums(v.m, 9), split = after && !v.dep, f = (x, y) => (v.dep ? x * y : y);
      let reads = 0, total = 0;
      if (split) { for (const _ of xs) reads++; total = xs.length * ys.reduce((a, y) => (reads++, a + y), 0); }
      else for (const x of xs) for (const y of ys) { reads++; total += f(x, y); }
      return {
        total: answer(total),
        code: split ? "checked((int)(rows.LongCount()\n    * others.Sum()))" : `rows.SelectMany(x => others)\n    .Sum()${v.dep ? "   // 値に x を掛ける" : ""}`,
        cells: split ? cells([...ys.map((y) => [y, "use"]), ...xs.map(() => ["外", "now"])], v.m) : cells(xs.flatMap((x, i) => ys.map((y) => [f(x, y), i && !v.dep ? "waste" : "use"])), v.m),
        rows: split ? [["外", v.n], ["件数", "数える", v.n, 1], ["内", v.m, { source: true }], ["内の合計", "足す", v.m, 1], ["掛ける", "計算する", 1, 0, { from: ["件数", "内の合計"] }]] : [["外", v.n], ["内", v.m, { source: true }], ["組を作る", "回す", reads, reads, { from: ["外", "内"] }], ["合計", "足す", reads]], bars: [bar("回した回数", reads)],
        say: split ? `内の合計 ${sum(ys)} × 外の ${v.n}行。` : v.dep ? "段ごとに値が違うので、まとめられません。" : "だいだい色の段は、1段目と同じ計算です。"
      };
    },
    curve: { knob: "n", x: "外の行", y: "回した回数", from: 1, to: 16, series: [{ name: "入れ子", f: (x, v) => Math.round(x) * v.m }, { name: "分けて集計", f: (x, v) => (v.dep ? Math.round(x) * v.m : Math.round(x) + v.m) }] },
    verdict: judge("回した回数", (v) => (!v.dep && (v.n === 1 || v.m === 1) ? "どちらかが1行だと、分ける得はありません。" : ""))
  });

  add("GroupBy のキーだけ使う", {
    knobs: [{ id: "n", label: "行", min: 1, max: 40, value: 20, unit: "行" }, { id: "k", label: "キーの種類", min: 1, max: 20, value: 5, unit: "種" }],
    sides: ["組を作ってキーを取る", "キーの重複だけ除く"],
    why: "組を作ると、使わない行まで組の中へしまいます。欲しいのがキーだけなら、見たことがあるかを覚えるだけで済みます。行をしまう場所と写しが消えます。詰まりは、キーを表で探すことへ移ります。",
    draw: (v, after) => {
      const rows = nums(v.n, 1000).map((x, i) => ({ id: i + 1, key: x % v.k })), groups = new Map();
      let probes = 0, stored = 0;
      for (const r of rows) { probes++; if (!groups.has(r.key)) groups.set(r.key, []); if (!after) { groups.get(r.key).push(r.id); stored++; } }
      const keys = [...groups.keys()];
      return {
        total: answer(keys),
        code: after ? "rows.Select(r => r.City)\n    .Distinct()" : "rows.GroupBy(r => r.City)\n    .Select(g => g.Key)",
        boxes: after ? [{ title: "見たキー", chips: keys.map((k) => [k, "use"]), on: true }] : [...groups].map(([k, ids]) => ({ title: `キー ${k}`, chips: ids.map((i) => [`行${i}`, "waste"]), on: true })),
        rows: [["行", v.n], ...(after ? [["重複除去", "表を引く", probes, keys.length, { drop: true }]] : [["組を作る", "表を引く", probes, keys.length], ["キーを取る", "取る", keys.length, keys.length]]), ["結果", keys.length]], bars: [bar("組にしまった行", stored, "行", "割り当て"), bar("表を引いた回数", probes, "回", "メモリ待ち")]
      };
    },
    verdict: judge("組にしまった行", () => "表を引く回数は変わりません。")
  });

  add("Select.Skip → Skip.Select", {
    knobs: [{ id: "skip", label: "飛ばす行", min: 0, max: 32, value: 20, unit: "行" }, { id: "form", label: "Select の式", options: ["x => f(x)", "(x, i) => f(x + i)（残す）"] }],
    why: "Select は1行を1行に変えるだけです。先に飛ばしても、残る行は同じです。飛ばす行の計算が消えます。式が例外を出す行を飛ばすときは、余計な例外も出なくなります。詰まりは、残した行の計算へ移ります。",
    draw: (v, after) => {
      const xs = nums(32, 40), first = after && !v.form, f = (x) => x * x % 97, done = Array(32).fill(false);
      let calls = 0;
      const out = [];
      xs.forEach((x, i) => { if (first && i < v.skip) return; calls++; done[i] = true; const y = f(x + (v.form ? i : 0)); if (i >= v.skip) out.push(y); });
      const sel = `.Select(${v.form ? "(x, i) => f(x + i)" : "f"})`;
      return {
        total: answer(out),
        code: first ? `rows.Skip(${v.skip})\n    ${sel}` : `rows${sel}\n    .Skip(${v.skip})`,
        cells: cells(xs.map((x, i) => [x, i >= v.skip ? "use" : done[i] ? "waste" : "off"])),
        rows: [["行", 32], ...(first ? [["Skip", "飛ばす", null, calls, { drop: true }], ["Select(f)", "計算する", calls, calls]] : [["Select(f)", "計算する", calls, 32], ["Skip", "飛ばす", null, out.length, { drop: true }]]), ["結果", out.length]], bars: [bar("f を計算した回数", calls)]
      };
    },
    verdict: judge("f を計算した回数", (v) => (v.form ? "先に飛ばすと番号 i がずれて、答えが変わります。" : ""))
  });

  add("OrderBy.Where → Where.OrderBy", {
    knobs: [{ id: "keep", label: "条件を通る割合", min: 0, max: 100, value: 30, unit: "%" }, { id: "next", label: "後ろの使い方", options: ["全件を使う", "First() だけ（残す）"] }],
    why: "並べ替えの手間は、行の数より速く増えます。先に減らせば、並べる行だけでなく1行あたりの手間も減ります。後ろが First なら、並べた後は見つかった所で条件を調べ終えます。先に全行を調べると、調べる回数が増えるので、動かしません。",
    draw: (v, after) => {
      const xs = nums(32, 100), p = (x) => x * 7 % 100 < v.keep, move = after && !v.next;
      let checks = 0, stop = 32;
      const test = (x) => (checks++, p(x)), s = sorted(move ? xs.filter(test) : xs);
      let result = s.rows;
      if (!move) { if (v.next) { stop = s.rows.findIndex(test); result = stop < 0 ? [] : [s.rows[stop]]; if (stop < 0) stop = 32; } else result = s.rows.filter(test); }
      const cond = `x => x * 7 % 100 < ${v.keep}`, end = v.next ? ".First()" : ".ToArray()";
      return {
        total: v.next ? answer(result[0] ?? "例外") : answer(result),
        code: move ? `rows.Where(${cond})\n    .OrderBy(x => x)${end}` : `rows.OrderBy(x => x)\n    .Where(${cond})${end}`,
        cells: cells(s.rows.map((x, i) => [x, i > stop ? "off" : p(x) ? "use" : "waste"])),
        rows: [["行", 32], ...(move ? [["条件", "調べる", checks, s.rows.length, { drop: true }], ["並べ替え", "比べる", s.compares, s.rows.length]] : [["並べ替え", "比べる", s.compares, 32], ["条件", "調べる", checks, result.length, { from: [["並べ替え", checks]], drop: true }]]), ["結果", result.length]], bars: [bar("並べた行", s.rows.length, "行"), bar("並べるために比べた回数", s.compares), bar("条件を調べた回数", checks)]
      };
    },
    note: SORT,
    verdict: judge("並べるために比べた回数")
  });

  // ---- 連続した整数だけ ----

  add("和の公式", {
    knobs: [{ id: "n", label: "整数の数", min: 1, max: 100, value: 20, unit: "個" }, { id: "form", label: "足す値", options: ["x", "x * 3 + 2", "x * x（対象外）"] }],
    sides: ["1つずつ足す", "式で求める"],
    why: "等しい間隔の数は、両端を足して個数を掛け、2で割れば合計になります。数がいくつでも手間は同じです。ループそのものが消えるので、詰まりは残りません。間隔が変わる x * x には、この書き換えは使いません。",
    draw: (v, after) => {
      const f = [(x) => x, (x) => x * 3 + 2, (x) => x * x][v.form], xs = seq(v.n, 1), quick = after && v.form < 2, text = ["", "x => x * 3 + 2", "x => x * x"][v.form];
      let loops = 0, total = 0;
      if (quick) total = (f(1) + f(v.n)) * v.n / 2; else for (const x of xs) { loops++; total += f(x); }
      return {
        total: answer(total),
        code: quick ? `(first + last) * count / 2\n// (${f(1)} + ${f(v.n)}) * ${v.n} / 2` : `Enumerable.Range(1, ${v.n})\n    .Sum(${text})`,
        cells: cells(xs.map((x, i) => [f(x), quick ? (i === 0 || i === v.n - 1 ? "use" : "off") : "now"]), 20),
        bars: [bar("足すために回した回数", loops)],
        say: quick ? "使う値は、両端の2つだけです。" : ""
      };
    },
    curve: { knob: "n", x: "整数の数", y: "回した回数", from: 1, to: 100, series: [{ name: "1つずつ", f: (x) => Math.round(x) }, { name: "式", f: (x, v) => (v.form < 2 ? 0 : Math.round(x)) }] },
    verdict: judge("足すために回した回数")
  });

  add("条件を区間に", {
    knobs: [{ id: "k", label: "境目 k", min: 0, max: 60, value: 18, unit: "" }, { id: "form", label: "条件", options: ["x < k", "x % 2 == 0", "x % 3 == 0（対象外）"] }],
    sides: ["全部を調べる", "境目だけ計算する"],
    why: "値が順に1ずつ増えると分かっているので、条件に合う所は境目の引き算だけで分かります。偶数と奇数の数も、個数を2で割れば出ます。条件を調べるループが消えます。",
    draw: (v, after) => {
      const n = 48, p = [(x) => x < v.k, (x) => x % 2 === 0, (x) => x % 3 === 0][v.form], quick = after && v.form < 2, text = [`x < ${v.k}`, "x % 2 == 0", "x % 3 == 0"][v.form];
      let checks = 0;
      const count = quick ? (v.form ? Math.floor(n / 2) : Math.max(0, Math.min(v.k, n))) : seq(n).filter((x) => (checks++, p(x))).length;
      return {
        total: answer(count),
        code: quick ? (v.form ? "count / 2   // 個数が奇数なら端を見る" : `Math.Clamp(${v.k} - 0, 0, ${n})`) : `Enumerable.Range(0, ${n})\n    .Count(x => ${text})`,
        cells: cells(seq(n).map((x) => [x, p(x) ? "use" : quick ? "off" : "waste"])),
        rows: quick ? [["0から47", n], ["境目の式", "計算する", 1, 0, { from: [["0から47", 0]] }]] : [["0から47", n], ["条件", "調べる", checks, count, { drop: true }], ["Count", "数える", count]], bars: [bar("条件を調べた回数", checks)]
      };
    },
    note: "図は Count の形です。同じ比べ方は、Any・All・Single などにもあります。",
    verdict: judge("条件を調べた回数", (v) => (v.form === 2 ? "Count で読み取る余りの条件は、偶数と奇数だけです。" : ""))
  });

  add("余りごとに並べる・重複を除く", {
    knobs: [{ id: "op", label: "演算", options: ["OrderBy(x % C)", "DistinctBy(x % C)"] }, { id: "c", label: "割る数 C", min: 1, max: 9, value: 4, unit: "" }, { id: "from", label: "始まり", min: -12, max: 12, value: 0, unit: "" }, { id: "n", label: "整数の数", min: 1, max: 48, value: 24, unit: "個" }],
    sides: ["比べて作る", "飛び飛びに直接出す"],
    why: "余りが同じ数は、C ごとに並んでいます。余りの小さい順に C 飛びで出せば、比べなくても並びます。重複を除くときは、最初の C 個でキーが出そろいます。負の数は余りも負になるので、負と正に分けて同じことをします。詰まりは、値を出すことだけになります。",
    draw: (v, after) => {
      const { c, n, from } = v, end = from + n, xs = seq(n, from), out = [];
      let work = 0, jumps = 0;
      if (after && v.op === 0) {
        for (let key = from < 0 ? 1 - c : 0; key <= (end - 1 > 0 ? c - 1 : 0); key++) {
          jumps++;
          const lo = key > 0 ? Math.max(from, 1) : from, hi = key < 0 ? Math.min(end, 0) : end, rest = key < 0 ? key + c : key;
          for (let x = lo + ((rest - lo) % c + c) % c; x < hi; x += c) out.push(x);
        }
      } else if (after) {
        const minusEnd = Math.min(end, 0, from + c), plus = Math.max(from, 0), plusEnd = Math.min(end, plus + c), zeroSeen = from + (-from % c + c) % c < minusEnd;
        jumps = 2;
        for (let x = from; x < minusEnd; x++) out.push(x);
        for (let x = plus; x < plusEnd; x++) if (!(zeroSeen && x % c === 0)) out.push(x);
      } else if (v.op === 0) { const s = sorted(xs, (x) => x % c); work = s.compares; out.push(...s.rows); }
      else { const seen = new Set(); for (const x of xs) { work++; if (!seen.has(x % c)) { seen.add(x % c); out.push(x); } } }
      return {
        total: answer(out),
        code: after ? (v.op ? "// 負の先頭 C 個、0以上の先頭 C 個" : "foreach (余り r を小さい順に)\n    for (var x = 最初の x; x < end; x += C)") : `Enumerable.Range(${from}, ${n})\n    .${v.op ? "DistinctBy" : "OrderBy"}(x => x % ${c})`,
        cells: cells(out.map((x) => [x, Math.abs(x % c) % 2 ? "now" : "use"]), v.op ? 16 : 12),
        bars: [bar(v.op ? "集合に入れようとした回数" : "比べた回数", work, "回", v.op ? "メモリ待ち" : "計算"), bar("始まりを求める回数", jumps)],
        say: "色は、余りが変わる境目です。"
      };
    },
    note: SORT,
    verdict: (v, a, b) => `${a.total === b.total ? "答えも順番も同じです。" : "答えが違います。"}${a.bars[0].label}は ${a.bars[0].text} → ${b.bars[0].text}。${v.op === 0 && v.c > v.n ? "C が数より大きいと、空の余りも見るむだが出ます。" : ""}`
  });

  add("差を区間で", {
    knobs: [{ id: "from", label: "引く範囲の始まり", min: -8, max: 32, value: 10, unit: "" }, { id: "m", label: "引く範囲の長さ", min: 0, max: 24, value: 12, unit: "個" }, { id: "end", label: "使い方", options: ["Count()", "値を1つずつ使う"] }],
    sides: ["集合で引く", "区間で引く"],
    why: "範囲から範囲を引くときは、重なりの両端が分かれば十分です。集合を作らずに済みます。件数なら引き算だけで終わります。値を1つずつ使うときは、値ごとに区間の外かを比べるので、その手間が残ります。",
    draw: (v, after) => {
      const n = 32, a = seq(n), to = v.from + v.m, inside = (x) => x >= v.from && x < to;
      let puts = 0, looks = 0, left;
      if (!after) { const s = new Set(); for (const x of seq(v.m, v.from)) { puts++; s.add(x); } left = a.filter((x) => (looks++, puts++, !s.has(x) && s.add(x))); }
      else if (v.end) left = a.filter((x) => (looks++, !inside(x)));
      const count = left ? left.length : n - Math.max(0, Math.min(n, to) - Math.max(0, v.from));
      return {
        total: v.end ? answer(left) : answer(count),
        code: after ? (v.end ? `foreach (x in 0..${n - 1})\n    if (x < ${v.from} || x >= ${to}) …` : "count - max(0, 終わりの小さいほう\n             - 始まりの大きいほう)") : `Enumerable.Range(0, ${n})\n    .Except(Enumerable.Range(${v.from}, ${v.m}))${v.end ? "" : "\n    .Count()"}`,
        cells: cells(a.map((x) => [x, inside(x) ? "off" : "use"])),
        rows: after ? v.end ? [["左の範囲", n], ["区間の外か", "調べる", looks, left.length, { drop: true }], ["結果", left.length]] : [["左の範囲", n], ["引く範囲", v.m, { source: true }], ["両端の式", "計算する", 1, 0, { from: [["左の範囲", 0], ["引く範囲", 0]] }]] : [["左の範囲", n], ["引く範囲", v.m, { source: true }], ["集合", "入れる", v.m, v.m], ["引く", "調べる", looks, left.length, { from: ["左の範囲", "集合"], drop: n - left.length }], ["結果", left.length]], bars: [bar("集合に入れようとした回数", puts, "回", "メモリ待ち"), bar("値ごとに調べた回数", looks)]
      };
    },
    verdict: judge("集合に入れようとした回数", (v) => (v.end ? "値ごとに調べる回数は残ります。" : ""))
  });

  add("重複除去と整列を省く", {
    knobs: [{ id: "form", label: "前の段", options: ["なし", "Where(x % 3 == 0)", "Select(x / 2)（残す）"] }, { id: "n", label: "整数の数", min: 1, max: 48, value: 24, unit: "個" }],
    why: "連続した整数は、もともと小さい順で、同じ値がありません。Where で減らしても、その性質は残ります。だから Distinct と OrderBy は何もしません。Select で値を変えると性質が分からなくなるので、残します。詰まりは、値を順に出すことだけになります。",
    draw: (v, after) => {
      const xs = seq(v.n), ys = v.form === 1 ? xs.filter((x) => x % 3 === 0) : v.form ? xs.map((x) => Math.floor(x / 2)) : xs, drop = after && v.form < 2;
      let puts = 0, compares = 0, out = ys;
      if (!drop) { const seen = new Set(); for (const y of ys) { puts++; seen.add(y); } const s = sorted([...seen]); compares = s.compares; out = s.rows; }
      return {
        total: answer(out),
        code: `Enumerable.Range(0, ${v.n})${["", "\n    .Where(x => x % 3 == 0)", "\n    .Select(x => x / 2)"][v.form]}${drop ? "" : "\n    .Distinct().OrderBy(x => x)"}`,
        cells: cells(ys.map((y, i) => [y, i && ys[i - 1] === y ? "waste" : "use"])),
        rows: [["整数", v.n], ...(v.form === 1 ? [["条件", "調べる", v.n, ys.length, { drop: true }]] : v.form ? [["Select", "計算する", v.n, ys.length]] : []), ...(drop ? [] : [["重複除去", "入れる", puts, out.length, { drop: true }], ["並べ替え", "比べる", compares, out.length]]), ["結果", out.length]], bars: [bar("集合に入れようとした回数", puts, "回", "メモリ待ち"), bar("並べるために比べた回数", compares)],
        say: v.form === 2 ? "だいだい色は、前と同じ値です。" : "左から小さい順で、重なりがありません。"
      };
    },
    note: SORT,
    verdict: judge("集合に入れようとした回数")
  });

  add("Union を区間に", {
    knobs: [{ id: "from", label: "2つ目の始まり", min: -8, max: 28, value: 8, unit: "" }, { id: "end", label: "使い方", options: ["Count()", "値を1つずつ使う"] }],
    sides: ["集合でまとめる", "区間でまとめる"],
    why: "2つの範囲がつながるか重なるなら、1本の範囲になります。離れていても、件数は区間を並べて長さを足せば出ます。集合に入れる手間が消えます。離れた範囲の値を1つずつ使うときは、出す順番が要るので、この書き換えにはしません。",
    draw: (v, after) => {
      const n = 16, a = seq(n), b = seq(n, v.from), one = v.from >= 0 && v.from <= n, quick = after && (one || !v.end);
      let puts = 0, result;
      if (quick) { const parts = [[0, n], [v.from, v.from + n]].sort((x, y) => x[0] - y[0]); let covered = -Infinity, total = 0; for (const [s, e] of parts) { const start = Math.max(covered, s); if (e > start) total += e - start; covered = Math.max(covered, e); } result = v.end ? seq(v.from + n) : total; }
      else { const s = new Set(); for (const x of [...a, ...b]) { puts++; s.add(x); } result = v.end ? [...s] : s.size; }
      return {
        total: answer(result),
        code: quick ? (one ? `Enumerable.Range(0, ${v.from + n})${v.end ? "" : "\n    .Count()"}` : "// 区間を始まりの順に並べ、\n// まだ数えていない長さだけ足す") : `Enumerable.Range(0, ${n})\n    .Union(Enumerable.Range(${v.from}, ${n}))${v.end ? "" : "\n    .Count()"}`,
        cells: cells(seq(52, -8).map((x) => { const p = a.includes(x), q = b.includes(x); return [x, p && q ? (quick ? "use" : "waste") : p ? "use" : q ? "now" : "off"]; }), 13),
        rows: ((size) => (!quick ? [["1つ目", n], ["2つ目", n, { source: true }], ["集合", "入れる", puts, size, { from: ["1つ目", "2つ目"], drop: true }], ["結果", size]] : v.end ? [["1本の範囲", size], ["結果", size]] : [["1つ目", n], ["2つ目", n, { source: true }], ["長さの式", "計算する", 1, 0, { from: [["1つ目", 0], ["2つ目", 0]] }]]))(v.end ? result.length : result), bars: [bar("集合に入れようとした回数", puts, "回", "メモリ待ち")]
      };
    },
    note: "1本の範囲にするのは、2つの範囲の数がコードに直接書いてあり、2つ目が1つ目の始まり以後から続くときです。",
    verdict: judge("集合に入れようとした回数", (v) => (v.end && (v.from < 0 || v.from > 16) ? "この並びでは、集合のままです。" : ""))
  });

  // ---- 見送り ----

  add("Zip を2本の直接ループに", {
    knobs: [{ id: "n", label: "行", min: 1, max: 32, value: 12, unit: "行" }, { id: "input", label: "入力", options: ["両方とも配列", "片方は配列でない"] }],
    sides: TRIED,
    why: "読む値の数は同じです。直接ループにすると、2つの入力を調べる分岐と、配列でないときの予備のループが、呼び出し側に全部入ります。コードが膨らみ、JIT が変数をレジスターに置きにくくなりました。小さな構造体なら、JIT が自分で溶かし込みます。",
    draw: (v, after) => {
      const a = nums(v.n, 20), b = nums(v.n, 20, 9), code = after ? "if (a.TryGetSpan(out var x)\n    && b.TryGetSpan(out var y))\n    for (var i = 0; i < Math.Min(x.Length, y.Length); i++)\n        Use(x[i], y[i]);\nelse\n    while (a.TryGetNext(out var p)\n        && b.TryGetNext(out var q))\n        Use(p, q);" : "while (zip.TryGetNext(out var pair))\n    Use(pair);";
      let reads = 0;
      const total = sum(a.map((x, i) => (reads += 2, x * b[i]))), way = v.input ? 1 : 0;
      return {
        total: answer(total), code,
        boxes: after ? ["配列用のループ", "予備のループ"].map((title, i) => ({ title, chips: [i === way ? [`${v.n}行を処理`, "use"] : ["使わないのに場所を取る", "waste"]], on: i === way })) : [{ title: "1つの小さなループ", chips: [[`${v.n}行を処理`, "use"]], on: true }],
        bars: [bar("読んだ値", reads, "個", "メモリ待ち"), bar("呼び出し側のコード", lines(code), "行"), bar("同じ仕事のループ", after ? 2 : 1, "本")]
      };
    },
    note: "コードの行は、この図のコードで数えました。",
    verdict: (v, a, b) => `答えも読む値も同じです。増えたのはコードで、${a.bars[1].text} → ${b.bars[1].text}。測ると遅くなったので、採りません。`
  });

  add("Reverse の直接展開", {
    knobs: [{ id: "n", label: "行", min: 1, max: 32, value: 12, unit: "行" }, { id: "calls", label: "呼び出す場所", min: 1, max: 6, value: 3, unit: "か所" }],
    sides: TRIED,
    why: "逆順にするには、どちらの形でも全行を借りた配列へ写します。直接展開しても、この仕事は減りません。例外のときも配列を返すための try/finally が、呼び出す場所ごとに入ります。その周りで、変数の退避が増えました。",
    draw: (v, after) => {
      const xs = nums(v.n, 50), work = [];
      let copied = 0;
      for (const x of xs) { work.push(x); copied++; }
      const code = after ? "var work = ArrayPool<int>.Shared.Rent(n);\ntry {\n    rows.CopyTo(work);\n    for (var i = n - 1; i >= 0; i--) Use(work[i]);\n} finally {\n    ArrayPool<int>.Shared.Return(work);\n}" : "foreach (var x in rows.Reverse()) // 構造体\n    Use(x);";
      return {
        total: answer(work.reverse()), code,
        boxes: seq(v.calls).map((i) => ({ title: `呼び出す場所${i + 1}`, chips: after ? ["借りる", ["try", "waste"], "逆に読む", ["finally", "waste"], "返す"] : [["Reverse を使う", "use"]], on: true })),
        bars: [bar("借りた配列へ写した行", copied * v.calls, "行", "割り当て"), bar("呼び出し側のコード", lines(code) * v.calls, "行")]
      };
    },
    note: "コードの行は、この図のコードで数えました。",
    verdict: (v, a, b) => `写す行は同じ ${a.bars[0].text} です。呼び出し側のコードだけが ${a.bars[1].text} → ${b.bars[1].text} に増えます。測ると遅くなったので、採りません。`
  });

  add("SequenceEqual の共通部品", {
    knobs: [{ id: "n", label: "比べる長さ", min: 1, max: 256, value: 100, unit: "個", log: true }, { id: "diff", label: "違う値", options: ["なし", "真ん中に1つ"] }],
    sides: TRIED,
    why: "int の配列を比べる命令は、もう8個ずつまとめて動いています。共通の部品で包んでも、比べる手間は減りません。増えるのは、部品を通る呼び出し1段です。短い配列では、この1段が目立ちます。長い配列では薄まります。",
    draw: (v, after) => {
      const a = nums(v.n, 50), b = [...a], w = 8, bad = v.diff ? Math.floor(v.n / 2) : -1;
      if (v.diff) b[bad] = 99;
      let blocks = 0, equal = true;
      for (let i = 0; i < v.n && equal; i += w) { blocks++; for (let j = i; j < Math.min(v.n, i + w); j++) if (a[j] !== b[j]) equal = false; }
      return {
        total: answer(equal ? "同じ" : "違う"),
        code: after ? "SequenceEqualSpanCore<int>(a, b)\n    // 中で a.SequenceEqual(b) を呼ぶ" : "a.SequenceEqual(b)",
        boxes: after ? [{ title: "共通部品", chips: [["余分な1段", "waste"]], on: true }, { title: "まとめて比べる", chips: [[`${blocks}回`, "use"]], on: true }] : [{ title: "まとめて比べる", chips: [[`${blocks}回`, "use"]], on: true }],
        cells: cells(b.map((x, i) => [x, i === bad ? "waste" : i < blocks * w ? "use" : "off"]), v.n > 64 ? 32 : 8),
        bars: [bar("まとめて比べた回数", blocks), bar("呼び出しの段", after ? 2 : 1, "段")]
      };
    },
    curve: { knob: "n", x: "比べる長さ", y: "比べる1回あたりの呼び出し", from: 1, to: 256, log: true, series: [{ name: "いまの形", f: (x) => 1 / Math.ceil(x / 8) }, { name: "共通部品", f: (x) => 2 / Math.ceil(x / 8) }] },
    note: "一度に8個の int を比べる命令で数えました。",
    verdict: (v, a) => `答えも、比べた ${a.bars[0].text} も同じです。呼び出しだけが1段増えます。測ると遅くなったので、採りません。`
  });

  add("OrderBy.ToArray の作業配列を省く", {
    knobs: [{ id: "n", label: "行", min: 2, max: 32, value: 16, unit: "行" }, { id: "size", label: "1行の大きさ", options: ["4バイト（int）", "8バイト（参照）", "64バイト（大きな値型）"] }],
    sides: TRIED,
    why: "作業配列を省くと、結果の配列の中で値を順ぐりに入れ替えます。輪をたどるので、書く場所が飛び、行ごとに「もう動かしたか」の分岐も要ります。小さい値では、続きに写すほうが速い仕事です。大きな値では、省いたバイトの得が勝ちました。型で答えが割れるので、採りませんでした。",
    draw: (v, after) => {
      const xs = nums(v.n, 90), size = [4, 8, 64][v.size], order = sorted(seq(v.n), (i) => xs[i]).rows;
      let branches = 0, jumps = 0, out = [...xs], rounds = Array(v.n).fill(0), round = 0, at = -1;
      const write = (i, x) => { if (i !== at + 1) jumps++; at = i; out[i] = x; };
      if (after) {
        const done = Array(v.n).fill(false);
        for (let i = 0; i < v.n; i++) {
          branches++;
          if (done[i]) continue;
          round++;
          const first = out[i];
          for (let j = i; ;) { const from = order[j]; done[j] = true; rounds[j] = round; if (from === i) { write(j, first); break; } write(j, out[from]); j = from; }
        }
      } else out = order.map((i) => xs[i]);
      return {
        total: answer(out),
        code: after ? "// 結果の配列の中で、輪をたどって入れ替える\nif (done[i]) continue;\nwhile (…) { result[j] = result[from]; j = from; }" : "var work = ArrayPool<T>.Shared.Rent(n);\nfor (…) result[i] = work[order[i]]; // 前から順に書く",
        cells: cells(out.map((x, i) => [x, after ? (rounds[i] % 2 ? "now" : "waste") : "use"])),
        bars: [bar("作業配列", after ? 0 : v.n * size, "バイト", "割り当て"), bar("飛び飛びの書き込み", jumps, "回", "メモリ待ち"), bar("動かしたかを見る分岐", branches)],
        say: after ? `${round}個の輪に分けて動かします。色の境目が、輪の変わり目です。` : "前から順に書きます。"
      };
    },
    verdict: (v, a, b) => `答えは同じです。作業配列は ${a.bars[0].text} → ${b.bars[0].text}、飛び飛びの書き込みは ${a.bars[1].text} → ${b.bars[1].text}。${v.size === 2 ? "この大きさでは、測ると良くなりました。" : "この大きさでは、測ると遅くなりました。"}`
  });

  add("List の添字ループ、静的な列挙の部品", {
    knobs: [{ id: "form", label: "試した物", options: ["List を添字で回す", "列挙の部品を1つだけ持つ"] }, { id: "at", label: "事を起こす行", min: 0, max: 8, value: 3, unit: "行目（0はなし）" }],
    sides: TRIED,
    why: "速さの前に、動きが変わります。List の列挙子は、途中で List が変わると例外で知らせます。添字のループは、黙って読み続けます。列挙の部品を1つだけにすると、入れ子で使ったときに内側が外側の位置を書き換えます。答えや例外が変わる形は、採りません。",
    draw: (v, after) => {
      const base = seq(8, 1), read = [];
      let failed = false;
      if (v.form === 0) {
        const rows = [...base]; let version = 0; const start = version;
        for (let i = 0; i < rows.length; i++) { if (!after && version !== start) { failed = true; break; } read.push(rows[i]); if (i + 1 === v.at) { rows.push(99); version++; } }
      } else {
        const shared = { i: 0 }, next = (s) => (s.i < base.length ? base[s.i++] : null), outer = shared;
        for (let x; (x = next(outer)) !== null;) { read.push(x); if (x === v.at) { const inner = after ? shared : { i: 0 }; inner.i = 0; while (next(inner) !== null); } }
      }
      const all = v.form === 0 && v.at ? [...base, 99] : base;
      return {
        total: failed ? "例外で知らせる" : answer(read),
        code: v.form === 0 ? (after ? "for (var i = 0; i < list.Count; i++)\n    Use(list[i]);" : "foreach (var x in list)\n    Use(x);") : after ? "static Cursor shared; // 全員で1つ\nforeach (…)          // 外側\n    foreach (…) …     // 内側も同じ部品" : "foreach (…)          // 外側の部品\n    foreach (…) …     // 内側は別の部品",
        cells: cells(all.map((x) => [x, read.includes(x) ? (x === v.at ? "now" : x === 99 ? "waste" : "use") : "off"]), 9),
        bars: [bar("外側が読んだ行", read.length, "行")],
        say: !v.at ? "何も起きなければ、同じに見えます。" : v.form === 0 ? `${v.at}行目を読んだ後に、99 を足しました。` : `${v.at}行目で、同じ列を内側でも読みました。`
      };
    },
    verdict: (v, a, b) => (a.total === b.total ? "この条件では同じ動きです。起きたときだけ変わるので、気づきにくい違いです。" : `動きが変わります。いまは「${a.total}」、試した形は「${b.total}」です。`)
  });

  add("条件分岐の中の集計を無条件に融合", {
    knobs: [{ id: "skip", label: "集計しない組", min: 0, max: 4, value: 2, unit: "組" }, { id: "form", label: "集計の式", options: ["10 / (x - 3)", "x * 2"] }],
    sides: TRIED,
    why: "条件で「集計しない」と決めた組の式は、呼ばれない約束です。組を作るループへ集計を先に混ぜると、使わない組の式まで動きます。計算が増えるだけでなく、呼ばれないはずの割り算が0で割って例外を出します。",
    draw: (v, after) => {
      const groups = [[1, 3, 5], [2, 4, 6], [7, 8, 9], [10, 11, 12]], hit = groups.map((g) => g.map(() => false));
      let calls = 0, failed = false;
      const f = (x) => { calls++; if (!v.form && x === 3) throw new Error("0"); return v.form ? x * 2 : Math.trunc(10 / (x - 3)); };
      const total = (g, i) => groups[i].reduce((a, x, j) => { hit[i][j] = true; return a + f(x); }, 0);
      let out = [];
      try { if (after) { const all = groups.map(total); out = all.map((t, i) => (i < v.skip ? 0 : t)); } else out = groups.map((g, i) => (i < v.skip ? 0 : total(g, i))); } catch { failed = true; }
      const text = v.form ? "x * 2" : "10 / (x - 3)";
      return {
        total: failed ? "0で割る例外" : answer(out),
        code: after ? `foreach (var x in rows)\n    sum[key] += ${text}; // 全部の組\n… .Select(g => skip ? 0 : sum[g.Key])` : `rows.GroupBy(…)\n    .Select(g => skip ? 0\n        : g.Sum(x => ${text}))`,
        boxes: groups.map((g, i) => ({ title: `組${i + 1}${i < v.skip ? "（集計しない）" : ""}`, chips: g.map((x, j) => [x, !hit[i][j] ? "off" : i < v.skip || !v.form && x === 3 ? "waste" : "use"]), on: i >= v.skip })),
        bars: [bar("式を呼んだ回数", calls)],
        say: failed ? "組1の 3 で、0で割りました。" : ""
      };
    },
    verdict: (v, a, b) => (a.total !== b.total ? `動きが変わります。いまは「${a.total}」、試した形は「${b.total}」です。` : v.skip ? `答えは同じですが、式を呼んだ回数は ${a.bars[0].text} → ${b.bars[0].text}。` : "全部の組を集計するなら、差がありません。")
  });

  add("AggressiveOptimization を付ける", {
    knobs: [{ id: "calls", label: "呼び出し", min: 10, max: 200, value: 120, unit: "回" }, { id: "main", label: "いちばん多い型の割合", min: 25, max: 100, value: 95, unit: "%" }],
    sides: ["付けない（いまの形）", "付ける（採らない）"],
    why: "ふつうは、はじめの呼び出しでどの型が多いかを調べ、その型の処理を溶かし込んだコードへ作り直します。この印を付けると、調べる段を飛ばします。はじめから最適化はされますが、呼び先が分からないままです。間接の呼び出しが、最後まで残ります。",
    draw: (v, after) => {
      let slow = 0, direct = 0;
      const seen = new Map(), all = seq(v.calls).map((i) => {
        const type = i * 37 % 100 < v.main ? "A" : "BCD"[i % 3], learned = !after && i >= 30;
        if (!after && i < 30) seen.set(type, (seen.get(type) ?? 0) + 1);
        const guess = learned ? [...seen].sort((a, b) => b[1] - a[1])[0][0] : null;
        if (type === guess) { direct++; return [type, "use"]; }
        slow++;
        return [type, !after && i < 30 ? "now" : "waste"];
      });
      return {
        total: `${v.calls}回の処理`,
        code: after ? "[MethodImpl(MethodImplOptions.AggressiveOptimization)]\n// 調べずに作り、作り直さない" : "// 30回ほど動かして型を調べ、作り直す\nif (x is A a) 溶かし込んだ処理;\nelse x.Run();",
        cells: cells(all, 20),
        bars: [bar("間接の呼び出し", slow, "回", "メモリ待ち"), bar("溶かし込んだ処理", direct)],
        say: after ? "だいだい色は、呼び先を毎回調べる呼び出しです。" : "はじめの30回で調べ、その後は当たれば直接動きます。"
      };
    },
    note: "作り直すまでを30回として数えました。本物は、裏で作り直すので少し遅れます。",
    verdict: (v, a, b) => `間接の呼び出しは ${a.bars[0].text} → ${b.bars[0].text}。${v.calls <= 30 ? "30回までなら、作り直す前なので差が出ません。" : v.main < 60 ? "型がばらばらだと、調べても当たりにくく、差が縮みます。" : "1つの型が多いほど、付けた側が不利です。"}`
  });

  add("DistinctBy・ExceptBy などへの条件の押し下げ", {
    knobs: [{ id: "form", label: "重複の見方", options: ["DistinctBy(キー)", "Distinct(行の全部)"] }, { id: "min", label: "条件 Val >=", min: 1, max: 4, value: 2, unit: "" }],
    sides: ["書いたとおり", "条件を先に動かす"],
    why: "DistinctBy は、同じキーの行から最初の1行を選びます。先に条件で行を消すと、選ばれる1行が変わります。入る行は減りますが、答えも変わるので採りません。行の全部が同じ物だけを除く Distinct なら、同じ行は条件の結果も同じです。こちらは動かせます。",
    draw: (v, after) => {
      const rows = [[1, 1], [1, 2], [2, 3], [2, 1], [3, 2], [3, 2], [1, 3]], p = (r) => r[1] >= v.min, by = (r) => (v.form ? r.join() : r[0]);
      let puts = 0;
      const pick = (xs) => { const seen = new Set(); return xs.filter((r) => (puts++, !seen.has(by(r)) && seen.add(by(r)))); };
      const mid = after ? rows.filter(p) : pick(rows), out = after ? pick(mid) : mid.filter(p), name = v.form ? "Distinct()" : "DistinctBy(r => r.Key)", chip = (kept) => (r) => [`${r[0]}:${r[1]}`, kept.includes(r) ? "use" : "off"];
      return {
        total: `答え ${list(out.map((r) => `${r[0]}:${r[1]}`))}`,
        code: after ? `rows.Where(r => r.Val >= ${v.min})\n    .${name}` : `rows.${name}\n    .Where(r => r.Val >= ${v.min})`,
        boxes: [{ title: "行（キー:値）", chips: rows.map(chip(mid)), on: true }, { title: after ? "条件の後" : "選ばれた行", chips: mid.map(chip(out)), on: true }, { title: "答え", chips: out.map(chip(out)), on: true }],
        rows: ((where, once) => [["行", 7], ...(after ? [where, once] : [once, where]), ["結果", out.length]])(["条件", "調べる", after ? 7 : mid.length, after ? mid.length : out.length, { drop: true }], ["重複除去", "調べる", puts, after ? out.length : mid.length, { drop: true }]), bars: [bar("重複を調べた行", puts, "行", "メモリ待ち")]
      };
    },
    verdict: (v, a, b) => (a.total === b.total ? (v.form ? "答えは同じです。Distinct への押し下げは採っています。" : "この条件ではたまたま同じですが、値しだいで変わるので動かしません。") : "答えが変わりました。速くても、使えません。")
  });

  add("Concat への条件の押し下げ", {
    knobs: [{ id: "a", label: "前半の行", min: 0, max: 24, value: 12, unit: "行" }, { id: "b", label: "後半の行", min: 0, max: 24, value: 12, unit: "行" }, { id: "terms", label: "条件の長さ", min: 1, max: 6, value: 3, unit: "項" }],
    sides: TRIED,
    why: "Concat は、2つの列を順に流すだけです。先に条件を調べても、調べる行の数も、残る行の数も同じです。減る仕事がありません。条件の式を両方のループへ書くので、作るコードだけが増えます。Union なら集合に入る行が減るので、押し下げに得があります。",
    draw: (v, after) => {
      const a = nums(v.a, 40), b = nums(v.b, 40, 12), mods = seq(v.terms, 5), p = (x) => mods.every((m) => x % m !== 1);
      let checks = 0;
      const test = (x) => (checks++, p(x)), out = after ? [...a.filter(test), ...b.filter(test)] : [...a, ...b].filter(test);
      const cond = mods.map((m) => `x % ${m} != 1`), code = after ? `a.Where(x => ${cond.join("\n    && ")})\n.Concat(\nb.Where(x => ${cond.join("\n    && ")}))` : `a.Concat(b)\n .Where(x => ${cond.join("\n    && ")})`;
      return {
        total: answer(out), code,
        cells: cells([...a, ...b].map((x, i) => [x, p(x) ? (i < v.a ? "use" : "now") : "off"]), 12),
        rows: ((x, y) => (after ? [["前半", v.a], ["前半の条件", "調べる", v.a, x, { drop: true }], ["後半", v.b, { source: true }], ["後半の条件", "調べる", v.b, y, { drop: true }], ["つなぐ", "流す", null, x + y, { from: ["前半の条件", "後半の条件"] }], ["結果", x + y]] : [["前半", v.a], ["後半", v.b, { source: true }], ["つなぐ", "流す", null, v.a + v.b, { from: ["前半", "後半"] }], ["条件", "調べる", checks, x + y, { drop: true }], ["結果", x + y]]))(a.filter(p).length, b.filter(p).length), bars: [bar("条件を調べた回数", checks), bar("コードに書く条件の項", v.terms * (after ? 2 : 1), "項")]
      };
    },
    verdict: (v, a, b) => `答えも、条件を調べた ${a.bars[0].text} も同じです。条件の項だけが ${a.bars[1].text} → ${b.bars[1].text} に増えるので、採りません。`
  });
})();
