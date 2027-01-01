import { 要素, ボタン, 文を変える, 入れ替え, 日時, 数 } from '../dom.js';
import { 一覧 } from '../grid.js';
import { 図, 時間の図, 折れ線 } from '../graph.js';
import { までの件数, ミリ秒 } from '../layout.js';
import { 種類, 方式, 状態, 理由, 校正項目, 根拠, 単位, 段階名, 段階キー, 層名, 結果名, 資源の範囲, 欠測の状態, 値の根拠, 記録の保存, 診断を文に, 文にする } from '../words.js';
import { IDE } from '../host.js';
import { 実行結果 } from './data.js';
import { 覚えた値, 覚える } from '../settings.js';

export const 小数 = 値 => typeof 値 === 'number' ? 値.toLocaleString('ja-JP', { maximumFractionDigits: 3 }) : '';
const 短い型 = 文 => 文?.replaceAll('global::', '') ?? '';
const 折り = (題, 文, 開く = false) => 文 && 要素('details', { open: 開く }, 要素('summary', {}, 題), 要素('pre', {}, 文));
/** 常には並べない、詳しい説明。押すと開く。 */
export const 説明 = (題, ...文々) => 要素('details.薄い', {}, 要素('summary', {}, 題), 文々.map(文 => 要素('p', {}, 文)));
/** 選べる項目が2つ以上あるときだけ、選択欄を出す。 */
function 切り替え(名, 項目々, 描く) {
    const 下 = 要素('div');
    const 選択 = 要素('select', { 'aria-label': 名, onchange: () => 出す() }, 項目々.map(({ 題 }, 番号) => 要素('option', { value: String(番号) }, 題)));
    const 出す = () => 入れ替え(下, 描く(項目々[Number(選択.value)].値));
    出す();
    return 要素('div', {}, 項目々.length > 1 && 要素('div.道具', {}, 要素('label', {}, 名 + ' ', 選択)), 下);
}

