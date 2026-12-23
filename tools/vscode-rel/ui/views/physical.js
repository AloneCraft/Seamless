import { 要素, ボタン, 入れ替え, 作業欄, 確認, 日時, 数, 大きさ } from '../dom.js';
import { 一覧 } from '../grid.js';
import { 図, 折れ線 } from '../graph.js';
import { 小数 } from './plan.js';

const CPU々 = 線 => 線.topology?.Processors?.split(';') ?? [];
const 含む = (外, 内) => 内.every(番号 => 外.has(番号));
/** キャッシュの共有関係から、外側ほど広く共有する入れ子を作る。 */
function CPUの図(線々, 選ばれた, 選ぶ) {
    const 核 = 線々.filter(線 => 線.kind === 'PhysicalCore');
    const 囲み = 線々.filter(線 => 線.kind === 'SharedCache').map(線 => ({ 線, 番号: new Set(CPU々(線)) })).filter(({ 番号 }) => 番号.size > 0)
        .sort((左, 右) => 右.番号.size - 左.番号.size || 右.線.label.localeCompare(左.線.label));
    const 根 = { 子: [], 番号: null };
    for (const 項目 of 囲み) {
        let 親 = 根;
        for (let 次; (次 = 親.子.find(子 => 含む(子.番号, [...項目.番号])));) {
            親 = 次;
        }
        const 名 = `${項目.線.label} ${大きさ(Number(項目.線.topology.CacheSize ?? 0))}`;
        // 同じ CPU が使うキャッシュは、1つの枠にまとめる。
        if (親.番号?.size === 項目.番号.size) {
            親.名 += '・' + 名;
        } else {
            親.子.push({ 番号: 項目.番号, 名, 子: [] });
        }
    }
    const 押す = 番号 => 要素('button.控えめ', { type: 'button', 'aria-pressed': String(選ばれた.includes(番号)), title: '論理 CPU ' + 番号, onclick: () => 選ぶ(番号) }, 番号);
    const 核の箱 = 線 => 要素('div.囲み', {}, 要素('span', {}, 線.label), CPU々(線).map(押す));
    const 箱 = 節 => {
        const 残り = 核.filter(線 => 含む(節.番号, CPU々(線)) && !節.子.some(子 => 含む(子.番号, CPU々(線))));
        return 要素('div.囲み', {}, 要素('span', {}, 節.名), 節.子.map(箱), 残り.map(核の箱));
    };
    const 外 = 核.filter(線 => !根.子.some(子 => 含む(子.番号, CPU々(線))));
    return 要素('div.CPU図', {}, 根.子.map(箱), 外.map(核の箱));
}
const 移動の状態 = { Allocated: '準備済み', Copying: '写しています', CatchingUp: '後の変更を写しています', ReadyForCutover: '切り替え待ち', WaitingForCutover: '切り替え待ち', Succeeded: '完了', Failed: '失敗' };
async function 描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 核の場所 = 要素('div');
    const 測った = 要素('div');
    const 保存 = 要素('div');
    const 観測 = 要素('div');
    let 前 = null;
    let 今 = null;
    let 選ばれた = [];
    let 消えた = false;
    入れ替え(場所, 要素('div.道具', {}, ボタン('更新して前の値と比べる', () => 読む())), 作業.場所, 要素('h2', {}, 'CPU とキャッシュ'), 核の場所, 測った, 保存, 観測);
    const 管理 = (operation, payload, 残り) => 文脈.管理(operation, payload, { ...残り, 長い: true });

    async function 読む() {
        const 新しい = await 作業.実行('PC の構成と使用量を読んでいます。', 残り => 管理('readPhysicalHost', {}, 残り));
        if (新しい) {
            前 = 今;
            今 = 新しい;
            核を描く();
            await 保存先を描く();
            観測を描く();
        }
    }
    function 核を描く() {
        const 使える = 今.probeProcessors ?? [];
        const [一, 二] = 選ばれた;
        入れ替え(核の場所, CPUの図(今.lanes, 選ばれた, 番号 => { 選ばれた = 選ばれた.includes(番号) ? 選ばれた.filter(別 => 別 !== 番号) : [...選ばれた.slice(-1), 番号]; 核を描く(); }),
            使える.length === 0 ? 要素('p.注意', {}, 'この PC では、CPU の性能を測れません。') : 要素('p.薄い', {}, 二 ? `${一} と ${二} を選んでいます。` : 一 ? `${一} を選んでいます。もう1つ選ぶと、間の速さを測れます。` : '番号を選んで、性能を測ります。'),
            使える.length > 0 && 要素('div.道具', {}, 能力('2つの間の速さを測る', !二, () => 間を測る(一, 二)), 能力('キャッシュの速さを測る', !一, () => キャッシュを測る(一)), 能力('ほかの通信の影響を調べる', !二, () => 影響を調べる(一, 二)), 能力('すべての組が動くか確かめる', false, 組を確かめる)));
    }
    const 能力 = (文, 使えない, 処理) => Object.assign(ボタン(文, 処理, '控えめ'), { disabled: 使えない });
    async function 間を測る(source, destination) {
        const 値 = await 作業.実行(`${source} と ${destination} の間を測っています。`, 残り => 管理('measurePhysicalCores', { source, destination }, 残り), { 中止できる: true });
        if (値) {
            入れ替え(測った, 要素('h2', {}, `${値.sourceProcessor} と ${値.destinationProcessor} の間`), 一覧([{ 名: '項目', 値: ([項目]) => 項目 }, { 名: '値', 値: ([, 文]) => 文 }], [['往復の時間', 小数(値.roundTripNanoseconds) + ' ns'], ['送れる量', 大きさ(値.transferBytesPerSecond) + '/秒'], ['ばらつき', 小数(値.latencyWindow?.batchVariationPercent) + ' %'], ['測ったときの PC 全体の CPU', 小数(値.latencyWindow?.hostCpuPercent) + ' %'], ['測った時刻', 日時(値.observedAt)]]),
                値.latencyWindow?.provisional && 要素('p.注意', {}, 'PC が混んでいるため、参考の値です。'));
        }
    }
    async function キャッシュを測る(processor) {
        const 点々 = [];
        const 終わり = await 作業.実行('キャッシュを測っています。', async 残り => {
            for (let bytes = 16 << 10; bytes <= 64 << 20; bytes *= 2) {
                残り.進捗(`${大きさ(bytes)} を測っています。`);
                const 値 = await 管理('measurePhysicalCache', { processor, bytes, lowLoadOnly: false }, { 中止: 残り.中止 });
                if (値.nanosecondsPerStep !== null) {
                    点々.push([bytes, 値.nanosecondsPerStep]);
                }
            }
            return true;
        }, { 中止できる: true });
        if (終わり || 点々.length > 0) {
            入れ替え(測った, 要素('h2', {}, `${processor} のキャッシュ`), 点々.length > 0 ? 折れ線([{ 名: processor, 点々 }], { 横: 大きさ, 縦: 値 => 小数(値) + ' ns', 対数: true, 名: '読む範囲と、1回の読み取り時間' }) : 要素('p.注意', {}, '値を測れませんでした。'), 要素('p.薄い', {}, '横は読む範囲、縦は1回の読み取り時間です。'));
        }
    }
    async function 影響を調べる(source, destination) {
        const 終わる = Date.now() + 180000;
        let 最後 = null;
        const 出す = 値 => 入れ替え(測った, 要素('h2', {}, 'ほかの通信の影響'), 要素('p', {}, `基準 ${数(値.baselines)} / ${数(値.baselineTotal)}・比べた組 ${数(値.comparisons)}・確かめた組 ${数(値.validated)}`),
            一覧([{ 名: '調べた通信', 値: 行 => `${行.route.source} → ${行.route.destination}` }, { 名: '同時の通信', 値: 行 => `${行.concurrent.source} → ${行.concurrent.destination}` }, { 名: '送れる量の減り (%)', 値: 行 => 行.bandwidthLoss ?? '' }, { 名: '往復時間の増え (%)', 値: 行 => 行.latencyIncrease ?? '' }, { 名: '根拠', 値: 行 => 行.measured ? `実測 ${数(行.samples)} 回` : '推定' }], 値.estimates, { 空: '比べた結果はまだありません。' }));
        await 作業.実行('保存済みの結果を読み、続きを測っています。最大3分です。', async 残り => {
            for (let steps = 0; Date.now() < 終わる && !残り.中止.aborted; steps = 8) {
                最後 = await 管理('surveyPhysicalInterference', { steps, source, destination, offeredLoadPercent: 100 }, { 中止: 残り.中止 });
                出す(最後);
                if (steps > 0 && 最後.state !== 'Running' && 最後.state !== 'Partial') {
                    break;
                }
            }
            return true;
        }, { 中止できる: true });
    }
    async function 組を確かめる() {
        const processors = 今.probeProcessors;
        const 済み = await 作業.実行('組を確かめています。', async 残り => {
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
        }, { 中止できる: true });
        if (済み !== undefined) {
            作業.知らせる(`${数(済み)} 組すべてで通信できました。`, '良好');
        }
    }
    async function 保存先を描く() {
        const 移動 = await 文脈.管理('readStoreMoves', {}).catch(() => []);
        const 動いている = 移動.some(行 => !['Succeeded', 'Failed'].includes(行.state));
        const 節の種類 = { IoController: 'つなぎ口', StorageDevice: 'ディスク', StorageVolume: 'ボリューム' };
        const 節々 = 今.lanes.filter(線 => 節の種類[線.kind]);
        入れ替え(保存, 要素('h2', {}, 'ディスクと DB の保存先'), 節々.length > 0 && 図(節々.map(線 => ({ id: 線.id, 題: 線.label, 副: 線.kind === 'StorageVolume' ? '空き ' + 大きさ(今.volumes.find(先 => 先.root === 線.label)?.availableBytes) : 節の種類[線.kind], 色: 今.stores.some(店 => 線.id === 'volume:' + 店.volume) ? '注目' : '' })), 節々.filter(線 => 線.parentId).map(線 => ({ from: 線.parentId, to: 線.id })), { 名: 'ディスクのつながり' }).場所,
            一覧([{ 名: 'DB', 値: 行 => 行.databaseName }, { 名: '中身', 値: 行 => 行.role.startsWith('Table:') ? '表 ' + 行.role.slice(6) : 行.role }, { 名: '保存先', 値: 行 => 行.path }, { 名: '操作', 値: 行 => 移せるか(行) ? ボタン('別のディスクと比べる・移す', () => 移す(行), '控えめ') : '' }], 今.stores, { 空: '公開した DB の保存先はありません。' }),
            移動.length > 0 && [要素('h2', {}, '表の移動'), 一覧([{ 名: '表', 値: 行 => 行.table }, { 名: '移動先', 値: 行 => 行.destinationVolume }, { 名: '状態', 値: 行 => (移動の状態[行.state] ?? 行.state) + (行.error ? ': ' + 行.error : '') }, { 名: '全体の時間 (ms)', 値: 行 => 行.measurement?.transferMilliseconds ?? '' }, { 名: '書き込みを止めた時間 (ms)', 値: 行 => 行.measurement?.writePauseMilliseconds ?? '' }], 移動)],
            今.numaCountDecisions?.length > 0 && [要素('h2', {}, 'NUMA への固定の判断'), 一覧([{ 名: '時刻', 値: 行 => 日時(行.observedAt) }, { 名: '表の番号', 値: 行 => 行.tableId }, { 名: '区画', 値: 行 => 行.partition }, { 名: '結果', 値: 行 => 行.outcome }, { 名: '固定なし (ms)', 値: 行 => 行.baselineMilliseconds ?? '' }, { 名: '固定あり (ms)', 値: 行 => 行.candidateMilliseconds ?? '' }], 今.numaCountDecisions)]);
        if (動いている && !消えた) {
            setTimeout(() => !消えた && 保存先を描く(), 2000);
        }
    }
    const 候補 = 店 => 今.volumes.filter(先 => 先.root !== 店.volume && 先.placementIdentity && (先.placementAllowed || (店.dedicated && 先.storeMoveAllowed)));
    const 移せるか = 店 => 店.dedicated && 店.role.startsWith('Table:') && 候補(店).length > 0;
    async function 移す(店) {
        const 選択 = 要素('select', { 'aria-label': '移動先' }, 候補(店).map((先, 番号) => 要素('option', { value: String(番号) }, `${先.root}（空き ${大きさ(先.availableBytes)}）`)));
        const 操作 = await 確認('別のディスクと比べる・移す', 要素('div', {}, 要素('p', {}, `${店.databaseName} の ${店.role.slice(6)}`), 要素('label', {}, '移動先 ', 選択), 要素('p.薄い', {}, '比較では元の表を変えません。移動中も DB は使えますが、切り替えの間だけ書き込みを止めます。')), [{ 文: '読む速さを比べる', 値: '比べる', 組: '控えめ' }, { 文: '移す', 値: '移す', 組: '危険' }], 文脈.対象名);
        const 先 = 候補(店)[Number(選択.value)];
        const 表 = 店.role.slice(6);
        if (操作 === '比べる') {
            const 受けた = await 作業.実行('両方のディスクに写しを作り、読む速さを比べています。', 残り => 管理('storePlacementComparison', { databaseId: 店.databaseId, table: 表, publishedVersion: 店.publishedVersion, sourcePath: 店.path, candidateVolume: 先.root, candidateIdentity: 先.placementIdentity, placementFingerprint: 今.placementFingerprint, run: true }, 残り), { 中止できる: true });
            if (受けた?.comparison) {
                作業.知らせる('比べ終わりました。');
                入れ替え(測った, 要素('h2', {}, `${表} を読む速さ`), 一覧([{ 名: '場所', 値: 行 => 行.candidate ? 受けた.comparison.candidateVolume : 受けた.comparison.sourceVolume + '（今）' }, { 名: '回', 値: 行 => 行.iteration }, { 名: '時間 (ms)', 値: 行 => 行.readMilliseconds }], 受けた.comparison.trials));
            }
        } else if (操作 === '移す' && await 作業.実行('移動を始めています。', 残り => 管理('startStoreMove', { id: crypto.randomUUID(), databaseId: 店.databaseId, table: 表, sourcePath: 店.path, destinationVolume: 先.root, destinationIdentity: 先.placementIdentity }, 残り))) {
            await 保存先を描く();
        }
    }
    function 観測を描く() {
        const 値 = (回, 線) => {
            const 点 = 回?.samples.find(項目 => 項目.laneId === 線.id && 項目.value !== null);
            return 点 ? (線.unit === 'Bytes' ? 大きさ(点.value) : 線.unit === 'BytesPerSecond' ? 大きさ(点.value) + '/秒' : 小数(点.percent ?? 点.value) + (点.percent !== null ? ' %' : ' ' + 線.unit)) : '';
        };
        const 動いた = (回, 線) => 回?.samples.some(項目 => 項目.laneId === 線.id && 項目.value > 0);
        const 行々 = 今.lanes.filter(線 => 動いた(今, 線) || 動いた(前, 線)).sort((左, 右) => 左.kind.localeCompare(右.kind) || 左.label.localeCompare(右.label, 'ja', { numeric: true }));
        入れ替え(観測, 要素('details', { open: true }, 要素('summary', {}, `今の使用量（${日時(今.finished)}）`), 一覧([{ 名: '資源', 値: 行 => 行.label }, { 名: '今', 値: 行 => 値(今, 行) }, { 名: 前 ? '前（' + 日時(前.finished) + '）' : '前', 値: 行 => 値(前, 行) }], 行々), 要素('p.薄い', {}, '値が 0 の資源と、値を取れない資源は省いています。ディスクとネットワークの値には、ほかの処理の分も含まれます。')));
    }
    await 読む();
    return { 片付ける: () => { 消えた = true; } };
}
export const 画面 = { 物理構成: { 群: '観測', 題: () => 'PC の構成と保存先', 一つだけ: true, 描く } };
