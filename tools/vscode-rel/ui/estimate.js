import { 数 } from './dom.js';

// OS の報告と実測の値から、キャッシュの大きさやコアの近さを推定する。描くことはしない。
const KiB = 1024;
const MiB = 1024 * KiB;
export const CPU々 = 線 => 線.topology?.Processors?.split(';') ?? [];
export const 容量 = 線 => Number(線.topology?.CacheSize) || 0;

/** CPU の番号から、コアの区分の名への対応。1種類だけの CPU では空にする。 */
export function コアの区分(今) {
    const 種々 = 今.hardware?.coreKinds ?? [];
    const 段々 = [...new Set(種々.map(種 => 種.efficiencyClass))].sort((左, 右) => 右 - 左);
    const 名 = 段 => 段 === 段々[0] ? '高性能' : 段 === 段々.at(-1) ? '省電力' : '中間';
    return new Map(段々.length < 2 ? [] : 種々.flatMap(種 => 種.processors.map(番号 => [番号, 名(種.efficiencyClass)])));
}
/** 5回以上測った値の確かさ。混んでいた回と、ばらつきの大きい回は「暫定」にする。 */
export const 値の確かさ = (値, 負荷) => !値 || 値.samples < 5 ? '測定不足' : 値.variationPercent <= 20 && typeof 負荷 === 'number' && 負荷 <= 15 ? '確定' : '暫定';

export const 組の鍵 = (一, 二) => [一, 二].sort().join('\n');
/** 測る組の順番。コアごとの代表の組を先にして、短い時間で全体の形が分かるようにする。 */
export function 組の順(線々, 使える) {
    const 許可 = new Set(使える);
    const 核々 = 線々.filter(線 => 線.kind === 'PhysicalCore').map(線 => CPU々(線).filter(番号 => 許可.has(番号))).filter(核 => 核.length > 0);
    const 済み = new Set();
    const 組々 = [];
    const 足す = (一, 二) => {
        const 鍵 = 組の鍵(一, 二);
        if (一 !== 二 && !済み.has(鍵)) {
            済み.add(鍵);
            組々.push([一, 二]);
        }
    };
    const 全部を足す = 番号々 => 番号々.forEach((一, 位置) => 番号々.slice(位置 + 1).forEach(二 => 足す(一, 二)));
    全部を足す(核々.map(核 => 核[0]));
    核々.forEach(全部を足す);
    全部を足す(核々.flat());
    return 組々;
}
/** 隣り合うコアの関係から、輪か格子の形を見つける。どちらでもなければ null。 */
export function 接続の形(隣々) {
    const 距離を測る = 始 => {
        const 距離 = 隣々.map(() => -1);
        const 待ち = [始];
        距離[始] = 0;
        for (const 今 of 待ち) {
            for (const 次 of 隣々[今]) {
                if (距離[次] < 0) {
                    距離[次] = 距離[今] + 1;
                    待ち.push(次);
                }
            }
        }
        return 距離;
    };
    const 距離々 = 隣々.map((_, 番号) => 距離を測る(番号));
    const 角々 = 隣々.flatMap((隣, 番号) => 隣.size === 2 ? [番号] : []);
    if (距離々[0].includes(-1)) {
        return null;
    }
    // 4つの輪は、2×2 の格子と区別できない。
    if (角々.length === 隣々.length) {
        return 角々.length === 4 ? null : 'リング';
    }
    if (角々.length !== 4) {
        return null;
    }
    const 元 = 角々[0];
    for (const 角 of 角々.slice(1)) {
        const 幅 = 距離々[元][角];
        const 位置々 = 隣々.map((_, 番号) => {
            const x = (距離々[元][番号] - 距離々[角][番号] + 幅) / 2;
            return [x, 距離々[元][番号] - x];
        });
        const 高さ = Math.max(...位置々.map(([, y]) => y));
        const 収まる = 位置々.every(([x, y]) => Number.isInteger(x) && x >= 0 && x <= 幅 && y >= 0) && new Set(位置々.map(String)).size === 隣々.length;
        if (収まる && 幅 > 0 && 高さ > 0 && (幅 + 1) * (高さ + 1) === 隣々.length && 隣々.every((隣, 番号) => {
            const [x, y] = 位置々[番号];
            return 隣.size === (x > 0) + (x < 幅) + (y > 0) + (y < 高さ) && [...隣].every(次 => Math.abs(位置々[次][0] - x) + Math.abs(位置々[次][1] - y) === 1);
        })) {
            return `メッシュ ${幅 + 1}×${高さ + 1}`;
        }
    }
    return null;
}
/** 代表のコアの全部の組を測り、往復時間の範囲が重ならない境目から、つながり方を推定する。 */
export function つながりの推定(代表々, 結果) {
    const 全 = 代表々.length * (代表々.length - 1) / 2;
    const 辺々 = [];
    代表々.forEach((一, 左) => 代表々.slice(左 + 1).forEach((二, 差) => {
        const 値 = 結果.get(組の鍵(一, 二));
        if (値?.latencyWindow) {
            const 幅 = 値.roundTripNanoseconds * 値.latencyWindow.batchVariationPercent / 100;
            辺々.push({ 左, 右: 左 + 1 + 差, 下: 値.roundTripNanoseconds - 幅, 上: 値.roundTripNanoseconds + 幅, 参考: 値.latencyWindow.provisional });
        }
    }));
    const 測った組 = `代表の CPU ${数(辺々.length)} / ${数(全)} 組を計測`;
    if (代表々.length < 4) {
        return '判定できません（コアが4つ以上必要です）';
    }
    辺々.sort((一, 二) => 一.下 - 二.下);
    const 隣々 = 代表々.map(() => new Set());
    const 候補 = new Set();
    let 上 = 0;
    辺々.slice(0, -1).forEach((辺, 番号) => {
        隣々[辺.左].add(辺.右);
        隣々[辺.右].add(辺.左);
        上 = Math.max(上, 辺.上);
        if (上 < 辺々[番号 + 1].下 && 番号 + 1 >= 代表々.length && 隣々.every(隣 => 隣.size >= 2 && 隣.size <= 4)) {
            const 形 = 接続の形(隣々);
            形 && 候補.add(形);
        }
    });
    if (候補.size === 0) {
        return `判定保留（${測った組}）`;
    }
    const 弱い = 辺々.length < 全 || 候補.size > 1 || 辺々.some(辺 => 辺.参考);
    return `${弱い ? '暫定' : '確定'}: ${[...候補].join('・')}（${測った組}）`;
}

