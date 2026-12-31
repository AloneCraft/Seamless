// 「図で分かる DB の最適化」の図の動き。測定値は Benchmark/Experiments/FileReadAhead と SpilledJoin の README から写す。
(() => {
  "use strict";
  const { part, num, el, choices, stepper } = window.GuideKit;
  const fig = (id) => document.getElementById(id);
  const svgEl = (tag, props = {}, ...children) => {
    const node = document.createElementNS("http://www.w3.org/2000/svg", tag);
    for (const [k, v] of Object.entries(props)) node.setAttribute(k, v);
    node.append(...children);
    return node;
  };
  const time = (ms) => ms >= 60000 ? `${num(Math.round(ms / 1000))} 秒` : ms >= 1000 ? `${(ms / 1000).toFixed(1)} 秒` : ms >= 100 ? `${Math.round(ms)} ミリ秒` : `${ms.toFixed(ms >= 10 ? 1 : 2)} ミリ秒`;
  /** 棒の並び。items は [名前, 値, 表示, 目立たせるか]。 */
  const meters = (host, items, top) => host.replaceChildren(...items.map(([name, value, text, main]) =>
    el("div", { class: "meter" }, el("p", {}, el("b", {}, name), el("span", {}, text)),
      el("div", { class: "bar-track" }, el("div", { class: main ? "bar" : "bar is-before", style: `width:${Math.max(0.4, value / top * 100)}%` })))));

  // 2. 時間を決める道筋
  {
    const f = fig("fig-path");
    const fileMb = 6;
    const modes = [["塊ごとに読む", 1 / 16, false, false], ["1 MBずつ読む", 1, false, false], ["次を先に読む（製品）", 1, true, false], ["メモリの間に始める（案）", 1, true, true]];
    // [名前, 1回頼むたびの待ち(ミリ秒), 1 MBの転送(ミリ秒)]
    const drives = [["SSD", 0.09, 0.55], ["HDD", 3.1, 5.7]];
    let mode = 2, drive = 0, clock = 1, playing = 0;
    /** 読み取りと計算の並びを作り、最後の仕事から前へたどって、道筋を印す。 */
    const plan = ([, size, ahead, early], wait, move, work, memoryMb) => {
      const count = Math.round(fileMb / size), memory = memoryMb * work;
      const uses = [], reads = [];
      const start = { lane: 0, kind: "g-prep", from: 0, to: memory, name: "メモリの行を使う" };
      let free = 0;
      for (let i = 0; i < count; i++) {
        const before = i === 0 ? start : uses[i - 1];
        // 先読みは、1つ前の回を使い始めるときに頼む
        const asker = !ahead ? before : i <= 1 ? (early ? null : start) : uses[i - 2];
        const asked = asker ? asker.to : 0;
        const ready = asked + wait, queued = reads[i - 1];
        const moving = Math.max(ready, free);
        const read = { lane: 1, kind: "g-lost", from: free > ready ? free : asked, to: moving + move * size, name: "ディスクから読む", prev: free > ready ? queued : asker };
        free = read.to;
        reads.push(read);
        const from = Math.max(before.to, read.to);
        uses.push({ lane: 0, kind: "g-disk", from, to: from + work * size, name: "ファイルの行を使う", prev: read.to >= before.to ? read : before });
      }
      const all = [start, ...uses, ...reads], last = uses.at(-1);
      let disk = 0;
      for (let at = last; at; at = at.prev) {
        at.path = true;
        if (at.lane === 1) disk += at.to - at.from;
      }
      return { all, total: last.to, disk, cpu: last.to - disk };
    };
    const show = () => {
      const [, wait, move] = drives[drive];
      const work = 0.03 * 1000 ** (part(f, "work").value / 100), memoryMb = +part(f, "memory").value;
      part(f, "work-out").textContent = time(work);
      part(f, "memory-out").textContent = `${memoryMb} MB`;
      const { all, total, disk, cpu } = plan(modes[mode], wait, move, work, memoryMb);
      part(f, "total").textContent = time(total);
      part(f, "disk").textContent = time(disk);
      part(f, "cpu").textContent = time(cpu);
      const svg = part(f, "chart"), width = Math.max(300, svg.clientWidth || 800), x = (t) => t / total * (width - 4) + 2;
      svg.setAttribute("viewBox", `0 0 ${width} 142`);
      const texts = [["使うスレッド", 14], [modes[mode][2] ? "ディスク（別のスレッドが頼む）" : "ディスク（使うスレッドが待つ）", 74]];
      svg.replaceChildren(...texts.map(([t, y]) => svgEl("text", { x: 2, y }, t)),
        ...all.filter((a) => a.to > a.from).sort((a, b) => !!a.path - !!b.path).map((a) => svgEl("rect", { class: `${a.kind}${a.path ? " is-path" : ""}`, x: x(a.from), y: a.lane ? 82 : 22, width: Math.max(0.5, x(a.to) - x(a.from)), height: 32, rx: 2 }, svgEl("title", {}, `${a.name}: ${time(a.from)} から ${time(a.to)}`))),
        svgEl("text", { x: 2, y: 136, class: "t-muted" }, "0"), svgEl("text", { x: width - 2, y: 136, "text-anchor": "end", class: "t-muted" }, time(total)),
        svgEl("line", { class: "now", x1: x(total * clock), x2: x(total * clock), y1: 18, y2: 120 }));
      const now = total * clock, busy = all.filter((a) => a.from <= now && now < a.to).map((a) => a.name);
      part(f, "now").textContent = clock >= 1 ? "" : `${time(now)}: ${busy.length ? [...new Set(busy)].join("・") : "待ち"}`;
      const base = plan(modes[0], wait, move, work, memoryMb).total, ratio = base / total;
      const share = disk / total;
      const what = share > 0.6 ? "詰まりはディスクです。" : share < 0.15 ? "詰まりは計算です。ディスクは裏に隠れています。" : "ディスクと計算の両方が道筋に乗っています。";
      part(f, "detail").textContent = `${what}${mode ? `塊ごとに読むより ${ratio.toFixed(1)} 倍速いです。` : "1回ごとの待ちと計算が、交互に積み重なります。"}`;
      const fastDisk = plan(modes[mode], wait / 2, move / 2, work, memoryMb).total, fastCpu = plan(modes[mode], wait, move, work / 2, memoryMb).total;
      meters(part(f, "whatif"), [["いまのまま", total, time(total), false], ["ディスクを2倍速くする", fastDisk, `${time(fastDisk)}（${Math.round((1 - fastDisk / total) * 100)}% 短い）`, fastDisk < fastCpu], ["計算を2倍速くする", fastCpu, `${time(fastCpu)}（${Math.round((1 - fastCpu / total) * 100)}% 短い）`, fastCpu <= fastDisk]], total);
    };
    choices(part(f, "modes"), modes.map((m) => m[0]), (i) => { mode = i; show(); }, 2);
    choices(part(f, "drives"), drives.map((d) => d[0]), (i) => { drive = i; show(); });
    for (const role of ["work", "memory"]) part(f, role).addEventListener("input", show);
    part(f, "play").addEventListener("click", () => {
      cancelAnimationFrame(playing);
      if (matchMedia("(prefers-reduced-motion: reduce)").matches) { clock = clock >= 1 ? 0.25 : Math.min(1, clock + 0.25); show(); return; }
      const begin = performance.now();
      const step = (t) => { clock = Math.min(1, Math.max(0, (t - begin) / 5000)); show(); if (clock < 1) playing = requestAnimationFrame(step); };
      playing = requestAnimationFrame(step);
    });
    addEventListener("resize", show);
  }

  // 2の続き. 二重ループの外側の先読み
  {
    const drives = [["SSD", 0.09, 0.55], ["HDD", 3.1, 5.7]], sizes = [16, 64, 256, 1024], windows = 4, parts = 4, perRow = 2e-6, perOuter = 5e-6;
    const cost = (v) => {
      const [, wait, move] = drives[v.drive], rows = 2 ** 20 / sizes[v.size];
      return { rows, read: wait + move, take: rows * perOuter, inner: rows * v.count * (v.place ? wait : perRow) };
    };
    window.OptimizationFigures.mount(part(fig("fig-nested"), "flow"), {
      unit: "ミリ秒", sides: ["外側を読むたびに待つ", "外側を先に読む"],
      knobs: [{ id: "count", label: "内側の回数", min: 1, max: 1000, value: 30, log: true, unit: "回" }, { id: "place", label: "内側の行", options: ["メモリにある", "1回ずつディスクから読む"] }, { id: "drive", label: "ドライブ", options: drives.map((d) => d[0]) }, { id: "size", label: "外側の1行", options: sizes.map((n) => `${num(n)} バイト`), value: 1 }],
      draw: (v, after) => {
        const { read, take, inner } = cost(v), reads = [], outer = [], loop = [];
        for (let i = 0; i < windows; i++) {
          // 置き場は2つなので、2つ前を使い終えたら次を読める
          const free = after ? i - 2 : i - 1;
          reads.push({ id: `r${i}`, name: `${i + 1} MB目を読む`, kind: "ディスク", ms: read, after: free >= 0 ? [`n${free}.${parts - 1}`] : [] });
          for (let k = 0; k < parts; k++) {
            outer.push({ id: `o${i}.${k}`, name: "行を渡す", kind: "メモリ待ち", ms: take / parts, after: k ? [`n${i}.${k - 1}`] : i ? [`r${i}`, `n${i - 1}.${parts - 1}`] : [`r${i}`] });
            loop.push({ id: `n${i}.${k}`, name: `内側を回す`, kind: v.place ? "ディスク" : "計算", ms: inner / parts, after: [`o${i}.${k}`] });
          }
        }
        return { lanes: [{ name: "ディスク", tasks: reads }, { name: "外側のループ", tasks: outer }, { name: "内側のループ", tasks: loop }], say: after ? "内側を回している間に、別のスレッドが次の1 MBを読みます。" : "読んでいる間、2つのループは止まります。" };
      },
      verdict: (v) => {
        const { rows, read, take, inner } = cost(v), need = Math.max(0, read - take) / rows * 1e6, own = inner / rows * 1e6;
        return `隠すには、外側の1行あたり ${num(Math.ceil(need))} ナノ秒の内側の処理が要ります。いまは ${num(Math.round(own))} ナノ秒なので、${own >= need ? "待つのは最初の1回だけです。" : "足りない分だけ待ちます。"}${v.place ? "ただし、内側の読み取りは残ります。" : ""}`;
      }
    });
  }

  // 3. ファイルの中を読む順番
  {
    const f = fig("fig-order"), count = 64, merged = 16;
    let seed = 7;
    const cells = Array.from({ length: count }, () => (seed = seed * 1103515245 + 12345 & 0x7fffffff, seed >> 16 & 7));
    const inFile = cells.map((_, i) => i), byPartition = [...inFile].sort((a, b) => cells[a] - cells[b] || a - b);
    const modes = [["区画の順（前の方法）", byPartition, 1], ["ファイルの順", inFile, 1], ["ファイルの順に16個ずつ（製品）", inFile, merged]];
    let mode = 0;
    const show = () => {
      const [, order, size] = modes[mode], at = +part(f, "at").value;
      const asked = Math.min(count, Math.ceil(at / size) * size), done = new Set(order.slice(0, at)), ready = new Set(order.slice(0, asked));
      let jumps = 0;
      for (let i = 1; i < asked; i++) if (order[i] !== order[i - 1] + 1) jumps++;
      part(f, "cells").replaceChildren(...cells.map((p, i) => el("i", { class: `${done.has(i) ? "is-full" : ready.has(i) ? "is-asked" : ""}${at && order[at - 1] === i ? " is-last" : ""}` }, String(p))));
      part(f, "at-out").textContent = `${at} / ${count}`;
      part(f, "requests").textContent = `${Math.ceil(at / size)} 回`;
      part(f, "jumps").textContent = `${jumps} 回`;
      part(f, "detail").textContent = ["同じ区画の塊は離れているので、読むたびに飛びます。HDD では、飛ぶたびに針が動きます。", "飛ばなくなりますが、塊ごとに頼むので、頼む回数は同じです。", "16個を1回で頼みます。橙のマスは、もう読んであり、使われるのを待つ塊です。"][mode];
    };
    choices(part(f, "modes"), modes.map((m) => m[0]), (i) => { mode = i; show(); });
    part(f, "at").addEventListener("input", show);
  }

  // 4. 全件読みの測定
  {
    const f = fig("fig-scan");
    const places = [
      ["SSD・覚えなし", [["溢れた表・1人用", 223, 129], ["溢れた表・表の錠", 221, 76], ["保存済み・1人用", 239, 65], ["保存済み・範囲の錠", 247, 56], ["溢れた表・8人で分ける", 190, 168], ["保存済み・8人で分ける", 226, 45]], "120万行。OS の覚えを使わずに読みました。保存済みの表は3.7〜5倍速くなりました。溢れた表を8人で分けても、あまり縮みません。ディスクが先に限界になるためと見ています。"],
      ["SSD・OS が覚えている", [["保存済み・範囲の錠", 62, 38], ["溢れた表・8人で分ける", 29, 30]], "120万行。ディスクを待たないので、差は小さくなります。29と30の差は測定の揺れです。"],
      ["HDD・覚えなし", [["溢れた表 400万行", 11974, 8003], ["保存済み 400万行", 9688, 3399], ["保存済み・8人 250万行", 7400, 4737]], "HDD は飛ぶ動きが遅いので、並び順に読む工夫が効きます。"],
      ["全部メモリ", [["1人用", 17, 17]], "ディスクを使わない表では、変わりません。この工夫で遅くならないことも確かめました。"]
    ];
    choices(part(f, "places"), places.map((p) => p[0]), (i) => {
      const [, rows, text] = places[i], top = Math.max(...rows.flatMap((r) => [r[1], r[2]]));
      meters(part(f, "bars"), rows.flatMap(([name, before, after]) => [[`${name}　前`, before, time(before), false], [`${name}　後`, after, `${time(after)}（${(before / after).toFixed(1)} 倍の速さ）`, true]]), top);
      part(f, "detail").textContent = text;
    });
  }

  // 5-1. 組に分ける手順
  {
    const f = fig("fig-join");
    const left = [7, 2, 5, 2, 8, 1].map((key, i) => ({ key, no: i + 1 })), right = [[5, "a"], [2, "b"], [1, "c"], [8, "d"], [2, "e"], [7, "f"]].map(([key, name]) => ({ key, name }));
    const groups = [0, 1, 2, 3], joined = left.flatMap((l) => right.filter((r) => r.key === l.key).map((r) => ({ ...l, name: r.name })));
    const L = (r) => el("span", { class: "chip is-left" }, `${r.no}番 キー${r.key}`), R = (r) => el("span", { class: "chip is-on" }, `キー${r.key} ${r.name}`), J = (r) => el("span", { class: "chip" }, `${r.no}番 ${r.key}${r.name}`);
    const box = (title, ...chips) => el("section", {}, el("h4", {}, title), el("div", { class: "chips" }, ...(chips.length ? chips : ["なし"])));
    const steps = [
      ["始まり", "橙が外側の行、青が相手の行です。相手の行は、メモリに入りきりません。", () => [box("外側の行（来る順）", ...left.map(L)), box("相手の行（来る順）", ...right.map(R))]],
      ["相手の行を、組に分けて書く", "同じキーは必ず同じ組に入ります。組ごとにためて、続けて書きます。", () => groups.map((g) => box(`組${g} のファイル`, ...right.filter((r) => r.key % 4 === g).map(R)))],
      ["外側の行も、同じ分け方で書く", "元の順番に戻すために、来た順の番号も書きます。この間、相手の行は読みません。", () => groups.map((g) => box(`組${g}`, ...left.filter((r) => r.key % 4 === g).map(L)))],
      ["組ごとに、メモリでつなぐ", "1つの組は小さいので、メモリに入ります。内側のループは、ディスクを触りません。", () => groups.map((g) => box(`組${g} の結果`, ...joined.filter((r) => r.key % 4 === g).map(J)))],
      ["元の順番に戻して返す", "組の先頭の番号を比べて、小さいほうから返します。1行ずつ引いたときと、同じ結果が同じ順番で出ます。", () => [box("結果", ...joined.map(J))]]
    ];
    stepper(f, steps.length, (i) => {
      part(f, "title").textContent = steps[i][0];
      part(f, "explain").textContent = steps[i][1];
      part(f, "stage").replaceChildren(...steps[i][2]());
    });
  }

  // 5-2. 結合の測定
  {
    const f = fig("fig-joined"), names = ["1行ずつ引く", "並べ替えてまとめる", "組に分ける"];
    const model = "実験用のコードで、メモリを32 MBに限って測りました。「1行ずつ引く」の値は、途中まで測って行数で延ばした推定です。";
    const cases = [
      ["SSD・100万×100万", [162, 1.5, 1.3], model, "1行ずつでは、ほとんどの時間がディスク待ちです。組に分けると、約125分の1になりました。"],
      ["SSD・400万×400万", [658, 15.9, 3.5], model, "表が大きくなると、並べ替える方法より組に分ける方法が速くなります。"],
      ["SSD・外20万×相手400万", [30, 1.4, 1.0], model, "外側が少ないと差は縮みますが、それでも組に分けるほうが速いです。"],
      ["SSD・外400万×相手30万", [575, 3.0, 2.5], model, "相手が小さくても、溢れてディスクを待つなら、外側の行数だけ待ちます。"],
      ["HDD・100万×100万", [626, 6.9, 19.4], model, "ここでは、並べ替える方法が速くなりました。組を行き来して書くためと見ています。"],
      ["HDD・300万×300万", [null, 81.1, 50.4], model + "1行ずつの方法は、制限の間に64件しか進まなかったので載せていません。", "300万行では、HDD でも組に分ける方法が速くなります。"],
      ["覚えあり・30万×30万", [0.355, null, 0.458], "製品の部品を1つの仕事で測りました。ファイルは OS が覚えています。", "ディスクを待たないので、1行ずつ引くほうが速いです。だから、いつも組に分けることはしません。"],
      ["覚えあり・外100万×相手200万", [1.692, null, 1.506], "製品の部品で測りました。ファイルは OS が覚えています。", "大きくなると、覚えていても差がなくなります。"]
    ];
    choices(part(f, "cases"), cases.map((c) => c[0]), (i) => {
      const [, values, note, text] = cases[i], best = Math.min(...values.filter((v) => v !== null));
      meters(part(f, "bars"), values.map((v, j) => [names[j], v, time(v * 1000), v === best]).filter((r) => r[1] !== null), Math.max(...values));
      part(f, "note").textContent = note;
      part(f, "detail").textContent = text;
    });
  }

  // 6. 方法の決め方。判定は Seamless/Linq/DeferredJoin.cs の DeferredJoinLimit と同じ
  {
    const f = fig("fig-choose"), ways = [["全部メモリ", "検索表をメモリに置いて引く"], ["1行ずつ引く", "一時ファイルを OS が覚えている"], ["組に分ける", "両方を組に分けて、続けて読み書きする"]];
    const size = (v, low, high) => low * (high / low) ** (v / 100), text = (mb) => mb >= 1024 ? `${(mb / 1024).toFixed(1)} GB` : `${Math.round(mb)} MB`;
    const show = () => {
      const rows = size(part(f, "size").value, 1, 102400), limit = size(part(f, "limit").value, 16, 16384), free = size(part(f, "free").value, 256, 131072);
      part(f, "size-out").textContent = text(rows);
      part(f, "limit-out").textContent = text(limit);
      part(f, "free-out").textContent = text(free);
      const way = rows <= limit ? 0 : rows > free / 4 ? 2 : 1;
      part(f, "ways").replaceChildren(...ways.map(([name, how], i) => el("li", { class: i === way ? "is-on" : "is-off" }, el("b", {}, name), el("span", {}, how))));
      part(f, "detail").textContent = `「${ways[way][0]}」になります。`;
      part(f, "reason").textContent = [
        `${text(rows)} は、使ってよい ${text(limit)} に収まります。時間を決めるのは計算とメモリです。`,
        `メモリに入りきりませんが、一時ファイルは空きの4分の1（${text(free / 4)}）以下です。OS が覚えていられるので、時間を決めるのは計算と、OS への頼みごとです。`,
        `一時ファイルが空きの4分の1（${text(free / 4)}）を超えます。1行ずつ引くと時間を決めるのはディスクになるので、続けて読み書きする方法に変えます。`
      ][way];
    };
    for (const role of ["size", "limit", "free"]) part(f, role).addEventListener("input", show);
    show();
  }

  // 8. 一覧
  {
    const f = fig("fig-all"), { areas, states, items } = window.OptimizationCatalog;
    const causes = [...new Set(items.flatMap((x) => x.causes))];
    const fill = (role, all, entries) => part(f, role).replaceChildren(el("option", { value: "" }, all), ...entries.map(([v, t]) => el("option", { value: v }, t)));
    fill("causes", "すべて", causes.map((c) => [c, c]));
    fill("states", "すべて", Object.entries(states));
    fill("areas", "すべて", areas.map((a) => [a, a]));
    const show = () => {
      const [cause, state, area, word] = ["causes", "states", "areas", "word"].map((r) => part(f, r).value.trim());
      const found = items.filter((x) => (!cause || x.causes.includes(cause)) && (!state || x.state === state) && (!area || x.area === area) && (!word || JSON.stringify(x).toLowerCase().includes(word.toLowerCase())));
      part(f, "detail").textContent = `${items.length}件のうち${found.length}件`;
      const row = (name, value) => (value ? [el("dt", {}, name), el("dd", {}, value)] : []);
      part(f, "items").replaceChildren(...found.map((x) => el("details", {},
        el("summary", {}, x.name, el("span", { class: `tag s-${x.state}` }, states[x.state]), ...(x.figure ? [el("span", { class: "tag" }, "図あり")] : [])),
        el("dl", {}, ...row("仕組み", x.how), ...row("やめた理由", x.why), ...row("詰まり", x.causes.join("・")), ...row("効く条件", x.when), ...row("状態の補足", x.stateNote), ...row("測った値", x.why ? "" : x.measured || "未測定"), ...row("分野", x.area), ...row("根拠", x.source)),
        ...(x.figure ? [el("a", { href: x.figure }, "この文書の図を見る")] : []))));
    };
    for (const role of ["causes", "states", "areas", "word"]) part(f, role).addEventListener("input", show);
    show();
  }
})();
