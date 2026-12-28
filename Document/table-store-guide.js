// 「図で分かる 表の保存先」の図の動き。測定値は Benchmark/Experiments/PartitionedTable/README.md から写す。
(() => {
  "use strict";
  const { part, num, el, choices, stepper, statusMap, walk } = window.GuideKit;
  const fig = (id) => document.getElementById(id);
  const svgEl = (tag, props = {}, ...children) => {
    const node = document.createElementNS("http://www.w3.org/2000/svg", tag);
    for (const [k, v] of Object.entries(props)) node.setAttribute(k, v);
    node.append(...children);
    return node;
  };
  const amount = (bytes) => {
    const units = ["バイト", "KB", "MB", "GB", "TB"];
    let at = 0;
    while (bytes >= 1000 && at < units.length - 1) { bytes /= 1000; at++; }
    return `${bytes >= 100 || at === 0 ? Math.round(bytes) : bytes.toFixed(1)} ${units[at]}`;
  };
  /** 棒の並び。items は [名前, 値, 表示, 最小, 最大, 目立たせるか]。 */
  const meters = (host, items, top) => host.replaceChildren(...items.map(([name, value, text, low, high, main]) => {
    const track = el("div", { class: "bar-track" }, el("div", { class: main ? "bar" : "bar is-before", style: `width:${Math.max(0.6, value / top * 100)}%` }));
    if (low !== undefined && high !== undefined) track.append(el("div", { class: "range", style: `left:${low / top * 100}%;width:${(high - low) / top * 100}%` }));
    return el("div", { class: "meter" }, el("p", {}, el("b", {}, name), el("span", {}, text)), track);
  }));

  // 2-1. 1人と4人の速さ
  {
    const f = fig("fig-why");
    // [試作, Optimistic, Exclusive]。30万行、1行あたりのナノ秒。
    const jobs = [
      ["1列だけの合計", [[1.580, 417.156, 1487.406], [1.584, 133.136, 1449.881]]],
      ["全行の集計", [[209.672, 433.404, 1490.573], [70.942, 144.632, 1446.577]]],
      ["1件ずつ読む", [[930.540, 2113.048, 2418.506], [1013.839, 1895.528, 2480.693]]]
    ];
    const names = ["試作", "いまの製品（Optimistic）", "いまの製品（Exclusive）"];
    let job = 0, workers = 0;
    const show = () => {
      const values = jobs[job][1][workers], top = Math.max(...jobs[job][1].flat());
      meters(part(f, "bars"), values.map((v, i) => [names[i], v, `${v < 10 ? v.toFixed(1) : num(Math.round(v))} ナノ秒 / 行`, undefined, undefined, i === 0]), top);
      const ratio = values[1] / values[0];
      const text = `${workers ? "4人" : "1人"}で動かすと、試作は Optimistic の約${ratio >= 10 ? Math.round(ratio) : ratio.toFixed(1)}倍の速さです。`;
      const extra = [
        "8バイトの列だけを続けて足すので、人数を増やさなくても大きな差が出ます。10万行を5回測った中央値では約29倍だったので、桁の目安として見てください。試作は1人でもう十分に速く、4人にしても縮みません。",
        "4人にすると、試作も Optimistic も約3倍速くなります。人数による伸びはほぼ同じで、差は1人のときからあります。",
        "取引を始める所からの時間です。人数を増やしても、1件の時間はほとんど縮みません。"
      ][job];
      part(f, "detail").textContent = text + extra;
    };
    choices(part(f, "jobs"), jobs.map((j) => j[0]), (i) => { job = i; show(); });
    choices(part(f, "workers"), ["1人", "4人"], (i) => { workers = i; show(); });
  }

  // 2-2. 行のまま並べるか、列ごとに並べるか
  {
    const f = fig("fig-columns");
    const columns = [["番号", 8], ["残高", 8], ["担当", 8], ["順番", 8], ["価格", 16], ["日時", 8], ["種類", 4], ["メモ", 20]];
    const jobs = [
      ["残高の合計", [1], "この計算は、試作で動いています。"],
      ["種類ごとの残高", [1, 6], "この計算は、試作ではまだつないでいません。"],
      ["1行をまるごと", null, "行をまるごと使うなら、並べ方による差はありません。"]
    ];
    let layout = 0, job = 0;
    const show = () => {
      const [, wanted, state] = jobs[job];
      const uses = (c) => wanted === null || wanted.includes(c);
      const head = el("tr", {}, el("th", {}, ""), ...columns.map(([n, w]) => el("th", {}, `${n}（${w}）`)));
      const body = Array.from({ length: 6 }, (_, r) => el("tr", {}, el("th", {}, `${r + 1}行目`), ...columns.map(([n], c) => {
        const used = uses(c), moved = layout === 0 || used;
        const text = [r + 1, (r * 37 + 120) % 500, r % 3 + 1, r + 1, "9.80", "12/25", r % 3, "メモ"][c];
        return el("td", { class: used ? "is-read" : moved ? "is-waste" : "" }, String(text));
      })));
      part(f, "grid").replaceChildren(el("thead", {}, head), el("tbody", {}, ...body));
      const all = columns.reduce((s, [, w]) => s + w, 0), need = columns.reduce((s, [, w], c) => s + (uses(c) ? w : 0), 0);
      const moved = (layout === 0 ? all : need) * 1e6, waste = moved - need * 1e6;
      part(f, "bytes").textContent = amount(moved);
      part(f, "waste").textContent = waste === 0 ? "なし" : `${amount(waste)}（${Math.round(waste / moved * 100)}%）`;
      part(f, "detail").textContent = `${layout === 0 ? "1行を続けて置くので、隣の値も一緒に運ばれます。" : "同じ列を続けて置くので、要る列だけを運べます。"}${layout === 1 || wanted === null ? state : ""}`;
    };
    choices(part(f, "layouts"), ["行のまま並べる", "列ごとに並べる"], (i) => { layout = i; show(); });
    choices(part(f, "jobs"), jobs.map((j) => j[0]), (i) => { job = i; show(); });
  }

  // 3. 番号から行まで。計算は KeyBytes.Mix と Partition.Insert に合わせる。
  {
    const f = fig("fig-find"), mask64 = (1n << 64n) - 1n, rows = 20000;
    const mix = (key) => {
      let v = BigInt(key);
      v = ((v ^ (v >> 33n)) * 0xFF51AFD7ED558CCDn) & mask64;
      v = ((v ^ (v >> 33n)) * 0xC4CEB9FE1A85EC53n) & mask64;
      return v ^ (v >> 33n);
    };
    const hashes = Array.from({ length: rows }, (_, k) => mix(k));
    const low = hashes.map((h) => Number(h & 0xFFFFFFFFn));
    let count = 64, model = null, at = 0;
    const tagOf = (h) => Number((h >> 40n) & 0x7FFFFn);
    const partitionOf = (h) => Number(h >> BigInt(64 - Math.log2(count)));
    function build(p) {
      const keys = [];
      for (let k = 0; k < rows; k++) if (partitionOf(hashes[k]) === p) keys.push(k);
      let slots = new Int32Array(64).fill(-1);
      const put = (list, r) => { let i = low[keys[r]] & (list.length - 1); while (list[i] >= 0) i = (i + 1) & (list.length - 1); list[i] = r; };
      for (let r = 0; r < keys.length; r++) {
        if ((r + 1) * 4 > slots.length * 3) {
          let size = 64;
          while (size < Math.max(r + 1, 16) * 2) size *= 2;
          const next = new Int32Array(size).fill(-1);
          for (const old of slots) if (old >= 0) put(next, old);
          slots = next;
        }
        put(slots, r);
      }
      return { p, keys, slots };
    }
    function render() {
      const input = Number(part(f, "key").value), key = Number.isInteger(input) && input >= 0 ? Math.min(29999, input) : 0;
      const hash = mix(key), p = partitionOf(hash);
      if (!model || model.p !== p || model.count !== count) model = { ...build(p), count };
      const { keys, slots } = model, start = Number(hash & 0xFFFFFFFFn) & (slots.length - 1);
      let i = start, tried = 0, found = -1;
      while (slots[i] >= 0) { tried++; if (keys[slots[i]] === key) { found = slots[i]; break; } i = (i + 1) & (slots.length - 1); }
      const steps = [
        ["かき混ぜる", `番号 ${num(key)} を決まった式でかき混ぜ、64ビットの数 ${hash.toString(16).padStart(16, "0")} を作ります。続いた番号でも、ばらばらの数になります。`],
        ["区画を選ぶ", `数の上のほうを見て、${count}個のうち ${p} 番の区画に決めます。この区画には ${num(keys.length)} 行あります。`],
        ["索引を引く", `数の下のほうを見て、${num(slots.length)}枠の索引の ${num(start)} 番から探します。${found >= 0 ? `${tried}枠目で見つかりました。` : `${tried}枠を見て空きに当たったので、「ない」と分かります。`}`],
        ["場所を読む", found >= 0 ? `枠には、キーの印と場所が入っています。印は ${num(tagOf(hash))} です。印が違えばキーを見に行かずに済みます。` : "行がないので、ここで終わりです。"],
        ["行を確かめる", found >= 0 ? `まとまり ${Math.floor(found / 4096)} の ${num(found % 4096)} 番目の行です。キーが同じことと、見たい時点で有効なことを確かめて返します。` : "この表には 19,999 番までしか入れていません。"]
      ];
      part(f, "title").textContent = `${at + 1}. ${steps[at][0]}`;
      part(f, "explain").textContent = steps[at][1];
      part(f, "parts").replaceChildren(...Array.from({ length: count }, (_, n) => el("i", { class: at >= 1 && n === p ? "is-on" : "" }, String(n))));
      part(f, "slots").replaceChildren(...Array.from({ length: 16 }, (_, n) => {
        const slot = (start + n) & (slots.length - 1), full = slots[slot] >= 0;
        if (at < 2) return el("i", {}, "");
        return el("i", { class: n < tried ? (found >= 0 && n === tried - 1 ? "is-on" : "is-seen") : full ? "is-full" : "", title: full ? `番号 ${keys[slots[slot]]}` : "空き" }, full ? "●" : "");
      }));
      const place = at < 3 ? [["まだ分かりません", false]] : found < 0 ? [["ありません", false]] : [[`区画 ${p}`, true], [`まとまり ${Math.floor(found / 4096)}`, true], [`行 ${num(found % 4096)}`, true]];
      part(f, "place").replaceChildren(...place.map(([t, on]) => el("span", { class: on ? "chip is-on" : "chip" }, t)));
    }
    choices(part(f, "sizes"), ["区画 4", "区画 16", "区画 64"], (i) => { count = [4, 16, 64][i]; if (model) render(); }, 2);
    stepper(f, 5, (i) => { at = i; render(); });
    part(f, "key").addEventListener("input", render);
  }

  // 4. 行の版。手順は Partition.Append と TryRead に合わせる。
  {
    const f = fig("fig-rows"), names = ["りんご", "みかん", "ぶどう"];
    let rows, index, version, key = 0, looked, message;
    const input = part(f, "version");
    function reset() {
      rows = names.map((n, i) => ({ key: i, value: (i + 1) * 10, begin: 1, end: Infinity, previous: -1 }));
      index = [0, 1, 2]; version = 1; looked = 1; message = "";
    }
    function find(k, v) {
      const path = [];
      let at = index[k];
      while (rows[at].begin > v) { path.push(at); at = rows[at].previous; if (at < 0) return { path, at: -1 }; }
      if (rows[at].end <= v) { path.push(at); return { path, at: -1 }; }
      return { path, at };
    }
    function render() {
      input.max = String(version); input.value = String(looked); input.disabled = version === 1;
      part(f, "value").textContent = looked === version ? `版 ${looked}（最新）` : `版 ${looked}`;
      const { path, at } = find(key, looked);
      const head = el("tr", {}, ...["行", "キー", "数", "いつから", "いつまで", "前の版"].map((t) => el("th", {}, t)));
      part(f, "grid").replaceChildren(el("thead", {}, head), el("tbody", {}, ...rows.map((r, i) => {
        const visible = r.begin <= looked && r.end > looked;
        return el("tr", { class: i === at ? "is-hit" : path.includes(i) ? "is-walk" : visible ? "" : "is-off" },
          ...[String(i), names[r.key], String(r.value), `版 ${r.begin}`, r.end === Infinity ? "いまも有効" : `版 ${r.end} の手前`, r.previous < 0 ? "なし" : `行 ${r.previous}`].map((t) => el("td", {}, t)));
      })));
      part(f, "index").replaceChildren(...names.map((n, i) => el("span", { class: i === key ? "chip is-on" : "chip" }, `索引: ${n} → 行 ${index[i]}`)));
      const alive = rows[index[key]].end === Infinity;
      part(f, "del").disabled = !alive || rows.length >= 14;
      part(f, "set").disabled = rows.length >= 14;
      const route = path.length ? `${path.map((p) => `行 ${p}`).join("、")} を通り、` : "";
      part(f, "detail").textContent = `${message}版 ${looked} で「${names[key]}」を読むと、${route}${at < 0 ? "「ない」と分かります。" : `行 ${at} の ${rows[at].value} が返ります。`}`;
    }
    const act = (change) => { version++; change(); looked = version; render(); };
    choices(part(f, "keys"), names, (i) => { key = i; message = ""; if (rows) render(); });
    part(f, "set").addEventListener("click", () => act(() => {
      const old = index[key], alive = rows[old].end === Infinity;
      rows.push({ key, value: rows[old].value + 1, begin: version, end: Infinity, previous: old });
      if (alive) rows[old].end = version;
      index[key] = rows.length - 1;
      message = alive ? "新しい行を足し、前の行を終わりにしました。" : "削除した後に、もう一度入れました。";
    }));
    part(f, "del").addEventListener("click", () => act(() => { rows[index[key]].end = version; message = "行は消さず、終わりの版だけを書きました。"; }));
    part(f, "reset").addEventListener("click", () => { reset(); render(); });
    input.addEventListener("input", () => { looked = Number(input.value); message = ""; render(); });
    reset(); render();
  }

  // 5-1. 番号は進むだけ
  {
    const f = fig("fig-tape");
    let log, head, chunks, turn;
    function reset() { log = []; head = 0; chunks = []; turn = 0; write(); write(); message = "数字は、これまでに使った番号です。"; }
    let message = "";
    function write() {
      for (let i = 0; i < 3; i++) log.push({ copy: false, live: (turn + i) % 3 === 0 });
      chunks.push({ copy: false, gone: false });
      turn++;
      message = "末尾に足しました。番号が進みます。";
    }
    function clean() {
      const until = log.length - 2, alive = log.slice(head, until).filter((x) => x.live).length;
      for (let i = 0; i < alive; i++) log.push({ copy: true, live: true });
      head = Math.max(head, until);
      const old = chunks.filter((c) => !c.gone).slice(0, -1);
      if (old.length) { old.forEach((c) => { c.gone = true; }); chunks.push({ copy: true, gone: false }); }
      message = "生きている行を後ろへ写し、前を捨てました。場所は空きますが、番号は続きから進みます。";
    }
    function render() {
      const tail = (list, size, gone) => list.map((x, i) => [x, i]).slice(-size).map(([x, i]) => el("i", { class: gone(x, i) ? "is-gone" : x.copy ? "is-copy" : "" }, String(i)));
      part(f, "log").replaceChildren(...tail(log, 18, (_, i) => i < head));
      part(f, "chunks").replaceChildren(...tail(chunks, 12, (c) => c.gone));
      part(f, "detail").textContent = `${message}次の番号は、Tsavorite が ${log.length}、試作のまとまりが ${chunks.length} です。`;
    }
    part(f, "write").addEventListener("click", () => { write(); render(); });
    part(f, "clean").addEventListener("click", () => { clean(); render(); });
    part(f, "reset").addEventListener("click", () => { reset(); render(); });
    reset(); render();
  }

  // 5-2. 64 ビットの分け方
  {
    const f = fig("fig-bits");
    const kinds = [
      ["Tsavorite の索引", [
        [1, "仮", "k-pad", "新しい枠を作っている途中かどうかの印です。"],
        [15, "キーの印", "k-mark", "違うキーの行を見に行く無駄を減らします。1つの枠で偶然当たるのは、約3万2千分の1です。"],
        [1, "別", "k-pad", "読み取り用の写しを指すかどうかの印です。48ビットの番地のいちばん上を使います。"],
        [47, "番地", "k-value", "記録の先頭からのバイト数です。128テビバイトまで数えられます。"]]],
      ["Tsavorite の行の見出し", [
        [11, "空き", "k-name", "まだ用途が決まっていないビットです。番地に回す余地はありますが、索引の枠も広げないと効きません。"],
        [5, "状態", "k-mark", "削除済み、有効、変更ありなど、行の状態を表す5つの印です。"],
        [1, "別", "k-pad", "読み取り用の写しを指すかどうかの印です。"],
        [47, "前の番地", "k-value", "同じ枠につながる、1つ前の行の番地です。"]]],
      ["試作の索引", [
        [19, "キーの印", "k-mark", "1つの枠で偶然当たるのは、約52万分の1です。"],
        [32, "まとまりの番号", "k-value", "区画の中の通し番号です。43億個近くまで表せます。いまは番号から引く配列の上限が先に来て、区画ごとに約10億個で止まります。"],
        [13, "行の番号", "k-name", "まとまりの中の何行目かです。4,096行のほか、空きと削除済みも区別します。"]]],
      ["試作の「前の版」", [
        [51, "まとまりの番号", "k-value", "索引の枠と違って、キーの印を持ちません。ここにはまだ大きな余裕があります。"],
        [13, "行の番号", "k-name", "まとまりの中の何行目かです。"]]]
    ];
    const show = (kind, at) => {
      const items = kinds[kind][1];
      part(f, "bar").replaceChildren(...items.map(([bits, name, look], i) => el("button", { type: "button", class: look, style: `flex:${bits} 1 ${bits > 1 ? "3.2rem" : "1.6rem"}`, "aria-pressed": "false", "aria-label": `${name} ${bits}ビット`, onclick: () => show(kind, i) }, el("b", {}, String(bits)), el("span", {}, name))));
      part(f, "bar").children[at].style.outline = "3px solid var(--strong)";
      part(f, "detail").textContent = `${items[at][1]}（${items[at][0]}ビット）: ${items[at][3]}`;
    };
    choices(part(f, "kinds"), kinds.map((k) => k[0]), (i) => show(i, i === 1 || i === 0 ? 3 : i === 2 ? 1 : 0), 0);
  }

  // 5-3. 使い切るまで
  {
    const f = fig("fig-limit"), year = 365.25 * 86400;
    const span = (s) => {
      if (s < 86400) return `${(s / 3600).toFixed(1)}時間`;
      if (s < year) return `${s / 86400 < 10 ? (s / 86400).toFixed(1) : Math.round(s / 86400)}日`;
      const y = s / year;
      return y < 10 ? `${y.toFixed(1)}年` : y < 1e4 ? `${num(Math.round(y))}年` : `${num(Math.round(y / 1e4))}万年`;
    };
    const render = () => {
      const speed = Math.pow(10, Number(part(f, "speed").value) / 10) * 1e6, size = Number(part(f, "size").value), save = Number(part(f, "save").value);
      part(f, "speedText").textContent = `毎秒 ${amount(speed)}`; part(f, "sizeText").textContent = `${num(size)} バイト`; part(f, "saveText").textContent = `${num(save)} 秒ごと`;
      // まとまりは、4,096行、文字列1MiB、保存のどれか早いもので閉じる。
      const perChunk = Math.min(4096, Math.floor((1 << 20) / (size - 60))), perSave = speed / size / 64 * save;
      const chunks = Math.max(1, Math.ceil(perSave / perChunk)) / save;
      const items = [
        ["Tsavorite（いまの47ビット）", 2 ** 47 / speed, false],
        ["Tsavorite（8バイトを1と数える）", 2 ** 50 / speed, false],
        ["試作（いま。区画ごとに約10億個）", 2 ** 30 / chunks, true],
        ["試作（まとまりの番号を32ビットいっぱいに使う）", 2 ** 32 / chunks, true]
      ];
      const scale = (s) => Math.max(0.2, Math.log10(s / 3600)), top = Math.max(12, ...items.map((i) => scale(i[1])));
      meters(part(f, "bars"), items.map(([n, s, main]) => [n, scale(s), span(s), undefined, undefined, main]), top);
      const table = chunks * year * 64 * 8;
      part(f, "detail").textContent = `この速さで1年続けると、試作が番号のために取り続けるメモリは約${amount(table)}です。捨てた番号の分も残るためです。`;
    };
    for (const role of ["speed", "size", "save"]) part(f, role).addEventListener("input", render);
    render();
  }

  // 6. 更新が重なるとき
  {
    const f = fig("fig-busy"), end = 200, prep = 5, disk = 10;
    let mode = 0;
    function run(workers, hot, install) {
      let seed = 12345;
      const random = () => { seed = (Math.imul(seed, 1103515245) + 12345) >>> 0; return (seed >>> 8) / 16777216; };
      const people = Array.from({ length: workers }, (_, i) => ({ state: "idle", from: i % prep, bars: [] }));
      let published = 0, assigned = 0, batch = null, queue = [], hotVersion = 0, done = 0, lost = 0, waiting = 0, busy = 0;
      const finished = new Set();
      const mark = (p, kind, from, to) => { if (to > from) p.bars.push([kind, from, to]); };
      for (let t = 0; t <= end; t++) {
        // 反映の終わりと公開
        for (const p of people) if (p.state === "put" && t === p.until) { mark(p, "put", p.from, t); finished.add(p.version); p.state = "publish"; p.from = t; }
        while (finished.has(published + 1)) published++;
        for (const p of people) if (p.state === "publish" && published >= p.version) { mark(p, "wait", p.from, t); done++; p.state = "idle"; p.from = t; }
        // ディスクへの書き込みは、待っている分をまとめて1回
        if (batch && t === batch.until) { for (const p of batch.people) { mark(p, "disk", p.from, t); p.state = "durable"; p.from = t; } batch = null; }
        for (const p of people) {
          if (p.state === "durable" && (mode === 1 || published === p.version - 1)) { mark(p, "wait", p.from, t); p.state = "put"; p.from = t; p.until = t + install; }
          if (p.state === "idle" && t >= p.from) { p.state = "prep"; p.from = t; p.until = t + prep; p.read = published; p.hot = random() * 100 < hot; }
          else if (p.state === "prep" && t === p.until) {
            if (p.hot && hotVersion > p.read) { mark(p, "lost", p.from, t); lost++; p.state = "prep"; p.from = t; p.until = t + prep; p.read = published; }
            else { mark(p, "prep", p.from, t); p.version = ++assigned; if (p.hot) hotVersion = assigned; p.state = "queued"; p.from = t; queue.push(p); }
          }
        }
        if (!batch && queue.length) { batch = { people: queue, until: t + disk }; queue = []; for (const p of batch.people) { mark(p, "wait", p.from, t); p.from = t; } }
      }
      const kinds = { prep: "prep", lost: "lost", put: "put", queued: "wait", durable: "wait", publish: "wait" };
      for (const p of people) { const kind = batch?.people.includes(p) ? "disk" : kinds[p.state]; if (kind) mark(p, kind, p.from, end); for (const [k, a, b] of p.bars) { if (k === "wait") waiting += b - a; busy += b - a; } }
      return { people, done, lost, wait: waiting / Math.max(1, busy) };
    }
    const values = () => ["workers", "hot", "install"].map((r) => Number(part(f, r).value));
    function render() {
      const [workers, hot, install] = values(), result = run(workers, hot, install);
      part(f, "workersText").textContent = `${workers}人`; part(f, "hotText").textContent = `${hot}%`; part(f, "installText").textContent = String(install);
      const left = 48, width = 720, rowHeight = 24, scale = (width - left - 8) / end, chart = part(f, "chart");
      chart.setAttribute("viewBox", `0 0 ${width} ${workers * rowHeight + 8}`);
      chart.replaceChildren(...result.people.flatMap((p, i) => [
        svgEl("text", { x: 0, y: i * rowHeight + 19, class: "t-muted" }, `${i + 1}人目`),
        ...p.bars.map(([kind, a, b]) => svgEl("rect", { x: left + a * scale, y: i * rowHeight + 5, width: (b - a) * scale, height: rowHeight - 7, rx: 2, class: `g-${kind}` }))
      ]));
      part(f, "done").textContent = `${result.done}件`; part(f, "lost").textContent = `${result.lost}回`; part(f, "wait").textContent = `${Math.round(result.wait * 100)}%`;
      const keep = mode; mode = 1 - keep;
      const other = run(workers, hot, install); mode = keep;
      part(f, "detail").textContent = `同じ条件で、いまの方式は${keep === 0 ? result.done : other.done}件、並べて反映する方式は${keep === 1 ? result.done : other.done}件終わります。${hot >= 60 ? "同じ行に当たることが多いと、反映を並べてもやり直しは残ります。" : install <= 3 ? "反映が軽いうちは、差は小さいです。" : "反映が重いほど、順番待ちが増えます。"}`;
    }
    for (const role of ["workers", "hot", "install"]) part(f, role).addEventListener("input", render);
    choices(part(f, "modes"), ["いまの方式（1取引ずつ反映）", "案（区画ごとに並べて反映）"], (i) => { mode = i; render(); });
  }

  // 7-1. 詰め直し
  {
    const f = fig("fig-compact"), size = 16;
    let chunks, nextId, message;
    function reset() { nextId = 3; chunks = [0, 1, 2].map((id) => ({ id, fresh: false, rows: Array.from({ length: size }, (_, i) => ({ key: id * size + i, dead: (id * 5 + i * 3) % 7 < 2 })) })); message = "半分以上が無効なまとまりが、詰め直しの対象です。"; }
    const dead = (c) => c.rows.filter((r) => r.dead).length;
    function render() {
      part(f, "chunks").replaceChildren(...chunks.map((c) => el("div", { class: c.fresh ? "chunk is-new" : "chunk" }, el("b", {}, `まとまり ${c.id} `), el("small", {}, `無効 ${dead(c)} / ${c.rows.length}`),
        el("div", {}, ...c.rows.map((r) => el("button", { type: "button", class: r.dead ? "is-dead" : "", "aria-pressed": "false", "aria-label": `行 ${r.key} ${r.dead ? "無効" : "有効"}`, onclick: () => { r.dead = !r.dead; message = r.dead ? `行 ${r.key} を無効にしました。` : `行 ${r.key} を有効に戻しました。`; render(); } }, String(r.key)))))));
      const total = chunks.reduce((s, c) => s + c.rows.length, 0), gone = chunks.reduce((s, c) => s + dead(c), 0);
      part(f, "detail").textContent = `${message} いまは${total}行分の場所に、有効な行が${total - gone}行あります。`;
    }
    part(f, "random").addEventListener("click", () => {
      const alive = chunks.flatMap((c) => c.rows).filter((r) => !r.dead);
      for (let i = 0; i < 6 && alive.length; i++) alive.splice(Math.floor(Math.random() * alive.length), 1)[0].dead = true;
      message = "6行を無効にしました。"; render();
    });
    part(f, "run").addEventListener("click", () => {
      chunks.forEach((c) => { c.fresh = false; });
      const targets = chunks.filter((c) => dead(c) * 2 >= c.rows.length);
      if (!targets.length) message = "半分以上が無効なまとまりがないので、何もしません。";
      else if (part(f, "reader").checked) message = "古い時点を読んでいる人が無効な行を必要とするので、次の回に回します。";
      else {
        const rows = targets.flatMap((c) => c.rows.filter((r) => !r.dead));
        chunks = chunks.filter((c) => !targets.includes(c));
        for (let i = 0; i < rows.length; i += size) chunks.push({ id: nextId++, fresh: true, rows: rows.slice(i, i + size) });
        message = `まとまり ${targets.map((c) => c.id).join("、")} の有効な行を写し、索引を新しい場所へ向けました。`;
      }
      render();
    });
    part(f, "reset").addEventListener("click", () => { part(f, "reader").checked = false; reset(); render(); });
    reset(); render();
  }

  // 7-2. 保存の途中で止まったら。順番は PartitionedStore.Save と PartitionedDatabase.SaveAsync に合わせる。
  {
    const f = fig("fig-save");
    // [題, 説明, 一覧, ファイル, 変更記録]
    const steps = [
      ["保存する前", "前回の保存は版100まで、確定した取引は版180まで進んでいます。", 1, "A", "版101から"],
      ["境目を切る", "追記中のまとまりを閉じ、「版180まで」と決めます。取引を止めるのはこの一瞬だけで、測定では最長0.017ミリ秒でした。", 1, "A", "版101から"],
      ["新しいファイルへ書く", "列ごとの並びに直し、検査値を付けて書きます。この間も、読み書きは続きます。", 1, "A、書きかけのB", "版101から"],
      ["ディスクへ書き切る", "ファイルBがディスクに載るまで待ちます。まだ一覧には載せません。", 1, "A、B", "版101から"],
      ["新しい一覧を別名で書く", "AとBを載せた一覧を、別の名前で書いてディスクへ載せます。", 1, "A、B", "版101から"],
      ["一覧を差し替える", "名前を付け替えます。この瞬間に保存が確定します。", 2, "A、B", "版101から"],
      ["要らないファイルを消す", "一覧に載っていないデータファイルがあれば消します。", 2, "A、B", "版101から"],
      ["変更記録を短くする", "版180までの記録は要らなくなりました。実際のファイルは、次に開いてからの保存で消えます。", 2, "A、B", "版181から"]
    ];
    let at = 0;
    const verdict = (good, title, text) => { const box = part(f, "verdict"); box.className = good ? "verdict is-good" : "verdict"; box.replaceChildren(el("b", {}, title), text); };
    stepper(f, steps.length, (i) => {
      at = i;
      const [title, text, list, files, log] = steps[i];
      part(f, "title").textContent = `${i + 1}. ${title}`; part(f, "explain").textContent = text;
      part(f, "list").textContent = list === 1 ? "前回（版100まで）" : "今回（版180まで）";
      part(f, "listBox").className = list === 2 ? "result is-good" : "result";
      part(f, "files").textContent = files; part(f, "log").textContent = log;
      verdict(false, "動いています", "好きな所で「ここで強制終了する」を押してください。");
    });
    part(f, "crash").addEventListener("click", () => {
      if (steps[at][2] === 1) verdict(true, "開き直すと、版180まで全部そろいます", `一覧は前回のままなので、ファイルAの行を読み、変更記録から版101〜180を反映し直します。${at >= 2 ? "一覧に載っていないファイルBは消します。" : ""}`);
      else verdict(true, "開き直すと、版180まで全部そろいます", `一覧が新しくなっているので、AとBを読みます。${at < 7 ? "変更記録に版101〜180が残っていても、保存済みなので飛ばします。" : "反映し直す記録はありません。"}`);
    });
  }

  // 8. 件数
  {
    const f = fig("fig-count");
    const changes = [[["足す", 1], ["足す", 4], ["足す", 6]], [["消す", 0], ["足す", 3]], [["消す", 4], ["消す", 6], ["消す", 2]], [["足す", 5], ["足す", 7], ["足す", 0], ["足す", 2]]];
    let parts, history, tx, at, held, message, touched;
    function reset() { parts = [3, 2, 4, 3, 3, 2, 3, 4]; history = [[10, 24]]; tx = 0; at = 0; held = null; touched = -1; message = "「次の1歩」で、1つ目の取引を1区画ずつ反映します。"; }
    function render() {
      const raw = parts.reduce((a, b) => a + b, 0), [version, latest] = history.at(-1);
      part(f, "parts").replaceChildren(...parts.map((n, i) => el("i", { class: i === touched ? "is-on" : "is-full", title: `区画 ${i}` }, `${n}`)));
      part(f, "raw").textContent = `${raw}件`; part(f, "rawBox").className = raw === latest ? "result" : "result is-bad";
      part(f, "latest").textContent = `${latest}件（版${version}）`;
      part(f, "held").textContent = held ? `${held[1]}件（版${held[0]}）` : "読んでいる人はいません";
      part(f, "history").replaceChildren(...history.map(([v, n]) => el("span", { class: held && v === held[0] ? "chip is-on" : "chip" }, `版${v}: ${n}件`)));
      part(f, "detail").textContent = message + (raw === latest ? "" : ` いま足すと${raw}件になりますが、これはどの時点の件数でもありません。`);
    }
    part(f, "step").addEventListener("click", () => {
      const list = changes[tx % changes.length];
      if (at < list.length) {
        const [kind, p] = list[at++];
        parts[p] += kind === "足す" ? 1 : -1; touched = p;
        message = `取引 ${tx + 1}: 区画 ${p} の行を1つ${kind}変更を反映しました（${at} / ${list.length}）。`;
      } else {
        const delta = list.reduce((s, [k]) => s + (k === "足す" ? 1 : -1), 0), [version, total] = history.at(-1);
        history.push([version + 1, total + delta]);
        // 読んでいる人より古い版の件数は、もう要らない。
        const keep = held ? held[0] : version;
        history = history.filter(([v]) => v >= keep).slice(-8);
        if (held && !history.some(([v]) => v === held[0])) history.unshift(held);
        message = `取引 ${tx + 1} を版${version + 1}として公開しました。増減は${delta > 0 ? "+" : ""}${delta}件です。`; at = 0; tx++; touched = -1;
      }
      render();
    });
    part(f, "hold").addEventListener("click", () => { held = history.at(-1); message = `版${held[0]}を読み続けます。この後に行が増減しても、この人には${held[1]}件と答えます。`; render(); });
    part(f, "reset").addEventListener("click", () => { reset(); render(); });
    reset(); render();
  }

  // 9. 先に知っていること
  const states = { done: "試作で使用中", untested: "まだつないでいない", idea: "案", no: "効果なし" };
  const know = (host, items) => host.replaceChildren(...items.map(([state, title, text]) => el("li", {}, el("div", {}, title, el("br"), el("span", { class: `tag s-${state}` }, states[state])), el("div", {}, text))));
  {
    const f = fig("fig-know");
    const kinds = [
      ["行の型", "列の数、幅、順番が、組み立てるときに決まっています。", [
        ["done", "列ごとに分けて並べられる", "残高が8バイトだと分かっているので、残高だけを切り出して続けて置けます。"],
        ["done", "行ごとに長さを書かなくてよい", "固定長の部分は、何行目かに幅を掛ければ場所が分かります。長さを覚えるのは文字列だけです。"],
        ["done", "型ごとに専用のコードになる", "読み書きの手順を型の引数で渡すので、実行時に種類を調べて分ける手間がありません。"],
        ["untested", "並べ方を自動で作る", "試作では、列の並びを手で書いています。製品にするなら、行の型から作ります。"],
        ["idea", "列に合った縮め方を選ぶ", "同じ値が続く列や、差が小さい列を短く書けます。いまは縮めていません。"]],
        "行の型: 番号 8、残高 8、担当 8、順番 8、価格 16、日時 8、種類 4、メモ 可変\n\n残高の列の n 行目 = 列の先頭 + n × 8"],
      ["確定の順番", "確定した取引には、重ならない通し番号が付きます。", [
        ["done", "見えるかどうかを、大小の比較2回で決める", "始まりの版が自分の時点以下で、終わりの版が自分の時点より後なら見えます。取引の一覧を調べる必要がありません。"],
        ["done", "まとまりごと、まとめて判定する", "中のいちばん新しい始まりと、いちばん早い終わりを持っておきます。全員に見えるまとまりでは、1行ずつの判定を省けます。"],
        ["done", "版の配列を捨てられる", "いちばん古い読み手より前に確定した行は、もう時点を調べる必要がありません。共用の配列1つに置き換えます。"],
        ["done", "保存した所までの記録を飛ばせる", "「この版まで保存した」と1つ書けば、復旧のときにどこから反映すればよいか分かります。"],
        ["idea", "違う区画への反映を並べる", "先に番号が決まっているので、反映が前後しても、公開だけを順番に行えば正しい結果になる見込みです。"]],
        "見えるか = 始まりの版 ≦ 自分の時点 かつ 自分の時点 < 終わりの版\n\nまとまり全体が見えるか = いちばん新しい始まり ≦ 自分の時点 かつ 自分の時点 < いちばん早い終わり"],
      ["クエリの形", "FLinq は、組み立てるときに式の中身を見られます。", [
        ["untested", "使う列だけを読む", "式に出てくる列だけを保存先へ伝えます。試作で動いているのは、手で列を指定した1列の合計だけです。"],
        ["untested", "文字列を作らない", "集計に使わない文字列を作らずに済みます。全行の集計で、いちばん効くと見ています。"],
        ["done", "順番が要らない集計を分ける", "合計や件数は、区画を分け合って数え、最後に足せます。試作の並列の集計で使っています。"],
        ["idea", "条件に合わないまとまりを飛ばす", "まとまりごとに最小と最大を持っておけば、「残高が1万以上」に当たらない束を読まずに済みます。"],
        ["idea", "同じキーの結合を区画ごとに行う", "両方の表を同じキーで分けていれば、相手は同じ番号の区画にしかいません。"]],
        "accounts.Where(a => a.Kind == 2).Sum(a => a.Balance)\n\n使う列は「種類」と「残高」だけ。1行80バイトのうち、12バイトを読めば足りる"]
    ];
    choices(part(f, "kinds"), kinds.map((k) => k[0]), (i) => { part(f, "title").textContent = kinds[i][1]; know(part(f, "items"), kinds[i][2]); part(f, "code").textContent = kinds[i][3]; });
  }

  // 10. Persisted
  {
    const f = fig("fig-persisted");
    const kinds = [
      ["数だけの並び", [
        ["no", "列ごとに分ける", "もともと1列だけなので、分けても変わりません。"],
        ["idea", "まとめて読む", "1件ずつ取り出さず、束のまま計算へ渡せれば速くなる見込みです。"],
        ["idea", "検査値を付ける", "束ごとに付ければ、壊れたファイルに気づけます。"],
        ["no", "版を持つ", "1人が書き、保存した時点だけを残す決まりなので要りません。"]]],
      ["固定長の行の並び", [
        ["idea", "列ごとに分ける", "一部の列だけを読む集計に効きます。残高の合計では約2.8倍でした。行をまるごと使う処理では得をしません。"],
        ["idea", "追記中だけ行のまま持つ", "書くたびに全部の列を触らずに済みます。束がたまってから列に直します。"],
        ["idea", "検査値を付ける", "束ごとに付ければ、壊れたファイルに気づけます。"],
        ["no", "版を持つ", "1人が書く決まりなので要りません。"]]],
      ["文字列つきの行の並び", [
        ["idea", "列ごとに分ける", "いちばん効きます。残高の合計では約6.5倍でした。使わない文字列を作らずに済むためです。"],
        ["idea", "束ごとに分けて並列に読む", "束の境目が分かれば、何人かで分け合えます。"],
        ["idea", "検査値を付ける", "束ごとに付ければ、壊れたファイルに気づけます。"],
        ["no", "版を持つ", "1人が書く決まりなので要りません。"]]],
      ["ハッシュ辞書", [
        ["idea", "区画に分ける", "書く人が1人なら書き込みは速くなりません。索引を広げるときに、1区画ずつ作り直せる利点はあります。"],
        ["idea", "索引をメモリに置く", "いまの索引はファイルにあり、メモリが足りなくても動きます。メモリに置くと速くなる代わりに、その長所を失います。"],
        ["idea", "列ごとに分ける", "全件の集計には効きます。1件ずつ引く使い方では得をしません。"],
        ["no", "版を持つ", "1人が書く決まりなので要りません。"]]]
    ];
    choices(part(f, "kinds"), kinds.map((k) => k[0]), (i) => know(part(f, "items"), kinds[i][1]), 2);
    meters(part(fig("fig-pbench"), "bars"), [
      ["文字列つきの行を1件ずつ読む", 142.39, "142 ナノ秒 / 行", 129.41, 178.10, false],
      ["固定長の行を読む", 60.69, "61 ナノ秒 / 行", 49.75, 82.50, false],
      ["残高の列だけを読む", 21.77, "22 ナノ秒 / 行", 19.33, 25.45, true]
    ], 180);
  }

  // 11. できていること、まだのこと
  statusMap(fig("fig-map"), [
    ["done", "強制終了しても残る", "168回止めて、応答済みの50,689件がすべて残りました。"],
    ["done", "壊れたファイルを見つける", "126か所を壊し、すべて検出しました。"],
    ["done", "いまの製品と同じ結果になる", "同じ変更を製品の表にも流し、照合が一致しました。"],
    ["done", "更新中も古い時点を読める", "更新と集計と保存を同時に動かす試験に合格しました。"],
    ["untested", "電源が切れたとき", "強制終了だけを試しました。"],
    ["untested", "Windows での動き", "Linux の1台だけで確かめました。"],
    ["idea", "必要な列だけを読む集計", "FLinq とつなぎます。全行の集計は、目標の3倍に届いていません。"],
    ["idea", "版ごとの件数", "古い時点の件数を、数え直さずに返せるようにします。"],
    ["idea", "番号の使い回し", "長く動かしたときに、メモリが増え続けるのを止めます。"],
    ["idea", "区画ごとに並べて反映", "製品の調整役を変える必要があります。"],
    ["no", "長さの変わるキー", "いまは固定長のキーだけです。"],
    ["no", "順番に並んだ索引", "範囲で探すと、全部の行を見ます。"],
    ["no", "キーと索引をディスクへ逃がす", "いつもメモリに置くので、いまの製品よりメモリを使います。"]
  ], { done: "確認済み", untested: "未検証", idea: "検討中", no: "対応していない" });
})();
