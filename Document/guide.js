// 説明ページの図の動き。測定値は downloads/benchmarks/linq-results.json から取る。
(() => {
  "use strict";
  const { part, num, el, choices, stepper, statusMap, walk } = window.GuideKit;
  const fig = (id) => document.getElementById(id);

  // 1. 在庫を 1 件調べるまで
  {
    const f = fig("fig-path");
    const modes = [
      ["別のプログラムの DB に聞く", [
        ["文を作る", "探したい物を SQL という文で書く"],
        ["送る", "文と番号を、DB のプログラムへ送る"],
        ["読み解く", "DB が文の意味を調べ、探し方を決める"],
        ["探す", "番号に合う 1 件を見つける"],
        ["送り返す", "見つけた 1 件を、通信の形で返す"],
        ["型に直す", "返事を C# の型に詰め直す"]
      ], "文と返事が、2 つのプログラムの間を往復します。"],
      ["プログラムの中の DB を読む", [
        ["番号を渡す", "C# のメソッドに番号を渡す"],
        ["探す", "番号に合い、いま見てよい 1 件を見つける"],
        ["型に戻す", "しまってあった形から、C# の型に戻す"]
      ], "送る段と、文を読み解く段がありません。探す仕事と、型に戻す仕事は残ります。"]
    ];
    const flow = part(f, "flow");
    const detail = part(f, "detail");
    let current = 0;
    choices(part(f, "modes"), modes.map((m) => m[0]), (i) => {
      current = i;
      flow.replaceChildren(...modes[i][1].map(([t, s]) => el("li", {}, el("b", {}, t), el("span", {}, s))));
      detail.textContent = `${modes[i][1].length} 段。${modes[i][2]}`;
    });
    part(f, "play").addEventListener("click", () => {
      const items = [...flow.children];
      walk(f, items.length, 650, (n) => items.forEach((li, j) => {
        li.classList.toggle("is-on", j === n);
        li.classList.toggle("is-off", n < items.length && j > n);
      }), () => { detail.textContent = `${items.length} 段で終わりました。${modes[current][2]}`; });
    });
  }

  // 2. 選んで、2 倍して、足す
  {
    const f = fig("fig-first");
    let values = [-3, 4, 0, 7, -1, 2];
    const inputs = part(f, "inputs");
    const range = part(f, "range");
    const chips = (list) => (list.length ? list.map((v) => el("span", { class: "chip is-on" }, String(v))) : [el("span", { class: "chip" }, "なし")]);
    function result() {
      const limit = Number(range.value);
      const picked = values.filter((v) => v > limit);
      const doubled = picked.map((v) => v * 2);
      part(f, "value").textContent = String(limit);
      part(f, "code").textContent = `int[] numbers = [${values.join(", ")}];\nlong total = numbers.Where(n => n > ${limit}).Select(n => (long)n * 2).Sum();`;
      part(f, "picked").replaceChildren(...chips(picked));
      part(f, "doubled").replaceChildren(...chips(doubled));
      part(f, "detail").textContent = `合計は ${num(doubled.reduce((a, b) => a + b, 0))} です。`;
    }
    function cells() {
      inputs.replaceChildren(...values.map((v, i) => el("label", { class: "cell" }, `${i + 1} 番目`,
        el("input", { type: "number", min: "-9999", max: "9999", value: String(v), oninput: (e) => {
          const n = Math.trunc(Number(e.target.value));
          values[i] = Number.isFinite(n) ? Math.max(-9999, Math.min(9999, n)) : 0;
          result();
        } }))));
      part(f, "add").disabled = values.length >= 10;
      part(f, "remove").disabled = values.length <= 1;
      result();
    }
    part(f, "add").addEventListener("click", () => { values = [...values, 5]; cells(); });
    part(f, "remove").addEventListener("click", () => { values = values.slice(0, -1); cells(); });
    range.addEventListener("input", result);
    cells();
  }

  // 3. 文がループに変わるまで
  {
    const f = fig("fig-build");
    const steps = [
      ["あなたが書く", "long Total(int[] numbers) =>\n    numbers.Where(n => n > 0)\n           .Select(n => (long)n * 2)\n           .Sum();\n\nvar answer = Total(stock);", "ふつうの LINQ です。このメソッドを、別の行から呼びます。"],
      ["組み立ての途中で見つける", "var answer = Total(stock);\n//           ^^^^^ この行を見つける", "組み立ての道具が、LINQ を使うメソッドと、それを呼ぶ行を探します。"],
      ["1 本のループを作る", "long sum = 0;\nforeach (var n in numbers)\n{\n    if (n > 0)\n        sum += (long)n * 2;\n}\nreturn sum;", "選ぶ、2 倍する、足す、をまとめたコードを新しく作ります。"],
      ["呼び先をつなぎ替える", "var answer = Total(stock);\n//           └→ 新しく作ったループが動く", "見つけた行だけ、行き先を新しいコードに変えます。C# のインターセプターという機能を使います。"]
    ];
    stepper(f, steps.length, (i) => {
      const [title, code, text] = steps[i];
      part(f, "title").textContent = title;
      part(f, "code").textContent = code;
      part(f, "explain").textContent = text;
    });
  }

  // 3. 確定と、電源が切れたとき
  {
    const f = fig("fig-commit");
    const state = { pending: null, visible: 3, log: 0 };
    const detail = part(f, "detail");
    function render(text) {
      part(f, "pending").textContent = state.pending === null ? "変更なし" : `在庫 ${state.pending}`;
      part(f, "visible").textContent = `在庫 ${state.visible}`;
      part(f, "log").textContent = `確定 ${state.log} 回分`;
      part(f, "commit").disabled = part(f, "cancel").disabled = state.pending === null;
      detail.textContent = text;
    }
    part(f, "write").addEventListener("click", () => {
      state.pending = (state.pending ?? state.visible) + 1;
      render("まだ確定していません。ほかの人には、前の値が見えています。");
    });
    part(f, "commit").addEventListener("click", () => {
      state.visible = state.pending;
      state.pending = null;
      state.log += 1;
      render("記録をファイルに書き終えてから、新しい値を見せました。");
    });
    part(f, "cancel").addEventListener("click", () => {
      state.pending = null;
      render("書きかけの変更を捨てました。確定した値は変わりません。");
    });
    part(f, "crash").addEventListener("click", () => {
      const lost = state.pending !== null;
      state.pending = null;
      render(lost ? `確定していない変更は消えました。確定した「在庫 ${state.visible}」は残っています。` : `確定した「在庫 ${state.visible}」が、そのまま読めます。`);
    });
    render("いまの在庫は 3 です。");
  }

  // 4. 手渡しの回数
  {
    const f = fig("fig-fuse");
    const range = part(f, "range");
    const chipsHost = part(f, "chips");
    const detail = part(f, "detail");
    let fused = false;
    const isPicked = (i) => i % 2 === 1;
    const list = () => Array.from({ length: Number(range.value) }, (_, i) => i);
    // 係の間の呼び出し: 条件を調べる 1 回、選ばれた値は「2 倍する」と「足す係へ渡す」で 2 回。
    const calls = (upTo) => list().slice(0, upTo).reduce((n, i) => n + (isPicked(i) ? 3 : 1), 0);
    const summary = (upTo) => (fused
      ? `${upTo} 件を見て、手渡しは 0 回です。条件も計算も、ループの中に直接書いてあります。`
      : `${upTo} 件を見て、手渡しは ${calls(upTo)} 回です。`);
    function render(n = Infinity) {
      const count = list().length;
      part(f, "value").textContent = `${count} 件`;
      chipsHost.replaceChildren(...list().map((i) => el("span", { class: `chip ${i > n ? "" : isPicked(i) ? "is-on" : "is-off"}` }, String(isPicked(i) ? i : -i))));
      detail.textContent = summary(Math.min(count, n + 1));
    }
    choices(part(f, "modes"), ["まとめない（ふつうの LINQ）", "まとめる（FLinq）"], (i) => { fused = i === 1; render(); });
    range.addEventListener("input", () => render());
    part(f, "play").addEventListener("click", () => walk(f, list().length, fused ? 60 : 180, (n) => render(n), () => render()));
  }

  // 4. 測定結果
  (async () => {
    const f = fig("fig-time");
    const bars = part(f, "bars");
    let report;
    try {
      const res = await fetch("downloads/benchmarks/linq-results.json", { cache: "no-cache" });
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      report = await res.json();
    } catch (e) {
      bars.textContent = `測定データを読み込めませんでした（${e.message}）。`;
      return;
    }
    const names = { StandardLinq: "ふつうの LINQ", ZLinq: "ZLinq（別のライブラリ）", FLinq: "Seamless の FLinq" };
    const rows = report.Benchmarks.map((b) => ({
      name: names[b.Method], own: b.Method === "FLinq",
      time: b.Statistics.Mean / 1000, error: b.Statistics.ConfidenceInterval.Margin / 1000, bytes: b.Memory.BytesAllocatedPerOperation
    }));
    const kinds = [
      ["かかった時間", (r) => r.time, (r) => `${r.time.toFixed(1)} マイクロ秒（誤差 ±${r.error.toFixed(1)}）`],
      ["使ったメモリ", (r) => r.bytes, (r) => `${num(r.bytes)} バイト`]
    ];
    choices(part(f, "kinds"), kinds.map((k) => k[0]), (i) => {
      const [, value, text] = kinds[i];
      const max = Math.max(...rows.map(value));
      bars.replaceChildren(...rows.map((r) => el("div", { class: "bar-row" },
        el("div", { class: "bar-label" }, el("b", {}, r.name), el("span", {}, text(r))),
        el("div", { class: "bar-track" }, el("div", { class: `bar ${r.own ? "" : "is-before"}`, style: `width:${(value(r) / max) * 100}%` })))));
    });
    const host = report.HostEnvironmentInfo;
    part(f, "note").textContent = `整数 10 万件から正の数を選び、2 倍して足した時間です。${host.ProcessorName}、Windows、${host.RuntimeVersion.split(" (")[0]}、Seamless 0.1.0（2026-11-30）。`
      + "12 回の平均です。短い測定なので、誤差も一緒に見てください。別の計算では、差が変わります。";
  })();

  // 5. 書き方と置き換え（0.1.0 を実際に動かした結果）
  {
    const f = fig("fig-method");
    const body = "\n    x.Where(n => n > 0).Select(n => (long)n * 2).Sum();";
    const cases = [
      ["ふつうのメソッド", `public long Total(int[] x) =>${body}\n\nshop.Total(stock);`, 0, "置き換わります。", "呼び先が、組み立てのときに 1 つに決まります。"],
      ["static のメソッド", `public static long Total(int[] x) =>${body}\n\nShop.Total(stock);`, 0, "置き換わります。", "これも、呼び先が 1 つに決まります。"],
      ["virtual のメソッド", `public virtual long Total(int[] x) =>${body}\n\nshop.Total(stock);`, 104, "置き換わりません。", "あとから別の動きに差し替えられるので、呼び先を決められません。"],
      ["途中を変数に入れる", "public long Total(int[] x)\n{\n    var picked = x.Where(n => n > 0);\n    return picked.Select(n => (long)n * 2).Sum();\n}", 88, "全部は置き換わりません。", "途中の結果を変数に置いたので、1 本のループにまとまりません。1 つの文で書くと 0 バイトになりました。"],
      ["メソッドを引数で渡す", `public long Total(int[] x) =>${body}\n\nMeasure(shop.Total);  // 呼ばずに渡す`, 104, "置き換わりません。", "直接呼ぶ行がないので、つなぎ替える場所がありません。"],
      ["止める印を付ける", `[LinqIntercept(false)]\npublic long Total(int[] x) =>${body}`, 104, "置き換わりません。", "比べたいときや、元の動きに戻したいときに使います。"]
    ];
    choices(part(f, "cases"), cases.map((c) => c[0]), (i) => {
      const [, code, bytes, head, text] = cases[i];
      part(f, "code").textContent = code;
      const verdict = part(f, "verdict");
      verdict.className = `verdict ${bytes === 0 ? "is-good" : "is-bad"}`;
      verdict.replaceChildren(el("b", {}, `${bytes === 0 ? "○" : "×"} ${head}使ったメモリは ${bytes} バイト`), text);
    });
  }

  // 6. しまう場所
  {
    const f = fig("fig-store");
    const data = part(f, "data");
    const ram = part(f, "ram");
    const keep = part(f, "keep");
    const size = (gb) => (gb < 1 ? `${gb * 1024} MB` : gb < 1024 ? `${gb} GB` : `${gb / 1024} TB`);
    const card = (name, ok, text) => el("div", { class: `result ${ok ? "is-good" : "is-bad"}` }, el("span", {}, name), el("b", {}, ok ? "使える" : "向かない"), el("span", {}, text));
    function render() {
      const d = 2 ** (Number(data.value) - 2);
      const r = 2 ** Number(ram.value);
      part(f, "data-value").textContent = size(d);
      part(f, "ram-value").textContent = size(r);
      const fits = d < r;
      const wantKeep = keep.checked;
      part(f, "result").replaceChildren(
        card("メモリだけ（InMemory）", fits && !wantKeep, !fits ? `${size(d)} のデータは、${size(r)} のメモリに入り切りません。` : wantKeep ? "プログラムを終えると消えます。" : "ディスクを使わないので、いちばん身軽です。"),
        card("ファイルへ順に書く（Persisted）", true, `ディスクに ${size(d)} ほど使います。末尾に書き足し、順に読む使い方に向きます。操作の記録などです。`),
        card("メモリとディスクを行き来（Partitioned）", true, fits ? "番号で 1 件ずつ探す使い方に向きます。いまの大きさなら、ほとんどがメモリに載ります。" : "古い分はディスクへ移ります。ディスクから読む分は、メモリより時間がかかります。"));
    }
    [data, ram, keep].forEach((x) => x.addEventListener("input", render));
    render();
  }

  // 7. いまの立ち位置
  statusMap(fig("fig-map"), [
    ["done", "LINQ の置き換え", "公開中の 0.1.0 を .NET 10 で動かし、置き換わる書き方と、換わらない書き方を確かめました。"],
    ["done", "SQL Server との照合", "見本の DB の 1 つのビューで、全 17 行が一致しました。"],
    ["done", "確定した変更の復元", "更新と削除のあとに開き直し、ファイルの中身まで読んで確かめました。"],
    ["untested", "Windows 以外での速さ", "公開している測定は Windows だけです。Linux と macOS の値は、まだ載せていません。"],
    ["untested", "Unity とスマートフォン", "使えるように作っていますが、動作を確かめた記録は、まだ公開していません。"],
    ["idea", "何台もの機械で分け合う", "1 台で使う作りです。複数の機械をつなぐ案は、構想の段階です。"],
    ["idea", "意味の近さで探す（ベクトル検索）", "AI の記憶などに使う案です。まだ作っていません。"],
    ["no", "すべての SQL をそのまま動かす", "SQL Server の全機能には対応していません。扱えない文は、エラーで知らせます。"],
    ["no", "nuget.org での配布", "いまは GitHub の公開ページだけで配っています。"]
  ]);
})();
