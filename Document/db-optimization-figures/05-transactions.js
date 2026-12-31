// 取引と変更記録の図。
(() => {
  "use strict";
  const { add } = window.OptimizationFigures;
  const each = (n, f) => Array.from({ length: n }, (_, i) => f(i));
  const drive = { id: "drive", label: "ドライブ", options: ["SSD", "HDD"] }, sync = (v) => (v.drive ? 10 : 2);

  add("まとめて確定", {
    knobs: [{ id: "people", label: "同時に確定する人", min: 1, max: 200, value: 12, unit: "人" }, drive],
    sides: ["1件ずつ確定", "待っている分をまとめる"],
    why: "ディスクへの確定は、書く量が少なくても長く待ちます。書いている間に次の記録がたまるので、それを1回で確定します。1件あたりの待ちが、待つ人の数だけ薄まります。それでも詰まりはディスクです。",
    draw: (v, after) => {
      const groups = after ? [1, ...each(Math.ceil((v.people - 1) / 64), (i) => Math.min(64, v.people - 1 - i * 64))] : Array(v.people).fill(1);
      return {
        lanes: [{ name: "記録のディスク", tasks: groups.map((n, i) => ({ name: `${i + 1}回目: ${n}件を書いて確定する`, kind: "ディスク", ms: sync(v) + n * 0.02 })) }],
        bars: [{ label: "ディスクへの確定", value: groups.length, text: `${groups.length} 回`, kind: "ディスク" }],
        say: after ? "最初の1件は、すぐ書きます。その間に来た記録を、次にまとめます。1回の上限は64件です。" : "確定のたびに、ディスクの返事を待ちます。"
      };
    },
    verdict: (v) => v.people === 1 ? "1人が順に確定するなら、まとめる相手がいません。" : ""
  });

  add("確定待ちと処理を分ける", {
    knobs: [{ id: "n", label: "続けて来る取引", min: 1, max: 12, value: 6, unit: "件" }, { id: "work", label: "1件の計算", min: 1, max: 20, value: 3 }, drive],
    sides: ["計算した人が書いて待つ", "記録のスレッドに頼む"],
    why: "計算とディスクは、別の物を使います。1つのスレッドが両方を順に行うと、ディスクを待つ間は計算が止まります。記録を渡して番号を受け取れば、待ちの間に次の取引を計算できます。詰まりは、計算とディスクの長いほうになります。",
    draw: (v, after) => {
      const save = sync(v) + 1;
      if (!after) return { lanes: [{ name: "計算するスレッド", tasks: each(v.n, (i) => [{ name: `取引${i + 1}を計算`, ms: v.work }, { name: `取引${i + 1}を書いて待つ`, kind: "ディスク", ms: save }]).flat() }], say: "ディスクを待つ間、次の取引は始まりません。" };
      const ready = each(v.n, (i) => (v.work + 0.1) * (i + 1)), writes = [];
      for (let next = 0, now = 0; next < v.n;) {
        now = Math.max(now, ready[next]);
        const from = next;
        while (next < v.n && ready[next] <= now + 1e-9) next++;
        writes.push({ name: `取引${next - from > 1 ? `${from + 1}〜${next}` : next}を確定`, kind: "ディスク", ms: save, after: [`c${next - 1}`] });
        now += save;
      }
      return { lanes: [{ name: "計算するスレッド", tasks: each(v.n, (i) => ({ id: `c${i}`, name: `取引${i + 1}を計算して渡す`, ms: v.work + 0.1 })) }, { name: "記録のスレッド", tasks: writes }], say: "確定した番号が自分の番号に届いたら、その取引の返事をします。" };
    },
    verdict: (v) => v.n === 1 ? "1件だけなら重ねる物がなく、渡す手間だけが増えます。" : ""
  });

  add("版を読むので待たない", {
    knobs: [{ id: "readers", label: "読む取引", min: 1, max: 6, value: 3, unit: "件" }, { id: "write", label: "書く取引の長さ", min: 0, max: 40, value: 15 }, { id: "depth", label: "たどる古い版", min: 1, max: 12, value: 1, unit: "個" }],
    sides: ["書き終わるまで待つ", "始めた時点の版を読む"],
    why: "書く取引は、新しい版を足します。前の版は残るので、読む取引は待たずに読めます。始めた後の変更は、番号が大きいので見えません。詰まりは錠の待ちから、古い版をたどる手間とメモリへ移ります。",
    draw: (v, after) => ({
      lanes: [...(v.write ? [{ name: "書く取引", tasks: [{ id: "w", name: "行を変えて確定する", ms: v.write }] }] : []), ...each(v.readers, (i) => ({ name: `読む取引${i + 1}`, tasks: [...(after ? [{ name: `古い版を${v.depth}個たどる`, kind: "メモリ待ち", ms: v.depth * 0.8 }] : []), { name: "行を読む", ms: 4, after: !after && v.write ? ["w"] : [] }] }))],
      bars: [{ label: "読む取引が終わるまで", value: 4 + (after ? v.depth * 0.8 : v.write), kind: after ? "メモリ待ち" : "錠待ち" }],
      boxes: [{ title: "残している版", chips: after ? [["いちばん新しい", "off"], ...each(v.depth, (i) => [`${i + 1}つ前`, i === v.depth - 1 ? "use" : ""])] : [["いまの行だけ", "use"]] }],
      say: after ? "古い版は、読む取引がいる間は捨てられません。" : "読む取引は、変更の途中を見ないように待ちます。"
    }),
    verdict: (v) => v.write < v.depth * 0.8 ? "書く取引が短いと、版をたどる手間のほうが長くなります。" : "書く取引の長さは変わりません。短くなるのは、読む取引の待ちです。"
  });

  add("確定時に競合を調べる", {
    knobs: [{ id: "people", label: "同時の取引", min: 1, max: 8, value: 6, unit: "件" }, { id: "same", label: "同じ行を変える取引", min: 0, max: 8, value: 0, unit: "件" }],
    sides: ["取引全体を1つずつ", "確定時に調べる"],
    why: "ほとんどの取引は、別の行を変えます。先に錠を取らずに進め、確定の直前に、読んだキーと範囲が変わっていないかを調べます。変わっていなければ、計算は同時に進んだことになります。同じ行に集まると負けた取引のやり直しが増え、順番に行うより遅くなります。",
    draw: (v, after) => {
      const same = Math.min(v.same, v.people);
      if (!after) return { lanes: each(v.people, (i) => ({ name: `取引${i + 1}`, tasks: [{ name: "読んで計算する", ms: 4, after: i ? [`e${i - 1}`] : [] }, { id: `e${i}`, name: "反映する", ms: 0.5 }] })), say: "ほかの取引が終わるまで、始められません。" };
      return {
        lanes: each(v.people, (i) => {
          const tries = i < same ? i + 1 : 1;
          return { name: `取引${i + 1}${i < same && same > 1 ? "（同じ行）" : ""}`, tasks: each(tries, (r) => [{ name: `読んで計算する${r ? `（やり直し${r}回目）` : ""}`, ms: 4 }, { id: `t${i}-${r}`, name: r < tries - 1 ? "調べる: 変わっていた" : "調べて反映する", ms: r < tries - 1 ? 0.7 : 1.2, after: r < i && i < same ? [`t${r}-${r}`] : i >= same && i > 0 ? [`t${i - 1}-${i - 1 < same ? i - 1 : 0}`].filter(() => i - 1 >= same) : [] }]).flat() };
        }),
        say: same > 1 ? "同じ行の取引は、1回に1件しか確定できません。負けた取引は取り消しになります。やり直すのは、呼んだ側です。" : "計算は全員が同時に進みます。確定の順番だけがそろいます。"
      };
    },
    verdict: (v, a, b) => `計算した回数は、${v.people} 回から ${b.lanes.flatMap((x) => x.tasks).filter((x) => x.name.startsWith("読んで")).length} 回になりました。`
  });

  add("保存点は前の値だけ", {
    knobs: [{ id: "rows", label: "保存点までの変更", min: 1, max: 10000, value: 1000, log: true, unit: "行" }, { id: "over", label: "その後に上書きする行", min: 0, max: 200, value: 20, unit: "行" }, { id: "more", label: "その後に足す行", min: 0, max: 200, value: 10, unit: "行" }],
    sides: ["全体を写しておく", "前の値だけ残す"],
    why: "保存点を作るときは、その時の件数だけを覚えます。後で行を上書きするとき、初めの1回だけ前の値を残します。足した行は、末尾から消せば戻ります。写す量が、変更の全体から、上書きした行だけになります。",
    draw: (v, after) => {
      const over = Math.min(v.over, v.rows), kept = after ? over : v.rows, small = Math.min(6, v.rows), hit = over ? Math.min(small, Math.max(1, Math.ceil(over / v.rows * small))) : 0;
      return {
        boxes: [{ title: "いまの変更（6行だけ表示）", chips: [...each(small, (i) => [`行${i + 1}${i < hit ? "′" : ""}`, i < hit ? "now" : ""]), ...(v.more ? [["足した行", "now"]] : [])] }, { title: "戻すために残した値", chips: after ? each(hit, (i) => [`行${i + 1}`, "use"]) : each(small, (i) => [`行${i + 1}`, i < hit ? "use" : "waste"]), empty: "まだない" }],
        bars: [{ label: "残した値", value: kept, text: `${kept.toLocaleString()} 行`, kind: "割り当て" }, { label: "保存点を作るときに写す行", value: after ? 0 : v.rows, text: `${after ? 0 : v.rows.toLocaleString()} 行`, kind: "割り当て" }],
        say: after ? `戻すときは、上書きした${over}行を戻し、足した${v.more}行を末尾から消します。` : "変えない行まで写します。"
      };
    },
    verdict: (v) => v.over >= v.rows ? "全部の行を上書きすると、残す量は全体の写しと同じになります。" : "上書きした行が少ないほど、差が開きます。"
  });

  add("同じキーの変更を1つに", {
    knobs: [{ id: "ops", label: "変更の回数", min: 1, max: 48, value: 16, unit: "回" }, { id: "keys", label: "変えるキーの種類", min: 1, max: 48, value: 4 }],
    sides: ["変更を全部記録する", "最後の変更だけ記録する"],
    why: "取引の外から見えるのは、確定したときの値だけです。途中の値を記録しても、復旧では使いません。変更集合の中で同じキーを上書きしておけば、記録する量はキーの数で止まります。ディスクへの確定は1回のままなので、減るのは書く量です。",
    draw: (v, after) => {
      const log = each(v.ops, (i) => [i * 7 % v.keys, i + 1]), last = new Map(log), kept = after ? [...last] : log;
      return {
        boxes: [{ title: "取引の中の変更", chips: log.map(([k, n]) => [`キー${k}=${n}`, last.get(k) === n ? "use" : "off"]) }, { title: "ディスクへ書く記録", chips: kept.map(([k, n]) => [`キー${k}=${n}`, last.get(k) === n ? "use" : "waste"]), on: true }],
        bars: [{ label: "書く記録", value: kept.length, text: `${kept.length} 件`, kind: "ディスク" }]
      };
    },
    verdict: (v, a, b) => a.bars[0].value === b.bars[0].value ? "毎回違うキーを変えるなら、記録は減りません。" : `${a.bars[0].value} 件の変更が、${b.bars[0].value} 件の記録になります。`
  });

  add("変更集合のファイルを減らす", {
    knobs: [{ id: "keys", label: "変えるキー", min: 1, max: 1024, value: 1024, log: true }, { id: "times", label: "同じキーを変える回数", min: 1, max: 32, value: 1, unit: "回" }],
    sides: ["前の形（4ファイル）", "今の形（2ファイル）", "今の形のまま4つに分割"],
    why: "今の形は、変更を1つのファイルの末尾へ足し、キーの索引を1つ持ちます。戻すときは末尾から逆にたどり、最後に切り詰めます。取り消しが速くなった理由には、索引と履歴の持ち方の変更も入っています。ファイルの数だけを変えた測定では、取引全体の差ははっきりしませんでした。",
    draw: (v, after, side) => {
      const records = v.keys * v.times;
      let slots = 256, grown = 0;
      while (slots / 2 < v.keys) { slots *= 2; grown++; }
      const data = each(Math.min(6, records), (i) => [`キー${i % v.keys}`, i >= records - v.keys ? "use" : ""]), index = each(Math.min(4, v.keys), (i) => [`キー${i} → 位置`, "use"]);
      const split = (list, part) => list.filter((_, i) => i % 2 === part);
      return {
        boxes: side === 0 ? each(4, (i) => ({ title: `データファイル${i + 1}`, chips: [["今とは別の形", "off"]] })) : side === 1 ? [{ title: "変更のファイル（末尾へ足す）", chips: data }, { title: "索引のファイル", chips: index }] : [{ title: "変更のファイル1", chips: split(data, 0) }, { title: "変更のファイル2", chips: split(data, 1) }, { title: "索引のファイル1", chips: split(index, 0) }, { title: "索引のファイル2", chips: split(index, 1) }],
        bars: [{ label: "作って消すファイル", value: side === 1 ? 2 : 4, text: `${side === 1 ? 2 : 4} 個`, kind: "ディスク" }, ...(side ? [{ label: "確定するときに読む変更", value: records, text: `${records.toLocaleString()} 件`, kind: "ディスク" }, { label: "索引を作り直す回数", value: grown, text: `${grown} 回`, kind: "ディスク" }] : [])],
        say: side === 0 ? "前の形は、索引と履歴の持ち方も違いました。" : v.times > 1 ? `最後の変更は${v.keys.toLocaleString()}件でも、古い変更まで順に読みます。` : "キーごとに変更が1件なら、読む変更に無駄がありません。"
      };
    },
    verdict: (v) => v.times > 1 ? "同じキーに集まるほど、確定するときに読む古い変更が増えます。" : "減ったのは、作って消すファイルの数です。時間の差を、数だけの効果とは言えません。"
  });

  add("大きい変更を分けて準備", {
    knobs: [{ id: "size", label: "1つの取引の変更", min: 1, max: 200, value: 64, unit: "MB" }],
    sides: ["1つの記録にまとめる", "4 MB までに区切る"],
    why: "1つの記録にまとめると、変更の全体をメモリに並べます。区切って先に書けば、作業用のメモリは記録3つ分で止まります。最後に短い確定の記録を書くまでは、再起動しても反映されません。代わりに、ディスクへの確定が区切りの数だけ増えます。速さより、大きい取引を通すための方法です。",
    draw: (v, after) => {
      const parts = Math.ceil(v.size / 4), memory = after ? 12 : v.size, commits = after ? parts + 1 : 1, shown = Math.min(parts, 20);
      return {
        boxes: [{ title: "変更の記録", chips: after ? [...each(shown, (i) => [`準備${i + 1}`, "use"]), ...(parts > shown ? [`… 残り${parts - shown}個`] : []), ["確定", "now"]] : [[`${v.size} MB と確定`, v.size > 4 ? "waste" : "use"]] }],
        bars: [{ label: "作業用のメモリ", value: memory, text: `${memory} MB`, kind: "割り当て" }, { label: "ディスクへの確定", value: commits, text: `${commits} 回`, kind: "ディスク" }],
        say: after ? "準備の記録だけが残ったときは、その取引を捨てます。" : v.size > 4 ? "標準では、1つの記録は4 MB までです。この大きさは受け付けません。" : "小さい取引なら、これで足ります。"
      };
    },
    verdict: (v) => v.size < 12 ? "この大きさでは、メモリも確定の回数も増えます。" : "メモリは減り、確定の回数は増えます。"
  });

  add("履歴の辞書", {
    knobs: [{ id: "updates", label: "読む行の更新", min: 1, max: 12, value: 4, unit: "回" }, { id: "others", label: "間に入るほかの行", min: 0, max: 8, value: 3, unit: "件" }, { id: "back", label: "どれだけ前の時点を読むか", min: 0, max: 11, value: 1, unit: "版前" }],
    sides: ["追記の列を後ろからたどる", "キーと番号で引く"],
    why: "最新の行は、キーですぐ引けます。行には1つ前の版の番号があるので、古い行の表も「キーと番号」で直接引けます。間に入ったほかの行を読まずに済みます。何版も前を読むときは、版の数だけ引くので遅くなります。",
    draw: (v, after) => {
      const back = Math.min(v.back, v.updates - 1), log = [];
      for (let i = 0; i < v.updates; i++) { log.push(["読", i]); for (let j = 0; j < v.others; j++) log.push(["他", -1]); }
      const goal = log.findIndex(([, n]) => n === v.updates - 1 - back), visits = after ? back + 1 : log.length - goal;
      return {
        ...(after ? { boxes: [{ title: "最新の行", chips: [[`版${v.updates}`, back ? "now" : "use"]], on: true }, { title: "古い行（キーと番号で引く）", chips: each(v.updates - 1, (i) => [`版${v.updates - 1 - i}`, i < back - 1 ? "now" : i === back - 1 ? "use" : "off"]), empty: "まだない" }] } : { cells: { columns: 16, items: log.map(([t, n], i) => [n >= 0 ? String(n + 1) : t, i < goal ? "off" : i === goal ? "use" : n >= 0 ? "now" : "waste"]) } }),
        bars: [{ label: "見る行", value: visits, text: `${visits} 件`, kind: "メモリ待ち" }],
        say: after ? "開き直すと、残るのは最新の行だけです。" : "数字は読む行の版、「他」は別の行です。右の端から左へたどります。"
      };
    },
    verdict: (v, a, b) => a.bars[0].value === b.bars[0].value ? "ほかの行が挟まらないか、最新を読むなら、見る数は同じです。" : `見る行は ${a.bars[0].value} 件から ${b.bars[0].value} 件になります。`
  });

  add("変えた列だけ記録", {
    knobs: [{ id: "columns", label: "行の列", min: 2, max: 64, value: 32, unit: "列" }, { id: "changed", label: "変えた列", min: 1, max: 64, value: 2, unit: "列" }],
    sides: ["行全体を記録する（今）", "変えた列だけ（試作）"],
    why: "幅の広い行を少しだけ変えるなら、書く量が減るはずです。列ごとに「どの列か」の印が付くので、全部の列を変えると逆に増えます。反映し直すときは、元の行を先に読む必要もあります。ディスクへの確定の回数は同じなので、時間が縮むかは確かめていません。",
    draw: (v, after) => {
      const changed = Math.min(v.changed, v.columns), bytes = after ? 8 + changed * 10 : 8 + v.columns * 8;
      return {
        cells: { columns: 16, items: each(v.columns, (i) => [i < changed ? "変" : "", i < changed ? "use" : after ? "off" : "waste"]) },
        bars: [{ label: "1行の記録", value: bytes, text: `${bytes} B`, kind: "ディスク" }, { label: "反映し直すときに読む元の行", value: after ? 1 : 0, text: `${after ? 1 : 0} 行`, kind: "ディスク" }, { label: "ディスクへの確定", value: 1, text: "1 回", kind: "ディスク" }],
        say: after ? "印に2バイト、値に8バイトとして数えました。" : "変えていない列も書きます。"
      };
    },
    verdict: (v, a, b) => b.bars[0].value > a.bars[0].value ? "ほとんどの列を変えると、印の分だけ記録が増えます。" : "書く量の計算だけです。速さは未確認です。"
  });

  add("ログの末尾を巻き戻す取消", {
    knobs: [{ id: "changes", label: "取引の変更", min: 1, max: 16, value: 8, unit: "件" }, { id: "end", label: "終わり方", options: ["取り消す", "確定する"] }, { id: "other", label: "途中の別の書き込み", options: ["ない", "ある"] }],
    sides: ["変更集合を捨てる（今）", "末尾を巻き戻す（試作）"],
    steps: 3,
    why: "今は、確定するまで変更を別の場所に持ちます。試作は、初めから列の末尾へ書きます。取り消しは、末尾の位置を戻すだけです。ただし、後ろに別の書き込みがあると戻せません。索引やページをまたぐ場合も、試作では確かめていないので、製品には入れていません。",
    draw: (v, after) => {
      const stage = v.step ?? 0, done = stage === 2, commit = v.end === 1, base = each(6, () => ["済", "use"]), own = each(v.changes, () => ["変", done && commit ? "use" : "now"]);
      const tail = after ? (done && !commit ? (v.other ? each(v.changes, () => ["捨", "waste"]) : []) : own) : done && commit ? own : [], other = v.other && stage > 0 ? [["別", "use"]] : [];
      const pending = !after && !done ? v.changes : 0, writes = after ? v.changes : done && commit ? v.changes : 0;
      const rows = after ? [...base, ...tail, ...other] : [...base, ...other, ...tail];
      return {
        cells: { columns: 16, items: [...rows, ...each(Math.max(0, 32 - rows.length), () => ["", ""])] },
        bars: [{ label: "別に持つ変更", value: pending, text: `${pending} 件`, kind: "割り当て" }, { label: "列へ書いた変更", value: writes, text: `${writes} 件`, kind: "ディスク" }],
        say: [after ? "確定する前に、末尾へ書きます。" : "列には、まだ書きません。", v.other ? "別の取引が、後ろへ1件書きました。" : "この間、ほかの書き手はいません。", commit ? "確定しました。どちらも、同じ数の変更が列に残ります。" : after ? (v.other ? "後ろに別の行があるので、末尾を戻せません。使わない行が残ります。" : "末尾の位置を戻しました。同じ場所をまた使えます。") : "別に持っていた変更を捨てました。列は元のままです。"][stage]
      };
    },
    verdict: () => "確定する場合の改善は、確かめられていません。"
  });

  add("直列・遅延・即時の比較", {
    knobs: [{ id: "changes", label: "変える行", min: 1, max: 8, value: 3, unit: "行" }, { id: "end", label: "終わり方", options: ["確定する", "取り消す"] }],
    sides: ["直列", "遅延", "即時"],
    steps: 4,
    why: "違いは、変更を表へ書く時です。直列は1件ずつ動き、行を直接変えます。遅延は別に持ち、記録を確定した後で表へ足します。即時は先に表へ足し、記録を確定した後で見えるようにします。取り消しでは、直列は前の値に戻し、即時は使わない版が残ります。",
    draw: (v, after, side) => {
      const at = v.step ?? 0, end = at === 3, commit = v.end === 0, n = v.changes, list = (mark, kind) => each(n, (i) => [`行${i + 1}${mark}`, kind]);
      const table = side === 0 ? list(end && !commit ? "" : "′", end ? "use" : "now") : [...list("", end && commit ? "off" : "use"), ...(side === 2 || end && commit ? list("′", end ? (commit ? "use" : "waste") : "now") : [])];
      const aside = side === 0 ? (end ? [] : list("", "off")) : side === 1 && !end ? list("′", "now") : [];
      return {
        boxes: [{ title: "表", chips: table, on: at === 0 && side !== 1 || end }, { title: side === 0 ? "戻すための前の値" : "別に持つ変更", chips: aside, on: at === 0 && side === 1 }, { title: "競合の検査", chips: at >= 1 ? [[side === 0 ? "1件ずつなので不要" : "済み", "use"]] : [], empty: "まだ", on: at === 1 }, { title: "変更の記録（ディスク）", chips: at >= 2 && commit ? list("′", "use") : [], empty: commit ? "まだ" : "書かない", on: at === 2 }],
        bars: [{ label: "表に足した版", value: side === 0 ? 0 : side === 2 || end && commit ? n : 0, kind: "メモリ待ち" }],
        say: [side === 0 ? "ほかの取引は、終わるまで待ちます。" : side === 1 ? "表は、まだ変わりません。" : "まだ見えない版を、表へ足します。", side === 0 ? "同時に動く取引がないので、競合しません。" : "読んだ行が変わっていないかを調べます。", commit ? "記録をディスクへ確定します。" : "取り消すので、記録は書きません。", commit ? "ほかの取引から、新しい値が見えます。" : ["前の値に戻しました。", "別に持った変更を捨てました。", "見えない版が、片付けるまで残ります。"][side]][at]
      };
    },
    verdict: () => "方式を選ぶための試作です。この図は、どれが速いかを示しません。"
  });

  add("区画ごとに1人が受け持つ", {
    knobs: [{ id: "parts", label: "区画", min: 1, max: 8, value: 4 }, { id: "jobs", label: "仕事", min: 4, max: 40, value: 24, unit: "件" }, { id: "skew", label: "仕事の偏り", options: ["均等", "区画1に集まる"] }, { id: "wide", label: "2区画を使う仕事", options: ["ない", "4件に1件"] }],
    sides: ["来たスレッドが区画の錠を取る", "受け持ちの郵便受けに入れる"],
    why: "同じ区画をいつも同じスレッドが触れば、行がコアの間を行き来しません。代わりに、仕事を渡して結果を待つ手間が毎回付きます。仕事が1つの区画に集まると、列が長くなるのは同じです。2区画を使う仕事では、もう片方の区画も止めます。",
    draw: (v, after) => {
      const jobs = each(v.jobs, (i) => ({ from: i % 4, part: v.skew ? (i % 4 ? 0 : i / 4 % v.parts) : (i * 5 + (i >> 2)) % v.parts, wide: v.wide === 1 && v.parts > 1 && i % 4 === 3 })), queues = each(v.parts, () => []);
      for (const j of jobs) { queues[j.part].push(j); if (j.wide) queues[(j.part + 1) % v.parts].push({ ...j, held: true }); }
      const moves = after ? 0 : queues.reduce((n, q) => n + q.filter((j, i) => i && q[i - 1].from !== j.from).length, 0), longest = Math.max(...queues.map((q) => q.length));
      return {
        boxes: queues.map((q, i) => ({ title: `区画${i + 1}${after ? `（受け持ち${i + 1}）` : ""}`, chips: q.map((j) => j.held ? ["止める", "waste"] : after ? ["仕事", "use"] : [`人${j.from + 1}`, "use"]), empty: "空き" })),
        bars: [{ label: "行を触るスレッドが替わる回数", value: moves, text: `${moves} 回`, kind: "メモリ待ち" }, { label: "仕事を渡す回数", value: after ? v.jobs : 0, text: `${after ? v.jobs : 0} 回`, kind: "その他" }, { label: "いちばん長い列", value: longest, text: `${longest} 件`, kind: "錠待ち" }]
      };
    },
    verdict: () => "減る手間と増える手間の、どちらが大きいかは未確認です。今は試験のコードだけが使っています。"
  });

  const plan = "計算用の値での比較です。製品では作っておらず、測っていません。";
  add("複数の表へ並列に反映", {
    knobs: [{ id: "tables", label: "変えた表", min: 1, max: 8, value: 4 }, { id: "place", label: "表の保存先", options: ["同じディスク", "別々のディスク"] }, { id: "rows", label: "表ごとの反映", min: 1, max: 20, value: 6 }, { id: "wal", label: "記録の確定", min: 1, max: 30, value: 10 }],
    sides: ["表を順に反映（今）", "表ごとに同時（案）"],
    why: "記録を確定した後の反映は、表ごとに独立しているかもしれません。独立なら、同時に書けるはずです。同じディスクを使う部分は並ぶので、縮むのは計算の分だけです。全部の表が終わるまで公開できないので、いちばん遅い表が次の詰まりになります。",
    draw: (v, after) => ({
      lanes: [{ name: "確定する人", tasks: [{ id: "wal", name: "記録を確定する", kind: "ディスク", ms: v.wal }, { name: "全部の表をまとめて公開する", ms: 1, after: each(v.tables, (i) => `d${i}`) }] }, ...each(v.tables, (i) => ({ name: `表${i + 1}`, tasks: [{ name: "行と索引を作る", ms: v.rows * 0.4 + (after && v.tables > 1 ? 0.5 : 0), after: [!after && i ? `d${i - 1}` : "wal"] }, { id: `d${i}`, name: "保存先へ書く", kind: "ディスク", ms: v.rows * 0.6, after: i && (!after || !v.place) ? [`d${i - 1}`] : [] }] }))],
      say: after ? "公開は、全部の表がそろってから1回です。" : "1つの表が終わってから、次の表へ進みます。"
    }),
    verdict: () => plan
  });

  add("変更の準備を並列に", {
    knobs: [{ id: "keys", label: "変えたキー", min: 1, max: 100000, value: 100, log: true, unit: "件" }, { id: "workers", label: "働き手", min: 1, max: 8, value: 4, unit: "人" }],
    sides: ["1人で準備（今）", "分けて準備（案）"],
    why: "キーと行をバイト列へ直す仕事は、行ごとに独立です。件数が多ければ分けられるはずです。制約の検査と、記録へ渡す順番は分けられません。件数が少ないと、分ける手間のほうが長くなります。",
    draw: (v, after) => {
      const work = v.keys * 0.004, n = after ? v.workers : 1;
      return {
        lanes: [{ name: "確定する人", tasks: [{ id: "list", name: "変更を並べる", ms: 0.2 + v.keys * 0.0005 }, { name: "制約を検査し、順にそろえる", ms: 0.2 + v.keys * 0.001 + (n > 1 ? n * 0.1 : 0), after: each(n, (i) => `e${i}`) }, { name: "記録を確定する", kind: "ディスク", ms: 3 }] }, ...each(n, (i) => ({ name: `働き手${i + 1}`, tasks: [...(n > 1 ? [{ name: "仕事を受け取る", ms: 0.3, after: ["list"] }] : []), { id: `e${i}`, name: "バイト列へ直し、大きさを見積もる", ms: work / n, after: ["list"] }] }))],
        say: after ? "分けられるのは、真ん中の仕事だけです。" : "並べる、直す、検査するを、1人が順に行います。"
      };
    },
    verdict: () => plan
  });

  add("複数取引の反映を重ねる", {
    knobs: [{ id: "n", label: "確定した取引", min: 2, max: 8, value: 4, unit: "件" }, { id: "same", label: "書く表", options: ["同じ表", "別々の表"] }, { id: "first", label: "1件目の反映", min: 1, max: 20, value: 8 }],
    sides: ["1件ずつ反映（今）", "独立なら重ねる（案）"],
    why: "記録を確定した取引は、書き先が別なら同時に反映できるはずです。ただし、公開は番号の順です。前の取引が遅ければ、後の取引は反映が済んでも見せられません。索引や採番まで独立かを調べる手間も増えます。",
    draw: (v, after) => {
      const free = after && v.same === 1;
      return {
        lanes: each(v.n, (i) => ({ name: `取引${i + 1}`, tasks: [...(after ? [{ id: `q${i}`, name: "書き先が別かを調べる", ms: 0.4, after: i ? [`q${i - 1}`] : [] }] : []), { id: `r${i}`, name: `${v.same ? `表${i + 1}` : "表1"}へ反映する`, kind: "ディスク", ms: i ? 4 : v.first, after: i && !free ? [`p${i - 1}`] : [] }, { id: `p${i}`, name: `${i + 1}番として公開する`, ms: 0.3, after: i ? [`p${i - 1}`] : [] }] })),
        say: free ? "公開は1番から順です。間を抜かしません。" : after ? "同じ表なので、重ねられません。" : "前の取引を公開してから、次を反映します。"
      };
    },
    verdict: () => plan
  });

  add("待機側の受信と適用を重ねる", {
    knobs: [{ id: "n", label: "届く変更のまとまり", min: 1, max: 12, value: 6, unit: "個" }, { id: "net", label: "受け取り", min: 1, max: 12, value: 4 }, { id: "apply", label: "反映", min: 1, max: 12, value: 1 }],
    sides: ["受けてから反映する", "受信と反映を分ける（案）"],
    why: "受け取りは通信、反映はディスクと計算を使います。使う物が違うので、重ねられるはずです。反映のほうが遅いと、受け取った分がたまり、詰まりは反映に移ります。引き継ぎに使えるのは、反映が済んだ所までです。",
    draw: (v, after) => {
      const receive = (i) => ({ id: `n${i}`, name: `まとまり${i + 1}を受け取って保存`, kind: "通信", ms: v.net }), apply = (i) => ({ name: `まとまり${i + 1}を反映`, kind: "ディスク", ms: v.apply, after: [`n${i}`] });
      return {
        lanes: after ? [{ name: "受け取る人", tasks: each(v.n, (i) => ({ ...receive(i), ms: v.net + 0.1 })) }, { name: "反映する人", tasks: each(v.n, apply) }] : [{ name: "待機側", tasks: each(v.n, (i) => [receive(i), apply(i)]).flat() }],
        say: after ? "受け取った変更は、先に保存します。反映が遅れても失いません。" : "反映している間、次を受け取りません。"
      };
    },
    verdict: () => "複製の仕組みは、まだ製品にありません。計算用の値での比較です。"
  });
})();
