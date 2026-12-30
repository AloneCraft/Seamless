import { 要素, 図形, ボタン, 入れ替え, 作業欄, 確認, 日時, 数, 大きさ } from '../dom.js';
import { 一覧 } from '../grid.js';
import { 折れ線, 動く枠, 連動 } from '../graph.js';
import { 構成を作る, 図の中身, 構成の要約, 時間の文 } from '../hardware.js';
import { CPU々, 容量, コアの区分, 値の確かさ, 組の鍵, 組の順, つながりの推定, 近い組の推定, 有効容量, 切りのよい大きさ, キャッシュの種, キャッシュの点々 } from '../estimate.js';
import { 中央値 } from '../layout.js';
import { 固定の判断, 保存先の中身, 欠測の状態, 診断を文に } from '../words.js';
import { 小数, 説明 } from './plan.js';

const KiB = 1024;
const MiB = 1024 * KiB;
const 組の上限 = 28;
const 影響の上限 = 180000;
// この幅より広ければ、OS の構成と実測からの推定を左右に並べる。
const 並べる幅 = 1400;
const 割合 = 値 => 値 === null || 値 === undefined ? '' : Math.round(値 * 1000) / 10;
const 項目の表 = 行々 => 一覧([{ 名: '項目', 値: ([項目]) => 項目 }, { 名: '値', 値: ([, 値]) => 値 }], 行々.filter(([, 値]) => 値 !== null && 値 !== undefined && 値 !== ''));
const 折り = (題, 中身, 開く = false) => 要素('details', { open: 開く }, 要素('summary', {}, 題), 中身);
const 待つ = (ミリ秒, 中止) => new Promise(次 => {
    const 時計 = setTimeout(次, ミリ秒);
    中止.addEventListener('abort', () => { clearTimeout(時計); 次(); }, { once: true });
});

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
    const [核の場所, 装置の場所, 間の場所, キャッシュの場所, 影響の場所, 保存, 移す場所, 比較の場所, 観測] = Array.from({ length: 9 }, () => 要素('div'));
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
    // いつも何かが動いている PC では、待っても空かない。待つのをやめて測る道を残す。
    let 待たない = false;
    let 区分 = new Map();
    let 並べている = null;
    let 自動 = false;
    let 自動の時計 = null;
    const メモリの結果 = new Map();
    const ディスクの結果 = new Map();
    const 図々 = ['OS', '推定'].map(名 => {
        const 絵 = 図形('svg', { class: 'ハード図', role: 'group', 'aria-label': 名 === 'OS' ? 'OS の構成の図' : '実測からの推定の図' });
        return { 名, 絵, 枠: 動く枠(絵, (幅, 高さ) => { 絵.setAttribute('width', 幅); 絵.setAttribute('height', 高さ); }), 場所: null };
    });
    図々.forEach(図 => { 図.場所 = 要素('div', {}, 要素('strong', {}, 図.名 === 'OS' ? 'OS の構成' : '実測からの推定'), 図.枠.枠); });
    連動(図々[0].枠, 図々[1].枠);
    const 二つの図 = 要素('div.二つの図', {}, 図々.map(図 => 図.場所));
    const 幅の見張り = new ResizeObserver(() => {
        並べ方を決める();
        // 拡大や縮小をしていなければ、幅が変わっても全体が見えるままにする。
        図を合わせた && 図々.find(図 => !図.場所.hidden).枠.倍率 === 全体の倍率 && 全体を見せる();
    });
    幅の見張り.observe(二つの図);
    let 消えた = false;
    入れ替え(場所, 要素('div.道具', {}, ボタン('更新して前の値と比べる', () => 読む(), '控えめ')), 作業.場所, 測り.場所, 核の場所, 装置の場所, 間の場所, キャッシュの場所, 影響の場所, 保存, 移す場所, 比較の場所, 観測);
    const 管理 = (operation, payload, 残り) => 文脈.管理(operation, payload, { ...残り, 長い: true });
    const 止まった = 残り => 消えた || 残り.中止.aborted;
    const 使える = () => 今.probeProcessors ?? [];
    const 核々 = () => 今.lanes.filter(線 => 線.kind === 'PhysicalCore');

    async function 読む() {
        const 新しい = await 作業.実行('PC の構成と使用量を読んでいます。', 残り => 管理('readPhysicalHost', {}, 残り), { 読み: true });
        if (新しい && !消えた) {
            比べる回 = 今;
            今 = 新しい;
            区分 = コアの区分(今);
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
        待たない = false;
        const 約束 = 測り.実行(文, 処理, { 中止できる: true });
        核を描く();
        const 結果 = await 約束;
        if (!消えた) {
            核を描く();
        }
        return 結果;
    }
    const 能力 = (文, 使えない, 処理, 組 = '控えめ') => Object.assign(ボタン(文, 処理, 組), { disabled: 使えない || 測り.実行中 });
    // 測るたびに描き直しても、開いた説明を閉じないように、同じ要素を使う。
    const 図の説明 = 説明('図の見方', '実線は OS の報告、破線は実測からの推定です。OS から取れない物は「取れません」と書き、推定では埋めません。', 'CPU の間の曲線は、測った組です。線は、太いほど1秒に送れる量が多い所です。動く点は、遅いほど待つ時間が長い所です。', '「確定」は、ばらつきが小さく、2つの測り方が一致した値です。それ以外は「暫定」、足りないときは「測定不足」です。', '▲ は、OS の報告と推定が違う所です。枠の入れ子はどちらの図も OS の情報で、共有しているかどうかは測っていません。', 'Ctrl＋ホイールで拡大し、背景を引いて動かします。左右の図は一緒に動きます。');
    const 装置の説明 = 説明('この値について', '時間には、メモリの場所を調べる時間も含まれます。「全部のコア」は、コアごとに1つずつ同時に読んだ合計です。', 'ディスクは、一時ファイルを Windows の一時保存を通さずに読んだ値です。書いた直後に読むので、ディスクの中の一時保存で速く出ることがあります。', '同時に動いているほかの処理の影響を受けます。混んでいたときと、ばらつきが 20% を超えたときは「暫定」です。');
    const 間の説明 = 説明('この値について', '往復の時間は、16 往復をまとめた値の中央値です。', '「参考」の組は、PC が混んでいたか試料が少ないため、確かな値ではありません。');
    const 容量の説明 = 説明('この値について', '読む範囲を広げて、時間が急に増えた所を2つの測り方で探しました。両方で一致した範囲が「確定」、片方だけなら「暫定」です。', '同じ種類と大きさのキャッシュは、代表の1つで調べます。');
    const 影響の内訳 = 要素('p');
    const 影響の説明 = 説明('この値について', '「実測」は同時に動かして測った値、「推定」は別々に測った値からの計算、「判定保留」はまだ決められない組です。');
    影響の説明.append(影響の内訳);
    const 選択欄 = (名, 項目々, 値, 変える) => {
        const 欄 = 要素('select', { 'aria-label': 名, onchange: () => 変える(欄.value) }, 項目々.map(([項目, 文]) => 要素('option', { value: String(項目) }, 文)));
        欄.value = String(値);
        return 欄;
    };

    const 代表々 = () => 核々().map(線 => CPU々(線).find(番号 => 使える().includes(番号))).filter(Boolean);
    /** 図に重ねる、実測からの推定。 */
    function 推定を集める(組々) {
        const 容量々 = 容量の推定();
        const 名々 = new Map(組々.filter(組 => 組.組々?.length > 1).flatMap(組 => 組.組々).flatMap((番号々, 順) => 番号々.map(番号 => [番号, String.fromCharCode(65 + 順 % 26)])));
        // 図のメモリは1つなので、いちばん速く読めたコアの値を出す。
        const 記 = [...メモリの結果.values()].sort((左, 右) => 右.singleBytesPerSecond.value - 左.singleBytesPerSecond.value)[0];
        return {
            キャッシュ: 線 => {
                const 推定 = 容量々.get(キャッシュの種(線, 区分));
                const 範囲 = 推定?.範囲;
                const 食い違い = Boolean(範囲) && 容量(線) > 0 && (容量(線) < 範囲.下 || 容量(線) > 範囲.上);
                return { 文: 容量の文(推定), 短い: 範囲 ? '約 ' + 大きさ(Math.sqrt(範囲.下 * 範囲.上)) : 推定 ? 推定.残り > 0 ? '途中' : '測定不足' : '未計測', 食い違い,
                    詳しく: 容量の文(推定) + (範囲 ? `・${推定.点々.length} 点から` : '') + (食い違い ? `\nOS の報告は ${大きさ(容量(線))} で、推定と違います。` : '') };
            },
            組: 番号 => 名々.get(番号),
            メモリ: 記 && { 遅れ: 記.latencyNanoseconds, 一つ: 記.singleBytesPerSecond, 全体: 記.totalBytesPerSecond, 確度: 値の確かさ(記.totalBytesPerSecond, 記.hostCpuPercent), 詳しく: `${記.processor} のコアで測りました。\n全部は ${記.threads} コアで同時に読んだ合計です。` },
            ディスク: 根 => {
                const 値 = ディスクの結果.get(根);
                return 値 && { 続けて: 値.sequentialBytesPerSecond, 一回: 値.randomNanoseconds, 詳しく: `${根} で測りました。${日時(値.observedAt)}\n確かさ: ${値の確かさ(値.sequentialBytesPerSecond, 値.hostCpuPercent)}` };
            }
        };
    }
    /** 測った組を結ぶ線。太さは送れる量、色は往復の遅さ。CPU を選んだときは、その CPU の線だけにする。 */
    function 結びを集める() {
        const 最大 = Math.max(...[...間の結果.values()].map(値 => 値.transferBytesPerSecond ?? 0));
        return [...間の結果.values()]
            .filter(値 => 選ばれた.length === 0 || 選ばれた.includes(値.sourceProcessor) || 選ばれた.includes(値.destinationProcessor))
            .map(値 => ({ 一: 値.sourceProcessor, 二: 値.destinationProcessor, 組: 遅さの組(値) + (選ばれた.length === 0 ? ' 全部' : ''), 太さ: 値.transferBytesPerSecond > 0 ? 2 + 7 * 値.transferBytesPerSecond / 最大 : 1.5, 札: Math.round(値.roundTripNanoseconds) + ' ns',
                文: `${値.sourceProcessor} と ${値.destinationProcessor}: 往復 ${小数(値.roundTripNanoseconds)} ns・${大きさ(値.transferBytesPerSecond)}/秒` }));
    }
    /** 広ければ2つの図を並べ、狭ければ選んだ方だけを出す。 */
    function 並べ方を決める() {
        const 並べる = 二つの図.clientWidth >= 並べる幅;
        if (並べる !== 並べている) {
            並べている = 並べる;
            二つの図.classList.toggle('並べる', 並べる);
        }
        図々.forEach(図 => { 図.場所.hidden = !並べる && 図.名 !== 見方; });
        見方の札.hidden = 並べる;
    }
    const 見方の札 = 要素('label', {}, '見方 ', 選択欄('図の見方', [['OS', 'OS の構成'], ['推定', '実測からの推定']], 見方, 値 => { 見方 = 値; 並べ方を決める(); 図々[値 === 'OS' ? 0 : 1].枠.そろえる(図々[値 === 'OS' ? 1 : 0].枠); }));
    const 自動の釦 = 要素('input', { type: 'checkbox', onchange: () => { 自動 = 自動の釦.checked; 自動を進める(); } });
    const 自動の札 = 要素('label', { title: 'この画面を開いている間、PC の CPU の使用率が 15% 以下のときだけ測ります。ディスクには書きません。' }, 自動の釦, '空いているときに自動で測る');
    const 一つずつ = 要素('details', {}, 要素('summary', {}, '1つずつ測る'));
    let 図を合わせた = false;
    let 全体の倍率 = 0;
    let 構成 = null;
    /** 図の全体が見える大きさにする。 */
    function 全体を見せる() {
        const { 枠 } = 図々.find(図 => !図.場所.hidden);
        枠.全体();
        全体の倍率 = 枠.倍率;
    }

    const 今の組々 = () => 近い組の推定(代表々(), 間の結果, 区分);
    /** 2つの図だけを描き直す。測っている間も、1つ測るたびに呼ぶ。 */
    function 図を描く() {
        構成 = 構成を作る(今);
        const 押した番号 = 図々.flatMap(図 => [...図.釦 ?? []]).find(([, 札]) => 札 === document.activeElement)?.[0];
        for (const 図 of 図々) {
            const { 絵々, 幅, 高さ, 釦 } = 図の中身(構成, { 推定: 図.名 === 'OS' ? null : 推定を集める(今の組々()), 結び々: 結びを集める(), 選ばれた, 選ぶ: 番号 => { 選ばれた = 選ばれた.includes(番号) ? 選ばれた.filter(別 => 別 !== 番号) : [...選ばれた.slice(-1), 番号]; 核を描く(); } });
            図.釦 = 釦;
            図.絵.setAttribute('viewBox', `-10 -10 ${幅 + 20} ${高さ + 20}`);
            入れ替え(図.絵, 絵々);
            図.枠.測る(幅 + 20, 高さ + 20);
        }
        // 描き直しても、キーボードで選んでいた CPU から続けられるようにする。
        押した番号 && 図々.find(図 => !図.場所.hidden)?.釦.get(押した番号)?.focus?.();
    }
    function 核を描く() {
        const [一, 二] = 選ばれた;
        const 残り組 = 組の順(今.lanes, 使える()).filter(([左, 右]) => !間の結果.has(組の鍵(左, 右))).length;
        const 残り点 = (キャッシュ.残り ?? キャッシュの点々(今.lanes, 使える(), 区分)).length;
        const 順の文 = (名, 済み, 残り, 単位) => 残り === 0 ? `${名}: 全部測りました` : 済み > 0 ? `${名}の続きを測る（残り ${数(残り)} ${単位}）` : `${名}を順番に測る（${数(残り)} ${単位}）`;
        const 組々 = 今の組々();
        図を描く();
        入れ替え(一つずつ, 要素('summary', {}, '1つずつ測る'),
            要素('div.道具', {}, 能力(順の文('CPU の間', 間の結果.size, 残り組, '組'), 残り組 === 0, 順に間を測る), 能力(順の文('キャッシュ', キャッシュ.済み.length, 残り点, '点'), 残り点 === 0, 順にキャッシュを測る),
                能力('メモリの速さを測る', false, () => 測る('メモリの速さを測っています。', 残り => メモリの仕事(残り, false))), 能力('ディスクの速さを測る', 今.volumes.length === 0, ディスクを測る),
                使える().length >= 4 && 能力('組の動作を確かめる' + (使える().length > 組の上限 ? `（先頭の ${組の上限} 個まで）` : ''), false, 組を確かめる)),
            要素('div.道具', {}, 能力('2つの間の速さを測る', !二, () => 間を測る(一, 二)), 能力('キャッシュの速さを測る', !一, () => キャッシュを測る(一)),
                要素('label', {}, '続けて読む量 ', 選択欄('帯域を測るために続けて読む量', [[0, '測らない'], ...[16, 64, 256, 1024].map(値 => [値, 値 + ' MB'])], 帯域の量, 値 => { 帯域の量 = Number(値); }))),
            要素('div.道具', {}, 能力('ほかの通信の影響を調べる', !二, () => 影響を調べる(一, 二, true)), 能力('保存済みの影響を読む', !二, () => 影響を調べる(一, 二, false)),
                要素('label', {}, '通信の負荷 ', 選択欄('調べる通信の負荷', [[50, '50%'], [100, '100%']], 影響の負荷, 値 => { 影響の負荷 = Number(値); }))),
            要素('p.薄い', {}, 二 ? `${一} と ${二} を選んでいます。` : 一 ? `${一} を選んでいます。もう1つ選ぶと、間の速さを測れます。` : '図の番号を選ぶと、その CPU の性能を測れます。'));
        入れ替え(核の場所, 要素('h2', {}, 'PC の構成 ', 要素('span.薄い', {}, 構成の要約(構成))),
            要素('div.道具', {}, 使える().length > 0 && [能力(まとめの文(), まとめの残り() === 0, まとめて測る, ''), 自動の札], 見方の札, 図々[0].枠.道具),
            使える().length === 0 && 要素('p.注意', {}, 'この PC では、CPU の性能を測れません。'), 二つの図, 図の説明,
            使える().length > 0 && [間の結果.size > 0 && 組の表(組々), 一つずつ]);
        並べ方を決める();
        // 初めて出したときだけ、図の全体が見える大きさにする。
        if (!図を合わせた && 二つの図.clientWidth > 0) {
            図を合わせた = true;
            全体を見せる();
        }
        間を描く();
        装置を描く();
    }
    const 組の表 = 組々 => [要素('h2', {}, '近いコアの組（推定）'),
        一覧([{ 名: 'コアの区分', 値: 行 => 行.区分 || 'すべて' }, { 名: '確かさ', 値: 行 => 行.確度 }, { 名: '速く通信できる組', 値: 行 => 行.組々 ? 行.組々.length === 1 ? '全部が同じくらい' : 行.組々.map((番号々, 順) => `${順 + 1}: ${番号々.join('・')}`).join(' / ') : 行.理由 }, { 名: '測った組', 値: 行 => `${数(行.済み)} / ${数(行.全)}` }], 組々),
        要素('p', {}, 'コアのつながり: ' + つながりの推定(代表々(), 間の結果))];

    // まとめて測る。測り終えた物は飛ばすので、中止しても続きから再開できる。
    const メモリの残り = () => [...new Map(代表々().map(番号 => [区分.get(番号) ?? '', 番号])).values()].filter(番号 => !メモリの結果.has(番号));
    const ディスクの残り = () => 今.volumes.map(先 => 先.root).filter(根 => !ディスクの結果.has(根) && !測らない先.has(根));
    const 測らない先 = new Set();
    const 代表の組の残り = () => 組の順(今.lanes, 代表々()).filter(([左, 右]) => !間の結果.has(組の鍵(左, 右)));
    const キャッシュの残り = () => キャッシュ.残り ?? キャッシュの点々(今.lanes, 使える(), 区分);
    const まとめの残り = () => メモリの残り().length + ディスクの残り().length + キャッシュの残り().length + 代表の組の残り().length;
    // 1つの計測にかかる時間の目安。PC が混んで待つ時間は含まない。
    const まとめの分 = () => Math.max(1, Math.ceil((メモリの残り().length * 3 + ディスクの残り().length * 5 + キャッシュの残り().length + 代表の組の残り().length * 2.3) / 60));
    const まとめの文 = () => まとめの残り() === 0 ? 'まとめて測る: 全部測りました' : メモリの結果.size + 間の結果.size + キャッシュ.済み.length > 0 ? `続きを測る（あと約 ${まとめの分()} 分）` : `まとめて測る（約 ${まとめの分()} 分）`;
    async function まとめて測る() {
        if (!await ディスクを選ぶ()) {
            return;
        }
        待たない = false;
        await 測る('メモリの速さを測っています。', async 残り => {
            await メモリの仕事(残り, true);
            await ディスクの仕事(残り);
            await キャッシュの仕事(残り);
            await 間の仕事(残り, 代表の組の残り());
        });
    }
    function 自動を進める() {
        clearTimeout(自動の時計);
        if (!自動 || 消えた) {
            return;
        }
        自動の時計 = setTimeout(async () => {
            const 残っている = () => メモリの残り().length + キャッシュの残り().length + 代表の組の残り().length > 0;
            if (!測り.実行中 && 残っている()) {
                // 前に「待たずに測る」を選んでいても、自動の計測は空くまで待つ。
                待たない = false;
                await 測る('空いているときに測っています。', async 残り => {
                    await メモリの仕事(残り, true);
                    await キャッシュの仕事(残り);
                    await 間の仕事(残り, 代表の組の残り());
                    // 中止を押したら、自動の計測も止める。
                    if (残り.中止.aborted) {
                        自動 = 自動の釦.checked = false;
                    }
                });
            }
            if (残っている()) {
                自動を進める();
            } else {
                自動 = 自動の釦.checked = false;
            }
        }, 3000);
    }
    /** PC が空くまで待ちながら1回測る。中止したら null を返す。 */
    async function 空いたら測る(操作, 要求, 文, 残り) {
        残り.進捗(文);
        let 待ち中 = false;
        while (!止まった(残り)) {
            const 値 = await 管理(操作, 待たない ? { ...要求, lowLoadOnly: false } : 要求, { 中止: 残り.中止 });
            if (値.state !== 'HostLoad' && !値.deferredForHostLoad) {
                return 値;
            }
            // 釦を押している間に作り直さないように、知らせは待ち始めに1回だけ出す。
            if (!待ち中) {
                待ち中 = true;
                残り.進捗(`ほかの処理が CPU を${Number.isFinite(値.hostCpuPercent) ? ` ${Math.round(値.hostCpuPercent)}% ` : ''}使っています。15% 以下になるのを待っています。`,
                    ボタン('待たずに測る（混んでいる間の値は「暫定」）', () => { 待たない = true; 残り.進捗(文); }, '控えめ'));
            }
            await 待つ(1500, 残り.中止);
        }
        return null;
    }
    async function メモリの仕事(残り, 残りだけ) {
        for (const processor of 残りだけ ? メモリの残り() : [...new Map(代表々().map(番号 => [区分.get(番号) ?? '', 番号])).values()]) {
            const 値 = await 空いたら測る('measurePhysicalMemory', { processor, lowLoadOnly: 残りだけ }, `${区分.get(processor) ?? ''}コアの ${processor} から、メモリの速さを測っています。`, 残り);
            if (値) {
                メモリの結果.set(processor, 値);
                装置を描く();
                図を描く();
            }
        }
    }
    /** 書く場所と大きさを見せて、測るボリュームを選んでもらう。測らないと決めた所は、続きでも聞かない。 */
    async function ディスクを選ぶ(全部 = false) {
        const 根々 = 全部 ? 今.volumes.map(先 => 先.root) : ディスクの残り();
        if (根々.length === 0) {
            return true;
        }
        const 計画々 = await 作業.実行('ディスクの空きを確かめています。', async 残り => {
            const 結果 = [];
            for (const volume of 根々) {
                結果.push(await 管理('measurePhysicalDisk', { volume }, 残り));
            }
            return 結果;
        });
        if (!計画々) {
            return false;
        }
        const 欄々 = 計画々.map(計画 => ({ 計画, 欄: 要素('input', { type: 'checkbox', checked: 計画.state === 'Ready', disabled: 計画.state !== 'Ready' }) }));
        if (!await 確認('ディスクに一時ファイルを作って測りますか？', 要素('div', {}, 要素('p', {}, `最大 ${大きさ(計画々[0].bytes)} の一時ファイルを書いて読み、終わったら消します。今あるファイルは変えません。`),
            欄々.map(({ 計画, 欄 }) => 要素('p', {}, 要素('label', {}, 欄, 計画.directory + (計画.state === 'Ready' ? '' : '（空きが少ないため、測りません）'))))), [{ 文: '測る', 値: true }], 文脈.対象名)) {
            return false;
        }
        欄々.forEach(({ 計画, 欄 }) => 欄.checked ? 測らない先.delete(計画.volume) : 測らない先.add(計画.volume));
        return true;
    }
    async function ディスクを測る() {
        const 前 = new Map(ディスクの結果);
        if (await ディスクを選ぶ(true)) {
            今.volumes.forEach(先 => !測らない先.has(先.root) && ディスクの結果.delete(先.root));
            await 測る('ディスクの速さを測っています。', ディスクの仕事);
            // 中止や失敗で測れなかった所は、前の値に戻す。
            前.forEach((値, 根) => !ディスクの結果.has(根) && ディスクの結果.set(根, 値));
            核を描く();
        }
    }
    async function ディスクの仕事(残り) {
        for (const volume of ディスクの残り()) {
            const 値 = await 空いたら測る('measurePhysicalDisk', { volume, run: true, lowLoadOnly: true }, `${volume} の読む速さを測っています。`, 残り);
            if (値?.state === 'Measured') {
                ディスクの結果.set(volume, 値);
                装置を描く();
                図を描く();
            } else if (値) {
                測らない先.add(volume);
            }
        }
    }
    function 装置を描く() {
        const 確か = (値, 負荷) => `${値の確かさ(値, 負荷)}（${数(値.samples)} 回・ばらつき ${Math.round(値.variationPercent)}%）`;
        const 秒 = 値 => 大きさ(値.value) + '/秒';
        入れ替え(装置の場所, メモリの結果.size > 0 && [要素('h2', {}, 'メモリの速さ（実測）'),
            一覧([{ 名: 'コア', 値: 行 => [行.processor, 区分.get(行.processor)].filter(Boolean).join('・') }, { 名: '1回の読み取り', 値: 行 => 時間の文(行.latencyNanoseconds.value) }, { 名: '確かさ', 値: 行 => 確か(行.latencyNanoseconds, 行.hostCpuPercent) }, { 名: '1つのコア', 値: 行 => 秒(行.singleBytesPerSecond) }, { 名: '確かさ', 値: 行 => 確か(行.singleBytesPerSecond, 行.hostCpuPercent) },
                { 名: '全部のコア', 値: 行 => 秒(行.totalBytesPerSecond) }, { 名: '確かさ', 値: 行 => 確か(行.totalBytesPerSecond, 行.hostCpuPercent) }], [...メモリの結果.values()])],
        ディスクの結果.size > 0 && [要素('h2', {}, 'ディスクの読む速さ（実測）'),
            一覧([{ 名: 'ボリューム', 値: 行 => 行.volume }, { 名: '続けて読む', 値: 行 => 秒(行.sequentialBytesPerSecond) }, { 名: '確かさ', 値: 行 => 確か(行.sequentialBytesPerSecond, 行.hostCpuPercent) }, { 名: 'ばらばらに1回読む', 値: 行 => 時間の文(行.randomNanoseconds.value) }, { 名: '確かさ', 値: 行 => 確か(行.randomNanoseconds, 行.hostCpuPercent) }, { 名: '書いた量', 値: 行 => 大きさ(行.bytes) }], [...ディスクの結果.values()])],
        メモリの結果.size + ディスクの結果.size > 0 && 装置の説明);
    }
    /** 往復の時間を、測った組の中で3つに分ける。 */
    function 遅さの組(値) {
        const 並び = [...間の結果.values()].map(項目 => 項目.roundTripNanoseconds).sort((左, 右) => 左 - 右);
        const 位置 = 並び.indexOf(値.roundTripNanoseconds) / Math.max(1, 並び.length - 1);
        return 位置 < 1 / 3 ? '速い' : 位置 < 2 / 3 ? '中ほど' : '遅い';
    }
    function 間を描く() {
        const 行々 = [...間の結果.values()].sort((左, 右) => 左.roundTripNanoseconds - 右.roundTripNanoseconds);
        入れ替え(間の場所, 行々.length > 0 && [要素('h2', {}, 'CPU の間の速さ（実測）'),
            要素('div.道具', {}, 能力('CPU の間の結果を消す', false, () => { 間の結果.clear(); 核を描く(); })),
            要素('p.薄い', {}, '測った組は、図の CPU の間に線で出ます。太いほど送れる量が多く、緑・黄・赤の順に往復が遅い組です。CPU を選ぶと、その CPU の線と往復の時間だけを出します。'),
            一覧([{ 名: '組', 値: 行 => `${行.sourceProcessor} と ${行.destinationProcessor}` }, { 名: '往復 (ns)', 値: 行 => 行.roundTripNanoseconds }, { 名: '送れる量', 値: 行 => 大きさ(行.transferBytesPerSecond) + '/秒' }, { 名: 'ばらつき (%)', 値: 行 => 行.latencyWindow?.batchVariationPercent ?? '' },
                { 名: '計測 (ms)', 値: 行 => 行.latencyWindow?.elapsedMilliseconds ?? '' }, { 名: 'PC 全体の CPU (%)', 値: 行 => 行.latencyWindow?.hostCpuPercent ?? '' }, { 名: '確かさ', 値: 行 => 行.latencyWindow?.provisional || 行.bandwidthWindow?.provisional ? '参考' : '' }, { 名: '測った時刻', 値: 行 => 日時(行.observedAt) }], 行々), 間の説明]);
    }
    const 間をためる = 値 => 間の結果.set(組の鍵(値.sourceProcessor, 値.destinationProcessor), 値);
    async function 間を測る(source, destination) {
        await 測る(`${source} と ${destination} の間を測っています。`, async 残り => 間をためる(await 管理('measurePhysicalCores', { source, destination }, 残り)));
    }
    async function 順に間を測る() {
        await 測る('CPU の間を順番に測っています。', 残り => 間の仕事(残り, 組の順(今.lanes, 使える()).filter(([左, 右]) => !間の結果.has(組の鍵(左, 右)))));
    }
    async function 間の仕事(残り, 組々) {
        const 全 = 組々.length + 間の結果.size;
        for (const [source, destination] of 組々) {
            const 値 = await 空いたら測る('measurePhysicalCores', { source, destination, lowLoadOnly: true }, `${数(間の結果.size)} / ${数(全)} 組を測りました。${source} と ${destination} を測っています。`, 残り);
            if (!値) {
                return;
            }
            間をためる(値);
            間を描く();
            図を描く();
        }
    }

    /** 1点を測る。準備の途中はサーバーが続きから進める。試料が足りない点は、1回だけ取り直す。 */
    async function キャッシュの点を測る(要求, 進み, 残り) {
        for (let 足りない = 0; !止まった(残り);) {
            const 値 = await 空いたら測る('measurePhysicalCache', 要求, 進み, 残り);
            if (値 && 値.state !== 'Preparing' && (値.state !== 'Insufficient' || 足りない++ > 0)) {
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
        await 測る('キャッシュを順番に測っています。', キャッシュの仕事);
    }
    async function キャッシュの仕事(残り) {
        キャッシュ.残り ??= キャッシュの点々(今.lanes, 使える(), 区分);
        while (キャッシュ.残り.length > 0 && !止まった(残り)) {
            const 点 = キャッシュ.残り[0];
            const 値 = await キャッシュの点を測る({ processor: 点.processor, bytes: 点.bytes, instructions: 点.instructions, trial: 点.trial, lowLoadOnly: true },
                `${数(キャッシュ.済み.length)} / ${数(キャッシュ.済み.length + キャッシュ.残り.length)} 点を測りました。${点.processor} の ${点.名} を ${大きさ(点.bytes)} で測っています。`, 残り);
            if (値) {
                キャッシュ.残り.shift();
                キャッシュ.済み.push({ ...点, 値: 値.nanosecondsPerStep, 参考: 値.window?.provisional ?? true, 状態: 値.state });
                範囲を狭める(点);
                キャッシュを描く();
                図を描く();
            }
        }
    }
    /** L3 は範囲が広いので、境目が見つかったら、間の大きさを足して狭める。 */
    function 範囲を狭める(点) {
        const 同じ = 項目 => 項目.種 === 点.種 && 項目.processor === 点.processor;
        const 済み = キャッシュ.済み.filter(同じ);
        const 範囲 = 点.名.startsWith('L3 ') && !キャッシュ.残り.some(項目 => 同じ(項目)) && 済み.length > 1 ? 有効容量(済み, 点.名) : null;
        if (範囲?.確度 === '確定' && 範囲.上 > 範囲.下 * 1.1 && 済み.filter(項目 => 項目.詳細).length < 6) {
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
    const 容量の文 = 推定 => !推定 ? '未計測' : 推定.範囲 ? `${推定.範囲.確度} ${大きさ(推定.範囲.下)}〜${大きさ(推定.範囲.上)}` : 推定.残り > 0 ? '計測の途中' : '測定不足';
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
            一覧([{ 名: 'キャッシュ', 値: ([種, 組]) => [組.名, 種.split('\n')[2]].filter(Boolean).join('・') }, { 名: 'OS の容量', 値: ([種]) => 大きさ(Number(種.split('\n')[1])) }, { 名: '推定した範囲', 値: ([, 組]) => 容量の文(組) }, { 名: '測った CPU', 値: ([, 組]) => 組.processor }, { 名: '測った点', 値: ([, 組]) => 組.点々.length }, { 名: '参考の点', 値: ([, 組]) => 組.点々.filter(点 => 点.参考).length }], 推定々),
            容量の説明,
            推定々.map(([種, 組]) => コア別の棒(種, [組.名, 種.split('\n')[2]].filter(Boolean).join('・')))]);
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
        const 移動の詳細 = 要素('div');
        入れ替え(保存, 要素('h2', {}, 'DB の保存先'),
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
    return { 状態が変わった: 読む, 片付ける: () => { 消えた = true; clearTimeout(見張り); clearTimeout(自動の時計); 幅の見張り.disconnect(); } };
}
export const 画面 = { 物理構成: { 題: () => 'PC の構成と保存先', 一つだけ: true, 描く } };
