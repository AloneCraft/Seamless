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
const 近い = (左, 右, 間) => 左.x < 右.x + 右.幅 + 間 && 右.x < 左.x + 左.幅 + 間 && 左.y < 右.y + 右.高さ + 間 && 右.y < 左.y + 左.高さ + 間;
/**
 * 関係図の表の置き場所。箱々は { id, 幅, 高さ }、辺々は { from, to }。
 * 決まった にある表は動かさず、残りをそれと重ならない所へ置く。高くなりすぎる段は分け、線のない表は下に折り返して並べる。
 */
export function 表を置く(箱々, 辺々, 決まった = new Map(), { 横間 = 90, 縦間 = 30 } = {}) {
    const 広さ = 箱々.reduce((計, 箱) => 計 + (箱.幅 + 横間) * (箱.高さ + 縦間), 0);
    const [横の目安, 縦の目安] = [Math.max(900, Math.sqrt(広さ * 16 / 9)), Math.max(600, Math.sqrt(広さ * 9 / 16))];
    const 知っている = new Set(箱々.map(箱 => 箱.id));
    const つながる = new Set(辺々.filter(辺 => 辺.from !== 辺.to && 知っている.has(辺.from) && 知っている.has(辺.to)).flatMap(辺 => [辺.from, 辺.to]));
    const つながる箱 = 箱々.filter(箱 => つながる.has(箱.id));
    const { 置き場: 段の場 } = 層に配置(つながる箱, 辺々, { 横間, 縦間 });
    const 段々 = new Map();
    つながる箱.sort((左, 右) => 段の場.get(左.id).x - 段の場.get(右.id).x || 段の場.get(左.id).y - 段の場.get(右.id).y)
        .forEach(箱 => 段々.set(段の場.get(箱.id).x, [...段々.get(段の場.get(箱.id).x) ?? [], 箱]));
    const 列々 = [];
    for (const 段 of 段々.values()) {
        let 列 = null;
        for (const 箱 of 段) {
            if (!列 || 列.高さ + 縦間 + 箱.高さ > 縦の目安) {
                列 = { 箱々: [], 高さ: -縦間 };
                列々.push(列);
            }
            列.箱々.push(箱);
            列.高さ += 縦間 + 箱.高さ;
        }
    }
    const 余白 = 24;
    const 自動 = new Map();
    const 高さ = Math.max(0, ...列々.map(列 => 列.高さ));
    let x = 0;
    for (const 列 of 列々) {
        let y = Math.round((高さ - 列.高さ) / 2);
        for (const 箱 of 列.箱々) {
            自動.set(箱.id, { x: x + 余白, y: y + 余白 });
            y += 箱.高さ + 縦間;
        }
        x += Math.max(...列.箱々.map(箱 => 箱.幅)) + 横間;
    }
    const 折り返し = Math.max(横の目安, x - 横間);
    let 所 = { x: 0, y: 列々.length > 0 ? 高さ + 縦間 * 2 : 0 };
    let 行の高さ = 0;
    for (const 箱 of 箱々.filter(箱 => !つながる.has(箱.id))) {
        if (所.x > 0 && 所.x + 箱.幅 > 折り返し) {
            所 = { x: 0, y: 所.y + 行の高さ + 縦間 };
            行の高さ = 0;
        }
        自動.set(箱.id, { x: 所.x + 余白, y: 所.y + 余白 });
        行の高さ = Math.max(行の高さ, 箱.高さ);
        所 = { x: 所.x + 箱.幅 + 横間, y: 所.y };
    }
    const 結果 = new Map();
    const 置いた = [];
    const 置く = (箱, 場) => { 結果.set(箱.id, { x: 場.x, y: 場.y }); 置いた.push({ ...箱, x: 場.x, y: 場.y }); };
    箱々.filter(箱 => 決まった.has(箱.id)).forEach(箱 => 置く(箱, 決まった.get(箱.id)));
    for (const 箱 of 箱々.filter(箱 => !決まった.has(箱.id))) {
        const 候補 = { ...箱, ...自動.get(箱.id) };
        for (let 邪魔; (邪魔 = 置いた.find(別 => 近い(別, 候補, 縦間)));) {
            候補.y = 邪魔.y + 邪魔.高さ + 縦間;
        }
        置く(箱, 候補);
    }
    return 結果;
}
const 離れ = 16;
const 横切る = (箱, [x1, y1], [x2, y2], 余白) => Math.max(x1, x2) > 箱.x - 余白 && Math.min(x1, x2) < 箱.x + 箱.幅 + 余白 && Math.max(y1, y2) > 箱.y - 余白 && Math.min(y1, y2) < 箱.y + 箱.高さ + 余白;
/**
 * 折れ線が横切る箱を数える関数を作る。両端の箱は、辺に触れるだけなら数えない。上限 を超えたら、そこで数えるのをやめる。
 * 同じ縦の位置・横の位置の線は何度も試すので、そこに掛かる箱を覚えておく。
 */