/** 図の上に、節を名前で探す欄を付ける。 */
function 探せる図(絵) {
    const 件 = 要素('span.薄い', { 'aria-live': 'polite' });
    const 欄 = 要素('input', { type: 'search', placeholder: '処理を探す', 'aria-label': '処理を探す', oninput: () => { const 結果 = 絵.探す(欄.value); 文を変える(件, 欄.value.trim() ? `${数(結果.件)} 件` : ''); } });
    return [要素('div.道具', {}, 欄, 件), 絵.場所];
}
const 計画の辺 = 計画 => 計画.edges ?? 計画.nodes.flatMap(節 => 節.inputs.map(from => ({ from, to: 節.id, kind: '' })));
/** 計画1つ。層を切り替えながら、処理のつながりと、選んだ処理の詳しい値を出す。 */
function 計画図(計画, 選んだ) {
    const 辺々 = 計画の辺(計画);
    const 層々 = Object.keys(層名).filter(層 => 計画.nodes.some(節 => 節.layer === 層));
    const 最初 = 層々.indexOf('Selected');
    if (最初 > 0) {
        層々.unshift(...層々.splice(最初, 1));
    }
    return 切り替え('見る段階', 層々.map(層 => ({ 題: 層名[層], 値: 層 })), 層 => {
        const 詳細 = 要素('div');
        const 節々 = 計画.nodes.filter(節 => 節.layer === 層);
        const 絵 = 図(節々.map(節 => ({ id: 節.id, 題: 節.label || 節.kind, 副: 節.kind + (節.outputType ? '・' + 短い型(節.outputType) : ''), 色: 節.properties['OptimizationDecision.Site'] ? '注目' : 節.inputs.length === 0 ? '入力' : '', 節 })),
            辺々.map(辺 => ({ ...辺, 文: 辺.inputRole ?? '' })), {
                名: '実行計画', 選ぶ: ({ 節 }) => {
                    入れ替え(詳細, 要素('h2', {}, 節.label || 節.kind),
                        節.properties['Calibration.JoinLookup.Requirement'] === 'None' && 要素('p', {}, 'この結合の方式は、コードを作るときに決まりました。校正や比較は要りません。'),
                        節.sourcePath && !節.sourcePath.endsWith('.g.cs') && 要素('div.道具', {}, ボタン('ソースを開く', () => IDE('openSource', { file: 節.sourcePath, start: 節.start ?? 0, length: 節.length ?? 0 }), '控えめ'), 要素('span.薄い', {}, '公開の後に変えた所では、位置がずれます。')),
                        一覧([{ 名: '項目', 値: ([項目]) => 項目 }, { 名: '値', 値: ([, 値]) => String(値) }], Object.entries({ 種類: 節.kind, ...節.properties }).filter(([, 値]) => 値 !== '')));
                    選んだ?.(節, 詳細);
                }
            });
        return [探せる図(絵), 詳細];
    });
}
/** 公開中のクエリ、またはその場のクエリの計画。 */
export function 計画を表示(結果, 選んだ) {
    const 選択 = 結果.selection;
    const 計画々 = [...選択.plans, 選択.unexpandedSourcePlan].filter(Boolean);
    if (計画々.length === 0) {
        return 要素('p.注意', {}, 選択.unavailableReason ?? '計画はありません。');
    }
    return [
        選択.unavailableReason && 要素('p.注意', {}, 選択.unavailableReason),
        選択.plans.length === 0 && 要素('p.薄い', {}, '最適化した処理へは展開していません。元の式だけを表示します。'),
        切り替え('計画', 計画々.map((計画, 番号) => ({ 題: 計画 === 選択.unexpandedSourcePlan ? '展開前の式' : `${番号 + 1}. ${計画.methodKey.split('(')[0].split('.').slice(-2).join('.')}`, 値: 計画 })), 計画 => [
            計画図(計画, 選んだ && ((節, 場所) => 選んだ(計画, 選択.planKeys?.[選択.plans.indexOf(計画)], 節, 場所))),
            計画.metadataComplete === false && 要素('p.注意', {}, `計画が大きいため、${計画.omittedNodeCount ?? 0} 個の処理を省いています。`),
            計画.diagnostics?.length > 0 && 要素('p.薄い', {}, 計画.diagnostics.map(項目 => typeof 項目 === 'string' ? 項目 : 項目.message).join('、')),
            折り('生成された C#', 計画.generatedCode?.bodyText)
        ]),
        結果.optimizationTrace && 最適化の記録(結果.optimizationTrace)
    ];
}
/** 最適化で何が変わったか。段階ごとの図と C#、書き換えの履歴を出す。 */
export function 最適化の記録(記録) {
    const 段々 = 段階キー.map((キー, 番号) => ({ 題: 段階名[番号], 値: { 図: 記録.StageGraphs?.[キー], C: 記録.Stages?.[キー] } })).filter(({ 値 }) => 値.図 || 値.C);
    const 要約 = 記録.Summary;
    return 要素('div', {}, 要素('h2', {}, '最適化の履歴'),
        要約 && 要素('p.薄い', {}, `書き換え ${数(要約.RewriteCount)} 回・最適化の通し ${数(要約.OptimizationPassCount)} 回` + (要約.AppliedRuleNames?.length > 0 ? '・使った規則: ' + 要約.AppliedRuleNames.join('、') : '')),
        記録.Events?.length > 0 && 要素('details', {}, 要素('summary', {}, `書き換えの記録 ${記録.Events.length} 件`),
            一覧(Object.keys(記録.Events[0]).map(名前 => ({ 名: 名前, 値: 行 => typeof 行[名前] === 'object' ? JSON.stringify(行[名前]) : String(行[名前] ?? '') })), 記録.Events)),
        段々.length > 0 && 段階を比べる(段々));
}
/** 段階を1つずつ見るか、前の段階と左右に並べる。並べたときは、前の段階に無い処理に印を付ける。 */
function 段階を比べる(段々) {
    const 下 = 要素('div');
    const 並べる = 要素('input', { type: 'checkbox' });
    const 選択 = 要素('select', { 'aria-label': '最適化の段階' }, 段々.map(({ 題 }, 番号) => 要素('option', { value: String(番号) }, 題)));
    const 欄 = 要素('label', {}, 並べる, ' 前の段階と並べる');
    const 出す = () => {
        const 番号 = Number(選択.value);
        const { 図: 絵, C } = 段々[番号].値;
        const 前 = 番号 > 0 ? 段々[番号 - 1] : null;
        欄.hidden = !前?.値.図 || !絵;
        const 比べる = 並べる.checked && !欄.hidden;
        const 一つ = (題, 図, 注目) => 要素('div', {}, 要素('h3', {}, 題), 探せる図(段階図(図, {}, 注目)));
        入れ替え(下, 比べる ? 要素('div.横並び', {}, 一つ(前.題, 前.値.図), 一つ(段々[番号].題, 絵, 増えた節(前.値.図, 絵))) : 絵 && 探せる図(段階図(絵)), 折り('この段階の C#', C, !絵));
    };
    選択.onchange = 出す;
    並べる.onchange = () => { 覚える('前の段階と並べる', 並べる.checked); 出す(); };
    出す();
    覚えた値('前の段階と並べる', false).then(値 => {
        並べる.checked = 値;
        出す();
    });
    return 要素('div', {}, 要素('div.道具', {}, 要素('label', {}, '最適化の段階 ', 選択), 欄), 下);
}
/** 前の段階に同じ種類と名前の処理が残っていない節。段階ごとに id が変わるので、id では比べない。 */
export function 増えた節(前, 後) {
    const 残り = new Map();
    const 鍵 = 節 => 節.Kind + '\n' + 節.Label;
    前.Nodes.forEach(節 => 残り.set(鍵(節), (残り.get(鍵(節)) ?? 0) + 1));
    return new Set(後.Nodes.filter(節 => {
        const 数え = 残り.get(鍵(節)) ?? 0;
        残り.set(鍵(節), 数え - 1);
        return 数え <= 0;
    }).map(節 => 節.Id));
}
function 段階図(絵, 名々 = {}, 注目 = new Set()) {
    const 辺々 = 絵.Nodes.flatMap(節 => 節.Inputs.map(from => ({ from, to: 節.Id })));
    return 図(絵.Nodes.map(節 => ({ id: 節.Id, 題: 節.Label || 節.Kind, 副: 名々[節.Id] ?? 節.Kind, 色: 注目.has(節.Id) ? '注目' : 節.Inputs.length === 0 ? '入力' : '' })), 辺々, { 名: '段階の図' });
}

