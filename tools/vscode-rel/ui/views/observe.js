import { 要素, ボタン, 入れ替え, 作業欄, 日時, 数, 確認 } from '../dom.js';
import { 一覧 } from '../grid.js';
import { 中央値 } from '../layout.js';
import { 引数の入力, 引数を読む, 実行結果 } from './data.js';
import { 計画を表示, 統計を表示, 演算を表示, 資源を表示, 段階比較を表示 } from './plan.js';
import { 比較方式, 結果名, 区間名, 区切り名 } from '../words.js';
import { 画面 as 物理 } from './physical.js';

/** ビューと関数から、調べる対象を1つ選ぶ欄。選ぶたびに 変わった(対象) を呼ぶ。 */
async function 対象の選択(文脈, 最初, 変わった) {
    const DB = await 文脈.DB();
    const 対象々 = [];
    for (const { name: schema } of (await 文脈.要求('schemas', { databaseId: DB.id })).items) {
        const { items } = await 文脈.要求('objects', { databaseId: DB.id, schema });
        対象々.push(...items.filter(項目 => 項目.kind === 'View' || 項目.kind.endsWith('Function')).map(項目 => ({ id: 項目.id, 名: (項目.schema ? 項目.schema + '.' : '') + 項目.name, 種類: 項目.kind })));
    }
    const 欄 = 要素('select', { 'aria-label': '調べるビューまたは関数', onchange: () => 変わった(対象々[Number(欄.value)], DB) }, 対象々.map((対象, 番号) => 要素('option', { value: String(番号) }, 対象.名 + (対象.種類 === 'View' ? '' : '()'))));
    const 選ぶ = async id => {
        const 番号 = Math.max(0, 対象々.findIndex(対象 => 対象.id === id));
        if (対象々.length > 0) {
            欄.value = String(番号);
            await 変わった(対象々[番号], DB);
        }
    };
    return { 欄: 対象々.length > 0 ? 要素('label', {}, '対象 ', 欄) : 要素('p.薄い', {}, 'ビューと関数はありません。'), 選ぶ, 開始: () => 選ぶ(最初) };
}
const 受け取り = 選択 => ({ 受け取る: ({ id }) => id && 選択.選ぶ(id) });

