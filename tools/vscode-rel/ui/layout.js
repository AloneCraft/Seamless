/**
 * 向きのある図の配置。入力から出力へ左から右に段を分け、線の交わりが減る順に並べる。
 * 節々は { id, 幅, 高さ }、辺々は { from, to }。輪になっている辺は、段を決めるときだけ除く。
 */
export function 層に配置(節々, 辺々, { 横間 = 48, 縦間 = 18 } = {}) {
    const 知っている = new Map(節々.map(節 => [節.id, 節]));
    const 線 = 辺々.filter(辺 => 知っている.has(辺.from) && 知っている.has(辺.to) && 辺.from !== 辺.to);
    const 先 = new Map(節々.map(節 => [節.id, []]));
    線.forEach(辺 => 先.get(辺.from).push(辺.to));
    const 状態 = new Map();
    const 順 = [];
    // 深い式でも止まらないよう、再帰を使わずにたどる。
    for (const { id: 根 } of 節々) {
        const 積み = 状態.has(根) ? [] : [[根, 0]];
        while (積み.length > 0) {
            const 上 = 積み.at(-1);
            const [今, 位置] = 上;
            状態.set(今, 1);
            const 次 = 先.get(今)[位置];
            上[1]++;
            if (次 === undefined) {
                状態.set(今, 2);
                順.push(今);
                積み.pop();
            } else if (!状態.has(次)) {
                積み.push([次, 0]);
            }
        }
    }
    const 位 = new Map(順.reverse().map((id, 番号) => [id, 番号]));
    const 前向き = 線.filter(辺 => 位.get(辺.from) < 位.get(辺.to));
    const 段 = new Map(節々.map(節 => [節.id, 0]));
    const 出る = new Map(節々.map(節 => [節.id, []]));
    const 入る = new Map(節々.map(節 => [節.id, []]));
    前向き.forEach(辺 => { 出る.get(辺.from).push(辺.to); 入る.get(辺.to).push(辺.from); });
    for (const id of 順) {
        出る.get(id).forEach(次 => 段.set(次, Math.max(段.get(次), 段.get(id) + 1)));
    }
    // 入力だけの節は、使われる段の1つ手前へ寄せる。
    for (const id of [...順].reverse()) {
        if (入る.get(id).length === 0 && 出る.get(id).length > 0) {
            段.set(id, Math.min(...出る.get(id).map(次 => 段.get(次))) - 1);
        }
    }
    const 列々 = [];
    順.forEach(id => (列々[段.get(id)] ??= []).push(id));
    for (let 回 = 0; 回 < 6; 回++) {
        const 相手 = 回 % 2 === 0 ? 入る : 出る;
        const 番号 = new Map(列々.flatMap(列 => 列.map((id, 位置) => [id, 位置])));
        for (const 列 of 列々) {
            const 重み = new Map(列.map(id => [id, 相手.get(id).length === 0 ? 番号.get(id) : 相手.get(id).reduce((計, 別) => 計 + 番号.get(別), 0) / 相手.get(id).length]));
            列.sort((左, 右) => 重み.get(左) - 重み.get(右));
        }
    }
    const 高さ々 = 列々.map(列 => 列.reduce((計, id) => 計 + 知っている.get(id).高さ + 縦間, -縦間));
    const 高さ = Math.max(0, ...高さ々);
    const 置き場 = new Map();
    let x = 0;
    列々.forEach((列, 番号) => {
        let y = (高さ - 高さ々[番号]) / 2;
        const 幅 = Math.max(...列.map(id => 知っている.get(id).幅));
        for (const id of 列) {
            置き場.set(id, { x, y });
            y += 知っている.get(id).高さ + 縦間;
        }
        x += 幅 + 横間;
    });
    return { 置き場, 線, 幅: Math.max(0, x - 横間), 高さ };
}
/** 出力した時刻の並びから、時刻 t までに出た件数を求める。並びは昇順。 */
export function までの件数(時刻々, t) {
    let 下 = 0;
    let 上 = 時刻々.length;
    while (下 < 上) {
        const 中 = (下 + 上) >> 1;
        if (時刻々[中] <= t) {
            下 = 中 + 1;
        } else {
            上 = 中;
        }
    }
    return 下;
}
export function 中央値(値々) {
    const 並び = [...値々].sort((左, 右) => 左 - 右);
    return 並び.length === 0 ? null : (並び[(並び.length - 1) >> 1] + 並び[並び.length >> 1]) / 2;
}
/** .NET の TimeSpan（[日.]時:分:秒[.小数]）をミリ秒にする。 */
export function ミリ秒(文) {
    const 組 = /^(-)?(?:(\d+)\.)?(\d+):(\d+):(\d+(?:\.\d+)?)$/.exec(文 ?? '');
    return 組 ? (組[1] ? -1 : 1) * (((Number(組[2] ?? 0) * 24 + Number(組[3])) * 60 + Number(組[4])) * 60 + Number(組[5])) * 1000 : null;
}