/** 実行時に、どの方式をどんな理由で選んだか。 */
export function 判断を表示(記録) {
    if (!記録) {
        return null;
    }
    if (記録.schemaVersion !== 1) {
        return 要素('p.注意', {}, `最適化判断の記録形式 ${記録.schemaVersion} には対応していません。`);
    }
    return 要素('div', {}, 要素('h2', {}, '実行時に選んだ方式'), 記録.decisions.length === 0 && 要素('p.薄い', {}, 'この実行に、方式を選ぶ処理はありませんでした。'),
        記録.decisions.map(判断 => {
            const 名 = 値 => 文にする(方式, 値, 判断.kind);
            const 詳細 = [['選んだ方式', 判断.selectedRoute && 名(判断.selectedRoute)], ['実際に使った方式', 名(判断.actualRoute)], ['校正 ID', 判断.calibrationId], ['校正した日時', 日時(判断.calibrationMeasuredAt)], ['DB の設定の版', 判断.calibrationPolicyRevision], ['処理', 判断.nodeId ?? 判断.site], ['表の番号', 判断.tableId], ['区画', 判断.partition], ['読み取り版', 判断.readVersion], ['入力の保存先', 判断.sourceVolume], ['退避先', 判断.actualVolume], ['退避先の候補', 判断.candidateVolume], ['比べた方式', 判断.comparedRoutes?.map(名).join('、')]]
                .filter(([, 値]) => 値 !== null && 値 !== undefined && 値 !== '');
            return 要素('details', { open: true }, 要素('summary', {}, `${文にする(種類, 判断.kind)}: ${名(判断.actualRoute)}`), 要素('p', {}, 文にする(理由, 判断.reason)),
                一覧([{ 名: '項目', 値: ([項目]) => 項目 }, { 名: '値', 値: ([, 値]) => String(値) }], 詳細),
                判断.candidates.length > 0 && 一覧([{ 名: '候補', 値: 行 => 名(行.route) }, { 名: '状態', 値: 行 => 文にする(状態, 行.status) }, { 名: '理由', 値: 行 => 文にする(理由, 行.reason) }], 判断.candidates),
                判断.calibration?.length > 0 && 一覧([{ 名: '校正値と条件', 値: 行 => 文にする(校正項目, 行.name) }, { 名: '値', 値: 行 => `${小数(行.value)} ${文にする(単位, 行.unit)}` }, { 名: '根拠', 値: 行 => 文にする(根拠, 行.evidence) }], 判断.calibration));
        }),
        記録.droppedDecisions > 0 && 要素('p.注意', {}, `上限に達したため、${数(記録.droppedDecisions)} 件の判断は記録していません。`));
}
/** 全体の時間と件数。 */
export function 統計を表示(観測) {
    return 観測 && [一覧([{ 名: '項目', 値: ([項目]) => 項目 }, { 名: '値', 値: ([, 値]) => 値 }], [
        ['全体の時間', 小数(ミリ秒(観測.elapsed)) + ' ms'], ['順番待ち', 小数(ミリ秒(観測.databaseGateWait)) + ' ms'],
        ['最初の行が出るまで', 観測.timeToFirstOutput ? 小数(ミリ秒(観測.timeToFirstOutput)) + ' ms' : '行なし'],
        ['取り出した行', 数(観測.observedOutputCount)], ['表示した行', 数(観測.returnedOutputCount) + (観測.isPartial ? '（途中まで）' : '')], ...観測.outcome ? [['結果', (結果名[観測.outcome] ?? 観測.outcome) + (観測.errorCode ? ' ' + 観測.errorCode : '')]] : []]), 時間の帯(観測)];
}
/** 実行の始まりから終わりまでを、順番待ちと、最初の行が出るまでに分けて描く。どれも実測の時刻。 */
function 時間の帯(観測) {
    const 全体 = ミリ秒(観測.elapsed);
    const 待ち始め = 観測.gateWaitStartedOffset ? ミリ秒(観測.gateWaitStartedOffset) : null;
    const 棒 = (名, 始, 終) => ({ 名, 棒々: [{ 始, 終, 文: `${名}: ${小数(始)} ms から ${小数(終)} ms まで（${小数(終 - 始)} ms）` }] });
    return 全体 > 0 && 時間の図([棒('実行の全体', 0, 全体), 待ち始め !== null && 棒('順番待ち', 待ち始め, 待ち始め + ミリ秒(観測.databaseGateWait)), 観測.timeToFirstOutput && 棒('最初の行が出るまで', 0, ミリ秒(観測.timeToFirstOutput))].filter(Boolean), 全体, { 名: '実行の時間の内訳' });
}
/** 計測した処理が、この計画のものか。本体とソースの位置まで同じ計画にだけ重ねる。 */
const 計画の処理か = (計画, 対象) => 対象.methodKey === 計画.methodKey && 対象.sourceHash === 計画.sourceHash && 対象.generatedBodyHash === 計画.generatedBodyHash
    && Boolean(計画.callSite && 対象.callSite) && ['path', 'start', 'length', 'caller'].every(項目 => 計画.callSite[項目] === 対象.callSite[項目]);
