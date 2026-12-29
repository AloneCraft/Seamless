import { 要素, 図形, ボタン, 入れ替え, 作業欄, 確認, 日時, 数, 大きさ } from '../dom.js';
import { 一覧 } from '../grid.js';
import { 図, 折れ線 } from '../graph.js';
import { 中央値 } from '../layout.js';
import { 固定の判断, 保存先の中身, 欠測の状態, 診断を文に } from '../words.js';
import { 小数, 説明 } from './plan.js';

const KiB = 1024;
const MiB = 1024 * KiB;
const 組の上限 = 28;
const 影響の上限 = 180000;
const CPU々 = 線 => 線.topology?.Processors?.split(';') ?? [];
const 含む = (外, 内) => 内.every(番号 => 外.has(番号));
const 容量 = 線 => Number(線.topology?.CacheSize) || 0;
const 割合 = 値 => 値 === null || 値 === undefined ? '' : Math.round(値 * 1000) / 10;
const 項目の表 = 行々 => 一覧([{ 名: '項目', 値: ([項目]) => 項目 }, { 名: '値', 値: ([, 値]) => 値 }], 行々.filter(([, 値]) => 値 !== null && 値 !== undefined && 値 !== ''));
const 折り = (題, 中身, 開く = false) => 要素('details', { open: 開く }, 要素('summary', {}, 題), 中身);
const 待つ = (ミリ秒, 中止) => new Promise(次 => {
    const 時計 = setTimeout(次, ミリ秒);
    中止.addEventListener('abort', () => { clearTimeout(時計); 次(); }, { once: true });
});

/**
 * キャッシュの共有関係から、外側ほど広く共有する入れ子を作る。
 * 名を付ける(線) は枠に出す文、確かか(線) は枠を実線にするかを返す。釦 は論理 CPU から押しボタンへの対応。
 */
function CPUの図(線々, 選ばれた, 選ぶ, 名を付ける, 確かか) {
    const 核 = 線々.filter(線 => 線.kind === 'PhysicalCore');
    const 囲み = 線々.filter(線 => 線.kind === 'SharedCache').map(線 => ({ 線, 番号: new Set(CPU々(線)) })).filter(({ 番号 }) => 番号.size > 0)
        .sort((左, 右) => 右.番号.size - 左.番号.size || 右.線.label.localeCompare(左.線.label));
    const 根 = { 子: [], 番号: null };
    const 釦 = new Map();
    for (const 項目 of 囲み) {
        let 親 = 根;
        for (let 次; (次 = 親.子.find(子 => 含む(子.番号, [...項目.番号])));) {
            親 = 次;
        }
        const 名 = 名を付ける(項目.線);
        // 同じ CPU が使うキャッシュは、1つの枠にまとめる。
        if (親.番号?.size === 項目.番号.size) {
            親.名 += '・' + 名;
            親.確か &&= 確かか(項目.線);
        } else {
            親.子.push({ 番号: 項目.番号, 名, 確か: 確かか(項目.線), 子: [] });
        }
    }
    const 押す = 番号 => {
        const 物 = 要素('button.控えめ', { type: 'button', 'aria-pressed': String(選ばれた.includes(番号)), title: '論理 CPU ' + 番号, onclick: () => 選ぶ(番号) }, 番号);
        釦.set(番号, 物);
        return 物;
    };
    const 核の箱 = 線 => 要素('div.囲み', {}, 要素('span', {}, 線.label), CPU々(線).map(押す));
    const 箱 = 節 => {
        const 残り = 核.filter(線 => 含む(節.番号, CPU々(線)) && !節.子.some(子 => 含む(子.番号, CPU々(線))));
        return 要素('div.囲み' + (節.確か ? '' : '.未確認'), {}, 要素('span', {}, 節.名), 節.子.map(箱), 残り.map(核の箱));
    };
    const 外 = 核.filter(線 => !根.子.some(子 => 含む(子.番号, CPU々(線))));
    return { 場所: 要素('div.CPU図', {}, 根.子.map(箱), 外.map(核の箱)), 釦 };
}

const 組の鍵 = (一, 二) => [一, 二].sort().join('\n');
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
    return `${弱い ? '暫定' : '推定'}: ${[...候補].join('・')}（${測った組}）`;
}

const 切りのよい大きさ = (値, 比) => Math.max(4096, Math.floor(値 * 比 / 100 / 4096) * 4096);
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
/** 実測から、キャッシュとして速く使える大きさの範囲を推定する。2つの測り方で一致したときだけ「推定」とする。 */
export function 有効容量(点々, 名) {
    const 命令か = 名 === 'L1 命令';
    const [一, 二] = [0, 1].map(trial => キャッシュの境目(点々, trial, 命令か));
    if (一 && 二) {
        const 重なり = { 下: Math.max(一.下, 二.下), 上: Math.min(一.上, 二.上) };
        return 重なり.下 < 重なり.上 ? { ...重なり, 確度: '推定' } : { 下: Math.min(一.下, 二.下), 上: Math.max(一.上, 二.上), 確度: '暫定' };
    }
    const 候補 = 一 ?? 二 ?? 粗い候補(点々, 120, 命令か ? 1.08 : 1.12) ?? (名.startsWith('L3 ') ? 粗い候補(点々, 160, 1.15) : null);
    return 候補 && { ...候補, 確度: '暫定' };
}
const キャッシュの種 = 線 => 線.label + '\n' + 容量(線);
/** 順番に測る点。種類と大きさが同じキャッシュは、代表の1つで容量を調べる。コアごとの速さは、容量の半分で測る。 */
export function キャッシュの点々(線々, 使える) {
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
        const 点 = (核, 比, trial, 詳細 = false) => ({ ...核, 種: キャッシュの種(線), 名: 線.label, 比, trial, 詳細, bytes: 切りのよい大きさ(容量(線), 比), instructions: 命令か });
        const 代表か = !済み.has(キャッシュの種(線));
        済み.add(キャッシュの種(線));
        if (代表か) {
            先.push(...[0, 1].flatMap(trial => (容量(線) >= 32 * KiB ? [50, 80, 90, 110, 120, 160] : [50, 80, 120, 160]).map(比 => 点(中[0], 比, trial))));
        }
        後.push(...中.slice(代表か ? 1 : 0).map(核 => 点(核, 50, 0)));
    }
    return [...先, ...後];
}