export function 横切る数え方(箱々) {
    const [縦の箱, 横の箱] = [new Map(), new Map()];
    const 掛かる = (覚え, 値, 始, 幅) => {
        if (!覚え.has(値)) {
            覚え.set(値, [...箱々].filter(([, 箱]) => 値 > 箱[始] - 5 && 値 < 箱[始] + 箱[幅] + 5));
        }
        return 覚え.get(値);
    };
    return (点々, 元, 先, 上限 = Infinity) => {
        let 数 = 0;
        for (let 番号 = 1; 番号 < 点々.length; 番号++) {
            const [前, 今] = [点々[番号 - 1], 点々[番号]];
            for (const [id, 箱] of 前[0] === 今[0] ? 掛かる(縦の箱, 今[0], 'x', '幅') : 掛かる(横の箱, 今[1], 'y', '高さ')) {
                if (横切る(箱, 前, 今, id === 元 || id === 先 ? 0 : 5) && ++数 > 上限) {
                    return 数;
                }
            }
        }
        return 数;
    };
}
/**
 * 表の間に、縦と横だけの線を通す。箱々は id から { x, y, 幅, 高さ } への Map、辺々は { 元, 先, 元の縦, 先の縦 }。
 * ほかの表を避け、すでに通した線(済み)と同じ道は少しずらす。返り値は、辺ごとの点の並び。
 */