/** 計画の処理ごとに、実測した時間と行数をまとめる。返り値は、節の id から文への対応。 */
export function 実測を重ねる(計画, 計測) {
    const 節々 = new Map(計画.nodes.filter(節 => 節.layer === 'Selected').map(節 => [節.id, 節]));
    const 区間々 = new Map();
    const 条件々 = new Map();
    const ためる = (組, id, 値) => 組.set(id, [...組.get(id) ?? [], 値]);
    for (const 行 of 計測.regions.filter(行 => 計画の処理か(計画, 行.target))) {
        if (['Fragment', 'PipelineStage'].includes(節々.get(行.target.nodeId)?.kind)) {
            ためる(区間々, 行.target.nodeId, 行);
            行.whereCounts?.filter(件 => 節々.get(件.nodeId)?.kind === 'PipelineStage' && 節々.get(件.nodeId).label === 'Where').forEach(件 => ためる(条件々, 件.nodeId, 件));
        }
    }
    const 計 = (行々, 項目) => 行々.reduce((和, 行) => 和 + 行[項目], 0);
    const 文々 = new Map([...区間々].map(([id, 行々]) => {
        const 時間 = 行々.reduce((和, 行) => 和 + (行.endTimestamp - 行.startTimestamp), 0) * 1000 / 計測.stopwatchFrequency;
        return [id, `実測 ${行々.length > 1 ? `${数(行々.length)} 回の合計 ` : ''}${小数(時間)} ms` + (行々.every(行 => 行.outputCountKnown) ? `・出力 ${数(計(行々, 'outputCount'))}` : '')];
    }));
    条件々.forEach((件々, id) => 文々.set(id, `実測 ${数(計(件々, 'inputCount'))} → ${数(計(件々, 'outputCount'))} 行`));
    // 測った処理から出る線は、出した行の数で太くする。
    文々.行数 = new Map([...[...区間々].filter(([, 行々]) => 行々.every(行 => 行.outputCountKnown)).map(([id, 行々]) => [id, 計(行々, 'outputCount')]),
        ...[...条件々].map(([id, 件々]) => [id, 計(件々, 'outputCount')])]);
    return 文々;
}
/** 計測した処理を含む計画だけを、処理ごとの実測を書き込んで描く。 */
export function 実測の計画を表示(計測, 計画々) {
    const 有る = 計画々.map(計画 => ({ 計画, 実測: 実測を重ねる(計画, 計測) })).filter(({ 実測 }) => 実測.size > 0);
    const 重なった = 計測.regions.filter(行 => 計画々.some(計画 => 計画の処理か(計画, 行.target))).length;
    return 要素('div', {}, 要素('h2', {}, '計画に重ねた実測'),
        有る.length === 0 ? 要素('p.薄い', {}, '計測した処理に対応する計画がありません。') : [要素('p.薄い', {}, '「実測」と書いた処理は、この実行で測った値です。ほかの処理は測っていません。線の太さは、流れた行の数です。'),
            切り替え('計画', 有る.map(({ 計画, 実測 }, 番号) => ({ 題: `${番号 + 1}. ${計画.methodKey.split('(')[0].split('.').slice(-2).join('.')}`, 値: { 計画, 実測 } })), ({ 計画, 実測 }) => {
                const 節々 = 計画.nodes.filter(節 => 節.layer === 'Selected');
                const 辺々 = 計画の辺(計画);
                const 絵 = 図(節々.map(節 => ({ id: 節.id, 題: 節.label || 節.kind, 副: 実測.get(節.id) ?? 節.kind, 色: 実測.has(節.id) ? '注目' : 節.inputs.length === 0 ? '入力' : '' })), 辺々, { 名: '実測を重ねた計画' });
                絵.太くする(new Map(辺々.filter(({ from }) => 実測.行数.has(from)).map(({ from, to }) => [from + '\n' + to, { 値: 実測.行数.get(from), 文: `${数(実測.行数.get(from))} 行` }])));
                return 探せる図(絵);
            })],
        重なった < 計測.regions.length && 要素('p.薄い', {}, `計画と結び付けられない処理が ${数(計測.regions.length - 重なった)} 件あります。`));
}
/** 生成された処理ごとの時間と、入出力の件数。時刻は、実行の始まりを 0 とする。 */
export function 演算を表示(計測) {
    if (!計測) {
        return null;
    }
    const 時 = 値 => (値 - 計測.queryStartedTimestamp) * 1000 / 計測.stopwatchFrequency;
    const 長さ = Math.max(0, ...計測.regions.map(行 => 時(行.endTimestamp)));
    return 要素('div', {}, 計測.regions.length > 0 && [要素('h2', {}, '処理ごとの時間'),
        時間の図(計測.regions.map(行 => ({ 名: `${行.target.nodeId}（スレッド ${行.managedThreadId}）`, 棒々: [{ 始: 時(行.startTimestamp), 終: 時(行.endTimestamp), 文: `${小数(時(行.endTimestamp) - 時(行.startTimestamp))} ms・入力 ${行.inputCountKnown ? 数(行.inputCount) : '不明'}・出力 ${行.outputCountKnown ? 数(行.outputCount) : '不明'}` }] })), 長さ),
        一覧([{ 名: '処理', 値: 行 => 行.target.nodeId }, { 名: 'スレッド', 値: 行 => 行.managedThreadId }, { 名: '時間 (ms)', 値: 行 => 時(行.endTimestamp) - 時(行.startTimestamp) }, { 名: '入力', 値: 行 => 行.inputCountKnown ? 行.inputCount : '不明' }, { 名: '出力', 値: 行 => 行.outputCountKnown ? 行.outputCount : '不明' }, { 名: '結果', 値: 行 => 結果名[行.outcome] ?? 行.outcome }], 計測.regions),
        計測.regions.some(行 => 行.whereCounts) && 一覧([{ 名: '条件', 値: 行 => 行.nodeId }, { 名: '調べた行', 値: 行 => 行.inputCount }, { 名: '残った行', 値: 行 => 行.outputCount }, { 名: '除いた行', 値: 行 => 行.inputCount - 行.outputCount }], 計測.regions.flatMap(行 => 行.whereCounts ?? []))],
    計測.regions.length === 0 && 要素('p.薄い', {}, 'この実行では、処理ごとの時間を記録できませんでした。'),
    計測.droppedRegions > 0 && 要素('p.注意', {}, `上限に達したため、${数(計測.droppedRegions)} 件の処理は記録していません。`), 判断を表示(計測.optimizationDecisions));
}