const 移動の状態 = { Pending: '受付済み', Allocated: '準備済み', Copying: '写しています', CatchingUp: '後の変更を写しています', ReadyForCutover: '切り替え待ち', WaitingForCutover: '切り替え待ち', Waiting: '再開を待っています', Succeeded: '完了', Failed: '失敗' };
const 終わったか = 移動 => ['Succeeded', 'Failed'].includes(移動.state);
/** 影響の推定を、値があるもの、減りが大きいものの順に並べる。 */
export const 影響の行々 = 推定々 => [...推定々].sort((左, 右) => (右.bandwidthLoss ?? -Infinity) - (左.bandwidthLoss ?? -Infinity) || (右.latencyIncrease ?? -Infinity) - (左.latencyIncrease ?? -Infinity))
    .map(({ route, concurrent, bandwidthLoss, latencyIncrease, bandwidthError, measured, samples }) => ({
        通信: `${route.source} → ${route.destination}`, 同時: `${concurrent.source} → ${concurrent.destination}`, 減り: 割合(bandwidthLoss), 増え: 割合(latencyIncrease),
        根拠: (bandwidthLoss ?? latencyIncrease ?? null) === null ? '判定保留' : measured ? `実測 ${数(samples)} 回` : '推定' + (bandwidthError ? `（誤差 ±${割合(bandwidthError)}%）` : '')
    }));
/** 保存先の比較を、1回目と、2回目以降の中央値にまとめる。 */
export function 配置比較の要約(比較) {
    const まとめ = 候補か => {
        const 回々 = 比較.trials.filter(回 => 回.candidate === 候補か);
        return { 初回: 回々.find(回 => 回.iteration === 0)?.readMilliseconds, 後: 中央値(回々.filter(回 => 回.iteration > 0).map(回 => 回.readMilliseconds)) };
    };
    const [今, 先] = [まとめ(false), まとめ(true)];
    const 差 = (元, 値) => 元 > 0 && typeof 値 === 'number' ? (値 >= 元 ? '+' : '') + ((値 / 元 - 1) * 100).toLocaleString('ja-JP', { maximumFractionDigits: 1 }) + ' %' : '';
    return [{ 名: '1回目 (ms)', 今: 今.初回 ?? '', 先: 先.初回 ?? '', 差: 差(今.初回, 先.初回) }, { 名: '2回目以降の中央値 (ms)', 今: 今.後 ?? '', 先: 先.後 ?? '', 差: 差(今.後, 先.後) }];
}

