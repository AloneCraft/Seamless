// 図の一覧の検査。一覧の全手法に図があり、つまみの端の値でも計算できることを確かめる。
// 使い方: node Document/db-optimization-figures/check.js [ファイル名の一部]
// 「ほかの AI の最適化案との対応」は、compare を渡すと検査する。
const fs = require("fs"), path = require("path"), vm = require("vm");
const root = path.join(__dirname, "..");
const context = { console };
context.window = context;
vm.createContext(context);
const load = (file) => vm.runInContext(fs.readFileSync(file, "utf8"), context, { filename: file });
load(path.join(root, "db-optimization-catalog.js"));
const compare = process.argv[2] === "compare", known = new Set(context.OptimizationCatalog.items.map((x) => x.name));
load(path.join(root, "db-optimization-figures.js"));
const { figures, evaluate, defaults, stepsOf } = context.OptimizationFigures, wrong = [], look = [];
if (compare) {
  load(path.join(root, "db-optimization-compare.js"));
  for (const x of context.OptimizationCatalog.items) for (const name of x.figures ?? []) if (!known.has(name)) wrong.push(`${x.name}: 関係する図の名前が違います: ${name}`);
}
const files = compare ? [] : fs.readdirSync(__dirname).filter((f) => /^\d\d-.*\.js$/.test(f) && f.includes(process.argv[2] ?? ""));
for (const file of files) load(path.join(__dirname, file));
const items = new Map(context.OptimizationCatalog.items.map((x) => [x.name, x]));
const finite = (n, what) => { if (typeof n !== "number" || !Number.isFinite(n) || n < 0) throw new Error(`${what} が正しい数ではありません: ${n}`); };
for (const [name, spec] of figures) {
  if (!items.has(name)) { wrong.push(`一覧にない手法: ${name}`); continue; }
  try {
    if (!spec.why) throw new Error("why がありません");
    const first = defaults(spec), tries = [first];
    for (const k of spec.knobs ?? []) {
      if (k.options ? !(k.options.length > 1) : !(k.max > k.min && first[k.id] >= k.min && first[k.id] <= k.max)) throw new Error(`つまみの範囲が変です: ${k.id}`);
      for (const value of k.options ? k.options.map((_, i) => i) : [k.min, k.max]) tries.push({ ...first, [k.id]: value });
    }
    const marks = new Set();
    for (const v of tries) {
      for (let step = 0; step < Math.max(1, stepsOf(spec, v)); step++) {
        const { sides } = evaluate(spec, { ...v, step });
        for (const s of sides) {
          if (!s.lanes && !s.rows && !s.places && !s.bars && !s.cells && !s.boxes && !s.code) throw new Error("絵がありません");
          if (s.places) for (const t of [0, 0.31, 0.5, 0.77, 1]) {
            const now = s.places.at(t * s.places.total);
            if (now.groups.length !== s.places.groups || now.groups.some((g, i) => g.length > (s.places.rooms?.[i] ?? s.places.room)) || !now.say) throw new Error(`置き場の図が変です: ${t}`);
          }
          for (const l of s.rows?.links ?? []) finite(l.rows, `${l.from}からの行`);
          for (const n of s.rows?.nodes ?? []) { finite(n.work ?? 0, n.name); finite(n.drop ?? 0, `${n.name}で捨てる行`); }
          for (const b of s.bars ?? []) { finite(b.value, b.label); if (b.kind && !(b.kind in context.OptimizationFigures.kinds)) throw new Error(`種類が違います: ${b.kind}`); }
          if (s.cells && !(s.cells.items.length > 0 && s.cells.items.length <= 256)) throw new Error(`マスの数が変です: ${s.cells.items.length}`);
          if (s.time && s.time.items.length > 400) throw new Error("仕事が多すぎます");
        }
        spec.verdict?.({ ...v, step }, ...sides);
        for (const c of spec.curve?.series ?? []) for (const x of [spec.curve.from, v[spec.curve.knob], spec.curve.to]) finite(c.f(x, v), c.name);
        marks.add(JSON.stringify(sides, (key, value) => (key === "before" || key === "prev" ? undefined : value)));
      }
    }
    if (marks.size < 2) throw new Error("つまみや段を動かしても、絵が変わりません");
    const { sides } = evaluate(spec, { ...first, step: 0 }), [a, b] = sides, state = items.get(name).state;
    if (a.time && b?.time && ["use", "new"].includes(state) && b.time.total >= a.time.total) look.push(`${name}: 初めの値で「後」が速くありません`);
  } catch (error) { wrong.push(`${name}: ${error.message}`); }
}
const missing = [...items.keys()].filter((n) => !figures.has(n));
console.log(`図 ${figures.size} / 手法 ${items.size}`);
if (look.length) console.log(`見直す物:\n  ${look.join("\n  ")}`);
if (wrong.length) console.log(`誤り:\n  ${wrong.join("\n  ")}`);
if ((!process.argv[2] || compare) && missing.length) console.log(`図のない手法 ${missing.length}件:\n  ${missing.join("\n  ")}`);
process.exitCode = wrong.length || (!process.argv[2] || compare) && missing.length ? 1 : 0;