export const 切りのよい大きさ = (値, 比) => Math.max(4096, Math.floor(値 * 比 / 100 / 4096) * 4096);
/** 1つの測り方の点から、読む時間が急に増える区間を探す。点々は { 比, trial, bytes, 値, 参考, 詳細 }。 */
function キャッシュの境目(点々, trial, 命令か) {
    const 安定 = 点々.filter(点 => 点.trial === trial && !点.参考 && 点.値 > 0);
    const 有効 = new Map(安定.filter(点 => !点.詳細).map(点 => [点.比, 点]));
    const [手前, 前, 後, 奥] = [50, 80, 120, 160].map(比 => 有効.get(比));
    if (!手前 || !前 || !後 || !奥) {
        return null;
    }
    // OS の容量は測る範囲を決めるだけに使う。中央の区間で最も大きく変わったときだけ、境目とみなす。
    const 倍率 = 後.値 / 前.値;
    const 下限 = 命令か ? 1.08 : 1.12;
    if (倍率 < 下限 || 倍率 <= 前.値 / 手前.値 || 倍率 <= 奥.値 / 後.値 || 奥.値 < 後.値 * 0.9) {
        return null;
    }
    let [下, 上] = [前, 後];
    const [近い前, 近い後] = [有効.get(90), 有効.get(110)];
    if (近い前 && 近い後 && 近い前.bytes < 近い後.bytes && 近い後.値 >= 近い前.値 * 下限 && 近い前.値 <= 前.値 * Math.sqrt(倍率) && 近い後.値 >= 後.値 / Math.sqrt(倍率)) {
        [下, 上] = [近い前, 近い後];
    }
    for (const 点 of 安定.filter(点 => 点.詳細 && 点.bytes > 下.bytes && 点.bytes < 上.bytes)) {
        if (点.bytes > 下.bytes && 点.bytes < 上.bytes) {
            点.値 < Math.sqrt(下.値 * 上.値) ? 下 = 点 : 上 = 点;
        }
    }
    return { 下: 下.bytes, 上: 上.bytes };
}
/** はっきりした境目が無いとき、2つの測り方の両方で遅くなった区間を、暫定の候補にする。 */
function 粗い候補(点々, 上の比, 下限) {
    const 組々 = [0, 1].map(trial => [80, 上の比].map(比 => 点々.find(点 => 点.trial === trial && !点.詳細 && 点.比 === 比 && 点.値 > 0)));
    if (組々.some(([前, 後]) => !前 || !後 || 後.値 / 前.値 < 1.05)) {
        return null;
    }
    const 平均 = Math.sqrt(組々.reduce((積, [前, 後]) => 積 * 後.値 / 前.値, 1));
    return 平均 >= 下限 ? { 下: 組々[0][0].bytes, 上: 組々[0][1].bytes } : null;
}
/** OS の容量の近くでは速さが変わらず、その手前か奥だけで2つの測り方とも大きく遅くなった区間。OS の報告と違う大きさの候補になる。 */
function 外れた境目(点々) {
    const 値 = (trial, 比) => 点々.find(点 => 点.trial === trial && !点.詳細 && !点.参考 && 点.比 === 比 && 点.値 > 0);
    for (const [下の比, 上の比] of [[50, 80], [120, 160]]) {
        const 組々 = [0, 1].map(trial => [下の比, 上の比, 80, 120].map(比 => 値(trial, 比)));
        if (組々.every(([下, 上, 前, 後]) => 下 && 上 && 前 && 後 && 上.値 / 下.値 >= 1.3 && 後.値 / 前.値 < 1.05)) {
            return { 下: 組々[0][0].bytes, 上: 組々[0][1].bytes };
        }
    }
    return null;
}
/** 実測から、キャッシュとして速く使える大きさの範囲を推定する。2つの測り方で一致したときだけ「確定」とする。 */
export function 有効容量(点々, 名) {
    const 命令か = 名 === 'L1 命令';
    const [一, 二] = [0, 1].map(trial => キャッシュの境目(点々, trial, 命令か));
    if (一 && 二) {
        const 重なり = { 下: Math.max(一.下, 二.下), 上: Math.min(一.上, 二.上) };
        return 重なり.下 < 重なり.上 ? { ...重なり, 確度: '確定' } : { 下: Math.min(一.下, 二.下), 上: Math.max(一.上, 二.上), 確度: '暫定' };
    }
    const 候補 = 一 ?? 二 ?? 粗い候補(点々, 120, 命令か ? 1.08 : 1.12) ?? (名.startsWith('L3 ') ? 粗い候補(点々, 160, 1.15) : null) ?? 外れた境目(点々);
    return 候補 && { ...候補, 確度: '暫定' };
}
/** キャッシュの種類。同じ大きさでも、高性能と省電力のコアのキャッシュは分けて推定する。 */
export const キャッシュの種 = (線, 区分) => [線.label, 容量(線), 区分.get(CPU々(線)[0]) ?? ''].join('\n');
/** 順番に測る点。種類と大きさが同じキャッシュは、代表の1つで容量を調べる。コアごとの速さは、容量の半分で測る。 */
export function キャッシュの点々(線々, 使える, 区分 = new Map()) {
    const 許可 = new Set(使える);
    const 核々 = 線々.filter(線 => 線.kind === 'PhysicalCore').map(線 => ({ 核: 線.label, processor: CPU々(線).find(番号 => 許可.has(番号)) })).filter(核 => 核.processor);
    const [先, 後] = [[], []];
    const 済み = new Set();
    for (const 線 of 線々.filter(線 => 線.kind === 'SharedCache').sort((左, 右) => 左.label.localeCompare(右.label))) {
        const 命令か = 線.label === 'L1 命令';
        const 中 = 核々.filter(核 => CPU々(線).includes(核.processor));
        if (中.length === 0 || 容量(線) < 16 * KiB || 容量(線) > (命令か ? 160 * KiB : 80 * MiB)) {
            continue;
        }
        const 点 = (核, 比, trial, 詳細 = false) => ({ ...核, 種: キャッシュの種(線, 区分), 名: 線.label, 比, trial, 詳細, bytes: 切りのよい大きさ(容量(線), 比), instructions: 命令か });
        const 代表か = !済み.has(キャッシュの種(線, 区分));
        済み.add(キャッシュの種(線, 区分));
        if (代表か) {
            先.push(...[0, 1].flatMap(trial => (容量(線) >= 32 * KiB ? [50, 80, 90, 110, 120, 160] : [50, 80, 120, 160]).map(比 => 点(中[0], 比, trial))));
        }
        後.push(...中.slice(代表か ? 1 : 0).map(核 => 点(核, 50, 0)));
    }
    return [...先, ...後];
}

