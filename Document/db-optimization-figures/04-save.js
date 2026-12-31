// 保存と開き直しの図。
(() => {
  "use strict";
  const { add } = window.OptimizationFigures;
  const n = (x) => Math.round(x).toLocaleString("ja-JP"), times = (count, f) => Array.from({ length: count }, (_, i) => f(i));
  const drive = { id: "drive", label: "ドライブ", options: ["SSD", "HDD"] };
  /** 1回の読み書きの目安。始めるまでの待ちと、1 MBを運ぶ時間。 */
  const io = (v, mb) => [0.09, 3.1][v.drive] + mb * [0.55, 5.7][v.drive];

  add("変わった塊だけ書く", {
    knobs: [{ id: "changed", label: "前の保存から変えた行", min: 0, max: 100, value: 10, unit: "%" }, { id: "size", label: "表の大きさ", min: 4, max: 256, step: 4, value: 64, unit: "MB" }],
    sides: ["全部を書き直す", "新しい塊だけ書く"],
    why: "保存した塊は書き換えません。変えた行は新しい塊に置き、前の場所には不要の印を付けます。次の保存では、新しい塊だけを書き、残りは前のファイルを指します。書く量は、表の大きさではなく、変えた量で決まります。前のファイルの半分以上が不要になると、残りの行も写して、前のファイルをやめます。このときは全部書くのと同じです。詰まりは、増えていくファイルと不要な行の片づけへ移ります。",
    draw: (v, after) => {
      const changed = Math.ceil(v.changed * 0.64), rewrite = !after && v.changed > 0 || v.changed >= 50, written = !after ? 64 : v.changed === 0 ? 0 : rewrite ? 64 : changed;
      const kept = after && !rewrite ? times(64, (i) => (i * 37 % 64 < changed ? ["×", "waste"] : ["前", "off"])) : [], fresh = times(written, () => ["書", "use"]);
      return {
        cells: { columns: 16, items: [...kept, ...fresh] },
        bars: [{ label: "書く量", value: written === changed && !rewrite ? v.changed * 0.64 : written, text: `${((written === 64 ? 1 : written ? v.changed / 100 : 0) * v.size).toFixed(1)} MB`, kind: "ディスク" }, { label: "ファイルに残る不要な行", value: kept.length ? v.changed * 0.64 : 0, text: `${(kept.length ? v.changed / 100 * v.size : 0).toFixed(1)} MB`, kind: "その他" }],
        say: !after ? "変えていない行も書きます。" : v.changed === 0 ? "何も変わっていないので、前の保存をそのまま使います。" : rewrite ? "前のファイルの半分以上が不要なので、残りも写します。" : "「前」は前のファイルのまま使い、×は不要の印だけを一覧に書きます。"
      };
    },
    note: "マスは行の量で、表全体を64マスにしました。前のファイルが1つだけの例です。"
  });

  add("一覧の差し替えで確定", {
    steps: 5,
    knobs: [{ id: "changed", label: "変わった塊", min: 1, max: 8, value: 3, unit: "個 / 8" }],
    sides: ["同じファイルへ上書き", "新しく書いて差し替える"],
    why: "上書きは、途中で止まると、新旧の塊が交ざります。避けるには、先に全体の写しを取る必要があります。ここでは、新しい塊と新しい一覧を別のファイルに書き、ディスクへ確かに書き出します。最後に、どの一覧を使うかを書いた小さな目録を入れ替えます。入れ替えの前に止まれば前の保存、後なら新しい保存が残ります。全体を書き直さずに済みます。詰まりは、ディスクへ確かに書き出す待ちです。",
    draw: (v, after) => {
      const s = v.step, c = v.changed, done = Math.min(c, s === 0 ? 0 : s === 1 ? Math.ceil(c / 2) : c), blocks = (f) => times(8, f);
      if (!after) {
        const broken = done > 0 && done < c || s === 1;
        return {
          boxes: [{ title: "表のファイル", chips: blocks((i) => [`塊${i + 1}${i < done ? "新" : "旧"}`, i < done ? "use" : i < c && s > 0 ? "waste" : ""]), on: true }],
          bars: [{ label: "書いた塊", value: done, text: `${done} 個`, kind: "ディスク" }],
          say: s === 0 ? "保存を始める前です。" : broken ? "ここで止まると、新旧が交ざったファイルが残ります。" : "書き終わりました。前の内容はもうありません。"
        };
      }
      const swapped = s >= 3;
      return {
        boxes: [
          { title: "目録", chips: [[swapped ? "一覧2を使う" : "一覧1を使う", swapped ? "use" : ""]], on: s === 3 },
          { title: "一覧", chips: [...(s < 4 ? [["一覧1", swapped ? "off" : ""]] : []), ...(s >= 2 ? [["一覧2", swapped ? "use" : "now"]] : [])], on: s === 2 },
          { title: "行のファイル1", chips: blocks((i) => [`塊${i + 1}`, i < c && swapped ? "off" : ""]) },
          { title: "行のファイル2", chips: times(done, (i) => [`塊${i + 1}新`, swapped ? "use" : "now"]), empty: "まだない", on: s === 1 }
        ],
        bars: [{ label: "書いた塊", value: done, text: `${done} 個`, kind: "ディスク" }],
        say: ["保存を始める前です。", "新しい塊を書いています。ここで止まっても、前の保存が残ります。", "新しい一覧を書きました。目録はまだ前の一覧を指します。", "目録を入れ替えました。この瞬間に、新しい保存が決まります。", c === 8 ? "使わなくなった一覧1と行のファイル1を消します。" : "一覧1を消します。行のファイル1は、まだ使う塊があるので残します。"][s]
      };
    }
  });

  const indexMb = (rows) => 2 ** Math.ceil(Math.log2(rows * 1e4 / 64 / 0.75)) * 8 * 64 / (1 << 20);
  add("索引を保存しない", {
    knobs: [{ id: "rows", label: "行", min: 10, max: 400, step: 10, value: 100, unit: "万行" }, { id: "row", label: "1行の大きさ", min: 8, max: 512, step: 8, value: 24, unit: "バイト" }, { id: "saves", label: "開き直すまでの保存", min: 1, max: 10, value: 4, unit: "回" }, drive],
    sides: ["索引も保存する", "行から作り直す"],
    why: "索引の枠は、キーを混ぜた数の順に散らばります。少しの更新でも、保存する所が索引のあちこちに出ます。索引を保存しなければ、保存のたびの書き込みが消えます。行と索引が食い違う心配もありません。開くときは、行を全部読み、混ぜて入れ直します。行が短ければ、すぐ終わります。長い行の表では、読む量が増えて、開くのが遅くなります。詰まりは、保存の書き込みから、開くときの読み取りへ移ります。",
    draw: (v, after) => {
      const index = indexMb(v.rows), rows = v.rows * 1e4 * v.row / (1 << 20);
      return {
        lanes: [{ name: "保存と開き直し", tasks: after ? [{ name: "開く: 行を全部読む", kind: "ディスク", ms: io(v, rows) }, { name: "索引に入れ直す", ms: v.rows * 1e4 * 15 / 1e6 }] : [...times(v.saves, () => ({ name: "保存: 索引を書く", kind: "ディスク", ms: io(v, index) })), { name: "開く: 索引を読む", kind: "ディスク", ms: io(v, index) }] }],
        bars: [{ label: "索引のファイル", value: after ? 0 : index, text: `${(after ? 0 : index).toFixed(0)} MB`, kind: "ディスク" }, { label: "開くときに読む量", value: after ? rows : index, text: `${(after ? rows : index).toFixed(0)} MB`, kind: "ディスク" }],
        say: after ? "保存のときは、索引のために何もしません。" : "変えた枠が散らばるので、毎回ほぼ全部を書くとしました。"
      };
    },
    note: "行そのものを保存する時間は、どちらも同じなので入れていません。"
  });

  add("錠は塊を選ぶ間だけ", {
    knobs: [{ id: "size", label: "保存する量", min: 1, max: 64, value: 16, unit: "MB" }, { id: "people", label: "更新する人", min: 0, max: 6, value: 3, unit: "人" }, drive],
    sides: ["書き終わるまで錠を持つ", "選ぶ間だけ錠を持つ"],
    why: "保存する人は、書く塊に印を付ける間だけ表の錠を持ちます。その後は錠を離して、ファイルへ書きます。印の付いた塊は、もう書き換えません。その間に更新する人は、行を新しい塊へ置きます。だから、保存した中身は、印を付けた時点でそろっています。更新する人の待ちは、ディスクの時間から、印を付ける時間へ縮みます。置き直す分だけ、1回の更新は少し遅くなります。更新する人がいなければ、差はありません。",
    draw: (v, after) => ({
      lanes: [{ name: "保存する人", tasks: [{ id: "pick", name: "選ぶ", kind: "錠待ち", ms: 0.1 }, { id: "write", name: "塊を書く", kind: "ディスク", ms: io(v, v.size) }] },
        ...times(v.people, (i) => ({ name: `更新する人${i + 1}`, tasks: [{ id: `u${i}`, name: after ? "新しい塊へ置く" : "上書きする", kind: "メモリ待ち", ms: after ? 0.5 : 0.4, after: [i ? `u${i - 1}` : after ? "pick" : "write"] }] }))],
      bars: v.people ? [{ label: "最初に更新する人が待つ時間", value: after ? 0.1 : 0.1 + io(v, v.size), text: `${(after ? 0.1 : 0.1 + io(v, v.size)).toFixed(1)} ms`, kind: "錠待ち" }] : [],
      say: after ? "書いている間に、更新が終わります。" : "更新する人は、ディスクを待ちます。"
    }),
    verdict: (v) => (v.people ? "保存そのものは、速くなりません。縮むのは、更新する人の待ちです。" : "待つ人がいないので、同じです。")
  });

  add("使う表だけを開く", {
    knobs: [{ id: "tables", label: "DBの表", min: 1, max: 32, value: 24, unit: "個" }, { id: "used", label: "そのうち使う表", min: 1, max: 32, value: 2, unit: "個" }, { id: "log", label: "残っている変更記録", min: 0, max: 64, value: 8, unit: "MB" }, drive],
    sides: ["全部の表を開く", "使う表だけを開く"],
    why: "前は、変更記録を当て直すために、最初の取引で全部の表を開いていました。いまは、どこまで当て直したかを表ごとに覚えます。開いていない表の記録は飛ばし、初めて使うときに、その表の分だけを当てます。開く時間とメモリは、使う表の数で決まります。代わりに、後から開く表ごとに記録を読み直します。記録が多い状態で全部の表を使うと、まとめて開くより遅くなります。詰まりは、表を初めて使うときの記録の読み取りへ移ります。",
    draw: (v, after) => {
      const used = Math.min(v.used, v.tables), open = (i) => ({ name: `表${i + 1}を開く`, kind: "ディスク", ms: io(v, 0.5) }), read = { name: "記録を読む", kind: "ディスク", ms: io(v, v.log) }, apply = (share) => ({ name: "当て直す", ms: v.log * 2 * share });
      return {
        lanes: [{ name: "最初に使う人", tasks: after ? times(used, (i) => [open(i), read, apply(1 / v.tables)]).flat() : [...times(v.tables, open), read, apply(1)] }],
        cells: { columns: 16, items: times(v.tables, (i) => [i + 1, !after || i < used ? (i < used ? "use" : "waste") : "off"]) },
        say: after ? "薄い表は、まだ開いていません。" : `使わない ${v.tables - used} 個の表も開きます。`
      };
    },
    verdict: (v) => (v.tables > 1 && v.used >= v.tables ? "全部の表を使うなら、記録を何度も読む分だけ、後のほうが不利です。" : ""),
    note: "使う表を1つずつ後から開く場合の計算です。変更記録は、どの表も同じ量としました。"
  });

  // 片づけた枠は、空いたまま残る。毎回先頭から探すと、空いた枠を何度も通る。
  add("変更記録を1回で片づける", {
    steps: 5,
    knobs: [{ id: "count", label: "確定した取引", min: 1, max: 5000, value: 1000, log: true, unit: "件" }],
    sides: ["1件ごとに先頭から探す", "1回の走査で片づける"],
    why: "保存のたびに、確定した取引を、待っている取引の台帳から消します。前は、1件消すごとに、台帳を先頭から見直していました。消した所は空いたまま残るので、後ろへ進むほど長く空振りします。件数が2倍になると、見る回数は4倍です。いまは、1回見て回りながら消します。見る回数は件数と同じです。1件だけなら差はありません。残る詰まりは、台帳をファイルに書いて確かめる時間です。",
    draw: (v, after) => {
      const target = Math.round(v.count * v.step / 4), shown = Math.min(64, v.count), at = Math.min(shown, Math.round(shown * v.step / 4));
      let looked = 0;
      for (let done = 0; done < target; done++) {
        // 消した枠を通ってから、次の1件に着く
        if (after) looked++; else for (let slot = 0; slot <= done; slot++) looked++;
      }
      return {
        cells: { columns: 16, items: times(shown, (i) => (i < at ? ["", after ? "off" : "waste"] : i === at ? ["次", "now"] : ["取", "use"])) },
        bars: [{ label: "ここまでに見た枠", value: looked, text: `${n(looked)} 枠`, kind: "計算" }, { label: "片づけた取引", value: target, text: `${n(target)} 件`, kind: "その他" }],
        say: v.step === 0 ? "まだ片づけていません。" : after ? "前へ進むだけで、戻りません。" : "次の1件のために、空いた枠をまた通ります。"
      };
    },
    note: "「次へ」で、4分の1ずつ片づけます。マスは台帳を64個までに縮めたものです。"
  });

  add("動かしたまま別ディスクへ移す", {
    knobs: [{ id: "size", label: "表の大きさ", min: 16, max: 1024, step: 16, value: 256, unit: "MB" }, { id: "writes", label: "移す間に来る書き込み", min: 0, max: 200, step: 10, value: 80, unit: "ms分" }, { id: "before", label: "切り替え時に残る差分", min: 0, max: 20, value: 1, unit: "ms分" }],
    sides: ["止めて移す", "動かしながら移す"],
    why: "止めて移すと、全部の行を写す間、書き込みが待ちます。動かしながら移す方法では、ある時点の全行を写し、その後の変更は変更記録から順に当てます。ほぼ追いついてから書き込みを止め、残りの差分を当てて、使う場所を差し替えます。止まる時間は、表の大きさではなく、最後に残った差分で決まります。書き込みがない表では、追いかける手間の分だけ、全体は長くなります。詰まりは、最後の差分と、先に始まった書き込みの終わり待ちへ移ります。",
    draw: (v, after) => {
      const copy = { id: "copy", name: "全行を写す", kind: "ディスク", ms: v.size * 0.55 }, during = Math.min(v.writes, copy.ms), stopped = after ? v.before + 0.5 : copy.ms + 0.5;
      const lanes = after
        ? [{ name: "移す仕事", tasks: [copy, { id: "follow", name: "変更を当てる", kind: "ディスク", ms: 1 + during * 0.1 }, { id: "switch", name: "残りを当てて差し替え", kind: "錠待ち", ms: stopped }] }, { name: "書き込み", tasks: [{ name: "移す間も書ける", ms: during }, { name: "移した後に書く", ms: v.writes - during, after: ["switch"] }] }]
        : [{ name: "移す仕事", tasks: [copy, { id: "switch", name: "差し替え", kind: "錠待ち", ms: 0.5 }] }, { name: "書き込み", tasks: [{ name: "移した後に書く", ms: v.writes, after: ["switch"] }] }];
      return { lanes, bars: [{ label: "書き込みが止まる時間", value: stopped, text: `${stopped.toFixed(1)} ms`, kind: "錠待ち" }], say: after ? "止まるのは、最後の差し替えの間だけです。" : "写し終わるまで、書き込みは進みません。" };
    },
    verdict: (v, a, b) => (b.bars[0].value < a.bars[0].value ? "目的は、書き込みが止まる時間を短くすることです。全体の速さではありません。" : "")
  });
})();