async function 計画を描く(場所, { id }, 文脈) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    const 選択 = await 対象の選択(文脈, id, async (対象, DB) => {
        const 結果 = await 作業.実行('計画を読んでいます。', 残り => 文脈.管理('queryPlans', { definitionId: DB.definitionId, objectId: 対象.id, expectedVersion: DB.version, includeGeneratedCode: true, includeOptimizationTrace: true }, { ...残り, 長い: true }), { 中止できる: true });
        入れ替え(下, 結果 && 計画を表示(結果, (計画, 鍵, 節, 詳細) => {
            if (鍵 && 節.properties['OptimizationDecision.Comparison'] === 'ScopedImportedJoin') {
                const 枠 = 要素('div');
                詳細.append(枠);
                結合を比べる(枠, 文脈, { database: DB.name, objectId: 対象.id, arguments: [], limit: 1000, expectedVersion: 結果.version, expectedArtifactHash: 結果.artifactHash }, { planKey: 鍵, nodeId: 節.id }, 節.properties['OptimizationDecision.Pinning'] === 'ReadSnapshot');
            }
        }));
    });
    入れ替え(場所, 要素('div.道具', {}, 選択.欄), 作業.場所, 下);
    await 選択.開始();
    return 受け取り(選択);
}
/** 1つの結合を、方式を固定して繰り返し実行して比べる。結果は DB に残り、通常の実行の方式を固定できる。 */
async function 結合を比べる(場所, 文脈, 基本, 結合, 固定できる) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    入れ替え(場所, 要素('h2', {}, '結合方式の比較'), 要素('div.道具', {}, ボタン('方式を変えて比べる', () => 送る('結合方式を比べています。', {}))), 作業.場所, 下);
    async function 送る(文, 追加) {
        const 受けた = await 作業.実行(文, 残り => 文脈.要求('executeObject', { ...基本, joinBenchmark: { ...結合, ...追加 } }, { ...残り, 長い: true }), { 中止できる: true });
        if (受けた) {
            描く(受けた.joinBenchmark, 受けた.joinPin);
        }
    }
    function 描く(記録, 固定) {
        const 方式々 = [...new Set(記録?.result.trials.map(行 => 行.mode) ?? [])].map(名 => ({ 名, 初回: 記録.result.trials.find(行 => 行.mode === 名 && 行.iteration === 0), 後: 記録.result.trials.filter(行 => 行.mode === 名 && 行.iteration > 0) }));
        const 選択 = 要素('select', { 'aria-label': '固定する方式' }, ['Hash', 'PrimaryKey'].map(値 => 要素('option', { value: 値 }, 比較方式[値])));
        入れ替え(下, !記録 && 要素('p.薄い', {}, 'この結合の比較結果は、まだありません。'),
            記録 && [要素('p', {}, `${日時(記録.startedAt)}・どの方式でも、${数(記録.result.rows)} 行の値と順序が一致しました。`),
                一覧([{ 名: '方式', 値: 行 => (比較方式[行.名] ?? 行.名) }, { 名: '実際に使った方式', 値: 行 => [...new Set(行.後.map(回 => 経路の名(回.route)))].join('、') }, { 名: '1回目 (ms)', 値: 行 => 行.初回?.milliseconds ?? '' }, { 名: '2回目以降の中央値 (ms)', 値: 行 => 中央値(行.後.map(回 => 回.milliseconds)) ?? '' }, { 名: '確保したメモリの中央値 (B)', 値: 行 => 中央値(行.後.map(回 => 回.threadAllocatedBytes)) ?? '' }], 方式々),
                記録.result.lookupStageObservations?.length > 0 && 要素('details', {}, 要素('summary', {}, '探す表の作成と、行の取り出し'), 一覧([{ 名: '方式', 値: 行 => 比較方式[行.mode] ?? 行.mode }, { 名: '回', 値: 行 => 行.iteration }, { 名: '表の作成 (ms)', 値: 行 => 行.lookupBuildMilliseconds ?? '対象外' }, { 名: '最初の行まで (ms)', 値: 行 => 行.firstRowMilliseconds ?? '' }, { 名: '全部の行 (ms)', 値: 行 => 行.totalMilliseconds ?? '' }], 記録.result.lookupStageObservations))],
            固定できる && [要素('h2', {}, '通常の実行で使う方式'), 要素('p', {}, 固定 ? `${比較方式[固定.route] ?? 固定.route} に固定しています（${日時(固定.appliedAt)}）。` : '固定していません。実行のたびに選びます。'),
                要素('div.道具', {}, 記録 && [選択, ボタン('固定する', () => 変える(選択.value, 記録, 固定), '控えめ')], 固定 && ボタン('固定をやめる', () => 変える(null, null, 固定), '控えめ'))]);
    }
    async function 変える(route, 記録, 固定) {
        if (文脈.対象 !== 'production' || await 確認('運用用の実行の方式を変えますか？', 要素('p', {}, 'この版のこの結合を、次の実行から指定した方式で動かします。結果の行は変わりません。'), [{ 文: '変える', 値: true, 組: '危険' }], 文脈.対象名)) {
            await 送る('方式の設定を変えています。', { changePin: { route, benchmarkId: 記録?.id ?? null, expectedPinId: 固定?.id ?? null } });
        }
    }
    await 送る('前の比較を読んでいます。', { readSaved: true });
}

/** 記録される経路名には選んだ事情も付くので、先頭の方式だけを文にする。 */
const 経路の名 = 経路 => [['HashReserved', '予約付きハッシュ結合'], ['Reserved', '予約付きハッシュ結合'], ['Hash', 'ハッシュ結合'], ['PrimaryKey', '主キー探索'], ['EmptyRight', '右入力が空なので終了']].find(([頭]) => 経路.startsWith(頭))?.[1] ?? 経路;

