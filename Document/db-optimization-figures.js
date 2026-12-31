// 「DB の最適化 図の一覧」の仕組み。手法ごとの図は db-optimization-figures/ のファイルが add で足す。書き方は同じフォルダーの README.md。
window.OptimizationFigures = (() => {
  "use strict";
  const { num, el } = window.GuideKit ?? { num: (n) => String(n), el: null };
  const figures = new Map();
  const kinds = { "計算": "cpu", "ディスク": "disk", "メモリ待ち": "memory", "錠待ち": "lock", "割り当て": "alloc", "通信": "net", "その他": "other" };
  const add = (name, spec) => {
    if (figures.has(name)) throw new Error(`同じ手法の図が2つあります: ${name}`);
    figures.set(name, spec);
  };
  const text = (n) => (Math.abs(n) >= 100 || Number.isInteger(n) ? num(Math.round(n)) : Math.abs(n) >= 10 ? n.toFixed(1) : n.toFixed(2));

  /** 仕事を順に置く。同じ列の前の仕事と、待つ相手の両方が終わってから始まる。最後の仕事から前へたどって、道筋を決める。 */
  function schedule(lanes) {
    const byId = new Map(), waiting = [];
    lanes.forEach((lane, row) => {
      let before = null;
      for (const task of lane.tasks) {
        const item = { kind: "計算", ...task, row, before };
        if (!(item.kind in kinds)) throw new Error(`仕事の種類が違います: ${item.kind}`);
        if (!(item.ms >= 0)) throw new Error(`仕事の時間が数ではありません: ${item.name}`);
        if (item.id) { if (byId.has(item.id)) throw new Error(`同じ印の仕事が2つあります: ${item.id}`); byId.set(item.id, item); }
        waiting.push(item);
        before = item;
      }
    });
    let left = waiting;
    while (left.length) {
      const later = [];
      for (const item of left) {
        const needs = [item.before, ...[item.after ?? []].flat().map((id) => { const at = byId.get(id); if (!at) throw new Error(`待つ相手がありません: ${id}`); return at; })].filter(Boolean);
        if (needs.some((n) => n.to === undefined)) { later.push(item); continue; }
        item.needs = needs.filter((n) => n.row !== item.row);
        item.prev = needs.reduce((a, b) => (a && a.to >= b.to ? a : b), null);
        item.from = item.prev?.to ?? 0;
        item.to = item.from + item.ms;
      }
      if (later.length === left.length) throw new Error("仕事が互いに待ち合っています");
      left = later;
    }
    const last = waiting.reduce((a, b) => (a && a.to >= b.to ? a : b), null), share = {};
    for (let at = last; at; at = at.prev) { at.path = true; share[at.kind] = (share[at.kind] ?? 0) + at.ms; }
    const total = last?.to ?? 0;
    return { items: waiting, total, share, bottleneck: Object.entries(share).sort((a, b) => b[1] - a[1])[0]?.[0] };
  }

  /** つまみの初めの値。 */
  const defaults = (spec) => Object.fromEntries((spec.knobs ?? []).map((k) => [k.id, k.value ?? k.min ?? 0]));
  const stepsOf = (spec, v) => (typeof spec.steps === "function" ? spec.steps(v) : spec.steps ?? 0);
  /** 前と後の絵の元になる値を作る。画面なしでも呼べるので、検査でも使う。 */
  function evaluate(spec, v) {
    const sides = (spec.sides ?? ["前", "後"]).map((title, i) => {
      const drawn = spec.draw(v, i === 1, i);
      if (Array.isArray(drawn.rows)) drawn.rows = readRows(drawn.rows);
      if (drawn.rows) placeRows(drawn.rows);
      return { title, ...drawn, time: drawn.lanes ? schedule(drawn.lanes) : null };
    });
    return { sides, top: Math.max(0, ...sides.map((s) => s.time?.total ?? 0)) };
  }

  const svg = (tag, props = {}, ...children) => {
    const node = document.createElementNS("http://www.w3.org/2000/svg", tag);
    for (const [k, v] of Object.entries(props)) node.setAttribute(k, v);
    node.append(...children);
    return node;
  };
  const chip = (c) => (Array.isArray(c) ? el("span", { class: `chip ${c[1] ?? ""}` }, String(c[0])) : el("span", { class: "chip" }, String(c)));

  function drawLanes(side, top, width, unit) {
    const { items, total, share } = side.time, x = (t) => (top ? t / top * (width - 4) + 2 : 2), high = side.lanes.length * 44 + 18;
    const board = svg("svg", { class: "draw lanes", viewBox: `0 0 ${width} ${high}`, role: "img", "aria-label": `${side.title}: ${text(total)} ${unit}` });
    side.lanes.forEach((lane, i) => board.append(svg("text", { x: 2, y: i * 44 + 12, class: "t-muted" }, lane.name)));
    for (const a of items.filter((a) => a.ms > 0).sort((a, b) => !!a.path - !!b.path)) {
      const w = Math.max(1, x(a.to) - x(a.from)), y = a.row * 44 + 17;
      board.append(svg("rect", { x: x(a.from), y, width: w, height: 22, rx: 2, class: a.path ? "is-path" : "", style: `fill:var(--k-${kinds[a.kind]})` }, svg("title", {}, `${a.name}（${a.kind}）: ${text(a.ms)} ${unit}`)));
      if (w > a.name.length * 12 + 8) board.append(svg("text", { x: x(a.from) + 5, y: y + 15, class: "in" }, a.name));
    }
    const now = svg("line", { class: "clock", y1: 14, y2: high - 14 });
    side.moveClock = (t) => { now.setAttribute("x1", x(Math.min(t, total))); now.setAttribute("x2", x(Math.min(t, total))); now.style.display = t >= top ? "none" : ""; };
    board.append(now, svg("text", { x: x(total), y: high - 3, "text-anchor": x(total) > width / 2 ? "end" : "start", class: "t-muted" }, `${text(total)} ${unit}`));
    const list = el("ul", { class: "kinds" }, ...Object.entries(share).filter(([, ms]) => ms > 0).sort((a, b) => b[1] - a[1]).map(([k, ms]) => el("li", {}, el("i", { style: `background:var(--k-${kinds[k]})` }), `${k} ${Math.round(ms / total * 100)}%`)));
    return [board, list];
  }

  /** 流れ図。時間の図の1列を1つの箱にし、待つ相手から矢印を作る。返す関数に時刻を渡すと、その時の様子になる。 */
  function drawFlow(side, top, width) {
    const { items } = side.time, lanes = side.lanes, count = lanes.length, wide = 150, tall = 58, perRow = Math.max(1, Math.min(count, Math.floor((width + 50) / (wide + 50))));
    const rows = Math.ceil(count / perRow), stepX = perRow > 1 ? Math.min(260, (width - wide - 4) / (perRow - 1)) : 0, high = rows * (tall + 44) + 10;
    const at = (i) => ({ x: 2 + (i % perRow) * stepX, y: 26 + Math.floor(i / perRow) * (tall + 44) });
    const board = svg("svg", { class: "draw flowmap", viewBox: `0 0 ${width} ${high}`, role: "img", "aria-label": `${side.title}の流れ図` });
    const links = new Map();
    for (const to of items) for (const from of to.needs) {
      const key = `${from.row}>${to.row}`;
      if (!links.has(key)) links.set(key, { from: from.row, to: to.row, moves: [] });
      links.get(key).moves.push({ from, to });
    }
    for (const link of links.values()) {
      const a = at(link.from), b = at(link.to), sameRow = a.y === b.y, back = link.to < link.from;
      const next = Math.abs(link.from - link.to) === 1;
      // 隣へ進む矢印は真っすぐ、戻る矢印と飛び越す矢印は箱の外を回る
      const [x1, y1, x2, y2, cx, cy] = sameRow
        ? !back && next ? [a.x + wide, a.y + tall / 2, b.x, b.y + tall / 2, (a.x + wide + b.x) / 2, a.y + tall / 2]
          : back ? [a.x + wide * 0.4, a.y + tall, b.x + wide * 0.6, b.y + tall, (a.x + b.x + wide) / 2, a.y + tall + 34]
            : [a.x + wide * 0.6, a.y, b.x + wide * 0.4, b.y, (a.x + b.x + wide) / 2, a.y - 34]
        : [a.x + wide * (back ? 0.3 : 0.7), a.y + (back ? 0 : tall), b.x + wide * (back ? 0.3 : 0.7), b.y + (back ? tall : 0), (a.x + b.x) / 2 + wide * (back ? 0.2 : 0.8), (a.y + b.y + tall) / 2];
      link.on = (t) => ({ x: (1 - t) ** 2 * x1 + 2 * t * (1 - t) * cx + t * t * x2, y: (1 - t) ** 2 * y1 + 2 * t * (1 - t) * cy + t * t * y2 });
      const tip = link.on(1), near = link.on(0.9), angle = Math.atan2(tip.y - near.y, tip.x - near.x) * 180 / Math.PI;
      link.line = svg("path", { d: `M${x1},${y1}Q${cx},${cy} ${x2},${y2}`, class: "link" });
      board.append(link.line, svg("path", { d: "M0,0L-9,-5L-9,5z", class: "tip", transform: `translate(${tip.x} ${tip.y}) rotate(${angle})` }));
    }
    const nodes = lanes.map((lane, i) => {
      const { x, y } = at(i), box = svg("rect", { x, y, width: wide, height: tall, rx: 8, class: "node" }), done = svg("rect", { x: x + 1, y: y + tall - 7, width: 0, height: 6, rx: 2 }), state = svg("text", { x: x + 9, y: y + 40, class: "doing" });
      const short = lane.name.length > 11 ? `${lane.name.slice(0, 10)}…` : lane.name;
      board.append(box, done, svg("text", { x: x + 9, y: y + 20, class: "who" }, short, svg("title", {}, lane.name)), state);
      return { box, done, state, own: items.filter((a) => a.row === i && a.ms > 0) };
    });
    const dots = svg("g");
    board.append(dots);
    return [board, (t) => {
      for (const { box, done, state, own } of nodes) {
        const now = own.find((a) => a.from <= t && t < a.to), over = !own.some((a) => a.to > t);
        box.setAttribute("class", `node ${now ? "is-busy" : over ? "is-over" : "is-idle"}`);
        box.style.stroke = now ? `var(--k-${kinds[now.kind]})` : "";
        done.setAttribute("width", now ? (wide - 2) * (t - now.from) / now.ms : 0);
        done.style.fill = now ? `var(--k-${kinds[now.kind]})` : "";
        state.textContent = now ? now.name.length > 11 ? `${now.name.slice(0, 10)}…` : now.name : over ? "終わり" : "待っている";
      }
      dots.replaceChildren();
      const travel = Math.max(top * 0.02, 1e-9);
      for (const link of links.values()) {
        const held = link.moves.filter(({ from, to }) => from.to <= t && (to.from > t || t - from.to < travel));
        link.line.classList.toggle("is-on", held.length > 0);
        held.slice(0, 4).forEach(({ from }, i) => { const p = link.on(Math.min(1, (t - from.to) / travel) * (0.82 - i * 0.16)); dots.append(svg("circle", { cx: p.x, cy: p.y, r: 6, class: "load" })); });
      }
    }];
  }

  /**
   * 行の流れ図の短い書き方を、段と矢印に直す。
   * 行の置き場は ["名前", 行の数, { from }]、仕事は ["名前", "すること", 回数, 出る行, { from, drop }]。
   * from を省くと、置き場なら先頭以外は直前の段から、仕事なら直前の段から来る。from の中の ["名前", 数] は、そこから来る行の数を変える。
   */
  function readRows(steps) {
    const nodes = [], links = [], outs = [];
    steps.forEach((step, i) => {
      const place = typeof step[1] === "number", [name] = step, { from, drop, source } = (place ? step[2] : step[4]) ?? {}, id = `s${i}`, out = place ? step[1] : step[3] ?? 0;
      let into = 0;
      for (const f of source || !i ? [] : from ?? [steps[i - 1][0]]) {
        const [who, count] = Array.isArray(f) ? f : [f], at = steps.slice(0, i).findLastIndex((x) => x[0] === who);
        if (at < 0) throw new Error(`前の段がありません: ${who}`);
        links.push({ from: `s${at}`, to: id, rows: count ?? outs[at] });
        into += count ?? outs[at];
      }
      outs.push(out);
      nodes.push(place ? { id, name, does: `${num(out)}行` } : { id, name, does: step[1], work: step[2] ?? undefined, drop: drop === true ? into - out : drop });
    });
    return { nodes, links };
  }

  /** 行の流れ図の段を並べる。終わりからの遠さで列を決め、途中の列を飛ばす矢印にも通り道を取る。 */
  function placeRows({ nodes, links }) {
    const far = new Map(), byId = new Map(nodes.map((n) => [n.id, n]));
    const walk = (id, seen = []) => {
      if (!byId.has(id)) throw new Error(`段がありません: ${id}`);
      if (seen.includes(id)) throw new Error("行の流れが輪になっています");
      if (!far.has(id)) far.set(id, Math.max(-1, ...links.filter((l) => l.from === id).map((l) => walk(l.to, [...seen, id]))) + 1);
      return far.get(id);
    };
    nodes.forEach((n) => walk(n.id));
    const deep = Math.max(...far.values()), columns = Array.from({ length: deep + 1 }, () => []), at = new Map();
    for (const n of nodes) columns[deep - far.get(n.id)].push({ id: n.id, before: links.filter((l) => l.to === n.id).map((l) => (far.get(l.from) - far.get(n.id) > 1 ? `${l.from}>${l.to}@${deep - far.get(n.id) - 1}` : l.from)) });
    for (const l of links) {
      const start = deep - far.get(l.from), end = deep - far.get(l.to);
      l.way = [];
      for (let col = start + 1; col < end; col++) { const id = `${l.from}>${l.to}@${col}`; l.way.push(id); columns[col].push({ id, before: [col === start + 1 ? l.from : `${l.from}>${l.to}@${col - 1}`] }); }
    }
    // 前の段の並びに合わせ、矢印の交わりを減らす。前の段がない物は下に置く
    columns.forEach((column, col) => {
      const order = (x) => (x.before.length ? x.before.reduce((a, id) => a + at.get(id).line, 0) / x.before.length : Infinity);
      column.map((x) => [order(x), x]).sort((a, b) => (a[0] === b[0] ? 0 : a[0] - b[0])).forEach(([, x], line) => at.set(x.id, { col, line }));
    });
    return { deep, at, lines: Math.max(...columns.map((c) => c.length)) };
  }

  /** 行の流れ図。矢印の太さが行の数、赤い枝が捨てた行。返す関数に 0 から 1 を渡すと、行が流れる途中の様子になる。 */
  function drawRows({ nodes, links }, title, most, width) {
    const { deep, at, lines } = placeRows({ nodes, links }), wide = 126, tall = 54, flat = (width - wide) / Math.max(1, deep) >= wide + 46;
    const stepCol = flat ? Math.min(300, (width - wide - 4) / Math.max(1, deep)) : tall + 74, stepLine = flat ? tall + 70 : Math.max(wide + 12, Math.min(width / 2, wide + 60)), left = 2, full = flat ? width : Math.max(width, 4 + (lines - 1) * stepLine + wide);
    const place = (id) => { const { col, line } = at.get(id); return flat ? { x: left + col * stepCol, y: 14 + line * stepLine } : { x: left + line * stepLine, y: 4 + col * stepCol }; };
    const high = flat ? 14 + (lines - 1) * stepLine + tall + (nodes.some((n) => n.drop && at.get(n.id).line === lines - 1) ? 48 : 6) : 4 + deep * stepCol + tall + 6, thick = (n) => n ? Math.max(1.5, n / most.rows * 42) : 1;
    const board = svg("svg", { class: "draw rowmap", viewBox: `0 0 ${full} ${high}`, ...(full > width ? { style: `width:${full}px;max-width:none` } : {}), role: "img", "aria-label": `${title}: ${links.map((l) => `${nodes.find((n) => n.id === l.from).name}から${nodes.find((n) => n.id === l.to).name}へ${num(l.rows)}行`).join("、")}` });
    const ribbons = links.map((l) => {
      const a = place(l.from), b = place(l.to), points = [flat ? [a.x + wide, a.y + tall / 2] : [a.x + wide / 2, a.y + tall], ...l.way.flatMap((id) => { const p = place(id); return flat ? [[p.x, p.y + tall / 2], [p.x + wide, p.y + tall / 2]] : [[p.x + wide / 2, p.y], [p.x + wide / 2, p.y + tall]]; }), flat ? [b.x, b.y + tall / 2] : [b.x + wide / 2, b.y]];
      const bends = points.slice(1).map(([x2, y2], i) => { const [x1, y1] = points[i]; return flat ? [x1, y1, (x1 + x2) / 2, y1, (x1 + x2) / 2, y2, x2, y2] : [x1, y1, x1, (y1 + y2) / 2, x2, (y1 + y2) / 2, x2, y2]; });
      board.append(svg("path", { d: `M${points[0]}${bends.map((c) => `C${c.slice(2)}`).join("")}`, class: `ribbon${l.rows ? "" : " is-none"}`, "stroke-width": thick(l.rows) }));
      const on = (t) => { const i = Math.min(bends.length - 1, Math.floor(t * bends.length)), c = bends[i], w = t * bends.length - i, u = 1 - w, f = (k) => u ** 3 * c[k] + 3 * u * u * w * c[k + 2] + 3 * u * w * w * c[k + 4] + w ** 3 * c[k + 6]; return { x: f(0), y: f(1) }; };
      const mid = on(0.5 / bends.length), count = svg("text", flat ? { x: mid.x, y: mid.y - thick(l.rows) / 2 - 5, "text-anchor": "middle", class: "count" } : { x: mid.x + thick(l.rows) / 2 + 6, y: mid.y + 4, class: "count" });
      return { l, on, count, col: at.get(l.from).col, span: l.way.length + 1, half: thick(l.rows) / 2 - 3, grains: Math.min(24, l.rows) };
    });
    const heavy = Math.max(...nodes.map((n) => n.work ?? 0));
    const short = (name) => { let room = 8.4; const at = [...name].findIndex((c) => (room -= c < "\u0100" ? 0.6 : 1) < 0); return at < 0 ? name : `${name.slice(0, at - 1)}…`; };
    for (const n of nodes) {
      const { x, y } = place(n.id);
      if (n.drop) {
        const w = Math.min(42, thick(n.drop));
        board.append(svg("line", { class: "dropped", "stroke-width": w, ...(flat ? { x1: x + wide / 2, x2: x + wide / 2, y1: y + tall, y2: y + tall + 24 } : { x1: x + 2 + w / 2, x2: x + 2 + w / 2, y1: y + tall, y2: y + tall + 18 }) }),
          svg("text", flat ? { x: x + wide / 2, y: y + tall + 40, "text-anchor": "middle", class: "lost" } : { x: x + 1, y: y + tall + 32, class: "lost" }, `捨てる ${num(n.drop)}行`));
      }
      board.append(svg("rect", { x, y, width: wide, height: tall, rx: 8, class: `node${n.work && n.work === heavy ? " is-heavy" : ""}` }, svg("title", {}, n.name)),
        svg("rect", { x: x + 1, y: y + tall - 7, width: (wide - 2) * (n.work ?? 0) / Math.max(1, most.work), height: 6, rx: 2, class: "load-bar" }),
        svg("text", { x: x + 9, y: y + 20, class: "who" }, short(n.name)), svg("text", { x: x + 9, y: y + 38, class: "doing" }, n.work === undefined ? n.does ?? "" : `${n.does} ${num(n.work)}回`));
    }
    const grains = svg("g");
    board.append(grains, ...ribbons.map((r) => r.count));
    return [board, (share) => {
      grains.replaceChildren();
      // 1段ずつ波のように流す。1つの矢印を通る行は、半分の時間に散らす
      const front = share * (deep + 0.5);
      for (const { l, on, count, col, span, half, grains: n } of ribbons) {
        const come = share >= 1 ? 1 : Math.min(1, Math.max(0, (front - col - span + 0.5) * 2));
        count.textContent = `${num(Math.round(l.rows * come))}行`;
        if (share >= 1) continue;
        for (let i = 0; i < n; i++) {
          const t = (front - col - i / n * 0.5) / (span - 0.5);
          if (t <= 0 || t >= 1) continue;
          const p = on(t), side = half > 0 ? (i * 7 % 11 / 10 - 0.5) * 2 * half : 0;
          grains.append(svg("circle", { cx: p.x + (flat ? 0 : side), cy: p.y + (flat ? side : 0), r: 2.6 }));
        }
      }
    }];
  }

  /**
   * 置き場の図。マスの集まり（区画や索引）が、時刻とともに埋まる様子を描く。マスの大きさは、比べる側どうしで同じにする。
   * places は { total, groups, room, inner, spikes, at }。at(時刻) が、集まりごとのマスの色と一言を返す。返す関数に 0 から 1 を渡すと、その時の様子になる。
   * names を渡すと、名前を付けた集まりを縦に並べる。at が texts を返すと、マスが十分に大きいときに文字も描く。
   */
  function drawPlaces(places, title, most, width) {
    const gap = 5, top = 2, strip = places.spikesName ? 54 : 0, spots = [];
    let cell, field = top;
    if (places.names) {
      cell = Math.min(places.big ? 34 : 14, (width - 2) / places.inner);
      places.names.forEach((_, i) => { field += 20; spots.push({ left: 1, up: field }); field += Math.ceil(places.rooms[i] / places.inner) * cell + 8; });
    } else {
      const outer = places.groups === 1 ? 1 : width < 520 ? 8 : 16, across = (width < 520 ? 8 : 16) * most.inner;
      cell = (width - 2 - (width < 520 ? 8 : 16) * gap) / across;
      const inner = places.groups === 1 ? across : places.inner, wide = inner * cell, tall = Math.ceil(places.room / inner) * cell;
      for (let i = 0; i < places.groups; i++) spots.push({ left: 1 + (i % outer) * (wide + gap), up: top + Math.floor(i / outer) * (tall + gap), inner });
      field += Math.ceil(places.groups / outer) * (tall + gap);
    }
    const high = field + (strip ? 26 + strip + 4 : 2), ratio = window.devicePixelRatio || 1;
    const canvas = el("canvas", { class: "places", width: Math.round(width * ratio), height: Math.round(high * ratio), style: `width:${width}px;height:${high}px`, role: "img", "aria-label": `${title}の置き場の図。下の文に、その時の様子を書いています。` }), said = el("p", { class: "places-say" });
    const x = (t) => 1 + t / most.total * (width - 2);
    return [[canvas, said], (share) => {
      const t = Math.min(places.total, share * most.total), now = places.at(t), g = canvas.getContext("2d"), css = getComputedStyle(canvas), color = (name) => css.getPropertyValue(name).trim();
      const paint = [null, color("--accent"), color("--strong"), color("--k-disk"), color("--k-memory")], line = color("--line"), ink = color("--ink"), ground = color("--bg");
      g.setTransform(ratio, 0, 0, ratio, 0, 0);
      g.clearRect(0, 0, width, high);
      now.groups.forEach((cells, i) => {
        const { left, up, inner = places.inner } = spots[i], pad = cell > 5 ? 1 : 0.5, busy = now.busy === i;
        if (places.names) { g.fillStyle = ink; g.font = `13px ${css.fontFamily}`; g.fillText(now.names?.[i] ?? places.names[i], 1, up - 6); }
        g.strokeStyle = busy ? paint[3] : line;
        g.lineWidth = busy ? 2.5 : 1;
        g.strokeRect(left - 0.5, up - 0.5, cells.length ? Math.min(inner, cells.length) * cell : inner * cell, cells.length ? Math.ceil(cells.length / inner) * cell : cell);
        // 色ごとにまとめて塗る。空きの枠は薄い線の色
        for (let kind = 0; kind < 5; kind++) {
          g.globalAlpha = kind ? 1 : 0.45;
          g.fillStyle = paint[kind] ?? line;
          for (let k = 0; k < cells.length; k++) if (cells[k] === kind) g.fillRect(left + (k % inner) * cell + pad / 2, up + Math.floor(k / inner) * cell + pad / 2, cell - pad, cell - pad);
        }
        g.globalAlpha = 1;
        if (now.texts?.[i] && cell >= 15) {
          g.font = `${Math.min(13, cell * 0.55)}px ${css.fontFamily}`;
          g.textAlign = "center";
          g.textBaseline = "middle";
          now.texts[i].forEach((word, k) => { if (word === "" || word == null) return; g.fillStyle = cells[k] ? ground : ink; g.fillText(word, left + (k % inner + 0.5) * cell, up + (Math.floor(k / inner) + 0.5) * cell, cell - 2); });
          g.textAlign = "start";
          g.textBaseline = "alphabetic";
        }
      });
      if (strip) {
        g.fillStyle = ink;
        g.font = `13px ${css.fontFamily}`;
        g.fillText(places.spikesName, 1, field + 16);
        const floor = field + 26 + strip;
        for (const s of places.spikes) {
          const h = Math.max(1.5, s.value / most.spike * strip);
          g.globalAlpha = s.at <= t ? 1 : 0.25;
          g.fillStyle = paint[3];
          g.fillRect(x(s.at), floor - h, Math.max(1, x(s.at + s.length) - x(s.at)), h);
        }
        g.globalAlpha = 1;
        g.fillStyle = line;
        g.fillRect(1, floor, x(places.total) - 1, 1);
        if (share < 1) { g.fillStyle = color("--bad"); g.fillRect(x(t) - 1, field + 22, 2, strip + 6); }
      }
      said.textContent = now.say;
    }];
  }
  /** 置き場の様子を、起きた順に記録する。places() で drawPlaces に渡す形になる。 */
  function film() {
    const steps = [], spikes = [];
    let total = 0;
    return {
      /** cost は掛かる長さ、draw(進み 0〜1) はその間の様子、stop は止まった量（なければ山を描かない）。 */
      step(cost, draw, stop) { steps.push({ at: total, cost, draw }); if (stop) spikes.push({ at: total, length: cost, value: stop }); total += cost; },
      places(names, rooms, inner, spikesName, more) {
        const at = (t) => {
          let low = 0, high = steps.length - 1;
          while (low < high) { const mid = (low + high + 1) >> 1; if (steps[mid].at <= t) low = mid; else high = mid - 1; }
          return steps[low].draw(Math.min(1, (t - steps[low].at) / steps[low].cost));
        };
        return { total, groups: rooms.length, names, rooms, inner, spikes, spikesName, at, ...more };
      }
    };
  }
  /** 種類と数の並びを、マスの列にする。例: pile(64, [4, 10], [1, 20]) */
  function pile(room, ...runs) {
    const cells = new Uint8Array(room);
    let at = 0;
    for (const [kind, count] of runs) { const to = Math.min(room, at + Math.max(0, Math.round(count))); cells.fill(kind, at, to); at = to; }
    return cells;
  }
  /** 配列を伸ばす様子。sizes は順に作る大きさ、most は比べる側も含めた最大の大きさ。 */
  function growth(sizes, items, most, trim) {
    const run = film(), scale = Math.max(1, Math.ceil(most / 512)), room = Math.ceil(most / scale), cut = (x) => Math.ceil(x / scale), say = (x) => x.toLocaleString("ja");
    const names = (old, size) => [old ? `前の配列（${say(old)}個ぶん）` : "前の配列（なし）", `いまの配列（${say(size)}個ぶん）`];
    let count = 0;
    sizes.forEach((size, i) => {
      if (i && count) {
        const held = count, old = sizes[i - 1], last = trim && i === sizes.length - 1;
        run.step(held, (share) => ({ groups: [pile(cut(old), [3, cut(held)]), pile(cut(size), [2, cut(held * share)])], names: names(old, size), busy: 1, say: `${last ? "ちょうどの大きさへ" : "一杯なので、大きい配列へ"}写しています（${say(Math.floor(held * share))} / ${say(held)}個）。` }), held);
      }
      const from = count, to = Math.min(size, items);
      if (to > from) run.step(to - from, (share) => { const now = from + (to - from) * share; return { groups: [new Uint8Array(0), pile(cut(size), [1, cut(now)])], names: names(0, size), say: `${say(Math.floor(now))}個を入れました。空きは ${say(size - Math.floor(now))} 個ぶんです。` }; });
      count = to;
    });
    const end = count, size = sizes[sizes.length - 1];
    run.step(Math.max(0.01, items * 0.02), () => ({ groups: [new Uint8Array(0), pile(cut(size), [1, cut(end)])], names: names(0, size), say: end < items ? `${say(end)}個で一杯です。残りの ${say(items - end)} 個は入りません。` : `終わりです。${say(end)}個が入り、空きは ${say(size - end)} 個ぶんです。` }));
    return run.places(["前の配列", "いまの配列"], [room, room], 32, "写して止まった所（高さと幅は、写した個数）");
  }

  function drawCurve(curve, v, width) {
    const { from, to, log, series } = curve, high = 210, left = 8, bottom = high - 26;
    const at = (t) => (log ? from * (to / from) ** t : from + (to - from) * t), points = Array.from({ length: 61 }, (_, i) => i / 60);
    const lines = series.map((s) => points.map((t) => s.f(at(t), v)));
    const max = Math.max(...lines.flat()), X = (t) => left + t * (width - left * 2), Y = (n) => bottom - n / max * (bottom - 14);
    const here = v[curve.knob], t = Math.min(1, Math.max(0, log ? Math.log(here / from) / Math.log(to / from) : (here - from) / (to - from)));
    const names = Object.values(kinds), values = series.map((s) => s.f(here, v)), best = values.indexOf(Math.min(...values));
    const board = svg("svg", { class: "draw", viewBox: `0 0 ${width} ${high}`, role: "img", "aria-label": `${curve.x}と${curve.y}` },
      svg("line", { x1: left, x2: width - left, y1: bottom, y2: bottom, class: "l-line" }),
      ...lines.map((line, i) => svg("path", { d: line.map((n, j) => `${j ? "L" : "M"}${X(points[j])},${Y(n)}`).join(""), style: `stroke:var(--k-${names[i]})` })),
      svg("line", { x1: X(t), x2: X(t), y1: 10, y2: bottom, class: "l-ink", "stroke-dasharray": "4 4" }),
      ...values.map((n, i) => svg("circle", { cx: X(t), cy: Y(n), r: i === best ? 6 : 4, style: `fill:var(--k-${names[i]});stroke:var(--bg);stroke-width:2` })),
      svg("text", { x: left, y: high - 8, class: "t-muted" }, `${text(from)}`), svg("text", { x: width - left, y: high - 8, "text-anchor": "end", class: "t-muted" }, `${curve.x} ${text(to)}`));
    return el("div", { class: "curve" }, el("ul", { class: "kinds" }, ...series.map((s, i) => el("li", {}, el("i", { style: `background:var(--k-${names[i]})` }), i === best ? el("b", {}, `${s.name}（いまの条件で最小）`) : s.name, ` ${text(values[i])}`))), board, el("p", { class: "note" }, `横は${curve.x}、縦は${curve.y}です。図の計算用の値で、測定ではありません。`));
  }

  // 置き場の図は色を自分で塗るので、明暗が変わったら塗り直す
  let redraw = null;
  globalThis.matchMedia?.("(prefers-color-scheme: dark)").addEventListener("change", () => requestAnimationFrame(() => redraw?.()));

  /** つまみ、図、一言をまとめて作る。host の幅に合わせて描く。 */
  function panel(spec, host, isProduct) {
      const v = defaults(spec), unit = spec.unit ?? "（目安）", still = matchMedia("(prefers-reduced-motion: reduce)").matches;
      let step = 0, movers = [], flows = [], share = 1, frame = 0;
      const slide = el("input", { type: "range", min: 0, max: 1000, value: 1000, "aria-label": "時刻" }), shown = el("output"), play = el("button", { type: "button" }, "動かす");
      const clock = { top: 0, bar: el("div", { class: "clock-bar" }, play, slide, shown) };
      const tick = () => { const t = share * clock.top; for (const move of movers) move(t); for (const move of flows) move(share); slide.value = share * 1000; shown.textContent = share >= 1 ? "全体" : clock.top ? `${text(t)} ${unit}` : `${Math.round(share * 100)}%`; };
      const stop = () => { cancelAnimationFrame(frame); frame = 0; play.textContent = "動かす"; };
      play.addEventListener("click", () => {
        if (frame) { stop(); return; }
        if (share >= 1) share = 0;
        if (still) { share = Math.min(1, share + 0.1); tick(); return; }
        play.textContent = "止める";
        let last = performance.now();
        const go = (now) => { share = Math.min(1, share + Math.max(0, now - last) / 9000); last = now; tick(); if (share < 1 && slide.isConnected) frame = requestAnimationFrame(go); else stop(); };
        frame = requestAnimationFrame(go);
      });
      slide.addEventListener("input", () => { stop(); share = slide.value / 1000; tick(); });
      const withFlow = (s, top, width) => {
        const linked = s.time.items.some((a) => a.needs.length), lanes = drawLanes(s, top, width, unit);
        movers.push(s.moveClock);
        if (!linked) return lanes;
        const [board, move] = drawFlow(s, top, width);
        movers.push(move);
        return [board, ...lanes];
      };
      const sides = el("div", { class: "sides" }), verdict = el("p", { class: "verdict", "aria-live": "polite" }), curve = el("div"), knobs = el("div", { class: "knobs", role: "group", "aria-label": "条件" });
      const count = el("span", { class: "step-count" }), back = el("button", { type: "button", onclick: () => go(step - 1) }, "戻る"), next = el("button", { type: "button", onclick: () => go(step + 1) }, "次へ");
      const go = (to) => { step = to; paint(); };
      const paint = () => {
        const steps = stepsOf(spec, v);
        step = Math.max(0, Math.min(step, steps - 1));
        v.step = step;
        count.textContent = `${step + 1} / ${steps}`;
        back.disabled = step === 0;
        next.disabled = step === steps - 1;
        const { sides: both, top } = evaluate(spec, v), width = Math.max(280, Math.min(960, (host.clientWidth || 800) - 60));
        const most = new Map();
        for (const b of both.flatMap((s) => s.bars ?? [])) most.set(b.label, Math.max(most.get(b.label) ?? 0, b.value));
        movers = [];
        flows = [];
        const maps = both.flatMap((s) => (s.rows ? [s.rows] : [])), mostRows = { rows: Math.max(1, ...maps.flatMap((m) => m.links.map((l) => l.rows))), work: Math.max(1, ...maps.flatMap((m) => m.nodes.map((n) => n.work ?? 0))) };
        // 流れ図の中に同じ数がある棒は、二重に出さない
        const inMap = (s, value) => !value || s.rows.links.some((l) => l.rows === value) || s.rows.nodes.some((n) => n.work === value || n.drop === value);
        const told = maps.length < both.length ? new Set() : new Set(both.flatMap((s) => (s.bars ?? []).map((b) => b.label)).filter((label) => both.every((s) => (s.bars ?? []).every((b) => b.label !== label || inMap(s, b.value)))));
        const fields = both.flatMap((s) => (s.places ? [s.places] : [])), mostPlaces = { total: Math.max(1, ...fields.map((f) => f.total)), inner: Math.max(1, ...fields.map((f) => (f.groups > 1 && !f.names ? f.inner : 1))), spike: Math.max(1, ...fields.flatMap((f) => f.spikes.map((x) => x.value))) };
        const withPlaces = (s) => { const [parts, move] = drawPlaces(s.places, s.title, mostPlaces, width); flows.push(move); return parts; };
        const withRows = (s) => { const [board, move] = drawRows(s.rows, s.title, mostRows, width); flows.push(move); return el("div", { class: "map-room" }, board); };
        sides.classList.toggle("is-wide", both.every((s) => !s.lanes && !s.rows && !s.places && !s.wide));
        sides.replaceChildren(...both.map((s) => el("section", { class: "side" },
          el("h2", {}, s.title, el("span", {}, s.time ? `${text(s.time.total)} ${unit}` : s.total ?? "")),
          ...(s.code ? [el("pre", { class: "code" }, el("code", {}, s.code))] : []),
          ...(s.lanes ? withFlow(s, top, width) : []),
          ...(s.rows ? [withRows(s)] : []),
          ...(s.places ? withPlaces(s) : []),
          ...(s.cells ? [el("div", { class: "squares", style: `grid-template-columns:repeat(${s.cells.columns ?? 16},minmax(0,1fr))` }, ...s.cells.items.map((c) => el("i", { class: Array.isArray(c) ? c[1] ?? "" : "" }, String(Array.isArray(c) ? c[0] : c))))] : []),
          ...(s.boxes ? [el("div", { class: "boxes" }, ...s.boxes.map((b) => el("section", { class: b.on ? "is-on" : "" }, el("h3", {}, b.title), el("div", { class: "chips" }, ...(b.chips?.length ? b.chips.map(chip) : [b.empty ?? "なし"])))))] : []),
          ...(s.bars ?? []).filter((b) => !told.has(b.label)).map((b) => el("div", { class: "meter" }, el("p", {}, el("b", {}, b.label), el("span", {}, b.text ?? text(b.value))), el("div", { class: "bar-track" }, el("div", { class: "bar", style: `width:${most.get(b.label) ? b.value / most.get(b.label) * 100 : 0}%;background:var(--k-${kinds[b.kind ?? "計算"]})` })))),
          ...(s.say ? [el("p", {}, s.say)] : []))));
        clock.top = top;
        clock.bar.hidden = !top && !maps.length && !fields.length;
        redraw = tick;
        tick();
        const [a, b] = both, said = spec.verdict?.(v, ...both);
        const auto = isProduct && a.time && b?.time ? `${b.time.total < a.time.total * 0.995 ? `「${b.title}」は ${(a.time.total / b.time.total).toFixed(1)} 倍の速さです。` : b.time.total > a.time.total * 1.005 ? `この条件では「${b.title}」のほうが ${(b.time.total / a.time.total).toFixed(1)} 倍遅くなります。` : "この条件では、差がありません。"}詰まりは「${a.time.bottleneck}」${a.time.bottleneck === b.time.bottleneck ? "のままです。" : `から「${b.time.bottleneck}」へ移りました。`}` : "";
        verdict.textContent = `${auto}${said ?? ""}`;
        verdict.hidden = !verdict.textContent;
        curve.replaceChildren(...(spec.curve ? [drawCurve(spec.curve, v, width)] : []));
      };
      const knob = (k) => {
        const id = `knob-${k.id}`;
        if (k.options) {
          const pick = el("select", { id }, ...k.options.map((o, i) => el("option", { value: i }, o)));
          pick.value = v[k.id];
          pick.addEventListener("input", () => { v[k.id] = +pick.value; paint(); });
          return el("label", { class: "knob is-choice" }, el("span", {}, k.label), pick);
        }
        // 桁の違う値は、目盛りを比で刻む
        const ratio = k.log ? k.max / k.min : 0, out = el("output"), input = el("input", k.log ? { type: "range", id, min: 0, max: 100, step: 1 } : { type: "range", id, min: k.min, max: k.max, step: k.step ?? 1 });
        const nice = (n) => { const p = 10 ** Math.max(0, Math.floor(Math.log10(n)) - 1); return Math.min(k.max, Math.max(k.min, Math.round(n / p) * p)); };
        const label = () => { out.textContent = `${text(v[k.id])}${k.unit ? ` ${k.unit}` : ""}`; };
        input.value = k.log ? Math.log(v[k.id] / k.min) / Math.log(ratio) * 100 : v[k.id];
        input.addEventListener("input", () => { v[k.id] = k.log ? nice(k.min * ratio ** (input.value / 100)) : +input.value; label(); paint(); });
        label();
        return el("label", { class: "knob" }, el("span", {}, k.label), input, out);
      };
      knobs.append(...(spec.knobs ?? []).map(knob), ...(spec.steps ? [el("div", { class: "stepping" }, back, next, count)] : []));
      knobs.hidden = !knobs.childElementCount;
      paint();
      const marks = spec.marks ? [el("ul", { class: "marks", "aria-label": "マスの色の見本" }, ...spec.marks.map(([kind, name]) => el("li", {}, el("i", { class: `mark-${kind}` }), name)))] : [];
      // つまみと「動かす」は1枚の板にまとめる。図やグラフのどこを見ていても、板は画面の下に出し続ける。
      const dock = el("div", { class: "dock", role: "group", "aria-label": "図の操作" }, knobs, clock.bar);
      return { nodes: [...(spec.intro ? [el("div", { class: "intro" }, ...spec.intro.map((t) => el("p", {}, t)))] : []), ...marks, sides, verdict, curve], dock, paint };
  }
  /** 図の一覧の外の文書に、図を1つ置く。 */
  function mount(host, spec) {
    const { nodes, dock, paint } = panel(spec, host, true);
    host.replaceChildren(...nodes);
    // 図の枠の中では、guide-kit.js が、見ている図の板だけを浮かせる
    (host.closest(".fig") ?? host).append(dock);
    paint();
    let waiting = 0;
    addEventListener("resize", () => { clearTimeout(waiting); waiting = setTimeout(paint, 150); });
  }

  function start() {
    const byId = (id) => document.getElementById(id), { areas, states, items } = window.OptimizationCatalog;
    const stage = byId("stage"), tree = byId("tree"), heading = document.title;
    items.forEach((x, i) => { x.id = `m${i + 1}`; });
    byId("state").append(el("option", { value: "" }, "状態すべて"), ...Object.entries(states).map(([k, t]) => el("option", { value: k }, t)));
    byId("cause").append(el("option", { value: "" }, "詰まりすべて"), ...Object.keys(kinds).filter((k) => items.some((x) => x.causes.includes(k))).map((k) => el("option", { value: k }, k)));
    let shown = items, current = null;

    const list = () => {
      const word = byId("find").value.trim().toLowerCase(), state = byId("state").value, cause = byId("cause").value;
      shown = items.filter((x) => (!state || x.state === state) && (!cause || x.causes.includes(cause)) && (!word || `${x.name}${x.how ?? ""}${x.area}`.toLowerCase().includes(word)));
      byId("found").textContent = `${shown.length}件`;
      tree.replaceChildren(...areas.filter((a) => shown.some((x) => x.area === a)).map((a) => {
        const own = shown.filter((x) => x.area === a), box = el("details", {}, el("summary", {}, `${a} `, el("span", {}, String(own.length))), ...own.map((x) => el("a", { href: `#${x.id}`, class: `s-${x.state}`, title: states[x.state] }, x.name)));
        box.open = !!(word || state || cause) || own.includes(current);
        return box;
      }));
      mark();
    };
    const mark = () => {
      tree.querySelectorAll("[aria-current]").forEach((a) => a.removeAttribute("aria-current"));
      const link = current && tree.querySelector(`a[href="#${current.id}"]`);
      if (!link) return;
      link.setAttribute("aria-current", "page");
      link.closest("details").open = true;
      link.scrollIntoView({ block: "nearest" });
    };
    tree.addEventListener("keydown", (e) => {
      if (e.key !== "ArrowDown" && e.key !== "ArrowUp") return;
      const all = [...tree.querySelectorAll("summary, details[open] a")], to = all[all.indexOf(document.activeElement) + (e.key === "ArrowDown" ? 1 : -1)];
      if (to) { to.focus(); e.preventDefault(); }
    });

    const show = (x) => {
      current = x;
      document.title = `${x.name} - ${heading}`;
      const spec = figures.get(x.name), figure = spec && panel(spec, stage, ["use", "new"].includes(x.state));
      const row = (name, value) => (value ? [el("dt", {}, name), el("dd", {}, value)] : []);
      const at = items.indexOf(x), link = (to, words) => (to ? el("a", { href: `#${to.id}` }, words.replace("*", to.name)) : el("span"));
      stage.replaceChildren(
        el("p", { class: "crumb" }, `${x.area} `, el("span", { class: `tag s-${x.state === "use" ? "done" : x.state}` }, states[x.state])),
        el("h1", {}, x.name), el("p", { class: "how" }, spec?.lead ?? x.how ?? ""),
        figure ? el("div", { class: "figure" }, ...figure.nodes, figure.dock) : el("p", {}, "この手法の図は、まだありません。"),
        el("dl", { class: "about" }, ...(x.rows ?? []).flatMap(([name, value]) => row(name, value)), ...(x.figures ? [el("dt", {}, "関係する図"), el("dd", {}, ...x.figures.flatMap((name, i) => [i ? "、" : "", el("a", { href: `db-optimization-figures.html#${encodeURIComponent(name)}` }, name)]))] : []), ...row(x.state === "no" ? "見送った理由" : "なぜ速くなるか", spec?.why ?? x.why), ...row("なくす詰まり", x.causes.join("・")), ...row("効く条件", x.when), ...row("測った値", x.measured || "未測定"), ...row("一覧の説明", spec?.why && x.why), ...row("状態の補足", x.stateNote), ...row("根拠", x.source)),
        el("p", { class: "note" }, spec?.note ?? (spec ? "図の数字は、つまみの値から計算した目安です。測った値は、上の欄にある物だけです。" : "")),
        el("p", { class: "moves" }, link(items[at - 1], "← *"), link(items[at + 1], "* →")));
      figure?.paint();
      stage.onresize = figure?.paint;
      stage.scrollTop = 0;
      mark();
    };
    const route = () => { show(items.find((x) => `#${x.id}` === location.hash || `#${encodeURIComponent(x.name)}` === location.hash) ?? current ?? items[0]); };
    for (const id of ["find", "state", "cause"]) byId(id).addEventListener("input", list);
    addEventListener("hashchange", route);
    let waiting = 0;
    addEventListener("resize", () => { clearTimeout(waiting); waiting = setTimeout(() => stage.onresize?.(), 150); });
    route();
    list();
  }
  return { film, pile, growth, add, start, mount, evaluate, defaults, stepsOf, figures, kinds };
})();