const 資源の種類 = { CPU: 'CPU', Memory: 'メモリ', NUMA: 'NUMA', Storage: 'ディスク', NIC: 'ネットワーク', GPU: 'GPU' };
/** 資源の使用量を、時間に沿った濃さで表す。割合が分からない資源は、その資源の最大値に対する濃さにする。 */
export function 資源を表示(記録) {
    if (!記録) {
        return null;
    }
    const 時 = 値 => (値 - 記録.clock.anchorTimestamp) * 1000 / 記録.clock.ticksPerSecond;
    const 組 = new Map(記録.lanes.map(線 => [線.id, []]));
    記録.samples.filter(点 => 点.value !== null).forEach(点 => 組.get(点.laneId)?.push(点));
    const 有る = 記録.lanes.filter(線 => 組.get(線.id).some(点 => 点.value > 0));
    const 長さ = Math.max(0, ...記録.samples.map(点 => 時(点.endTimestamp)));
    const 選べる = (行々, 項目, 名々) => {
        const 値々 = [...new Set(行々.map(行 => 行[項目]))];
        return [...値々.length > 1 ? [{ 題: 'すべて', 値: null }] : [], ...値々.map(値 => ({ 題: 名々[値] ?? 値, 値 }))];
    };
    const 点の文 = (線, 点) => `${線.label}: ${小数(点.value)} ${線.unit}` + (点.percent !== null ? `（${小数(点.percent)}%）` : '') + `・${値の根拠[点.evidence] ?? 点.evidence}` + (点.aggregation === 'Instant' ? '・その時点の値' : '・区間の値');
    const 描く = 線々 => 時間の図(線々.map(線 => {
        const 点々 = 組.get(線.id);
        const 最大 = Math.max(...点々.map(点 => 点.value));
        return { 名: 線.label, 棒々: 点々.map(点 => ({ 始: 時(点.startTimestamp), 終: 時(点.endTimestamp), 濃さ: 点.percent !== null ? 点.percent / 100 : 点.value / 最大, 文: 点の文(線, 点) })) };
    }), 長さ, { 名: '資源の使用' });
    return 要素('div', {}, 要素('h2', {}, '資源の使用'), 有る.length === 0 && 要素('p.薄い', {}, '値を取れた資源はありません。計測の間隔より短い実行では、値が出ないことがあります。'),
        有る.length > 0 && 切り替え('だれの使用量か', 選べる(有る, 'scope', 資源の範囲), 範囲 => {
            const 中 = 有る.filter(線 => !範囲 || 線.scope === 範囲);
            return 切り替え('資源の種類', 選べる(中, 'kind', 資源の種類), 種 => 描く(中.filter(線 => !種 || 線.kind === 種)));
        }),
        欠測を表示(記録), 割合の分母(有る),
        記録.droppedSamples > 0 && 要素('p.注意', {}, `上限に達したため、${数(記録.droppedSamples)} 件の値は記録していません。`),
        説明('この値について', '濃い所ほど、使用量が多い時間です。割合が分からない資源は、その資源の最大値に対する濃さで表します。', 'PC 全体と Server のプロセスの値には、同じ時間に動いたほかの処理も含まれます。'),
        記録.persistence && 要素('p.薄い', {}, `この記録: ${記録の保存[記録.persistence.state] ?? 記録.persistence.state}` + (記録.persistence.reason ? `（${記録.persistence.reason}）` : '')),
        記録.diagnostics?.length > 0 && 要素('details', {}, 要素('summary', {}, `記録についての注意 ${数(記録.diagnostics.length)} 件`), 記録.diagnostics.map(文 => 要素('p', { title: 文 }, 診断を文に(文)))));
}
/** 値を取れなかった資源を、状態と理由ごとに数える。 */
function 欠測を表示(記録) {
    const 名々 = new Map(記録.lanes.map(線 => [線.id, 線.label]));
    const 組々 = new Map();
    for (const 点 of 記録.samples.filter(点 => 点.value === null)) {
        const 鍵 = [点.laneId, 点.state, 点.missingReason].join('\n');
        const 行 = 組々.get(鍵) ?? { 名: 名々.get(点.laneId) ?? 点.laneId, 状態: 欠測の状態[点.state] ?? 点.state, 理由: 点.missingReason ?? '', 件: 0 };
        行.件++;
        組々.set(鍵, 行);
    }
    return 組々.size > 0 && 要素('details', {}, 要素('summary', {}, `値を取れなかった資源 ${数(new Set([...組々.values()].map(行 => 行.名)).size)} 個`), 一覧([{ 名: '資源', 値: 行 => 行.名 }, { 名: '状態', 値: 行 => 行.状態 }, { 名: '記録された理由', 値: 行 => 行.理由 }, { 名: '回数', 値: 行 => 行.件 }], [...組々.values()]));
}
/** 割合が、何に対する割合か。 */
function 割合の分母(線々) {
    const 有る = 線々.filter(線 => 線.percentBasis);
    return 有る.length > 0 && 要素('details', {}, 要素('summary', {}, '割合の分母'), 一覧([{ 名: '資源', 値: 行 => 行.label }, { 名: '100% にあたる量', 値: 行 => 行.percentBasis.capacity === null ? '不明' : `${小数(行.percentBasis.capacity)} ${行.percentBasis.unit}` }, { 名: '説明', 値: 行 => 行.percentBasis.description }], 有る));
}

