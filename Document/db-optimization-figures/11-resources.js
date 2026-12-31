// 実行資源・配置・通信の図。
(() => {
  "use strict";
  const { add, film, growth } = window.OptimizationFigures;
  const each = (n, f) => Array.from({ length: n }, (_, i) => f(i));
  const pow2 = (n) => { let size = 16; while (size < n) size *= 2; return size; };
  const drive = { id: "drive", label: "ドライブ", options: ["SSD", "HDD"] };

  add("CPU の枠を全体で共有", {
    knobs: [{ id: "queries", label: "同時の問い合わせ", min: 1, max: 8, value: 4, unit: "件" }, { id: "workers", label: "1件の働き手", min: 1, max: 8, value: 4, unit: "人" }, { id: "cpus", label: "コア", min: 1, max: 8, value: 4 }],
    sides: ["問い合わせごとに働き手を出す", "全体でコアの数まで"],
    why: "コアの数より多く動かしても、計算は速くなりません。交代のたびに、覚えていた場所やキャッシュを入れ替える手間が増えます。全体で枠を1つにすれば、枠を取った仕事が最後まで続けて動きます。詰まりは、コアの数だけになります。",
    draw: (v, after) => {
      const jobs = each(v.queries * v.workers, (i) => ({ query: i % v.queries, n: i })), active = after ? Math.min(jobs.length, v.cpus) : jobs.length, crowded = active > v.cpus;
      return {
        lanes: each(Math.min(v.cpus, jobs.length), (c) => {
          const own = jobs.filter((j) => j.n % v.cpus === c), slice = crowded ? 2 : 1;
          return { name: `コア${c + 1}`, tasks: each(slice, (s) => own.map((j) => [...(crowded ? [{ name: "働き手を交代する", kind: "その他", ms: 0.4 }] : []), { name: `問い合わせ${j.query + 1}の仕事${slice > 1 ? `（${s + 1}/2）` : ""}`, ms: 4 / slice }])).flat(2) };
        }),
        bars: [{ label: "同時に動く働き手", value: active, text: `${active} 人` }],
        say: crowded ? `${v.cpus}コアに${active}人います。細かく交代しながら進みます。` : after ? "枠がない仕事は、始める前に待ちます。" : "働き手がコアの数までなので、交代は起きません。"
      };
    }
  });

  add("読み書きの待ち中は枠を返す", {
    knobs: [{ id: "others", label: "計算だけの仕事", min: 0, max: 6, value: 3, unit: "件" }, { id: "calc", label: "その計算の長さ", min: 1, max: 20, value: 4 }, drive],
    sides: ["枠を持ったまま待つ", "待つ間は枠を返す"],
    why: "ディスクを待つ人は、CPU を使っていません。それでも枠を持っていると、計算できる人が始められません。待つ間だけ枠を返せば、待ち時間に別の計算が入ります。読み終えた人は枠を取り直すので、混んでいるとそこで待つことがあります。",
    draw: (v, after) => {
      const read = v.drive ? 40 : 10, during = after ? Math.min(v.others, Math.ceil(read / v.calc)) : 0;
      return {
        lanes: [{ name: "ファイルを読む仕事", tasks: [{ id: "a", name: "計算する", ms: 2 }, { name: after ? "枠を返して、ファイルを待つ" : "枠を持ったまま、ファイルを待つ", kind: "ディスク", ms: read }, { id: "b", name: "枠を取り直して計算する", ms: 3, after: during ? [`o${during - 1}`] : [] }] }, ...each(v.others, (i) => ({ name: `計算だけの仕事${i + 1}`, tasks: [{ id: `o${i}`, name: "計算する", ms: v.calc, after: [i < during ? (i ? `o${i - 1}` : "a") : i === during ? "b" : `o${i - 1}`] }] }))],
        say: "図の枠は1つです。" + (after ? "ディスクの待ちに、ほかの計算が重なります。" : "ディスクの待ちが終わるまで、ほかの計算は始まりません。")
      };
    },
    verdict: (v) => v.others ? "" : "ほかに計算する仕事がなければ、返しても変わりません。"
  });

  add("階層の予算", {
    knobs: [{ id: "queries", label: "問い合わせ", min: 1, max: 8, value: 4, unit: "件" }, { id: "need", label: "1件が使いたい量", min: 5, max: 80, value: 35, unit: "MB" }, { id: "limit", label: "1件の上限", min: 5, max: 100, value: 40, unit: "MB" }],
    sides: ["残りを見ずに使う", "全体と1件の上限を先に見る"],
    why: "使う前に、自分の上限と全体の上限の両方から予約します。どちらかが足りなければ、その場で断ります。断られた問い合わせは、ファイルへ逃がすか、小さく分けます。速くするためではなく、途中で全員が倒れないための仕組みです。",
    draw: (v, after) => {
      let used = 0;
      const asks = each(v.queries, () => { const ok = !after || v.need <= v.limit && used + v.need <= 100; if (ok) used += v.need; return ok; }), over = Math.max(0, used - 100);
      return {
        boxes: [{ title: "全体の上限 100 MB", chips: [[`使用 ${used} MB`, over ? "waste" : "use"]], on: true }, ...asks.map((ok, i) => ({ title: `問い合わせ${i + 1}`, chips: [[ok ? `${v.need} MB を使う` : "断られた: 分けるか、ファイルへ", ok ? "use" : "off"]] }))],
        bars: [{ label: "全体の上限を超えた量", value: over, text: `${over} MB`, kind: "割り当て" }, { label: "先に断られた問い合わせ", value: asks.filter((x) => !x).length, text: `${asks.filter((x) => !x).length} 件`, kind: "その他" }],
        say: after ? "予約が通った分だけを割り当てます。" : over ? "足りないことが、使っている途中で分かります。" : "合計が上限に収まるので、困りません。"
      };
    },
    verdict: (v) => v.queries * v.need <= 100 && v.need <= v.limit ? "余裕があるときは、差がありません。" : "上限を守る代わりに、断られた分は別の方法で進めます。"
  });

  add("配列の伸ばし方を選ぶ", {
    knobs: [{ id: "items", label: "本当の件数", min: 10, max: 100000, value: 50000, log: true, unit: "件" }, { id: "guess", label: "件数の見積もり", min: 10, max: 100000, value: 50000, log: true, unit: "件" }],
    sides: ["2倍ずつ", "見積もり", "固定（1,024）"],
    why: "2倍ずつ伸ばすと、伸ばすたびに今までの行を写します。件数が分かっていれば、初めから必要な大きさを取れます。見積もりが小さすぎれば写す回数が戻り、大きすぎればメモリが余ります。固定は写しませんが、入り切らないと先へ進めません。",
    intro: ["行を集める配列の、最初の大きさと伸ばし方を比べます。一杯になると大きい配列を作り、いままでの行を写します。"],
    marks: [["free", "空いている所"], ["used", "入れた値"], ["new", "写した値"], ["moving", "写し終えたら捨てる、前の配列"]],
    draw: (v, after, side) => {
      const items = Math.round(v.items), guess = Math.round(v.guess), fixed = side === 2;
      let room = fixed ? 1024 : 16, copied = 0;
      const sizes = [room];
      // 1件ずつ足したときと同じ順に伸ばす。あふれる件数で、次の大きさを決める。
      while (!fixed && room < items) { const need = room + 1; if (side === 0 || sizes.length > 1 || guess <= room) copied += room; room = pow2(side === 1 ? Math.max(need, guess) : Math.max(need, room * 2)); sizes.push(room); }
      if (side === 1 && sizes.length === 1 && guess > room) { room = pow2(guess); sizes.push(room); }
      const missing = Math.max(0, items - room), most = Math.max(1024, pow2(items), pow2(guess), pow2(items) * 2);
      // 見積もりが16件より大きければ、行を入れる前に、見積もりの大きさで取る
      return {
        places: growth(side === 1 && guess > 16 ? sizes.slice(1) : sizes, items, most),
        bars: [{ label: "写し直した件数", value: copied, text: `${copied.toLocaleString()} 件`, kind: "メモリ待ち" }, { label: "使わない場所", value: Math.max(0, room - items), text: `${Math.max(0, room - items).toLocaleString()} 件分`, kind: "割り当て" }, { label: "入らない件数", value: missing, text: `${missing.toLocaleString()} 件`, kind: "その他" }]
      };
    },
    verdict: (v, a, b) => b.bars[0].value > 0 ? "見積もりが小さかったので、途中から2倍ずつと同じ伸ばし方になります。" : b.bars[1].value > a.bars[1].value ? "写し直しはありません。見積もりが大きすぎて、余りが増えました。" : "見積もりが合えば、写し直しが消えます。"
  });

  add("メモリに対応づけた一時ファイル", {
    knobs: [{ id: "reads", label: "行を探す回数", min: 10, max: 2000, value: 1000, log: true, unit: "回" }, { id: "pages", label: "ファイルの大きさ", min: 4, max: 256, value: 32, unit: "ページ" }, { id: "room", label: "OS が覚えられる量", min: 4, max: 256, value: 64, unit: "ページ" }],
    sides: ["毎回、読む命令を出す", "メモリに対応づける"],
    why: "ばらばらの場所を少しずつ読むと、中身が OS のメモリにあっても、毎回 OS を呼んで写します。対応づけると、2回目からは普通のメモリとして読めます。OS のメモリに載らない大きさでは、どちらもディスクを待ちます。詰まりはそこへ移ります。",
    intro: ["一時ファイルの行を、ばらばらの順で探します。一度読んだページは、OS がメモリに覚えています。1マスが1ページです。"],
    marks: [["free", "OS のメモリにないページ"], ["used", "OS が覚えているページ"], ["new", "いまディスクから読んだページ"]],
    draw: (v, after) => {
      const reads = Math.round(v.reads), run = film(), pick = [];
      let seed = 11, disk = 0;
      for (let i = 0; i < reads; i++) { seed = (seed * 1664525 + 1013904223) >>> 0; pick.push(Math.floor(seed / 4294967296 * v.pages)); }
      const cache = new Map(), step = (page) => { const hit = cache.delete(page); if (!hit && cache.size >= v.room) cache.delete(cache.keys().next().value); cache.set(page, 1); return hit; };
      pick.forEach((page, i) => {
        const hit = step(page), cells = new Uint8Array(v.pages);
        if (!hit) disk++;
        for (const p of cache.keys()) cells[p] = 1;
        if (!hit) cells[page] = 2;
        run.step((hit ? 0 : 50 + (after ? 2 : 0)) + (after ? 0.1 : 1.5), () => ({ groups: [cells], say: `${i + 1}回目。${hit ? (after ? "覚えているページを、そのまま読みました。" : "覚えているページを、OS を呼んで写しました。") : "ディスクから読みました。"}` }), hit ? 0 : 1);
      });
      return {
        places: run.places(["ファイルのページ"], [v.pages], 32, "ディスクを待った所"),
        bars: [{ label: "OS を呼ぶ回数", value: after ? disk : reads, text: `${after ? disk : reads} 回`, kind: "その他" }, { label: "ディスクから読むページ", value: disk, text: `${disk} 回`, kind: "ディスク" }, { label: "時間の目安", value: disk * 50 + (after ? disk * 2 + reads * 0.1 : reads * 1.5), kind: disk * 50 > reads * 1.5 ? "ディスク" : "計算" }],
        say: after ? "まだ載っていないページに触れたときだけ、OS が読みます。" : "行を1つ読むたびに、OS を呼びます。"
      };
    },
    verdict: (v, a, b) => b.bars[1].value > b.bars[0].value * 0.9 && a.bars[1].value > a.bars[0].value * 0.3 ? "ディスクの待ちが大半なので、減らした呼び出しは目立ちません。" : "OS を呼ぶ手間が減ります。"
  });

  add("退避ファイルの引き渡し(D16)", {
    knobs: [{ id: "size", label: "1段が書いて読む量", min: 1, max: 100, value: 4, unit: "MB" }, { id: "place", label: "次の段の置き場", options: ["同じフォルダー", "別のフォルダー"] }],
    sides: ["段ごとに作って消す", "空にして渡す"],
    why: "2つの結果をつなぐ問い合わせでは、左の段が終わってから右の段が始まります。左の一時ファイルは、もう読みません。消す代わりに空にして渡せば、作る作業と消す作業が1回ずつ減ります。渡すのは空のファイルで、中身は使い回しません。書く量も同じです。",
    draw: (v, after) => {
      const work = v.size * 0.5, reuse = after && !v.place, stage = (t) => ({ name: `${t}の段が書いて読む`, kind: "ディスク", ms: work });
      return {
        lanes: [{ name: "直列の段", tasks: [{ name: "ファイルを作る", kind: "ディスク", ms: 0.4 }, stage("左"), ...(after ? [{ name: "空にする", kind: "ディスク", ms: 0.1 }] : [{ name: "ファイルを消す", kind: "ディスク", ms: 0.4 }]), ...(reuse ? [] : [{ name: "ファイルを作る", kind: "ディスク", ms: 0.4 }]), stage("右"), { name: "ファイルを消す", kind: "ディスク", ms: 0.4 }, ...(after && !reuse ? [{ name: "渡せなかったファイルを消す", kind: "ディスク", ms: 0.4 }] : [])] }],
        bars: [{ label: "作るファイル", value: reuse ? 1 : 2, text: `${reuse ? 1 : 2} 個`, kind: "ディスク" }],
        say: reuse ? "右の段は、同じファイルの先頭から書きます。" : after ? "フォルダーが違うので使えません。最後に消します。" : "段ごとに、作る作業と消す作業があります。"
      };
    },
    verdict: () => "減る個数は確かめました。本当の時間の差は未確認です。"
  });

  add("同じ物理ディスクかを見分ける", {
    knobs: [{ id: "device", label: "D: と F: の正体", options: ["同じディスク", "別々のディスク"] }, { ...drive, value: 1 }, { id: "parts", label: "写す量", min: 1, max: 12, value: 6, unit: "塊ずつ" }],
    sides: ["ドライブ文字だけを見る", "本当のディスクを調べる"],
    why: "文字が違っても、同じディスクを分けただけのことがあります。そこへ2つの写しを同時に流すと、HDD では頭が行き来し、順に行うより遅くなります。装置の番号を調べれば、本当に別のときだけ同時にできます。調べても、1台のディスクの速さは変わりません。",
    draw: (v, after) => {
      const read = v.drive ? 4 : 1, seek = v.drive ? 8 : 0, piece = (t, i) => ({ name: `${t} の塊${i + 1}`, kind: "ディスク", ms: read }), move = { name: "頭を動かす", kind: "ディスク", ms: seek };
      const lanes = v.device ? ["D:", "F:"].map((t) => ({ name: `${t} のディスク`, tasks: each(v.parts, (i) => piece(t, i)) })) : [{ name: "D: と F: のディスク", tasks: after ? [...each(v.parts, (i) => piece("D:", i)), ...(seek ? [move] : []), ...each(v.parts, (i) => piece("F:", i))] : each(v.parts, (i) => [...(seek && i ? [move] : []), piece("D:", i), ...(seek ? [move] : []), piece("F:", i)]).flat() }];
      return { lanes, say: v.device ? "本当に別なので、どちらも同時に写します。" : after ? "同じ装置だと分かったので、1つずつ写します。" : "文字が違うので、同時に写し始めます。" };
    },
    verdict: (v) => v.device ? "" : v.drive ? "同時をやめるほうが速い例です。" : "SSD には頭の移動がないので、順番を変えても合計は同じです。"
  });

  add("表ごとの保存先指定(34a)", {
    knobs: [{ id: "tables", label: "一緒に読む表", min: 1, max: 4, value: 2 }, { id: "device", label: "指定した先", options: ["別のディスク", "同じディスク"] }, { id: "calc", label: "1組の計算", min: 1, max: 20, value: 2 }],
    sides: ["全部の表を1つのディスクに", "表ごとに分ける"],
    why: "結合では、いくつもの表を同時に読みます。1つのディスクに集めると、読み取りが1列に並びます。別のディスクに分けると、表ごとに同時に読めます。詰まりは、いちばん読む量の多い表か、計算へ移ります。保存先は、表を初めて公開するときだけ選べます。",
    draw: (v, after) => {
      const split = after && !v.device, rounds = 4, read = (t, r, first) => ({ id: `r${t}-${r}`, name: `表${t + 1}の塊${r + 1}を読む`, kind: "ディスク", ms: 5, after: first ?? [] });
      const calc = { name: "結合する計算", tasks: each(rounds, (r) => ({ name: `${r + 1}組目を結合する`, ms: v.calc, after: each(v.tables, (t) => `r${t}-${r}`) })) };
      return {
        lanes: [...(split ? each(v.tables, (t) => ({ name: `ディスク${t + 1}（表${t + 1}）`, tasks: each(rounds, (r) => read(t, r)) })) : [{ name: "1つのディスク", tasks: each(rounds, (r) => each(v.tables, (t) => read(t, r))).flat() }]), calc],
        say: split ? "それぞれのディスクが、自分の表だけを読みます。" : after ? "フォルダーを分けても、同じ装置なら1列に並びます。" : "表の数だけ、読み取りが並びます。"
      };
    }
  });

  add("移行を並列に写す", {
    knobs: [{ id: "tables", label: "写す表", min: 1, max: 12, value: 6 }, { id: "disks", label: "表を置いたディスク", min: 1, max: 4, value: 3, unit: "台" }, { id: "slots", label: "CPU の枠", min: 1, max: 8, value: 4 }, { id: "known", label: "ディスクの番号", options: ["分かる", "分からない"] }],
    sides: ["1つずつ写す", "別のディスクの表を同時に写す"],
    why: "同時に写すのは、使うディスクが重ならない表だけです。同じディスクの表は、並べても1台の速さを分け合うだけです。CPU の枠とディスクの数の、小さいほうで人数が決まります。1組が全部終わってから次へ進むので、遅い表が次の詰まりになります。",
    draw: (v, after) => {
      const jobs = each(v.tables, (i) => ({ n: i, disk: i % v.disks, ms: 4 + i * 3 % 5 })), groups = [], left = [...jobs];
      while (left.length) {
        const group = [left.shift()], busy = new Set([group[0].disk]);
        if (after && !v.known) for (let i = 0; i < left.length && group.length < v.slots;) { if (busy.has(left[i].disk)) i++; else { busy.add(left[i].disk); group.push(...left.splice(i, 1)); } }
        groups.push(group);
      }
      return {
        lanes: each(Math.min(v.disks, v.tables), (d) => ({ name: `ディスク${d + 1}`, tasks: groups.flatMap((g, at) => g.filter((j) => j.disk === d).map((j) => ({ id: `t${j.n}`, name: `表${j.n + 1}を写す（${at + 1}組目）`, kind: "ディスク", ms: j.ms, after: at ? groups[at - 1].map((x) => `t${x.n}`) : [] }))) })),
        say: !after ? "空いているディスクがあっても、使いません。" : v.known ? "番号が分からない表は、重なるかもしれないので1つずつ写します。" : `${groups.length}組に分けて写します。`
      };
    }
  });

  add("受信した本文を写さず解析", {
    knobs: [{ id: "size", label: "本文", min: 1, max: 1024, value: 32, log: true, unit: "KB" }, { id: "count", label: "同時の要求", min: 1, max: 64, value: 8, unit: "件" }],
    sides: ["毎回、配列へ写す", "届いた領域を借りて読む"],
    why: "届いた本文は、もう通信のメモリにあります。全部そろっていれば、返す前にその場で解析できます。写す時間と、写し先のメモリが消えます。大きい本文は、読み取りの区切りに分かれて届きます。持ったまま続きを待つと通信が止まるので、そのときは写します。",
    draw: (v, after) => {
      const kb = Math.round(v.size), copy = !after || kb > 64, copied = copy ? kb * v.count : 0, room = copy ? pow2(kb * 1024) / 1024 * v.count : 0, cells = Math.min(128, Math.ceil(kb / 4));
      return {
        cells: { columns: 16, items: each(cells, () => copy ? ["写", "waste"] : ["借", "use"]) },
        bars: [{ label: "写す量", value: copied, text: `${copied.toLocaleString()} KB`, kind: "メモリ待ち" }, { label: "写し先のメモリ", value: room, text: `${room.toLocaleString()} KB`, kind: "割り当て" }],
        say: !after ? "届いた形に関係なく、写してから読みます。" : copy ? "一度にそろわないので、写しながら続きを受け取ります。" : "解析が終わってから、領域を返します。"
      };
    },
    verdict: (v) => v.size > 64 ? "図では、64 KB を超えると分かれて届くことにしました。この大きさでは差がありません。" : "写す量が0になります。",
    note: "マスは4 KBごとで、128個まで表示します。通信の区切りの目安は64 KB ですが、分かれ方は届き方でも変わります。"
  });

  add("見出しと本文を1回で送る", {
    knobs: [{ id: "body", label: "本文", min: 10, max: 100000, value: 200, log: true, unit: "B" }, { id: "count", label: "応答", min: 1, max: 6, value: 3, unit: "件" }],
    sides: ["見出しと本文を別々に送る", "書いてから1回で送る"],
    why: "送るたびに、OS を呼び、荷物を1つ作り、相手を起こします。見出しは5バイトしかないので、別に送ると手間ばかりです。同じ置き場に書いてから送れば、1回で済みます。本文が大きいと、詰まりは運ぶ量に移り、差は小さくなります。",
    draw: (v, after) => {
      const body = Math.round(v.body), packets = (bytes) => Math.ceil(bytes / 1460), sends = after ? [["見出しと本文", body + 5]] : [["見出し", 5], ["本文", body]];
      const all = each(v.count, (n) => sends.map(([what, bytes], i) => ({ key: `${n}-${i}`, what: `応答${n + 1}の${what}`, bytes }))).flat(), total = all.reduce((sum, s) => sum + packets(s.bytes), 0);
      return {
        lanes: [{ name: "サーバー", tasks: all.map((s) => ({ id: `s${s.key}`, name: `${s.what}を OS に渡す`, ms: 0.5 })) }, { name: "通信", tasks: all.map((s) => ({ id: `n${s.key}`, name: `${s.what}（${packets(s.bytes)}個の荷物）`, kind: "通信", ms: packets(s.bytes) * 0.3, after: [`s${s.key}`] })) }, { name: "相手", tasks: all.map((s) => ({ name: `起きて、${s.what}を読む`, ms: 0.5, after: [`n${s.key}`] })) }],
        bars: [{ label: "送り出し", value: all.length, text: `${all.length} 回`, kind: "通信" }, { label: "荷物", value: total, text: `${total} 個`, kind: "通信" }]
      };
    }
  });

  add("接続の使い回し", {
    knobs: [{ id: "count", label: "続けて送る要求", min: 1, max: 10, value: 4, unit: "回" }, { id: "rtt", label: "往復の時間", min: 0, max: 100, value: 20 }, { id: "work", label: "1回の処理", min: 1, max: 500, value: 5, log: true }],
    sides: ["毎回つなぐ", "返してまた使う"],
    why: "つなぐだけで、通信の往復と、暗号の鍵を作る計算が要ります。短い要求では、本来の処理より長くなります。終わった接続を閉じずに返せば、この手間は最初の1回だけです。処理が長くなると、詰まりは処理へ移り、差は縮みます。",
    draw: (v, after) => ({
      lanes: [{ name: "呼ぶ側", tasks: each(v.count, (i) => [...(!after || !i ? [{ name: "接続する（往復1回）", kind: "通信", ms: v.rtt }, { name: "鍵を作り、本人を確かめる（往復1回）", kind: "通信", ms: v.rtt + 3 }] : []), { name: `要求${i + 1}の往復`, kind: "通信", ms: v.rtt }, { name: `要求${i + 1}の処理`, ms: v.work }]).flat() }],
      bars: [{ label: "作る接続", value: after ? 1 : v.count, text: `${after ? 1 : v.count} 本`, kind: "通信" }],
      say: after ? "取引や結果の読み取りが終わってから返します。壊れた接続は使いません。" : "同じ相手に、同じあいさつをくり返します。"
    }),
    verdict: (v) => v.count === 1 ? "1回だけなら、使い回す相手がありません。" : "",
    note: "標準では、同時に16本まで貸します。空きがなければ128人まで、5秒まで待ちます。図の数字は目安です。"
  });

  add("結果を少しずつ受け取る", {
    knobs: [{ id: "parts", label: "結果の塊", min: 1, max: 16, value: 8, unit: "個" }, { id: "use", label: "1塊を使う時間", min: 1, max: 20, value: 4 }, { id: "net", label: "1塊を送る時間", min: 1, max: 20, value: 3 }],
    sides: ["全部そろえてから使う", "届いた分から使う"],
    why: "作る、送る、使うは、別々の場所で進みます。全部そろうのを待つと、この3つが順番になります。届いた分から使えば重なり、手元に置く行も少なくて済みます。全体の時間は、3つの中でいちばん遅いものに近づきます。読めるのは1回だけです。",
    draw: (v, after) => {
      const last = v.parts - 1;
      return {
        lanes: [{ name: "サーバー", tasks: each(v.parts, (i) => ({ id: `m${i}`, name: `塊${i + 1}を作る`, ms: 2 })) }, { name: "通信", tasks: each(v.parts, (i) => ({ id: `n${i}`, name: `塊${i + 1}を送る`, kind: "通信", ms: v.net, after: [`m${after ? i : last}`] })) }, { name: "使う側", tasks: each(v.parts, (i) => ({ name: `塊${i + 1}を使う`, ms: v.use, after: [`n${after ? i : last}`] })) }],
        bars: [{ label: "最初の行を使えるまで", value: after ? 2 + v.net : v.parts * (2 + v.net), kind: "通信" }, { label: "全部を手元に置く量", value: after ? 0 : v.parts, text: after ? "持たない" : `${v.parts} 塊`, kind: "割り当て" }]
      };
    },
    verdict: (v) => v.parts === 1 ? "1塊に収まる結果なら、重ねる物がありません。" : ""
  });

  add("受け取った結果をファイルへ逃がす", {
    knobs: [{ id: "size", label: "結果", min: 1, max: 200, value: 60, unit: "MB" }, { id: "times", label: "読む回数", min: 1, max: 6, value: 3, unit: "回" }, { id: "room", label: "メモリに置く上限", min: 1, max: 200, value: 16, unit: "MB" }],
    sides: ["読むたびに問い合わせる", "手元に残して読み直す"],
    why: "少しずつ受け取る結果は、1回しか読めません。もう一度読むには、問い合わせと通信をやり直します。手元に残せば、2回目からは自分のメモリかファイルを読むだけです。上限を超えるとファイルへ移すので、大きい結果でもメモリは増え続けません。1回しか読まないなら、残す手間が余分です。",
    draw: (v, after) => {
      const spilled = v.size > v.room, ask = [{ name: "問い合わせを実行する", ms: 5 + v.size * 0.1 }, { name: "結果を受け取る", kind: "通信", ms: v.size * 0.3 }], use = { name: "行を使う", ms: v.size * 0.05 };
      return {
        lanes: [{ name: "使う側", tasks: after ? [...ask, { name: spilled ? "一時ファイルへ書く" : "メモリに残す", kind: spilled ? "ディスク" : "割り当て", ms: v.size * (spilled ? 0.1 : 0.02) }, ...each(v.times, (i) => [{ name: `${i + 1}回目: ${spilled ? "ファイル" : "メモリ"}から読む`, kind: spilled ? "ディスク" : "メモリ待ち", ms: v.size * (spilled ? 0.05 : 0.01) }, use]).flat()] : each(v.times, () => [...ask, use]).flat() }],
        bars: [{ label: "手元のメモリ", value: after ? (spilled ? 0.0625 : v.size) : 0, text: !after ? "残さない" : spilled ? "64 KB の窓口だけ" : `${v.size} MB`, kind: "割り当て" }],
        say: after ? "受け取り終えた後で、届いた順に読み直します。" : "2回目の答えは、途中で変わっているかもしれません。"
      };
    }
  });

  add("送受信と接続の上限", {
    knobs: [{ id: "count", label: "同時に届く要求", min: 1, max: 100, value: 24, unit: "件" }, { id: "size", label: "1件の本文", min: 1, max: 16, value: 5, unit: "MB" }, { id: "limit", label: "共有の枠", min: 16, max: 256, value: 64, unit: "MB" }],
    sides: ["上限なし", "共有の枠で抑える"],
    why: "途中まで届いた本文は、メモリに置いて続きを待ちます。1件が小さくても、大勢が同時に送れば全体のメモリを使い切ります。メモリを借りる前に、共有の枠から取ります。取れない要求は、待たせずに断ります。1件を速くはしません。受け付けた要求を守ります。",
    draw: (v, after) => {
      const take = 2 ** Math.ceil(Math.log2(v.size)), accepted = after ? Math.min(v.count, Math.floor(v.limit / take)) : v.count, used = accepted * take;
      return {
        cells: { columns: 20, items: each(v.count, (i) => i < accepted ? ["受", !after && (i + 1) * take > v.limit ? "waste" : "use"] : ["断", "off"]) },
        bars: [{ label: "本文に使うメモリ", value: used, text: `${used} MB`, kind: "割り当て" }, { label: "断った要求", value: v.count - accepted, text: `${v.count - accepted} 件`, kind: "通信" }],
        say: after ? `借りる配列は${take} MB 単位なので、その大きさで数えます。` : used > v.limit ? "だいだい色のマスは、枠を超えて受けた要求です。" : "いまの量なら、枠に収まります。"
      };
    },
    verdict: (v, a, b) => b.bars[1].value ? "使うメモリは枠で止まります。断られた側は、後で送り直します。" : "枠に収まる間は、差がありません。",
    note: "接続の数、送る途中の量、暗号の確立にも、別の上限を付けられます。初めから上限なしの項目もあります。"
  });

  add("編集画面の1字ごとの往復をなくす", {
    knobs: [{ id: "keys", label: "続けて打つ字", min: 1, max: 24, value: 16, unit: "字" }, { id: "rtt", label: "通信の往復", min: 0, max: 300, value: 150, unit: "ms" }],
    sides: ["1字ごとに送る", "まとめて送る"],
    unit: "ms（目安）",
    why: "1字ごとに送ると、遅い回線では返事の列ができます。色付けと表示を手元のブラウザーで行えば、打つ人は返事を待ちません。打つ手が250ミリ秒止まったら送り、続けて打つ間も1秒以内に送ります。番号が古い返事は使わないので、後から打った字も消えません。",
    draw: (v, after) => {
      const type = 120, server = 10, trip = v.rtt + server, sends = [];
      if (!after) for (let i = 0; i < v.keys; i++) sends.push({ name: `${i + 1}字目を送って返事を待つ`, kind: "通信", ms: trip, after: [`k${i}`] });
      else {
        for (let i = 7; i < v.keys - 1; i += 8) sends.push({ name: `${i + 1}字目までを送る`, kind: "通信", ms: trip, after: [`k${i}`] });
        sends.push({ name: "手が止まるのを待つ", kind: "その他", ms: 250, after: [`k${v.keys - 1}`] }, { name: "残りを送る", kind: "通信", ms: trip });
      }
      const trips = sends.filter((x) => x.kind === "通信").length, shown = after ? 0 : Math.max(trip, (trip - type) * (v.keys - 1) + trip);
      return {
        lanes: [{ name: "打つ人", tasks: each(v.keys, (i) => ({ id: `k${i}`, name: `${i + 1}字目を打つ`, kind: "その他", ms: type })) }, { name: "通信", tasks: sends }],
        bars: [{ label: "往復", value: trips, text: `${trips} 回`, kind: "通信" }, { label: "最後の字の表示が遅れる時間", value: shown, text: `${Math.round(shown)} ms`, kind: "通信" }],
        say: after ? "字はすぐ手元に出ます。送るのは後です。" : "返事を受けて画面を直すので、字が遅れて出ます。"
      };
    },
    verdict: () => "全体の時間は、サーバーへ届き終わるまでです。打つ人が感じるのは、最後の字の遅れです。"
  });
})();