export function 線を通す(箱々, 辺々, 済み = []) {
    const [縦道, 横道] = [[], []];
    // 両端の横線は表の列に付くのでずらせない。間の線だけを見る。
    const 覚える = 点々 => 点々.slice(1, -2).forEach(([x1, y1], 番号) => {
        const [x2, y2] = 点々[番号 + 2];
        (番号 % 2 === 0 ? 縦道 : 横道).push(番号 % 2 === 0 ? [x1, Math.min(y1, y2), Math.max(y1, y2)] : [y1, Math.min(x1, x2), Math.max(x1, x2)]);
    });
    済み.forEach(覚える);
    const 同じ道 = (道々, 位置, 始, 終) => 道々.some(([別, 小, 大]) => Math.abs(別 - 位置) < 5 && Math.min(始, 終) < 大 && Math.max(始, 終) > 小);
    const 横切る数 = 横切る数え方(箱々);
    // 並んだ表は同じ端を持つので、同じ候補は1度だけ試す。
    const 横々 = [...new Set([...箱々.values()].flatMap(箱 => [箱.x - 離れ, 箱.x + 箱.幅 + 離れ]))];
    const 縦々 = [...new Set([...箱々.values()].flatMap(箱 => [箱.y - 14, 箱.y + 箱.高さ + 14]))];
    return 辺々.map(({ 元, 先, 元の縦, 先の縦 }) => {
        const [子, 親] = [箱々.get(元), 箱々.get(先)];
        const y1 = 元の縦;
        const y2 = 先の縦 + (元 === 先 && 元の縦 === 先の縦 ? 7 : 0);
        let 最良 = { 値: Infinity, 数: Infinity, 点々: null };
        const 測る = 点々 => 点々.reduce((計, 点, 番号) => 番号 === 0 ? 0 : 計 + Math.abs(点[0] - 点々[番号 - 1][0]) + Math.abs(点[1] - 点々[番号 - 1][1]), 点々.length * 20);
        // 短い順に試し、何も横切らない道が見つかったらやめる。
        const 試す = 道々 => 道々.filter(点々 => 点々.every(([x, y]) => x >= 4 && y >= 4)).map(点々 => ({ 点々, 長さ: 測る(点々) })).sort((左, 右) => 左.長さ - 右.長さ).some(({ 点々, 長さ }) => {
            const 数 = 長さ < 最良.値 ? 横切る数(点々, 元, 先, 最良.数) : Infinity;
            if (長さ + 数 * 100000 < 最良.値) {
                最良 = { 値: 長さ + 数 * 100000, 数, 点々 };
            }
            return 最良.数 === 0;
        });
        // 出る側と入る側の組ごとに、縦線を置ける範囲を決める。
        const 組々 = [[true, false], [false, true], [true, true], [false, false]].map(([元右, 先右]) => {
            const [x1, x2] = [子.x + (元右 ? 子.幅 : 0), 親.x + (先右 ? 親.幅 : 0)];
            const 間 = 元右 ? x2 - x1 : x1 - x2;
            const 余り = Math.min(離れ, 間 / 2);
            const 範囲 = 元右 && 先右 ? [Math.max(x1, x2) + 離れ, Infinity] : !元右 && !先右 ? [-Infinity, Math.min(x1, x2) - 離れ]
                : 間 >= 12 ? [Math.min(x1, x2) + 余り, Math.max(x1, x2) - 余り] : null;
            return { x1, x2, 範囲, 脇1: x1 + (元右 ? 離れ : -離れ), 脇2: x2 + (先右 ? 離れ : -離れ) };
        });
        const 曲がる = ({ x1, x2 }, X) => [[x1, y1], [X, y1], [X, y2], [x2, y2]];
        const 曲がれる = 組々.filter(組 => 組.範囲);
        試す(曲がれる.flatMap(組 => {
            const [小, 大] = 組.範囲;
            return (Number.isFinite(小) && Number.isFinite(大) ? [Math.round((小 + 大) / 2), 小, 大] : [Number.isFinite(小) ? 小 : 大]).map(X => 曲がる(組, X));
        }));
        if (最良.数 > 0) {
            試す(曲がれる.flatMap(組 => 横々.filter(X => X >= 組.範囲[0] && X <= 組.範囲[1]).map(X => 曲がる(組, X))));
        }
        if (最良.数 > 0) {
            試す(組々.flatMap(({ x1, x2, 脇1, 脇2 }) => 縦々.map(Y => [[x1, y1], [脇1, y1], [脇1, Y], [脇2, Y], [脇2, y2], [x2, y2]])));
        }
        // ほかの線と同じ道に重なる区間を、表を新しく横切らない範囲でずらす。
        const 点々 = (最良.点々 ?? 曲がる({ x1: 子.x + 子.幅, x2: 親.x + 親.幅 }, Math.max(子.x + 子.幅, 親.x + 親.幅) + 離れ)).map(点 => [...点]);
        const 上限 = 横切る数(点々, 元, 先);
        for (let 番号 = 1; 番号 < 点々.length - 2; 番号++) {
            const 向き = 番号 % 2 === 1 ? 0 : 1;
            const [始, 終] = [点々[番号], 点々[番号 + 1]];
            const もと = 始[向き];
            const ずらす = 値 => { 始[向き] = 値; 終[向き] = 値; };
            const よい = [0, 6, -6, 12, -12, 18, -18, 24, -24].find(幅 => {
                ずらす(もと + 幅);
                // 端の表から出る短い線は、向きが変わらない長さを残す。
                const 端が残る = (番号 !== 1 || (点々[1][0] - 点々[0][0]) * (もと - 点々[0][0]) > 0 && Math.abs(点々[1][0] - 点々[0][0]) >= 9) &&
                    (番号 !== 点々.length - 3 || 向き !== 0 || (点々.at(-2)[0] - 点々.at(-1)[0]) * (もと - 点々.at(-1)[0]) > 0 && Math.abs(点々.at(-2)[0] - 点々.at(-1)[0]) >= 9);
                return 端が残る && もと + 幅 >= 4 && !同じ道(向き === 0 ? 縦道 : 横道, もと + 幅, 始[1 - 向き], 終[1 - 向き]) && 横切る数(点々, 元, 先, 上限) <= 上限;
            });
            ずらす(もと + (よい ?? 0));
        }
        覚える(点々);
        return 点々;
    });
}
/** 折れ線を、角を丸めた path の文字にする。 */
export function 道の文字(点々, 丸み = 6) {
    const 角々 = 点々.filter(([x, y], 番号) => 番号 === 0 || x !== 点々[番号 - 1][0] || y !== 点々[番号 - 1][1])
        .filter(([x, y], 番号, 全部) => 番号 === 0 || 番号 === 全部.length - 1 || !(全部[番号 - 1][0] === x && x === 全部[番号 + 1][0] || 全部[番号 - 1][1] === y && y === 全部[番号 + 1][1]));
    const 手前 = (角, 相手, 長さ) => [0, 1].map(軸 => 角[軸] + Math.sign(相手[軸] - 角[軸]) * 長さ).join(' ');
    return 角々.map((角, 番号) => {
        if (番号 === 0 || 番号 === 角々.length - 1) {
            return (番号 === 0 ? 'M' : 'L') + 角.join(' ');
        }
        const [前, 次] = [角々[番号 - 1], 角々[番号 + 1]];
        const 長さ = Math.min(丸み, ...[前, 次].map(相手 => (Math.abs(相手[0] - 角[0]) + Math.abs(相手[1] - 角[1])) / 2));
        return `L${手前(角, 前, 長さ)}Q${角.join(' ')} ${手前(角, 次, 長さ)}`;
    }).join('');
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
/** 量を線の太さにする。量が分からない線は細くする。 */
export const 太さ = (値, 最大) => 値 > 0 && 最大 > 0 ? 2 + 7 * 値 / 最大 : 1.5;
/**
 * 長い操作の残り時間(秒)の見込み。出せないときは null。
 * Server の OperationProgress.EstimateRemaining と同じ式で、時刻は Server が記録を読んだ At との差だけを使う。
 */
export function 残り秒({ At, at = At, steps }) {
    const 秒 = (始, 終) => (Date.parse(終) - Date.parse(始)) / 1000;
    const 速さ = new Map();
    for (const 工程 of steps) {
        if (工程.startedAt && 工程.unitName && 工程.doneUnits > 0) {
            const 経過 = 秒(工程.startedAt, 工程.finishedAt ?? at);
            経過 >= 0.5 && 速さ.set(工程.unitName, 工程.doneUnits / 経過);
        }
    }
    const 済み = steps.filter(工程 => 工程.startedAt && 工程.finishedAt);
    const 基 = 済み.some(工程 => 工程.heavy) ? 済み.filter(工程 => 工程.heavy) : 済み;
    const 平均 = 基.length > 0 ? 基.reduce((和, 工程) => 和 + 秒(工程.startedAt, 工程.finishedAt), 0) / 基.length : null;
    let 残り = 0;
    for (const 工程 of steps.filter(工程 => !工程.finishedAt)) {
        const 率 = 速さ.get(工程.unitName);
        if (工程.startedAt) {
            if (!(工程.totalUnits > 0 && 工程.doneUnits > 0 && 率 > 0)) {
                return null;
            }
            残り += Math.max(0, 工程.totalUnits - 工程.doneUnits) / 率;
        } else if (工程.totalUnits > 0 && 率 > 0) {
            残り += 工程.totalUnits / 率;
        } else if (平均 !== null) {
            残り += 平均;
        } else {
            return null;
        }
    }
    return 残り;
}
