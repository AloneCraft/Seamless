// 試作と見送りの図。採用が決まっていない物なので、why には見込みと、まだ確かめていないことの両方を書く。
(() => {
  "use strict";
  const { add, film, pile } = window.OptimizationFigures;
  const range = (n, f = (i) => i) => Array.from({ length: n }, (_, i) => f(i));
  const sum = (list) => list.reduce((a, b) => a + b, 0);
  const task = (name, kind, ms, id, after) => ({ name, kind, ms, ...(id ? { id } : {}), ...(after ? { after } : {}) });
  /** いつも同じ並びになる乱数。0以上1未満。 */
  const random = (seed) => () => (seed = (seed * 1103515245 + 12345) % 2147483648) / 2147483648;
  const shuffle = (n, seed = 7) => {
    const list = range(n), next = random(seed);
    for (let i = n - 1; i > 0; i--) { const j = Math.floor(next() * (i + 1)); [list[i], list[j]] = [list[j], list[i]]; }
    return list;
  };
  /** 決まった数だけ覚え、最後に使った時が古い物から捨てる。当たりなら true。 */
  const remember = (trace, size) => {
    const kept = [];
    return trace.map((x) => {
      const at = kept.indexOf(x);
      if (at >= 0) kept.splice(at, 1);
      kept.push(x);
      if (kept.length > size) kept.shift();
      return at >= 0;
    });
  };
  const misses = (trace, size) => remember(trace, size).filter((hit) => !hit).length;

  add("01 ログ順の全件読み", {
    knobs: [{ id: "old", label: "行1つあたりの古い版", min: 0, max: 5, value: 0, unit: "個" }, { id: "frames", label: "メモリに置けるページ", min: 1, max: 12, value: 2, unit: "枚" }],
    sides: ["索引をたどる", "書いた順に読む"],
    why: "索引の順では、行がファイルのあちこちに散り、同じページを何度も読み直します。書いた順なら、1ページを1回だけ読みます。ただし古い版も読むので、更新が多い表では読む量が増えます。最新の版だと確かめられる条件を満たすときだけ使えます。",
    draw: (v, after) => {
      const rows = 16, log = range(v.old + 1, (i) => shuffle(rows, 7 + i)).flat(), last = v.old * rows;
      const trace = after ? range(log.length / 4) : range(rows, (r) => Math.floor(log.lastIndexOf(r) / 4)), reads = misses(trace, v.frames);
      return {
        cells: { columns: 16, items: log.map((r, i) => [r, i >= last ? "use" : after ? "waste" : "off"]) },
        bars: [{ label: "ページを読む回数", value: reads, text: `${reads} 回`, kind: "ディスク" }, { label: "調べる版の数", value: after ? log.length : rows, text: `${after ? log.length : rows} 個` }],
        say: after ? "左上から順に、すべてのページを1回ずつ読みます。古い版は捨てます。" : "0、1、2… の順に行を探すので、ページを行ったり来たりします。マス4つが1ページです。"
      };
    },
    verdict: (v, a, b) => b.bars[0].value > a.bars[0].value ? "古い版が多いので、書いた順のほうが多く読みます。" : a.bars[0].value === b.bars[0].value ? "読むページの数は同じです。" : `読むページが ${a.bars[0].value} 回から ${b.bars[0].value} 回に減ります。`
  });

  add("01a 全件読みの開始位置を合わせる", {
    knobs: [{ id: "late", label: "2人目が遅れて来る", min: 0, max: 8, value: 3, unit: "ページ分" }, { id: "drive", label: "ドライブ", options: ["SSD", "HDD（離れた場所は遅い）"], value: 1 }, { id: "order", label: "2人目の結果の順番", options: ["どの順でもよい", "先頭から要る"] }],
    sides: ["別々に読む", "途中から相乗り"],
    why: "2人目は、1人目がいま読んでいるページから読み始めます。読み終わったら、抜けた先頭のページだけを後で読みます。同じページを2回読まずに済み、ディスクの往復も減ります。先頭からの順番が要る問い合わせには使えません。速さは、まだ測っていません。",
    draw: (v, after) => {
      const pages = 8, together = after && v.order === 0, disk = [], own = [];
      let at = -1;
      const read = (id, page) => { disk.push(task(`${page + 1}`, "ディスク", v.drive && page !== at + 1 ? 9 : 3, id)); at = page; };
      for (let k = 0; k < v.late; k++) read(`a${k}`, k);
      if (together) {
        for (let k = v.late; k < pages; k++) { read(`a${k}`, k); own.push([k, `a${k}`]); }
        for (let k = 0; k < v.late; k++) { read(`b${k}`, k); own.push([k, `b${k}`]); }
      } else {
        for (let k = 0; k < pages; k++) {
          if (v.late + k < pages) read(`a${v.late + k}`, v.late + k);
          read(`b${k}`, k);
          own.push([k, `b${k}`]);
        }
      }
      return {
        lanes: [{ name: "ディスク（数字はページ）", tasks: disk }, { name: "1人目が使う", tasks: range(pages, (k) => task(`${k + 1}`, "計算", 1.5, null, [`a${k}`])) }, { name: "2人目が使う", tasks: own.map(([k, id]) => task(`${k + 1}`, "計算", 1.5, null, [id])) }],
        bars: [{ label: "ページを読む回数", value: disk.length, text: `${disk.length} 回`, kind: "ディスク" }],
        say: together ? "2人目は途中のページから始め、先頭は最後に読みます。" : after ? "先頭から要るので、相乗りできません。" : "2人の読む場所が離れ、ディスクが行き来します。"
      };
    }
  });

  add("02 鎖の中の次の1件を先読み", {
    knobs: [{ id: "work", label: "1件を調べる時間", min: 0, max: 12, value: 1 }, { id: "read", label: "1ページを読む時間", min: 1, max: 20, value: 10 }, { id: "ask", label: "先に頼む手間", min: 0, max: 3, step: 0.5, value: 1 }],
    sides: ["要るときに読む", "次の1件を先に頼む"],
    why: "次の行の場所は、いまの行を読み終わるまで分かりません。分かってから必要になるまでの時間が短く、先に頼んでも間に合いませんでした。詳しく調べた196件は、すべて読み終わる前に必要になりました。頼む手間だけが増えたので、見送りました。",
    draw: (v, after) => {
      const n = 5, main = [], disk = [];
      for (let i = 0; i < n; i++) {
        if (!after && i) main.push(task("読む", "ディスク", v.read));
        const wait = after && i ? [`r${i}`] : undefined;
        if (after && i < n - 1) { main.push(task("頼む", "その他", v.ask, `q${i + 1}`, wait)); disk.push(task(`${i + 2}件目`, "ディスク", v.read, `r${i + 1}`, [`q${i + 1}`])); }
        main.push(task("調べる", "計算", v.work, null, wait));
      }
      return { lanes: [{ name: "探す人", tasks: main }, ...(after ? [{ name: "先に読む", tasks: disk }] : [])], say: after ? "先に頼んでも、調べる仕事がすぐ終わり、また待ちます。" : "鎖を1件ずつ読みます。" };
    },
    verdict: (v) => v.work < v.read ? "調べる時間を長くすると、先読みが間に合うようになります。" : "これだけ間があれば間に合います。実際の鎖では、この間がありませんでした。"
  });

  add("02a メモリの先読み", {
    knobs: [{ id: "ahead", label: "何行先を呼ぶか", min: 1, max: 6, value: 3, unit: "行" }, { id: "work", label: "1行の計算", min: 5, max: 100, step: 5, value: 25, unit: "ns" }, { id: "place", label: "行のある場所", options: ["メモリ（遠い）", "キャッシュ（近い）"] }],
    unit: "ns（目安）",
    sides: ["呼ばずに読む", "先に呼ぶ"],
    why: "CPU は、キャッシュにない行を待つ間に計算が止まります。先の行へ「持ってきて」と合図すれば、いまの行を計算している間に届く見込みです。すでにキャッシュにある行では、合図の手間だけが増えます。この試作の速さは未判定です。独自の保存先では、別の手法として採用しています。",
    draw: (v, after) => {
      const n = 10, far = v.place ? 2 : 90, main = [], memory = range(v.ahead, () => []);
      for (let i = 0; i < n; i++) {
        const ready = after && i >= v.ahead;
        if (after && i + v.ahead < n) { main.push(task("合図", "その他", 2, `s${i}`)); memory[i % v.ahead].push(task(`${i + v.ahead + 1}行目`, "メモリ待ち", far, `m${i + v.ahead}`, [`s${i}`])); }
        if (!ready) main.push(task("届くのを待つ", "メモリ待ち", far));
        main.push(task(`${i + 1}`, "計算", v.work, null, ready ? [`m${i}`] : undefined));
      }
      return { lanes: [{ name: "CPU", tasks: main }, ...(after ? memory.map((tasks, i) => ({ name: `先に届く行 ${i + 1}`, tasks })) : [])], say: after ? "計算している間に、先の行が届きます。" : "1行ごとに、届くまで止まります。" };
    }
  });

  add("02c 索引順の別の行を先読み", {
    knobs: [{ id: "chain", label: "1行でたどる版", min: 1, max: 5, value: 3, unit: "個" }, { id: "read", label: "1ページを読む時間", min: 2, max: 16, value: 8 }, { id: "other", label: "古い版の場所", options: ["同じページ", "別のページ"] }],
    sides: ["先読みなし", "たどる前に頼む", "たどった後に頼む"],
    why: "いまの行の版をたどっている間に、次の行のページを読みます。早く頼むほど重なる時間が長くなる見込みです。ただし枠は2つなので、古い版が別のページにあると、先に読んだページが追い出され、読み直しになります。後で頼む方式は、測るたびに勝ち負けが変わり、却下しました。早い方式も、履歴の多い表の確認が残り、保留です。",
    draw: (v, _, side) => {
      const n = 4, main = [], disk = [];
      for (let i = 0; i < n; i++) {
        const lost = side === 1 && v.other === 1, wait = side && i ? [`r${i}`] : undefined;
        if (!i || !side || lost) main.push(task(lost && i ? "読み直す" : "行を読む", "ディスク", v.read, null, wait));
        const ask = () => { if (side && i < n - 1) { main.push(task("頼む", "その他", 0.5, `q${i}`, i && !lost ? wait : undefined)); disk.push(task(`${i + 2}行目`, "ディスク", v.read, `r${i + 1}`, [`q${i}`])); } };
        if (side === 1) ask();
        main.push(task("版をたどる", "計算", v.chain * 1.5, null, side && i && !lost ? wait : undefined));
        if (v.other) main.push(task("古い版を読む", "ディスク", v.read));
        if (side === 2) ask();
        main.push(task("使う", "計算", 1.5));
      }
      return { lanes: [{ name: "読む人", tasks: main }, ...(side ? [{ name: "先読み", tasks: disk }] : [])], say: side === 0 ? "行ごとに、読み終わるのを待ちます。" : side === 1 ? (v.other ? "先に読んだページが、古い版のページに追い出されます。" : "版をたどる時間と、次の読み取りが重なります。") : "重なるのは「使う」の短い間だけです。" };
    },
    verdict: (v, a, b) => v.other ? `早く頼む方式は、読み取りが ${b.lanes[1].tasks.length} 回むだになります。` : ""
  });

  add("02e 発行と受け取りを分ける", {
    knobs: [{ id: "read", label: "1ページを読む時間", min: 2, max: 20, value: 10 }, { id: "work", label: "1ページを使う時間", min: 1, max: 20, value: 6 }, { id: "drag", label: "重なりで照合が延びる", min: 0, max: 100, value: 40, unit: "%" }],
    sides: ["頼んですぐ待つ", "使う前に次を頼む", "照合の途中で頼む"],
    why: "読む合図と、結果の受け取りを分けると、その間に計算を進められる見込みです。照合の途中まで合図を早める案も試しました。待ち時間は半分ほどに減りましたが、全体の時間は縮むときと延びるときがあり、その案は見送りました。",
    draw: (v, _, side) => {
      const n = 4, main = [task("照合の前半", "計算", 8, "m")], disk = [];
      if (side === 2) disk.push(task("1", "ディスク", v.read, "r0", ["m"]));
      main.push(task("照合の後半", "計算", 8 * (side === 2 ? 1 + v.drag / 100 : 1), "m2"));
      if (side === 1) disk.push(task("1", "ディスク", v.read, "r0", ["m2"]));
      for (let i = 0; i < n; i++) {
        if (!side) main.push(task("読む", "ディスク", v.read));
        if (side && i < n - 1) { main.push(task("頼む", "その他", 0.3, `q${i}`, [`r${i}`])); disk.push(task(`${i + 2}`, "ディスク", v.read, `r${i + 1}`, [`q${i}`])); }
        main.push(task("使う", "計算", v.work, null, side ? [`r${i}`] : undefined));
      }
      return { lanes: [{ name: "計算する人", tasks: main }, ...(side ? [{ name: "ディスク（数字はページ）", tasks: disk }] : [])], say: ["合図と受け取りが、同じ場所にあります。", "使っている間に、次のページが届きます。", "最初のページも、照合の裏で読みます。照合は少し遅くなります。"][side] };
    }
  });

  add("02g 数ページ先まで先読み", {
    knobs: [{ id: "frames", label: "先読みの枠", min: 2, max: 6, value: 2, unit: "枚" }, { id: "read", label: "1ページを読む時間", min: 1, max: 20, value: 8 }, { id: "work", label: "1ページを戻す時間", min: 1, max: 20, value: 5 }, { id: "drive", label: "ドライブ", options: ["同時に読める", "1つずつしか読めない"] }],
    sides: ["1枠", "選んだ枠"],
    why: "枠が2つあれば、1ページを使っている間に次のページを読めます。読むほうが遅いときは、枠を増やすとさらに待ちが減る見込みです。使うほうが遅いときや、1つずつしか読めないドライブでは、増やしてもメモリが増えるだけです。枠の数を自動で選ぶ部分は、まだ確かめていません。",
    draw: (v, after) => {
      const n = 8, d = after ? v.frames : 1, page = (p) => task(`${p + 1}`, "ディスク", v.read, `r${p}`, p >= d ? [`u${p - d}`] : undefined);
      return {
        lanes: [...(v.drive ? [{ name: "ディスク", tasks: range(n, page) }] : range(d, (f) => ({ name: `枠${f + 1}`, tasks: range(n).filter((p) => p % d === f).map(page) }))), { name: "行を戻して使う", tasks: range(n, (p) => task(`${p + 1}`, "計算", v.work, `u${p}`, [`r${p}`])) }],
        bars: [{ label: "枠のメモリ", value: d * 8, text: `${d * 8} KiB`, kind: "割り当て" }],
        say: after ? "空いた枠へ、次のページを読み続けます。" : "使い終わるまで、次を読めません。"
      };
    }
  });

  {
    const time = (d, v) => 0.3 * d + Math.ceil(12 / d) * v.read * Math.max(1, d / v.ways);
    add("02j 同時に出す読み取りの数", {
      knobs: [{ id: "depth", label: "同時に出す数", min: 1, max: 12, value: 6 }, { id: "ways", label: "ドライブが同時にこなせる数", min: 1, max: 8, value: 4 }, { id: "read", label: "1回の読み取り", min: 1, max: 10, value: 5 }],
      sides: ["2つ", "4つ", "選んだ数"],
      why: "ドライブは、いくつかの読み取りを同時にこなせます。その数までは、多く出すほど早く終わる見込みです。それを超えると、ドライブの中で順番を待つだけになり、枠のメモリが増えます。大きな表と、更新が重なるときの確認が残り、保留です。",
      draw: (v, _, side) => {
        const d = [2, 4, v.depth][side];
        return {
          lanes: [{ name: "枠を用意する", tasks: [task("用意", "割り当て", 0.3 * d, "s")] }, ...range(d, (k) => ({ name: `読み取り口${k + 1}`, tasks: range(12).filter((p) => p % d === k).map((p) => task(`${p + 1}`, "ディスク", v.read * Math.max(1, d / v.ways), null, ["s"])) }))],
          bars: [{ label: "枠のメモリ", value: d * 8, text: `${d * 8} KiB`, kind: "割り当て" }],
          say: d > v.ways ? "こなせる数を超えたので、1回ずつが遅くなります。" : `${d} つが同時に進みます。`
        };
      },
      curve: { knob: "depth", x: "同時に出す数", y: "12ページを読む時間の目安", from: 1, to: 12, series: [{ name: "選んだ数で出す", f: (x, v) => time(Math.max(1, Math.round(x)), v) }, { name: "1つずつ読む", f: (x, v) => time(1, v) }] }
    });
  }

  add("02m 連続ページをまとめて読む", {
    knobs: [{ id: "group", label: "まとめるページ", min: 2, max: 8, value: 2, unit: "枚" }, { id: "ask", label: "頼む手間", min: 0, max: 4, step: 0.2, value: 0.4 }, { id: "stop", label: "読むのをやめる", options: ["最後まで読む", "3ページで終わる"] }],
    sides: ["1ページずつ頼む", "まとめて頼む"],
    why: "まとめて頼めば、頼む回数が減ります。しかし読む量は同じで、最初のページが届くのは、まとまり全部が届いた後です。試作では読み取り要求が64件減りましたが、時間が縮む結果は、表の別のコピーでは再現しませんでした。そのため見送りました。",
    draw: (v, after) => {
      const g = after ? v.group : 1, need = v.stop ? 3 : 8, reads = Math.ceil(need / g), sent = Math.min(8, reads * g), disk = [];
      for (let k = 0; k < reads; k++) { const own = Math.min(g, 8 - k * g); disk.push(task("頼む", "その他", v.ask), task(own > 1 ? `${k * g + 1}〜${k * g + own}` : `${k * g + 1}`, "ディスク", 3 * own, `r${k}`)); }
      return {
        lanes: [{ name: "ディスク", tasks: disk }, { name: "使う人", tasks: range(need, (p) => task(`${p + 1}`, "計算", 2, null, [`r${Math.floor(p / g)}`])) }],
        bars: [{ label: "頼む回数", value: reads, text: `${reads} 回`, kind: "その他" }, { label: "最初のページが届くまで", value: v.ask + 3 * Math.min(g, 8), kind: "ディスク" }, { label: "読んだのに使わないページ", value: sent - need, text: `${sent - need} 枚`, kind: "ディスク" }],
        say: after ? "頼む回数は減りますが、まとまりが届くまで始められません。" : "1ページ届いたら、すぐ使えます。"
      };
    }
  });

  {
    /** 2つ以上の枠で読み取りを1つずつ進める。守らないときは、まだ使っていない枠から空ける。 */
    const run = (v, protect) => {
      const frames = range(v.frames, () => null), events = [], log = [];
      let clock = 0, reads = 0, wasted = 0;
      for (let i = 0; i < 4; i++) {
        events.push(["行", `行${i + 1}`]);
        if (i < 3) events.push(["先読み", `行${i + 2}`]);
        for (let k = 0; k < v.others; k++) events.push(["古い版", `版${i + 1}-${k + 1}`]);
        if (v.back) events.push(["行へ戻る", `行${i + 1}`]);
      }
      for (const [why, page] of events) {
        const early = why === "先読み";
        let at = frames.find((f) => f?.page === page), what = "あった";
        if (!at) {
          const spot = frames.indexOf(null) >= 0 ? frames.indexOf(null) : frames.map((f, k) => [f.fresh ? (protect ? 1e6 : -1e6) + f.used : f.used, k]).sort((a, b) => a[0] - b[0])[0][1];
          if (frames[spot]?.fresh) wasted++;
          at = frames[spot] = { page, fresh: early };
          reads++;
          what = "読む";
        } else if (!early) at.fresh = false;
        at.used = clock++;
        log.push({ why, page, what, reads, wasted, frames: frames.map((f) => f && { ...f }) });
      }
      return log;
    };
    add("02o 先読みした枠を守る", {
      knobs: [{ id: "frames", label: "枠", min: 2, max: 4, value: 2, unit: "枚" }, { id: "others", label: "1行ごとの別ページの版", min: 0, max: 3, value: 1, unit: "個" }, { id: "back", label: "版を読んだ後", options: ["次の行へ進む", "元の行へ戻る"] }],
      sides: ["守らない", "使うまで守る"],
      steps: (v) => run(v, false).length,
      why: "まだ使っていない枠から空ける作りだと、古い版を読むときに、先読みしたばかりのページが消えます。使うまで守れば、読み直しがなくなる見込みです。代わりに、ほかのページが使える枠が減ります。元の行へ戻る動きがあると、そのぶん読み直します。製品で使う条件は、まだ決まっていません。",
      draw: (v, after) => {
        const log = run(v, after), now = log[v.step];
        return {
          boxes: now.frames.map((f, k) => ({ title: `枠${k + 1}`, chips: f ? [[f.page, f.page === now.page ? "now" : f.fresh ? "use" : ""], ...(f.fresh ? [["まだ使っていない", "head"]] : [])] : [], on: f?.page === now.page })),
          cells: { columns: 8, items: log.map((e, k) => [k > v.step ? "" : e.what === "読む" ? "読" : "有", k === v.step ? "now" : k > v.step ? "off" : e.what === "読む" ? "waste" : "use"]) },
          bars: [{ label: "ここまでの読み取り", value: now.reads, text: `${now.reads} 回`, kind: "ディスク" }, { label: "使わずに消えた先読み", value: now.wasted, text: `${now.wasted} 回`, kind: "ディスク" }],
          say: `${now.why}: ${now.page} は${now.what === "読む" ? "枠にないので、読みます。" : "枠にありました。"}`
        };
      },
      verdict: (v) => { const a = run(v, false).at(-1).reads, b = run(v, true).at(-1).reads; return `最後まで進めると、守らない ${a} 回、守る ${b} 回です。`; }
    });
  }

  add("05a ページごとに版を確かめる", {
    knobs: [{ id: "changed", label: "更新された行", min: 0, max: 24, value: 2, unit: "行" }, { id: "place", label: "更新の場所", options: ["まとまっている", "散らばっている"] }],
    sides: ["1行ずつ確かめる", "先にページで確かめる"],
    why: "ページの中がすべて最新で、誰からも見える行なら、ページを1回調べるだけで済む見込みです。更新が1行でもあるページは、1行ずつの確認に戻ります。更新が散らばると、ページの確認がむだになります。結果が正しいことは試作で確かめました。速さは未判定です。",
    draw: (v, after) => {
      const size = 8, pages = 6, rows = size * pages, changed = new Set(v.place ? shuffle(rows, 11).slice(0, v.changed) : range(v.changed));
      const dirty = range(pages, (p) => range(size).some((k) => changed.has(p * size + k))), checks = after ? pages + size * dirty.filter(Boolean).length : rows;
      return {
        cells: { columns: size, items: range(rows, (r) => [changed.has(r) ? "更新" : after && !dirty[Math.floor(r / size)] ? "" : "確認", changed.has(r) ? "waste" : after && !dirty[Math.floor(r / size)] ? "use" : "now"]) },
        bars: [{ label: "確かめる回数", value: checks, text: `${checks} 回` }],
        say: after ? `横1列が1ページです。${pages} ページのうち ${dirty.filter((d) => !d).length} ページは、行の確認を省けました。` : "すべての行を確かめます。"
      };
    },
    verdict: (v, a, b) => b.bars[0].value > a.bars[0].value ? "更新のないページがないので、ページの確認だけ損です。" : ""
  });

  add("06 復号した行の使い回し", {
    knobs: [{ id: "kinds", label: "読む行の種類", min: 2, max: 32, value: 10, unit: "行" }, { id: "keep", label: "残す行", min: 1, max: 16, value: 6, unit: "行" }],
    sides: ["毎回戻す", "戻した行を残す"],
    why: "保存した形から C# の値へ戻す仕事を、同じ行では1回にできる見込みです。同じ行をあまり読まないと、残した行を調べる手間とメモリだけが増えます。並んで動く更新の見え方と、残した行を誰が持つかの確認が残っていて、保留です。",
    draw: (v, after) => {
      const next = random(5), trace = range(40, () => { const r = next(); return Math.floor(r * r * v.kinds); }), hits = remember(trace, after ? v.keep : 0), decoded = hits.filter((h) => !h).length;
      return {
        cells: { columns: 10, items: trace.map((r, i) => [r + 1, hits[i] ? "use" : "waste"]) },
        bars: [{ label: "値へ戻す回数", value: decoded, text: `${decoded} 回` }, { label: "残した行を調べる回数", value: after ? trace.length : 0, text: `${after ? trace.length : 0} 回` }, { label: "残す行のメモリ", value: after ? Math.min(v.keep, new Set(trace).size) : 0, text: `${after ? Math.min(v.keep, new Set(trace).size) : 0} 行分`, kind: "割り当て" }],
        say: after ? "青のマスは、残した行がそのまま使えました。" : "同じ番号の行でも、読むたびに戻します。"
      };
    }
  });

  add("07 必要な列だけ復号", {
    knobs: [{ id: "need", label: "使う列", min: 1, max: 12, value: 3, unit: "列" }, { id: "kind", label: "列の長さ", options: ["どれも固定", "行ごとに違う"] }, { id: "later", label: "後の処理", options: ["使う列だけで済む", "後で全部の列も使う"] }],
    sides: ["全部の列を戻す", "使う列だけ戻す"],
    why: "使わない列を値へ戻さなければ、計算と文字列の割り当てが減る見込みです。列の長さが行ごとに違うと、飛ばす列の長さは読む必要があります。後で全部の列を使うなら、2回戻すことになります。製品での速さは未判定です。",
    draw: (v, after) => {
      const columns = 12, rows = 4, need = new Set(range(v.need, (k) => Math.floor(k * columns / v.need))), last = Math.max(...need);
      const passed = after && v.kind ? range(last + 1).filter((c) => !need.has(c)).length : 0, decoded = rows * (after ? need.size + (v.later ? columns : 0) : columns);
      return {
        cells: { columns, items: range(rows * columns, (i) => { const c = i % columns; return need.has(c) ? ["使う", "use"] : !after ? ["戻す", "waste"] : passed && c < last ? ["長さ", "now"] : ["", "off"]; }) },
        bars: [{ label: "値へ戻す列", value: decoded, text: `${decoded} 個` }, { label: "長さだけ読む列", value: passed * rows, text: `${passed * rows} 個` }, { label: "作る値", value: decoded * 24, text: `${decoded * 24} B（1つ24 B の例）`, kind: "割り当て" }],
        say: after ? "横1列が1行です。灰色の列は、値にしません。" : "使わない列も、値にしてから捨てます。"
      };
    }
  });

  {
    const table = (keys, buckets) => { const next = random(3), all = range(buckets, () => []); for (let i = 0; i < keys; i++) all[Math.floor(next() * buckets)].push(i + 1); return all; };
    add("08・08a 索引の大きさと衝突", {
      knobs: [{ id: "which", label: "手法", options: ["08 索引の大きさを選ぶ", "08a 衝突の多さで先読みを選ぶ"] }, { id: "power", label: "バケットの数（2の何乗）", min: 2, max: 7, value: 4 }, { id: "keys", label: "キー", min: 8, max: 96, value: 48, unit: "個" }],
      why: "08 は、バケットを増やして鎖を短くし、たどる回数を減らす見込みです。増やしすぎると、空のバケットがメモリを使います。08a は、鎖の長いバケットだけ先読みし、むだな先読みを減らす見込みです。どこで切り替えるかは、まだ決まっていません。",
      draw: (v, after) => {
        const buckets = v.which || after ? 2 ** v.power : 4, all = table(v.keys, buckets);
        if (!v.which) {
          const steps = sum(all.map((b) => b.length * (b.length + 1) / 2)) / v.keys;
          return { title: `${buckets} バケット`, cells: { columns: 16, items: all.map((b) => [b.length || "", b.length > 4 ? "waste" : b.length ? "use" : "off"]) }, bars: [{ label: "1件を探すまでにたどる数", value: steps, text: `平均 ${steps.toFixed(1)} 件`, kind: "メモリ待ち" }, { label: "索引のメモリ", value: buckets * 64, text: `${buckets * 64} B`, kind: "割り当て" }], say: "数字は、バケットに入ったキーの数です。" };
        }
        // どのキーも1回ずつ探す。見つけるまでの各段で、次の1件を先読みする。
        const on = (b) => !after || b.length >= 4, used = sum(all.filter(on).map((b) => b.length * (b.length - 1) / 2)), waste = sum(all.filter(on).map((b) => Math.max(0, b.length - 1)));
        const waits = sum(all.map((b) => b.length * (b.length + 1) / 2)) - used;
        return { title: after ? "4件以上の鎖だけ先読み" : "いつも先読み", boxes: all.slice(0, 8).map((b, i) => ({ title: `バケット${i + 1}`, chips: b, on: b.length > 0 && on(b) })), bars: [{ label: "使った先読み", value: used, text: `${used} 回`, kind: "メモリ待ち" }, { label: "むだな先読み", value: waste, text: `${waste} 回`, kind: "メモリ待ち" }, { label: "先読みなしで待つ", value: waits, text: `${waits} 回`, kind: "メモリ待ち" }], say: "目当ての行が見つかった後の先読みが、むだになります。箱は最初の8つです。" };
      },
      verdict: (v, a, b) => v.which ? (b.bars[1].value < a.bars[1].value ? "むだな先読みは減りますが、短い鎖では待ちが増えます。" : "先読みする鎖が同じなので、差がありません。") : b.bars[1].value > v.keys * 64 ? "キーより広いので、空のバケットが目立ちます。" : ""
    });
  }

  {
    const next = random(9), trace = range(64, () => { const r = next(); return Math.floor((next() < 0.5 ? r * 0.3 : r) * 16); });
    const cost = (frames) => misses(trace, frames) * 3 + frames * 0.5;
    add("08b ログの置き場の大きさ", {
      knobs: [{ id: "frames", label: "メモリに置くページ", min: 2, max: 24, value: 8, unit: "枚" }],
      sides: ["4枚", "選んだ枚数"],
      why: "置き場を広げると、同じページの読み直しが減ります。ページの要求を数えれば、足りる大きさを選べる見込みです。表がすべて載った後は、広げても読み取りは減らず、ほかの処理が使うメモリだけが減ります。大きさを自動で選ぶ部分は、保留です。",
      intro: ["ファイルのページを、メモリの置き場に載せて使います。置き場が一杯なら、いちばん長く使っていないページを出します。数字はページの番号です。"],
      marks: [["free", "空き"], ["used", "載っているページ"], ["new", "いま読んだページ"]],
      draw: (v, after) => {
        const frames = after ? v.frames : 4, hits = remember(trace, frames), reads = hits.filter((h) => !h).length, run = film(), slots = Array(frames).fill(-1), used = Array(frames).fill(-1);
        trace.forEach((page, i) => {
          let at = slots.indexOf(page), out = -1;
          const hit = at >= 0;
          if (!hit) { at = used.indexOf(Math.min(...used)); out = slots[at]; slots[at] = page; }
          used[at] = i;
          const cells = Uint8Array.from(slots, (p, k) => (p < 0 ? 0 : k === at && !hit ? 2 : 1)), words = slots.map((p) => (p < 0 ? "" : p + 1));
          run.step(hit ? 1 : 4, () => ({ groups: [cells], texts: [words], say: `${i + 1}回目。ページ${page + 1}${hit ? "は、載っていました。" : out >= 0 ? `を読み、ページ${out + 1}を出しました。` : "を読みました。"}` }), hit ? 0 : 1);
        });
        return {
          places: { ...run.places(["メモリの置き場"], [frames], 12, "ファイルを読んで待った所"), big: true },
          bars: [{ label: "ファイルから読むページ", value: reads, text: `${reads} 回`, kind: "ディスク" }, { label: "置き場のメモリ", value: frames, text: `${frames} 枚分`, kind: "割り当て" }],
          say: `${trace.length} 回の要求のうち、${reads} 回はファイルから読みます。`
        };
      },
      curve: { knob: "frames", x: "置くページ", y: "読む時間と用意の手間", from: 2, to: 24, series: [{ name: "選んだ枚数", f: (x) => cost(Math.round(x)) }, { name: "4枚", f: () => cost(4) }] },
      verdict: (v) => v.frames > 16 ? "表は16ページなので、これ以上広げても読み取りは減りません。" : ""
    });
  }

  {
    const limit = 256;
    const plan = (side, rows, room) => {
      const write = (n, way = "計算", each = 0.01) => task("書く", way, n * each), read = (n, way = "計算", each = 0.01) => task("読む", way, n * each);
      if (side === 0) return rows <= limit ? [write(rows), read(rows)] : [write(limit), task("メモリへ移す", "割り当て", 2 + rows * 0.004), write(rows - limit), read(rows)];
      if (side === 1) return rows <= room ? [task("確保", "割り当て", 1.5 + rows * 0.002), write(rows), read(rows)] : [task("確保", "割り当て", 1.5 + room * 0.002), write(room), task("ファイルへ出す", "ディスク", 100 + rows * 0.03), task("読み戻す", "ディスク", rows * 0.03), read(rows)];
      return [task("ファイルを作る", "ディスク", 100), write(rows, "ディスク", 0.03), read(rows, "ディスク", 0.03)];
    };
    add("13 置き場を選ぶ", {
      knobs: [{ id: "rows", label: "行の数", min: 8, max: 100000, value: 100, log: true, unit: "行" }, { id: "room", label: "メモリに置ける行", min: 1000, max: 100000, value: 10000, log: true, unit: "行" }],
      unit: "µs（目安）",
      sides: ["スタック", "メモリ", "ファイル"],
      why: "小さい入力は、スタックに置けば確保の手間がなくなる見込みです。スタックは狭いので、あふれると移し直します。メモリの予算を超えると分かっているなら、初めからファイルへ書くほうが二度手間になりません。参照を含む行と、途中で伸びるときの予算の確認が残り、保留です。",
      draw: (v, _, side) => ({
        lanes: [{ name: "置いて読む", tasks: plan(side, v.rows, v.room) }],
        say: side === 0 ? (v.rows <= limit ? "スタックに収まりました。" : `${limit} 行を超えたので、途中でメモリへ移します。`) : side === 1 ? (v.rows <= v.room ? "メモリに収まりました。" : "予算を超えたので、途中からファイルへ出します。") : "行の数が見えなくても失敗しませんが、作る手間が大きいです。"
      }),
      curve: { knob: "rows", x: "行の数", y: "時間の目安", from: 8, to: 100000, log: true, series: ["スタック", "メモリ", "ファイル"].map((name, side) => ({ name, f: (x, v) => sum(plan(side, x, v.room).map((t) => t.ms)) })) }
    });
  }

  add("15 分岐の置き方とコード量", {
    knobs: [{ id: "flags", label: "切り替える条件", min: 1, max: 6, value: 2, unit: "個" }, { id: "rows", label: "行の数", min: 10, max: 100000, value: 1000, log: true, unit: "行" }],
    sides: ["ループの中で分ける", "ループの外で分ける"],
    why: "同じ条件を行ごとに調べず、先に1回だけ調べる見込みです。ただし条件の組み合わせごとにループが要り、機械語は倍々に増えます。機械語を作る時間も増えるので、行が少ないと損です。両方の段で分ける比較が、まだ終わっていません。",
    draw: (v, after) => {
      const copies = after ? 2 ** v.flags : 1, checks = after ? v.flags : v.rows * v.flags, size = after ? copies * 60 : 60 + v.flags * 12, work = v.rows * 6 + checks * 2 + size * 8;
      return {
        code: after ? `if (条件1${v.flags > 1 ? " && …" : ""})\n    foreach (var x in rows) …\nelse\n    foreach (var x in rows) …   // 全部で ${copies} 本` : `foreach (var x in rows)\n{\n    if (条件1) …\n${v.flags > 1 ? `    …   // 条件は ${v.flags} 個\n` : ""}}`,
        bars: [{ label: "条件を調べる回数", value: checks, text: `${checks.toLocaleString("ja")} 回` }, { label: "機械語の量", value: size, text: `${size.toLocaleString("ja")} B の例`, kind: "その他" }, { label: "作る手間も入れた命令の目安", value: work }],
        say: after ? "行ごとの判定はなくなり、ループの本数が増えます。" : "ループは1本で済みますが、行ごとに同じ条件を調べます。"
      };
    },
    verdict: (v, a, b) => b.bars[2].value > a.bars[2].value ? "この行数では、機械語を作る手間のほうが大きくなります。" : "行が多いので、作る手間を取り戻せます。"
  });

  {
    const table = 64, wanted = [[3, 3], [30, 40], [20, 3], [32, 64], [40, 2], [14, 12]];
    const spans = (v) => wanted.map(([center, width]) => { const w = Math.max(1, Math.round(width * v.wide / 100)); const lo = Math.max(0, Math.round(center - w / 2)); return [lo, Math.min(table - 1, lo + w - 1)]; });
    const price = (span, v) => ({ index: (span[1] - span[0] + 1) * v.jump, full: table / 8 });
    add("16a 範囲で索引か全件かを選ぶ", {
      knobs: [{ id: "wide", label: "範囲の広さ", min: 10, max: 200, step: 10, value: 100, unit: "%" }, { id: "jump", label: "索引で1行を取る重さ", min: 0.2, max: 4, step: 0.2, value: 1 }],
      steps: wanted.length,
      sides: ["いつも索引", "いつも全件", "行ごとに選ぶ"],
      why: "狭い範囲は索引が得で、広い範囲は全部を順に読むほうが得です。外側の行ごとに範囲が違うなら、1行ずつ選べば両方の得を取れる見込みです。どの範囲も同じような広さなら、選ぶ手間だけが増えます。採否は未判定です。",
      draw: (v, _, side) => {
        const all = spans(v), use = (s) => { const p = price(s, v); return side === 0 || side === 2 && p.index < p.full; }, cost = (s) => (use(s) ? price(s, v).index : price(s, v).full) + (side === 2 ? 0.3 : 0);
        const [lo, hi] = all[v.step], index = use(all[v.step]);
        return {
          cells: { columns: 16, items: range(table, (r) => [r, r >= lo && r <= hi ? "use" : index ? "off" : "waste"]) },
          bars: [{ label: "この行の手間", value: cost(all[v.step]), kind: "ディスク" }, { label: "外側の6行を合わせた手間", value: sum(all.map(cost)), kind: "ディスク" }],
          say: `外側の${v.step + 1}行目が欲しい範囲は ${lo}〜${hi}。${index ? "索引で、要る行だけ取ります。" : "全部を順に読み、だいだい色の行は捨てます。"}`
        };
      },
      verdict: (v) => { const t = [0, 1, 2].map((side) => sum(spans(v).map((s) => { const p = price(s, v); return side === 0 ? p.index : side === 1 ? p.full : Math.min(p.index, p.full) + 0.3; }))); return t[2] <= Math.min(t[0], t[1]) ? "行ごとに選ぶ方式が、いちばん軽くなります。" : "この条件では、どれか1つに決めたほうが軽くなります。"; }
    });
  }

  add("17 右側の枝を先に作る", {
    knobs: [{ id: "left", label: "外側を読む時間", min: 1, max: 30, value: 12 }, { id: "right", label: "右の枝を読む時間", min: 1, max: 30, value: 10 }, { id: "cores", label: "使えるコア", options: ["2つ", "1つ"] }, { id: "empty", label: "外側の行", options: ["ある", "1行もない"] }],
    sides: ["必要になってから作る", "先に作り始める"],
    why: "右の枝が外側の行に頼らないなら、外側を読む間に準備できる見込みです。コアが1つなら重なりません。外側が空なら、右の準備がすべてむだになります。試したビューでは10組のうち6組だけが速く、別のビューでは差が出ませんでした。切り替えの条件が決まらず、保留です。",
    draw: (v, after) => {
      const right = [task("右を読む", "ディスク", v.right), task("表を作る", "計算", 5, "built")], left = task("外側を読む", "ディスク", v.left, "left"), join = v.empty ? [] : [task("突き合わせる", "計算", 8, null, ["left", "built"])];
      if (!after) return { lanes: [{ name: "問い合わせ", tasks: [left, ...(v.empty ? [] : [...right, ...join])] }], say: v.empty ? "外側が空なので、右は作りません。" : "外側を見てから、右の枝を作ります。" };
      const start = task("始める", "その他", 1);
      return { lanes: v.cores ? [{ name: "問い合わせ", tasks: [start, ...right, left, ...join] }] : [{ name: "問い合わせ", tasks: [left, ...join] }, { name: "右の枝", tasks: [start, ...right] }], say: v.empty ? "外側が空なので、右の仕事はむだでした。" : v.cores ? "コアが1つなので、順番が変わるだけです。" : "外側と右の枝が、同時に進みます。" };
    }
  });

  add("18 一致した範囲を覚える", {
    knobs: [{ id: "order", label: "キーの並び", options: ["同じキーが続く", "2つが交互", "離れて戻る"], value: 1 }, { id: "keep", label: "覚える数", min: 2, max: 10, value: 4, unit: "個" }, { id: "price", label: "探す手間", min: 1, max: 20, value: 8 }],
    sides: ["毎回探す", "直前だけ覚える", "いくつも覚える"],
    why: "同じキーの相手は、毎回同じ範囲にあります。範囲を覚えれば、索引を探す仕事を省ける見込みです。直前の1つだけでは、キーが交互に来ると一度も当たりません。実際のビューで速さが安定せず、その方式は却下しました。いくつも覚える方式は、覚えておく期間とメモリの確認が残り、保留です。",
    draw: (v, _, side) => {
      const trace = range(24, (i) => (v.order === 0 ? Math.floor(i / 4) : v.order === 1 ? Math.floor(i / 8) * 2 + i % 2 : i % 6)), hits = remember(trace, [0, 1, v.keep][side]), found = hits.filter(Boolean).length, search = trace.length - found, held = side ? Math.min([0, 1, v.keep][side], new Set(trace).size) : 0;
      return {
        cells: { columns: 12, items: trace.map((k, i) => ["ABCDEFGH"[k], hits[i] ? "use" : "waste"]) },
        bars: [{ label: "索引を探す回数", value: search, text: `${search} 回` }, { label: "手間の合計", value: search * v.price + (side ? trace.length * (side === 2 ? 1.5 : 0.5) : 0) }, { label: "覚えておく範囲", value: held, text: `${held} 個`, kind: "割り当て" }],
        say: side ? `青の ${found} 回は、覚えた範囲を使えました。` : "同じキーでも、最初から探します。"
      };
    },
    verdict: (v, a, b) => { const c = b.bars[0].value === 24 ? "直前だけの方式は、一度も当たりません。" : ""; return v.order === 2 && v.keep < 6 ? `${c}6種類が回るので、${v.keep} 個では戻る前に捨ててしまいます。` : c; }
  });

  {
    const cost = (side, rows, at) => (side === 0 ? rows * 3 : side === 1 ? 40 + rows * 0.5 : rows <= at ? rows * 3.2 : at * 3.2 + 40 + (rows - at) * 0.5);
    add("19 実行中に方式を替える", {
      knobs: [{ id: "rows", label: "実際に来た行", min: 1, max: 80, value: 40, unit: "行" }, { id: "at", label: "替える行数", min: 1, max: 40, value: 10, unit: "行" }],
      sides: ["ずっと直接探す", "初めに表を作る", "数えて途中で替える"],
      why: "行の数は、動かすまで分かりません。少しの間は直接探し、多いと分かったら表を作れば、大きな外れを避けられる見込みです。数える手間があるので、一番良い方式を初めから選んだときよりは遅くなります。替えた後に、出した行を重ねて出さない確認が残り、保留です。",
      draw: (v, _, side) => {
        const first = side === 0 || side === 2 ? (side === 0 ? v.rows : Math.min(v.rows, v.at)) : 0, rest = v.rows - first;
        return { lanes: [{ name: "探す仕事", tasks: [...(first ? [task(`直接探す ${first}行`, "メモリ待ち", first * 3), ...(side === 2 ? [task("数える", "その他", first * 0.2)] : [])] : []), ...(rest ? [task("表を作る", "計算", 40), task(`表で探す ${rest}行`, "メモリ待ち", rest * 0.5)] : [])] }], say: side === 2 ? (rest ? `${v.at} 行を超えたので、表に替えました。` : "少なかったので、表を作らずに終わりました。") : side ? "行が少なくても、先に表を作ります。" : "行が多くても、1行ずつ探します。" };
      },
      curve: { knob: "rows", x: "実際に来た行", y: "時間の目安", from: 1, to: 80, series: ["ずっと直接探す", "初めに表を作る", "途中で替える"].map((name, side) => ({ name, f: (x, v) => cost(side, x, v.at) })) }
    });
  }

  {
    const tables = new Map();
    /** 同じキーで3つの表を実際に作り、作る手間と、1件を探すまでに比べた回数を数える。 */
    const build = (n) => {
      if (tables.has(n)) return tables.get(n);
      const next = random(21), keys = [...new Set(range(n * 3, () => 1 + Math.floor(next() * 900)))].slice(0, n), size = 2 ** Math.ceil(Math.log2(n)), wide = size * 2;
      const fill = (buckets, seed) => { const all = range(buckets, () => []); for (const k of keys) all[Math.imul(k + seed, 2654435761) >>> (32 - Math.log2(buckets))].push(k); return all; };
      const average = (all) => sum(all.map((b) => b.length * (b.length + 1) / 2)) / keys.length;
      const plain = fill(size, 0), best = range(16, (s) => fill(wide, s)).reduce((a, b) => (average(b) < average(a) ? b : a));
      let compares = 0;
      const sorted = [...keys].sort((a, b) => { compares++; return a - b; });
      const path = (key) => { const seen = []; for (let lo = 0, hi = sorted.length - 1; lo <= hi;) { const m = lo + hi >> 1; seen.push(m); if (sorted[m] === key) break; if (sorted[m] < key) lo = m + 1; else hi = m - 1; } return seen; };
      const made = [{ make: keys.length * 2, each: 1 + average(plain), cells: plain.map((b) => [b.length || "", b.length > 1 ? "waste" : b.length ? "use" : "off"]) }, { make: keys.length * 16 * 2, each: 1 + average(best), cells: best.map((b) => [b.length || "", b.length > 1 ? "waste" : b.length ? "use" : "off"]) }, { make: compares, each: sum(sorted.map((k) => path(k).length)) / sorted.length, cells: sorted.map((k, i) => { const at = path(sorted.at(-1)).indexOf(i); return [k, at < 0 ? "" : "now"]; }) }];
      tables.set(n, made);
      return made;
    };
    add("20 ハッシュ・読み専用ハッシュ・二分探索", {
      knobs: [{ id: "keys", label: "キーの数", min: 4, max: 64, value: 24, unit: "個" }, { id: "looks", label: "探す回数", min: 1, max: 100000, value: 100, log: true, unit: "回" }],
      sides: ["ハッシュ", "読み専用ハッシュ", "二分探索"],
      why: "同じ行の並びで、探し方だけを替えて比べます。読み専用ハッシュは、衝突の少ない並べ方を時間をかけて選ぶので、何度も探すときに得な見込みです。二分探索は、作る手間が小さく、メモリも余りません。主キーが重ならないだけでは、番号が続いているとは言えないので、番号で直接引く方式は使えません。採否は未判定です。",
      draw: (v, _, side) => {
        const t = build(v.keys)[side];
        return { cells: { columns: 16, items: t.cells }, bars: [{ label: "作る手間", value: t.make, text: `${t.make} 回` }, { label: "1回探す手間", value: t.each, text: `平均 ${t.each.toFixed(1)} 回` }, { label: "全部の手間", value: t.make + v.looks * t.each }], say: side === 2 ? `色のマスを順に比べ、${t.cells.at(-1)[0]} を見つけます。` : side ? "16通りの並べ方を試し、重なりの少ない物を選びました。" : "だいだい色のマスは、2つ以上のキーが重なったバケットです。" };
      },
      verdict: (v) => { const total = build(v.keys).map((t) => t.make + v.looks * t.each); return `この条件では「${["ハッシュ", "読み専用ハッシュ", "二分探索"][total.indexOf(Math.min(...total))]}」が軽くなります。`; }
    });
  }

  {
    const plan = (side, v, room = v.room) => {
      const { right: r, left: l } = v, out = side === 0 ? 1 : Math.max(0, 1 - room / r), passes = Math.max(1, Math.ceil(r / room - 1e-9));
      if (side === 2) return [["右を読む", r], ["左を読む", l * passes]];
      return [["右を読む", r], ["右を分けて書く", r * out], ["左を読む", l], ["左を分けて書く", l * out], ["読み戻す", (r + l) * out]];
    };
    add("20b 溢れる結合の方式", {
      knobs: [{ id: "room", label: "使えるメモリ", min: 2, max: 40, value: 12, unit: "ページ" }, { id: "right", label: "右の表", min: 4, max: 40, value: 24, unit: "ページ" }, { id: "left", label: "左の表", min: 4, max: 60, value: 40, unit: "ページ" }],
      sides: ["全部を分けて出す", "入る分は残す", "左を何周も読む"],
      why: "右の表がメモリに入らないとき、どれだけファイルへ書くかで時間が変わります。入る分を残せば、書く量が減る見込みです。左が小さければ、何も書かずに左を何周も読む方法もあります。実際の費用と、結果の順番を守れるかは、これから確かめます。",
      draw: (v, _, side) => {
        const parts = plan(side, v).filter(([, n]) => n > 0);
        return { lanes: [{ name: "ディスクの仕事（ページ数）", tasks: parts.map(([name, n]) => task(name, "ディスク", n)) }], bars: [{ label: "書くページ", value: sum(parts.filter(([n]) => n.includes("書く")).map(([, n]) => n)), kind: "ディスク" }], say: side === 0 ? "メモリに余裕があっても、すべて一度書きます。" : side === 1 ? (v.room >= v.right ? "右が全部入ったので、何も書きません。" : `右の ${Math.round(v.room / v.right * 100)}% をメモリに残します。`) : `右を ${Math.ceil(v.right / v.room)} 回に分け、そのたびに左を読みます。` };
      },
      curve: { knob: "room", x: "使えるメモリ", y: "読み書きするページ", from: 2, to: 40, series: ["全部を分けて出す", "入る分は残す", "左を何周も読む"].map((name, side) => ({ name, f: (x, v) => sum(plan(side, v, x).map(([, n]) => n)) })) }
    });
  }

  {
    const grow = (rows, load, first) => {
      let size = 8, moved = 0, times = 0, count = 0;
      while (size * load < first) size *= 2;
      let slots = new Array(size).fill(0);
      const run = film(), shot = (list, key) => Uint8Array.from(list, (x) => (x ? (x === key ? 2 : 1) : 0));
      const place = (list, key) => { let at = Math.imul(key, 2654435761) >>> 0, n = 1; for (at %= list.length; list[at] && list[at] !== key; at = (at + 1) % list.length) n++; list[at] = key; return n; };
      for (let k = 1; k <= rows; k++) {
        const key = k * 37 + (k * k) % 11 * 1009;
        if (count + 1 > slots.length * load) { const old = slots.filter(Boolean); slots = new Array(slots.length * 2).fill(0); for (const x of old) place(slots, x); moved += old.length; times++; const now = shot(slots); run.step(old.length, () => ({ groups: [now.map((x) => x && 3)], busy: 0, say: `詰めてよい割合を超えました。${now.length}マスに広げて、${old.length}行を置き直しています。` }), old.length); }
        place(slots, key);
        count++;
        const now = shot(slots, key);
        run.step(1, () => ({ groups: [now], say: `${k}行を入れました。表は ${now.length} マスです。` }));
      }
      const probes = sum(slots.filter(Boolean).map((key) => place(slots, key))) / rows;
      return { slots, moved, times, probes, run };
    };
    add("20c 表の込み具合と最初の大きさ", {
      knobs: [{ id: "rows", label: "入る行", min: 4, max: 96, value: 40, unit: "行" }, { id: "guess", label: "初めの見積もり", min: 1, max: 96, value: 40, unit: "行" }, { id: "load", label: "詰めてよい割合", min: 40, max: 95, value: 70, unit: "%" }],
      sides: ["小さく始める", "見積もりで始める"],
      why: "表を広げるたびに、入っている行をすべて置き直します。初めの大きさが合っていれば、置き直しがなくなる見込みです。詰めすぎると、空きを探す回数が増えます。見積もりが大きすぎると、空きのメモリがむだになります。割合を自動で決める部分は、未判定です。",
      intro: ["検索表に行を入れていきます。込みすぎると探すのが遅くなるので、決めた割合を超えたら2倍に広げ、入っている行を全部置き直します。"],
      marks: [["free", "空いているマス"], ["used", "行"], ["new", "いま入れた行"], ["moving", "置き直している行"]],
      draw: (v, after) => {
        const t = grow(v.rows, v.load / 100, after ? v.guess : 1), size = (side) => grow(v.rows, v.load / 100, side ? v.guess : 1).slots.length;
        return { places: t.run.places(["検索表"], [Math.max(size(0), size(1))], 32, "置き直して止まった所（高さと幅は、置き直した行の数）"), bars: [{ label: "広げて置き直した行", value: t.moved, text: `${t.moved} 行（${t.times} 回広げた）`, kind: "割り当て" }, { label: "1件を探すマス", value: t.probes, text: `平均 ${t.probes.toFixed(2)} 個`, kind: "メモリ待ち" }, { label: "表の大きさ", value: t.slots.length, text: `${t.slots.length} マス`, kind: "割り当て" }], say: `最後の表は ${t.slots.length} マス。${v.rows} マスが埋まりました。` };
      },
      verdict: (v, a, b) => b.bars[2].value > a.bars[2].value ? "見積もりが大きすぎて、空きが増えました。" : b.bars[0].value < a.bars[0].value ? "置き直しが減りました。" : "この見積もりでは、置き直しは減りません。"
    });
  }

  add("20d 有無だけの結合で重複を持たない", {
    knobs: [{ id: "kinds", label: "キーの種類", min: 1, max: 24, value: 5, unit: "個" }, { id: "extra", label: "ほかの条件", options: ["キーが合えばよい", "行の値も調べる"] }],
    sides: ["右の行を全部持つ", "キーだけ持つ"],
    lead: "EXISTS（相手がいるかだけを知りたい問い合わせ）は、キーだけ残す",
    why: "相手がいるかどうかだけなら、同じキーの行は1つで足ります。持つ量が減り、メモリからあふれにくくなる見込みです。キーがどれも違うと、重なりを調べる手間が増えるだけです。行の値も調べる条件があると、省けません。速さは条件で逆転したので、保留です。",
    draw: (v, after) => {
      const next = random(13), keys = range(24, (i) => (i < v.kinds ? i : Math.floor(next() * v.kinds))), only = after && !v.extra, groups = range(v.kinds, (k) => keys.flatMap((x, i) => (x === k ? [i + 1] : []))), held = only ? v.kinds : 24;
      return {
        boxes: groups.slice(0, 12).map((rows, k) => ({ title: `キー${k + 1}`, chips: only ? [["あり", "use"]] : rows.map((r) => `行${r}`) })),
        rows: [["右の行", 24], only ? ["キーの表", "調べる", 24, v.kinds, { drop: true }] : ["行の表", "入れる", 24, 24], ["持つ行", held]], bars: [{ label: "持つ量", value: held * (only ? 8 : 48), text: `${held * (only ? 8 : 48)} B（行40 B、キー8 B の例）`, kind: "割り当て" }, { label: "重なりを調べる回数", value: only ? 24 : 0, text: `${only ? 24 : 0} 回` }],
        say: only ? "2つ目からの同じキーは、入れません。" : after ? "行ごとに条件の答えが違うので、全部持つしかありません。" : "使わない行の中身も、最後まで持ちます。"
      };
    }
  });

  {
    const next = random(17), left = range(96, () => [Math.floor(next() * 24), next()]);
    const run = (v, refill) => {
      const goal = v.order ? Infinity : v.limit, parts = Math.ceil(24 / v.room), match = (key, luck) => luck * 100 < v.match && key >= 0, jobs = [];
      let found = 0, starts = 0, disk = 0;
      const add = (name, pages) => { disk += pages; jobs.push(task(name, "ディスク", pages)); };
      const scan = (keep) => { let seen = 0; for (const [key, luck] of left) { if (found >= goal) break; seen++; if (keep(key) && match(key, luck)) found++; } starts++; return seen / 4; };
      if (v.room >= 24) { add("右を読む", 6); add("左を読む", scan(() => true)); } else if (refill) {
        for (let p = 0; p < parts && found < goal; p++) { add(`右${p + 1}`, Math.min(v.room, 24 - p * v.room) / 4); add(`左 ${p + 1}周目`, scan((k) => Math.floor(k / v.room) === p)); }
      } else {
        add("右を読む", 6); add("右を書く", 6); add("左を読む", 24); add("左を書く", 24);
        for (let p = 0; p < parts && found < goal; p++) { const own = left.filter(([k]) => k % parts === p); let seen = 0; for (const [key, luck] of own) { if (found >= goal) break; seen++; if (match(key, luck)) found++; } add(`組${p + 1}を読み戻す`, (range(24).filter((k) => k % parts === p).length + seen) / 4); }
      }
      if (v.order) jobs.push(task("並べる", "計算", 2));
      return { jobs, disk, starts, found };
    };
    add("20e LIMIT 付き結合の作り直し", {
      knobs: [{ id: "limit", label: "欲しい行（LIMIT）", min: 1, max: 96, value: 8, unit: "行" }, { id: "room", label: "メモリに入る右の行", min: 2, max: 24, value: 8, unit: "行" }, { id: "match", label: "条件に合う割合", min: 5, max: 100, value: 60, unit: "%" }, { id: "order", label: "順番の指定", options: ["なし", "ORDER BY あり"] }],
      sides: ["分けてファイルへ出す", "表を作り直して読む"],
      why: "欲しい行がすぐ集まるなら、ファイルへ出す前に終われます。離した試作では、時間が縮みました。見送ったのは、標準の160件の実行計画に、この形が1件もなかったからです。通常のビューは件数の指定を受け付けません。順番の指定があると途中で止められず、止めると行を落とす例も見つかりました。",
      draw: (v, after) => {
        const r = run(v, after);
        return { lanes: [{ name: "問い合わせ", tasks: r.jobs }], bars: [{ label: "読み書きするページ", value: r.disk, kind: "ディスク" }, { label: "左の表を読み始めた回数", value: r.starts, text: `${r.starts} 回`, kind: "ディスク" }], say: v.room >= 24 ? "右がすべて入ったので、どちらも同じです。" : after ? "右を少しずつ入れ替え、そのたびに左を読み直します。" : "先に両方を分けて書き、組ごとに読み戻します。" };
      }
    });
  }

  {
    const size = 64, keys = range(size, (i) => i * 3 + 1);
    const probe = (at) => { const seen = []; for (let lo = 0, hi = size - 1; lo <= hi;) { const m = lo + hi >> 1; seen.push(m); if (m === at) break; if (m < at) lo = m + 1; else hi = m - 1; } return seen; };
    const pages = (at) => new Set(probe(at).map((i) => i >> 3)).size;
    add("20f 二分探索の索引をメモリへ移す", {
      knobs: [{ id: "looks", label: "探す回数", min: 1, max: 100, value: 30, unit: "回" }, { id: "move", label: "移す回", min: 1, max: 40, value: 6, unit: "回目" }],
      steps: 6,
      sides: ["ファイルのまま探す", "途中でメモリへ移す", "初めにメモリへ置く"],
      why: "ファイルの索引は、1回探すたびに離れたページを読みます。残りの回数が多いなら、全部をメモリへ移すほうが読む量は減る見込みです。すぐ終わる問い合わせでは、移す読み取りとメモリがむだになります。いつ移すかを決める部分は、未判定です。",
      draw: (v, _, side) => {
        const targets = range(v.looks, (i) => i * 29 % size), onDisk = side === 0 ? v.looks : side === 1 ? Math.min(v.looks, v.move) : 0, moved = side === 2 || side === 1 && v.looks > v.move, reads = sum(targets.slice(0, onDisk).map(pages)) + (moved ? 8 : 0), path = probe(45), shown = path.slice(0, v.step + 1);
        return {
          cells: { columns: 8, items: keys.map((k, i) => [k, shown.at(-1) === i ? "now" : shown.includes(i) ? "use" : shown.some((p) => p >> 3 === i >> 3) && side === 0 ? "waste" : "off"]) },
          bars: [{ label: "ファイルから読むページ", value: reads, text: `${reads} 枚`, kind: "ディスク" }, { label: "索引に使うメモリ", value: moved ? 8 : 1, text: `${moved ? 8 : 1} ページ分`, kind: "割り当て" }],
          say: side === 0 ? `${keys[45]} を探します。横1列が1ページで、ここまでに ${new Set(shown.map((i) => i >> 3)).size} ページを読みました。` : side === 1 ? (moved ? `${v.move} 回探した後で、全部を移します。` : "移す前に、問い合わせが終わりました。") : "8ページをまとめて読み、その後はファイルを読みません。"
        };
      },
      verdict: (v, a, b) => b.bars[0].value < a.bars[0].value ? "途中で移すと、読むページが減ります。" : "この回数では、移しても読むページは減りません。"
    });
  }

  add("21 走査と索引作りを共有", {
    knobs: [{ id: "people", label: "似た枝の数", min: 2, max: 5, value: 3, unit: "本" }, { id: "differ", label: "枝ごとの条件の違い", min: 0, max: 100, value: 20, unit: "%" }, { id: "read", label: "表を読む時間", min: 1, max: 20, value: 8 }],
    sides: ["枝ごとに読む", "1回読んで分ける"],
    why: "同じ表を何度も読まず、索引も1つで済むので、読み取りと割り当てが減る見込みです。条件が違うほど、共有する索引は大きくなり、枝ごとに絞り直す仕事が増えます。試作で割り当ては減りましたが、速さはやり直すたびに逆転したので、保留です。",
    draw: (v, after) => {
      const names = range(v.people, (i) => `枝${i + 1}`), d = v.differ / 100;
      if (!after) return { lanes: [{ name: "問い合わせ", tasks: names.flatMap((n) => [task(`${n}: 読む`, "ディスク", v.read), task("索引を作る", "計算", 4), task("使う", "計算", 3)]) }], bars: [{ label: "作る索引", value: v.people * 100, text: `${v.people} 個、${v.people * 100} 行の例`, kind: "割り当て" }], say: "似た枝が、同じ表を何度も読みます。" };
      const rows = Math.round(100 * (1 + d * (v.people - 1)));
      return { lanes: [{ name: "問い合わせ", tasks: [task("1回だけ読む", "ディスク", v.read), task("大きい索引を作る", "計算", 4 * rows / 100), ...names.flatMap((n) => [task(`${n}: 絞り直す`, "計算", 6 * d * v.people), task("使う", "計算", 3)])] }], bars: [{ label: "作る索引", value: rows, text: `1 個、${rows} 行の例`, kind: "割り当て" }], say: "どの枝の行も入る索引を1つ作り、枝ごとに絞ります。" };
    }
  });

  add("22 結合の表の列を減らす", {
    knobs: [{ id: "keep", label: "後で使う列", min: 1, max: 11, value: 4, unit: "列" }, { id: "rows", label: "右の行", min: 5, max: 200, value: 86, unit: "行" }, { id: "source", label: "元の行", options: ["ここで作る", "すでにメモリにある"] }],
    sides: ["11列を持つ", "使う列だけ持つ"],
    why: "結合の表は、突き合わせが終わるまで残ります。使わない列を持たなければ、残るメモリが減る見込みです。試作では、時間の差は小さい物でした。元の行がすでにメモリにあるなら、指すだけのほうが軽く、写すと増えます。製品への組み込みは決まっていません。",
    draw: (v, after) => {
      const point = !after && v.source === 1, each = after ? v.keep : 11, bytes = v.rows * (point ? 8 : each * 16), copied = point ? 0 : v.rows * each;
      return {
        cells: { columns: 11, items: range(44, (i) => { const c = i % 11; return c < v.keep ? [`列${c + 1}`, "use"] : after ? ["", "off"] : [`列${c + 1}`, "waste"]; }) },
        bars: [{ label: "新しく使うメモリ", value: bytes, text: `${bytes.toLocaleString("ja")} B（1列16 B の例）`, kind: "割り当て" }, { label: "写す値", value: copied, text: `${copied.toLocaleString("ja")} 個` }],
        say: after ? "灰色の列は、結合の表に入れません。" : point ? "元の行を指すだけなので、写しません。" : "だいだい色の列は、最後まで使いません。"
      };
    },
    verdict: (v, a, b) => b.bars[0].value > a.bars[0].value ? "元の行を指すより、写したほうが多く使います。" : ""
  });

  {
    const wide = 12;
    add("23・23a・23c 参照か写しか", {
      knobs: [{ id: "which", label: "手法", options: ["23 元の行・縮めた値・縮めた行", "23a 前の段の置き場を指す", "23c 何段もたどる参照"] }, { id: "depth", label: "元になる段の数", min: 1, max: 6, value: 3, unit: "段" }, { id: "need", label: "使う列", min: 1, max: 12, value: 3, unit: "列" }, { id: "uses", label: "1行を使う回数", min: 1, max: 20, value: 4, unit: "回" }],
      sides: ["元を指す", "使う列を値で写す", "小さい行を作って指す"],
      why: "指すだけなら写す手間がなく、使う列が多いほど得な見込みです。その代わり、読むたびに元をたどり、元の行がすべて残ります。写せばたどらずに読めますが、写す量が増えます。段が深いほど、たどる損も写す損も大きくなります。どちらが得かは、行の幅、使う回数、元が残る長さで変わり、まだ決まっていません。",
      draw: (v, _, side) => {
        const rows = 10, ref = 8, cell = 8;
        // 段ごとに、写す量・新しい置き場・1回読むときにたどる数・元が残る量を数える。
        let copied, made, hops, held, boxes;
        if (v.which === 0) {
          copied = side === 0 ? rows * v.depth * ref : rows * v.need * cell + (side === 2 ? rows * ref : 0);
          hops = side === 0 ? Math.min(v.depth, v.need) : side === 2 ? 1 : 0;
          held = side === 0 ? rows * wide * cell * v.depth : 0;
          made = side === 2 ? rows : 0;
          boxes = [...range(v.depth, (d) => ({ title: `元の表${d + 1}`, chips: side ? [["もう要らない", "off"]] : [`${wide}列の行`, ["残す", "waste"]] })), { title: "結合した行", on: true, chips: side === 0 ? range(v.depth, (d) => [`→表${d + 1}`, "now"]) : side === 1 ? range(Math.min(v.need, 6), (c) => [`値${c + 1}`, "use"]) : [["→小さい行", "now"]] }];
        } else if (v.which === 1) {
          copied = side === 0 ? rows * ref : rows * v.need * cell * v.depth + (side === 2 ? rows * ref * v.depth : 0);
          hops = side === 1 ? 0 : 1;
          held = side === 0 ? rows * wide * cell : 0;
          made = side === 2 ? rows * v.depth : 0;
          boxes = [{ title: "最初に作った置き場", chips: side ? [["返せる", "off"]] : [`${rows}行`, ["広げると参照が切れる", "waste"]] }, ...range(v.depth, (d) => ({ title: `${d + 1}つ後の段`, on: true, chips: side === 0 ? [["→最初の置き場", "now"]] : side === 1 ? [[`${rows}行を写す`, "use"]] : [[`小さい行 ${rows}個`, "use"]] }))];
        } else {
          copied = side === 0 ? rows * ref * v.depth : rows * v.need * cell + (side === 2 ? rows * ref : 0);
          hops = side === 0 ? v.depth : side === 2 ? 1 : 0;
          held = side === 0 ? rows * (wide * cell + ref * (v.depth - 1)) : 0;
          made = side === 2 ? rows : 0;
          boxes = side === 0 ? [...range(v.depth, (d) => ({ title: `${v.depth - d}段目`, chips: [[d === v.depth - 1 ? "→元の行" : `→${v.depth - d - 1}段目`, "now"]], on: d === 0 })), { title: "元の行", chips: [`${wide}列`] }] : [{ title: "最後の段", on: true, chips: side === 1 ? range(Math.min(v.need, 6), (c) => [`値${c + 1}`, "use"]) : [["→小さい行", "now"]] }, { title: "途中の段と元の行", chips: [["もう要らない", "off"]] }];
        }
        const follow = hops * v.uses * rows;
        return { boxes, bars: [{ label: "写す量", value: copied, text: `${copied} B` }, { label: "読むときにたどる回数", value: follow, text: `${follow} 回`, kind: "メモリ待ち" }, { label: "元が残る量", value: held, text: `${held} B`, kind: "割り当て" }, { label: "作る小さい行", value: made, text: `${made} 個`, kind: "割り当て" }], say: side === 0 ? "写す量は小さく、元の行を手放せません。" : side === 1 ? "たどらずに読めます。使う列が多いと、写す量が増えます。" : "渡すのは参照1つです。行ごとに小さい物を作ります。" };
      }
    });
  }

  add("24a 行の位置を並べて読む", {
    knobs: [{ id: "hits", label: "索引で見つけた行", min: 2, max: 64, value: 32, unit: "行" }, { id: "frames", label: "メモリに置けるページ", min: 1, max: 16, value: 2, unit: "枚" }, { id: "back", label: "結果の順番", options: ["どの順でもよい", "索引の順に戻す"] }],
    sides: ["見つけた順に読む", "ファイルの順に読む"],
    why: "索引で見つけた行は、ファイルの中で散らばっています。位置を集めて並べれば、同じページの行をまとめて読める見込みです。行が少ないと、並べる手間だけが増えます。索引の順が要るなら、後でもう一度並べます。採否は未判定です。",
    draw: (v, after) => {
      const found = shuffle(128, 31).slice(0, v.hits);
      let compares = 0;
      const order = after ? [...found].sort((a, b) => { compares++; return a - b; }) : found;
      if (after && v.back) range(v.hits).sort((a, b) => { compares++; return found.indexOf(order[a]) - found.indexOf(order[b]); });
      const trace = order.map((r) => r >> 3), hits = remember(trace, v.frames), reads = hits.filter((h) => !h).length;
      return { cells: { columns: 16, items: trace.map((p, i) => [p + 1, hits[i] ? "use" : "waste"]) }, bars: [{ label: "読むページ", value: reads, text: `${reads} 回`, kind: "ディスク" }, { label: "並べるための比べる回数", value: compares, text: `${compares} 回` }, { label: "位置を集めるメモリ", value: after ? v.hits * (v.back ? 12 : 8) : 0, text: `${after ? v.hits * (v.back ? 12 : 8) : 0} B`, kind: "割り当て" }], say: "数字はページの番号です。だいだい色は読み取り、青はメモリにあった行です。" };
    },
    verdict: (v, a, b) => a.bars[0].value === b.bars[0].value ? "読むページは減らず、並べる手間だけ損です。" : `読むページが ${a.bars[0].value - b.bars[0].value} 回減ります。`
  });

  {
    const count = (v) => { const orders = range(4, (c) => (c < v.none ? 0 : v.each)), out = sum(orders.map((n) => Math.max(1, n))); return { orders, out, matched: sum(orders) }; };
    add("31b 左結合のビューを広げる", {
      knobs: [{ id: "none", label: "注文のない客", min: 0, max: 4, value: 1, unit: "人" }, { id: "each", label: "客ごとの注文", min: 1, max: 4, value: 2, unit: "件" }],
      sides: ["部品の関数に任せる", "1つのループに広げる"],
      why: "左結合の部品は中身が見えないので、その前後をまとめられません。相手のない行を null で持つ形に広げれば、関数の呼び出しと、組を入れる物がなくなる見込みです。相手がないことを null で表すので、数の列は null を持てる型へ変えます。行がすべて合うことは確かめました。速さの採否は保留です。",
      draw: (v, after) => {
        const { orders, out, matched } = count(v), names = "ABCD";
        return {
          code: after ? "foreach (var c in customers)\n{\n    var any = false;\n    foreach (var o in byCustomer[c.Id]) { any = true; yield return (c.Name, o.Total); }\n    if (!any) yield return (c.Name, null);\n}" : "customers\n    .LeftJoinPairs(orders, c => c.Id, o => o.CustomerId)\n    .Select(x => (x.Left.Name, x.Right?.Total))",
          boxes: orders.map((n, c) => ({ title: `客${names[c]}`, chips: n ? range(n, (k) => [`注文${k + 1}`, "use"]) : [["null", "waste"]] })),
          bars: [{ label: "関数の呼び出し", value: after ? 0 : 4 + matched + out, text: `${after ? 0 : 4 + matched + out} 回` }, { label: "組を入れる物", value: after ? 0 : out, text: `${after ? 0 : out} 個`, kind: "割り当て" }],
          say: after ? "相手のない客は、最後に null の行を1つ出します。" : `4人の客と ${matched} 件の注文から、${out} 行を作ります。`
        };
      }
    });
  }

  {
    const names = ["32 版と方式の選択", "32a 二種類の測定", "32d 基本の性能で範囲を絞る", "32n 組み合わせを減らす"];
    add("32・32a・32d・32n 二種類の測定と組み合わせの削減", {
      knobs: [{ id: "which", label: "手法", options: names, value: 1 }, { id: "axes", label: "変える条件の数", min: 1, max: 4, value: 3, unit: "個" }, { id: "points", label: "条件ごとの段階", min: 2, max: 8, value: 4, unit: "段" }, { id: "changed", label: "測った後の環境", options: ["同じ", "CPU か製品の版が変わった"] }],
      why: "速い方式は、機械と行の形で変わります。32 は、版が違う測定を使わないようにします。32a は、基本の性能で当たりを付け、実際の型で決めます。32d は、性能が変わりそうな所だけを測ります。32n は、全部の組み合わせを測らずに済ませます。どれも測る時間を減らす見込みですが、予想が外れる割合は、まだ確かめていません。",
      draw: (v, after) => {
        const all = v.points ** v.axes, thin = v.axes * v.points + v.axes * (v.axes - 1) / 2;
        if (v.which === 0) {
          const stale = v.changed === 1, saved = v.axes * v.points;
          return { title: after ? "版を見て選ぶ" : "保存した値をそのまま使う", boxes: [{ title: "保存した測定", chips: ["版 1", "CPU 甲", `${saved} 点`] }, { title: "いまの環境", chips: [[stale ? "版 2" : "版 1", stale ? "waste" : "use"], [stale ? "CPU 乙" : "CPU 甲", stale ? "waste" : "use"]] }, { title: "選んだ方式の根拠", on: true, chips: stale && after ? [["安全な既定の方式", "now"], "測り直す"] : [stale ? ["古い測定", "waste"] : ["この環境の測定", "use"]] }], bars: [{ label: "違う環境の値で決めた数", value: stale && !after ? saved : 0, text: `${stale && !after ? saved : 0} 点`, kind: "その他" }, { label: "測り直す点", value: stale && after ? saved : 0, text: `${stale && after ? saved : 0} 点`, kind: "その他" }], say: after ? "版と CPU が合う測定だけを使います。" : "環境が変わっても気付きません。" };
        }
        if (v.which === 1) {
          const speed = v.changed ? 1.6 : 1, hash = (10 + v.points * v.axes * (after ? 2.2 : 1)) * speed, search = (18 + v.points * v.axes * 0.8) * (v.changed ? 0.9 : 1);
          return { title: after ? "実際の型で測る" : "基本の性能から予想", bars: [{ label: "ハッシュの時間", value: hash }, { label: "二分探索の時間", value: search }, { label: "測る点", value: after ? v.points * v.axes : v.axes, text: `${after ? v.points * v.axes : v.axes} 点`, kind: "その他" }], boxes: [{ title: "選ぶ方式", on: true, chips: [[hash < search ? "ハッシュ" : "二分探索", "use"]] }], say: after ? "行の写しや比べ方の重さまで入ります。" : "メモリの速さなどの、少しの測定から計算します。" };
        }
        if (v.which === 2) {
          const n = v.points * 8, edge = Math.floor(n * (v.changed ? 0.75 : 0.4)), near = (i) => Math.abs(i - edge) <= v.axes * 2;
          const picked = range(n).filter((i) => !after || near(i) || i === 0 || i === n - 1);
          return { title: after ? "境目の近くだけ測る" : "全部の大きさを測る", cells: { columns: 16, items: range(n, (i) => [i + 1, picked.includes(i) ? (near(i) ? "use" : "waste") : "off"]) }, bars: [{ label: "測る点", value: picked.length, text: `${picked.length} 点`, kind: "その他" }], say: after ? `キャッシュの大きさから、境目は ${edge + 1} の近くと見積もりました。両端も確かめます。` : "差が出ない所も、同じように測ります。" };
        }
        const twice = v.changed ? 2 : 1, n = (after ? thin : all) * twice;
        return { title: after ? "1つずつ動かす" : "全部の組み合わせ", boxes: range(v.axes, (a) => ({ title: ["行の幅", "行の数", "探す回数", "キャッシュ"][a], chips: range(v.points, (p) => [p + 1, "use"]) })), bars: [{ label: "測る点", value: n, text: `${n.toLocaleString("ja")} 点${v.changed ? "（2つの環境）" : ""}`, kind: "その他" }], say: after ? "条件を1つずつ動かし、2つの組は1点ずつ確かめます。3つが重なる影響は見えません。" : `${range(v.axes, () => v.points).join(" × ")} 通りを測ります。` };
      },
      verdict: (v, a, b) => (v.which === 0 ? (v.changed ? "" : "環境が同じなら、差はありません。「変わった」に替えてください。") : v.which === 1 ? (a.boxes[0].chips[0][0] === b.boxes[0].chips[0][0] ? "予想と、実際の型の結果が同じです。" : "予想だけで決めると、遅い方式を選びます。") : v.which === 3 && b.bars[0].value >= a.bars[0].value ? "条件が少ないので、減りません。" : "")
    });
  }

  add("33g 最適化どうしの影響を比べる", {
    knobs: [{ id: "a", label: "A だけの短縮", min: 0, max: 60, value: 30, unit: "%" }, { id: "b", label: "B だけの短縮", min: 0, max: 60, value: 20, unit: "%" }, { id: "clash", label: "一緒に使うときの影響", min: -40, max: 100, value: 50, unit: "%" }],
    sides: ["1つずつ測る", "組み合わせも測る"],
    lead: "4つの組み合わせを固定して、同じ条件で差を見る",
    why: "1つずつ速くても、一緒に使うと同じメモリや枠を取り合い、遅くなることがあります。4つの組み合わせを順番を替えて測れば、取り合いに気付けます。これは速くする方法ではなく、悪い組み合わせを選ばないための測り方です。Benchmark.UI の一部だけで使っています。",
    draw: (v, after) => {
      const a = 100 - v.a, b = 100 - v.b, guess = a * b / 100, both = after ? guess * (1 + v.clash / 100) : guess, rows = [["何もしない", 100], ["A だけ", a], ["B だけ", b], ["A と B", both]], best = rows.reduce((x, y) => (y[1] < x[1] ? y : x))[0];
      return { bars: rows.map(([label, value], i) => ({ label, value, text: `${value.toFixed(0)}${i === 3 && !after ? "（予想）" : ""}` })), boxes: [{ title: "選ぶ組み合わせ", on: true, chips: [[best, "use"]] }], say: after ? "4つとも測るので、手間は増えます。" : "一緒に使ったときの値は、かけ算で予想します。" };
    },
    verdict: (v, a, b) => a.boxes[0].chips[0][0] === b.boxes[0].chips[0][0] ? "どちらでも、同じ組み合わせを選びます。" : `予想は「${a.boxes[0].chips[0][0]}」、測ると「${b.boxes[0].chips[0][0]}」が速い、と分かります。`
  });

  {
    const tables = (v) => [["売上", v.need, v.size], ["顧客", 12, 10], ["履歴", 2, 45]], room = 60;
    const place = (list) => { let left = room; return [...list].sort((a, b) => b[1] - a[1]).filter((t) => { if (t[2] > left) return false; left -= t[2]; return true; }).map((t) => t[0]); };
    const weight = (list, fast, gap) => sum(list.map(([n, need, size]) => need * size * (fast.includes(n) ? 1 : gap)));
    const chipOf = ([n, need, size]) => `${n} ${size}GB・日に${need}回`;
    const cases = [
      ["34 長い目で置き場所を選ぶ", (v, after) => {
        const all = tables(v), fast = after ? place(all) : ["履歴"];
        return { title: after ? "使う回数で選ぶ" : "空いた所に置く", boxes: [{ title: `速いドライブ（${room}GB）`, on: true, chips: all.filter((t) => fast.includes(t[0])).map((t) => [chipOf(t), t[0] === "履歴" ? "waste" : "use"]) }, { title: "遅いドライブ", chips: all.filter((t) => !fast.includes(t[0])).map(chipOf) }], bars: [{ label: "1日に読む時間の目安", value: weight(all, fast, v.gap), kind: "ディスク" }], say: after ? "よく読む表から、入るだけ速い側へ置きます。" : "あまり読まない履歴が、速い側を使っています。" };
      }],
      ["34d 1つの表を移す", (v, after) => {
        const slow = 4 * v.gap, reads = Math.max(2, Math.round(v.need / 8)), copy = v.size * 0.8, tasks = [];
        if (!after) return { title: "移さない", lanes: [{ name: "読む人", tasks: range(reads, (i) => task(`${i + 1}`, "ディスク", slow)) }], say: "ずっと遅い側を読みます。" };
        const during = Math.min(reads, Math.ceil(copy / (slow * 1.4)));
        for (let i = 0; i < reads; i++) tasks.push(task(`${i + 1}`, "ディスク", i < during ? slow * 1.4 : 4, null, i === during ? ["switch"] : undefined));
        return { title: "使いながら移す", lanes: [{ name: "読む人", tasks }, { name: "写す仕事", tasks: [task("写す", "ディスク", copy), task("切り替える", "錠待ち", 1, "switch")] }], say: "写している間は、元の側を読みます。少し遅くなります。" };
      }],
      ["34h 記録と一時ファイルを分ける", (v, after) => {
        const n = Math.max(2, Math.min(8, Math.round(v.need / 10))), log = (i) => task("記録", "ディスク", 2, `l${i}`), temp = (i) => task("一時", "ディスク", v.size / 8 * (after ? 1 + (v.gap - 1) * 0.15 : 1), `t${i}`), commits = { name: "確定する人", tasks: range(n, (i) => task("確定", "計算", 1, null, [`l${i}`])) };
        return after ? { title: "別のドライブへ", lanes: [{ name: "速いドライブ: 記録", tasks: range(n, log) }, { name: "遅いドライブ: 一時ファイル", tasks: range(n, temp) }, commits], say: "一時ファイルの書き込みが、確定を待たせません。" } : { title: "同じドライブ", lanes: [{ name: "1つのドライブ", tasks: range(n, (i) => [temp(i), log(i)]).flat() }, commits], say: "確定が、一時ファイルの書き込みの後ろで待ちます。" };
      }],
      ["34i 問い合わせの形から同時の読み取りを見積もる", (v, after) => {
        const pairs = after ? [["売上", "商品"], ["売上", "顧客"], ["商品", "顧客"]] : [["売上", "商品"], ["売上", "顧客"], ["商品", "顧客"], ["売上", "値引き"], ["商品", "値引き"], ["顧客", "値引き"]], amount = pairs.length * v.need * v.size;
        return { title: after ? "待つ相手まで見る" : "結合の相手だけ見る", boxes: [...["売上", "商品", "顧客"].map((n) => ({ title: `${n}を読む`, on: true, chips: [["すぐ始められる", "use"]] })), { title: "値引きを読む", chips: [["売上の合計を待つ", after ? "waste" : "off"]] }], bars: [{ label: "同時に読むと見た組", value: pairs.length, text: `${pairs.length} 組`, kind: "ディスク" }, { label: "分ければ重ならない量", value: amount, kind: "ディスク" }, { label: "分けて減ると見た時間", value: amount * (1 - 1 / (1 + v.gap)), kind: "ディスク" }], say: after ? "値引きは合計を待つので、同時には読みません。" : "待ち合わせを知らず、多く見積もります。" };
      }],
      ["34j 呼び出しの回数から需要を見積もる", (v, after) => {
        const list = [["売上", v.need * v.size, 1], ["顧客", 400, v.gap], ["履歴", 200, v.gap]];
        return { title: after ? "呼び出しと行の数で見る" : "ディスクの忙しさで見る", bars: list.map(([label, amount, slow]) => ({ label: `${label}の需要`, value: amount * (after ? 1 : slow), kind: "ディスク" })), boxes: [{ title: "速い側へ移す候補", on: true, chips: [[list.reduce((a, b) => (b[1] * (after ? 1 : b[2]) > a[1] * (after ? 1 : a[2]) ? b : a))[0], "use"]] }], say: after ? "いまの置き場所に関係なく比べられます。" : "遅いドライブにある表が、大きく見えます。売上は、もう速い側にあります。" };
      }],
      ["34k 実際の読み取りで見積もりを直す", (v, after) => {
        const memory = 30, miss = (size) => Math.max(0.05, 1 - memory / size), list = [["売上", v.need, v.size], ["履歴", 6, 45]], amount = ([, need, size]) => need * size * (after ? miss(size) : 1);
        return { title: after ? "メモリで済んだ分を引く" : "読む行の数だけで見る", bars: [...list.map((t) => ({ label: `${t[0]}がディスクで読む量`, value: amount(t), kind: "ディスク" })), { label: "移して減ると見た時間", value: sum(list.map(amount)) * (v.gap - 1), kind: "ディスク" }], say: after ? "小さい表はメモリに載るので、移しても、ほとんど変わりません。" : "メモリで済む読み取りも、ディスクの需要に数えます。" };
      }],
      ["34n 移す費用と見比べる", (v, after) => {
        const days = 30, gain = v.need * v.size * (1 - 1 / v.gap) * 0.02, cost = v.size * 20, worth = gain * days > cost, move = !after || worth;
        return { title: after ? "取り戻せるときだけ移す" : "速くなるなら移す", bars: [{ label: "移す費用", value: move ? cost : 0, kind: "ディスク" }, { label: `${days}日で減る時間`, value: move ? gain * days : 0, kind: "ディスク" }], boxes: [{ title: "決めたこと", on: true, chips: [[move ? "移す" : "移さない", move && worth ? "use" : move ? "waste" : "now"]] }], say: worth ? "期間の中で、移す費用を取り戻せます。" : "期間の中では、移す費用を取り戻せません。" };
      }],
      ["34o 置き場所を固定する", (v, after) => {
        const all = tables(v), wanted = place(all), fast = after ? wanted.filter((n) => n !== "売上") : wanted;
        return { title: after ? "固定を守る" : "速さだけで決める", boxes: [{ title: "速いドライブ", on: true, chips: all.filter((t) => fast.includes(t[0])).map((t) => [chipOf(t), t[0] === "売上" ? "waste" : "use"]) }, { title: "遅いドライブ", chips: all.filter((t) => !fast.includes(t[0])).map((t) => (t[0] === "売上" && after ? [`${chipOf(t)}（固定）`, "now"] : chipOf(t))) }, ...(after ? [{ title: "提案だけ出す", chips: wanted.includes("売上") ? [["売上を速い側へ", "head"]] : [] }] : [])], bars: [{ label: "1日に読む時間の目安", value: weight(all, fast, v.gap), kind: "ディスク" }], say: after ? "利用者が固定した売上は動かしません。速さは少し譲ります。" : "バックアップの都合などで動かせない表も、移してしまいます。" };
      }]
    ];
    add("34・34d・34h〜k・34n・34o 長い目の配置", {
      knobs: [{ id: "which", label: "手法", options: cases.map(([name]) => name) }, { id: "need", label: "売上を読む回数", min: 1, max: 100, value: 40, unit: "回/日" }, { id: "size", label: "売上の大きさ", min: 1, max: 100, value: 25, unit: "GB" }, { id: "gap", label: "ドライブの速さの差", min: 1, max: 10, value: 3, unit: "倍" }],
      why: "よく読む表を速いドライブへ、同時に使う物を別のドライブへ置けば、待ちが減る見込みです。移すこと自体も読み書きなので、使う回数が少ないと損です。1つの表を移す経路は、製品の入口で動くことを確かめました。どこへ移すかを自動で決める部分は、未判定です。",
      draw: (v, after) => cases[v.which][1](v, after)
    });
  }

  add("HistoryStoreModes", {
    lead: "行の履歴を、1つのログに混ぜて置くか、見出しと履歴置き場に分けるかを比べる",
    knobs: [{ id: "versions", label: "行ごとの版", min: 1, max: 16, value: 4, unit: "個" }, { id: "width", label: "行の幅", min: 32, max: 512, step: 32, value: 32, unit: "B" }, { id: "key", label: "キーの幅", options: ["8 B", "32 B"] }],
    sides: ["1つのログに全部の版", "見出しと履歴置き場"],
    why: "分ける方式は、版ごとにキーを書かずに済み、履歴だけをまとめて捨てられる見込みです。代わりに、最新の行を読むときも、見出しと履歴置き場の2か所を読みます。版ごとに40 B の見出しが付くので、キーが短いと得をしません。比べるための試作で、製品の保存先は替えていません。測った値も、製品の確定の時間とは別の物です。",
    draw: (v, after) => {
      const keys = 4, head = after ? 40 : 16, key = v.key ? 32 : 8, records = keys * v.versions, bytes = records * (head + v.width + (after ? 0 : key)) + (after ? keys * (key + 8) : 0), copies = after ? keys : records;
      const log = range(records, (i) => { const k = i % keys, age = v.versions - 1 - Math.floor(i / keys); return [`${"ABCD"[k]}${v.versions - age}`, k === 0 ? (age ? "now" : "use") : age ? "off" : ""]; });
      return {
        boxes: after ? [{ title: "見出し（キー → 最新の場所）", on: true, chips: range(keys, (k) => [`${"ABCD"[k]} →`, k ? "" : "use"]) }] : [{ title: "索引（キー → 最新の行）", on: true, chips: range(keys, (k) => [`${"ABCD"[k]} →`, k ? "" : "use"]) }],
        cells: { columns: 8, items: log },
        bars: [{ label: "使う大きさ", value: bytes, text: `${bytes.toLocaleString("ja")} B の例`, kind: "ディスク" }, { label: "キーを書く回数", value: copies, text: `${copies} 回`, kind: "ディスク" }, { label: "最新の1行までに読む場所", value: after ? 3 : 2, text: after ? "索引・見出し・履歴置き場" : "索引・行", kind: "メモリ待ち" }],
        say: after ? "マスは履歴置き場です。前の版の場所だけを持ち、キーは書きません。" : "マスはログです。どの版にもキーが付きます。A の古い版は、色のマスを順にさかのぼります。"
      };
    },
    verdict: (v, a, b) => b.bars[0].value < a.bars[0].value ? "この幅では、分けるほうが小さくなります。" : "この幅では、版ごとの見出しのぶん、分けるほうが大きくなります。"
  });
})();