const 近さの比 = 1.3;
/**
 * 往復が速いコアの組を、コアの区分ごとに推定する。区分の違うコアどうしは比べない。
 * 組の中はどの組み合わせも速く、組の間はどの組み合わせも遅いときだけ分ける。
 */
export function 近い組の推定(代表々, 結果, 区分 = new Map()) {
    return [...new Set(代表々.map(番号 => 区分.get(番号) ?? ''))].map(種 => {
        const 番号々 = 代表々.filter(番号 => (区分.get(番号) ?? '') === 種);
        const 辺々 = 番号々.flatMap((一, 左) => 番号々.slice(左 + 1).map(二 => ({ 一, 二, 測: 結果.get(組の鍵(一, 二)) }))).filter(({ 測 }) => 測?.latencyWindow)
            .map(({ 一, 二, 測 }) => {
                const 幅 = 測.roundTripNanoseconds * 測.latencyWindow.batchVariationPercent / 100;
                return { 一, 二, 値: 測.roundTripNanoseconds, 下: 測.roundTripNanoseconds - 幅, 上: 測.roundTripNanoseconds + 幅, 参考: 測.latencyWindow.provisional };
            }).sort((左, 右) => 左.値 - 右.値);
        const 全 = 番号々.length * (番号々.length - 1) / 2;
        const 答え = (確度, 組々, 理由 = '') => ({ 区分: 種, 番号々, 済み: 辺々.length, 全, 確度, 組々, 理由 });
        if (番号々.length < 2) {
            return 答え('対象外', null, '比べる相手のコアがありません。');
        }
        if (辺々.length < 全) {
            return 答え('測定不足', null, 'まだ測っていない組があります。');
        }
        const 弱い = 辺々.some(辺 => 辺.参考);
        if (辺々.at(-1).値 < 辺々[0].値 * 近さの比) {
            return 答え(弱い ? '暫定' : '確定', [番号々]);
        }
        const 分けた = 辺々.slice(0, -1).map((辺, 位置) => ({ 位置, 比: 辺々[位置 + 1].値 / 辺.値 })).filter(({ 比 }) => 比 >= 近さの比).sort((左, 右) => 右.比 - 左.比);
        for (const { 位置 } of 分けた) {
            const 近い = 辺々.slice(0, 位置 + 1);
            const 属す = new Map(番号々.map(番号 => [番号, 番号]));
            近い.forEach(({ 一, 二 }) => {
                const [残す, 変える] = [属す.get(一), 属す.get(二)];
                属す.forEach((組, 番号) => 組 === 変える && 属す.set(番号, 残す));
            });
            const 組々 = [...new Set(属す.values())].map(組 => 番号々.filter(番号 => 属す.get(番号) === 組));
            // 近い組み合わせの数が合わなければ、組の中に遅い組み合わせが混ざっている。
            if (組々.reduce((計, 組) => 計 + 組.length * (組.length - 1) / 2, 0) === 近い.length) {
                const 離れた = Math.max(...近い.map(辺 => 辺.上)) < Math.min(...辺々.slice(位置 + 1).map(辺 => 辺.下));
                return 答え(弱い || !離れた ? '暫定' : '確定', 組々);
            }
        }
        return 答え('測定不足', null, '往復の時間に、はっきりした境目がありません。');
    });
}
