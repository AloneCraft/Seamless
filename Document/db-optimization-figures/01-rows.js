// 行と索引の持ち方の図。
(() => {
  "use strict";
  const { add, film, pile } = window.OptimizationFigures;
  const n = (x) => Math.round(x).toLocaleString("ja-JP"), round8 = (x) => Math.ceil(x / 8) * 8, times = (count, f) => Array.from({ length: count }, (_, i) => f(i));
  /** キーを混ぜる。図の中でいつも同じ結果になる。 */
  const mix = (x) => { x = Math.imul(x ^ x >>> 16, 0x45d9f3b); x = Math.imul(x ^ x >>> 16, 0x45d9f3b); return (x ^ x >>> 16) >>> 0; };
  const bytes = (x) => (x >= 1 << 20 ? `${(x / (1 << 20)).toFixed(1)} MB` : x >= 1024 ? `${(x / 1024).toFixed(1)} KB` : `${n(x)} バイト`);

  /** 縮めた後の索引の枠の数。 */
  const shrunk = (rows) => Math.max(16, 2 ** Math.ceil(Math.log2(rows * 2 + 2)));
  /** 索引を parts 個に分けて行を足す仕事を、順に並べる。4分の3まで埋まったら2倍で作り直す。1行を入れるのも、入れ直すのも、時間は1と数える。 */
  const growing = (rows, parts, gone = 0) => {
    const used = Array(parts).fill(0), slots = Array(parts).fill(0), jobs = [], spikes = [];
    let time = 0;
    for (let key = 1; key <= rows; key++) {
      const p = parts > 1 ? mix(key) & 63 : 0;
      if (!slots[p]) slots[p] = 16;
      else if ((used[p] + 1) * 4 > slots[p] * 3) { slots[p] *= 2; jobs.push({ p, moved: used[p], slots: slots[p] }); spikes.push({ at: time, length: used[p], value: used[p] }); time += used[p]; }
      jobs.push({ p, key });
      used[p]++;
      time++;
    }
    const order = times(rows, (i) => i + 1).sort((a, b) => mix(a * 3) - mix(b * 3)).slice(0, Math.round(rows * gone / 100));
    const room = Math.max(...slots);
    for (const key of order) {
      const p = parts > 1 ? mix(key) & 63 : 0;
      jobs.push({ p, gone: key });
      time++;
      // 8分の1より減ったら、行の数の2倍から4倍の枠で作り直す。行がなくなれば手放す
      if (--used[p] * 8 >= slots[p] || slots[p] <= 16) continue;
      slots[p] = used[p] ? shrunk(used[p]) : 0;
      jobs.push({ p, moved: used[p], slots: slots[p] });
      if (used[p]) spikes.push({ at: time, length: used[p], value: used[p] });
      time += used[p];
    }
    return { jobs, spikes, total: time, room, slots: slots.reduce((a, b) => a + b, 0), left: rows - order.length };
  };
  /** 時刻 t までの仕事を、はじめから実際に動かす。 */
  const growTo = (run, parts, people, t) => {
    const index = Array.from({ length: parts }, () => []), keys = Array.from({ length: parts }, () => []);
    let left = Math.floor(t), done = 0, gone = 0, busy = -1, moving = null, groups = null;
    const newest = [], MARK = -1;
    const put = (cells, key) => { let i = (mix(key) >>> 6) & (cells.length - 1); while (cells[i]) i = (i + 1) & (cells.length - 1); cells[i] = key; return i; };
    const states = () => index.map((cells) => Uint8Array.from(cells, (key) => (key === MARK ? 4 : key ? 1 : 0)));
    for (const job of run.jobs) {
      if (left <= 0) break;
      if (job.key) {
        if (!index[job.p].length) index[job.p] = Array(16).fill(0);
        newest.push([job.p, put(index[job.p], job.key)]);
        keys[job.p].push(job.key);
        done++; left--;
      } else if (job.gone) {
        // 次の枠が空なら、続いている印もまとめて空へ戻す
        const cells = index[job.p], last = cells.length - 1;
        let i = (mix(job.gone) >>> 6) & last;
        while (cells[i] !== job.gone) i = (i + 1) & last;
        cells[i] = MARK;
        if (!cells[(i + 1) & last]) for (; cells[i] === MARK; i = (i + last) & last) cells[i] = 0;
        keys[job.p].splice(keys[job.p].indexOf(job.gone), 1);
        newest.length = 0;
        gone++; left--;
      } else {
        const cells = Array(job.slots).fill(0), count = Math.min(left, job.moved);
        for (const key of keys[job.p].slice(0, count)) put(cells, key);
        index[job.p] = cells;
        newest.length = 0;
        left -= count;
        if (count < job.moved) { busy = job.p; moving = { ...job, count }; groups = states(); groups[busy] = groups[busy].map((x) => x && 3); break; }
      }
    }
    groups ??= states();
    for (const [p, i] of newest.slice(-people)) groups[p][i] = 2;
    return { groups, busy, done, gone, moving };
  };
  /** 1回の作り直しで入れ直す行。12行を超えるたびに2倍になる。 */
  const longest = (rows) => (rows <= 12 ? 0 : 12 * 2 ** Math.floor(Math.log2((Math.ceil(rows) - 1) / 12)));

  add("64区画に分ける", {
    knobs: [{ id: "rows", label: "足す行", min: 100, max: 3000, step: 50, value: 1500, unit: "行" }, { id: "people", label: "同時に書く人", min: 1, max: 8, value: 4, unit: "人" }, { id: "gone", label: "その後に消す行", min: 0, max: 100, step: 5, value: 0, unit: "%" }],
    intro: [
      "1つの表を、中で64個の小さな表に分けて持つ仕組みです。使う人からは、1つの表に見えます。",
      "表には、キー（商品番号など）から行の場所を引くための「索引」があります。索引は一杯に近づくと、2倍の大きさで作り直します。64個に分けておけば、作り直すのは一杯になった1個だけです。",
      "下の図は、同じ行を「索引1つ」と「64個の索引」に入れて比べた物です。小さな四角1個が1区画です。"
    ],
    marks: [["free", "空いている枠"], ["used", "行の場所が入った枠"], ["new", "いま入れた行"], ["moving", "作り直しで入れ直している枠"], ["other", "消した印（探す道を切らないために残す）"]],
    sides: ["索引1つ", "64区画"],
    why: "索引は4分の3まで埋まると、2倍の大きさで作り直します。64に分けると、1回の作り直しは約64分の1で済みます。作り直す行の合計は、行の数しだいで増えも減りもするので、1人で使うときの得は小さめです。違う区画に書く人どうしは、範囲の錠と組み合わせると同時に進めます。詰まりは、同じ区画への集中と錠へ移ります。",
    draw: (v, after) => {
      const parts = after ? 64 : 1, run = growing(v.rows, parts, v.gone), most = Math.max(0, ...run.spikes.map((s) => s.value)), moved = run.spikes.reduce((a, s) => a + s.value, 0);
      let met = 0;
      for (let round = 0; round < 1000; round++) if (new Set(times(v.people, (i) => mix(round * 8 + i + 7) % parts)).size < v.people) met++;
      return {
        places: {
          total: run.total, groups: parts, room: run.room, inner: 8, spikes: run.spikes, spikesName: "作り直しで止まった所（高さと幅は、入れ直した行の数）",
          at: (t) => {
            const now = growTo(run, parts, v.people, t);
            return { groups: now.groups, busy: now.busy, say: now.moving ? `${n(now.done)}行まで入れました。${after ? `区画${now.moving.p + 1}だけを` : "索引の全部を"}${n(now.moving.slots)}枠で作り直しています（${n(now.moving.count)} / ${n(now.moving.moved)}行）。` : `${now.gone ? `${n(now.gone)}行を消しました。残りは ${n(now.done - now.gone)}行です。` : `${n(now.done)}行まで入れました。`}枠は全部で ${n(now.groups.reduce((a, g) => a + g.length, 0))} です。` };
          }
        },
        bars: [{ label: "1回の作り直しで入れ直す行（最大）", value: most, text: `${n(most)} 行`, kind: "メモリ待ち" }, { label: "作り直しで入れ直した行の合計", value: moved, text: `${n(moved)} 行`, kind: "計算" }, { label: "同じ区画に当たった回数（1,000回中）", value: met, text: `${n(met)} 回`, kind: "錠待ち" }, { label: `最後に残る索引（行は ${n(run.left)}）`, value: run.slots, text: `${n(run.slots)} 枠`, kind: "割り当て" }]
      };
    },
    curve: { knob: "rows", x: "足す行", y: "1回の作り直しで入れ直す行の目安", from: 100, to: 100000, log: true, series: [{ name: "索引1つ", f: longest }, { name: "64区画（行が均等なとき）", f: (x) => longest(x / 64) }] },
    note: "1つのマスが索引の1枠です。数字は、製品と同じ決まり（はじめは16枠、4分の3で2倍）で、ここで本当に動かして数えました。混ぜ方だけは図のための簡単な式です。",
    verdict: (v, a, b) => `1回に止まる長さは、最大で ${a.bars[0].text} → ${b.bars[0].text}分です。入れ直す合計は ${a.bars[1].text} → ${b.bars[1].text}です。2倍にする時期がずれるので、合計は行の数しだいで増えも減りもします。${v.people === 1 ? "1人なら、書く人どうしがぶつかることはありません。" : ""}${v.gone ? "行が枠の8分の1より減った索引は、小さく作り直します。" : ""}`
  });

  // 小さな索引。64枠に、続けて置く方法でキーを入れる。
  const smallIndex = (count) => {
    const slots = Array(64).fill(0);
    for (let key = 1; key <= count; key++) { let i = mix(key) % 64; while (slots[i]) i = (i + 1) % 64; slots[i] = key; }
    return slots;
  };
  add("8バイトの索引枠", {
    knobs: [{ id: "rows", label: "入っている行", min: 4, max: 48, value: 46, unit: "行 / 64枠" }, { id: "key", label: "探すキー", min: 1, max: 99, value: 46 }],
    sides: ["行の場所だけ", "混ぜた数16ビット+場所48ビット"],
    why: "枠には、行の場所のほかに、キーを混ぜた数の一部も入っています。この数が違えば、行を読まずに違うキーだと分かります。行を読むたびに起きるメモリ待ちが、ほぼ1回で済みます。枠は8バイトのままなので、1回に運べる枠の数は変わりません。残る待ちは、索引と本物の行の2回です。空いている索引では、もともと違うキーに当たりにくく、差が小さくなります。",
    draw: (v, after) => {
      const slots = smallIndex(v.rows), tag = (k) => mix(k) >>> 16;
      const find = (key) => {
        const seen = [], read = [];
        for (let i = mix(key) % 64; ; i = (i + 1) % 64) {
          seen.push(i);
          if (!slots[i]) break;
          if (!after || tag(slots[i]) === tag(key)) { read.push(i); if (slots[i] === key) break; }
        }
        return { seen, read };
      };
      const one = find(v.key);
      let wrong = 0;
      for (let key = 1; key <= 200; key++) for (const i of find(key).read) if (slots[i] !== key) wrong++;
      return {
        cells: { columns: 16, items: slots.map((k, i) => [k || "", one.read.includes(i) ? (k === v.key ? "use" : "waste") : one.seen.includes(i) ? "now" : k ? "" : "off"]) },
        bars: [{ label: "このキーで見た枠", value: one.seen.length, text: `${one.seen.length} 枠`, kind: "計算" }, { label: "このキーで読んだ行", value: one.read.length, text: `${one.read.length} 行`, kind: "メモリ待ち" }, { label: "1〜200のキーを探したときの、無駄に読んだ行", value: wrong, text: `${n(wrong)} 行`, kind: "メモリ待ち" }],
        say: v.key > v.rows ? "表にないキーです。空の枠に着くまでたどります。" : after ? "違うキーの枠は、数を見るだけで通り過ぎます。" : "通り道の行を、1つずつ読んで比べます。"
      };
    }
  });

  add("塊の番号で行を指す", {
    knobs: [{ id: "moved", label: "ファイルへ移す塊", min: 0, max: 6, value: 2, unit: "個" }, { id: "row", label: "1行の大きさ", min: 16, max: 512, step: 16, value: 64, unit: "バイト" }],
    sides: ["メモリの番地で指す", "塊の番号+位置で指す"],
    why: "塊がファイルへ移ると、メモリの番地は使えなくなります。番地で指すと、その塊の行を指す索引の枠を全部直します。番号で指せば、直すのは塊の表の1行だけです。代わりに、行を引くたびに塊の表も見ます。1つも溢れない表では、この1回分だけ手間が増えます。溢れる表で残る詰まりは、ファイルの読み書きです。",
    intro: ["行は64 KBの「塊」に詰めて置きます。メモリが足りないと、塊をファイルへ移します。そのとき、行を指していた索引を直す量を比べます。"],
    marks: [["used", "正しく指している枠・メモリの塊"], ["new", "いま直した所"], ["moving", "まだ古い場所を指している枠"], ["other", "ファイルの塊"]],
    draw: (v, after) => {
      const each = Math.floor(65536 / v.row), run = film(), names = ["索引の枠（1行が1つの塊の分）", ...(after ? ["塊の表（1マスが1つの塊）"] : []), "メモリ（1マスが1つの塊）", "ファイル（1マスが1つの塊）"];
      const show = (moved, fixing, fixed) => {
        const index = new Uint8Array(96).fill(1);
        if (fixing >= 0) for (let i = 0; i < 16; i++) index[fixing * 16 + i] = after ? 1 : i < fixed ? 2 : 3;
        const memory = Uint8Array.from(times(6, (b) => (b < moved ? 0 : 1))), file = Uint8Array.from(times(6, (b) => (b < moved ? 4 : 0)));
        return [index, ...(after ? [Uint8Array.from(times(6, (b) => (b === fixing ? (fixed ? 2 : 3) : 1)))] : []), memory, file];
      };
      run.step(4, () => ({ groups: show(0, -1, 0), say: "6つの塊が、全部メモリにあります。" }));
      for (let b = 0; b < v.moved; b++) {
        run.step(3, () => ({ groups: show(b + 1, b, 0), say: `塊${b + 1}をファイルへ移しました。指している所が古くなりました。` }));
        run.step(after ? 1 : 16, (share) => ({ groups: show(b + 1, b, after ? 1 : Math.ceil(share * 16)), say: after ? `塊の表の1か所だけを直しました。索引はそのままです。` : `塊${b + 1}の行を指す枠を、全部直しています。` }), after ? 1 : each);
      }
      run.step(2, () => ({ groups: show(v.moved, -1, 0), say: `${v.moved}個の塊を移し終えました。` }));
      return {
        places: run.places(names, after ? [96, 6, 6, 6] : [96, 6, 6], 16, "直している間（高さは、直す場所の数）"),
        bars: [{ label: "移したときに直す場所", value: v.moved * (after ? 1 : each), text: `${n(v.moved * (after ? 1 : each))} か所`, kind: "メモリ待ち" }, { label: "1回引くときに見る場所", value: after ? 3 : 2, text: after ? "索引、塊の表、行" : "索引、行", kind: "計算" }]
      };
    },
    verdict: (v) => (v.moved ? "" : "溢れていないので、直す場所はどちらも0です。番号で指すほうは、見る場所が1つ多いだけです。")
  });

  add("固定長の行は見出しなし", {
    knobs: [{ id: "kind", label: "行の種類", options: ["長さが決まっている", "長さが変わる"] }, { id: "size", label: "値の長さ", min: 8, max: 120, step: 4, value: 24, unit: "バイト" }],
    sides: ["どの行にも見出し", "固定長は見出しなし"],
    why: "長さが決まっていれば、次の行の場所は計算で分かります。器の大きさ、キーの長さ、残りの長さを書いた12バイトの見出しは要りません。同じ64 KBに多くの行が入り、全件読みで運ぶ量が減ります。長さが変わる行には見出しが要るので、差はありません。行が長いほど、見出しの割合は小さくなり、得も減ります。",
    draw: (v, after) => {
      const head = after && v.kind === 0 ? 0 : 12, row = round8(head + v.size), fit = Math.floor(65536 / row);
      return {
        cells: { columns: 16, items: times(64, (i) => { const at = i * 4 % row; return at < head ? ["見", "head"] : at < head + v.size ? ["値", "use"] : ["空", "waste"]; }) },
        bars: [{ label: "1行の大きさ", value: row, text: `${row} バイト`, kind: "割り当て" }, { label: "10万行の全件読みで運ぶ量", value: row * 1e5, text: bytes(row * 1e5), kind: "メモリ待ち" }],
        say: `64 KBの塊に ${n(fit)} 行入ります。マス1つは4バイトです。`
      };
    }
  });

  add("キーを行の中に1回だけ置く", {
    knobs: [{ id: "from", label: "キーの決め方", options: ["行の列をそのまま使う", "列から計算する"] }, { id: "key", label: "キーの長さ", min: 4, max: 32, step: 4, value: 16, unit: "バイト" }, { id: "rest", label: "ほかの列", min: 4, max: 64, step: 4, value: 24, unit: "バイト" }],
    sides: ["キーと行を別々に置く", "キーの列は1回だけ"],
    why: "キーが行の列そのものなら、キーだけを書き、行を読むときに列へ戻します。同じ値を2回運ばないので、行が短くなり、キャッシュに多く載ります。実行コード（IL）を読み、列をそのまま渡していると確かめられた形だけに使います。条件や計算が1つでもあれば、両方を置きます。キーが短く、ほかの列が長い行では、得は小さくなります。",
    draw: (v, after) => {
      const once = after && v.from === 0, parts = [...times(v.key / 4, () => ["キー", "use"]), ...(once ? [] : times(v.key / 4, () => ["同じ", v.from === 0 ? "waste" : "head"])), ...times(v.rest / 4, () => ["列", ""])], size = round8(parts.length * 4);
      return {
        cells: { columns: 8, items: parts },
        bars: [{ label: "1行の大きさ", value: size, text: `${size} バイト`, kind: "割り当て" }, { label: "10万行の全件読みで運ぶ量", value: size * 1e5, text: bytes(size * 1e5), kind: "メモリ待ち" }],
        say: v.from === 1 ? "計算で決まるキーは、元の列に戻せません。どちらも両方を置きます。" : once ? "読むときに、キーの値を行の列へ戻します。" : "同じ値が、キーと列の2か所にあります。"
      };
    }
  });

  add("すき間を0にしてバイトで比べる", {
    knobs: [{ id: "first", label: "先頭の列", options: ["1バイト", "2バイト", "4バイト", "8バイト（すき間なし）"] }, { id: "more", label: "後ろの8バイトの列", min: 1, max: 7, value: 3, unit: "個" }],
    sides: ["列ごとに比べる", "そのままバイトで比べる", "0にそろえてバイトで比べる"],
    why: "列の間のすき間には、前に使った値が残っていることがあります。そのまま比べると、同じ値なのに違うと答えます。先にすき間を0にすると、値のバイト列をまとめて比べられます。列ごとの呼び出しと分岐がなくなります。0にする手間は、すき間のある型だけにかかります。すき間のない型では、判定ごと消えます。",
    draw: (v, after, side) => {
      const first = [1, 2, 4, 8][v.first], gap = 8 - first, size = 8 + v.more * 8, wide = Math.ceil(size / 16) * 16;
      const row = (dirt) => times(wide, (i) => (i < first ? ["7", "use"] : i < 8 ? (side === 2 ? ["0", "head"] : [dirt, "waste"]) : i < size ? [String((i >> 3) + 1), i % 16 < 8 ? "" : "use"] : ["", "off"]));
      const calls = side === 0 ? v.more + 1 : Math.ceil(size / 32), answer = side === 1 && gap ? "違う（誤り）" : "同じ（正しい）";
      return {
        cells: { columns: 16, items: [...row("A"), ...row("F")] },
        bars: [{ label: "比べる回数（まとめて32バイトまで）", value: calls, text: `${calls} 回`, kind: "計算" }, { label: "先に0にするバイト", value: side === 2 ? gap : 0, text: `${side === 2 ? gap : 0} バイト`, kind: "計算" }],
        say: `上半分と下半分は、同じ値の行です。答え: ${answer}`
      };
    },
    verdict: (v) => (v.first === 3 ? "すき間がないので、そのまま比べても正しく、0にする手間もかかりません。" : "まとめて比べても正しいのは、0にそろえたときだけです。")
  });

  add("キーをバイトのまま渡す", {
    unit: "ns（目安）",
    knobs: [{ id: "work", label: "すること", options: ["文字列のキーで、別の表を引く", "数値の行を1行写す"] }, { id: "size", label: "キーの文字数", min: 4, max: 200, value: 25, unit: "文字" }],
    sides: ["値に戻して渡す", "バイトのまま渡す"],
    why: "表の中のキーは、もうバイトの列です。別の表もバイトの列で探すので、文字列を作って書き直す往復は要りません。ごみも出ません。残る時間は、索引と行のメモリ待ちです。数値だけの行は、もともと変換が要りません。バイトのまま渡すと、使い回す入れ物へ一度写す分だけ遅くなります。",
    draw: (v, after) => {
      const each = v.size;
      if (v.work === 1) return { lanes: [{ name: "1行を写す", tasks: [{ name: "行を探す", kind: "メモリ待ち", ms: 12 }, ...(after ? [{ name: "入れ物へ写す", ms: 9 }, { name: "渡し直す", ms: 6 }] : []), { name: "別の表へ書く", kind: "メモリ待ち", ms: 14 }] }], say: after ? "変換が要らないのに、入れ物へ写す手間が増えます。" : "値をそのまま書けます。" };
      return { lanes: [{ name: "1件を引く", tasks: [...(after ? [] : [{ name: "文字列を作る", kind: "割り当て", ms: 30 + each * 1.2 }, { name: "バイトに書く", ms: 15 + each * 0.8 }]), { name: "混ぜる", ms: 4 + each * 0.2 }, { name: "索引と行を見る", kind: "メモリ待ち", ms: 45 }] }], say: after ? "書いてあるバイトを、そのまま混ぜて比べます。" : "1件ごとに文字列を作り、バイトに直したら捨てます。" };
    }
  });

  add("決めた形の行で保存", {
    unit: "ns（目安）",
    knobs: [{ id: "kind", label: "列の型", options: ["文字列", "日時", "整数だけ"] }, { id: "columns", label: "その型の列", min: 1, max: 8, value: 3, unit: "個" }],
    sides: ["MemoryPackに任せる", "決めた形で直接書く"],
    why: "型ごとに、列を置く場所を先に決めます。文字列のキーは、使い回す置き場へ直接書くので、毎回の小さな配列が要りません。整数は、メモリの並びが決めた形と同じなら、どちらもまとめて写せるので差がありません。日時は、決めた形と.NETの中の形が違います。読むときに組み立て直すので、遅くなります。形を決めた得は、.NETの並びが変わっても読めることにもあります。",
    draw: (v, after) => {
      const c = v.columns, find = { name: "索引と行を見る", kind: "メモリ待ち", ms: 40 };
      const own = [
        after ? [{ name: "キーを置き場へ書く", ms: 18 }, find, { name: "文字列を作る", kind: "割り当て", ms: c * 45 }] : [{ name: "キー用の配列を作る", kind: "割り当て", ms: 24 }, { name: "キーを書く", ms: 18 }, find, { name: "列を順にたどる", ms: c * 8 }, { name: "文字列を作る", kind: "割り当て", ms: c * 45 }],
        [find, after ? { name: "日時を組み立て直す", ms: c * 10 } : { name: "まとめて写す", ms: 2 + c }],
        [find, { name: "まとめて写す", ms: 2 + c * 0.3 }]
      ][v.kind];
      return { lanes: [{ name: "1件を検索", tasks: own }], say: [after ? "キー用の配列を作りません。値の文字列は、どちらでも作ります。" : "検索のたびに、キーを書く配列を作ります。", after ? "並びが違うので、まとめて写せません。" : "メモリの形のまま写します。", "並びが同じなので、することも同じです。"][v.kind] };
    }
  });

  add("列ごとにまとめる行(可変長)", {
    knobs: [{ id: "read", label: "読む列", options: ["文字列1", "文字列2", "文字列3", "数値", "全部の列"], value: 2 }, { id: "size", label: "文字列1つの長さ", min: 4, max: 80, step: 4, value: 32, unit: "バイト" }],
    sides: ["宣言した順に続けて置く", "固定長、長さの表、中身に分ける"],
    why: "前は、3つめの文字列へ着くために、手前の列の長さと中身を順にたどりました。いまは、固定長の列と長さの表が先頭にまとまっています。長さを足せば場所が分かり、手前の中身には触りません。数値だけなら先頭で終わります。全部の列を読むときは、読む量がほぼ同じです。残る詰まりは、使う文字列を作る割り当てです。",
    draw: (v, after) => {
      const w = v.size / 4, body = (k, on) => times(w, () => [`文${k}`, on]), items = [];
      let steps;
      if (after) {
        const need = v.read === 3 ? 0 : v.read === 4 ? 3 : v.read + 1;
        items.push(["数", v.read >= 3 ? "use" : "head"], ...times(3, (k) => [`長${k + 1}`, k < need ? "now" : "head"]));
        for (let k = 0; k < 3; k++) items.push(...body(k + 1, v.read === k || v.read === 4 ? "use" : "off"));
        steps = v.read === 3 ? "数値は先頭にあります。" : `長さを${need}つ見て、場所を計算します。`;
      } else {
        const reach = v.read >= 3 ? 2 : v.read;
        for (let k = 0; k < 3; k++) items.push([`長${k + 1}`, k <= reach ? "now" : "off"], ...body(k + 1, k === v.read || v.read === 4 ? "use" : k < reach || v.read === 3 ? "waste" : "off"));
        items.push(["数", v.read >= 3 ? "use" : "off"]);
        steps = `先頭から、${v.read >= 3 ? 4 : v.read + 1}列を順にたどります。`;
      }
      const touched = items.filter((c) => ["use", "now", "waste"].includes(c[1])).length * 4;
      return {
        cells: { columns: 16, items },
        bars: [{ label: "目的の列までに通るバイト", value: touched, text: `${touched} バイト`, kind: "メモリ待ち" }, { label: "行の大きさ", value: items.length * 4, text: `${items.length * 4} バイト`, kind: "割り当て" }],
        say: `${steps}マス1つは4バイトです。`
      };
    }
  });

  add("変えた列の前の値だけ残す", {
    knobs: [{ id: "kind", label: "行の種類", options: ["長さが決まっている", "長さが変わる"] }, { id: "row", label: "行の長さ", min: 32, max: 512, step: 16, value: 256, unit: "バイト" }, { id: "changed", label: "変える固定長の列の合計", min: 8, max: 128, step: 8, value: 8, unit: "バイト" }, { id: "reader", label: "読み取り", options: ["開いている", "開いていない"] }],
    sides: ["前の行を丸ごと残す", "変えた列だけ残す"],
    why: "行は、その場で上書きします。開いている読み取りには、始めた時点の値を見せるので、前の値を別に残します。残すのが変えた列だけなら、写す量も割り当ても減ります。読む人は、いまの行に前の列を重ねて戻します。固定長で減る量が64バイトより小さいときは、重ねる手間が目立つので、丸ごと残します。長い文字列そのものを変えるときは、行を新しい場所へ移すことがあり、更新が少し遅くなります。",
    draw: (v, after) => {
      const changed = Math.min(v.changed, v.row), whole = !after || v.kind === 0 && v.row - changed < 64, open = v.reader === 0, kept = open ? (whole ? v.row : changed) : 0;
      return {
        cells: { columns: 16, items: times(v.row / 8, (i) => (i < changed / 8 ? ["変", open ? "now" : "use"] : ["列", open && whole ? "waste" : "off"])) },
        bars: [{ label: "1回の更新で写す前の値", value: kept, text: `${kept} バイト`, kind: "メモリ待ち" }, { label: "読み取りが閉じるまで持つ量（記録の128バイト込み）", value: open ? kept + 128 : 0, text: `${open ? kept + 128 : 0} バイト`, kind: "割り当て" }, { label: "前の内容に戻すときに読む所", value: open ? (whole ? 1 : 2) : 0, text: open ? (whole ? "残した行だけ" : "いまの行と、残した列") : "なし", kind: "計算" }],
        say: !open ? "これから読む人がいないので、何も残しません。" : after && whole ? "減る量が64バイトより小さいので、丸ごと残します。" : after ? "変えた列だけを残します。" : "変えない列も写します。"
      };
    }
  });

  add("更新4案の比較", {
    knobs: [{ id: "updates", label: "同じ行を更新した回数", min: 0, max: 8, value: 3, unit: "回" }, { id: "reader", label: "読み取り", options: ["最初から開いたまま", "開いていない"] }],
    sides: ["A 後ろに足す", "B 上書きだけ", "C 前の行を丸ごと残す", "D 変えた列だけ残す"],
    why: "更新の仕方を選ぶための実験です。Aは古い行が置き場に散らばり、後で詰め直します。Bはいちばん身軽ですが、読み始めた時点を見せられません。CとDは今の行が1か所に残り、古い分を別に置きます。Dは残す量が減る代わりに、変わった列を探して比べます。1つの案がいつも勝つわけではありません。製品は、行ごとの更新ではCに近い形、列を指定した更新ではDに近い形を使います。列は呼ぶ側が指定するので、探す手間はありません。誰も読んでいなければ、何も残しません。",
    intro: ["同じ行を何度も書き換えるとき、新しい値と前の値をどこに置くかを比べます。読んでいる人には、読み始めた時の値を見せる必要があります。"],
    marks: [["used", "いまの行"], ["new", "いま書いた所"], ["other", "読んでいる人のために残す前の値"], ["moving", "もう不要な行"]],
    draw: (v, after, side) => {
      const u = v.updates, open = v.reader === 0, run = film();
      const kept = side === 2 && open ? u * 56 : side === 3 && open ? u * 8 : 0, dead = side === 0 ? u * 56 : 0;
      const show = (done, now) => {
        const place = new Uint8Array(63), old = new Uint8Array(56);
        if (side === 0) { for (let i = 0; i < done; i++) place.fill(open ? 4 : 3, i * 7, i * 7 + 7); place.fill(now ? 2 : 1, done * 7, done * 7 + 7); } else place.fill(now ? 2 : 1, 0, 7);
        if (open && side === 2) old.fill(4, 0, done * 7);
        if (open && side === 3) old.fill(4, 0, done);
        return [place, old];
      };
      run.step(3, () => ({ groups: show(0, false), say: "残高0の行があります。" }));
      for (let i = 1; i <= u; i++) {
        run.step(2, () => ({ groups: show(i, true), say: [`残高${i}の行を、後ろに書き足しました。`, `残高${i}で上書きしました。`, open ? `前の行を丸ごと別に残してから、残高${i}で上書きしました。` : `残高${i}で上書きしました。`, open ? `変わる列の前の値だけを残してから、残高${i}で上書きしました。` : `残高${i}で上書きしました。`][side] }));
        run.step(1, () => ({ groups: show(i, false), say: `${i}回書き換えました。` }));
      }
      return {
        places: run.places(["行の置き場", "前の値の置き場"], [63, 56], 28),
        bars: [{ label: "余分に持つ量", value: kept + dead, text: `${kept + dead} バイト`, kind: "割り当て" }, { label: "更新で書いて写す量の合計", value: u * 56 + kept, text: `${u * 56 + kept} バイト`, kind: "メモリ待ち" }, { label: "違いを探して比べる量", value: side === 3 ? u * 56 : 0, text: `${side === 3 ? u * 56 : 0} バイト`, kind: "計算" }],
        say: `マス1つは8バイトです。${open ? (side === 1 && u ? "読み取り中の人にも、新しい値が見えてしまいます。" : "読み始めた時点の残高0を見せられます。") : side === 0 && u ? "不要な行は、詰め直すまで残ります。" : "残す物はありません。"}`
      };
    },
    note: "1行を56バイト、変える列を8バイトとして数えた例です。版の番号などの見出しは入れていません。実験の値は Document/table-store-technology-review.html の第2章にあります。"
  });

  const grow = (first, more, updates, spare) => {
    let length = first, room = first, moves = 0, dead = 0;
    for (let i = 0; i < updates; i++) {
      length += more;
      if (length > room) { dead += room; room = round8(length + (spare ? Math.floor(length / 4) : 0)); moves++; }
    }
    return { length, room, moves, dead };
  };
  add("器に余裕を持たせる", {
    knobs: [{ id: "more", label: "1回に伸びる量", min: 0, max: 80, step: 4, value: 8, unit: "バイト" }, { id: "updates", label: "書き換える回数", min: 1, max: 40, value: 16, unit: "回" }],
    sides: ["ちょうどの大きさ", "1.25倍の器"],
    why: "器に入らないと、新しい場所へ行を書き、索引を直し、前の場所を不要にします。伸びた行に4分の1の余裕を付けると、次の何回かはその場で書けます。移す回数と、後の詰め直しが減ります。代わりに、使っていない場所を持ちます。最初に足すときは余裕を付けません。伸びない行では、どちらも移しません。1回で4分の1より大きく伸びる間は、余裕を付けても毎回移るので、場所だけ損をします。",
    intro: ["文字列などが伸びて、行が元の場所に入らなくなったときの動きです。入らなければ、後ろの新しい場所へ行を丸ごと移します。"],
    marks: [["used", "いまの行"], ["new", "いま伸びた分"], ["other", "伸びるための余裕"], ["moving", "移した後の、不要になった場所"]],
    draw: (v, after) => {
      const r = grow(104, v.more, v.updates, after), all = (x) => x.dead + x.room, whole = Math.max(...[false, true].map((x) => all(grow(104, v.more, v.updates, x))));
      const scale = Math.max(1, Math.ceil(whole / 512 / 8)) * 8, cut = (x) => Math.ceil(x / scale), room = cut(whole) + 1, run = film();
      let start = 0, box = 104, length = 104;
      const show = (from, size, old, now, mark) => { const cells = pile(room, [3, cut(from)]); cells.fill(4, cut(from), cut(from + size)); cells.fill(1, cut(from), cut(from + now)); if (mark && now > old) cells.fill(2, cut(from + old), Math.max(cut(from + old) + 1, cut(from + now))); return [cells.subarray(0, room)]; };
      run.step(1, () => ({ groups: show(0, 104, 104, 104), say: "104バイトの行があります。" }));
      for (let i = 1; i <= v.updates; i++) {
        const old = length, before = [start, box];
        length += v.more;
        if (length > box) {
          start += box;
          box = round8(length + (after ? Math.floor(length / 4) : 0));
          const at = start, size = box, now = length;
          run.step(1 + now / 52, (share) => (share < 0.5 ? { groups: show(before[0], before[1], old, old), busy: 0, say: `${i}回目。${n(now)}バイトになり、入りません。` } : { groups: show(at, size, old, now, true), busy: 0, say: `${i}回目。新しい場所へ移しました。前の場所は不要です。` }), now);
        } else {
          const now = length;
          run.step(1, () => ({ groups: show(before[0], before[1], old, now, true), say: `${i}回目。${n(now)}バイトになりました。その場で書けました。` }));
        }
      }
      const end = [start, box, length];
      run.step(1, () => ({ groups: show(end[0], end[1], end[2], end[2]), say: `${v.updates}回書き換えて、${n(end[2])}バイトになりました。` }));
      return {
        places: run.places(["行の置き場"], [room], 32, "移して止まった所（高さは、写したバイト数）"),
        bars: [{ label: "新しい場所へ移した回数", value: r.moves, text: `${r.moves} 回`, kind: "メモリ待ち" }, { label: "不要になった場所", value: r.dead, text: bytes(r.dead), kind: "割り当て" }, { label: "器の空き", value: r.room - r.length, text: `${r.room - r.length} バイト`, kind: "その他" }],
        say: `マス1つは ${scale} バイトです。`
      };
    }
  });

  add("詰め直し", {
    knobs: [{ id: "gone", label: "不要になった行", min: 0, max: 100, step: 5, value: 65, unit: "%" }, { id: "where", label: "不要な行の場所", options: ["散らばっている", "前に固まっている"] }],
    sides: ["詰め直さない", "半分を超えたら詰め直す"],
    why: "不要な行に印を付けるだけでは、塊は大きいままです。全件読みは、空きだらけの塊を全部通ります。生きた行だけを新しい塊へ写すと、読む量とメモリが減ります。写す手間がかかるので、区画の不要な行が生きた行より多く、塊1つ分（64 KB）以上たまるまで待ちます。写すのも、半分以上が不要な塊だけです。詰まりは、行を写して索引を直す所へ移ります。索引は、行が枠の8分の1より減ったときに、別に縮めます。",
    intro: ["消した行には、まず「不要」の印だけを付けます。場所はすぐには空きません。不要な行が増えたら、生きた行だけを別の塊へ写し、元の塊を返します。これが、行を減らしたときの縮小です。", "小さな四角が1つの塊です。1マスは4 KB分の行です。"],
    marks: [["free", "空き"], ["used", "生きた行"], ["new", "いま写した行"], ["moving", "不要な行"]],
    draw: (v, after) => {
      // 1つの区画の8塊。1塊は16マスで、1マスは4 KB
      const total = 128, count = Math.round(total * v.gone / 100), order = times(total, (i) => i).sort((a, b) => (v.where ? a - b : mix(a + 1) - mix(b + 1))).slice(0, count);
      const blocks = times(12, (b) => (b < 8 ? times(16, (i) => b * 16 + i) : null)), free = [11, 10, 9, 8], run = film();
      let current = 7, live = total, dead = 0, copied = 0, gone = 0;
      const shot = () => blocks.map((b) => Uint8Array.from(b ?? [], (x) => (x === -1 ? 3 : x === null ? 0 : 1))), left = () => blocks.filter(Boolean).length;
      const drop = (b) => { dead -= blocks[b].filter((x) => x === -1).length; blocks[b] = null; free.push(b); if (current === b) current = -1; };
      const pack = () => {
        if (!after || dead <= live || dead < 16) return;
        for (let b = 0; b < 12; b++) {
          if (!blocks[b] || blocks[b].filter((x) => x === -1).length * 2 < blocks[b].filter((x) => x !== null).length) continue;
          if (current === b) current = -1;
          const from = shot(), moves = [];
          blocks[b].forEach((row, i) => {
            if (row === null || row === -1) return;
            if (current < 0 || !blocks[current].includes(null)) { current = free.pop(); blocks[current] = Array(16).fill(null); }
            const to = blocks[current].indexOf(null);
            blocks[current][to] = row; blocks[b][i] = -1; dead++;
            moves.push([i, current, to]);
          });
          copied += moves.length;
          drop(b);
          const held = moves.length;
          run.step(held * 2, (share) => {
            const now = from.map((x) => x.slice()), done = Math.ceil(held * share);
            for (const [i, to, k] of moves.slice(0, done)) { if (!now[to].length) now[to] = new Uint8Array(16); now[b][i] = 3; now[to][k] = 2; }
            return { groups: now, busy: b, say: `不要な行が生きた行を超えました。塊${b + 1}の生きた行を写しています（${done} / ${held}）。写し終えたら、塊${b + 1}を返します。` };
          }, held * 4);
        }
      };
      const begin = shot();
      run.step(6, () => ({ groups: begin, say: "8つの塊に、行が一杯に入っています。" }));
      for (const row of order) {
        const b = blocks.findIndex((x) => x?.includes(row));
        blocks[b][blocks[b].indexOf(row)] = -1;
        live--; dead++; gone++;
        if (blocks[b].every((x) => x === -1 || x === null)) drop(b);
        const now = shot(), rest = left(), done = gone;
        run.step(1, () => ({ groups: now, say: `${done * 4} KB分の行を消しました。塊は ${rest} 個残っています。` }));
        pack();
      }
      const end = shot(), kept = left();
      run.step(4, () => ({ groups: end, say: `終わりです。生きた行は ${live * 4} KB、塊は ${kept} 個（${kept * 64} KB）です。` }));
      return {
        places: { ...run.places(null, times(12, () => 16), 4, "写して止まった所（高さは、写した量）"), room: 16 },
        bars: [{ label: "全件読みで通る塊", value: kept, text: `${kept} 塊`, kind: "メモリ待ち" }, { label: "写した行", value: copied, text: `${copied * 4} KB`, kind: "計算" }],
        say: after && !copied && count ? "まだ詰め直しの条件に届いていません。行がなくなった塊は、写さずにそのまま返します。" : ""
      };
    }
  });

  add("消した枠を戻す", {
    knobs: [{ id: "turns", label: "1つ消して1つ足す", min: 0, max: 300, value: 17, unit: "回" }, { id: "rows", label: "いつもある行", min: 8, max: 44, value: 30, unit: "行 / 64枠" }],
    sides: ["印を残すだけ", "空へ戻し、使い直す"],
    why: "消した枠を空にすると、その先に置いたキーへ着けなくなります。だから印を残します。ただし次の枠が空なら、もう先はないので、続いている印もまとめて空へ戻せます。足すときも、通り道の印を使い直します。印が減ると、探す距離が短くなり、索引の並べ直しも減ります。消さない表では、差はありません。",
    intro: ["索引から1行を消して、別の1行を足すことを繰り返します。消した枠をただの空きにすると、その先にある行を見つけられなくなるので、「消した印」を残します。"],
    marks: [["free", "空いている枠"], ["used", "行が入った枠"], ["new", "いま入れた行"], ["moving", "消した印"]],
    draw: (v, after) => {
      let slots = Array(64).fill(0), rebuilt = 0;
      const run = film(), shot = (at = -1) => { const now = Uint8Array.from(slots, (x) => (x > 0 ? 1 : x < 0 ? 3 : 0)); if (at >= 0) now[at] = 2; return now; };
      const place = (key) => { let i = mix(key) % 64, first = -1; while (slots[i]) { if (slots[i] === -1 && first < 0) first = i; i = (i + 1) % 64; } i = after && first >= 0 ? first : i; slots[i] = key; return i; };
      const insert = (key) => {
        if ((slots.filter((x) => x).length + 1) * 4 > 64 * 3) {
          const live = slots.filter((x) => x > 0), old = shot();
          slots = Array(64).fill(0); live.forEach(place); rebuilt++;
          const now = shot();
          run.step(live.length, (share) => ({ groups: [share < 0.5 ? old : now], busy: 0, say: `印と行で4分の3を超えました。${live.length}行を並べ直しています。` }), live.length);
        }
        return place(key);
      };
      for (let key = 1; key <= v.rows; key++) insert(key);
      const begin = shot();
      run.step(5, () => ({ groups: [begin], say: `${v.rows}行が入っています。` }));
      for (let t = 1; t <= v.turns; t++) {
        const at = slots.indexOf(t);
        slots[at] = -1;
        if (after && !slots[(at + 1) % 64]) for (let i = at; slots[i] === -1; i = (i + 63) % 64) slots[i] = 0;
        const now = shot(insert(v.rows + t)), marks = slots.filter((x) => x === -1).length;
        run.step(1, () => ({ groups: [now], say: `${t}回目。1行を消して、1行を足しました。印は ${marks} 枠です。` }));
      }
      const end = shot();
      let walked = 0;
      for (let s = 0; s < 64; s++) for (let i = s; ; i = (i + 1) % 64) { walked++; if (!slots[i]) break; }
      const marks = slots.filter((x) => x === -1).length;
      run.step(3, () => ({ groups: [end], say: `終わりです。印は ${marks} 枠残りました。` }));
      return {
        places: { ...run.places(["索引（64枠）"], [64], 32, "並べ直して止まった所（高さと幅は、入れ直した行の数）"), big: true },
        bars: [{ label: "残っている印", value: marks, text: `${marks} 枠`, kind: "メモリ待ち" }, { label: "ないキーを探すときに見る枠（平均）", value: walked / 64, text: `${(walked / 64).toFixed(1)} 枠`, kind: "メモリ待ち" }, { label: "索引を並べ直した回数", value: rebuilt, text: `${rebuilt} 回`, kind: "計算" }]
      };
    },
    verdict: (v, a, b) => (v.turns === 0 ? "まだ何も消していないので、同じです。" : b.bars[1].value > a.bars[1].value ? "印を残すほうは、並べ直したすぐ後なので短く見えます。代わりに、並べ直しの手間を払っています。" : "")
  });

  add("索引を縮める", {
    knobs: [{ id: "rows", label: "はじめの行", min: 50, max: 1500, step: 50, value: 700, unit: "行" }, { id: "gone", label: "消す行", min: 0, max: 100, step: 1, value: 97, unit: "%" }],
    intro: ["行を大量に消した後の索引です。索引は、キーから行の場所を引くための表です。行が減っても、枠の数をそのままにするか、小さく作り直すかを比べます。"],
    marks: [["free", "空いている枠"], ["used", "行が入った枠"], ["moving", "作り直しで入れ直している枠"], ["other", "消した印"]],
    sides: ["枠の数はそのまま", "8分の1を下回ったら縮める"],
    why: "索引は、行が増えると2倍に広がります。前は、行を消しても狭くなりませんでした。いまは、生きた行が枠の8分の1より減ると、行の数の2倍から4倍の枠で作り直します。減ったメモリは、ほかの仕事に回せます。縮めた直後は、広げる境目（4分の3）からも、次に縮める境目（8分の1）からも離れています。だから、足したり消したりを繰り返しても、作り直しは続きません。詰まりは、作り直すときに行を読む時間へ移ります。",
    draw: (v, after) => {
      const run = film(), first = Math.max(16, 2 ** Math.ceil(Math.log2(v.rows / 0.75))), order = times(v.rows, (i) => i + 1).sort((a, b) => mix(a * 3) - mix(b * 3)).slice(0, Math.round(v.rows * v.gone / 100));
      const live = new Set(times(v.rows, (i) => i + 1));
      const build = (size, keys) => { const cells = Array(size).fill(0); for (const key of keys) { let i = (mix(key) >>> 6) & (size - 1); while (cells[i]) i = (i + 1) & (size - 1); cells[i] = key; } return cells; };
      const shot = () => Uint8Array.from(cells, (x) => (x === -1 ? 4 : x ? 1 : 0));
      let cells = build(first, live), moved = 0, rebuilt = 0;
      const show = (cost, say) => { const now = shot(); run.step(cost, () => ({ groups: [now], say })); };
      show(20, `${n(v.rows)}行が、${n(first)}枠に入っています。`);
      order.forEach((key, at) => {
        const last = cells.length - 1;
        let i = cells.indexOf(key);
        cells[i] = -1;
        live.delete(key);
        if (!cells[(i + 1) & last]) for (; cells[i] === -1; i = (i + last) & last) cells[i] = 0;
        show(1, `${n(at + 1)}行を消しました。残りは ${n(live.size)}行、索引は ${n(cells.length)}枠です。`);
        if (!after || cells.length <= 16 || live.size * 8 >= cells.length) return;
        rebuilt++;
        const held = [...live], size = held.length ? shrunk(held.length) : 0;
        cells = size ? build(size, held) : [];
        moved += held.length;
        if (held.length) run.step(held.length, (share) => ({ groups: [Uint8Array.from(build(size, held.slice(0, Math.ceil(held.length * share))), (x) => (x ? 3 : 0))], busy: 0, say: `残りが8分の1を下回りました。${n(size)}枠で作り直しています。` }), held.length);
      });
      const size = cells.length;
      show(20, size ? `終わりです。${n(live.size)}行に、${n(size)}枠の索引が残りました。` : "行がなくなったので、索引も手放しました。");
      return {
        places: run.places(["1つの区画の索引"], [first], 32, "作り直して止まった所（高さと幅は、入れ直した行の数）"),
        bars: [{ label: "最後に残る索引", value: size * 8, text: bytes(size * 8), kind: "割り当て" }, { label: "縮めるために入れ直した行", value: moved, text: `${n(moved)} 行（${rebuilt} 回）`, kind: "メモリ待ち" }]
      };
    },
    note: "1枠は8バイトです。製品と同じ決まりで、ここで本当に動かして数えました。製品では、列挙が開いている間は縮めず、閉じた後に縮めます。",
    verdict: (v, a, b) => (b.bars[0].value < a.bars[0].value ? `残る索引は ${a.bars[0].text} → ${b.bars[0].text}です。` : "行がまだ枠の8分の1以上あるので、どちらも縮めません。")
  });

  add("巨大な行は専用の塊", {
    knobs: [{ id: "large", label: "大きい行", min: 8, max: 1024, step: 8, value: 304, unit: "KB" }, { id: "small", label: "4 KBの行", min: 4, max: 64, value: 24, unit: "行" }],
    sides: ["塊をいちばん大きい行に合わせる", "大きい行だけ専用の塊"],
    why: "塊には、いちばん大きい行も入る必要があります。全部の塊を合わせて広げると、小さい行の塊まで大きくなり、空きが増えます。溢れたときに1回で動かす量も増えます。64 KBを超える行だけを、その大きさの塊に1行で置けば、ほかの塊は64 KBのままです。書きかけの塊も閉じません。64 KB以下の行では、どちらも同じです。残る詰まりは、大きい行そのものを写して読み書きする時間です。",
    intro: ["行は64 KBの塊に詰めて置きます。画像のような大きな行が1つ来たとき、塊の大きさをどう決めるかを比べます。1マスは4 KBです。"],
    marks: [["free", "確保したのに空いている所"], ["used", "小さい行"], ["new", "いま入れた行"], ["other", "大きい行"]],
    draw: (v, after) => {
      const alone = after && v.large > 64, size = alone ? 64 : Math.max(64, 2 ** Math.ceil(Math.log2(v.large))), blocks = [], puts = [];
      let now = null;
      const put = (kb, large) => {
        let to = now;
        if (large && alone) { to = { size: kb, used: 0 }; blocks.push(to); }
        else if (!now || now.size - now.used < kb) { to = now = { size, used: 0 }; blocks.push(now); }
        puts.push({ block: blocks.indexOf(to), from: to.used / 4, to: (to.used + kb) / 4, large });
        to.used += kb;
      };
      for (let i = 0; i < v.small; i++) { if (i === v.small >> 1) put(v.large, true); put(4, false); }
      const total = blocks.reduce((s, b) => s + b.size, 0), free = blocks.reduce((s, b) => s + b.size - b.used, 0), run = film();
      const show = (count) => { const cells = blocks.map(() => new Uint8Array(0)); puts.slice(0, count).forEach((p, i) => { if (!cells[p.block].length) cells[p.block] = new Uint8Array(blocks[p.block].size / 4); cells[p.block].fill(i === count - 1 && count < puts.length ? 2 : p.large ? 4 : 1, p.from, p.to); }); return cells; };
      puts.forEach((p, i) => run.step(1, () => ({ groups: show(i + 1), say: p.large ? `${n(v.large)} KBの行を、塊${p.block + 1}に入れました。` : `${i + 1}行目を、塊${p.block + 1}に入れました。` })));
      run.step(2, () => ({ groups: show(puts.length), say: `終わりです。確保した ${n(total)} KBのうち、${n(free)} KBが空いています。` }));
      return {
        places: run.places(blocks.map((b, i) => `塊${i + 1}（${n(b.size)} KB）`), blocks.map((b) => b.size / 4), 32),
        bars: [{ label: "確保したメモリ", value: total, text: `${n(total)} KB`, kind: "割り当て" }, { label: "空いている分", value: free, text: `${n(free)} KB`, kind: "その他" }, { label: "小さい行の塊を1つ動かす量", value: size, text: `${n(size)} KB`, kind: "ディスク" }]
      };
    },
    verdict: (v) => (v.large <= 64 ? "普通の塊に入るので、どちらも同じ置き方です。" : ""),
    note: "塊の大きさは、いちばん大きいときの64 KBで描いています。製品の区画は1 KBの塊から始め、2倍ずつ広げます。"
  });

  const childBytes = (v) => (v.row ? 34 : 4);
  const inlineCost = (v, count) => (v.work === 0 ? 180 + count * childBytes(v) : 200 + count * childBytes(v) * 2.6), apartCost = (v, count) => (v.work === 0 ? 180 + count * (v.row ? 95 : 45) : 300);
  add("子の行を親の中に置く", {
    unit: "ns（目安）",
    knobs: [{ id: "work", label: "すること", options: ["親と子を丸ごと読む", "子を1件だけ変える"] }, { id: "row", label: "子の行", options: ["固定長 8バイト", "文字列つき"] }, { id: "count", label: "親1件の子", min: 1, max: 1024, value: 16, log: true, unit: "件" }],
    sides: ["別の表に置く", "親の行の中に置く"],
    why: "丸ごと読むときは、親を1回引けば、子は隣に並んでいます。子の数だけ起きる索引とメモリの待ちが消えます。子を1件だけ変えるときは、逆です。親の行を全部読み、全部書き直します。詰まりは、索引をたどる回数から、行を写す量へ移ります。どちらを多く使うかで選ぶので、まだ実験の扱いです。",
    draw: (v, after) => {
      const c = v.count, one = childBytes(v);
      if (v.work === 0) return { lanes: [{ name: "丸ごと読む", tasks: after ? [{ name: "親を引く", kind: "メモリ待ち", ms: 180 }, { name: "隣の子を読む", ms: c * one }] : [{ name: "親を引く", kind: "メモリ待ち", ms: 180 }, { name: `子を${n(c)}回引く`, kind: "メモリ待ち", ms: c * (v.row ? 95 : 45) }] }], say: after ? "索引は1回だけ見ます。" : `索引を ${n(c + 1)} 回見ます。` };
      return { lanes: [{ name: "1件変える", tasks: after ? [{ name: "親を引く", kind: "メモリ待ち", ms: 200 }, { name: `子${n(c)}件を全部読む`, ms: c * one }, { name: "全部書き直す", kind: "割り当て", ms: c * one * 1.6 }] : [{ name: "子を引く", kind: "メモリ待ち", ms: 200 }, { name: "その行だけ書く", ms: 100 }] }], say: after ? "1件のために、子を全部読み書きします。" : "ほかの子には触りません。" };
    },
    curve: { knob: "count", x: "親1件の子の数", y: "時間の目安", from: 1, to: 1024, log: true, series: [{ name: "別の表", f: (x, v) => apartCost(v, x) }, { name: "親の中", f: (x, v) => inlineCost(v, x) }] },
    note: "線の交わる所は、目安の値から計算した場所です。測った境目は「効く条件」の欄にあります。"
  });

  add("索引の置き場所を選ぶ", {
    knobs: [{ id: "rows", label: "行", min: 5, max: 400, step: 5, value: 100, unit: "万行" }, { id: "limit", label: "メモリの上限", min: 4, max: 128, step: 4, value: 24, unit: "MB" }],
    sides: ["いつもメモリ", "いつも対応づけたファイル", "足りなくなったら移す"],
    why: "メモリの索引は速いのですが、上限に入らなければ例外で止まります。メモリに対応づけたファイルなら、溢れてもOSが出し入れします。3つめは、収まる間はメモリだけを使います。上限に達し、索引が上限の半分を超えていれば、区画ごとにファイルへ移します。OSのメモリに余裕がなければ、詰まりは索引のページを読むディスクへ移ります。どれでも引く処理は同じで、置き場所を見る分岐はありません。",
    intro: ["行が増えていくときに、索引と行がメモリとファイルのどちらに置かれるかを見ます。メモリは、決めた上限までしか使えません。"],
    marks: [["free", "空き"], ["used", "行"], ["other", "索引"], ["moving", "上限を超えて止まった所"]],
    draw: (v, after, side) => {
      const all = v.rows * 1e4, run = film(), whole = 2 ** Math.ceil(Math.log2(all / 64 / 0.75)) * 8 * 64 / (1 << 20) + all * 24 / (1 << 20), unit = Math.max(v.limit / 128, whole / 512), room = Math.ceil(v.limit / unit), file = Math.ceil(whole / unit) + 1;
      let moved = side === 1 ? 64 : 0, last = null, before = 0;
      for (let i = 1; i <= 40; i++) {
        const rows = all * i / 40, slots = 2 ** Math.ceil(Math.log2(rows / 64 / 0.75)), each = slots * 8 / (1 << 20), index = each * 64, body = rows * 24 / (1 << 20), full = index + body > v.limit;
        if (side === 2 && full) while (moved < 64 && (64 - moved) * each > v.limit / 2) moved++;
        const memory = (64 - moved) * each, fails = memory > v.limit, inMemory = fails ? 0 : Math.min(body, v.limit - memory), out = index - memory + body - inMemory;
        last = { index, memory, body, inMemory, full, fails, moved };
        const now = last;
        run.step(1, () => ({
          groups: [fails ? pile(room, [3, room]) : pile(room, [4, memory / unit], [1, inMemory / unit]), pile(file, [4, (index - memory) / unit], [1, fails ? 0 : (body - inMemory) / unit])], busy: fails ? 0 : -1,
          say: `${n(rows / 1e4)}万行。${fails ? "索引だけで上限を超え、例外で止まりました。" : now.moved && side === 2 ? `${now.moved}区画の索引をファイルへ移しました。` : full ? "入らない行は、ファイルへ移しています。" : "全部メモリに入っています。"}`
        }), fails ? 0 : Math.max(0, out - before));
        before = out;
        if (fails) break;
      }
      const { index, memory, body, inMemory, full, fails } = last;
      return {
        places: run.places([`メモリ（上限 ${v.limit} MB）`, "ファイル"], [room, file], 32, "その間にファイルへ増えた量"),
        bars: [{ label: "メモリの索引", value: memory, text: `${memory.toFixed(1)} MB`, kind: "メモリ待ち" }, { label: "ファイルの索引", value: index - memory, text: `${(index - memory).toFixed(1)} MB`, kind: "ディスク" }, { label: "メモリに残せる行", value: inMemory, text: `${inMemory.toFixed(1)} / ${body.toFixed(1)} MB`, kind: "計算" }],
        say: fails ? "索引だけで上限を超えるので、例外で止まります。" : side === 1 ? "索引は上限の外ですが、OSのメモリを使います。" : side === 2 ? (moved ? `${moved}区画の索引を移しました。` : full ? "行は溢れますが、索引は上限の半分以下なので動かしません。" : "全部メモリに収まるので、ファイルを作りません。") : "索引は、最後までメモリに残ります。"
      };
    },
    note: "1行を24バイトとして計算した例です。"
  });

  add("保存時に列ごとに並べる版の表", {
    knobs: [{ id: "work", label: "すること", options: ["1列を合計する", "1行を読む", "全部の列を読む"] }, { id: "column", label: "列の数", min: 2, max: 16, value: 8, unit: "列" }],
    sides: ["行ごとに並べる", "列ごとに並べる"],
    why: "保存した塊は、もう書き換えません。だから、行ごとの並びを列ごとに変えられます。1列の合計では、その列だけを続けて読めます。1行を読むときは、列の数だけ離れた場所へ行くので、不利です。全部の列を読むときは、量が同じです。まだ試作で、使うかは決まっていません。クエリが必要な列を保存先へ伝える仕組みも、まだありません。",
    draw: (v, after) => {
      const rows = 16, c = v.column, items = times(rows * c, (i) => { const row = after ? i % rows : Math.floor(i / c), col = after ? Math.floor(i / rows) : i % c; return { col, on: v.work === 0 ? col === 1 : v.work === 1 ? row === 5 : true }; });
      // 値8つ（64バイト）を1回で運ぶ
      const loads = new Set(items.map((x, i) => (x.on ? i >> 3 : -1)).filter((i) => i >= 0)), used = items.filter((x) => x.on).length;
      return {
        cells: { columns: 16, items: items.map((x, i) => [`列${x.col + 1}`, x.on ? "use" : loads.has(i >> 3) ? "waste" : "off"]) },
        bars: [{ label: "運ぶまとまり（値8つずつ）", value: loads.size, text: `${loads.size} 個`, kind: "メモリ待ち" }, { label: "運んだのに使わない値", value: loads.size * 8 - used, text: `${loads.size * 8 - used} 個`, kind: "その他" }],
        say: "塊の中の並びです。薄いマスは運びません。"
      };
    },
    verdict: (v, a, b) => (b.bars[0].value < a.bars[0].value ? "この読み方では、列ごとの並びのほうが運ぶ量が少なくなります。" : b.bars[0].value > a.bars[0].value ? "この読み方では、列ごとの並びのほうが不利です。" : "この読み方では、運ぶ量は同じです。")
  });
})();
