// 錠と同時利用の図。
(() => {
  "use strict";
  const { add } = window.OptimizationFigures;
  add("範囲の錠", {
    knobs: [{ id: "people", label: "書く人", min: 1, max: 8, value: 4, unit: "人" }, { id: "same", label: "同じ範囲を書く人", min: 0, max: 8, value: 0, unit: "人" }],
    sides: ["表の錠1つ", "範囲ごとの錠"],
    why: "表の錠では、違う行を書く人どうしも順番に待ちます。範囲に分けると、同じ範囲に当たった人だけが待ちます。錠を取る手間は少し増えるので、1人では遅くなります。",
    draw: (v, after) => ({
      lanes: Array.from({ length: v.people }, (_, i) => {
        const same = Math.min(v.same, v.people), waits = after ? i > 0 && i < same : i > 0;
        return { name: `書く人${i + 1}${after && i < same ? "（同じ範囲）" : ""}`, tasks: [{ name: "キーを混ぜる", ms: 2 }, { name: "錠", kind: "錠待ち", ms: after ? 1.6 : 0.6, after: waits ? [`w${i - 1}`] : [] }, { id: `w${i}`, name: "行を書く", kind: "メモリ待ち", ms: 5 }] };
      }),
      say: after ? "違う範囲の人は、同時に書けます。" : "1人が書いている間、ほかの人は全員待ちます。"
    })
  });

  const each = (n, f) => Array.from({ length: n }, (_, i) => f(i));
  /** 毎回同じ並びになる乱数。 */
  const dice = (seed) => () => { seed = (seed * 1664525 + 1013904223) >>> 0; return seed / 4294967296; };

  add("錠の種類を型で選ぶ", {
    knobs: [{ id: "kind", label: "錠", options: ["錠なし", "表の錠", "範囲の錠", "DB全体の錠"] }, { id: "rows", label: "1区間で扱う行", min: 1, max: 256, value: 16, unit: "行" }],
    sides: ["動かしながら種類を調べる", "型引数で決める"],
    why: "錠の種類は、型引数の決まった値です。機械語に直すとき答えが分かるので、使わない分岐を消せます。消えるのは判定だけです。錠を取る手間は残り、詰まりは錠と行の読み書きに移ります。",
    draw: (v, after) => {
      const locks = [0, 1, v.rows, 1][v.kind];
      const use = [["", "    行を読む();"], ["表の錠を取る();", "    行を読む();"], ["使用中の印を付ける();", "    範囲の錠を取る(); 行を読む(); 範囲の錠を離す();"], ["DB全体の錠を取る();", "    行を読む();"]][v.kind];
      return {
        code: after ? `${use[0] ? `${use[0]}\n` : ""}foreach(行){\n${use[1]}\n}` : "if(同時に使う) 種類に合う錠を取る();\nforeach(行){\n    if(範囲の錠か) 範囲の錠を取る();\n    行を読む();\n    if(範囲の錠か) 範囲の錠を離す();\n}",
        bars: [{ label: "種類を調べる回数", value: after ? 0 : 1 + v.rows * 2, text: `${after ? 0 : 1 + v.rows * 2} 回` }, { label: v.kind === 2 ? "範囲の錠を取る回数" : "錠を取る回数", value: locks, text: `${locks} 回`, kind: "錠待ち" }],
        say: after ? "選んだ種類の処理だけが、機械語に残ります。" : "どの種類でも、行ごとに同じ質問をくり返します。"
      };
    },
    verdict: (v) => v.kind === 2 ? "判定は消えますが、行ごとの錠は消えません。錠を減らすには、別の種類を選びます。" : "行ごとの判定が消えます。行が多い区間ほど、消える回数も増えます。"
  });

  add("錠なしで読み、後で確かめる", {
    knobs: [{ id: "people", label: "同じ範囲を読む人", min: 1, max: 8, value: 4, unit: "人" }, { id: "write", label: "読む間の書き込み", options: ["ない", "ある"] }, { id: "shape", label: "行の長さ", options: ["固定", "可変"] }],
    sides: ["錠を取って読む", "番号で確かめる"],
    why: "読むだけの人も、錠を取るときは同じ数を書き換えます。その数を載せたキャッシュの行が、コアの間を順に回ります。番号を見るだけなら書き換えないので、同時に読めます。書き込みと重なると、読んだ内容を捨てて錠を取り直します。",
    draw: (v, after) => {
      const quick = after && !v.shape, locked = (i, tag) => [{ id: `in${i}`, name: `${tag}数を1増やす`, kind: "メモリ待ち", ms: 1.2, after: [...(i ? [`in${i - 1}`] : []), ...(v.write ? ["write"] : [])] }, { name: "行を読む", ms: 3 }, { id: `out${i}`, name: "数を1減らす", kind: "メモリ待ち", ms: 1.2, after: i ? [`out${i - 1}`] : [] }];
      return {
        lanes: [...(v.write ? [{ name: "書く人", tasks: [{ id: "write", name: "行を書き、番号を進める", ms: 2 }] }] : []), ...each(v.people, (i) => ({ name: `読む人${i + 1}`, tasks: quick ? [{ name: "番号を見る", ms: 0.3 }, { name: "行を読む", ms: 3 }, { name: "番号をもう一度見る", ms: 0.3 }, ...(v.write ? locked(i, "錠を取り直す: ") : [])] : locked(i, "") }))],
        say: !after ? "行は同時に読めても、数の書き換えは1人ずつです。" : v.shape ? "可変長の行は、途中で長さが変わると壊れた場所を読みます。今までどおり錠を取ります。" : v.write ? "2回目の番号が違うので、読んだ内容を捨てます。" : "2回見た番号が同じなので、読んだ内容をそのまま使います。"
      };
    }
  });

  add("読む人の数をコアごとに数える", {
    knobs: [{ id: "people", label: "読む人", min: 1, max: 16, value: 6, unit: "人" }, { id: "cores", label: "コア", min: 1, max: 16, value: 8 }, { id: "writer", label: "書く人", options: ["来ない", "来る"] }],
    sides: ["数える場所が1つ", "コアごとに1つ"],
    why: "1つの数を全員で書き換えると、キャッシュの行がコアの間を往復します。場所をコアごとに128バイト離すと、奪い合いが消えます。代わりに、書く人は全部の場所を見て、0になるのを待ちます。手間は、たまに来る書く人へ移ります。",
    draw: (v, after) => {
      const core = (i) => (after ? i % v.cores : 0), before = (i) => (i >= (after ? v.cores : 1) ? i - (after ? v.cores : 1) : -1);
      const lanes = each(v.people, (i) => ({ name: `読む人${i + 1}`, tasks: [{ id: `in${i}`, name: "数を1増やす", kind: "メモリ待ち", ms: after ? 0.4 : 1.2, after: before(i) >= 0 ? [`in${before(i)}`] : [] }, { name: "行を読む", ms: 3 }, { id: `out${i}`, name: "数を1減らす", kind: "メモリ待ち", ms: after ? 0.4 : 1.2, after: before(i) >= 0 ? [`out${before(i)}`] : [] }] }));
      if (v.writer) lanes.push({ name: "書く人", tasks: [{ name: `数を見る（${after ? v.cores : 1}か所）`, kind: "メモリ待ち", ms: (after ? v.cores : 1) * 0.4, after: each(v.people, (i) => `out${i}`) }, { name: "行を書く", ms: 2 }] });
      const places = Array(after ? v.cores : 1).fill(0);
      for (let i = 0; i < v.people; i++) places[core(i)]++;
      return { lanes, cells: { columns: 16, items: places.map((n) => [String(n), n > 1 ? "waste" : n ? "use" : "off"]) }, say: "マスは、数える場所ごとの読む人の数です。だいだい色のマスは、2人以上が同じ場所を書き換えます。" };
    }
  });

  add("まとめて独占する入口", {
    knobs: [{ id: "rows", label: "1人が書く行", min: 16, max: 4096, value: 4096, log: true, unit: "行" }, { id: "people", label: "同時に書く人", min: 1, max: 8, value: 1, unit: "人" }],
    sides: ["行ごとに範囲の錠", "表全体を1回だけ"],
    why: "範囲の錠は、書く行の数だけ取って離します。最初に表全体を押さえると、その手間が1回になります。ただし、ほかの人は全員待ちます。人が増えると、詰まりは錠の手間から順番待ちへ移ります。",
    draw: (v, after) => ({
      lanes: each(v.people, (i) => ({ name: `書く人${i + 1}`, tasks: after ? [{ name: "ほかの人が出るのを待ち、表全体を押さえる", kind: "錠待ち", ms: 2, after: i ? [`w${i - 1}`] : [] }, { id: `w${i}`, name: `${v.rows}行を書く`, ms: v.rows * 0.08 }] : [{ name: `錠を取って離す（${v.rows}回）`, kind: "錠待ち", ms: v.rows * 0.06 }, { name: `${v.rows}行を書く`, ms: v.rows * 0.08 }] })),
      bars: [{ label: "錠を取る回数の合計", value: after ? v.people : v.people * v.rows, kind: "錠待ち" }],
      say: after ? "BeginExclusive で始めた区間です。" : "錠の手間は、本当は1行ごとに挟まります。図では1つにまとめました。"
    }),
    verdict: (v) => v.people > 1 ? "何人かで書くなら、範囲の錠のほうが向きます。" : ""
  });

  add("待つ間隔を細かくする", {
    knobs: [{ id: "busy", label: "相手が使い終わるまで", min: 1, max: 20, value: 5 }],
    sides: ["粗い間隔で確かめる", "細かく確かめる"],
    why: "相手がすぐ終わるのに長く間を空けると、空いた錠を見逃したまま待ちます。細かく見れば、空いてすぐ入れます。長い待ちでは CPU を使い続けないように、300回で寝て待ちます。そのときは、起こす手間が増えます。",
    draw: (v, after) => {
      const gap = after ? 0.25 : 4, most = after ? 40 : 99, need = Math.ceil(v.busy / gap - 1e-9), looks = Math.min(need, most), slept = need > most;
      return {
        lanes: [{ name: "先に使う人", tasks: [{ id: "busy", name: "表を使う", ms: v.busy }] }, { name: "待つ人", tasks: [...each(looks, (i) => ({ name: `間を空けて、錠を見る（${i + 1}回目）`, kind: "錠待ち", ms: gap })), ...(slept ? [{ name: "寝ていて、起こされる", kind: "錠待ち", ms: 3, after: ["busy"] }] : []), { name: "表を使う", ms: 3 }] }],
        bars: [{ label: "空いてから入るまで", value: slept ? 3 : looks * gap - v.busy, kind: "錠待ち" }, { label: "錠を見る回数", value: looks, text: `${looks} 回` }],
        say: slept ? "見ても空かないので、寝て待ちます。" : after ? "空いた直後に気づきます。" : "間を空けている途中で錠が空いても、次に見るまで気づきません。"
      };
    },
    note: "図では、300回を40回に縮めました。図の数字は目安です。"
  });

  add("返す量がなければ予算の錠を取らない", {
    knobs: [{ id: "people", label: "同時に使う人", min: 1, max: 8, value: 4, unit: "人" }, { id: "back", label: "返す量", options: ["ない", "ある"] }],
    sides: ["毎回、予算へ返す", "返す量があるときだけ"],
    why: "予算の錠は、全部の表と問い合わせで1つです。別々の行を読む人も、区間の終わりにこの錠で並びます。返す量が0なら、錠を取っても何も変わりません。その1回をやめると、並ぶ場所が消えます。",
    draw: (v, after) => {
      const lock = !after || v.back === 1;
      return {
        lanes: each(v.people, (i) => ({ name: `読む人${i + 1}`, tasks: each(2, (r) => [{ name: `行を読む（${r + 1}区間目）`, ms: 2 }, ...(lock ? [{ id: `b${r}-${i}`, name: v.back ? "予算の錠を取り、返す" : "予算の錠を取り、0を返す", kind: "錠待ち", ms: 0.8, after: i ? [`b${r}-${i - 1}`] : r ? [`b0-${v.people - 1}`] : [] }] : [])]).flat() })),
        bars: [{ label: "予算の錠を取る回数", value: lock ? v.people * 2 : 0, kind: "錠待ち" }],
        say: lock ? "行の読み取りは同時でも、予算の錠は1人ずつです。" : "予算に触れずに、次の区間へ進みます。"
      };
    },
    verdict: () => "測った値には、区間ごとの部品を使い回す効果も入っています。"
  });

  add("作業メモリをコアごとに持つ", {
    knobs: [{ id: "people", label: "働き手", min: 1, max: 8, value: 4, unit: "人" }, { id: "room", label: "予算の残り", options: ["足りる", "足りない"] }],
    sides: ["毎回借りて返す", "コアごとに残す"],
    why: "ファイルの行を読む区間は、作業用のメモリを使います。毎回予算から借りて返すと、そのたびに共通の錠で並びます。使い終えた分をコアごとに残せば、次の人は自分のコアの分をすぐ使えます。残した分もメモリなので、足りなくなると集めて返します。",
    draw: (v, after) => {
      const keep = after && !v.room, tasks = (i) => each(3, (r) => {
        const own = keep && r > 0, before = i ? `take${r}-${i - 1}` : r && !own ? `give${r - 1}-${v.people - 1}` : null;
        return [
          own ? { name: "残した分を使う", kind: "割り当て", ms: 0.1 } : { id: `take${r}-${i}`, name: "予算の錠を取り、借りる", kind: "錠待ち", ms: 0.8, after: [before, after && v.room ? "gather" : null].filter(Boolean) },
          { name: "ファイルの行を写して読む", ms: 2 },
          keep ? { name: "コアに残す", kind: "割り当て", ms: 0.1 } : { id: `give${r}-${i}`, name: "予算の錠を取り、返す", kind: "錠待ち", ms: 0.8, after: i ? [`give${r}-${i - 1}`] : [] }
        ];
      }).flat();
      return {
        lanes: [...(after && v.room ? [{ name: "メモリを空ける人", tasks: [{ id: "gather", name: `全部のコアから集める（${v.people}か所）`, kind: "割り当て", ms: v.people * 0.5 }] }] : []), ...each(v.people, (i) => ({ name: `働き手${i + 1}`, tasks: tasks(i) }))],
        boxes: each(v.people, (i) => ({ title: `コア${i + 1}`, chips: keep ? [["作業用", "use"]] : [], empty: "残していない" })),
        say: keep ? "1回目だけ予算から借ります。2回目からは並びません。" : after ? "残した分を先に集めます。その分だけ手間が増えます。" : "1回の区間で、共通の錠を2回取ります。"
      };
    },
    verdict: () => "測った値には、ファイルの行をメモリへ戻す直し方の効果も入っています。"
  });

  add("錠の間はファイルを触らない", {
    knobs: [{ id: "place", label: "読む行の場所", options: ["ファイル", "メモリ"] }, { id: "drive", label: "ドライブ", options: ["SSD", "HDD"] }, { id: "others", label: "同じ範囲を書く人", min: 0, max: 6, value: 3, unit: "人" }, { id: "changed", label: "読む間の変更", options: ["その行は同じ", "その行が動いた"] }],
    sides: ["錠を持ったまま読む", "錠を離して読む"],
    why: "ディスクの待ちは、行を書く時間よりずっと長いです。錠を持ったまま待つと、その長さが全員の待ちになります。場所だけ控えて錠を離せば、待つのは読む人だけです。戻ったら、索引が同じ場所を指すかを確かめます。違っていれば読み直します。",
    draw: (v, after) => {
      const read = v.drive ? 40 : 8, look = { name: "錠を取り、行の場所を見る", ms: 1 };
      if (v.place) return { lanes: [{ name: "読む人", tasks: [look, { id: "free", name: "行を読む", kind: "メモリ待ち", ms: 0.5 }] }, ...each(v.others, (i) => ({ name: `書く人${i + 1}`, tasks: [{ id: `w${i}`, name: "行を書く", ms: 2, after: [i ? `w${i - 1}` : "free"] }] }))], say: "行がメモリにあるので、離す理由がありません。" };
      const tasks = after ? [{ ...look, id: "free" }, { name: "錠を離して、ファイルを読む", kind: "ディスク", ms: read }, { name: "錠を取り直し、場所を確かめる", ms: 1 }, ...(v.changed ? [{ name: "新しい場所を読み直す", kind: "ディスク", ms: read }, { name: "もう一度確かめる", ms: 1 }] : [])] : [look, { name: "錠を持ったまま、ファイルを読む", kind: "ディスク", ms: read }, { id: "free", name: "行を使う", ms: 1 }];
      return { lanes: [{ name: "読む人", tasks }, ...each(v.others, (i) => ({ name: `書く人${i + 1}`, tasks: [{ id: `w${i}`, name: "行を書く", ms: 2, after: [i ? `w${i - 1}` : "free"] }] }))], say: after ? (v.changed ? "場所が変わったので、読んだ内容を捨てます。数回続いたら、表全体を押さえて読みます。" : "読む間も、ほかの人は書けます。") : "ディスクを待つ間、書く人は全員止まります。" };
    },
    verdict: (v) => v.others ? "" : "待たせる相手がいないので、読む人の時間は変わりません。",
    note: "この守り方は、範囲の錠の行の操作だけです。表の錠とDB全体の錠は、区間の終わりまで持ち続けます。図の数字は目安です。"
  });

  add("塊を写す間だけ錠を取る", {
    knobs: [{ id: "blocks", label: "読む塊", min: 1, max: 10, value: 4, unit: "個" }, { id: "writes", label: "途中で来る書き込み", min: 0, max: 12, value: 6, unit: "件" }],
    sides: ["全部読むまで押さえる", "1塊写したら離す"],
    why: "1塊は最大64 KB です。写すだけなら短い時間で済むので、使う前に錠を離せます。書く人は、1塊を写す間だけ待ちます。代わりに、読む側には写す手間が付きます。詰まりは錠の待ちから、読む人の計算へ移ります。",
    draw: (v, after) => {
      const wait = v.writes ? (after ? 1 : v.blocks * 4) : 0;
      return {
        lanes: [{ name: "全件を読む人", tasks: each(v.blocks, (i) => after ? [{ id: `c${i}`, name: `錠を取り、塊${i + 1}を写す`, kind: "メモリ待ち", ms: 1 }, { name: `塊${i + 1}の行を使う`, ms: 4 }] : [{ id: `c${i}`, name: `錠を持ったまま、塊${i + 1}の行を使う`, ms: 4 }]).flat() }, ...(v.writes ? [{ name: "書く人", tasks: each(v.writes, (i) => ({ name: `書き込み${i + 1}`, ms: 1, after: [`c${after ? Math.min(i, v.blocks - 1) : v.blocks - 1}`] })) }] : [])],
        bars: [{ label: "最初の書き込みの待ち", value: wait, kind: "錠待ち" }],
        say: after ? "読む内容は、始めた時点の行です。後から書かれた行は混ざりません。" : "読む人が終わるまで、1件も書けません。"
      };
    },
    verdict: (v, a, b) => v.writes ? `最初の書き込みの待ちは、${a.bars[0].value} から ${b.bars[0].value} になります。` : "書く人がいなければ、写す手間だけが増えます。"
  });

  add("専用なら写さず読む", {
    knobs: [{ id: "blocks", label: "読む塊", min: 1, max: 12, value: 6, unit: "個" }, { id: "file", label: "そのうちファイルにある塊", min: 0, max: 12, value: 0, unit: "個" }, { id: "where", label: "読む場所", options: ["使用区間の中", "使用区間の外"] }],
    sides: ["置き場へ写して読む", "その場で読む"],
    why: "写すのは、読んでいる間に行が変わると困るからです。使用区間が表を押さえていれば、ほかの人は変えられません。写す時間も、写し先のメモリも要りません。詰まりは行の計算だけになります。",
    draw: (v, after) => {
      const live = after && !v.where;
      return {
        lanes: [{ name: "読む人", tasks: each(v.blocks, (i) => [...(i < v.file ? [{ name: `塊${i + 1}をファイルから置き場へ読む`, kind: "ディスク", ms: 5 }] : live ? [] : [{ name: `塊${i + 1}を置き場へ写す`, kind: "メモリ待ち", ms: 1 }]), { name: `塊${i + 1}の行を使う`, ms: 2 }]).flat() }],
        cells: { columns: 12, items: each(v.blocks, (i) => [i < v.file ? "読" : live ? "" : "写", i < v.file ? "now" : live ? "use" : "waste"]) },
        say: v.where && after ? "区間の外では、ほかの人が書けます。安全のために写します。" : live ? "メモリの塊は写しません。ファイルの塊は、どちらも置き場へ読みます。" : "メモリにある塊も、いったん写します。"
      };
    }
  });

  add("区画ごとの並列全件読み", {
    knobs: [{ id: "rows", label: "件数", min: 100, max: 1e6, value: 1e6, log: true, unit: "件" }, { id: "workers", label: "頼む働き手", min: 1, max: 16, value: 4, unit: "人" }, { id: "cpus", label: "使えるコア", min: 1, max: 16, value: 4 }, { id: "room", label: "借りられる置き場", min: 1, max: 16, value: 8, unit: "人分" }],
    sides: ["1人で読む", "区画を分けて読む"],
    why: "行は、ハッシュで64の区画に分かれています。区画どうしは行を共有しないので、待ち合わずに読めます。全員が同じ時点から始め、最後に答えを合わせます。件数が少ないと、始める手間のほうが長くなります。",
    draw: (v, after) => {
      let workers = after ? v.workers : 1;
      while (workers > v.room) workers = Math.floor(workers / 2);
      const owner = (p) => { for (let w = 0; w < workers; w++) if (p < Math.floor(64 * (w + 1) / workers)) return w; return workers - 1; };
      const cost = v.rows / 1e4, share = (w) => (Math.floor(64 * (w + 1) / workers) - Math.floor(64 * w / workers)) / 64;
      return {
        lanes: [{ name: "まとめ役", tasks: [...(workers > 1 ? [{ id: "start", name: "同じ時点から始める", ms: 0.5 + workers * 0.5 }] : []), ...(workers > 1 ? [{ name: "答えを合わせる", ms: workers * 0.2, after: each(workers, (w) => `r${w}`) }] : [])] }, ...each(workers, (w) => ({ name: `働き手${w + 1}`, tasks: [{ id: `r${w}`, name: `${Math.round(share(w) * 64)}区画を読む`, ms: cost * share(w), after: [...(workers > 1 ? ["start"] : []), ...(w >= v.cpus ? [`r${w - v.cpus}`] : [])] }] }))].filter((x) => x.tasks.length),
        cells: { columns: 16, items: each(64, (p) => [String(owner(p) + 1), owner(p) % 2 ? "now" : "use"]) },
        say: !after ? "64区画を、1人が順に読みます。" : workers < v.workers ? `置き場が足りないので、${v.workers}人を半分ずつ減らして${workers}人にしました。` : "マスは区画です。数字は、受け持つ働き手です。"
      };
    }
  });

  add("DB全体の錠1つ", {
    knobs: [{ id: "tables", label: "1区間で使う表", min: 1, max: 4, value: 4 }, { id: "people", label: "同時に書く人", min: 1, max: 4, value: 1, unit: "人" }],
    sides: ["表ごとの錠", "DB全体の錠"],
    why: "表ごとの錠は、使う表の数だけ取ります。DB全体の錠なら1回で済みます。その代わり、別々の表を書く人どうしも待ちます。1人なら錠の手間が減り、複数人なら順番待ちが増えます。",
    draw: (v, after) => {
      const uses = (i) => each(v.tables, (t) => (i + t) % 4), hits = (i) => each(i, (j) => j).filter((j) => after || uses(i).some((t) => uses(j).includes(t)));
      return {
        lanes: each(v.people, (i) => ({ name: `書く人${i + 1}`, tasks: [...each(after ? 1 : v.tables, (k) => ({ name: after ? "DB全体の錠を取る" : `表${uses(i)[k] + 1}の錠を取る`, kind: "錠待ち", ms: 0.5, after: k ? [] : hits(i).map((j) => `w${j}`) })), { id: `w${i}`, name: "行を書く", ms: 4 }] })),
        boxes: each(4, (t) => ({ title: `表${t + 1}`, chips: each(v.people, (i) => i).filter((i) => uses(i).includes(t)).map((i) => [`書く人${i + 1}`, "use"]), empty: "使わない" })),
        say: after ? "どの表を書くときも、同じ錠を取ります。" : "同じ表を使う人だけが待ちます。"
      };
    },
    verdict: () => "多くの表を使う区間で錠の手間が減ることは、まだ測っていません。"
  });

  /** 同じ瞬間に同じ範囲へ当たる割合を、サイコロで数える。 */
  const clash = (people, ranges, hot) => {
    const roll = dice(7), rounds = 4000;
    let waits = 0;
    for (let n = 0; n < rounds; n++) {
      const seen = new Set();
      for (let i = 0; i < people; i++) {
        const row = hot && roll() < 0.9 ? Math.floor(roll() * 1000) : Math.floor(roll() * 1e6), range = Math.floor(((row * 2654435761) >>> 0) / 4294967296 * ranges);
        if (seen.has(range)) waits++;
        seen.add(range);
      }
    }
    return waits / (rounds * people) * 1e4;
  };
  add("範囲の数64", {
    knobs: [{ id: "people", label: "同時に書く人", min: 1, max: 16, value: 4, unit: "人" }, { id: "skew", label: "行の偏り", options: ["ばらばら", "9割が1,000行"] }],
    sides: ["64（見送り）", "4,096（採用）", "65,536（見送り）"],
    why: "範囲が少ないと、違う行でも同じ範囲に当たって待ちます。64ではその待ちがはっきり出たので、採りませんでした。4,096より増やしても、4人では速くなりませんでした。メモリだけが4倍になります。",
    draw: (v, after, side) => {
      const ranges = [64, 4096, 65536][side], waits = clash(v.people, ranges, v.skew === 1), apart = Math.min(16, Math.max(1, Math.floor(16384 / ranges))), bytes = (ranges + 1) * apart * 8;
      return { bars: [{ label: "同じ範囲に当たる回数（1万行あたり）", value: waits, text: `${Math.round(waits * 10) / 10} 回`, kind: "錠待ち" }, { label: "錠のメモリ", value: bytes, text: `${Math.round(bytes / 1024)} KB`, kind: "メモリ待ち" }], say: `錠を${apart * 8}バイトおきに置きます。` };
    },
    verdict: (v) => v.people === 1 ? "1人なら、範囲がいくつでも待ちません。" : "回数は、4,000回サイコロを振って数えた物です。コアがもっと多い計算機では、改めて測る必要があります。"
  });

  add("行ごとの錠", {
    knobs: [{ id: "people", label: "同時に書く人", min: 2, max: 16, value: 4, unit: "人" }, { id: "row", label: "書く行", options: ["全員が別の行", "全員が同じ行"] }, { id: "rows", label: "表の件数", min: 1000, max: 1e7, value: 1e6, log: true, unit: "件" }],
    sides: ["範囲の錠（今）", "行ごとの錠（見送り）"],
    why: "範囲が4,096あると、違う行どうしが当たることはめったにありません。行の錠に替えても、減らせる待ちがほとんど残っていません。同じ行を取り合う待ちは、行の錠でも同じです。錠の数だけが行の数まで増えるので、作っていません。",
    draw: (v, after) => {
      const chance = v.row ? (v.people - 1) / v.people : 1 - (1 - 1 / (after ? Math.max(v.rows, 4096) : 4096)) ** (v.people - 1), locks = after ? v.rows : 4096, own = new Set(each(v.people, (i) => v.row ? 21 : (i * 13 + 5) % 64)), range = (r) => r >> 2, held = new Set([...own].map(range));
      return {
        cells: { columns: 16, items: each(64, (r) => own.has(r) ? ["書", "now"] : !after && held.has(range(r)) ? ["止", "waste"] : ["", ""]) },
        bars: [{ label: "待つ見込み", value: chance * 100, text: `${(chance * 100).toFixed(chance < 0.01 ? 3 : 0)} %`, kind: "錠待ち" }, { label: "錠の数", value: locks, text: `${locks.toLocaleString()} 個`, kind: "メモリ待ち" }],
        say: after ? "書く行だけを止めます。" : "マスは64行だけの小さな表です。4行で1つの範囲なので、となりの行も止まります。"
      };
    },
    verdict: (v) => v.row ? "同じ行なら、どちらの錠でも順番に待ちます。" : "本当の表では、範囲の錠で待つ見込みがもう小さいです。必要になったら測り直して決めます。"
  });

  add("値の範囲を守る錠", {
    knobs: [{ id: "from", label: "読む範囲の始め", min: 0, max: 63, value: 16 }, { id: "wide", label: "読む幅", min: 1, max: 64, value: 12 }, { id: "readers", label: "範囲を押さえている人", min: 1, max: 16, value: 3, unit: "人" }],
    sides: ["表全体を押さえる（今）", "値の範囲を押さえる（見送り）"],
    why: "「16から27まで」を読む間に20が増えると、答えが変わります。これを止める錠です。ハッシュの範囲では、続いたキーがばらばらの範囲に散るので守れません。値の範囲を守るには、押さえた範囲の一覧を持ち、書くたびに全部と比べます。今は作らないと決めました。速さは測っていません。",
    draw: (v, after) => {
      const to = Math.min(63, v.from + v.wide - 1), stopped = after ? to - v.from + 1 : 64;
      return {
        cells: { columns: 16, items: each(64, (k) => [String(k), k >= v.from && k <= to ? "use" : after ? "" : "waste"]) },
        bars: [{ label: "足せないキー", value: stopped, text: `${stopped} / 64`, kind: "錠待ち" }, { label: "書くたびに比べる範囲", value: after ? v.readers : 0, text: `${after ? v.readers : 0} 個` }],
        say: after ? "範囲の外には書けます。代わりに、書く人は毎回一覧を見ます。" : "だいだい色のキーは、読む範囲の外なのに書けません。仕組みは単純です。"
      };
    },
    verdict: () => "確定時に競合を調べる取引では、錠の代わりに、読んだ範囲の変化を確定時に調べます。"
  });

  const wait = [(p, h) => h * p * (p + 1) / 2, (p, h) => h * p + 0.1 * p, (p, h) => h * p + 3 * Math.max(0, p - 1)];
  add("同期の方法の比較(38e)", {
    knobs: [{ id: "people", label: "同じ値を取り合う人", min: 1, max: 16, value: 4, unit: "人" }, { id: "hold", label: "1回の作業", min: 0.05, max: 50, value: 0.5, log: true }],
    sides: ["直接の差し替え", "回って待つ", "知らせてもらう"],
    why: "直接の差し替えは、負けた人が計算をやり直します。回って待つ方法は、待つ間も CPU を使います。知らせてもらう方法は寝て待てますが、起こす手間が付きます。どれがよいかは、人数と作業の長さで変わるはずです。まだ比べていない案です。",
    draw: (v, after, side) => {
      const p = v.people, h = v.hold, burn = [h * p * (p - 1) / 2, h * p * (p - 1) / 2, 0.2 * (p - 1)][side];
      return {
        boxes: [{ title: "1人目", chips: [["作業", "use"]] }, { title: "2人目からの待ち方", chips: p === 1 ? [] : [["値を読む → 計算 → 差し替えに負ける → やり直す", "waste"], ["錠を見る → 少し回る → 錠を見る", "waste"], ["寝る → 起こされる → 作業", "off"]].slice(side, side + 1), empty: "いない" }],
        bars: [{ label: "全員が終わるまで", value: wait[side](p, h) }, { label: "待つ間に使う CPU", value: burn, kind: "錠待ち" }]
      };
    },
    verdict: () => "式で作った目安です。方法はまだ選んでいません。",
    curve: { knob: "hold", x: "1回の作業", y: "全員が終わるまでの目安", from: 0.05, to: 50, log: true, series: [{ name: "直接の差し替え", f: (x, v) => wait[0](v.people, x) }, { name: "回って待つ", f: (x, v) => wait[1](v.people, x) }, { name: "知らせてもらう", f: (x, v) => wait[2](v.people, x) }] }
  });
})();
