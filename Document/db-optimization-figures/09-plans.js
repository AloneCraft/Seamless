// DB の計画・SQL・索引の図。
(() => {
  "use strict";
  const { add, film, pile } = window.OptimizationFigures;
  const num = (n) => Math.round(n).toLocaleString("ja-JP");
  const range = (n, f = (i) => i) => Array.from({ length: n }, (_, i) => f(i));
  const count = (label, value, unit = "回", kind = "計算") => ({ label, value, text: `${num(value)} ${unit}`, kind });
  // && で分ける。|| の中には入らない。
  const conjuncts = (e) => e.op === "&&" ? [...conjuncts(e.left), ...conjuncts(e.right)] : [e];
  const write = (e) => e.op ? `(${write(e.left)} ${e.op} ${write(e.right)})` : e.text;
  const tablesOf = (e) => new Set(e.op ? [...tablesOf(e.left), ...tablesOf(e.right)] : e.tables);

  add(".rel 条件の分解", {
    knobs: [{ id: "form", label: "条件の形", options: ["金額 && 市 && 番号", "金額 && (市 || 番号)", "金額 || 市"] }],
    sides: ["1つの条件のまま", "&& で分ける"],
    why: "まとまった条件は、使う列が全部そろう結合の上でしか調べられません。分けると、片方の表だけを使う条件を1つずつ下へ移せます。これは次の「選択の押し下げ」の準備で、分けただけでは速くなりません。",
    draw: (v, after) => {
      const price = { text: "金額 > 100", tables: ["注文"] }, city = { text: "市 == 3", tables: ["顧客"] }, id = { text: "注文.顧客番号 == 顧客.番号", tables: ["注文", "顧客"] };
      const and = (left, right) => ({ op: "&&", left, right }), or = (left, right) => ({ op: "||", left, right });
      const all = [and(and(price, city), id), and(price, or(city, id)), or(price, city)][v.form], parts = after ? conjuncts(all) : [all];
      const down = parts.filter((p) => tablesOf(p).size === 1);
      return {
        code: parts.map((p) => `where ${write(p)}`).join("\n"),
        boxes: ["注文", "顧客"].map((t) => ({ title: `${t}だけで調べる`, chips: down.filter((p) => tablesOf(p).has(t)).map((p) => [write(p), "use"]) })).concat({ title: "結合の上で調べる", chips: parts.filter((p) => tablesOf(p).size > 1).map((p) => [write(p), "waste"]) }),
        bars: [count("下へ移せる条件", down.length, "個")],
        say: v.form === 2 ? "|| は分けると意味が変わるので、分けません。前と同じです。" : after ? "分けた条件ごとに、行き先を決められます。" : "1つでも相手の表の列が混ざると、全部が上に残ります。"
      };
    }
  });

  add(".rel 選択の押し下げ", {
    knobs: [
      { id: "shape", label: "下にある演算と条件", options: ["結合：注文だけの条件", "結合：両方の表を使う条件", "結合：割り算のある条件", "和：同じ列の条件", "集計：キーの条件", "集計：合計の条件", "再帰"] },
      { id: "keep", label: "条件に合う行", min: 0, max: 100, value: 20, step: 5, unit: "%" }],
    sides: ["上で選ぶ", "一番下で選ぶ"],
    why: "結合や集計の前に行を減らすので、その演算の仕事が減ります。全部の行が条件に合うなら、減る行がないので差は消えます。行が減った後は、残った行の結合や、表を読む時間が詰まりになります。",
    draw: (v, after) => {
      const names = ["結合", "結合", "結合", "和", "集計", "集計", "再帰"], op = names[v.shape], moves = after && [0, 3, 4].includes(v.shape);
      const rows = range(200, (i) => ({ id: i, price: (i * 37) % 100 })), other = range(100, (i) => ({ id: i, price: (i * 53) % 100 }));
      let checks = 0;
      const pick = (list) => list.filter((r) => (checks++, r.price < v.keep));
      const left = moves ? pick(rows) : rows, right = v.shape === 3 && moves ? pick(other) : other, both = v.shape < 4;
      const into = left.length + (both ? right.length : 0);
      const why = ["", "両方の列がそろうのは結合の後なので、移せません。", "割り算は例外になりえます。調べる行が増える所へは移しません。", "", "", "合計は集計が終わるまで決まらないので、移せません。", "再帰の中へは移しません。"][v.shape];
      const keys = (list) => [...new Set(list.map((r) => r.price))].map((price) => ({ price: v.shape === 5 ? (price * 53) % 100 : price })), does = ["入れる・引く", "入れる・引く", "入れる・引く", "入れる", "足す", "足す", "つなぐ"][v.shape];
      const made = v.shape === 3 ? [...new Map([...left, ...right].map((r) => [`${r.id}/${r.price}`, r])).values()] : v.shape === 4 || v.shape === 5 ? keys(left) : left, result = moves ? made : pick(made);
      const names2 = v.shape === 3 ? ["左の表", "右の表"] : ["注文", "顧客"], where = (name, all, some) => [name, "調べる", all.length, some.length, { drop: true }];
      const flow = [[names2[0], 200], ...(moves ? [where("条件", rows, left)] : []), ...(both ? [[names2[1], 100, { source: true }], ...(moves && v.shape === 3 ? [where("右の条件", other, right)] : [])] : []),
        [op, does, into, made.length, { from: [moves ? "条件" : names2[0], ...(both ? [moves && v.shape === 3 ? "右の条件" : names2[1]] : [])] }], ...(moves ? [] : [where("条件", made, result)]), ["結果", result.length]];
      return {
        rows: flow,
        bars: [count(`${op}に入る行`, into, "行"), count("読む行", rows.length + (both ? other.length : 0), "行", "ディスク")],
        say: after && why ? why : moves ? v.shape === 3 ? "和・差・共通部分では、左右の両方に同じ条件をかけます。" : v.shape === 4 ? "キーの条件なら、グループを作る前に選んでも答えは同じです。" : "注文を選んでから結びます。" : "全部の行を渡してから選びます。"
      };
    },
    note: "行は小さな例で数えた。再帰は1回分だけを描いた。表を読む行の数は、この書き換えだけでは変わらない。"
  });

  add(".rel 結合キーの取り出し", {
    knobs: [{ id: "left", label: "左の行", min: 1, max: 16, value: 12, unit: "行" }, { id: "right", label: "右の行", min: 1, max: 16, value: 12, unit: "行" }, { id: "op", label: "上の条件", options: ["左 == 右", "左 < 右"] }],
    sides: ["全部の組を作って選ぶ", "結合のキーにする"],
    why: "上に置いた「左 == 右」を結合の条件に入れると、右の行をハッシュ表に入れ、同じキーの行だけを見に行けます。左×右の組を調べる詰まりが消えます。代わりに、ハッシュ表を作る手間とメモリが要ります。行がとても少ないと得をしません。",
    draw: (v, after) => {
      const l = range(v.left, (i) => (i * 5) % 16), r = range(v.right, (i) => (i * 3) % 16), hash = after && v.op === 0, table = new Map();
      let steps = 0;
      if (hash) for (const k of r) { steps++; table.set(k, (table.get(k) ?? 0) + 1); }
      const items = l.flatMap((a) => { if (hash) steps++; return r.map((b) => { const hit = v.op === 0 ? a === b : a < b; if (!hash || hit) steps++; return [hit ? "○" : "", hit ? "use" : hash ? "off" : "waste"]; }); });
      return { cells: { columns: v.right, items }, rows: ((hits) => [["左", v.left], ["右", v.right, { source: true }], ...(hash ? [["ハッシュ表", "入れる", v.right, v.right], ["左で引く", "引く", v.left, hits, { from: ["左", "ハッシュ表"] }]] : [["全部の組", "作る", items.length, items.length, { from: ["左", "右"] }], ["条件", "調べる", items.length, hits, { drop: true }]]), ["結果", hits]])(items.filter((c) => c[1] === "use").length), bars: [count("手順の数", steps), count("ハッシュ表の行", hash ? v.right : 0, "行", "割り当て")], say: v.op ? "大小の比較はハッシュ表で引けません。全部の組を調べます。" : hash ? "キーが同じ組だけに触ります。" : "だいだい色の組は、作ってから捨てます。" };
    },
    note: "縦が左の行、横が右の行。"
  });

  add(".rel 射影と改名の合成", {
    knobs: [{ id: "depth", label: "続く射影と改名", min: 1, max: 8, value: 4, unit: "段" }, { id: "split", label: "途中の集計", options: ["なし", "真ん中にある"] }, { id: "rows", label: "行", min: 10, max: 1000, value: 200, step: 10 }],
    sides: ["1段ずつ", "隣どうしを1つに"],
    why: "上の式に下の式をはめ込み、1行につき1回で最後の列を作ります。途中の行を作って渡す手間が消えます。間に集計や集合演算があると、行の集まりが変わるので、そこは越えません。残るのは式の計算そのものです。",
    draw: (v, after) => {
      const at = v.split && v.depth > 1 ? Math.floor(v.depth / 2) : 0, groups = at ? [at, v.depth - at] : [v.depth];
      const stages = after ? groups.map((g) => Array(g).fill("x + 1").reduce((e) => `(${e} + 1)`, "x")) : null;
      const lines = after ? stages.flatMap((s, i) => [...(i ? ["group …"] : []), `project x = ${s.replace(/^\((.*)\)$/, "$1")}`]) : groups.flatMap((g, i) => [...(i ? ["group …"] : []), ...range(g, () => "project x = x + 1")]);
      let made = 0;
      for (let r = 0; r < v.rows; r++) for (const line of lines) if (line.startsWith("project")) made++;
      return { code: lines.join("\n"), bars: [count("射影の段", lines.filter((l) => l.startsWith("project")).length, "段"), count("途中も含めて作る行", made, "行")], say: v.depth === 1 ? "1段だけなら、まとめる相手がいません。" : after ? at ? "集計の前と後で、別々にまとめます。" : "全部を1つの式にしました。" : "段の数だけ、行を作り直します。" };
    },
    note: "図は、集計の前後で行の数が同じときの数。"
  });

  add(".rel 不要列の除去", {
    knobs: [{ id: "columns", label: "計算する列", min: 1, max: 12, value: 8, unit: "列" }, { id: "used", label: "最後に使う列", min: 1, max: 12, value: 3, unit: "列" }, { id: "rows", label: "行", min: 1, max: 100, value: 40 }],
    sides: ["途中で全部計算する作り（仮）", "今の作り", "今の作り＋列の除去（却下）"],
    why: "採りませんでした。今の作りは、式を最後の Select でしか計算しません。使わない列は、もともと計算されません。除去を足しても計算は減らず、列を調べる段だけが増えます。",
    draw: (v, after, side) => {
      const used = Math.min(v.used, v.columns);
      let work = 0;
      for (let r = 0; r < v.rows; r++) for (let c = 0; c < v.columns; c++) if (side === 0 || c < used) work++;
      return { cells: { columns: v.columns, items: range(v.columns, (c) => [`列${c + 1}`, c < used ? "use" : side === 0 ? "waste" : "off"]) }, bars: [count("計算した式", work), count("使う列を調べる手間", side === 2 ? v.columns : 0, "列")], say: ["使わない列まで計算すると、無駄が出ます。今の作りではありません。", "使う列だけを、最後に計算します。", "計算した式の数は、今の作りと同じです。"][side] };
    },
    verdict: (v, a, b, c) => `除去を足しても、計算は ${b.bars[0].text} のままです。`
  });

  add("ビュー展開後の条件移動(26)", {
    knobs: [{ id: "keep", label: "条件に合う行", min: 1, max: 100, value: 15, unit: "%" }, { id: "shape", label: "移した後の形", options: ["結合のまとまりを保てる", "結合のまとまりが崩れる"] }],
    sides: ["ビューの後で選ぶ", "結合の前で選ぶ"],
    why: "結合や集計へ入る行が減ると、その分だけ速くなります。ただし、条件を足したせいで結合のまとまりが崩れると、途中の行を何度も作り、重複を消す段まで増えます。広い範囲では行があまり減らず、詰まりが途中の表作りへ移って大きく負けます。",
    draw: (v, after) => {
      const part = after ? v.keep / 100 : 1, broken = after && v.shape === 1;
      return {
        lanes: [{ name: "問い合わせ", tasks: [
          { name: "表を読む", kind: "ディスク", ms: 40 },
          ...(after ? [{ name: "条件を調べる", ms: 4 }] : []),
          ...(broken ? range(4, (i) => [{ name: `結合${i + 1}`, ms: 22 * part + 2 }, { name: `途中の表${i + 1}`, kind: "割り当て", ms: 60 * part + 2 }]).flat() : [{ name: "まとめて結合", ms: 60 * part + 1 }]),
          { name: "集計", ms: 30 * part + 1 }, ...(after ? [] : [{ name: "条件を調べる", ms: 1 }])] }],
        say: broken ? "結合ごとに途中の表を作っています。合う行が多いほど重くなります。" : after ? "選んだ行だけを結びます。" : "使わない行も、結合と集計を通ります。"
      };
    },
    curve: { knob: "keep", x: "条件に合う行（%）", y: "時間の目安", from: 1, to: 100, series: [{ name: "ビューの後", f: () => 133 }, { name: "前（まとまりを保つ）", f: (x) => 46 + 0.9 * x }, { name: "前（まとまりが崩れる）", f: (x) => 61 + 3.58 * x }] },
    note: "崩れ方は、測った悪い例の実行の形をもとに小さくした物。"
  });

  add("独立した副問い合わせを1回だけ(27)", {
    knobs: [{ id: "outer", label: "外側の行", min: 0, max: 12, value: 8, unit: "行" }, { id: "inner", label: "平均を取る行", min: 10, max: 500, value: 200, step: 10, unit: "行" }, { id: "kind", label: "副問い合わせ", options: ["外側に関係ない", "外側の行ごとに違う"] }],
    sides: ["行ごとに計算", "必要になったら1回"],
    why: "外側に関係ない平均は、何回計算しても同じです。初めて要るときに計算し、残りの行では覚えた値を使います。詰まりは、くり返しの計算から、1回の計算と外側の読み取りへ移ります。外側が0行なら、1回も計算しません。",
    draw: (v, after) => {
      const ms = v.inner / 50, once = after && v.kind === 0;
      return { lanes: [{ name: "問い合わせ", tasks: [{ name: "始める", kind: "その他", ms: 0.5 }, ...range(v.outer, (i) => [...(!once || i === 0 ? [{ name: "平均を計算", ms }] : []), { name: `行${i + 1}と比べる`, ms: 0.3 }]).flat()] }], say: v.outer === 0 ? "外側に行がないので、どちらも計算しません。" : once ? "2行目からは、比べるだけです。" : after ? "行ごとに答えが違うので、使い回せません。" : `${num(v.outer * v.inner)} 行を読みます。` };
    }
  });

  // 本物と同じく、入れた順に古い物から消す。使っても順番は変わらない。
  const planHits = (kinds, change) => {
    const cache = new Map(), hits = [];
    const run = (text, version) => { const key = `${version}:${text}`; if (cache.has(key)) return true; if (cache.size >= 128) cache.delete(cache.keys().next().value); cache.set(key, 1); return false; };
    for (let i = 0; i < kinds * 2; i++) run(i % kinds, 0);
    for (let i = 0; i < 8; i++) hits.push(run(i % kinds, change && i >= 4 ? 1 : 0));
    return hits;
  };
  add("SQL の計画の使い回し", {
    knobs: [{ id: "kinds", label: "順番にくり返す文の種類", min: 1, max: 200, value: 3, unit: "種類" }, { id: "change", label: "DB の形", options: ["変わらない", "5回目の前に変わる"] }],
    sides: ["毎回、計画を作る", "計画を残す"],
    why: "SQL を読み解き、表や型を調べて計画を作る手間を、2回目から省きます。詰まりは、計画作りから本当の実行へ移ります。残すのは128件です。それより多い文を順番に使うと、次に要る物から消えて一度も当たりません。DB の形が変わると作り直します。",
    draw: (v, after) => {
      const hits = after ? planHits(v.kinds, v.change) : Array(8).fill(false);
      return { lanes: [{ name: "同じ文を何度か使った後", tasks: hits.flatMap((hit, i) => [...(after ? [{ name: "探す", ms: 0.3 }] : []), ...(hit ? [] : [{ name: "読み解く", ms: 2 }, { name: "計画を作る", ms: 4 }]), { name: `実行${i + 1}`, kind: "メモリ待ち", ms: 1.5 }]) }], say: after ? `8回のうち ${hits.filter(Boolean).length} 回は、残した計画を使いました。` : "同じ文でも、毎回はじめから調べます。" };
    },
    curve: { knob: "kinds", x: "文の種類", y: "1回の時間の目安", from: 1, to: 200, series: [{ name: "毎回作る", f: () => 7.5 }, { name: "計画を残す", f: (x) => x <= 128 ? 1.8 : 7.8 }] },
    note: "文のほかに、引数の型、DB の名前と世代も同じときだけ使い回す。"
  });

  add("SQL の条件と射影を C# にする", {
    knobs: [{ id: "rows", label: "行", min: 100, max: 1000000, value: 300000, log: true }, { id: "columns", label: "結果の列", min: 1, max: 12, value: 6, unit: "列" }, { id: "ready", label: "このコードは", options: ["初めて", "作ってある"] }],
    sides: ["式の木を1行ずつたどる", "C# にして動かす"],
    why: "行ごとに式の木をたどる手間を、続けて動く1本のコードに変えます。ただしコンパイルに時間がかかります。行が少なく、初めての文なら遅くなります。詰まりは、式をたどる計算から、最初のコンパイルか、行を読む所へ移ります。",
    draw: (v, after) => {
      const read = v.rows * 0.0001, tree = v.rows * v.columns * 0.00006;
      return { lanes: [{ name: "問い合わせ", tasks: after ? [...(v.ready ? [{ name: "コードを探す", ms: 0.1 }] : [{ name: "コンパイル", ms: 60 }]), { name: "行を読む", kind: "メモリ待ち", ms: read }, { name: "条件と列", ms: tree / 4 }] : [{ name: "行を読む", kind: "メモリ待ち", ms: read }, { name: "式をたどる", ms: tree }] }],
        code: after ? "foreach (var row in rows) {\n  if (predicate(row) != true) continue;\n  yield return new[] { 列1, 列2, … };\n}" : "foreach (var row in rows)\n  foreach (var column in columns)\n    たどる(column.式, row);",
        say: after ? v.ready ? "作ったコードも128件まで残します。" : "はじめにコンパイルを待ちます。" : "行×列の回数だけ、式をたどります。" };
    },
    curve: { knob: "rows", x: "行", y: "時間の目安", from: 100, to: 1000000, log: true, series: [{ name: "式をたどる", f: (x, v) => x * (0.0001 + v.columns * 0.00006) }, { name: "C# にする", f: (x, v) => (v.ready ? 0.1 : 60) + x * (0.0001 + v.columns * 0.000015) }] },
    note: "SQL の値の計算の意味は、元の部品に任せる。"
  });

  add("等価の副索引", {
    knobs: [{ id: "form", label: "条件（索引の列）", options: ["市 == 2（市）", "市 == 2 && 区 == 1（市と区）", "市 == 2 だけ（市と区）", "市 < 2（市）"] }, { id: "cities", label: "市の種類", min: 1, max: 24, value: 8, unit: "種類" }],
    sides: ["全部の行を調べる", "副索引で引く"],
    why: "列の値から主キーの一覧を引き、その行だけを読みます。行の数だけ調べる詰まりが消えます。代わりに、書くたびに索引も直します。同じ値の行が多いと、索引を読む分だけ遅くなります。範囲の条件や、索引の列が全部そろわない条件では使えません。",
    draw: (v, after) => {
      const rows = range(96, (i) => ({ city: (i * 7) % v.cities, ward: Math.floor(i / 5) % 4 })), city = Math.min(2, v.cities - 1);
      const test = [(r) => r.city === city, (r) => r.city === city && r.ward === 1, (r) => r.city === city, (r) => r.city < 2][v.form], usable = after && v.form < 2;
      const index = new Map();
      rows.forEach((r, i) => { const key = v.form === 1 ? `${r.city}/${r.ward}` : `${r.city}`; index.set(key, [...(index.get(key) ?? []), i]); });
      const ids = usable ? index.get(v.form === 1 ? `${city}/1` : `${city}`) ?? [] : range(96);
      const read = new Set(ids);
      return { cells: { columns: 16, items: rows.map((r, i) => [`${r.city}`, !read.has(i) ? "off" : test(r) ? "use" : "waste"]) }, rows: ((hits) => (usable ? [["条件の値", 1], ["副索引", "引く", 1, ids.length], ["行を読む", "読む", ids.length, hits, { drop: true }], ["結果", hits]] : [["表", 96], ["条件", "調べる", 96, hits, { drop: true }], ["結果", hits]]))(ids.filter((i) => test(rows[i])).length), bars: [count("読んだ行", ids.length, "行", "ディスク"), count("索引で読んだ項目", usable ? ids.length + 1 : 0, "個", "メモリ待ち")],
        say: usable ? `索引から ${ids.length} 個の主キーを受け取り、その行だけを読みます。` : after ? v.form === 2 ? "区の値が決まらないので、「市と区」の索引は引けません。" : "この索引は、同じ値だけを探せます。" : "合わない行も、1つずつ調べます。" };
    },
    note: "マスは1行。中の数は市。NULL との比較では、どの行も返さない。"
  });

  add("主キーの条件を1件読みに", {
    knobs: [{ id: "form", label: "条件", options: ["注文 == 3 && 行 == 5", "(3と5) || (6と2) || (3と5)", "注文 == 3 だけ", "(3と5) || 金額 > 90"] }, { id: "orders", label: "注文", min: 4, max: 16, value: 8, unit: "件" }],
    sides: ["全部の行を調べる", "主キーで1件ずつ引く"],
    why: "主キーの列が全部決まれば、読む行は決まります。表が何倍になっても、読むのは条件に書いたキーの数だけです。詰まりは、全件読みから、1件の読み取りへ移ります。主キーの決まらない || が1つでもあれば、全部を読むしかありません。",
    draw: (v, after) => {
      const terms = [[{ order: 3, line: 5 }], [{ order: 3, line: 5 }, { order: 6, line: 2 }, { order: 3, line: 5 }], [{ order: 3 }], [{ order: 3, line: 5 }, { price: 90 }]][v.form];
      const rows = range(v.orders * 12, (i) => ({ order: Math.floor(i / 12), line: i % 12, price: (i * 31) % 97 }));
      const usable = after && terms.every((t) => t.order !== undefined && t.line !== undefined), keys = new Set(terms.map((t) => `${t.order}/${t.line}`));
      const hit = (r) => terms.some((t) => (t.order === undefined || r.order === t.order) && (t.line === undefined || r.line === t.line) && (t.price === undefined || r.price > t.price));
      let read = 0;
      const items = rows.map((r) => { const touch = !usable || keys.has(`${r.order}/${r.line}`); if (touch) read++; return [`${r.order}-${r.line}`, !touch ? "off" : hit(r) ? "use" : "waste"]; });
      return { cells: { columns: 12, items }, rows: ((hits) => (usable ? [["条件のキー", keys.size], ["主キー", "引く", keys.size, hits], ["結果", hits]] : [["表", rows.length], ["条件", "調べる", read, hits, { drop: true }], ["結果", hits]]))(items.filter((c) => c[1] === "use").length), bars: [count("読んだ行", read, "行", "ディスク")], say: usable ? terms.length > 1 ? "同じキーは1回だけ引きます。" : "1行だけを読みます。" : after ? v.form === 2 ? "主キーの「行」が決まらないので、1件読みにできません。" : "金額の条件に合う行は、全部を見ないと分かりません。" : "条件に合わない行も読みます。" };
    },
    note: "マスは「注文-行」。この2列で1つの主キー。"
  });

  add("複数列の主キーで結合(16d)", {
    knobs: [{ id: "left", label: "左の行", min: 1, max: 1000, value: 40, log: true }, { id: "right", label: "右の表の行", min: 10, max: 10000, value: 1000, log: true }, { id: "keys", label: "結合の条件", options: ["注文 と 行 の両方", "先頭の 注文 だけ"] }],
    sides: ["右でハッシュ表を作る", "主キーで直接引く"],
    why: "主キーの部品が全部そろえば、右の表を全部読んで表を作らずに、左の1行ごとに直接引けます。右が大きく左が少ないときに仕事が減ります。左が多いと、1件ずつ引く手間が詰まりになって負けます。製品に入口はありますが、使うかどうかの判断はまだです。",
    draw: (v, after) => {
      const direct = after && v.keys === 0;
      return { boxes: [{ title: "左の行", chips: [["注文 7", "use"], ["行 2", v.keys ? "off" : "use"]] }, { title: direct ? "主キー（7, 2）" : "ハッシュ表", chips: direct ? [["1件を引く", "now"]] : [[`${num(v.right)} 行を入れる`, "waste"]], on: true }],
        rows: ((l, r) => (direct ? [["左", l], ["右の表", r, { source: true }], ["主キー", "引く", l, 0, { from: ["左", ["右の表", l]] }]] : [["左", l], ["右の表", r, { source: true }], ["ハッシュ表", "入れる", r, r], ["左で引く", "引く", l, 0, { from: ["左", "ハッシュ表"] }]]))(Math.round(v.left), Math.round(v.right)), bars: [count("右から先に読む行", direct ? 0 : v.right, "行", "ディスク"), count(direct ? "主キーで引く" : "表の中で引く", v.left, "回", direct ? "メモリ待ち" : "計算")], say: direct ? "左の列から主キーを組み立てます。" : after ? "行の番号が決まらないので、主キーでは引けません。" : "使わない右の行も、先に表へ入れます。" };
    },
    curve: { knob: "left", x: "左の行", y: "手間の目安", from: 1, to: 1000, log: true, series: [{ name: "ハッシュ表", f: (x, v) => v.right + x }, { name: "主キー", f: (x, v) => v.keys ? v.right + x : x * 6 }] },
    note: "1件引く手間を、読む手間の6倍と置いた目安。効果は未確認。"
  });

  add("右外部結合の主キー探索(16b)", {
    knobs: [{ id: "a", label: "左の表", min: 1, max: 200, value: 60, unit: "行" }, { id: "b", label: "残す右の行", min: 1, max: 10, value: 6, unit: "行" }],
    sides: ["左の表でハッシュ表を作る", "左右を入れ替えて主キーで引く"],
    why: "「右を全部残す結合」は、左右を入れ替えると「左を全部残す結合」と同じです。残す側の行から、相手を主キーで引けます。相手を全部読む仕事が減る見込みです。まだ実験で、通常の入口での速さは確かめていません。残す行が多いと、1件ずつ引く手間が詰まりになります。",
    draw: (v, after) => {
      const a = new Map(range(v.a, (i) => [i * 2, `左${i * 2}`])), keep = range(v.b, (i) => i * 3);
      return { code: after ? "残す表 left join 相手\n  on 残す.番号 == 相手.主キー" : "相手 right join 残す表\n  on 相手.番号 == 残す.番号", boxes: keep.map((k) => ({ title: `右${k}`, chips: [a.has(k) ? [a.get(k), "use"] : ["NULL", "off"]] })), rows: after ? [["残す表", keep.length], ["相手", a.size, { source: true }], ["主キー", "引く", keep.length, keep.length, { from: ["残す表", ["相手", keep.filter((k) => a.has(k)).length]] }], ["結果", keep.length]] : [["残す表", keep.length], ["相手", a.size, { source: true }], ["ハッシュ表", "入れる", a.size, a.size], ["表を引く", "引く", keep.length, keep.length, { from: ["残す表", "ハッシュ表"] }], ["結果", keep.length]], bars: [count("表に入れる相手の行", after ? 0 : a.size, "行", "割り当て"), count("相手を引く", keep.length)], say: after ? "結果の行は前と同じです。相手がいない行も NULL で残します。" : "残す行より先に、相手を全部読みます。" };
    },
    verdict: () => "結果は同じです。速さはまだ確かめていません。"
  });

  const listCost = { linear: (n, rows) => rows * n * 0.0004, hash: (n, rows) => 0.4 + n * 0.02 + rows * 0.004, expression: (n, rows) => rows * n * 0.0009 };
  add("IN のリストの方式選び(11)", {
    knobs: [{ id: "list", label: "リストの値", min: 1, max: 256, value: 32, log: true, unit: "個" }, { id: "rows", label: "行", min: 64, max: 10000, value: 1000, log: true }, { id: "state", label: "測った条件", options: ["今の実行と同じ", "違う", "同じだがメモリ不足"] }],
    sides: ["順に比べる", "ハッシュ", "条件式", "自動"],
    why: "値が少なければ、表を作らずに順に比べる方が速いです。多くなると、比べる回数が詰まりになるので、ハッシュが勝ちます。自動は、測った値で近い方を選べても、選ぶ手間が付きます。測った結果では固定に負ける条件があり、使うかどうかの判断はまだです。",
    draw: (v, after, side) => {
      const linear = listCost.linear(v.list, v.rows), hash = listCost.hash(v.list, v.rows);
      const auto = v.state === 1 ? "expression" : v.state === 2 ? "linear" : linear <= hash ? "linear" : "hash", way = ["linear", "hash", "expression", auto][side];
      let compare = 0;
      for (let r = 0; r < v.rows; r++) compare += way === "hash" ? 1 : Math.min(r + 1, v.list);
      const ms = listCost[way](v.list, v.rows) + (side === 3 ? 0.5 : 0);
      return { bars: [{ label: "時間の目安", value: ms, text: `${ms.toFixed(1)}`, kind: "計算" }, count(way === "hash" ? "ハッシュで引く" : "値を比べる", compare), count("表に入れる値", way === "hash" ? v.list : 0, "個", "割り当て")],
        say: side < 3 ? ["当たるまで、前から比べます。", "先に表を作り、行ごとに1回引きます。", "SQL の条件式をそのままたどります。"][side] : ["測った2つのうち、速かった方を選びました。", "測った条件と違うので、いつもの条件式に戻します。", "ハッシュを選んでも、メモリの予約が通らないと順に比べます。"][v.state] };
    },
    verdict: () => "自動には、選ぶ手間がいつも付きます。",
    curve: { knob: "list", x: "リストの値", y: "時間の目安", from: 1, to: 256, log: true, series: [{ name: "順に比べる", f: (x, v) => listCost.linear(x, v.rows) }, { name: "ハッシュ", f: (x, v) => listCost.hash(x, v.rows) }, { name: "条件式", f: (x, v) => listCost.expression(x, v.rows) }, { name: "自動（条件が合うとき）", f: (x, v) => 0.5 + Math.min(listCost.linear(x, v.rows), listCost.hash(x, v.rows)) }] }
  });

  const words = ["app", "apple", "apply", "bank", "band", "cat", "car", "cart", "data", "date", "apt", "bat"];
  add("全文検索の索引", {
    knobs: [{ id: "query", label: "探す語", options: ["apple（完全な語）", "ap（前方一致）", "b（前方一致）", "zoo（ない語）"] }, { id: "docs", label: "文の数", min: 3, max: 60, value: 20, unit: "件" }],
    sides: ["全部の文を読む", "文字の木をたどる"],
    why: "語を1文字ずつ枝にした木をたどり、着いた所から主キーを受け取ります。文の数ではなく、語の長さと当たった件数で仕事が決まります。詰まりは、文を読む所から、当たった行を読む所へ移ります。代わりに、書くたびに木を直します。語の途中だけの一致は、頭からたどる木では探せません。",
    draw: (v, after) => {
      const texts = range(v.docs, (d) => [words[d % 12], words[(d * 5 + 3) % 12], words[(d * 7 + 1) % 12]]), term = ["apple", "ap", "b", "zoo"][v.query], prefix = v.query === 1 || v.query === 2;
      const test = (w) => prefix ? w.startsWith(term) : w === term, found = texts.flatMap((t, d) => t.some(test) ? [d] : []);
      if (!after) return { boxes: texts.slice(0, 6).map((t, d) => ({ title: `文${d}`, chips: t.map((w) => [w, test(w) ? "use" : "waste"]) })), bars: [count("比べた語", texts.length * 3, "個"), count("読んだ文", texts.length, "件", "ディスク")], say: v.docs > 6 ? `図は初めの6件。残り ${v.docs - 6} 件も読みます。` : "全部の文を読みます。" };
      const nodes = new Map([["", new Set()]]);
      texts.forEach((t, d) => t.forEach((w) => { for (let i = 1; i <= w.length; i++) if (!nodes.has(w.slice(0, i))) nodes.set(w.slice(0, i), new Set()); nodes.get(w).add(d); }));
      const path = [];
      for (let i = 0; i <= term.length; i++) { if (!nodes.has(term.slice(0, i))) break; path.push(term.slice(0, i)); }
      const reached = path.at(-1) === term, visited = [...path, ...(prefix && reached ? [...nodes.keys()].filter((k) => k.startsWith(term) && k !== term) : [])];
      return { boxes: visited.map((k) => ({ title: k || "根", chips: (k === term && reached || prefix && k.startsWith(term)) ? [...nodes.get(k)].map((d) => [`文${d}`, "use"]) : [], empty: "通るだけ", on: nodes.get(k).size > 0 && k.startsWith(term) })), bars: [count("比べた語", visited.length, "個"), count("読んだ文", found.length, "件", "ディスク")], say: reached ? `${found.length} 件の文が当たりました。` : "枝がないので、そこで終わります。" };
    },
    note: "後の「比べた語」は、通った枝の数。1つの文に同じ文番号が2度出ても、読む文は1回と数えた。"
  });

  add("外部キーの検査をまとめる", {
    knobs: [{ id: "scene", label: "場面", options: ["子の全部の行を確かめる", "親の行を消した取引"] }, { id: "rows", label: "子の行", min: 4, max: 48, value: 32, unit: "行" }, { id: "parents", label: "指される親", min: 1, max: 48, value: 5, unit: "種類" }, { id: "relations", label: "同じ子の表の外部キー", min: 1, max: 4, value: 3, unit: "個" }],
    sides: ["行ごと、キーごとに調べる", "まとめて調べる"],
    why: "全部の行を確かめるときは、一度見つけた親を覚え、同じ親を何度も探しません。親を消した取引では、同じ子の表を1回だけ走査し、全部の外部キーを一緒に調べます。詰まりは、親探しや走査のくり返しから、子を1回読む所へ移ります。親が全部違うか、外部キーが1つなら、減る仕事がありません。",
    draw: (v, after) => {
      let scans = 0, lookups = 0;
      const kinds = Math.min(v.parents, v.rows), items = [];
      if (v.scene === 0) {
        for (let k = 0; k < v.relations; k++) { scans++; const seen = new Set(); for (let r = 0; r < v.rows; r++) { const key = (r * 7 + k) % kinds, skip = after && seen.has(key); if (!skip) lookups++; seen.add(key); if (k === 0) items.push([`親${key}`, skip ? "off" : "now"]); } }
      } else {
        scans = after ? 1 : v.relations;
        for (let r = 0; r < v.rows; r++) items.push([`${after ? v.relations : 1}個`, "now"]);
      }
      return { cells: { columns: 8, items }, bars: [count("子の表の走査", scans, "回", "ディスク"), v.scene === 0 ? count("親を探す", lookups, "回", "ディスク") : count("消した親と比べる", v.rows * v.relations)], say: v.scene === 0 ? after ? "灰色は、もう確かめた親です。" : "同じ親でも、行ごとに探します。図は1つ目の外部キー。" : after ? `1行を読む間に、${v.relations} 個の外部キーを調べます。` : `この走査を ${v.relations} 回くり返します。` };
    },
    note: "覚える親は65,536件まで。超えたら忘れて、覚え直す。"
  });

  add("列の読み方を型ごとに1回だけ作る", {
    knobs: [{ id: "types", label: "行の型", min: 1, max: 4, value: 2, unit: "種類" }, { id: "columns", label: "読む列", min: 1, max: 4, value: 3, unit: "列" }, { id: "times", label: "同じ列を読む回数", min: 1, max: 50, value: 10 }],
    sides: ["読むたびに作る", "型と列ごとに残す"],
    why: "列の名前から読み方を調べ、部品を組み立てる手間は、値を読む手間よりずっと重いです。型と列ごとに1回だけ作れば、2回目からは呼ぶだけです。詰まりは、組み立てから、値を読む所へ移ります。1回しか読まない列では、残しても得をしません。",
    draw: (v, after) => {
      const cache = new Map(), rounds = v.times;
      let builds = 0;
      for (let n = 0; n < rounds; n++) for (let t = 0; t < v.types; t++) for (let c = 0; c < v.columns; c++) { const key = `${t}/${c}`; if (!after || !cache.has(key)) { builds++; cache.set(key, 1); } }
      return { boxes: range(v.types, (t) => ({ title: ["注文", "顧客", "商品", "集計の結果"][t], chips: range(v.columns, (c) => [["番号", "名前", "金額", "日付"][c], after ? "use" : "waste"]) })), bars: [count("部品を組み立てる", builds), count("値を読む", rounds * v.types * v.columns, "回", "メモリ待ち")], say: after ? "青い列の部品は残っています。" : "使った部品は、毎回捨てます。" };
    },
    note: "生成したコードがある行は、組み立てずにそのコードを使う。"
  });

  add("作業表をまず小さくメモリに", {
    knobs: [{ id: "rows", label: "入れる行", min: 1, max: 20000, value: 500, log: true }, { id: "size", label: "1行の大きさ", min: 16, max: 1024, value: 64, step: 16, unit: "B" }, { id: "budget", label: "問い合わせのメモリ", min: 1, max: 64, value: 2, unit: "MB" }],
    sides: ["初めからファイル", "メモリに置き、1行ごとに予約", "メモリに置き、まとめて予約（今）"],
    why: "小さい作業表なら、ファイルを作らずに終わります。予約は4 KB以上まとめて増やすので、1行ごとの予約も消えます。使うのは、メモリの上限の3分の1までです。そこを超えると、置いた行をファイルへ移します。そのときは、メモリに入れた手間の分だけ損をします。",
    intro: ["問い合わせの途中の行を、作業表に入れます。メモリを使うには、先に「この量を使う」と予約します。初めからファイルに書くか、メモリに入れるか、予約をどうまとめるかを比べます。"],
    marks: [["free", "まだ予約していない所"], ["other", "予約したが、まだ使っていない所"], ["used", "入れた行"]],
    draw: (v, after, side) => {
      const limit = v.budget * 1048576 / 3, bytes = v.size * 2, rows = Math.round(v.rows), whole = rows * bytes, scale = Math.max(1, Math.min(limit, whole * 2 + 4096), whole / 2) / 256, room = Math.ceil(Math.min(limit, whole * 2 + 4096) / scale), files = Math.ceil(whole / scale) + 1;
      const run = film(), bunch = Math.max(1, Math.ceil(rows / 200));
      let reserved = 0, used = 0, resizes = 0, memory = 0, file = 0, held = 0, news = 0;
      const show = (cost, say, stop) => { const a = used / scale, b = reserved / scale, c = file * bytes / scale; run.step(cost, () => ({ groups: [pile(room, [1, a], [4, b - a]), pile(files, [1, c])], say }), stop); };
      for (let r = 0; r < rows; r++) {
        if (side === 0 || file) file++;
        else {
          const need = used + bytes;
          if (need > reserved && need > limit) { file = memory + 1; reserved = used = 0; show(Math.max(1, memory), `上限の3分の1に届きました。${num(memory)}行をファイルへ移します。`); }
          else {
            if (need > reserved) { resizes++; news++; reserved = side === 1 ? need : Math.min(limit, Math.max(need + 4096, Math.min(reserved * 2, reserved + 1048576))); }
            used = need; memory++;
          }
        }
        if (++held === bunch || r === rows - 1) { show(held, file ? `${num(r + 1)}行目まで、ファイルに書きました。` : `${num(r + 1)}行目まで、メモリに入れました。予約は ${num(reserved / 1024)} KBです。`, news); held = 0; news = 0; }
      }
      return { places: run.places(["メモリ（使ってよい所まで）", "ファイル"], [room, files], 32, "予約し直した所（高さは回数）"), bars: [count("ファイルに書く行", file, "行", "ディスク"), count("メモリに入れる行", memory, "行", "メモリ待ち"), count("予約し直す", resizes, "回", "割り当て"), { label: "最後の予約", value: reserved / 1024, text: `${num(reserved / 1024)} KB`, kind: "割り当て" }], say: side === 0 ? "1行だけでも、ファイルの用意が要ります。" : file ? "上限に届いたので、全部の行をファイルへ移しました。" : side === 1 ? "行を入れるたびに、予約を直します。" : "余裕を持って予約します。" };
    },
    verdict: (v, a, b, c) => c.bars[0].value ? "大きい表では、結局ファイルに書きます。先にメモリへ入れた分は余分です。" : `ファイルを使わずに済みます。予約は ${b.bars[2].text} から ${c.bars[2].text} に減ります。`,
    note: "並びは倍に伸びるので、1行を2行分と数える。"
  });

  add("型付きの復号と使い回し(04)", {
    knobs: [{ id: "rows", label: "読む行", min: 1, max: 24, value: 10, unit: "行" }, { id: "columns", label: "列", min: 1, max: 20, value: 8, unit: "列" }],
    sides: ["行ごとに部品を作る", "型ごとに1つ持つ"],
    why: "保存したバイトを行に戻す部品を、型ごとに1つだけ作って使い回します。値の型も先に決まっているので、値を箱に入れません。毎行の割り当てと型の調べ直しが消えます。1行だけなら、部品は1回作るので差が小さくなります。残る詰まりは、バイトを読む所です。",
    draw: (v, after) => ({
      lanes: [{ name: "読む人", tasks: [...(after ? [{ name: "部品を作る", kind: "割り当て", ms: 1.5 }] : []), ...range(v.rows, (i) => [...(after ? [] : [{ name: "部品を作る", kind: "割り当て", ms: 1.5 }, { name: "型を調べて箱に入れる", ms: v.columns * 0.12 }]), { name: `行${i + 1}を読む`, kind: "メモリ待ち", ms: v.columns * 0.15 }]).flat()] }],
      say: after ? "2行目からは、読むだけです。" : "使い捨ての部品と箱が、行の数だけ出ます。"
    })
  });

  add("入れ子の型付き復号", {
    knobs: [{ id: "depth", label: "入れ子の深さ", min: 0, max: 4, value: 2, unit: "段" }, { id: "fields", label: "1段の値", min: 1, max: 6, value: 3, unit: "個" }, { id: "rows", label: "行", min: 1, max: 1000, value: 100, log: true }],
    sides: ["入れ子は汎用の部品で読む", "入れ子も型を決めて読む"],
    why: "外側だけ型を決めても、中の行を汎用で読むと、値ごとに箱を作ります。中まで型を決めると、バイトからその場所へ直接書けます。箱作りの詰まりが消え、残りは値を読む手間だけです。入れ子がなければ、外側はもう型付きなので差はありません。",
    draw: (v, after) => {
      let boxes = 0, reads = 0;
      const read = (level) => { for (let f = 0; f < v.fields; f++) { reads++; if (level > 0 && !after) boxes++; } if (level > 0 && !after) boxes++; if (level < v.depth) read(level + 1); };
      for (let r = 0; r < v.rows; r++) read(0);
      return { boxes: range(v.depth + 1, (d) => ({ title: ["注文", "届け先", "住所", "地図", "座標"][d], chips: range(v.fields, (f) => [`値${f + 1}`, d && !after ? "waste" : "use"]) })), bars: [count("作る箱", boxes, "個", "割り当て"), count("値を読む", reads, "回", "メモリ待ち")], say: v.depth === 0 ? "入れ子がないので、同じ読み方です。" : after ? "中の値も、箱に入れずに読みます。" : "だいだい色の値は、箱に入れてから中の行へ移します。" };
    }
  });

  add("索引の参照とコピーの削減(05)", {
    knobs: [{ id: "mode", label: "取引", options: ["読むだけ", "書くこともある"] }, { id: "reads", label: "読む回数", min: 1, max: 2048, value: 256, log: true }],
    sides: ["読んだ行をもう一度写す", "読んだ行をそのまま渡す"],
    steps: 4,
    why: "保存したバイトから行を作った時点で、その行はもう保存場所と別の物です。読むだけの取引なら、もう一度写す必要がありません。2つ目の行の割り当てと写しが消えます。残る詰まりは、索引を引く手間と、バイトを行に戻す手間です。書く取引では、写しが安全のために要ります。",
    draw: (v, after) => {
      const copy = !after || v.mode === 1, stages = [["索引", "場所を引く"], ["保存場所", "バイト"], ["戻した行", "新しい行"], ...(copy ? [["写し", "同じ中身"]] : []), ["利用者", "受け取る"]], at = Math.min(v.step + 1, stages.length - 1);
      return { boxes: stages.map(([title, chip], i) => ({ title, chips: [[chip, title === "写し" ? "waste" : i <= at ? "use" : "off"]], on: i === at })), bars: [count("作る行", v.reads * (copy ? 2 : 1), "個", "割り当て"), count("索引を引く", v.reads, "回", "メモリ待ち")], say: after && v.mode ? "書く取引では、前と同じように写します。" : copy ? "同じ中身の行が2つできます。" : "戻した行が、そのまま答えになります。" };
    },
    note: "測った値は、前の保存の部品（Tsavorite）を使った版の物。"
  });

  add("毎行の関数の部品を作らない(04a)", {
    knobs: [{ id: "rows", label: "列挙する行", min: 0, max: 5000, value: 1000, step: 50, unit: "行" }],
    sides: ["行ごとに関数を渡す", "直接呼ぶ"],
    why: "行ごとに関数の部品を作ると、部品の数だけ割り当てが出て、後片付けも増えます。直接呼べば部品は要りません。測った結果では割り当ては減りましたが、これだけで速くなるとは確かめられていません。時間の詰まりは、行を読む所に残ります。",
    draw: (v, after) => {
      let parts = 0, reads = 0;
      const read = (row) => { reads++; return row; }, through = (f) => f();
      for (let r = 0; r < v.rows; r++) if (after) read(r); else { parts++; through(() => read(r)); }
      return { code: after ? "while (列挙.MoveNext())\n  yield return 列挙.Current;" : "while (守る(() => 列挙.MoveNext()))\n  yield return 守る(() => 列挙.Current);", bars: [count("部品を作る行", parts, "行", "割り当て"), count("読む行", reads, "行", "メモリ待ち")], say: after ? "読む行の数は同じです。" : "() => の所で、毎行新しい部品ができます。" };
    },
    verdict: () => "割り当ては減ります。速さへの効果は未判定です。"
  });

  add("取引の番人を構造体に(04b)", {
    knobs: [{ id: "rows", label: "読む行", min: 1, max: 48, value: 24, unit: "行" }, { id: "pass", label: "渡し方", options: ["具体的な型のまま", "共通の型に入れて渡す"] }],
    sides: ["番人はクラス", "番人は構造体"],
    why: "番人は「取引がまだ使えるか」を確かめ、読む間だけ入口を守る小さな部品です。構造体にすると、番人をその場に置けて、割り当てが要りません。ただし共通の型に入れて渡すと箱ができ、割り当てが戻ります。これだけで速くなるとは確かめられていません。",
    draw: (v, after) => {
      const heap = !after || v.pass === 1;
      return { cells: { columns: 12, items: range(v.rows, () => heap ? [after ? "箱" : "番人", "waste"] : ["", "off"]) }, bars: [count("番人の割り当て", heap ? v.rows : 0, "個", "割り当て"), count("入口を守る", v.rows)], say: heap ? after ? "構造体でも、共通の型にすると箱に入ります。" : "マスは、片付けが要る部品です。" : "守る回数は同じで、片付ける部品だけがなくなります。" };
    },
    verdict: () => "割り当ての違いです。これだけの速さの効果は未判定です。"
  });

  add("具体的な型の列挙を保つ(04c)", {
    knobs: [{ id: "wraps", label: "包みの数", min: 0, max: 5, value: 3, unit: "枚" }, { id: "rows", label: "行", min: 1, max: 1000, value: 100, log: true }, { id: "hide", label: "途中の型", options: ["全部見えている", "1か所だけ見えない"] }],
    sides: ["包みを重ねる", "型を保って1本にする"],
    why: "列挙を共通の型で包むと、1行ごとに全部の包みを通ります。どの型か決まっていれば、包みの中身を1本のループに溶かせます。包みを通る呼び出しと、包みの割り当てが減ります。型が見えない所は溶かせません。残る詰まりは、一番下の読み取りです。",
    draw: (v, after) => {
      const left = after ? Math.min(v.wraps, v.hide) : v.wraps;
      let calls = 0;
      const base = function* () { for (let r = 0; r < v.rows; r++) yield r; }, wrap = function* (source) { for (const x of source) { calls++; yield x; } };
      let rows = base();
      for (let i = 0; i < left; i++) rows = wrap(rows);
      for (const _ of rows);
      return { boxes: [...range(left, (i) => ({ title: `包み${i + 1}`, chips: [["1行ずつ通す", "waste"]] })), { title: "表の列挙", chips: [["行を読む", "use"]], on: true }], bars: [count("包みを通る", calls), count("包みを作る", left, "個", "割り当て")], say: v.wraps === 0 ? "初めから包みがないので、同じです。" : after ? left ? "型が見えない包みは残ります。" : "包みは全部なくなりました。" : "上の包みから順に、下の行を取りに行きます。" };
    },
    verdict: () => "これだけの時間は、まだ分けて測っていません。"
  });

  add("ビューの展開(31)と文字列の保護(31a)", {
    knobs: [{ id: "part", label: "見る物", options: ["ビューの展開（31）", "文字列の保護（31a）"] }, { id: "keep", label: "条件に合う行", min: 0, max: 100, value: 20, step: 5, unit: "%" }],
    sides: ["前", "後"],
    why: "ビューを広げると、外側の条件とビューの中の選択を1本のループにできます。捨てる行の部品を作らず、詰まりは表の読み取りへ移ります。31a は別の話です。型の名前と同じつづりの文字列まで書き換えていた誤りを直しました。答えを正しくする修正で、速くする物ではありません。",
    draw: (v, after) => {
      const names = ["Customers", "Suppliers"];
      if (v.part === 1) return { code: after ? `kind = "Customers"\nfrom global::DB.Customers` : `kind = "global::DB.Customers"\nfrom global::DB.Customers`, boxes: names.map((n) => ({ title: n, chips: [after ? [n, "use"] : [`global::DB.${n}`, "waste"]] })), bars: [count("正しい文字列", after ? 2 : 0, "個", "その他")], say: after ? "型の名前だけを書き換え、文字列には触りません。" : "行の数は合っていても、値が間違っていました。" };
      const rows = range(200, (i) => (i * 37) % 100);
      let made = 0;
      if (after) for (const r of rows) { if (r < v.keep) made++; } else rows.map((r) => (made++, r)).filter((r) => r < v.keep);
      return { code: after ? "foreach (var row in 表)\n  if (条件(row))\n    yield return 選ぶ(row);" : "foreach (var item in ビュー.実行())\n  if (条件(item))\n    yield return item;", bars: [count("読む行", rows.length, "行", "ディスク"), count("作るビューの行", made, "行", "割り当て")], say: after ? "条件に合う行だけを作ります。" : "条件に合わない行も、ビューが先に作ります。" };
    },
    verdict: (v, a, b) => v.part ? "速さではなく、答えが変わります。" : `ビューの行を作る数は、${a.bars[1].text} から ${b.bars[1].text} になります。`
  });

  add("カタログだけを根拠に結合を消す(30)", {
    knobs: [{ id: "orphans", label: "親のいない注文", min: 0, max: 6, value: 2, unit: "件" }, { id: "rows", label: "注文", min: 6, max: 24, value: 12, unit: "件" }],
    sides: ["結合する（今）", "カタログを信じて省く（却下）"],
    why: "採りませんでした。外部キーが本当に守られていれば、顧客の列を使わない結合は省けます。でもカタログに「外部キーがある」と書いてあるだけでは、今読んでいる行が守っているとは証明できません。守られていない行があると、速くなる代わりに答えが変わります。",
    draw: (v, after) => {
      const customers = new Set(range(5)), orders = range(v.rows, (i) => ({ id: i, customer: i < v.orphans ? 90 + i : i % 5 }));
      let lookups = 0;
      const result = after ? orders : orders.filter((o) => (lookups++, customers.has(o.customer))), wrong = result.filter((o) => !customers.has(o.customer)).length;
      return { cells: { columns: 6, items: orders.map((o) => [`注文${o.id}`, !customers.has(o.customer) ? after ? "waste" : "off" : "use"]) }, rows: [["注文", v.rows], ...(after ? [] : [["顧客と結合", "引く", lookups, result.length, { drop: true }]]), ["結果", result.length]], bars: [count("顧客を引く", lookups), count("結果の行", result.length, "行", "その他"), count("余分に返した行", wrong, "行", "その他")], say: after ? wrong ? "だいだい色の注文は、本当は結果に出てはいけません。" : "今回は同じ答えです。でも、いつも同じだとは証明できません。" : "親がいない注文は、結合で消えます。" };
    },
    verdict: (v, a, b) => b.bars[2].value ? "省くと、答えが間違います。" : "答えは同じですが、それを前もって確かめる方法がありません。",
    note: "同じ時点の行が外部キーを守っていると保証できる方式は、別の候補として残る。"
  });
})();
