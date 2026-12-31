// 溢れと先読みの図。
(() => {
  "use strict";
  const { add, film, pile } = window.OptimizationFigures;
  const n = (x) => Math.round(x).toLocaleString("ja-JP"), times = (count, f) => Array.from({ length: count }, (_, i) => f(i)), sum = (list) => list.reduce((a, b) => a + b, 0);
  const mix = (x) => { x = Math.imul(x ^ x >>> 16, 0x45d9f3b); x = Math.imul(x ^ x >>> 16, 0x45d9f3b); return (x ^ x >>> 16) >>> 0; };
  const drive = { id: "drive", label: "ドライブ", options: ["SSD", "HDD"] };
  /** 1回の読み書きの目安。始めるまでの待ちと、1 MBを運ぶ時間。 */
  const io = (v, mb) => [0.09, 3.1][v.drive] + mb * [0.55, 5.7][v.drive];
  const BLOCK = 1 / 16, CPU = 0.14;
  const count = (label, value, unit, kind) => ({ label, value, text: `${n(value)} ${unit}`, kind });

  add("メモリの塊を先に読む", {
    knobs: [{ id: "spilled", label: "溢れた塊", min: 0, max: 32, value: 16, unit: "個 / 32" }, { id: "join", label: "隣の塊を", options: ["まとめて読む", "1つずつ読む"] }, drive],
    sides: ["塊の番号の順", "メモリの塊を先に"],
    why: "番号の順では、メモリの塊とファイルの塊が交ざり、64 KBずつ何度も読みに行きます。メモリの塊を先に片づけると、ファイルの塊だけが後ろに集まります。それを隣どうしまとめて読めるので、待つ回数が減ります。順番を変えただけでは、全体は短くなりません。途中で読むのをやめる人は、ディスクに触らずに済むこともあります。詰まりは、残ったまとめ読みのディスク待ちです。",
    draw: (v, after) => {
      const inFile = new Set(times(32, (i) => i).sort((a, b) => mix(a + 1) - mix(b + 1)).slice(0, v.spilled)), tasks = [];
      const calc = (blocks) => ({ name: "行を読む", ms: blocks * BLOCK * CPU });
      if (after) {
        tasks.push(calc(32 - v.spilled));
        const each = v.join === 0 ? 16 : 1;
        for (let left = v.spilled; left > 0; left -= each) { const take = Math.min(left, each); tasks.push({ name: `ファイル ${take}塊`, kind: "ディスク", ms: io(v, take * BLOCK) }, calc(take)); }
      } else for (let i = 0; i < 32; i++) { if (inFile.has(i)) tasks.push({ name: "ファイル", kind: "ディスク", ms: io(v, BLOCK) }); tasks.push(calc(1)); }
      const items = times(32, (i) => i);
      const order = after ? [...items.filter((i) => !inFile.has(i)), ...items.filter((i) => inFile.has(i))] : items;
      return { lanes: [{ name: "全件を読む人", tasks }], cells: { columns: 16, items: order.map((i) => [i + 1, inFile.has(i) ? "now" : "use"]) }, say: "マスは読む順です。枠の付いた塊が、ファイルにあります。" };
    },
    verdict: (v) => (v.spilled === 0 ? "溢れていないので、差はありません。" : v.join === 1 ? "1つずつ読むなら、順番を変えただけなので同じです。" : ""),
    note: "溢れた塊は、ファイルの中で続いているとしました。別スレッドの先読みは入れていません。最初のまとめ読みは、メモリの塊を読み終えてから頼みます。"
  });

  add("別スレッドで次の塊を読む", {
    knobs: [{ id: "mb", label: "読む量", min: 1, max: 16, value: 8, unit: "MB" }, { id: "cpu", label: "1 MBの計算", min: 0, max: 3, step: 0.05, value: 0.6, unit: "ms" }, drive],
    sides: ["読んでから計算する", "計算の間に次を読む"],
    why: "置き場を2枚持ちます。片方の行を計算している間に、もう片方へ次の1 MBを読みます。計算とディスクが重なるので、足し算だった時間が、長いほうの時間に近づきます。計算と読み取りの長さが近いほど得です。片方がとても短いと、重なる分もわずかです。詰まりは、長いほう（ディスクか計算）に残ります。",
    draw: (v, after) => {
      const read = (i) => ({ id: `r${i}`, name: `${i + 1}を読む`, kind: "ディスク", ms: io(v, 1), after: after && i > 1 ? [`c${i - 2}`] : [] }), calc = (i) => ({ id: `c${i}`, name: `${i + 1}を計算`, ms: v.cpu, after: after ? [`r${i}`] : [] });
      return after ? { lanes: [{ name: "読むスレッド", tasks: times(v.mb, read) }, { name: "使う人", tasks: times(v.mb, calc) }], say: "2枚の置き場が空いた順に、次を読みます。" } : { lanes: [{ name: "使う人", tasks: times(v.mb, (i) => [read(i), calc(i)]).flat() }], say: "読んでいる間、計算は止まります。" };
    },
    verdict: (v) => (v.mb === 1 ? "1回の読み取りで終わるので、先に読む物がありません。" : v.cpu === 0 ? "計算がないので、重ねる相手がありません。" : "")
  });

  add("ファイルの位置順に並べる", {
    knobs: [{ id: "blocks", label: "ファイルの塊", min: 16, max: 128, step: 16, value: 64, unit: "個" }, { id: "parts", label: "交ざっている区画", min: 1, max: 16, value: 8, unit: "個" }, drive],
    sides: ["区画の順", "ファイルの中の位置の順"],
    why: "塊は、溢れた順にファイルへ書かれます。区画ごとに読むと、ファイルの中を何度も行き来します。円盤のディスクは、離れた場所へ行くたびに頭を動かし、回転を待ちます。位置の順に並べ直すと、頭はほぼ前へ進むだけです。並べ直しはメモリの中の数の整列なので、わずかです。1つの区画だけなら、もう並んでいるので差はありません。残る詰まりは、小さく何度も頼むことです。",
    draw: (v, after) => {
      const at = times(v.blocks, (i) => i), order = after ? at : [...at].sort((a, b) => a % v.parts - b % v.parts || a - b), turn = Array(v.blocks);
      order.forEach((place, i) => { turn[place] = i + 1; });
      const jumps = order.slice(1).map((place, i) => Math.abs(place - order[i] - 1)), far = jumps.filter((j) => j).length;
      return {
        lanes: [{ name: "ディスク", tasks: [{ name: "離れた場所へ行く", kind: "ディスク", ms: far * [0.09, 3.1][v.drive] }, { name: "塊を運ぶ", kind: "ディスク", ms: v.blocks * (BLOCK * [0.55, 5.7][v.drive] + 0.05) }] }],
        cells: { columns: 16, items: turn.map((t, i) => [t, i % v.parts === 0 ? "use" : ""]) },
        bars: [count("離れた場所へ飛んだ回数", far, "回", "ディスク"), count("飛んだ距離の合計", sum(jumps), "塊", "ディスク")],
        say: "マスはファイルの中の位置、数字は読む順です。色の付いた塊は、1つめの区画です。"
      };
    },
    note: "離れた場所へ行く時間と、続けて運ぶ時間に分けた目安です。塊は、区画が順番に交ざって書かれたとしました。"
  });

  add("隣の塊をまとめて読む", {
    knobs: [{ id: "most", label: "1回にまとめる上限", min: 1, max: 16, value: 16, unit: "塊（64 KB）" }, { id: "fill", label: "読む塊の割合", min: 5, max: 100, step: 5, value: 85, unit: "%" }, drive],
    sides: ["64 KBずつ読む", "隣どうしをまとめる"],
    why: "1回の読み取りには、運ぶ時間のほかに、始めるまでの待ちがあります。続いた塊を1回で頼むと、待ちが1回で済みます。間が塊1つ分（64 KB）までなら、飛ばさずに一緒に読みます。要らない分を運ぶほうが、もう1回待つより短いからです。読む塊がまばらだと、まとめる相手がなく、差は小さくなります。詰まりは、待つ回数から、運べる速さへ移ります。",
    draw: (v, after) => {
      const want = times(64, (i) => mix(i + 3) % 100 < v.fill), reads = [];
      want.forEach((on, i) => {
        if (!on) return;
        const last = reads.at(-1);
        // 間は塊1つまで、合計は上限まで
        if (after && last && i - last.end <= 1 && i + 1 - last.start <= v.most) last.end = i + 1; else reads.push({ start: i, end: i + 1 });
      });
      const inRead = (i) => reads.findIndex((r) => i >= r.start && i < r.end), extra = times(64, (i) => i).filter((i) => !want[i] && inRead(i) >= 0).length;
      return {
        lanes: [{ name: "ディスク", tasks: reads.map((r, i) => ({ name: `${i + 1}回目`, kind: "ディスク", ms: io(v, (r.end - r.start) * BLOCK) })) }],
        cells: { columns: 16, items: want.map((on, i) => [inRead(i) >= 0 ? inRead(i) + 1 : "", on ? "use" : inRead(i) >= 0 ? "waste" : "off"]) },
        bars: [count("読み取りを頼む回数", reads.length, "回", "ディスク"), count("一緒に読んだ要らない塊", extra, "個", "その他")],
        say: "数字は、何回目の読み取りで運ぶかです。"
      };
    }
  });

  add("始まっていなければ自分で読む", {
    knobs: [{ id: "busy", label: "補助のスレッドが忙しい時間", min: 0, max: 12, step: 0.5, value: 2.5, unit: "ms" }, { id: "calc", label: "いまの1 MBの計算", min: 0.2, max: 8, step: 0.2, value: 1, unit: "ms" }, drive],
    sides: ["頼んだら待つ", "始まっていなければ自分で読む"],
    why: "先読みは、空いているスレッドに頼みます。ほかの仕事で全員が忙しいと、読み取りは始まりません。使う人がただ待つと、ディスクは空いているのに全体が止まります。まだ始まっていないと分かれば、使う人が仕事を引き取り、自分で読みます。後から来た補助は、もう済んだと知って何もしません。補助がすぐ始められるときは、どちらも同じです。残る詰まりは、ディスクです。",
    draw: (v, after) => {
      const read = { id: "read", name: "次の1 MBを読む", kind: "ディスク", ms: io(v, 1) }, self = after && v.busy > v.calc, other = { id: "busy", name: "ほかの仕事", kind: "その他", ms: v.busy };
      return {
        lanes: [{ name: "使う人", tasks: [{ name: "いまの1 MBを計算", ms: v.calc }, ...(self ? [read] : []), { name: "次の1 MBを計算", ms: v.calc, after: ["read"] }] }, { name: "補助のスレッド", tasks: self ? [other] : [other, read] }],
        say: self ? "補助が始めていないので、自分で読みました。" : v.busy > v.calc ? "使う人は、補助が空くまで待ちます。" : "計算が終わる前に、補助が読み始めています。"
      };
    }
  });

  add("先読みを並列で分担", {
    knobs: [{ id: "people", label: "読む人", min: 1, max: 8, value: 4, unit: "人" }, { id: "cpu", label: "1 MBの計算", min: 0.1, max: 3, step: 0.1, value: 0.8, unit: "ms" }, drive],
    sides: ["1人で読む", "範囲を分けて読む"],
    why: "位置の順に並べた計画を、続いた範囲に分けて、人ごとに配ります。範囲の中は続いているので、まとめ読みが崩れません。計算は人数で割れます。SSDは何本かの読み取りを同時に進めるので、ディスクの時間も縮みます。HDDの頭は1つなので、読み取りは順番待ちになり、離れた範囲を行き来する分も増えます。詰まりは、ドライブが同時に運べる量へ移ります。",
    draw: (v, after) => {
      const mb = 16, people = after ? v.people : 1, atOnce = v.drive ? 1 : 4, lanes = times(people, (p) => ({ name: `読む人${p + 1}`, tasks: [] }));
      // 頼んだ順に、同時に進められる数だけドライブに載せる
      const cut = times(people + 1, (p) => Math.floor(mb * p / people)), order = [];
      for (let round = 0; round < mb; round++) for (let p = 0; p < people; p++) if (cut[p] + round < cut[p + 1]) order.push([p, cut[p] + round]);
      order.forEach(([p, i], k) => lanes[p].tasks.push({ id: `r${k}`, name: `${i + 1}`, kind: "ディスク", ms: v.drive ? 5.7 + (people > 1 || i === 0 ? 3.1 : 0) : 0.64, after: people > 1 && k >= atOnce ? [`r${k - atOnce}`] : [] }, { name: "計算", ms: v.cpu }));
      return { lanes, say: people === 1 ? "16 MBを、読んでは計算します。" : v.drive ? "HDDは1つずつしか読めず、行き来の時間も増えます。" : "SSDでは、4つまで同時に読めるとしました。" };
    },
    verdict: (v) => (v.people === 1 ? "1人なら、分ける相手がいません。" : ""),
    note: "分担だけの効果を見るために、別スレッドの先読みは入れていません。同時に読める数は仮の値です。"
  });

  add("置き場の量を予算で決める", {
    knobs: [{ id: "left", label: "残っている予算", min: 0.25, max: 16, step: 0.25, value: 2, unit: "MB" }, { id: "blocks", label: "これから読む塊", min: 2, max: 256, value: 128, unit: "個" }],
    sides: ["いつも1 MBを2枚", "残りの予算に合わせる"],
    why: "先読みの置き場も、メモリの上限の中から借ります。いつも同じ量を取ると、残りが少ないときに上限へ達します。ほかの仕事が使う分もなくなります。1枚を残りの4分の1までにすると、2枚取っても半分は残ります。1枚が塊2つ分（128 KB）より小さくなるなら、置き場を作らず、塊を1つずつ読みます。予算が小さいほど、頼む回数が増えて遅くなります。詰まりは、ディスクの待ちに戻ります。",
    draw: (v, after) => {
      const need = v.blocks * BLOCK, size = after ? Math.floor(Math.min(1, need / 2, v.left / 4) * 16) / 16 : 1, small = size < 0.125, taken = small ? 0 : size * 2, fails = taken > v.left, reads = fails ? 0 : Math.ceil(need / (small ? BLOCK : size));
      return {
        boxes: [{ title: "残っていた予算", chips: fails ? [["足りない", "waste"]] : [...(taken ? times(2, (i) => [`置き場${i + 1} ${n(size * 1024)} KB`, "use"]) : []), [`ほかの仕事 ${n((v.left - taken) * 1024)} KB`, ""]], on: !fails }],
        bars: [{ label: "置き場に使う量", value: taken, text: `${n(taken * 1024)} KB`, kind: "割り当て" }, { label: "ほかの仕事に残る量", value: Math.max(0, v.left - taken), text: `${n(Math.max(0, v.left - taken) * 1024)} KB`, kind: "その他" }, { label: "ディスクに頼む回数", value: reads, text: fails ? "始められない" : `${n(reads)} 回`, kind: "ディスク" }],
        say: fails ? "予算より大きいので、借りられません。" : small ? "小さすぎるので、置き場を作らず塊ごとに読みます。" : "1枚を使っている間に、もう1枚へ読みます。"
      };
    },
    verdict: (v) => (v.left >= 4 && v.blocks >= 32 ? "予算が十分なので、どちらも1 MBを2枚使います。" : "")
  });

  // 塊を8つだけ載せられるメモリ。来た順に出すか、使った印を見て出すか。
  const evict = (skew, clock) => {
    const memory = [], hot = new Set(), run = film();
    let hand = 0, reads = 0;
    const show = (at, say, cost, stop) => {
      const cells = pile(8), marks = pile(8), words = memory.map((b) => `${b + 1}${b < 4 ? "★" : ""}`);
      memory.forEach((b, i) => { cells[i] = i === at ? 2 : b < 4 ? 1 : 4; marks[i] = clock && hot.has(b) ? 1 : 0; });
      run.step(cost, () => ({ groups: clock ? [cells, marks] : [cells], texts: [words], say }), stop);
    };
    for (let i = 0; i < 400; i++) {
      const block = mix(i * 2 + 1) % 100 < skew ? mix(i * 2 + 2) % 4 : mix(i * 2 + 2) % 24;
      if (memory.includes(block)) { hot.add(block); show(-1, `${i + 1}回目。塊${block + 1}は、メモリにありました。`, 1); continue; }
      reads++;
      if (memory.length < 8) { memory.push(block); hot.add(block); show(memory.length - 1, `${i + 1}回目。塊${block + 1}を読みました。`, 3, 1); continue; }
      if (clock) while (hot.delete(memory[hand])) hand = (hand + 1) % 8;
      const out = memory[hand], at = hand;
      memory[hand] = block;
      hot.add(block);
      hand = (hand + 1) % 8;
      show(at, `${i + 1}回目。塊${out + 1}を出して、塊${block + 1}を読みました。`, 3, 1);
    }
    return { memory, reads, hot, hand, run };
  };
  add("最近使わない塊から移す", {
    knobs: [{ id: "skew", label: "よく使う4塊への集中", min: 0, max: 95, step: 5, value: 70, unit: "%" }],
    sides: ["古い順に移す", "使った印を見て移す"],
    why: "塊に、使ったら立つ印を1つ持たせます。場所が要るときは、順に見て回ります。印があれば消して飛ばし、印がない塊を移します。前に見てから使われていない塊が、先に出ていきます。よく使う塊が残るので、読み直しが減ります。全部を同じくらい使うときは、どれを移しても大差はありません。印を消して回る手間が、少し増えます。",
    intro: ["メモリには塊が8つしか載りません。載っていない塊を使うときは、どれか1つを出して、ファイルから読みます。どれを出すかで、読み直しの回数が変わります。"],
    marks: [["used", "よく使う塊（★）、または使った印"], ["other", "たまに使う塊"], ["new", "いま読んだ塊"]],
    draw: (v, after) => {
      const r = evict(v.skew, after);
      return {
        places: { ...r.run.places(["メモリの8つの場所（数字は塊の番号）", ...(after ? ["使った印（青は印あり）"] : [])], after ? [8, 8] : [8], 8, "ファイルを読んで待った所"), big: true },
        bars: [count("ファイルから読み直した回数", r.reads, "回", "ディスク"), count("メモリに残った、よく使う塊", r.memory.filter((b) => b < 4).length, "個", "メモリ待ち")],
        say: "★は、よく使う4塊です。全部で24塊あり、8塊だけ載ります。"
      };
    },
    note: "塊を丸ごと戻す簡単な例です。製品では、一時ファイルの行は行ごとに戻し、保存した塊は塊ごとに戻します。"
  });

  add("保存済みの塊は書かず手放す", {
    knobs: [{ id: "saved", label: "保存と同じ中身の塊", min: 0, max: 16, value: 12, unit: "個 / 16" }, drive],
    sides: ["全部書いてから手放す", "同じ中身は書かない"],
    why: "開いた表の塊や、保存した後に変えていない塊は、同じ中身がもうファイルにあります。塊は、その場所を覚えています。だから書かずに、メモリを返すだけで済みます。読むことが多い表では、書き込みがほとんど消えます。変えた行は新しい塊に置くので、書き込みが多い表では得が減ります。残る詰まりは、まだ保存していない塊の書き込みです。",
    draw: (v, after) => {
      const skip = (i) => after && i < v.saved;
      return {
        lanes: [{ name: "場所を空ける人", tasks: times(16, (i) => [...(skip(i) ? [] : [{ name: "書く", kind: "ディスク", ms: io(v, BLOCK) }]), { name: "返す", kind: "メモリ待ち", ms: 0.01 }]).flat() }],
        cells: { columns: 16, items: times(16, (i) => [i < v.saved ? "同" : "新", skip(i) ? "off" : i < v.saved ? "waste" : "use"]) },
        say: "「同」は、保存と同じ中身の塊です。薄い塊は、書かずに返しました。"
      };
    },
    verdict: (v) => (v.saved === 0 ? "同じ中身の塊がないので、全部書きます。" : "")
  });

  add("いちばん使う表から空ける", {
    knobs: [{ id: "large", label: "表Aの塊", min: 0, max: 13, value: 12, unit: "個" }, { id: "again", label: "表Aをまた読む", options: ["読まない", "後で全部読む"] }],
    sides: ["足りない表が自分を空ける", "いちばん多い表から空ける"],
    why: "16塊の上限を、3つの表で分け合う例です。表Cは6塊を何度も使います。自分の塊だけを空けると、同じ塊を出しては読み直します。いちばん多い表Aから空ければ、Cの6塊が全部載ります。相手の表は、書く側の錠が取れたときだけ空けます。Aをまた使うなら、Aの読み直しが増え、得は減ります。詰まりは、出された表の読み直しへ移ります。",
    intro: ["メモリの16個の場所を、表A、表B、表Cで分け合います。表Cの6つの塊を5周使うとき、どの表の塊を外へ出すかを比べます。"],
    marks: [["used", "表Cの塊"], ["other", "表Aと表Bの塊"], ["new", "いま読んだ塊"], ["free", "空き"]],
    draw: (v, after) => {
      const memory = [...times(v.large, (i) => `A${i + 1}`), "B1", "B2"].map((name, slot) => ({ name, slot })), size = 16, run = film();
      let reads = 0, moved = 0;
      const show = (at, say, cost, stop) => {
        const cells = pile(size), words = Array(size).fill("");
        for (const b of memory) { cells[b.slot] = b.slot === at ? 2 : b.name[0] === "C" ? 1 : 4; words[b.slot] = b.name; }
        run.step(cost, () => ({ groups: [cells], texts: [words], say }), stop);
      };
      show(-1, `表Aが ${v.large} 個、表Bが 2 個の塊を載せています。`, 2);
      const use = (block) => {
        const table = block[0];
        if (memory.some((b) => b.name === block)) { show(-1, `${block} は、メモリにありました。`, 1); return; }
        reads++;
        let slot = memory.length, out = "";
        if (memory.length >= size) {
          const many = (t) => memory.filter((b) => b.name[0] === t).length, from = after || !many(table) ? ["A", "B", "C"].reduce((a, b) => (many(b) > many(a) ? b : a)) : table;
          const [gone] = memory.splice(memory.findIndex((b) => b.name[0] === from), 1);
          slot = gone.slot; out = gone.name;
          moved++;
        } else slot = times(size, (i) => i).find((i) => !memory.some((b) => b.slot === i));
        memory.push({ name: block, slot });
        show(slot, `${out ? `${out} を出して、` : ""}${block} を読みました。`, 3, 1);
      };
      for (let round = 0; round < 5; round++) for (let i = 1; i <= 6; i++) use(`C${i}`);
      const own = reads;
      if (v.again) for (let i = 1; i <= v.large; i++) use(`A${i}`);
      return {
        places: { ...run.places(["メモリの16個の場所"], [size], 16, "ファイルを読んで待った所"), big: true },
        bars: [count("表Cがファイルを読んだ回数", own, "回", "ディスク"), count("表Aがファイルを読み直した回数", reads - own, "回", "ディスク"), count("ファイルへ移した塊", moved, "個", "ディスク")]
      };
    },
    verdict: (v) => (v.large <= 8 ? "上限に収まるので、どちらも移しません。" : "")
  });

  add("行より先に索引を移す", {
    knobs: [{ id: "rows", label: "行", min: 2, max: 60, value: 20, unit: "万行" }, { id: "row", label: "1行の大きさ", min: 8, max: 200, step: 8, value: 8, unit: "バイト" }, { id: "limit", label: "メモリの上限", min: 2, max: 32, step: 1, value: 4, unit: "MB" }],
    sides: ["行だけを移す", "大きくなった索引を先に移す"],
    why: "索引だけでメモリが埋まると、行の場所がほとんど残りません。1行引くたびに、塊を出し入れすることになります。索引が上限の半分を超えたら、区画の索引を先に対応づけたファイルへ移します。空いた場所に行を置けるので、出し入れが減ります。OSのメモリにも余裕がなければ、今度は索引を読むディスク待ちが詰まりになります。索引が小さい表では、どちらも行だけを移します。",
    intro: ["行が増えて、メモリが足りなくなる様子です。索引を残して行を出すか、索引を先に出して行を残すかを比べます。"],
    marks: [["free", "空き"], ["used", "行"], ["other", "索引"], ["moving", "上限を超えて止まった所"]],
    draw: (v, after) => {
      const every = v.rows * 1e4, sizeOf = (rows) => 2 ** Math.ceil(Math.log2(rows / 64 / 0.75)) * 8 / (1 << 20), whole = sizeOf(every) * 64 + every * v.row / (1 << 20);
      const unit = Math.max(v.limit / 128, whole / 512), room = Math.ceil(v.limit / unit), file = Math.ceil(whole / unit) + 1, run = film();
      let moved = 0, last = null, before = 0;
      for (let i = 1; i <= 40; i++) {
        const rows = every * i / 40, each = sizeOf(rows), all = each * 64, body = rows * v.row / (1 << 20), full = all + body > v.limit;
        if (after && full) while (moved < 64 && (64 - moved) * each > v.limit / 2) moved++;
        const index = (64 - moved) * each, over = index > v.limit, shown = Math.min(body, Math.max(0, v.limit - index)), out = all - index + body - shown, gone = moved;
        last = { index, all, body, shown, full, over };
        run.step(1, () => ({
          groups: [over ? pile(room, [3, room]) : pile(room, [4, index / unit], [1, shown / unit]), pile(file, [4, (all - index) / unit], [1, over ? 0 : (body - shown) / unit])], busy: over ? 0 : -1,
          say: `${(rows / 1e4).toFixed(1)}万行。${over ? "索引だけで上限を超え、続けられません。" : gone ? `${gone}区画の索引をファイルへ移し、行の場所を空けました。` : full ? "入らない行を、ファイルへ移しています。" : "全部メモリに入っています。"}`
        }), over ? 0 : Math.max(0, out - before));
        before = out;
        if (over) break;
      }
      const { index, all, body, shown, full, over } = last, miss = Math.round((1 - shown / body) * 100);
      return {
        places: run.places([`メモリ（上限 ${v.limit} MB）`, "ファイル"], [room, file], 32, "その間にファイルへ増えた量"),
        bars: [{ label: "メモリの索引", value: index, text: `${index.toFixed(1)} MB`, kind: "メモリ待ち" }, { label: "対応づけたファイルの索引", value: all - index, text: `${(all - index).toFixed(1)} MB`, kind: "ディスク" }, count("100件引くときに、ファイルから読む行", miss, "件", "ディスク")],
        say: over ? "索引だけで上限を超え、続けられません。" : full ? "" : "全部メモリに収まります。"
      };
    },
    note: "どの行も同じくらい引くとした計算です。塊を作るときに空けておく分は入れていません。"
  });

  add("溢れた行を読んだらメモリへ戻す", {
    knobs: [{ id: "lookups", label: "引く回数", min: 64, max: 6400, step: 64, value: 1920, unit: "回" }, { id: "rows", label: "引く行の種類", min: 32, max: 6400, step: 32, value: 256, unit: "行" }, { id: "gate", label: "表を読む人", options: ["途切れることがある", "ずっと途切れない"] }],
    sides: ["毎回ファイルから読む", "読んだらメモリへ戻す"],
    why: "一時ファイルから読んだ行は、また使われることが多いので、メモリへ写します。次からはディスクを待ちません。写すには、表を変える錠が要ります。ほかの人が使っていれば、待たずにあきらめます。ただし、読む人が途切れないと、いつまでも戻せません。そこで、戻せない行が1,024たまったら、1回だけ待ちます。どの行も1回しか引かなければ、写す手間だけが増えます。",
    draw: (v, after) => {
      const memory = new Set();
      let reads = 0, waits = 0, moved = 0, missed = 0;
      // 64回引くごとに、錠を離して戻そうとする
      for (let at = 0; at < v.lookups; at += 64) {
        const seen = new Set();
        for (let i = at; i < at + 64; i++) { const row = v.rows >= v.lookups ? i : mix(i + 1) % v.rows; if (!memory.has(row)) { reads++; seen.add(row); } }
        if (!after || !seen.size) continue;
        if (v.gate) { missed += seen.size; if (missed < 1024) continue; waits++; }
        missed = 0;
        for (const row of seen) memory.add(row);
        moved += seen.size;
      }
      return { bars: [count("ファイルを読んだ回数", reads, "回", "ディスク"), count("メモリへ写した行", moved, "行", "メモリ待ち"), count("錠を待った回数", waits, "回", "錠待ち")], say: !after ? "同じ行でも、毎回ディスクを待ちます。" : v.gate ? "戻せない行が1,024たまるたびに、1回だけ待ちます。" : "64回引くごとに、覚えた行をまとめて戻します。" };
    },
    verdict: (v) => (v.rows >= v.lookups ? "どの行も1回しか引かないので、写した行は使われません。" : "")
  });

  add("保存した塊を丸ごと載せる", {
    knobs: [{ id: "reads", label: "同じ塊の行を引く回数", min: 1, max: 40, value: 24, unit: "回" }, drive],
    sides: ["いつも1行ずつ読む", "8回目で塊ごと載せる"],
    why: "保存した塊から行だけを移すと、読んだだけで表が変わり、次の保存で書く量が増えます。そこで塊のまま扱います。同じ塊から8回読まれたら、64 KBを丸ごとメモリへ写します。9回目からはディスクを待ちません。中身は保存と同じなので、手放すときも書きません。8回で終わる使い方では、丸ごと読んだ分だけ損をします。詰まりは、1行ずつの待ちから、塊を1回読む時間へ移ります。",
    draw: (v, after) => ({
      lanes: [{ name: "行を引く人", tasks: times(v.reads, (i) => (after && i >= 8 ? [{ name: `${i + 1}`, kind: "メモリ待ち", ms: 0.0002 }] : [{ name: `${i + 1}`, kind: "ディスク", ms: io(v, 0.0001) }, ...(after && i === 7 ? [{ name: "塊を丸ごと読む", kind: "ディスク", ms: io(v, BLOCK) }] : [])])).flat() }],
      bars: [count("ディスクに頼んだ回数", after ? Math.min(8, v.reads) + (v.reads >= 8 ? 1 : 0) : v.reads, "回", "ディスク")],
      say: after ? (v.reads >= 8 ? "8回目に、塊をメモリへ写しました。" : "まだ8回に届かないので、1行ずつ読みます。") : "隣の行を引いても、またディスクを待ちます。"
    })
  });

  add("直前の行を読み直さない", {
    knobs: [{ id: "run", label: "同じ行を続けて引く回数", min: 1, max: 8, value: 4, unit: "回" }, { id: "people", label: "交互に引く人", min: 1, max: 4, value: 1, unit: "人" }],
    sides: ["毎回読む", "直前の行を使い回す"],
    why: "溢れた行を続けて引くとき、直前と同じ塊の同じ位置なら、読んだ中身がまだ手元にあります。それをそのまま使えば、ディスクを待ちません。置き場は使う人ごとに持つので、ほかの人が間に別の行を引いても消えません。覚えるのは1行だけです。1人が毎回違う行を引くと、差はありません。残る詰まりは、違う行の読み取りです。",
    draw: (v, after) => {
      const last = {}, items = [];
      let reads = 0;
      for (let i = 0; i < 32; i++) {
        const who = i % v.people, row = `${"ABCD"[who]}${Math.floor(Math.floor(i / v.people) / v.run) + 1}`, again = after && last[who] === row;
        last[who] = row;
        if (!again) reads++;
        items.push([row, again ? "off" : "now"]);
      }
      return { cells: { columns: 16, items }, bars: [count("ファイルを読んだ回数（32回中）", reads, "回", "ディスク")], say: "左上から引いた順です。英字は人、数字は行です。薄いマスは、読まずに済みました。" };
    },
    verdict: (v) => (v.run === 1 ? "続けて同じ行を引かないので、同じ回数です。" : "")
  });

  add("錠を離して書き出す", {
    knobs: [{ id: "blocks", label: "移す塊", min: 1, max: 16, value: 16, unit: "個" }, { id: "people", label: "次に使う人", min: 0, max: 5, value: 3, unit: "人" }, drive],
    sides: ["錠を持ったまま書く", "選んだら錠を離して書く"],
    why: "メモリの残りが減ると、使い終えた人が、移す塊を選んで印を付けます。そこで錠を離し、書くのはその後です。印の付いた塊は、読めますが、書き換えも手放しもしません。次に錠を取った人が、書き終わった塊のメモリを返します。ほかの人は、ディスクを待たずに進めます。次に使う人がいなければ、差はありません。書く速さより速くメモリを使い切ると、次の人も書き終わりを待ちます。",
    draw: (v, after) => {
      const write = { id: "write", name: `${v.blocks}塊を書く`, kind: "ディスク", ms: v.blocks * io(v, BLOCK) };
      return {
        lanes: [{ name: "使い終えた人", tasks: [{ id: "pick", name: "選ぶ", kind: "錠待ち", ms: 0.05 }, write, ...(after ? [{ name: "メモリを返す", kind: "メモリ待ち", ms: 0.05, after: v.people ? [`w${v.people - 1}`] : [] }] : [{ id: "free", name: "メモリを返す", kind: "メモリ待ち", ms: 0.05 }])] },
          ...times(v.people, (i) => ({ name: `次の人${i + 1}`, tasks: [{ id: `w${i}`, name: "表を使う", ms: 0.6, after: [i ? `w${i - 1}` : after ? "pick" : "free"] }] }))],
        say: after ? "書いている間も、ほかの人は表を使えます。" : "書き終わるまで、全員が待ちます。"
      };
    },
    verdict: (v) => (v.people === 0 ? "待つ人がいないので、同じです。" : "")
  });

  add("一時ファイルの場所を先に取る", {
    knobs: [{ id: "parts", label: "ファイルに置く索引（32 KB）", min: 1, max: 256, value: 64, unit: "個" }, { id: "free", label: "ディスクの空き", min: 0.25, max: 16, step: 0.25, value: 8, unit: "MB" }],
    sides: ["使うたびに伸ばす", "まとめて先に取る"],
    why: "索引を置くファイルは、最初は256 KB、次からは今までの合計と同じ大きさ（最大16 MB）で、まとめて場所を取ります。取った中から切り分けるので、ファイルを伸ばす回数が減ります。大事なのは、落ちないことです。場所を取らずにメモリに対応づけて書くと、ディスクが一杯のとき、例外にならずプログラムごと落ちます。先に取れば、始める前に例外で分かります。使う量が少ないと、取りすぎた分が余ります。",
    intro: ["メモリに入らない索引を、一時ファイルへ順に書きます。ファイルを書くたびに少しずつ伸ばすか、まとめて場所を取っておくかを比べます。1マスは32 KBです。"],
    marks: [["free", "ディスクの空き"], ["used", "書いた所"], ["new", "いま書いた所"], ["other", "取ったが、まだ書いていない所"]],
    draw: (v, after) => {
      const part = 1 / 32, room = Math.round(v.free * 32), run = film();
      let size = 0, left = 0, opened = 0, placed = 0, short = false;
      const show = (now) => { const wrote = placed, cells = pile(room, [1, wrote], [4, Math.round(size * 32) - wrote]); if (now) cells[wrote - 1] = 2; return [cells]; };
      const begin = show();
      run.step(1, () => ({ groups: begin, say: `空きが ${n(v.free * 1024)} KBあります。` }));
      for (let i = 0; i < v.parts; i++) {
        if (left < part) {
          const more = after ? Math.max(part, Math.min(16, Math.max(0.25, size))) : part;
          if (size + more > v.free) { short = true; break; }
          size += more; left += more; opened++;
          const now = show(), told = opened;
          run.step(1.5, () => ({ groups: now, busy: 0, say: `${told}回目の確保。${n(more * 1024)} KBの場所を取りました。` }), more * 1024);
        }
        left -= part;
        placed++;
        const now = show(true), told = placed;
        run.step(1, () => ({ groups: now, say: `${told}個めの索引を書きました。` }));
      }
      const end = show(), word = short ? (after ? "場所を取る時点で例外になり、書く前に止まります。" : "書いている途中で空きがなくなります。例外にならずに落ちることがあります。") : "全部置けました。";
      run.step(2, () => ({ groups: end, busy: short ? 0 : -1, say: word }));
      return {
        places: run.places(["ディスク"], [room], 32, "場所を取って待った所（高さは、取った量）"),
        bars: [count("場所を取った回数", opened, "回", "ディスク"), { label: "取ったのに使っていない場所", value: left, text: `${n(left * 1024)} KB`, kind: "その他" }, count("置けた索引", placed, "個", "計算")]
      };
    },
    note: "対応づけたファイル（MappedIndexFile）の取り方を動かした例です。溢れた行のファイル（SpillFile）は、塊1つずつ予算を取り、空いた場所を使い回します。"
  });

  add("メモリの先読み(CPUへの合図)", {
    unit: "ns（目安）",
    knobs: [{ id: "keys", label: "まとめて引くキー", min: 1, max: 16, value: 8, unit: "件" }, { id: "size", label: "表の大きさ", options: ["大きい（メモリから届く）", "小さい（キャッシュにある）"] }],
    sides: ["1件ずつ引く", "先に頼んでから引く"],
    why: "大きい表では、索引の枠と行がキャッシュになく、CPUは届くまで待ちます。先に全部の場所を知らせると、待ち時間が重なります。1件目を使うころには、もう届いています。届くまでの時間は同じなので、頼む件数が少ないと重なりません。小さい表では、待ちがほとんどないので、頼む手間だけ遅くなります。製品は、8件以上、固定長なら索引とメモリの行が2 MiB以上のときに使います。詰まりは、CPUの計算へ移ります。",
    draw: (v, after) => {
      const wait = v.size ? 3 : 80, keys = v.keys;
      if (!after) return { lanes: [{ name: "CPU", tasks: times(keys, (i) => [{ name: "混ぜる", ms: 4 }, { name: "索引を待つ", kind: "メモリ待ち", ms: wait }, { name: "行を待つ", kind: "メモリ待ち", ms: wait }, { name: "比べる", ms: 4 }]).flat() }], say: "1件ごとに、2回待ちます。" };
      return {
        lanes: [
          { name: "CPU", tasks: [...times(keys, (i) => ({ id: `a${i}`, name: "頼", ms: 6 })), ...times(keys, (i) => ({ id: `b${i}`, name: "行", ms: 5, after: [`x${i}`] })), ...times(keys, (i) => ({ name: "比", ms: 6, after: [`y${i}`] }))] },
          ...times(keys, (i) => ({ name: `キー${i + 1}`, tasks: [{ id: `x${i}`, name: "索引が届く", kind: "メモリ待ち", ms: wait, after: [`a${i}`] }, { id: `y${i}`, name: "行が届く", kind: "メモリ待ち", ms: wait, after: [`b${i}`] }] }))
        ],
        say: "キーごとの待ちが、重なって進みます。"
      };
    },
    verdict: (v) => (v.keys === 1 ? "1件では、重ねる相手がありません。" : v.size ? "待ちが短い表では、頼む手間のほうが大きくなります。" : "")
  });

  // 製品が選ぶときに使う費用（ナノ秒）。1件ずつと先読みのメモリの手間は、図のための目安。
  const lookup = { file: 600, scanRow: 15, scanByte: 0.4, scanKey: 70, one: 45, ask: 28 };
  const oneCost = (v) => lookup.one + v.spilled / 100 * lookup.file, askCost = (v) => lookup.ask + v.spilled / 100 * lookup.file;
  const scanCost = (v, keys) => (v.rows * 1e4 * (lookup.scanRow + 32 * v.spilled / 100 * lookup.scanByte)) / keys + lookup.scanKey;
  const auto = (v, keys) => {
    const left = keys - 4096, each = v.spilled / 100 * lookup.file - lookup.scanKey, scan = left > 0 && v.spilled > 0 && left * each > scanCost(v, 1) - lookup.scanKey;
    return { scan, cost: scan ? (4096 * askCost(v) + left * scanCost(v, left)) / keys : askCost(v) };
  };
  add("まとめて引くときの方式選び", {
    knobs: [{ id: "keys", label: "引く件数", min: 4096, max: 262144, value: 100000, log: true, unit: "件" }, { id: "spilled", label: "溢れた割合", min: 0, max: 100, step: 5, value: 80, unit: "%" }, { id: "rows", label: "表の行", min: 5, max: 200, step: 5, value: 30, unit: "万行" }],
    sides: ["いつも1件ずつ", "区切りごとに選ぶ"],
    why: "溢れた行を1件ずつ読むと、件数だけファイルを待ちます。引く件数が多ければ、表を1回だけ全部読み、頼まれたキーを拾うほうが安くなります。そこで、最初の4,096件を引いて溢れた割合を確かめ、残りの費用を見積もって選びます。件数が少ないか、溢れが少なければ、全件読みは高すぎます。選ぶのは区切りごとに1回なので、中のループに分岐は増えません。詰まりは、ファイルの待ちから、表を通り抜ける計算へ移ります。",
    draw: (v, after) => {
      const pick = auto(v, v.keys), value = after ? pick.cost : oneCost(v);
      return {
        boxes: [{ title: "選んだ方式", chips: after ? [["最初の4,096件: 先読み", "use"], ...(v.keys > 4096 ? [[`残り: ${pick.scan ? "全件読み" : "先読み"}`, "now"]] : [])] : [["1件ずつ", "use"]], on: after }],
        bars: [{ label: "1件あたりの見込み", value, text: `${n(value)} ns`, kind: "計算" }, count("ファイルへ行く回数の見込み", after && pick.scan ? 4096 * v.spilled / 100 + v.rows * 1e4 * 32 / 65536 * v.spilled / 100 : v.keys * v.spilled / 100, "回", "ディスク")],
        say: after ? (pick.scan ? "残りの件数が多いので、全件を1回読みます。" : "全件を読むより、1件ずつ読むほうが安い条件です。") : "件数がいくつでも、同じ方法で引きます。"
      };
    },
    curve: { knob: "keys", x: "引く件数", y: "1件あたりの目安", from: 4096, to: 262144, log: true, series: [{ name: "1件ずつ", f: (x, v) => oneCost(v) }, { name: "先読み", f: (x, v) => askCost(v) }, { name: "全件読み", f: (x, v) => scanCost(v, x) }, { name: "自動", f: (x, v) => auto(v, x).cost }] },
    note: "ファイルと全件読みの費用は、製品が選ぶときに使う値です。1行は32バイトとしました。OSが覚えているファイルで決めた値なので、本当のディスクの待ちは入っていません。小さい表を1件ずつに戻す決まりは、図では省きました。"
  });

  add("文字列の表の全件読み方式", {
    knobs: [{ id: "rows", label: "表の行", min: 1, max: 40, value: 20, unit: "万行" }, { id: "keys", label: "引く件数", min: 1000, max: 262144, value: 65536, log: true, unit: "件" }, { id: "size", label: "キーの長さ", min: 8, max: 128, step: 4, value: 24, unit: "バイト" }, { id: "spilled", label: "溢れた割合", min: 0, max: 100, step: 5, value: 0, unit: "%" }],
    sides: ["先読みで引く", "全件を読んで拾う"],
    why: "全件読みでは、引くキーを全部バイトに書いて写しておき、表の全部の行のキーも混ぜ直します。長さが変わるキーは、固定長より混ぜる手間も写す手間も大きくなります。溢れていればファイルを頼む回数は減りますが、測った範囲では一度も先読みに勝てませんでした。そこで自動では選びません。測定のファイルはOSが覚えていたので、本当に遅いディスクでどうなるかは未確認です。",
    draw: (v, after) => {
      const rows = v.rows * 1e4, hashed = (after ? rows + v.keys : v.keys) * v.size, copies = after ? v.keys * (32 + v.size) : 0, files = after ? Math.ceil(rows * (v.size + 40) / 65536 * v.spilled / 100) : v.keys * v.spilled / 100;
      return {
        bars: [{ label: "混ぜるキーの量", value: hashed, text: `${(hashed / 1e6).toFixed(1)} MB`, kind: "計算" }, { label: "手元に作るキーの写し", value: copies, text: `${(copies / 1e6).toFixed(1)} MB`, kind: "割り当て" }, count("ファイルに頼む回数の見込み", files, "回", "ディスク")],
        say: after ? "頼まれていない行のキーも、全部混ぜます。" : "頼まれたキーだけを混ぜます。"
      };
    },
    verdict: (v) => (v.spilled === 0 ? "全部メモリにあるので、全件読みで減る物がありません。" : "ファイルに頼む回数は変わります。その得が、混ぜて写す手間を上回った測定はありません。"),
    note: "量を数えた図です。時間の図ではありません。行のほかの部分を40バイトとしました。"
  });

  add("メモリ内の表の全件読み方式", {
    unit: "ms（目安）",
    knobs: [{ id: "keys", label: "引く件数", min: 1000, max: 1000000, value: 65536, log: true, unit: "件" }, { id: "rows", label: "表の行", min: 1, max: 100, value: 30, unit: "万行" }],
    sides: ["1件ずつ引く", "全件を読んで拾う"],
    why: "全件読みが得をするのは、ファイルを何度も待つ手間が消えるときです。表が全部メモリにあれば、消える待ちがありません。頼まれたキーの小さな索引を作って照らす手間は、1件を普通に引く手間より大きいままです。件数を増やしても、その差は埋まりません。さらに、頼まれていない行も全部読みます。測ったどの件数でも遅かったので、見送りました。",
    draw: (v, after) => ({
      lanes: [{ name: "引く人", tasks: after ? [{ name: "キーの索引を作って照らす", ms: v.keys * lookup.scanKey / 1e6 }, { name: "全部の行を読む", kind: "メモリ待ち", ms: v.rows * 1e4 * lookup.scanRow / 1e6 }] : [{ name: `${n(v.keys)}件を引く`, kind: "メモリ待ち", ms: v.keys * lookup.one / 1e6 }] }],
      say: after ? "キーごとの手間と、行ごとの手間の両方がかかります。" : "頼まれた行だけに触ります。"
    }),
    curve: { knob: "keys", x: "引く件数", y: "全体の時間の目安", from: 1000, to: 1000000, log: true, series: [{ name: "1件ずつ", f: (x) => x * lookup.one / 1e6 }, { name: "全件読み", f: (x, v) => (x * lookup.scanKey + v.rows * 1e4 * lookup.scanRow) / 1e6 }] }
  });
})();
