// これからの案の図。まだ作っていない物なので、why には見込みと、確かめていないことを書く。
(() => {
  "use strict";
  const { add } = window.OptimizationFigures;
  const range = (n, f = (i) => i) => Array.from({ length: n }, (_, i) => f(i));
  const sum = (list) => list.reduce((a, b) => a + b, 0);
  const task = (name, kind, ms, id, after) => ({ name, kind, ms, ...(id ? { id } : {}), ...(after ? { after } : {}) });
  const many = (n) => Math.round(n).toLocaleString("ja");
  const bar = (label, value, unit, kind = "計算") => ({ label, value, text: `${Number.isInteger(value) || value >= 100 ? many(value) : value.toFixed(1)}${unit ? ` ${unit}` : ""}`, kind });
  /** いつも同じ並びになる乱数。0以上1未満。 */
  const random = (seed) => () => (seed = (seed * 1103515245 + 12345) % 2147483648) / 2147483648;
  const shuffle = (n, seed) => {
    const list = range(n), next = random(seed);
    for (let i = n - 1; i > 0; i--) { const j = Math.floor(next() * (i + 1)); [list[i], list[j]] = [list[j], list[i]]; }
    return list;
  };
  /** 1つの図に、番号ごとの絵を入れる。cases は [番号と名前, 絵を作る関数]。 */
  const group = (name, cases, spec) => add(name, { ...spec, knobs: [{ id: "which", label: "手法", options: cases.map(([title]) => title) }, ...spec.knobs], draw: (v, after, side) => cases[v.which][1](v, after, side) });

  add("02b 復号を先に行う働き手", {
    knobs: [{ id: "decode", label: "値へ戻す時間", min: 1, max: 20, value: 6 }, { id: "use", label: "使う時間", min: 1, max: 20, value: 5 }, { id: "pass", label: "渡す手間", min: 0, max: 6, step: 0.5, value: 1 }, { id: "cores", label: "使えるコア", options: ["2つ", "1つ"] }],
    sides: ["1人で全部", "戻す人と使う人"],
    why: "値へ戻す仕事を別のコアへ移せば、使う仕事と重ねられる見込みです。戻す仕事が軽いと、渡す手間と知らせる手間のほうが大きくなります。コアが空いていないと、重なりません。先に戻した行が使われずに終わるむだも、確かめる必要があります。",
    draw: (v, after) => {
      const n = 6;
      if (!after || v.cores) return { lanes: [{ name: after ? "1つのコアを2人で使う" : "読む人", tasks: range(n, (i) => [task("戻す", "計算", v.decode), ...(after ? [task("渡す", "その他", v.pass)] : []), task("使う", "計算", v.use)]).flat() }], say: after ? "コアが1つなので、渡す手間だけが増えます。" : "戻し終わるまで、使えません。" };
      return { lanes: [{ name: "戻す人", tasks: range(n, (i) => [task(`${i + 1}を戻す`, "計算", v.decode), task("渡す", "その他", v.pass, `d${i}`)]).flat() }, { name: "使う人", tasks: range(n, (i) => task(`${i + 1}を使う`, "計算", v.use, null, [`d${i}`])) }], say: "使っている間に、次の行が値になります。" };
    }
  });

  add("02d 同じページの要求をまとめる", {
    knobs: [{ id: "same", label: "同じページを読む人", min: 1, max: 5, value: 3, unit: "人" }, { id: "gap", label: "後の人が来る間隔", min: 0, max: 15, value: 2 }, { id: "read", label: "1ページを読む時間", min: 2, max: 16, value: 8 }],
    sides: ["それぞれが頼む", "読みかけに相乗り"],
    why: "ほかの人が同じページを読んでいる途中なら、それを待てば、もう1回読まずに済む見込みです。ディスクは1回だけ動きます。読みかけの一覧を調べる手間が、全員に少し増えます。来る間隔が長く、読み終わった後に来るなら、相乗りの相手がいません。いまある仕組みと重ならない作りにできるかは、まだ確かめていません。",
    draw: (v, after) => {
      const people = range(5, (i) => ({ id: i, page: i < v.same ? 0 : i, at: i * v.gap })), disk = [], lanes = [], open = new Map();
      let free = 0;
      for (const p of people) {
        const shared = after ? open.get(p.page) : undefined, came = p.at + (after ? 0.4 : 0);
        let id = `r${p.id}`;
        if (shared && shared.end > came) id = shared.id;
        else { const end = Math.max(free, came) + v.read; disk.push(task(`ページ${p.page + 1}`, "ディスク", v.read, id, [`c${p.id}`])); free = end; open.set(p.page, { id, end }); }
        lanes.push({ name: `人${p.id + 1}（ページ${p.page + 1}）`, tasks: [task("来るまで", "その他", p.at), ...(after ? [task("一覧を見る", "計算", 0.4, `c${p.id}`)] : [task("頼む", "その他", 0, `c${p.id}`)]), task("使う", "計算", 2, null, [id])] });
      }
      return { lanes: [{ name: "ディスク", tasks: disk }, ...lanes], bars: [bar("ディスクを読む回数", disk.length, "回", "ディスク")], say: after ? "読みかけのページがあれば、終わるのを一緒に待ちます。" : "同じページでも、人の数だけ読みます。" };
    }
  });

  group("02f・02h・02i・02k 先読みの距離", [
    ["02f 何行先まで読むか", (v, after) => {
      const n = 10, d = after ? v.ahead : 1, cells = range(n + d, (i) => (i < n ? [`${i + 1}`, i >= 1 && i <= d ? "use" : i ? "" : "now"] : [`${i + 1}`, "waste"]));
      return { title: `${d}行先`, lanes: [{ name: "使う人", tasks: range(n, (i) => task(`${i + 1}`, "計算", v.work, `u${i}`, [`r${i}`])) }, ...range(d, (k) => ({ name: `先読み${k + 1}`, tasks: range(n + d).filter((i) => i % d === k).map((i) => task(`${i + 1}`, "ディスク", 8, `r${i}`, i >= d ? [`u${i - d}`] : undefined)) }))], cells: { columns: 16, items: cells }, bars: [bar("使わなかった先読み", d, "行", "ディスク")], say: `最後に、${d} 行分の先読みが余ります。だいだい色のマスは、使わない行です。` };
    }],
    ["02h 何行おきに合図するか", (v, after) => {
      const line = 64, wide = Math.round(16 * v.work / 2 / 8) * 8 || 8, step = after ? Math.max(1, Math.floor(line / wide)) : 1, rows = 32, lines = new Set(range(rows, (i) => Math.floor(i * wide / line))), asked = new Set(range(Math.ceil(rows / step), (i) => Math.floor((i * step + v.ahead) * wide / line)));
      return { title: after ? "行の幅に合わせる" : "毎行合図する", cells: { columns: 16, items: range(rows, (i) => [i + 1, i === v.ahead ? "use" : i % step === 0 ? "now" : ""]) }, bars: [bar("合図の回数", Math.ceil(rows / step), "回", "その他"), bar("行があるキャッシュの列", lines.size, "本", "メモリ待ち"), bar("使わずに余る列", [...asked].filter((x) => !lines.has(x)).length, "本", "メモリ待ち")], say: `行の幅は ${wide} B。${wide < line ? `64 B の1列に ${Math.floor(line / wide)} 行が入ります。` : "1行が1列以上なので、毎行の合図が要ります。"}太い枠の行で合図します。青は、1行目で呼ぶ行です。` };
    }],
    ["02i 何バイト先まで読むか", (v, after) => {
      const next = random(5), sizes = range(24, () => (next() < 0.25 ? 4 + v.work : 1)), limit = v.ahead * 3;
      const window = (i) => { let end = i, bytes = 0; while (end < 24 && (after ? bytes + sizes[end] <= limit || end === i : end < i + v.ahead)) bytes += sizes[end++]; return { end, bytes }; }, all = range(24, window), now = all[0];
      return { title: after ? `${limit} KiB 先まで` : `${v.ahead}行先まで`, cells: { columns: 12, items: sizes.map((s, i) => [`${s}K`, i < now.end ? (s > 1 ? "now" : "use") : "off"]) }, bars: [bar("いちばん多く持つ量", Math.max(...all.map((w) => w.bytes)), "KiB", "割り当て"), bar("いちばん少ないときに持つ行", Math.min(...all.slice(0, 24 - v.ahead).map((w, i) => w.end - i)), "行", "ディスク")], say: after ? "長い行が続くと、行の数を減らして量を守ります。" : "行の数だけで決めると、長い行が続いたときに量が増えます。" };
    }],
    ["02k 計算の重さで変える", (v, after) => {
      const n = 12, heavy = (i) => i < 6, cost = (i) => (heavy(i) ? v.work * 3 : v.work * 0.4), ahead = (i) => (after ? Math.max(1, Math.min(6, Math.ceil(8 / cost(i)))) : v.ahead), slots = after ? 6 : v.ahead, reads = range(slots, () => []);
      range(n).forEach((i) => { const d = ahead(i); reads[i % slots].push(task(`${i + 1}`, "ディスク", 8, `r${i}`, i >= d ? [`u${i - d}`] : undefined)); });
      return { title: after ? "計算に合わせて変える" : `いつも${v.ahead}行先`, lanes: [{ name: "使う人（前半は重く、後半は軽い）", tasks: range(n, (i) => task(`${i + 1}`, "計算", cost(i) + (after ? 0.2 : 0), `u${i}`, [`r${i}`])) }, ...reads.map((tasks, k) => ({ name: `先読み${k + 1}`, tasks }))], bars: [bar("先に持つ行の合計", sum(range(n, ahead)), "行分", "割り当て")], say: after ? "軽い所では遠くまで、重い所では近くだけ読みます。数える手間が少し増えます。" : "重い所でも、同じだけ先に持ちます。" };
    }]
  ], {
    knobs: [{ id: "ahead", label: "先に読む距離", min: 1, max: 6, value: 3, unit: "行" }, { id: "work", label: "1行の重さ", min: 1, max: 10, value: 2 }],
    why: "近すぎると間に合わず、遠すぎると使わない物まで読みます。ちょうど良い距離は、行の幅、読む速さ、計算の重さで変わるので、合わせれば待ちが減る見込みです。重い計算では、近い先読みで足ります。1件先だけの方式は試して見送りました。何行も先の場所を早く知れるかは、これから確かめます。"
  });

  group("02l・02n 同期か非同期か、待ち方", [
    ["02l 同期と非同期の境目", (v, _, side) => {
      const n = 8, use = (p) => task(`${p + 1}`, "計算", v.work, `u${p}`, [`r${side === 1 ? p >> 2 : p}`]);
      if (side === 2) return { title: "重ねて読む", lanes: [...range(2, (k) => ({ name: `枠${k + 1}`, tasks: range(n).filter((p) => p % 2 === k).flatMap((p) => [task("受け渡し", "その他", 1.5, null, p > 1 ? [`u${p - 2}`] : undefined), task(`${p + 1}`, "ディスク", v.read, `r${p}`)]) })), { name: "使う人", tasks: range(n, use) }], bars: [bar("受け渡しの回数", n, "回", "その他")], say: "使っている間に読みます。1回ごとに、受け渡しの手間がかかります。" };
      const tasks = side ? range(2, (g) => [task("4ページを読む", "ディスク", v.read * 2.2, `r${g}`), ...range(4, (k) => use(g * 4 + k))]).flat() : range(n, (p) => [task("読む", "ディスク", v.read, `r${p}`), use(p)]).flat();
      return { title: side ? "まとめて読んで待つ" : "1ページずつ待つ", lanes: [{ name: "読む人", tasks }], bars: [bar("受け渡しの回数", 0, "回", "その他")], say: side ? "読む回数は減りますが、読む間は計算が止まります。" : "手間は少ないですが、毎回止まります。" };
    }],
    ["02n 終わりの待ち方", (v, _, side) => {
      const n = 4, wake = 3, spin = 3, tasks = [], sleeps = side === 1 || side === 2 && v.read > spin, disk = [];
      for (let i = 0; i < n; i++) {
        const busy = side === 0 ? v.read : side === 2 ? Math.min(v.read, spin) : 0;
        tasks.push(task("頼む", "その他", 0.2, `q${i}`));
        disk.push(task(`${i + 1}`, "ディスク", v.read, `r${i}`, [`q${i}`]));
        if (busy) tasks.push(task("見張る", "計算", busy));
        if (sleeps) tasks.push(task("起こされる", "その他", wake, null, [`r${i}`]));
        tasks.push(task("使う", "計算", v.work, null, [`r${i}`]));
      }
      const watch = n * (side === 0 ? v.read : side === 2 ? Math.min(v.read, spin) : 0);
      return { title: ["ずっと見張る", "眠って知らせを待つ", "少し見張ってから眠る"][side], lanes: [{ name: "使う人", tasks }, { name: "ディスク", tasks: disk }], bars: [bar("見張りに使う CPU", watch), bar("ほかの人へ譲れる時間", sleeps ? n * v.read - watch : 0)], say: ["すぐ気付けますが、待つ間も CPU を使います。", "CPU を譲れますが、起きる手間がかかります。", "短い読み取りなら起きる手間がなく、長ければ譲ります。"][side] };
    }]
  ], {
    knobs: [{ id: "read", label: "読み取りの時間", min: 1, max: 20, value: 8 }, { id: "work", label: "使う時間", min: 1, max: 20, value: 5 }],
    sides: ["方式1", "方式2", "方式3"],
    why: "速いドライブで短い読み取りなら、そのまま待つほうが手間が少ない見込みです。長い読み取りなら、裏で進めて、CPU をほかの仕事へ譲るほうが得です。境目は、読む時間、使う時間、枠の数で変わります。まとめて読む効果と、重ねて読む効果は、分けて測る必要があります。まだ測っていません。",
    verdict: (v) => (v.which && v.read <= 3 ? "読み取りが短いので、眠ると起きる手間のほうが目立ちます。" : "")
  });

  group("03 追記リスト・並べ替えの順番先読み", [
    ["追記リストを読み返す", (v, after) => {
      const n = v.runs * 2, d = after ? 2 : 1;
      return { title: after ? "次のページを先に読む" : "1ページずつ読む", lanes: [{ name: "ファイル", tasks: range(n, (p) => task(`${p + 1}`, "ディスク", v.read, `r${p}`, p >= d ? [`u${p - d}`] : undefined)) }, { name: "使う人", tasks: range(n, (p) => task(`${p + 1}`, "計算", 5, `u${p}`, [`r${p}`])) }], bars: [bar("読むための枠", d, "ページ", "割り当て"), bar("途中でやめたときにむだになるページ", d - 1, "枚", "ディスク")], say: "書いた順に読むので、次のページが必ず分かります。" };
    }],
    ["並べ替えの束を合わせる", (v, after) => {
      const each = 3, total = v.runs * each, order = shuffle(total, 41).map((x) => x % v.runs), seen = new Array(v.runs).fill(0), pages = order.map((r) => [r, seen[r]++]), fit = v.runs * (after ? 2 : 1) <= 12, ahead = after && fit;
      const disk = [], main = [], slot = new Map();
      pages.forEach(([r, k], i) => { if (ahead) { disk.push([r, k, slot.get(r)]); main.push(task(`束${r + 1}`, "計算", 3, `u${i}`, [`r${r}-${k}`])); slot.set(r, `u${i}`); } else main.push(task("読む", "ディスク", v.read), task(`束${r + 1}`, "計算", 3)); });
      return { title: ahead ? "束ごとに次を読んでおく" : after ? "枠が足りず、先読みしない" : "空になったら読む", lanes: [{ name: "合わせる人", tasks: main }, ...(ahead ? [{ name: "先読み", tasks: disk.map(([r, k, from]) => task(`束${r + 1}`, "ディスク", v.read, `r${r}-${k}`, from ? [from] : undefined)) }] : [])], bars: [bar("読むための枠", v.runs * (ahead ? 2 : 1), "ページ", "割り当て")], say: ahead ? "1ページを使い始めたら、同じ束の次のページを頼みます。" : after ? "枠は12ページまでの例です。束が多いと、2枚ずつ持てません。" : "どの束が先に空になるかは、合わせるまで分かりません。" };
    }]
  ], {
    knobs: [{ id: "read", label: "1ページを読む時間", min: 1, max: 20, value: 7 }, { id: "runs", label: "束の数（リストでは長さ）", min: 2, max: 10, value: 4 }],
    why: "あふれた行は、書いた順に読み返します。次に読むページが決まっているので、先読みが外れにくい見込みです。並べ替えでは、束ごとに枠が2つ要るので、束が多いとメモリが足りません。途中でやめる問い合わせでは、先に読んだぶんがむだになります。順番に読むログの先読みはすでにあり、それと比べて確かめます。"
  });

  group("13a〜13f 確保の仕方", [
    ["13a 通常のヒープか使い回しか", (v, _, side) => { const n = v.times, size = v.rows * 16, real = 2 ** Math.ceil(Math.log2(size)); return { title: ["毎回確保する", "共有の置き場から借りる", "1つを持ち続ける"][side], bars: [bar("新しく確保する量", side === 0 ? n * size : side === 1 ? real : size, "B", "割り当て"), bar("借りる・返す回数", side === 1 ? n * 2 : 0, "回"), bar("使わない間も持つ量", side === 0 ? 0 : side === 1 ? real : size, "B", "割り当て")], say: ["使い終わるたびに、ごみになります。", "大きさは2の何乗かに切り上がります。返し忘れと、二重に返す誤りに注意します。", "借りる手間はありませんが、終わるまで放しません。"][side] }; }],
    ["13b 管理下のメモリか管理外か", (v, _, side) => ({ title: ["行ごとの物", "構造体の配列", "管理外のメモリ"][side], bars: [bar("GC がたどる物", side === 0 ? v.rows + 1 : side === 1 ? 1 : 0, "個", "割り当て"), bar("使う大きさ", v.rows * (side === 0 ? 40 : 16) + (side === 1 ? 24 : 0), "B", "割り当て"), bar("自分で返す回数", side === 2 ? v.times : 0, "回")], boxes: [{ title: "返すのは", on: true, chips: [side === 2 ? ["自分。忘れると漏れる", "waste"] : ["GC", "use"]] }], say: ["1行ごとに物を作ります。", "1つの大きな配列に、行を並べます。", "GC からは見えません。文字列などの参照は、入れられません。"][side] })],
    ["13c 平均・中央値・分位点で見積もる", (v, _, side) => {
      const next = random(19), counts = range(20, () => Math.max(1, Math.round(v.rows * (0.2 + 0.5 * next()) * (next() < 0.15 ? 5 : 1)))), sorted = [...counts].sort((a, b) => a - b), guess = [Math.ceil(sum(counts) / 20), sorted[10], sorted[18]][side];
      let copied = 0, idle = 0;
      for (const n of counts) { let size = guess; while (size < n) { copied += size; size *= 2; } idle += size - n; }
      return { title: ["平均から始める", "中央値から始める", "9割が収まる値から始める"][side], cells: { columns: 10, items: counts.map((n) => [n, n > guess ? "waste" : "use"]) }, bars: [bar("初めの大きさ", guess, "行", "割り当て"), bar("広げて写す行", copied * v.times, "行"), bar("空いたままの場所", idle * v.times, "行分", "割り当て")], say: "20回分の行の数の例です。だいだい色の回は、途中で広げました。" };
    }],
    ["13d 広げる倍率・分けた置き場", (v, _, side) => {
      let size = 8, copied = 0, peak = 8, count = 1;
      if (side === 2) { count = Math.ceil(v.rows / 64); size = count * 64; peak = size; } else while (size < v.rows) { const bigger = Math.ceil(size * (side ? 2 : 1.5)); copied += size; peak = Math.max(peak, size + bigger); size = bigger; count++; }
      return { title: ["1.5倍に広げる", "2倍に広げる", "64行ずつ継ぎ足す"][side], bars: [bar("写す行", copied * v.times, "行"), bar("同時に持つ最大", peak, "行分", "割り当て"), bar("余る場所", size - v.rows, "行分", "割り当て"), bar("読むときの継ぎ目", side === 2 ? count - 1 : 0, "か所", "メモリ待ち")], say: side === 2 ? "写しませんが、行を番号で探すときに、どの塊かを計算します。" : "広げる間は、古い置き場と新しい置き場の両方を持ちます。" };
    }],
    ["13e 0で埋めるのを省く", (v, _, side) => { const room = 2 ** Math.ceil(Math.log2(v.rows * 16)), filled = [room, v.rows * 16, 0][side] * v.times; return { title: ["全部を0で埋める", "使う分だけ埋める", "埋めない"][side], cells: { columns: 16, items: range(32, (i) => (i < 32 * v.rows * 16 / room ? ["行", "use"] : side === 0 ? ["0", "waste"] : [side ? "前" : "", "off"])) }, bars: [bar("0を書く量", filled, "B")], say: ["行を書く前に、置き場の全体へ0を書きます。", "使わない後ろには、前の値が残ります。", "すべての場所を必ず書いてから読む、と証明できるときだけ使えます。参照が残る型では、できません。"][side] }; }],
    ["13f GC に合わせた置き場", (v, _, side) => { const bytes = v.rows * 16, large = bytes >= 85000, parts = Math.ceil(bytes / 65536); return { title: ["1つの配列を毎回作る", "64 KiB ずつに分ける", "動かない置き場に1つ"][side], boxes: [{ title: "若い世代", on: side === 1 || !side && !large, chips: side === 1 ? [[`${parts}個`, "use"]] : !side && !large ? [["1個", "use"]] : [] }, { title: "大きい物の置き場（85,000 B から）", on: !side && large, chips: !side && large ? [["すべての世代の回収で片付く", "waste"]] : [] }, { title: "動かない置き場", on: side === 2, chips: side === 2 ? [["終わるまで残る", "now"]] : [] }], bars: [bar("大きい物の置き場へ入れる量", !side && large ? bytes * v.times : 0, "B", "割り当て"), bar("ずっと残る量", side === 2 ? bytes : 0, "B", "割り当て"), bar("作る配列", side === 1 ? parts * v.times : side ? 1 : v.times, "個", "割り当て")], say: [large ? "大きい配列を作り続けると、重い回収が増えます。" : "小さいので、若い世代で軽く片付きます。", "分ければ、若い世代に入ります。継ぎ目の計算が増えます。", "ディスクの読み書きに渡しても、動かされません。1つを使い続けるときだけ向きます。"][side] }; }]
  ], {
    knobs: [{ id: "rows", label: "行の数（1行16 B）", min: 8, max: 20000, value: 1000, log: true, unit: "行" }, { id: "times", label: "同じ処理の回数", min: 1, max: 1000, value: 100, log: true, unit: "回" }],
    sides: ["方式1", "方式2", "方式3"],
    why: "確保、写し、0埋め、回収は、行の計算とは別の手間です。行の数と使う回数に合わせて置き方を選べば、その手間が減る見込みです。1回しか使わないなら、使い回しの得はありません。持ち続けるメモリも増えます。見積もりは、上限の証明ではないので、広げる道は残します。どれも、まだ測っていません。"
  });

  {
    const left = [2, 5, 7, 7, 11, 13], right = [1, 2, 3, 5, 7, 8, 9, 11];
    add("16c 完全外部結合の主キー探索", {
      knobs: [{ id: "right", label: "右の表の行", min: 2, max: 8, value: 8, unit: "行" }, { id: "null", label: "左の行", options: ["主キーがある", "半分は空（NULL）"] }],
      steps: left.length + 1,
      sides: ["2回の結合に分ける", "一致に印を付ける"],
      why: "完全外部結合は、両側の相手のない行も出します。すでにある主キーの索引で右を探し、当たった行に印を付ければ、最後に印のない行を出すだけで済む見込みです。別の索引も、逆向きの結合も要りません。右がとても大きいと、最後に右を全部読む手間が残ります。同じ時点の表を読んでいることの確認と、印のメモリの確認が要ります。",
      draw: (v, after) => {
        const keys = v.null ? left.map((k, i) => (i % 2 ? null : k)) : left, rows = right.slice(0, v.right), done = keys.slice(0, v.step + 1), hit = new Set(done.filter((k) => rows.includes(k))), end = v.step === left.length;
        const out = [...done.map((k) => [`${k ?? "空"}–${rows.includes(k) ? k : "なし"}`, rows.includes(k) ? "use" : "head"]), ...(end ? rows.filter((r) => !hit.has(r)).map((r) => [`なし–${r}`, "now"]) : [])], probes = done.filter((k) => k !== null).length;
        return {
          boxes: [{ title: "左の表", chips: keys.map((k, i) => [k ?? "空", i === v.step ? "now" : i < v.step ? "off" : ""]) }, { title: "右の表（主キー順）", chips: rows.map((r) => [r, hit.has(r) && after ? "use" : end ? "now" : ""]) }, { title: "出した行（左–右）", on: true, chips: out }],
          bars: [bar("探す回数", probes + (end && !after ? rows.length : 0), "回"), bar("作る索引", after ? 0 : left.length, "行分", "割り当て"), bar("印のメモリ", after ? Math.ceil(rows.length / 8) : 0, "B", "割り当て")],
          say: end ? (after ? "印のない右の行を、最後に出します。" : "右から左を探し直し、相手のない行を出します。左の索引も作ります。") : `左の ${done.at(-1) ?? "空の行"} を、右の主キーで探します。`
        };
      }
    });
  }

  {
    const play = (v) => {
      const next = random(29), pick = (n) => range(n, () => 1 + Math.floor(next() * 12)), l = pick(8), r = pick(v.right), L = [...l].sort((a, b) => a - b), R = [...r].sort((a, b) => a - b), log = [], wide = Math.log2(8) * 8 + Math.ceil(v.right * Math.log2(v.right));
      let i = 0, j = 0, compares = 0, pairs = 0;
      while (i < L.length && j < R.length) {
        compares++;
        if (L[i] === R[j]) { let e = j; while (R[e] === L[i]) { e++; pairs++; } log.push({ i, j, end: e, compares, pairs, text: `${L[i]} が同じなので、組にします。` }); i++; }
        else if (L[i] < R[j]) { log.push({ i, j, end: j, compares, pairs, text: `${L[i]} のほうが小さいので、左を進めます。` }); i++; }
        else { log.push({ i, j, end: j, compares, pairs, text: `${R[j]} のほうが小さいので、右を進めます。` }); j++; }
      }
      return { l, r, L, R, log, wide };
    };
    add("20a 並べて合わせる結合", {
      knobs: [{ id: "right", label: "右の行", min: 4, max: 16, value: 10, unit: "行" }, { id: "sorted", label: "両側の並び", options: ["もうキー順", "ばらばら"] }],
      steps: (v) => play(v).log.length,
      sides: ["ハッシュで合わせる", "並べて合わせる"],
      why: "両側がキー順なら、2つの指を先へ進めるだけで組が見つかる見込みです。索引を作らず、メモリも少しで済み、結果もキー順です。並んでいないと、先に並べ替える手間が大きくなります。同じキーが両側に多いときの戻り方と、予算を超えた並べ替えは、これから確かめます。",
      draw: (v, after) => {
        const p = play(v), at = p.log[Math.min(v.step, p.log.length - 1)];
        if (after) return { boxes: [{ title: "左（キー順）", chips: p.L.map((k, i) => [k, i === at.i ? "now" : i < at.i ? "off" : ""]) }, { title: "右（キー順）", chips: p.R.map((k, j) => [k, j >= at.j && j < Math.max(at.end, at.j + 1) ? "now" : j < at.j ? "off" : ""]) }], bars: [bar("並べ替える手間", v.sorted ? p.wide : 0), bar("比べた回数", at.compares, "回"), bar("持つ行", v.sorted ? 8 + v.right : 2, "行分", "割り当て")], say: at.text };
        const done = Math.min(v.step + 1, 8), key = p.l[done - 1];
        return { boxes: [{ title: "左（来た順）", chips: p.l.map((k, i) => [k, i === done - 1 ? "now" : i < done ? "off" : ""]) }, { title: "右の索引", chips: [...new Set(p.r)].map((k) => [`${k} ×${p.r.filter((x) => x === k).length}`, k === key ? "now" : ""]) }], bars: [bar("並べ替える手間", 0), bar("比べた回数", v.right + done, "回"), bar("持つ行", v.right, "行分", "割り当て")], say: `右の ${v.right} 行で索引を作ってから、左の ${key} を探します。` };
      },
      verdict: (v) => (v.sorted ? "並べ替えの手間があるので、結果の順番も要るときだけ見込みがあります。" : "")
    });
  }

  group("23b・23d・23e 参照と並び", [
    ["23b 索引が持つ行を指す", (v, after) => ({ title: after ? "索引の中の行を借りる" : "行を写して持つ", boxes: [{ title: "外の索引", on: after, chips: range(4, (i) => [`行${i + 1}`, after ? "use" : ""]) }, { title: "結合の表", on: !after, chips: range(4, (i) => (after ? [`→行${i + 1}`, "now"] : [`行${i + 1}の写し`, "waste"])) }], bars: [bar("新しく持つ量", 4 * (after ? 8 : v.columns * 8), "B", "割り当て"), bar("たどる回数", after ? 4 * v.uses : 0, "回", "メモリ待ち")], say: after ? "借りている間は、索引を動かしたり消したりできません。" : "索引と同じ行を、もう1組持ちます。" })],
    ["23d 途中で平らにする", (v, after) => ({ title: after ? "2段目で平らにする" : "最後まで参照でたどる", boxes: after ? [{ title: "4段目", on: true, chips: [["→3段目", "now"]] }, { title: "3段目", chips: [["→2段目の写し", "now"]] }, { title: "2段目", chips: [[`${v.columns}列の写し`, "use"]] }, { title: "1段目と元の行", chips: [["手放せる", "off"]] }] : [...range(4, (i) => ({ title: `${4 - i}段目`, on: i === 0, chips: [[i < 3 ? `→${3 - i}段目` : "→元の行", "now"]] })), { title: "元の行", chips: [["16列を残す", "waste"]] }], bars: [bar("たどる回数", (after ? 2 : 4) * v.uses, "回", "メモリ待ち"), bar("途中で写す量", after ? v.columns * 8 : 0, "B"), bar("残る量", after ? v.columns * 8 : 16 * 8, "B", "割り当て")], say: after ? "要る列を途中で1回だけ写し、そこから前を手放します。" : "1つ読むために、4つの参照をたどります。" })],
    ["23e 行ごとの並びか列ごとの並びか", (v, after) => {
      const rows = 8, columns = 8, need = Math.min(columns, v.columns), hop = v.uses > 10, touched = new Set(), items = range(rows * columns, (i) => { const r = after ? i % rows : Math.floor(i / columns), c = after ? Math.floor(i / rows) : i % columns, used = c < need && (!hop || r === 3); if (used) touched.add(i >> 3); return [`${r + 1}${"ABCDEFGH"[c]}`, used ? "use" : "off"]; });
      return { title: after ? "列ごとに並べる" : "行ごとに並べる", cells: { columns, items: items.map(([n, c], i) => [n, c === "off" && touched.has(i >> 3) ? "waste" : c]) }, bars: [bar("読むキャッシュの列", touched.size, "本", "メモリ待ち"), bar("写し直す値", after ? rows * columns : 0, "個")], say: `横1列が、一度に読まれる64 B です。${hop ? "使う回数が11回から上は、1行だけを離れて探す例です。" : "使う回数が10回までは、全部の行を順に読む例です。"}` };
    }]
  ], {
    knobs: [{ id: "columns", label: "使う列", min: 1, max: 16, value: 2, unit: "列" }, { id: "uses", label: "使う回数", min: 1, max: 20, value: 5, unit: "回" }],
    why: "索引が持つ行を借りれば写しが減り、途中で平らにすれば、たどる回数が減る見込みです。列ごとに並べると、少ない列を続けて読むときに、むだな列を読まずに済みます。1行だけを離れて探すときは、列ごとの並びが損です。借りた行の期限と、並べ直す手間は、まだ確かめていません。"
  });

  add("24 行の番号だけ持つ", {
    knobs: [{ id: "keep", label: "後の条件で残る行", min: 0, max: 100, value: 10, unit: "%" }, { id: "wide", label: "行の幅", min: 16, max: 512, step: 16, value: 128, unit: "B" }, { id: "place", label: "元の行", options: ["メモリにある", "ファイルにある"] }],
    sides: ["行を全部持つ", "番号だけ持つ"],
    why: "途中の結果に番号だけを持てば、持つ量と写す量が減る見込みです。最後まで残った行だけを読み直します。多くが残るなら、ほとんどを読み直すので損です。元の行がファイルにあると、離れた読み取りになります。読み直すときに同じ版が見えることも、確かめる必要があります。",
    draw: (v, after) => {
      const rows = 40, alive = new Set(shuffle(rows, 23).slice(0, Math.round(rows * v.keep / 100))), again = after ? alive.size : 0, pages = v.place ? new Set([...alive].map((r) => r >> 2)).size : 0;
      return { cells: { columns: 10, items: range(rows, (r) => (alive.has(r) ? [r + 1, after ? "now" : "use"] : [r + 1, after ? "off" : "waste"])) }, bars: [bar("途中で持つ量", rows * (after ? 8 : v.wide), "B", "割り当て"), bar("読み直す行", again, "行", "メモリ待ち"), bar("読み直すページ", after ? pages : 0, "枚", "ディスク")], say: after ? "色のマスだけを、最後に読み直します。" : "だいだい色のマスは、写したのに捨てる行です。" };
    },
    verdict: (v) => (v.wide <= 16 ? "行が細いので、番号だけにしても、あまり減りません。" : v.keep > 60 ? "多くの行を読み直すので、得が小さくなります。" : "")
  });

  group("25a・25b 融合と分割の選択", [
    ["25a まとめるか分けるか", (v, after) => {
      const room = 6, need = v.stages * 2, spill = Math.max(0, need - room), loops = after ? Math.ceil(need / room) : 1, middle = after ? (loops - 1) * v.rows : 0;
      return { title: after ? "あふれる前に分ける" : "全部を1つにまとめる", boxes: range(loops, (k) => ({ title: `ループ${k + 1}`, on: true, chips: range(after ? Math.min(3, v.stages - k * 3) : v.stages, (s) => [`処理${k * 3 + s + 1}`, !after && s >= 3 ? "waste" : "use"]) })), bars: [bar("CPU の手元に入らない値", after ? 0 : spill, "個", "メモリ待ち"), bar("メモリへ出し入れする回数", after ? 0 : spill * 2 * v.rows, "回", "メモリ待ち"), bar("途中の値を書いて読む回数", middle * 2, "回", "メモリ待ち")], say: after ? `CPU の手元に置ける値を${room}個とした例です。3つの処理ごとに分けます。` : "途中の行を作りませんが、値が増えると手元に入りません。" };
    }],
    ["25b キャッシュに収まる途中の行", (v, after) => {
      const cache = 32768, wide = 128, small = 16, big = v.rows * wide, thin = v.rows * small, fits = (n) => n <= cache, miss = (n) => Math.ceil(n / 64), first = miss(big), again = (after ? thin : big);
      return { title: after ? "細い行を作ってから使う" : "広い行を何度も読む", bars: [bar("1回目に読むキャッシュの列", first, "本", "メモリ待ち"), bar("2回目から読み直す列", fits(again) ? 0 : (v.stages - 1) * miss(again), "本", "メモリ待ち"), bar("写す量", after ? thin : 0, "B")], boxes: [{ title: `近いキャッシュ（${many(cache)} B）`, on: fits(again), chips: [[`${many(again)} B`, fits(again) ? "use" : "waste"]] }], say: fits(again) ? "2回目からは、キャッシュの中で済みます。" : "入りきらず、処理のたびにメモリから読み直します。" };
    }]
  ], {
    knobs: [{ id: "rows", label: "行の数", min: 50, max: 10000, value: 1000, log: true, unit: "行" }, { id: "stages", label: "処理の数", min: 1, max: 9, value: 5, unit: "個" }],
    why: "ループをまとめると、途中の行を作らずに済みます。まとめすぎると、CPU の手元やキャッシュに入らなくなり、分けたほうが得になる見込みです。処理が少ないか、行が初めからキャッシュに入るなら、分ける手間が損です。境目は機械で変わるので、測って決める必要があります。"
  });

  add("28 相関副問い合わせの使い回し", {
    knobs: [{ id: "kinds", label: "客の種類", min: 1, max: 12, value: 3, unit: "人" }, { id: "room", label: "覚える答え", min: 1, max: 12, value: 6, unit: "個" }, { id: "inside", label: "中の問い合わせ", options: ["いつも同じ答え", "呼ぶたびに変わる"] }],
    steps: 12,
    sides: ["外側の行ごとに数える", "同じ客は1回だけ"],
    lead: "外側の行の値を使う中の問い合わせ（相関副問い合わせ）で、同じキーの答えを覚える",
    why: "外側の行の値を使う中の問い合わせは、行ごとに動きます。同じ値なら答えも同じなので、覚えれば1回で済む見込みです。値がどれも違うと、覚える手間だけが増えます。呼ぶたびに答えが変わる関数や、例外が出る式では使えません。同じ時点の表を読むことと、覚える量の上限も確かめる必要があります。",
    draw: (v, after) => {
      const next = random(37), trace = range(12, () => Math.floor(next() * v.kinds)), usable = after && !v.inside, kept = [], ran = [];
      for (const c of trace.slice(0, v.step + 1)) { const at = kept.indexOf(c); if (at >= 0) kept.push(kept.splice(at, 1)[0]); if (!usable || at < 0) { ran.push(true); if (usable) { kept.push(c); if (kept.length > v.room) kept.shift(); } } else ran.push(false); }
      const runs = ran.filter(Boolean).length;
      return { code: "customersOfOrders.Select(o => orders.Where(x => x.CustomerId == o.CustomerId).Sum(x => x.Total))", cells: { columns: 12, items: trace.map((c, i) => [`客${c + 1}`, i > v.step ? "off" : ran[i] ? "waste" : "use"]) }, boxes: usable ? [{ title: "覚えた答え", on: true, chips: kept.map((c) => `客${c + 1}`) }] : undefined, rows: ((now) => (usable ? [["外側の行", now], ["覚えた答え", "探す", now, runs], ["中の計算", "動かす", runs, runs], ["結果", now, { from: ["中の計算", ["覚えた答え", now - runs]] }]] : [["外側の行", now], ["中の計算", "動かす", runs, now], ["結果", now]]))(v.step + 1), bars: [bar("中の問い合わせを動かす回数", runs, "回"), bar("読む注文（1回20行の例）", runs * 20, "行", "メモリ待ち")], say: after && v.inside ? "答えが変わるので、覚えられません。" : ran.at(-1) ? `客${trace[v.step] + 1} の合計を数えます。` : `客${trace[v.step] + 1} の合計は、もう覚えています。` };
    }
  });

  group("30a・30b 共通式の除去・集計の簡略化", [
    ["30a 同じ式を1回だけ計算する", (v, after) => {
      const same = v.count, runs = after && !v.risk ? 1 : same;
      return { title: after ? "先に1回だけ計算する" : "出てくるたびに計算する", code: after && !v.risk ? `var 税込 = x.Price * (1 + Rate(x.Kind));\nreturn (${range(same, () => "税込").join(", ")});` : `return (${range(same, () => "x.Price * (1 + Rate(x.Kind))").join(",\n        ")});`, bars: [bar("関数を呼ぶ回数（100行）", runs * 100, "回"), bar("手元に持ち続ける値", after && !v.risk ? 1 : 0, "個", "メモリ待ち")], say: after && v.risk ? "呼ぶたびに値が変わるかもしれないので、まとめられません。" : `同じ式が ${same} か所にあります。` };
    }],
    ["30b 0件か1件なら集計を省く", (v, after) => {
      const rows = Math.max(0, v.count - 1), proved = after && !v.risk && rows <= 1;
      return { title: after ? "主キーで1件までと分かる" : "いつもの集計", code: proved ? "x.Amount ?? 0   // 1件までなら、その値が合計" : "group.Sum(x => x.Amount)", boxes: [{ title: "入力の行", chips: range(rows, (i) => [`${(i + 1) * 10}`, proved ? "use" : ""]) }, { title: "合計", on: true, chips: [[range(rows, (i) => (i + 1) * 10).reduce((a, b) => a + b, 0), "use"]] }], bars: [bar("集計の表に入れる回数", proved ? 0 : rows, "回"), bar("集計の表を作る回数", proved ? 0 : 1, "回", "割り当て")], say: proved ? "値をそのまま返します。0件のときの答えも、同じになるようにします。" : after ? (v.risk ? "結合で行が増えるかもしれないので、省けません。" : "2件以上あるので、省けません。") : "1件しかなくても、集計の表を作ります。" };
    }]
  ], {
    knobs: [{ id: "count", label: "同じ式の数（30b は行の数＋1）", min: 1, max: 5, value: 2 }, { id: "risk", label: "証明", options: ["できる", "できない"] }],
    why: "同じ答えになる計算を1回にまとめ、1件しかない集計はそのまま値を返せば、仕事が減る見込みです。同じ答えだと証明できない式は、まとめられません。平均や過去の件数は、証明になりません。空のときの答え、型、あふれたときの例外も、同じにする必要があります。まだ作っていません。",
    verdict: (v) => (v.which === 0 && v.count === 1 ? "1か所しかないので、まとめても減りません。" : "")
  });

  group("32b・32g・32h・32i 測定の節約", [
    ["32b キャッシュの段を調べる", (v, after) => {
      const levels = [[48, "近い"], [2048, "中間"], [v.span * 1024, "遠い"]], points = range(16, (i) => 2 ** (i + 2)), near = (k) => levels.some(([size]) => k >= size / 2 && k <= size * 2), used = points.filter((k) => !after || near(k));
      return { title: after ? "段の境目だけ測る" : "どの大きさも測る", cells: { columns: 8, items: points.map((k) => [k < 1024 ? `${k}K` : `${k / 1024}M`, used.includes(k) ? (near(k) ? "use" : "waste") : "off"]) }, boxes: after ? levels.map(([size, n]) => ({ title: `${n}キャッシュ`, chips: [size < 1024 ? `${size} KiB` : `${size / 1024} MiB`] })) : undefined, bars: [bar("測る点", used.length * v.kinds, "点", "その他")], say: after ? "構成の情報から、性能が変わる大きさを先に知ります。" : "機械のことを調べず、全部を測ります。" };
    }],
    ["32g 行数の統計で範囲を絞る", (v, after) => {
      const middle = Math.min(15, Math.round(v.span / 4)), picked = range(16).filter((i) => !after || Math.abs(i - middle) <= 2 || i === 15);
      return { title: after ? "よく来る行数だけ測る" : "1行から最大まで測る", cells: { columns: 16, items: range(16, (i) => [2 ** i < 1000 ? 2 ** i : `${Math.round(2 ** i / 1000)}千`, picked.includes(i) ? (Math.abs(i - middle) <= 2 ? "use" : "now") : "off"]) }, bars: [bar("測る点", picked.length * v.kinds, "点", "その他")], say: after ? "中央の値の近くと、予算の境目になる最大を測ります。まれな行数の結果は、分かりません。" : "めったに来ない行数も、同じだけ測ります。" };
    }],
    ["32h 逆転する境目を詰める", (v, after) => {
      const cross = 6 + v.span * 0.8, faster = (x) => x < cross, tested = [];
      if (after) { let lo = 0, hi = 63; tested.push(lo, hi); while (hi - lo > 1) { const m = lo + hi >> 1; tested.push(m); if (faster(m)) lo = m; else hi = m; } } else tested.push(...range(64));
      return { title: after ? "変わった間だけ詰める" : "同じ間隔で測る", cells: { columns: 16, items: range(64, (i) => [tested.includes(i) ? (faster(i) ? "甲" : "乙") : "", tested.includes(i) ? (faster(i) ? "use" : "now") : "off"]) }, bars: [bar("測る点", tested.length * v.kinds, "点", "その他")], say: `甲と乙の勝ちが入れ替わる所を探します。${after ? "境目が2つあると、片方を見落とします。" : ""}` };
    }],
    ["32i 似た型で結果を分け合う", (v, after) => {
      const all = range(v.kinds * 2, (i) => [["int 2列", "long 1列", "string 1列"][i % 3], i % 3 === 2 ? "参照" : "8 B", i % 2 ? "照合" : "走査"]), keys = new Map();
      for (const [name, size, way] of all) { const key = after ? `${name}・${way}` : keys.size + name; keys.set(key, [...(keys.get(key) ?? []), size]); }
      return { title: after ? "並びと使い方が同じなら共有" : "型ごとに測る", boxes: [...keys].slice(0, 12).map(([key, list]) => ({ title: key.replace(/^\d+/, ""), on: list.length > 1, chips: list.map((s) => [s, list.length > 1 ? "use" : ""]) })), bars: [bar("測る点", keys.size * v.span, "点", "その他")], say: after ? "同じ8 B でも、int 2列と long 1列は分けます。比べ方が違うからです。" : "同じ形の型も、別々に測ります。" };
    }]
  ], {
    knobs: [{ id: "span", label: "範囲の広さ", min: 8, max: 64, step: 4, value: 32 }, { id: "kinds", label: "比べる型と方式", min: 1, max: 12, value: 4, unit: "組" }],
    why: "全部を測ると、測る時間が長くなり、機械や版が変わるたびにやり直しです。性能が変わる所と、よく使う所だけを測れば、短く済む見込みです。省いた所に別の境目があると、遅い方式を選びます。どこまで省いてよいかは、全部を測った結果と比べて確かめる必要があります。"
  });

  {
    const parts = [["列を減らす", []], ["結合を並べる", [0]], ["索引を選ぶ", [1]], ["先読み", [2]], ["並べ替えを省く", [2]], ["件数だけ数える", [0]]];
    const reach = (from) => { const seen = new Set([from]); for (let more = true; more;) { more = false; parts.forEach(([, needs], i) => { if (!seen.has(i) && needs.some((n) => seen.has(n))) { seen.add(i); more = true; } }); } return seen; };
    group("33b・33f・37b 依存の管理と遅くなった検出", [
      ["33b 前提と、両立しない組を記録する", (v, after) => {
        const clash = [["並べ替えを省く", "順番を変える並列"], ["行を写さない", "先に置き場を返す"], ["件数だけ数える", "行を返す先読み"]], pairs = clash.slice(0, 1 + v.change % 3), bad = after ? 0 : pairs.length;
        return { title: after ? "記録を見て組み合わせる" : "1つずつ良い物を選ぶ", boxes: pairs.map(([a, b]) => ({ title: "選んだ組", on: after, chips: [[a, "use"], [b, after ? "off" : "waste"]] })), bars: [bar("両立しない組", bad, "組", "その他"), bar("組を調べる回数", after ? pairs.length * v.times : 0, "回", "その他")], say: after ? "両立しない相手は、外します。" : "片方の前提を、もう片方が壊します。" };
      }],
      ["33f 遅くなったことを見つける", (v, after) => {
        const next = random(v.times), noise = 6 + v.change * 3, history = range(12, (i) => 100 + (next() - 0.5) * noise + (i >= 8 ? 12 : 0) + (i === 4 ? 25 : 0)), base = history.slice(0, 8).sort((a, b) => a - b), middle = (base[3] + base[4]) / 2, limit = after ? middle + noise * 0.6 : 0;
        const marks = history.map((x, i) => (after ? i >= 8 && history.slice(8, i + 1).every((y) => y > limit) && i >= 9 : i > 0 && x > history[i - 1] * 1.05));
        return { title: after ? "同じ条件の履歴と比べる" : "1つ前の値と比べる", cells: { columns: 12, items: history.map((x, i) => [Math.round(x), marks[i] ? (i >= 8 ? "use" : "waste") : ""]) }, bars: [bar("間違った知らせ", marks.filter((m, i) => m && i < 8).length, "回", "その他"), bar("遅くなった後の知らせ", marks.filter((m, i) => m && i >= 8).length, "回", "その他")], say: `9回目から遅くなる作り話の値です。${after ? "続けて外れたときだけ知らせます。ばらつきが大きいと、見逃します。" : "1回だけの揺れにも反応します。"}` };
      }],
      ["37b どれをやり直すか", (v, after) => {
        const from = v.change % parts.length, hit = reach(from), redo = after ? hit : new Set(parts.map((_, i) => i));
        return { title: after ? "つながる物だけやり直す" : "全部をやり直す", boxes: parts.map(([name, needs], i) => ({ title: name, on: i === from, chips: [...needs.map((n) => `前提: ${parts[n][0]}`), ...(redo.has(i) ? [["やり直す", hit.has(i) ? "use" : "waste"]] : [["そのまま", "off"]])] })), bars: [bar("やり直す仕事", redo.size * v.times, "回")], say: `「${parts[from][0]}」が変わりました。` };
      }]
    ], {
      knobs: [{ id: "change", label: "変わった物・揺れの大きさ", min: 0, max: 5, value: 2 }, { id: "times", label: "作り直す回数", min: 1, max: 20, value: 5, unit: "回" }],
      why: "最適化には、前提になる物と、両立しない物があります。それを記録すれば、変わった所だけをやり直せる見込みです。遅くなったことは、同じ条件の履歴と比べて見つけます。根元が変わると、結局ほとんどをやり直します。揺れが大きいと、見つけるのも遅れます。記録の漏れをどう防ぐかは、まだ決まっていません。"
    });
  }

  {
    const names = ["売上", "明細", "客", "商品"];
    /** 0が速いドライブ、1が遅いドライブ。同時に使う2つが同じ所にあると、重なるぶん余計にかかる。 */
    const price = (places, sizes, v) => sum(places.map((d, i) => sizes[i] * (d ? v.gap : 1))) + (places[0] === places[1] ? (sizes[0] + sizes[1]) * v.together / 50 : 0);
    const show = (places, sizes, marks = []) => [0, 1].map((d) => ({ title: d ? "遅いドライブ" : "速いドライブ", on: !d, chips: places.flatMap((p, i) => (p === d ? [[`${names[i]} ${sizes[i]}`, marks.includes(i) ? "now" : ""]] : [])) }));
    const sizes = [30, 26, 14, 8], room = 60;
    const fits = (places) => sum(places.map((d, i) => (d ? 0 : sizes[i]))) <= room;
    const all = range(16, (n) => names.map((_, i) => n >> i & 1)).filter(fits);
    const cost = (places, v) => price(places, sizes, v);
    /** 1つ動かす、または2つを入れ替えるだけで、良くなる間は進む。 */
    const walk = (start, v, swap) => { let now = start, tried = 0; for (;;) { const next = all.filter((p) => { const moved = p.flatMap((d, i) => (d !== now[i] ? [i] : [])); return moved.length === 1 || swap && moved.length === 2 && p[moved[0]] !== p[moved[1]]; }); tried += next.length; const best = next.reduce((a, b) => (cost(b, v) < cost(a, v) - 1e-9 ? b : a), now); if (best === now) return { places: now, tried }; now = best; } };
    const result = (places, v) => bar("読む時間の目安", cost(places, v), "", "ディスク");
    group("34b・34c・34e・34f・34g・34l 配置の自動化", [
      ["34b 初めに分けて置く", (v, after) => { const places = after ? [0, 1, 0, 0] : [0, 0, 1, 1]; return { title: after ? "同時に使いそうな物を分ける" : "作った順に置く", boxes: show(places, sizes, after ? [0, 1] : []), bars: [result(places, v)], say: after ? "使う回数はまだ分からないので、表の形から仮に決めます。" : "先に作った表から、速い側を埋めます。" }; }],
      ["34c 初めの場所に頼らず置き直す", (v, after) => { const start = [1, 1, 0, 0], end = after ? all.reduce((a, b) => (cost(b, v) < cost(a, v) ? b : a)) : start; return { title: after ? "いまの場所を忘れて選ぶ" : "いまの場所を正しいとする", boxes: show(end, sizes, end.flatMap((d, i) => (d !== start[i] ? [i] : []))), bars: [result(end, v), bar("移す量", sum(end.map((d, i) => (d !== start[i] ? sizes[i] : 0))), "GB", "ディスク")], say: after ? "遅い所にあって時間がかかる表を、よく使う表と取り違えません。色の表を移します。" : "遅い側の売上と明細は、そのままです。" }; }],
      ["34e 2つの表を入れ替える", (v, after) => { const start = [1, 0, 0, 0], r = walk(start, v, after); return { title: after ? "入れ替えも試す" : "1つずつ動かす", boxes: show(r.places, sizes, r.places.flatMap((d, i) => (d !== start[i] ? [i] : []))), bars: [result(r.places, v), bar("試した置き方", r.tried, "通り", "その他"), bar("売上と明細を同じ所に置くと増える待ち", (sizes[0] + sizes[1]) * v.together / 50, "", "ディスク")], say: `速い側は ${room} GB まで。売上は、そのままでは入りません。${after ? "明細などと入れ替えれば入ります。" : ""}` }; }],
      ["34f いくつもの表をまとめて動かす", (v, after) => { const near = walk([1, 0, 1, 1], v, false), best = after ? all.reduce((a, b) => (cost(b, v) < cost(a, v) ? b : a)) : near.places; return { title: after ? "組み合わせで選ぶ" : "1つずつ良くする", boxes: show(best, sizes), bars: [result(best, v), bar("試した置き方", after ? all.length : near.tried, "通り", "その他")], say: after ? `${all.length} 通りを全部比べます。表が増えると、2倍ずつ増えるので、候補を絞る必要があります。` : "途中で良くならなくなると、そこで止まります。" }; }],
      ["34g 表ごとにメモリの量を決める", (v, after) => {
        const need = [100, 20 + v.together, 10, 5], room = 40;
        let left = room;
        const part = after ? names.map(() => 0) : names.map(() => room / 4);
        if (after) for (const i of range(4).sort((a, b) => need[b] / sizes[b] - need[a] / sizes[a])) { part[i] = Math.min(sizes[i], left); left -= part[i]; }
        const miss = names.map((_, i) => need[i] * Math.max(0, 1 - part[i] / sizes[i]));
        return { title: after ? "効く表から配る" : "同じ量ずつ配る", boxes: names.map((n, i) => ({ title: n, on: part[i] > 0, chips: [`${sizes[i]}のうち${part[i]}`] })), bars: [bar("ディスクで読む量", sum(miss), "", "ディスク"), bar("読む時間の目安", sum(miss) * v.gap, "", "ディスク")], say: "メモリは全部で40です。表を移さなくても、配り方だけで読み取りが変わります。" };
      }],
      ["34l 同時に使う表の関係を持つ", (v, after) => { const links = [["売上", "明細", v.together], ["売上", "客", Math.round(v.together / 4)], ["客", "商品", 3]], seen = after ? links.filter((l) => l[2] >= 10) : range(4).flatMap((i) => range(4).filter((j) => j > i).map((j) => [names[i], names[j], links.find((l) => l[0] === names[i] && l[1] === names[j])?.[2] ?? 0])); return { title: after ? "強い組だけ残す" : "全部の組を持つ", boxes: seen.map(([a, b, n]) => ({ title: `${a} と ${b}`, on: n >= 30, chips: [[`同時に ${n}%`, n >= 30 ? "use" : n >= 10 ? "" : "off"]] })), bars: [bar("覚える組", seen.length, "組", "その他"), bar("分ければ減る待ち", sum(seen.map((l) => l[2])) * (v.gap + 1) / 4, "", "ディスク")], say: after ? "弱い関係は捨てます。同じ問い合わせに出るだけの組と、本当に同時に読む組は、分けて数えます。" : "表が増えると、組の数が大きく増えます。" }; }]
    ], {
      knobs: [{ id: "gap", label: "ドライブの速さの差", min: 1, max: 8, value: 3, unit: "倍" }, { id: "together", label: "売上と明細を同時に読む割合", min: 0, max: 100, value: 60, unit: "%" }],
      why: "速いドライブの空きは限られます。使う回数と、同時に使う組を見て置けば、待ちが減る見込みです。1つずつ動かすだけでは、入れ替えないと届かない良い置き方を見落とします。候補を全部比べると、表が増えたときに間に合いません。移す手間と、見積もりのもとになる記録は、まだ確かめていません。"
    });
  }

  {
    const data = (v) => { const next = random(43); return range(60, (i) => { const city = next() < v.skew / 100 ? 0 : 1 + Math.floor(next() * 5); return { id: i, city, zip: next() < 0.9 ? city : Math.floor(next() * 6), price: Math.floor(next() ** (1 + v.skew / 40) * 100), empty: next() < 0.1 }; }); };
    const cities = ["東京", "大阪", "京都", "札幌", "福岡", "那覇"];
    const quantile = (list, p) => [...list].sort((a, b) => a - b)[Math.min(list.length - 1, Math.floor(list.length * p))];
    const keysOf = (rows, get) => { const all = new Map(); for (const r of rows) all.set(get(r), (all.get(get(r)) ?? 0) + 1); return all; };
    const guess = (label, value, real) => [bar(label, value, "行"), bar("本当の行", real, "行"), bar("外れの大きさ", Math.abs(value - real), "行", "その他")];
    const updates = (v) => { const next = random(47), hot = Math.max(1, Math.round(60 - v.skew * 0.55)); return range(v.changes, () => Math.floor(next() * hot)); };
    group("36・36a〜36o 必要な統計だけ集める", [
      ["36 要る統計だけを調べる", (v, after) => { const columns = ["番号", "市", "郵便", "値段", "備考", "作成日", "更新日", "担当"], need = ["市", "値段"], used = after ? need : columns; return { title: after ? "問い合わせが使う列だけ" : "全部の列", boxes: columns.map((c) => ({ title: c, on: used.includes(c), chips: used.includes(c) ? [[need.includes(c) ? "使う" : "使わない", need.includes(c) ? "use" : "waste"]] : [], empty: "集めない" })), bars: [bar("更新で直す統計", used.length * v.changes, "回"), bar("偏りを調べて残す値", used.length * (4 + Math.round(v.skew / 20)), "個", "割り当て")], say: "ビューと関数の式から、方式を決めるのに使う列を先に調べます。" }; }],
      ["36a 条件の種類で集める物を変える", (v, after) => { const kinds = [["市 = 東京", "件数"], ["値段 > @x", "分布の表"], ["備考 IS NULL", "空の数"], ["SELECT だけの列", "集めない"]], rows = data(v), sizes = { "件数": 1, "分布の表": 10, "空の数": 1, "集めない": 0 }; return { title: after ? "条件に合う物だけ" : "どの列にも分布の表", boxes: kinds.map(([c, s]) => ({ title: c, on: after && s !== "集めない", chips: [after ? [s, s === "集めない" ? "off" : "use"] : ["分布の表", s === "分布の表" ? "use" : "waste"]] })), bars: [bar("覚える値", after ? sum(kinds.map(([, s]) => sizes[s])) : 40, "個", "割り当て"), bar("更新で直す統計", (after ? 3 : 4) * v.changes, "回"), bar("東京の行", rows.filter((r) => !r.city).length, "行")], say: after ? "等しい、範囲、空では、要る統計が違います。" : "結果に出すだけの列にも、同じ統計を作ります。" }; }],
      ["36b 決まった条件の件数を持つ", (v, after) => { const rows = data(v), real = rows.filter((r) => !r.city && r.price > 50).length, avg = rows.filter((r) => !r.city).length * rows.filter((r) => r.price > 50).length / 60; return { title: after ? "条件の件数を直接持つ" : "列ごとの割合をかける", code: "Where(x => x.City == \"東京\" && x.Price > 50)   // 値はいつも同じ", bars: [...guess("見積もり", after ? real : Math.round(avg), real), bar("更新で条件を調べる回数", after ? v.changes * 2 : 0, "回")], say: after ? "更新の前と後の行で条件を調べ、件数を1つ増減します。" : "2つの割合をかけた予想です。" }; }],
      ["36c 分布の表を持つ", (v, after) => { const rows = data(v), at = 70, real = rows.filter((r) => r.price >= at).length, bins = range(10, (b) => rows.filter((r) => Math.floor(r.price / 10) === b).length); return { title: after ? "10に分けて数える" : "最小と最大だけ", code: `Where(x => x.Price >= @x)   // いまは ${at}`, boxes: after ? bins.map((n, b) => ({ title: `${b * 10}〜`, on: b * 10 >= at, chips: [[`${n}行`, b * 10 >= at ? "use" : ""]] })) : [{ title: "最小〜最大", chips: ["0〜100"] }], bars: [...guess("見積もり", after ? sum(bins.slice(at / 10)) : Math.round(60 * 0.3), real), bar("更新で直す区切り", after ? v.changes * 2 : 0, "回")], say: after ? "値が偏っていても、区切りごとの数から見積もれます。" : "値が平らに散らばっている、とみなします。" }; }],
      ["36d 列の組で数える", (v, after) => { const rows = data(v), a = rows.filter((r) => r.city === 0).length, b = rows.filter((r) => r.zip === 0).length, real = rows.filter((r) => r.city === 0 && r.zip === 0).length, pairs = new Set(rows.map((r) => `${r.city}-${r.zip}`)).size; return { title: after ? "市と郵便の組で数える" : "別々の割合をかける", code: "Where(x => x.City == \"東京\" && x.Zip == \"100\")", bars: [...guess("見積もり", after ? real : Math.round(a * b / 60), real), bar("覚える数", after ? pairs : 12, "個", "割り当て"), bar("更新で直す数", v.changes * 2, "回")], say: after ? "郵便番号は市で決まるので、組で数えると合います。" : "関係のない列とみなすので、少なく見積もります。" }; }],
      ["36e 種類・多重度・重複を数える", (v, after) => { const rows = data(v), keys = keysOf(rows, (r) => r.city), real = sum([...keys.values()].map((n) => n * n)); return { title: after ? "キーごとの行の数を持つ" : "種類の数だけ持つ", boxes: [...keys].sort((a, b) => a[0] - b[0]).map(([c, n]) => ({ title: cities[c], on: after, chips: after ? [[`${n}行`, "use"]] : ["？"] })), bars: [bar("同じ市どうしの結合の見積もり", after ? real : 3600 / keys.size, "行"), bar("本当の行", real, "行"), bar("更新で直す数", v.changes * (after ? 2 : 1), "回")], say: after ? "多いキーが、結合の行を大きく増やすと分かります。" : `60行に ${keys.size} 種類。どのキーも同じ数とみなします。` }; }],
      ["36f 平均・中央値・分位点を使い分ける", (v, after) => { const next = random(53), runs = range(20, () => Math.max(1, Math.round(10 + next() * 10 + (next() < 0.15 ? v.skew * 4 : 0)))), mean = Math.round(sum(runs) / 20), middle = quantile(runs, 0.5), first = after ? middle : mean, wide = quantile(runs, 0.9); return { title: after ? "用途で値を変える" : "平均だけを使う", cells: { columns: 10, items: runs.map((n) => [n, n > (after ? wide : mean) ? "waste" : "use"]) }, bars: [bar("方式を決める行数", first, "行"), bar("初めに用意する大きさ", after ? wide : mean, "行分", "割り当て"), bar("広げる回", runs.filter((n) => n > (after ? wide : mean)).length, "回", "割り当て"), bar("統計に足す回数", v.changes * (after ? 3 : 1), "回")], say: after ? "方式は中央値で、置き場は9割が収まる値で決めます。上限ではないので、広げる道は残します。" : "まれな大きい回に引っ張られます。" }; }],
      ["36g 引数ごとに数を持つ", (v, after) => { const rows = data(v), keys = keysOf(rows, (r) => r.city), avg = Math.round(60 / keys.size), first = keys.get(0) ?? 0, plan = (n) => (n > 15 ? "全部を読む" : "索引で探す"); return { title: after ? "多い引数だけ分ける" : "どの引数も平均", code: "OrdersOf(city)", boxes: [{ title: "引数 = 東京", on: true, chips: [[`${after ? first : avg}行`, "use"], [plan(after ? first : avg), plan(after ? first : avg) === plan(first) ? "use" : "waste"]] }, { title: "引数 = ほかの市", chips: [`${after ? Math.round((60 - first) / Math.max(1, keys.size - 1)) : avg}行`] }], bars: [bar("東京の見積もり", after ? first : avg, "行"), bar("呼び出しの記録", after ? v.changes : 0, "回")], say: `東京は、本当は ${first} 行です。引数を細かく分けすぎると、記録の手間が増えます。` }; }],
      ["36h 変わった行を数える", (v, after) => { const list = updates(v), rows = new Set(list).size; return { title: after ? "違う行がいくつ変わったか" : "操作の回数だけ", cells: { columns: 15, items: range(60, (i) => { const n = list.filter((x) => x === i).length; return [n || "", n ? (after ? "use" : "now") : "off"]; }) }, bars: [bar("変わったと見る行", after ? rows : Math.min(60, list.length), "行"), bar("操作の回数", list.length, "回"), bar("印のメモリ", after ? 8 : 0, "B", "割り当て")], say: after ? "同じ行を何度直しても、1行と数えます。" : "同じ行を何度も直すと、表が全部入れ替わったように見えます。" }; }],
      ["36i 分布が変わったかを見る", (v, after) => { const old = keysOf(data({ skew: 30 }), (r) => r.city), now = keysOf(data(v), (r) => r.city), moved = sum(cities.map((_, c) => Math.abs((old.get(c) ?? 0) - (now.get(c) ?? 0)))) / 120 * 100, redo = after ? moved > 15 : v.changes > 30; return { title: after ? "割合の変化で決める" : "変更の回数で決める", boxes: cities.map((n, c) => ({ title: n, on: Math.abs((old.get(c) ?? 0) - (now.get(c) ?? 0)) > 5, chips: [`前 ${old.get(c) ?? 0}`, [`今 ${now.get(c) ?? 0}`, "now"]] })), bars: [bar("変わった割合", moved, "%", "その他"), bar("統計を作り直す", redo ? 60 : 0, "行を読む", "ディスク")], say: after ? (redo ? "割合が大きく動いたので、作り直します。" : "割合はほぼ同じなので、そのまま使います。") : `変更が ${v.changes} 回${redo ? "を超えたので、割合が同じでも作り直します。" : "なので、割合が動いても作り直しません。"}` }; }],
      ["36j 当てにならない時は安全にする", (v, after) => { const guessRows = 10, real = 10 + v.skew * 2, trust = Math.max(0, 100 - v.changes * 2.5), careful = after && trust < 60, fast = real > 60 ? real * 3 : real; return { title: after ? "信頼できる度合いも見る" : "見積もりを信じる", boxes: [{ title: "見積もり", chips: [`${guessRows}行`, [`信頼 ${Math.round(trust)}%`, trust < 60 ? "waste" : "use"]] }, { title: "選ぶ方式", on: true, chips: [[careful ? "外れても大きく遅れない方式" : "10行なら最も軽い方式", careful ? "now" : "use"]] }], bars: [bar("かかる手間", careful ? real + 25 : fast), bar("本当の行", real, "行")], say: careful ? "統計の後に変更が多いので、外れに強い方式を選びます。当たったときは少し遅くなります。" : real > 60 ? "10行と見積もりましたが、外れました。軽いはずの方式が重くなります。" : "見積もりが当たれば、いちばん軽くなります。" }; }],
      ["36k 変わった分だけ直す", (v, after) => { const rows = data(v), before = rows.filter((r) => !r.city).length, list = updates(v), add = list.filter((x) => x % 3 === 0).length, drop = Math.min(before, list.filter((x) => x % 3 === 1).length); return { title: after ? "差分を足し引きする" : "全部を数え直す", boxes: [{ title: "東京の件数", on: true, chips: after ? [`${before}`, [`＋${add}`, "use"], [`−${drop}`, "waste"], [`= ${before + add - drop}`, "now"]] : [[`= ${before + add - drop}`, "now"]] }], bars: [bar("読む行", after ? 0 : 60, "行", "ディスク"), bar("変更ごとの足し引き", after ? list.length : 0, "回")], say: after ? "取り消した変更の分は、足さないようにします。最大や中央値は、足し引きだけでは直せません。" : "少ししか変わらなくても、表を読み直します。" }; }],
      ["36l 作り直しと一緒に数える", (v, after) => { const extra = 2 + v.skew / 25; return { title: after ? "書きながら数える" : "書いた後で読み直す", lanes: [{ name: "全部を入れ替える仕事", tasks: after ? [task("行を作る", "計算", 10), task("書きながら数える", "ディスク", 12 + extra), task("足りない更新を足す", "計算", v.changes / 20)] : [task("行を作る", "計算", 10), task("書く", "ディスク", 12), task("読み直す", "ディスク", 8), task("数える", "計算", extra), task("足りない更新を足す", "計算", v.changes / 20)] }], say: after ? "行は手元にあるので、読み直しません。取り消したら、数えた結果も捨てます。" : "いま書いた行を、もう一度読みます。" }; }],
      ["36m 費用と得を比べる", (v, after) => { const cost = v.changes * 5, gain = v.skew * 1.5, keep = !after || gain > cost; return { title: after ? "得なときだけ持つ" : "使えそうなら持つ", bars: [bar("更新で払う手間", keep ? cost : 0), bar("問い合わせで減る手間", keep ? gain : 0), bar("差し引きの損", keep ? Math.max(0, cost - gain) : 0, "", "その他")], boxes: [{ title: "この統計", on: keep, chips: [[keep ? "持つ" : "持たない", keep ? (gain > cost ? "use" : "waste") : "off"]] }], say: "値の偏りが大きいほど、統計の得が大きくなる例です。更新が多いほど、手間が増えます。" }; }],
      ["36n 使わない統計をやめる", (v, after) => { const list = [["市の件数", 3], ["値段の分布", 2], ["昔のビュー用", 0], ["消した関数用", 0]], kept = after ? list.filter((x) => x[1]) : list; return { title: after ? "使う相手がなくなれば止める" : "一度作ったら続ける", boxes: list.map(([n, users]) => ({ title: n, on: kept.some((x) => x[0] === n), chips: [kept.some((x) => x[0] === n) ? [`使う問い合わせ ${users}`, users ? "use" : "waste"] : ["止めた", "off"]] })), bars: [bar("更新で直す統計", kept.length * v.changes, "回"), bar("残すメモリ", sum(kept.map(([n]) => (n === "値段の分布" ? 10 + Math.round(v.skew / 10) : 1))), "個", "割り当て")], say: after ? "いま動いている問い合わせが読み終わるまでは、残します。" : "使わなくなっても、更新のたびに直します。" }; }],
      ["36o 証明した上限を使う", (v, after) => { const rows = data(v), real = rows.filter((r) => r.id === 7 || r.price > 90 && r.empty).length, limit = 1 + rows.filter((r) => r.price > 90).length, blind = Math.round(v.changes / 5) + 1; return { title: after ? "上限で用意する" : "根拠なく予想する", code: "Where(x => x.Id == 7 || (x.Price > 90 && 分からない条件(x)))", bars: [bar("用意する行", after ? limit : blind, "行分", "割り当て"), bar("本当の行", real, "行"), bar("足りない行", Math.max(0, real - (after ? limit : blind)), "行", "その他")], say: after ? `番号は1行まで。値段が90を超える行は ${limit - 1} 行までなので、合わせて ${limit} 行を超えません。` : "分からない条件の割合を、決めた数で置きます。予想は、上限にはなりません。" }; }]
    ], {
      knobs: [{ id: "skew", label: "値の偏り", min: 0, max: 100, step: 5, value: 60, unit: "%" }, { id: "changes", label: "統計の後の変更", min: 0, max: 100, value: 20, unit: "回" }],
      why: "方式を選ぶには、行の数の見積もりが要ります。問い合わせが使う統計だけを持てば、見積もりが当たり、手間も抑えられる見込みです。変更が多い表では、統計を直す手間のほうが大きくなります。見積もりは外れることがあるので、証明した上限とは分けて使います。どの統計も、まだ作っていません。"
    });
  }

  group("37・37a・37d 最適化の順番", [
    ["37 段階を決めて進める", (v, after) => { const stages = ["正しいか確かめる", "式を直す", "流れをつなぐ", "方式を選ぶ", "置き場所", "細かい調整"], n = after ? stages.length * v.each : v.each ** 4; return { title: after ? "段階ごとに絞る" : "全部の組み合わせを試す", boxes: stages.map((s, i) => ({ title: `${i + 1}. ${s}`, on: after, chips: after ? [`${v.each}つから1つ`] : [`${v.each}つ残す`] })), bars: [bar("試す候補", n, "通り"), bar("選ぶ手間", n), bar("動かす手間", v.runs, "", "メモリ待ち")], say: after ? "前の段で決めた物だけを、次の段へ渡します。" : `${v.each} つの候補を、4つの段でかけ合わせる例です。` }; }],
    ["37a 後の段の結果で、一部だけ戻る", (v, after) => {
      const wrong = v.runs > 50, back = after && wrong, good = back || !wrong;
      return { title: after ? "逆転したら1段だけ戻る" : "戻らない", lanes: [{ name: "問い合わせ", tasks: [task("式を直す", "計算", 3 * v.each), task("方式を選ぶ", "計算", 2 * v.each), ...(back ? [task("式を選び直す", "計算", v.each), task("方式を選び直す", "計算", v.each)] : []), task(good ? "合う方式で動く" : "合わない方式で動く", "メモリ待ち", v.runs * (good ? 0.6 : 1))] }], say: wrong ? (back ? "費用が逆転したので、その部分だけを選び直します。正しいかの確かめは、やり直しません。" : "行が多く、選んだ式が合いませんが、そのまま進みます。") : "行が少ないので、選び直しは要りません。" };
    }],
    ["37d かける時間に上限を付ける", (v, after) => {
      const list = range(v.each * 2, (i) => 100 / (1 + i * 0.8)), step = 6;
      let best = v.runs * 2, spent = 0, tried = 0;
      for (const x of list) { const next = Math.min(best, v.runs * 2 * (0.3 + 0.7 * x / 100)), gain = best - next; tried++; spent += step; best = next; if (after && tried > 1 && gain < step) break; }
      return { title: after ? "得が小さくなったら止める" : "候補を全部試す", lanes: [{ name: "問い合わせ", tasks: [task(`${tried}通りを試す`, "計算", spent), task("動かす", "メモリ待ち", best)] }], bars: [bar("試した候補", tried, "通り")], say: after ? "いま試した候補の得が、試す手間より小さければやめます。後ろに良い候補があると、見落とします。" : "ほとんど変わらない候補も、最後まで試します。" };
    }]
  ], {
    knobs: [{ id: "each", label: "段ごとの候補", min: 2, max: 8, value: 4, unit: "個" }, { id: "runs", label: "実行の重さ（行の多さ）", min: 1, max: 100, value: 70 }],
    why: "候補を全部かけ合わせると、選ぶ時間が実行より長くなります。段ごとに絞り、費用が逆転した所だけ戻れば、短い時間で良い方式に近づける見込みです。段で絞ると、後の段で良くなる候補を先に捨てることがあります。軽い問い合わせでは、選ぶ手間そのものが損です。どこまで試すかは、まだ決めていません。"
  });

  group("38・38a・38b・38c 並列の損益", [
    ["38 構築も入れて比べる", (v, after) => ({ title: after ? `${v.people}人で分ける` : "1人で全部", lanes: after ? [...range(v.people, (i) => ({ name: `人${i + 1}`, tasks: [task("起こす", "その他", 2), task("表の一部を作る", "計算", v.work / 2 / v.people, `b${i}`), task("探す", "計算", v.work / 2 / v.people, `p${i}`, range(v.people, (k) => `b${k}`))] })), { name: "まとめ役", tasks: [task("合わせる", "計算", v.people * 1.5, null, range(v.people, (i) => `p${i}`))] }] : [{ name: "1人", tasks: [task("表を作る", "計算", v.work / 2), task("探す", "計算", v.work / 2)] }], say: after ? "起こす、作る、探す、合わせるまでを、全部入れて比べます。" : "渡す手間はありません。" })],
    ["38a 並列を始める境目", (v, after) => { const alone = v.work, split = 2 + v.work / v.people + v.people * 1.5, use = after ? split < alone : true, rows = v.work * 1000; return { title: after ? "得なときだけ分ける" : "いつも分ける", boxes: [{ title: `${many(rows)} 行の例`, on: true, chips: [[use ? `${v.people}人で分ける` : "1人で進める", use && split > alone ? "waste" : "use"]] }], bars: [bar("起こして合わせる手間", use ? 2 + v.people * 1.5 : 0, "", "その他"), bar("計算の手間", use ? v.work / v.people : v.work), bar("終わるまで", use ? split : alone)], say: after ? "仕事が軽ければ、1人で進めます。" : "軽い仕事でも、人を起こします。" }; }],
    ["38b 人数と区切りの大きさ", (v, after) => {
      const next = random(59), jobs = range(24, (i) => v.work / 24 * (i < 6 ? 2.2 : 0.6) * (0.8 + next() * 0.4)), lanes = range(v.people, () => []), load = new Array(v.people).fill(0), size = after ? 2 : Math.ceil(24 / v.people), hand = 0.4;
      for (let i = 0; i < 24; i += size) { const who = after ? load.indexOf(Math.min(...load)) : Math.floor(i / size), ms = sum(jobs.slice(i, i + size)); lanes[who].push(task("受け取る", "錠待ち", hand), task(`${i + 1}〜${Math.min(24, i + size)}`, "計算", ms)); load[who] += ms + hand; }
      return { title: after ? "小さく区切って取りに行く" : "人数で等しく割る", lanes: lanes.map((tasks, i) => ({ name: `人${i + 1}`, tasks })), bars: [bar("受け取る回数", Math.ceil(24 / size), "回", "錠待ち")], say: after ? "空いた人が、次の区切りを取ります。受け取る回数は増えます。" : "重い所に当たった人を、全員が待ちます。" };
    }],
    ["38c 独立した枝を同時に作る", (v, after) => {
      const branches = ["商品", "客", "店", "暦", "地域", "担当", "通貨", "販促"].slice(0, 4), ms = [0.4, 0.3, 0.2, 0.1].map((x) => x * v.work), workers = after ? Math.min(4, v.people) : 1, lanes = range(workers, () => []), load = new Array(workers).fill(0);
      branches.forEach((n, i) => { const who = load.indexOf(Math.min(...load)); if (after) lanes[who].push(task("起こす", "その他", 1)); lanes[who].push(task(`${n}の表`, "計算", ms[i], `b${i}`)); load[who] += ms[i] + 1; });
      return { title: after ? "枝ごとに分ける" : "枝を順に作る", lanes: [...lanes.map((tasks, i) => ({ name: `作る人${i + 1}`, tasks })), { name: "結合", tasks: [task("4つの表で探す", "計算", 6, null, branches.map((_, i) => `b${i}`))] }], bars: [bar("同時に作る表", workers, "個", "割り当て")], say: after ? "いちばん大きい枝より短くはなりません。同じ時点の表を読むことと、メモリの予算を守ります。" : `人が ${v.people} 人いても、1つずつ作ります。` };
    }]
  ], {
    knobs: [{ id: "people", label: "人数（コア）", min: 1, max: 8, value: 4, unit: "人" }, { id: "work", label: "仕事の量", min: 1, max: 100, value: 40 }],
    why: "仕事を分ければ、終わるまでの時間が短くなる見込みです。人を起こす手間、受け渡し、最後に合わせる手間は、人数とともに増えます。軽い仕事や、偏った仕事では損になります。ほかの問い合わせも同じコアを使うので、人数の上限は守ります。どこから分けるかは、まだ測っていません。",
    verdict: (v, a, b) => (v.which === 1 && a.bars[2].value === b.bars[2].value ? "この量では、どちらも分けます。仕事の量を減らすと、差が出ます。" : "")
  });
})();