/** 段階ごとの実行を比べる。 */
export function 段階比較を表示(比較) {
    if (!比較) {
        return null;
    }
    const できた = 比較.executions.filter(行 => 行.elapsedMilliseconds !== null);
    return 要素('div', {}, 要素('h2', {}, '最適化の段階ごとの比較'),
        一覧([{ 名: '段階', 値: 行 => 段階名[行.stage] }, { 名: '時間 (ms)', 値: 行 => 行.elapsedMilliseconds ?? '' }, { 名: '取り出した行', 値: 行 => 行.observedOutputCount ?? '' }, { 名: '実行できない理由', 値: 行 => 行.unavailableReason ?? 行.errorType ?? '' }], 比較.executions),
        できた.length > 0 && 切り替え('詳しく見る段階', できた.map(行 => ({ 題: 段階名[行.stage], 値: 行 })), 行 => [
            行.replay && 再生(行.replay, 比較.trace?.StageGraphs?.[段階キー[行.stage]] && 段階図(比較.trace.StageGraphs[段階キー[行.stage]])), 行.result && 要素('details', {}, 要素('summary', {}, 'この段階の結果'), 実行結果(行.result))]),
        比較.trace && 最適化の記録(比較.trace), 判断を表示(比較.optimizationDecisions));
}
/** 時刻 t までに、線ごとに流れた行。記録した時刻は先頭の数件だけなので、合計が無ければ「以上」にする。 */
export function 流れた量(流れ, 合計, t, 終わり) {
    const 量々 = new Map();
    for (const 演算 of 流れ) {
        for (const 元 of 演算.incoming ?? []) {
            const 総数 = 合計[演算.nodeId]?.incoming?.[元.sourceNodeId];
            const 値 = 終わり && 総数 !== undefined ? 総数 : までの件数(元.ticks, t);
            const 途中 = 値 === 元.ticks.length && 値 > 0 && (総数 === undefined ? !演算.complete : 総数 > 値);
            const 鍵 = 元.sourceNodeId + '\n' + 演算.nodeId;
            const 前 = 量々.get(鍵);
            const 和 = 値 + (前?.値 ?? 0);
            const 以上 = 途中 || Boolean(前?.以上);
            量々.set(鍵, { 値: 和, 以上, 文: `${数(和)} 行` + (以上 ? '以上' : '') });
        }
    }
    return 量々;
}
/** 実行履歴の記録を、その版の計画の図でたどる。 */
export function 履歴の再生(観測, 選択) {
    const 記録 = 観測.replay;
    const 有る = (選択?.plans ?? []).map((計画, 番号) => ({ 計画, 流れ: (記録?.operatorFlows ?? []).filter(演算 => 演算.planKey === 選択.planKeys?.[番号]) })).filter(({ 流れ }) => 流れ.length > 0);
    if (有る.length === 0) {
        return 要素('p.薄い', {}, 記録?.operatorFlows?.length > 0 ? 'この実行の版の計画が読めないので、行の流れは出せません。' : '行の流れの記録はありません。「処理ごとの時間」で実行した分に残ります。');
    }
    return 切り替え('再生する計画', 有る.map((項目, 番号) => ({ 題: `${番号 + 1}. ${項目.計画.methodKey.split('(')[0].split('.').slice(-2).join('.')}`, 値: 項目 })), ({ 計画, 流れ }) => {
        const 節々 = 計画.nodes.filter(節 => 節.layer === 'Selected');
        const 絵 = 図(節々.map(節 => ({ id: 節.id, 題: 節.label || 節.kind, 副: 節.kind, 色: 節.inputs.length === 0 ? '入力' : '' })), 計画の辺(計画), { 名: '行の流れの図' });
        return 再生({ durationTicks: ミリ秒(観測.elapsed) * 10000, outputTicks: 記録.outputTicks, outputComplete: 記録.complete, operatorRegions: [{ flows: 流れ }], scans: [] }, 絵);
    });
}
/** 記録した行の流れを、時間に沿ってたどる。 */
function 再生(記録, 図々) {
    const 刻み = 記録.durationTicks / 10000;
    const 流れ = 記録.operatorRegions?.flatMap(区間 => 区間.flows) ?? [];
    const 合計 = Object.assign({}, ...記録.operatorRegions?.map(区間 => 区間.totals ?? {}) ?? []);
    const 時計 = 要素('span.薄い');
    const 目盛 = 要素('input', { type: 'range', min: '0', max: '1000', value: '1000', 'aria-label': '再生する時刻', oninput: () => { 止める(); 描く(); } });
    let 動き = null;
    const 押す = ボタン('再生', () => {
        if (動き) {
            止める();
            return;
        }
        const 始 = performance.now() - (Number(目盛.value) >= 1000 ? 0 : Number(目盛.value) * 5);
        const 進む = 今 => {
            目盛.value = String(Math.min(1000, (今 - 始) / 5));
            描く();
            動き = Number(目盛.value) < 1000 && 目盛.isConnected ? requestAnimationFrame(進む) : null;
            文を変える(押す, 動き ? '止める' : '再生');
        };
        動き = requestAnimationFrame(進む);
    }, '控えめ');
    function 止める() {
        cancelAnimationFrame(動き);
        動き = null;
        文を変える(押す, '再生');
    }
    function 描く() {
        const t = Number(目盛.value) / 1000 * 記録.durationTicks;
        const 終わり = Number(目盛.value) >= 1000;
        const 件 = までの件数(記録.outputTicks, t);
        時計.textContent = `${小数(t / 10000)} / ${小数(刻み)} ms・結果 ${数(件)} 行`;
        for (const 演算 of 流れ) {
            const 出た = までの件数(演算.outputTicks, t);
            // 途中の時刻は先頭の数件だけを記録している。それより後は、終わりの合計だけが分かる。
            const 途中 = 出た === 演算.outputTicks.length && 出た > 0 && (合計[演算.nodeId] ? 合計[演算.nodeId].output > 出た : !演算.complete);
            図々?.副を変える(演算.nodeId, 終わり && 合計[演算.nodeId] ? `出力 ${数(合計[演算.nodeId].output)} 行` : `出力 ${数(出た)} 行` + (途中 ? '以上' : ''));
            for (const 元 of 演算.incoming ?? []) {
                const 直近 = までの件数(元.ticks, t) - までの件数(元.ticks, t - 記録.durationTicks * 0.02);
                図々?.光らせる(元.sourceNodeId, 演算.nodeId, !終わり && 直近 > 0);
            }
        }
        図々?.太くする(流れた量(流れ, 合計, t, 終わり));
    }
    描く();
    const 線 = (名, 時刻々) => ({ 名, 点々: [[0, 0], ...時刻々.filter((_, 番号) => 番号 % Math.ceil(時刻々.length / 200) === 0 || 番号 === 時刻々.length - 1).map(時 => [時 / 10000, までの件数(時刻々, 時)])] });
    return 要素('div', {}, 要素('h2', {}, '行の流れ'), 要素('div.再生', {}, 押す, 目盛, 時計), 図々?.場所,
        折れ線([...記録.scans.map((読み, 番号) => 線(`読み取り ${番号 + 1}`, 読み.emissionTicks)), 線('結果', 記録.outputTicks)].filter(({ 点々 }) => 点々.length > 1), { 横: 値 => 小数(値) + ' ms', 縦: 値 => 数(Math.round(値)) + ' 行', 名: '時間と行数' }),
        記録.scans.length > 0 && 一覧([{ 名: '読み取り', 値: 行 => 行.番号 }, { 名: '取り出した行', 値: 行 => 行.recordsEmitted }, { 名: 'ディスクから読んだページ', 値: 行 => 行.events.filter(項目 => 項目.kind === 'ReadRequested').length }, { 名: 'うち先読み', 値: 行 => 行.events.filter(項目 => 項目.kind === 'ReadRequested' && 項目.readAhead).length }], 記録.scans.map((読み, 番号) => ({ ...読み, 番号: 番号 + 1 }))),
        記録.droppedScanEvents > 0 && 要素('p.注意', {}, `読み取りの記録を ${数(記録.droppedScanEvents)} 件省いています。`), !記録.outputComplete && 要素('p.薄い', {}, '表示する行数に達したところで、読み取りを終えています。'));
}