async function 描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 測り = 作業欄();
    const [核の場所, 間の場所, キャッシュの場所, 影響の場所, 保存, 移す場所, 比較の場所, 観測] = Array.from({ length: 8 }, () => 要素('div'));
    const 観測々 = [];
    const 間の結果 = new Map();
    const 掃引 = new Map();
    const キャッシュ = { 残り: null, 済み: [] };
    let 今 = null;
    let 比べる回 = null;
    let 選ばれた = [];
    let 見方 = 'OS';
    let 影響の負荷 = 100;
    let 帯域の量 = 0;
    let 移動々 = [];
    let 見張り = null;
    let 線の見張り = null;
    let 消えた = false;
    入れ替え(場所, 要素('div.道具', {}, ボタン('更新して前の値と比べる', () => 読む())), 作業.場所, 要素('h2', {}, 'CPU とキャッシュ'), 核の場所, 測り.場所, 間の場所, キャッシュの場所, 影響の場所, 保存, 移す場所, 比較の場所, 観測);
    const 管理 = (operation, payload, 残り) => 文脈.管理(operation, payload, { ...残り, 長い: true });
    const 止まった = 残り => 消えた || 残り.中止.aborted;
    const 使える = () => 今.probeProcessors ?? [];
    const 核々 = () => 今.lanes.filter(線 => 線.kind === 'PhysicalCore');

    async function 読む() {
        const 新しい = await 作業.実行('PC の構成と使用量を読んでいます。', 残り => 管理('readPhysicalHost', {}, 残り), { 読み: true });
        if (新しい && !消えた) {
            比べる回 = 今;
            今 = 新しい;
            観測々.push(新しい);
            // 長く開いた画面でも、覚える量を抑える。
            観測々.splice(0, 観測々.length - 20);
            核を描く();
            await 保存先を読む();
            観測を描く();
        }
    }
    /** 同時に2つの計測を動かさない。測っている間は、測るボタンを押せなくする。 */
    async function 測る(文, 処理) {
        if (測り.実行中) {
            return undefined;
        }
        const 約束 = 測り.実行(文, 処理, { 中止できる: true });
        核を描く();
        const 結果 = await 約束;
        if (!消えた) {
            核を描く();
        }
        return 結果;
    }
    const 能力 = (文, 使えない, 処理) => Object.assign(ボタン(文, 処理, '控えめ'), { disabled: 使えない || 測り.実行中 });
    // 測るたびに描き直しても、開いた説明を閉じないように、同じ要素を使う。
    const 推定の説明 = 説明('この値について', '枠の大きさは、読む時間が増えた所からの推定です。点線の枠は、まだ推定できていません。', '枠の入れ子は OS の情報です。共有しているかどうかは測っていません。');
    const 間の説明 = 説明('この値について', '往復の時間は、16 往復をまとめた値の中央値です。', '「参考」の組は、PC が混んでいたか試料が少ないため、確かな値ではありません。', '図では、CPU を選ぶと、その CPU の線だけを出します。');
    const 容量の説明 = 説明('この値について', '読む範囲を広げて、時間が急に増えた所を2つの測り方で探しました。両方で一致した範囲が「推定」、片方だけなら「暫定」です。', '同じ種類と大きさのキャッシュは、代表の1つで調べます。');
    const 影響の内訳 = 要素('p');
    const 影響の説明 = 説明('この値について', '「実測」は同時に動かして測った値、「推定」は別々に測った値からの計算、「判定保留」はまだ決められない組です。');
    影響の説明.append(影響の内訳);
    const 選択欄 = (名, 項目々, 値, 変える) => {
        const 欄 = 要素('select', { 'aria-label': 名, onchange: () => 変える(欄.value) }, 項目々.map(([項目, 文]) => 要素('option', { value: String(項目) }, 文)));
        欄.value = String(値);
        return 欄;
    };

    function 核を描く() {
        const [一, 二] = 選ばれた;
        const 容量々 = 容量の推定();
        const 絵 = CPUの図(今.lanes, 選ばれた, 番号 => { 選ばれた = 選ばれた.includes(番号) ? 選ばれた.filter(別 => 別 !== 番号) : [...選ばれた.slice(-1), 番号]; 核を描く(); },
            線 => 見方 === 'OS' ? 線.label + (容量(線) > 0 ? ' ' + 大きさ(容量(線)) : '') : `${線.label} ${容量の文(容量々.get(キャッシュの種(線)))}`,
            線 => 見方 === 'OS' || Boolean(容量々.get(キャッシュの種(線))?.範囲));
        const 残り組 = 組の順(今.lanes, 使える()).filter(([左, 右]) => !間の結果.has(組の鍵(左, 右))).length;
        const 残り点 = (キャッシュ.残り ?? キャッシュの点々(今.lanes, 使える())).length;
        const 順の文 = (名, 済み, 残り, 単位) => 残り === 0 ? `${名}: 全部測りました` : 済み > 0 ? `${名}の続きを測る（残り ${数(残り)} ${単位}）` : `${名}を順番に測る（${数(残り)} ${単位}）`;
        const 線の場所 = 図形('svg', { class: '結線', 'aria-hidden': 'true' });
        const 見方の欄 = 要素('label', {}, '見方 ', 選択欄('CPU の図の見方', [['OS', 'OS の構成'], ['推定', '実測からの推定']], 見方, 値 => { 見方 = 値; 核を描く(); }));
        入れ替え(核の場所,
            使える().length === 0 ? [要素('div.道具', {}, 見方の欄), 要素('p.注意', {}, 'この PC では、CPU の性能を測れません。')] : [
                要素('div.道具', {}, 見方の欄, 能力(順の文('CPU の間', 間の結果.size, 残り組, '組'), 残り組 === 0, 順に間を測る), 能力(順の文('キャッシュ', キャッシュ.済み.length, 残り点, '点'), 残り点 === 0, 順にキャッシュを測る),
                    使える().length >= 4 && 能力('組の動作を確かめる' + (使える().length > 組の上限 ? `（先頭の ${組の上限} 個まで）` : ''), false, 組を確かめる)),
                要素('div.道具', {}, 能力('2つの間の速さを測る', !二, () => 間を測る(一, 二)), 能力('キャッシュの速さを測る', !一, () => キャッシュを測る(一)),
                    要素('label', {}, '続けて読む量 ', 選択欄('帯域を測るために続けて読む量', [[0, '測らない'], ...[16, 64, 256, 1024].map(値 => [値, 値 + ' MB'])], 帯域の量, 値 => { 帯域の量 = Number(値); }))),
                要素('div.道具', {}, 能力('ほかの通信の影響を調べる', !二, () => 影響を調べる(一, 二, true)), 能力('保存済みの影響を読む', !二, () => 影響を調べる(一, 二, false)),
                    要素('label', {}, '通信の負荷 ', 選択欄('調べる通信の負荷', [[50, '50%'], [100, '100%']], 影響の負荷, 値 => { 影響の負荷 = Number(値); }))),
                要素('p.薄い', {}, 二 ? `${一} と ${二} を選んでいます。` : 一 ? `${一} を選んでいます。もう1つ選ぶと、間の速さを測れます。` : '図の番号を選ぶと、その CPU の性能を測れます。')],
            要素('div.CPU面', {}, 線の場所, 絵.場所),
            見方 === '推定' && [要素('p', {}, 'コアのつながり: ' + つながりの推定(核々().map(線 => CPU々(線).find(番号 => 使える().includes(番号))).filter(Boolean), 間の結果)), 推定の説明]);
        // 枠の大きさは表示されてから決まり、幅が変わると動く。そのたびに線を引き直す。
        線の見張り?.disconnect();
        線の見張り = new ResizeObserver(() => 線を描く(線の場所, 絵.釦));
        線の見張り.observe(絵.場所);
        間を描く(線の場所, 絵.釦);
    }
    /** 測った組を線で結ぶ。太さは送れる量、色は往復の時間。CPU を選んでいれば、その CPU の線だけを引く。 */
    function 線を描く(絵, 釦) {
        const 元 = 絵.getBoundingClientRect();
        const 結果々 = [...間の結果.values()].filter(値 => 釦.has(値.sourceProcessor) && 釦.has(値.destinationProcessor)
            && (選ばれた.length === 0 || 選ばれた.includes(値.sourceProcessor) || 選ばれた.includes(値.destinationProcessor)));
        const 最大 = Math.max(...[...間の結果.values()].map(値 => 値.transferBytesPerSecond));
        const 中 = 番号 => {
            const 枠 = 釦.get(番号).getBoundingClientRect();
            return [枠.x + 枠.width / 2 - 元.x, 枠.y + 枠.height / 2 - 元.y];
        };
        入れ替え(絵, 結果々.map(値 => {
            const [[x1, y1], [x2, y2]] = [中(値.sourceProcessor), 中(値.destinationProcessor)];
            const [mx, my] = [(x1 + x2) / 2, (y1 + y2) / 2 + Math.min(40, Math.hypot(x2 - x1, y2 - y1) / 6)];
            const 文 = `${値.sourceProcessor} と ${値.destinationProcessor}: 往復 ${小数(値.roundTripNanoseconds)} ns・${大きさ(値.transferBytesPerSecond)}/秒`;
            return [図形('path', { d: `M${x1} ${y1}Q${mx} ${my} ${x2} ${y2}`, class: '結び ' + 遅さの組(値), 'stroke-width': 1 + 5 * 値.transferBytesPerSecond / 最大 }, 図形('title', {}, 文)),
                結果々.length <= 12 && 図形('text', { x: (x1 + x2) / 4 + mx / 2, y: (y1 + y2) / 4 + my / 2, 'text-anchor': 'middle' }, 小数(値.roundTripNanoseconds) + ' ns')];
        }));
    }
    /** 往復の時間を、測った組の中で3つに分ける。 */
    function 遅さの組(値) {
        const 並び = [...間の結果.values()].map(項目 => 項目.roundTripNanoseconds).sort((左, 右) => 左 - 右);
        const 位置 = 並び.indexOf(値.roundTripNanoseconds) / Math.max(1, 並び.length - 1);
        return 位置 < 1 / 3 ? '速い' : 位置 < 2 / 3 ? '中ほど' : '遅い';
    }
    let 線を直す = () => { };
    function 間を描く(絵, 釦) {
        if (絵) {
            線を直す = () => 絵.isConnected && 線を描く(絵, 釦);
        }
        const 行々 = [...間の結果.values()].sort((左, 右) => 左.roundTripNanoseconds - 右.roundTripNanoseconds);
        入れ替え(間の場所, 行々.length > 0 && [要素('h2', {}, 'CPU の間の速さ（実測）'),
            要素('div.道具', {}, 能力('CPU の間の結果を消す', false, () => { 間の結果.clear(); 核を描く(); })),
            要素('p.薄い', {}, '図の線は、太いほど送れる量が多く、緑・黄・赤の順に往復が遅い組です。'),
            一覧([{ 名: '組', 値: 行 => `${行.sourceProcessor} と ${行.destinationProcessor}` }, { 名: '往復 (ns)', 値: 行 => 行.roundTripNanoseconds }, { 名: '送れる量', 値: 行 => 大きさ(行.transferBytesPerSecond) + '/秒' }, { 名: 'ばらつき (%)', 値: 行 => 行.latencyWindow?.batchVariationPercent ?? '' },
                { 名: '計測 (ms)', 値: 行 => 行.latencyWindow?.elapsedMilliseconds ?? '' }, { 名: 'PC 全体の CPU (%)', 値: 行 => 行.latencyWindow?.hostCpuPercent ?? '' }, { 名: '確かさ', 値: 行 => 行.latencyWindow?.provisional || 行.bandwidthWindow?.provisional ? '参考' : '' }, { 名: '測った時刻', 値: 行 => 日時(行.observedAt) }], 行々), 間の説明]);
    }
    const 間をためる = 値 => 間の結果.set(組の鍵(値.sourceProcessor, 値.destinationProcessor), 値);
    async function 間を測る(source, destination) {
        await 測る(`${source} と ${destination} の間を測っています。`, async 残り => 間をためる(await 管理('measurePhysicalCores', { source, destination }, 残り)));
    }
    async function 順に間を測る() {
        await 測る('CPU の間を順番に測っています。', async 残り => {
            const 組々 = 組の順(今.lanes, 使える()).filter(([左, 右]) => !間の結果.has(組の鍵(左, 右)));
            const 全 = 組々.length + 間の結果.size;
            for (const [source, destination] of 組々) {
                for (let 値 = null; !値;) {
                    if (止まった(残り)) {
                        return;
                    }
                    const 進み = `${数(間の結果.size)} / ${数(全)} 組を測りました。`;
                    残り.進捗(進み + `${source} と ${destination} を測っています。`);
                    const 受けた = await 管理('measurePhysicalCores', { source, destination, lowLoadOnly: true }, { 中止: 残り.中止 });
                    if (受けた.deferredForHostLoad) {
                        残り.進捗(進み + 'PC が混んでいるので、空くのを待っています。');
                        await 待つ(1500, 残り.中止);
                    } else {
                        値 = 受けた;
                        間をためる(値);
                        間を描く();
                        線を直す();
                    }
                }
            }
        });
    }

    /** 1点を測る。準備の途中はサーバーが続きから進める。試料が足りない点は、1回だけ取り直す。 */
    async function キャッシュの点を測る(要求, 進み, 残り) {
        for (let 足りない = 0; !止まった(残り);) {
            残り.進捗(進み);
            const 値 = await 管理('measurePhysicalCache', 要求, { 中止: 残り.中止 });
            if (値.state === 'HostLoad') {
                残り.進捗(進み + 'PC が混んでいるので、空くのを待っています。');
                await 待つ(1500, 残り.中止);
            } else if (値.state !== 'Preparing' && (値.state !== 'Insufficient' || 足りない++ > 0)) {
                return 値;
            }
        }
        return null;
    }
    async function キャッシュを測る(processor) {
        const 点々 = [];
        await 測る('キャッシュを測っています。', async 残り => {
            for (let bytes = 16 * KiB; bytes <= 64 * MiB && !止まった(残り); bytes *= 2) {
                const 値 = await キャッシュの点を測る({ processor, bytes, lowLoadOnly: false, ...帯域の量 > 0 ? { accessMiB: 帯域の量 } : {} }, `${processor} で ${大きさ(bytes)} を測っています。`, 残り);
                if (値) {
                    点々.push(値);
                    掃引.set(processor, 点々);
                    キャッシュを描く();
                }
            }
        });
    }
    async function 順にキャッシュを測る() {
        キャッシュ.残り ??= キャッシュの点々(今.lanes, 使える());
        await 測る('キャッシュを順番に測っています。', async 残り => {
            while (キャッシュ.残り.length > 0 && !止まった(残り)) {
                const 点 = キャッシュ.残り[0];
                const 値 = await キャッシュの点を測る({ processor: 点.processor, bytes: 点.bytes, instructions: 点.instructions, trial: 点.trial, lowLoadOnly: true },
                    `${数(キャッシュ.済み.length)} / ${数(キャッシュ.済み.length + キャッシュ.残り.length)} 点を測りました。${点.processor} の ${点.名} を ${大きさ(点.bytes)} で測っています。`, 残り);
                if (値) {
                    キャッシュ.残り.shift();
                    キャッシュ.済み.push({ ...点, 値: 値.nanosecondsPerStep, 参考: 値.window?.provisional ?? true, 状態: 値.state });
                    範囲を狭める(点);
                    キャッシュを描く();
                }
            }
        });
    }
    /** L3 は範囲が広いので、境目が見つかったら、間の大きさを足して狭める。 */
    function 範囲を狭める(点) {
        const 同じ = 項目 => 項目.種 === 点.種 && 項目.processor === 点.processor;
        const 済み = キャッシュ.済み.filter(同じ);
        const 範囲 = 点.名.startsWith('L3 ') && !キャッシュ.残り.some(項目 => 同じ(項目)) && 済み.length > 1 ? 有効容量(済み, 点.名) : null;
        if (範囲?.確度 === '推定' && 範囲.上 > 範囲.下 * 1.1 && 済み.filter(項目 => 項目.詳細).length < 6) {
            const bytes = 切りのよい大きさ(Math.sqrt(範囲.下 * 範囲.上), 100);
            if (bytes > 範囲.下 && bytes < 範囲.上 && !済み.some(項目 => 項目.bytes === bytes)) {
                キャッシュ.残り.unshift(...[0, 1].map(trial => ({ ...点, bytes, trial, 詳細: true, 値: undefined })));
            }
        }
    }
    /** キャッシュの種類ごとの推定。値は { 済み, 残り, 範囲 }。 */
    function 容量の推定() {
        const 組々 = new Map();
        for (const 点 of キャッシュ.済み) {
            // コアごとの速さだけを測った点は、代表の点に混ぜない。
            const 組 = 組々.get(点.種) ?? { 名: 点.名, processor: 点.processor, 点々: [] };
            組々.set(点.種, 組);
            組.processor === 点.processor && 組.点々.push(点);
        }
        for (const [種, 組] of 組々) {
            組.残り = (キャッシュ.残り ?? []).filter(点 => 点.種 === 種 && 点.processor === 組.processor).length;
            組.範囲 = 有効容量(組.点々, 組.名);
        }
        return 組々;
    }
    const 容量の文 = 推定 => !推定 ? '未計測' : 推定.範囲 ? `${推定.範囲.確度} ${大きさ(推定.範囲.下)}〜${大きさ(推定.範囲.上)}` : 推定.残り > 0 ? '計測の途中' : '判定保留';
    function キャッシュを描く() {
        const 推定々 = [...容量の推定()];
        const 掃引々 = [...掃引].map(([名, 値々]) => ({ 名, 値々, 点々: 値々.filter(値 => 値.nanosecondsPerStep !== null).map(値 => [値.bytes, 値.nanosecondsPerStep]) }));
        const 線々 = 掃引々.filter(線 => 線.点々.length > 0);
        const 全部 = 掃引々.flatMap(({ 値々 }) => 値々);
        const 測れない = 全部.filter(値 => 値.nanosecondsPerStep === null);
        const 参考 = 全部.filter(値 => 値.nanosecondsPerStep !== null && 値.window?.provisional);
        const 並べる = 値々 => 値々.map(値 => `${値.processor} の ${大きさ(値.bytes)}`).join('、');
        入れ替え(キャッシュの場所, 全部.length > 0 && [要素('h2', {}, 'キャッシュの速さ（実測）'),
            線々.length > 0 && [折れ線(線々, { 横: 大きさ, 縦: 値 => 小数(値) + ' ns', 対数: true, 名: '読む範囲と、1回の読み取り時間' }), 要素('p.薄い', {}, '横は読む範囲、縦は1回の読み取り時間です。')],
            測れない.length > 0 && 要素('p.注意', {}, '測れなかった大きさがあります: ' + 並べる(測れない)),
            参考.length > 0 && 要素('p.注意', {}, 'PC が混んでいたか試料が少ないため、参考の値です: ' + 並べる(参考)),
            折り('点ごとの測定条件', 一覧([{ 名: 'CPU', 値: 行 => 行.processor }, { 名: '読む範囲', 値: 行 => 大きさ(行.bytes) }, { 名: '1回の読み取り (ns)', 値: 行 => 行.nanosecondsPerStep ?? '測れません' }, { 名: '続けて読む速さ', 値: 行 => typeof 行.effectiveBytesPerSecond === 'number' ? 大きさ(行.effectiveBytesPerSecond) + '/秒' : '' }, { 名: '続けて読んだ量', 値: 行 => 大きさ(行.accessBytes) },
                { 名: '計測 (ms)', 値: 行 => 行.window?.elapsedMilliseconds ?? '' }, { 名: '繰り返し', 値: 行 => 行.window?.iterations ?? '' }, { 名: 'ばらつき (%)', 値: 行 => 行.window?.batchVariationPercent ?? '' }, { 名: 'PC 全体の CPU (%)', 値: 行 => 行.window?.hostCpuPercent ?? '' }, { 名: '確かさ', 値: 行 => 行.window?.provisional ? '参考' : '' }], 全部))],
        推定々.length > 0 && [要素('h2', {}, 'キャッシュとして速く使える大きさ（推定）'), 要素('div.道具', {}, 能力('キャッシュの結果を消す', false, () => { キャッシュ.残り = null; キャッシュ.済み = []; 掃引.clear(); キャッシュを描く(); 核を描く(); })),
            一覧([{ 名: 'キャッシュ', 値: ([, 組]) => 組.名 }, { 名: 'OS の容量', 値: ([種]) => 大きさ(Number(種.split('\n')[1])) }, { 名: '推定した範囲', 値: ([, 組]) => 容量の文(組) }, { 名: '測った CPU', 値: ([, 組]) => 組.processor }, { 名: '測った点', 値: ([, 組]) => 組.点々.length }, { 名: '参考の点', 値: ([, 組]) => 組.点々.filter(点 => 点.参考).length }], 推定々),
            容量の説明,
            推定々.map(([種, 組]) => コア別の棒(種, 組.名))]);
    }
    function コア別の棒(種, 名) {
        const 行々 = キャッシュ.済み.filter(点 => 点.種 === 種 && 点.比 === 50 && 点.trial === 0 && !点.詳細 && 点.値 > 0);
        const 最大 = Math.max(...行々.map(点 => 点.値));
        return 行々.length > 0 && 折り(`${名}: コアごとの読み取り時間（実測・容量の半分）`, 要素('div.棒表', {}, 行々.map(点 => [要素('span', {}, `${点.核}（${点.processor}）`), 要素('div', { style: `width:${点.値 / 最大 * 100}%` }), 要素('span', {}, 小数(点.値) + (点.instructions ? ' ns/バイト' : ' ns') + (点.参考 ? '（参考）' : ''))])), true);
    }

    async function 影響を調べる(source, destination, 続ける) {
        const 終わる = Date.now() + 影響の上限;
        const offeredLoadPercent = 影響の負荷;
        await 測る(続ける ? '保存済みの結果を読み、続きを測っています。最大3分です。' : '保存済みの結果を読んでいます。', async 残り => {
            for (let steps = 0; !止まった(残り); steps = 8) {
                const 値 = await 管理('surveyPhysicalInterference', { steps, source, destination, offeredLoadPercent }, { 中止: 残り.中止 });
                影響を描く(値, offeredLoadPercent);
                if (!続ける || 値.state === '探索完了') {
                    return;
                }
                if (Date.now() >= 終わる) {
                    影響の場所.append(要素('p', {}, '3分たったので止めました。結果は保存されています。もう一度押すと、続きから測ります。'));
                    return;
                }
                残り.進捗(値.state === '低負荷待ち' ? 'PC が混んでいるので、空くのを待っています。' : 値.state === '試料不足' ? '試料が足りない組を、測り直しています。' : '続きを測っています。');
                await 待つ(値.state === '計測済み' || steps === 0 ? 100 : 1500, 残り.中止);
            }
        });
    }
    function 影響を描く(値, 負荷) {
        const 行々 = 影響の行々(値.estimates);
        const 見逃し = 値.missedSevereCases;
        影響の内訳.textContent = `基準 ${数(値.baselines)} / ${数(値.baselineTotal)}・比べた組 ${数(値.comparisons)}・CPU の特性 ${数(値.cpuProfiles)} / ${数(値.processors)} まで測りました。`;
        入れ替え(影響の場所, 要素('h2', {}, `ほかの通信の影響（負荷 ${負荷}%）`),
            要素('p', {}, `状態: ${値.state}・判断できる組 ${数(行々.filter(行 => 行.根拠 !== '判定保留').length)} / ${数(行々.length)}`),
            値.validated > 0 ? 要素('p', {}, `推定の確かさ: 実測と比べた組 ${数(値.validated)}` + (typeof 値.medianBandwidthError === 'number' ? `・送れる量の誤差の中央値 ${割合(値.medianBandwidthError)}%・90% の組は ${割合(値.p90BandwidthError)}% 以内` : '') + `・大きな影響 ${数(値.severeValidationCases)} 件のうち見逃し ${数(見逃し)} 件`) : 要素('p.薄い', {}, '推定の確かさは、まだ実測と比べていません。'),
            見逃し > 0 && 要素('p.注意', {}, '推定では、大きな影響を見逃すことがあります。'),
            一覧([{ 名: '調べた通信', 値: 行 => 行.通信 }, { 名: '同時の通信', 値: 行 => 行.同時 }, { 名: '送れる量の減り (%)', 値: 行 => 行.減り }, { 名: '往復時間の増え (%)', 値: 行 => 行.増え }, { 名: '根拠', 値: 行 => 行.根拠 }], 行々, { 空: '比べた結果はまだありません。' }), 影響の説明);
    }
    async function 組を確かめる() {
        const processors = 使える().slice(0, 組の上限);
        const 済み = await 測る('組を確かめています。', async 残り => {
            let 計 = 0;
            for (let total = 1; 計 < total;) {
                const 値 = await 管理('measurePhysicalPairSmoke', { processors, start: 計, count: 128 }, { 中止: 残り.中止 });
                total = 値.total;
                if (値.completed === 0) {
                    throw new Error(`${数(計)} 組目で止まりました。`);
                }
                計 += 値.completed;
                残り.進捗(`${数(計)} / ${数(total)} 組`);
            }
            return 計;
        });
        if (済み !== undefined) {
            測り.知らせる(`${数(processors.length)} 個の CPU の ${数(済み)} 組すべてで通信できました。`, '良好');
        }
    }

    /** 移動の状況を読む。読めないときは前の一覧を残し、動いている移動があれば見張りを続ける。 */
    async function 保存先を読む() {
        clearTimeout(見張り);
        const 前 = 移動々;
        let 誤り = null;
        try {
            移動々 = await 文脈.管理('readStoreMoves', {});
        } catch (理由) {
            誤り = 理由;
        }
        if (消えた) {
            return;
        }
        if (移動々.some(行 => 終わったか(行) && 前.some(別 => 別.id === 行.id && !終わったか(別)))) {
            // 終わった移動で保存先が変わったので、構成ごと読み直す。
            await 読む();
            return;
        }
        保存先を描く(誤り);
        if (移動々.some(行 => !終わったか(行))) {
            見張り = setTimeout(保存先を読む, 2000);
        }
    }
    const 移動中か = 店 => Boolean(店.activeCopy) || 移動々.some(行 => 行.databaseId === 店.databaseId && !終わったか(行));
    function 保存先を描く(誤り) {
        const 節の種類 = { IoController: 'つなぎ口', StorageDevice: 'ディスク', StorageVolume: 'ボリューム' };
        const 節々 = 今.lanes.filter(線 => 節の種類[線.kind]);
        const 移動の詳細 = 要素('div');
        入れ替え(保存, 要素('h2', {}, 'ディスクと DB の保存先'),
            節々.length > 0 && 図(節々.map(線 => ({ id: 線.id, 題: 線.label, 副: 線.kind === 'StorageVolume' ? '空き ' + 大きさ(今.volumes.find(先 => 先.root === 線.label)?.availableBytes) : 節の種類[線.kind], 色: 今.stores.some(店 => 線.id === 'volume:' + 店.volume) ? '注目' : '' })), 節々.filter(線 => 線.parentId).map(線 => ({ from: 線.parentId, to: 線.id })), { 名: 'ディスクのつながり' }).場所,
            今.volumes.length > 0 && 一覧([{ 名: 'ボリューム', 値: 行 => 行.root }, { 名: '空き', 値: 行 => 大きさ(行.availableBytes) }, { 名: '総容量', 値: 行 => 大きさ(行.totalBytes) }, { 名: '表を移せる', 値: 行 => 行.storeMoveAllowed ? '可' : '不可' }, { 名: '読む速さを比べられる', 値: 行 => 行.placementAllowed ? '可' : '不可' }], 今.volumes),
            一覧([{ 名: 'DB', 値: 行 => 行.databaseName }, { 名: '中身', 値: 行 => 行.role.startsWith('Table:') ? '表 ' + 行.role.slice(6) + (行.dedicated ? '' : '（共有のデータの中）') : 保存先の中身[行.role] ?? 行.role }, { 名: '保存先', 値: 行 => 行.path },
                { 名: '操作', 値: 行 => !専用の表か(行) ? '' : 移動中か(行) ? 'この DB の表を移動中です' : ほかの先(行).length === 0 ? '移せる先がありません' : ボタン('別のディスクと比べる・移す', () => 移す(行), '控えめ') }], 今.stores, { 空: '公開した DB の保存先はありません。' }),
            誤り && 要素('p.誤り', { role: 'alert' }, '表の移動の状況を読めません: ' + 誤り.message),
            移動々.length > 0 && [要素('h2', {}, '表の移動'), 一覧([{ 名: '表', 値: 行 => 行.table }, { 名: '移動元', 値: 行 => 行.sourceVolume ?? '' }, { 名: '移動先', 値: 行 => 行.destinationVolume }, { 名: '状態', 値: 行 => (移動の状態[行.state] ?? 行.state) + (行.error ? ': ' + 行.error : '') }, { 名: '全体の時間 (ms)', 値: 行 => 行.measurement?.transferMilliseconds ?? '' }, { 名: '書き込みを止めた時間 (ms)', 値: 行 => 行.measurement?.writePauseMilliseconds ?? '' }], 移動々, { 選ぶ: 行 => 入れ替え(移動の詳細, 移動の実測(行)) }), 移動の詳細],
            今.numaCountDecisions?.length > 0 && [要素('h2', {}, 'NUMA への固定の判断'), 一覧([{ 名: '時刻', 値: 行 => 日時(行.observedAt) }, { 名: '表の番号', 値: 行 => 行.tableId }, { 名: '区画', 値: 行 => 行.partition }, { 名: '結果', 値: 行 => (固定の判断[行.outcome] ?? 行.outcome) + (行.reverted ? '（固定なしに戻しました）' : '') }, { 名: '続けて速かった回数', 値: 行 => 行.wins }, { 名: 'ワーカー数（なし / あり）', 値: 行 => `${数(行.baselineWorkers)} / ${行.candidateWorkers ?? '―'}` },
                { 名: '固定なし (ms)', 値: 行 => 行.baselineMilliseconds ?? '' }, { 名: '固定あり (ms)', 値: 行 => 行.candidateMilliseconds ?? '' }, { 名: '時間の差 (%)', 値: 固定の差 }], 今.numaCountDecisions)]);
    }
    const 固定の差 = 行 => ['Learning', 'Adopted', 'Retained', 'NoImprovement', 'InsufficientImprovement'].includes(行.outcome) && 行.baselineMilliseconds > 0 && typeof 行.candidateMilliseconds === 'number' ? Math.round((行.candidateMilliseconds / 行.baselineMilliseconds - 1) * 1000) / 10 : '比べられません';
    function 移動の実測(行) {
        const 値 = 行.measurement;
        const 負荷 = 値?.load;
        const 秒間 = 量 => typeof 量 === 'number' ? 大きさ(量) + '/秒' : '取得できません';
        return [要素('h2', {}, `${行.table} の移動の記録`), !値 ? 要素('p.薄い', {}, '実測は、移動が終わると出ます。') : 項目の表([['終わった時刻', 日時(値.completedAt)], ['元のファイルの大きさ', 大きさ(値.sourceFileBytes)], ['全体の時間 (ms)', 値.transferMilliseconds], ['最初の写し (ms)', 値.initialCopyMilliseconds], ['最初に写した行', 値.initialRows], ['最初に写した量', 大きさ(値.initialPayloadBytes)], ['後から写した変更', 値.walChanges], ['後から写した量', 大きさ(値.walPayloadBytes)], ['切り替えを試した回数', 値.cutoverAttempts], ['書き込みを止めた時間の合計 (ms)', 値.writePauseMilliseconds], ['書き込みを止めた最長の時間 (ms)', 値.longestWritePauseMilliseconds]]),
            負荷 && [要素('p', {}, `移動中の PC 全体の CPU: ${typeof 負荷.hostCpuPercent === 'number' ? 小数(負荷.hostCpuPercent) + ' %' : '取得できません'}`),
                一覧([{ 名: 'ディスク', 値: 項目 => 項目.device }, { 名: '役割', 値: 項目 => [項目.source && '移動元', 項目.destination && '移動先'].filter(Boolean).join('・') }, { 名: '読み取り', 値: 項目 => 秒間(項目.readBytesPerSecond) }, { 名: '書き込み', 値: 項目 => 秒間(項目.writeBytesPerSecond) }], 負荷.disks, { 空: 'ディスクの使用量は取得できませんでした。' }),
                (!負荷.sourceDisksIdentified || !負荷.destinationDisksIdentified) && 要素('p.薄い', {}, '移動元か移動先のディスクを特定できませんでした。'), 説明('この値について', 'CPU とディスクの値には、同時に動いた別の処理も含まれます。')]];
    }
    const 専用の表か = 店 => 店.dedicated && 店.role.startsWith('Table:');
    const ほかの先 = 店 => 今.volumes.filter(先 => 先.root !== 店.volume && 先.placementIdentity && (先.placementAllowed || 先.storeMoveAllowed));
    /** 移動先を選ぶ欄。前の比較を出し、できない操作は、理由を書いて押せなくする。 */
    function 移す(店) {
        const 表 = 店.role.slice(6);
        const 候補 = ほかの先(店);
        const 操作々 = 要素('div.道具');
        const 訳々 = 要素('div');
        const 選択 = 選択欄('移動先', 候補.map((先, 番号) => [番号, `${先.root}（空き ${大きさ(先.availableBytes)} / ${大きさ(先.totalBytes)}）`]), 0, () => 出す());
        const 比較の要求 = (先, run) => ({ databaseId: 店.databaseId, table: 表, publishedVersion: 店.publishedVersion, sourcePath: 店.path, candidateVolume: 先.root, candidateIdentity: 先.placementIdentity, placementFingerprint: 今.placementFingerprint, run });
        async function 出す() {
            const 先 = 候補[Number(選択.value)];
            const 元で比べられる = 今.volumes.some(別 => 別.root === 店.volume && 別.placementAllowed);
            const 比べない訳 = !先.placementAllowed ? '移動先に、比較用の作業領域が許可されていません。' : !元で比べられる ? '今の保存先に、比較用の作業領域が許可されていません。' : '';
            const 移さない訳 = 先.storeMoveAllowed ? '' : 'この移動先は、表の移動が許可されていません。';
            入れ替え(操作々, Object.assign(ボタン('読む速さを比べる', () => 比べる(先), '控えめ'), { disabled: Boolean(比べない訳) }), Object.assign(ボタン('移す', () => 始める(先), '危険'), { disabled: Boolean(移さない訳) }), ボタン('閉じる', () => { 入れ替え(移す場所); 入れ替え(比較の場所); }, '控えめ'));
            入れ替え(訳々, 比べない訳 && 要素('p.注意', {}, '比べられません。' + 比べない訳), 移さない訳 && 要素('p.注意', {}, '移せません。' + 移さない訳));
            入れ替え(比較の場所);
            if (!比べない訳) {
                const 前 = await 作業.実行('前の比較を読んでいます。', 残り => 管理('storePlacementComparison', 比較の要求(先, false), 残り), { 読み: true });
                if (前 && 候補[Number(選択.value)] === 先) {
                    比較を描く(表, 前.comparison);
                }
            }
        }
        async function 比べる(先) {
            const 受けた = await 作業.実行('両方のディスクに写しを作り、読む速さを比べています。', 残り => 管理('storePlacementComparison', 比較の要求(先, true), 残り), { 中止できる: true });
            if (受けた?.comparison) {
                比較を描く(表, 受けた.comparison);
            }
        }
        async function 始める(先) {
            if (await 確認('表を移しますか？', 要素('p', {}, `${店.databaseName} の ${表} を ${先.root} へ移します。移動中も DB は使えますが、切り替えの間だけ書き込みを止めます。`), [{ 文: '移す', 値: true, 組: '危険' }], 文脈.対象名)
                && await 作業.実行('移動を始めています。', 残り => 管理('startStoreMove', { id: crypto.randomUUID(), databaseId: 店.databaseId, table: 表, sourcePath: 店.path, destinationVolume: 先.root, destinationIdentity: 先.placementIdentity }, 残り))) {
                入れ替え(移す場所);
                入れ替え(比較の場所);
                await 保存先を読む();
            }
        }
        入れ替え(移す場所, 要素('h2', {}, `${店.databaseName} の ${表} を、別のディスクと比べる・移す`), 操作々, 要素('label', {}, '移動先 ', 選択), 訳々, 要素('p.薄い', {}, '比較では元の表を変えません。'));
        return 出す();
    }
    function 比較を描く(表, 比較) {
        const 回 = (候補か, 番号) => 比較.trials.find(行 => 行.candidate === 候補か && 行.iteration === 番号)?.readMilliseconds ?? '';
        入れ替え(比較の場所, !比較 ? 要素('p.薄い', {}, 'この移動先との比較は、まだありません。') : [要素('h2', {}, `${表} を読む速さ（実測）`), 要素('p', {}, `${日時(比較.finished)}・${数(比較.rows)} 行のキー・値・順番が、両方で一致しました。`),
            一覧([{ 名: '', 値: 行 => 行.名 }, { 名: 比較.sourceVolume + '（今）', 値: 行 => 行.今 }, { 名: 比較.candidateVolume, 値: 行 => 行.先 }, { 名: '今との差', 値: 行 => 行.差 }], 配置比較の要約(比較)),
            折り('1回ごとの時間', 一覧([{ 名: '回', 値: 番号 => 番号 + 1 }, { 名: 比較.sourceVolume + '（今） (ms)', 値: 番号 => 回(false, 番号) }, { 名: 比較.candidateVolume + ' (ms)', 値: 番号 => 回(true, 番号) }], [...new Set(比較.trials.map(行 => 行.iteration))].sort((左, 右) => 左 - 右)))]);
    }

    function 観測を描く() {
        const 点 = (回, 線) => 回?.samples.find(項目 => 項目.laneId === 線.id);
        const 値 = (回, 線) => {
            const 項目 = 点(回, 線);
            return !回 || !項目 ? '' : 項目.value === null ? 欠測の状態[項目.state] ?? '取得できません' : 線.unit === 'Bytes' ? 大きさ(項目.value) : 線.unit === 'BytesPerSecond' ? 大きさ(項目.value) + '/秒' : 小数(項目.percent ?? 項目.value) + (項目.percent !== null ? ' %' : ' ' + 線.unit);
        };
        const 並び = 今.lanes.filter(線 => 点(今, 線) || 点(比べる回, 線)).sort((左, 右) => 左.kind.localeCompare(右.kind) || 左.label.localeCompare(右.label, 'ja', { numeric: true }));
        const 動いた = 線 => 点(今, 線)?.value > 0 || 点(比べる回, 線)?.value > 0;
        const 取れない = 並び.filter(線 => !動いた(線) && (点(今, 線)?.value ?? null) === null);
        const 零 = 並び.filter(線 => !動いた(線) && !取れない.includes(線));
        const 前々 = 観測々.filter(回 => 回 !== 今);
        入れ替え(観測, 要素('details', { open: true }, 要素('summary', {}, `今の使用量（${日時(今.finished)}）`),
            前々.length > 0 && 要素('div.道具', {}, 要素('label', {}, '比べる回 ', 選択欄('比べる回', 前々.map((回, 番号) => [番号, 日時(回.finished)]), 前々.indexOf(比べる回), 番号 => { 比べる回 = 前々[Number(番号)]; 観測を描く(); }))),
            一覧([{ 名: '資源', 値: 行 => 行.label }, { 名: '今', 値: 行 => 値(今, 行) }, ...比べる回 ? [{ 名: '前（' + 日時(比べる回.finished) + '）', 値: 行 => 値(比べる回, 行) }] : []], 並び.filter(動いた), { 空: '使われている資源はありません。' }),
            零.length > 0 && 折り(`値が 0 の資源 ${数(零.length)} 個`, 要素('p', {}, 零.map(線 => 線.label).join('、'))),
            取れない.length > 0 && 折り(`値を取れない資源 ${数(取れない.length)} 個`, 一覧([{ 名: '資源', 値: 行 => 行.label }, { 名: '状態', 値: 行 => 値(今, 行) || '記録なし' }, { 名: '記録された理由', 値: 行 => 点(今, 行)?.missingReason ?? '' }], 取れない)),
            説明('この値について', 'ディスクとネットワークの値には、ほかの処理の分も含まれます。')),
        今.diagnostics?.length > 0 && 折り(`読めなかった項目と注意 ${数(今.diagnostics.length)} 件`, 今.diagnostics.map(文 => 要素('p', { title: 文 }, 診断を文に(文)))));
    }
    await 読む();
    return { 状態が変わった: 読む, 片付ける: () => { 消えた = true; clearTimeout(見張り); 線の見張り?.disconnect(); } };
}
export const 画面 = { 物理構成: { 題: () => 'PC の構成と保存先', 一つだけ: true, 描く } };