async function 計測を描く(場所, { id }, 文脈) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    const 引数の場所 = 要素('div');
    let 今 = null;
    const 選び = (名, 項目々) => 要素('select', { 'aria-label': 名 }, 項目々.map(([値, 文]) => 要素('option', { value: 値 }, 文)));
    const 詳しさ = 選び('時間の計測', [['1', '全体の時間'], ['2', '処理ごとの時間'], ['0', '計測しない']]);
    const 途中 = 選び('途中経過の記録', [['', '記録しない'], ['0', '一定の間隔'], ['1', '区切りごと（すべて残す）']]);
    const 資源 = 選び('資源の記録', [['', '記録しない'], ['00:00:00.1000000', '0.1 秒ごと'], ['00:00:01', '1 秒ごと']]);
    const 段階 = 要素('input', { type: 'checkbox' });
    const 計測あり = 要素('input', { type: 'checkbox', checked: true, onchange: () => { 流れ.disabled = !計測あり.checked; } });
    const 流れ = 要素('input', { type: 'checkbox', checked: true });
    const 選択 = await 対象の選択(文脈, id, async (対象, DB) => {
        const 詳細 = await 作業.実行('引数を読んでいます。', 残り => 文脈.要求('objectDetails', { databaseId: DB.id, objectId: 対象.id }, 残り));
        今 = 詳細 && { 対象, DB, 詳細, 欄々: new Map() };
        入れ替え(引数の場所, 今 && 引数の入力(詳細.parameters, 今.欄々));
        入れ替え(下);
    });
    入れ替え(場所, 要素('div.道具', {}, 選択.欄), 引数の場所,
        要素('div.欄', {}, 要素('label', {}, '時間'), 詳しさ, 要素('label', {}, '途中経過'), 途中, 要素('label', {}, '資源の使用'), 資源,
            要素('label.全幅', {}, 段階, ' 最適化の段階ごとに実行して比べる'), 要素('label.全幅', {}, 計測あり, ' 段階の比較: 計測あり（外すと、計測に対応しない段階も実行します）'), 要素('label.全幅', {}, 流れ, ' 段階の比較: 行の流れも記録する')),
        要素('div.道具', {}, ボタン('実行して計測', 計測), ボタン('結合方式を校正', 校正, '控えめ'), 要素('span.薄い', {}, '校正は、方式を変えて何度か実行し、次からの方式の選択に使います。')), 作業.場所, 下);
    const 基本 = () => ({ database: 今.DB.name, objectId: 今.対象.id, expectedVersion: 今.DB.version, limit: 1000, arguments: 引数を読む(今.欄々, 今.詳細.parameters) });
    async function 計測() {
        if (!今) {
            return;
        }
        const 頼み = { ...基本(), ...段階.checked ? { optimizationStages: [0, 1, 2, 3], measureStages: 計測あり.checked, captureStageReplay: 計測あり.checked && 流れ.checked, includeOptimizationCode: true } : {
            measurementMode: Number(詳しさ.value), traceOptions: 途中.value ? { recordMode: Number(途中.value), reliability: Number(途中.value) } : null, resourceHeatOptions: 資源.value ? { sampleInterval: 資源.value } : null
        } };
        const 受けた = await 作業.実行('実行しています。', 残り => 文脈.要求('executeObject', 頼み, { ...残り, 長い: true }), { 中止できる: true });
        if (受けた) {
            const 途中経過 = 受けた.traceExecutionId && await 記録を読む(文脈, 今.DB, 今.対象.id, 受けた.traceExecutionId, true);
            入れ替え(下, 受けた.statistics && [要素('h2', {}, '全体'), 統計を表示(受けた.statistics)], 演算を表示(受けた.profile), 途中経過, 資源を表示(受けた.resourceHeat), 段階比較を表示(受けた.optimizationComparison),
                !受けた.optimizationComparison && 要素('details', {}, 要素('summary', {}, '結果の行'), 実行結果(受けた)));
        }
    }
    async function 校正() {
        if (今) {
            const 受けた = await 作業.実行('方式を変えて、繰り返し実行しています。', async 残り => {
                const { artifactHash } = await 文脈.管理('queryPlans', { definitionId: 今.DB.definitionId, objectId: 今.対象.id, expectedVersion: 今.DB.version });
                return 文脈.要求('executeObject', { ...基本(), calibrate: true, expectedArtifactHash: artifactHash }, { ...残り, 長い: true });
            }, { 中止できる: true });
            入れ替え(下, 受けた && [要素('h2', {}, '校正の結果'), 一覧([{ 名: '処理', 値: 行 => 行.operatorId }, { 名: '結果', 値: 行 => 行.calibrationId ? '校正しました' : 'できません: ' + (行.unavailableReason ?? '理由は不明') }, { 名: '行数', 値: 行 => 行.comparison?.rows ?? '' }, { 名: '試行', 値: 行 => 行.comparison?.trials.length ?? '' }, { 名: '校正 ID', 値: 行 => 行.calibrationId ?? '' }], 受けた.value?.operators ?? [], { 空: '校正できる結合はありません。' })]);
        }
    }
    await 選択.開始();
    return 受け取り(選択);
}
async function 記録を読む(文脈, DB, objectId, executionId, 直後 = false) {
    const 鍵 = { definitionId: DB.definitionId, objectId, executionId };
    const 枠々 = [];
    let 続き;
    let 状態;
    // 記録は実行の後に保存される。直後に読むときは、終わりの記録が届くまで少し待つ。
    for (let 回 = 0; 直後 && 回 < 20; 回++) {
        const { frames } = await 文脈.管理('queryTrace', { ...鍵, limit: 200 });
        if (frames.length === 200 || frames.at(-1)?.kind === 'Completed') {
            break;
        }
        await new Promise(次 => setTimeout(次, 150));
    }
    do {
        const 頁 = await 文脈.管理('queryTrace', { ...鍵, limit: 200, ...続き ? { afterSequence: 続き } : {} });
        枠々.push(...頁.frames);
        状態 = 頁.status;
        続き = 頁.hasMore && 頁.frames.length > 0 ? 頁.frames.at(-1).sequence : null;
    } while (続き && 枠々.length < 5000);
    return 要素('div', {}, 要素('h2', {}, '途中経過'), 一覧([{ 名: '番号', 値: 行 => 行.sequence }, { 名: '経過', 値: 行 => 行.elapsed.replace(/^00:00:/, '') + ' 秒' }, { 名: '区切り', 値: 行 => 区切り名[行.kind] ?? 行.kind }, { 名: '区間', 値: 行 => 区間名[行.phase] ?? 行.phase }, { 名: '取り出した行', 値: 行 => 行.observedOutputCount }, { 名: '結果', 値: 行 => 結果名[行.outcome] ?? 行.outcome ?? '' }], 枠々, { 空: '途中経過の記録はありません。' }),
        状態?.dropped > 0 && 要素('p.注意', {}, `この Server の起動後に、${数(状態.dropped)} 件の途中経過を記録できませんでした。`));
}

async function 履歴を描く(場所, { id }, 文脈) {
    const 作業 = 作業欄();
    const 上 = 要素('div');
    const 下 = 要素('div');
    let 回 = 0;
    const 選択 = await 対象の選択(文脈, id, async (対象, DB) => {
        const 今 = ++回;
        const 行々 = [];
        入れ替え(下);
        async function 読む(before) {
            const 頁 = await 作業.実行('履歴を読んでいます。', 残り => 文脈.管理('queryExecutionHistory', { definitionId: DB.definitionId, objectId: 対象.id, limit: 50, ...before ? { before } : {} }, 残り));
            if (!頁 || 今 !== 回) {
                return;
            }
            行々.push(...頁.items.map(項目 => 項目.observation));
            入れ替え(上, 一覧([{ 名: '開始', 値: 行 => 日時(行.startedAtUtc) }, { 名: '定義の版', 値: 行 => 行.version }, { 名: '時間', 値: 行 => 行.elapsed.replace(/^00:/, '') }, { 名: '取り出した行', 値: 行 => 行.observedOutputCount }, { 名: '結果', 値: 行 => 結果名[行.outcome] ?? 行.outcome }], 行々, { 選ぶ: 開く, 空: '計測した実行はまだありません。「計測」で実行すると、ここに残ります。' }),
                頁.hasMore && ボタン('さらに読む', () => 読む(頁.nextBefore), '控えめ'), 頁.invalidFiles > 0 && 要素('p.注意', {}, `読めない記録が ${数(頁.invalidFiles)} 個あります。`));
        }
        async function 開く(行) {
            const 資源 = await 作業.実行('記録を読んでいます。', async () => [await 記録を読む(文脈, DB, 対象.id, 行.executionId), await 文脈.管理('queryResourceHeat', { definitionId: DB.definitionId, objectId: 対象.id, executionId: 行.executionId })]);
            if (資源 && 今 === 回) {
                入れ替え(下, 要素('h2', {}, 日時(行.startedAtUtc) + ' の実行'), 統計を表示(行), 資源[0], 資源[1].trace ? 資源を表示(資源[1].trace) : 要素('p.薄い', {}, '資源の記録はありません。'));
            }
        }
        await 読む();
    });
    入れ替え(場所, 要素('div.道具', {}, 選択.欄, ボタン('更新', () => 選択.欄.querySelector('select')?.dispatchEvent(new Event('change')), '控えめ')), 作業.場所, 上, 下);
    await 選択.開始();
    return 受け取り(選択);
}

export const 画面 = {
    計画: { 群: '観測', 題: () => '実行計画', 一つだけ: true, 描く: 計画を描く },
    計測: { 群: '観測', 題: () => '計測と段階比較', 一つだけ: true, 描く: 計測を描く },
    履歴: { 群: '観測', 題: () => '実行履歴', 一つだけ: true, 描く: 履歴を描く },
    ...物理
};
